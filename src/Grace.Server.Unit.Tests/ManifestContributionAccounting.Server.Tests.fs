namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.ManifestContributionAccounting
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.Reference
open Grace.Types.Reminder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

module CounterTypes = Grace.Types.RepositoryContentCounter
module CounterActor = Grace.Actors.RepositoryContentCounter
module DirectoryVersionActor = Grace.Actors.DirectoryVersion

/// Compose the production read and ordered writes with the fixture's persistence callbacks.
module ManifestAccountingFixture =
    /// A failed lookup happens before either effect, just as in the traversal.
    let ensureDirectoryVersionManifestWith verify applyContribution ensurePresent relationship cancellationToken =
        whenManifestAbsent (verify relationship cancellationToken) ExactRelationshipWriteOutcome.AlreadyConverged (fun () ->
            applyAndRecordManifest applyContribution ensurePresent relationship cancellationToken)

open ManifestAccountingFixture

/// A Branch grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedBranchActor =
    inherit IBranchActor
    inherit Orleans.IGrainBase

/// Reclaim effects recorded by `batchedReclaim`, counted overall and for the current delivery, and logged in order.
type BatchedReclaim =
    {
        Dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies
        ScheduleChild: ParentChildRelationship -> Task
        Released: Dictionary<ExactRelationship, int>
        Confirmed: Dictionary<ExactRelationship, int>
        Scheduled: Dictionary<DirectoryVersionId, int>
        Pass: Dictionary<string, int>
        /// Every edge read, removal, release, confirmation and hand-off in order, with the edge it was for.
        Log: ResizeArray<string * ExactRelationship>
    }

/// One delivery of a reclaim reminder: what it answered and the logical I/O it made.
type ReclaimDelivery = { Disposition: string; Counts: Dictionary<string, int> }

