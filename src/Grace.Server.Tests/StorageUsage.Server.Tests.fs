namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.ManifestContributionAccounting
open Grace.Types.Reminder
open Grace.Types.RepositoryContentCounter
open NodaTime
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// #1160: drives a Save's or Checkpoint's automatic expiry, and the reclaim reminders it hands off, through the Reminder
/// grains the hosted reminder service delivers. `Remind` doesn't check a reminder's due time, so a test delivers the
/// expiry the save stored `SaveDays` or `CheckpointDays` out without waiting for it: the retention period is simulated,
/// not elapsed. Nothing here stores a reminder.
module ExpiredReferenceReclaimHelpers =
    open HostedGrainProbes

    /// How long a save's background accounting may take to store its expiry.
    let private accountingDeadline = TimeSpan.FromSeconds 60.0

    /// How long one reclaim may take to finish. A retryable answer defers its reminder `CounterCapacityRetryDelay`, and
    /// the test waits for that due time, as the reminder service would, so this allows two deferrals.
    let private reclaimDeadline =
        TimeSpan.FromSeconds 60.0
        + CounterCapacityRetryDelay.ToTimeSpan() * 2.0

    /// Clock difference allowed between this process and Grace.Server when comparing due times.
    let private clockSkew = Duration.FromSeconds 5.0

    /// Bounds one call to the time left before `deadline`, at least one second and at most `most`.
    let private within (deadline: DateTime) (most: TimeSpan) (work: Task<'T>) =
        let remaining = deadline - DateTime.UtcNow
        work.WaitAsync(TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, TimeSpan.TicksPerSecond, most.Ticks)))

    /// `within` for a call that returns no value.
    let private withinAction (deadline: DateTime) (most: TimeSpan) (work: Task) =
        let remaining = deadline - DateTime.UtcNow
        work.WaitAsync(TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, TimeSpan.TicksPerSecond, most.Ticks)))

    /// Reads one Reminder grain; `None` when nothing is stored under the id.
    let tryGetReminderAsync (client: IClusterClient) (reminderId: ReminderId) =
        task {
            let! reminder =
                bounded (
                    client
                        .GetGrain<IReminderActor>(reminderId)
                        .Get(generateCorrelationId ())
                )

            return if reminder.ReminderTime = Instant.MinValue then None else Some reminder
        }

    /// Delivers one stored reminder the way the reminder service does: `Remind`, then `Delete` when the answer is Ok.
    /// Returns the answer and the reminder as stored afterwards, so a `Delete` that storage didn't apply shows.
    let private deliverOnceAsync (deadline: DateTime) (client: IClusterClient) (reminder: ReminderDto) =
        task {
            let actor = client.GetGrain<IReminderActor>(reminder.ReminderId)
            let! answer = within deadline (TimeSpan.FromMinutes 2.0) (actor.Remind reminder.CorrelationId)

            match answer with
            | Ok () -> do! withinAction deadline (TimeSpan.FromSeconds 30.0) (actor.Delete reminder.CorrelationId)
            | Error _ -> ()

            let! after = tryGetReminderAsync client reminder.ReminderId
            return answer, after
        }

    /// Whether an error carries the typed retryable flag a deferred physical deletion answers with.
    let private isRetryable (error: GraceError) =
        match error.Properties.TryGetValue "IsRetryable" with
        | true, value -> String.Equals(string value, "true", StringComparison.OrdinalIgnoreCase)
        | _ -> false

    /// The repository's stored retention settings, read through `POST /repository/get`.
    let getRepositoryAsync (repositoryId: RepositoryId) =
        task {
            let parameters = Parameters.Repository.GetRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- string repositoryId
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/repository/get", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)

            return
                (deserialize<GraceReturnValue<Repository.RepositoryDto>> body)
                    .ReturnValue
        }

    /// Requires every listed DirectoryVersion to have stored events now. A later read that finds none then means reclaim
    /// cleared it, not that the read can't see it.
    let requireStoredAsync (state: TestHostState) (repositoryId: RepositoryId) (directoryVersionIds: DirectoryVersionId seq) =
        task {
            for directoryVersionId in directoryVersionIds do
                let! record = readDirectoryVersionRecordAsync state repositoryId directoryVersionId
                Assert.That(isCleared record, Is.False, $"DirectoryVersion {directoryVersionId} has stored events before expiry: {record}.")
        }

    /// Fires a Save's or Checkpoint's automatic expiry now. First it waits for the reminder the save's own accounting
    /// stores under the Reference's stable id and checks it is that expiry: a Reference physical deletion of `rootId`,
    /// due `retentionDays` after `savedNoEarlierThan`, so no test seeded it and the reminder service can't have delivered
    /// it. Then it delivers it, requires Ok, which the Reference answers only after it removed its reference-root edge
    /// and handed the root to reclaim, and requires the reminder deleted.
    let expireReferenceAsync
        (client: IClusterClient)
        (repositoryId: RepositoryId)
        (referenceId: ReferenceId)
        (rootId: DirectoryVersionId)
        (label: string)
        (retentionDays: single)
        (savedNoEarlierThan: Instant)
        =
        task {
            let reminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryId referenceId
            let deadline = DateTime.UtcNow + accountingDeadline
            let! first = tryGetReminderAsync client reminderId
            let mutable stored = first

            while stored.IsNone && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = tryGetReminderAsync client reminderId
                stored <- next

            let readAt = getCurrentInstant ()

            match stored with
            | None -> Assert.Fail $"The {label}'s accounting didn't store its automatic expiry within {accountingDeadline}."
            | Some reminder ->
                Assert.That(reminder.ActorName, Is.EqualTo Grace.Actors.Constants.ActorName.Reference)
                Assert.That(reminder.ReminderType, Is.EqualTo ReminderTypes.PhysicalDeletion)
                let retention = Duration.FromDays(float retentionDays)

                Assert.That(
                    reminder.ReminderTime
                    >= savedNoEarlierThan
                        .Plus(retention)
                        .Minus(clockSkew)
                    && reminder.ReminderTime
                       <= readAt.Plus(retention).Plus(clockSkew),
                    Is.True,
                    $"The {label}'s expiry is due {retentionDays} days after it was saved, between {savedNoEarlierThan} and {readAt}: {reminder.ReminderTime}."
                )

                match reminder.State with
                | ReminderState.ReferencePhysicalDeletion expiry ->
                    Assert.That(expiry.DirectoryVersionId, Is.EqualTo rootId)
                    Assert.That(expiry.DeleteReason, Is.EqualTo $"{label}: automatic deletion after {retentionDays} days")
                | other -> Assert.Fail $"The {label}'s expiry holds {other}."

                let deliveryDeadline = DateTime.UtcNow + TimeSpan.FromMinutes 2.0

                match! deliverOnceAsync deliveryDeadline client reminder with
                | Ok (), None -> ()
                | Ok (), Some _ -> Assert.Fail $"The {label}'s expiry answered Ok, and its reminder is still stored."
                | Error error, _ -> Assert.Fail $"The {label}'s expiry answered {error.Error}."
        }

    /// Whether the test found a hand-off's reclaim reminder stored, or found it already delivered.
    type ReclaimObservation =
        | DeliveredByTest
        | DeliveredBeforeTestRead

    /// Delivers the reclaim reminder a hand-off stored for `directoryVersionId` under `reminderId`, requires the reminder
    /// deleted, then requires the DirectoryVersion's state cleared (`expectReclaimed`) or kept because a retained
    /// Reference still reaches it. Call it only after the hand-off's own delivery answered Ok: a hand-off stores its
    /// reclaim before that answer, so a reminder absent here was delivered by the reminder service, which deletes it only
    /// after its own Ok.
    ///
    /// A hand-off stores its reclaim due now. A retryable answer defers it `CounterCapacityRetryDelay`; the test then
    /// waits for the stored due time before delivering again, as the next service pass would, and fails on any other
    /// error. Each call is bounded by the time left, so the whole delivery ends within `reclaimDeadline` plus one read.
    let deliverReclaimAsync
        (state: TestHostState)
        (client: IClusterClient)
        (reminderId: ReminderId)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        (expectReclaimed: bool)
        (message: string)
        =
        task {
            let deadline = DateTime.UtcNow + reclaimDeadline
            let! first = tryGetReminderAsync client reminderId
            let mutable stored = first
            let answers = ResizeArray<Result<unit, GraceError>>()

            while stored.IsSome && DateTime.UtcNow < deadline do
                let reminder = stored.Value
                Assert.That(reminder.ActorName, Is.EqualTo Grace.Actors.Constants.ActorName.DirectoryVersion)
                Assert.That(reminder.ActorId, Does.Contain($"{directoryVersionId:N}").IgnoreCase)
                Assert.That(reminder.ReminderType, Is.EqualTo ReminderTypes.PhysicalDeletion)

                match reminder.State with
                | ReminderState.DirectoryVersionPhysicalDeletion _ -> ()
                | other -> Assert.Fail $"{message} The reclaim reminder holds {other}."

                let now = getCurrentInstant ()

                Assert.That(
                    reminder.ReminderTime
                    <= now
                        .Plus(CounterCapacityRetryDelay)
                        .Plus(clockSkew),
                    Is.True,
                    $"{message} A hand-off stores its reclaim due now, or deferred one retry delay: {reminder.ReminderTime}."
                )

                if reminder.ReminderTime > now then
                    let untilDue = (reminder.ReminderTime - now).ToTimeSpan()
                    let remaining = deadline - DateTime.UtcNow
                    do! Task.Delay(TimeSpan.FromTicks(Math.Clamp(untilDue.Ticks, 0L, Math.Max(remaining.Ticks, 0L))))
                    let! next = tryGetReminderAsync client reminderId
                    stored <- next
                else
                    let! answer, after = deliverOnceAsync deadline client reminder
                    answers.Add answer

                    match answer, after with
                    | _, None -> ()
                    | Ok (), Some _ -> do! Task.Delay 250
                    | Error error, Some _ when isRetryable error -> ()
                    | Error error, Some _ -> Assert.Fail $"{message} The reclaim answered a non-retryable error: {error.Error}"

                    stored <- after

            Assert.That(
                stored.IsNone,
                Is.True,
                $"{message} The reclaim reminder is still stored after {reclaimDeadline}; its answers were {List.ofSeq answers}."
            )

            let! record = readDirectoryVersionRecordAsync state repositoryId directoryVersionId
            Assert.That(isCleared record, Is.EqualTo expectReclaimed, $"{message} Stored record: {record}.")
            return if first.IsSome then DeliveredByTest else DeliveredBeforeTestRead
        }

    /// The parent-child relationships under `rootId` in local status, parents first, the order reclaim walks them.
    let localTreeRelationships (repositoryId: RepositoryId) (status: GraceStatus) (rootId: DirectoryVersionId) =
        let relationships = ResizeArray<ParentChildRelationship>()
        let pending = Queue<DirectoryVersionId>([ rootId ])

        while pending.Count > 0 do
            let parentId = pending.Dequeue()

            for childId in status.Index[parentId].Directories do
                relationships.Add { RepositoryId = repositoryId; ParentDirectoryVersionId = parentId; ChildDirectoryVersionId = childId }
                pending.Enqueue childId

        List.ofSeq relationships

