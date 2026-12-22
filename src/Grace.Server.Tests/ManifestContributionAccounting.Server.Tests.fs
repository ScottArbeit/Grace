namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.Events
open Grace.Types.ManifestContributionAccounting
open Grace.Types.Reference
open Grace.Types.RepositoryContentCounter
open Grace.Types.Validation
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Provides typed access to raw actor persistence for the focused Aspire tracer.
module private ManifestContributionAccountingAspireTestHelpers =
    /// Reads persisted actor event streams of one grain type from the shared Aspire Cosmos container.
    let readActorEventStreamsAsync<'T> (state: TestHostState) (grainType: string) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(QueryDefinition("SELECT * FROM c"))
            let actorEventStreams = ResizeArray<List<'T>>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    let tryGetJsonElement name =
                        match document.TryGetValue name with
                        | true, (:? JsonElement as value) -> Some value
                        | _ -> None

                    let documentGrainType =
                        tryGetJsonElement "GrainType"
                        |> Option.bind (fun value -> if value.ValueKind = JsonValueKind.String then Some(value.GetString()) else None)
                        |> Option.defaultValue String.Empty

                    if documentGrainType.Equals(grainType, StringComparison.Ordinal) then
                        match tryGetJsonElement "State" with
                        | Some stateValue ->
                            let events = JsonSerializer.Deserialize<List<'T>>(stateValue.GetRawText(), Constants.JsonSerializerOptions)

                            if not (isNull events) then actorEventStreams.Add(events)
                        | None -> ()

            return actorEventStreams
        }

    /// Reads bounded actor snapshots of one grain type from the shared Aspire Cosmos container.
    let readActorSnapshotsAsync<'T> (state: TestHostState) (grainType: string) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(QueryDefinition("SELECT * FROM c"))
            let actorSnapshots = ResizeArray<'T>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    let tryGetJsonElement name =
                        match document.TryGetValue name with
                        | true, (:? JsonElement as value) -> Some value
                        | _ -> None

                    let documentGrainType =
                        tryGetJsonElement "GrainType"
                        |> Option.bind (fun value -> if value.ValueKind = JsonValueKind.String then Some(value.GetString()) else None)
                        |> Option.defaultValue String.Empty

                    if documentGrainType.Equals(grainType, StringComparison.Ordinal) then
                        match tryGetJsonElement "State" with
                        | Some stateValue -> actorSnapshots.Add(JsonSerializer.Deserialize<'T>(stateValue.GetRawText(), Constants.JsonSerializerOptions))
                        | None -> ()

            return actorSnapshots
        }

/// Proves the internal bounded repair route against one shared Aspire host.
[<NonParallelizable>]
type ManifestContributionRepairAspireTests() =

    /// Verifies the internal repair route rejects a wrong digest and preserves an incomplete empty plan as retain-safe.
    [<Test>]
    member _.``manifest contribution repair validates hash and retains an incomplete empty bounded plan``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = repositoryIds[2]
            let storagePoolId = $"repair-witness-{Guid.NewGuid():N}"
            let manifestAddress = ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"repair-witness-{Guid.NewGuid():N}")

            let diagnosisRequest =
                {|
                    ReferenceId = String.Empty
                    DirectoryVersionId = String.Empty
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    RepositoryContentCounterOperationId = String.Empty
                    MaxRelationships = 100
                |}

            let! diagnosisResponse = state.Client.PostAsync("/admin/manifest-contribution/diagnose", createJsonContent diagnosisRequest)

            let! diagnosisJson = diagnosisResponse.Content.ReadAsStringAsync()
            Assert.That(diagnosisResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), diagnosisJson)
            use diagnosisDocument = JsonDocument.Parse diagnosisJson

            let diagnosisSha =
                diagnosisDocument
                    .RootElement
                    .GetProperty("ReportSha256")
                    .GetString()

            Assert.That(
                diagnosisDocument
                    .RootElement
                    .GetProperty("Outcome")
                    .GetString(),
                Is.EqualTo("incompleteRetain")
            )

            let wrongHashRequest = {| ReportJson = diagnosisJson; ExpectedReportSha256 = String.replicate 64 "0"; Execute = false |}

            let! wrongHashResponse = state.Client.PostAsync("/admin/manifest-contribution/repair", createJsonContent wrongHashRequest)

            Assert.That(wrongHashResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let repair execute =
                task {
                    let request = {| ReportJson = diagnosisJson; ExpectedReportSha256 = diagnosisSha; Execute = execute |}

                    let! response = state.Client.PostAsync("/admin/manifest-contribution/repair", createJsonContent request)

                    let! json = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), json)
                    return JsonDocument.Parse json
                }

            use! dryRun = repair false
            use! execute = repair true

            let dryRoot = dryRun.RootElement
            let executeRoot = execute.RootElement
            Assert.That(dryRoot.GetProperty("Execute").GetBoolean(), Is.False)
            Assert.That(executeRoot.GetProperty("Execute").GetBoolean(), Is.True)

            Assert.That(
                dryRoot
                    .GetProperty("ProposedActions")
                    .GetArrayLength(),
                Is.Zero
            )

            Assert.That(
                executeRoot
                    .GetProperty("ProposedActions")
                    .GetArrayLength(),
                Is.Zero
            )

            Assert.That(
                dryRoot
                    .GetProperty("AppliedActions")
                    .GetArrayLength(),
                Is.Zero
            )

            Assert.That(
                executeRoot
                    .GetProperty("AppliedActions")
                    .GetArrayLength(),
                Is.Zero
            )

            Assert.That(dryRoot.GetProperty("Outcome").GetString(), Is.EqualTo("incompleteRetain"))
            Assert.That(executeRoot.GetProperty("Outcome").GetString(), Is.EqualTo("incompleteRetain"))
        }

