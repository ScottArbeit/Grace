namespace Grace.Server.Unit.Tests

// Ways a Save's or Checkpoint's expiry can go wrong when it is interrupted and its Repository is then deleted. This list
// was written before the tests below. It covers #1219 decisions 1219R3 and 1219O1.
//
//  1. Expiry removes the ReferenceRoot and is interrupted at a later step (the store's reply, the reclaim hand-off, the
//     Branch mark, or the state clear). The Repository is deleted. The replay leaves the Reference stored.
//  2. The interrupted delivery loses its Reminder, so no replay ever comes.
//  3. The replay clears the Reference but never hands its root to reclaim.
//  4. The replay answers Ok but leaves its Reminder stored, or changes the deleted Repository's record.
//  5. An overdue Reference whose expiry never began, and which was still readable when its Repository was deleted, is
//     erased by the same delivery (1219O1).
//  6. Something writes the ReferenceRoot back between the interruption and the replay. The replay then finds a root, so
//     nothing stored says the expiry had taken effect.
//  7. As 6, but the root's reclaim ran first. The Reference and its root look live while the DirectoryVersion is gone.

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
type ExpiryInterruptionHost(referenceType: ReferenceType) =

    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()
    let referenceId = Guid.NewGuid()
    let rootId = Guid.NewGuid()
    let sha256Hash = Sha256Hash "sha-expiry-interruption"
    let blake3Hash = Blake3Hash "b3-expiry-interruption"
    let metadata correlationId = EventMetadata.New correlationId "unit-test"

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
            Metadata = metadata "reference-created"
        }

    let referenceDocument = BranchDeleteCascadeStorage.storedDocument<ReferenceEvent> [ created ]

    // Retention of zero days makes the automatic expiry due as soon as accounting schedules it.
    let repositoryDocument =
        BranchDeleteCascadeStorage.storedDocument<RepositoryEvent>
            [
                {
                    Event =
                        RepositoryEventType.Created(
                            RepositoryName "expiry-interruption",
                            repositoryId,
                            ownerId,
                            organizationId,
                            ObjectStorageProvider.AzureBlobStorage
                        )
                    Metadata = metadata "repository-created"
                }
                { Event = RepositoryEventType.SaveDaysSet 0.0f; Metadata = metadata "save-days" }
                { Event = RepositoryEventType.CheckpointDaysSet 0.0f; Metadata = metadata "checkpoint-days" }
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

    /// The step whose next run fails, once: "root-reply", "reclaim", "branch" or "clear".
    let mutable interruptAt = String.Empty

    let interrupt step =
        if interruptAt = step then
            interruptAt <- String.Empty
            raise (TimeoutException $"Interrupted at {step}.")

    let partitionOf relationship =
        match ExactRelationshipKey.create relationship with
        | Ok key -> key.PartitionKey
        | Error error -> invalidArg (nameof relationship) error

    let store =
        { new IExactRelationshipStore with
            member _.EnsurePresentAsync(relationship, _) =
                Task.FromResult(
                    if edges.Add relationship then
                        ExactRelationshipWriteOutcome.Changed
                    else
                        ExactRelationshipWriteOutcome.AlreadyConverged
                )

            member _.EnsureAbsentAsync(relationship, _) =
                task {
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
                    Task.FromResult
                        {
                            Relationships =
                                edges
                                |> Seq.filter (fun relationship -> partitionOf relationship = partitionKey)
                                |> Seq.truncate (ExactRelationshipReadBound.value bound)
                                |> Seq.toArray
                            ContinuationToken = None
                        }

            member _.VerifyAsync(relationship, _) =
                Task.FromResult(
                    if edges.Contains relationship then
                        ExactRelationshipPresence.Present
                    else
                        ExactRelationshipPresence.Absent
                )
        }

    /// The Reference's state for one activation, whose clear can fail before it reaches storage.
    let referenceState () =
        let inner = referenceDocument.Activate()

        { new IPersistentState<List<ReferenceEvent>> with
            member _.State
                with get () = inner.State
                and set value = inner.State <- value

            member _.Etag = inner.Etag
            member _.RecordExists = inner.RecordExists
            member _.ReadStateAsync() = inner.ReadStateAsync()
            member _.WriteStateAsync() = inner.WriteStateAsync()

            member _.ClearStateAsync() =
                task {
                    interrupt "clear"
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

            (grain.OnActivateAsync CancellationToken.None)
                .GetAwaiter()
                .GetResult()

            let activation = grain, SimulatedGrainTurns($"{grainType}/{key:N}", TimeSpan.FromSeconds 5.0)
            activations[(grainType, key)] <- activation
            activation

    let branch =
        ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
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
                    box (ActorTestHarness.turnGated<IGatedReminderActor> turns (grainId "reminder" key) grain)
                elif grainInterface = typeof<IReferenceActor>
                     && key = referenceId then
                    let grain, turns = activation "reference" key (fun () -> Grace.Actors.Reference.ReferenceActor(referenceState (), store))
                    box (ActorTestHarness.turnGated<IGatedReferenceActor> turns (grainId "reference" key) grain)
                elif grainInterface = typeof<IRepositoryActor>
                     && key = repositoryId then
                    let grain, turns =
                        activation "repository" key (fun () -> Grace.Actors.Repository.RepositoryActor(repositoryDocument.Activate(), factory.Value))

                    box (ActorTestHarness.turnGated<IGatedRepositoryActor> turns (grainId "repository" key) grain)
                elif grainInterface = typeof<IDirectoryVersionActor>
                     && key = rootId then
                    let grain, turns =
                        activation "directoryversion" key (fun () ->
                            Grace.Actors.DirectoryVersion.DirectoryVersionActor(directoryVersionDocument.Activate(), store))

                    box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns (grainId "directoryversion" key) grain)
                elif grainInterface = typeof<IBranchActor>
                     && key = branchId then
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
            ExactRelationships = store
            EnsureAutomaticPhysicalDeletionReminder =
                fun _ _ correlationId _ ->
                    (reference ())
                        .EnsureAutomaticPhysicalDeletionReminderAsync correlationId
            EnsureDirectoryVersionManifest = fun _ _ _ _ -> failwith "The root has no files."
            ScheduleRootReclaim = fun _ _ _ _ _ _ -> failwith "Accounting found the Reference gone."
        }

    member _.GrainFactory = factory.Value
    member _.RootPresent = edges.Contains rootEdge
    member _.ReferenceStored = referenceDocument.Document.IsSome
    member _.DirectoryVersionStored = directoryVersionDocument.Document.IsSome
    member _.ExpiryReminder = storedReminder expiryReminderId
    member _.ReclaimReminder = storedReminder reclaimReminderId
    member _.RepositoryDocument = unbox<string> repositoryDocument.Document.Value

    /// Everything stored for this Reference's expiry: the Reference, its root edge, its root and both Reminders.
    member this.StoredFacts =
        serialize
            {|
                Reference = referenceDocument.Document |> Option.map string
                RootPresent = this.RootPresent
                DirectoryVersion =
                    directoryVersionDocument.Document
                    |> Option.map string
                ExpiryReminder = this.ExpiryReminder
                ReclaimReminder = this.ReclaimReminder
            |}

    /// Drops every activation, so each grain's next call starts from storage, as after a server restart.
    member _.Restart() = activations.Clear()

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

    /// Deletes the Repository through its actor, as the delete route does.
    member _.DeleteRepository() =
        task {
            let repository = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy repositoryId "delete"
            let! deleted = repository.Handle (RepositoryCommand.DeleteLogical(true, "test")) (metadata "repository-delete")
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

/// Tests #1219 decision 1219R3, that a retry finishes an expiry whose ReferenceRoot is already gone even after the
/// Repository was deleted, and separately decision 1219O1, that an overdue Reference still readable at that delete is kept.
[<NonParallelizable>]
type ReferenceExpiryInterruptionTests() =

    /// Runs `body` over a new host whose first accounting delivery stored the ReferenceRoot and an expiry due already.
    let withOverdueReference referenceType (body: ExpiryInterruptionHost -> Task<unit>) =
        let host = ExpiryInterruptionHost referenceType

        ActorTestHarness.withActorContext host.GrainFactory (fun () ->
            task {
                do! host.DeliverCreated()
                Assert.That(host.RootPresent, Is.True, "Accounting stored the ReferenceRoot.")
                Assert.That(host.ExpiryReminder.Value.ReminderTime, Is.LessThanOrEqualTo(getCurrentInstant ()), "The expiry is due.")
                host.Restart()
                do! body host
            })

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

    /// 1219R3: whichever step follows the root's removal is interrupted, a replay after the Repository's deletion clears the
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
        let referenceType =
            if referenceTypeName = "Save" then
                ReferenceType.Save
            else
                ReferenceType.Checkpoint

        withOverdueReference referenceType (fun host ->
            task {
                do! interruptExpiry host step
                do! host.DeleteRepository()
                let repositoryAtDelete = host.RepositoryDocument
                host.Restart()

                let! replayed = host.DeliverExpiry()

                Assert.Multiple (fun () ->
                    Assert.That(Result.isOk replayed, Is.True, $"The replay answered {replayed}.")
                    Assert.That(host.ReferenceStored, Is.False, "The replay clears the Reference.")
                    Assert.That(host.RootPresent, Is.False, "The ReferenceRoot stays gone.")
                    Assert.That(host.ExpiryReminder.IsNone, Is.True, "The finished Reminder is deleted.")
                    Assert.That(host.ReclaimReminder.IsSome, Is.True, "The root is handed to reclaim.")
                    Assert.That(host.RepositoryDocument, Is.EqualTo repositoryAtDelete, "The Repository's record is unchanged."))
            })

    /// 1219O1, apart from 1219R3: an overdue Reference whose expiry never began was readable when its Repository was
    /// deleted, so the delivery that follows keeps it, its root and its Reminder.
    [<TestCase("Save"); TestCase("Checkpoint")>]
    [<Category("ExpiryDecisionEvidence"); Explicit("Fails until 1219O1's expiry hold is implemented.")>]
    member _.OverdueReferenceStillReadableAtRepositoryDeletionIsKept(referenceTypeName: string) =
        let referenceType =
            if referenceTypeName = "Save" then
                ReferenceType.Save
            else
                ReferenceType.Checkpoint

        withOverdueReference referenceType (fun host ->
            task {
                do! host.DeleteRepository()
                host.Restart()
                let! _ = host.DeliverExpiry()

                Assert.Multiple (fun () ->
                    Assert.That(host.ReferenceStored, Is.True, "The Reference is kept.")
                    Assert.That(host.RootPresent, Is.True, "Its ReferenceRoot is kept.")
                    Assert.That(host.ExpiryReminder.IsSome, Is.True, "Its expiry Reminder is kept under the same ID."))
            })

    /// 1219R3's premise: once expiry removed the ReferenceRoot, a replay can tell that it began. An existing caller writes
    /// the root back while the Reference is still stored. "repair" is the diagnose and repair route, before the root's
    /// reclaim was requested. "redelivery-after-reclaim" is a redelivered Created event after reclaim erased the root.
    [<TestCase("repair"); TestCase("redelivery-after-reclaim")>]
    [<Category("ExpiryDecisionEvidence"); Explicit("Fails on main: accounting restores the root. Awaiting Scott's decision on 1219R3.")>]
    member _.ReplayFindsTheRootGoneAfterAnInterruptedExpiry(route: string) =
        withOverdueReference ReferenceType.Save (fun host ->
            task {
                let neverBegan = host.StoredFacts

                if route = "repair" then
                    do! interruptExpiry host "root-reply"
                    do! host.DiagnoseAndRepair()
                else
                    do! interruptExpiry host "branch"
                    let! reclaimed = host.DeliverReclaim()
                    Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                    Assert.That(host.DirectoryVersionStored, Is.False, "Reclaim erased the root DirectoryVersion.")

                do! host.DeliverCreated()
                do! host.DeleteRepository()
                host.Restart()

                let atReplay = host.StoredFacts
                let rootAtReplay = host.RootPresent
                let directoryVersionAtReplay = host.DirectoryVersionStored
                let! replayed = host.DeliverExpiry()

                TestContext.Out.WriteLine(
                    $"TRACE route={route} rootAtReplay={rootAtReplay} sameStoredFactsAsNeverBegan={(atReplay = neverBegan)} "
                    + $"directoryVersionAtReplay={directoryVersionAtReplay} replayOk={Result.isOk replayed} "
                    + $"referenceAfterReplay={host.ReferenceStored}"
                )

                Assert.That(rootAtReplay, Is.False, "The replay finds the ReferenceRoot gone, so it can tell the expiry began.")
            })
