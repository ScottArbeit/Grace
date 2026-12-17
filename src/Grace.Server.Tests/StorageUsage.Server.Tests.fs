namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.ManifestContributionAccounting
open Grace.Types.RepositoryContentCounter
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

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