/// Proves the public Commit tracer across the real Aspire Service Bus and Cosmos resources.
[<NonParallelizable>]
type ManifestContributionAccountingAspireTests() =

    /// Verifies Commit returns after durable save plus broker acceptance while the existing subscriber converges retained content.
    [<Test>]
    member _.``public Commit publishes deterministic envelope and converges exact manifest relationships``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = repositoryIds[2]
            let branchId = repositoryDefaultBranchIds[2]
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId

            let enableCommit = Parameters.Branch.EnableFeatureParameters()
            enableCommit.OwnerId <- ownerId
            enableCommit.OrganizationId <- organizationId
            enableCommit.RepositoryId <- repositoryId
            enableCommit.BranchId <- branchId
            enableCommit.Enabled <- true
            enableCommit.CorrelationId <- generateCorrelationId ()
            let! enableResponse = state.Client.PostAsync("/branch/enableCommit", createJsonContent enableCommit)
            let! enableBody = enableResponse.Content.ReadAsStringAsync()
            Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), enableBody)

            let! uploadCorrelationId, uploadSessionId, block, manifest = RestartDurabilityHelpers.createConfirmedUploadSessionAsync repositoryId

            let! finalizedSession = RestartDurabilityHelpers.finalizeManifestUploadAsync repositoryId uploadCorrelationId uploadSessionId manifest

            Assert.That(finalizedSession.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))

            let payload = RestartDurabilityHelpers.pseudoRandomBytes 220000
            payload[0] <- 11uy

            let sha256 =
                System.Security.Cryptography.SHA256.HashData(payload)
                |> Convert.ToHexStringLower

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath(RestartDurabilityHelpers.exactUploadScope uploadSessionId))
                    (Sha256Hash sha256)
                    (Blake3Hash manifest.FileContentHash)
                    String.Empty
                    true
                    manifest.Size

            fileVersion.ContentReference <- FileContentReference.FileManifest manifest

            let shared = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "shared") fileVersion
            let left = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath "left") [ shared ]
            let right = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath "right") [ shared ]

            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ left; right ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ shared; left; right; root ]

            let! _ = AspireTestHost.drainServiceBusAsync state
            let referenceId = Guid.NewGuid()
            let parameters = Parameters.Branch.CommitReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- string branch.BranchId
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- root.DirectoryVersionId
            parameters.Sha256Hash <- root.Sha256Hash
            parameters.Blake3Hash <- root.Blake3Hash
            parameters.Message <- "MCA-01 public Commit tracer"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = state.Client.PostAsync("/branch/commit", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let! graceEvent, envelope =
                AspireTestHost.waitForGraceEventMessageAsync state (TimeSpan.FromSeconds(30.0)) "MCA-01 Reference Created event" (fun graceEvent ->
                    match graceEvent with
                    | GraceEvent.ReferenceEvent referenceEvent ->
                        match referenceEvent.Event with
                        | ReferenceEventType.Created (createdReferenceId, _, _, _, _, _, _, _, _, _, _, _) -> createdReferenceId = referenceId
                        | _ -> false
                    | _ -> false)

            Assert.That(envelope.MessageId, Is.EqualTo($"Reference/{referenceId}/Created"))
            Assert.That(envelope.Subject, Is.EqualTo("GraceEvent"))

            let persistedCreatedAt =
                match graceEvent with
                | GraceEvent.ReferenceEvent referenceEvent ->
                    Assert.That(envelope.CorrelationId, Is.EqualTo(referenceEvent.Metadata.CorrelationId))

                    match referenceEvent.Event with
                    | ReferenceEventType.Created (_, _, _, _, _, _, _, _, referenceType, _, _, _) ->
                        Assert.That(referenceType, Is.EqualTo(ReferenceType.Commit))
                        referenceEvent.Metadata.Timestamp
                    | _ ->
                        Assert.Fail("Expected Reference Created.")
                        Constants.DefaultTimestamp
                | _ ->
                    Assert.Fail("Expected Reference event.")
                    Constants.DefaultTimestamp

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.ReferenceRoot
                        { RepositoryId = Guid.Parse repositoryId; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = referenceId })

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = Guid.Parse repositoryId
                            StoragePoolId = manifest.StoragePoolId
                            ManifestAddress = manifest.ManifestAddress
                            DirectoryVersionId = shared.DirectoryVersionId
                        })

            let expectedEdges =
                [|
                    root.DirectoryVersionId, left.DirectoryVersionId
                    root.DirectoryVersionId, right.DirectoryVersionId
                    left.DirectoryVersionId, shared.DirectoryVersionId
                    right.DirectoryVersionId, shared.DirectoryVersionId
                |]

            let mutable edgeIndex = 0

            while edgeIndex < expectedEdges.Length do
                let parentDirectoryVersionId, childDirectoryVersionId = expectedEdges[edgeIndex]

                do!
                    AspireTestHost.waitForExactRelationshipAsync
                        state
                        (ExactRelationship.ParentChild
                            {
                                RepositoryId = Guid.Parse repositoryId
                                ParentDirectoryVersionId = parentDirectoryVersionId
                                ChildDirectoryVersionId = childDirectoryVersionId
                            })

                edgeIndex <- edgeIndex + 1

            parameters.CorrelationId <- generateCorrelationId ()
            let! retryResponse = state.Client.PostAsync("/branch/commit", createJsonContent parameters)
            let! retryBody = retryResponse.Content.ReadAsStringAsync()
            Assert.That(retryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), retryBody)

            do! Task.Delay(TimeSpan.FromMilliseconds(500.0))

            let! recoveredBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            Assert.That(recoveredBranch.LatestCommit.ReferenceId, Is.EqualTo(referenceId))
            Assert.That(recoveredBranch.LatestReference.ReferenceId, Is.EqualTo(referenceId))

            let! validationResultEventStreams =
                ManifestContributionAccountingAspireTestHelpers.readActorEventStreamsAsync<ValidationResultEvent> state "ValidationResult"

            let expectedValidationResultId = Grace.Server.DerivedComputation.buildQuickScanValidationResultId (Guid.Parse repositoryId) referenceId

            let matchingValidationResultEvents =
                validationResultEventStreams
                |> Seq.collect id
                |> Seq.filter (fun validationResultEvent ->
                    match validationResultEvent.Event with
                    | ValidationResultEventType.Recorded validationResult -> validationResult.ValidationResultId = expectedValidationResultId)
                |> Seq.toArray

            Assert.That(
                matchingValidationResultEvents.Length,
                Is.EqualTo(1),
                "Duplicate Reference delivery through the Commit witness must retain one durable quick-scan result."
            )

            let validationResult =
                matchingValidationResultEvents
                |> Seq.fold (fun current validationResultEvent -> ValidationResultDto.UpdateDto validationResultEvent current) ValidationResultDto.Default

            Assert.That(validationResult.CreatedAt, Is.EqualTo(persistedCreatedAt))
            Assert.That(validationResult.ValidationName, Is.EqualTo("quick-scan"))
            Assert.That(validationResult.ValidationVersion, Is.EqualTo("1.0"))

            let! counterSnapshots =
                ManifestContributionAccountingAspireTestHelpers.readActorSnapshotsAsync<RepositoryContentCounterDto> state "RepoContentCounter"

            let counter =
                counterSnapshots
                |> Seq.tryFind (fun candidate ->
                    candidate.RepositoryId = Guid.Parse(repositoryId)
                    && candidate.StoragePoolId = manifest.StoragePoolId
                    && candidate.ManifestAddress = manifest.ManifestAddress)
                |> Option.defaultWith (fun () -> failwith "The tracer RepositoryContentCounter state was not found.")

            Assert.That(counter.ReferenceCount, Is.EqualTo(1L), "The first exact manifest relationship must contribute exactly once.")

            let! metadataEvents =
                ManifestContributionAccountingAspireTestHelpers.readActorEventStreamsAsync<ContentBlockMetadataEvent> state "ContentBlockMetadata"

            let metadataDto =
                metadataEvents
                |> Seq.map (fun events ->
                    events
                    |> Seq.fold (fun current metadataEvent -> ContentBlockMetadataDto.UpdateDto metadataEvent current) ContentBlockMetadataDto.Empty)
                |> Seq.tryFind (fun candidate ->
                    candidate.Metadata
                    |> Option.exists (fun metadata ->
                        metadata.StoragePoolId = manifest.StoragePoolId
                        && metadata.ContentBlockAddress = block.Address))
                |> Option.defaultWith (fun () -> failwith "The tracer ContentBlockMetadata state was not found.")

            let retainedMetadata =
                metadataDto.Metadata
                |> Option.defaultWith (fun () -> failwith "ContentBlock metadata was not retained.")

            Assert.That(retainedMetadata.ContentBlockAddress, Is.EqualTo(block.Address))
            Assert.That(retainedMetadata.Ranges, Is.Not.Empty, "The retained ContentBlock must contain authoritative physical ranges.")

            Assert.That(
                retainedMetadata.Ranges
                |> Array.forall (fun range -> range.ActiveManifestCount = 1),
                Is.True,
                "Every retained ContentBlock physical range must be active exactly once for the first repository manifest contribution."
            )

            let! subscription = AspireTestHost.describeGraceServerSubscriptionAsync state
            let pending = subscription.Contains($"Reference/{referenceId}/Created delivery=", StringComparison.Ordinal)
            Assert.That(pending, Is.False, "Reference Created delivery remains in the active or dead-letter subscription peek.")
        }