/// Covers the narrow Reference-created manifest contribution tracer without starting Aspire resources.
[<Parallelizable(ParallelScope.All)>]
type ManifestContributionAccountingServerTests() =

    let ownerId = Guid.Parse("11111111-7290-4000-8000-111111111111")
    let organizationId = Guid.Parse("22222222-7290-4000-8000-222222222222")
    let repositoryId = Guid.Parse("33333333-7290-4000-8000-333333333333")
    let branchId = Guid.Parse("44444444-7290-4000-8000-444444444444")
    let referenceId = Guid.Parse("55555555-7290-4000-8000-555555555555")
    let eventDirectoryVersionId = Guid.Parse("66666666-7290-4000-8000-666666666666")
    let currentDirectoryVersionId = Guid.Parse("77777777-7290-4000-8000-777777777777")
    let storagePoolId = StoragePoolId "mca-tracer-pool"
    let fileContentHash = FileContentHash(String.replicate 64 "b")
    let contentBlockAddress = ContentBlockAddress(String.replicate 64 "c")

    let finalizedManifest =
        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId "fixed-v1",
                fileContentHash,
                4L,
                storagePoolId,
                [
                    ContentBlock.Create(contentBlockAddress, 0L, 4L)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    let manifestAddress = finalizedManifest.ManifestAddress

    /// Builds one manifest-backed direct file for current DirectoryVersion state.
    let manifestBackedFile () =
        let file = FileVersion.CreateWithHashes (RelativePath "tracer.bin") (Sha256Hash "sha-tracer") (Blake3Hash fileContentHash) "" true 4L
        file.ContentReference <- FileContentReference.FileManifest finalizedManifest
        file, finalizedManifest

    /// Builds one current root DirectoryVersion actor snapshot.
    let currentDirectoryVersionDto () =
        let file, _ = manifestBackedFile ()
        let files = List<FileVersion>()
        files.Add(file)

        {
            DirectoryVersion =
                DirectoryVersion.CreateWithHashes
                    currentDirectoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    (RelativePath ".")
                    (Sha256Hash "sha-current")
                    (Blake3Hash "b3-current")
                    (List<DirectoryVersionId>())
                    files
                    4L
            RecursiveSize = 4L
            DeletedAt = None
            DeleteReason = String.Empty
            HashesValidated = true
        }

    /// Builds one current DirectoryVersion actor snapshot for a nested traversal witness.
    let nestedDirectoryVersionDto directoryVersionId relativePath directories files =
        {
            DirectoryVersion =
                DirectoryVersion.CreateWithHashes
                    directoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    relativePath
                    (Sha256Hash $"sha-{directoryVersionId:N}")
                    (Blake3Hash $"b3-{directoryVersionId:N}")
                    directories
                    files
                    4L
            RecursiveSize = 4L
            DeletedAt = None
            DeleteReason = String.Empty
            HashesValidated = true
        }

    /// Builds a stale delivery whose DirectoryVersionId differs from the durable Reference actor state.
    let staleCreatedEvent referenceType =
        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    eventDirectoryVersionId,
                    Sha256Hash "sha-event",
                    Blake3Hash "b3-event",
                    referenceType,
                    ReferenceText "tracer",
                    [],
                    System.Text.Json.Serialization.Skippable.Skip
                )
            Metadata = EventMetadata.New "mca-tracer" "unit-test"
        }

    /// Provides a minimal exact store that records Reference-root mutations.
    let recordingStore (writes: ResizeArray<ExactRelationship>) (effectOrder: ResizeArray<string>) =
        { new IExactRelationshipStore with
            member _.EnsurePresentAsync(relationship, _) =
                effectOrder.Add("exact-root")
                writes.Add(relationship)
                Task.FromResult ExactRelationshipWriteOutcome.Changed

            member _.EnsureAbsentAsync(_, _) = Task.FromResult ExactRelationshipWriteOutcome.AlreadyConverged

            member _.EnumerateAsync(_, _, _, _) = Task.FromResult { Relationships = Array.empty; ContinuationToken = None }

            member _.VerifyAsync(_, _) = Task.FromResult ExactRelationshipPresence.Absent
        }

    /// A Checkpoint whose root is the current DirectoryVersion, as its actor answers while it is retained.
    let liveCheckpoint () =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = currentDirectoryVersionId
            ReferenceType = ReferenceType.Checkpoint
            UpdatedAt = Some(getCurrentInstant ())
        }

    /// The Created event the live Checkpoint published, naming its own root.
    let checkpointCreatedEvent () =
        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    currentDirectoryVersionId,
                    Sha256Hash "sha-current",
                    Blake3Hash "b3-current",
                    ReferenceType.Checkpoint,
                    ReferenceText "late-root",
                    [],
                    System.Text.Json.Serialization.Skippable.Skip
                )
            Metadata = EventMetadata.New "late-root" "unit-test"
        }

    /// The Checkpoint's Reference-root edge.
    let checkpointRootEdge =
        ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

    /// Wires accounting to an in-memory edge set and a Checkpoint whose actor answers live or physically deleted (the
    /// default state) by the 1-based number of the Reference read, counted across deliveries. Every effect is recorded
    /// in order. `failOnce` names one step that fails once: "after-root-write" stores the root edge and then loses the
    /// reply, "recheck-read" fails the first Reference read after the root edge was written, and "reclaim-request" fails
    /// the first reclaim request before it is stored.
    let lateRootAccounting (edges: HashSet<ExactRelationship>) (isLive: int -> bool) (failOnce: string) =
        let effects = ResizeArray<string>()
        let reads = ref 0
        let failed = ref false
        let rootWritten = ref false

        let failStep step =
            if step = failOnce && not failed.Value then
                failed.Value <- true
                raise (TimeoutException $"{step} failed")

        let store =
            { new IExactRelationshipStore with
                member _.EnsurePresentAsync(relationship, _) =
                    effects.Add(
                        match relationship with
                        | ExactRelationship.ReferenceRoot _ -> "root-write"
                        | _ -> "edge-write"
                    )

                    edges.Add relationship |> ignore

                    match relationship with
                    | ExactRelationship.ReferenceRoot _ ->
                        rootWritten.Value <- true
                        failStep "after-root-write"
                    | _ -> ()

                    Task.FromResult ExactRelationshipWriteOutcome.Changed

                member _.EnsureAbsentAsync(relationship, _) =
                    effects.Add "root-delete"
                    edges.Remove relationship |> ignore
                    Task.FromResult ExactRelationshipWriteOutcome.Changed

                member _.EnumerateAsync(_, _, _, _) = Task.FromResult { Relationships = Array.empty; ContinuationToken = None }

                member _.VerifyAsync(relationship, _) =
                    match relationship with
                    | ExactRelationship.DirectoryVersionManifest _ -> failStep "manifest-read"
                    | _ -> ()

                    effects.Add "edge-read"

                    Task.FromResult(
                        if edges.Contains relationship then
                            ExactRelationshipPresence.Present
                        else
                            ExactRelationshipPresence.Absent
                    )
            }

        let reclaims = ResizeArray<struct (RepositoryId * ReferenceId * DirectoryVersionId * OwnerId * OrganizationId)>()

        let dependencies: ManifestContributionAccountingDependencies =
            {
                GetReference =
                    fun _ _ _ ->
                        effects.Add "reference-read"
                        if rootWritten.Value then failStep "recheck-read"
                        reads.Value <- reads.Value + 1

                        Task.FromResult(if isLive reads.Value then liveCheckpoint () else ReferenceDto.Default)
                GetDirectoryVersion =
                    fun _ _ _ ->
                        effects.Add "directory-read"
                        Task.FromResult(currentDirectoryVersionDto ())
                BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                ExactRelationships = store
                EnsureAutomaticPhysicalDeletionReminder =
                    fun _ _ _ _ ->
                        effects.Add "expiry-reminder"
                        Task.CompletedTask
                EnsureDirectoryVersionManifest =
                    fun _ _ _ _ ->
                        effects.Add "manifest"
                        Task.CompletedTask
                ScheduleRootReclaim =
                    fun reclaimRepositoryId reclaimReferenceId rootDirectoryVersionId reclaimOwnerId reclaimOrganizationId _ ->
                        failStep "reclaim-request"
                        effects.Add "reclaim-request"
                        reclaims.Add(struct (reclaimRepositoryId, reclaimReferenceId, rootDirectoryVersionId, reclaimOwnerId, reclaimOrganizationId))
                        Task.CompletedTask
            }

        dependencies, effects, reclaims

    /// The one reclaim the Checkpoint's root needs, under the identity of the existing root reclaim reminder.
    let expectedCheckpointReclaim = struct (repositoryId, referenceId, currentDirectoryVersionId, ownerId, organizationId)

    /// The effects a delivery made before its first DirectoryVersion read, or all of them when it read none.
    let effectsBeforeTraversal (effects: ResizeArray<string>) =
        effects
        |> Seq.takeWhile (fun effect -> effect <> "directory-read")
        |> Seq.toArray

    /// Names the exact manifest relationship the current DirectoryVersion holds.
    let currentManifestRelationship: DirectoryVersionManifestRelationship =
        { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = currentDirectoryVersionId }

    /// Stands in for Redis after it lost every recent result and refuses new ones.
    let emptyRecentResults =
        { new IRepositoryCounterRecentResult with
            member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None
            member _.TrySetAsync(_, _, _, _, _) = Task.FromResult false
        }

    /// Applies one counter command the way the save and release paths decide it, returning the next stored state.
    let applyToCounter (counter: CounterTypes.RepositoryContentCounterDto) command =
        match CounterActor.decideCommand [] counter command (EventMetadata.New "counter-fixture" "unit-test") with
        | Ok decision -> decision.Counter
        | Error error -> failwith error.Error

    /// Adds one holder of the tracer manifest to a stored counter.
    let addHolder counter operationId =
        applyToCounter counter (CounterTypes.RepositoryContentCounterCommand.AddReference(operationId, repositoryId, storagePoolId, manifestAddress, 4L))

    /// Releases one holder of the tracer manifest without confirming it.
    let releaseHolder counter operationId =
        applyToCounter counter (CounterTypes.RepositoryContentCounterCommand.RemoveReference(operationId, repositoryId, storagePoolId, manifestAddress))

    /// Wires physical deletion to an in-memory counter driven by the real counter functions with no Redis result, and to
    /// an in-memory edge set. `loseStep` names one step that fails once: "before-remove-write" fails the counter's write,
    /// and "remove", "edge-removal", or "confirm" commit their effect and then lose the response.
    let counterBackedDeletion
        (counter: CounterTypes.RepositoryContentCounterDto ref)
        (present: HashSet<ExactRelationship>)
        (loseStep: string)
        : DirectoryVersionActor.PhysicalDeletionDependencies
        =
        let lost = ref false

        let loseOnce step =
            if step = loseStep && not lost.Value then
                lost.Value <- true
                raise (TimeoutException $"{step} response lost")

        let persist (snapshot: CounterTypes.RepositoryContentCounterDto) =
            loseOnce "before-remove-write"
            counter.Value <- snapshot
            Task.CompletedTask

        {
            EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
            Verify =
                fun relationship _ ->
                    Task.FromResult(
                        if present.Contains relationship then
                            ExactRelationshipPresence.Present
                        else
                            ExactRelationshipPresence.Absent
                    )
            EnsureAbsent =
                fun relationship _ ->
                    task {
                        let changed = present.Remove relationship
                        loseOnce "edge-removal"

                        return
                            if changed then
                                ExactRelationshipWriteOutcome.Changed
                            else
                                ExactRelationshipWriteOutcome.AlreadyConverged
                    }
            ReleaseManifest =
                fun relationship _ metadata cancellationToken ->
                    task {
                        let command =
                            CounterTypes.RepositoryContentCounterCommand.RemoveReference(
                                DirectoryVersionActor.manifestReleaseOperationId relationship,
                                relationship.RepositoryId,
                                relationship.StoragePoolId,
                                relationship.ManifestAddress
                            )

                        match! CounterActor.handleTrackedRemoval emptyRecentResults persist None counter.Value command metadata cancellationToken with
                        | Error error -> return failwith error.Error
                        | Ok (CounterTypes.RepositoryContentCounterRemoval.AtCapacity _) -> return DirectoryVersionActor.CounterAtCapacity
                        | Ok (CounterTypes.RepositoryContentCounterRemoval.Removed _) ->
                            loseOnce "remove"
                            return DirectoryVersionActor.Released
                    }
            BatchLimit = 100
            ConfirmManifestRelease =
                fun relationship metadata _ ->
                    task {
                        match!
                            CounterActor.completeRelationshipChange
                                persist
                                None
                                counter.Value
                                (DirectoryVersionActor.manifestReleaseOperationId relationship)
                                metadata
                            with
                        | Error error -> failwith error.Error
                        | Ok _ -> loseOnce "confirm"
                    }
                    :> Task
        }

    /// Builds reclaim dependencies over an in-memory edge set, recording every effect in order. Manifest releases always
    /// succeed; `incoming` is what the DirectoryVersion's incoming partition holds.
    let recordingReclaim (present: HashSet<ExactRelationship>) (incoming: ExactRelationship array) (calls: ResizeArray<string>) =
        let dependencies: DirectoryVersionActor.PhysicalDeletionDependencies =
            {
                EnumerateIncoming =
                    fun _ _ _ ->
                        calls.Add "check-incoming"
                        Task.FromResult incoming
                Verify =
                    fun relationship _ ->
                        Task.FromResult(
                            if present.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                EnsureAbsent =
                    fun relationship _ ->
                        calls.Add $"remove:{getDiscriminatedUnionCaseName relationship}"
                        present.Remove relationship |> ignore
                        Task.FromResult ExactRelationshipWriteOutcome.Changed
                ReleaseManifest =
                    fun _ _ _ _ ->
                        calls.Add "release"
                        Task.FromResult DirectoryVersionActor.Released
                BatchLimit = 100
                ConfirmManifestRelease =
                    fun _ _ _ ->
                        calls.Add "confirm"
                        Task.CompletedTask
            }

        let condemn () =
            calls.Add "condemn"
            Task.CompletedTask

        let scheduleChild (relationship: ParentChildRelationship) =
            calls.Add $"schedule-child:{relationship.ChildDirectoryVersionId}"
            Task.CompletedTask

        dependencies, condemn, scheduleChild

    /// A finalized manifest whose content hash and only block are numbered `index`, so every file has its own manifest.
    let numberedManifest (index: int) =
        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId "fixed-v1",
                FileContentHash(index.ToString("x64")),
                4L,
                storagePoolId,
                [
                    ContentBlock.Create(ContentBlockAddress((index + 0x100000).ToString("x64")), 0L, 4L)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// A DirectoryVersion with `fileCount` manifest-backed files and `childCount` child directories, and the outgoing
    /// edges it holds: each file's manifest edge first, then each child link, the order reclaim walks them.
    let wideDirectoryVersion fileCount childCount =
        let files = List<FileVersion>()
        let children = List<DirectoryVersionId>()
        let edges = ResizeArray<ExactRelationship>()

        for index in 1..fileCount do
            let manifest = numberedManifest index

            let file =
                FileVersion.CreateWithHashes (RelativePath $"file-{index}.bin") (Sha256Hash $"sha-{index}") (Blake3Hash(index.ToString("x64"))) "" true 4L

            file.ContentReference <- FileContentReference.FileManifest manifest
            files.Add file

            edges.Add(
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = currentDirectoryVersionId
                    }
            )

        for index in 1..childCount do
            let childId = Guid($"{index:D8}-7a7a-4000-8000-7a7a7a7a7a7a")
            children.Add childId

            edges.Add(
                ExactRelationship.ParentChild
                    { RepositoryId = repositoryId; ParentDirectoryVersionId = currentDirectoryVersionId; ChildDirectoryVersionId = childId }
            )

        nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") children files, edges

    /// The physical-deletion reminder a reclaim hand-off delivers to one DirectoryVersion.
    let reclaimReminder (directoryVersionId: DirectoryVersionId) correlationId =
        ReminderDto.CreateWithId
            (Guid.NewGuid())
            Grace.Actors.Constants.ActorName.DirectoryVersion
            $"directoryversion/{directoryVersionId:N}"
            ownerId
            organizationId
            repositoryId
            ReminderTypes.PhysicalDeletion
            (getCurrentInstant ())
            (ReminderState.DirectoryVersionPhysicalDeletion(
                { DeleteReason = "unit-test"; CorrelationId = correlationId; ReclaimPosition = 0 }: Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
            ))
            correlationId

    /// Wires reclaim to an in-memory edge set with a batch limit, counting per delivery the edge reads, removals,
    /// releases, confirmations and child hand-offs, and logging them in order. `failOnce` names one effect that fails
    /// once, after it took effect, the `failAt`th time it happens: "edge-read", "edge-delete", "release", "confirm" or
    /// "schedule-child".
    let batchedReclaim (present: HashSet<ExactRelationship>) batchLimit (failOnce: string) (failAt: int) =
        let released = Dictionary<ExactRelationship, int>()
        let confirmed = Dictionary<ExactRelationship, int>()
        let scheduled = Dictionary<DirectoryVersionId, int>()
        let pass = Dictionary<string, int>()
        let seen = Dictionary<string, int>()
        let log = ResizeArray<string * ExactRelationship>()
        let failed = ref false

        let bump (counts: Dictionary<'K, int>) key =
            counts[key] <- (match counts.TryGetValue key with
                            | true, value -> value
                            | _ -> 0)
                           + 1

        let effect name relationship =
            bump pass name
            bump seen name
            log.Add((name, relationship))

            if name = failOnce
               && seen[name] = failAt
               && not failed.Value then
                failed.Value <- true
                raise (TimeoutException $"{name} reply lost")

        let dependencies: DirectoryVersionActor.PhysicalDeletionDependencies =
            {
                EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
                Verify =
                    fun relationship _ ->
                        let presence =
                            if present.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent

                        effect "edge-read" relationship
                        Task.FromResult presence
                EnsureAbsent =
                    fun relationship _ ->
                        present.Remove relationship |> ignore
                        effect "edge-delete" relationship
                        Task.FromResult ExactRelationshipWriteOutcome.Changed
                ReleaseManifest =
                    fun relationship _ _ _ ->
                        let edge = ExactRelationship.DirectoryVersionManifest relationship
                        bump released edge
                        effect "release" edge
                        Task.FromResult DirectoryVersionActor.Released
                BatchLimit = batchLimit
                ConfirmManifestRelease =
                    fun relationship _ _ ->
                        let edge = ExactRelationship.DirectoryVersionManifest relationship
                        bump confirmed edge
                        effect "confirm" edge
                        Task.CompletedTask
            }

        let scheduleChild (relationship: ParentChildRelationship) =
            bump scheduled relationship.ChildDirectoryVersionId
            effect "schedule-child" (ExactRelationship.ParentChild relationship)
            Task.CompletedTask

        {
            Dependencies = dependencies
            ScheduleChild = scheduleChild
            Released = released
            Confirmed = confirmed
            Scheduled = scheduled
            Pass = pass
            Log = log
        }

    /// How many confirmations and child hand-offs were made again for an item that already had one.
    let repeatedEffects (reclaim: BatchedReclaim) =
        (reclaim.Confirmed.Values
         |> Seq.sumBy (fun count -> count - 1))
        + (reclaim.Scheduled.Values
           |> Seq.sumBy (fun count -> count - 1))

    /// A delivery's count of an effect, zero when it didn't happen.
    let deliveryCount (delivery: ReclaimDelivery) name =
        match delivery.Counts.TryGetValue name with
        | true, value -> value
        | _ -> 0

    /// The position a DirectoryVersion reclaim reminder holds.
    let savedPosition (reminder: ReminderDto) =
        match reminder.State with
        | ReminderState.DirectoryVersionPhysicalDeletion state -> state.ReclaimPosition
        | other -> failwith $"Not a DirectoryVersion reclaim reminder: {other}."

    /// A reminder as a Server reads it back after a restart: saved and loaded through its stored JSON.
    let afterRestart (reminder: ReminderDto) =
        let wrapper = ReminderWrapper()
        wrapper.Reminder <- reminder

        (Text.Json.JsonSerializer.Deserialize<ReminderWrapper>(
            Text.Json.JsonSerializer.Serialize(wrapper, Constants.JsonSerializerOptions),
            Constants.JsonSerializerOptions
        ))
            .Reminder

    /// Delivers a reclaim reminder as the Reminder grain does until the DirectoryVersion clears: each delivery reclaims
    /// from the reminder's saved position, and a delivery that hasn't finished answers the DirectoryVersion's retryable
    /// error, which the Reminder turns into its deferral. A delivery that throws saves nothing and is delivered again.
    /// `beforeDelivery` runs before each delivery with its 0-based number; `restart` reads the reminder back through
    /// storage after every deferral, as a restarted Server does.
    let deliverReclaimUntilClear (reclaim: BatchedReclaim) (dto: DirectoryVersionDto) (restart: bool) (beforeDelivery: int -> unit) =
        task {
            let metadata = EventMetadata.New "reclaim-batched" "unit-test"
            let condemned = { dto with DeletedAt = Some(getCurrentInstant ()) }
            let deliveries = ResizeArray<ReclaimDelivery>()
            let mutable reminder = reclaimReminder currentDirectoryVersionId "reclaim-batched"
            let mutable isCondemned = false
            let mutable finished = false

            while not finished && deliveries.Count < 200 do
                beforeDelivery deliveries.Count
                reclaim.Pass.Clear()

                try
                    let! outcome =
                        DirectoryVersionActor.reclaimWith
                            reclaim.Dependencies
                            false
                            (fun () ->
                                isCondemned <- true
                                Task.CompletedTask)
                            reclaim.ScheduleChild
                            (if isCondemned then condemned else dto)
                            metadata
                            (savedPosition reminder)
                            CancellationToken.None

                    deliveries.Add { Disposition = getDiscriminatedUnionCaseName outcome.Disposition; Counts = Dictionary(reclaim.Pass) }

                    match outcome.Disposition with
                    | DirectoryVersionActor.PhysicalDeletionDisposition.ReadyToClear -> finished <- true
                    | DirectoryVersionActor.PhysicalDeletionDisposition.BlockedByIncomingRelationship -> failwith "Nothing reaches this DirectoryVersion."
                    | _ ->
                        let answer = Error(DirectoryVersionActor.reclaimError outcome metadata.CorrelationId)
                        let deferred = Grace.Actors.Reminder.deferredReminder reminder answer
                        reminder <- if restart then afterRestart deferred else deferred
                with
                | :? TimeoutException -> deliveries.Add { Disposition = "Interrupted"; Counts = Dictionary(reclaim.Pass) }

            Assert.That(finished, Is.True, "The reclaim clears.")
            return deliveries
        }

    /// Asserts the bound every delivery keeps: at most the limit of edge reads, removals, releases, and confirmations
    /// and hand-offs together.
    let assertEachDeliveryWithinTheLimit (deliveries: ResizeArray<ReclaimDelivery>) =
        let limit = DirectoryVersionActor.DefaultReclaimBatchSize

        for delivery in deliveries do
            Assert.That(deliveryCount delivery "edge-read", Is.LessThanOrEqualTo limit, "A delivery reads at most the limit of edges.")
            Assert.That(deliveryCount delivery "edge-delete", Is.LessThanOrEqualTo limit, "A delivery removes at most the limit of edges.")
            Assert.That(deliveryCount delivery "release", Is.LessThanOrEqualTo limit, "A delivery releases at most the limit of manifests.")

            Assert.That(
                deliveryCount delivery "confirm"
                + deliveryCount delivery "schedule-child",
                Is.LessThanOrEqualTo limit,
                "A delivery makes at most the limit of confirmations and hand-offs."
            )

    /// Asserts no follow-up was lost: every manifest edge's last removal is followed by its confirmation, every child
    /// link's by its hand-off, and every child, its link written or not, is handed its reclaim. The interruption tests
    /// call this hundreds of times over hundreds of edges, so it indexes the log once and formats an edge, which is slow,
    /// only for a failure.
    let assertEveryFollowUpAfterItsRemoval (reclaim: BatchedReclaim) (edges: ResizeArray<ExactRelationship>) =
        let lastIndexes = Dictionary<struct (string * ExactRelationship), int>()

        for index in 0 .. reclaim.Log.Count - 1 do
            let name, relationship = reclaim.Log[index]
            lastIndexes[struct (name, relationship)] <- index

        let lastIndex name edge =
            match lastIndexes.TryGetValue(struct (name, edge)) with
            | true, index -> index
            | _ -> -1

        for edge in edges do
            let followUp =
                match edge with
                | ExactRelationship.DirectoryVersionManifest _ -> "confirm"
                | _ -> "schedule-child"

            let last = lastIndex followUp edge
            if last < 0 then Assert.Fail($"{edge} gets its {followUp}.")

            if last <= lastIndex "edge-delete" edge then
                Assert.Fail($"{edge}'s {followUp} follows its last removal.")

    /// An in-memory exact relationship store that answers each partition from its edges, as the Cosmos store does.
    let inMemoryExactStore (present: HashSet<ExactRelationship>) =
        let partitionOf relationship =
            match ExactRelationshipKey.create relationship with
            | Ok key -> key.PartitionKey
            | Error error -> invalidArg (nameof relationship) error

        { new IExactRelationshipStore with
            member _.EnsurePresentAsync(relationship, _) =
                Task.FromResult(
                    if present.Add relationship then
                        ExactRelationshipWriteOutcome.Changed
                    else
                        ExactRelationshipWriteOutcome.AlreadyConverged
                )

            member _.EnsureAbsentAsync(relationship, _) =
                Task.FromResult(
                    if present.Remove relationship then
                        ExactRelationshipWriteOutcome.Changed
                    else
                        ExactRelationshipWriteOutcome.AlreadyConverged
                )

            member _.EnumerateAsync(partition, bound, _, _) =
                match ExactRelationshipKey.createPartitionKey partition with
                | Error error -> Task.FromException<ExactRelationshipPage>(ArgumentException error)
                | Ok partitionKey ->
                    let relationships =
                        present
                        |> Seq.filter (fun relationship -> partitionOf relationship = partitionKey)
                        |> Seq.truncate (ExactRelationshipReadBound.value bound)
                        |> Seq.toArray

                    Task.FromResult { Relationships = relationships; ContinuationToken = None }

            member _.VerifyAsync(relationship, _) =
                Task.FromResult(
                    if present.Contains relationship then
                        ExactRelationshipPresence.Present
                    else
                        ExactRelationshipPresence.Absent
                )
        }

    /// A stored DirectoryVersion grain document holding the given events.
    let directoryVersionDocument (events: DirectoryVersionEvent list) =
        let document =
            StoredGrainDocument<List<DirectoryVersionEvent>>(
                (fun events -> box (List<DirectoryVersionEvent>(events))),
                (fun stored -> List<DirectoryVersionEvent>(unbox<List<DirectoryVersionEvent>> stored)),
                (fun () -> List<DirectoryVersionEvent>())
            )

        if not events.IsEmpty then
            document.Document <- Some(box (List<DirectoryVersionEvent>(events)))

        document

    /// The events a stored DirectoryVersion document holds, or none when it was cleared.
    let storedDirectoryVersionEvents (document: StoredGrainDocument<List<DirectoryVersionEvent>>) =
        match document.Document with
        | Some stored ->
            unbox<List<DirectoryVersionEvent>> stored
            |> Seq.toList
        | None -> []

    /// A stored Reference grain document holding the given events.
    let referenceDocument (events: ReferenceEvent list) =
        let document =
            StoredGrainDocument<List<ReferenceEvent>>(
                (fun events -> box (List<ReferenceEvent>(events))),
                (fun stored -> List<ReferenceEvent>(unbox<List<ReferenceEvent>> stored)),
                (fun () -> List<ReferenceEvent>())
            )

        if not events.IsEmpty then
            document.Document <- Some(box (List<ReferenceEvent>(events)))

        document

    /// Calls a grain method on `target`, unwrapping reflection's invocation exception.
    let invokeOn (target: obj) (methodInfo: System.Reflection.MethodInfo) (arguments: obj array) =
        try
            methodInfo.Invoke(target, arguments)
        with
        | :? System.Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException

    /// A manifest contribution workflow that accepts every start.
    let acceptingWorkflow correlationId =
        ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (fun methodInfo _ ->
            match methodInfo.Name with
            | "Start" ->
                box (
                    Task.FromResult<GraceResult<Grace.Types.ManifestContributionWorkflow.ManifestContributionWorkflowDecision>>(
                        Ok(
                            GraceReturnValue.Create
                                Unchecked.defaultof<Grace.Types.ManifestContributionWorkflow.ManifestContributionWorkflowDecision>
                                correlationId
                        )
                    )
                )
            | name -> failwith $"Unexpected workflow call {name}.")

    /// The incoming partition of the current root DirectoryVersion, which its Reference-root edges live in.
    let incomingRootPartition = ExactRelationshipPartition.IncomingDirectoryVersion(repositoryId, currentDirectoryVersionId)

    /// Creates a read bound for one Cosmos store enumeration.
    let readBound maximumCount =
        match ExactRelationshipReadBound.create maximumCount with
        | Ok bound -> bound
        | Error error -> invalidOp error

    /// The canonical key of the edge from one Reference to the current root.
    let cosmosRowKey holder =
        match
            ExactRelationshipKey.create
                (ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = holder })
            with
        | Ok key -> key
        | Error error -> invalidOp error

    /// One query row as the Cosmos SDK hands it to the store: the projected JSON, deserialized with Grace's options.
    let cosmosQueryRow (json: string) =
        Text.Json.JsonSerializer.Deserialize<ExactRelationshipDocument>(json, Constants.JsonSerializerOptions)
        |> box

    /// Verifies Cosmos writes carry its required lowercase id and the existing partition-key property.
    [<Test>]
    member _.ExactRelationshipWriteDocumentUsesCosmosPropertyNames() =
        let document = createExactRelationshipWriteDocument "relationship-id" "relationship-partition"

        Assert.That(document.Keys, Does.Contain("id"))
        Assert.That(document.Keys, Does.Not.Contain("Id"))
        Assert.That(document["id"], Is.EqualTo("relationship-id"))
        Assert.That(document["PartitionKey"], Is.EqualTo("relationship-partition"))
        Assert.That(document["PartitionKey2"], Is.EqualTo("ExactRelationship"))
        Assert.That(document["PartitionKey3"], Is.EqualTo("relationship-id"))

    /// Verifies duplicate subscriber delivery converges through the same exact identities for every ReferenceType.
    [<Test>]
    member _.ReferenceCreatedDuplicateConvergenceIsReferenceTypeNeutral() =
        task {
            let referenceTypes =
                [
                    ReferenceType.Promotion
                    ReferenceType.Commit
                    ReferenceType.Checkpoint
                    ReferenceType.Save
                    ReferenceType.Tag
                    ReferenceType.External
                    ReferenceType.Rebase
                ]

            for referenceType in referenceTypes do
                let storedRelationships = HashSet<ExactRelationship>()
                let mutable lifecycleCount = 0
                let mutable contributionCount = 0

                let store =
                    { new IExactRelationshipStore with
                        member _.EnsurePresentAsync(relationship, _) =
                            Task.FromResult(
                                if storedRelationships.Add relationship then
                                    ExactRelationshipWriteOutcome.Changed
                                else
                                    ExactRelationshipWriteOutcome.AlreadyConverged
                            )

                        member _.EnsureAbsentAsync(relationship, _) =
                            Task.FromResult(
                                if storedRelationships.Remove relationship then
                                    ExactRelationshipWriteOutcome.Changed
                                else
                                    ExactRelationshipWriteOutcome.AlreadyConverged
                            )

                        member _.EnumerateAsync(_, _, _, _) = Task.FromResult { Relationships = storedRelationships |> Seq.toArray; ContinuationToken = None }

                        member _.VerifyAsync(relationship, _) =
                            Task.FromResult(
                                if storedRelationships.Contains relationship then
                                    ExactRelationshipPresence.Present
                                else
                                    ExactRelationshipPresence.Absent
                            )
                    }

                let dependencies: ManifestContributionAccountingDependencies =
                    {
                        ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                        BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                        AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                        GetReference =
                            fun _ _ _ ->
                                Task.FromResult
                                    { ReferenceDto.Default with
                                        ReferenceId = referenceId
                                        RepositoryId = repositoryId
                                        DirectoryId = currentDirectoryVersionId
                                        ReferenceType = referenceType
                                        UpdatedAt = Some(getCurrentInstant ())
                                    }
                        GetDirectoryVersion = fun _ _ _ -> Task.FromResult(currentDirectoryVersionDto ())
                        ExactRelationships = store
                        EnsureAutomaticPhysicalDeletionReminder =
                            fun _ _ _ _ ->
                                lifecycleCount <- lifecycleCount + 1
                                Task.CompletedTask
                        EnsureDirectoryVersionManifest =
                            fun relationship _ _ cancellationToken ->
                                ensureDirectoryVersionManifestWith
                                    (fun exactRelationship cancellationToken -> store.VerifyAsync(exactRelationship, cancellationToken))
                                    (fun () ->
                                        contributionCount <- contributionCount + 1
                                        Task.CompletedTask)
                                    (fun exactRelationship cancellationToken -> store.EnsurePresentAsync(exactRelationship, cancellationToken))
                                    (ExactRelationship.DirectoryVersionManifest relationship)
                                    cancellationToken
                    }

                let delivery = staleCreatedEvent referenceType
                do! handleReferenceCreatedWith dependencies CancellationToken.None delivery
                do! handleReferenceCreatedWith dependencies CancellationToken.None delivery

                Assert.That(lifecycleCount, Is.EqualTo(2), $"Expected {referenceType} lifecycle convergence on each idempotent delivery.")
                Assert.That(contributionCount, Is.EqualTo(1), $"Expected {referenceType} contribution work to converge.")
                Assert.That(storedRelationships.Count, Is.EqualTo(2), $"Expected {referenceType} to retain one root and one manifest relationship.")
        }

    /// Verifies stale event fields cannot override fresh Reference and DirectoryVersion actor state.
    [<Test>]
    member _.ReferenceCreatedConvergenceRereadsCurrentActorStateBeforeExactWrites() =
        task {
            let exactWrites = ResizeArray<ExactRelationship>()
            let manifestWrites = ResizeArray<DirectoryVersionManifestRelationship>()
            let effectOrder = ResizeArray<string>()
            let mutable referenceReads = 0
            let mutable directoryReads = 0
            let _, manifest = manifestBackedFile ()

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges =
                        fun _ _ _ ->
                            effectOrder.Add("deletion-check")
                            Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            referenceReads <- referenceReads + 1

                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Commit
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion =
                        fun _ _ _ ->
                            directoryReads <- directoryReads + 1
                            Task.FromResult(currentDirectoryVersionDto ())
                    ExactRelationships = recordingStore exactWrites effectOrder
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun _ _ _ _ ->
                            effectOrder.Add("lifecycle")
                            Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun relationship currentManifest _ _ ->
                            Assert.That(currentManifest, Is.EqualTo(manifest))
                            effectOrder.Add("manifest")
                            manifestWrites.Add(relationship)
                            Task.CompletedTask
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Commit)

            Assert.That(
                referenceReads,
                Is.EqualTo(5),
                "The Reference is reread before and after the root write, before the manifest mutation, and before lifecycle convergence."
            )

            Assert.That(directoryReads, Is.EqualTo(1), "The current root is read once to discover its manifests.")
            Assert.That(exactWrites.Count, Is.EqualTo(1))

            Assert.That(
                effectOrder |> Seq.toArray,
                Is.EqualTo<string array>(
                    [|
                        "exact-root"
                        "deletion-check"
                        "manifest"
                        "lifecycle"
                    |]
                ),
                "The root's deletion state is read again immediately before the manifest mutation."
            )

            match exactWrites[0] with
            | ExactRelationship.ReferenceRoot relationship ->
                Assert.That(relationship.RootDirectoryVersionId, Is.EqualTo(currentDirectoryVersionId))
                Assert.That(relationship.ReferenceId, Is.EqualTo(referenceId))
            | _ -> Assert.Fail("Expected one current Reference-root relationship.")

            Assert.That(manifestWrites.Count, Is.EqualTo(1))
            Assert.That(manifestWrites[0].DirectoryVersionId, Is.EqualTo(currentDirectoryVersionId))
            Assert.That(manifestWrites[0].StoragePoolId, Is.EqualTo(storagePoolId))
            Assert.That(manifestWrites[0].ManifestAddress, Is.EqualTo(manifestAddress))
        }

    /// #1401 15A: physical deletion of a DirectoryVersion sets its DeletedAt first and then removes its edges over
    /// several deliveries, so Reference accounting can read it in between. Accounting writes no manifest edge or child
    /// link out of a DirectoryVersion whose DeletedAt is set, and goes no further below it, so nothing it writes there
    /// can outlast the deletion. A DirectoryVersion without DeletedAt is accounted as before, its link to a marked
    /// child included, at no extra read.
    [<TestCase("none", ExpectedResult = "manifests=g,root,x; links=root>x,x>g")>]
    [<TestCase("x", ExpectedResult = "manifests=root; links=root>x")>]
    [<TestCase("root", ExpectedResult = "manifests=; links=")>]
    member _.AccountingWritesNothingOutOfADirectoryVersionWithDeletedAt(marked: string) =
        task {
            let childId = Guid.Parse("aaaaaaaa-15a0-4000-8000-aaaaaaaaaaaa")
            let grandchildId = Guid.Parse("bbbbbbbb-15a0-4000-8000-bbbbbbbbbbbb")

            let label id =
                if id = currentDirectoryVersionId then "root"
                elif id = childId then "x"
                else "g"

            let directory id (children: DirectoryVersionId list) =
                let file, _ = manifestBackedFile ()
                let dto = nestedDirectoryVersionDto id (RelativePath(label id)) (List<DirectoryVersionId>(children)) (List<FileVersion>([ file ]))

                if label id = marked then
                    { dto with DeletedAt = Some(getCurrentInstant ()) }
                else
                    dto

            let directories =
                dict [ currentDirectoryVersionId, directory currentDirectoryVersionId [ childId ]
                       childId, directory childId [ grandchildId ]
                       grandchildId, directory grandchildId [] ]

            let edges = HashSet<ExactRelationship>()
            let recording, effects, _ = lateRootAccounting edges (fun _ -> true) String.Empty
            let manifests = ResizeArray<string>()

            let dependencies =
                { recording with
                    GetDirectoryVersion =
                        fun _ directoryVersionId _ ->
                            effects.Add "directory-read"
                            Task.FromResult directories[directoryVersionId]
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ directoryVersionId _ -> Task.FromResult directories[directoryVersionId].DeletedAt.IsNone
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ _ ->
                            manifests.Add(label relationship.DirectoryVersionId)
                            Task.CompletedTask
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            let links =
                edges
                |> Seq.choose (fun edge ->
                    match edge with
                    | ExactRelationship.ParentChild link -> Some $"{label link.ParentDirectoryVersionId}>{label link.ChildDirectoryVersionId}"
                    | _ -> None)
                |> Seq.sort

            return $"""manifests={String.Join(",", Seq.sort manifests)}; links={String.Join(",", links)}"""
        }

    /// Exercise registration, a delayed write, uncertain outcomes and restart with the real parent actor.
    [<TestCase("complete")>]
    [<TestCase("uncertain")>]
    [<TestCase("lost-registration")>]
    [<TestCase("lost-completion")>]
    [<TestCase("batches")>]
    [<TestCase("child-read")>]
    [<TestCase("size")>]
    [<TestCase("single-size")>]
    [<TestCase("condemn-size")>]
    [<TestCase("manifest-read")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OutgoingAccountingSurvivesRestart(case: string) =
        task {
            let metadata = EventMetadata.New "held-write" "test"

            let fileCount =
                match case with
                | "batches" -> 101
                | "size" -> 4
                | _ -> 1

            let folder, edges = wideDirectoryVersion fileCount (if case = "child-read" then 1 else 0)

            let document =
                StoredGrainDocument<List<DirectoryVersionEvent>>(
                    (ActorTestHarness.toCosmosGrainDocument >> box),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<DirectoryVersionEvent>>(unbox<string> stored)),
                    (fun () -> List<DirectoryVersionEvent>())
                )

            let created: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created folder.DirectoryVersion; Metadata = metadata }
            document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<DirectoryVersionEvent>([ created ]))))
            document.EnforceEtag <- true
            let present = HashSet<ExactRelationship>()
            let recording, _, _ = lateRootAccounting present (fun _ -> true) case
            let mutable admittingActor: IDirectoryVersionActor option = None
            let factory = ActorTestHarness.grainFactory (fun kind _ -> failwith $"Unexpected cleanup effect {kind.Name}")

            let activate () =
                task {
                    let grain = DirectoryVersionActor.DirectoryVersionActor(document.Activate(), inMemoryExactStore present)

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(currentDirectoryVersionId)))
                        factory
                        ignore

                    do! grain.OnActivateAsync CancellationToken.None
                    return grain :> IDirectoryVersionActor
                }

            let pending () =
                ActorTestHarness.fromCosmosGrainDocument<List<DirectoryVersionEvent>>(unbox<string> document.Document.Value)
                |> Seq.toList
                |> List.choose (fun e ->
                    match e.Event with
                    | AccountingGroup(id, keys) -> Some(id, keys)
                    | _ -> None)

            let mutable writes = 0
            let mutable interrupted = false

            if case = "size" || case = "single-size" || case = "condemn-size" then
                document.BeforeCommit <-
                    fun events ->
                        for entry in events do
                            match entry.Event with
                            | DirectoryVersionEventType.LogicalDeleted _ when case = "condemn-size" ->
                                raise (
                                    Microsoft.Azure.Cosmos.CosmosException("synthetic size rejection", Net.HttpStatusCode.RequestEntityTooLarge, 0, "test", 0.0)
                                )
                            | AccountingGroup(_, keys) when keys.Length > 2 || case = "single-size" ->
                                raise (
                                    Microsoft.Azure.Cosmos.CosmosException("synthetic size rejection", Net.HttpStatusCode.RequestEntityTooLarge, 0, "test", 0.0)
                                )
                            | _ -> ()

            let dependencies =
                { recording with
                    GetDirectoryVersion =
                        fun _ id _ ->
                            if case = "child-read" && id <> currentDirectoryVersionId then
                                raise (TimeoutException())

                            Task.FromResult folder
                    BeginGroup =
                        fun repo _ keys correlation ->
                            task {
                                let! grain = activate ()
                                admittingActor <- Some grain
                                let! id = grain.BeginAccountingGroup repo keys correlation

                                return
                                    id
                                    |> Option.map (fun (groupId, count) ->
                                        let finish () =
                                            task {
                                                let! restarted = activate ()
                                                do! restarted.CompleteAccountingGroup groupId
                                            }
                                            :> Task

                                        count, finish)
                            }
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ _ ->
                            task {
                                let _, keys = pending () |> List.exactlyOne
                                let width = if case = "size" then 2 else 100
                                let expected = edges |> Seq.skip (writes / width * width) |> Seq.truncate width |> Seq.toArray
                                let parsed: Result<ExactRelationship, string> array = expected |> Array.map Ok
                                Assert.That(keys |> Array.map ExactRelationshipKey.tryParse, Is.EqualTo parsed)
                                writes <- writes + 1

                                if case = "condemn-size" then
                                    present.Clear()
                                    let! grain = activate ()

                                    try
                                        let! _ = grain.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId "delete")
                                        Assert.Fail "A rejected deletion marker must fail the reminder."
                                    with :? InvalidOperationException ->
                                        ()

                                    let! current = grain.Get "after-rejection"
                                    Assert.That(current.DeletedAt.IsNone, Is.True)
                                elif case <> "batches" && case <> "size" && case <> "child-read" then
                                    present.Clear()
                                    let! restarted = activate ()
                                    let! deferred = restarted.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId "delete")
                                    Assert.That(Result.isError deferred, Is.True)
                                    let! deleted = restarted.Get "deleted"
                                    Assert.That(deleted.DeletedAt.IsSome, Is.True)
                                    let! rejected = restarted.BeginAccountingGroup repositoryId keys "retry"
                                    Assert.That(rejected.IsNone, Is.True)
                                    do! restarted.CompleteAccountingGroup(Guid.NewGuid())
                                    Assert.That(pending (), Has.Length.EqualTo 1)
                                    present.Add(ExactRelationship.DirectoryVersionManifest relationship) |> ignore

                                    if case = "uncertain" then
                                        raise (TimeoutException())
                            }
                }

            document.AfterCommit <-
                fun _ ->
                    if
                        (case = "lost-registration" && document.Writes = 1)
                        || (case = "lost-completion" && document.Writes = 3)
                    then
                        raise (TimeoutException())

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        try
                            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())
                        with
                        | :? TimeoutException -> interrupted <- true
                        | :? Microsoft.Azure.Cosmos.CosmosException when case = "single-size" ->
                            let! readBack = admittingActor.Value.Get "after-rejection"
                            Assert.That(readBack.DirectoryVersion.DirectoryVersionId, Is.EqualTo currentDirectoryVersionId)
                            interrupted <- true

                        Assert.That(
                            interrupted,
                            Is.EqualTo(
                                case <> "complete"
                                && case <> "batches"
                                && case <> "size"
                                && case <> "condemn-size"
                            )
                        )

                        let noWrite = List.contains case [ "lost-registration"; "single-size"; "manifest-read" ]
                        Assert.That(writes, Is.EqualTo(if noWrite then 0 else fileCount))

                        if case = "batches" || case = "size" then
                            Assert.That(document.Writes, Is.EqualTo 4)

                        if case = "uncertain" || case = "lost-registration" then
                            present.Clear()
                            let! restarted = activate ()
                            let! deferred = restarted.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId "retry")
                            Assert.That(Result.isError deferred, Is.True)
                            Assert.That(pending (), Has.Length.EqualTo 1)
                        else
                            Assert.That(pending (), Is.Empty)

                        Assert.That(document.ClearAttempts, Is.Zero)
                    })
        }

    /// A folder's deletion that starts, or finishes, between two manifest writes stops the second write. The folder is the
    /// real DirectoryVersion actor, restarted for every read, and its manifests are listed only once.
    [<TestCase("none", ExpectedResult = 2)>]
    [<TestCase("deleted", ExpectedResult = 1)>]
    [<TestCase("cleared", ExpectedResult = 1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DeletionBetweenTwoManifestWritesStopsTheSecond(change: string) =
        task {
            let metadata = EventMetadata.New "deletion-between-writes" "unit-test"
            let first, _ = manifestBackedFile ()
            let secondHash = FileContentHash(String.replicate 64 "c")
            let unaddressed = { finalizedManifest with FileContentHash = secondHash }
            let secondManifest = { unaddressed with ManifestAddress = ContentAddress.computeManifestAddressForManifest unaddressed }
            let second = FileVersion.CreateWithHashes (RelativePath "second.bin") (Sha256Hash "sha-second") (Blake3Hash secondHash) "" true 4L
            second.ContentReference <- FileContentReference.FileManifest secondManifest

            let folder =
                nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") (List<DirectoryVersionId>()) (List<FileVersion>([ first; second ]))

            let created: DirectoryVersionEvent = { Event = DirectoryVersionEventType.Created folder.DirectoryVersion; Metadata = metadata }
            let deleted: DirectoryVersionEvent = { Event = DirectoryVersionEventType.LogicalDeleted "Reclaim started."; Metadata = metadata }
            let document = directoryVersionDocument [ created ]
            let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")
            let recording, _, _ = lateRootAccounting (HashSet<ExactRelationship>()) (fun _ -> true) String.Empty
            let written = ref 0

            /// Loads what storage holds now into a new activation.
            let activate () =
                task {
                    let grain = DirectoryVersionActor.DirectoryVersionActor(document.Activate(), recording.ExactRelationships)

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(currentDirectoryVersionId)))
                        factory
                        ignore

                    do! grain.OnActivateAsync CancellationToken.None
                    return grain :> IDirectoryVersionActor
                }

            let dependencies =
                { recording with
                    GetDirectoryVersion =
                        fun _ _ correlationId ->
                            task {
                                let! grain = activate ()
                                return! grain.Get correlationId
                            }
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges =
                        fun repositoryId _ correlationId ->
                            task {
                                let! grain = activate ()
                                return! grain.AcceptsOutgoingEdges repositoryId correlationId
                            }
                    EnsureDirectoryVersionManifest =
                        fun _ _ _ _ ->
                            written.Value <- written.Value + 1

                            match change with
                            | "deleted" -> document.Document <- Some(box (List<DirectoryVersionEvent>([ created; deleted ])))
                            | "cleared" -> document.Document <- None
                            | _ -> ()

                            Task.CompletedTask
                }

            do! ActorTestHarness.withActorContext factory (fun () -> handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ()))

            return written.Value
        }

    /// #1401, normal path: a retained Reference costs one more Reference read after its root edge, and no extra write.
    /// The first delivery writes the edge; a duplicate finds it present. Both then account the tree as before.
    [<Test>]
    member _.LiveReferenceRootCostsOneMoreReadAndNoWrite() =
        task {
            let edges = HashSet<ExactRelationship>()
            let dependencies, effects, reclaims = lateRootAccounting edges (fun _ -> true) String.Empty

            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())
            let first = effects.ToArray()
            effects.Clear()
            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            Assert.That(
                effectsBeforeTraversal (ResizeArray first),
                Is.EqualTo<string array>(
                    [|
                        "reference-read"
                        "edge-read"
                        "reference-read"
                        "root-write"
                        "reference-read"
                    |]
                ),
                "A first delivery adds only the read after its root write."
            )

            Assert.That(
                effectsBeforeTraversal effects,
                Is.EqualTo<string array>(
                    [|
                        "reference-read"
                        "edge-read"
                        "reference-read"
                    |]
                ),
                "A duplicate delivery adds only the read after it finds the root edge present."
            )

            Assert.That(first, Does.Contain "expiry-reminder")
            Assert.That(first, Does.Not.Contain "root-delete")
            Assert.That(effects, Does.Not.Contain "root-delete")
            Assert.That(edges.Contains checkpointRootEdge, Is.True)
            Assert.That(reclaims, Is.Empty)
        }

    /// #1401: the Reference is physically deleted between accounting's live reads and its root-edge write. The read
    /// after the write finds it gone, so accounting removes that exact edge and asks again for the root's reclaim, then
    /// stops. Replays of the same delivery write nothing and repeat only the request, which the stable reminder id
    /// absorbs.
    [<Test>]
    member _.RootEdgeWrittenAfterItsReferenceIsDeletedIsRemovedAndTheRootReclaimed() =
        task {
            let edges = HashSet<ExactRelationship>()
            let dependencies, effects, reclaims = lateRootAccounting edges (fun read -> read <= 2) String.Empty

            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            Assert.That(
                effects.ToArray(),
                Is.EqualTo<string array>(
                    [|
                        "reference-read"
                        "edge-read"
                        "reference-read"
                        "root-write"
                        "reference-read"
                        "root-delete"
                        "reference-read"
                        "reclaim-request"
                    |]
                )
            )

            Assert.That(edges, Is.Empty)
            Assert.That(reclaims.ToArray(), Is.EqualTo([| expectedCheckpointReclaim |]))

            for _ in 1..2 do
                effects.Clear()
                do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

                Assert.That(
                    effects.ToArray(),
                    Is.EqualTo<string array>(
                        [|
                            "reference-read"
                            "edge-read"
                            "reference-read"
                            "reclaim-request"
                        |]
                    ),
                    "A replay for a gone Reference writes no edge and repeats only the reclaim request."
                )

            Assert.That(edges, Is.Empty)
            Assert.That(reclaims |> Seq.distinct |> Seq.toArray, Is.EqualTo([| expectedCheckpointReclaim |]))
        }

    /// #1401: a delivery that may still owe cleanup fails, so its message is abandoned rather than completed, and the
    /// redelivery finishes the cleanup. "after-root-write" interrupts before the read after the write,
    /// "recheck-read" fails that read, and "reclaim-request" interrupts after the edge is removed and before the reclaim
    /// is stored, so the redelivery finds no edge and must still ask for the reclaim.
    [<TestCase("after-root-write")>]
    [<TestCase("recheck-read")>]
    [<TestCase("reclaim-request")>]
    member _.InterruptedLateRootCleanupFinishesOnRedelivery(failOnce: string) =
        task {
            let edges = HashSet<ExactRelationship>()
            let dependencies, effects, reclaims = lateRootAccounting edges (fun read -> read <= 2) failOnce

            let first = handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())
            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> first))
            Assert.That(reclaims, Is.Empty, "The interrupted delivery stored no reclaim.")

            if failOnce = "reclaim-request" then
                Assert.That(edges, Is.Empty, "The interrupted delivery had already removed the late edge.")
            else
                Assert.That(edges.Contains checkpointRootEdge, Is.True, "The interrupted delivery left the late edge.")

            effects.Clear()
            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            Assert.That(edges, Is.Empty)
            Assert.That(reclaims.ToArray(), Is.EqualTo([| expectedCheckpointReclaim |]))
            Assert.That(effects, Does.Not.Contain "root-write")
            Assert.That(effects, Does.Not.Contain "directory-read")
            Assert.That(effects |> Seq.last, Is.EqualTo "reclaim-request")
        }

    /// #1401: the Reference is deleted and then re-created under the same id and root, as a retried create may do,
    /// while a late cleanup runs. The read after the removal sees the new Reference, so the edge is written back and no
    /// reclaim is requested. "in-delivery" re-creates it during the delivery that wrote the late edge; "on-replay"
    /// re-creates it while a redelivery removes the edge an interrupted delivery left.
    [<TestCase("in-delivery")>]
    [<TestCase("on-replay")>]
    member _.LateRootCleanupKeepsTheEdgeOfAReferenceRecreatedUnderTheSameId(when': string) =
        task {
            let edges = HashSet<ExactRelationship>()

            let isLive = if when' = "in-delivery" then fun read -> read <> 3 else fun read -> read >= 3

            if when' = "on-replay" then edges.Add checkpointRootEdge |> ignore

            let dependencies, effects, reclaims = lateRootAccounting edges isLive String.Empty
            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            Assert.That(edges.Contains checkpointRootEdge, Is.True, "The re-created Reference keeps its root edge.")
            Assert.That(reclaims, Is.Empty, "Nothing asks to reclaim a root the re-created Reference holds.")

            let deleteAt = effects.IndexOf "root-delete"
            Assert.That(deleteAt, Is.GreaterThanOrEqualTo 0)
            Assert.That(effects.LastIndexOf "root-write", Is.GreaterThan deleteAt, "The edge is written back after the removal.")
            Assert.That(effects |> Seq.last, Is.Not.EqualTo "root-delete")
        }

    /// #1401: a Reference deleted before any of its accounting ran costs a replay two Reference reads, one edge read and
    /// one reclaim request, and writes no edge.
    [<Test>]
    member _.ReplayForAReferenceDeletedBeforeAccountingWritesNoEdge() =
        task {
            let edges = HashSet<ExactRelationship>()
            let dependencies, effects, reclaims = lateRootAccounting edges (fun _ -> false) String.Empty
            do! handleReferenceCreatedWith dependencies CancellationToken.None (checkpointCreatedEvent ())

            Assert.That(
                effects.ToArray(),
                Is.EqualTo<string array>(
                    [|
                        "reference-read"
                        "edge-read"
                        "reference-read"
                        "reclaim-request"
                    |]
                )
            )

            Assert.That(edges, Is.Empty)
            Assert.That(reclaims.ToArray(), Is.EqualTo([| expectedCheckpointReclaim |]))
        }

    /// Verifies a diamond DAG retains one shared manifest after traversing each newly retained parent.
    [<Test>]
    member _.ReferenceCreatedTraversesDiamondAndAttributesSharedManifestToDirectOwnerOnce() =
        task {
            let leftDirectoryVersionId = Guid.Parse("88888888-7290-4000-8000-888888888888")
            let rightDirectoryVersionId = Guid.Parse("89898989-7290-4000-8000-898989898989")
            let sharedDirectoryVersionId = Guid.Parse("90909090-7290-4000-8000-909090909090")
            let rootDirectories = List<DirectoryVersionId>()
            rootDirectories.Add(leftDirectoryVersionId)
            rootDirectories.Add(rightDirectoryVersionId)
            let sharedDirectories = List<DirectoryVersionId>()
            sharedDirectories.Add(sharedDirectoryVersionId)
            let sharedFiles = List<FileVersion>()
            let file, manifest = manifestBackedFile ()
            sharedFiles.Add(file)

            let root = nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") rootDirectories (List<FileVersion>())

            let left = nestedDirectoryVersionDto leftDirectoryVersionId (RelativePath "left") sharedDirectories (List<FileVersion>())
            let right = nestedDirectoryVersionDto rightDirectoryVersionId (RelativePath "right") sharedDirectories (List<FileVersion>())

            let shared = nestedDirectoryVersionDto sharedDirectoryVersionId (RelativePath "shared") (List<DirectoryVersionId>()) sharedFiles

            let storedRelationships = HashSet<ExactRelationship>()
            let manifestWrites = ResizeArray<DirectoryVersionManifestRelationship>()
            let effectOrder = ResizeArray<string>()

            let store =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, _) =
                        let outcome =
                            if storedRelationships.Add relationship then
                                effectOrder.Add(
                                    match relationship with
                                    | ExactRelationship.ReferenceRoot _ -> "reference-root"
                                    | ExactRelationship.ParentChild _ -> "parent-child"
                                    | ExactRelationship.DirectoryVersionManifest _ -> "directory-version-manifest"
                                )

                                ExactRelationshipWriteOutcome.Changed
                            else
                                ExactRelationshipWriteOutcome.AlreadyConverged

                        Task.FromResult outcome

                    member _.EnsureAbsentAsync(_, _) = Task.FromResult ExactRelationshipWriteOutcome.AlreadyConverged

                    member _.EnumerateAsync(partition, bound, _, _) =
                        let maximumCount = ExactRelationshipReadBound.value bound

                        Task.FromResult
                            {
                                Relationships =
                                    storedRelationships
                                    |> Seq.filter (fun relationship -> ExactRelationshipKey.partition relationship = Ok partition)
                                    |> Seq.truncate maximumCount
                                    |> Seq.toArray
                                ContinuationToken = None
                            }

                    member _.VerifyAsync(relationship, _) =
                        Task.FromResult(
                            if storedRelationships.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                }

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Save
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion =
                        fun _ directoryVersionId _ ->
                            Task.FromResult(
                                if directoryVersionId = currentDirectoryVersionId then root
                                elif directoryVersionId = leftDirectoryVersionId then left
                                elif directoryVersionId = rightDirectoryVersionId then right
                                elif directoryVersionId = sharedDirectoryVersionId then shared
                                else DirectoryVersionDto.Default
                            )
                    ExactRelationships = store
                    EnsureAutomaticPhysicalDeletionReminder = fun _ _ _ _ -> Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun relationship currentManifest _ cancellationToken ->
                            task {
                                Assert.That(currentManifest, Is.EqualTo(manifest))
                                manifestWrites.Add(relationship)
                                effectOrder.Add("manifest-effect")

                                let! _ = store.EnsurePresentAsync(ExactRelationship.DirectoryVersionManifest relationship, cancellationToken)

                                return ()
                            }
                            :> Task
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Save)

            let expectedEdges =
                [|
                    currentDirectoryVersionId, leftDirectoryVersionId
                    currentDirectoryVersionId, rightDirectoryVersionId
                    leftDirectoryVersionId, sharedDirectoryVersionId
                    rightDirectoryVersionId, sharedDirectoryVersionId
                |]

            expectedEdges
            |> Array.iter (fun (parentDirectoryVersionId, childDirectoryVersionId) ->
                Assert.That(
                    storedRelationships,
                    Does.Contain(
                        ExactRelationship.ParentChild
                            {
                                RepositoryId = repositoryId
                                ParentDirectoryVersionId = parentDirectoryVersionId
                                ChildDirectoryVersionId = childDirectoryVersionId
                            }
                    )
                ))

            Assert.That(manifestWrites.Count, Is.EqualTo(1))
            Assert.That(manifestWrites[0].DirectoryVersionId, Is.EqualTo(sharedDirectoryVersionId))
            Assert.That(manifestWrites[0].StoragePoolId, Is.EqualTo(storagePoolId))
            Assert.That(manifestWrites[0].ManifestAddress, Is.EqualTo(manifestAddress))

            Assert.That(effectOrder[0], Is.EqualTo("reference-root"))
            Assert.That(effectOrder[1], Is.EqualTo("manifest-effect"))
            Assert.That(effectOrder[2], Is.EqualTo("directory-version-manifest"))
            Assert.That(effectOrder[3], Is.EqualTo("parent-child"), "Shared child contents must converge before its first incoming edge.")

            Assert.That(
                effectOrder
                |> Seq.filter ((=) "parent-child")
                |> Seq.length,
                Is.EqualTo(4)
            )
        }

    /// Only a terminal empty page proves absence. An incomplete read must reach the caller as an error.
    [<TestCase("complete", 1); TestCase("continued", 2); TestCase("repeat", 2); TestCase("blank", 1); TestCase("error", 2)>]
    member _.IncomingRelationshipRequiresCompleteReadBeforeReportingAbsence(scenario: string, expectedReads: int) =
        task {
            let mutable reads = 0

            let store =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(_, _) = failwith "Unexpected write."
                    member _.EnsureAbsentAsync(_, _) = failwith "Unexpected write."
                    member _.VerifyAsync(_, _) = failwith "Unexpected point read."

                    member _.EnumerateAsync(_, _, token, _) =
                        reads <- reads + 1
                        Assert.That(reads, Is.LessThanOrEqualTo(expectedReads))

                        match scenario, token with
                        | "complete", None
                        | "continued", Some "next" -> Task.FromResult { Relationships = Array.empty; ContinuationToken = None }
                        | "error", Some "next" -> Task.FromException<ExactRelationshipPage>(TimeoutException())
                        | "blank", None -> Task.FromResult { Relationships = Array.empty; ContinuationToken = Some " " }
                        | "repeat", Some "next"
                        | _, None -> Task.FromResult { Relationships = Array.empty; ContinuationToken = Some "next" }
                        | _ -> failwith "Unexpected continuation."
                }

            let operation = DirectoryVersionActor.readIncomingRelationship store repositoryId currentDirectoryVersionId CancellationToken.None

            match scenario with
            | "complete"
            | "continued" ->
                let! relationships = operation
                Assert.That(relationships, Is.Empty)
            | "error" ->
                let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> operation))
                ()
            | _ ->
                let! _ = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> operation))
                ()

            Assert.That(reads, Is.EqualTo(expectedReads))
        }

    /// Verifies an already-retained shared child gains the new edge without walking its subtree again.
    [<TestCase(0); TestCase(2)>]
    member _.ReferenceCreatedStopsAtSharedChildWithExistingIncomingRelationship(emptyPages: int) =
        task {
            let childDirectoryVersionId = Guid.Parse("aaaaaaaa-7290-4000-8000-aaaaaaaaaaaa")
            let existingReferenceId = Guid.Parse("bbbbbbbb-7290-4000-8000-bbbbbbbbbbbb")
            let rootDirectories = List<DirectoryVersionId>()
            rootDirectories.Add(childDirectoryVersionId)

            let root = nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") rootDirectories (List<FileVersion>())

            let child =
                let childFiles = List<FileVersion>()
                let file, _ = manifestBackedFile ()
                childFiles.Add(file)

                nestedDirectoryVersionDto childDirectoryVersionId (RelativePath "shared") (List<DirectoryVersionId>()) childFiles

            let storedRelationships =
                HashSet<ExactRelationship>(
                    [
                        ExactRelationship.ReferenceRoot
                            { RepositoryId = repositoryId; RootDirectoryVersionId = childDirectoryVersionId; ReferenceId = existingReferenceId }
                    ]
                )

            let mutable pagesRead = 0
            let mutable childReads = 0
            let mutable manifestWrites = 0

            let store =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, _) =
                        Task.FromResult(
                            if storedRelationships.Add relationship then
                                ExactRelationshipWriteOutcome.Changed
                            else
                                ExactRelationshipWriteOutcome.AlreadyConverged
                        )

                    member _.EnsureAbsentAsync(_, _) = Task.FromResult ExactRelationshipWriteOutcome.AlreadyConverged

                    member _.EnumerateAsync(partition, bound, token, _) =
                        Assert.That(partition, Is.EqualTo(ExactRelationshipPartition.IncomingDirectoryVersion(repositoryId, childDirectoryVersionId)))
                        Assert.That(ExactRelationshipReadBound.value bound, Is.EqualTo(1))
                        Assert.That(token, Is.EqualTo(if pagesRead = 0 then None else Some(string pagesRead)))
                        pagesRead <- pagesRead + 1

                        if pagesRead <= emptyPages then
                            Task.FromResult { Relationships = Array.empty; ContinuationToken = Some(string pagesRead) }
                        else
                            Task.FromResult { Relationships = storedRelationships |> Seq.toArray; ContinuationToken = Some "unused" }

                    member _.VerifyAsync(relationship, _) =
                        Task.FromResult(
                            if storedRelationships.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                }

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Tag
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion =
                        fun _ directoryVersionId _ ->
                            if directoryVersionId = currentDirectoryVersionId then
                                Task.FromResult root
                            else
                                childReads <- childReads + 1
                                Task.FromResult child
                    ExactRelationships = store
                    EnsureAutomaticPhysicalDeletionReminder = fun _ _ _ _ -> Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun _ _ _ _ ->
                            manifestWrites <- manifestWrites + 1
                            Task.CompletedTask
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Tag)

            Assert.That(
                storedRelationships,
                Does.Contain(
                    ExactRelationship.ParentChild
                        { RepositoryId = repositoryId; ParentDirectoryVersionId = currentDirectoryVersionId; ChildDirectoryVersionId = childDirectoryVersionId }
                )
            )

            Assert.That(pagesRead, Is.EqualTo(emptyPages + 1))
            Assert.That(childReads, Is.EqualTo(1), "The child is reread only to validate the exact edge before mutation.")
            Assert.That(manifestWrites, Is.Zero, "An existing incoming edge proves the shared child's contents were already converged.")
        }

    /// Verifies a child removed from current parent state cannot create stale child or manifest relationships.
    [<Test>]
    member _.ReferenceCreatedRevalidatesNestedDirectoryVersionBeforeRelationshipMutations() =
        task {
            let childDirectoryVersionId = Guid.Parse("99999999-7290-4000-8000-999999999999")
            let candidateRootDirectories = List<DirectoryVersionId>()
            candidateRootDirectories.Add(childDirectoryVersionId)
            let currentRootDirectories = List<DirectoryVersionId>()
            let childFiles = List<FileVersion>()
            let file, _ = manifestBackedFile ()
            childFiles.Add(file)

            let candidateRoot = nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") candidateRootDirectories (List<FileVersion>())

            let currentRoot = nestedDirectoryVersionDto currentDirectoryVersionId (RelativePath ".") currentRootDirectories (List<FileVersion>())

            let child = nestedDirectoryVersionDto childDirectoryVersionId (RelativePath "nested") (List<DirectoryVersionId>()) childFiles

            let exactWrites = ResizeArray<ExactRelationship>()
            let manifestWrites = ResizeArray<DirectoryVersionManifestRelationship>()
            let mutable rootReads = 0

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Commit
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion =
                        fun _ directoryVersionId _ ->
                            if directoryVersionId = currentDirectoryVersionId then
                                rootReads <- rootReads + 1
                                Task.FromResult(if rootReads = 1 then candidateRoot else currentRoot)
                            else
                                Task.FromResult child
                    ExactRelationships = recordingStore exactWrites (ResizeArray<string>())
                    EnsureAutomaticPhysicalDeletionReminder = fun _ _ _ _ -> Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ _ ->
                            manifestWrites.Add(relationship)
                            Task.CompletedTask
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Commit)

            Assert.That(
                exactWrites
                |> Seq.exists (function
                    | ExactRelationship.ParentChild _ -> true
                    | _ -> false),
                Is.False
            )

            Assert.That(manifestWrites, Is.Empty)
        }

    /// Verifies a pending Save lifecycle write cannot delay Reference-wide manifest accounting.
    [<Test>]
    member _.PendingReferenceLifecycleDoesNotBlockManifestAccounting() =
        task {
            let exactWrites = ResizeArray<ExactRelationship>()
            let manifestWrites = ResizeArray<DirectoryVersionManifestRelationship>()
            let effectOrder = ResizeArray<string>()
            let lifecycleStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let releaseLifecycle = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Save
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion = fun _ _ _ -> Task.FromResult(currentDirectoryVersionDto ())
                    ExactRelationships = recordingStore exactWrites effectOrder
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun _ _ _ _ ->
                            task {
                                effectOrder.Add("lifecycle")
                                lifecycleStarted.SetResult()
                                do! releaseLifecycle.Task
                            }
                            :> Task
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ _ ->
                            effectOrder.Add("manifest")
                            manifestWrites.Add(relationship)
                            Task.CompletedTask
                }

            let operation = handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Save)
            do! lifecycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(1.0))

            let exactWritesBeforeLifecycleCompleted = exactWrites.Count
            let manifestWritesBeforeLifecycleCompleted = manifestWrites.Count
            let effectOrderBeforeLifecycleCompleted = effectOrder |> Seq.toArray

            releaseLifecycle.SetResult()
            do! operation

            Assert.That(exactWritesBeforeLifecycleCompleted, Is.EqualTo(1))
            Assert.That(manifestWritesBeforeLifecycleCompleted, Is.EqualTo(1))

            Assert.That(
                effectOrderBeforeLifecycleCompleted,
                Is.EqualTo<string array>(
                    [|
                        "exact-root"
                        "manifest"
                        "lifecycle"
                    |]
                )
            )
        }

    /// Verifies a failed lifecycle effect does not roll back already-converged Reference accounting.
    [<Test>]
    member _.ReferenceLifecycleFailurePreservesExactRootWrite() =
        task {
            let exactWrites = ResizeArray<ExactRelationship>()
            let effectOrder = ResizeArray<string>()

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Save
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion = fun _ _ _ -> Task.FromResult(currentDirectoryVersionDto ())
                    ExactRelationships = recordingStore exactWrites effectOrder
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun _ _ _ _ ->
                            effectOrder.Add("lifecycle")
                            Task.FromException(InvalidOperationException("reminder scheduling failed"))
                    EnsureDirectoryVersionManifest =
                        fun _ _ _ _ ->
                            effectOrder.Add("manifest")
                            Task.CompletedTask
                }

            let operation = handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Commit)
            let! _ = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> operation))

            Assert.That(
                effectOrder |> Seq.toArray,
                Is.EqualTo<string array>(
                    [|
                        "exact-root"
                        "manifest"
                        "lifecycle"
                    |]
                )
            )

            Assert.That(exactWrites.Count, Is.EqualTo(1))
        }

    /// Verifies response loss after stable lifecycle persistence retries once and records one Reference root.
    [<Test>]
    member _.ReferenceLifecycleResponseLossPreservesFirstScheduleAndWritesOneRootOnRetry() =
        task {
            let storedRelationships = HashSet<ExactRelationship>()
            let mutable lifecycleAttempts = 0
            let mutable durableReminder: struct (Guid * Instant * string) option = None
            let firstSchedule = Instant.FromUtc(2026, 8, 1, 8, 0)
            let retrySchedule = Instant.FromUtc(2026, 8, 2, 8, 0)

            let store =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, _) =
                        Task.FromResult(
                            if storedRelationships.Add relationship then
                                ExactRelationshipWriteOutcome.Changed
                            else
                                ExactRelationshipWriteOutcome.AlreadyConverged
                        )

                    member _.EnsureAbsentAsync(_, _) = Task.FromResult ExactRelationshipWriteOutcome.AlreadyConverged
                    member _.EnumerateAsync(_, _, _, _) = Task.FromResult { Relationships = storedRelationships |> Seq.toArray; ContinuationToken = None }

                    member _.VerifyAsync(relationship, _) =
                        Task.FromResult(
                            if storedRelationships.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                }

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Save
                                    UpdatedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion = fun _ _ _ -> Task.FromResult { currentDirectoryVersionDto () with DirectoryVersion = DirectoryVersion.Default }
                    ExactRelationships = store
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun currentRepositoryId currentReferenceId correlationId _ ->
                            lifecycleAttempts <- lifecycleAttempts + 1
                            let reminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId currentRepositoryId currentReferenceId
                            let schedule = if lifecycleAttempts = 1 then firstSchedule else retrySchedule

                            match durableReminder with
                            | None -> durableReminder <- Some(struct (reminderId, schedule, correlationId))
                            | Some _ -> ()

                            if lifecycleAttempts = 1 then
                                Task.FromException(TimeoutException("reminder response lost after persistence"))
                            else
                                Task.CompletedTask
                    EnsureDirectoryVersionManifest = fun _ _ _ _ -> Task.CompletedTask
                }

            let delivery = staleCreatedEvent ReferenceType.Save
            let retryDelivery = { delivery with Metadata = EventMetadata.New "mca-tracer-retry" "unit-test" }

            let first = handleReferenceCreatedWith dependencies CancellationToken.None delivery
            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> first))
            do! handleReferenceCreatedWith dependencies CancellationToken.None retryDelivery

            let expectedReminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryId referenceId

            match durableReminder with
            | Some (struct (reminderId, schedule, correlationId)) ->
                Assert.That(reminderId, Is.EqualTo(expectedReminderId))
                Assert.That(schedule, Is.EqualTo(firstSchedule))
                Assert.That(correlationId, Is.EqualTo(delivery.Metadata.CorrelationId))
            | None -> Assert.Fail("Expected one durable lifecycle reminder.")

            Assert.That(lifecycleAttempts, Is.EqualTo(2))

            let roots =
                storedRelationships
                |> Seq.choose (function
                    | ExactRelationship.ReferenceRoot root -> Some root
                    | _ -> None)
                |> Seq.toArray

            Assert.That(roots.Length, Is.EqualTo(1))
        }

    /// Verifies an already-present exact item prevents duplicate counter or ContentBlock contribution work.
    [<Test>]
    member _.PresentDirectoryVersionManifestSkipsContribution() =
        task {
            let relationship =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifestAddress
                        DirectoryVersionId = currentDirectoryVersionId
                    }

            let mutable contributionCalls = 0
            let mutable writeCalls = 0

            let! outcome =
                ensureDirectoryVersionManifestWith
                    (fun _ _ -> Task.FromResult ExactRelationshipPresence.Present)
                    (fun () ->
                        contributionCalls <- contributionCalls + 1
                        Task.CompletedTask)
                    (fun _ _ ->
                        writeCalls <- writeCalls + 1
                        Task.FromResult ExactRelationshipWriteOutcome.Changed)
                    relationship
                    CancellationToken.None

            Assert.That(outcome, Is.EqualTo(ExactRelationshipWriteOutcome.AlreadyConverged))
            Assert.That(contributionCalls, Is.Zero)
            Assert.That(writeCalls, Is.Zero)
        }

    /// Verifies retry after a lost counter response can replay the stable operation before recording the exact item.
    [<Test>]
    member _.CounterResponseLossRetriesBeforeExactRelationshipWrite() =
        task {
            let relationship =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifestAddress
                        DirectoryVersionId = currentDirectoryVersionId
                    }

            let mutable durableCount = 0
            let mutable contributionAttempts = 0
            let mutable relationshipPresent = false

            let applyContribution () =
                contributionAttempts <- contributionAttempts + 1

                if durableCount = 0 then durableCount <- 1

                if contributionAttempts = 1 then
                    Task.FromException(TimeoutException("counter response lost"))
                else
                    Task.CompletedTask

            let verify _ _ =
                Task.FromResult(
                    if relationshipPresent then
                        ExactRelationshipPresence.Present
                    else
                        ExactRelationshipPresence.Absent
                )

            let ensurePresent _ _ =
                relationshipPresent <- true
                Task.FromResult ExactRelationshipWriteOutcome.Changed

            let first = ensureDirectoryVersionManifestWith verify applyContribution ensurePresent relationship CancellationToken.None

            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> first :> Task))

            let! second = ensureDirectoryVersionManifestWith verify applyContribution ensurePresent relationship CancellationToken.None

            Assert.That(second, Is.EqualTo(ExactRelationshipWriteOutcome.Changed))
            Assert.That(contributionAttempts, Is.EqualTo(2))
            Assert.That(durableCount, Is.EqualTo(1))
            Assert.That(relationshipPresent, Is.True)
        }

    /// Verifies a current incoming relationship blocks physical deletion before any outgoing mutation.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionStopsBeforeMutationWhenIncomingRelationshipExists() =
        task {
            let dto = currentDirectoryVersionDto ()

            let incoming =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

            let mutable releaseCalls = 0
            let mutable removeCalls = 0

            let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                {
                    EnumerateIncoming = fun _ _ _ -> Task.FromResult [| incoming |]
                    Verify = fun _ _ -> Task.FromResult ExactRelationshipPresence.Present
                    EnsureAbsent =
                        fun _ _ ->
                            removeCalls <- removeCalls + 1
                            Task.FromResult ExactRelationshipWriteOutcome.Changed
                    ReleaseManifest =
                        fun _ _ _ _ ->
                            releaseCalls <- releaseCalls + 1
                            Task.FromResult Grace.Actors.DirectoryVersion.Released
                    BatchLimit = 100
                    ConfirmManifestRelease = fun _ _ _ -> Task.CompletedTask
                }

            let! disposition =
                Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith
                    dependencies
                    dto
                    (EventMetadata.New "directory-delete-blocked" "unit-test")
                    CancellationToken.None

            Assert.That(disposition, Is.EqualTo(Grace.Actors.DirectoryVersion.PhysicalDeletionDisposition.BlockedByIncomingRelationship))
            Assert.That(releaseCalls, Is.Zero)
            Assert.That(removeCalls, Is.Zero)
        }

    /// Verifies restart resumes from exact outgoing evidence after manifest release returns unknown.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionRetainsExactEvidenceUntilReleaseCompletes() =
        task {
            let dto = currentDirectoryVersionDto ()
            let childDirectoryVersionId = Guid.Parse("88888888-7290-4000-8000-888888888888")
            dto.DirectoryVersion.Directories.Add(childDirectoryVersionId)

            let manifestRelationship =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifestAddress
                        DirectoryVersionId = currentDirectoryVersionId
                    }

            let childRelationship =
                ExactRelationship.ParentChild
                    { RepositoryId = repositoryId; ParentDirectoryVersionId = currentDirectoryVersionId; ChildDirectoryVersionId = childDirectoryVersionId }

            let present =
                HashSet<ExactRelationship>(
                    [|
                        manifestRelationship
                        childRelationship
                    |]
                )

            let calls = ResizeArray<string>()
            let mutable releaseAttempts = 0

            let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                {
                    EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
                    Verify =
                        fun relationship _ ->
                            Task.FromResult(
                                if present.Contains relationship then
                                    ExactRelationshipPresence.Present
                                else
                                    ExactRelationshipPresence.Absent
                            )
                    EnsureAbsent =
                        fun relationship _ ->
                            calls.Add($"remove:{relationship}")
                            let changed = present.Remove relationship

                            Task.FromResult(
                                if changed then
                                    ExactRelationshipWriteOutcome.Changed
                                else
                                    ExactRelationshipWriteOutcome.AlreadyConverged
                            )
                    ReleaseManifest =
                        fun relationship _ _ _ ->
                            releaseAttempts <- releaseAttempts + 1
                            calls.Add($"release:{relationship.ManifestAddress}")

                            if releaseAttempts = 1 then
                                Task.FromException<Grace.Actors.DirectoryVersion.ManifestReleaseOutcome>(TimeoutException("counter response lost"))
                            else
                                Task.FromResult Grace.Actors.DirectoryVersion.Released
                    BatchLimit = 100
                    ConfirmManifestRelease = fun _ _ _ -> Task.CompletedTask
                }

            let metadata = EventMetadata.New "directory-delete-restart" "unit-test"
            let first = Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None
            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> first :> Task))

            Assert.That(present.Contains manifestRelationship, Is.True)
            Assert.That(present.Contains childRelationship, Is.True)
            Assert.That(calls, Is.EqualTo<string array>([| $"release:{manifestAddress}" |]))

            let! disposition = Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None

            Assert.That(disposition, Is.EqualTo(Grace.Actors.DirectoryVersion.PhysicalDeletionDisposition.ReadyToClear))
            Assert.That(present, Is.Empty)
            Assert.That(releaseAttempts, Is.EqualTo(2))
            Assert.That(calls[1], Is.EqualTo($"release:{manifestAddress}"))
            Assert.That(calls[2], Does.StartWith("remove:DirectoryVersionManifest"))
            Assert.That(calls[3], Does.StartWith("remove:ParentChild"))
        }

    /// Verifies final exact verification prevents actor-state clear when a removal has not converged.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionRequiresFinalOutgoingAbsence() =
        task {
            let dto = currentDirectoryVersionDto ()
            let mutable verifyCalls = 0

            let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                {
                    EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
                    Verify =
                        fun _ _ ->
                            verifyCalls <- verifyCalls + 1
                            Task.FromResult ExactRelationshipPresence.Present
                    EnsureAbsent = fun _ _ -> Task.FromResult ExactRelationshipWriteOutcome.Changed
                    ReleaseManifest = fun _ _ _ _ -> Task.FromResult Grace.Actors.DirectoryVersion.Released
                    BatchLimit = 100
                    ConfirmManifestRelease = fun _ _ _ -> Task.CompletedTask
                }

            let! disposition =
                Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith
                    dependencies
                    dto
                    (EventMetadata.New "directory-delete-final-verify" "unit-test")
                    CancellationToken.None

            Assert.That(disposition, Is.EqualTo(Grace.Actors.DirectoryVersion.PhysicalDeletionDisposition.OutgoingRelationshipStillPresent))
            Assert.That(verifyCalls, Is.EqualTo(2))
        }

    /// Verifies an unknown exact-removal outcome stops deletion before later outgoing evidence is removed.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionStopsAfterUnknownExactRemoval() =
        task {
            let dto = currentDirectoryVersionDto ()
            let childDirectoryVersionId = Guid.Parse("99999999-7290-4000-8000-999999999999")
            dto.DirectoryVersion.Directories.Add(childDirectoryVersionId)

            let mutable releaseCalls = 0
            let mutable removeCalls = 0

            let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                {
                    EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
                    Verify = fun _ _ -> Task.FromResult ExactRelationshipPresence.Present
                    EnsureAbsent =
                        fun _ _ ->
                            removeCalls <- removeCalls + 1
                            Task.FromException<ExactRelationshipWriteOutcome>(TimeoutException("exact removal response lost"))
                    ReleaseManifest =
                        fun _ _ _ _ ->
                            releaseCalls <- releaseCalls + 1
                            Task.FromResult Grace.Actors.DirectoryVersion.Released
                    BatchLimit = 100
                    ConfirmManifestRelease = fun _ _ _ -> Task.CompletedTask
                }

            let deletion =
                Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith
                    dependencies
                    dto
                    (EventMetadata.New "directory-delete-exact-unknown" "unit-test")
                    CancellationToken.None

            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> deletion :> Task))

            Assert.That(releaseCalls, Is.EqualTo(1))
            Assert.That(removeCalls, Is.EqualTo(1), "The child relationship must remain untouched after the manifest removal is unknown.")
        }

    /// Verifies a DirectoryVersion with no outgoing evidence clears after exactly one incoming check.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionConvergesWithoutOutgoingEvidence() =
        task {
            let dto = currentDirectoryVersionDto ()
            dto.DirectoryVersion.Files.Clear()
            let mutable incomingChecks = 0
            let mutable outgoingCalls = 0
            let mutable confirmationCalls = 0

            let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                {
                    EnumerateIncoming =
                        fun _ _ _ ->
                            incomingChecks <- incomingChecks + 1
                            Task.FromResult Array.empty
                    Verify =
                        fun _ _ ->
                            outgoingCalls <- outgoingCalls + 1
                            Task.FromResult ExactRelationshipPresence.Absent
                    EnsureAbsent =
                        fun _ _ ->
                            outgoingCalls <- outgoingCalls + 1
                            Task.FromResult ExactRelationshipWriteOutcome.AlreadyConverged
                    ReleaseManifest =
                        fun _ _ _ _ ->
                            outgoingCalls <- outgoingCalls + 1
                            Task.FromResult Grace.Actors.DirectoryVersion.Released
                    BatchLimit = 100
                    ConfirmManifestRelease =
                        fun _ _ _ ->
                            outgoingCalls <- outgoingCalls + 1
                            confirmationCalls <- confirmationCalls + 1
                            Task.CompletedTask
                }

            let! disposition =
                Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith
                    dependencies
                    dto
                    (EventMetadata.New "directory-delete-no-outgoing" "unit-test")
                    CancellationToken.None

            Assert.That(disposition, Is.EqualTo(Grace.Actors.DirectoryVersion.PhysicalDeletionDisposition.ReadyToClear))
            Assert.That(incomingChecks, Is.EqualTo(1))
            Assert.That(confirmationCalls, Is.Zero, "No release confirmation without outgoing evidence.")
            Assert.That(outgoingCalls, Is.Zero)
        }

    /// #1158: a logically deleted Reference is still retained until its physical deletion, which now releases what
    /// accounting adds, so accounting records its root and manifest the same as for a live one. Only the automatic
    /// expiry reminder skips it, because a deleted Reference already has its physical-deletion reminder.
    [<Test>]
    member _.AccountingContinuesForALogicallyDeletedReferenceButSchedulesNoExpiry() =
        task {
            let exactWrites = ResizeArray<ExactRelationship>()
            let manifestWrites = ResizeArray<DirectoryVersionManifestRelationship>()
            let mutable expiryReminders = 0

            let dependencies: ManifestContributionAccountingDependencies =
                {
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> Task.CompletedTask
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    GetReference =
                        fun _ _ _ ->
                            Task.FromResult
                                { ReferenceDto.Default with
                                    ReferenceId = referenceId
                                    RepositoryId = repositoryId
                                    DirectoryId = currentDirectoryVersionId
                                    ReferenceType = ReferenceType.Save
                                    UpdatedAt = Some(getCurrentInstant ())
                                    DeletedAt = Some(getCurrentInstant ())
                                }
                    GetDirectoryVersion = fun _ _ _ -> Task.FromResult(currentDirectoryVersionDto ())
                    ExactRelationships = recordingStore exactWrites (ResizeArray<string>())
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun _ _ _ _ ->
                            expiryReminders <- expiryReminders + 1
                            Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ _ ->
                            manifestWrites.Add(relationship)
                            Task.CompletedTask
                }

            do! handleReferenceCreatedWith dependencies CancellationToken.None (staleCreatedEvent ReferenceType.Save)

            Assert.That(
                exactWrites,
                Is.EqualTo<ExactRelationship array>(
                    [|
                        ExactRelationship.ReferenceRoot
                            { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }
                    |]
                ),
                "A deleted Reference's root is still recorded."
            )

            Assert.That(
                manifestWrites,
                Is.EqualTo<DirectoryVersionManifestRelationship array>([| currentManifestRelationship |]),
                "Its manifest is still counted."
            )

            Assert.That(expiryReminders, Is.Zero, "A logically deleted Reference gets no automatic-expiry reminder.")
        }

    /// #1158: a DirectoryVersion that a retained Reference still reaches is never reclaimed. Its reclaim looks at the
    /// incoming partition first and, finding an edge, changes nothing: no condemn, no release, no edge removed.
    [<Test>]
    member _.ReclaimKeepsADirectoryVersionARetainedReferenceStillReaches() =
        task {
            let dto = currentDirectoryVersionDto ()
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship
            let present = HashSet<ExactRelationship>([| manifestEdge |])

            let incoming =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

            let calls = ResizeArray<string>()
            let dependencies, condemn, scheduleChild = recordingReclaim present [| incoming |] calls

            let! outcome =
                DirectoryVersionActor.reclaimWith
                    dependencies
                    false
                    condemn
                    scheduleChild
                    dto
                    (EventMetadata.New "reclaim-reachable" "unit-test")
                    0
                    CancellationToken.None

            Assert.That(outcome.Disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.BlockedByIncomingRelationship))
            Assert.That(calls, Is.EqualTo<string array>([| "check-incoming" |]), "A reachable DirectoryVersion is only looked at.")
            Assert.That(present.Contains manifestEdge, Is.True)
        }

    /// #1158: a root that retained References still hold is kept when the Cosmos store reads their edges. The store
    /// gets each query row as the Cosmos SDK hands it over: the projected document, deserialized with Grace's Cosmos
    /// serializer options. Byte accounting can't see this, since the lost root carries no manifest of its own.
    [<Test>]
    member _.ReclaimKeepsARootWhoseRetainedEdgesComeFromTheCosmosStore() =
        task {
            let dto = currentDirectoryVersionDto ()
            let secondReferenceId = Guid.Parse("88888888-7290-4000-8000-888888888888")

            let retainedEdges =
                [| referenceId; secondReferenceId |]
                |> Array.map (fun holder ->
                    ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = holder })

            // The query projects `c.id, c.PartitionKey` from each stored edge.
            let queryRow relationship =
                match ExactRelationshipKey.create relationship with
                | Ok key ->
                    Text.Json.JsonSerializer.Deserialize<ExactRelationshipDocument>(
                        sprintf """{"id":"%s","PartitionKey":"%s"}""" key.ItemId key.PartitionKey,
                        Constants.JsonSerializerOptions
                    )
                    |> box
                | Error error -> invalidOp error

            let container =
                RecordingCosmosContainer (fun _ ->
                    [
                        Ok(retainedEdges |> Array.map queryRow)
                    ])

            let store = CosmosExactRelationshipStore(container) :> IExactRelationshipStore
            let calls = ResizeArray<string>()
            let recording, condemn, scheduleChild = recordingReclaim (HashSet<ExactRelationship>()) Array.empty calls

            let dependencies =
                { recording with
                    EnumerateIncoming =
                        fun repository directoryVersion cancellationToken ->
                            calls.Add "check-incoming"
                            DirectoryVersionActor.readIncomingRelationship store repository directoryVersion cancellationToken
                }

            let! outcome =
                DirectoryVersionActor.reclaimWith
                    dependencies
                    false
                    condemn
                    scheduleChild
                    dto
                    (EventMetadata.New "reclaim-cosmos-rows" "unit-test")
                    0
                    CancellationToken.None

            Assert.That(outcome.Disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.BlockedByIncomingRelationship))
            Assert.That(calls, Is.EqualTo<string array>([| "check-incoming" |]), "A held root is never condemned or released.")
        }

    /// #1401: a page of incoming edges whose rows the Cosmos store can't read as canonical keys fails the whole read.
    /// Dropping the row would read as "nothing points here" and let reclaim proceed.
    [<TestCase("missing-partition-key", 5)>]
    [<TestCase("missing-id", 5)>]
    [<TestCase("empty-row", 5)>]
    [<TestCase("non-canonical-key", 5)>]
    [<TestCase("unknown-item-prefix", 5)>]
    [<TestCase("bad-row-after-valid-row", 5)>]
    [<TestCase("bad-row-past-the-read-bound", 1)>]
    member _.CosmosStoreFailsAPageWithAnUnreadableRow(case: string, maximumCount: int) =
        task {
            let key = cosmosRowKey referenceId
            let valid = cosmosQueryRow $"""{{"id":"{key.ItemId}","PartitionKey":"{key.PartitionKey}"}}"""
            let missingPartitionKey = cosmosQueryRow $"""{{"id":"{key.ItemId}"}}"""

            let rows =
                match case with
                | "missing-partition-key" -> [| missingPartitionKey |]
                | "missing-id" ->
                    [|
                        cosmosQueryRow $"""{{"PartitionKey":"{key.PartitionKey}"}}"""
                    |]
                | "empty-row" -> [| cosmosQueryRow "{}" |]
                | "non-canonical-key" ->
                    [|
                        cosmosQueryRow $"""{{"id":"{key.ItemId.ToUpperInvariant()}","PartitionKey":"{key.PartitionKey}"}}"""
                    |]
                | "unknown-item-prefix" ->
                    let itemId = key.ItemId.Substring(key.ItemId.IndexOf(':'))

                    [|
                        cosmosQueryRow $"""{{"id":"Unknown{itemId}","PartitionKey":"{key.PartitionKey}"}}"""
                    |]
                | _ -> [| valid; missingPartitionKey |]

            let container = RecordingCosmosContainer(fun _ -> [ Ok rows ])
            let store = CosmosExactRelationshipStore(container) :> IExactRelationshipStore

            let! _ =
                Assert.ThrowsAsync<InvalidOperationException>(
                    Func<Task>(fun () -> store.EnumerateAsync(incomingRootPartition, readBound maximumCount, None, CancellationToken.None))
                )

            Assert.That(container.PagesRead, Is.EqualTo(1))
        }

    /// #1401: the Cosmos store's unreadable-row check leaves valid pages, empty pages, paging, and failed or canceled
    /// reads as they were.
    [<TestCase("valid-rows", ExpectedResult = "rows=2 exact=True token=none reads=1")>]
    [<TestCase("valid-rows-past-the-read-bound", ExpectedResult = "rows=1 exact=True token=none reads=1")>]
    [<TestCase("valid-page-with-more", ExpectedResult = "rows=1 exact=True token=more reads=1")>]
    [<TestCase("empty-page-with-more", ExpectedResult = "rows=0 exact=True token=more reads=1")>]
    [<TestCase("empty-last-page", ExpectedResult = "rows=0 exact=True token=none reads=1")>]
    [<TestCase("empty-partition", ExpectedResult = "rows=0 exact=True token=none reads=0")>]
    [<TestCase("read-canceled", ExpectedResult = "threw=OperationCanceledException reads=1")>]
    [<TestCase("read-failed", ExpectedResult = "threw=TimeoutException reads=1")>]
    member _.CosmosStoreKeepsValidAndEmptyPagesAndReadFailures(case: string) =
        task {
            let secondReferenceId = Guid.Parse("88888888-7290-4000-8000-888888888888")

            let validRow holder =
                let key = cosmosRowKey holder
                cosmosQueryRow $"""{{"id":"{key.ItemId}","PartitionKey":"{key.PartitionKey}"}}"""

            let edge holder =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = holder }

            let both =
                [|
                    validRow referenceId
                    validRow secondReferenceId
                |]

            let pages, maximumCount, expected =
                match case with
                | "valid-rows" ->
                    [ Ok both ],
                    5,
                    [|
                        edge referenceId
                        edge secondReferenceId
                    |]
                | "valid-rows-past-the-read-bound" -> [ Ok both ], 1, [| edge referenceId |]
                | "valid-page-with-more" -> [ Ok [| both[0] |]; Ok [| both[1] |] ], 1, [| edge referenceId |]
                | "empty-page-with-more" -> [ Ok Array.empty; Ok both ], 1, Array.empty
                | "empty-last-page" -> [ Ok Array.empty ], 1, Array.empty
                | "empty-partition" -> [], 1, Array.empty
                | "read-canceled" ->
                    [
                        Error(OperationCanceledException() :> exn)
                    ],
                    1,
                    Array.empty
                | _ -> [ Error(TimeoutException() :> exn) ], 1, Array.empty

            let container = RecordingCosmosContainer(fun _ -> pages)
            let store = CosmosExactRelationshipStore(container) :> IExactRelationshipStore

            try
                let! page = store.EnumerateAsync(incomingRootPartition, readBound maximumCount, None, CancellationToken.None)

                let token =
                    page.ContinuationToken
                    |> Option.defaultValue "none"

                return $"rows={page.Relationships.Length} exact={page.Relationships = expected} token={token} reads={container.PagesRead}"
            with
            | ex -> return $"threw={ex.GetType().Name} reads={container.PagesRead}"
        }

    /// #1158: an unreachable DirectoryVersion is condemned before anything is released, and each child edge is removed
    /// before that child gets its reclaim reminder. A retry of a condemned DirectoryVersion skips the incoming check,
    /// so a late edge can't strand a half-released tree, and doesn't condemn it again.
    [<Test>]
    member _.ReclaimCondemnsFirstAndHandsEachChildItsReminderAfterItsEdgeIsGone() =
        task {
            let childDirectoryVersionId = Guid.Parse("bbbbbbbb-7290-4000-8000-bbbbbbbbbbbb")
            let dto = currentDirectoryVersionDto ()
            dto.DirectoryVersion.Directories.Add(childDirectoryVersionId)
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship

            let childEdge =
                ExactRelationship.ParentChild
                    { RepositoryId = repositoryId; ParentDirectoryVersionId = currentDirectoryVersionId; ChildDirectoryVersionId = childDirectoryVersionId }

            let present = HashSet<ExactRelationship>([| manifestEdge; childEdge |])
            let calls = ResizeArray<string>()
            let dependencies, condemn, scheduleChild = recordingReclaim present Array.empty calls
            let metadata = EventMetadata.New "reclaim-unreachable" "unit-test"

            let! outcome = DirectoryVersionActor.reclaimWith dependencies false condemn scheduleChild dto metadata 0 CancellationToken.None

            Assert.That(outcome.Disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.ReadyToClear))

            Assert.That(
                calls,
                Is.EqualTo<string array>(
                    [|
                        "check-incoming"
                        "condemn"
                        "release"
                        "remove:DirectoryVersionManifest"
                        "confirm"
                        "remove:ParentChild"
                        $"schedule-child:{childDirectoryVersionId}"
                    |]
                )
            )

            // The retry of a condemned DirectoryVersion, with a late edge in its incoming partition.
            let lateIncoming =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

            let retryCalls = ResizeArray<string>()
            let dependencies, condemn, scheduleChild = recordingReclaim present [| lateIncoming |] retryCalls
            let condemned = { dto with DeletedAt = Some(getCurrentInstant ()) }

            let! retried = DirectoryVersionActor.reclaimWith dependencies false condemn scheduleChild condemned metadata 0 CancellationToken.None

            Assert.That(retried.Disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.ReadyToClear))

            Assert.That(
                retryCalls,
                Is.EqualTo<string array>(
                    [|
                        "confirm"
                        $"schedule-child:{childDirectoryVersionId}"
                    |]
                ),
                "A condemned retry skips the check and the condemn, and repeats each confirmation and hand-off, which are idempotent."
            )
        }

    /// #1401 15A: a directory with more files and child links than one delivery may handle is reclaimed over several
    /// deliveries of its reminder, each continuing from the position the one before it saved. The walk reads each edge
    /// once, then reads them all once more to verify nothing came back: 2n reads over ceil(2n / 100) deliveries, at
    /// most 100 of each kind of I/O per delivery, and no confirmation or hand-off made twice. After a restart the next
    /// delivery reads from where the last one stopped, not from the start.
    [<TestCase(30, 70, false, ExpectedResult = "deliveries=2 reads=200 repeats=0")>]
    [<TestCase(30, 71, false, ExpectedResult = "deliveries=3 reads=202 repeats=0")>]
    [<TestCase(0, 101, false, ExpectedResult = "deliveries=3 reads=202 repeats=0")>]
    [<TestCase(101, 0, false, ExpectedResult = "deliveries=3 reads=202 repeats=0")>]
    [<TestCase(40, 210, false, ExpectedResult = "deliveries=5 reads=500 repeats=0")>]
    [<TestCase(40, 210, true, ExpectedResult = "deliveries=5 reads=500 repeats=0")>]
    [<TestCase(0, 1000, false, ExpectedResult = "deliveries=20 reads=2000 repeats=0")>]
    [<TestCase(0, 1000, true, ExpectedResult = "deliveries=20 reads=2000 repeats=0")>]
    member _.ReclaimDeliveriesStayWithinTheLimitAndContinueWhereTheyStopped(fileCount: int, childCount: int, restart: bool) =
        task {
            let dto, edges = wideDirectoryVersion fileCount childCount
            let present = HashSet<ExactRelationship>(edges)
            let reclaim = batchedReclaim present DirectoryVersionActor.DefaultReclaimBatchSize String.Empty 0
            let! deliveries = deliverReclaimUntilClear reclaim dto restart ignore

            assertEachDeliveryWithinTheLimit deliveries

            let reads =
                reclaim.Log
                |> Seq.filter (fun (name, _) -> name = "edge-read")
                |> Seq.map snd
                |> Seq.toArray

            Assert.That(reads, Is.EqualTo(Array.append (edges.ToArray()) (edges.ToArray())), "Each edge is read once to work and once to verify.")

            Assert.That(
                deliveries
                |> Seq.map (fun delivery -> delivery.Disposition)
                |> Seq.toArray,
                Is.EqualTo(Array.append (Array.create (deliveries.Count - 1) "BatchLimitReached") [| "ReadyToClear" |])
            )

            Assert.That(present, Is.Empty, "Every file and child link is gone once the directory is clear.")
            Assert.That(reclaim.Released.Values |> Seq.forall ((=) 1), Is.True, "Each manifest is released once.")
            Assert.That(reclaim.Released.Count, Is.EqualTo fileCount)
            Assert.That(reclaim.Confirmed.Count, Is.EqualTo fileCount, "Each release is confirmed.")
            Assert.That(reclaim.Scheduled.Count, Is.EqualTo childCount, "Each child is handed its reclaim.")
            assertEveryFollowUpAfterItsRemoval reclaim edges
            return $"deliveries={deliveries.Count} reads={reads.Length} repeats={repeatedEffects reclaim}"
        }

    /// #1401 15A: a child link whose edge was never written (accounting hasn't run, or stopped) is still a child of the
    /// directory, so it is handed its reclaim like every other child: absent links before, between and after written
    /// ones, and in a list long enough to take many deliveries.
    [<TestCase(0, 5, "1,2")>]
    [<TestCase(2, 3, "3")>]
    [<TestCase(30, 71, "1,30,31,50,71")>]
    [<TestCase(0, 1000, "1,150,499,500,999,1000")>]
    member _.ReclaimHandsOffChildLinksWhoseEdgesWereNeverWritten(fileCount: int, childCount: int, neverWritten: string) =
        task {
            let dto, edges = wideDirectoryVersion fileCount childCount
            let present = HashSet<ExactRelationship>(edges)

            for child in neverWritten.Split(',') |> Array.map int do
                present.Remove edges[fileCount + child - 1]
                |> ignore

            let reclaim = batchedReclaim present DirectoryVersionActor.DefaultReclaimBatchSize String.Empty 0
            let! deliveries = deliverReclaimUntilClear reclaim dto false ignore

            assertEachDeliveryWithinTheLimit deliveries
            Assert.That(present, Is.Empty)
            Assert.That(reclaim.Scheduled.Count, Is.EqualTo childCount, "Every child, its link written or not, is handed its reclaim.")
            Assert.That(reclaim.Confirmed.Count, Is.EqualTo fileCount)
            assertEveryFollowUpAfterItsRemoval reclaim edges
        }

    /// #1401 15A: a delivery interrupted at any point (after any edge read, removal, release, confirmation or hand-off
    /// took effect, before it answered) saves nothing, so the reminder's next delivery redoes that delivery's positions.
    /// No confirmation or hand-off is lost, including for child links never written next to the interruption, and no
    /// delivery goes over the limit.
    [<TestCase("edge-read")>]
    [<TestCase("edge-delete")>]
    [<TestCase("release")>]
    [<TestCase("confirm")>]
    [<TestCase("schedule-child")>]
    member _.AnInterruptedReclaimDeliveryLosesNoFollowUp(failOnce: string) =
        task {
            let fileCount, childCount = 30, 171
            let neverWritten = [| 3; 70; 71; 100 |]
            let mutable windows = 0
            let mutable failAt = 1
            let mutable interrupted = true

            // Every occurrence of the effect, one interruption per run, until a run has none left to interrupt.
            while interrupted do
                let dto, edges = wideDirectoryVersion fileCount childCount
                let present = HashSet<ExactRelationship>(edges)

                for child in neverWritten do
                    present.Remove edges[fileCount + child - 1]
                    |> ignore

                let reclaim = batchedReclaim present DirectoryVersionActor.DefaultReclaimBatchSize failOnce failAt
                let! deliveries = deliverReclaimUntilClear reclaim dto false ignore

                interrupted <-
                    deliveries
                    |> Seq.exists (fun delivery -> delivery.Disposition = "Interrupted")

                if interrupted then windows <- windows + 1
                assertEachDeliveryWithinTheLimit deliveries
                Assert.That(present, Is.Empty, $"Interrupted at {failOnce} #{failAt}.")
                Assert.That(reclaim.Scheduled.Count, Is.EqualTo childCount, $"Interrupted at {failOnce} #{failAt}: every child is handed its reclaim.")
                Assert.That(reclaim.Confirmed.Count, Is.EqualTo fileCount, $"Interrupted at {failOnce} #{failAt}: every release is confirmed.")
                assertEveryFollowUpAfterItsRemoval reclaim edges
                failAt <- failAt + 1

            Assert.That(windows, Is.GreaterThan 0)
        }

    /// #1401 15A: an edge written again behind the walk (accounting that read a retained Reference just before it
    /// was deleted) is found when the verifying read reaches it. The walk goes back to that item, removes the edge and
    /// hands off or confirms again, and verifies every edge again from the start before the directory clears, as the
    /// old final read did. An edge written ahead of the walk is simply handled when the walk reaches it.
    /// Positions of this 201-item directory: 0-200 work, 201-401 verify; each delivery handles 100.
    [<TestCase(1,
               34,
               true,
               ExpectedResult = "BatchLimitReached;BatchLimitReached;OutgoingRelationshipStillPresent;BatchLimitReached;BatchLimitReached;BatchLimitReached;ReadyToClear")>]
    [<TestCase(3,
               150,
               true,
               ExpectedResult = "BatchLimitReached;BatchLimitReached;BatchLimitReached;OutgoingRelationshipStillPresent;BatchLimitReached;BatchLimitReached;ReadyToClear")>]
    [<TestCase(1, 150, false, ExpectedResult = "BatchLimitReached;BatchLimitReached;BatchLimitReached;BatchLimitReached;ReadyToClear")>]
    member _.AnEdgeWrittenAgainDuringReclaimIsFoundBeforeTheDirectoryClears(afterDelivery: int, item: int, writtenAtStart: bool) =
        task {
            let fileCount, childCount = 30, 171
            let dto, edges = wideDirectoryVersion fileCount childCount
            let present = HashSet<ExactRelationship>(edges)
            if not writtenAtStart then present.Remove edges[item] |> ignore
            let reclaim = batchedReclaim present DirectoryVersionActor.DefaultReclaimBatchSize String.Empty 0
            let returning = edges[item]

            let! deliveries = deliverReclaimUntilClear reclaim dto false (fun delivery -> if delivery = afterDelivery then present.Add returning |> ignore)

            assertEachDeliveryWithinTheLimit deliveries
            Assert.That(present, Is.Empty, "The edge written again is gone before the directory clears.")
            assertEveryFollowUpAfterItsRemoval reclaim edges

            let lastSweep =
                reclaim.Log
                |> Seq.filter (fun (name, _) -> name = "edge-read")
                |> Seq.map snd
                |> Seq.toArray
                |> fun reads -> reads[reads.Length - edges.Count ..]

            Assert.That(lastSweep, Is.EqualTo(edges.ToArray()), "Every edge is verified, in order, after the last one is removed.")

            return
                String.Join(
                    ";",
                    deliveries
                    |> Seq.map (fun delivery -> delivery.Disposition)
                )
        }

    /// #1401 7A: the batch limit is a Server setting. Unset or blank uses 100; anything but a positive integer is a
    /// configuration error that stops the Server from starting.
    [<TestCase(null, ExpectedResult = "Ok 100")>]
    [<TestCase("  ", ExpectedResult = "Ok 100")>]
    [<TestCase("250", ExpectedResult = "Ok 250")>]
    [<TestCase(" 1 ", ExpectedResult = "Ok 1")>]
    [<TestCase("0", ExpectedResult = "Error")>]
    [<TestCase("-5", ExpectedResult = "Error")>]
    [<TestCase("ten", ExpectedResult = "Error")>]
    [<TestCase("1.5", ExpectedResult = "Error")>]
    member _.ReclaimBatchSizeSettingMustBePositive(configured: string) =
        match DirectoryVersionActor.parseReclaimBatchSize configured with
        | Ok value -> $"Ok {value}"
        | Error error ->
            Assert.That(error, Does.Contain Grace.Shared.Constants.EnvironmentVariables.GraceReclaimBatchSize)
            "Error"

    /// Reference creation leaves the root relationship to background accounting. A root already reclaimed or
    /// marked for deletion must still fail validation, including after interrupted writes and stale reads.
    /// A stale activation can finish reclaim once it reads the winning condemn.
    [<TestCase("live-root")>]
    [<TestCase("reclaim-before-the-root-check")>]
    [<TestCase("reclaim-condemned-before-the-root-check")>]
    [<TestCase("condemn-reply-lost-before-the-root-check")>]
    [<TestCase("condemn-reply-lost-then-stale-read-before-the-root-check")>]
    [<TestCase("condemn-write-failed-then-release-interrupted")>]
    [<TestCase("competing-condemn")>]
    [<TestCase("competing-condemn-lagging-read")>]
    [<TestCase("competing-condemn-failed-read")>]
    [<TestCase("own-condemn")>]
    [<TestCase("own-condemn-lagging-read")>]
    [<TestCase("losing-condemn-held")>]
    [<TestCase("losing-condemn-held-lagging-read")>]
    [<TestCase("losing-condemn-unheld-control")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceCreationDefersRootAccountingAndRefusesReclaimedRoots(case: string) =
        task {
            let correlationId = $"root-validation-{case}"
            let metadata = EventMetadata.New correlationId "unit-test"
            let newReferenceId = Guid.Parse("cccccccc-7290-4000-8000-cccccccccccc")
            let parentDirectoryVersionId = Guid.Parse("dddddddd-7290-4000-8000-dddddddddddd")
            let counterKey = CounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship

            let rootEdge =
                ExactRelationship.ReferenceRoot
                    { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = newReferenceId }

            // The root holds the manifest, counted once, and nothing reaches it.
            let present = HashSet<ExactRelationship>([ manifestEdge ])
            let innerStore = inMemoryExactStore present
            // Runs once, after an incoming page is computed and before the caller sees it.
            let afterIncomingRead: (unit -> Task) option ref = ref None
            let mutable incomingReads = 0

            let exactRelationships =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, cancellationToken) = innerStore.EnsurePresentAsync(relationship, cancellationToken)
                    member _.EnsureAbsentAsync(relationship, cancellationToken) = innerStore.EnsureAbsentAsync(relationship, cancellationToken)
                    member _.VerifyAsync(relationship, cancellationToken) = innerStore.VerifyAsync(relationship, cancellationToken)

                    member _.EnumerateAsync(partition, bound, continuationToken, cancellationToken) =
                        task {
                            let! page = innerStore.EnumerateAsync(partition, bound, continuationToken, cancellationToken)
                            incomingReads <- incomingReads + 1

                            match afterIncomingRead.Value with
                            | Some run ->
                                afterIncomingRead.Value <- None
                                do! run ()
                            | None -> ()

                            return page
                        }
                }

            let counterDocument = ActorTestHarness.counterDocument ()

            counterDocument.Document <-
                Some(
                    box (
                        ActorTestHarness.toCosmosGrainDocument (
                            CounterTypes.RepositoryContentCounterState(addHolder CounterTypes.RepositoryContentCounterDto.Default "root-add")
                        )
                    )
                )

            let directoryDocuments =
                dict [ currentDirectoryVersionId,
                       directoryVersionDocument [ {
                                                      Event = DirectoryVersionEventType.Created (currentDirectoryVersionDto ()).DirectoryVersion
                                                      Metadata = metadata
                                                  } ]
                       parentDirectoryVersionId, directoryVersionDocument [] ]

            let storedReference = referenceDocument []
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>
            let failNextRelease = ref (case = "reclaim-condemned-before-the-root-check")
            let failNextConfirm = ref false
            let heldRoot = ref None
            let activateCounter () = ActorTestHarness.activateCounter counterDocument emptyRecentResults counterKey factory.Value

            let counter =
                ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                    if methodInfo.Name = "RemoveTrackedReference"
                       && failNextRelease.Value then
                        failNextRelease.Value <- false
                        raise (TimeoutException "The release was interrupted after the condemn.")

                    if methodInfo.Name = "CompleteRelationshipChange"
                       && failNextConfirm.Value then
                        failNextConfirm.Value <- false
                        raise (TimeoutException "The release's confirmation was interrupted.")

                    invokeOn (activateCounter ()) methodInfo arguments)

            /// Keep the activation's storage view observable across reminder deliveries.
            let activateWithState (directoryVersionId: DirectoryVersionId) state =
                let grain = DirectoryVersionActor.DirectoryVersionActor(state, exactRelationships)

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId)))
                    factory.Value
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> IDirectoryVersionActor

            /// Load the latest committed events into a new activation.
            let activateDirectoryVersion directoryVersionId =
                activateWithState
                    directoryVersionId
                    (directoryDocuments[directoryVersionId]
                        .Activate())

            /// Delivers the root's reclaim reminder to a fresh activation, as the reminder service would.
            let reclaimRoot () =
                (activateDirectoryVersion currentDirectoryVersionId)
                    .ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId correlationId)

            // Reuse the activation only when simulating a failed write on that activation.
            let directoryVersion (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo arguments ->
                    let target =
                        match heldRoot.Value with
                        | Some (held: IDirectoryVersionActor) when directoryVersionId = currentDirectoryVersionId -> held
                        | _ -> activateDirectoryVersion directoryVersionId

                    invokeOn target methodInfo arguments)

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        box counter
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        box (acceptingWorkflow correlationId)
                    elif grainInterface = typeof<IRepositoryStorageMeterActor> then
                        box (ActorTestHarness.acceptingStorageMeter ())
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        let directoryVersionId = unbox<Guid> key

                        box (
                            ActorTestHarness.turnGated<IGatedDirectoryVersionActor>
                                (SimulatedGrainTurns($"directoryversion/{directoryVersionId:N}", TimeSpan.FromSeconds 5.0))
                                (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId)))
                                (directoryVersion directoryVersionId)
                        )
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let createReference () =
                task {
                    let grain = Grace.Actors.Reference.ReferenceActor(storedReference.Activate(), exactRelationships)

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(newReferenceId)))
                        factory.Value
                        ignore

                    do! grain.OnActivateAsync CancellationToken.None

                    let command =
                        ReferenceCommand.Create(
                            newReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            currentDirectoryVersionId,
                            Sha256Hash "sha-current",
                            Blake3Hash "b3-current",
                            ReferenceType.Commit,
                            ReferenceText "created during reclaim",
                            [],
                            None
                        )

                    return! (grain :> IReferenceActor).Handle command metadata
                }

            let rootCount () =
                task {
                    let! stored = (activateCounter ()).Get correlationId
                    return stored.Count
                }

            do!
                ActorTestHarness.withActorContext factory.Value (fun () ->
                    task {
                        match case with
                        | "competing-condemn"
                        | "competing-condemn-lagging-read"
                        | "competing-condemn-failed-read"
                        | "own-condemn"
                        | "own-condemn-lagging-read" ->
                            let competing = case.StartsWith("competing-", StringComparison.Ordinal)
                            let lag = case.EndsWith("-lagging-read", StringComparison.Ordinal)
                            let doc = directoryDocuments[currentDirectoryVersionId]
                            doc.EnforceEtag <- true
                            let view = doc.Activate()
                            let original = view.Etag
                            let b = activateWithState currentDirectoryVersionId view
                            let reminder = reclaimReminder currentDirectoryVersionId "writer-B"
                            /// Redeliver the same reminder to B without reactivating it.
                            let deliver () = b.ReceiveReminderAsync reminder
                            let mutable reads = 0

                            doc.BeforeRead <-
                                fun () ->
                                    reads <- reads + 1

                                    if reads = 1
                                       && case = "competing-condemn-failed-read" then
                                        raise (TimeoutException "Recovery read failed.")

                            if competing then
                                // A commits with a distinct correlation ID even if both timestamps coincide.
                                failNextRelease.Value <- true
                                let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> reclaimRoot () :> Task))
                                Assert.That(failNextRelease.Value, Is.False)
                                Assert.That(view.Etag, Is.EqualTo original)
                            else
                                doc.AfterCommit <- fun _ -> raise (TimeoutException "B lost its reply.")

                            let! _ = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> deliver () :> Task))
                            let winner = doc.CurrentEtag
                            let events = storedDirectoryVersionEvents doc
                            Assert.That(events, Has.Length.EqualTo 2)
                            Assert.That(events[1].Metadata.CorrelationId, Is.EqualTo(if competing then correlationId else "writer-B"))
                            Assert.That(winner, Is.Not.EqualTo original)
                            Assert.That(doc.Writes, Is.EqualTo 1)
                            Assert.That(doc.RejectedWrites, Is.EqualTo(if competing then 1 else 0))
                            if lag then doc.StaleReads <- 1

                            if case = "competing-condemn-failed-read" then
                                let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> deliver () :> Task))
                                Assert.That(doc.ClearAttempts, Is.Zero)
                                Assert.That(present.Contains manifestEdge, Is.True)
                            elif lag then
                                match! deliver () with
                                | Error error ->
                                    Assert.That(error.Error, Does.Contain "still being confirmed")
                                    Assert.That(error.Properties["IsRetryable"], Is.EqualTo "true")
                                | Ok _ -> Assert.Fail("The unresolved activation cleared the root.")

                                Assert.That(doc.ClearAttempts, Is.Zero)
                                Assert.That(doc.CurrentEtag, Is.EqualTo winner)
                                Assert.That(present.Contains manifestEdge, Is.True, "Wait for a confirmed condemn before release.")

                                Assert.That(view.Etag, Is.EqualTo original)
                                Assert.That(view.State[1].Metadata.CorrelationId, Is.EqualTo "writer-B")

                            let! recovered = deliver ()

                            match recovered with
                            | Error error -> Assert.Fail($"B failed to recover: {error.Error}")
                            | Ok () -> ()

                            Assert.That(reads, Is.EqualTo(if lag || case = "competing-condemn-failed-read" then 2 else 1))

                            Assert.That(
                                doc.RejectedWrites,
                                Is.EqualTo(
                                    if case = "competing-condemn-failed-read" then 3
                                    elif competing then 2
                                    else 1
                                )
                            )

                            Assert.That(doc.ClearAttempts, Is.EqualTo 1)
                            Assert.That(doc.Document.IsNone, Is.True)
                            Assert.That(doc.Writes, Is.EqualTo 1)

                        | "losing-condemn-held"
                        | "losing-condemn-held-lagging-read"
                        | "losing-condemn-unheld-control" ->
                            let held = case.StartsWith("losing-condemn-held", StringComparison.Ordinal)
                            let lag = case.EndsWith("-lagging-read", StringComparison.Ordinal)
                            let doc = directoryDocuments[currentDirectoryVersionId]
                            doc.EnforceEtag <- true

                            let holder =
                                ExactRelationship.ReferenceRoot
                                    {
                                        RepositoryId = repositoryId
                                        RootDirectoryVersionId = currentDirectoryVersionId
                                        ReferenceId = Guid.Parse("eeeeeeee-7290-4000-8000-eeeeeeeeeeee")
                                    }

                            let view = doc.Activate()
                            let original = view.Etag
                            let b = activateWithState currentDirectoryVersionId view
                            let deliver () = b.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId "writer-B")

                            // After B reads no holder, A wins with SetRecursiveSize. In held cases a separate ReferenceRoot edge
                            // supplies the holder. Together they stand in for a committed root change. No Decision 36A pin is involved.
                            afterIncomingRead.Value <-
                                Some (fun () ->
                                    task {
                                        if held then present.Add holder |> ignore

                                        let! kept =
                                            (activateDirectoryVersion currentDirectoryVersionId)
                                                .Handle
                                                (DirectoryVersionCommand.SetRecursiveSize 7L)
                                                (EventMetadata.New "writer-A" "unit-test")

                                        Assert.That(Result.isOk kept, Is.True, $"A's write answered {kept}.")
                                    }
                                    :> Task)

                            let! _ = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> deliver () :> Task))
                            let winner = doc.CurrentEtag
                            Assert.That(winner, Is.Not.EqualTo original)
                            Assert.That(doc.RejectedWrites, Is.EqualTo 1, "B's condemn lost its conditional write.")
                            Assert.That(present.Contains manifestEdge, Is.True, "The losing delivery releases nothing.")

                            if lag then
                                doc.StaleReads <- 1

                                match! deliver () with
                                | Error error -> Assert.That(error.Error, Does.Contain "still being confirmed")
                                | Ok _ -> Assert.Fail("The unresolved activation finished the reclaim.")

                                Assert.That(present.Contains manifestEdge, Is.True, "An unresolved condemn releases nothing.")
                                Assert.That(doc.CurrentEtag, Is.EqualTo winner)

                            let! recovered = deliver ()
                            Assert.That(Result.isOk recovered, Is.True, $"B answered {recovered}.")

                            if held then
                                Assert.That(present.Contains manifestEdge, Is.True, "Reclaim released the held root's manifest edge.")
                                let events = storedDirectoryVersionEvents doc
                                Assert.That(events, Has.Length.EqualTo 2, "The held root must retain both events.")
                                Assert.That(events[1].Metadata.CorrelationId, Is.EqualTo "writer-A", "The winning write must survive.")
                                Assert.That(doc.ClearAttempts, Is.Zero, "Reclaim must never attempt to clear a held root.")
                                Assert.That(doc.CurrentEtag, Is.EqualTo winner)
                                Assert.That(incomingReads, Is.EqualTo 2, "B checks the holders again after it reloads.")
                                heldRoot.Value <- Some b
                            else
                                Assert.That(present.Contains manifestEdge, Is.False)
                                Assert.That(doc.Document.IsNone, Is.True, "Reclaim must clear the unheld root.")
                                Assert.That(doc.Writes, Is.EqualTo 2, "The successful condemn follows A's write.")
                                Assert.That(doc.ClearAttempts, Is.EqualTo 1)

                        | "reclaim-before-the-root-check" ->
                            let! reclaimed = reclaimRoot ()
                            Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                        | "reclaim-condemned-before-the-root-check" ->
                            let reclaim = reclaimRoot ()
                            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> reclaim :> Task))
                            ()
                        | "condemn-reply-lost-before-the-root-check"
                        | "condemn-reply-lost-then-stale-read-before-the-root-check" ->
                            // The condemn's write commits and its reply is lost. The root's activation stays the one
                            // the create reaches.
                            let rootDocument = directoryDocuments[currentDirectoryVersionId]
                            rootDocument.EnforceEtag <- true
                            let loseReply = ref true

                            rootDocument.AfterCommit <-
                                fun _ ->
                                    if loseReply.Value then
                                        loseReply.Value <- false
                                        raise (TimeoutException "The condemn's reply was lost.")

                            let held = activateDirectoryVersion currentDirectoryVersionId
                            heldRoot.Value <- Some held

                            let! completed =
                                task {
                                    try
                                        let! answered = held.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId correlationId)
                                        return Result.isOk answered
                                    with
                                    | _ -> return false
                                }

                            Assert.That(completed, Is.False, "A reclaim whose condemn reply was lost doesn't complete.")
                            Assert.That(loseReply.Value, Is.False, "The condemn's reply was lost.")
                            Assert.That(storedDirectoryVersionEvents rootDocument, Has.Length.EqualTo 2, "Storage holds the condemn.")

                            if case = "condemn-reply-lost-then-stale-read-before-the-root-check" then
                                // The activation's next read reaches a replica that hasn't seen the condemn yet.
                                rootDocument.StaleReads <- 1
                        | "condemn-write-failed-then-release-interrupted" ->
                            // The condemn's write never reaches storage.
                            let rootDocument = directoryDocuments[currentDirectoryVersionId]
                            let failWrite = ref true

                            rootDocument.BeforeCommit <-
                                fun _ ->
                                    if failWrite.Value then
                                        failWrite.Value <- false
                                        raise (TimeoutException "The condemn's write never reached storage.")

                            let held = activateDirectoryVersion currentDirectoryVersionId
                            heldRoot.Value <- Some held

                            let attempt () =
                                task {
                                    try
                                        let! answered = held.ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId correlationId)
                                        return Result.isOk answered
                                    with
                                    | _ -> return false
                                }

                            let! first = attempt ()
                            Assert.That(first, Is.False, "A reclaim whose condemn failed doesn't complete.")
                            Assert.That(storedDirectoryVersionEvents rootDocument, Has.Length.EqualTo 1, "Storage never got the condemn.")

                            // The retry on the same activation is interrupted after the manifest's release.
                            failNextConfirm.Value <- true
                            let! second = attempt ()
                            Assert.That(second, Is.False, "The interrupted retry doesn't complete.")
                            Assert.That(failNextConfirm.Value, Is.False, "The retry reached the release's confirmation.")

                            // The root's activation reloads before the create reaches it.
                            heldRoot.Value <- None
                        | _ -> ()

                        let! created = createReference ()

                        match case with
                        | "losing-condemn-held"
                        | "losing-condemn-held-lagging-read"
                        | "live-root" ->
                            Assert.That(Result.isOk created, Is.True, $"The create answered {created}.")
                            Assert.That(storedReference.Document.IsSome, Is.True, "The Reference was persisted.")
                            Assert.That(present.Contains rootEdge, Is.False, "Only background accounting should create the root relationship.")
                            Assert.That(present.Contains manifestEdge, Is.True, "The root's manifest edge is untouched.")
                            let! count = rootCount ()
                            Assert.That(count, Is.EqualTo 1L, "The root's manifest is still counted.")
                        | _ ->
                            match created with
                            | Ok _ -> Assert.Fail("A create naming a reclaimed root must fail.")
                            | Error error -> Assert.That(error.Error, Does.Contain "does not exist")

                            Assert.That(storedReference.Document, Is.Null.Or.EqualTo None, "The refused Reference never persisted.")
                            Assert.That(present.Contains rootEdge, Is.False, "A refused create leaves no root edge.")

                            if case = "reclaim-condemned-before-the-root-check" then
                                // A save that names the condemned root as an unchanged child is refused the same way.
                                let parent =
                                    nestedDirectoryVersionDto
                                        parentDirectoryVersionId
                                        (RelativePath ".")
                                        (List<DirectoryVersionId>([ currentDirectoryVersionId ]))
                                        (List<FileVersion>())

                                let! saved =
                                    (activateDirectoryVersion parentDirectoryVersionId)
                                        .Handle
                                        (DirectoryVersionCommand.Create(
                                            parent.DirectoryVersion,
                                            { Grace.Types.Repository.RepositoryDto.Default with RepositoryId = repositoryId }
                                        ))
                                        metadata

                                match saved with
                                | Ok _ -> Assert.Fail("A save naming a condemned child must fail.")
                                | Error error -> Assert.That(error.Error, Does.Contain "references missing child")

                                // The interrupted reclaim's retry completes it.
                                let! reclaimed = reclaimRoot ()
                                Assert.That(Result.isOk reclaimed, Is.True, $"The retried reclaim answered {reclaimed}.")
                            elif case = "condemn-reply-lost-before-the-root-check"
                                 || case = "condemn-reply-lost-then-stale-read-before-the-root-check"
                                 || case = "condemn-write-failed-then-release-interrupted" then
                                // A later activation reads what storage holds, and the reclaim's retry completes it.
                                heldRoot.Value <- None
                                let! reclaimed = reclaimRoot ()
                                Assert.That(Result.isOk reclaimed, Is.True, $"The retried reclaim answered {reclaimed}.")

                            Assert.That(storedDirectoryVersionEvents directoryDocuments[currentDirectoryVersionId], Is.Empty, "The root was reclaimed.")
                            Assert.That(present, Is.Empty, "Every edge is gone.")
                            let! count = rootCount ()
                            Assert.That(count, Is.EqualTo 0L, "The root's manifest was released once.")
                    })
        }

    /// #1158, #1160: Reference physical deletion hands its root to reclaim for a logically deleted Reference, the branch
    /// cascade, and for an expired Save or Checkpoint. The hand-off comes after the root edge is gone and before the
    /// Reference's state is cleared, under a stable id. An expiry redelivered after the state was cleared hands off
    /// nothing more: the first delivery already did. A Save's expiry that fires after its branch was deleted does
    /// nothing: the deletion's own reminder, due when the repository's logical-delete period ends, deletes the Reference
    /// and hands off its root. That holds when the delete's write committed but its reply was lost, and the expiry
    /// reaches the same activation before any reload. When that activation's next read reaches a replica that hasn't seen
    /// the delete, the expiry waits for a later delivery (#1401, Decision 45A). A deletion reminder whose logical delete
    /// never reached storage does nothing: the Reference is retained.
    [<TestCase("save-expiry")>]
    [<TestCase("checkpoint-expiry")>]
    [<TestCase("save-expiry-redelivered-after-clear")>]
    [<TestCase("branch-cascade")>]
    [<TestCase("save-expiry-after-branch-delete")>]
    [<TestCase("save-expiry-after-a-lost-delete-reply")>]
    [<TestCase("save-expiry-after-a-lost-delete-reply-and-a-stale-read")>]
    [<TestCase("deletion-reminder-after-an-uncommitted-delete")>]
    [<TestCase("losing-delete-reminder")>]
    [<TestCase("losing-delete-reminder-lagging-read")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferencePhysicalDeletionHandsItsRootToReclaim(case: string) =
        task {
            let correlationId = $"reference-hand-off-{case}"
            let metadata = EventMetadata.New correlationId "unit-test"

            let losing = case.StartsWith("losing-delete-reminder", StringComparison.Ordinal)
            let reminderCorrelationId = if losing then $"{correlationId}-delete" else correlationId

            let rootEdge =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

            // The first delivery removed the root edge and cleared the Reference before its reply was lost.
            let present =
                if case = "save-expiry-redelivered-after-clear" then
                    HashSet<ExactRelationship>()
                else
                    HashSet<ExactRelationship>([ rootEdge ])

            let exactRelationships = inMemoryExactStore present

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            currentDirectoryVersionId,
                            Sha256Hash "sha-current",
                            Blake3Hash "b3-current",
                            (if case = "checkpoint-expiry" then
                                 ReferenceType.Checkpoint
                             else
                                 ReferenceType.Save),
                            ReferenceText "hand-off",
                            [],
                            System.Text.Json.Serialization.Skippable.Skip
                        )
                    Metadata = metadata
                }

            let events =
                match case with
                | "save-expiry"
                | "checkpoint-expiry"
                | "save-expiry-after-a-lost-delete-reply"
                | "save-expiry-after-a-lost-delete-reply-and-a-stale-read"
                | "losing-delete-reminder"
                | "losing-delete-reminder-lagging-read"
                | "deletion-reminder-after-an-uncommitted-delete" -> [ created ]
                | "save-expiry-redelivered-after-clear" -> []
                | _ ->
                    [
                        created
                        { Event = ReferenceEventType.LogicalDeleted(true, "Branch is being deleted."); Metadata = metadata }
                    ]

            let storedReference = referenceDocument events
            let effects = ResizeArray<string>()
            let scheduled = ResizeArray<ReminderDto>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            let reminderFor (reminderId: Guid) =
                ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "GetOrAdd" ->
                        let reminder = unbox<ReminderDto> arguments[0]
                        Assert.That(reminder.ReminderId, Is.EqualTo reminderId)

                        effects.Add($"schedule-reclaim (root edge present: {present.Contains rootEdge}; reference stored: {storedReference.Document.IsSome})")

                        scheduled.Add reminder
                        box (Task.FromResult reminder)
                    | "Create" ->
                        // The logical delete schedules its own deletion reminder.
                        box Task.CompletedTask
                    | name -> failwith $"Unexpected reminder call {name}.")

            let branch =
                ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "MarkForRecompute" ->
                        effects.Add "mark-branch"
                        box Task.CompletedTask
                    | name -> failwith $"Unexpected branch call {name}.")

            let directoryVersion =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo _ -> failwith $"Unexpected DirectoryVersion call {methodInfo.Name}.")

            // The Repository was never deleted, so it holds no expiry.
            let repository =
                ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetExpiryHold" -> box (Task.FromResult<Instant option> None)
                    | name -> failwith $"Unexpected Repository call {name}.")

            let turns (grainType: string) (key: Guid) = SimulatedGrainTurns($"{grainType}/{key:N}", TimeSpan.FromSeconds 5.0)
            let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create(grainType), GrainIdKeyExtensions.CreateGuidKey(key))

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    let key = unbox<Guid> key

                    if grainInterface = typeof<IReminderActor> then
                        box (ActorTestHarness.turnGated<IGatedReminderActor> (turns "reminder" key) (grainId "reminder" key) (reminderFor key))
                    elif grainInterface = typeof<IRepositoryActor> then
                        box repository
                    elif grainInterface = typeof<IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> (turns "branch" key) (grainId "branch" key) branch)
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        box (
                            ActorTestHarness.turnGated<IGatedDirectoryVersionActor>
                                (turns "directoryversion" key)
                                (grainId "directoryversion" key)
                                directoryVersion
                        )
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // Expiry fires the Save's stable automatic reminder; the branch delete schedules a reminder of its own.
            let reminderId =
                match case with
                | "branch-cascade"
                | "losing-delete-reminder"
                | "losing-delete-reminder-lagging-read"
                | "deletion-reminder-after-an-uncommitted-delete" -> Guid.NewGuid()
                | _ -> Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryId referenceId

            let reminder =
                ReminderDto.CreateWithId
                    reminderId
                    Grace.Actors.Constants.ActorName.Reference
                    $"reference/{referenceId:N}"
                    ownerId
                    organizationId
                    repositoryId
                    ReminderTypes.PhysicalDeletion
                    (getCurrentInstant ())
                    (ReminderState.ReferencePhysicalDeletion
                        {
                            RepositoryId = repositoryId
                            BranchId = branchId
                            DirectoryVersionId = currentDirectoryVersionId
                            Sha256Hash = Sha256Hash "sha-current"
                            Blake3Hash = Blake3Hash "b3-current"
                            DeleteReason = case
                            CorrelationId = reminderCorrelationId
                        })
                    reminderCorrelationId

            let answered = ref None

            do!
                ActorTestHarness.withActorContext factory.Value (fun () ->
                    task {
                        let activateReference () =
                            task {
                                let grain = Grace.Actors.Reference.ReferenceActor(storedReference.Activate(), exactRelationships)

                                ActorTestHarness.attachGrain
                                    grain
                                    (GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(referenceId)))
                                    factory.Value
                                    ignore

                                do! grain.OnActivateAsync CancellationToken.None
                                return grain :> IReferenceActor
                            }

                        let! grain = activateReference ()

                        let deleteLogical () =
                            let deleteMetadata = EventMetadata.New $"{correlationId}-delete" "unit-test"
                            deleteMetadata.Properties[ "RepositoryLogicalDeleteDays" ] <- "30.00"
                            grain.Handle (ReferenceCommand.DeleteLogical(true, "Branch is being deleted.")) deleteMetadata

                        let! reminderTarget =
                            task {
                                match case with
                                | _ when losing ->
                                    // B scheduled this reminder, but only A's logical delete committed.
                                    storedReference.EnforceEtag <- true
                                    let! a = activateReference ()
                                    let delete = ReferenceCommand.DeleteLogical(true, "Branch is being deleted.")
                                    let winner = EventMetadata.New "writer-A" "unit-test"
                                    winner.Properties[ "RepositoryLogicalDeleteDays" ] <- "30.00"
                                    let! committed = a.Handle delete winner
                                    Assert.That(Result.isOk committed, Is.True, $"A answered {committed}.")
                                    let! rejected = deleteLogical ()
                                    Assert.That(Result.isError rejected, Is.True)
                                    Assert.That(storedReference.RejectedWrites, Is.EqualTo 1)

                                    if case = "losing-delete-reminder-lagging-read" then
                                        storedReference.StaleReads <- 1

                                        match! grain.ReceiveReminderAsync reminder with
                                        | Error error -> Assert.That(error.Properties["IsRetryable"], Is.EqualTo "true")
                                        | Ok () -> Assert.Fail("The deletion reminder finished before reading the winning delete.")

                                        Assert.That(present.Contains rootEdge, Is.True)
                                        Assert.That(scheduled, Is.Empty)

                                    return grain
                                | "save-expiry-after-a-lost-delete-reply"
                                | "save-expiry-after-a-lost-delete-reply-and-a-stale-read" ->
                                    // The branch delete's write commits, and its reply is lost.
                                    storedReference.EnforceEtag <- true
                                    let loseReply = ref true

                                    storedReference.AfterCommit <-
                                        fun _ ->
                                            if loseReply.Value then
                                                loseReply.Value <- false
                                                raise (TimeoutException "The delete's reply was lost.")

                                    let! deleted = deleteLogical ()

                                    Assert.That(Result.isOk deleted, Is.False, "The delete's caller saw a failure.")
                                    Assert.That(loseReply.Value, Is.False, "The delete's reply was lost.")

                                    let storedEvents = unbox<List<ReferenceEvent>> storedReference.Document.Value

                                    Assert.That(
                                        storedEvents
                                        |> Seq.exists (fun stored ->
                                            match stored.Event with
                                            | ReferenceEventType.LogicalDeleted _ -> true
                                            | _ -> false),
                                        Is.True,
                                        "Storage holds the logical delete."
                                    )

                                    if case = "save-expiry-after-a-lost-delete-reply-and-a-stale-read" then
                                        // The next read reaches a replica that hasn't seen the delete yet, so the expiry
                                        // waits. The delivery below reads the delete and skips the expiry.
                                        storedReference.StaleReads <- 1

                                        match! grain.ReceiveReminderAsync reminder with
                                        | Error error -> Assert.That(error.Properties["IsRetryable"], Is.EqualTo "true")
                                        | Ok () -> Assert.Fail("The expiry finished before reading the delete.")

                                        Assert.That(storedReference.StaleReads, Is.Zero, "The read reached the older record.")
                                        Assert.That(present.Contains rootEdge, Is.True)
                                        Assert.That(scheduled, Is.Empty)

                                    return grain
                                | "deletion-reminder-after-an-uncommitted-delete" ->
                                    // The branch delete schedules its deletion reminder, and its write never reaches storage.
                                    let failWrite = ref true

                                    storedReference.BeforeCommit <-
                                        fun _ ->
                                            if failWrite.Value then
                                                failWrite.Value <- false
                                                raise (TimeoutException "The delete's write never reached storage.")

                                    let! deleted = deleteLogical ()

                                    Assert.That(Result.isOk deleted, Is.False, "The delete's caller saw a failure.")
                                    Assert.That(failWrite.Value, Is.False, "The delete's write failed.")

                                    Assert.That(
                                        unbox<List<ReferenceEvent>> storedReference.Document.Value,
                                        Has.Count.EqualTo 1,
                                        "Storage holds only the create."
                                    )

                                    // The deletion reminder is due when the logical-delete period ends, long after this
                                    // activation is gone.
                                    return! activateReference ()
                                | _ -> return grain
                            }

                        let! result =
                            task {
                                try
                                    return! reminderTarget.ReceiveReminderAsync reminder
                                with
                                | ex -> return Error(GraceError.Create $"The reminder threw {ex.GetType().Name}: {ex.Message}" correlationId)
                            }

                        answered.Value <- Some result

                        if losing then
                            Assert.That(storedReference.RejectedWrites, Is.EqualTo 2)
                            Assert.That(storedReference.Writes, Is.EqualTo 1)
                            Assert.That(storedReference.ClearAttempts, Is.Zero)
                    })

            match case with
            | "save-expiry-after-branch-delete"
            | "save-expiry-after-a-lost-delete-reply"
            | "save-expiry-after-a-lost-delete-reply-and-a-stale-read"
            | "losing-delete-reminder"
            | "losing-delete-reminder-lagging-read"
            | "deletion-reminder-after-an-uncommitted-delete" ->
                Assert.That(present.Contains rootEdge, Is.True, "The Reference keeps its root until its logical-delete period ends.")
                Assert.That(storedReference.Document.IsSome, Is.True, "The Reference stays stored until its own deletion reminder.")
                Assert.That(scheduled, Is.Empty, "Nothing is handed to reclaim early.")
                Assert.That(effects, Is.Empty)
            | "save-expiry-redelivered-after-clear" ->
                Assert.That(present, Is.Empty, "The root edge stays gone.")
                Assert.That(storedReference.Document.IsNone, Is.True, "Nothing is stored for the Reference.")
                Assert.That(scheduled, Is.Empty, "A Reference with no stored state hands nothing to reclaim.")
                Assert.That(effects, Is.EqualTo<string array>([| "mark-branch" |]))
            | _ ->
                Assert.That(present, Is.Empty, "Physical deletion removes the Reference's root edge.")
                Assert.That(storedReference.Document.IsNone, Is.True, "Physical deletion clears the Reference's state.")

                Assert.That(
                    effects,
                    Is.EqualTo<string array>(
                        [|
                            "schedule-reclaim (root edge present: False; reference stored: True)"
                            "mark-branch"
                        |]
                    ),
                    "The root edge is gone before the hand-off, and the Reference is cleared after it."
                )

                let handOff = scheduled |> Seq.exactlyOne

                Assert.That(handOff.ReminderId, Is.EqualTo(DirectoryVersionActor.rootReclaimReminderId repositoryId referenceId currentDirectoryVersionId))
                Assert.That(handOff.ActorName, Is.EqualTo Grace.Actors.Constants.ActorName.DirectoryVersion)
                Assert.That(handOff.ActorId, Does.EndWith $"/{currentDirectoryVersionId:N}")
                Assert.That(handOff.ReminderType, Is.EqualTo ReminderTypes.PhysicalDeletion)

                match handOff.State with
                | ReminderState.DirectoryVersionPhysicalDeletion _ -> ()
                | other -> Assert.Fail($"The hand-off carries {other}.")

            match answered.Value with
            | Some result -> Assert.That(Result.isOk result, Is.True, $"The reminder answered {result}.")
            | None -> Assert.Fail("The reminder never answered.")
        }

    /// #1398: a blocked PromotionSet's conflicts are read through `/promotion-set/get` by the root IDs it recorded, after
    /// its input Reference is physically deleted and the root's reclaim is delivered. While another Reference holds that
    /// root, the caller gets the submitted file's original hashes. With no other holder the root and its child are gone,
    /// and the answer says the incoming version is unavailable instead of substituting another one. The holder is an
    /// ordinary ReferenceRoot: a PromotionSet doesn't retain its own roots yet.
    [<TestCase(true)>]
    [<TestCase(false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConflictInspectionReadsRecordedRootsAfterTheInputReferenceIsDeleted(anotherReferenceHoldsRoot: bool) =
        task {
            let correlationId = "input-reference-deleted"
            let metadata = EventMetadata.New correlationId "unit-test"
            let promotionSetId = Guid.NewGuid()
            let path = RelativePath "nested/private.bin"

            /// Stores a root whose nested child holds the conflicting file, and returns the root's and child's documents.
            let storeTree rootId (hash: string) =
                let childId = Guid.NewGuid()
                let file = FileVersion.CreateWithHashes path (Sha256Hash hash) (Blake3Hash hash) "" true 4L
                let child = nestedDirectoryVersionDto childId (RelativePath "nested") (List<DirectoryVersionId>()) (List<FileVersion>([ file ]))
                let root = nestedDirectoryVersionDto rootId (RelativePath ".") (List<DirectoryVersionId>([ childId ])) (List<FileVersion>())

                [ root; child ]
                |> List.map (fun dto ->
                    dto.DirectoryVersion.DirectoryVersionId,
                    directoryVersionDocument [ { Event = DirectoryVersionEventType.Created dto.DirectoryVersion; Metadata = metadata } ])

            let baseHash, accumulatedHash, incomingHash = String.replicate 64 "1", String.replicate 64 "2", String.replicate 64 "3"
            let baseRootId, accumulatedRootId, incomingRootId = Guid.NewGuid(), Guid.NewGuid(), currentDirectoryVersionId
            let incomingTree = storeTree incomingRootId incomingHash

            let directoryDocuments =
                dict (
                    storeTree baseRootId baseHash
                    @ storeTree accumulatedRootId accumulatedHash
                      @ incomingTree
                )

            let rootEdge holder = ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = incomingRootId; ReferenceId = holder }

            let childEdge =
                ExactRelationship.ParentChild
                    { RepositoryId = repositoryId; ParentDirectoryVersionId = incomingRootId; ChildDirectoryVersionId = fst incomingTree[1] }

            let present = HashSet<ExactRelationship>([ rootEdge referenceId; childEdge ])

            if anotherReferenceHoldsRoot then
                present.Add(rootEdge (Guid.NewGuid())) |> ignore

            let exactRelationships = inMemoryExactStore present

            let storedReference =
                referenceDocument [ {
                                        Event =
                                            ReferenceEventType.Created(
                                                referenceId,
                                                ownerId,
                                                organizationId,
                                                repositoryId,
                                                branchId,
                                                incomingRootId,
                                                Sha256Hash $"sha-{incomingRootId:N}",
                                                Blake3Hash $"b3-{incomingRootId:N}",
                                                ReferenceType.Promotion,
                                                ReferenceText "submitted",
                                                [],
                                                System.Text.Json.Serialization.Skippable.Skip
                                            )
                                        Metadata = metadata
                                    }
                                    { Event = ReferenceEventType.LogicalDeleted(true, "Branch is being deleted."); Metadata = metadata } ]

            let reclaims = Queue<ReminderDto>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>
            let mutable promotionSet = Unchecked.defaultof<IPromotionSetActor>

            /// Every call loads the stored document into a new activation, as it would after a restart.
            let activateDirectoryVersion (directoryVersionId: DirectoryVersionId) =
                let grain =
                    DirectoryVersionActor.DirectoryVersionActor(
                        directoryDocuments[directoryVersionId]
                            .Activate(),
                        exactRelationships
                    )

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId)))
                    factory.Value
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> IDirectoryVersionActor

            let activateReference () =
                task {
                    let grain = Grace.Actors.Reference.ReferenceActor(storedReference.Activate(), exactRelationships)

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(referenceId)))
                        factory.Value
                        ignore

                    do! grain.OnActivateAsync CancellationToken.None
                    return grain :> IReferenceActor
                }

            // No Reference grain is reachable, so an inspection that needs the original Reference fails.
            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    let key = unbox<Guid> key
                    let grainId = GrainId.Create(GrainType.Create(grainInterface.Name), GrainIdKeyExtensions.CreateGuidKey(key))
                    let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.0)

                    if grainInterface = typeof<IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId (activateDirectoryVersion key))
                    elif grainInterface = typeof<IPromotionSetActor>
                         && key = promotionSetId then
                        box promotionSet
                    elif grainInterface = typeof<IBranchActor> then
                        box (
                            ActorTestHarness.turnGated<IGatedBranchActor>
                                turns
                                grainId
                                (ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
                                    match methodInfo.Name with
                                    | "MarkForRecompute" -> box Task.CompletedTask
                                    | name -> failwith $"Unexpected branch call {name}."))
                        )
                    elif grainInterface = typeof<IReminderActor> then
                        box (
                            ActorTestHarness.turnGated<IGatedReminderActor>
                                turns
                                grainId
                                (ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo arguments ->
                                    match methodInfo.Name with
                                    | "GetOrAdd" ->
                                        let reminder = unbox<ReminderDto> arguments[0]
                                        reclaims.Enqueue reminder
                                        box (Task.FromResult reminder)
                                    | name -> failwith $"Unexpected reminder call {name}."))
                        )
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            /// Loads the PromotionSet from its stored events.
            let activatePromotionSet (events: Grace.Actors.PromotionSet.StoredPromotionSetEvent list) =
                task {
                    let document =
                        StoredGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(
                            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
                            (fun json -> ActorTestHarness.fromCosmosGrainDocument (unbox<string> json)),
                            (fun () -> ResizeArray())
                        )

                    document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray events)))
                    let grain = Grace.Actors.PromotionSet.PromotionSetActor(document.Activate())
                    ActorTestHarness.attachGrain grain (GrainId.Create("promotionset", string promotionSetId)) factory.Value ignore
                    do! grain.OnActivateAsync CancellationToken.None
                    promotionSet <- grain
                }

            /// Reads the conflicts through the server's route handler as a caller who has only RepositoryRead.
            let inspect () =
                task {
                    use activity = new Diagnostics.Activity("inspect")
                    activity.Start() |> ignore

                    let evaluator =
                        { new Grace.Server.Security.IGracePermissionEvaluator with
                            member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check."
                            member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected visibility check."
                            member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected assignment read."

                            member _.CheckAsync(_, _, operation, _) =
                                Task.FromResult(
                                    Grace.Server.Security.Decided(
                                        if operation = Grace.Types.Authorization.Operation.RepositoryRead then
                                            Grace.Types.Authorization.Allowed "read"
                                        else
                                            Grace.Types.Authorization.Denied "no access"
                                    )
                                )
                        }

                    use services =
                        ServiceCollection()
                            .AddGiraffe()
                            .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                            .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                            .BuildServiceProvider()

                    let context = DefaultHttpContext()
                    context.RequestServices <- services
                    context.Request.Method <- "POST"
                    context.Request.Path <- PathString "/promotion-set/get"
                    context.Request.ContentType <- "application/json"
                    context.Items[ Constants.CorrelationId ] <- "inspect"

                    context.Items[ nameof GraceIds ] <-
                        { GraceIds.Default with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                            CorrelationId = "inspect"
                        }

                    let request: PromotionSet.ConflictInspectionRequest = { BlockedCorrelationId = "blocked"; Offset = 0; PageSize = 100; Path = "" }

                    let parameters =
                        Parameters.PromotionSet.GetPromotionSetParameters(PromotionSetId = string promotionSetId, ConflictInspection = Some request)

                    context.Request.Body <- new IO.MemoryStream(Text.Json.JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
                    use output = new IO.MemoryStream()
                    context.Response.Body <- output
                    let! _ = Grace.Server.PromotionSet.Get earlyReturn context
                    let body = Text.Encoding.UTF8.GetString(output.ToArray())
                    Assert.That(context.Response.StatusCode, Is.EqualTo 200, body)
                    let response = deserialize<GraceReturnValue<PromotionSet.PromotionSetDto>> body
                    return deserialize<PromotionSet.ConflictInspection> (serialize response.Properties["ConflictInspection"])
                }

            /// Requires the complete inventory, with the hash each recorded root held.
            let assertOriginalContent (inspection: PromotionSet.ConflictInspection) =
                Assert.That(inspection.Complete, Is.True, $"{inspection.Recovery}")
                let entry = List.exactlyOne inspection.Entries
                Assert.That(entry.RelativePath, Is.EqualTo(string path))
                Assert.That(entry.Kind, Is.EqualTo "modify/modify")
                Assert.That(entry.BaseSha256, Is.EqualTo(Some baseHash))
                Assert.That(entry.AccumulatedSha256, Is.EqualTo(Some accumulatedHash))
                Assert.That(entry.IncomingSha256, Is.EqualTo(Some incomingHash))

            do!
                ActorTestHarness.withActorContext factory.Value (fun () ->
                    task {
                        let previousProvider = Context.actorStateStorageProvider

                        try
                            Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                            let stored correlationId event : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                                {
                                    Event = event
                                    Metadata = EventMetadata.New correlationId "unit-test"
                                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                                }

                            let submitted =
                                [
                                    stored
                                        "create"
                                        (PromotionSet.PromotionSetEventType.Created(
                                            promotionSetId,
                                            ownerId,
                                            organizationId,
                                            repositoryId,
                                            Guid.NewGuid(),
                                            Visibility.ResourceVisibility.Public,
                                            Visibility.ResourceOwnership.RepositoryOwned,
                                            None
                                        ))
                                    stored
                                        "submit"
                                        (PromotionSet.PromotionSetEventType.InputPromotionsUpdated [ {
                                                                                                         BranchId = branchId
                                                                                                         ReferenceId = referenceId
                                                                                                         DirectoryVersionId = incomingRootId
                                                                                                     } ])
                                ]

                            // Replay assigns the step ID that the blocked computation names.
                            do! activatePromotionSet submitted
                            let! pending = promotionSet.Get "step"

                            let blocked =
                                { stored
                                      "blocked"
                                      (PromotionSet.PromotionSetEventType.Blocked(
                                          PromotionSet.PromotionSetBlockedReason.BinaryConflictRequiresManualOverride,
                                          None
                                      )) with
                                    BlockedDetails =
                                        System.Text.Json.Serialization.Skippable.Include
                                            {
                                                StepId = (List.exactlyOne pending.Steps).StepId
                                                Paths = [ path ]
                                                TotalCount = 1
                                                Inputs =
                                                    System.Text.Json.Serialization.Skippable.Include
                                                        { Base = baseRootId; Accumulated = accumulatedRootId; Incoming = incomingRootId }
                                            }
                                }

                            let history =
                                submitted
                                @ [
                                    stored "recompute" (PromotionSet.PromotionSetEventType.RecomputeStarted(Guid.NewGuid()))
                                    blocked
                                ]

                            do! activatePromotionSet history
                            let! before = inspect ()
                            assertOriginalContent before

                            let deletion =
                                ReminderDto.CreateWithId
                                    (Guid.NewGuid())
                                    Grace.Actors.Constants.ActorName.Reference
                                    $"reference/{referenceId:N}"
                                    ownerId
                                    organizationId
                                    repositoryId
                                    ReminderTypes.PhysicalDeletion
                                    (getCurrentInstant ())
                                    (ReminderState.ReferencePhysicalDeletion
                                        {
                                            RepositoryId = repositoryId
                                            BranchId = branchId
                                            DirectoryVersionId = incomingRootId
                                            Sha256Hash = Sha256Hash $"sha-{incomingRootId:N}"
                                            Blake3Hash = Blake3Hash $"b3-{incomingRootId:N}"
                                            DeleteReason = "Branch is being deleted."
                                            CorrelationId = correlationId
                                        })
                                    correlationId

                            let! reference = activateReference ()
                            let! deleted = reference.ReceiveReminderAsync deletion
                            Assert.That(Result.isOk deleted, Is.True, $"The Reference's deletion answered {deleted}.")
                            Assert.That(storedReference.Document.IsNone, Is.True, "The input Reference is physically deleted.")
                            Assert.That(present.Contains(rootEdge referenceId), Is.False, "The input Reference no longer holds the root.")

                            // Deliver the root's reclaim, then any child reclaim it hands off.
                            let delivered = List<DirectoryVersionId>()

                            while reclaims.Count > 0 do
                                let reminder = reclaims.Dequeue()

                                let directoryVersionId =
                                    incomingTree
                                    |> List.map fst
                                    |> List.find (fun id -> reminder.ActorId.EndsWith($"{id:N}", StringComparison.OrdinalIgnoreCase))

                                let! reclaimed =
                                    (activateDirectoryVersion directoryVersionId)
                                        .ReceiveReminderAsync reminder

                                Assert.That(Result.isOk reclaimed, Is.True, $"The reclaim answered {reclaimed}.")
                                delivered.Add directoryVersionId

                            // A restarted PromotionSet has only its stored events to read from.
                            do! activatePromotionSet history
                            let! after = inspect ()

                            if anotherReferenceHoldsRoot then
                                assertOriginalContent after
                                Assert.That(delivered, Is.EqualTo<DirectoryVersionId array>([| incomingRootId |]), "The held root hands its child no reclaim.")
                            else
                                Assert.That(delivered, Is.EqualTo<DirectoryVersionId list>(List.map fst incomingTree), "The root and its child are reclaimed.")

                                for _, document in incomingTree do
                                    Assert.That(document.Document.IsNone, Is.True, "Nothing is stored for the reclaimed tree.")

                                Assert.That(after.Complete, Is.False, "A missing input is never reported as a complete answer.")
                                Assert.That(after.Recovery.Value, Does.Contain "The incoming DirectoryVersion or a descendant is unavailable.")
                                let entry = List.exactlyOne after.Entries
                                Assert.That(entry.RelativePath, Is.EqualTo(string path), "The saved path is still reported.")
                                Assert.That(entry.IncomingSha256, Is.EqualTo(None: string option), "No other version stands in for the submitted file.")
                        finally
                            Context.setActorStateStorageProvider previousProvider
                    })
        }

    /// #1158: the reclaim's incoming check follows a page's continuation token. Cosmos can answer a partition query
    /// with an empty page that still has more to read, and that page doesn't mean nothing reaches the DirectoryVersion.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReclaimReadsPastAnEmptyIncomingPage() =
        task {
            let correlationId = "reclaim-empty-incoming-page"
            let metadata = EventMetadata.New correlationId "unit-test"
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship

            let rootEdge =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = currentDirectoryVersionId; ReferenceId = referenceId }

            let present = HashSet<ExactRelationship>([ manifestEdge; rootEdge ])
            let inner = inMemoryExactStore present
            let afterEmptyPage = "after-an-empty-page"
            let emptyPages = ref 0

            let exactRelationships =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, cancellationToken) = inner.EnsurePresentAsync(relationship, cancellationToken)
                    member _.EnsureAbsentAsync(relationship, cancellationToken) = inner.EnsureAbsentAsync(relationship, cancellationToken)
                    member _.VerifyAsync(relationship, cancellationToken) = inner.VerifyAsync(relationship, cancellationToken)

                    member _.EnumerateAsync(partition, bound, continuationToken, cancellationToken) =
                        match continuationToken with
                        | None ->
                            emptyPages.Value <- emptyPages.Value + 1
                            Task.FromResult { Relationships = Array.empty; ContinuationToken = Some afterEmptyPage }
                        | Some token when token = afterEmptyPage -> inner.EnumerateAsync(partition, bound, None, cancellationToken)
                        | Some token -> Task.FromException<ExactRelationshipPage>(ArgumentException $"Unknown continuation token {token}.")
                }

            let document =
                directoryVersionDocument [ { Event = DirectoryVersionEventType.Created (currentDirectoryVersionDto ()).DirectoryVersion; Metadata = metadata } ]

            let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let grain = DirectoryVersionActor.DirectoryVersionActor(document.Activate(), exactRelationships)

                        ActorTestHarness.attachGrain
                            grain
                            (GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(currentDirectoryVersionId)))
                            factory
                            ignore

                        do! grain.OnActivateAsync CancellationToken.None

                        let! result =
                            (grain :> IDirectoryVersionActor)
                                .ReceiveReminderAsync(reclaimReminder currentDirectoryVersionId correlationId)

                        Assert.That(Result.isOk result, Is.True, $"The reclaim answered {result}.")
                    })

            Assert.That(emptyPages.Value, Is.EqualTo 1, "The store answered the first read with an empty page.")
            Assert.That(storedDirectoryVersionEvents document, Has.Length.EqualTo 1, "A DirectoryVersion a Reference still reaches is never condemned.")
            Assert.That(present.Contains manifestEdge, Is.True, "Its manifest edge stays.")
            Assert.That(present.Contains rootEdge, Is.True, "Its root edge stays.")
        }

    /// #1157: a release retried after any step, with a save reaching the same manifest in between and no Redis result,
    /// lowers the count once and ends with no pending entry. The retry replays the pending removal instead of
    /// decrementing again, and confirms even when the manifest edge is already gone.
    [<TestCase("before-remove-write")>]
    [<TestCase("remove")>]
    [<TestCase("edge-removal")>]
    [<TestCase("confirm")>]
    member _.DirectoryVersionReleaseRetriedAfterAnyStepLowersTheCountOnce(loseStep: string) =
        task {
            let dto = currentDirectoryVersionDto ()
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship
            let present = HashSet<ExactRelationship>([| manifestEdge |])

            // This DirectoryVersion and one retained elsewhere both hold the manifest.
            let counter = ref (addHolder (addHolder CounterTypes.RepositoryContentCounterDto.Default "holder-current:add") "holder-retained:add")

            let dependencies = counterBackedDeletion counter present loseStep
            let metadata = EventMetadata.New "directory-delete-retry" "unit-test"

            let first = DirectoryVersionActor.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None
            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> first :> Task))

            // A save reaches the same manifest before the retry, so the counter's latest change is no longer the release.
            counter.Value <- addHolder counter.Value "holder-new-save:add"

            let! disposition = DirectoryVersionActor.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None

            Assert.That(disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.ReadyToClear))
            Assert.That(present, Is.Empty)
            Assert.That(counter.Value.Count, Is.EqualTo(2L), "Two holders plus one new save, minus one release: the count dropped once.")
            Assert.That(counter.Value.PendingRemovals, Is.Empty, "The retry confirmed the release, so no pending entry is left.")
        }

    /// #1157: when the manifest's counter is full, physical deletion stops before it changes anything and reports a typed
    /// wait. Once another caller's confirmation frees a slot, the same deletion completes.
    [<Test>]
    member _.DirectoryVersionPhysicalDeletionWaitsWithoutChangesWhileItsCounterIsFull() =
        let childDirectoryVersionId = Guid.Parse("aaaaaaaa-7290-4000-8000-aaaaaaaaaaaa")

        let mutable full = addHolder CounterTypes.RepositoryContentCounterDto.Default "holder-current:add"

        for holder in 1 .. CounterTypes.MaximumPendingRemovals do
            full <- addHolder full $"holder-{holder}:add"

        for holder in 1 .. CounterTypes.MaximumPendingRemovals do
            full <- releaseHolder full $"holder-{holder}:remove"

        let fullCounter = full

        task {
            let dto = currentDirectoryVersionDto ()
            dto.DirectoryVersion.Directories.Add(childDirectoryVersionId)
            let manifestEdge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship

            let childEdge =
                ExactRelationship.ParentChild
                    { RepositoryId = repositoryId; ParentDirectoryVersionId = currentDirectoryVersionId; ChildDirectoryVersionId = childDirectoryVersionId }

            let present = HashSet<ExactRelationship>([| manifestEdge; childEdge |])
            let counter = ref fullCounter
            let dependencies = counterBackedDeletion counter present "none"
            let metadata = EventMetadata.New "directory-delete-full-counter" "unit-test"

            Assert.That(fullCounter.PendingRemovals, Has.Length.EqualTo(CounterTypes.MaximumPendingRemovals))

            let! waiting = DirectoryVersionActor.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None

            Assert.That(waiting, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.WaitingForManifestCounterCapacity))
            Assert.That(counter.Value, Is.EqualTo(fullCounter), "A full counter refuses before any change.")

            Assert.That(
                present.Contains manifestEdge
                && present.Contains childEdge,
                Is.True,
                "Deletion stops before removing any edge."
            )

            // Another DirectoryVersion's release is confirmed, which frees one slot.
            counter.Value <-
                match CounterActor.decideCompleteRelationshipChangeForKey None counter.Value "holder-1:remove" metadata with
                | Ok decision -> decision.Counter
                | Error error -> failwith error.Error

            let! disposition = DirectoryVersionActor.convergePhysicalDeletionWith dependencies dto metadata CancellationToken.None

            Assert.That(disposition, Is.EqualTo(DirectoryVersionActor.PhysicalDeletionDisposition.ReadyToClear))
            Assert.That(present, Is.Empty)
            Assert.That(counter.Value.Count, Is.EqualTo(0L))
            Assert.That(counter.Value.PendingRemovals, Has.Length.EqualTo(CounterTypes.MaximumPendingRemovals - 1))
        }

    /// Review P2: physical deletion through the real Reminder, DirectoryVersion, and counter grain methods, each call on
    /// a fresh activation over its stored document, with the reminder service's rules: it picks due reminders oldest
    /// write first, delivers a pass in parallel, and deletes a reminder only when it answers `Ok`. Grain turns are
    /// simulated: each grain runs one call at a time with no reentrancy, and a call that waits too long for its turn
    /// times out as an Orleans response timeout would. While the counter is full, the DirectoryVersion answers with its
    /// typed retryable error and calls no reminder; the delivering reminder defers itself, so the same reminder retries,
    /// leaves the head of the due queue, and never waits on a grain that waits on it. The cases cover two reminders for
    /// one DirectoryVersion delivered overlapping in both orders (a leftover successor from the earlier retry chain is
    /// such a reminder), a lost deferral reply, a lost deferral write, a deletion whose reply is lost (on a fresh
    /// activation or the deleting one), and a batch of one in which an unrelated reminder still runs. Reminder storage
    /// enforces `If-Match` as Cosmos does. A lost deferral reply on the same reminder activation leaves its ETag stale, so
    /// the activation reloads before its next delivery, write or clear; while those reloads fail, no delivery answers `Ok`,
    /// deleting fails without a clear attempt, and the stored reminder stays due. After one slot drains, the count drops
    /// exactly once, no write or clear used a stale ETag, each reminder is cleared exactly once, and nothing is left due.
    [<TestCase("overlap-original-first")>]
    [<TestCase("overlap-leftover-first")>]
    [<TestCase("lost-deferral-reply")>]
    [<TestCase("lost-deferral-reply-to-the-deferring-activation")>]
    [<TestCase("lost-deferral-reply-and-failed-reloads")>]
    [<TestCase("lost-deferral-write")>]
    [<TestCase("lost-deletion-reply")>]
    [<TestCase("lost-deletion-reply-to-the-deleting-activation")>]
    [<TestCase("batch-of-one")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PhysicalDeletionReminderAtCapacityDefersItselfAndCompletesOnce(case: string) =
        task {
            let correlationId = "physical-deletion-at-capacity"
            let metadata = EventMetadata.New correlationId "unit-test"
            let counterKey = CounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(currentDirectoryVersionId))
            let releaseOperationId = DirectoryVersionActor.manifestReleaseOperationId currentManifestRelationship
            let overlapping = case.StartsWith "overlap-"
            let batchSize = if case = "batch-of-one" then 1 else 100

            // The counter holds this DirectoryVersion's add, plus 128 other holders already released and unconfirmed.
            let fullCounter =
                let withHolders =
                    [
                        1 .. CounterTypes.MaximumPendingRemovals
                    ]
                    |> List.fold
                        (fun counter index -> addHolder counter $"holder-{index}")
                        (addHolder CounterTypes.RepositoryContentCounterDto.Default "own-add")

                [
                    1 .. CounterTypes.MaximumPendingRemovals
                ]
                |> List.fold (fun counter index -> releaseHolder counter $"holder-{index}:remove") withHolders

            let counterDocument = ActorTestHarness.counterDocument ()
            counterDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (CounterTypes.RepositoryContentCounterState fullCounter)))

            let directoryDocument =
                StoredGrainDocument<List<DirectoryVersionEvent>>(
                    (fun events -> box (List<DirectoryVersionEvent>(events))),
                    (fun stored -> List<DirectoryVersionEvent>(unbox<List<DirectoryVersionEvent>> stored)),
                    (fun () -> List<DirectoryVersionEvent>())
                )

            let createdEvent: DirectoryVersionEvent =
                { Event = DirectoryVersionEventType.Created (currentDirectoryVersionDto ()).DirectoryVersion; Metadata = metadata }

            directoryDocument.Document <- Some(box (List<DirectoryVersionEvent>([ createdEvent ])))

            let edge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship
            let present = HashSet<ExactRelationship>([ edge ])
            let emptyRepositoryQueries = ref 0
            let callsAfterDeletion = ref 0

            // Holds the next DirectoryVersion turn inside its first storage query, to force two deliveries to overlap.
            let holdNextQuery: (TaskCompletionSource<unit> * TaskCompletionSource<unit>) option ref = ref None

            let recordCall () =
                if directoryDocument.Document.IsNone then
                    callsAfterDeletion.Value <- callsAfterDeletion.Value + 1

            let exactRelationships =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(_, _) = failwith "Physical deletion must not add relationships."

                    member _.EnsureAbsentAsync(relationship, _) =
                        recordCall ()

                        Task.FromResult(
                            if present.Remove relationship then
                                ExactRelationshipWriteOutcome.Changed
                            else
                                ExactRelationshipWriteOutcome.AlreadyConverged
                        )

                    member _.EnumerateAsync(partition, _, _, _) =
                        recordCall ()

                        task {
                            match holdNextQuery.Value with
                            | Some (reached, release) ->
                                holdNextQuery.Value <- None
                                reached.TrySetResult() |> ignore
                                do! release.Task
                            | None -> ()

                            // The real store rejects a partition with an empty RepositoryId the same way.
                            match ExactRelationshipKey.createPartitionKey partition with
                            | Ok _ -> return { Relationships = Array.empty; ContinuationToken = None }
                            | Error error ->
                                emptyRepositoryQueries.Value <- emptyRepositoryQueries.Value + 1
                                return raise (ArgumentException error)
                        }

                    member _.VerifyAsync(relationship, _) =
                        recordCall ()

                        Task.FromResult(
                            if present.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                }

            let physicalDeletionReminder reminderId =
                ReminderDto.CreateWithId
                    reminderId
                    Grace.Actors.Constants.ActorName.DirectoryVersion
                    $"{directoryGrainId}"
                    ownerId
                    organizationId
                    repositoryId
                    ReminderTypes.PhysicalDeletion
                    metadata.Timestamp
                    (ReminderState.DirectoryVersionPhysicalDeletion(
                        { DeleteReason = "unit-test"; CorrelationId = correlationId; ReclaimPosition = 0 }: Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                    ))
                    correlationId

            let originalReminder = physicalDeletionReminder (Guid.Parse "3f0c8f0e-7f62-4c55-9d7c-0b9a1b6a1c01")

            // A second physical-deletion reminder for the same DirectoryVersion, as the earlier retry chain could leave.
            let leftoverReminder = physicalDeletionReminder (Guid.Parse "8d1b5b2e-0b3c-5e6f-8a7b-9c0d1e2f3a4b")

            // A reminder for another actor, which the reminder grain completes at once.
            let unrelatedReminder =
                ReminderDto.CreateWithId
                    (Guid.Parse "5c2e8a41-93d7-4b8f-a6c1-2d4e6f8a0b13")
                    "UnitTestActor"
                    $"unittestactor/{Guid.NewGuid():N}"
                    ownerId
                    organizationId
                    repositoryId
                    ReminderTypes.Maintenance
                    metadata.Timestamp
                    ReminderState.EmptyReminderState
                    correlationId

            // Reminder documents with the write order Cosmos keeps as `_ts`, which the reminder service sorts by.
            let reminderDocuments = Dictionary<ReminderId, StoredGrainDocument<ReminderWrapper>>()
            let lastWrite = Dictionary<ReminderId, int64>()
            let writeSequence = ref 0L
            let loseDeferral = ref true
            let reuseReminderActivations = case.StartsWith "lost-deferral-reply-" // Same activation keeps its ETag.
            let failingReloads = case = "lost-deferral-reply-and-failed-reloads"

            // The deferral whose reply is lost: the first, or the second when the reloads that follow fail.
            let lostDeferral = if failingReloads then 2 else 1
            let deferralCommits = ref 0
            let reloadsFail = ref false
            let failedReloads = ref 0

            let isDeferral (wrapper: ReminderWrapper) = wrapper.Reminder.ReminderTime > metadata.Timestamp

            let reminderDocument reminderId =
                match reminderDocuments.TryGetValue reminderId with
                | true, document -> document
                | _ ->
                    let document =
                        StoredGrainDocument<ReminderWrapper>(
                            (fun wrapper -> box wrapper.Reminder),
                            (fun stored ->
                                let wrapper = ReminderWrapper()
                                wrapper.Reminder <- unbox<ReminderDto> stored
                                wrapper),
                            (fun () -> ReminderWrapper())
                        )

                    // Reminder storage enforces `If-Match` the way Cosmos grain storage does.
                    document.EnforceEtag <- true

                    document.BeforeRead <-
                        fun () ->
                            if reloadsFail.Value then
                                failedReloads.Value <- failedReloads.Value + 1
                                raise (TimeoutException "The reminder reload failed.")

                    document.BeforeCommit <-
                        fun wrapper ->
                            if case = "lost-deferral-write"
                               && isDeferral wrapper
                               && loseDeferral.Value then
                                loseDeferral.Value <- false
                                raise (TimeoutException "The deferral write never reached storage.")

                    document.AfterCommit <-
                        fun wrapper ->
                            writeSequence.Value <- writeSequence.Value + 1L
                            lastWrite[reminderId] <- writeSequence.Value

                            if case.StartsWith "lost-deferral-reply"
                               && isDeferral wrapper then
                                deferralCommits.Value <- deferralCommits.Value + 1

                                if deferralCommits.Value = lostDeferral then
                                    // With failing reloads, every reload fails until the test lets one succeed.
                                    if failingReloads then reloadsFail.Value <- true
                                    raise (TimeoutException "The deferral write committed, but its reply was lost.")

                    reminderDocuments[reminderId] <- document
                    document

            let stored (reminderId: ReminderId) =
                match reminderDocuments.TryGetValue reminderId with
                | true, document -> document.Document |> Option.map unbox<ReminderDto>
                | _ -> None

            let storedReminders () =
                reminderDocuments.Keys
                |> Seq.filter (fun reminderId -> (stored reminderId).IsSome)
                |> Seq.toList

            let dueNow () =
                storedReminders ()
                |> List.filter (fun reminderId -> (stored reminderId).Value.ReminderTime < getCurrentInstant ())

            let workflowStarts = ResizeArray<int64>()

            let workflow =
                ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Start" ->
                        workflowStarts.Add(unbox<int64> arguments[6])

                        box (
                            Task.FromResult<GraceResult<Grace.Types.ManifestContributionWorkflow.ManifestContributionWorkflowDecision>>(
                                Ok(
                                    GraceReturnValue.Create
                                        Unchecked.defaultof<Grace.Types.ManifestContributionWorkflow.ManifestContributionWorkflowDecision>
                                        correlationId
                                )
                            )
                        )
                    | name -> failwith $"Unexpected workflow call {name}.")

            let turnTimeout = TimeSpan.FromSeconds 5.0
            let directoryTurns = SimulatedGrainTurns("directoryversion", turnTimeout)
            let reminderTurns = Dictionary<ReminderId, SimulatedGrainTurns>()

            let turnsOf reminderId =
                match reminderTurns.TryGetValue reminderId with
                | true, turns -> turns
                | _ ->
                    let turns = SimulatedGrainTurns($"reminder/{reminderId:N}", turnTimeout)
                    reminderTurns[reminderId] <- turns
                    turns

            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>
            let reminderActivations = Dictionary<ReminderId, Grace.Actors.Reminder.ReminderActor>()
            let reuseDirectoryActivation = (case = "lost-deletion-reply-to-the-deleting-activation")
            let directoryActivation: IDirectoryVersionActor option ref = ref None
            let loseDeletionReply = ref (case.StartsWith "lost-deletion-reply")

            let activateCounter () = ActorTestHarness.activateCounter counterDocument emptyRecentResults counterKey factory.Value

            let activateDirectoryVersion () =
                match directoryActivation.Value with
                | Some activation when reuseDirectoryActivation -> activation
                | _ ->
                    let grain = DirectoryVersionActor.DirectoryVersionActor(directoryDocument.Activate(), exactRelationships)
                    ActorTestHarness.attachGrain grain directoryGrainId factory.Value ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    directoryActivation.Value <- Some(grain :> IDirectoryVersionActor)
                    grain :> IDirectoryVersionActor

            // Loses the reply of the call that deletes the DirectoryVersion, once, after the deletion committed.
            let directoryVersion =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo arguments ->
                    let target = activateDirectoryVersion ()

                    match methodInfo.Name with
                    | "ReceiveReminderAsync" ->
                        box (
                            task {
                                let! result = target.ReceiveReminderAsync(unbox<ReminderDto> arguments[0])

                                if loseDeletionReply.Value
                                   && Result.isOk result
                                   && directoryDocument.Document.IsNone then
                                    loseDeletionReply.Value <- false
                                    return raise (TimeoutException "The DirectoryVersion deleted itself, but its reply was lost.")
                                else
                                    return result
                            }
                        )
                    | _ ->
                        try
                            methodInfo.Invoke(target, arguments)
                        with
                        | :? System.Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException)

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        if unbox<string> key <> counterKey then
                            failwith "Deletion addressed a different counter."

                        box (activateCounter ())
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        box workflow
                    elif grainInterface = typeof<IRepositoryStorageMeterActor> then
                        box (ActorTestHarness.acceptingStorageMeter ())
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    elif grainInterface = typeof<IReminderActor> then
                        let reminderId = unbox<Guid> key

                        let reminder =
                            ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo arguments ->
                                let grain =
                                    match reminderActivations.TryGetValue reminderId with
                                    | true, activation when reuseReminderActivations -> activation
                                    | _ ->
                                        let grain = Grace.Actors.Reminder.ReminderActor((reminderDocument reminderId).Activate())

                                        ActorTestHarness.attachGrain
                                            grain
                                            (GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId)))
                                            factory.Value
                                            ignore

                                        (grain.OnActivateAsync CancellationToken.None)
                                            .GetAwaiter()
                                            .GetResult()

                                        reminderActivations[reminderId] <- grain
                                        grain

                                try
                                    methodInfo.Invoke(grain, arguments)
                                with
                                | :? System.Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException)

                        box (
                            ActorTestHarness.turnGated<IGatedReminderActor>
                                (turnsOf reminderId)
                                (GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId)))
                                reminder
                        )
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // Delivers one reminder the way ReminderService.Server.fs does: it is deleted only when its handler answers
            // Ok; an Error or an exception leaves it stored.
            let deliver (reminderId: ReminderId) =
                task {
                    let reminder = Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy reminderId correlationId

                    let! outcome =
                        task {
                            try
                                return! reminder.Remind correlationId
                            with
                            | ex -> return Error(GraceError.Create ex.Message correlationId)
                        }

                    match outcome with
                    | Ok () ->
                        do! reminder.Delete correlationId
                        return true
                    | Error error ->
                        TestContext.Out.WriteLine($"Reminder {reminderId} stays stored: {error.Error}")
                        return false
                }

            // One reminder service pass, at least a minute after the last: the due reminders, oldest write first, up to
            // the batch size, delivered in parallel.
            let tick () =
                task {
                    let passTime = getCurrentInstant () + Duration.FromSeconds 61.0

                    let due =
                        storedReminders ()
                        |> List.filter (fun reminderId -> (stored reminderId).Value.ReminderTime < passTime)
                        |> List.sortBy (fun reminderId -> lastWrite[reminderId])
                        |> List.truncate batchSize
                        |> List.toArray

                    let! delivered = Task.WhenAll(due |> Array.map deliver)
                    return Array.zip due delivered |> Map.ofArray
                }

            // Two deliveries for this DirectoryVersion that truly overlap: the first holds the DirectoryVersion turn in
            // its first query until the second is waiting for that turn.
            let deliverOverlapping (first: ReminderId) (second: ReminderId) =
                task {
                    let reached = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                    let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                    let contended = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                    holdNextQuery.Value <- Some(reached, release)
                    directoryTurns.OnContended <- fun () -> contended.TrySetResult() |> ignore
                    let firstDelivery = deliver first
                    do! reached.Task.WaitAsync(turnTimeout)
                    let secondDelivery = deliver second
                    do! contended.Task.WaitAsync(turnTimeout)
                    directoryTurns.OnContended <- ignore
                    release.TrySetResult() |> ignore
                    let! delivered = Task.WhenAll(firstDelivery, secondDelivery)

                    return
                        Map.ofList [ first, delivered[0]
                                     second, delivered[1] ]
                }

            // A pass while the counter is full: every delivered DirectoryVersion reminder stays stored, deferred past now,
            // and nothing changed.
            let assertDeferred (delivered: Map<ReminderId, bool>) (expected: ReminderId list) =
                Assert.That(delivered |> Map.toList |> List.map fst, Is.SupersetOf(expected))

                expected
                |> List.iter (fun reminderId ->
                    Assert.That(delivered[reminderId], Is.False, "A full counter is a retryable wait.")
                    Assert.That((stored reminderId).IsSome, Is.True, "The same reminder stays stored.")
                    Assert.That((stored reminderId).Value.ReminderTime, Is.GreaterThan(getCurrentInstant ()), "It is deferred past now."))

                Assert.That(counterDocument.Writes, Is.Zero, "A full counter changes nothing.")
                Assert.That(present.Contains edge, Is.True, "Deletion stops before removing the edge.")

            let drainOneSlot () =
                task {
                    let! confirmed = (activateCounter ()).CompleteRelationshipChange "holder-1:remove" metadata
                    Assert.That(Result.isOk confirmed, Is.True)
                }

            do!
                ActorTestHarness.withActorContext factory.Value (fun () ->
                    task {
                        let create (reminder: ReminderDto) =
                            (Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy reminder.ReminderId correlationId)
                                .Create
                                reminder
                                correlationId

                        do! create originalReminder

                        if overlapping then do! create leftoverReminder
                        if case = "batch-of-one" then do! create unrelatedReminder

                        let deletionReminders =
                            if overlapping then
                                [
                                    originalReminder.ReminderId
                                    leftoverReminder.ReminderId
                                ]
                            else
                                [ originalReminder.ReminderId ]

                        // Attempt 1.
                        match case with
                        | "overlap-original-first" ->
                            let! delivered = deliverOverlapping originalReminder.ReminderId leftoverReminder.ReminderId
                            assertDeferred delivered deletionReminders
                        | "overlap-leftover-first" ->
                            let! delivered = deliverOverlapping leftoverReminder.ReminderId originalReminder.ReminderId
                            assertDeferred delivered deletionReminders
                        | "lost-deferral-write" ->
                            let! delivered = tick ()
                            Assert.That(delivered[originalReminder.ReminderId], Is.False)

                            Assert.That(
                                dueNow (),
                                Is.EquivalentTo([ originalReminder.ReminderId ]),
                                "A deferral that never reached storage leaves the reminder due as stored."
                            )
                        | "batch-of-one" ->
                            let! delivered = tick ()
                            Assert.That(delivered.Count, Is.EqualTo(1))
                            assertDeferred delivered deletionReminders
                        | _ ->
                            let! delivered = tick ()
                            assertDeferred delivered deletionReminders

                        // Attempts 2 and 3, still full. With a batch of one, the unrelated reminder runs in the very
                        // next pass, because the deferred reminder's rewrite moved it behind.
                        let! second = tick ()

                        if case = "batch-of-one" then
                            Assert.That(second |> Map.toList, Is.EqualTo([ unrelatedReminder.ReminderId, true ]), "The unrelated reminder is not starved.")
                            let! third = tick ()
                            assertDeferred third deletionReminders
                        else
                            assertDeferred second deletionReminders

                        let! third = tick ()
                        assertDeferred third deletionReminders

                        Assert.That(
                            reminderDocuments.Keys |> Seq.toList,
                            Is.EquivalentTo(
                                deletionReminders
                                @ (if case = "batch-of-one" then [ unrelatedReminder.ReminderId ] else [])
                            ),
                            "The same reminders retry; no new reminder is ever written."
                        )

                        do! drainOneSlot ()

                        // While the lost deferral is unresolved and every reload fails, the same activation reports
                        // failure: its delivery is not `Ok`, deleting it fails without a clear attempt, and the stored
                        // reminder stays as storage kept it, due for the next pass. Only then does a reload succeed.
                        if failingReloads then
                            let reminder = Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy originalReminder.ReminderId correlationId
                            let document = reminderDocument originalReminder.ReminderId
                            let storedBefore = stored originalReminder.ReminderId
                            let! reminded = reminder.Remind correlationId
                            Assert.That(Result.isOk reminded, Is.False, "A delivery on uncertain state is not acknowledged.")
                            Assert.That(directoryDocument.Document.IsSome, Is.True, "Nothing was delivered on uncertain state.")

                            let! deleteFailed =
                                task {
                                    try
                                        do! reminder.Delete correlationId
                                        return false
                                    with
                                    | _ -> return true
                                }

                            Assert.That(deleteFailed, Is.True, "Deleting on uncertain state fails instead of completing.")
                            Assert.That(document.ClearAttempts, Is.Zero, "No clear is attempted on uncertain state.")
                            Assert.That(stored originalReminder.ReminderId, Is.EqualTo(storedBefore), "The stored reminder is unchanged.")

                            Assert.That(
                                storedBefore.Value.ReminderTime,
                                Is.LessThan(getCurrentInstant () + Duration.FromSeconds 61.0),
                                "It stays due for the next pass."
                            )

                            Assert.That(failedReloads.Value, Is.EqualTo(4), "Each call on uncertain state tried a reload.")
                            reloadsFail.Value <- false

                        // Passes until nothing is stored: the deletion completes, a lost deletion reply is redelivered,
                        // and a reminder for the deleted DirectoryVersion completes without querying.
                        let mutable pass = 0

                        while not (storedReminders ()).IsEmpty && pass < 4 do
                            pass <- pass + 1
                            let! _ = tick ()
                            ()

                        Assert.That(storedReminders (), Is.Empty, "No reminder is left stored or due.")

                        Assert.That(pass, Is.LessThanOrEqualTo(if case.StartsWith "lost-deletion-reply" then 2 else 1))

                        Assert.That(
                            reminderDocuments.Values
                            |> Seq.sumBy (fun document -> document.RejectedWrites + document.RejectedClears),
                            Is.Zero,
                            "No reminder write or clear ran on a stale ETag."
                        )

                        if reuseReminderActivations then
                            Assert.That(reminderActivations.Count, Is.EqualTo(1), "One reminder activation served every call.")

                        if case.StartsWith "lost-deferral-reply" then
                            Assert.That(deferralCommits.Value, Is.GreaterThanOrEqualTo(lostDeferral), "The deferral whose reply is lost committed.")

                        reminderDocuments
                        |> Seq.iter (fun stored -> Assert.That(stored.Value.ClearAttempts, Is.EqualTo(1), $"Reminder {stored.Key} is cleared exactly once."))

                        if failingReloads then
                            Assert.That(failedReloads.Value, Is.EqualTo(4), "No reload failed after reads recovered.")

                        Assert.That(directoryDocument.Document.IsNone, Is.True, "The DirectoryVersion was deleted.")
                        Assert.That(present.Contains edge, Is.False)
                        Assert.That(emptyRepositoryQueries.Value, Is.Zero, "No query may run with an empty RepositoryId.")
                        Assert.That(callsAfterDeletion.Value, Is.Zero, "A reminder for a deleted DirectoryVersion completes without touching storage.")
                        Assert.That(directoryTurns.TimedOut, Is.Zero, "No delivery waited on a grain that waited on it.")

                        Assert.That(
                            reminderTurns.Values
                            |> Seq.sumBy (fun turns -> turns.TimedOut),
                            Is.Zero
                        )

                        Assert.That(
                            SimulatedGrainTurns.CrossTurnCalls
                            |> Seq.filter (fun (caller, callee) ->
                                caller = directoryTurns.Name
                                && callee.StartsWith "reminder/")
                            |> Seq.toList,
                            Is.Empty,
                            "The DirectoryVersion never calls a reminder from its turn."
                        )

                        let! counter = (activateCounter ()).Get correlationId
                        Assert.That(counter.Count, Is.EqualTo(0L), "The DirectoryVersion's contribution is released exactly once.")
                        Assert.That(counter.PendingRemovals, Has.Length.EqualTo(CounterTypes.MaximumPendingRemovals - 1))

                        Assert.That(
                            counter.PendingRemovals
                            |> List.exists (fun pending -> pending.OperationId = releaseOperationId),
                            Is.False,
                            "The release was confirmed."
                        )

                        Assert.That(workflowStarts, Has.Count.EqualTo(1), "The 1-to-0 release workflow starts once.")
                    }
                    :> Task)
        }

    /// #1157: physical deletion through the real Reminder, DirectoryVersion, and counter grains, interrupted after the
    /// counter durably wrote a 2-to-1 release and its pending entry. The fault is one of: the test-supplied exact store
    /// fails the manifest edge removal once, before it changes anything; the counter's confirmation commits and its reply
    /// is lost; or the confirmation fails before it reaches the counter. A save adds the same manifest before the retry.
    /// The retry is the next reminder delivery, and every grain call runs on a fresh activation over the stored
    /// documents. This is real grain code over in-memory documents in one test process, with a test-supplied fault and
    /// re-activation standing in for a reload. It is not a hosted silo restart and not a process crash. A 2-to-1 release
    /// starts no workflow, so this reaches the boundary on a release that does not cross 1 to 0.
    [<TestCase("edge-removal-fails")>]
    [<TestCase("confirmation-reply-lost")>]
    [<TestCase("confirmation-fails-before-commit")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PhysicalDeletionInterruptedAfterTheCounterWriteRetriesOnFreshActivationsAndReleasesOnce(case: string) =
        task {
            let correlationId = "physical-deletion-interrupted"
            let metadata = EventMetadata.New correlationId "unit-test"
            let counterKey = CounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(currentDirectoryVersionId))
            let reminderId = Guid.Parse "6a4f2c1e-3b5d-4e7f-9a1b-2c3d4e5f6a7b"
            let reminderGrainId = GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(reminderId))
            let releaseOperationId = DirectoryVersionActor.manifestReleaseOperationId currentManifestRelationship
            let interveningAddId = "intervening-save:add"

            // This DirectoryVersion and one retained elsewhere both hold the manifest, so the release runs 2 to 1.
            let initialCounter = addHolder (addHolder CounterTypes.RepositoryContentCounterDto.Default "own-add") "holder-retained:add"

            let expectedRelease: CounterTypes.RepositoryContentCounterCompletedChange =
                {
                    OperationId = releaseOperationId
                    Operation = CounterTypes.RepositoryContentCounterChangeOperation.Removed
                    PreviousCount = 2L
                    CurrentCount = 1L
                    Revision = initialCounter.Revision + 1L
                }

            let counterDocument = ActorTestHarness.counterDocument ()
            counterDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (CounterTypes.RepositoryContentCounterState initialCounter)))

            let directoryDocument =
                StoredGrainDocument<List<DirectoryVersionEvent>>(
                    (fun events -> box (List<DirectoryVersionEvent>(events))),
                    (fun stored -> List<DirectoryVersionEvent>(unbox<List<DirectoryVersionEvent>> stored)),
                    (fun () -> List<DirectoryVersionEvent>())
                )

            let createdEvent: DirectoryVersionEvent =
                { Event = DirectoryVersionEventType.Created (currentDirectoryVersionDto ()).DirectoryVersion; Metadata = metadata }

            directoryDocument.Document <- Some(box (List<DirectoryVersionEvent>([ createdEvent ])))

            let reminderDocument =
                StoredGrainDocument<ReminderWrapper>(
                    (fun wrapper -> box wrapper.Reminder),
                    (fun stored ->
                        let wrapper = ReminderWrapper()
                        wrapper.Reminder <- unbox<ReminderDto> stored
                        wrapper),
                    (fun () -> ReminderWrapper())
                )

            reminderDocument.EnforceEtag <- true

            let edge = ExactRelationship.DirectoryVersionManifest currentManifestRelationship
            let present = HashSet<ExactRelationship>([ edge ])
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>
            let activateCounter () = ActorTestHarness.activateCounter counterDocument emptyRecentResults counterKey factory.Value

            // The stored counter and the edge as they were when the fault fired.
            let atFault: (CounterTypes.RepositoryContentCounterDto * bool) option ref = ref None

            let recordFault () =
                task {
                    let! stored = (activateCounter ()).Get correlationId
                    atFault.Value <- Some(stored, present.Contains edge)
                }

            let faultPending () = atFault.Value.IsNone

            let exactRelationships =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(_, _) = failwith "Physical deletion must not add relationships."

                    member _.EnsureAbsentAsync(relationship, _) =
                        task {
                            if case = "edge-removal-fails" && faultPending () then
                                do! recordFault ()
                                return raise (TimeoutException "The edge removal failed before it changed anything.")
                            elif present.Remove relationship then
                                return ExactRelationshipWriteOutcome.Changed
                            else
                                return ExactRelationshipWriteOutcome.AlreadyConverged
                        }

                    member _.EnumerateAsync(_, _, _, _) = Task.FromResult { Relationships = Array.empty; ContinuationToken = None }

                    member _.VerifyAsync(relationship, _) =
                        Task.FromResult(
                            if present.Contains relationship then
                                ExactRelationshipPresence.Present
                            else
                                ExactRelationshipPresence.Absent
                        )
                }

            let invokeOn (target: obj) (methodInfo: System.Reflection.MethodInfo) (arguments: obj array) =
                try
                    methodInfo.Invoke(target, arguments)
                with
                | :? System.Reflection.TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException

            // Every release decision the counter answered, in order.
            let removals = ResizeArray<CounterTypes.RepositoryContentCounterDecision>()
            let confirmedBeforeLoss: GraceResult<CounterTypes.RepositoryContentCounterDecision> option ref = ref None

            let lostConfirmation () : Task<GraceResult<CounterTypes.RepositoryContentCounterDecision>> =
                task {
                    do! recordFault ()
                    return raise (TimeoutException "The confirmation's reply never reached the DirectoryVersion.")
                }

            // The real counter grain, on a fresh activation for each call; the confirmation fault is injected here.
            let counter =
                ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "RemoveTrackedReference" ->
                        box (
                            task {
                                let! result =
                                    invokeOn (activateCounter ()) methodInfo arguments :?> Task<GraceResult<CounterTypes.RepositoryContentCounterRemoval>>

                                match result with
                                | Ok removal ->
                                    match removal.ReturnValue with
                                    | CounterTypes.RepositoryContentCounterRemoval.Removed decision -> removals.Add decision
                                    | CounterTypes.RepositoryContentCounterRemoval.AtCapacity _ -> ()
                                | Error _ -> ()

                                return result
                            }
                        )
                    | "CompleteRelationshipChange" when
                        case = "confirmation-fails-before-commit"
                        && faultPending ()
                        ->
                        box (lostConfirmation ())
                    | "CompleteRelationshipChange" when
                        case = "confirmation-reply-lost"
                        && faultPending ()
                        ->
                        box (
                            task {
                                let! committed =
                                    invokeOn (activateCounter ()) methodInfo arguments :?> Task<GraceResult<CounterTypes.RepositoryContentCounterDecision>>

                                confirmedBeforeLoss.Value <- Some committed
                                return! lostConfirmation ()
                            }
                        )
                    | _ -> invokeOn (activateCounter ()) methodInfo arguments)

            let workflowCalls = ref 0

            let workflow =
                ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (fun methodInfo _ ->
                    workflowCalls.Value <- workflowCalls.Value + 1
                    failwith $"A 2-to-1 release must not call the workflow ({methodInfo.Name}).")

            let directoryActivations = ref 0

            let directoryVersion =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo arguments ->
                    let grain = DirectoryVersionActor.DirectoryVersionActor(directoryDocument.Activate(), exactRelationships)
                    ActorTestHarness.attachGrain grain directoryGrainId factory.Value ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    directoryActivations.Value <- directoryActivations.Value + 1
                    invokeOn grain methodInfo arguments)

            let reminder =
                ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo arguments ->
                    let grain = Grace.Actors.Reminder.ReminderActor(reminderDocument.Activate())
                    ActorTestHarness.attachGrain grain reminderGrainId factory.Value ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    invokeOn grain methodInfo arguments)

            let turnTimeout = TimeSpan.FromSeconds 5.0
            let directoryTurns = SimulatedGrainTurns("directoryversion", turnTimeout)
            let reminderTurns = SimulatedGrainTurns($"reminder/{reminderId:N}", turnTimeout)

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        if unbox<string> key <> counterKey then
                            failwith "Deletion addressed a different counter."

                        box counter
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        box workflow
                    elif grainInterface = typeof<IRepositoryStorageMeterActor> then
                        box (ActorTestHarness.acceptingStorageMeter ())
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    elif grainInterface = typeof<IReminderActor> then
                        if unbox<Guid> key <> reminderId then
                            failwith "Delivery addressed a different reminder."

                        box (ActorTestHarness.turnGated<IGatedReminderActor> reminderTurns reminderGrainId reminder)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // Delivers the reminder the way ReminderService.Server.fs does: it is deleted only when its handler answers
            // Ok; an Error or an exception leaves it stored.
            let deliver () =
                task {
                    let proxy = Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy reminderId correlationId

                    let! outcome =
                        task {
                            try
                                return! proxy.Remind correlationId
                            with
                            | ex -> return Error(GraceError.Create ex.Message correlationId)
                        }

                    match outcome with
                    | Ok () ->
                        do! proxy.Delete correlationId
                        return true
                    | Error error ->
                        TestContext.Out.WriteLine($"Reminder {reminderId} stays stored: {error.Error}")
                        return false
                }

            do!
                ActorTestHarness.withActorContext factory.Value (fun () ->
                    task {
                        let physicalDeletion =
                            ReminderDto.CreateWithId
                                reminderId
                                Grace.Actors.Constants.ActorName.DirectoryVersion
                                $"{directoryGrainId}"
                                ownerId
                                organizationId
                                repositoryId
                                ReminderTypes.PhysicalDeletion
                                metadata.Timestamp
                                (ReminderState.DirectoryVersionPhysicalDeletion(
                                    { DeleteReason = "unit-test"; CorrelationId = correlationId; ReclaimPosition = 0 }: Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                                ))
                                correlationId

                        do!
                            (Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy reminderId correlationId)
                                .Create
                                physicalDeletion
                                correlationId

                        // The interrupted delivery.
                        let! firstDelivered = deliver ()
                        let! afterFirst = (activateCounter ()).Get correlationId

                        // The boundary under test is checked first: the fault fired after the counter's durable write.
                        do!
                            task {
                                use _ = Assert.EnterMultipleScope()

                                match atFault.Value with
                                | None -> Assert.Fail("The fault never fired, so the delivery was not interrupted.")
                                | Some (storedAtFault, edgeAtFault) ->
                                    Assert.That(storedAtFault.Count, Is.EqualTo 1L, "The counter durably decremented 2 to 1 before the fault.")

                                    Assert.That(
                                        storedAtFault.LastCompletedChange,
                                        Is.EqualTo(Some expectedRelease),
                                        "The stored change is this release, 2 to 1."
                                    )

                                    Assert.That(afterFirst, Is.EqualTo storedAtFault, "Nothing changed the counter after the fault.")

                                    match case with
                                    | "edge-removal-fails" ->
                                        Assert.That(
                                            storedAtFault.PendingRemovals,
                                            Is.EqualTo([ expectedRelease ]),
                                            "The pending entry was stored before the fault."
                                        )

                                        Assert.That(edgeAtFault, Is.True, "The fault hit before the edge removal changed anything.")
                                    | "confirmation-reply-lost" ->
                                        Assert.That(storedAtFault.PendingRemovals, Is.Empty, "The confirmation committed before its reply was lost.")
                                        Assert.That(edgeAtFault, Is.False, "The edge was removed before the confirmation.")

                                        Assert.That(
                                            confirmedBeforeLoss.Value
                                            |> Option.map Result.isOk,
                                            Is.EqualTo(Some true),
                                            "The counter answered the lost confirmation Ok."
                                        )
                                    | _ ->
                                        Assert.That(
                                            storedAtFault.PendingRemovals,
                                            Is.EqualTo([ expectedRelease ]),
                                            "The confirmation never reached the counter."
                                        )

                                        Assert.That(edgeAtFault, Is.False, "The edge was removed before the confirmation.")

                                Assert.That(firstDelivered, Is.False, "The interrupted delivery did not answer Ok.")
                                Assert.That(reminderDocument.Document.IsSome, Is.True, "The reminder stays stored for the retry.")
                                Assert.That(directoryDocument.Document.IsSome, Is.True, "The DirectoryVersion's record was not cleared.")
                                Assert.That(removals, Has.Count.EqualTo 1, "The first delivery released once.")

                                Assert.That(
                                    removals
                                    |> Seq.map (fun decision -> decision.WasIdempotentReplay, decision.Intents)
                                    |> Seq.toList,
                                    Is.EqualTo(
                                        [
                                            false, ([]: CounterTypes.RepositoryContentCounterIntent list)
                                        ]
                                    ),
                                    "The release was applied, not replayed, and a 2-to-1 release carries no zero-crossing intent."
                                )
                            }

                        // A save adds the same manifest through the real counter grain before the retry.
                        let! added =
                            (activateCounter ()).Handle
                                (CounterTypes.RepositoryContentCounterCommand.AddReference(interveningAddId, repositoryId, storagePoolId, manifestAddress, 4L))
                                metadata

                        Assert.That(Result.isOk added, Is.True, "The intervening add was accepted.")

                        // The retry: the next delivery, with every grain on a fresh activation over the stored documents.
                        let activationsBeforeRetry = directoryActivations.Value
                        let! retried = deliver ()
                        let! final = (activateCounter ()).Get correlationId

                        use _ = Assert.EnterMultipleScope()
                        Assert.That(retried, Is.True, "The retry answered Ok, so the reminder was deleted.")
                        Assert.That(final.Count, Is.EqualTo 2L, "Two holders, one release, and one add: the count dropped once.")
                        Assert.That(final.Revision, Is.EqualTo(initialCounter.Revision + 2L), "Only the release and the add moved the revision.")

                        Assert.That(
                            final.LastCompletedChange
                            |> Option.map (fun change -> change.OperationId),
                            Is.EqualTo(Some interveningAddId),
                            "The retry recorded no new change over the intervening add."
                        )

                        Assert.That(final.PendingRemovals, Is.Empty, "The release was confirmed.")
                        Assert.That(counterDocument.Writes, Is.EqualTo 3, "The counter wrote the release, the add, and one confirmation, and nothing else.")

                        match case with
                        | "edge-removal-fails" ->
                            Assert.That(removals, Has.Count.EqualTo 2, "The retry found the edge and asked the counter again.")

                            Assert.That(
                                removals.Count = 2
                                && removals[1].WasIdempotentReplay
                                && removals[1].Intents = removals[0].Intents,
                                Is.True,
                                "The retry replayed the pending release with the original's intents."
                            )
                        | _ -> Assert.That(removals, Has.Count.EqualTo 1, "The retry found the edge gone and only confirmed.")

                        Assert.That(present.Contains edge, Is.False, "The manifest edge is gone.")
                        Assert.That(directoryDocument.Document.IsNone, Is.True, "The DirectoryVersion's record was cleared.")
                        Assert.That(reminderDocument.Document.IsNone, Is.True, "The reminder was deleted.")
                        Assert.That(reminderDocument.ClearAttempts, Is.EqualTo 1, "The reminder was cleared exactly once.")
                        Assert.That(workflowCalls.Value, Is.Zero, "A 2-to-1 release starts no workflow.")
                        Assert.That(directoryActivations.Value, Is.GreaterThan activationsBeforeRetry, "The retry ran on a fresh DirectoryVersion activation.")
                        Assert.That(directoryTurns.TimedOut + reminderTurns.TimedOut, Is.Zero, "No call waited on a grain that waited on it.")
                    }
                    :> Task)
        }
