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

    /// Delivers test reminders under the same host lock used by the physical-deletion fixture.
    let withPausedReminderServiceAsync state work = withReminderServicePausedAsync state (fun () -> withClusterClientAsync state work :> Task)

    /// How long a save's background accounting may take to store its expiry or count its content. It starts when the
    /// save returns and runs through the hosted subscriber, which every parallel test in the run shares.
    let accountingDeadline = TimeSpan.FromSeconds 60.0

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

    /// After an Ok answer, deletes a delivered reminder the way the reminder service does: a DirectoryVersion's only
    /// while it is still the one delivered, any other unconditionally.
    let deleteDeliveredAsync (deadline: DateTime) (client: IClusterClient) (reminder: ReminderDto) =
        task {
            let actor = client.GetGrain<IReminderActor>(reminder.ReminderId)

            if reminder.ActorName = Grace.Actors.Constants.ActorName.DirectoryVersion then
                let! _ = within deadline (TimeSpan.FromSeconds 30.0) (actor.DeleteIfUnchanged reminder reminder.CorrelationId)
                ()
            else
                do! withinAction deadline (TimeSpan.FromSeconds 30.0) (actor.Delete reminder.CorrelationId)
        }

    /// Delivers one stored reminder the way the reminder service does: `Remind`, then the delete when the answer is Ok.
    /// Returns the answer and the reminder as stored afterwards, so a delete that storage didn't apply shows.
    let deliverOnceAsync (deadline: DateTime) (client: IClusterClient) (reminder: ReminderDto) =
        task {
            let actor = client.GetGrain<IReminderActor>(reminder.ReminderId)
            let! answer = within deadline (TimeSpan.FromMinutes 2.0) (actor.Remind reminder.CorrelationId)

            match answer with
            | Ok () -> do! deleteDeliveredAsync deadline client reminder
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
    /// cleared it, not that the read can't see it. It reads through `readRecord`.
    let requireStoredReadingAsync
        (readRecord: RepositoryId -> DirectoryVersionId -> Task<StoredRecord>)
        (repositoryId: RepositoryId)
        (directoryVersionIds: DirectoryVersionId seq)
        =
        task {
            for directoryVersionId in directoryVersionIds do
                let! record = readRecord repositoryId directoryVersionId
                Assert.That(isCleared record, Is.False, $"DirectoryVersion {directoryVersionId} has stored events before expiry: {record}.")
        }

    /// `requireStoredReadingAsync`, opening a Cosmos client for each read.
    let requireStoredAsync (state: TestHostState) = requireStoredReadingAsync (readDirectoryVersionRecordAsync true state)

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

    /// Requires a stored reminder to be the reclaim of one DirectoryVersion, due now or deferred at most one retry delay.
    let private requireReclaimReminder (directoryVersionId: DirectoryVersionId) (message: string) (reminder: ReminderDto) =
        Assert.That(reminder.ActorName, Is.EqualTo Grace.Actors.Constants.ActorName.DirectoryVersion)
        Assert.That(reminder.ActorId, Does.Contain($"{directoryVersionId:N}").IgnoreCase)
        Assert.That(reminder.ReminderType, Is.EqualTo ReminderTypes.PhysicalDeletion)

        match reminder.State with
        | ReminderState.DirectoryVersionPhysicalDeletion _ -> ()
        | other -> Assert.Fail $"{message} The reclaim reminder holds {other}."

        Assert.That(
            reminder.ReminderTime
            <= getCurrentInstant()
                .Plus(CounterCapacityRetryDelay)
                .Plus(clockSkew),
            Is.True,
            $"{message} A hand-off stores its reclaim due now, or deferred one retry delay: {reminder.ReminderTime}."
        )

    /// Delivers a deferred reclaim reminder now instead of waiting until it is due; `Remind` doesn't check the due time.
    /// Call it with the reminder service paused, so nothing else can deliver the reminder. It first requires the stored
    /// reminder to still be `deferred`, whose position the delivery continues from.
    let deliverDeferredReclaimAsync (client: IClusterClient) (directoryVersionId: DirectoryVersionId) (message: string) (deferred: ReminderDto) =
        task {
            let! stored = tryGetReminderAsync client deferred.ReminderId
            Assert.That((stored = Some deferred), Is.True, $"{message} The stored reminder is still the deferral that was checked: {stored}.")
            requireReclaimReminder directoryVersionId message deferred
            return! deliverOnceAsync (DateTime.UtcNow.AddMinutes 2.0) client deferred
        }

    /// With the reminder service paused, requires and delivers the scheduled reminder and verifies the stored outcome,
    /// which it reads through `readRecord`.
    let deliverReclaimReadingAsync
        (readRecord: RepositoryId -> DirectoryVersionId -> Task<StoredRecord>)
        (client: IClusterClient)
        (reminderId: ReminderId)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        (expectCleared: bool)
        (message: string)
        =
        task {
            let deadline = DateTime.UtcNow + reclaimDeadline
            let! first = tryGetReminderAsync client reminderId
            Assert.That(first.IsSome, Is.True, $"{message} The reclaim hand-off did not store its reminder.")
            let mutable stored = first
            let answers = ResizeArray<Result<unit, GraceError>>()

            while stored.IsSome && DateTime.UtcNow < deadline do
                let reminder = stored.Value
                requireReclaimReminder directoryVersionId message reminder
                let now = getCurrentInstant ()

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
                    | Error error, _ when not (isRetryable error) -> Assert.Fail $"{message} The reclaim answered a non-retryable error: {error.Error}"
                    | Error _, Some deferred when deferred.ReminderTime <= reminder.ReminderTime ->
                        Assert.Fail $"{message} A retryable failure did not advance the stored reminder time."
                    | Ok (), Some _ -> do! Task.Delay 250
                    | _ -> ()

                    stored <- after

            Assert.That(
                stored.IsNone,
                Is.True,
                $"{message} The reclaim reminder is still stored after {reclaimDeadline}; its answers were {List.ofSeq answers}."
            )

            let! record = readRecord repositoryId directoryVersionId
            Assert.That(isCleared record, Is.EqualTo expectCleared, $"{message} Stored record: {record}.")
        }

    /// `deliverReclaimReadingAsync`, opening a Cosmos client for its read.
    let deliverReclaimAsync (state: TestHostState) = deliverReclaimReadingAsync (readDirectoryVersionRecordAsync true state)

    /// `HostedGrainProbes.relationshipPresentAsync` through a container the caller owns, for a test with hundreds of reads.
    let relationshipPresentInAsync (container: Microsoft.Azure.Cosmos.Container) relationship =
        task {
            let key =
                match ExactRelationshipKey.create relationship with
                | Ok key -> key
                | Error error -> invalidOp error

            let partitionKey =
                Microsoft
                    .Azure
                    .Cosmos
                    .PartitionKeyBuilder()
                    .Add(key.PartitionKey)
                    .Add("ExactRelationship")
                    .Add(key.ItemId)
                    .Build()

            try
                let! _ = bounded (container.ReadItemAsync<JsonElement>(key.ItemId, partitionKey))
                return true
            with
            | :? Microsoft.Azure.Cosmos.CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound -> return false
        }

    /// `AspireTestHost.waitForExactRelationshipAsync` through a container the caller owns: up to 30 seconds.
    let waitForRelationshipInAsync (container: Microsoft.Azure.Cosmos.Container) relationship =
        task {
            let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 30.0
            let! first = relationshipPresentInAsync container relationship
            let mutable present = first

            while not present && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = relationshipPresentInAsync container relationship
                present <- next

            Assert.That(present, Is.True, $"The relationship {relationship} was not recorded within 30 seconds.")
        }

    /// `HostedGrainProbes.readDirectoryVersionRecordAsync true` through a container the caller owns: the same partition
    /// query, and the same refusal of a stored State that isn't an event array.
    let readDirectoryVersionRecordInAsync
        (container: Microsoft.Azure.Cosmos.Container)
        (repositoryId: RepositoryId)
        (directoryVersionId: DirectoryVersionId)
        : Task<StoredRecord>
        =
        task {
            let query =
                Microsoft
                    .Azure
                    .Cosmos
                    .QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @scope AND c.PartitionKey2 = @grainType")
                    .WithParameter("@scope", string repositoryId)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)

            use iterator = container.GetItemQueryIterator<JsonElement>(query)
            let counts = ResizeArray<int>()

            while iterator.HasMoreResults do
                let! page = bounded (iterator.ReadNextAsync())

                for document in page do
                    let id = document.GetProperty("id").GetString()

                    if
                        id.Contains($"{directoryVersionId:N}", StringComparison.OrdinalIgnoreCase)
                        || id.Contains($"{directoryVersionId:D}", StringComparison.OrdinalIgnoreCase)
                    then
                        match document.TryGetProperty "State" with
                        | true, stored when stored.ValueKind = JsonValueKind.Array -> counts.Add(stored.GetArrayLength())
                        | true, stored when stored.ValueKind = JsonValueKind.Null -> counts.Add 0
                        | false, _ -> counts.Add 0
                        | true, stored -> invalidOp $"DirectoryVersion {directoryVersionId}'s stored record has a {stored.ValueKind} State, not an event array."

            let events = Seq.sum counts
            return if events > 0 then Events events else NoEvents counts.Count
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
[<Parallelizable(ParallelScope.Self)>]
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
    /// Reference's deletion, its root's reclaim, and each child's reclaim each wait for a reminder pass, five seconds
    /// apart in hosted runs. The deadline leaves room for a slow host.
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

    /// #1401 full deletion replay below two levels, through the ordinary Branch delete. The doomed Branch's Save holds an
    /// exclusive chain `a/b/c/d` (depth four, a manifest at `d`) and the subtree `a/b/s/t` (a manifest at `t`) that a kept
    /// Branch's Save also reaches through its own `a` and `a/b`. With the reminder service paused, the test delivers each
    /// reminder the delete and the reclaims handed off, parents first. Every exclusive level is cleared and its manifest
    /// released; `s` is retained, `t` never gets a reclaim, and the kept tree and its bytes stay readable. The leaf `d`'s
    /// reclaim is delivered twice before its reminder is deleted, the way the reminder service redelivers when a delete
    /// after Ok is lost. Retention is simulated: a zero-day logical-delete period makes each reminder due now.
    [<Test; NonParallelizable>]
    member _.``deleting a branch reclaims an exclusive chain four levels deep and keeps a subtree another branch reaches``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "deep-branch-reclaim"
            let repositoryGuid = Guid.Parse repositoryId
            do! WorkItemIntegrationHelpers.setLogicalDeleteDaysAsync Client repositoryId 0.0f
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let mainBranch = branches |> Seq.head
            let! doomedBranch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"deep-doomed-{Guid.NewGuid():N}"
            let! keptBranch = BranchServerTestHelpers.createBranchAsync repositoryId mainBranch $"deep-kept-{Guid.NewGuid():N}"
            let! exclusiveManifest, exclusiveFile = createManifestFileStartingWith repositoryId 41uy
            let! sharedManifest, sharedFile = createManifestFileStartingWith repositoryId 42uy

            let directory (relativePath: string) children =
                BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath relativePath) children

            // Doomed: root -> a -> a/b -> { a/b/c -> a/b/c/d [exclusive], a/b/s -> a/b/s/t [shared] }.
            let d = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "a/b/c/d") exclusiveFile
            let c = directory "a/b/c" [ d ]
            let t = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "a/b/s/t") sharedFile
            let s = directory "a/b/s" [ t ]
            let doomedB = directory "a/b" [ c; s ]
            let doomedA = directory "a" [ doomedB ]
            let doomedRoot = directory (string Constants.RootDirectoryPath) [ doomedA ]
            // Kept: root -> a -> a/b -> a/b/s, its own `a` and `a/b`, sharing `s` and `t`.
            let keptB = directory "a/b" [ s ]
            let keptA = directory "a" [ keptB ]
            let keptRoot = directory (string Constants.RootDirectoryPath) [ keptA ]

            do!
                BranchServerTestHelpers.saveDirectoryVersionsAsync
                    repositoryId
                    [
                        d
                        c
                        t
                        s
                        doomedB
                        doomedA
                        doomedRoot
                        keptB
                        keptA
                        keptRoot
                    ]

            let save (branch: Branch.BranchDto) (root: Grace.Types.Common.DirectoryVersion) =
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
                    use! response = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                }

            do! save doomedBranch doomedRoot
            do! save keptBranch keptRoot

            let parentChild (parent: Grace.Types.Common.DirectoryVersion) (child: Grace.Types.Common.DirectoryVersion) : ParentChildRelationship =
                { RepositoryId = repositoryGuid; ParentDirectoryVersionId = parent.DirectoryVersionId; ChildDirectoryVersionId = child.DirectoryVersionId }

            let manifestEdge (holder: Grace.Types.Common.DirectoryVersion) (manifest: FileManifest) =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = holder.DirectoryVersionId
                    }

            // The doomed chain, parents first, the order reclaim walks it, with each child's depth.
            let doomedEdges =
                [
                    1, parentChild doomedRoot doomedA
                    2, parentChild doomedA doomedB
                    3, parentChild doomedB c
                    3, parentChild doomedB s
                    4, parentChild c d
                ]

            let keptEdges =
                [
                    parentChild keptRoot keptA
                    parentChild keptA keptB
                    parentChild keptB s
                    parentChild s t
                ]

            let exclusiveEdge = manifestEdge d exclusiveManifest
            let sharedEdge = manifestEdge t sharedManifest

            // Every absence checked later was first seen present.
            for relationship in
                (doomedEdges
                 |> List.map (snd >> ExactRelationship.ParentChild))
                @ (keptEdges
                   |> List.map ExactRelationship.ParentChild)
                  @ [ exclusiveEdge; sharedEdge ] do
                do! AspireTestHost.waitForExactRelationshipAsync state relationship

            let allDirectories =
                [
                    d
                    c
                    t
                    s
                    doomedB
                    doomedA
                    doomedRoot
                    keptB
                    keptA
                    keptRoot
                ]

            do!
                ExpiredReferenceReclaimHelpers.requireStoredAsync
                    state
                    repositoryGuid
                    (allDirectories
                     |> List.map (fun directory -> directory.DirectoryVersionId))

            do! waitForManifestBytesThroughRetries repositoryId (exclusiveManifest.Size + sharedManifest.Size) "Both manifests are counted before the delete."

            let! exclusiveBefore =
                ManifestCounterFixtures.getCounterAsync state repositoryGuid exclusiveManifest.StoragePoolId exclusiveManifest.ManifestAddress

            let! sharedBefore = ManifestCounterFixtures.getCounterAsync state repositoryGuid sharedManifest.StoragePoolId sharedManifest.ManifestAddress
            let! doomedReferences = BranchServerTestHelpers.getBranchReferencesAsync repositoryId (string doomedBranch.BranchId)

            let doomedSave =
                doomedReferences
                |> Array.filter (fun reference -> reference.DirectoryId = doomedRoot.DirectoryVersionId)
                |> Array.exactlyOne

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = doomedRoot.DirectoryVersionId; ReferenceId = doomedSave.ReferenceId })

            /// Finds the logical-delete reminder the Branch delete gave one Reference: not its automatic expiry.
            let findDeletionReminderAsync (client: IClusterClient) (referenceId: ReferenceId) =
                task {
                    use cosmos = AspireTestHost.createCosmosClient state
                    let container = cosmos.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
                    let automatic = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryGuid referenceId
                    let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 60.0
                    let mutable found = None

                    while found.IsNone && DateTime.UtcNow < deadline do
                        let query =
                            Microsoft
                                .Azure
                                .Cosmos
                                .QueryDefinition(
                                    "SELECT VALUE c.State.Reminder.ReminderId FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ActorName = @actorName AND ENDSWITH(LOWER(c.State.Reminder.ActorId), @referenceId)"
                                )
                                .WithParameter("@grainType", Grace.Actors.Constants.StateName.Reminder)
                                .WithParameter("@actorName", Grace.Actors.Constants.ActorName.Reference)
                                .WithParameter("@referenceId", $"{referenceId:N}")

                        use iterator = container.GetItemQueryIterator<string>(query)
                        let ids = ResizeArray<Guid>()

                        while iterator.HasMoreResults do
                            let! page = iterator.ReadNextAsync()
                            ids.AddRange(page |> Seq.map Guid.Parse)

                        let candidates =
                            ids
                            |> Seq.filter (fun id -> id <> automatic)
                            |> List.ofSeq

                        Assert.That(candidates.Length, Is.LessThanOrEqualTo 1, $"Reference {referenceId} has one deletion reminder: {candidates}.")

                        match candidates with
                        | [ id ] ->
                            let! reminder = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client id
                            found <- reminder
                        | _ -> do! Task.Delay 500

                    match found with
                    | Some reminder -> return reminder
                    | None -> return failwith $"The Branch delete stored no deletion reminder for Reference {referenceId} within 60 seconds."
                }

            /// Delivers one reminder through the module's immediate delivery helper, with the two-minute bound the
            /// expiry caller uses, and requires Ok and the reminder deleted.
            let deliverRequiredAsync (client: IClusterClient) (reminder: ReminderDto) (label: string) =
                task {
                    match! ExpiredReferenceReclaimHelpers.deliverOnceAsync (DateTime.UtcNow + TimeSpan.FromMinutes 2.0) client reminder with
                    | Ok (), None -> ()
                    | Ok (), Some _ -> Assert.Fail $"{label} answered Ok, and its reminder is still stored."
                    | Error error, _ -> Assert.Fail $"{label} answered {error.Error}"
                }

            let present relationship = HostedGrainProbes.relationshipPresentAsync state relationship

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
                    task {
                        do! deleteBranch repositoryId doomedBranch

                        // Each doomed Reference's deletion, then its root's reclaim. A root another Reference still
                        // reaches is retained.
                        for reference in doomedReferences do
                            let! reminder = findDeletionReminderAsync client reference.ReferenceId

                            match reminder.State with
                            | ReminderState.ReferencePhysicalDeletion deletion ->
                                Assert.That(deletion.BranchId, Is.EqualTo doomedBranch.BranchId)
                                Assert.That(deletion.DirectoryVersionId, Is.EqualTo reference.DirectoryId)
                            | other -> Assert.Fail $"Reference {reference.ReferenceId}'s deletion reminder holds {other}."

                            do! deliverRequiredAsync client reminder $"Reference {reference.ReferenceId}'s physical deletion"

                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid reference.ReferenceId reference.DirectoryId)
                                    repositoryGuid
                                    reference.DirectoryId
                                    (reference.DirectoryId = doomedRoot.DirectoryVersionId)
                                    $"Depth 0: Reference {reference.ReferenceId}'s root."

                        for depth, relationship in doomedEdges do
                            let reminderId = Grace.Actors.DirectoryVersion.childReclaimReminderId relationship
                            let retained = relationship.ChildDirectoryVersionId = s.DirectoryVersionId

                            // One safe repeat: `d`'s reclaim is delivered once without deleting its reminder, proved cleared,
                            // then the same stored reminder is delivered again and deleted.
                            if relationship.ChildDirectoryVersionId = d.DirectoryVersionId then
                                let! stored = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client reminderId
                                Assert.That(stored.IsSome, Is.True, "Depth 4: the reclaim of `d` was handed off.")

                                let! first =
                                    client
                                        .GetGrain<IReminderActor>(reminderId)
                                        .Remind stored.Value.CorrelationId

                                match first with
                                | Ok () -> ()
                                | Error error -> Assert.Fail $"Depth 4: the first delivery of `d`'s reclaim answered {error.Error}"

                                // The first delivery really reclaimed `d`, so the repeat below lands on a cleared leaf
                                // through the same stored reminder.
                                let! afterFirst = HostedGrainProbes.readDirectoryVersionRecordAsync true state repositoryGuid d.DirectoryVersionId
                                Assert.That(HostedGrainProbes.isCleared afterFirst, Is.True, $"Depth 4: the first delivery cleared `d`: {afterFirst}.")
                                let! exclusiveAfterFirst = present exclusiveEdge
                                Assert.That(exclusiveAfterFirst, Is.False, "Depth 4: the first delivery released the exclusive manifest edge.")
                                let! stillStored = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client reminderId

                                let identity (reminder: ReminderDto option) =
                                    reminder
                                    |> Option.map (fun r -> r.ReminderId, r.ReminderTime)

                                Assert.That(identity stillStored, Is.EqualTo(identity stored), "Depth 4: the repeat delivers the same stored reminder.")

                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    reminderId
                                    repositoryGuid
                                    relationship.ChildDirectoryVersionId
                                    (not retained)
                                    $"Depth {depth}: {relationship.ChildDirectoryVersionId}."

                        // `s` is retained, so it hands `t` no reclaim.
                        let! tReclaim =
                            ExpiredReferenceReclaimHelpers.tryGetReminderAsync client (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild s t))

                        Assert.That(tReclaim.IsNone, Is.True, "A retained `s` hands its child no reclaim.")

                        for _, relationship in doomedEdges do
                            let! isPresent = present (ExactRelationship.ParentChild relationship)
                            Assert.That(isPresent, Is.False, $"The reclaimed parent's edge {relationship} is gone.")

                        for relationship in keptEdges do
                            let! isPresent = present (ExactRelationship.ParentChild relationship)
                            Assert.That(isPresent, Is.True, $"The kept tree's edge {relationship} remains.")

                        let! exclusivePresent = present exclusiveEdge
                        Assert.That(exclusivePresent, Is.False, "Reclaim at depth four releases the exclusive manifest.")
                        let! sharedPresent = present sharedEdge
                        Assert.That(sharedPresent, Is.True, "The retained subtree's manifest keeps its holder.")

                        for directory in [ t; s; keptB; keptA; keptRoot ] do
                            let! record = HostedGrainProbes.readDirectoryVersionRecordAsync true state repositoryGuid directory.DirectoryVersionId
                            Assert.That(HostedGrainProbes.isCleared record, Is.False, $"Kept '{directory.RelativePath}' keeps its stored events.")

                        return ()
                    })

            for directory in [ doomedRoot; doomedA; doomedB; c; d ] do
                use! response = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync repositoryGuid directory.DirectoryVersionId
                do! MissingDirectoryVersionRecoveryHelpers.assertTypedMissing [| directory.DirectoryVersionId |] response

            for directory in [ keptRoot; keptA; keptB; s; t ] do
                use! response = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync repositoryGuid directory.DirectoryVersionId
                let! body = response.Content.ReadAsStringAsync()
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, $"Kept '{directory.RelativePath}' reads: {body}")

            let! exclusiveAfter = ManifestCounterFixtures.getCounterAsync state repositoryGuid exclusiveManifest.StoragePoolId exclusiveManifest.ManifestAddress

            let! sharedAfter = ManifestCounterFixtures.getCounterAsync state repositoryGuid sharedManifest.StoragePoolId sharedManifest.ManifestAddress
            Assert.That(exclusiveAfter.Count, Is.EqualTo 0L, "The exclusive manifest has no holder left.")
            Assert.That(sharedAfter.Count, Is.EqualTo sharedBefore.Count, "The shared manifest keeps its holder count.")

            do!
                waitForManifestBytesThroughRetries
                    repositoryId
                    sharedManifest.Size
                    "The reading falls by the exclusive manifest's bytes and keeps the shared one."

            let receipt =
                $"Grace.Server.Tests progress: #1401 receipt deep branch reclaim: depths 0-4 cleared, shared subtree retained, d redelivered safely; "
                + $"counts exclusive {exclusiveBefore.Count}->{exclusiveAfter.Count}, shared {sharedBefore.Count}->{sharedAfter.Count}; "
                + $"bytes {exclusiveManifest.Size + sharedManifest.Size}->{sharedManifest.Size}"

            TestContext.Progress.WriteLine receipt
            TestContext.Progress.Flush()
            Console.Error.WriteLine receipt
            Console.Error.Flush()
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

            /// Saves one file, then waits for the save's background accounting to add it to its counter, so the
            /// meter's own deadline below starts once the counter holds the change. Returns how long the accounting took.
            let saveAndAccount (directoryName: string) (fileVersion: FileVersion) (manifest: FileManifest) =
                task {
                    let! directory = saveManifestFile state repositoryId mainBranch directoryName fileVersion manifest false
                    let timer = Diagnostics.Stopwatch.StartNew()

                    // The relationship is written after the counter applied the add.
                    do!
                        AspireTestHost.waitForExactRelationshipWithinAsync
                            state
                            ExpiredReferenceReclaimHelpers.accountingDeadline
                            (ExactRelationship.DirectoryVersionManifest
                                {
                                    RepositoryId = Guid.Parse repositoryId
                                    StoragePoolId = manifest.StoragePoolId
                                    ManifestAddress = manifest.ManifestAddress
                                    DirectoryVersionId = directory.DirectoryVersionId
                                })

                    return timer.Elapsed
                }

            /// Waits for the reading to show `expected`, returning how long the meter took.
            let counted (expected: int64) (message: string) =
                task {
                    let timer = Diagnostics.Stopwatch.StartNew()
                    do! waitForManifestBytesThroughRetries repositoryId expected message
                    return timer.Elapsed
                }

            // The first save creates the meter's document, so the second save's apply replaces it.
            let! firstManifest, firstFile = createManifestFileStartingWith repositoryId 21uy
            let! firstAccounted = saveAndAccount "first" firstFile firstManifest
            let! firstCounted = counted firstManifest.Size "The first save is counted once."
            do! waitForCounterReleased firstManifest

            // The second save's change is applied by a write that replaces the meter's document.
            let! secondManifest, secondFile = createManifestFileStartingWith repositoryId 22uy
            Assert.That(secondManifest.ManifestAddress, Is.Not.EqualTo firstManifest.ManifestAddress)
            let! secondAccounted = saveAndAccount "second" secondFile secondManifest
            let expected = firstManifest.Size + secondManifest.Size
            let! secondCounted = counted expected "Both saves are counted once."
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

            let receipt =
                $"Grace.Server.Tests progress: #1181 receipt lost storage acknowledgement: "
                + $"first save accounted in {firstAccounted.TotalSeconds:n1}s, counted {firstCounted.TotalSeconds:n1}s later; "
                + $"second save accounted in {secondAccounted.TotalSeconds:n1}s, counted {secondCounted.TotalSeconds:n1}s later; "
                + $"bytes {settled}, fault fired {fired.Length}"

            TestContext.Progress.WriteLine receipt
            TestContext.Progress.Flush()
            Console.Error.WriteLine receipt
            Console.Error.Flush()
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
    [<Test; NonParallelizable>]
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
                        let! record = HostedGrainProbes.readDirectoryVersionRecordAsync true state repositoryGuid directory.DirectoryVersionId

                        Assert.That(
                            HostedGrainProbes.isCleared record,
                            Is.EqualTo expectedCleared,
                            $"'{directory.RelativePath}' ({directory.DirectoryVersionId}) stored record: {record}."
                        )
                }

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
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

                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild saveRoot shared))
                                repositoryGuid
                                shared.DirectoryVersionId
                                false
                                "The shared child is scheduled for reclaim and retained because the Checkpoint still reaches it."

                        do!
                            assertPresence [ saveRootToSaveOnly, false, "Reclaiming the Save's root removes its edge to the directory only it reached."
                                             saveRootToShared, false, "Reclaiming the Save's root removes its edge to the shared directory."
                                             checkpointRootToShared, true, "The retained Checkpoint still reaches the shared directory."
                                             saveEdge, false, "Reclaim releases the manifest only the expired Save held."
                                             sharedEdge, true, "The shared manifest keeps its holder."
                                             checkpointEdge, true, "The Checkpoint's own manifest is untouched by the Save's expiry." ]

                        do!
                            assertRecords [ shared, false
                                            checkpointRoot, false
                                            checkpointOnly, false ]

                        return ()
                    })

            do!
                waitForManifestBytesThroughRetries
                    repositoryId
                    (sharedManifest.Size + checkpointManifest.Size)
                    "The reading falls by the bytes only the expired Save held, and keeps what it shares with the Checkpoint."

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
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

    /// #1401: a recursive read caches each DirectoryVersion's recursive list as `{DirectoryVersionId}.msgpack` in the
    /// repository container and schedules a `DeleteCachedState` reminder `DirectoryVersionCacheDays` out. When the Save
    /// that reached the tree expires first and reclaim clears both DirectoryVersions, each reminder still deletes its own
    /// cache blob.
    ///
    /// Real: the Save, the recursive read through `/directory/getDirectoryVersionsRecursive`, the cache writes and the
    /// reminders that read scheduled, the Save's expiry and the reclaims it hands off, each delivered through its
    /// Reminder grain, and the blobs read from the hosted object storage. Simulated: elapsed time. Each reminder is
    /// delivered before it is due, as the other reclaim cases here do.
    [<Test; NonParallelizable>]
    member _.``a recursive directory cache is deleted by its scheduled reminder after reclaim clears its DirectoryVersion``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "recursive-cache"
            let repositoryGuid = Guid.Parse repositoryId
            let! repository = ExpiredReferenceReclaimHelpers.getRepositoryAsync repositoryGuid
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let branch = branches |> Seq.head

            let enable = Parameters.Branch.EnableFeatureParameters()
            enable.OwnerId <- ownerId
            enable.OrganizationId <- organizationId
            enable.RepositoryId <- repositoryId
            enable.BranchId <- string branch.BranchId
            enable.Enabled <- true
            enable.CorrelationId <- generateCorrelationId ()
            use! enableResponse = Client.PostAsync("/branch/enableSave", createJsonContent enable)
            let! enableBody = enableResponse.Content.ReadAsStringAsync()
            Assert.That(enableResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, enableBody)

            let! _, file = createManifestFileStartingWith repositoryId 41uy
            let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "cached") file
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child ]
            let cachedNoEarlierThan = getCurrentInstant ()
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let saveReferenceId = Guid.NewGuid()
            let save = Parameters.Branch.CreateReferenceParameters()
            save.OwnerId <- ownerId
            save.OrganizationId <- organizationId
            save.RepositoryId <- repositoryId
            save.BranchId <- string branch.BranchId
            save.ReferenceId <- saveReferenceId
            save.DirectoryVersionId <- root.DirectoryVersionId
            save.Sha256Hash <- root.Sha256Hash
            save.Blake3Hash <- root.Blake3Hash
            save.Message <- "#1401 recursive cache cleanup"
            save.CorrelationId <- generateCorrelationId ()
            let savedNoEarlierThan = getCurrentInstant ()
            use! saveResponse = Client.PostAsync("/branch/save", createJsonContent save)
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, saveBody)

            let rootToChild: ParentChildRelationship =
                { RepositoryId = repositoryGuid; ParentDirectoryVersionId = root.DirectoryVersionId; ChildDirectoryVersionId = child.DirectoryVersionId }

            // Reclaim reads these edges, so the Save's accounting must have written them before its expiry is delivered.
            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = saveReferenceId })

            do! AspireTestHost.waitForExactRelationshipAsync state (ExactRelationship.ParentChild rootToChild)

            do!
                ExpiredReferenceReclaimHelpers.requireStoredAsync
                    state
                    repositoryGuid
                    [
                        root.DirectoryVersionId
                        child.DirectoryVersionId
                    ]

            // The ordinary recursive read writes both caches and schedules their cleanup, unless a read during the save
            // already did.
            use! readResponse = DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync Client repositoryId root.DirectoryVersionId
            let! readBody = readResponse.Content.ReadAsStringAsync()
            Assert.That(readResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, readBody)

            let! container = AspireTestHost.getAzureStorageContainerClientAsync state repositoryId

            let cacheExistsAsync (directory: Grace.Types.Common.DirectoryVersion) =
                task {
                    let! exists =
                        container
                            .GetBlobClient($"{directory.DirectoryVersionId}.msgpack")
                            .ExistsAsync()

                    return exists.Value
                }

            for directory in [ root; child ] do
                let! exists = cacheExistsAsync directory
                Assert.That(exists, Is.True, $"The recursive read cached '{directory.RelativePath}' ({directory.DirectoryVersionId}).")

            let listCacheRemindersAsync () =
                task {
                    let parameters = Parameters.Reminder.ListRemindersParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.ActorName <- Grace.Actors.Constants.ActorName.DirectoryVersion
                    parameters.ReminderType <- getDiscriminatedUnionCaseName ReminderTypes.DeleteCachedState
                    parameters.MaxCount <- 100
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/reminder/list", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)

                    return
                        (deserialize<GraceReturnValue<ReminderDto array>> body)
                            .ReturnValue
                }

            let remindersFor (reminders: ReminderDto array) (directory: Grace.Types.Common.DirectoryVersion) =
                reminders
                |> Array.filter (fun reminder -> reminder.ActorId.Contains($"{directory.DirectoryVersionId:N}", StringComparison.OrdinalIgnoreCase))

            // The reminder list is a query, so it may trail the grain write the read made.
            let listDeadline =
                DateTime.UtcNow
                + ExpiredReferenceReclaimHelpers.accountingDeadline

            let! firstList = listCacheRemindersAsync ()
            let mutable listed = firstList

            while ((remindersFor listed root).Length = 0
                   || (remindersFor listed child).Length = 0)
                  && DateTime.UtcNow < listDeadline do
                do! Task.Delay 250
                let! next = listCacheRemindersAsync ()
                listed <- next

            let cacheDays = Duration.FromDays(float repository.DirectoryVersionCacheDays)

            let scheduled =
                [ root; child ]
                |> List.collect (fun directory ->
                    let reminders = remindersFor listed directory
                    Assert.That(reminders, Is.Not.Empty, $"The read scheduled a cache cleanup for '{directory.RelativePath}'.")

                    reminders
                    |> Array.map (fun reminder ->
                        Assert.That(reminder.RepositoryId, Is.EqualTo repositoryGuid)

                        Assert.That(
                            reminder.ReminderTime
                            >= cachedNoEarlierThan
                                .Plus(cacheDays)
                                .Minus(Duration.FromSeconds 5.0),
                            Is.True,
                            $"The cleanup is due {repository.DirectoryVersionCacheDays} days after the cache was written: {reminder.ReminderTime}."
                        )

                        match reminder.State with
                        | ReminderState.DirectoryVersionDeleteCachedState _ -> ()
                        | other -> Assert.Fail $"The cache cleanup reminder holds {other}."

                        directory, reminder)
                    |> List.ofArray)

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
                    task {
                        do!
                            ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                client
                                repositoryGuid
                                saveReferenceId
                                root.DirectoryVersionId
                                "Save"
                                repository.SaveDays
                                savedNoEarlierThan

                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid saveReferenceId root.DirectoryVersionId)
                                repositoryGuid
                                root.DirectoryVersionId
                                true
                                "The expired Save's hand-off clears its root."

                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                (Grace.Actors.DirectoryVersion.childReclaimReminderId rootToChild)
                                repositoryGuid
                                child.DirectoryVersionId
                                true
                                "The child only the expired Save reached is cleared."

                        for directory, reminder in scheduled do
                            let deadline = DateTime.UtcNow + TimeSpan.FromMinutes 2.0

                            match! ExpiredReferenceReclaimHelpers.deliverOnceAsync deadline client reminder with
                            | Ok (), None -> ()
                            | Ok (), Some _ -> Assert.Fail $"The cache cleanup for '{directory.RelativePath}' answered Ok, and its reminder is still stored."
                            | Error error, _ -> Assert.Fail $"The cache cleanup for '{directory.RelativePath}' answered {error.Error}."

                        for directory in [ root; child ] do
                            let! exists = cacheExistsAsync directory

                            Assert.That(
                                exists,
                                Is.False,
                                $"The cleanup deleted the cache of cleared '{directory.RelativePath}' ({directory.DirectoryVersionId})."
                            )

                        return ()
                    })
        }

    /// #1401: a Checkpoint's background accounting reads it live, and is held at its root-edge write while it and a
    /// Save of the same root are physically deleted. The held write then lands for a Reference that is gone. Each
    /// ordering ends with nothing counted for the deleted References: the late edge is removed and the root's reclaim is
    /// requested again under its usual id. When the Save is still live it keeps the tree, its bytes, and its edge. In
    /// `request-during-reclaim` the request lands after the Checkpoint's reclaim answered and before its delivery
    /// deletes it, and must survive that delete.
    ///
    /// Real: the Save and Checkpoint creates, their expiries and the reclaims they hand off, delivered through the Reminder
    /// grains, every edge read and write against the emulator's Cosmos container, and the production accounting
    /// function. Forced: the Checkpoint's root edge is removed first to restore the state before its first accounting
    /// write, the accounting is held around that write, and its Reference reads go through `/branch/getReference`.
    [<NonParallelizable>]
    [<TestCase("write-then-reclaim")>]
    [<TestCase("reclaim-then-write")>]
    [<TestCase("save-still-holds-the-root")>]
    [<TestCase("request-during-reclaim")>]
    member _.``a root edge written after its Reference is deleted is removed and the root reclaimed``(ordering: string) =
        task {
            let saveStaysLive = (ordering = "save-still-holds-the-root")
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "late-root"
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

            let! manifest, file = createManifestFileStartingWith repositoryId 41uy
            let leaf = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "late-root") file
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ leaf ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ leaf; root ]

            let createReference (route: string) =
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
                    parameters.Message <- "#1401 late root accounting"
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                    return referenceId
                }

            let saveCreatedNoEarlierThan = getCurrentInstant ()
            let! saveReferenceId = createReference "/branch/save"
            let checkpointCreatedNoEarlierThan = getCurrentInstant ()
            let! checkpointReferenceId = createReference "/branch/checkpoint"

            let referenceRoot referenceId =
                ExactRelationship.ReferenceRoot { RepositoryId = repositoryGuid; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = referenceId }

            let rootToLeaf: ParentChildRelationship =
                { RepositoryId = repositoryGuid; ParentDirectoryVersionId = root.DirectoryVersionId; ChildDirectoryVersionId = leaf.DirectoryVersionId }

            let saveRootEdge = referenceRoot saveReferenceId
            let checkpointRootEdge = referenceRoot checkpointReferenceId

            let manifestEdge =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = leaf.DirectoryVersionId
                    }

            for relationship in
                [
                    saveRootEdge
                    checkpointRootEdge
                    ExactRelationship.ParentChild rootToLeaf
                    manifestEdge
                ] do
                do! AspireTestHost.waitForExactRelationshipAsync state relationship

            do!
                ExpiredReferenceReclaimHelpers.requireStoredAsync
                    state
                    repositoryGuid
                    [
                        root.DirectoryVersionId
                        leaf.DirectoryVersionId
                    ]

            do! waitForManifestBytesThroughRetries repositoryId manifest.Size "Both References reach one manifest, counted once."

            let getReference (referenceId: ReferenceId) =
                task {
                    let parameters = Parameters.Branch.GetReferenceParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.BranchId <- string branch.BranchId
                    parameters.ReferenceId <- string referenceId
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/branch/getReference", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()

                    if response.StatusCode <> HttpStatusCode.OK then
                        invalidOp $"/branch/getReference answered {response.StatusCode}: {body}"

                    return
                        (deserialize<GraceReturnValue<Grace.Types.Reference.ReferenceDto>> body)
                            .ReturnValue
                }

            let getDirectoryVersion (directoryVersionId: DirectoryVersionId) =
                task {
                    use! response =
                        Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId directoryVersionId))

                    let! body = response.Content.ReadAsStringAsync()

                    if response.StatusCode = HttpStatusCode.OK then
                        return
                            (deserialize<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto>> body)
                                .ReturnValue
                    else
                        return Grace.Types.DirectoryVersion.DirectoryVersionDto.Default
                }

            let! checkpoint = getReference checkpointReferenceId
            Assert.That(checkpoint.ReferenceId, Is.EqualTo checkpointReferenceId, "The Checkpoint is readable before the scenario.")

            let checkpointCreated: Grace.Types.Reference.ReferenceEvent =
                {
                    Event =
                        Grace.Types.Reference.ReferenceEventType.Created(
                            checkpoint.ReferenceId,
                            checkpoint.OwnerId,
                            checkpoint.OrganizationId,
                            checkpoint.RepositoryId,
                            checkpoint.BranchId,
                            checkpoint.DirectoryId,
                            checkpoint.Sha256Hash,
                            checkpoint.Blake3Hash,
                            checkpoint.ReferenceType,
                            checkpoint.ReferenceText,
                            checkpoint.Links,
                            System.Text.Json.Serialization.Skippable.Skip
                        )
                    Metadata = EventMetadata.New (generateCorrelationId ()) "late-root-accounting"
                }

            use cosmos = AspireTestHost.createCosmosClient state

            let store =
                Grace.Server.ManifestContributionAccounting.CosmosExactRelationshipStore(
                    cosmos.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
                )
                :> IExactRelationshipStore

            // Restore the state before the Checkpoint's first accounting write: its root edge is not yet recorded.
            let! _ = store.EnsureAbsentAsync(checkpointRootEdge, CancellationToken.None)
            do! Task.Delay(TimeSpan.FromSeconds 3.0)
            let! stillAbsent = HostedGrainProbes.relationshipPresentAsync state checkpointRootEdge
            Assert.That(stillAbsent, Is.False, "Nothing rewrites the Checkpoint's root edge once its accounting has finished.")

            let reachedBeforeWrite = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let releaseBeforeWrite = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let reachedAfterWrite = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let releaseAfterWrite = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            let held = ref true
            let io = Dictionary<string, int>()

            let count name =
                lock io (fun () ->
                    match io.TryGetValue name with
                    | true, value -> io[name] <- value + 1
                    | _ -> io[name] <- 1)

            let measuredStore =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(relationship, cancellationToken) =
                        task {
                            count "edge-write"

                            if held.Value && relationship = checkpointRootEdge then
                                held.Value <- false
                                reachedBeforeWrite.SetResult()
                                do! releaseBeforeWrite.Task
                                let! outcome = store.EnsurePresentAsync(relationship, cancellationToken)
                                reachedAfterWrite.SetResult()
                                do! releaseAfterWrite.Task
                                return outcome
                            else
                                return! store.EnsurePresentAsync(relationship, cancellationToken)
                        }

                    member _.EnsureAbsentAsync(relationship, cancellationToken) =
                        count "edge-delete"
                        store.EnsureAbsentAsync(relationship, cancellationToken)

                    member _.EnumerateAsync(partition, bound, continuationToken, cancellationToken) =
                        count "edge-enumerate"
                        store.EnumerateAsync(partition, bound, continuationToken, cancellationToken)

                    member _.VerifyAsync(relationship, cancellationToken) =
                        count "edge-read"
                        store.VerifyAsync(relationship, cancellationToken)
                }

            let dependencies (client: IClusterClient) : Grace.Server.ManifestContributionAccounting.ManifestContributionAccountingDependencies =
                {
                    GetReference =
                        fun _ referenceId _ ->
                            count "reference-read"
                            getReference referenceId
                    GetDirectoryVersion =
                        fun _ directoryVersionId _ ->
                            count "directory-read"
                            getDirectoryVersion directoryVersionId
                    AcceptsOutgoingEdges =
                        fun repositoryId directoryVersionId _ ->
                            task {
                                count "directory-deletion-check"
                                let! current = getDirectoryVersion directoryVersionId

                                return
                                    current.DirectoryVersion.DirectoryVersionId = directoryVersionId
                                    && current.DirectoryVersion.RepositoryId = repositoryId
                                    && current.DeletedAt.IsNone
                            }
                    ExactRelationships = measuredStore
                    EnsureAutomaticPhysicalDeletionReminder =
                        fun _ _ _ _ ->
                            count "expiry-reminder"
                            Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun _ _ _ _ ->
                            count "manifest-ensure"
                            Task.CompletedTask
                    // Production's request, `DirectoryVersion.replaceReclaimWithAsync`, through this test's client.
                    ScheduleRootReclaim =
                        fun repositoryId referenceId rootDirectoryVersionId reminderOwnerId reminderOrganizationId correlationId ->
                            task {
                                count "reclaim-request"
                                let reminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootDirectoryVersionId

                                let grainId =
                                    client
                                        .GetGrain<IDirectoryVersionActor>(rootDirectoryVersionId)
                                        .GetGrainId()

                                do!
                                    HostedGrainProbes.boundedAction (
                                        Grace.Actors.DirectoryVersion.replaceReclaimWithAsync
                                            (client.GetGrain<IReminderActor>(reminderId))
                                            $"{grainId}"
                                            reminderId
                                            reminderOwnerId
                                            reminderOrganizationId
                                            repositoryId
                                            "late root accounting"
                                            correlationId
                                    )
                            }
                            :> Task
                }

            let checkpointReclaim = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid checkpointReferenceId root.DirectoryVersionId

            let saveReclaim = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid saveReferenceId root.DirectoryVersionId
            let leafReclaim = Grace.Actors.DirectoryVersion.childReclaimReminderId rootToLeaf

            let report stage =
                task {
                    let! edge = HostedGrainProbes.relationshipPresentAsync state checkpointRootEdge
                    let! rootRecord = HostedGrainProbes.readDirectoryVersionRecordAsync true state repositoryGuid root.DirectoryVersionId
                    let! bytes = tryReadManifestBytes repositoryId

                    let ioText =
                        lock io (fun () ->
                            io
                            |> Seq.sortBy (fun pair -> pair.Key)
                            |> Seq.map (fun pair -> $"{pair.Key}={pair.Value}")
                            |> String.concat " ")

                    TestContext.Out.WriteLine(
                        $"#1401 {ordering} {stage}: checkpoint-root-edge={edge}; root-cleared={HostedGrainProbes.isCleared rootRecord}; usage=%A{bytes}; io: {ioText}"
                    )

                    lock io (fun () -> io.Clear())
                }

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
                    task {
                        let accounting =
                            Task.Run<unit> (fun () ->
                                task {
                                    do!
                                        Grace.Server.ManifestContributionAccounting.handleReferenceCreatedWith
                                            (dependencies client)
                                            CancellationToken.None
                                            checkpointCreated
                                })

                        do! reachedBeforeWrite.Task.WaitAsync(TimeSpan.FromSeconds 60.0)

                        if not saveStaysLive then
                            do!
                                ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                    client
                                    repositoryGuid
                                    saveReferenceId
                                    root.DirectoryVersionId
                                    "Save"
                                    repository.SaveDays
                                    saveCreatedNoEarlierThan

                        do!
                            ExpiredReferenceReclaimHelpers.expireReferenceAsync
                                client
                                repositoryGuid
                                checkpointReferenceId
                                root.DirectoryVersionId
                                "Checkpoint"
                                repository.CheckpointDays
                                checkpointCreatedNoEarlierThan

                        match ordering with
                        | "reclaim-then-write" ->
                            // Nothing reaches the root any more, so its reclaim clears the tree before the held write lands.
                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    saveReclaim
                                    repositoryGuid
                                    root.DirectoryVersionId
                                    true
                                    "The Save's hand-off reclaims the root nothing reaches."

                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    checkpointReclaim
                                    repositoryGuid
                                    root.DirectoryVersionId
                                    true
                                    "The Checkpoint's hand-off finds the root already reclaimed."

                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    leafReclaim
                                    repositoryGuid
                                    leaf.DirectoryVersionId
                                    true
                                    "The leaf is reclaimed with its parent."

                            releaseBeforeWrite.SetResult()
                            releaseAfterWrite.SetResult()
                        | _ ->
                            // The held write lands, then each hand-off's reclaim finds the late edge and keeps the root.
                            releaseBeforeWrite.SetResult()
                            do! reachedAfterWrite.Task.WaitAsync(TimeSpan.FromSeconds 60.0)

                            if not saveStaysLive then
                                do!
                                    ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                        state
                                        client
                                        saveReclaim
                                        repositoryGuid
                                        root.DirectoryVersionId
                                        false
                                        "The Save's hand-off keeps the root the late edge reaches."

                            if ordering = "request-during-reclaim" then
                                // The service's own order: read, Remind, then the delete. Accounting finishes between them.
                                let! delivered = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client checkpointReclaim

                                match delivered with
                                | None -> Assert.Fail "The Checkpoint's hand-off stored no reclaim reminder."
                                | Some delivered ->
                                    let deadline = DateTime.UtcNow + TimeSpan.FromMinutes 2.0

                                    let! answer =
                                        HostedGrainProbes.bounded (
                                            client
                                                .GetGrain<IReminderActor>(checkpointReclaim)
                                                .Remind delivered.CorrelationId
                                        )

                                    Assert.That(
                                        sprintf "%A" answer,
                                        Is.EqualTo(sprintf "%A" (Ok(): Result<unit, GraceError>)),
                                        "The Checkpoint's reclaim keeps the root the late edge reaches and answers Ok."
                                    )

                                    let! rootRecord = HostedGrainProbes.readDirectoryVersionRecordAsync true state repositoryGuid root.DirectoryVersionId
                                    Assert.That(HostedGrainProbes.isCleared rootRecord, Is.False, "The reclaim kept the root.")
                                    releaseAfterWrite.SetResult()
                                    do! accounting.WaitAsync(TimeSpan.FromSeconds 60.0)
                                    do! ExpiredReferenceReclaimHelpers.deleteDeliveredAsync deadline client delivered
                                    let! requested = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client checkpointReclaim

                                    Assert.That(
                                        requested.IsSome,
                                        Is.True,
                                        "The reclaim accounting requested again outlives the delete of the delivery it overlapped."
                                    )
                            else
                                do!
                                    ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                        state
                                        client
                                        checkpointReclaim
                                        repositoryGuid
                                        root.DirectoryVersionId
                                        false
                                        "The Checkpoint's hand-off keeps the root the late edge reaches."

                            releaseAfterWrite.TrySetResult() |> ignore

                        do! accounting.WaitAsync(TimeSpan.FromSeconds 60.0)
                        do! report "after the late write"

                        let! lateEdge = HostedGrainProbes.relationshipPresentAsync state checkpointRootEdge
                        Assert.That(lateEdge, Is.False, "Accounting removes the root edge it wrote for a Reference that is gone.")

                        // The reclaim requested again under the Checkpoint's root reclaim id.
                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                checkpointReclaim
                                repositoryGuid
                                root.DirectoryVersionId
                                (not saveStaysLive)
                                "Accounting asks again for the gone Checkpoint's root reclaim."

                        if ordering = "write-then-reclaim"
                           || ordering = "request-during-reclaim" then
                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                    state
                                    client
                                    leafReclaim
                                    repositoryGuid
                                    leaf.DirectoryVersionId
                                    true
                                    "The leaf is reclaimed once the root's edge to it is gone."

                        // A redelivery of the same Created event finds the Checkpoint gone and repeats only the request.
                        do!
                            Grace.Server.ManifestContributionAccounting.handleReferenceCreatedWith
                                (dependencies client)
                                CancellationToken.None
                                checkpointCreated

                        do! report "after a replay"
                        let! replayedEdge = HostedGrainProbes.relationshipPresentAsync state checkpointRootEdge
                        Assert.That(replayedEdge, Is.False, "A replay writes no root edge for a gone Reference.")

                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimAsync
                                state
                                client
                                checkpointReclaim
                                repositoryGuid
                                root.DirectoryVersionId
                                (not saveStaysLive)
                                "A replay's repeated reclaim request changes nothing."
                    })

            if saveStaysLive then
                let! saveEdge = HostedGrainProbes.relationshipPresentAsync state saveRootEdge
                Assert.That(saveEdge, Is.True, "The live Save keeps its root edge.")
                let! save = getReference saveReferenceId
                Assert.That(save.ReferenceId, Is.EqualTo saveReferenceId, "The Save is still live.")
                let! rootDto = getDirectoryVersion root.DirectoryVersionId
                Assert.That(rootDto.DirectoryVersion.Directories, Does.Contain leaf.DirectoryVersionId, "The Save can still read its root.")
                let! leafDto = getDirectoryVersion leaf.DirectoryVersionId
                Assert.That(leafDto.DirectoryVersion.DirectoryVersionId, Is.EqualTo leaf.DirectoryVersionId, "The Save can still read its leaf.")
                let! manifestPresent = HostedGrainProbes.relationshipPresentAsync state manifestEdge
                Assert.That(manifestPresent, Is.True, "The live Save's manifest stays counted.")
                do! waitForManifestBytesThroughRetries repositoryId manifest.Size "The live Save's bytes stay counted once."
            else
                do! waitForManifestBytesThroughRetries repositoryId 0L "Nothing stays counted once both References are gone."
        }

    /// #1401 7A and 15A on the Aspire host, at the default limit of 100 files and child links per reclaim delivery. A
    /// Save's tree has a `wide` directory holding one file and 100 child links, one more than a delivery may handle. One
    /// child, `shared`, is also reached by a live Checkpoint. After the Save expires, the first delivery of `wide`'s
    /// reclaim reminder releases its file and unlinks 99 children, then answers retryable, and the reminder stays stored,
    /// deferred, holding position 100 for its next delivery. The same reminder's later deliveries unlink the last child,
    /// verify all 101 edges are gone, and clear `wide`: three deliveries in all. Every child is handed its reclaim;
    /// `shared` is kept, with its edge, its bytes, and the Checkpoint's read of it.
    ///
    /// The test holds the reminder service's lock and delivers each saved deferral itself once it has checked it, so it
    /// doesn't wait out the two one-minute delays. The shared restart scenarios keep the due times real.
    ///
    /// The continuation needs nothing held in memory: the position is stored in the reminder, so a later delivery is the
    /// same as a delivery to a fresh activation after a restart; the shared restart scenarios restart the Server between
    /// them. The unit tests force interrupted deliveries.
    [<Test; NonParallelizable>]
    member _.``a directory with more files and child links than one reclaim pass is reclaimed over several deliveries``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "wide-reclaim"
            let repositoryGuid = Guid.Parse repositoryId

            // This test makes hundreds of reads, so they share one client.
            use cosmos = AspireTestHost.createCosmosClient state
            let container = cosmos.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            let relationshipPresentAsync = ExpiredReferenceReclaimHelpers.relationshipPresentInAsync container
            let readRecordAsync = ExpiredReferenceReclaimHelpers.readDirectoryVersionRecordInAsync container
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

            let! wideManifest, wideFile = createManifestFileStartingWith repositoryId 51uy
            let! sharedManifest, sharedFile = createManifestFileStartingWith repositoryId 52uy

            /// A directory holding `files` and `children`, hashed the way the server checks it.
            let directoryWith (relativePath: RelativePath) (files: FileVersion list) (children: Grace.Types.Common.DirectoryVersion list) =
                let entries =
                    Seq.append
                        (children
                         |> Seq.map (fun child ->
                             Services.DirectoryVersionPreimageEntry.Directory
                                 child.RelativePath
                                 (if child.Size = Constants.InitialDirectorySize then 0L else child.Size)
                                 child.Blake3Hash
                                 child.Sha256Hash))
                        (files
                         |> Seq.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash))
                    |> Seq.toArray

                Grace.Types.Common.DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    repositoryGuid
                    relativePath
                    (Services.computeSha256ForDirectoryEntries relativePath entries)
                    (Services.computeBlake3ForDirectory relativePath entries)
                    (List<DirectoryVersionId>(
                        children
                        |> Seq.map (fun child -> child.DirectoryVersionId)
                    ))
                    (List<FileVersion>(files))
                    (if files.IsEmpty then
                         Constants.InitialDirectorySize
                     else
                         files |> List.sumBy (fun file -> file.Size))

            let shared = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "wide/shared") sharedFile

            let emptyChildren =
                [
                    for index in 1..99 -> directoryWith (RelativePath $"wide/empty-{index:D3}") [] []
                ]

            let wideChildren = emptyChildren @ [ shared ]
            let wide = directoryWith (RelativePath "wide") [ wideFile ] wideChildren
            let saveRoot = directoryWith (RelativePath Constants.RootDirectoryPath) [] [ wide ]
            let checkpointWide = directoryWith (RelativePath "wide") [] [ shared ]
            let checkpointRoot = directoryWith (RelativePath Constants.RootDirectoryPath) [] [ checkpointWide ]

            do!
                BranchServerTestHelpers.saveDirectoryVersionsAsync
                    repositoryId
                    (wideChildren
                     @ [
                         wide
                         saveRoot
                         checkpointWide
                         checkpointRoot
                     ])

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
                    parameters.Message <- "#1401 wide reclaim"
                    parameters.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                    return referenceId
                }

            let saveCreatedNoEarlierThan = getCurrentInstant ()
            let! saveReferenceId = createReference "/branch/save" saveRoot
            let! checkpointReferenceId = createReference "/branch/checkpoint" checkpointRoot

            let parentChild (parent: Grace.Types.Common.DirectoryVersion) (child: Grace.Types.Common.DirectoryVersion) : ParentChildRelationship =
                { RepositoryId = repositoryGuid; ParentDirectoryVersionId = parent.DirectoryVersionId; ChildDirectoryVersionId = child.DirectoryVersionId }

            let manifestEdge (directory: Grace.Types.Common.DirectoryVersion) (manifest: FileManifest) =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = directory.DirectoryVersionId
                    }

            let wideManifestEdge = manifestEdge wide wideManifest
            let sharedManifestEdge = manifestEdge shared sharedManifest

            let wideChildEdges =
                wideChildren
                |> List.map (fun child -> ExactRelationship.ParentChild(parentChild wide child))

            let checkpointToShared = ExactRelationship.ParentChild(parentChild checkpointWide shared)

            let checkpointRootEdge =
                ExactRelationship.ReferenceRoot
                    { RepositoryId = repositoryGuid; RootDirectoryVersionId = checkpointRoot.DirectoryVersionId; ReferenceId = checkpointReferenceId }

            for relationship in
                [
                    wideManifestEdge
                    sharedManifestEdge
                    checkpointToShared
                    checkpointRootEdge
                    ExactRelationship.ParentChild(parentChild saveRoot wide)
                ]
                @ wideChildEdges do
                do! ExpiredReferenceReclaimHelpers.waitForRelationshipInAsync container relationship

            do!
                ExpiredReferenceReclaimHelpers.requireStoredReadingAsync
                    readRecordAsync
                    repositoryGuid
                    (wide :: saveRoot :: wideChildren
                     |> List.map (fun directory -> directory.DirectoryVersionId))

            do! waitForManifestBytesThroughRetries repositoryId (wideManifest.Size + sharedManifest.Size) "Both files are counted once."

            let presentCount (relationships: ExactRelationship list) =
                task {
                    let mutable count = 0

                    for relationship in relationships do
                        let! present = relationshipPresentAsync relationship
                        if present then count <- count + 1

                    return count
                }

            do!
                ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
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
                            ExpiredReferenceReclaimHelpers.deliverReclaimReadingAsync
                                readRecordAsync
                                client
                                (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid saveReferenceId saveRoot.DirectoryVersionId)
                                repositoryGuid
                                saveRoot.DirectoryVersionId
                                true
                                "The expired Save's root is reclaimed and hands `wide` its reclaim."

                        let wideReclaim = Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild saveRoot wide)
                        let! stored = ExpiredReferenceReclaimHelpers.tryGetReminderAsync client wideReclaim
                        Assert.That(stored.IsSome, Is.True, "The root's reclaim handed `wide` its reclaim reminder.")

                        // First pass: one file and 99 child links, the limit, then a retryable answer.
                        let! answer, after = ExpiredReferenceReclaimHelpers.deliverOnceAsync (DateTime.UtcNow.AddMinutes 2.0) client stored.Value

                        let! wideManifestPresent = relationshipPresentAsync wideManifestEdge
                        let! childLinksLeft = presentCount wideChildEdges
                        let! wideRecord = readRecordAsync repositoryGuid wide.DirectoryVersionId

                        let answerText =
                            match answer with
                            | Ok () -> "Ok"
                            | Error error -> $"Error ({error.Error})"

                        let savedPositionOf (saved: ReminderDto option) =
                            match saved with
                            | Some reminder ->
                                match reminder.State with
                                | ReminderState.DirectoryVersionPhysicalDeletion deletion -> deletion.ReclaimPosition
                                | _ -> -1
                            | None -> -1

                        let savedPosition = savedPositionOf after

                        TestContext.Out.WriteLine(
                            $"#1401 15A first delivery: answer={answerText}; reminder-stored={after.IsSome}; saved-position={savedPosition}; wide-file-edge={wideManifestPresent}; child-links-left={childLinksLeft}/100; wide-cleared={HostedGrainProbes.isCleared wideRecord}"
                        )

                        match answer with
                        | Error error ->
                            Assert.That(string error.Properties["IsRetryable"], Is.EqualTo("true").IgnoreCase, error.Error)
                            Assert.That(error.Error, Does.Contain "limit of files and child links")
                        | Ok () -> Assert.Fail "A pass over 101 files and child links answered Ok; it may handle 100."

                        Assert.That(after.IsSome, Is.True, "The reclaim reminder stays stored to continue.")
                        Assert.That(savedPosition, Is.EqualTo 100, "It saves the position its next delivery continues from.")

                        Assert.That(
                            after.Value.ReminderTime,
                            Is.GreaterThan stored.Value.ReminderTime,
                            "The reminder is deferred, not left at the head of the queue."
                        )

                        Assert.That(wideManifestPresent, Is.False, "The first pass releases the file.")
                        Assert.That(childLinksLeft, Is.EqualTo 1, "The first pass unlinks 99 children and stops at the limit.")
                        Assert.That(HostedGrainProbes.isCleared wideRecord, Is.False, "`wide` is kept until its last link is gone.")

                        // Second pass: it continues from the saved 100, unlinks the last child, and verifies 99 edges.
                        // Starting over would save 100 again.
                        let! secondAnswer, afterSecond =
                            ExpiredReferenceReclaimHelpers.deliverDeferredReclaimAsync client wide.DirectoryVersionId "`wide`'s second delivery." after.Value

                        match secondAnswer with
                        | Error error ->
                            Assert.That(string error.Properties["IsRetryable"], Is.EqualTo("true").IgnoreCase, error.Error)
                            Assert.That(error.Error, Does.Contain "limit of files and child links")
                        | Ok () -> Assert.Fail "The second pass answered Ok with two edges still to verify."

                        Assert.That(afterSecond.IsSome, Is.True, "The reclaim reminder stays stored to finish verifying.")
                        Assert.That(savedPositionOf afterSecond, Is.EqualTo 200, "The second pass continued from 100 and saves 200.")

                        Assert.That(
                            afterSecond.Value.ReminderTime,
                            Is.GreaterThan after.Value.ReminderTime,
                            "The second deferral moves the reminder's due time forward again."
                        )

                        let! childLinksAfterSecond = presentCount wideChildEdges
                        let! wideRecordAfterSecond = readRecordAsync repositoryGuid wide.DirectoryVersionId
                        Assert.That(childLinksAfterSecond, Is.Zero, "The second pass unlinks the last child.")
                        Assert.That(HostedGrainProbes.isCleared wideRecordAfterSecond, Is.False, "`wide` is kept until every edge is verified gone.")

                        // Third pass: it continues from the saved 200, verifies the last two edges, and clears `wide`.
                        let! thirdAnswer, afterThird =
                            ExpiredReferenceReclaimHelpers.deliverDeferredReclaimAsync
                                client
                                wide.DirectoryVersionId
                                "`wide`'s third delivery."
                                afterSecond.Value

                        match thirdAnswer with
                        | Ok () -> ()
                        | Error error -> Assert.Fail $"The third pass has two edges left to verify and answered: {error.Error}"

                        Assert.That(afterThird.IsNone, Is.True, "The finished reclaim's reminder is deleted.")
                        let! wideRecordAfterThird = readRecordAsync repositoryGuid wide.DirectoryVersionId
                        Assert.That(HostedGrainProbes.isCleared wideRecordAfterThird, Is.True, $"`wide` is cleared. Stored record: {wideRecordAfterThird}.")

                        let! childLinksAfter = presentCount wideChildEdges
                        Assert.That(childLinksAfter, Is.Zero)

                        for child in emptyChildren do
                            do!
                                ExpiredReferenceReclaimHelpers.deliverReclaimReadingAsync
                                    readRecordAsync
                                    client
                                    (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild wide child))
                                    repositoryGuid
                                    child.DirectoryVersionId
                                    true
                                    $"'{child.RelativePath}' is reclaimed."

                        do!
                            ExpiredReferenceReclaimHelpers.deliverReclaimReadingAsync
                                readRecordAsync
                                client
                                (Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild wide shared))
                                repositoryGuid
                                shared.DirectoryVersionId
                                false
                                "`shared` is kept: the live Checkpoint still reaches it."
                    })

            let! sharedEdgePresent = relationshipPresentAsync sharedManifestEdge
            let! checkpointEdgePresent = relationshipPresentAsync checkpointToShared
            Assert.That(sharedEdgePresent, Is.True, "The shared file stays counted.")
            Assert.That(checkpointEdgePresent, Is.True, "The Checkpoint still reaches `shared`.")

            use! sharedResponse =
                Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId shared.DirectoryVersionId))

            let! sharedBody = sharedResponse.Content.ReadAsStringAsync()
            Assert.That(sharedResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, $"The Checkpoint's `shared` directory is still readable: {sharedBody}")

            do! waitForManifestBytesThroughRetries repositoryId sharedManifest.Size "Only the shared file stays counted."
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
                    ExpiredReferenceReclaimHelpers.withPausedReminderServiceAsync state (fun client ->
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
