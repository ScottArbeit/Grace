namespace Grace.Server.Unit.Tests

// Ways a Save's or Checkpoint's expiry can go wrong when its Repository is deleted, including after an interruption and
// after a repair. This list was written before the tests and the code below. It covers #1219 decisions 1219O1, 1219R4 and
// 1219R7. Under 1219R7 each delivery asks the Repository immediately before it removes the ReferenceRoot, and that check is
// the cutoff for that delivery.
//
//  1. Expiry removes the ReferenceRoot and is interrupted at a later step (the store's reply, the reclaim hand-off, the
//     Branch mark, or the state clear). The Repository is deleted. The replay leaves the Reference stored.
//  2. The interrupted delivery loses its Reminder, so no replay ever comes.
//  3. The replay clears the Reference but never hands its root to reclaim.
//  4. The replay answers Ok but leaves its Reminder stored, or changes the deleted Repository's record.
//  5. An overdue Reference whose expiry never began, and which was still readable when its Repository was deleted, is
//     erased by the same delivery (1219O1).
//  6. Repair writes the ReferenceRoot back between the interruption and the replay, the DirectoryVersion is intact, and
//     the replay erases the Reference anyway.
//  7. As 6, but reclaim erased the DirectoryVersion first, or marked it for deletion and was interrupted before it
//     cleared it. The replay keeps a Reference whose content is gone or going.
//  8. Reclaim has already found no root, and has not yet marked the DirectoryVersion, when repair writes the root back.
//     A replay that reads the DirectoryVersion before the root sees both as good and keeps a Reference whose content is
//     about to go.
//  9. The Repository is undeleted before an overdue Reminder is delivered. A check of the current state alone sees a live
//     Repository and expires the Reference at once.
// 10. A kept Reference's Reminder gets another ID, stays due and is delivered every minute, or is moved to a time other
//     than the recovery deadline plus the Reference's retention. A redelivered Created event moves it back.
// 11. The write that moves the Reminder fails, and the next delivery erases the Reference.
// 12. A Repository delete that never committed keeps a Reference, or one delivered while that write is pending does.
// 13. The Repository is busy with a call that waits on the Reference, and the expiry waits on the Repository.
// 14. A Reference is kept forever: the Repository was never deleted, or the recovery deadline and retention have passed.
// 15. The Repository's delete commits after the check answered "live" and before the ReferenceRoot is removed. The delivery,
//     or the replay of one interrupted after the removal, stops part way or keeps a Reference that has no root.
// 16. The Repository's delete commits just before the check, and the delivery expires the Reference anyway, because it
//     checked earlier or did other work between the check and the removal.
// 17. A delivery passes the check and is interrupted before the ReferenceRoot is removed. The Repository is deleted. The
//     redelivery trusts the first answer and erases a Reference that is still intact.
// 18. As 15, interrupted after the removal, and repair then restores the root. The redelivery treats the first delivery's
//     cutoff as final and erases content 1219R4 keeps.
// 19. An ordinary expiry reads the Repository more than once, or stores something to coordinate with it.
//
// Ways it can go wrong when a logical delete of the Reference itself loses to another write (#1401, Decision 45A):
//
// 20. The expiry reaches the activation whose delete lost while its recovery read still lags. It takes the unconfirmed
//     delete as saved and answers Ok, so its Reminder is deleted. The Reference is live and nothing ever expires it.
// 21. As 20, but the expiry erases the Reference before a read confirms what storage holds.
// 22. Once a read confirms the other write, the kept Reminder doesn't expire the Reference.
//
// Ways it can go wrong when a logical delete times out, the server restarts and reads the Reference without it, and the
// delayed write then reaches storage (#1401, 1401R1):
//
// 23. The write lands before the expiry is delivered. The expiry removes the root and hands the tree to reclaim, and only
//     its final clear is refused. The Reference stays stored as deleted while its content goes.
// 24. The write lands before the delete's own Reminder is delivered. That delivery sees no delete and answers Ok, so the
//     Reminder is deleted and nothing ever finishes the delete.
// 25. The write lands after a delivery began: as the Repository answers the hold check, or once the delete's Reminder was
//     dismissed.
// 26. The rewrite that guards against this fails or loses its reply, and the delivery erases the Reference anyway, loses
//     its Reminder, or never recovers.
// 27. The rewrite brings back a Reference that was already cleared.
// 28. A delete loses to that rewrite, which adds no event. The activation that lost waits for a longer history forever, and
//     no Reminder can finish.
// 29. A command loses to that rewrite, and the next call answers from the event that was never saved. A Branch event's
//     delivery then counts the Reference as restored, deleted or revealed, and nothing sends the command again.