/// #1157 hosted checks of one manifest counter whose pending-removal list is full. The fixtures hold confirmations back
/// on purpose through the counter's own grain operations (see `ManifestCounterFixtures`). No route sends a
/// DirectoryVersion its logical delete, and `/reminder/create` cannot schedule a physical deletion, so the
/// DirectoryVersion reminder's own deferral is not driven here; the in-process child-grain tests cover it.
[<Parallelizable(ParallelScope.Self)>]
type ManifestCounterCapacityAspireTests() =

    /// Waits up to one minute for the counter to satisfy `isReady`, and returns the last state read.
    let waitForCounterAsync state (saturation: ManifestCounterFixtures.Saturation) (isReady: RepositoryContentCounterDto -> bool) description =
        task {
            let deadline = DateTime.UtcNow.AddMinutes(1.0)
            let! first = ManifestCounterFixtures.getCounterAsync state saturation.RepositoryId saturation.StoragePoolId saturation.ManifestAddress
            let mutable current = first

            while not (isReady current)
                  && DateTime.UtcNow < deadline do
                do! Task.Delay(TimeSpan.FromMilliseconds(500.0))
                let! next = ManifestCounterFixtures.getCounterAsync state saturation.RepositoryId saturation.StoragePoolId saturation.ManifestAddress
                current <- next

            Assert.That(isReady current, Is.True, $"{description} Last counter state: {serialize current}")
            return current
        }

    /// Adds one Library at a fresh path through the catalog routes and returns its path.
    let addLibraryAsync repositoryId =
        task {
            let libraryPath = $"HotManifest{Guid.NewGuid():N}"
            let getCatalog = Parameters.Library.GetLibraryCatalogParameters()
            LibraryHttp.scope repositoryId getCatalog
            getCatalog.CorrelationId <- generateCorrelationId ()
            let! catalog, _ = LibraryHttp.post<Grace.Types.Library.LibraryCatalogDto> "/libraries/catalog/get" getCatalog

            let addLibrary = Parameters.Library.AddLibraryParameters()
            LibraryHttp.scope repositoryId addLibrary
            addLibrary.ExpectedVersion <- catalog.Version
            addLibrary.LibraryPath <- libraryPath
            addLibrary.OperationId <- Guid.NewGuid()
            addLibrary.CorrelationId <- generateCorrelationId ()
            let! _, _ = LibraryHttp.post<Grace.Types.Library.LibraryCatalogChangeResultDto> "/libraries/add" addLibrary
            return libraryPath
        }

    /// Starts a Library bootstrap. A client syncs from its boundary: the server-issued cursor of the last change committed
    /// when the baseline was built.
    let startBootstrapAsync repositoryId =
        task {
            let startBootstrap = Parameters.Library.StartLibraryBootstrapParameters()
            LibraryHttp.scope repositoryId startBootstrap
            startBootstrap.CorrelationId <- generateCorrelationId ()
            let! baseline, _ = LibraryHttp.post<Grace.Types.Library.LibraryBootstrapPageDto> "/libraries/bootstrap/start" startBootstrap
            return baseline
        }

    /// Builds the submit that creates one file from a prepared upload at the root of a Library.
    let createFileSubmit repositoryId libraryPath operationId uploadSessionId (name: string) =
        let submit = Parameters.Library.SubmitLibraryChangeParameters()
        LibraryHttp.scope repositoryId submit
        submit.OperationId <- operationId
        submit.ChangeKind <- Grace.Types.Library.ChangeKind.CreateFile
        submit.ItemKind <- Grace.Types.Library.ItemKind.File
        submit.UploadSessionId <- Nullable uploadSessionId
        submit.DestinationParent <- Some({ Kind = "root"; LibraryPath = Some libraryPath; ItemId = None }: Grace.Types.Library.LibraryParentDto)
        submit.DestinationName <- name
        submit.CorrelationId <- generateCorrelationId ()
        submit

    /// Builds a change-feed read after one server-issued cursor.
    let changesAfter repositoryId cursor =
        let getChanges = Parameters.Library.GetLibraryChangesParameters()
        LibraryHttp.scope repositoryId getChanges
        getChanges.AfterCursor <- cursor
        getChanges.CorrelationId <- generateCorrelationId ()
        getChanges

    /// Builds a content read of one accepted content version.
    let contentRead repositoryId itemId contentVersionId contentRevision =
        let readContent = Parameters.Library.PrepareLibraryContentReadParameters()
        LibraryHttp.scope repositoryId readContent
        readContent.ItemId <- itemId
        readContent.ContentVersionId <- contentVersionId
        readContent.ContentRevision <- contentRevision
        readContent.CorrelationId <- generateCorrelationId ()
        readContent

    /// Reports one emulator sample through the fixture receipt log. Samples are reported, never asserted.
    let reportSample (sample: string) (value: string) (measures: string) =
        ManifestCounterFixtures.writeReceipt $"emulator sample (reported, not a bound) [{sample}] {value}. Measures: {measures}"

    /// Formats an elapsed time for a sample.
    let milliseconds (elapsed: TimeSpan) = $"{elapsed.TotalMilliseconds:F1} ms"

    /// Runs one sample's probe, which returns what later samples need plus the reported value and what it measures. A
    /// failure is reported as an unavailable sample and never raised, and later samples that need its result are skipped.
    let trySampleAsync (sample: string) (probe: unit -> Task<'T * string * string>) =
        task {
            try
                let! result, value, measures = probe ()
                reportSample sample value measures
                return Some result
            with
            | ex ->
                reportSample sample $"sample unavailable: {ex.GetType().Name}: {ex.Message}" "nothing; the probe failed"
                return None
        }

    /// Posts one Library request for a sample without asserting: a non-success status raises an ordinary exception that
    /// names it, so the sample reports itself unavailable instead of failing a test.
    let postForSampleAsync (path: string) (parameters: obj) : Task<'T> =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()

            if not response.IsSuccessStatusCode then
                invalidOp $"{path} answered {int response.StatusCode} {response.StatusCode}"

            return
                (deserialize<GraceReturnValue<'T>> body)
                    .ReturnValue
        }

    /// Reads one manifest counter's stored item from its own partition (the repository, keyed `{repositoryId:N}`) and
    /// returns the UTF-8 byte counts of the item's JSON as the emulator returned it and of its `State` field alone.
    let counterDocumentBytesAsync (state: TestHostState) (repositoryId: RepositoryId) (manifestAddress: ManifestAddress) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @scope AND c.PartitionKey2 = @grainType AND c.State.ManifestAddress = @manifestAddress")
                    .WithParameter("@scope", $"{repositoryId:N}")
                    .WithParameter("@grainType", "RepoContentCounter")
                    .WithParameter("@manifestAddress", manifestAddress)

            use iterator = container.GetItemQueryStreamIterator(query)
            let sizes = ResizeArray<int * int>()

            while iterator.HasMoreResults do
                use! response =
                    iterator
                        .ReadNextAsync()
                        .WaitAsync(TimeSpan.FromSeconds(30.0))

                response.EnsureSuccessStatusCode() |> ignore
                use page = JsonDocument.Parse(response.Content)

                page
                    .RootElement
                    .GetProperty("Documents")
                    .EnumerateArray()
                |> Seq.map (fun item -> Encoding.UTF8.GetByteCount(item.GetRawText()), Encoding.UTF8.GetByteCount(item.GetProperty("State").GetRawText()))
                |> sizes.AddRange

            if sizes.Count <> 1 then
                invalidOp $"Expected one stored counter item, found {sizes.Count}."

            return sizes[0]
        }

    /// A saved manifest's counter refuses the next release once 128 removals wait for confirmation: the refusal uses the
    /// exact operation id a DirectoryVersion's physical deletion sends, changes nothing, and keeps the saved edge. Adds,
    /// replays and confirmations still work at the cap, and one confirmation admits one new removal without evicting any.
    [<Test>]
    member _.``a full pending-removal list refuses a saved manifest's next release before any change and admits one after a confirmation``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "counter-capacity"
            let repositoryGuid = Guid.Parse repositoryId
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let mainBranch = branches |> Seq.head

            let! uploadCorrelationId, uploadSessionId, _, manifest = RestartDurabilityHelpers.createConfirmedUploadSessionWithFirstByteAsync repositoryId 157uy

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

            let enableSave = Parameters.Branch.EnableFeatureParameters()
            enableSave.OwnerId <- ownerId
            enableSave.OrganizationId <- organizationId
            enableSave.RepositoryId <- repositoryId
            enableSave.BranchId <- string mainBranch.BranchId
            enableSave.Enabled <- true
            enableSave.CorrelationId <- generateCorrelationId ()
            use! enableResponse = Client.PostAsync("/branch/enableSave", createJsonContent enableSave)
            let! enableBody = enableResponse.Content.ReadAsStringAsync()
            Assert.That(enableResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, enableBody)

            let directory = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "held") fileVersion
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ directory ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ directory; root ]
            use! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId mainBranch root.DirectoryVersionId root.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, saveBody)

            let relationship: DirectoryVersionManifestRelationship =
                {
                    RepositoryId = repositoryGuid
                    StoragePoolId = manifest.StoragePoolId
                    ManifestAddress = manifest.ManifestAddress
                    DirectoryVersionId = directory.DirectoryVersionId
                }

            // The edge is written after the counter applied the save's add, so its presence means the count moved.
            do! AspireTestHost.waitForExactRelationshipAsync state (ExactRelationship.DirectoryVersionManifest relationship)

            let! held = ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress

            Assert.That(held.Count, Is.EqualTo 1L, "The saved DirectoryVersion is the manifest's only holder.")
            Assert.That(held.PendingRemovals, Is.Empty, "Nothing waits for confirmation before the fixture runs.")

            let! saturation = ManifestCounterFixtures.saturateAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress manifest.Size

            Assert.That(saturation.Before.Count, Is.EqualTo held.Count)
            Assert.That(saturation.Saturated.Count, Is.EqualTo 2L, "The saved holder and one synthetic holder stay counted.")

            do!
                ManifestCounterFixtures.withCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress (fun counter ->
                    task {
                        let releaseOperationId = Grace.Actors.DirectoryVersion.manifestReleaseOperationId relationship

                        let! refused =
                            counter.RemoveTrackedReference
                                releaseOperationId
                                repositoryGuid
                                manifest.StoragePoolId
                                manifest.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        match ManifestCounterFixtures.expectOk "The saved DirectoryVersion's release at capacity" refused with
                        | RepositoryContentCounterRemoval.AtCapacity pendingRemovalCount -> Assert.That(pendingRemovalCount, Is.EqualTo 128)
                        | RepositoryContentCounterRemoval.Removed decision ->
                            Assert.Fail($"A release against a full pending list was applied: {decision.OperationId}.")

                        let! afterRefusal = counter.Get(generateCorrelationId ())
                        ManifestCounterFixtures.assertSameAccounting "After the refused release" saturation.Saturated afterRefusal

                        // Adds never wait on the pending list.
                        let lateHolder = Guid.NewGuid()

                        let! added =
                            counter.Handle
                                (RepositoryContentCounterCommand.AddReference(
                                    ManifestCounterFixtures.holderOperationId lateHolder manifest.StoragePoolId manifest.ManifestAddress "add",
                                    repositoryGuid,
                                    manifest.StoragePoolId,
                                    manifest.ManifestAddress,
                                    manifest.Size
                                ))
                                (ManifestCounterFixtures.metadata ())

                        let addition = ManifestCounterFixtures.expectOk "An add at capacity" added
                        Assert.That(addition.WasIdempotentReplay, Is.False)
                        let! afterAdd = counter.Get(generateCorrelationId ())
                        Assert.That(afterAdd.Count, Is.EqualTo(saturation.Saturated.Count + 1L), "An add at capacity is applied.")
                        Assert.That(afterAdd.Revision, Is.EqualTo(saturation.Saturated.Revision + 1L))

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds afterAdd,
                            Is.EqualTo saturation.WithheldRemovals,
                            "An add leaves the pending list alone."
                        )

                        let lastWithheld = List.last saturation.WithheldRemovals

                        let! replayed =
                            counter.RemoveTrackedReference
                                lastWithheld
                                repositoryGuid
                                manifest.StoragePoolId
                                manifest.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        let replay = ManifestCounterFixtures.expectRemoved "Replay at capacity" replayed
                        Assert.That(replay.WasIdempotentReplay, Is.True, "A withheld removal replays at capacity.")
                        let! afterReplay = counter.Get(generateCorrelationId ())
                        ManifestCounterFixtures.assertSameAccounting "After the replay at capacity" afterAdd afterReplay

                        let drained = saturation.WithheldRemovals.Head
                        let! confirmed = counter.CompleteRelationshipChange drained (ManifestCounterFixtures.metadata ())
                        let confirmation = ManifestCounterFixtures.expectOk "A confirmation at capacity" confirmed
                        Assert.That(confirmation.WasIdempotentReplay, Is.False, "The confirmation drains one slot.")
                        let! afterConfirm = counter.Get(generateCorrelationId ())
                        Assert.That(afterConfirm.Count, Is.EqualTo afterAdd.Count, "A confirmation never decrements.")
                        Assert.That(afterConfirm.Revision, Is.EqualTo afterAdd.Revision, "A confirmation never moves the revision.")

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds afterConfirm,
                            Is.EqualTo saturation.WithheldRemovals.Tail,
                            "A confirmation drops only its own entry."
                        )

                        Assert.That(afterConfirm.PendingRemovals, Has.Length.EqualTo 127, "One confirmation opens one slot below 128.")

                        let admittedOperationId = ManifestCounterFixtures.holderOperationId lateHolder manifest.StoragePoolId manifest.ManifestAddress "remove"

                        let! admitted =
                            counter.RemoveTrackedReference
                                admittedOperationId
                                repositoryGuid
                                manifest.StoragePoolId
                                manifest.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        let admission = ManifestCounterFixtures.expectRemoved "A removal after one slot drained" admitted
                        Assert.That(admission.WasIdempotentReplay, Is.False)
                        let! afterAdmission = counter.Get(generateCorrelationId ())

                        use _ = Assert.EnterMultipleScope()
                        Assert.That(afterAdmission.Count, Is.EqualTo saturation.Saturated.Count, "The admitted removal releases the late holder only.")
                        Assert.That(afterAdmission.Revision, Is.EqualTo(afterAdd.Revision + 1L))

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds afterAdmission,
                            Is.EqualTo(
                                saturation.WithheldRemovals.Tail
                                @ [ admittedOperationId ]
                            ),
                            "Admission appends one entry and evicts none."
                        )

                        Assert.That(afterAdmission.PendingRemovals, Has.Length.EqualTo 128, "The admitted removal fills the opened slot.")

                        Assert.That(
                            afterAdmission.PendingRemovals
                            |> List.exists (fun pending -> pending.OperationId = releaseOperationId),
                            Is.False,
                            "The refused release left no trace."
                        )
                    })

            // The refused release touched nothing outside the counter either: the saved edge is still there.
            do! AspireTestHost.waitForExactRelationshipAsync state (ExactRelationship.DirectoryVersionManifest relationship)
            ManifestCounterFixtures.writeReceipt "full pending-removal list refuses next release passed"
        }

    /// A Library add of content whose manifest counter already holds 128 unconfirmed removals is accepted and completes:
    /// the counter takes the add and clears its tracked add, evicts no pending removal, and the change feed and a read
    /// return the exact uploaded bytes. Repeating the submit replays the receipt and changes nothing.
    [<Test>]
    member _.``a Library add on a manifest with a full pending-removal list completes and syncs the exact bytes``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "library-hot-manifest"
            let repositoryGuid = Guid.Parse repositoryId
            let! libraryPath = addLibraryAsync repositoryId

            let payload = RestartDurabilityHelpers.pseudoRandomBytes 65536
            Guid.NewGuid().ToByteArray().CopyTo(payload, 0)
            let operationId = Guid.NewGuid()
            let! prepared = LibraryHttp.prepare repositoryId operationId payload

            // The same manifest `LibraryHttp.prepare` finalized: one encoded block in the prepared pool. The counter's
            // completed change below names the Library's own operation, which proves the address matched.
            let manifest = RestartDurabilityHelpers.manifestForStoragePool prepared.StoragePoolId payload (RestartDurabilityHelpers.encodeBlock payload)

            let! before = ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
            Assert.That(before.PendingTrackedAdd, Is.EqualTo None, "No Library add is in flight before the submit.")
            Assert.That(before.PendingRemovals, Is.Empty)

            let! saturation = ManifestCounterFixtures.saturateAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress manifest.Size

            // A client syncs from a baseline's boundary: the server-issued cursor of the last change committed when the
            // baseline was built. Taken before the submit, every change the submit commits comes after it.
            let! baseline = startBootstrapAsync repositoryId
            let submit = createFileSubmit repositoryId libraryPath operationId prepared.UploadSessionId "hot.bin"
            let! receipt, _ = LibraryHttp.post<Grace.Types.Library.LibraryOperationReceiptDto> "/libraries/changes/submit" submit
            Assert.That(receipt.Outcome, Is.EqualTo Grace.Types.Library.OutcomeKind.Accepted, $"Receipt: {serialize receipt}")

            let item = receipt.Change.Value.Item
            let content = item.Content.Value
            let libraryCounterOperationId = Grace.Actors.LibraryTransfer.counterOperationId operationId content.ContentVersionId

            let! completed =
                waitForCounterAsync
                    state
                    saturation
                    (fun counter ->
                        counter.PendingTrackedAdd.IsNone
                        && counter.LastCompletedChange
                           |> Option.exists (fun change -> change.OperationId = libraryCounterOperationId))
                    "The Library add completes on the full counter."

            // The multiple-assert scope closes, reporting any soft failure, before the receipt can be written.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()
                    Assert.That(completed.Count, Is.EqualTo(saturation.Saturated.Count + 1L), "The Library add is counted once.")
                    Assert.That(completed.Revision, Is.EqualTo(saturation.Saturated.Revision + 1L), "The Library add moves the revision once.")

                    Assert.That(
                        completed.LastCompletedChange,
                        Is.EqualTo(
                            Some
                                {
                                    OperationId = libraryCounterOperationId
                                    Operation = RepositoryContentCounterChangeOperation.Added
                                    PreviousCount = saturation.Saturated.Count
                                    CurrentCount = saturation.Saturated.Count + 1L
                                    Revision = saturation.Saturated.Revision + 1L
                                }
                        )
                    )

                    Assert.That(completed.PendingRemovals, Is.EqualTo saturation.Saturated.PendingRemovals, "The Library add evicts no pending removal.")

                    Assert.That(
                        ManifestCounterFixtures.pendingOperationIds completed,
                        Is.EqualTo saturation.WithheldRemovals,
                        "The pending list still holds exactly the withheld removals."
                    )

                    Assert.That(content.Blake3Hash, Is.EqualTo(ContentAddress.computeBlake3Hex payload))
                    Assert.That(content.Size, Is.EqualTo(int64 payload.Length))

                    let readContent = contentRead repositoryId item.ItemId content.ContentVersionId item.ContentRevision.Value
                    let! descriptor, _ = LibraryHttp.post<Grace.Types.Library.LibraryContentReadDto> "/libraries/content/read" readContent
                    use! download = Client.GetAsync(descriptor.DownloadPath)
                    let! downloaded = download.Content.ReadAsByteArrayAsync()
                    Assert.That(download.StatusCode, Is.EqualTo HttpStatusCode.OK)
                    Assert.That(Convert.ToHexString downloaded, Is.EqualTo(Convert.ToHexString payload), "The read returns the exact uploaded bytes.")

                    /// Reads the change feed from the pre-submit baseline boundary and requires the submitted operation and its item
                    /// exactly once, with the accepted content version.
                    let assertSyncedOnceAsync (description: string) =
                        task {
                            let! page, _ =
                                LibraryHttp.post<Grace.Types.Library.LibraryChangePageDto>
                                    "/libraries/changes/get"
                                    (changesAfter repositoryId baseline.BoundaryCursor)

                            Assert.That(page.HasMore, Is.False, $"{description}: one page holds every change after the baseline.")

                            let synced =
                                page.Changes
                                |> Array.filter (fun change ->
                                    change.OperationId = operationId
                                    || change.Item.ItemId = item.ItemId)

                            Assert.That(synced, Has.Length.EqualTo 1, $"{description}: a sync from the baseline sees the submitted change once.")
                            Assert.That(synced[0].OperationId, Is.EqualTo operationId, $"{description}: the change is the submitted operation.")
                            Assert.That(synced[0].Item.ItemId, Is.EqualTo item.ItemId, $"{description}: the change is the accepted item.")
                            Assert.That(synced[0].Item.Content, Is.EqualTo(Some content), $"{description}: the same content version, hash and size.")
                        }

                    do! assertSyncedOnceAsync "After the submit"

                    let! replayedReceipt, _ = LibraryHttp.post<Grace.Types.Library.LibraryOperationReceiptDto> "/libraries/changes/submit" submit
                    Assert.That(replayedReceipt, Is.EqualTo receipt, "Repeating the submit replays its receipt.")
                    do! assertSyncedOnceAsync "After the repeated submit"
                    let! afterReplay = ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
                    ManifestCounterFixtures.assertSameAccounting "After the repeated submit" completed afterReplay
                }

            ManifestCounterFixtures.writeReceipt "Library add on full pending-removal list passed"
        }

    /// #1157 emulator samples, reported and never asserted: one Library add on a manifest counter with no pending
    /// removal and one on a counter holding 128. Each timing is one round trip from the test process to the hosted
    /// Grace.Server or its silo, stored in the Aspire test host's Cosmos emulator. 0 against 128 is backlog occupancy, not
    /// concurrent contention; no sample is CLI Save, end-to-end Library sync, Save under contention, Azure RU, or
    /// production latency.
    [<Test; Explicit("Run only through the focused #1157 emulator sample selector.")>]
    member _.``emulator samples for a Library add at 0 and at 128 pending removals``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "library-emulator-samples"
            let repositoryGuid = Guid.Parse repositoryId
            let! libraryPath = addLibraryAsync repositoryId

            let documentMeasures =
                "UTF-8 bytes of the counter's stored Cosmos item as the emulator's query returned it (item: with Cosmos system properties; State: the counter snapshot alone); shows document growth, and only partly storage cost"

            /// Times one Library add of fresh bytes; `fill` first fills the manifest's pending-removal list to 128.
            let sampleAddAsync (label: string) (fill: bool) =
                task {
                    let payload = RestartDurabilityHelpers.pseudoRandomBytes 65536
                    Guid.NewGuid().ToByteArray().CopyTo(payload, 0)
                    let operationId = Guid.NewGuid()
                    let! prepared = LibraryHttp.prepare repositoryId operationId payload
                    let manifest = RestartDurabilityHelpers.manifestForStoragePool prepared.StoragePoolId payload (RestartDurabilityHelpers.encodeBlock payload)

                    let! saturation =
                        if fill then
                            task {
                                let! saturation =
                                    ManifestCounterFixtures.saturateAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress manifest.Size

                                return Some saturation
                            }
                        else
                            Task.FromResult None

                    let sinceSaturated = Diagnostics.Stopwatch.StartNew()
                    let! boundary = startBootstrapAsync repositoryId
                    let submit = createFileSubmit repositoryId libraryPath operationId prepared.UploadSessionId $"{label}.bin"

                    if fill then
                        reportSample
                            $"{label}: elapsed since the saturation helper completed"
                            (milliseconds sinceSaturated.Elapsed)
                            "test-clock time from the saturation helper's return (after it verified the full list and closed its Orleans client) to the submit, including one bootstrap request; not entry age or backlog age"

                    let clock = Diagnostics.Stopwatch.StartNew()

                    let! submitted =
                        trySampleAsync $"{label}: submit" (fun () ->
                            task {
                                let! (receipt: Grace.Types.Library.LibraryOperationReceiptDto) = postForSampleAsync "/libraries/changes/submit" submit
                                let elapsed = clock.Elapsed
                                let item = receipt.Change.Value.Item
                                return (item, item.Content.Value), milliseconds elapsed, "one POST /libraries/changes/submit round trip"
                            })

                    match submitted with
                    | None -> ()
                    | Some (item, content) ->
                        let counterOperationId = Grace.Actors.LibraryTransfer.counterOperationId operationId content.ContentVersionId

                        let isComplete (counter: RepositoryContentCounterDto) =
                            counter.PendingTrackedAdd.IsNone
                            && counter.LastCompletedChange
                               |> Option.exists (fun change -> change.OperationId = counterOperationId)

                        let! observed =
                            trySampleAsync $"{label}: counter add observed" (fun () ->
                                task {
                                    let deadline = DateTime.UtcNow.AddMinutes(1.0)
                                    let! first = ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
                                    let mutable counter = first

                                    while not (isComplete counter)
                                          && DateTime.UtcNow < deadline do
                                        do! Task.Delay(TimeSpan.FromMilliseconds(500.0))
                                        let! next = ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
                                        counter <- next

                                    if not (isComplete counter) then
                                        invalidOp "the add was not observed within one minute"

                                    return
                                        counter,
                                        $"{milliseconds clock.Elapsed}, {counter.PendingRemovals.Length} pending removals",
                                        "from the submit's start until a 500 ms poll of the counter grain saw this add completed and its tracked add cleared; each poll read opens and closes its own Orleans client connection, so the resolution is the poll interval plus one connection and one grain read"
                                })

                        let! _ =
                            trySampleAsync $"{label}: change-feed read" (fun () ->
                                task {
                                    let feedClock = Diagnostics.Stopwatch.StartNew()

                                    let! (page: Grace.Types.Library.LibraryChangePageDto) =
                                        postForSampleAsync "/libraries/changes/get" (changesAfter repositoryId boundary.BoundaryCursor)

                                    return
                                        (),
                                        $"{milliseconds feedClock.Elapsed}, {page.Changes.Length} changes",
                                        "one POST /libraries/changes/get round trip from the cursor issued before the submit"
                                })

                        let! _ =
                            trySampleAsync $"{label}: content read" (fun () ->
                                task {
                                    let readClock = Diagnostics.Stopwatch.StartNew()

                                    let! (descriptor: Grace.Types.Library.LibraryContentReadDto) =
                                        postForSampleAsync
                                            "/libraries/content/read"
                                            (contentRead repositoryId item.ItemId content.ContentVersionId item.ContentRevision.Value)

                                    use! download = Client.GetAsync(descriptor.DownloadPath)

                                    if not download.IsSuccessStatusCode then
                                        invalidOp $"the download answered {int download.StatusCode} {download.StatusCode}"

                                    let! downloaded = download.Content.ReadAsByteArrayAsync()

                                    return
                                        (),
                                        $"{milliseconds readClock.Elapsed}, {downloaded.Length} bytes",
                                        "POST /libraries/content/read, then a successful GET of its download path, read to the end"
                                })

                        let pendingText =
                            observed
                            |> Option.map (fun counter -> string counter.PendingRemovals.Length)
                            |> Option.defaultValue "unknown"

                        let! _ =
                            trySampleAsync $"{label}: counter document" (fun () ->
                                task {
                                    let! itemBytes, stateBytes = counterDocumentBytesAsync state repositoryGuid manifest.ManifestAddress
                                    return (), $"{itemBytes} item bytes, {stateBytes} State bytes, {pendingText} pending removals", documentMeasures
                                })

                        match saturation with
                        | None -> ()
                        | Some saturation ->
                            let! _ =
                                trySampleAsync $"{label}: one confirmation" (fun () ->
                                    task {
                                        let confirmClock = Diagnostics.Stopwatch.StartNew()

                                        let! confirmed =
                                            (ManifestCounterFixtures.withCounterAsync
                                                state
                                                repositoryGuid
                                                manifest.StoragePoolId
                                                manifest.ManifestAddress
                                                (fun counter ->
                                                    counter.CompleteRelationshipChange saturation.WithheldRemovals.Head (ManifestCounterFixtures.metadata ())))
                                                .WaitAsync(TimeSpan.FromSeconds(30.0))

                                        let elapsed = confirmClock.Elapsed
                                        let reply = if Result.isOk confirmed then "Ok" else "Error"

                                        let! after =
                                            ManifestCounterFixtures.getCounterAsync state repositoryGuid manifest.StoragePoolId manifest.ManifestAddress

                                        return
                                            (),
                                            $"{milliseconds elapsed}, {reply}, pending removals {pendingText} -> {after.PendingRemovals.Length}",
                                            "one CompleteRelationshipChange round trip from a test Orleans client to the counter grain, including the client's connection"
                                    })

                            ()
                }

            reportSample
                "context"
                "one local hosted run"
                "Library operations at 0 and at 128 pending entries through the Aspire test host's Cosmos emulator and Azurite, with no fake store in the path; not CLI Save, end-to-end Library sync, Save under concurrent contention, Azure RU, or production latency"

            do! sampleAddAsync "baseline (0 pending)" false
            do! sampleAddAsync "hot (128 pending)" true
        }