/// Proves `GET /usage/storage` end to end on the Aspire host: a real save moves the storage meter, the same content on
/// another branch does not, and deleting the last branch that holds it returns the reading to zero.
[<NonParallelizable>]
type StorageUsageAspireTests() =

    /// Reads the manifest-backed bytes for one repository through the public route as the default test caller. A 503
    /// is the route's "retry the read" answer and comes back as an error; any other failure fails the test.
    let tryReadManifestBytes (repositoryId: string) =
        task {
            use! response = Client.GetAsync($"/usage/storage?OwnerId={ownerId}&OrganizationId={organizationId}&RepositoryId={repositoryId}")
            let! body = response.Content.ReadAsStringAsync()

            if response.StatusCode = HttpStatusCode.ServiceUnavailable then
                return Error body
            else
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                use document = JsonDocument.Parse body
                let usage = document.RootElement.GetProperty("ReturnValue")
                Assert.That(usage.GetProperty("Coverage").GetString(), Is.EqualTo "partial")
                let manifestClass = usage.GetProperty("ContentClasses")[0]

                Assert.That(
                    manifestClass
                        .GetProperty("ContentClass")
                        .GetString(),
                    Is.EqualTo "manifestBackedFiles"
                )

                let bytes = manifestClass.GetProperty("RetainedLogicalBytes")
                Assert.That(bytes.ValueKind, Is.EqualTo JsonValueKind.Number, "A counted class must read as a number, never as missing.")
                return Ok(bytes.GetInt64())
        }

    /// Reads the manifest-backed bytes and requires the route to answer.
    let readManifestBytes (repositoryId: string) =
        task {
            match! tryReadManifestBytes repositoryId with
            | Ok bytes -> return bytes
            | Error body -> return failwith $"The usage route answered 503: {body}"
        }

    /// How long a reading may take to catch up with a change. Readings are eventually consistent: a save returns
    /// before its retention is recorded in the background, and the product promise is "within a few seconds"; the
    /// test allows more so a slow CI host does not flake.
    let convergenceDeadline = TimeSpan.FromSeconds 30.0

    /// How long physical deletion may take after a branch is deleted. With a zero-day logical-delete period, the
    /// Reference's deletion, its root's reclaim, and each child's reclaim each wait for a reminder pass, about a minute
    /// apart.
    let physicalDeletionDeadline = TimeSpan.FromMinutes 8.0

    /// Reads the public route until it shows `expected` or the deadline passes, the way a user who re-runs
    /// `grace repository usage` would see the reading catch up.
    let waitForManifestBytes (repositoryId: string) (expected: int64) (message: string) =
        task {
            let deadline = DateTime.UtcNow + convergenceDeadline
            let! first = readManifestBytes repositoryId
            let mutable latest = first

            while latest <> expected && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = readManifestBytes repositoryId
                latest <- next

            Assert.That(latest, Is.EqualTo expected, message)
        }


    /// Waits until an exact relationship is gone from the relationship store, or fails when physical deletion has not
    /// removed it within its deadline.
    let waitForExactRelationshipAbsent (state: TestHostState) (relationship: ExactRelationship) (message: string) =
        task {
            let key =
                match ExactRelationshipKey.create relationship with
                | Ok key -> key
                | Error error -> failwith error

            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let builder = Microsoft.Azure.Cosmos.PartitionKeyBuilder()

            let partitionKey =
                builder
                    .Add(key.PartitionKey)
                    .Add("ExactRelationship")
                    .Add(key.ItemId)
                    .Build()

            // The deadline also cancels a read or a pause in flight, so the wait never runs past it.
            use deadline = new CancellationTokenSource(physicalDeletionDeadline)
            let mutable present = true

            while present && not deadline.IsCancellationRequested do
                try
                    let! _ = container.ReadItemAsync<JsonElement>(key.ItemId, partitionKey, cancellationToken = deadline.Token)

                    do! Task.Delay(TimeSpan.FromSeconds 2.0, deadline.Token)
                with
                | :? Microsoft.Azure.Cosmos.CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound -> present <- false
                | :? OperationCanceledException -> ()

            Assert.That(present, Is.False, $"{message} The relationship {key.PartitionKey}/{key.ItemId} is still present.")
        }

    /// Deletes a branch through the public route, as `grace branch delete` does.
    let deleteBranch (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.DeleteBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- string branch.BranchId
            parameters.DeleteReason <- "Storage usage test."
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync("/branch/delete", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
        }

    /// Reads the public route until it shows `expected` or `within` passes, re-running a read that answers 503 the way
    /// a user re-runs `grace repository usage` after "retry the read".
    let waitForManifestBytesThroughRetriesWithin (within: TimeSpan) (repositoryId: string) (expected: int64) (message: string) =
        task {
            let deadline = DateTime.UtcNow + within
            let! first = tryReadManifestBytes repositoryId
            let mutable latest = first

            while latest <> Ok expected
                  && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = tryReadManifestBytes repositoryId
                latest <- next

            // NUnit prints only the type name of an F# Result, so compare the printed values.
            Assert.That($"%A{latest}", Is.EqualTo($"%A{(Ok expected: Result<int64, string>)}"), message)
        }

    /// Reads the public route until it shows `expected` or the usual deadline passes, re-running a read that answers 503.
    let waitForManifestBytesThroughRetries (repositoryId: string) (expected: int64) (message: string) =
        waitForManifestBytesThroughRetriesWithin convergenceDeadline repositoryId expected message

    /// Uploads a confirmed manifest whose content starts with `firstByte` and returns it with a FileVersion that refers
    /// to it.
    let createManifestFileStartingWith (repositoryId: string) (firstByte: byte) =
        task {
            let! uploadCorrelationId, uploadSessionId, _, manifest =
                RestartDurabilityHelpers.createConfirmedUploadSessionWithFirstByteAsync repositoryId firstByte

            let! _ = RestartDurabilityHelpers.finalizeManifestUploadAsync repositoryId uploadCorrelationId uploadSessionId manifest

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath(RestartDurabilityHelpers.exactUploadScope uploadSessionId))
                    (Sha256Hash(String.replicate 64 "e"))
                    (Blake3Hash manifest.FileContentHash)
                    String.Empty
                    true
                    manifest.Size

            fileVersion.ContentReference <- FileContentReference.FileManifest manifest
            return manifest, fileVersion
        }

    /// Uploads a confirmed manifest and returns it with a FileVersion that refers to it.
    let createManifestFile (repositoryId: string) = createManifestFileStartingWith repositoryId 11uy


    /// Saves one root holding the manifest-backed file at `directoryName` on the branch. With `waitForAccounting`, it
    /// also waits for the background step that records the content's retention, so a caller can check that a reading
    /// did not change.
    let saveManifestFile
        (state: TestHostState)
        (repositoryId: string)
        (branch: Branch.BranchDto)
        (directoryName: string)
        (fileVersion: FileVersion)
        (manifest: FileManifest)
        (waitForAccounting: bool)
        =
        task {
            let enableSave = Parameters.Branch.EnableFeatureParameters()
            enableSave.OwnerId <- ownerId
            enableSave.OrganizationId <- organizationId
            enableSave.RepositoryId <- repositoryId
            enableSave.BranchId <- string branch.BranchId
            enableSave.Enabled <- true
            enableSave.CorrelationId <- generateCorrelationId ()
            use! enableResponse = Client.PostAsync("/branch/enableSave", createJsonContent enableSave)
            let! enableBody = enableResponse.Content.ReadAsStringAsync()
            Assert.That(enableResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, enableBody)

            let directory = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath directoryName) fileVersion
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ directory ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ directory; root ]
            use! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)

            // The relationship is written after the counter applied the add, so its presence means the counter moved.
            if waitForAccounting then
                do!
                    AspireTestHost.waitForExactRelationshipAsync
                        state
                        (ExactRelationship.DirectoryVersionManifest
                            {
                                RepositoryId = Guid.Parse repositoryId
                                StoragePoolId = manifest.StoragePoolId
                                ManifestAddress = manifest.ManifestAddress
                                DirectoryVersionId = directory.DirectoryVersionId
                            })

            return directory
        }

    /// Sends counter commands through a real Orleans client connected to the hosted silo.
    let withCounter (state: TestHostState) (repositoryId: string) (manifest: FileManifest) (send: IRepositoryContentCounterActor -> Task) =
        AspireTestHost.OrleansClient.withClientAsync state (fun client ->
            client.GetGrain<IRepositoryContentCounterActor>(
                RepositoryContentCounter.primaryKey (Guid.Parse repositoryId) manifest.StoragePoolId manifest.ManifestAddress
            )
            |> send)

    /// Done-when checks for the usage route and #1158: a save shows the file's bytes, and the same content on a second
    /// branch leaves them unchanged. Deleting the first branch lets physical deletion reclaim its DirectoryVersions,
    /// and the reading stays the same while the second branch still holds the file. Deleting the second branch returns
    /// the reading to zero, as a number. Every step goes through public routes and the real deletion path.
    [<Test>]
    member _.``usage follows a manifest-backed save, ignores a second branch, and falls when the last branch holding it is deleted``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "storage-usage"
            let! initialBytes = readManifestBytes repositoryId
            Assert.That(initialBytes, Is.EqualTo 0L, "A new repository keeps nothing yet, and reads zero.")

            // A zero-day logical-delete period lets physical deletion run on the next reminder pass.
            do! WorkItemIntegrationHelpers.setLogicalDeleteDaysAsync Client repositoryId 0.0f

            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let mainBranch = branches |> Seq.head
            let! doomedBranch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"doomed-{Guid.NewGuid():N}"
            let! keptBranch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"kept-{Guid.NewGuid():N}"
            let! manifest, fileVersion = createManifestFile repositoryId

            // The save returns before Grace counts its content; the public reading catches up within the deadline.
            let! doomedDirectory = saveManifestFile state repositoryId doomedBranch "doomed" fileVersion manifest false
            do! waitForManifestBytes repositoryId manifest.Size "A save's bytes reach the public reading."

            let doomedManifestEdge =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = Guid.Parse repositoryId
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = doomedDirectory.DirectoryVersionId
                    }

            // Its absence later means something only once it has been seen present.
            do! AspireTestHost.waitForExactRelationshipAsync state doomedManifestEdge

            // A reading that stays the same proves nothing until accounting has finished, so this save waits for it.
            let! _ = saveManifestFile state repositoryId keptBranch "kept" fileVersion manifest true
            let! afterSecondBranch = readManifestBytes repositoryId
            Assert.That(afterSecondBranch, Is.EqualTo manifest.Size, "The same content on another branch is kept once.")

            // The first branch's physical deletion has finished when its DirectoryVersion's manifest edge is gone: the
            // reclaim removes it only after the counter applied the release.
            do! deleteBranch repositoryId doomedBranch

            do! waitForExactRelationshipAbsent state doomedManifestEdge "Physical deletion of the deleted branch reclaims the DirectoryVersion only it held."

            let! afterFirstDeletion = readManifestBytes repositoryId
            Assert.That(afterFirstDeletion, Is.EqualTo manifest.Size, "Content another branch still holds stays counted.")

            do! deleteBranch repositoryId keptBranch

            do!
                waitForManifestBytesThroughRetriesWithin
                    physicalDeletionDeadline
                    repositoryId
                    0L
                    "Deleting the last branch that holds the file reads zero, not missing."
        }

    /// #1181: storage commits the storage meter's write that applies the second save, and the write's acknowledgement is
    /// lost, so the meter holds an applied change its counter has not released yet. The user re-runs a read that
    /// answered 503, and reads both files' bytes, each counted once, also after both counters have nothing left for the
    /// meter to apply.
    [<Test>]
    member _.``a storage write whose acknowledgement is lost is retried and its bytes are counted once``() =
        task {
            let! state = AspireTestHost.startAsync testUserId

            let! repositoryId =
                RestartDurabilityHelpers.createRepositoryWithIdAsync
                    (AspireTestHost.lostStorageAcknowledgementRepositoryId.ToString("D"))
                    "storage-usage-lost-ack"

            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let mainBranch = branches |> Seq.head

            /// Waits until the counter for one manifest holds no pending meter change, so no later sweep can apply it again.
            let waitForCounterReleased (manifest: FileManifest) =
                withCounter state repositoryId manifest (fun counter ->
                    task {
                        let deadline = DateTime.UtcNow + convergenceDeadline
                        let! first = counter.GetPendingMeterChanges(generateCorrelationId ())
                        let mutable pending = first

                        while not pending.IsEmpty && DateTime.UtcNow < deadline do
                            do! Task.Delay 250
                            let! next = counter.GetPendingMeterChanges(generateCorrelationId ())
                            pending <- next

                        Assert.That(pending, Is.Empty, $"The meter should release the change it applied from {manifest.ManifestAddress}.")
                    })

            // The first save creates the meter's document, so the second save's apply replaces it.
            let! firstManifest, firstFile = createManifestFileStartingWith repositoryId 21uy
            let! _ = saveManifestFile state repositoryId mainBranch "first" firstFile firstManifest false
            do! waitForManifestBytesThroughRetries repositoryId firstManifest.Size "The first save is counted once."
            do! waitForCounterReleased firstManifest

            // The second save's change is applied by a write that replaces the meter's document.
            let! secondManifest, secondFile = createManifestFileStartingWith repositoryId 22uy
            Assert.That(secondManifest.ManifestAddress, Is.Not.EqualTo firstManifest.ManifestAddress)
            let! _ = saveManifestFile state repositoryId mainBranch "second" secondFile secondManifest false
            let expected = firstManifest.Size + secondManifest.Size
            do! waitForManifestBytesThroughRetries repositoryId expected "Both saves are counted once."
            do! waitForCounterReleased firstManifest
            do! waitForCounterReleased secondManifest

            let! settled = readManifestBytes repositoryId
            Assert.That(settled, Is.EqualTo expected, "The bytes are counted once after every retry has finished.")

            // The test proves nothing unless the fault fired: storage committed the meter's write, then its
            // acknowledgement was lost. The meter logs that once, whichever caller started the sweep.
            let faultLines () =
                task {
                    let! lines = AspireTestHost.readGraceServerFileLogLinesAsync state

                    return
                        lines
                        |> List.filter (fun line ->
                            line.Contains(Grace.Actors.LostStorageAcknowledgement.CommittedMarker)
                            && line.Contains(repositoryId))
                }

            let deadline = DateTime.UtcNow + convergenceDeadline
            let! first = faultLines ()
            let mutable fired = first

            while fired.IsEmpty && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = faultLines ()
                fired <- next

            Assert.That(fired, Has.Length.EqualTo 1, "Storage should commit the meter write whose acknowledgement is lost exactly once.")
        }

    /// Done-when checks for #1160 on the Aspire host. A Save and a Checkpoint on one branch share the directory `shared`,
    /// and each also holds a directory only it reaches. Nothing seeds a reminder: each expiry is the one the save's own
    /// accounting stored, due after the repository's own retention period, and each reclaim is the one the expiry or a
    /// reclaimed parent handed off. The Save's expiry frees only its own directory's bytes and keeps `shared`, which the
    /// Checkpoint still reaches. The Checkpoint's expiry then frees the rest, and the public reading falls to zero, as a
    /// number.
    ///
    /// Every absence checked after an expiry was first seen present. The hand-off of `shared`'s reclaim from the Save's
    /// root isn't proved here: a delivered reminder that keeps `shared` leaves nothing a missing one wouldn't, and the
    /// reminder service may deliver it before the test reads it. The unit test
    /// `ReclaimCondemnsFirstAndHandsEachChildItsReminderAfterItsEdgeIsGone` covers that every removed child edge hands
    /// its child a reclaim.
    [<Test>]
    member _.``an expired Save and Checkpoint free the storage only they held and keep what they share``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "expired-reclaim"
            let repositoryGuid = Guid.Parse repositoryId
            let! repository = ExpiredReferenceReclaimHelpers.getRepositoryAsync repositoryGuid
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let branch = branches |> Seq.head

            for route in
                [
                    "/branch/enableSave"
                    "/branch/enableCheckpoint"
                ] do
                let enable = Parameters.Branch.EnableFeatureParameters()
                enable.OwnerId <- ownerId
                enable.OrganizationId <- organizationId
                enable.RepositoryId <- repositoryId
                enable.BranchId <- string branch.BranchId
                enable.Enabled <- true
                enable.CorrelationId <- generateCorrelationId ()
                use! response = Client.PostAsync(route, createJsonContent enable)
                let! body = response.Content.ReadAsStringAsync()
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)

            let! sharedManifest, sharedFile = createManifestFileStartingWith repositoryId 31uy
            let! saveManifest, saveFile = createManifestFileStartingWith repositoryId 32uy
            let! checkpointManifest, checkpointFile = createManifestFileStartingWith repositoryId 33uy

            let shared = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "shared") sharedFile
            let saveOnly = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "save-only") saveFile
            let checkpointOnly = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "checkpoint-only") checkpointFile
            let saveRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ saveOnly; shared ]

            let checkpointRoot =
                BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ checkpointOnly; shared ]

            let directories =
                [
                    shared
                    saveOnly
                    checkpointOnly
                    saveRoot
                    checkpointRoot
                ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId directories

            let createReference (route: string) (root: Grace.Types.Common.DirectoryVersion) =
                task {
                    let referenceId = Guid.NewGuid()
                    let parameters = Parameters.Branch.CreateReferenceParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- string branch.BranchId
                    parameters.ReferenceId <- referenceId
                    parameters.DirectoryVersionId <- root.DirectoryVersionId
                    parameters.Sha256Hash <- root.Sha256Hash
                    parameters.Blake3Hash <- root.Blake3Hash
                    parameters.Message <- "#1160 expired reclaim"
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                    return referenceId
                }

            let saveCreatedNoEarlierThan = getCurrentInstant ()
            let! saveReferenceId = createReference "/branch/save" saveRoot
            let checkpointCreatedNoEarlierThan = getCurrentInstant ()
            let! checkpointReferenceId = createReference "/branch/checkpoint" checkpointRoot

            let manifestEdge (directory: Grace.Types.Common.DirectoryVersion) (manifest: FileManifest) =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = directory.DirectoryVersionId
                    }

            let parentChild (parent: Grace.Types.Common.DirectoryVersion) (child: Grace.Types.Common.DirectoryVersion) : ParentChildRelationship =
                { RepositoryId = repositoryGuid; ParentDirectoryVersionId = parent.DirectoryVersionId; ChildDirectoryVersionId = child.DirectoryVersionId }

            let referenceRoot (root: Grace.Types.Common.DirectoryVersion) referenceId =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryGuid; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = referenceId }

            let sharedEdge = manifestEdge shared sharedManifest
            let saveEdge = manifestEdge saveOnly saveManifest
            let checkpointEdge = manifestEdge checkpointOnly checkpointManifest
            let saveRootEdge = referenceRoot saveRoot saveReferenceId
            let checkpointRootEdge = referenceRoot checkpointRoot checkpointReferenceId
            let saveRootToShared = ExactRelationship.ParentChild(parentChild saveRoot shared)
            let saveRootToSaveOnly = ExactRelationship.ParentChild(parentChild saveRoot saveOnly)
            let checkpointRootToShared = ExactRelationship.ParentChild(parentChild checkpointRoot shared)

            // An absence later means something only once it has been seen present.
            for relationship in
                [
                    sharedEdge
                    saveEdge
                    checkpointEdge
                    saveRootEdge
                    checkpointRootEdge
                    saveRootToShared
                    saveRootToSaveOnly
                    checkpointRootToShared
                    ExactRelationship.ParentChild(parentChild checkpointRoot checkpointOnly)
                ] do
                do! AspireTestHost.waitForExactRelationshipAsync state relationship

            do!
                ExpiredReferenceReclaimHelpers.requireStoredAsync
                    state
                    repositoryGuid
                    (directories
                     |> List.map (fun directory -> directory.DirectoryVersionId))

            do!
                waitForManifestBytesThroughRetries
                    repositoryId
                    (sharedManifest.Size
                     + saveManifest.Size
                     + checkpointManifest.Size)
                    "Each manifest is counted once, however many References reach it."

            let present relationship = HostedGrainProbes.relationshipPresentAsync state relationship

            let assertPresence (expected: (ExactRelationship * bool * string) list) =
                task {
                    for relationship, expectedPresent, message in expected do
                        let! isPresent = present relationship
                        Assert.That(isPresent, Is.EqualTo expectedPresent, message)
                }

            let assertRecords (expected: (Grace.Types.Common.DirectoryVersion * bool) list) =
                task {
                    for directory, expectedCleared in expected do
                        let! record = HostedGrainProbes.readDirectoryVersionRecordAsync state repositoryGuid directory.DirectoryVersionId

                        Assert.That(
                            HostedGrainProbes.isCleared record,
                            Is.EqualTo expectedCleared,
                            $"'{directory.RelativePath}' ({directory.DirectoryVersionId}) stored record: {record}."
                        )
                }

            do!
                HostedGrainProbes.withClusterClientAsync state (fun client ->
                    task {
                        do!
                            ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                client
                                repositoryGuid
                                saveReferenceId
                                saveRoot.DirectoryVersionId
                                "Save"
                                repository.SaveDays
                                saveCreatedNoEarlierThan

                        do!
                            assertPresence [ saveRootEdge, false, "The expired Save no longer reaches its root."
                                             checkpointRootEdge, true, "The Save's expiry leaves the Checkpoint's root edge." ]

                        let! _ =
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid saveReferenceId saveRoot.DirectoryVersionId)
                                repositoryGuid
                                saveRoot.DirectoryVersionId
                                true
                                "The expired Save's hand-off reclaims its root."

                        let! _ =
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild saveRoot saveOnly))
                                repositoryGuid
                                saveOnly.DirectoryVersionId
                                true
                                "The directory only the expired Save reached is reclaimed."

                        let! sharedObservation =
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild saveRoot shared))
                                repositoryGuid
                                shared.DirectoryVersionId
                                false
                                "The directory the Checkpoint still reaches is kept."

                        TestContext.Progress.WriteLine($"#1160: the kept shared directory's reclaim was {sharedObservation}.")

                        do!
                            assertPresence [ saveRootToSaveOnly, false, "Reclaiming the Save's root removes its edge to the directory only it reached."
                                             saveRootToShared, false, "Reclaiming the Save's root removes its edge to the shared directory."
                                             checkpointRootToShared, true, "The retained Checkpoint still reaches the shared directory."
                                             saveEdge, false, "Reclaim releases the manifest only the expired Save held."
                                             sharedEdge, true, "The shared manifest keeps its holder."
                                             checkpointEdge, true, "The Checkpoint's own manifest is untouched by the Save's expiry." ]

                        do!
                            assertRecords [ checkpointRoot, false
                                            checkpointOnly, false ]

                        return ()
                    })

            do!
                waitForManifestBytesThroughRetries
                    repositoryId
                    (sharedManifest.Size + checkpointManifest.Size)
                    "The reading falls by the bytes only the expired Save held, and keeps what it shares with the Checkpoint."

            do!
                HostedGrainProbes.withClusterClientAsync state (fun client ->
                    task {
                        do!
                            ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                client
                                repositoryGuid
                                checkpointReferenceId
                                checkpointRoot.DirectoryVersionId
                                "Checkpoint"
                                repository.CheckpointDays
                                checkpointCreatedNoEarlierThan

                        do! assertPresence [ checkpointRootEdge, false, "The expired Checkpoint no longer reaches its root." ]

                        let! _ =
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid checkpointReferenceId checkpointRoot.DirectoryVersionId)
                                repositoryGuid
                                checkpointRoot.DirectoryVersionId
                                true
                                "The expired Checkpoint's hand-off reclaims its root."

                        for child in [ shared; checkpointOnly ] do
                            let! _ =
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild checkpointRoot child))
                                    repositoryGuid
                                    child.DirectoryVersionId
                                    true
                                    $"'{child.RelativePath}' is reclaimed once its last holder expires."

                            ()

                        do!
                            assertPresence [ sharedEdge, false, "The shared manifest is released after its last holder expires."
                                             checkpointEdge, false, "Reclaim releases the manifest only the expired Checkpoint held." ]

                        return ()
                    })

            do! waitForManifestBytesThroughRetries repositoryId 0L "After the last holder expires the reading is zero, not missing."
        }