// 30. An undeleted Save or Checkpoint has no expiry after its old Reminder was skipped, or gets the wrong retention.
// 31. Undelete postpones a future expiry, or a previously queued delivery erases the restored Reference early.
// 32. A refused replacement leaves a live Reference without expiry, or a retry trusts the failed write.
// 33. A refused GetOrAdd leaves a future time only in memory and Undelete mistakes it for a stored expiry.
// 34. Delivery waits for the Reference while Undelete waits for the same Reminder, or the queued expiry erases it.
// 35. An expiry admitted while a Reference is busy reads a partial write or returns Ok and loses its Reminder.

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.ManifestContributionAccounting
open Grace.Server.ManifestContributionDiagnosis
open Grace.Server.ManifestContributionRepair
open Grace.Server.Tests
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.RepositoryContentCounter
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// One Save or Checkpoint, its root DirectoryVersion and its Repository, as real grains over stored documents. Reminders
/// go through `ReminderService.deliverDueReminder` and real Reminder grains, and Created events go through the Service Bus
/// subscriber's accounting. The exact relationship store is in memory. The Branch is a double, because the real
/// `MarkForRecompute` only sets a flag in memory. Nothing here opens a network connection.
type ExpiryInterruptionHost(referenceType: ReferenceType, saveDays: single, checkpointDays: single, logicalDeleteDays: single) =

    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()
    let referenceId = Guid.NewGuid()
    let rootId = Guid.NewGuid()
    let sha256Hash = Sha256Hash "sha-expiry-interruption"
    let blake3Hash = Blake3Hash "b3-expiry-interruption"
    let metadata correlationId = EventMetadata.New correlationId "unit-test"

    /// The Save or Checkpoint was created on a Private Branch, so it can still be revealed.
    let createdMetadata =
        let created = metadata "reference-created"
        created.Properties["InheritedVisibility"] <- "Private"
        created

    let created: ReferenceEvent =
        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    rootId,
                    sha256Hash,
                    blake3Hash,
                    referenceType,
                    ReferenceText "expiry interruption",
                    [],
                    System.Text.Json.Serialization.Skippable.Skip
                )
            Metadata = createdMetadata
        }

    let referenceDocument = BranchDeleteCascadeStorage.storedDocument<ReferenceEvent> [ created ]

    let repositoryDocument =
        BranchDeleteCascadeStorage.storedDocument<RepositoryEvent>
            [
                {
                    Event =
                        RepositoryEventType.Initialized(
                            RepositoryName "expiry-interruption",
                            repositoryId,
                            ownerId,
                            organizationId,
                            ObjectStorageProvider.AzureBlobStorage
                        )
                    Metadata = metadata "repository-created"
                }
                { Event = RepositoryEventType.SaveDaysSet saveDays; Metadata = metadata "save-days" }
                { Event = RepositoryEventType.CheckpointDaysSet checkpointDays; Metadata = metadata "checkpoint-days" }
                { Event = RepositoryEventType.LogicalDeleteDaysSet logicalDeleteDays; Metadata = metadata "logical-delete-days" }
            ]

    let directoryVersionDocument =
        BranchDeleteCascadeStorage.storedDocument<DirectoryVersionEvent>
            [
                {
                    Event =
                        DirectoryVersionEventType.Created(
                            DirectoryVersion.CreateWithHashes
                                rootId
                                ownerId
                                organizationId
                                repositoryId
                                (RelativePath ".")
                                sha256Hash
                                blake3Hash
                                (List<DirectoryVersionId>())
                                (List<FileVersion>())
                                0L
                        )
                    Metadata = metadata "root-created"
                }
            ]

    let reminderDocuments = Dictionary<ReminderId, StoredGrainDocument<ReminderWrapper>>()

    let reminderDocument reminderId =
        match reminderDocuments.TryGetValue reminderId with
        | true, document -> document
        | _ ->
            let document =
                StoredGrainDocument<ReminderWrapper>(
                    (fun wrapper -> box wrapper.Reminder),
                    (fun stored -> ReminderWrapper(Reminder = unbox<ReminderDto> stored)),
                    (fun () -> ReminderWrapper())
                )

            reminderDocuments[reminderId] <- document
            document

    let rootEdge = ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = rootId; ReferenceId = referenceId }

    let edges = HashSet<ExactRelationship>()

    /// The step whose next run fails, once: "root-remove", "root-reply", "reclaim", "branch", "clear" or "root-clear".
    let mutable interruptAt = String.Empty

    let interrupt step =
        if interruptAt = step then
            interruptAt <- String.Empty
            raise (TimeoutException $"Interrupted at {step}.")

    /// Every grain call and ReferenceRoot operation since the last `Restart`, in order. These are logical operations, not
    /// Azure requests.
    let operations = System.Collections.Concurrent.ConcurrentQueue<string>()

    // Work a test runs once inside the next matching ReferenceRoot operation, to put another caller's step there.
    let beforeEnsurePresent: (unit -> Task) option ref = ref None
    let beforeEnsureAbsent: (unit -> Task) option ref = ref None
    let beforeVerify: (unit -> Task) option ref = ref None
    let afterEnumerate: (unit -> Task) option ref = ref None

    /// Work a test runs once just before the Repository answers an expiry's check.
    let beforeExpiryCheck: (unit -> Task) option ref = ref None

    let runOnce (hook: (unit -> Task) option ref) : Task =
        match hook.Value with
        | None -> Task.CompletedTask
        | Some work ->
            hook.Value <- None
            work ()

    let partitionOf relationship =
        match ExactRelationshipKey.create relationship with
        | Ok key -> key.PartitionKey
        | Error error -> invalidArg (nameof relationship) error

    let store =
        { new IExactRelationshipStore with
            member _.EnsurePresentAsync(relationship, _) =
                task {
                    operations.Enqueue "root.EnsurePresent"
                    do! runOnce beforeEnsurePresent

                    return
                        if edges.Add relationship then
                            ExactRelationshipWriteOutcome.Changed
                        else
                            ExactRelationshipWriteOutcome.AlreadyConverged
                }

            member _.EnsureAbsentAsync(relationship, _) =
                task {
                    operations.Enqueue "root.EnsureAbsent"
                    do! runOnce beforeEnsureAbsent
                    // The delete never reaches storage.
                    interrupt "root-remove"
                    let removed = edges.Remove relationship
                    // The delete committed, and the caller never hears so.
                    interrupt "root-reply"

                    return
                        if removed then
                            ExactRelationshipWriteOutcome.Changed
                        else
                            ExactRelationshipWriteOutcome.AlreadyConverged
                }

            member _.EnumerateAsync(partition, bound, _, _) =
                match ExactRelationshipKey.createPartitionKey partition with
                | Error error -> Task.FromException<ExactRelationshipPage>(ArgumentException error)
                | Ok partitionKey ->
                    task {
                        operations.Enqueue "root.Enumerate"

                        let relationships =
                            edges
                            |> Seq.filter (fun relationship -> partitionOf relationship = partitionKey)
                            |> Seq.truncate (ExactRelationshipReadBound.value bound)
                            |> Seq.toArray

                        do! runOnce afterEnumerate
                        return { Relationships = relationships; ContinuationToken = None }
                    }

            member _.VerifyAsync(relationship, _) =
                task {
                    operations.Enqueue "root.Verify"
                    do! runOnce beforeVerify

                    return
                        if edges.Contains relationship then
                            ExactRelationshipPresence.Present
                        else
                            ExactRelationshipPresence.Absent
                }
        }

    /// A document's state for one activation, whose clear can fail at `step` before it reaches storage.
    let clearInterruptedAt step (document: StoredGrainDocument<List<'Event>>) =
        let inner = document.Activate()

        { new IPersistentState<List<'Event>> with
            member _.State
                with get () = inner.State
                and set value = inner.State <- value

            member _.Etag = inner.Etag
            member _.RecordExists = inner.RecordExists
            member _.ReadStateAsync() = inner.ReadStateAsync()
            member _.WriteStateAsync() = inner.WriteStateAsync()

            member _.ClearStateAsync() =
                task {
                    interrupt step
                    do! inner.ClearStateAsync()
                }
                :> Task
        }

    let activations = Dictionary<string * Guid, Grain * SimulatedGrainTurns>()
    let factory = ref Unchecked.defaultof<IGrainFactory>
    let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

    /// The current activation of a grain, started from what storage holds when there is none.
    let activation grainType key (build: unit -> Grain) =
        match activations.TryGetValue((grainType, key)) with
        | true, activation -> activation
        | _ ->
            let grain = build ()

            ActorTestHarness.attachGrain grain (grainId grainType key) factory.Value (fun () -> activations.Remove((grainType, key)) |> ignore)

            (grain.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

            let activation = grain, SimulatedGrainTurns($"{grainType}/{key:N}", TimeSpan.FromSeconds 5.0)
            activations[(grainType, key)] <- activation
            activation

    /// Records each call to a grain reference.
    let recorded name (target: 'Actor) =
        ActorTestHarness.dispatchProxy<'Actor>(fun methodInfo arguments ->
            if methodInfo.Name <> "get_GrainContext" then
                operations.Enqueue $"{name}.{methodInfo.Name}"

            methodInfo.Invoke(target, arguments))

    /// A Repository reference that waits its turn, except for the calls the Repository's own MayInterleave check admits.
    let repositoryReference (turns: SimulatedGrainTurns) (grain: Grain) =
        let gated = ActorTestHarness.turnGated<IGatedRepositoryActor> turns (grainId "repository" repositoryId) grain
        let repository = box grain :?> IRepositoryActor

        ActorTestHarness.dispatchProxy<IGatedRepositoryActor>(fun methodInfo arguments ->
            let request =
                ActorTestHarness.dispatchProxy<Orleans.Serialization.Invocation.IInvokable>(fun requestMember _ ->
                    match requestMember.Name with
                    | "GetInterfaceType" -> box methodInfo.DeclaringType
                    | "GetMethod" -> box methodInfo
                    | name -> failwith $"Unexpected request call {name}.")

            let target: obj =
                if Grace.Actors.Repository.RepositoryActor.MayInterleaveWhileBusy request then
                    grain
                else
                    gated

            if
                methodInfo.Name = nameof repository.GetExpiryHold
                && beforeExpiryCheck.Value.IsSome
            then
                box (
                    task {
                        do! runOnce beforeExpiryCheck
                        return! (methodInfo.Invoke(target, arguments) :?> Task<NodaTime.Instant option>)
                    }
                )
            else
                methodInfo.Invoke(target, arguments))

    /// The turns of the DirectoryVersion's current activation.
    let mutable directoryVersionTurns: SimulatedGrainTurns option = None

    let branch =
        ActorTestHarness.dispatchProxy<IBranchActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "MarkForRecompute" ->
                interrupt "branch"
                box Task.CompletedTask
            | name -> failwith $"Unexpected Branch call {name}.")

    do
        factory.Value <-
            ActorTestHarness.grainFactory (fun grainInterface key ->
                let key = unbox<Guid> key

                if grainInterface = typeof<IReminderActor> then
                    if key = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootId then
                        interrupt "reclaim"

                    let grain, turns = activation "reminder" key (fun () -> Grace.Actors.Reminder.ReminderActor((reminderDocument key).Activate()))
                    box (recorded "Reminder" (ActorTestHarness.turnGated<IGatedReminderActor> turns (grainId "reminder" key) grain))
                elif grainInterface = typeof<IReferenceActor> && key = referenceId then
                    let grain, turns =
                        activation "reference" key (fun () -> Grace.Actors.Reference.ReferenceActor(clearInterruptedAt "clear" referenceDocument, store))

                    box (recorded "Reference" (ActorTestHarness.turnGated<IGatedReferenceActor> turns (grainId "reference" key) grain))
                elif grainInterface = typeof<IRepositoryActor> && key = repositoryId then
                    let grain, turns =
                        activation "repository" key (fun () -> Grace.Actors.Repository.RepositoryActor(repositoryDocument.Activate(), factory.Value))

                    box (recorded "Repository" (repositoryReference turns grain))
                elif grainInterface = typeof<IDirectoryVersionActor> && key = rootId then
                    let grain, turns =
                        activation "directoryversion" key (fun () ->
                            Grace.Actors.DirectoryVersion.DirectoryVersionActor(clearInterruptedAt "root-clear" directoryVersionDocument, store))

                    directoryVersionTurns <- Some turns
                    box (recorded "DirectoryVersion" (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns (grainId "directoryversion" key) grain))
                elif grainInterface = typeof<IBranchActor> && key = branchId then
                    let turns = SimulatedGrainTurns($"branch/{key:N}", TimeSpan.FromSeconds 5.0)
                    box (ActorTestHarness.turnGated<Grace.Server.Unit.Tests.IGatedBranchActor> turns (grainId "branch" key) branch)
                else
                    failwith $"Unexpected grain {grainInterface.Name}/{key}.")

    let reference () = Grace.Actors.Extensions.ActorProxy.Reference.CreateActorProxy referenceId repositoryId "test"
    let directoryVersion () = Grace.Actors.Extensions.ActorProxy.DirectoryVersion.CreateActorProxy rootId repositoryId "test"
    let expiryReminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryId referenceId
    let reclaimReminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootId

    let storedReminder reminderId =
        match reminderDocuments.TryGetValue reminderId with
        | true, document -> document.Document |> Option.map unbox<ReminderDto>
        | _ -> None

    /// The accounting the Service Bus subscriber runs, wired as `handleReferenceEvent` wires it, with this store.
    let accounting: ManifestContributionAccountingDependencies =
        {
            GetReference = fun _ _ correlationId -> (reference ()).Get correlationId
            GetDirectoryVersion = fun _ _ correlationId -> (directoryVersion ()).Get correlationId
            BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
            AcceptsOutgoingEdges = fun repositoryId _ correlationId -> (directoryVersion ()).AcceptsOutgoingEdges repositoryId correlationId
            ExactRelationships = store
            EnsureAutomaticPhysicalDeletionReminder = fun _ _ correlationId _ -> (reference ()).EnsureAutomaticPhysicalDeletionReminderAsync correlationId
            EnsureDirectoryVersionManifest = fun _ _ _ _ -> failwith "The root has no files."
            ScheduleRootReclaim =
                fun repositoryId referenceId rootId ownerId organizationId correlationId ->
                    Grace.Actors.DirectoryVersion.replaceReclaimAsync
                        (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootId)
                        rootId
                        ownerId
                        organizationId
                        repositoryId
                        "The Reference was physically deleted while its accounting was running."
                        correlationId
        }

    member _.GrainFactory = factory.Value
    member _.RootPresent = edges.Contains rootEdge
    member _.ReferenceStored = referenceDocument.Document.IsSome
    member _.DirectoryVersionStored = directoryVersionDocument.Document.IsSome
    member _.ExpiryReminder = storedReminder expiryReminderId
    member _.ReclaimReminder = storedReminder reclaimReminderId
    member _.RepositoryDocument = unbox<string> repositoryDocument.Document.Value
    member _.RepositoryStorage = repositoryDocument
    member _.ExpiryReminderStorage = reminderDocument expiryReminderId
    member _.ReferenceStorage = referenceDocument

    /// The stored Reminders that a logical delete of the Reference scheduled: neither the expiry nor the root's reclaim.
    member _.DeletionReminders =
        reminderDocuments
        |> Seq.filter (fun pair ->
            pair.Key <> expiryReminderId
            && pair.Key <> reclaimReminderId
            && pair.Value.Document.IsSome)
        |> Seq.map (fun pair -> pair.Key)
        |> Seq.toList

    /// How many logical deletes of the Reference storage holds.
    member _.StoredDeletes =
        BranchDeleteCascadeStorage.storedEvents<ReferenceEvent> referenceDocument
        |> List.filter (fun stored ->
            match stored.Event with
            | ReferenceEventType.LogicalDeleted _ -> true
            | _ -> false)
        |> List.length

    /// The Reference's current activation.
    member _.Reference = reference ()

    /// Activates the same Reference a second time from what storage holds now, as another server does when both briefly
    /// run it. Grain calls keep reaching the current activation.
    member _.ActivateReferenceElsewhere() =
        task {
            let grain = Grace.Actors.Reference.ReferenceActor(referenceDocument.Activate(), store)
            ActorTestHarness.attachGrain grain (grainId "reference" referenceId) factory.Value ignore
            do! grain.OnActivateAsync CancellationToken.None
            return grain :> IReferenceActor
        }

    member _.BeforeEnsurePresent = beforeEnsurePresent
    member _.BeforeEnsureAbsent = beforeEnsureAbsent
    member _.BeforeVerify = beforeVerify
    member _.AfterEnumerate = afterEnumerate
    member _.BeforeExpiryCheck = beforeExpiryCheck
    member _.DirectoryVersionTurns = directoryVersionTurns.Value
    member _.Operations = String.Join(", ", operations)

    /// Reads the DirectoryVersion through its actor.
    member _.GetDirectoryVersion() = (directoryVersion ()).Get "test"

    /// Moves the stored expiry's due time into the past, as if its retention had gone by.
    member _.MakeExpiryDue() =
        let document = reminderDocument expiryReminderId
        let stored = unbox<ReminderDto> document.Document.Value

        let due = (getCurrentInstant ()).Minus(NodaTime.Duration.FromMinutes 1L)

        document.Document <- Some(box { stored with ReminderTime = due })

    /// The due time a kept Reference's Reminder should have: the last committed delete's recovery deadline plus retention.
    member _.HeldUntil =
        let deadline =
            match Grace.Actors.Repository.committedPhysicalDeletion (BranchDeleteCascadeStorage.storedEvents<RepositoryEvent> repositoryDocument) with
            | Grace.Actors.Repository.RecordedPhysicalDeletion.Recorded(_, deadline) -> deadline
            | other -> failwith $"The Repository's delete recorded {other}."

        let days = if referenceType = ReferenceType.Save then saveDays else checkpointDays
        deadline.Plus(NodaTime.Duration.FromDays(float days))


    /// Drops every activation, so each grain's next call starts from storage, as after a server restart.
    member _.Restart() =
        activations.Clear()
        operations.Clear()

    /// Delivers the stored Created event to the subscriber's accounting.
    member _.DeliverCreated() = handleReferenceCreatedWith accounting CancellationToken.None created

    /// Delivers a due Reminder as the reminder service does, optionally interrupted once at a step.
    member _.Deliver(reminderId, ?step) =
        task {
            interruptAt <- defaultArg step String.Empty
            let! answered = Grace.Server.ReminderService.deliverDueReminder reminderId "delivery"
            Assert.That(interruptAt, Is.Empty, "The interruption the test asked for happened.")
            return answered
        }

    member this.DeliverExpiry(?step) = this.Deliver(expiryReminderId, ?step = step)
    member this.DeliverReclaim() = this.Deliver(reclaimReminderId)

    /// Sends the Repository's delete to its actor, as the delete route does.
    member _.TryDeleteRepository() =
        let repository = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy repositoryId "delete"
        repository.Handle (RepositoryCommand.DeleteLogical(true, "test")) (metadata $"repository-delete-{Guid.NewGuid():N}")

    /// Restores the Repository through its actor, as the undelete route does.
    member _.UndeleteRepository() =
        task {
            let repository = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy repositoryId "undelete"
            let! undeleted = repository.Handle RepositoryCommand.Undelete (metadata $"repository-undelete-{Guid.NewGuid():N}")
            Assert.That(Result.isOk undeleted, Is.True, $"The Repository undelete answered {undeleted}.")
        }

    /// Deletes the Repository and checks that it is deleted.
    member this.DeleteRepository() =
        task {
            let repository = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy repositoryId "delete"
            let! deleted = this.TryDeleteRepository()
            Assert.That(Result.isOk deleted, Is.True, $"The Repository delete answered {deleted}.")
            let! isDeleted = repository.IsDeleted "deleted"
            Assert.That(isDeleted, Is.True, "The Repository is deleted.")
        }

    /// Diagnoses the Reference, then applies the repair its signed report plans, as the SystemAdmin repair route does.
    member _.DiagnoseAndRepair() =
        task {
            let diagnosis: DiagnosisDependencies =
                {
                    GetReference = fun _ _ correlationId -> (reference ()).Get correlationId
                    GetDirectoryVersion = fun _ _ correlationId -> (directoryVersion ()).Get correlationId
                    EnumerateRelationships = fun partition bound token cancellationToken -> store.EnumerateAsync(partition, bound, token, cancellationToken)
                    VerifyRelationship = fun relationship cancellationToken -> store.VerifyAsync(relationship, cancellationToken)
                    GetCounter = fun _ _ -> failwith "The root has no manifests."
                    GetWorkflow = fun _ _ -> failwith "The root has no manifests."
                    GetRecentResult = fun _ _ _ -> failwith "The root has no manifests."
                }

            let bound =
                match ExactRelationshipReadBound.create 20 with
                | Ok bound -> bound
                | Error error -> failwith error

            let selector = DiagnosisSelector.ReferenceId(referenceId, Some repositoryId)
            let! report = diagnoseWith diagnosis (getCurrentInstantExtended ()) "diagnosis" CancellationToken.None bound selector

            let mutation =
                match buildPlan report with
                | Ok plan -> Array.exactlyOne plan
                | Error error -> failwith error

            Assert.That(mutation.Action.Kind, Is.EqualTo "RepublishReferenceCreated", "Diagnosis reports the removed root as missing.")

            let repair: MissingRelationshipDependencies =
                {
                    GetReference = fun _ -> (reference ()).Get "repair"
                    RepublishReferenceCreated =
                        fun _ ->
                            task {
                                let! republished = (reference ()).RepublishCreated "repair"
                                Assert.That(Result.isOk republished, Is.True, $"The republication answered {republished}.")
                            }
                    GetDirectoryVersion = fun _ -> failwith "A root repair reads only its Reference."
                    GetOrAdd = fun _ _ -> failwith "A root repair republishes the Created event."
                }

            do! repairMissingRelationshipWith repair report mutation CancellationToken.None
        }

/// Tests #1219 decisions 1219O1 and 1219R4 with real Reference, Repository, DirectoryVersion and Reminder actors.
[<NonParallelizable>]
type ReferenceExpiryInterruptionTests() =

    /// The ReferenceType a test case names.
    let referenceTypeOf name = if name = "Save" then ReferenceType.Save else ReferenceType.Checkpoint

    /// Runs `body` over a host whose accounting stored the ReferenceRoot and an expiry that is now overdue.
    let withHost (host: ExpiryInterruptionHost) (body: ExpiryInterruptionHost -> Task<unit>) =
        ActorTestHarness.withActorContext host.GrainFactory (fun () ->
            task {
                do! host.DeliverCreated()
                Assert.That(host.RootPresent, Is.True, "Accounting stored the ReferenceRoot.")
                host.MakeExpiryDue()
                host.Restart()
                do! body host
            })

    /// Save and Checkpoint retention differ, so a mix-up shows in the due time.
    let withOverdueReference referenceType body = withHost (ExpiryInterruptionHost(referenceType, 3.0f, 5.0f, 30.0f)) body

    /// Asserts the Reference was kept, with its root, and its own Reminder moved to the deadline plus retention.
    let assertHeld (host: ExpiryInterruptionHost) =
        Assert.Multiple(fun () ->
            Assert.That(host.ReferenceStored, Is.True, "The Reference is kept.")
            Assert.That(host.RootPresent, Is.True, "Its ReferenceRoot is kept.")
            Assert.That(host.DirectoryVersionStored, Is.True, "Its root DirectoryVersion is kept.")
            Assert.That(host.ExpiryReminder.IsSome, Is.True, "Its Reminder is kept under the same ID.")

            if host.ExpiryReminder.IsSome then
                Assert.That(host.ExpiryReminder.Value.ReminderTime, Is.EqualTo host.HeldUntil, "It is due at the recovery deadline plus retention."))

    /// Asserts the expiry finished.
    let assertFinished (host: ExpiryInterruptionHost) =
        Assert.Multiple(fun () ->
            Assert.That(host.ReferenceStored, Is.False, "The Reference is cleared.")
            Assert.That(host.RootPresent, Is.False, "The ReferenceRoot is gone.")
            Assert.That(host.ExpiryReminder.IsNone, Is.True, "The finished Reminder is deleted."))

    /// Interrupts the expiry at `step`, after the ReferenceRoot is gone, then restarts.
    let interruptExpiry (host: ExpiryInterruptionHost) step =
        task {
            let! interrupted = host.DeliverExpiry step
            Assert.That(Result.isError interrupted, Is.True, "The interrupted delivery fails.")
            Assert.That(host.RootPresent, Is.False, "The ReferenceRoot was removed before the interruption.")
            Assert.That(host.ReferenceStored, Is.True, "The Reference is still stored.")
            Assert.That(host.ExpiryReminder.IsSome, Is.True, "The Reminder is kept for a replay.")
            host.Restart()
        }

    /// Deletes the Repository after the next delivery's check and before it removes the ReferenceRoot. The answer says
    /// whether the Reference was still readable once that delete had committed.
    let deleteAfterCheck (host: ExpiryInterruptionHost) =
        let readableAtDelete = ref false

        host.BeforeEnsureAbsent.Value <-
            Some(fun () ->
                task {
                    do! host.DeleteRepository()
                    readableAtDelete.Value <- host.ReferenceStored && host.RootPresent
                }
                :> Task)

        readableAtDelete

    /// Sends the Reference the same logical delete each time, as the Branch cascade and its redelivery do.
    let deleteReference (host: ExpiryInterruptionHost) =
        host.Reference.Handle (ReferenceCommand.DeleteLogical(true, "test")) (EventMetadata.New "late-delete" "unit-test")

    /// Restores a logically deleted Reference through its command handler.
    let restoreReference (host: ExpiryInterruptionHost) = host.Reference.Handle ReferenceCommand.Undelete (EventMetadata.New "restore" "unit-test")

    /// Sends a logical delete whose write times out before storage has it, then restarts and reads the Reference without it.
    /// Returns the delayed write, which holds the ETag it was sent with.
    let timeOutDeleteThenRestart (host: ExpiryInterruptionHost) =
        task {
            let storage = host.ReferenceStorage
            storage.EnforceEtag <- true
            let delayed = storage.Activate()

            storage.BeforeCommit <-
                fun events ->
                    storage.BeforeCommit <- ignore
                    delayed.State <- List<ReferenceEvent>(events)
                    raise (TimeoutException "The delete timed out.")

            let! timedOut = deleteReference host
            Assert.That(Result.isError timedOut, Is.True, "The delete's caller saw a failure.")
            Assert.That(delayed.State, Has.Count.EqualTo 2, "The delayed write holds the delete.")
            host.Restart()
            let! reread = host.Reference.Get "after-restart"
            Assert.That(reread.DeletedAt.IsNone, Is.True, "The restarted server read the record without the delete.")
            Assert.That(host.DeletionReminders, Has.Length.EqualTo 1, "The delete stored its Reminder before its write.")
            return delayed
        }

    /// Asserts that storage refuses the delayed write because the ETag it was sent with is no longer current.
    let assertRefused (delayed: IPersistentState<List<ReferenceEvent>>) =
        Assert.ThrowsAsync<Orleans.Storage.InconsistentStateException>(fun () -> delayed.WriteStateAsync())
        |> ignore

    /// 1219R4: whichever step follows the root's removal is interrupted, a replay after the Repository's deletion clears the
    /// Reference and its Reminder, hands the root to reclaim once, and leaves the deleted Repository's record alone.
    [<TestCase("Save", "root-reply")>]
    [<TestCase("Save", "reclaim")>]
    [<TestCase("Save", "branch")>]
    [<TestCase("Save", "clear")>]
    [<TestCase("Checkpoint", "root-reply")>]
    [<TestCase("Checkpoint", "reclaim")>]
    [<TestCase("Checkpoint", "branch")>]
    [<TestCase("Checkpoint", "clear")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReplayAfterRepositoryDeletionFinishesAnExpiryWhoseRootIsGone(referenceTypeName: string, step: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                do! interruptExpiry host step
                do! host.DeleteRepository()
                let repositoryAtDelete = host.RepositoryDocument
                host.Restart()

                let! replayed = host.DeliverExpiry()

                Assert.Multiple(fun () ->
                    Assert.That(Result.isOk replayed, Is.True, $"The replay answered {replayed}.")
                    Assert.That(host.ReferenceStored, Is.False, "The replay clears the Reference.")
                    Assert.That(host.RootPresent, Is.False, "The ReferenceRoot stays gone.")
                    Assert.That(host.ExpiryReminder.IsNone, Is.True, "The finished Reminder is deleted.")
                    Assert.That(host.ReclaimReminder.IsSome, Is.True, "The root is handed to reclaim.")
                    Assert.That(host.RepositoryDocument, Is.EqualTo repositoryAtDelete, "The Repository's record is unchanged."))
            })

    /// 1219O1: an overdue Reference still readable when its Repository was deleted is kept. A restart, a redelivered
    /// Created event and an undelete all leave its Reminder where the delivery put it.
    [<TestCase("Save"); TestCase("Checkpoint")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OverdueReferenceStillReadableAtRepositoryDeletionIsHeld(referenceTypeName: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                do! host.DeleteRepository()
                let repositoryAtDelete = host.RepositoryDocument
                host.Restart()
                let! _ = host.DeliverExpiry()
                TestContext.Out.WriteLine $"LOGICAL hold: {host.Operations}; Reminder writes since creation: {host.ExpiryReminderStorage.Writes - 1}"
                assertHeld host
                Assert.That(host.RepositoryDocument, Is.EqualTo repositoryAtDelete, "The Repository's record is unchanged.")

                host.Restart()
                do! host.DeliverCreated()
                assertHeld host
                let heldUntil = host.ExpiryReminder.Value.ReminderTime
                do! host.UndeleteRepository()
                Assert.That(host.ExpiryReminder.Value.ReminderTime, Is.EqualTo heldUntil, "Undelete leaves the Reminder alone.")
            })

    /// 1219R4: repair restored the root an interrupted expiry removed, and the DirectoryVersion is intact, so the overdue
    /// Reference is kept. A reclaim the interrupted expiry had requested finds the restored root and changes nothing.
    [<TestCase("Save", "root-reply")>]
    [<TestCase("Save", "reclaim")>]
    [<TestCase("Save", "branch")>]
    [<TestCase("Save", "clear")>]
    [<TestCase("Checkpoint", "root-reply")>]
    [<TestCase("Checkpoint", "branch")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RestoredRootWithIntactDirectoryVersionIsHeld(referenceTypeName: string, step: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                do! interruptExpiry host step
                do! host.DiagnoseAndRepair()
                do! host.DeliverCreated()
                Assert.That(host.RootPresent, Is.True, "Repair restored the ReferenceRoot.")
                do! host.DeleteRepository()
                host.Restart()

                let! _ = host.DeliverExpiry()
                assertHeld host

                if host.ReclaimReminder.IsSome then
                    let! reclaimed = host.DeliverReclaim()
                    Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")

                assertHeld host
            })

    /// 1219R4: the root was restored, but reclaim had erased the DirectoryVersion, or had marked it and not yet cleared
    /// it. The expiry finishes, whether or not the Repository was undeleted before the delivery.
    [<TestCase("erased", false)>]
    [<TestCase("erased", true)>]
    [<TestCase("marked", false)>]
    [<TestCase("marked", true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RestoredRootWithoutIntactDirectoryVersionFinishes(directoryVersion: string, undelete: bool) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                do! interruptExpiry host "branch"

                if directoryVersion = "erased" then
                    let! reclaimed = host.DeliverReclaim()
                    Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                    Assert.That(host.DirectoryVersionStored, Is.False, "Reclaim erased the DirectoryVersion.")
                else
                    let! interrupted = host.Deliver(host.ReclaimReminder.Value.ReminderId, "root-clear")
                    Assert.That(Result.isError interrupted, Is.True, "The reclaim is interrupted before it clears.")
                    host.Restart()
                    let! marked = host.GetDirectoryVersion()
                    Assert.That(marked.DeletedAt.IsSome, Is.True, "The DirectoryVersion is stored and marked for deletion.")

                do! host.DeliverCreated()
                Assert.That(host.RootPresent, Is.True, "Accounting restored the ReferenceRoot.")
                do! host.DeleteRepository()

                if undelete then
                    do! host.UndeleteRepository()

                host.Restart()

                let! replayed = host.DeliverExpiry()
                Assert.That(Result.isOk replayed, Is.True, $"The replay answered {replayed}.")
                assertFinished host

                let! reclaimed = host.DeliverReclaim()
                Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                Assert.That(host.DirectoryVersionStored, Is.False, "Reclaim leaves no DirectoryVersion behind.")
            })

    /// Failure 8: reclaim found no root, accounting then restores it, and only then does reclaim mark the DirectoryVersion.
    /// The expiry sees the restored root first, so its DirectoryVersion read waits for that reclaim and sees the mark.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReclaimAlreadyPastItsRootCheckWinsOverARestoredRoot() =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let signal () = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                let limit = TimeSpan.FromSeconds 4.0
                do! interruptExpiry host "branch"
                do! host.DeleteRepository()
                host.Restart()

                // Accounting has read the retained Reference and is about to write its root.
                let accountingAtWrite, writeRoot = signal (), signal ()

                host.BeforeEnsurePresent.Value <-
                    Some(fun () ->
                        accountingAtWrite.SetResult()
                        writeRoot.Task)

                let accounting = host.DeliverCreated()
                do! accountingAtWrite.Task.WaitAsync limit

                // While the expiry checks the root, reclaim finds none and pauses, and then accounting's write lands.
                let reclaimChecked, mark = signal (), signal ()
                let reclaim = ref None

                host.BeforeVerify.Value <-
                    Some(fun () ->
                        task {
                            host.AfterEnumerate.Value <-
                                Some(fun () ->
                                    reclaimChecked.SetResult()
                                    mark.Task)

                            reclaim.Value <- Some(host.DeliverReclaim())
                            do! reclaimChecked.Task.WaitAsync limit
                            host.DirectoryVersionTurns.OnContended <- fun () -> mark.TrySetResult() |> ignore
                            writeRoot.SetResult()
                            Assert.That(SpinWait.SpinUntil((fun () -> host.RootPresent), limit), Is.True, "Accounting restored the root.")
                        }
                        :> Task)

                let! expiry = host.DeliverExpiry()
                writeRoot.TrySetResult() |> ignore
                mark.TrySetResult() |> ignore
                Assert.That(reclaim.Value.IsSome, Is.True, "The expiry checked the ReferenceRoot.")
                let! reclaimed = reclaim.Value.Value
                do! accounting

                Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                Assert.That(host.DirectoryVersionStored, Is.False, "Reclaim erased the DirectoryVersion.")
                Assert.That(Result.isOk expiry, Is.True, $"The expiry answered {expiry}.")
                assertFinished host
            })

    /// 1219O1 checks committed deletion history, so a Repository undeleted before the overdue Reminder is delivered still
    /// gives the Reference its full retention. A later delete's own deadline replaces the earlier one.
    [<TestCase(false, false)>]
    [<TestCase(true, false)>]
    [<TestCase(false, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OverdueReferenceDeliveredAfterUndeleteIsHeld(restored: bool, deletedAgain: bool) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                if restored then
                    do! interruptExpiry host "branch"
                    do! host.DeliverCreated()

                do! host.DeleteRepository()
                do! host.UndeleteRepository()

                if deletedAgain then
                    do! host.DeleteRepository()

                host.Restart()
                let! _ = host.DeliverExpiry()
                assertHeld host
            })

    /// 1219R4 holds across an undelete too: an expiry whose root is still absent finishes.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AbsentRootFinishesAfterUndelete() =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                do! interruptExpiry host "branch"
                do! host.DeleteRepository()
                do! host.UndeleteRepository()
                host.Restart()
                let! replayed = host.DeliverExpiry()
                Assert.That(Result.isOk replayed, Is.True, $"The replay answered {replayed}.")
                assertFinished host
            })

    /// Failure 11: the write that moves the Reminder fails, or commits without a reply. The Reference stays, and the next
    /// delivery leaves the Reminder at the same time.
    [<TestCase("rejected"); TestCase("reply lost")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedReminderMoveKeepsTheReference(failure: string) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                do! host.DeleteRepository()
                host.Restart()
                let storage = host.ExpiryReminderStorage
                storage.EnforceEtag <- true

                let fail (_: ReminderWrapper) =
                    storage.BeforeCommit <- ignore
                    storage.AfterCommit <- ignore
                    raise (TimeoutException "The Reminder write failed.")

                if failure = "rejected" then
                    storage.BeforeCommit <- fail
                else
                    storage.AfterCommit <- fail

                let! interrupted = host.DeliverExpiry()
                Assert.That(Result.isError interrupted, Is.True, "The failed delivery answers an error.")
                Assert.That(host.ReferenceStored && host.RootPresent, Is.True, "Nothing was erased.")

                let! _ = host.DeliverExpiry()
                assertHeld host
            })

    /// Failures 20 to 22: a logical delete loses to a reveal another activation saved, and the activation that lost still
    /// reads the older record when the overdue expiry arrives. The expiry keeps its Reminder and erases nothing. The next
    /// delivery reads the saved reveal, finds the Reference live, and expires it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExpiryWaitsForAReadAfterALosingDelete() =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                host.ReferenceStorage.EnforceEtag <- true
                let! before = host.Reference.Get "activate"
                Assert.That(before.DeletedAt.IsNone, Is.True)

                let! elsewhere = host.ActivateReferenceElsewhere()
                let! revealed = elsewhere.Handle (ReferenceCommand.Reveal("reveal", "test")) (EventMetadata.New "winning-reveal" "unit-test")
                Assert.That(Result.isOk revealed, Is.True, $"The reveal answered {revealed}.")

                let! deleted = host.Reference.Handle (ReferenceCommand.DeleteLogical(true, "test")) (EventMetadata.New "losing-delete" "unit-test")
                Assert.That(Result.isError deleted, Is.True, "The delete lost.")
                Assert.That(host.ReferenceStorage.RejectedWrites, Is.EqualTo 1, "Storage rejected the delete's write.")

                host.ReferenceStorage.StaleReads <- 1
                let! waiting = host.DeliverExpiry()
                Assert.That(host.ReferenceStorage.StaleReads, Is.Zero, "The recovery read reached the older record.")

                Assert.Multiple(fun () ->
                    Assert.That(host.ExpiryReminder.IsSome, Is.True, "The expiry keeps its Reminder until a read confirms what was saved.")
                    Assert.That(Result.isError waiting, Is.True, "The delivery asks to be retried.")
                    Assert.That(host.ReferenceStored && host.RootPresent, Is.True, "Nothing is erased.")
                    Assert.That(host.ReclaimReminder.IsNone, Is.True, "The root isn't handed to reclaim."))

                let! expired = host.DeliverExpiry()
                Assert.That(Result.isOk expired, Is.True, $"The next delivery answered {expired}.")
                assertFinished host
                Assert.That(host.ReclaimReminder.IsSome, Is.True, "The root is handed to reclaim.")
            })

    /// A skipped expiry gets a full period. A future expiry survives unchanged, including when an old query delivers it.
    [<TestCase("Save", "skipped");
      TestCase("Checkpoint", "skipped");
      TestCase("Save", "future");
      TestCase("Checkpoint", "future");
      TestCase("Save", "refused");
      TestCase("Checkpoint", "overdue")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UndeleteRestoresAutomaticExpiry(kind: string, scenario: string) =
        let host = ExpiryInterruptionHost(referenceTypeOf kind, 3.0f, 5.0f, 30.0f)

        ActorTestHarness.withActorContext host.GrainFactory (fun () ->
            task {
                do! host.DeliverCreated()
                let original = host.ExpiryReminder.Value

                if scenario <> "future" then
                    host.MakeExpiryDue()

                host.Restart()
                let! deleted = deleteReference host
                Assert.That(Result.isOk deleted, Is.True)

                if scenario = "skipped" || scenario = "refused" then
                    let! skipped = host.DeliverExpiry()
                    Assert.That(Result.isOk skipped && host.ExpiryReminder.IsNone, Is.True)

                host.Restart()
                let storage = host.ExpiryReminderStorage

                if scenario = "refused" then
                    storage.BeforeCommit <- fun _ -> raise (TimeoutException "replacement refused")

                    try
                        let! failed = restoreReference host
                        Assert.That(Result.isError failed, Is.True)
                    with :? TimeoutException ->
                        ()

                    storage.BeforeCommit <- ignore
                    let! stillDeleted = host.Reference.IsDeleted "check"
                    Assert.That(stillDeleted, Is.True)

                let writes = storage.Writes
                let before = host.Operations.Split(", ", StringSplitOptions.RemoveEmptyEntries).Length
                let start = getCurrentInstant ()
                let! restored = restoreReference host
                let finish = getCurrentInstant ()
                Assert.That(Result.isOk restored, Is.True)
                let calls = host.Operations.Split(", ") |> Array.skip before
                let count name = calls |> Array.filter ((=) name) |> Array.length
                Assert.That(count "Repository.Get", Is.EqualTo 1, host.Operations)
                Assert.That(count "Reminder.Get", Is.EqualTo 1, host.Operations)
                host.Restart()
                Assert.That(host.ExpiryReminder.IsSome, Is.True)
                let expiry = host.ExpiryReminder.Value

                if scenario = "future" then
                    Assert.That(expiry.ReminderTime, Is.EqualTo original.ReminderTime)
                    Assert.That(storage.Writes, Is.EqualTo writes)
                else
                    let period = NodaTime.Duration.FromDays(if kind = "Save" then 3.0 else 5.0)
                    Assert.That(expiry.ReminderTime, Is.InRange(start.Plus period, finish.Plus period))
                    Assert.That(storage.Writes, Is.EqualTo(writes + 1))

                let! _ = host.DeliverExpiry()
                Assert.That(host.RootPresent && host.ReferenceStored && host.ExpiryReminder.IsSome, Is.True)
                host.MakeExpiryDue()
                host.Restart()
                let! expired = host.DeliverExpiry()
                Assert.That(Result.isOk expired, Is.True)
                assertFinished host
            })

    /// A rejected first expiry write must not leave a restored Save dependent on a later Created replay.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UndeleteDoesNotTrustUnstoredCreationExpiry() =
        let host = ExpiryInterruptionHost(ReferenceType.Save, 3.0f, 5.0f, 30.0f)

        ActorTestHarness.withActorContext host.GrainFactory (fun () ->
            task {
                let storage = host.ExpiryReminderStorage
                storage.BeforeCommit <- fun _ -> raise (TimeoutException "initial expiry refused")

                try
                    do! host.Reference.EnsureAutomaticPhysicalDeletionReminderAsync "first"
                    Assert.Fail("The first write should have failed.")
                with :? TimeoutException ->
                    ()

                storage.BeforeCommit <- ignore
                Assert.That(host.ExpiryReminder.IsNone, Is.True)
                let! deleted = deleteReference host
                Assert.That(Result.isOk deleted, Is.True)
                let! restored = restoreReference host
                Assert.That(Result.isOk restored, Is.True)
                host.Restart()
                Assert.That(host.ExpiryReminder.IsSome, Is.True)
            })

    /// Failures 23, 24 and 27: a logical delete times out, the server restarts and reads the record without it, and the
    /// delayed write then lands under its original ETag. While storage holds the delete, the Reference keeps its root and
    /// tree, and a Reminder remains to finish the delete. Delivering what is left erases the Reference and its tree once. A
    /// write that lands after the Reference was erased restores nothing, and neither does a Reminder delivered after that.
    [<TestCase("expiry"); TestCase("deletion reminder"); TestCase("delete retried"); TestCase("expiry before the write lands")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteThatLandsAfterARestartKeepsItsRootAndReminder(next: string) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let! delayed = timeOutDeleteThenRestart host
                let expiryReminderId = host.ExpiryReminder.Value.ReminderId

                if next = "expiry before the write lands" then
                    let! expired = host.DeliverExpiry()
                    Assert.That(Result.isOk expired, Is.True, $"The expiry answered {expired}.")
                    assertRefused delayed
                    Assert.That(host.ReferenceStored, Is.False, "The late write restores nothing.")
                else
                    do! delayed.WriteStateAsync()
                    Assert.That(host.StoredDeletes, Is.EqualTo 1, "The late delete is saved.")

                    if next = "deletion reminder" then
                        for reminderId in host.DeletionReminders do
                            let! refused = host.Deliver reminderId
                            Assert.That(Result.isError refused, Is.True, "The delivery asks to be retried.")
                    else
                        if next = "delete retried" then
                            let! _ = deleteReference host
                            let! isDeleted = host.Reference.IsDeleted "retried"
                            Assert.That(isDeleted, Is.True, "The retry finds the saved delete.")
                            Assert.That(host.StoredDeletes, Is.EqualTo 1, "The retry saves no second delete.")
                        else
                            let! refused = host.DeliverExpiry()
                            Assert.That(Result.isError refused, Is.True, "The first delivery asks to be retried.")
                            Assert.That(host.ExpiryReminder.IsSome, Is.True, "The expiry keeps its Reminder.")

                        let! skipped = host.Deliver expiryReminderId
                        Assert.That(Result.isOk skipped, Is.True, $"The expiry leaves the Reference to its delete: {skipped}.")

                    Assert.Multiple(fun () ->
                        Assert.That(host.ReferenceStored, Is.True, "The Reference is stored until its delete's own Reminder.")
                        Assert.That(host.RootPresent, Is.True, "A stored, logically deleted Reference keeps its root.")
                        Assert.That(host.ReclaimReminder.IsNone, Is.True, "Its tree isn't handed to reclaim.")
                        Assert.That(host.DeletionReminders, Is.Not.Empty, "A Reminder remains to finish the delete."))

                for reminderId in host.DeletionReminders do
                    let! finished = host.Deliver reminderId
                    Assert.That(Result.isOk finished, Is.True, $"The deletion reminder answered {finished}.")

                let! reclaimed = host.DeliverReclaim()
                Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")

                Assert.That(host.ReferenceStored || host.RootPresent || host.DirectoryVersionStored, Is.False, "Everything is erased.")

                Assert.That(host.DeletionReminders, Is.Empty)
            })

    /// Failure 25: the delayed delete arrives after a Reminder's delivery has begun. For the expiry it arrives as the
    /// Repository answers the hold check, before the root is removed. For the delete's own Reminder it arrives after that
    /// Reminder was dismissed. Storage refuses it both times, and the live Reference expires.
    [<TestCase("expiry"); TestCase("deletion reminder")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteThatArrivesAfterAReminderBeganIsRefused(delivered: string) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let! delayed = timeOutDeleteThenRestart host

                if delivered = "expiry" then
                    host.BeforeExpiryCheck.Value <-
                        Some(fun () ->
                            Assert.That(host.RootPresent, Is.True, "The root is still present at the hold check.")
                            assertRefused delayed
                            Task.CompletedTask)
                else
                    for reminderId in host.DeletionReminders do
                        let! dismissed = host.Deliver reminderId
                        Assert.That(Result.isOk dismissed, Is.True, $"The deletion reminder answered {dismissed}.")

                    assertRefused delayed
                    Assert.That(host.StoredDeletes, Is.Zero, "No delete is saved after its Reminder is gone.")
                    Assert.That(host.RootPresent, Is.True, "The live Reference keeps its root.")

                let! expired = host.DeliverExpiry()
                Assert.That(host.BeforeExpiryCheck.Value.IsNone, Is.True, "The hold check ran.")
                Assert.That(Result.isOk expired, Is.True, $"The expiry answered {expired}.")
                assertFinished host
            })

    /// Failure 26: the rewrite itself never reaches storage, or is saved without a reply. The delivery removes nothing and
    /// keeps its Reminder, and the next one finishes.
    [<TestCase("not saved"); TestCase("reply lost")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UncertainRewriteKeepsTheReferenceAndItsReminder(failure: string) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let storage = host.ReferenceStorage
                storage.EnforceEtag <- true

                let fail (_: List<ReferenceEvent>) =
                    storage.BeforeCommit <- ignore
                    storage.AfterCommit <- ignore
                    raise (TimeoutException "The rewrite timed out.")

                if failure = "not saved" then
                    storage.BeforeCommit <- fail
                else
                    storage.AfterCommit <- fail

                let! uncertain = host.DeliverExpiry()

                Assert.Multiple(fun () ->
                    Assert.That(Result.isError uncertain, Is.True, "The delivery asks to be retried.")
                    Assert.That(host.ExpiryReminder.IsSome, Is.True, "The expiry keeps its Reminder.")
                    Assert.That(host.ReferenceStored && host.RootPresent, Is.True, "Nothing is erased.")
                    Assert.That(host.ReclaimReminder.IsNone, Is.True, "The root isn't handed to reclaim."))

                let! expired = host.DeliverExpiry()
                Assert.That(Result.isOk expired, Is.True, $"The next delivery answered {expired}.")
                assertFinished host
            })

    /// Failure 28: a logical delete loses to another activation's rewrite, which changes the ETag and adds no event. The
    /// activation that lost is dropped at its next call instead of waiting for an event that never comes, so the delivery
    /// after that one reads the live Reference and expires it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeleteThatLosesToARewriteDoesNotBlockTheExpiry() =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                host.ReferenceStorage.EnforceEtag <- true
                let! before = host.Reference.Get "activate"
                Assert.That(before.DeletedAt.IsNone, Is.True)

                // Another activation dismisses the Reminder of a delete that was never saved, and rewrites the events first.
                let! elsewhere = host.ActivateReferenceElsewhere()
                let! dismissed = elsewhere.ReceiveReminderAsync { host.ExpiryReminder.Value with ReminderId = Guid.NewGuid() }
                Assert.That(Result.isOk dismissed, Is.True, $"The other activation answered {dismissed}.")

                let! deleted = deleteReference host
                Assert.That(Result.isError deleted, Is.True, "The delete lost.")
                Assert.That(host.StoredDeletes, Is.Zero, "The delete isn't saved.")

                let! waiting = host.DeliverExpiry()
                Assert.That(Result.isError waiting, Is.True, "The activation that lost erases nothing.")
                Assert.That(host.ReferenceStored && host.RootPresent, Is.True, "The Reference is intact.")

                let! expired = host.DeliverExpiry()
                Assert.That(Result.isOk expired, Is.True, $"The next delivery answered {expired}.")
                assertFinished host
            })

    /// Failure 29: a reveal loses to another activation's rewrite. Until the reveal is saved, no call answers that the
    /// Reference is Public, including the same reveal sent again and a call whose recovery read lags.
    [<TestCase(0); TestCase(1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RevealThatLosesToARewriteIsNotReportedAsSaved(staleReads: int) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                /// Sends the same reveal each time.
                let reveal () =
                    task {
                        try
                            let! answer = host.Reference.Handle (ReferenceCommand.Reveal("reveal", "test")) (EventMetadata.New "losing-reveal" "unit-test")
                            return Result.isOk answer
                        with _ ->
                            return false
                    }

                /// Whether storage holds the reveal.
                let isSaved () =
                    BranchDeleteCascadeStorage.storedEvents<ReferenceEvent> host.ReferenceStorage
                    |> List.exists (fun stored ->
                        match stored.Event with
                        | ReferenceEventType.Revealed _ -> true
                        | _ -> false)

                host.ReferenceStorage.EnforceEtag <- true
                let! before = host.Reference.Get "activate"
                Assert.That(before.Visibility, Is.EqualTo ResourceVisibility.Private)

                let! elsewhere = host.ActivateReferenceElsewhere()
                let! dismissed = elsewhere.ReceiveReminderAsync { host.ExpiryReminder.Value with ReminderId = Guid.NewGuid() }
                Assert.That(Result.isOk dismissed, Is.True, $"The other activation answered {dismissed}.")

                let! first = reveal ()
                Assert.That(first, Is.False, "The reveal lost.")
                host.ReferenceStorage.StaleReads <- staleReads
                let mutable answered = false
                let mutable attempts = 0

                while not answered && attempts < 4 do
                    attempts <- attempts + 1
                    let! retried = reveal ()
                    answered <- retried
                    Assert.That(not answered || isSaved (), Is.True, "A reveal that answers Ok is saved.")

                Assert.That(answered, Is.True, "A later retry saves the reveal.")
            })

    /// Failures 12 and 13: an expiry delivered while the Repository's delete is being written neither waits for that write
    /// nor counts it. The write then fails, so the committed history never held a delete and the Reference expires.
    [<TestCase(false); TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UncommittedRepositoryDeleteHoldsNothing(deliverDuringWrite: bool) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let delivered = ref (Ok())

                host.RepositoryStorage.BeforeCommit <-
                    fun _ ->
                        host.RepositoryStorage.BeforeCommit <- ignore

                        if deliverDuringWrite then
                            delivered.Value <- Task.Run<Result<unit, GraceError>>(fun () -> host.DeliverExpiry()).GetAwaiter().GetResult()

                        raise (TimeoutException "The delete was not written.")

                let! deleted = host.TryDeleteRepository()
                Assert.That(Result.isError deleted, Is.True, "The delete failed.")

                if not deliverDuringWrite then
                    let! answered = host.DeliverExpiry()
                    delivered.Value <- answered

                Assert.That(Result.isOk delivered.Value, Is.True, $"The delivery answered {delivered.Value}.")
                assertFinished host
            })

    /// A live Repository's overdue Reference expires, whether or not its root had been removed and restored, and so does
    /// one whose Repository's recovery deadline and retention have both passed.
    [<TestCase("live"); TestCase("live, restored root"); TestCase("hold over")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.NothingHoldsAnOverdueReference(scenario: string) =
        let logicalDeleteDays = if scenario = "hold over" then 0.0f else 30.0f

        withHost (ExpiryInterruptionHost(ReferenceType.Save, 0.0f, 5.0f, logicalDeleteDays)) (fun host ->
            task {
                if scenario = "live, restored root" then
                    do! interruptExpiry host "branch"
                    do! host.DeliverCreated()
                elif scenario = "hold over" then
                    do! host.DeleteRepository()

                host.Restart()
                let! delivered = host.DeliverExpiry()
                TestContext.Out.WriteLine $"LOGICAL expiry ({scenario}): {host.Operations}"
                Assert.That(Result.isOk delivered, Is.True, $"The delivery answered {delivered}.")
                assertFinished host
            })

    /// 1219R7, before the cutoff: the Repository's delete commits just before the check answers, so the Reference is kept.
    [<TestCase("Save"); TestCase("Checkpoint")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepositoryDeletedJustBeforeTheExpiryCheckHolds(referenceTypeName: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                host.BeforeExpiryCheck.Value <- Some(fun () -> host.DeleteRepository() :> Task)
                let! _ = host.DeliverExpiry()
                Assert.That(host.BeforeExpiryCheck.Value.IsNone, Is.True, "The delete committed just before the check.")
                assertHeld host
            })

    /// 1219R7, after the cutoff: the check answered "live", and the Repository's delete then commits before the
    /// ReferenceRoot is removed. The Reference was still readable, and it expires. When the delivery is interrupted after the
    /// removal, its replay finds the root absent and finishes, as 1219R4 says.
    [<TestCase("Save", ""); TestCase("Checkpoint", "")>]
    [<TestCase("Save", "root-reply"); TestCase("Checkpoint", "root-reply")>]
    [<TestCase("Save", "reclaim"); TestCase("Save", "branch"); TestCase("Save", "clear")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepositoryDeletedJustAfterTheExpiryCheckExpires(referenceTypeName: string, interruptedAt: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                let readableAtDelete = deleteAfterCheck host

                if interruptedAt <> "" then
                    do! interruptExpiry host interruptedAt

                let! delivered = host.DeliverExpiry()
                Assert.That(readableAtDelete.Value, Is.True, "The Reference was readable when the Repository's delete committed.")
                Assert.That(Result.isOk delivered, Is.True, $"The delivery answered {delivered}.")
                assertFinished host

                let! reclaimed = host.DeliverReclaim()
                Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                Assert.That(host.DirectoryVersionStored, Is.False, "The root was handed to reclaim.")
            })

    /// 1219R7 with 1219R4: a delivery's "live" answer covers that delivery alone. The Repository's delete commits after it,
    /// and the delivery is interrupted. The redelivery asks again, finds the root present and its DirectoryVersion intact,
    /// and keeps the Reference. The root is there because its removal never committed, or because accounting restored it.
    [<TestCase("Save", "root-remove", false)>]
    [<TestCase("Save", "root-remove", true)>]
    [<TestCase("Checkpoint", "root-remove", true)>]
    [<TestCase("Save", "root-reply", true)>]
    [<TestCase("Save", "clear", true)>]
    [<TestCase("Checkpoint", "root-reply", true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RedeliveryChecksAgainAndHoldsIntactContent(referenceTypeName: string, interruptedAt: string, restart: bool) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                let readableAtDelete = deleteAfterCheck host

                if interruptedAt = "root-remove" then
                    let! interrupted = host.DeliverExpiry interruptedAt
                    Assert.That(Result.isError interrupted, Is.True, "The delivery is interrupted before the root is removed.")

                    if restart then
                        host.Restart()
                else
                    do! interruptExpiry host interruptedAt
                    do! host.DeliverCreated()

                Assert.That(readableAtDelete.Value, Is.True, "The Reference was readable when the Repository's delete committed.")
                Assert.That(host.RootPresent, Is.True, "The redelivery finds the ReferenceRoot.")
                let! _ = host.DeliverExpiry()
                assertHeld host
            })

    /// Accounting schedules the expiry. One uninterrupted pass must reach its Reference once and remove the Reminder.
    [<TestCase("Save"); TestCase("Checkpoint")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.Issue1696ReferenceExpiryIsDeliveredOnce(referenceTypeName: string) =
        withOverdueReference (referenceTypeOf referenceTypeName) (fun host ->
            task {
                Assert.That(host.ExpiryReminder.IsSome, Is.True)
                let! delivered = host.DeliverExpiry()
                Assert.That(Result.isOk delivered, Is.True, $"Expiry returned {delivered}.")

                let calls = host.Operations.Split(", ")
                Assert.That(calls, Has.Exactly(1).EqualTo("Reference.ReceiveReminderAsync"))
                Assert.That(calls, Has.Exactly(1).EqualTo("Reminder.Remind"))
                Assert.That(calls, Has.Exactly(1).EqualTo("Reminder.DeleteIfUnchanged"))
                assertFinished host
            })

    /// Failures 16 and 19: every delivery reads the Repository once, and the next thing it does is remove the ReferenceRoot.
    /// The Repository's record doesn't change, and the expiry's Reminder is never rewritten.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EveryDeliveryReadsTheRepositoryOnceImmediatelyBeforeRemovingTheRoot() =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let repositoryWrites = host.RepositoryStorage.Writes
                let reminderWrites = host.ExpiryReminderStorage.Writes

                let assertDelivery (delivery: string) =
                    TestContext.Out.WriteLine $"LOGICAL {delivery} delivery: {host.Operations}"
                    let operations = host.Operations.Split(", ")

                    let repositoryCalls = operations |> Array.filter (fun operation -> operation.StartsWith "Repository.")

                    Assert.That(
                        repositoryCalls,
                        Is.EqualTo<string array> [| "Repository.GetExpiryHold" |],
                        $"The {delivery} delivery reads the Repository once."
                    )

                    Assert.That(
                        operations[Array.IndexOf(operations, "Repository.GetExpiryHold") + 1],
                        Is.EqualTo "root.EnsureAbsent",
                        $"The {delivery} delivery removes the root straight after the check."
                    )

                let! interrupted = host.DeliverExpiry "root-remove"
                Assert.That(Result.isError interrupted, Is.True, "The first delivery is interrupted.")
                assertDelivery "interrupted"
                host.Restart()

                let! delivered = host.DeliverExpiry()
                Assert.That(Result.isOk delivered, Is.True, $"The redelivery answered {delivered}.")
                assertDelivery "repeated"
                assertFinished host

                Assert.That(host.RepositoryStorage.Writes, Is.EqualTo repositoryWrites, "Nothing is written to the Repository.")
                Assert.That(host.ExpiryReminderStorage.Writes, Is.EqualTo reminderWrites, "The expiry's Reminder isn't rewritten.")
            })