/// #1160's last done-when, composed with #1161's hosted CLI fixture: a working copy whose only Save expired and was
/// reclaimed saves again through #1161's recovery. The Save's retention period is simulated by delivering its expiry
/// now; nothing waits `SaveDays`.
[<NonParallelizable>]
type ExpiredSaveCliRecoveryServerTests() =

    /// The CLI's first Save is the only Reference reaching its tree. Its expiry, fired now, and the reclaims it hands
    /// off clear every DirectoryVersion local status names, so the server answers the old root as missing. The next CLI
    /// save then succeeds, as #1161 promises, and creates exactly one Save. That Save reaches a whole tree of fresh ids:
    /// the unchanged directories `a`, `a/b` and `d` get new ids with their old hashes, which only recovery's rebuild
    /// gives them, and every file the server holds has the hash local status records, including the edited one.
    [<Test; NonParallelizable>]
    member _.``a working copy whose Save expired saves through recovery after its tree is reclaimed``() =
        MissingDirectoryVersionRecoveryHelpers.withFirstSaveAsync (fun saved ->
            task {
                let state = HostState.Value
                let! repository = ExpiredReferenceReclaimHelpers.getRepositoryAsync saved.RepositoryId
                let! idleStatus = Grace.CLI.Services.readGraceStatusFile ()
                let rootId = idleStatus.RootDirectoryId
                let! branch = BranchServerTestHelpers.getBranchAsync (string saved.RepositoryId) (string saved.BranchId)
                let saveReferenceId = branch.LatestSave.ReferenceId
                Assert.That(branch.LatestSave.DirectoryId, Is.EqualTo rootId)
                let relationships = ExpiredReferenceReclaimHelpers.localTreeRelationships saved.RepositoryId idleStatus rootId
                Assert.That(relationships, Is.Not.Empty, "The saved tree has directories under its root.")

                let saveRootEdge =
                    ExactRelationship.ReferenceRoot { RepositoryId = saved.RepositoryId; RootDirectoryVersionId = rootId; ReferenceId = saveReferenceId }

                // Every absence or missing answer below was first seen present.
                do! AspireTestHost.waitForExactRelationshipAsync state saveRootEdge
                do! ExpiredReferenceReclaimHelpers.requireStoredAsync state saved.RepositoryId idleStatus.Index.Keys
                use! idleRootResponse = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync saved.RepositoryId rootId
                Assert.That(idleRootResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, "The server has the idle root before the Save expires.")

                do!
                    HostedGrainProbes.withClusterClientAsync state (fun client ->
                        task {
                            do!
                                ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                    client
                                    saved.RepositoryId
                                    saveReferenceId
                                    rootId
                                    "Save"
                                    repository.SaveDays
                                    branch.LatestSave.CreatedAt

                            let! rootEdgePresent = HostedGrainProbes.relationshipPresentAsync state saveRootEdge
                            Assert.That(rootEdgePresent, Is.False, "The expired Save no longer reaches its root.")

                            let! _ =
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    (Grace.Actors.DirectoryVersion.rootReclaimReminderId saved.RepositoryId saveReferenceId rootId)
                                    saved.RepositoryId
                                    rootId
                                    true
                                    "The expired Save's hand-off reclaims its root."

                            for relationship in relationships do
                                let! _ =
                                    ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                        state
                                        client
                                        (Grace.Actors.DirectoryVersion.childReclaimReminderId relationship)
                                        saved.RepositoryId
                                        relationship.ChildDirectoryVersionId
                                        true
                                        $"{relationship.ChildDirectoryVersionId} is reclaimed: only the expired Save reached it."

                                ()

                            return ()
                        })

                let! rootResponse = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync saved.RepositoryId rootId
                do! MissingDirectoryVersionRecoveryHelpers.assertTypedMissing [| rootId |] rootResponse
                let! savesBefore = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved

                File.WriteAllText(Path.Combine(saved.RootDirectory, "c", "sibling.txt"), "save after the idle copy's Save expired")
                MissingDirectoryVersionRecoveryHelpers.saveThroughCli "save after the idle copy's Save expired"

                let! status, tree = MissingDirectoryVersionRecoveryHelpers.assertLatestSaveTreeIsCompleteAsync saved

                for directoryVersion in tree do
                    Assert.That(
                        idleStatus.Index.ContainsKey directoryVersion.DirectoryVersionId,
                        Is.False,
                        $"Every DirectoryVersion the expired Save held was reclaimed, so recovery rebuilds '{directoryVersion.RelativePath}'."
                    )

                for unchanged in [ "a"; "a/b"; "d" ] do
                    let idleId = MissingDirectoryVersionRecoveryHelpers.idInStatus idleStatus unchanged
                    let rebuiltId = MissingDirectoryVersionRecoveryHelpers.idInStatus status unchanged
                    Assert.That(rebuiltId, Is.Not.EqualTo idleId, $"Recovery rebuilt the unchanged '{unchanged}' under a new id.")

                    Assert.That(
                        string status.Index[rebuiltId].Sha256Hash,
                        Is.EqualTo(string idleStatus.Index[idleId].Sha256Hash),
                        $"The rebuilt '{unchanged}' holds the content it held before."
                    )

                let fileHashes (files: (string * string) seq) = files |> Map.ofSeq

                let localFiles =
                    status.Index.Values
                    |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                    |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash)
                    |> fileHashes

                let idleFiles =
                    idleStatus.Index.Values
                    |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                    |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash)
                    |> fileHashes

                let serverFiles =
                    tree
                    |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                    |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash)
                    |> fileHashes

                Assert.That(serverFiles, Is.EquivalentTo localFiles, "The saved tree holds every file with the hash local status records.")

                Assert.That(
                    serverFiles["c/sibling.txt"],
                    Is.Not.EqualTo idleFiles["c/sibling.txt"],
                    "The saved tree holds the edited sibling, not its content before the expiry."
                )

                let! savesAfter = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved
                Assert.That(savesAfter, Is.EqualTo(savesBefore + 1), "Recovery creates exactly one Save.")
            })
