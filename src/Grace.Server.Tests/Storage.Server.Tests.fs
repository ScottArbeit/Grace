namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Azure.Data.Tables
open Grace.Server.Tests.Services
open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.ContentBlockMetadata
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Library
open Grace.Types.RepositoryContentCounter
open Grace.Types.UploadSession
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open NUnit.Framework
open Orleans
open Orleans.Clustering.AzureStorage
open Orleans.Configuration
open Orleans.Hosting
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Net.Http.Headers

/// Reads persisted actor snapshots needed by the Library restart scenario.
module internal LibraryActorSnapshots =
    /// Builds the exact one-, two-, or three-level provider partition key stored with a Library document.
    let private partitionKey (document: Dictionary<string, JsonElement>) =
        let builder = PartitionKeyBuilder()

        for name in
            [|
                "PartitionKey"
                "PartitionKey2"
                "PartitionKey3"
            |] do
            match document.TryGetValue name with
            | true, value when value.ValueKind = JsonValueKind.String -> builder.Add(value.GetString()) |> ignore
            | _ -> ()

        builder.Build()

    /// Copies only application fields so Cosmos system properties are never submitted on replacement or restoration.
    let private writableDocument (document: Dictionary<string, JsonElement>) =
        let writable = Dictionary<string, obj>()

        for KeyValue (name, value) in document do
            if not (name.StartsWith("_", StringComparison.Ordinal)) then
                writable[name] <- value

        writable

    /// Reads snapshots for one stored type from the selected Cosmos container.
    let readFrom<'T> (state: TestHostState) containerName grainType =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, containerName)
            use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(QueryDefinition("SELECT * FROM c"))
            let snapshots = ResizeArray<'T>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    let tryElement name =
                        match document.TryGetValue name with
                        | true, (:? JsonElement as value) -> Some value
                        | _ -> None

                    let storedType =
                        tryElement "GrainType"
                        |> Option.bind (fun value -> if value.ValueKind = JsonValueKind.String then Some(value.GetString()) else None)
                        |> Option.defaultValue String.Empty

                    if storedType.Equals(grainType, StringComparison.Ordinal) then
                        match tryElement "State" with
                        | Some value -> snapshots.Add(JsonSerializer.Deserialize<'T>(value.GetRawText(), Constants.JsonSerializerOptions))
                        | None -> ()

            return snapshots.ToArray()
        }

    /// Reads snapshots for one actor state name from the shared actor container.
    let read<'T> (state: TestHostState) grainType = readFrom<'T> state state.CosmosContainerName grainType

    /// Counts observations across scans without retaining documents or exception details.
    type RewriteObservations() =
        member val Scans = 0 with get, set
        member val Pages = 0 with get, set
        member val Typed = 0 with get, set
        member val Matches = 0 with get, set
        member val JsonErrors = 0 with get, set
        member val Conflicts = 0 with get, set

        override this.ToString() =
            $"scans={this.Scans} pages={this.Pages} typed={this.Typed} matches={this.Matches} jsonErrors={this.JsonErrors} conflicts412={this.Conflicts}"

    /// Replaces the first matching persisted state with an exact transformed value and returns both snapshots.
    let tryRewriteFrom<'T> (state: TestHostState) (counts: RewriteObservations) containerName grainType (matches: 'T -> bool) (rewrite: 'T -> 'T) =
        task {
            counts.Scans <- counts.Scans + 1
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, containerName)
            use iterator = container.GetItemQueryIterator<Dictionary<string, JsonElement>>(QueryDefinition("SELECT * FROM c"))
            let mutable result = None

            while iterator.HasMoreResults && result.IsNone do
                let! page = iterator.ReadNextAsync()

                counts.Pages <- counts.Pages + 1

                for document in page do
                    if result.IsNone then
                        match document.TryGetValue "GrainType", document.TryGetValue "State" with
                        | (true, storedType), (true, storedState) when
                            storedType.ValueKind = JsonValueKind.String
                            && storedType
                                .GetString()
                                .Equals(grainType, StringComparison.Ordinal)
                            ->
                            counts.Typed <- counts.Typed + 1

                            try
                                let current = JsonSerializer.Deserialize<'T>(storedState.GetRawText(), Constants.JsonSerializerOptions)

                                if matches current then
                                    counts.Matches <- counts.Matches + 1
                                    let replacement = rewrite current
                                    let writable = writableDocument document
                                    writable["State"] <- JsonSerializer.SerializeToElement(replacement, Constants.JsonSerializerOptions)
                                    let id = document[ "id" ].GetString()
                                    let options = ItemRequestOptions(IfMatchEtag = document[ "_etag" ].GetString())

                                    try
                                        let! _ = container.ReplaceItemAsync(writable, id, partitionKey document, options)
                                        result <- Some(current, replacement)
                                    with
                                    | :? CosmosException as error when error.StatusCode = HttpStatusCode.PreconditionFailed ->
                                        counts.Conflicts <- counts.Conflicts + 1
                            with
                            | :? JsonException -> counts.JsonErrors <- counts.JsonErrors + 1
                        | _ -> ()

            return result
        }

    /// Waits for an exact persisted state and changes only that document through optimistic concurrency.
    let rewriteObserved<'T> state counts containerName grainType matches rewrite description =
        task {
            let timeoutAt = DateTime.UtcNow.AddSeconds(20.0)
            let mutable result = None

            while result.IsNone && DateTime.UtcNow < timeoutAt do
                let! candidate = tryRewriteFrom<'T> state counts containerName grainType matches rewrite
                result <- candidate

                if result.IsNone then do! System.Threading.Tasks.Task.Delay 10

            return
                result
                |> Option.defaultWith (fun () -> invalidOp $"Timed out while waiting to rewrite {description}.")
        }

    /// Rewrites a snapshot when the caller needs only the before and after values.
    let rewriteFrom<'T> state containerName grainType matches rewrite description =
        rewriteObserved<'T> state (RewriteObservations()) containerName grainType matches rewrite description

    /// Reads every document in one exact Library partition without scanning other repositories.
    let private readPartition (container: Container) (components: string list) =
        task {
            let builder = PartitionKeyBuilder()

            for value in components do
                builder.Add(value) |> ignore

            let options = QueryRequestOptions(PartitionKey = Nullable(builder.Build()))

            use iterator = container.GetItemQueryIterator<Dictionary<string, JsonElement>>(QueryDefinition("SELECT * FROM c"), requestOptions = options)

            let documents = ResizeArray<Dictionary<string, JsonElement>>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                documents.AddRange page

            return documents.ToArray()
        }

    /// Reads one repository's control document and its decoded state.
    let private readControl (container: Container) (repositoryId: Guid) =
        task {
            let! documents = readPartition container [ repositoryId.ToString("D") ]

            let document =
                documents
                |> Array.find (fun document -> document[ "GrainType" ].GetString() = Grace.Actors.LibraryRecords.controlType)

            return document, JsonSerializer.Deserialize<LibraryControlDocument>(document[ "State" ].GetRawText(), Constants.JsonSerializerOptions)
        }

    /// Runs `work` while a copy of the last accepted change occupies the next cursor, then deletes that copy. The Library
    /// actor saves a new decision in control before it writes the decision's change, and it refuses to replace a different
    /// change, so a submit made by `work` fails with its decision saved and nothing after it written. The repository needs
    /// an accepted change, and its next cursor must fall in the same 200-change partition.
    let withNextChangeOccupied (state: TestHostState) (repositoryId: Guid) (work: unit -> System.Threading.Tasks.Task<'T>) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let! _, control = readControl (client.GetContainer(state.CosmosDatabaseName, Grace.Actors.LibraryRecords.ControlContainerName)) repositoryId
            let changes = client.GetContainer(state.CosmosDatabaseName, Grace.Actors.LibraryRecords.ChangesContainerName)
            let committed = control.CommittedCursor
            let segment = ((committed - 1L) / 200L).ToString("D20")
            let committedSuffix = committed.ToString("D20")
            let! documents = readPartition changes [ repositoryId.ToString("D"); segment ]

            let last =
                documents
                |> Array.find (fun document ->
                    document["id"]
                        .GetString()
                        .EndsWith(committedSuffix, StringComparison.Ordinal))

            let lastId = last[ "id" ].GetString()

            let occupiedId =
                lastId.Substring(0, lastId.Length - committedSuffix.Length)
                + (committed + 1L).ToString("D20")

            let occupied = writableDocument last
            occupied["id"] <- occupiedId
            let key = partitionKey last
            let! _ = changes.CreateItemAsync(occupied, key)

            let! outcome =
                task {
                    try
                        let! value = work ()
                        return Ok value
                    with
                    | error -> return Error(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture error)
                }

            let! _ = changes.DeleteItemAsync<obj>(occupiedId, key)

            return
                match outcome with
                | Ok value -> value
                | Error error ->
                    error.Throw()
                    Unchecked.defaultof<'T>
        }

    /// Runs `work` while rewriting the control document unchanged, and returns its result and the number of rewrites. Control
    /// must already hold the named operation's saved decision. Rewriting starts before `work` and each rewrite names the ETag
    /// left by the one before, so the actor's final control write fails once a rewrite lands after the actor reads control.
    /// The last rewrite, made after `work` ends, succeeds only if nothing else wrote control, so a commit by the actor always
    /// raises here.
    let whileRewritingControl (state: TestHostState) (repositoryId: Guid) (operationId: Guid) (work: unit -> System.Threading.Tasks.Task<'T>) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, Grace.Actors.LibraryRecords.ControlContainerName)
            let! document, control = readControl container repositoryId

            match control.Pending with
            | Some (LibraryPendingDecision.ItemChange record) when record.Change.OperationId = operationId -> ()
            | _ -> invalidOp $"Library control does not hold the saved decision for operation {operationId:D}."

            let writable = writableDocument document
            let id = document[ "id" ].GetString()
            let key = partitionKey document
            let etag = ref (document[ "_etag" ].GetString())
            let rewrites = ref 0

            /// Replaces control with the same content under a new ETag.
            let rewrite () =
                task {
                    let! response = container.ReplaceItemAsync(writable, id, key, ItemRequestOptions(IfMatchEtag = etag.Value))
                    etag.Value <- response.ETag
                    rewrites.Value <- rewrites.Value + 1
                }

            // The first rewrite opens the connection, so the rest start without that delay.
            do! rewrite ()
            let running = work ()
            let mutable failure = None

            while not running.IsCompleted && failure.IsNone do
                try
                    do! rewrite ()
                with
                | error -> failure <- Some error

            let! result = running

            try
                match failure with
                | Some error -> raise error
                | None -> do! rewrite ()
            with
            | error ->
                raise (
                    InvalidOperationException(
                        $"Library control for operation {operationId:D} could not be rewritten after {rewrites.Value} rewrites. The interrupted call returned {result}.",
                        error
                    )
                )

            return result, rewrites.Value
        }

    /// Deletes and returns one exact persisted document so a visibility-gap test can restore it unchanged.
    let takeFrom<'T> (state: TestHostState) containerName grainType (matches: 'T -> bool) description =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, containerName)
            use iterator = container.GetItemQueryIterator<Dictionary<string, JsonElement>>(QueryDefinition("SELECT * FROM c"))
            let mutable retained = None

            while iterator.HasMoreResults && retained.IsNone do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    if retained.IsNone then
                        match document.TryGetValue "GrainType", document.TryGetValue "State" with
                        | (true, storedType), (true, storedState) when
                            storedType.ValueKind = JsonValueKind.String
                            && storedType
                                .GetString()
                                .Equals(grainType, StringComparison.Ordinal)
                            ->
                            let current = JsonSerializer.Deserialize<'T>(storedState.GetRawText(), Constants.JsonSerializerOptions)

                            if matches current then
                                let writable = writableDocument document
                                let key = partitionKey document
                                let! _ = container.DeleteItemAsync<obj>(document[ "id" ].GetString(), key)
                                retained <- Some(writable, key)
                        | _ -> ()

            return
                retained
                |> Option.defaultWith (fun () -> invalidOp $"Could not find {description} to remove.")
        }

    /// Restores one previously removed provider document with its original identity and partition fields.
    let restoreTo (state: TestHostState) containerName (document: Dictionary<string, obj>, key: PartitionKey) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, containerName)
            let! _ = container.CreateItemAsync(document, key)
            return ()
        }

    /// Sends one normal counter command through the real Aspire-hosted Orleans actor without activating the Library actor.
    let addCounterReferenceThroughSilo (state: TestHostState) repositoryId storagePoolId manifestAddress operationId metadata =
        task {
            let! azureStorageConnectionString, clusterId, serviceId = AspireTestHost.getOrleansClientConfigurationAsync state

            use host =
                Host
                    .CreateDefaultBuilder()
                    .UseOrleansClient(fun clientBuilder ->
                        clientBuilder.Configure<ClusterOptions> (fun (options: ClusterOptions) ->
                            options.ClusterId <- clusterId
                            options.ServiceId <- serviceId)
                        |> ignore

                        clientBuilder.UseAzureStorageClustering (fun (options: AzureStorageGatewayOptions) ->
                            options.TableServiceClient <- TableServiceClient(azureStorageConnectionString))
                        |> ignore

                        // The same codecs the silo registers, so grain results carrying NodaTime values decode here.
                        clientBuilder.Services.AddSerializer (fun serializerBuilder ->
                            serializerBuilder.AddNodaTimeSerializers()
                            |> ignore

                            serializerBuilder.AddJsonSerializer(
                                isSupported =
                                    (fun valueType ->
                                        not (String.IsNullOrEmpty valueType.Namespace)
                                        && valueType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                                jsonSerializerOptions = Constants.JsonSerializerOptions
                            )
                            |> ignore)
                        |> ignore)
                    .Build()

            use startTimeout = new Threading.CancellationTokenSource(TimeSpan.FromSeconds(20.0))
            do! host.StartAsync(startTimeout.Token)
            let client = host.Services.GetRequiredService<IClusterClient>()

            let actor = client.GetGrain<IRepositoryContentCounterActor>(RepositoryContentCounter.primaryKey repositoryId storagePoolId manifestAddress)

            let command = RepositoryContentCounterCommand.AddReference(operationId, repositoryId, storagePoolId, manifestAddress, 1L)

            let! result =
                actor.Handle command metadata
                |> fun invocation -> invocation.WaitAsync(TimeSpan.FromSeconds(30.0))

            do! host.StopAsync()
            return result
        }

/// Groups shared helpers for storage placement test helpers.
module private StoragePlacementTestHelpers =
    /// Defines fragment parameter behavior for the surrounding tests used by the server integration storage scenario.
    let private fragmentParameter (name: string) (uri: Uri) =
        uri
            .Fragment
            .TrimStart('#')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun part ->
            let pieces = part.Split('=', 2)

            if pieces.Length = 2
               && pieces[0]
                   .Equals(name, StringComparison.OrdinalIgnoreCase) then
                Some(Uri.UnescapeDataString pieces[1])
            else
                None)

    /// Defines content block placement from URI behavior for the surrounding tests used by the server integration storage scenario.
    let contentBlockPlacementFromUri (blobUriWithSasToken: Uri) eTag =
        let pathSegments =
            blobUriWithSasToken
                .AbsolutePath
                .Trim('/')
                .Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map Uri.UnescapeDataString

        let isPathStyleAzurite =
            blobUriWithSasToken.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(blobUriWithSasToken.Host)
               |> fst

        let accountFragment = fragmentParameter "graceStorageAccount" blobUriWithSasToken

        let accountName =
            match accountFragment with
            | Some accountName -> accountName
            | None when isPathStyleAzurite && pathSegments.Length >= 3 -> pathSegments[0]
            | None ->
                let host = blobUriWithSasToken.Host
                let firstDot = host.IndexOf('.')

                if firstDot > 0 then host.Substring(0, firstDot) else host

        let containerIndex =
            match accountFragment with
            | Some accountName when
                isPathStyleAzurite
                && pathSegments.Length >= 3
                && pathSegments[0]
                    .Equals(accountName, StringComparison.OrdinalIgnoreCase)
                ->
                1
            | Some _ -> 0
            | None when isPathStyleAzurite -> 1
            | None -> 0

        {
            StorageAccountName = accountName
            StorageContainerName = StorageContainerName pathSegments[containerIndex]
            ObjectKey = String.Join("/", pathSegments |> Array.skip (containerIndex + 1))
            ETag = eTag
        }

    /// Defines storage connection string from upload URI behavior for the surrounding tests used by the server integration storage scenario.
    let storageConnectionStringFromUploadUri (uploadUri: Uri) =
        let pathSegments =
            uploadUri
                .AbsolutePath
                .Trim('/')
                .Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)

        let isPathStyleAzurite =
            uploadUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uploadUri.Host) |> fst

        let accountName =
            if isPathStyleAzurite && pathSegments.Length > 0 then
                pathSegments[0]
            else
                uploadUri.Host.Substring(0, uploadUri.Host.IndexOf('.'))

        let blobEndpoint =
            if isPathStyleAzurite then
                $"{uploadUri.Scheme}://{uploadUri.Authority}/{accountName}"
            else
                $"{uploadUri.Scheme}://{uploadUri.Authority}"

        let connectionString =
            $"DefaultEndpointsProtocol={uploadUri.Scheme};AccountName={accountName};AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint={blobEndpoint};"

        connectionString

/// Covers storage whole file compatibility scenarios.
[<Parallelizable(ParallelScope.Self)>]
type StorageWholeFileCompatibility() =

    /// Defines compute SHA256 hash behavior for the surrounding tests used by the server integration storage scenario.
    let computeSha256Hash (bytes: byte array) =
        let hash = SHA256.HashData(bytes)
        byteArrayToString (hash.AsSpan())

    /// Tries to resolve get JSON property without failing the caller.
    let tryGetJsonProperty (name: string) (element: JsonElement) =
        element.EnumerateObject()
        |> Seq.tryFind (fun property -> property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun property -> property.Value)

    /// Requires JSON property and fails the test when missing.
    let requireJsonProperty (name: string) (element: JsonElement) =
        match tryGetJsonProperty name element with
        | Some value -> value
        | None ->
            Assert.Fail($"Expected JSON property '{name}'.")
            Unchecked.defaultof<JsonElement>

    /// Asserts JSON content for integration responses.
    let assertJsonContent (response: HttpResponseMessage) =
        Assert.That(response.Content.Headers.ContentType, Is.Not.Null)
        Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))

    /// Asserts raw string content for integration responses.
    let assertRawStringContent (response: HttpResponseMessage) = Assert.That(response.Content.Headers.ContentType, Is.Null)

    /// Asserts whole file content reference for integration responses.
    let assertWholeFileContentReference (metadata: JsonElement) =
        let contentReference = requireJsonProperty "ContentReference" metadata
        let referenceType = requireJsonProperty "ReferenceType" contentReference

        match referenceType.ValueKind with
        | JsonValueKind.Number -> Assert.That(referenceType.GetInt32(), Is.EqualTo(int FileContentReferenceType.WholeFileContent))
        | JsonValueKind.String -> Assert.That(referenceType.GetString(), Is.EqualTo("WholeFileContent").IgnoreCase)
        | _ -> Assert.Fail($"Unexpected ContentReference.ReferenceType JSON kind: {referenceType.ValueKind}.")

        match tryGetJsonProperty "Manifest" contentReference with
        | Some manifest -> Assert.That(manifest.ValueKind, Is.EqualTo(JsonValueKind.Null))
        | None -> ()

    /// Gets upload metadata JSON from the running test server.
    let getUploadMetadataJson (content: string) =
        use document = JsonDocument.Parse(content)
        let root = document.RootElement.Clone()
        let returnValue = requireJsonProperty "ReturnValue" root
        returnValue.EnumerateArray() |> Seq.exactlyOne

    /// Builds create upload parameters for route calls.
    let createUploadParameters repositoryId fileVersion =
        let parameters = Parameters.Storage.GetUploadMetadataForFilesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.FileVersions <- [| fileVersion |]
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Compresses text file payload bytes the same way Grace object-cache uploads store non-binary whole files.
    let gzipWholeFilePayload (payload: byte array) =
        use compressed = new MemoryStream()
        use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
        gzipStream.Write(payload, 0, payload.Length)
        gzipStream.Dispose()
        compressed.ToArray()

    /// Uploads whole-file bytes through server-issued SAS so saved references pass storage validation.
    let uploadWholeFileWithClientAsync (client: HttpClient) repositoryId (fileVersion: FileVersion) (payload: byte array) =
        task {
            let! uploadResponse = client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent (createUploadParameters repositoryId fileVersion))

            let! uploadContent = uploadResponse.Content.ReadAsStringAsync()
            Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadContent)
            let metadata = getUploadMetadataJson uploadContent

            let uploadUri =
                Uri(
                    (requireJsonProperty "BlobUriWithSasToken" metadata)
                        .GetString()
                )

            let storedPayload = if fileVersion.IsBinary then payload else gzipWholeFilePayload payload

            let blockBlobClient = BlockBlobClient(uploadUri)
            use payloadStream = new MemoryStream(storedPayload, writable = false)
            let uploadOptions = BlobUploadOptions()

            if not fileVersion.IsBinary then
                uploadOptions.HttpHeaders <- BlobHttpHeaders(ContentEncoding = "gzip")

            let! response = blockBlobClient.UploadAsync(payloadStream, uploadOptions)
            Assert.That(response.GetRawResponse().Status, Is.EqualTo(int HttpStatusCode.Created))
            return uploadUri
        }

    /// Deletes the whole-file blob behind a server-issued upload URI so a reachable file can lose its stored object.
    let deleteWholeFileBlobAsync (uploadUri: Uri) =
        task {
            let placement = StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri None
            let connectionString = StoragePlacementTestHelpers.storageConnectionStringFromUploadUri uploadUri
            let containerClient = BlobContainerClient(connectionString, placement.StorageContainerName)
            let blobClient = containerClient.GetBlockBlobClient(placement.ObjectKey)
            let! deleted = blobClient.DeleteIfExistsAsync()
            Assert.That(deleted.Value, Is.True, $"Expected whole-file blob '{placement.ObjectKey}' to exist before deletion.")
            let! exists = blobClient.ExistsAsync()
            Assert.That(exists.Value, Is.False)
        }

    /// Saves a visible reference that reaches the whole-file version under test, returning it with the upload URI.
    let createReachableReferenceWithUploadUriForFile repositoryId (fileVersion: FileVersion) (payload: byte array) =
        task {
            let! uploadUri = uploadWholeFileWithClientAsync Client repositoryId fileVersion payload
            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"StorageDownload{Guid.NewGuid():N}"
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            return savedBranch.LatestSave.ReferenceId, uploadUri
        }

    /// Saves a visible reference that reaches the whole-file version under test.
    let createReachableReferenceForFile repositoryId (fileVersion: FileVersion) (payload: byte array) =
        task {
            let! referenceId, _ = createReachableReferenceWithUploadUriForFile repositoryId fileVersion payload
            return referenceId
        }

    /// Builds create download parameters for route calls.
    let createDownloadParameters repositoryId referenceId (fileVersion: FileVersion) =
        let parameters = Parameters.Storage.GetDownloadUriParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.ReferenceId <- referenceId
        parameters.RelativePath <- fileVersion.RelativePath
        parameters.Sha256Hash <- fileVersion.Sha256Hash
        parameters.Blake3Hash <- fileVersion.Blake3Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Verifies malformed download ReferenceId values are returned as request validation failures.
    [<Test>]
    member _.WholeFileDownloadUriRejectsMalformedReferenceIdAsBadRequest() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()

            let body =
                JsonSerializer.Serialize(
                    {|
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        ReferenceId = "not-a-reference-guid"
                        RelativePath = "malformed-reference-proof/file.txt"
                        Sha256Hash = "aaaabbbbccccddddeeeeffff0000111122223333444455556666777788889999"
                        CorrelationId = correlationId
                    |}
                )

            use content = new StringContent(body, Encoding.UTF8, "application/json")
            let! response = Client.PostAsync("/storage/getDownloadUri", content)
            let! responseBody = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseBody)
            Assert.That(responseBody, Does.Contain("Malformed getDownloadUri request body"))
        }

    /// Verifies the small whole file content rejects missing BLAKE3 hash before publishing upload metadata scenario.
    [<Test>]
    member _.SmallWholeFileContentRejectsMissingBlake3HashBeforePublishingUploadMetadata() =
        task {
            let repositoryId = repositoryIds[0]
            let relativeDirectory = $"wholefile-dual-hash-required/{Guid.NewGuid():N}"
            let relativePath = $"{relativeDirectory}/small.bin"
            let payload = Encoding.UTF8.GetBytes($"Grace whole-file missing BLAKE3 {Guid.NewGuid():N}")
            let sha256Hash = computeSha256Hash payload
            let fileVersion = FileVersion.CreateWithHashes relativePath sha256Hash (Blake3Hash String.Empty) String.Empty true (int64 payload.Length)

            let! uploadResponse = Client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent (createUploadParameters repositoryId fileVersion))
            let! uploadContent = uploadResponse.Content.ReadAsStringAsync()

            Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), uploadContent)
            let error = deserialize<GraceError> uploadContent
            Assert.That(error.Error, Is.EqualTo("The Blake3Hash value is required."))
        }

    /// Verifies the small whole file content populates content reference with full BLAKE3 metadata scenario.
    [<Test>]
    member _.SmallWholeFileContentPopulatesContentReferenceWithFullBlake3Metadata() =
        task {
            let repositoryId = repositoryIds[0]
            let relativeDirectory = $"wholefile-compatibility/{Guid.NewGuid():N}"
            let relativePath = $"{relativeDirectory}/small.bin"
            let payload = Encoding.UTF8.GetBytes($"Grace whole-file compatibility {Guid.NewGuid():N}")
            let sha256Hash = computeSha256Hash payload
            let blake3Hash = Blake3Hash(ContentAddress.computeBlake3Hex payload)

            let fileVersion =
                FileVersion.CreateWithHashes (RelativePath relativePath) (Sha256Hash sha256Hash) blake3Hash String.Empty true (int64 payload.Length)

            let! uploadResponse = Client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent (createUploadParameters repositoryId fileVersion))
            let! uploadContent = uploadResponse.Content.ReadAsStringAsync()
            Assert.That(uploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadContent)

            let metadata = getUploadMetadataJson uploadContent

            Assert.That(
                (requireJsonProperty "RelativePath" metadata)
                    .GetString(),
                Is.EqualTo(relativePath)
            )

            Assert.That(
                (requireJsonProperty "Sha256Hash" metadata)
                    .GetString(),
                Is.EqualTo(sha256Hash)
            )

            Assert.That(
                (requireJsonProperty "Blake3Hash" metadata)
                    .GetString(),
                Is.EqualTo($"{blake3Hash}")
            )

            assertWholeFileContentReference metadata

            let blobUri =
                Uri(
                    (requireJsonProperty "BlobUriWithSasToken" metadata)
                        .GetString()
                )

            Assert.That(blobUri.IsAbsoluteUri, Is.True)

            let! referenceId = createReachableReferenceForFile repositoryId fileVersion payload

            let! downloadResponse =
                Client.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId referenceId fileVersion))

            let! downloadUri = downloadResponse.Content.ReadAsStringAsync()
            Assert.That(downloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUri)
            Assert.That(downloadUri, Does.Contain(StorageKeys.wholeFileContentObjectKey fileVersion))
        }

    /// Verifies the small whole file metadata uses BLAKE3 specific blob keys when present scenario.
    [<Test>]
    member _.SmallWholeFileMetadataUsesBlake3SpecificBlobKeysWhenPresent() =
        task {
            let repositoryId = repositoryIds[0]
            let relativeDirectory = $"wholefile-dual-hash/{Guid.NewGuid():N}"
            let relativePath = $"{relativeDirectory}/small.bin"
            let sharedSha256Hash = "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243"

            let firstFileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (Sha256Hash sharedSha256Hash)
                    (Blake3Hash "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f")
                    String.Empty
                    true
                    128L

            let secondFileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (Sha256Hash sharedSha256Hash)
                    (Blake3Hash "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d")
                    String.Empty
                    true
                    128L

            let! firstUploadResponse =
                Client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent (createUploadParameters repositoryId firstFileVersion))

            let! firstUploadContent = firstUploadResponse.Content.ReadAsStringAsync()
            Assert.That(firstUploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstUploadContent)

            let! secondUploadResponse =
                Client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent (createUploadParameters repositoryId secondFileVersion))

            let! secondUploadContent = secondUploadResponse.Content.ReadAsStringAsync()
            Assert.That(secondUploadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), secondUploadContent)

            let firstMetadata = getUploadMetadataJson firstUploadContent
            let secondMetadata = getUploadMetadataJson secondUploadContent

            let firstUploadUri =
                (requireJsonProperty "BlobUriWithSasToken" firstMetadata)
                    .GetString()

            let secondUploadUri =
                (requireJsonProperty "BlobUriWithSasToken" secondMetadata)
                    .GetString()

            Assert.That(firstUploadUri, Does.Contain($"small_{sharedSha256Hash}_{firstFileVersion.Blake3Hash}.bin"))
            Assert.That(secondUploadUri, Does.Contain($"small_{sharedSha256Hash}_{secondFileVersion.Blake3Hash}.bin"))
            Assert.That(firstUploadUri, Is.Not.EqualTo(secondUploadUri))

            Assert.That(
                (requireJsonProperty "Blake3Hash" firstMetadata)
                    .GetString(),
                Is.EqualTo(firstFileVersion.Blake3Hash)
            )

            Assert.That(
                (requireJsonProperty "Blake3Hash" secondMetadata)
                    .GetString(),
                Is.EqualTo(secondFileVersion.Blake3Hash)
            )
        }

    /// Verifies the small whole file download uses current BLAKE3 key after server reachability proof scenario.
    [<Test>]
    member _.SmallWholeFileDownloadUsesCurrentBlake3KeyAfterReachabilityProof() =
        task {
            let repositoryId = repositoryIds[0]
            let relativeDirectory = $"wholefile-current-key/{Guid.NewGuid():N}"
            let relativePath = $"{relativeDirectory}/small.txt"
            let payload = Encoding.UTF8.GetBytes($"Grace current whole-file key {Guid.NewGuid():N}")
            let sha256Hash = computeSha256Hash payload

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (Sha256Hash sha256Hash)
                    (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                    String.Empty
                    false
                    (int64 payload.Length)

            let currentBlobName = StorageKeys.wholeFileContentObjectKey fileVersion
            let shaOnlyBlobName = StorageKeys.legacyWholeFileContentObjectKey fileVersion
            Assert.That(currentBlobName, Is.Not.EqualTo(shaOnlyBlobName))

            let! referenceId = createReachableReferenceForFile repositoryId fileVersion payload

            let! downloadResponse =
                Client.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId referenceId fileVersion))

            let! downloadUriText = downloadResponse.Content.ReadAsStringAsync()
            Assert.That(downloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUriText)
            Assert.That(downloadUriText, Does.Contain(currentBlobName))
            Assert.That(downloadUriText, Does.Not.Contain(shaOnlyBlobName))
        }

    /// Verifies a reachable small whole file download uses the current BLAKE3 key when its blob is absent from storage.
    [<Test>]
    member _.SmallWholeFileDownloadUsesCurrentBlake3KeyWhenReachableBlobIsAbsent() =
        task {
            let repositoryId = repositoryIds[0]
            let relativeDirectory = $"wholefile-absent-blob/{Guid.NewGuid():N}"
            let relativePath = $"{relativeDirectory}/small.txt"
            let payload = Encoding.UTF8.GetBytes($"Grace absent whole-file blob {Guid.NewGuid():N}")
            let sha256Hash = computeSha256Hash payload

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath relativePath)
                    (Sha256Hash sha256Hash)
                    (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                    String.Empty
                    false
                    (int64 payload.Length)

            let currentBlobName = StorageKeys.wholeFileContentObjectKey fileVersion
            let shaOnlyBlobName = StorageKeys.legacyWholeFileContentObjectKey fileVersion
            Assert.That(currentBlobName, Is.Not.EqualTo(shaOnlyBlobName))

            let! referenceId, uploadUri = createReachableReferenceWithUploadUriForFile repositoryId fileVersion payload
            do! deleteWholeFileBlobAsync uploadUri

            let! downloadResponse =
                Client.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId referenceId fileVersion))

            let! downloadUriText = downloadResponse.Content.ReadAsStringAsync()
            Assert.That(downloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUriText)
            Assert.That(downloadUriText, Does.Contain(currentBlobName))
            Assert.That(downloadUriText, Does.Not.Contain(shaOnlyBlobName))
        }

    /// Verifies whole-file download URI authorization requires a visible reference reachability proof.
    [<Test>]
    member _.WholeFileDownloadUriRequiresVisibleReferenceReachabilityProof() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "StorageDownloadReachability"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! publicBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"PublicDownload{Guid.NewGuid():N}"
                    "Public"
                    "RepositoryOwned"

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"PrivateDownload{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! publicBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId publicBranchId
            do! BranchServerTestHelpers.assertOk publicBranchResponse
            let! publicBranchReturnValue = deserializeContent<GraceReturnValue<Grace.Types.Branch.BranchDto>> publicBranchResponse
            let publicBranch = publicBranchReturnValue.ReturnValue

            let! privateBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk privateBranchResponse
            let! privateBranchReturnValue = deserializeContent<GraceReturnValue<Grace.Types.Branch.BranchDto>> privateBranchResponse
            let privateBranch = privateBranchReturnValue.ReturnValue

            let publicPayload = Encoding.UTF8.GetBytes($"public download {Guid.NewGuid():N}")
            let privatePayload = Encoding.UTF8.GetBytes($"private download {Guid.NewGuid():N}")

            let publicFileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath $"downloads/public-{Guid.NewGuid():N}.txt")
                    (Sha256Hash(computeSha256Hash publicPayload))
                    (Blake3Hash(ContentAddress.computeBlake3Hex publicPayload))
                    String.Empty
                    false
                    (int64 publicPayload.Length)

            let privateFileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath $"downloads/private-{Guid.NewGuid():N}.txt")
                    (Sha256Hash(computeSha256Hash privatePayload))
                    (Blake3Hash(ContentAddress.computeBlake3Hex privatePayload))
                    String.Empty
                    false
                    (int64 privatePayload.Length)

            let publicRoot = BranchServerTestHelpers.createRootDirectoryVersion repositoryId publicFileVersion
            let privateRoot = BranchServerTestHelpers.createRootDirectoryVersion repositoryId privateFileVersion

            let! _ = uploadWholeFileWithClientAsync creatorClient repositoryId publicFileVersion publicPayload
            let! _ = uploadWholeFileWithClientAsync creatorClient repositoryId privateFileVersion privatePayload
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ publicRoot; privateRoot ]

            let! publicSaveResponse =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    publicBranch
                    publicRoot.DirectoryVersionId
                    publicRoot.Sha256Hash

            let! publicSaveBody = publicSaveResponse.Content.ReadAsStringAsync()
            Assert.That(publicSaveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), publicSaveBody)

            let! privateSaveResponse =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    privateBranch
                    privateRoot.DirectoryVersionId
                    privateRoot.Sha256Hash

            let! privateSaveBody = privateSaveResponse.Content.ReadAsStringAsync()
            Assert.That(privateSaveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), privateSaveBody)

            let! savedPublicBranch = BranchServerTestHelpers.getBranchAsync repositoryId publicBranchId
            let! savedPrivateBranch = BranchServerTestHelpers.getBranchAsync repositoryId privateBranchId

            let! publicDownloadResponse =
                observerClient.PostAsync(
                    "/storage/getDownloadUri",
                    createJsonContent (createDownloadParameters repositoryId savedPublicBranch.LatestSave.ReferenceId publicFileVersion)
                )

            let! publicDownloadBody = publicDownloadResponse.Content.ReadAsStringAsync()
            Assert.That(publicDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), publicDownloadBody)
            Assert.That(publicDownloadBody, Does.Contain(StorageKeys.wholeFileContentObjectKey publicFileVersion))
            Assert.That(publicDownloadBody, Does.Contain("sp=r"))
            Assert.That(publicDownloadBody, Does.Not.Contain("sp=rl"))

            let! hiddenPrivateDownloadResponse =
                observerClient.PostAsync(
                    "/storage/getDownloadUri",
                    createJsonContent (createDownloadParameters repositoryId savedPrivateBranch.LatestSave.ReferenceId privateFileVersion)
                )

            let! hiddenPrivateBody = hiddenPrivateDownloadResponse.Content.ReadAsStringAsync()

            let! missingReferenceDownloadResponse =
                observerClient.PostAsync(
                    "/storage/getDownloadUri",
                    createJsonContent (createDownloadParameters repositoryId (Guid.NewGuid()) privateFileVersion)
                )

            let! missingReferenceBody = missingReferenceDownloadResponse.Content.ReadAsStringAsync()

            Assert.That(hiddenPrivateDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), hiddenPrivateBody)
            Assert.That(missingReferenceDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), missingReferenceBody)
            Assert.That(hiddenPrivateBody, Is.EqualTo(missingReferenceBody))
            Assert.That(hiddenPrivateBody, Does.Not.Contain(StorageKeys.wholeFileContentObjectKey privateFileVersion))
        }

/// Covers storage content block SAS routes scenarios.
[<Parallelizable(ParallelScope.Self)>]
type StorageContentBlockSasRoutes() =

    /// Builds a deterministic client with user ID for integration setup fixture for the server integration storage assertions.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Builds a deterministic unauthenticated client for integration setup fixture for the server integration storage assertions.
    let createUnauthenticatedClient () =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client

    /// Builds a deterministic malformed JSON content for integration setup fixture for the server integration storage assertions.
    let createMalformedJsonContent () = new StringContent("{", Encoding.UTF8, "application/json")

    /// Grants role needed by authorization-sensitive tests.
    let grantRoleAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Builds set content block parameters for route calls.
    let setContentBlockParameters (parameters: Parameters.Storage.StorageParameters) repositoryId =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()

    /// Builds create content block upload parameters for route calls.
    let createContentBlockUploadParameters repositoryId =
        let parameters = Parameters.Storage.GetContentBlockUploadUriParameters()
        setContentBlockParameters parameters repositoryId
        parameters.ContentBlockAddress <- ContentAddress.computeBlake3Hex (Guid.NewGuid().ToByteArray())
        parameters

    /// Builds create content block download parameters for route calls.
    let createContentBlockDownloadParameters repositoryId =
        let parameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
        setContentBlockParameters parameters repositoryId
        parameters.ReferenceId <- Guid.NewGuid()
        parameters.Sha256Hash <- ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"sha-proof-{Guid.NewGuid():N}")
        parameters.Blake3Hash <- ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"blake-proof-{Guid.NewGuid():N}")
        parameters.StoragePoolId <- $"pool-{Guid.NewGuid():N}"
        parameters.ContentBlockAddress <- ContentAddress.computeBlake3Hex (Guid.NewGuid().ToByteArray())
        parameters

    /// Defines malformed content block address behavior for the surrounding tests used by the server integration storage scenario.
    let malformedContentBlockAddress () = ContentBlockAddress $"content-block-contract-{Guid.NewGuid():N}"

    /// Asserts unauthorized for integration responses.
    let assertUnauthorized (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), body)
        }

    /// Asserts bad request for malformed content block address for integration responses.
    let assertBadRequestForMalformedContentBlockAddress (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain("ContentBlockAddress"))
            Assert.That(body, Does.Contain("64-character hexadecimal BLAKE3"))
        }

    /// Asserts JSON content for integration responses.
    let assertJsonContent (response: HttpResponseMessage) =
        Assert.That(response.Content.Headers.ContentType, Is.Not.Null)
        Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))

    /// Asserts success SAS for content block for integration responses.
    let assertSuccessSasForContentBlock (response: HttpResponseMessage) (contentBlockAddress: ContentBlockAddress) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            Assert.That(body, Does.Contain("cas/content/"))
            Assert.That(body, Does.Contain(contentBlockAddress))
        }

    /// Asserts bad request contains for integration responses.
    let assertBadRequestContains (expected: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain(expected))
        }

    /// Verifies the content block upload URI requires path write and fails closed without upload session intent scenario.
    [<Test>]
    member _.ContentBlockUploadUriRequiresPathWriteAndFailsClosedWithoutUploadSessionIntent() =
        task {
            let repositoryId = repositoryIds[0]
            let pathWriter = $"{Guid.NewGuid()}"

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use writerClient = createClientWithUserId pathWriter
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let parameters = createContentBlockUploadParameters repositoryId

            let! unauthUpload = unauthClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            Assert.That(unauthUpload.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedUpload = unprivilegedClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            Assert.That(deniedUpload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedUpload = writerClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            do! assertBadRequestContains "UploadSessionId is required" allowedUpload
        }

    /// Verifies the content block upload URI checks principal before body validation and returns bad request after authentication scenario.
    [<Test>]
    member _.ContentBlockUploadUriChecksPrincipalBeforeBodyValidationAndReturnsBadRequestAfterAuthentication() =
        task {
            let repositoryId = repositoryIds[0]
            let pathWriter = $"{Guid.NewGuid()}"

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use writerClient = createClientWithUserId pathWriter
            let parameters = createContentBlockUploadParameters repositoryId

            parameters.ContentBlockAddress <- malformedContentBlockAddress ()

            let! unauthInvalidUpload = unauthClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            do! assertUnauthorized unauthInvalidUpload

            use malformedJson = createMalformedJsonContent ()
            let! unauthMalformedUpload = unauthClient.PostAsync("/storage/getContentBlockUploadUri", malformedJson)
            do! assertUnauthorized unauthMalformedUpload

            let! malformedUpload = writerClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            do! assertBadRequestForMalformedContentBlockAddress malformedUpload

            parameters.ContentBlockAddress <- ContentBlockAddress String.Empty

            let! emptyUpload = writerClient.PostAsync("/storage/getContentBlockUploadUri", createJsonContent parameters)
            do! assertBadRequestForMalformedContentBlockAddress emptyUpload
        }

    /// Verifies the confirm content block upload validates address before placement key derivation scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadValidatesAddressBeforePlacementKeyDerivation() =
        task {
            let repositoryId = repositoryIds[0]
            let pathWriter = $"{Guid.NewGuid()}"

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use writerClient = createClientWithUserId pathWriter
            let parameters = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setContentBlockParameters parameters repositoryId
            parameters.UploadSessionId <- Guid.NewGuid()
            parameters.AuthorizedScope <- "/"
            parameters.OperationId <- "confirm-malformed-address"
            parameters.ContentBlockAddress <- malformedContentBlockAddress ()
            parameters.Payload <- Array.empty

            parameters.StoragePlacement <-
                {
                    StorageAccountName = "wrong-account"
                    StorageContainerName = StorageContainerName "wrong-container"
                    ObjectKey = "wrong/object/key"
                    ETag = None
                }

            let! response = writerClient.PostAsync("/storage/confirmContentBlockUpload", createJsonContent parameters)
            do! assertBadRequestForMalformedContentBlockAddress response
        }

    /// Verifies the content block download URI requires path read and fails closed without finalized manifest reference scenario.
    [<Test>]
    member _.ContentBlockDownloadUriRequiresPathReadAndFailsClosedWithoutFinalizedManifestReference() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId pathReader
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let parameters = createContentBlockDownloadParameters repositoryId
            parameters.AuthorizedScope <- "/download/requires-finalized-manifest.bin"

            let! unauthDownload = unauthClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            Assert.That(unauthDownload.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedDownload = unprivilegedClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            Assert.That(deniedDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedDownload = readerClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            do! assertBadRequestContains "ManifestAddress" allowedDownload
        }

    /// Verifies the content block download URI rejects address only request before shared CAS placement lookup scenario.
    [<Test>]
    member _.ContentBlockDownloadUriRejectsAddressOnlyRequestBeforeSharedCasPlacementLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use readerClient = createClientWithUserId pathReader
            let parameters = createContentBlockDownloadParameters repositoryId
            parameters.StoragePoolId <- "pool-address-only"
            parameters.ManifestAddress <- ManifestAddress(ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"manifest-{Guid.NewGuid():N}"))

            let! response = readerClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain("AuthorizedScope"))
            Assert.That(body, Does.Not.Contain("cas/content/"))
        }

    /// Verifies the content block download URI rejects null authorized scope before path authorization scenario.
    [<Test>]
    member _.ContentBlockDownloadUriRejectsNullAuthorizedScopeBeforePathAuthorization() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use readerClient = createClientWithUserId pathReader

            let contentBlockAddress = ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"content-block-{Guid.NewGuid():N}")
            let manifestAddress = ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"manifest-{Guid.NewGuid():N}")
            let correlationId = generateCorrelationId ()

            let requestBody =
                String.Join(
                    Environment.NewLine,
                    [|
                        "{"
                        $"  \"OwnerId\": \"{ownerId}\","
                        $"  \"OrganizationId\": \"{organizationId}\","
                        $"  \"RepositoryId\": \"{repositoryId}\","
                        $"  \"CorrelationId\": \"{correlationId}\","
                        $"  \"ContentBlockAddress\": \"{contentBlockAddress}\","
                        $"  \"ManifestAddress\": \"{manifestAddress}\","
                        "  \"StoragePoolId\": \"pool-null-scope\","
                        "  \"AuthorizedScope\": null"
                        "}"
                    |]
                )

            use content = new StringContent(requestBody, Encoding.UTF8, "application/json")
            let! response = readerClient.PostAsync("/storage/getContentBlockDownloadUri", content)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            assertJsonContent response
            Assert.That(body, Does.Contain("AuthorizedScope"))
            Assert.That(body, Does.Not.Contain("InternalServerError"))
            Assert.That(body, Does.Not.Contain("Error in /storage/getContentBlockDownloadUri"))
            Assert.That(body, Does.Not.Contain("cas/content/"))
        }

    /// Verifies the content block download URI checks principal before body validation and returns bad request after authentication scenario.
    [<Test>]
    member _.ContentBlockDownloadUriChecksPrincipalBeforeBodyValidationAndReturnsBadRequestAfterAuthentication() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId pathReader
            let parameters = createContentBlockDownloadParameters repositoryId

            parameters.ContentBlockAddress <- malformedContentBlockAddress ()

            let! unauthInvalidDownload = unauthClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            do! assertUnauthorized unauthInvalidDownload

            use malformedJson = createMalformedJsonContent ()
            let! unauthMalformedDownload = unauthClient.PostAsync("/storage/getContentBlockDownloadUri", malformedJson)
            do! assertUnauthorized unauthMalformedDownload

            let! malformedDownload = readerClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            do! assertBadRequestForMalformedContentBlockAddress malformedDownload

            parameters.ContentBlockAddress <- ContentBlockAddress String.Empty

            let! emptyDownload = readerClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            do! assertBadRequestForMalformedContentBlockAddress emptyDownload
        }

    /// Verifies the content block download URI returns bad request for malformed manifest address scenario.
    [<Test>]
    member _.ContentBlockDownloadUriReturnsBadRequestForMalformedManifestAddress() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use readerClient = createClientWithUserId pathReader
            let parameters = createContentBlockDownloadParameters repositoryId
            parameters.AuthorizedScope <- "/malformed/manifest.bin"
            parameters.ManifestAddress <- ManifestAddress "manifest-malformed-non-empty"

            let! response = readerClient.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain("ManifestAddress"))
            Assert.That(body, Does.Not.Contain("InternalServerError"))
            Assert.That(body, Does.Not.Contain("Error in /storage/getContentBlockDownloadUri"))
        }

/// Covers storage content block discovery routes scenarios.
[<Parallelizable(ParallelScope.Self)>]
type StorageContentBlockDiscoveryRoutes() =

    let maxDiscoveryKeyChunkAddresses = 256

    /// Builds a deterministic client with user ID for integration setup fixture for the server integration storage assertions.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Builds a deterministic unauthenticated client for integration setup fixture for the server integration storage assertions.
    let createUnauthenticatedClient () =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client

    /// Grants role needed by authorization-sensitive tests.
    let grantRoleAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Builds a deterministic discovery JSON for integration setup fixture for the server integration storage assertions.
    let createDiscoveryJson repositoryId (keyChunkAddresses: string array) =
        let encodedAddresses =
            keyChunkAddresses
            |> Array.map JsonSerializer.Serialize
            |> String.concat ","

        String.Concat(
            "{",
            "\"OwnerId\":",
            JsonSerializer.Serialize ownerId,
            ",\"OrganizationId\":",
            JsonSerializer.Serialize organizationId,
            ",\"RepositoryId\":",
            JsonSerializer.Serialize repositoryId,
            ",\"CorrelationId\":",
            JsonSerializer.Serialize(generateCorrelationId ()),
            ",\"KeyChunkAddresses\":[",
            encodedAddresses,
            "]}"
        )

    /// Builds a deterministic jSON content from string for integration setup fixture for the server integration storage assertions.
    let createJsonContentFromString (json: string) =
        let content = new StringContent(json, Encoding.UTF8)
        content.Headers.ContentType <- MediaTypeHeaderValue("application/json")
        content

    /// Tries to resolve get JSON property without failing the caller.
    let tryGetJsonProperty (name: string) (element: JsonElement) =
        element.EnumerateObject()
        |> Seq.tryFind (fun property -> property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun property -> property.Value)

    /// Requires JSON property and fails the test when missing.
    let requireJsonProperty (name: string) (element: JsonElement) =
        match tryGetJsonProperty name element with
        | Some value -> value
        | None ->
            Assert.Fail($"Expected JSON property '{name}'.")
            Unchecked.defaultof<JsonElement>

    /// Posts discovery to the running test server.
    let postDiscoveryAsync (client: HttpClient) repositoryId keyChunkAddresses =
        client.PostAsync("/storage/discoverContentBlocks", createJsonContentFromString (createDiscoveryJson repositoryId keyChunkAddresses))

    /// Verifies the discovery requires repository read and returns safe empty non authoritative results scenario.
    [<Test>]
    member _.DiscoveryRequiresRepositoryReadAndReturnsSafeEmptyNonAuthoritativeResults() =
        task {
            let repositoryId = repositoryIds[0]
            let repoReader = $"{Guid.NewGuid()}"

            let requestedChunkAddresses =
                [|
                    $"chunk-{Guid.NewGuid():N}"
                    $"chunk-{Guid.NewGuid():N}"
                |]

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId repoReader
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthDiscovery = postDiscoveryAsync unauthClient repositoryId requestedChunkAddresses
            Assert.That(unauthDiscovery.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedDiscovery = postDiscoveryAsync unprivilegedClient repositoryId requestedChunkAddresses
            Assert.That(deniedDiscovery.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedDiscovery = postDiscoveryAsync readerClient repositoryId requestedChunkAddresses
            let! body = allowedDiscovery.Content.ReadAsStringAsync()
            Assert.That(allowedDiscovery.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            for requestedChunkAddress in requestedChunkAddresses do
                Assert.That(body, Does.Not.Contain(requestedChunkAddress), "Discovery must not echo per-chunk existence probes.")

            use document = JsonDocument.Parse(body)
            let returnValue = requireJsonProperty "ReturnValue" document.RootElement
            let policy = requireJsonProperty "Policy" returnValue
            let candidates = requireJsonProperty "CandidateContentBlocks" returnValue

            Assert.That(
                (requireJsonProperty "MaxKeyChunkAddresses" policy)
                    .GetInt32(),
                Is.EqualTo(maxDiscoveryKeyChunkAddresses)
            )

            Assert.That(
                (requireJsonProperty "PositiveCandidatesEnabled" policy)
                    .GetBoolean(),
                Is.True
            )

            Assert.That(
                (requireJsonProperty "EmptyResponseMeansAbsent" policy)
                    .GetBoolean(),
                Is.False
            )

            Assert.That(
                (requireJsonProperty "IsAuthoritative" policy)
                    .GetBoolean(),
                Is.False
            )

            Assert.That(
                (requireJsonProperty "RequestedKeyChunkCount" returnValue)
                    .GetInt32(),
                Is.EqualTo(requestedChunkAddresses.Length)
            )

            Assert.That(
                (requireJsonProperty "AcceptedKeyChunkCount" returnValue)
                    .GetInt32(),
                Is.EqualTo(requestedChunkAddresses.Length)
            )

            Assert.That(
                (requireJsonProperty "IsPartial" returnValue)
                    .GetBoolean(),
                Is.True
            )

            Assert.That(candidates.GetArrayLength(), Is.EqualTo(0))
        }

    /// Verifies the discover content blocks rejects missing repository before shared pool lookup scenario.
    [<Test>]
    member _.DiscoverContentBlocksRejectsMissingRepositoryBeforeSharedPoolLookup() =
        task {
            let missingRepositoryId = $"{Guid.NewGuid()}"
            let requestedChunkAddresses = [| $"chunk-{Guid.NewGuid():N}" |]

            let! response = postDiscoveryAsync Client missingRepositoryId requestedChunkAddresses
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), body)
            Assert.That(deserialize<GraceError>(body).Error, Is.EqualTo(Grace.Server.Security.EntityNotFound.Message))
            Assert.That(body, Does.Not.Contain("CandidateContentBlocks"))
        }

    /// Verifies the discovery rejects requests above max key chunk limit scenario.
    [<Test>]
    member _.DiscoveryRejectsRequestsAboveMaxKeyChunkLimit() =
        task {
            let repositoryId = repositoryIds[0]
            let repoReader = $"{Guid.NewGuid()}"
            let requestedChunkAddresses = Array.init (maxDiscoveryKeyChunkAddresses + 1) (fun index -> $"chunk-{index}-{Guid.NewGuid():N}")

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use readerClient = createClientWithUserId repoReader
            let! response = postDiscoveryAsync readerClient repositoryId requestedChunkAddresses
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain("KeyChunkAddresses"))
            Assert.That(body, Does.Contain($"{maxDiscoveryKeyChunkAddresses}"))
        }

/// Shares upload helpers between route tests and the coordinated Library restart cases.
module internal StorageManifestUploadHelpers =

    let maxDiscoveryKeyChunkAddresses = 256

    /// Defines pseudo random bytes behavior for the surrounding tests used by the server integration storage scenario.
    let pseudoRandomBytes length =
        let bytes = Array.zeroCreate<byte> length
        let mutable state = 0x78123456u

        for index in 0 .. length - 1 do
            state <- state ^^^ (state <<< 13)
            state <- state ^^^ (state >>> 17)
            state <- state ^^^ (state <<< 5)
            bytes[index] <- byte (state &&& 0xffu)

        bytes

    /// Defines encode block at behavior for the surrounding tests used by the server integration storage scenario.
    let encodeBlockAt physicalOffset bytes =
        match ContentBlockFormat.encode [ { PhysicalOffset = physicalOffset; Bytes = bytes } ] with
        | Ok block -> block
        | Error error ->
            Assert.Fail($"Expected test ContentBlock to encode, got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Defines encode block behavior for the surrounding tests used by the server integration storage scenario.
    let encodeBlock bytes = encodeBlockAt 0L bytes

    /// Defines encode chunked block behavior for the surrounding tests used by the server integration storage scenario.
    let encodeChunkedBlock (chunks: byte array array) =
        let mutable physicalOffset = 0L

        let inputChunks =
            chunks
            |> Array.map (fun chunk ->
                let input: ContentBlockFormat.ContentBlockInputChunk = { PhysicalOffset = physicalOffset; Bytes = chunk }
                physicalOffset <- physicalOffset + int64 chunk.Length
                input)

        match ContentBlockFormat.encode inputChunks with
        | Ok block -> block
        | Error error ->
            Assert.Fail($"Expected chunked test ContentBlock to encode, got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Defines chunked payload behavior for the surrounding tests used by the server integration storage scenario.
    let chunkedPayload label chunkCount =
        [|
            for index in 0 .. chunkCount - 1 do
                Encoding.UTF8.GetBytes($"{label}-chunk-{index:D2}-{Guid.NewGuid():N}-{String('x', 256)}")
        |]

    /// Defines manifest for blocks behavior for the surrounding tests used by the server integration storage scenario.
    let manifestForBlocks storagePoolId bytes (blocks: (ContentBlockFormat.EncodedContentBlock * int64 * int64) array) =
        let contentBlocks =
            blocks
            |> Array.map (fun (block, offset, length) -> ContentBlock.Create(block.Address, offset, length))
            |> Array.toList

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                storagePoolId,
                contentBlocks
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Defines manifest for storage pool behavior for the surrounding tests used by the server integration storage scenario.
    let manifestForStoragePool storagePoolId (bytes: byte array) (block: ContentBlockFormat.EncodedContentBlock) =
        manifestForBlocks storagePoolId bytes [| block, 0L, int64 bytes.Length |]

    /// Defines manifest for behavior for the surrounding tests used by the server integration storage scenario.
    let manifestFor bytes block = manifestForStoragePool (StoragePoolId Constants.DefaultStoragePoolId) bytes block

    /// Builds set storage parameters for route calls.
    let setStorageParameters (parameters: Parameters.Storage.StorageParameters) repositoryId correlationId =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- correlationId

    /// Builds a deterministic client with claims for integration setup fixture for the server integration storage assertions.
    let createClientWithClaims (claims: string list) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)

        if not (List.isEmpty claims) then
            client.DefaultRequestHeaders.Add("x-grace-claims", String.Join(";", claims))

        client

    /// Builds an authenticated client whose repository permissions can differ from the fixture owner.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient(BaseAddress = Client.BaseAddress)
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Defines upsert path permission behavior for the surrounding tests used by the server integration storage scenario.
    let upsertPathPermissionAsync (client: HttpClient) repositoryId path claimPermissions =
        task {
            let parameters = Parameters.Access.UpsertPathPermissionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.Path <- path
            parameters.CorrelationId <- generateCorrelationId ()

            for (claim, permission) in claimPermissions do
                let claimPermission = Parameters.Access.ClaimPermissionParameters()
                claimPermission.Claim <- claim
                claimPermission.DirectoryPermission <- permission
                parameters.ClaimPermissions.Add(claimPermission)

            let! response = client.PostAsync("/authorize/upsert-path-permission", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    /// Tries to resolve get JSON property without failing the caller.
    let tryGetJsonProperty (name: string) (element: JsonElement) =
        element.EnumerateObject()
        |> Seq.tryFind (fun property -> property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun property -> property.Value)

    /// Requires JSON property and fails the test when missing.
    let requireJsonProperty (name: string) (element: JsonElement) =
        match tryGetJsonProperty name element with
        | Some value -> value
        | None ->
            Assert.Fail($"Expected JSON property '{name}'.")
            Unchecked.defaultof<JsonElement>

    /// Asserts JSON content for integration responses.
    let assertJsonContent (response: HttpResponseMessage) =
        Assert.That(response.Content.Headers.ContentType, Is.Not.Null)
        Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))

    /// Asserts raw string content for integration responses.
    let assertRawStringContent (response: HttpResponseMessage) = Assert.That(response.Content.Headers.ContentType, Is.Null)

    /// Builds a deterministic discovery JSON for integration setup fixture for the server integration storage assertions.
    let createDiscoveryJson repositoryId (keyChunkAddresses: string array) =
        let encodedAddresses =
            keyChunkAddresses
            |> Array.map JsonSerializer.Serialize
            |> String.concat ","

        String.Concat(
            "{",
            "\"OwnerId\":",
            JsonSerializer.Serialize ownerId,
            ",\"OrganizationId\":",
            JsonSerializer.Serialize organizationId,
            ",\"RepositoryId\":",
            JsonSerializer.Serialize repositoryId,
            ",\"CorrelationId\":",
            JsonSerializer.Serialize(generateCorrelationId ()),
            ",\"KeyChunkAddresses\":[",
            encodedAddresses,
            "]}"
        )

    /// Builds a deterministic jSON content from string for integration setup fixture for the server integration storage assertions.
    let createJsonContentFromString (json: string) =
        let content = new StringContent(json, Encoding.UTF8)
        content.Headers.ContentType <- MediaTypeHeaderValue("application/json")
        content

    /// Posts discovery to the running test server.
    let postDiscoveryAsync (client: HttpClient) repositoryId keyChunkAddresses =
        client.PostAsync("/storage/discoverContentBlocks", createJsonContentFromString (createDiscoveryJson repositoryId keyChunkAddresses))

    /// Defines decoded chunk addresses behavior for the surrounding tests used by the server integration storage scenario.
    let decodedChunkAddresses (block: ContentBlockFormat.EncodedContentBlock) =
        block.Chunks
        |> Array.map (fun chunk -> chunk.Address)

    /// Defines discover content blocks behavior for the surrounding tests used by the server integration storage scenario.
    let discoverContentBlocks repositoryId (block: ContentBlockFormat.EncodedContentBlock) =
        task {
            let! response = postDiscoveryAsync Client repositoryId (decodedChunkAddresses block)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return deserialize<GraceReturnValue<Parameters.Storage.DiscoverContentBlocksResult>> body
        }

    /// Discovers `block` until `isReady` holds. Index upkeep runs after Finalize and Save return, so discovery can lag
    /// them briefly.
    let discoverContentBlocksUntil
        repositoryId
        (block: ContentBlockFormat.EncodedContentBlock)
        (isReady: Parameters.Storage.DiscoverContentBlocksResult -> bool)
        =
        task {
            let timeoutAt = DateTime.UtcNow.AddSeconds(30.0)
            let! first = discoverContentBlocks repositoryId block
            let mutable discovery = first

            while not (isReady discovery.ReturnValue)
                  && DateTime.UtcNow < timeoutAt do
                do! Threading.Tasks.Task.Delay(TimeSpan.FromMilliseconds(250.0))
                let! next = discoverContentBlocks repositoryId block
                discovery <- next

            return discovery
        }

    /// The stored size of every Cosmos item in one partition. Each dedupe index record is its own partition, so this is a
    /// single-partition read. `cancellationToken` cancels the query, and each page's await stops when it cancels, even
    /// while the fresh client is still initializing.
    let partitionItemSizesAsync (state: TestHostState) (partitionKey: string) (cancellationToken: Threading.CancellationToken) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            use iterator =
                container.GetItemQueryIterator<JsonElement>(
                    QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @scope")
                        .WithParameter("@scope", partitionKey)
                )

            let sizes = ResizeArray<int>()

            while iterator.HasMoreResults do
                let! page =
                    iterator
                        .ReadNextAsync(cancellationToken)
                        .WaitAsync(cancellationToken)

                for document in page do
                    sizes.Add(Encoding.UTF8.GetByteCount(document.GetRawText()))

            return sizes.ToArray()
        }

    /// Waits up to 30 seconds until one partition holds exactly one item, written after the request returned, and returns
    /// its size. A check that answers after the deadline is a timeout.
    let waitForPartitionItemSizeAsync state partitionKey (description: string) =
        task {
            let sizes = ref Array.empty<int>

            let! found =
                Measurement.DedupeIndexMeasurement.pollUntilAsync (TimeSpan.FromSeconds(30.0)) (fun cancellationToken ->
                    task {
                        let! next = partitionItemSizesAsync state partitionKey cancellationToken
                        sizes.Value <- next
                        return next.Length > 0
                    })

            Assert.That(found, Is.True, $"Expected a stored {description} in partition {partitionKey} within 30 seconds.")
            Assert.That(sizes.Value, Has.Length.EqualTo(1), $"Expected one stored {description} in partition {partitionKey}.")
            return sizes.Value[0]
        }

    /// Writes one line naming the checks a #1175 hosted test passed. Each test calls it as its last statement, so it is
    /// written only when every assertion before it held; Validate's console otherwise lists only failed and skipped
    /// tests. Like AspireTestHost's logProgress, it also writes to standard error, which the default console logger shows
    /// for a passing test. Callers pass only fixed text, never names, identifiers, sizes or process output.
    let writeReceipt (testCase: string) (checks: string) =
        let receipt = $"Grace.Server.Tests progress: #1175 receipt {testCase}: {checks}"
        TestContext.Progress.WriteLine(receipt)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(receipt)
        Console.Error.Flush()

    /// Defines query parameter behavior for the surrounding tests used by the server integration storage scenario.
    let queryParameter (name: string) (uri: Uri) =
        uri
            .Query
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun part ->
            let pieces = part.Split('=', 2)

            if pieces.Length = 2
               && pieces[0]
                   .Equals(name, StringComparison.OrdinalIgnoreCase) then
                Some(Uri.UnescapeDataString pieces[1])
            else
                None)
        |> Option.defaultValue String.Empty

    /// Defines sanitized SAS shape behavior for the surrounding tests used by the server integration storage scenario.
    let sanitizedSasShape (uri: Uri) =
        let permissions = queryParameter "sp" uri
        let resource = queryParameter "sr" uri
        let serviceVersion = queryParameter "sv" uri
        $"host={uri.Host}; path={uri.AbsolutePath}; sp={permissions}; sr={resource}; sv={serviceVersion}"

    /// Puts content block with SAS to the running test server.
    let putContentBlockWithSas (payload: byte array) (uploadUri: Uri) =
        task {
            let blockBlobClient = BlockBlobClient(uploadUri)
            use payloadStream = new MemoryStream(payload, writable = false)
            let options = BlobUploadOptions()
            options.Conditions <- BlobRequestConditions(IfNoneMatch = Azure.ETag.All)
            let! response = blockBlobClient.UploadAsync(payloadStream, options)
            return response.Value.ETag.ToString()
        }

    /// Uploads content block with SAS through storage test infrastructure.
    let uploadContentBlockWithSas (payload: byte array) (uploadUri: Uri) =
        task {
            try
                return! putContentBlockWithSas payload uploadUri
            with
            | :? Azure.RequestFailedException as ex ->
                Assert.Fail($"Expected SAS upload to succeed for {sanitizedSasShape uploadUri}, got {ex.Status} {ex.ErrorCode}: {ex.Message}")
                return Unchecked.defaultof<string>
        }

    /// Downloads content block with SAS through storage test infrastructure.
    let downloadContentBlockWithSas (downloadUri: Uri) =
        task {
            let blobClient = BlobClient(downloadUri)
            let! response = blobClient.DownloadContentAsync()
            return response.Value.Content.ToArray()
        }

    /// Defines final content block client from upload URI behavior for the surrounding tests used by the server integration storage scenario.
    let finalContentBlockClientFromUploadUri (uploadUri: Uri) (contentBlockAddress: ContentBlockAddress) =
        let pathSegments =
            uploadUri
                .AbsolutePath
                .Trim('/')
                .Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)

        let isPathStyleAzurite =
            uploadUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uploadUri.Host) |> fst

        let accountName =
            if isPathStyleAzurite && pathSegments.Length > 0 then
                pathSegments[0]
            else
                uploadUri.Host.Substring(0, uploadUri.Host.IndexOf('.'))

        let blobEndpoint =
            if isPathStyleAzurite then
                $"{uploadUri.Scheme}://{uploadUri.Authority}/{accountName}"
            else
                $"{uploadUri.Scheme}://{uploadUri.Authority}"

        let connectionString =
            $"DefaultEndpointsProtocol={uploadUri.Scheme};AccountName={accountName};AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint={blobEndpoint};"

        let containerName = if isPathStyleAzurite then pathSegments[1] else pathSegments[0]

        let objectKey =
            let prefix = Constants.DefaultCasStoragePrefix.Trim().Trim('/')
            let contentObjectKey = StorageKeys.contentBlockObjectKey contentBlockAddress

            if String.IsNullOrWhiteSpace prefix then
                contentObjectKey
            else
                $"{prefix}/{contentObjectKey}"

        let containerClient = BlobContainerClient(connectionString, containerName)
        containerClient.GetBlockBlobClient(objectKey)

    /// Defines content block client from placement via upload URI behavior for the surrounding tests used by the server integration storage scenario.
    let contentBlockClientFromPlacementViaUploadUri (uploadUri: Uri) (placement: ContentBlockStoragePlacement) =
        let connectionString = StoragePlacementTestHelpers.storageConnectionStringFromUploadUri uploadUri
        let containerClient = BlobContainerClient(connectionString, placement.StorageContainerName)
        containerClient.GetBlockBlobClient(placement.ObjectKey)

    /// Uploads final content block by address through storage test infrastructure.
    let uploadFinalContentBlockByAddress (uploadUri: Uri) (contentBlockAddress: ContentBlockAddress) (payload: byte array) =
        task {
            let blockBlobClient = finalContentBlockClientFromUploadUri uploadUri contentBlockAddress
            let! _ = blockBlobClient.DeleteIfExistsAsync()
            use payloadStream = new MemoryStream(payload, writable = false)
            let! _ = blockBlobClient.UploadAsync(payloadStream)
            return ()
        }

    /// Defines final content block exists by address behavior for the surrounding tests used by the server integration storage scenario.
    let finalContentBlockExistsByAddress (uploadUri: Uri) (contentBlockAddress: ContentBlockAddress) =
        task {
            let blockBlobClient = finalContentBlockClientFromUploadUri uploadUri contentBlockAddress
            let! exists = blockBlobClient.ExistsAsync()
            return exists.Value
        }

    /// Defines content block exists at placement behavior for the surrounding tests used by the server integration storage scenario.
    let contentBlockExistsAtPlacement (uploadUri: Uri) (placement: ContentBlockStoragePlacement) =
        task {
            let blockBlobClient = contentBlockClientFromPlacementViaUploadUri uploadUri placement
            let! exists = blockBlobClient.ExistsAsync()
            return exists.Value
        }

    /// Defines reuse hint behavior for the surrounding tests used by the server integration storage scenario.
    let reuseHint index =
        {
            StoragePoolId = StoragePoolId $"storage-pool-{Guid.NewGuid():N}"
            ContentBlockAddress = ContentBlockAddress $"content-block-{index}-{Guid.NewGuid():N}"
            OrdinalStart = 0
            OrdinalCount = Parameters.Storage.MinimumAcceptedReuseRunLength
            MetadataVersion = 1L
        }

    /// Defines exact upload scope behavior for the surrounding tests used by the server integration storage scenario.
    let exactUploadScope (sessionId: Guid) = $"/storage-tests/upload-sessions/{sessionId:N}/content.bin"

    /// Posts upload session decision to the running test server.
    let postUploadSessionDecision (route: string) parameters =
        task {
            let! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return deserialize<GraceReturnValue<UploadSessionDecision>> body
        }

    /// Determines whether sue dedupe discovery for test-host decisions.
    let issueDedupeDiscovery repositoryId correlationId sessionId authorizedScope operationId keyChunkAddresses hints =
        task {
            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- authorizedScope
            issue.OperationId <- operationId

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.KeyChunkAddresses <- keyChunkAddresses
            issue.Hints <- hints

            return! postUploadSessionDecision "/storage/issueDedupeDiscovery" issue
        }

    /// Defines claim reuse ranges behavior for the surrounding tests used by the server integration storage scenario.
    let claimReuseRanges repositoryId correlationId sessionId authorizedScope operationId discoveryOperationId hints =
        task {
            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- sessionId
            claim.AuthorizedScope <- authorizedScope
            claim.OperationId <- operationId
            claim.DiscoveryOperationId <- discoveryOperationId
            claim.Hints <- hints

            return! postUploadSessionDecision "/storage/claimReuseRanges" claim
        }

    /// Posts upload session bad request to the running test server.
    let postUploadSessionBadRequest (route: string) parameters =
        task {
            let! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            return body
        }

    /// Defines start manifest upload session behavior for the surrounding tests used by the server integration storage scenario.
    let startManifestUploadSession repositoryId correlationId sessionId authorizedScope operationId manifest samplingPolicySnapshot =
        task {
            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- authorizedScope
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- samplingPolicySnapshot
            start.OperationId <- operationId

            return! postUploadSessionDecision "/storage/startManifestUploadSession" start
        }

    /// Recreates staging with the original grant after the first confirmation removed the bytes.
    let restageForConfirmation (confirm: Parameters.Storage.ConfirmContentBlockUploadParameters) uri operationId =
        task {
            let! etag = uploadContentBlockWithSas confirm.Payload uri
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uri (Some etag)
            confirm.OperationId <- operationId
            return etag
        }

    /// Retains the submitted placement and URI for delayed confirmation and final blob checks.
    let confirmUploadedBlockWithRequest
        repositoryId
        correlationId
        sessionId
        authorizedScope
        (block: ContentBlockFormat.EncodedContentBlock)
        logicalOffset
        logicalLength
        registerOperationId
        confirmOperationId
        =
        task {
            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- authorizedScope
            register.OperationId <- registerOperationId
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- logicalOffset
            register.LogicalLength <- logicalLength
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! registered = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            Assert.That(registered.ReturnValue.Session.UploadSessionId, Is.EqualTo(sessionId))
            Assert.That(registered.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.UploadingBlocks))

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- authorizedScope

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()

            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /storage/getContentBlockUploadUri")

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- authorizedScope
            confirm.OperationId <- confirmOperationId
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! result = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm
            return result, confirm, uploadUri
        }

    /// Confirms a staged block and returns the server decision.
    let confirmUploadedBlock repositoryId correlationId sessionId scope block offset length registerId confirmId =
        task {
            let! result, _, _ = confirmUploadedBlockWithRequest repositoryId correlationId sessionId scope block offset length registerId confirmId
            return result
        }

    /// Defines finalize manifest upload behavior for the surrounding tests used by the server integration storage scenario.
    let finalizeManifestUpload repositoryId correlationId sessionId authorizedScope operationId manifest =
        task {
            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- authorizedScope
            finalize.OperationId <- operationId
            finalize.Manifest <- manifest

            return! postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
        }

    /// Defines manifest backed file version behavior for the surrounding tests used by the server integration storage scenario.
    let manifestBackedFileVersion relativePath (payload: byte array) manifest =
        let fileVersion =
            FileVersion.CreateWithHashes
                relativePath
                (BranchServerTestHelpers.sha256Hex payload)
                (BranchServerTestHelpers.blake3Hex payload)
                String.Empty
                true
                (int64 payload.Length)

        fileVersion.ContentReference <- FileContentReference.FileManifest manifest
        fileVersion

    /// Saves a visible reference that reaches the manifest-backed FileVersion used for ContentBlock read-through.
    let saveManifestReferenceWithRoot repositoryId (fileVersion: FileVersion) =
        task {
            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]

            let! parentBranchId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"StorageManifestDownload{Guid.NewGuid():N}"
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            return savedBranch.LatestSave.ReferenceId, root.DirectoryVersionId
        }

    /// Returns just the saved Reference for callers that do not await contribution accounting.
    let createReachableReferenceForManifestFile repositoryId fileVersion =
        task {
            let! reference, _ = saveManifestReferenceWithRoot repositoryId fileVersion
            return reference
        }

    /// Applies the visible-reference proof tuple required before ContentBlock read-through can use finalized cache metadata.
    let applyContentBlockDownloadProof (parameters: Parameters.Storage.GetContentBlockDownloadUriParameters) referenceId (fileVersion: FileVersion) =
        parameters.ReferenceId <- referenceId
        parameters.AuthorizedScope <- fileVersion.RelativePath
        parameters.Sha256Hash <- fileVersion.Sha256Hash
        parameters.Blake3Hash <- fileVersion.Blake3Hash

    /// Saves directory versions response through the branch test routes.
    let saveDirectoryVersionsResponse repositoryId (directoryVersions: Grace.Types.Common.DirectoryVersion seq) =
        task {
            let! branchId = BranchServerTestHelpers.stagingBranchId repositoryId
            let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = branchId)
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            for directoryVersion in directoryVersions do
                parameters.DirectoryVersions.Add(directoryVersion)

            return! Client.PostAsync("/directory/saveDirectoryVersions", createJsonContent parameters)
        }

    /// Saves directory versions bad request through the branch test routes.
    let saveDirectoryVersionsBadRequest repositoryId directoryVersions =
        task {
            let! response = saveDirectoryVersionsResponse repositoryId directoryVersions
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            return body
        }

    /// Gets manifest file download URI from the running test server.
    let getManifestFileDownloadUri repositoryId correlationId referenceId (fileVersion: FileVersion) =
        task {
            let parameters = Parameters.Storage.GetDownloadUriParameters()
            setStorageParameters parameters repositoryId correlationId
            parameters.ReferenceId <- referenceId
            parameters.RelativePath <- fileVersion.RelativePath
            parameters.Sha256Hash <- fileVersion.Sha256Hash
            parameters.Blake3Hash <- fileVersion.Blake3Hash

            let! response = Client.PostAsync("/storage/getDownloadUri", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            assertRawStringContent response
            return Uri body
        }

    /// Downloads file with SAS through storage test infrastructure.
    let downloadFileWithSas (downloadUri: Uri) =
        task {
            let blobClient = BlobClient(downloadUri)
            let! response = blobClient.DownloadContentAsync()
            return response.Value.Content.ToArray()
        }

open StorageManifestUploadHelpers

/// Covers storage manifest upload session routes scenarios.
[<Parallelizable(ParallelScope.Self)>]
type StorageManifestUploadSessionRoutes() =
    /// Verifies the large manifest upload can upload blob confirm finalize and download content block scenario.
    [<Test>]
    member _.LargeManifestUploadCanUploadBlobConfirmFinalizeAndDownloadContentBlock() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 0uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! startResult = postUploadSessionDecision "/storage/startManifestUploadSession" start
            Assert.That(startResult.ReturnValue.Session.UploadSessionId, Is.EqualTo(sessionId))
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId payload block

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)
            assertRawStringContent uploadUriResponse

            let uploadUri = Uri uploadUriBody
            let sasPermissions = queryParameter "sp" uploadUri
            Assert.That(sasPermissions, Does.Contain("c"))
            Assert.That(sasPermissions, Does.Contain("w"))

            Assert.That(
                uploadUri.AbsolutePath,
                Does.Contain($"/staging/repositories/{repositoryId}/upload-sessions/{sessionId:N}/content-blocks/{block.Address}")
            )

            Assert.That(uploadUri.AbsolutePath, Does.Not.Contain($"/cas/content/{block.Address}"))
            Assert.That(uploadUri.Fragment, Does.Contain("graceStorageAccount="))

            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri

            let storagePlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            Assert.That(storagePlacement.ETag, Is.Not.EqualTo(None))

            try
                let! _ = putContentBlockWithSas block.Payload uploadUri
                Assert.Fail("Expected conditional CAS retry to fail instead of overwriting existing content.")
            with
            | :? Azure.RequestFailedException as ex -> Assert.That(ex.Status, Is.EqualTo(int HttpStatusCode.Conflict))

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- storagePlacement

            let! confirmResult = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm

            let confirmedPlacement =
                confirmResult.ReturnValue.Session.ConfirmedBlockUploads[0]
                    .StoragePlacement

            Assert.That(confirmedPlacement.ObjectKey, Is.EqualTo(StorageKeys.contentBlockObjectKey block.Address))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain("cas/content-blocks"))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain("staging/repositories"))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain(repositoryId.ToString()))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain(sessionId.ToString("N")))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain(exactUploadScope sessionId))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain("ContentBlockAddress"))
            Assert.That(confirmedPlacement.ObjectKey, Does.Not.Contain("content-block-"))
            Assert.That(confirmedPlacement.StorageContainerName, Is.EqualTo(StorageContainerName Constants.DefaultCasStorageContainerName))
            Assert.That(confirmedPlacement.StorageContainerName, Is.Not.EqualTo(StorageContainerName $"{repositoryId}"))

            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- exactUploadScope sessionId
            finalize.OperationId <- "finalize"
            finalize.Manifest <- manifest

            let! finalizeResult = postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
            Assert.That(finalizeResult.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))
            Assert.That(finalizeResult.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))

            let fileVersion = manifestBackedFileVersion (exactUploadScope sessionId) payload manifest
            let! referenceId = createReachableReferenceForManifestFile repositoryId fileVersion

            let downloadUriParameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters downloadUriParameters repositoryId correlationId
            applyContentBlockDownloadProof downloadUriParameters referenceId fileVersion
            downloadUriParameters.ContentBlockAddress <- block.Address
            downloadUriParameters.StoragePoolId <- manifest.StoragePoolId
            downloadUriParameters.ManifestAddress <- manifest.ManifestAddress

            let! downloadUriResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent downloadUriParameters)
            let! downloadUriBody = downloadUriResponse.Content.ReadAsStringAsync()
            Assert.That(downloadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), downloadUriBody)
            assertRawStringContent downloadUriResponse

            let! downloadedPayload = downloadContentBlockWithSas (Uri downloadUriBody)
            let downloadPlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri (Uri downloadUriBody) None

            Assert.That(downloadPlacement.ObjectKey, Is.EqualTo(confirmedPlacement.ObjectKey))
            Assert.That(downloadPlacement.StorageAccountName, Is.EqualTo(confirmedPlacement.StorageAccountName))
            Assert.That(downloadPlacement.StorageContainerName, Is.EqualTo(confirmedPlacement.StorageContainerName))
            Assert.That(downloadPlacement.ObjectKey, Is.EqualTo(StorageKeys.contentBlockObjectKey block.Address))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain("cas/content-blocks"))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain("staging/repositories"))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain(repositoryId.ToString()))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain(sessionId.ToString("N")))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain(exactUploadScope sessionId))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain("ContentBlockAddress"))
            Assert.That(downloadPlacement.ObjectKey, Does.Not.Contain("content-block-"))

            Assert.That(Convert.ToHexString(downloadedPayload), Is.EqualTo(Convert.ToHexString(block.Payload)))

            match
                ManifestValidation.validate
                    RabinChunking.SuiteName
                    manifest
                    [
                        ManifestValidation.createBlockPayload block.Address downloadedPayload
                    ]
                with
            | Ok reconstructedBytes -> Assert.That(Convert.ToHexString(reconstructedBytes), Is.EqualTo(Convert.ToHexString(payload)))
            | Error error -> Assert.Fail($"Expected downloaded ContentBlock to reconstruct the manifest bytes, got {error}.")
        }

    /// Verifies the finalized upload metadata authorizes only recorded session storage pool scenario.
    [<Test>]
    member _.FinalizedUploadMetadataAuthorizesOnlyRecordedSessionStoragePool() =
        task {
            let repositoryId = repositoryIds[0]
            let otherRepositoryId = repositoryIds[1]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let authorizedScope = exactUploadScope sessionId
            let chunks = chunkedPayload $"recorded-pool-upload-{sessionId:N}" 12
            let payload = Array.concat chunks
            let block = encodeChunkedBlock chunks
            let manifestForStart = manifestFor payload block

            let! startResult =
                startManifestUploadSession repositoryId correlationId sessionId authorizedScope "start-recorded-pool" manifestForStart "sdk-recorded-pool-proof"

            let recordedPoolId = startResult.ReturnValue.Session.StoragePoolId
            let manifest = manifestForStoragePool recordedPoolId payload block

            Assert.That(recordedPoolId, Is.EqualTo(StoragePoolRouting.defaultStoragePoolId))

            let! _ =
                confirmUploadedBlock
                    repositoryId
                    correlationId
                    sessionId
                    authorizedScope
                    block
                    0L
                    (int64 payload.Length)
                    "register-recorded-pool"
                    "confirm-recorded-pool"

            let! finalizeResult = finalizeManifestUpload repositoryId correlationId sessionId authorizedScope "finalize-recorded-pool" manifest
            Assert.That(finalizeResult.ReturnValue.Session.StoragePoolId, Is.EqualTo(recordedPoolId))
            Assert.That(finalizeResult.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))

            let fileVersion = manifestBackedFileVersion authorizedScope payload manifest
            let! referenceId = createReachableReferenceForManifestFile repositoryId fileVersion

            let wrongPoolDownload = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters wrongPoolDownload repositoryId correlationId
            applyContentBlockDownloadProof wrongPoolDownload referenceId fileVersion
            wrongPoolDownload.ContentBlockAddress <- block.Address
            wrongPoolDownload.StoragePoolId <- StoragePoolRouting.repositoryDedupeStoragePoolId (Guid.Parse repositoryId)
            wrongPoolDownload.ManifestAddress <- manifest.ManifestAddress

            let! wrongPoolDownloadResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent wrongPoolDownload)
            let! wrongPoolDownloadBody = wrongPoolDownloadResponse.Content.ReadAsStringAsync()
            Assert.That(wrongPoolDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), wrongPoolDownloadBody)
            Assert.That(wrongPoolDownloadBody, Does.Contain("observable reference-root manifest plan"))

            let crossRepositoryDownload = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters crossRepositoryDownload otherRepositoryId correlationId
            applyContentBlockDownloadProof crossRepositoryDownload referenceId fileVersion
            crossRepositoryDownload.ContentBlockAddress <- block.Address
            crossRepositoryDownload.StoragePoolId <- recordedPoolId
            crossRepositoryDownload.ManifestAddress <- manifest.ManifestAddress

            let! crossRepositoryDownloadResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent crossRepositoryDownload)
            let! crossRepositoryDownloadBody = crossRepositoryDownloadResponse.Content.ReadAsStringAsync()
            Assert.That(crossRepositoryDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), crossRepositoryDownloadBody)
            Assert.That(crossRepositoryDownloadBody, Does.Contain("not found in an observable reference"))

            let correctDownload = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters correctDownload repositoryId correlationId
            applyContentBlockDownloadProof correctDownload referenceId fileVersion
            correctDownload.ContentBlockAddress <- block.Address
            correctDownload.StoragePoolId <- recordedPoolId
            correctDownload.ManifestAddress <- manifest.ManifestAddress

            let! correctDownloadResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent correctDownload)
            let! correctDownloadBody = correctDownloadResponse.Content.ReadAsStringAsync()
            Assert.That(correctDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), correctDownloadBody)

            let! downloadedPayload = downloadContentBlockWithSas (Uri correctDownloadBody)

            match
                ManifestValidation.validate
                    RabinChunking.SuiteName
                    manifest
                    [
                        ManifestValidation.createBlockPayload block.Address downloadedPayload
                    ]
                with
            | Ok reconstructedBytes -> Assert.That(Convert.ToHexString(reconstructedBytes), Is.EqualTo(Convert.ToHexString(payload)))
            | Error error -> Assert.Fail($"Expected recorded-pool ContentBlock to reconstruct the manifest bytes, got {error}.")
        }

    /// Verifies the repositories in same storage pool reuse durable content block placement across manifests scenario.
    [<Test>]
    member _.RepositoriesInSameStoragePoolReuseDurableContentBlockPlacementAcrossManifests() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let firstRepositoryId = repositoryIds[0]
            let secondRepositoryId = repositoryIds[1]
            let firstCorrelationId = generateCorrelationId ()
            let secondCorrelationId = generateCorrelationId ()
            let firstSessionId = Guid.NewGuid()
            let secondSessionId = Guid.NewGuid()
            let firstScope = exactUploadScope firstSessionId
            let secondScope = exactUploadScope secondSessionId
            let chunks = chunkedPayload $"cross-repo-storagepool-{Guid.NewGuid():N}" 12
            let payload = Array.concat chunks
            let block = encodeChunkedBlock chunks
            let firstManifestForStart = manifestFor payload block

            let! firstStart =
                startManifestUploadSession
                    firstRepositoryId
                    firstCorrelationId
                    firstSessionId
                    firstScope
                    "start-cross-repo-source"
                    firstManifestForStart
                    "sdk-cross-repository-source"

            let sharedStoragePoolId = firstStart.ReturnValue.Session.StoragePoolId
            let firstManifest = manifestForStoragePool sharedStoragePoolId payload block

            Assert.That(sharedStoragePoolId, Is.EqualTo(StoragePoolRouting.defaultStoragePoolId))

            let! firstConfirm =
                confirmUploadedBlock
                    firstRepositoryId
                    firstCorrelationId
                    firstSessionId
                    firstScope
                    block
                    0L
                    (int64 payload.Length)
                    "register-cross-repo-source"
                    "confirm-cross-repo-source"

            let firstPlacement =
                firstConfirm.ReturnValue.Session.ConfirmedBlockUploads[0]
                    .StoragePlacement

            Assert.That(firstPlacement.ObjectKey, Is.EqualTo(StorageKeys.contentBlockObjectKey block.Address))
            Assert.That(firstPlacement.ObjectKey, Does.Not.Contain("cas/content-blocks"))
            Assert.That(firstPlacement.ObjectKey, Does.Not.Contain("staging/repositories"))
            Assert.That(firstPlacement.ObjectKey, Does.Not.Contain(firstRepositoryId))
            Assert.That(firstPlacement.ObjectKey, Does.Not.Contain(secondRepositoryId))
            Assert.That(firstPlacement.StorageContainerName, Is.EqualTo(StorageContainerName Constants.DefaultCasStorageContainerName))

            let! firstFinalize =
                finalizeManifestUpload firstRepositoryId firstCorrelationId firstSessionId firstScope "finalize-cross-repo-source" firstManifest

            Assert.That(firstFinalize.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some firstManifest.ManifestAddress))
            Assert.That(firstFinalize.ReturnValue.Session.StoragePoolId, Is.EqualTo(sharedStoragePoolId))

            let firstManifestFileVersion = manifestBackedFileVersion (RelativePath firstScope) payload firstManifest
            let firstRoot = BranchServerTestHelpers.createRootDirectoryVersion firstRepositoryId firstManifestFileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync firstRepositoryId [ firstRoot ]

            let! firstParentBranch = BranchServerTestHelpers.getBranchAsync firstRepositoryId repositoryDefaultBranchIds[0]
            let! firstBranch = BranchServerTestHelpers.createBranchAsync firstRepositoryId firstParentBranch $"CrossRepositoryReuse{Guid.NewGuid():N}"

            let! firstSaveResponse =
                BranchServerTestHelpers.saveReferenceResponseAsync firstRepositoryId firstBranch firstRoot.DirectoryVersionId firstRoot.Sha256Hash

            let! firstSaveBody = firstSaveResponse.Content.ReadAsStringAsync()
            Assert.That(firstSaveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstSaveBody)

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = Guid.Parse firstRepositoryId
                            StoragePoolId = firstManifest.StoragePoolId
                            ManifestAddress = firstManifest.ManifestAddress
                            DirectoryVersionId = firstRoot.DirectoryVersionId
                        })

            let firstFileVersion = firstManifestFileVersion
            let! savedFirstBranch = BranchServerTestHelpers.getBranchAsync firstRepositoryId $"{firstBranch.BranchId}"
            let firstReferenceId = savedFirstBranch.LatestSave.ReferenceId


            let! discovery =
                discoverContentBlocksUntil secondRepositoryId block (fun result ->
                    result.CandidateContentBlocks
                    |> Array.exists (fun candidate -> candidate.ContentBlockAddress = block.Address))

            let candidates = discovery.ReturnValue.CandidateContentBlocks

            Assert.That(candidates, Has.Length.GreaterThanOrEqualTo(1))

            let candidate =
                candidates
                |> Array.find (fun candidate ->
                    candidate.StoragePoolId = sharedStoragePoolId
                    && candidate.ManifestAddress = firstManifest.ManifestAddress
                    && candidate.ContentBlockAddress = block.Address)

            Assert.That(candidate.OrdinalStart, Is.EqualTo(0))
            Assert.That(candidate.OrdinalCount, Is.EqualTo(block.Chunks.Length))
            Assert.That(candidate.MetadataVersion, Is.GreaterThan(0L))
            Assert.That(candidate.MatchingKeyChunkCount, Is.GreaterThan(0))
            Assert.That(candidate.ProtectedChunkAddresses, Is.Not.Empty)

            for rawChunkAddress in decodedChunkAddresses block do
                Assert.That(candidate.ProtectedChunkAddresses, Has.None.EqualTo(rawChunkAddress))

            let secondManifestForStart = manifestFor payload block

            let! secondStart =
                startManifestUploadSession
                    secondRepositoryId
                    secondCorrelationId
                    secondSessionId
                    secondScope
                    "start-cross-repo-target"
                    secondManifestForStart
                    "sdk-cross-repository-target"

            Assert.That(secondStart.ReturnValue.Session.StoragePoolId, Is.EqualTo(sharedStoragePoolId))

            let secondManifest = manifestForStoragePool sharedStoragePoolId payload block
            let reuseHint = DedupeIndex.toReuseRangeHint candidate
            let discoveryOperationId = "issue-cross-repo-target"

            let forgedIssue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters forgedIssue secondRepositoryId secondCorrelationId
            forgedIssue.UploadSessionId <- secondSessionId
            forgedIssue.AuthorizedScope <- secondScope
            forgedIssue.OperationId <- "issue-cross-repo-forged"

            forgedIssue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            forgedIssue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            forgedIssue.Hints <- [| reuseHint |]

            let! forgedBody = postUploadSessionBadRequest "/storage/issueDedupeDiscovery" forgedIssue
            Assert.That(forgedBody, Does.Contain("discovery key chunks"))

            let! issuedDiscovery =
                issueDedupeDiscovery
                    secondRepositoryId
                    secondCorrelationId
                    secondSessionId
                    secondScope
                    discoveryOperationId
                    (decodedChunkAddresses block)
                    [| reuseHint |]

            Assert.That(issuedDiscovery.ReturnValue.Session.DedupeDiscovery, Is.Not.EqualTo(None))
            Assert.That(issuedDiscovery.ReturnValue.Session.DedupeDiscovery.Value.Hints, Has.Length.EqualTo(1))

            Assert.That(
                issuedDiscovery.ReturnValue.Session.DedupeDiscovery.Value.Hints[0]
                    .StoragePoolId,
                Is.EqualTo(sharedStoragePoolId)
            )

            let! claimed =
                claimReuseRanges
                    secondRepositoryId
                    secondCorrelationId
                    secondSessionId
                    secondScope
                    "claim-cross-repo-target"
                    discoveryOperationId
                    [| reuseHint |]

            Assert.That(claimed.ReturnValue.Session.ClaimedReuseRanges, Has.Length.EqualTo(1))
            Assert.That(claimed.ReturnValue.Session.ConfirmedBlockUploads, Is.Empty)

            let claimedRange = claimed.ReturnValue.Session.ClaimedReuseRanges[0]

            Assert.That(claimedRange.StoragePoolId, Is.EqualTo(sharedStoragePoolId))
            Assert.That(claimedRange.ContentBlockAddress, Is.EqualTo(block.Address))
            Assert.That(claimedRange.OrdinalStart, Is.EqualTo(candidate.OrdinalStart))
            Assert.That(claimedRange.OrdinalCount, Is.EqualTo(candidate.OrdinalCount))
            Assert.That(claimedRange.PhysicalOffset, Is.EqualTo(0L))
            Assert.That(claimedRange.PhysicalLength, Is.EqualTo(payload.LongLength))
            Assert.That(claimedRange.MetadataVersion, Is.EqualTo(candidate.MetadataVersion))

            let! secondFinalize =
                finalizeManifestUpload secondRepositoryId secondCorrelationId secondSessionId secondScope "finalize-cross-repo-target" secondManifest

            Assert.That(secondFinalize.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some secondManifest.ManifestAddress))
            Assert.That(secondFinalize.ReturnValue.Session.ConfirmedBlockUploads, Is.Empty)
            Assert.That(secondFinalize.ReturnValue.Session.ClaimedReuseRanges, Has.Length.EqualTo(1))

            let secondFileVersion = manifestBackedFileVersion secondScope payload secondManifest
            let! secondReferenceId = createReachableReferenceForManifestFile secondRepositoryId secondFileVersion

            /// Downloads block through storage test infrastructure.
            let downloadBlock repositoryId correlationId referenceId fileVersion manifest =
                task {
                    let parameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
                    setStorageParameters parameters repositoryId correlationId
                    applyContentBlockDownloadProof parameters referenceId fileVersion
                    parameters.ContentBlockAddress <- block.Address
                    parameters.StoragePoolId <- manifest.StoragePoolId
                    parameters.ManifestAddress <- manifest.ManifestAddress

                    let! response = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                    assertRawStringContent response

                    let uri = Uri body
                    let! downloaded = downloadContentBlockWithSas uri
                    return uri, downloaded
                }

            let! firstDownloadUri, firstDownloadedBlock = downloadBlock firstRepositoryId firstCorrelationId firstReferenceId firstFileVersion firstManifest

            let! secondDownloadUri, secondDownloadedBlock =
                downloadBlock secondRepositoryId secondCorrelationId secondReferenceId secondFileVersion secondManifest

            let firstDownloadPlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri firstDownloadUri None
            let secondDownloadPlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri secondDownloadUri None

            Assert.That(firstDownloadPlacement.ObjectKey, Is.EqualTo(firstPlacement.ObjectKey))
            Assert.That(secondDownloadPlacement.ObjectKey, Is.EqualTo(firstPlacement.ObjectKey))
            Assert.That(secondDownloadPlacement.StorageAccountName, Is.EqualTo(firstPlacement.StorageAccountName))
            Assert.That(secondDownloadPlacement.StorageContainerName, Is.EqualTo(firstPlacement.StorageContainerName))
            Assert.That(Convert.ToHexString(firstDownloadedBlock), Is.EqualTo(Convert.ToHexString(block.Payload)))
            Assert.That(Convert.ToHexString(secondDownloadedBlock), Is.EqualTo(Convert.ToHexString(block.Payload)))

            let oldRepositoryScopedPool = StoragePoolRouting.repositoryDedupeStoragePoolId (Guid.Parse secondRepositoryId)

            Assert.That(oldRepositoryScopedPool, Is.Not.EqualTo(sharedStoragePoolId))
            Assert.That(candidate.StoragePoolId, Is.Not.EqualTo(oldRepositoryScopedPool))

            let wrongPoolDownload = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters wrongPoolDownload secondRepositoryId secondCorrelationId
            applyContentBlockDownloadProof wrongPoolDownload secondReferenceId secondFileVersion
            wrongPoolDownload.ContentBlockAddress <- block.Address
            wrongPoolDownload.StoragePoolId <- oldRepositoryScopedPool
            wrongPoolDownload.ManifestAddress <- secondManifest.ManifestAddress

            let! wrongPoolResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent wrongPoolDownload)
            let! wrongPoolBody = wrongPoolResponse.Content.ReadAsStringAsync()

            Assert.That(wrongPoolResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), wrongPoolBody)
            Assert.That(wrongPoolBody, Does.Contain("observable reference-root manifest plan"))
            Assert.That(wrongPoolBody, Does.Not.Contain(firstPlacement.ObjectKey))

            writeReceipt
                "same-pool discovery through the Storage routes"
                "a second repository discovered the first repository's saved block in the shared storage pool, claimed its range and finalized without uploading it; both downloads returned its bytes from one placement; a repository-scoped pool was refused"
        }

    /// Verifies the large binary save lifecycle requires finalized manifest and downloads after route change scenario.
    [<Test>]
    member _.LargeBinarySaveLifecycleRequiresFinalizedManifestAndDownloadsAfterRouteChange() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let relativeDirectory = RelativePath $"storage-tests/large-binary-lifecycle/{sessionId:N}"
            let relativePath = RelativePath $"{relativeDirectory}/Flora.mp4"
            let authorizedScope = $"/{relativePath}"

            let payload =
                pseudoRandomBytes (
                    int ManifestEligibilityPolicy.Default.ThresholdBytes
                    + 4096
                )

            payload[0] <- 0x46uy
            payload[1] <- 0x4cuy
            payload[2] <- 0x4fuy
            payload[3] <- 0x52uy
            payload[4] <- 0x41uy

            let splitAt = payload.Length / 2
            let firstPayload = payload[0 .. splitAt - 1]
            let secondPayload = payload[splitAt..]
            let firstBlock = encodeBlock firstPayload
            let secondBlock = encodeBlock secondPayload

            let manifestForStart =
                manifestForBlocks
                    (StoragePoolId Constants.DefaultStoragePoolId)
                    payload
                    [|
                        firstBlock, 0L, int64 firstPayload.Length
                        secondBlock, int64 firstPayload.Length, int64 secondPayload.Length
                    |]

            let wholeFileVersion =
                FileVersion.CreateWithHashes
                    relativePath
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    true
                    (int64 payload.Length)

            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload wholeFileVersion

            let! startResult =
                startManifestUploadSession
                    repositoryId
                    correlationId
                    sessionId
                    authorizedScope
                    "start-large-binary-lifecycle"
                    manifestForStart
                    "sdk-large-binary-watch-save-lifecycle"

            let recordedPoolId = startResult.ReturnValue.Session.StoragePoolId

            Assert.That(recordedPoolId, Is.EqualTo(StoragePoolRouting.defaultStoragePoolId))

            let manifest =
                manifestForBlocks
                    recordedPoolId
                    payload
                    [|
                        firstBlock, 0L, int64 firstPayload.Length
                        secondBlock, int64 firstPayload.Length, int64 secondPayload.Length
                    |]

            let manifestFileVersion = manifestBackedFileVersion relativePath payload manifest
            let prematureChild = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId relativeDirectory manifestFileVersion
            let prematureRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ prematureChild ]

            let! prematureSaveBody = saveDirectoryVersionsBadRequest repositoryId [ prematureChild; prematureRoot ]
            Assert.That(prematureSaveBody, Does.Contain("manifest"))
            Assert.That(prematureSaveBody, Does.Contain("no finalized scoped ContentBlock metadata range exists"))

            let! _ =
                confirmUploadedBlock
                    repositoryId
                    correlationId
                    sessionId
                    authorizedScope
                    firstBlock
                    0L
                    (int64 firstPayload.Length)
                    "register-large-binary-0"
                    "confirm-large-binary-0"

            let! _ =
                confirmUploadedBlock
                    repositoryId
                    correlationId
                    sessionId
                    authorizedScope
                    secondBlock
                    (int64 firstPayload.Length)
                    (int64 secondPayload.Length)
                    "register-large-binary-1"
                    "confirm-large-binary-1"

            let! finalizeResult = finalizeManifestUpload repositoryId correlationId sessionId authorizedScope "finalize-large-binary-lifecycle" manifest
            Assert.That(finalizeResult.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))
            Assert.That(finalizeResult.ReturnValue.Session.StoragePoolId, Is.EqualTo(recordedPoolId))
            Assert.That(finalizeResult.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))

            let child = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId relativeDirectory manifestFileVersion
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ child ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            Assert.That(parentBranch.LatestSave.DirectoryId, Is.Not.EqualTo(root.DirectoryVersionId))

            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"LargeBinaryLifecycle{Guid.NewGuid():N}"
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = Guid.Parse repositoryId
                            StoragePoolId = manifest.StoragePoolId
                            ManifestAddress = manifest.ManifestAddress
                            DirectoryVersionId = child.DirectoryVersionId
                        })

            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(savedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(savedBranch.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
            Assert.That(savedBranch.LatestSave.Blake3Hash, Is.EqualTo(root.Blake3Hash))

            let wrongPoolDownload = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters wrongPoolDownload repositoryId correlationId
            applyContentBlockDownloadProof wrongPoolDownload savedBranch.LatestSave.ReferenceId manifestFileVersion
            wrongPoolDownload.ContentBlockAddress <- firstBlock.Address
            wrongPoolDownload.StoragePoolId <- StoragePoolRouting.repositoryDedupeStoragePoolId (Guid.Parse repositoryId)
            wrongPoolDownload.ManifestAddress <- manifest.ManifestAddress

            let! wrongPoolDownloadResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent wrongPoolDownload)
            let! wrongPoolDownloadBody = wrongPoolDownloadResponse.Content.ReadAsStringAsync()
            Assert.That(wrongPoolDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), wrongPoolDownloadBody)
            Assert.That(wrongPoolDownloadBody, Does.Contain("observable reference-root manifest plan"))

            let! downloadUri = getManifestFileDownloadUri repositoryId correlationId savedBranch.LatestSave.ReferenceId manifestFileVersion
            let! downloadedPayload = downloadFileWithSas downloadUri

            Assert.That(downloadedPayload.Length, Is.EqualTo(payload.Length))
            Assert.That(Convert.ToHexString(downloadedPayload), Is.EqualTo(Convert.ToHexString(payload)))

            let! repeatedSaveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId savedBranch root.DirectoryVersionId root.Sha256Hash
            let! repeatedSaveBody = repeatedSaveResponse.Content.ReadAsStringAsync()
            Assert.That(repeatedSaveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), repeatedSaveBody)

            let! repeatedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{savedBranch.BranchId}"
            Assert.That(repeatedBranch.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(manifestFileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.FileManifest))
            Assert.That(manifestFileVersion.ContentReference.Manifest, Is.EqualTo(Some manifest))
        }

    /// Verifies the confirm content block upload replays after staging cleanup for same operation ID scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadReplaysAfterStagingCleanupForSameOperationId() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 1uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-confirm-replay"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-confirm-replay"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-replayed-after-staging-delete"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! firstConfirm = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm
            Assert.That(firstConfirm.ReturnValue.WasIdempotentReplay, Is.False)

            let! replayConfirm = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm
            Assert.That(replayConfirm.ReturnValue.WasIdempotentReplay, Is.True)
            Assert.That(replayConfirm.ReturnValue.Session.ConfirmedBlockUploads.Length, Is.EqualTo(1))

            Assert.That(
                replayConfirm.ReturnValue.Session.ConfirmedBlockUploads[0]
                    .ContentBlockAddress,
                Is.EqualTo(block.Address)
            )
        }

    /// Verifies the confirm content block upload deletes final CAS when actor rejects after confirm race scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadDeletesFinalCasWhenActorRejectsAfterConfirmRace() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let acceptedPayload = pseudoRandomBytes 220000
            acceptedPayload[0] <- 9uy
            let acceptedBlock = encodeBlock acceptedPayload
            let manifest = manifestFor acceptedPayload acceptedBlock
            let racingPayload = pseudoRandomBytes (8 * 1024 * 1024)
            racingPayload[0] <- 10uy

            Guid
                .NewGuid()
                .ToByteArray()
                .CopyTo(racingPayload, 1)

            let racingBlock = encodeBlock racingPayload

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-actor-race"

            let! startResult = postUploadSessionDecision "/storage/startManifestUploadSession" start
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId acceptedPayload acceptedBlock

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-accepted"
            register.ContentBlockAddress <- acceptedBlock.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 acceptedPayload.Length
            register.ExpectedPayloadLength <- int64 acceptedBlock.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- acceptedBlock.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let acceptedUploadUri = Uri uploadUriBody
            let! acceptedUploadETag = uploadContentBlockWithSas acceptedBlock.Payload acceptedUploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-accepted"
            confirm.ContentBlockAddress <- acceptedBlock.Address
            confirm.Payload <- acceptedBlock.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri acceptedUploadUri (Some acceptedUploadETag)

            let! _ = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm

            let registerRacing = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters registerRacing repositoryId correlationId
            registerRacing.UploadSessionId <- sessionId
            registerRacing.AuthorizedScope <- exactUploadScope sessionId
            registerRacing.OperationId <- "register-racing"
            registerRacing.ContentBlockAddress <- racingBlock.Address
            registerRacing.LogicalOffset <- int64 acceptedPayload.Length
            registerRacing.LogicalLength <- int64 racingPayload.Length
            registerRacing.ExpectedPayloadLength <- int64 racingBlock.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" registerRacing

            let racingUploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters racingUploadUriParameters repositoryId correlationId
            racingUploadUriParameters.UploadSessionId <- sessionId
            racingUploadUriParameters.ContentBlockAddress <- racingBlock.Address
            racingUploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! racingUploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent racingUploadUriParameters)
            let! racingUploadUriBody = racingUploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(racingUploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), racingUploadUriBody)

            let racingUploadUri = Uri racingUploadUriBody
            let! racingUploadETag = uploadContentBlockWithSas racingBlock.Payload racingUploadUri
            let racingStagingPlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri racingUploadUri (Some racingUploadETag)

            let racingConfirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters racingConfirm repositoryId correlationId
            racingConfirm.UploadSessionId <- sessionId
            racingConfirm.AuthorizedScope <- exactUploadScope sessionId
            racingConfirm.OperationId <- "confirm-racing"
            racingConfirm.ContentBlockAddress <- racingBlock.Address
            racingConfirm.Payload <- racingBlock.Payload
            racingConfirm.StoragePlacement <- racingStagingPlacement

            use racingConfirmContent = createJsonContent racingConfirm
            let racingConfirmTask = Client.PostAsync("/storage/confirmContentBlockUpload", racingConfirmContent)

            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- exactUploadScope sessionId
            finalize.OperationId <- "finalize-during-confirm-race"
            finalize.Manifest <- manifest

            let! finalizeResult = postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
            Assert.That(finalizeResult.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))

            let! racingResponse = racingConfirmTask
            let! racingBody = racingResponse.Content.ReadAsStringAsync()
            Assert.That(racingResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), racingBody)

            Assert.That(
                (deserialize<GraceError> racingBody).Error,
                Is.AnyOf(
                    "UploadSession must be active before confirming a ContentBlock upload; current state is RetentionPending.",
                    "UploadSession is waiting for cleanup and cannot be changed by ConfirmBlockUploaded."
                )
            )

            let! finalBlockExists = finalContentBlockExistsByAddress racingUploadUri racingBlock.Address
            Assert.That(finalBlockExists, Is.False)
        }

    /// Verifies the confirm content block upload rejects terminal session before final CAS materialization scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadRejectsTerminalSessionBeforeFinalCasMaterialization() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let firstPayload = pseudoRandomBytes 220000
            firstPayload[0] <- 2uy
            let secondPayload = pseudoRandomBytes 220000
            secondPayload[0] <- 3uy

            Guid
                .NewGuid()
                .ToByteArray()
                .CopyTo(secondPayload, 1)

            let firstBlock = encodeBlock firstPayload
            let secondBlock = encodeBlock secondPayload
            let manifest = manifestFor firstPayload firstBlock

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-terminal-confirm"

            let! startResult = postUploadSessionDecision "/storage/startManifestUploadSession" start
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId firstPayload firstBlock

            /// Defines register block behavior for the surrounding tests used by the server integration storage scenario.
            let registerBlock index (block: ContentBlockFormat.EncodedContentBlock) logicalLength =
                task {
                    let register = Parameters.Storage.RegisterContentBlockUploadParameters()
                    setStorageParameters register repositoryId correlationId
                    register.UploadSessionId <- sessionId
                    register.AuthorizedScope <- exactUploadScope sessionId
                    register.OperationId <- $"register-terminal-confirm-{index}"
                    register.ContentBlockAddress <- block.Address
                    register.LogicalOffset <- 0L
                    register.LogicalLength <- int64 logicalLength
                    register.ExpectedPayloadLength <- int64 block.Payload.Length

                    let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register
                    return ()
                }

            do! registerBlock 0 firstBlock firstPayload.Length
            do! registerBlock 1 secondBlock secondPayload.Length

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- firstBlock.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! firstUploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! firstUploadUriBody = firstUploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(firstUploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstUploadUriBody)

            uploadUriParameters.ContentBlockAddress <- secondBlock.Address
            let! secondUploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! secondUploadUriBody = secondUploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(secondUploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), secondUploadUriBody)

            let firstUploadUri = Uri firstUploadUriBody
            let secondUploadUri = Uri secondUploadUriBody
            let! firstUploadETag = uploadContentBlockWithSas firstBlock.Payload firstUploadUri
            let! secondUploadETag = uploadContentBlockWithSas secondBlock.Payload secondUploadUri

            let confirmFirst = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirmFirst repositoryId correlationId
            confirmFirst.UploadSessionId <- sessionId
            confirmFirst.AuthorizedScope <- exactUploadScope sessionId
            confirmFirst.OperationId <- "confirm-terminal-first"
            confirmFirst.ContentBlockAddress <- firstBlock.Address
            confirmFirst.Payload <- firstBlock.Payload
            confirmFirst.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri firstUploadUri (Some firstUploadETag)

            let! _ = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirmFirst

            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- exactUploadScope sessionId
            finalize.OperationId <- "finalize-terminal-confirm"
            finalize.Manifest <- manifest

            let! finalizeResult = postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
            Assert.That(finalizeResult.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))

            let confirmSecond = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirmSecond repositoryId correlationId
            confirmSecond.UploadSessionId <- sessionId
            confirmSecond.AuthorizedScope <- exactUploadScope sessionId
            confirmSecond.OperationId <- "confirm-terminal-second"
            confirmSecond.ContentBlockAddress <- secondBlock.Address
            confirmSecond.Payload <- secondBlock.Payload
            confirmSecond.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri secondUploadUri (Some secondUploadETag)

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirmSecond
            Assert.That(body, Does.Contain("UploadSession must be active"))
            Assert.That(body, Does.Contain("RetentionPending"))

            let! finalSecondExists = finalContentBlockExistsByAddress secondUploadUri secondBlock.Address
            Assert.That(finalSecondExists, Is.False)
        }

    /// Verifies the confirm content block upload rejects payload length intent mismatch before final CAS materialization scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadRejectsPayloadLengthIntentMismatchBeforeFinalCasMaterialization() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 4uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-intent-mismatch"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-intent-mismatch"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length + 1L

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-intent-mismatch"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirm
            Assert.That(body, Does.Contain("payload length mismatch"))

            let! finalBlockExists = finalContentBlockExistsByAddress uploadUri block.Address
            Assert.That(finalBlockExists, Is.False)
        }

    /// Verifies the content block upload URI scopes staging key by repository scenario.
    [<Test>]
    member _.ContentBlockUploadUriScopesStagingKeyByRepository() =
        task {
            let firstRepositoryId = repositoryIds[0]
            let secondRepositoryId = repositoryIds[1]
            let firstCorrelationId = generateCorrelationId ()
            let secondCorrelationId = generateCorrelationId ()
            let sharedSessionId = Guid.NewGuid()
            let firstSessionId = sharedSessionId
            let secondSessionId = sharedSessionId
            let payload = pseudoRandomBytes 220000
            payload[0] <- 4uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            /// Defines start session behavior for the surrounding tests used by the server integration storage scenario.
            let startSession repositoryId correlationId sessionId =
                task {
                    let start = Parameters.Storage.StartManifestUploadSessionParameters()
                    setStorageParameters start repositoryId correlationId
                    start.UploadSessionId <- sessionId
                    start.AuthorizedScope <- exactUploadScope sessionId
                    start.FileContentHash <- manifest.FileContentHash
                    start.ExpectedSize <- manifest.Size
                    start.ChunkingSuiteId <- manifest.ChunkingSuiteId
                    start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
                    start.OperationId <- $"start-staging-scope-{repositoryId}"

                    let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start
                    return ()
                }

            /// Defines register block behavior for the surrounding tests used by the server integration storage scenario.
            let registerBlock repositoryId correlationId sessionId =
                task {
                    let register = Parameters.Storage.RegisterContentBlockUploadParameters()
                    setStorageParameters register repositoryId correlationId
                    register.UploadSessionId <- sessionId
                    register.AuthorizedScope <- exactUploadScope sessionId
                    register.OperationId <- $"register-staging-scope-{repositoryId}"
                    register.ContentBlockAddress <- block.Address
                    register.LogicalOffset <- 0L
                    register.LogicalLength <- int64 payload.Length
                    register.ExpectedPayloadLength <- int64 block.Payload.Length

                    let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register
                    return ()
                }

            /// Gets upload URI from the running test server.
            let getUploadUri repositoryId correlationId sessionId =
                task {
                    let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
                    setStorageParameters uploadUriParameters repositoryId correlationId
                    uploadUriParameters.UploadSessionId <- sessionId
                    uploadUriParameters.ContentBlockAddress <- block.Address
                    uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

                    let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
                    let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
                    Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)
                    return Uri uploadUriBody
                }

            do! startSession firstRepositoryId firstCorrelationId firstSessionId
            do! startSession secondRepositoryId secondCorrelationId secondSessionId
            do! registerBlock firstRepositoryId firstCorrelationId firstSessionId
            do! registerBlock secondRepositoryId secondCorrelationId secondSessionId

            let! firstUploadUri = getUploadUri firstRepositoryId firstCorrelationId firstSessionId
            let! secondUploadUri = getUploadUri secondRepositoryId secondCorrelationId secondSessionId

            Assert.That(firstUploadUri.AbsolutePath, Does.Contain($"/staging/repositories/{firstRepositoryId}/"))
            Assert.That(secondUploadUri.AbsolutePath, Does.Contain($"/staging/repositories/{secondRepositoryId}/"))
            Assert.That(firstUploadUri.AbsolutePath, Is.Not.EqualTo(secondUploadUri.AbsolutePath))
        }

    /// Verifies the confirm content block upload rejects final CAS encoding with different physical offsets scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadRejectsFinalCasEncodingWithDifferentPhysicalOffsets() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 5uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let stagedBlock = encodeBlockAt 0L payload
            let existingFinalBlock = encodeBlockAt 4096L payload
            let manifest = manifestFor payload stagedBlock

            Assert.That(existingFinalBlock.Address, Is.EqualTo(stagedBlock.Address))
            Assert.That(Convert.ToHexString(existingFinalBlock.Payload), Is.Not.EqualTo(Convert.ToHexString(stagedBlock.Payload)))

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-equivalent-final"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-equivalent-final"
            register.ContentBlockAddress <- stagedBlock.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 stagedBlock.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- stagedBlock.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas stagedBlock.Payload uploadUri
            do! uploadFinalContentBlockByAddress uploadUri stagedBlock.Address existingFinalBlock.Payload

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-equivalent-final"
            confirm.ContentBlockAddress <- stagedBlock.Address
            confirm.Payload <- stagedBlock.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirm
            Assert.That(body, Does.Contain("does not match the staged validated payload"))
        }

    /// Verifies the confirm content block upload rejects invalid final CAS blob instead of treating it as success scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadRejectsInvalidFinalCasBlobInsteadOfTreatingItAsSuccess() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 0uy
            Guid.NewGuid().ToByteArray().CopyTo(payload, 1)
            let block = encodeBlock payload
            let manifest = manifestFor payload block
            let invalidFinalPayload = pseudoRandomBytes block.Payload.Length
            invalidFinalPayload[0] <- invalidFinalPayload[0] ^^^ 0xffuy

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start-poisoned-final"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-poisoned-final"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody

            Assert.That(
                uploadUri.AbsolutePath,
                Does.Contain($"/staging/repositories/{repositoryId}/upload-sessions/{sessionId:N}/content-blocks/{block.Address}")
            )

            Assert.That(uploadUri.AbsolutePath, Does.Not.Contain($"/cas/content/{block.Address}"))

            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri
            do! uploadFinalContentBlockByAddress uploadUri block.Address invalidFinalPayload

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-poisoned-final"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirm
            Assert.That(body, Does.Contain("Existing final ContentBlock"))
            Assert.That(body, Does.Contain("invalid"))
        }

    /// Verifies the content block upload URI rejects retention pending session with retained intent scenario.
    [<Test>]
    member _.ContentBlockUploadUriRejectsRetentionPendingSessionWithRetainedIntent() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 7uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! startResult = postUploadSessionDecision "/storage/startManifestUploadSession" start
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId payload block

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas block.Payload uploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! _ = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm

            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- exactUploadScope sessionId
            finalize.OperationId <- "finalize"
            finalize.Manifest <- manifest

            let! finalizeResult = postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
            Assert.That(finalizeResult.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))
            Assert.That(finalizeResult.ReturnValue.Session.BlockUploadIntents, Is.Not.Empty)

            let! deniedResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! deniedBody = deniedResponse.Content.ReadAsStringAsync()

            Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), deniedBody)
            assertJsonContent deniedResponse
            Assert.That(deniedBody, Does.Contain("UploadSession must be active"))
            Assert.That(deniedBody, Does.Contain("RetentionPending"))
            Assert.That(deniedBody, Does.Not.Contain("cas/content/"))
        }

    /// No dedupe index item grows with the number of finalized manifests (#1175). Every manifest shares one block, so the
    /// shared block's block-window record and its chunk's posting are the items the singleton's growth would show in.
    [<Test>]
    member _.DedupeIndexItemsStayBoundedAsFinalizedManifestsAccumulate() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = repositoryIds[0]
            let tag = Guid.NewGuid().ToString("N")
            let sharedPayload = pseudoRandomBytes 4096
            let sharedBlock = encodeBlock sharedPayload
            let manifestCount = 12
            let manifestRecordSizes = ResizeArray<int>()
            let sharedBlockWindowSizes = ResizeArray<int>()
            let mutable lastSaved = None

            for index in 1..manifestCount do
                let correlationId = generateCorrelationId ()
                let sessionId = Guid.NewGuid()
                let scope = exactUploadScope sessionId
                let ownPayload = Encoding.UTF8.GetBytes $"dedupe-bound-{tag}-own-block-{index}"
                let ownBlock = encodeBlock ownPayload
                let payload = Array.append sharedPayload ownPayload

                let blocks =
                    [|
                        sharedBlock, 0L, int64 sharedPayload.Length
                        ownBlock, int64 sharedPayload.Length, int64 ownPayload.Length
                    |]

                let! start =
                    startManifestUploadSession
                        repositoryId
                        correlationId
                        sessionId
                        scope
                        $"start-dedupe-bound-{index}"
                        (manifestForBlocks (StoragePoolId Constants.DefaultStoragePoolId) payload blocks)
                        "sdk-dedupe-bound"

                let storagePoolId = start.ReturnValue.Session.StoragePoolId
                let manifest = manifestForBlocks storagePoolId payload blocks

                let! _ =
                    confirmUploadedBlock
                        repositoryId
                        correlationId
                        sessionId
                        scope
                        sharedBlock
                        0L
                        (int64 sharedPayload.Length)
                        "register-dedupe-bound-0"
                        "confirm-dedupe-bound-0"

                let! _ =
                    confirmUploadedBlock
                        repositoryId
                        correlationId
                        sessionId
                        scope
                        ownBlock
                        (int64 sharedPayload.Length)
                        (int64 ownPayload.Length)
                        "register-dedupe-bound-1"
                        "confirm-dedupe-bound-1"

                let! finalized = finalizeManifestUpload repositoryId correlationId sessionId scope $"finalize-dedupe-bound-{index}" manifest
                Assert.That(finalized.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))

                let! manifestRecordSize =
                    waitForPartitionItemSizeAsync
                        state
                        (DedupeIndex.manifestRecordKey storagePoolId (Guid.Parse repositoryId) manifest.ManifestAddress)
                        "manifest record"

                let! sharedBlockWindowSize =
                    waitForPartitionItemSizeAsync state (DedupeIndex.blockWindowsKey storagePoolId sharedBlock.Address) "block-window record"

                manifestRecordSizes.Add manifestRecordSize
                sharedBlockWindowSizes.Add sharedBlockWindowSize
                lastSaved <- Some(scope, payload, manifest)

            // Save the last manifest so the shared block's range is active and its chunk gets a posting.
            let scope, payload, manifest = lastSaved.Value
            let fileVersion = manifestBackedFileVersion (RelativePath scope) payload manifest
            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"DedupeBound{tag}"
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)

            let! discovery =
                discoverContentBlocksUntil repositoryIds[1] sharedBlock (fun result ->
                    result.CandidateContentBlocks
                    |> Array.exists (fun candidate -> candidate.ContentBlockAddress = sharedBlock.Address))

            Assert.That(
                discovery.ReturnValue.CandidateContentBlocks
                |> Array.exists (fun candidate -> candidate.ContentBlockAddress = sharedBlock.Address),
                Is.True,
                "Discovery finds the shared block from another repository in the same storage pool."
            )

            let sharedToken = DedupeIndex.protectedChunkToken manifest.StoragePoolId sharedBlock.Chunks[0].Address
            let! postingSize = waitForPartitionItemSizeAsync state (DedupeIndex.tokenPostingKey manifest.StoragePoolId sharedToken) "token posting"

            let! finalBlockWindowSize =
                waitForPartitionItemSizeAsync state (DedupeIndex.blockWindowsKey manifest.StoragePoolId sharedBlock.Address) "block-window record"

            TestContext.Out.WriteLine(
                $"MEASURE {manifestCount} manifests sharing one block: manifest records {Seq.min manifestRecordSizes}-{Seq.max manifestRecordSizes} B; "
                + $"shared block-window {sharedBlockWindowSizes[0]} B after the first, {sharedBlockWindowSizes[manifestCount - 1]} B after the last, {finalBlockWindowSize} B after Save; "
                + $"shared posting {postingSize} B"
            )

            Assert.That(Seq.max manifestRecordSizes, Is.LessThan(4096), "Each manifest record holds only its own manifest's blocks.")

            Assert.That(
                Seq.max manifestRecordSizes
                - Seq.min manifestRecordSizes,
                Is.LessThanOrEqualTo(16),
                "Manifest records do not grow."
            )

            Assert.That(
                sharedBlockWindowSizes[manifestCount - 1]
                - sharedBlockWindowSizes[0],
                Is.LessThanOrEqualTo(16),
                "The shared block-window record does not grow with the manifests that contain the block."
            )

            Assert.That(finalBlockWindowSize, Is.LessThan(4096))
            Assert.That(postingSize, Is.LessThan(4096))

            writeReceipt
                "bounded index items across finalized manifests"
                "every manifest record stayed under 4096 B and within 16 B of the others; the shared block-window record grew by at most 16 B across the manifests that contain its block; the block-window record after Save and the shared posting stayed under 4096 B"
        }

    /// Measures the Cosmos request units the dedupe index spends on one large finalization and one discovery of
    /// MaxDiscoveryKeyChunkAddresses key chunks (#1175). Orleans' Cosmos grain storage doesn't report request charges,
    /// so this test charges each index request again through its own Cosmos client, on scratch copies in the same
    /// partition (the same indexing policy):
    /// - A read is a point read of the stored item.
    /// - A grain activation that finds no record is a point read of an id that does not exist in the record's partition.
    /// - An insert is a create of a copy of the item under a scratch id; the create's charge is counted.
    /// - A replacement is a create of the copy in its before shape, as setup, then a replace with its after shape,
    ///   matching the ETag that create returned; only the replace's charge is counted.
    /// Not counted: the queries that find each item's id, the reads that copy it, setup creates, and the scratch deletes.
    /// Each scratch item is deleted by its exact generated id after its measurement, even when the measurement throws;
    /// nothing else is ever deleted. A scratch item already gone counts as deleted. A failed cleanup never hides the
    /// measurement's own failure, and fails the test, naming the scratch id and partition key, when the measurement passed.
    ///
    /// Which writes are inserts and which are replacements follows grain storage. Its WriteStateAsync creates the item
    /// when the grain state has no ETag, which is the case until the first write of a record that did not exist, and
    /// replaces it, matching the ETag, after that. Each record grain reads its persistent state once when it activates,
    /// and in this test every record starts missing, so each activation's read finds no item. So:
    /// - Finalize: one manifest record activation read that finds no item, then one manifest record create.
    /// - Upkeep, per block: one block-window record activation read that finds no item; one block-window record create,
    ///   with the block's chunk addresses and no windows, because no saved manifest has made its range active yet; then
    ///   two replaces once Save opens the window. The first stores the window unposted; the second stores it posted after
    ///   its posting is written.
    /// - Upkeep, per distinct key chunk: one posting activation read that finds no item, then one posting create, holding
    ///   one reference.
    /// With 256 blocks that is 1 activation miss awaited by Finalize and 512 during upkeep.
    /// The before and after shapes come from the stored item. The manifest record and posting creates use it as stored.
    /// The block-window create and the first replace's before shape use it with no windows; the first replace's after
    /// shape and the second's before shape use it with every window unposted; the second replace's after shape is the
    /// item as stored, which must have every window's Posted present, a JSON Boolean, and true, or the test fails.
    ///
    /// RUN PROCEDURE. Nothing runs this test today: it is Explicit, and `Validate` runs `validate.ps1 -Full` with no
    /// filter. It runs under the same Aspire test host as the rest of this class. Which sanctioned path may run it is
    /// still being decided for #1175. Once one is, the selection is, from the repository root:
    ///
    ///     dotnet build src/Grace.Server.Tests/Grace.Server.Tests.fsproj -c Release
    ///     dotnet test src/Grace.Server.Tests/Grace.Server.Tests.fsproj -c Release --no-build --filter "FullyQualifiedName=Grace.Server.Tests.StorageManifestUploadSessionRoutes.MeasureDedupeIndexRequestUnits" --logger "console;verbosity=detailed"
    ///
    /// Inputs: one file of N = MaxDiscoveryKeyChunkAddresses = 256 single-chunk blocks of 64 B each, finalized and saved
    /// under one scope in repository 0. Then one discovery from repository 1 with all 256 key chunks: 256 distinct
    /// protected tokens whose postings name 256 distinct blocks.
    ///
    /// Output: a Markdown table between the MEASURE-TABLE-BEGIN and MEASURE-TABLE-END lines, ready to paste. Each row is
    /// one kind of index request:
    /// - Requests: how many requests of that kind the operation makes.
    /// - Total RU, Max RU: the sum and the largest of their request charges.
    /// - Largest item or payload: for reads, the largest stored item read; for creates and replaces, the largest payload
    ///   sent, in UTF-8 bytes. A replace row's label also gives its largest before payload.
    /// - Asserted thresholds: the checks the row must pass.
    /// - Proposed budget: an advisory figure Scott has not confirmed.
    /// - Verdict: PASS or FAIL against the asserted thresholds, and "within" or "over" the budget.
    /// The table ends with the Finalize, upkeep, and discovery totals and the posting fan-out.
    ///
    /// Thresholds. The test fails only on an asserted threshold; budgets are printed, never asserted.
    /// - Item size: every index item must be under 2,097,152 B, the Cosmos item size limit.
    /// - Posting fan-out: every stored posting is read at `State.References` of its grain document. A missing or
    ///   mistyped array fails. Each posting must hold 1 to DedupeIndex.MaxPostingReferences (8) references, and exactly
    ///   one here, because each distinct token comes from one block.
    /// - RU per request: under 10,000 RU. This is a test threshold, not a Cosmos per-request limit. Cosmos documents
    ///   10,000 RU/s as a physical partition's throughput, and the test borrows that figure as a ceiling no single
    ///   request should approach.
    /// - Proposed budgets, print-only ("within" or "over"): at most 10 RU per point read, at most 20 RU per
    ///   block-window or posting write, and at most 200 RU for the one manifest write that Finalize awaits.
    ///
    /// Waits. Each Cosmos query and the delays between polls carry the poll's deadline token, and a check that answers
    /// after its deadline is a timeout:
    /// - The manifest record must be stored within 30 s.
    /// - Every posting must be stored within 120 s of Save; that 120 s includes the manifest wait.
    /// Discovery and the request-unit replay run after both waits and are outside those bounds. Each of their requests is
    /// bounded only by the test clients' own request timeouts.
    ///
    /// Charges are what the Cosmos endpoint this run connects to reports. Which RU target to measure against is still
    /// pending, and this test makes no claim that charges from one endpoint match another's.
    ///
    /// Modelling assumptions. The test charges a modelled sequence of writes; it does not observe the index's own writes:
    /// - Ordering: indexing finishes before Save, so each block-window record is written as one create and two replaces.
    ///   When Save comes first it is one create, with the window unposted, and one replace per block.
    /// - Fresh keys and successful operations: every record starts missing, and no write fails or retries.
    /// - Each activation miss reads a new id in the record's partition, which by then holds the record, rather than the
    ///   record's own id before it was written. Either read finds no item and returns no document.
    /// - The no-windows shape keeps the stored MetadataVersion, a later value than the real create wrote.
    /// - Each payload has a scratch id instead of the record's id and is compact JSON written by this test, so its bytes
    ///   can differ from what grain storage sent.
    [<Test; Explicit("Measurement: run only by selecting MeasureDedupeIndexRequestUnits.")>]
    member _.MeasureDedupeIndexRequestUnits() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let scope = exactUploadScope sessionId
            let tag = Guid.NewGuid().ToString("N")
            let blockCount = Parameters.Storage.MaxDiscoveryKeyChunkAddresses

            let blockPayloads = Array.init blockCount (fun index -> Encoding.UTF8.GetBytes $"dedupe-request-units-{tag}-block-{index:D4}")

            let encodedBlocks = blockPayloads |> Array.map encodeBlock
            let payload = Array.concat blockPayloads

            let offsets =
                blockPayloads
                |> Array.scan (fun offset bytes -> offset + int64 bytes.Length) 0L

            let blocks = Array.init blockCount (fun index -> encodedBlocks[index], offsets[index], int64 blockPayloads[index].Length)

            let! start =
                startManifestUploadSession
                    repositoryId
                    correlationId
                    sessionId
                    scope
                    $"start-dedupe-request-units-{tag}"
                    (manifestForBlocks (StoragePoolId Constants.DefaultStoragePoolId) payload blocks)
                    "sdk-dedupe-request-units"

            let storagePoolId = start.ReturnValue.Session.StoragePoolId
            let manifest = manifestForBlocks storagePoolId payload blocks

            for index in 0 .. blockCount - 1 do
                let block, offset, length = blocks[index]

                let! _ =
                    confirmUploadedBlock
                        repositoryId
                        correlationId
                        sessionId
                        scope
                        block
                        offset
                        length
                        $"register-dedupe-request-units-{index}"
                        $"confirm-dedupe-request-units-{index}"

                ()

            let! finalized = finalizeManifestUpload repositoryId correlationId sessionId scope $"finalize-dedupe-request-units-{tag}" manifest
            Assert.That(finalized.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))

            // Save the manifest so every block's range is active and each block's one chunk gets a posting.
            let fileVersion = manifestBackedFileVersion (RelativePath scope) payload manifest
            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"DedupeRequestUnits{tag}"
            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            // The posting budget counts from the moment Save's response arrives, by the monotonic clock.
            let saveReturnedAt = TimeProvider.System.GetTimestamp()
            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)

            let manifestKey = DedupeIndex.manifestRecordKey storagePoolId (Guid.Parse repositoryId) manifest.ManifestAddress

            let blockWindowKeys =
                encodedBlocks
                |> Array.map (fun block -> DedupeIndex.blockWindowsKey storagePoolId block.Address)

            let keyChunkAddresses =
                encodedBlocks
                |> Array.map (fun block -> block.Chunks[0].Address)

            let postingKeys =
                keyChunkAddresses
                |> Array.map (fun chunkAddress -> DedupeIndex.tokenPostingKey storagePoolId (DedupeIndex.protectedChunkToken storagePoolId chunkAddress))

            let! _ = waitForPartitionItemSizeAsync state manifestKey "manifest record"

            // Upkeep runs after Save returns. Every posting must be stored within 120 s of Save: the deadline counts from
            // Save, so the manifest wait above spends part of it. Its token cancels the queries and delays themselves, and
            // a check that answers after it is a timeout.
            let missingPostings = HashSet<string>(postingKeys)

            let! postingsStored =
                Measurement.DedupeIndexMeasurement.pollUntilWithinAsync
                    TimeProvider.System
                    saveReturnedAt
                    (TimeSpan.FromSeconds(120.0))
                    (fun cancellationToken ->
                        task {
                            for postingKey in Seq.toArray missingPostings do
                                let! sizes = partitionItemSizesAsync state postingKey cancellationToken

                                if sizes.Length = 1 then missingPostings.Remove postingKey |> ignore

                            return missingPostings.Count = 0
                        })

            Assert.That(postingsStored, Is.True, $"Every block's posting is stored within 120 seconds of Save; {missingPostings.Count} were not.")

            let! discoveryResponse = postDiscoveryAsync Client repositoryIds[1] keyChunkAddresses
            let! discoveryBody = discoveryResponse.Content.ReadAsStringAsync()
            Assert.That(discoveryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), discoveryBody)

            let discovery = deserialize<GraceReturnValue<Parameters.Storage.DiscoverContentBlocksResult>> discoveryBody

            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            /// Dedupe records use the complete grain key for both the scope and final component.
            let point (key: string) =
                let kind =
                    if key = manifestKey then
                        Grace.Actors.Constants.StateName.DedupeManifest
                    elif Array.contains key blockWindowKeys then
                        Grace.Actors.Constants.StateName.DedupeBlockWindows
                    else
                        Grace.Actors.Constants.StateName.DedupeTokenPosting

                PartitionKeyBuilder()
                    .Add(key)
                    .Add(kind)
                    .Add(key)
                    .Build()

            let itemIdAsync (partitionKey: string) =
                task {
                    use iterator =
                        container.GetItemQueryIterator<string>(
                            QueryDefinition("SELECT VALUE c.id FROM c WHERE c.PartitionKey = @scope")
                                .WithParameter("@scope", partitionKey)
                        )

                    let ids = ResizeArray<string>()

                    while iterator.HasMoreResults do
                        let! page = iterator.ReadNextAsync()
                        ids.AddRange page

                    Assert.That(ids, Has.Count.EqualTo(1), $"Expected one stored item in partition {partitionKey}.")
                    return ids[0]
                }

            /// One point read: its request charge, the item's stored bytes, and the item.
            let readChargeAsync (partitionKey: string) =
                task {
                    let! id = itemIdAsync partitionKey
                    use! response = container.ReadItemStreamAsync(id, point partitionKey)
                    Assert.That(response.IsSuccessStatusCode, Is.True, $"Point read of {partitionKey} returned {response.StatusCode}.")
                    use reader = new StreamReader(response.Content)
                    let! json = reader.ReadToEndAsync()

                    return
                        Measurement.DedupeIndexMeasurement.requireRequestCharge $"Point read of {partitionKey}" response.Headers,
                        int64 (Encoding.UTF8.GetByteCount json),
                        Nodes.JsonNode.Parse json
                }

            /// One grain activation that finds no record: a point read of an id that does not exist in the record's
            /// partition. Its request charge, 0 stored bytes, and no item. Nothing is written, so nothing is deleted.
            let missingChargeAsync (partitionKey: string) =
                task {
                    let missingId = $"activation-miss-{Guid.NewGuid():N}"
                    let! charge = Measurement.DedupeIndexMeasurement.missingPointReadChargeAsync container (point partitionKey) missingId
                    return charge, 0L, (null: Nodes.JsonNode)
                }

            /// The stored item in a partition, without Cosmos system properties, and its id. Setup; not charged.
            let storedItemAsync (partitionKey: string) =
                task {
                    let! id = itemIdAsync partitionKey
                    use! stored = container.ReadItemStreamAsync(id, point partitionKey)
                    Assert.That(stored.IsSuccessStatusCode, Is.True, $"Point read of {partitionKey} returned {stored.StatusCode}.")
                    let item = Nodes.JsonNode.Parse(stored.Content).AsObject()

                    for systemProperty in
                        [
                            "_rid"
                            "_self"
                            "_etag"
                            "_attachments"
                            "_ts"
                        ] do
                        item.Remove systemProperty |> ignore

                    return id, item
                }

            /// A copy of a stored item in `shape` under a scratch id, the JSON payload sent for it, and that payload's bytes.
            let scratchCopy (shape: string -> Nodes.JsonObject -> unit) (partitionKey: string) (item: Nodes.JsonObject) (scratchId: string) =
                let copy = item.DeepClone().AsObject()
                shape partitionKey copy
                copy["id"] <- Nodes.JsonValue.Create scratchId
                let payload = Encoding.UTF8.GetBytes(copy.ToJsonString())
                copy, payload, int64 payload.Length

            /// One insert, charged as a create of a scratch copy of the stored item in `shape`: the create's request
            /// charge, the bytes of the payload it sent, and the copy. The read that finds the item and the scratch delete
            /// are not charged; the shared helper deletes the exact scratch id even when the create throws.
            let createChargeAsync (shape: string -> Nodes.JsonObject -> unit) (partitionKey: string) =
                task {
                    let! id, item = storedItemAsync partitionKey
                    let scratchId = $"{id}-request-units-{Guid.NewGuid():N}"
                    let copy, payload, payloadBytes = scratchCopy shape partitionKey item scratchId
                    let! charge = Measurement.DedupeIndexMeasurement.createScratchChargeAsync container (point partitionKey) scratchId payload
                    return charge, payloadBytes, (copy :> Nodes.JsonNode)
                }

            /// One replacement, charged as a replace of a scratch item: a create of the stored item in the `before` shape,
            /// as setup, then a replace with the stored item in the `after` shape, matching the ETag that create returned.
            /// Returns the replace's request charge, the bytes of the `after` payload it sent, and that copy; adds the
            /// `before` payload's bytes to `beforeBytes`. The read that finds the item, the setup create, and the scratch
            /// delete are not charged; the shared helper deletes the exact scratch id even when either request throws.
            let replaceChargeAsync
                (beforeBytes: ResizeArray<int64>)
                (before: string -> Nodes.JsonObject -> unit)
                (after: string -> Nodes.JsonObject -> unit)
                (partitionKey: string)
                =
                task {
                    let! id, item = storedItemAsync partitionKey
                    let scratchId = $"{id}-request-units-{Guid.NewGuid():N}"
                    let _, beforePayload, beforePayloadBytes = scratchCopy before partitionKey item scratchId
                    let afterCopy, afterPayload, afterPayloadBytes = scratchCopy after partitionKey item scratchId
                    beforeBytes.Add beforePayloadBytes

                    let! charge =
                        Measurement.DedupeIndexMeasurement.replaceScratchChargeAsync container (point partitionKey) scratchId beforePayload afterPayload

                    return charge, afterPayloadBytes, (afterCopy :> Nodes.JsonNode)
                }

            /// The stored item as written.
            let asStored (_: string) (_: Nodes.JsonObject) = ()

            /// The block-window record's grain state, `State` in the stored item; its `Windows` array must be present.
            let blockWindowWindows (partitionKey: string) (item: Nodes.JsonObject) =
                match item["State"] with
                | :? Nodes.JsonObject as state ->
                    match state["Windows"] with
                    | :? Nodes.JsonArray as windows -> state, windows
                    | _ -> failwith $"The stored block-window record in {partitionKey} has no State.Windows array."
                | _ -> failwith $"The stored block-window record in {partitionKey} has no State object."

            /// The stored block-window record must have every window posted: it is the after shape of the replace that marks
            /// the window posted. A window whose Posted is missing, not a JSON Boolean, or false fails the test.
            let requirePosted (partitionKey: string) (windows: Nodes.JsonArray) =
                Assert.That(windows, Is.Not.Empty, $"The stored block-window record in {partitionKey} has the window Save opened.")

                for window in windows do
                    let posted =
                        match window with
                        | :? Nodes.JsonObject as window ->
                            match window["Posted"] with
                            | :? Nodes.JsonValue as value when value.GetValueKind() = Text.Json.JsonValueKind.True -> Ok()
                            | :? Nodes.JsonValue as value when value.GetValueKind() = Text.Json.JsonValueKind.False -> Error "false"
                            | null -> Error "missing"
                            | other -> Error $"a JSON {other.GetValueKind()}, not a Boolean"
                        | _ -> Error "on a window that is not a JSON object"

                    match posted with
                    | Ok () -> ()
                    | Error problem ->
                        Assert.Fail $"The stored block-window record in {partitionKey} has a window whose Posted is {problem}; every window must be posted."

            /// A block-window record as Finalize's upkeep first stores it: its chunk addresses and no windows, because no
            /// saved manifest has made its range active yet. Its MetadataVersion keeps the stored, later value.
            let indexedNoWindows (partitionKey: string) (item: Nodes.JsonObject) =
                let state, windows = blockWindowWindows partitionKey item
                requirePosted partitionKey windows
                state["Windows"] <- Nodes.JsonArray()

            /// A block-window record as Save's upkeep first stores it: the stored windows, not yet posted. The stored
            /// windows must be posted before they are copied unposted.
            let windowsUnposted (partitionKey: string) (item: Nodes.JsonObject) =
                let _, windows = blockWindowWindows partitionKey item
                requirePosted partitionKey windows

                for window in windows do
                    window.AsObject()["Posted"] <- Nodes.JsonValue.Create false

            /// Charges `request` once per partition key, in order: each charge, the largest item, and each item.
            let measureAsync (request: string -> Threading.Tasks.Task<float * int64 * Nodes.JsonNode>) (partitionKeys: string array) =
                task {
                    let charges = ResizeArray<float>()
                    let items = ResizeArray<Nodes.JsonNode>()
                    let mutable largest = 0L

                    for partitionKey in partitionKeys do
                        let! charge, bytes, item = request partitionKey
                        charges.Add charge
                        items.Add item
                        largest <- max largest bytes

                    return charges.ToArray(), largest, items.ToArray()
                }

            // Every record starts missing, so each record grain's activation read finds no item.
            let activationMisses = Measurement.DedupeIndexMeasurement.freshKeyActivationMisses blockWindowKeys.Length (Array.distinct postingKeys).Length

            // Finalize: the manifest grain's activation read, which finds no record yet, and its one awaited write.
            let! manifestMiss, manifestMissBytes, _ = measureAsync missingChargeAsync [| manifestKey |]
            let! manifestCreate, manifestCreateBytes, _ = measureAsync (createChargeAsync asStored) [| manifestKey |]

            // Upkeep after Finalize returns. Each block-window grain activates and finds no record, then its record is
            // created with no windows, replaced when Save opens its window, and replaced again once its posting is
            // written. Each posting grain activates and finds no record, then its posting is created once.
            let! blockWindowMiss, blockWindowMissBytes, _ = measureAsync missingChargeAsync blockWindowKeys
            let! blockWindowCreate, blockWindowCreateBytes, _ = measureAsync (createChargeAsync indexedNoWindows) blockWindowKeys
            let blockWindowOpenBefore = ResizeArray<int64>()
            let blockWindowPostedBefore = ResizeArray<int64>()

            let! blockWindowOpen, blockWindowOpenBytes, _ =
                measureAsync (replaceChargeAsync blockWindowOpenBefore indexedNoWindows windowsUnposted) blockWindowKeys

            let! blockWindowPosted, blockWindowPostedBytes, _ =
                measureAsync (replaceChargeAsync blockWindowPostedBefore windowsUnposted asStored) blockWindowKeys

            let! postingMiss, postingMissBytes, _ = measureAsync missingChargeAsync postingKeys
            let! postingCreate, postingCreateBytes, _ = measureAsync (createChargeAsync asStored) postingKeys

            Assert.That(manifestMiss.Length, Is.EqualTo activationMisses.Manifest, "One manifest record activation miss.")
            Assert.That(blockWindowMiss.Length, Is.EqualTo activationMisses.BlockWindows, "One activation miss per block-window record.")
            Assert.That(postingMiss.Length, Is.EqualTo activationMisses.Postings, "One activation miss per posting.")

            // Discovery: one posting read per distinct token, one block-window read per distinct block its postings name.
            let! postingRead, postingBytes, postings = measureAsync readChargeAsync postingKeys
            let! blockWindowRead, blockWindowBytes, _ = measureAsync readChargeAsync blockWindowKeys

            let itemLimit = 2L * 1024L * 1024L
            let requestLimit = 10000.0
            let hardLimit = "item < 2,097,152 B (Cosmos item limit); request < 10,000 RU (test threshold)"
            let failures = ResizeArray<string>()

            let row (operation: string) (multiplier: int) (charges: float array) (largest: int64) (budget: float) =
                let maxCharge = Array.max charges
                let passes = largest < itemLimit && maxCharge < requestLimit
                let withinBudget = if maxCharge <= budget then "within budget" else "over budget"
                let verdict = if passes then "PASS" else "FAIL"

                if not passes then failures.Add operation

                $"| {operation} | {multiplier * charges.Length} | {float multiplier * Array.sum charges:F2} | {maxCharge:F2} | {largest} | {hardLimit} | {budget:F0} RU per request | {verdict}, {withinBudget} |"

            let total (charges: float array) multiplier = float multiplier * Array.sum charges

            let upkeep =
                [
                    blockWindowMiss
                    blockWindowCreate
                    blockWindowOpen
                    blockWindowPosted
                    postingMiss
                    postingCreate
                ]

            let upkeepRequests = upkeep |> List.sumBy Array.length

            let upkeepCharge =
                upkeep
                |> List.sumBy (fun charges -> total charges 1)

            // Each distinct token comes from one block, so every posting must hold exactly one reference, read at
            // State.References. A posting that can't be read that way fails rather than counting as zero.
            let postingCheck =
                Measurement.DedupeIndexMeasurement.checkPostingReferences DedupeIndex.MaxPostingReferences (Some 1) (Array.zip postingKeys postings)

            let fanOutVerdict =
                match postingCheck with
                | Ok largest -> $"PASS, {largest} max"
                | Error problems ->
                    failures.Add "Posting fan-out"
                    let firstProblems = problems |> List.truncate 3 |> String.concat "; "
                    $"FAIL, {problems.Length} postings: {firstProblems}"

            let rows =
                [
                    "MEASURE-TABLE-BEGIN"
                    $"Dedupe index request units: one manifest of {blockCount} one-chunk blocks; discovery of {keyChunkAddresses.Length} key chunks from another repository; {discovery.ReturnValue.CandidateContentBlocks.Length} candidates."
                    ""
                    "| Operation | Requests | Total RU | Max RU per request | Largest item or payload (B) | Asserted thresholds | Proposed budget (print-only) | Verdict |"
                    "|---|---|---|---|---|---|---|---|"
                    row "Finalize: manifest record activation read, no record yet (awaited)" 1 manifestMiss manifestMissBytes 10.0
                    row "Finalize: manifest record create (awaited)" 1 manifestCreate manifestCreateBytes 200.0
                    row "Upkeep: block-window record activation read, no record yet" 1 blockWindowMiss blockWindowMissBytes 10.0
                    row "Upkeep: block-window record create, 1 per block (no windows yet)" 1 blockWindowCreate blockWindowCreateBytes 20.0
                    row
                        $"Upkeep: block-window record replace 1 of 2 per block, Save opens the window (no windows to unposted window; before payload up to {Seq.max blockWindowOpenBefore} B)"
                        1
                        blockWindowOpen
                        blockWindowOpenBytes
                        20.0
                    row
                        $"Upkeep: block-window record replace 2 of 2 per block, window marked posted (unposted to posted; before payload up to {Seq.max blockWindowPostedBefore} B)"
                        1
                        blockWindowPosted
                        blockWindowPostedBytes
                        20.0
                    row "Upkeep: posting activation read, no record yet" 1 postingMiss postingMissBytes 10.0
                    row "Upkeep: posting create, 1 per posting" 1 postingCreate postingCreateBytes 20.0
                    row "Discovery: posting point reads" 1 postingRead postingBytes 10.0
                    row "Discovery: block-window point reads" 1 blockWindowRead blockWindowBytes 10.0
                    $"| Total: Finalize, awaited | 2 | {total manifestMiss 1 + total manifestCreate 1:F2} | | | | | |"
                    $"| Total: upkeep, after Finalize and Save return | {upkeepRequests} | {upkeepCharge:F2} | | | | | |"
                    $"| Total: one discovery | {postingRead.Length + blockWindowRead.Length} | {total postingRead 1 + total blockWindowRead 1:F2} | | | | | |"
                    $"| Posting fan-out: references per posting | {postings.Length} postings | | | | 1 to {DedupeIndex.MaxPostingReferences} references at State.References; exactly 1 here | | {fanOutVerdict} |"
                    "MEASURE-TABLE-END"
                ]

            for line in rows do
                TestContext.Out.WriteLine line

            Assert.That(discovery.ReturnValue.CandidateContentBlocks, Is.Not.Empty, "Discovery finds the saved manifest's blocks.")
            Assert.That(failures, Is.Empty, "Every dedupe index request passes the asserted thresholds in the table.")

            match postingCheck with
            | Ok _ -> ()
            | Error problems -> Assert.Fail(String.concat Environment.NewLine problems)
        }

    /// Verifies the content block download URI rejects manifest finalized for different authorized scope scenario.
    [<Test>]
    member _.ContentBlockDownloadUriRejectsManifestFinalizedForDifferentAuthorizedScope() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let pathA = $"/download/path-a-{Guid.NewGuid():N}.bin"
            let pathB = $"/download/path-b-{Guid.NewGuid():N}.bin"
            let readerClaim = $"download-scope-reader-{Guid.NewGuid():N}"
            let payload = pseudoRandomBytes 220000
            payload[0] <- 8uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            do! upsertPathPermissionAsync Client repositoryId pathA [ (readerClaim, "Read") ]

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- pathB
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! startResult = postUploadSessionDecision "/storage/startManifestUploadSession" start
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId payload block

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- pathB
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- pathB

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)
            let! uploadETag = uploadContentBlockWithSas block.Payload (Uri uploadUriBody)

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- pathB
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri (Uri uploadUriBody) (Some uploadETag)

            let! _ = postUploadSessionDecision "/storage/confirmContentBlockUpload" confirm

            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- pathB
            finalize.OperationId <- "finalize"
            finalize.Manifest <- manifest

            finalize.BlockPayloads <-
                [|
                    { Address = block.Address; Payload = block.Payload }
                |]

            let! finalizeResult = postUploadSessionDecision "/storage/finalizeManifestUpload" finalize
            Assert.That(finalizeResult.ReturnValue.Session.FinalizedManifestAddress, Is.EqualTo(Some manifest.ManifestAddress))
            Assert.That(finalizeResult.ReturnValue.Session.AuthorizedScope, Is.EqualTo(pathB))

            let visibleFileVersion = manifestBackedFileVersion pathB payload manifest
            let! visibleReferenceId = createReachableReferenceForManifestFile repositoryId visibleFileVersion

            let downloadUriParameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters downloadUriParameters repositoryId correlationId
            applyContentBlockDownloadProof downloadUriParameters visibleReferenceId visibleFileVersion
            downloadUriParameters.AuthorizedScope <- pathA
            downloadUriParameters.ContentBlockAddress <- block.Address
            downloadUriParameters.StoragePoolId <- manifest.StoragePoolId
            downloadUriParameters.ManifestAddress <- manifest.ManifestAddress

            use pathAReader = createClientWithClaims [ readerClaim ]
            let! downloadUriResponse = pathAReader.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent downloadUriParameters)
            let! downloadUriBody = downloadUriResponse.Content.ReadAsStringAsync()
            Assert.That(downloadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), downloadUriBody)
            assertJsonContent downloadUriResponse
            Assert.That(downloadUriBody, Does.Contain("observable reference"))
            Assert.That(downloadUriBody, Does.Not.Contain("cas/content/"))

            // The manifest's own repository and scope still authorize the block, so the refusals above and below come
            // from the scope and repository, not from a missing record.
            let ownScopeParameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters ownScopeParameters repositoryId correlationId
            applyContentBlockDownloadProof ownScopeParameters visibleReferenceId visibleFileVersion
            ownScopeParameters.ContentBlockAddress <- block.Address
            ownScopeParameters.StoragePoolId <- manifest.StoragePoolId
            ownScopeParameters.ManifestAddress <- manifest.ManifestAddress

            let! ownScopeResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent ownScopeParameters)
            let! ownScopeBody = ownScopeResponse.Content.ReadAsStringAsync()
            Assert.That(ownScopeResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), ownScopeBody)

            let otherRepositoryParameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters otherRepositoryParameters repositoryIds[1] correlationId
            applyContentBlockDownloadProof otherRepositoryParameters visibleReferenceId visibleFileVersion
            otherRepositoryParameters.ContentBlockAddress <- block.Address
            otherRepositoryParameters.StoragePoolId <- manifest.StoragePoolId
            otherRepositoryParameters.ManifestAddress <- manifest.ManifestAddress

            let! otherRepositoryResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent otherRepositoryParameters)
            let! otherRepositoryBody = otherRepositoryResponse.Content.ReadAsStringAsync()
            Assert.That(otherRepositoryResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), otherRepositoryBody)
            Assert.That(otherRepositoryBody, Does.Contain("not found in an observable reference"))
            Assert.That(otherRepositoryBody, Does.Not.Contain("cas/content/"))

            writeReceipt
                "scoped download refusal"
                "a download under another authorized scope and one from another repository were refused without a content URI; the manifest's own repository and scope were answered 200"
        }

    /// Verifies the storage routes lock raw and JSON response contracts scenario.
    [<Test>]
    member _.StorageRoutesLockRawAndJsonResponseContracts() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let contentBlockAddress = ContentBlockAddress(ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"content-block-contract-{Guid.NewGuid():N}"))

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.ContentBlockAddress <- contentBlockAddress
            uploadUriParameters.AuthorizedScope <- "/"

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), uploadUriBody)
            assertJsonContent uploadUriResponse
            Assert.That(uploadUriBody, Does.Contain("UploadSessionId is required"))

            let downloadUriParameters = Parameters.Storage.GetContentBlockDownloadUriParameters()
            setStorageParameters downloadUriParameters repositoryId correlationId
            downloadUriParameters.ContentBlockAddress <- contentBlockAddress

            let! downloadUriResponse = Client.PostAsync("/storage/getContentBlockDownloadUri", createJsonContent downloadUriParameters)
            let! downloadUriBody = downloadUriResponse.Content.ReadAsStringAsync()
            Assert.That(downloadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), downloadUriBody)
            assertJsonContent downloadUriResponse
            Assert.That(downloadUriBody, Does.Contain("AuthorizedScope"))

            let! discoveryResponse =
                postDiscoveryAsync
                    Client
                    repositoryId
                    [|
                        $"chunk-contract-{Guid.NewGuid():N}"
                    |]

            let! discoveryBody = discoveryResponse.Content.ReadAsStringAsync()
            Assert.That(discoveryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), discoveryBody)
            assertJsonContent discoveryResponse

            use discoveryDocument = JsonDocument.Parse(discoveryBody)
            let discoveryRoot = discoveryDocument.RootElement
            let returnValue = requireJsonProperty "ReturnValue" discoveryRoot
            let policy = requireJsonProperty "Policy" returnValue

            Assert.That(
                (requireJsonProperty "IsAuthoritative" policy)
                    .GetBoolean(),
                Is.False
            )

            Assert.That(
                (requireJsonProperty "EmptyResponseMeansAbsent" policy)
                    .GetBoolean(),
                Is.False
            )

            let oversizedKeyChunks = Array.init (maxDiscoveryKeyChunkAddresses + 1) (fun index -> $"chunk-contract-{index}-{Guid.NewGuid():N}")

            let! badDiscoveryResponse = postDiscoveryAsync Client repositoryId oversizedKeyChunks
            let! badDiscoveryBody = badDiscoveryResponse.Content.ReadAsStringAsync()
            Assert.That(badDiscoveryResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), badDiscoveryBody)
            assertJsonContent badDiscoveryResponse

            use errorDocument = JsonDocument.Parse(badDiscoveryBody)

            Assert.That(
                (requireJsonProperty "Error" errorDocument.RootElement)
                    .GetString(),
                Does.Contain("KeyChunkAddresses")
            )

            Assert.That(
                (requireJsonProperty "CorrelationId" errorDocument.RootElement)
                    .GetString(),
                Is.Not.Empty
            )
        }

    /// Verifies the upload session mutations reject authorized scope mismatch scenario.
    [<Test>]
    member _.UploadSessionMutationsRejectAuthorizedScopeMismatch() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 2uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- "/allowed/file.bin"
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- "/other/file.bin"
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! body = postUploadSessionBadRequest "/storage/registerContentBlockUpload" register
            Assert.That(body, Does.Contain("AuthorizedScope must match"))
        }

    /// Verifies the claim reuse ranges rejects authorized scope mismatch before metadata lookup scenario.
    [<Test>]
    member _.ClaimReuseRangesRejectsAuthorizedScopeMismatchBeforeMetadataLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 3uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- "/allowed/file.bin"
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- sessionId
            claim.AuthorizedScope <- "/other/file.bin"
            claim.OperationId <- "claim"
            claim.DiscoveryOperationId <- "discovery"
            claim.Hints <- [| reuseHint 0 |]

            let! body = postUploadSessionBadRequest "/storage/claimReuseRanges" claim
            Assert.That(body, Does.Contain("AuthorizedScope must match"))
            Assert.That(body, Does.Not.Contain("Authoritative ContentBlockMetadata is absent"))
        }

    /// Verifies the claim reuse ranges rejects discovery operation mismatch before metadata lookup scenario.
    [<Test>]
    member _.ClaimReuseRangesRejectsDiscoveryOperationMismatchBeforeMetadataLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 4uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- exactUploadScope sessionId
            issue.OperationId <- "discovery-active"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- Array.empty

            let! _ = postUploadSessionDecision "/storage/issueDedupeDiscovery" issue

            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- sessionId
            claim.AuthorizedScope <- exactUploadScope sessionId
            claim.OperationId <- "claim"
            claim.DiscoveryOperationId <- "discovery-stale"
            claim.Hints <- [| reuseHint 1 |]

            let! body = postUploadSessionBadRequest "/storage/claimReuseRanges" claim
            Assert.That(body, Does.Contain("DiscoveryOperationId does not match"))
            Assert.That(body, Does.Not.Contain("Authoritative ContentBlockMetadata is absent"))
        }

    /// Verifies the issue dedupe discovery rejects oversized hint arrays before dispatch scenario.
    [<Test>]
    member _.IssueDedupeDiscoveryRejectsOversizedHintArraysBeforeDispatch() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- Guid.NewGuid()
            issue.AuthorizedScope <- "/"
            issue.OperationId <- "discovery"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- Array.init (Parameters.Storage.MaxReuseRangeClaims + 1) reuseHint

            let! body = postUploadSessionBadRequest "/storage/issueDedupeDiscovery" issue
            Assert.That(body, Does.Contain("IssueDedupeDiscovery Hints"))
            Assert.That(body, Does.Contain($"{Parameters.Storage.MaxReuseRangeClaims}"))
        }

    /// Verifies the issue dedupe discovery rejects missing session before dedupe index lookup scenario.
    [<Test>]
    member _.IssueDedupeDiscoveryRejectsMissingSessionBeforeDedupeIndexLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- Guid.NewGuid()
            issue.AuthorizedScope <- "/"
            issue.OperationId <- "discovery"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- [| reuseHint 0 |]

            let! body = postUploadSessionBadRequest "/storage/issueDedupeDiscovery" issue
            Assert.That(body, Does.Contain("UploadSession must be started"))
            Assert.That(body, Does.Not.Contain("server discovery candidates"))
        }

    /// Verifies the issue dedupe discovery rejects hints not backed by server discovery scenario.
    [<Test>]
    member _.IssueDedupeDiscoveryRejectsHintsNotBackedByServerDiscovery() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 5uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- exactUploadScope sessionId
            issue.OperationId <- "discovery"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.KeyChunkAddresses <- [| (decodedChunkAddresses block)[0] |]
            issue.Hints <- [| reuseHint 0 |]

            let! body = postUploadSessionBadRequest "/storage/issueDedupeDiscovery" issue
            Assert.That(body, Does.Contain("server discovery candidates"))
            Assert.That(body, Does.Not.Contain("Dedupe discovery issued"))
        }

    /// Verifies the issue dedupe discovery normalizes null hint array to empty snapshot scenario.
    [<Test>]
    member _.IssueDedupeDiscoveryNormalizesNullHintArrayToEmptySnapshot() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 6uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- exactUploadScope sessionId
            issue.OperationId <- "discovery"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- null

            let! result = postUploadSessionDecision "/storage/issueDedupeDiscovery" issue
            Assert.That(result.ReturnValue.Session.DedupeDiscovery, Is.Not.EqualTo(None))
            Assert.That(result.ReturnValue.Session.DedupeDiscovery.Value.Hints, Is.Empty)
        }

    /// Verifies the claim reuse ranges treats null hint array as empty before metadata lookup scenario.
    [<Test>]
    member _.ClaimReuseRangesTreatsNullHintArrayAsEmptyBeforeMetadataLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 7uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- exactUploadScope sessionId
            issue.OperationId <- "discovery-active"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- Array.empty

            let! _ = postUploadSessionDecision "/storage/issueDedupeDiscovery" issue

            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- sessionId
            claim.AuthorizedScope <- exactUploadScope sessionId
            claim.OperationId <- "claim"
            claim.DiscoveryOperationId <- "discovery-active"
            claim.Hints <- null

            let! body = postUploadSessionBadRequest "/storage/claimReuseRanges" claim
            Assert.That(body, Does.Contain("At least one reuse range claim is required"))
            Assert.That(body, Does.Not.Contain("Authoritative ContentBlockMetadata is absent"))
        }

    /// Verifies the claim reuse ranges rejects wrong storage pool before metadata lookup scenario.
    [<Test>]
    member _.ClaimReuseRangesRejectsWrongStoragePoolBeforeMetadataLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 9uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-dedupe-discovery-claim-test"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let issue = Parameters.Storage.IssueDedupeDiscoveryParameters()
            setStorageParameters issue repositoryId correlationId
            issue.UploadSessionId <- sessionId
            issue.AuthorizedScope <- exactUploadScope sessionId
            issue.OperationId <- "discovery-active"

            issue.ExpiresAt <-
                getCurrentInstant()
                    .Plus(NodaTime.Duration.FromMinutes 5L)

            issue.MinimumReuseRunLength <- Parameters.Storage.MinimumAcceptedReuseRunLength
            issue.Hints <- Array.empty

            let! _ = postUploadSessionDecision "/storage/issueDedupeDiscovery" issue

            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- sessionId
            claim.AuthorizedScope <- exactUploadScope sessionId
            claim.OperationId <- "claim"
            claim.DiscoveryOperationId <- "discovery-active"
            claim.Hints <- [| reuseHint 2 |]

            let! body = postUploadSessionBadRequest "/storage/claimReuseRanges" claim
            Assert.That(body, Does.Contain("upload session repository storage pool"))
            Assert.That(body, Does.Not.Contain("Authoritative ContentBlockMetadata is absent"))
        }

    /// Verifies the claim reuse ranges rejects oversized hint arrays before metadata lookup scenario.
    [<Test>]
    member _.ClaimReuseRangesRejectsOversizedHintArraysBeforeMetadataLookup() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()

            let claim = Parameters.Storage.ClaimReuseRangesParameters()
            setStorageParameters claim repositoryId correlationId
            claim.UploadSessionId <- Guid.NewGuid()
            claim.AuthorizedScope <- "/"
            claim.OperationId <- "claim"
            claim.DiscoveryOperationId <- "discovery"
            claim.Hints <- Array.init (Parameters.Storage.MaxReuseRangeClaims + 1) reuseHint

            let! body = postUploadSessionBadRequest "/storage/claimReuseRanges" claim
            Assert.That(body, Does.Contain("ClaimReuseRanges Hints"))
            Assert.That(body, Does.Contain($"{Parameters.Storage.MaxReuseRangeClaims}"))
            Assert.That(body, Does.Not.Contain("Authoritative ContentBlockMetadata is absent"))
        }

    /// Verifies the confirm content block upload returns bad request when staged block blob is missing scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadReturnsBadRequestWhenStagedBlockBlobIsMissing() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 1uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload

            confirm.StoragePlacement <- StoragePlacementTestHelpers.contentBlockPlacementFromUri (Uri uploadUriBody) (Some "etag-missing-block")

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirm
            Assert.That(body, Does.Contain("could not be read from object storage"))
        }

    /// Verifies the confirm content block upload returns bad request when staged block blob is corrupt scenario.
    [<Test>]
    member _.ConfirmContentBlockUploadReturnsBadRequestWhenStagedBlockBlobIsCorrupt() =
        task {
            let repositoryId = repositoryIds[0]
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- 2uy
            let block = encodeBlock payload
            let manifest = manifestFor payload block
            let corruptPayload = Array.copy block.Payload
            corruptPayload[0] <- corruptPayload[0] ^^^ 0xffuy

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
            start.OperationId <- "start"

            let! _ = postUploadSessionDecision "/storage/startManifestUploadSession" start

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecision "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = uploadUriResponse.Content.ReadAsStringAsync()
            Assert.That(uploadUriResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), uploadUriBody)

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSas corruptPayload uploadUri
            let stagingPlacement = StoragePlacementTestHelpers.contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- stagingPlacement

            let! body = postUploadSessionBadRequest "/storage/confirmContentBlockUpload" confirm
            Assert.That(body, Does.Contain("Payload must match the staged uploaded bytes"))

            let! stagingExists = contentBlockExistsAtPlacement uploadUri stagingPlacement
            Assert.That(stagingExists, Is.False)
        }

/// Prepares isolated Library repositories for one shared stopped-server window.
module LibraryRestartScenarios =
    /// Identifies the independently prepared content cases.
    type ContentScenario =
        | Expiry
        | PendingRecovery
        | AcceptedReplay

    /// Keeps each case's offline edits and verification tied to its captured persisted data.
    type Context = { PrepareWhileStoppedAsync: unit -> System.Threading.Tasks.Task<unit>; VerifyAfterRestartAsync: unit -> System.Threading.Tasks.Task<unit> }

    /// Prepares real uploads and acceptance state, then returns the selected restart checks.
    let prepareContentAsync repositoryId scenario =
        task {
            TestContext.Progress.WriteLine($"Preparing Library {scenario} restart scenario in repository {repositoryId}.")
            let correlationId = generateCorrelationId ()
            let operationId = Guid.NewGuid()
            let libraryPath = $"LibraryRestart{Guid.NewGuid():N}"
            let fileName = "restart.bin"
            let payload = pseudoRandomBytes 220000
            Guid.NewGuid().ToByteArray().CopyTo(payload, 0)
            let block = encodeBlock payload

            let getCatalog = Parameters.Library.GetLibraryCatalogParameters()
            getCatalog.OwnerId <- ownerId
            getCatalog.OrganizationId <- organizationId
            getCatalog.RepositoryId <- repositoryId
            getCatalog.CorrelationId <- correlationId
            use! catalogResponse = Client.PostAsync("/libraries/catalog/get", createJsonContent getCatalog)
            let! catalogBody = catalogResponse.Content.ReadAsStringAsync()
            Assert.That(catalogResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), catalogBody)

            let catalog =
                (deserialize<GraceReturnValue<LibraryCatalogDto>> catalogBody)
                    .ReturnValue

            let addLibrary = Parameters.Library.AddLibraryParameters()
            addLibrary.OwnerId <- ownerId
            addLibrary.OrganizationId <- organizationId
            addLibrary.RepositoryId <- repositoryId
            addLibrary.ExpectedVersion <- catalog.Version
            addLibrary.LibraryPath <- libraryPath
            addLibrary.OperationId <- Guid.NewGuid()
            addLibrary.CorrelationId <- correlationId
            use! addResponse = Client.PostAsync("/libraries/add", createJsonContent addLibrary)
            let! addBody = addResponse.Content.ReadAsStringAsync()
            Assert.That(addResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), addBody)

            let configuredCatalogResult =
                (deserialize<GraceReturnValue<LibraryCatalogChangeResultDto>> addBody)
                    .ReturnValue

            let configuredCatalog = configuredCatalogResult.LibraryCatalog

            use! addReplayResponse = Client.PostAsync("/libraries/add", createJsonContent addLibrary)
            let! addReplayBody = addReplayResponse.Content.ReadAsStringAsync()
            Assert.That(addReplayResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), addReplayBody)

            let addReplay =
                (deserialize<GraceReturnValue<LibraryCatalogChangeResultDto>> addReplayBody)
                    .ReturnValue

            Assert.That(addReplay, Is.EqualTo(configuredCatalogResult))

            let parent = { Kind = "root"; LibraryPath = Some libraryPath; ItemId = None }

            let prepare = Parameters.Library.PrepareLibraryContentParameters()
            prepare.OwnerId <- ownerId
            prepare.OrganizationId <- organizationId
            prepare.RepositoryId <- repositoryId
            prepare.OperationId <- operationId
            prepare.Blake3Hash <- BranchServerTestHelpers.blake3Hex payload
            prepare.Sha256Hash <- BranchServerTestHelpers.sha256Hex payload
            prepare.Size <- int64 payload.Length
            prepare.CorrelationId <- correlationId
            use! prepareResponse = Client.PostAsync("/libraries/content/prepare", createJsonContent prepare)
            let! prepareBody = prepareResponse.Content.ReadAsStringAsync()

            Assert.That(prepareResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /libraries/content/prepare")

            let prepared =
                (deserialize<GraceReturnValue<LibraryContentPreparationDto>> prepareBody)
                    .ReturnValue

            do! System.Threading.Tasks.Task.Delay 25
            use! prepareReplayResponse = Client.PostAsync("/libraries/content/prepare", createJsonContent prepare)
            let! prepareReplayBody = prepareReplayResponse.Content.ReadAsStringAsync()
            Assert.That(prepareReplayResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), prepareReplayBody)

            let preparedReplay =
                (deserialize<GraceReturnValue<LibraryContentPreparationDto>> prepareReplayBody)
                    .ReturnValue

            Assert.That(preparedReplay, Is.EqualTo(prepared))

            let authorizedScope = RelativePath prepared.AuthorizedScope
            let uploadSessionId = prepared.UploadSessionId
            let storagePoolId = prepared.StoragePoolId
            Assert.That(authorizedScope, Is.EqualTo(RelativePath $"Library/{uploadSessionId:D}"))
            TestContext.Progress.WriteLine($"Library upload session {uploadSessionId} in repository {repositoryId}.")

            let manifest = manifestForStoragePool storagePoolId payload block

            let! registered =
                confirmUploadedBlock
                    repositoryId
                    correlationId
                    uploadSessionId
                    authorizedScope
                    block
                    0L
                    (int64 payload.Length)
                    "library-restart-register"
                    "library-restart-confirm"

            Assert.That(registered.ReturnValue.Session.UploadSessionId, Is.EqualTo(uploadSessionId))
            Assert.That(registered.ReturnValue.Session.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.UploadingBlocks))

            let! finalized = finalizeManifestUpload repositoryId correlationId uploadSessionId authorizedScope "library-restart-finalize" manifest
            Assert.That(finalized.ReturnValue.Session.LibraryPreparation, Is.Not.EqualTo(None))
            Assert.That(finalized.ReturnValue.Session.FinalizedManifest, Is.EqualTo(Some manifest))

            let submit = Parameters.Library.SubmitLibraryChangeParameters()
            submit.OwnerId <- ownerId
            submit.OrganizationId <- organizationId
            submit.RepositoryId <- repositoryId
            submit.OperationId <- operationId
            submit.ChangeKind <- ChangeKind.CreateFile
            submit.ItemKind <- ItemKind.File
            submit.UploadSessionId <- Nullable prepared.UploadSessionId
            submit.DestinationParent <- Some parent
            submit.DestinationName <- fileName
            submit.CorrelationId <- correlationId

            /// Submits Library changes through HTTP and includes server logs on failure.
            let submitAsync (parameters: Parameters.Library.SubmitLibraryChangeParameters) =
                task {
                    use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()

                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /libraries/changes/submit")

                    return
                        (deserialize<GraceReturnValue<LibraryOperationReceiptDto>> body)
                            .ReturnValue
                }

            /// Reads the exact accepted revision and compares its downloaded bytes with the upload.
            let readAsync (receipt: LibraryOperationReceiptDto) (expectedPayload: byte array) =
                task {
                    let item = receipt.Change.Value.Item
                    let content = item.Content.Value
                    let prepareRead = Parameters.Library.PrepareLibraryContentReadParameters()
                    prepareRead.OwnerId <- ownerId
                    prepareRead.OrganizationId <- organizationId
                    prepareRead.RepositoryId <- repositoryId
                    prepareRead.ItemId <- item.ItemId
                    prepareRead.ContentVersionId <- content.ContentVersionId
                    prepareRead.ContentRevision <- item.ContentRevision.Value
                    prepareRead.CorrelationId <- correlationId
                    use! response = Client.PostAsync("/libraries/content/read", createJsonContent prepareRead)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

                    let descriptor =
                        (deserialize<GraceReturnValue<LibraryContentReadDto>> body)
                            .ReturnValue

                    use! download = Client.GetAsync(descriptor.DownloadPath)
                    let! bytes = download.Content.ReadAsByteArrayAsync()
                    Assert.That(download.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                    Assert.That(Convert.ToHexString(bytes), Is.EqualTo(Convert.ToHexString(expectedPayload)))
                    return descriptor
                }

            /// Prepares and finalizes a real Library upload for a distinct content operation.
            let prepareUploadedContent (contentOperationId: Guid) (contentPayload: byte array) =
                task {
                    let contentBlock = encodeBlock contentPayload
                    let prepareContent = Parameters.Library.PrepareLibraryContentParameters()
                    prepareContent.OwnerId <- ownerId
                    prepareContent.OrganizationId <- organizationId
                    prepareContent.RepositoryId <- repositoryId
                    prepareContent.OperationId <- contentOperationId
                    prepareContent.Blake3Hash <- BranchServerTestHelpers.blake3Hex contentPayload
                    prepareContent.Sha256Hash <- BranchServerTestHelpers.sha256Hex contentPayload
                    prepareContent.Size <- int64 contentPayload.Length
                    prepareContent.CorrelationId <- correlationId
                    use! prepareContentResponse = Client.PostAsync("/libraries/content/prepare", createJsonContent prepareContent)
                    let! prepareContentBody = prepareContentResponse.Content.ReadAsStringAsync()
                    Assert.That(prepareContentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), prepareContentBody)

                    let preparedContent =
                        (deserialize<GraceReturnValue<LibraryContentPreparationDto>> prepareContentBody)
                            .ReturnValue

                    let contentScope = RelativePath preparedContent.AuthorizedScope
                    let contentManifest = manifestForStoragePool preparedContent.StoragePoolId contentPayload contentBlock

                    let! _ =
                        confirmUploadedBlock
                            repositoryId
                            correlationId
                            preparedContent.UploadSessionId
                            contentScope
                            contentBlock
                            0L
                            (int64 contentPayload.Length)
                            $"library-{contentOperationId:N}-register"
                            $"library-{contentOperationId:N}-confirm"

                    let! finalizedContent =
                        finalizeManifestUpload
                            repositoryId
                            correlationId
                            preparedContent.UploadSessionId
                            contentScope
                            $"library-{contentOperationId:N}-finalize"
                            contentManifest

                    Assert.That(finalizedContent.ReturnValue.Session.FinalizedManifest, Is.EqualTo(Some contentManifest))
                    return preparedContent, contentManifest
                }

            let! firstReceipt = submitAsync submit
            Assert.That(firstReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
            let! firstDescriptor = readAsync firstReceipt payload

            use deniedClient = createClientWithUserId $"library-denied-{Guid.NewGuid():N}"
            use! deniedCatalogResponse = deniedClient.PostAsync("/libraries/add", createJsonContent addLibrary)
            let! deniedCatalogBody = deniedCatalogResponse.Content.ReadAsStringAsync()
            use! deniedSubmitResponse = deniedClient.PostAsync("/libraries/changes/submit", createJsonContent submit)
            let! deniedSubmitBody = deniedSubmitResponse.Content.ReadAsStringAsync()

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(deniedCatalogResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), deniedCatalogBody)
                    Assert.That(deniedCatalogBody, Does.Not.Contain(configuredCatalog.Version.ToString("D")))
                    Assert.That(deniedSubmitResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), deniedSubmitBody)
                    Assert.That(deniedSubmitBody, Does.Not.Contain(firstReceipt.Change.Value.Item.ItemId.ToString("D"))))
            )

            let state = HostState.Value

            match scenario with
            | Expiry ->
                /// Finish an upload but defer its first submit until after restart.
                let prepareCreate name =
                    task {
                        let operation = Guid.NewGuid()
                        let! preparation, _ = prepareUploadedContent operation (pseudoRandomBytes 220000)
                        let request = Parameters.Library.SubmitLibraryChangeParameters()
                        request.OwnerId <- ownerId
                        request.OrganizationId <- organizationId
                        request.RepositoryId <- repositoryId
                        request.OperationId <- operation
                        request.ChangeKind <- ChangeKind.CreateFile
                        request.ItemKind <- ItemKind.File
                        request.UploadSessionId <- Nullable preparation.UploadSessionId
                        request.DestinationParent <- Some parent
                        request.DestinationName <- name
                        request.CorrelationId <- correlationId
                        return request
                    }

                let! liveSubmit = prepareCreate "live.bin"
                let! expiredSubmit = prepareCreate "expired.bin"

                /// Age only persisted upload events while the server is stopped.
                let offline () =
                    task {
                        /// Rewrites the recorded upload instants without inventing an upload session.
                        let ageUpload (minutes: int64) uploadSessionId =
                            let shift = NodaTime.Duration.FromMinutes(minutes)

                            LibraryActorSnapshots.rewriteFrom<List<UploadSessionEvent>>
                                state
                                state.CosmosContainerName
                                "UploadSession"
                                (fun events ->
                                    events
                                    |> Seq.fold (fun current event -> UploadSessionDto.UpdateDto event current) UploadSessionDto.Default
                                    |> fun value -> value.UploadSessionId = uploadSessionId)
                                (fun events ->
                                    events
                                    |> Seq.map (fun event -> { event with Metadata = { event.Metadata with Timestamp = event.Metadata.Timestamp - shift } })
                                    |> List<UploadSessionEvent>)
                                $"UploadSession {uploadSessionId:D} preparation expiry"

                        let! _ = ageUpload 16L liveSubmit.UploadSessionId.Value
                        let! _ = ageUpload 61L prepared.UploadSessionId
                        let! _ = ageUpload 61L expiredSubmit.UploadSessionId.Value
                        return ()
                    }

                /// Submit beyond the old cutoff and replay both outcomes after expiry.
                let verify () =
                    task {
                        let! liveReceipt = submitAsync liveSubmit
                        let! expiredReceipt = submitAsync expiredSubmit
                        let! expiredReplay = submitAsync expiredSubmit
                        let! acceptedAfterExpiry = submitAsync submit

                        Assert.Multiple(
                            Action (fun () ->
                                Assert.That(liveReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted), $"At 16 minutes got {liveReceipt.ReasonCode}.")
                                Assert.That(expiredReceipt.Outcome, Is.EqualTo(OutcomeKind.Rejected))
                                Assert.That(expiredReceipt.ReasonCode, Is.EqualTo(Some RejectionReason.PreparedContentExpired))
                                Assert.That(expiredReplay, Is.EqualTo(expiredReceipt))
                                Assert.That(acceptedAfterExpiry, Is.EqualTo(firstReceipt)))
                        )

                    }

                return { PrepareWhileStoppedAsync = offline; VerifyAfterRestartAsync = verify }
            | PendingRecovery
            | AcceptedReplay ->
                let yPayload = pseudoRandomBytes 220000
                Guid.NewGuid().ToByteArray().CopyTo(yPayload, 0)
                let updateYOperationId = Guid.NewGuid()
                let! preparedY, manifestY = prepareUploadedContent updateYOperationId yPayload

                let updateY = Parameters.Library.SubmitLibraryChangeParameters()
                updateY.OwnerId <- ownerId
                updateY.OrganizationId <- organizationId
                updateY.RepositoryId <- repositoryId
                updateY.OperationId <- updateYOperationId
                updateY.ChangeKind <- ChangeKind.UpdateContent
                updateY.ItemKind <- ItemKind.File
                updateY.ItemId <- Nullable firstReceipt.Change.Value.Item.ItemId

                updateY.NamespacePrecondition <-
                    Some
                        {
                            ItemId = firstReceipt.Change.Value.Item.ItemId
                            ExpectedNamespaceVersion = firstReceipt.Change.Value.Item.Namespace.Value.NamespaceVersion
                        }

                updateY.ContentPrecondition <-
                    Some
                        {
                            ItemId = firstReceipt.Change.Value.Item.ItemId
                            ExpectedContentVersionId = firstReceipt.Change.Value.Item.Content.Value.ContentVersionId
                            ExpectedContentRevision = firstReceipt.Change.Value.Item.ContentRevision.Value
                        }

                updateY.UploadSessionId <- Nullable preparedY.UploadSessionId
                updateY.CorrelationId <- correlationId


                match scenario with
                | PendingRecovery ->
                    /// Submits the update and returns its HTTP status, giving up after a minute.
                    let submitStatus () =
                        task {
                            use cancellation = new Threading.CancellationTokenSource(TimeSpan.FromSeconds(60.0))
                            use content = createJsonContent updateY
                            use! response = Client.PostAsync("/libraries/changes/submit", content, cancellation.Token)
                            return response.StatusCode
                        }

                    // The first submit saves its decision, then fails. The second finishes everything except the final control
                    // write, which fails because control was rewritten after the actor read it.
                    let! reserved = LibraryActorSnapshots.withNextChangeOccupied state (Guid.Parse repositoryId) submitStatus
                    Assert.That(reserved, Is.EqualTo(HttpStatusCode.InternalServerError))

                    let! interrupted, rewrites = LibraryActorSnapshots.whileRewritingControl state (Guid.Parse repositoryId) updateYOperationId submitStatus

                    TestContext.Progress.WriteLine(
                        $"Library pending operation {updateYOperationId:D} submit=HTTP {int interrupted} after {rewrites} control rewrites"
                    )

                    Assert.That(interrupted, Is.EqualTo(HttpStatusCode.InternalServerError))

                    // The failed HTTP response has completed; no Library call may recover this repository before restart.

                    let! capturedControls = LibraryActorSnapshots.readFrom<LibraryControlDocument> state "grace-library-control" "Grace.Library.Control.v2"

                    let! capturedReceipts = LibraryActorSnapshots.readFrom<LibraryReceiptDocument> state "grace-library-receipts" "Grace.Library.Receipt.v2"

                    let! capturedCounters = LibraryActorSnapshots.read<RepositoryContentCounterDto> state "RepoContentCounter"
                    let! capturedWorkflows = LibraryActorSnapshots.read<ManifestContributionWorkflowDto> state "ManifestContributionWorkflow"

                    let capturedControl =
                        capturedControls
                        |> Array.find (fun control -> control.Catalog.RepositoryId = Guid.Parse repositoryId)

                    let capturedPendingRecord =
                        match capturedControl.Pending with
                        | Some (LibraryPendingDecision.ItemChange record) when record.Change.OperationId = updateYOperationId -> record
                        | _ -> invalidOp "Expected the interrupted Library item decision to remain pending."

                    let capturedReceipt =
                        capturedReceipts
                        |> Array.find (fun receipt -> receipt.OperationId = updateYOperationId)

                    let capturedCounter =
                        capturedCounters
                        |> Array.find (fun counter ->
                            counter.RepositoryId = Guid.Parse repositoryId
                            && counter.StoragePoolId = manifestY.StoragePoolId
                            && counter.ManifestAddress = manifestY.ManifestAddress)

                    let capturedWorkflow =
                        capturedWorkflows
                        |> Array.find (fun workflow ->
                            workflow.RepositoryId = Guid.Parse repositoryId
                            && workflow.StoragePoolId = manifestY.StoragePoolId
                            && workflow.ManifestAddress = manifestY.ManifestAddress)

                    let contentVersionY = Grace.Actors.LibraryDecision.contentVersionId manifestY.FileContentHash
                    let trackedOperationY = Grace.Actors.LibraryTransfer.counterOperationId updateYOperationId contentVersionY

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(capturedReceipt.RequestHash, Is.EqualTo(capturedPendingRecord.RequestHash))
                            Assert.That(capturedReceipt.Outcome, Is.EqualTo(LibraryOperationOutcome.AcceptedChange capturedPendingRecord.Cursor))
                            Assert.That(capturedCounter.Count, Is.EqualTo(1L))
                            Assert.That(capturedCounter.PendingTrackedAdd, Is.EqualTo(None))
                            Assert.That(capturedWorkflow.StartOperationId, Is.EqualTo(Some $"{trackedOperationY}:fanout"))
                            Assert.That(capturedWorkflow.CounterRevision, Is.EqualTo(capturedCounter.Revision))
                            Assert.That(capturedWorkflow.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed)))
                    )


                    let interveningOperationId = RepositoryContentCounterOperationId $"library-intervening:{Guid.NewGuid():N}"
                    let interveningMetadata = EventMetadata.New (generateCorrelationId ()) testUserId

                    let! interveningDecision =
                        LibraryActorSnapshots.addCounterReferenceThroughSilo
                            state
                            (Guid.Parse repositoryId)
                            manifestY.StoragePoolId
                            manifestY.ManifestAddress
                            interveningOperationId
                            interveningMetadata

                    match interveningDecision with
                    | Error error -> Assert.Fail($"The normal counter add failed: {error.Error}")
                    | Ok _ -> ()

                    // The interrupted submit's zero crossing hinted the storage meter, whose sweep releases that change from
                    // the counter on its own schedule. A storage read drains every pending change first, so the counter and
                    // meter snapshots captured below cannot move before the restart, and the meter shows recovery counts nothing again.
                    do!
                        AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                            task {
                                let meter = client.GetGrain<IRepositoryStorageMeterActor>(RepositoryStorageMeter.primaryKey (Guid.Parse repositoryId))
                                let! _ = meter.ReadRetainedManifestBytes(generateCorrelationId ())
                                return ()
                            })

                    let timeoutAt = DateTime.UtcNow.AddSeconds(30.0)
                    let mutable interveningCounter = None
                    let mutable settledMeter = None
                    let mutable repositoryCounters = Array.empty<RepositoryContentCounterDto>

                    while (interveningCounter.IsNone || settledMeter.IsNone)
                          && DateTime.UtcNow < timeoutAt do
                        let! counters = LibraryActorSnapshots.read<RepositoryContentCounterDto> state "RepoContentCounter"
                        let! meters = LibraryActorSnapshots.read<Grace.Types.Usage.RepositoryStorageMeterDto> state "RepoStorageMeter"

                        let currentCounters =
                            counters
                            |> Array.filter (fun counter -> counter.RepositoryId = Guid.Parse repositoryId)

                        repositoryCounters <- currentCounters

                        interveningCounter <-
                            currentCounters
                            |> Array.tryFind (fun counter ->
                                counter.StoragePoolId = manifestY.StoragePoolId
                                && counter.ManifestAddress = manifestY.ManifestAddress
                                && counter.Count = 2L
                                && counter.Revision > capturedCounter.Revision
                                && counter.PendingMeterChanges.IsEmpty)

                        // A release whose meter write failed is finished by the meter's retry timer; wait for that too.
                        settledMeter <-
                            meters
                            |> Array.tryFind (fun meter ->
                                meter.RepositoryId = Guid.Parse repositoryId
                                && meter.AppliedChanges.IsEmpty
                                && currentCounters
                                   |> Array.forall (fun counter -> counter.PendingMeterChanges.IsEmpty))

                        if interveningCounter.IsNone || settledMeter.IsNone then
                            do! System.Threading.Tasks.Task.Delay 25

                    let interveningCounter =
                        interveningCounter
                        |> Option.defaultWith (fun () ->
                            invalidOp "The normal Reference add did not advance the Library manifest counter, or the storage meter did not release its change.")

                    let settledMeter =
                        settledMeter
                        |> Option.defaultWith (fun () -> invalidOp "The storage meter did not settle every pending change for the Library repository.")

                    let retainedLogicalSize =
                        repositoryCounters
                        |> Array.filter (fun counter -> counter.Count > 0L)
                        |> Array.sumBy (fun counter -> counter.LogicalSize)

                    let! interveningWorkflows = LibraryActorSnapshots.read<ManifestContributionWorkflowDto> state "ManifestContributionWorkflow"

                    let interveningWorkflow =
                        interveningWorkflows
                        |> Array.find (fun workflow ->
                            workflow.RepositoryId = Guid.Parse repositoryId
                            && workflow.StoragePoolId = manifestY.StoragePoolId
                            && workflow.ManifestAddress = manifestY.ManifestAddress)

                    let! interveningControls = LibraryActorSnapshots.readFrom<LibraryControlDocument> state "grace-library-control" "Grace.Library.Control.v2"

                    let interveningControl =
                        interveningControls
                        |> Array.find (fun control -> control.Catalog.RepositoryId = Guid.Parse repositoryId)

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(interveningCounter.Count, Is.EqualTo(2L))
                            Assert.That(interveningCounter.Revision, Is.GreaterThan(capturedCounter.Revision))
                            Assert.That(interveningCounter.PendingTrackedAdd, Is.EqualTo(None))
                            Assert.That(interveningCounter.LastCompletedChange.Value.OperationId, Is.EqualTo(interveningOperationId))
                            Assert.That(interveningCounter.LastCompletedChange.Value.Operation, Is.EqualTo(RepositoryContentCounterChangeOperation.Added))
                            Assert.That(settledMeter.RetainedManifestBytes, Is.EqualTo(retainedLogicalSize))
                            Assert.That(interveningWorkflow, Is.EqualTo(capturedWorkflow))

                            match interveningControl.Pending with
                            | Some (LibraryPendingDecision.ItemChange record) -> Assert.That(record.Change.OperationId, Is.EqualTo(updateYOperationId))
                            | _ -> Assert.Fail("The original Library operation must remain pending until restart recovery."))
                    )


                    /// Recovers the saved decision without adding another counter reference or workflow.
                    let verify () =
                        task {
                            let! updateYReceipt = submitAsync updateY
                            let! updateYReplay = submitAsync updateY
                            let! recoveredCounters = LibraryActorSnapshots.read<RepositoryContentCounterDto> state "RepoContentCounter"
                            let! recoveredWorkflows = LibraryActorSnapshots.read<ManifestContributionWorkflowDto> state "ManifestContributionWorkflow"

                            let! recoveredControls =
                                LibraryActorSnapshots.readFrom<LibraryControlDocument> state "grace-library-control" "Grace.Library.Control.v2"

                            let! recoveredReceipts =
                                LibraryActorSnapshots.readFrom<LibraryReceiptDocument> state "grace-library-receipts" "Grace.Library.Receipt.v2"

                            let! recoveredMeters = LibraryActorSnapshots.read<Grace.Types.Usage.RepositoryStorageMeterDto> state "RepoStorageMeter"

                            let recoveredMeter =
                                recoveredMeters
                                |> Array.find (fun meter -> meter.RepositoryId = Guid.Parse repositoryId)

                            let recoveredCounter =
                                recoveredCounters
                                |> Array.find (fun counter ->
                                    counter.RepositoryId = Guid.Parse repositoryId
                                    && counter.StoragePoolId = manifestY.StoragePoolId
                                    && counter.ManifestAddress = manifestY.ManifestAddress)

                            let recoveredWorkflow =
                                recoveredWorkflows
                                |> Array.find (fun workflow ->
                                    workflow.RepositoryId = Guid.Parse repositoryId
                                    && workflow.StoragePoolId = manifestY.StoragePoolId
                                    && workflow.ManifestAddress = manifestY.ManifestAddress)

                            let recoveredControl =
                                recoveredControls
                                |> Array.find (fun control -> control.Catalog.RepositoryId = Guid.Parse repositoryId)

                            let recoveredReceipt =
                                recoveredReceipts
                                |> Array.find (fun receipt -> receipt.OperationId = updateYOperationId)

                            Assert.Multiple(
                                Action (fun () ->
                                    Assert.That(updateYReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                                    Assert.That(updateYReplay, Is.EqualTo(updateYReceipt))
                                    Assert.That(recoveredCounter, Is.EqualTo(interveningCounter))
                                    Assert.That(recoveredMeter, Is.EqualTo(settledMeter))
                                    Assert.That(recoveredWorkflow, Is.EqualTo(interveningWorkflow))
                                    Assert.That(recoveredControl.Pending, Is.EqualTo(None))
                                    Assert.That(recoveredReceipt, Is.EqualTo(capturedReceipt)))
                            )

                            let! yDescriptor = readAsync updateYReceipt yPayload

                            ()
                        }

                    return { PrepareWhileStoppedAsync = (fun () -> System.Threading.Tasks.Task.FromResult(())); VerifyAfterRestartAsync = verify }
                | AcceptedReplay ->
                    let! updateYReceipt = submitAsync updateY
                    Assert.That(updateYReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                    let! yDescriptor = readAsync updateYReceipt yPayload
                    // Match the original accepted-content snapshot using a real independent reference add.
                    let! added =
                        LibraryActorSnapshots.addCounterReferenceThroughSilo
                            state
                            (Guid.Parse repositoryId)
                            manifestY.StoragePoolId
                            manifestY.ManifestAddress
                            (RepositoryContentCounterOperationId $"library-intervening:{Guid.NewGuid():N}")
                            (EventMetadata.New (generateCorrelationId ()) testUserId)

                    match added with
                    | Error error -> Assert.Fail($"The normal counter add failed: {error.Error}")
                    | Ok _ -> ()

                    let updateXOperationId = Guid.NewGuid()
                    let! preparedXAgain, manifestXAgain = prepareUploadedContent updateXOperationId payload
                    Assert.That(manifestXAgain, Is.EqualTo(manifest))

                    let updateX = Parameters.Library.SubmitLibraryChangeParameters()
                    updateX.OwnerId <- ownerId
                    updateX.OrganizationId <- organizationId
                    updateX.RepositoryId <- repositoryId
                    updateX.OperationId <- updateXOperationId
                    updateX.ChangeKind <- ChangeKind.UpdateContent
                    updateX.ItemKind <- ItemKind.File
                    updateX.ItemId <- Nullable updateYReceipt.Change.Value.Item.ItemId

                    updateX.NamespacePrecondition <-
                        Some
                            {
                                ItemId = updateYReceipt.Change.Value.Item.ItemId
                                ExpectedNamespaceVersion = updateYReceipt.Change.Value.Item.Namespace.Value.NamespaceVersion
                            }

                    updateX.ContentPrecondition <-
                        Some
                            {
                                ItemId = updateYReceipt.Change.Value.Item.ItemId
                                ExpectedContentVersionId = updateYReceipt.Change.Value.Item.Content.Value.ContentVersionId
                                ExpectedContentRevision = updateYReceipt.Change.Value.Item.ContentRevision.Value
                            }

                    updateX.UploadSessionId <- Nullable preparedXAgain.UploadSessionId
                    updateX.CorrelationId <- correlationId
                    let! updateXReceipt = submitAsync updateX
                    let! secondXDescriptor = readAsync updateXReceipt payload

                    let rename = Parameters.Library.SubmitLibraryChangeParameters()
                    rename.OwnerId <- ownerId
                    rename.OrganizationId <- organizationId
                    rename.RepositoryId <- repositoryId
                    rename.OperationId <- Guid.NewGuid()
                    rename.ChangeKind <- ChangeKind.Rename
                    rename.ItemKind <- ItemKind.File
                    rename.ItemId <- Nullable updateXReceipt.Change.Value.Item.ItemId

                    rename.NamespacePrecondition <-
                        Some
                            {
                                ItemId = updateXReceipt.Change.Value.Item.ItemId
                                ExpectedNamespaceVersion = updateXReceipt.Change.Value.Item.Namespace.Value.NamespaceVersion
                            }

                    rename.DestinationName <- "renamed.bin"
                    rename.CorrelationId <- correlationId
                    let! renameReceipt = submitAsync rename
                    Assert.That(renameReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))

                    let delete = Parameters.Library.SubmitLibraryChangeParameters()
                    delete.OwnerId <- ownerId
                    delete.OrganizationId <- organizationId
                    delete.RepositoryId <- repositoryId
                    delete.OperationId <- Guid.NewGuid()
                    delete.ChangeKind <- ChangeKind.Delete
                    delete.ItemKind <- ItemKind.File
                    delete.ItemId <- Nullable renameReceipt.Change.Value.Item.ItemId

                    delete.NamespacePrecondition <-
                        Some
                            {
                                ItemId = renameReceipt.Change.Value.Item.ItemId
                                ExpectedNamespaceVersion = renameReceipt.Change.Value.Item.Namespace.Value.NamespaceVersion
                            }

                    delete.ContentPrecondition <-
                        Some
                            {
                                ItemId = renameReceipt.Change.Value.Item.ItemId
                                ExpectedContentVersionId = renameReceipt.Change.Value.Item.Content.Value.ContentVersionId
                                ExpectedContentRevision = renameReceipt.Change.Value.Item.ContentRevision.Value
                            }

                    delete.CorrelationId <- correlationId
                    let! deleteReceipt = submitAsync delete

                    let directoryName = "paged-directory"

                    let createDirectory = Parameters.Library.SubmitLibraryChangeParameters()
                    createDirectory.OwnerId <- ownerId
                    createDirectory.OrganizationId <- organizationId
                    createDirectory.RepositoryId <- repositoryId
                    createDirectory.OperationId <- Guid.NewGuid()
                    createDirectory.ChangeKind <- ChangeKind.CreateDirectory
                    createDirectory.ItemKind <- ItemKind.Directory

                    createDirectory.DestinationParent <- Some parent
                    createDirectory.DestinationName <- directoryName
                    createDirectory.CorrelationId <- correlationId
                    let! directoryReceipt = submitAsync createDirectory
                    let! historicalDescriptor = readAsync firstReceipt payload
                    let! historicalYDescriptor = readAsync updateYReceipt yPayload
                    let! historicalSecondXDescriptor = readAsync updateXReceipt payload

                    let bootstrap = Parameters.Library.StartLibraryBootstrapParameters()
                    bootstrap.OwnerId <- ownerId
                    bootstrap.OrganizationId <- organizationId
                    bootstrap.RepositoryId <- repositoryId
                    bootstrap.PageSize <- 1
                    bootstrap.CorrelationId <- correlationId
                    use! bootstrapResponse = Client.PostAsync("/libraries/bootstrap/start", createJsonContent bootstrap)
                    let! bootstrapBody = bootstrapResponse.Content.ReadAsStringAsync()

                    Assert.That(bootstrapResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /libraries/bootstrap/start")

                    let bootstrapPage =
                        (deserialize<GraceReturnValue<LibraryBootstrapPageDto>> bootstrapBody)
                            .ReturnValue

                    let continueBootstrap = Parameters.Library.ContinueLibraryBootstrapParameters()
                    continueBootstrap.OwnerId <- ownerId
                    continueBootstrap.OrganizationId <- organizationId
                    continueBootstrap.RepositoryId <- repositoryId
                    continueBootstrap.BootstrapId <- bootstrapPage.BootstrapId
                    continueBootstrap.PageToken <- bootstrapPage.NextPageToken.Value
                    continueBootstrap.PageSize <- 1
                    continueBootstrap.CorrelationId <- correlationId

                    /// Reuses the saved bootstrap token to verify stable continuation across restart.
                    let continueBootstrapAsync () =
                        task {
                            use! response = Client.PostAsync("/libraries/bootstrap/continue", createJsonContent continueBootstrap)
                            let! body = response.Content.ReadAsStringAsync()
                            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

                            return
                                (deserialize<GraceReturnValue<LibraryBootstrapPageDto>> body)
                                    .ReturnValue
                        }

                    let! secondBootstrapPage = continueBootstrapAsync ()

                    let statusParameters = Parameters.Library.GetLibraryStatusParameters()
                    statusParameters.OwnerId <- ownerId
                    statusParameters.OrganizationId <- organizationId
                    statusParameters.RepositoryId <- repositoryId
                    statusParameters.CorrelationId <- correlationId
                    use! statusResponse = Client.PostAsync("/libraries/status/get", createJsonContent statusParameters)
                    let! statusBody = statusResponse.Content.ReadAsStringAsync()
                    Assert.That(statusResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), statusBody)

                    let repositoryStatus =
                        (deserialize<GraceReturnValue<LibraryRepositoryStatusDto>> statusBody)
                            .ReturnValue

                    let state = HostState.Value
                    let! before = LibraryActorSnapshots.read<RepositoryContentCounterDto> state "RepoContentCounter"
                    let! workflowsBefore = LibraryActorSnapshots.read<ManifestContributionWorkflowDto> state "ManifestContributionWorkflow"

                    let! controlsBefore = LibraryActorSnapshots.readFrom<LibraryControlDocument> state "grace-library-control" "Grace.Library.Control.v2"

                    let! currentItemsBefore = LibraryActorSnapshots.readFrom<LibraryCurrentItemDocument> state "grace-library-current" "Grace.Library.Item.v2"

                    let! currentSlotsBefore = LibraryActorSnapshots.readFrom<LibraryCurrentSlotDocument> state "grace-library-current" "Grace.Library.Slot.v2"


                    let! baselineManifestsBefore =
                        LibraryActorSnapshots.readFrom<LibraryBaselineManifestDocument> state "grace-library-baselines" "Grace.Library.BaselineManifest.v2"

                    let controlBefore =
                        controlsBefore
                        |> Array.find (fun value -> value.Catalog.RepositoryId = Guid.Parse repositoryId)

                    let currentItemBefore =
                        currentItemsBefore
                        |> Array.find (fun value -> value.Item.ItemId = firstReceipt.Change.Value.Item.ItemId)


                    let baselineManifestBefore =
                        baselineManifestsBefore
                        |> Array.find (fun value -> value.BoundaryCursor = controlBefore.CommittedCursor)

                    let counterBefore: RepositoryContentCounterDto =
                        before
                        |> Array.find (fun (value: RepositoryContentCounterDto) ->
                            value.RepositoryId = Guid.Parse repositoryId
                            && value.ManifestAddress = manifest.ManifestAddress)

                    let counterYBefore: RepositoryContentCounterDto =
                        before
                        |> Array.find (fun (value: RepositoryContentCounterDto) ->
                            value.RepositoryId = Guid.Parse repositoryId
                            && value.ManifestAddress = manifestY.ManifestAddress)

                    let workflowsXBefore: ManifestContributionWorkflowDto array =
                        workflowsBefore
                        |> Array.filter (fun value ->
                            value.RepositoryId = Guid.Parse repositoryId
                            && value.StoragePoolId = manifest.StoragePoolId
                            && value.ManifestAddress = manifest.ManifestAddress)

                    let workflowYBefore: ManifestContributionWorkflowDto =
                        workflowsBefore
                        |> Array.find (fun value ->
                            value.RepositoryId = Guid.Parse repositoryId
                            && value.StoragePoolId = manifestY.StoragePoolId
                            && value.ManifestAddress = manifestY.ManifestAddress)

                    let expectedRanges =
                        manifest.Blocks
                        |> Seq.distinctBy (fun value -> value.Address)
                        |> Seq.map (fun value -> { StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = value.Address })
                        |> Seq.toArray

                    let expectedRangesY =
                        manifestY.Blocks
                        |> Seq.distinctBy (fun value -> value.Address)
                        |> Seq.map (fun value -> { StoragePoolId = manifestY.StoragePoolId; ContentBlockAddress = value.Address })
                        |> Seq.toArray


                    /// Replays receipts and bootstrap continuation and compares retained content and accounting state.
                    let verify () =
                        task {
                            let! replayedSecondBootstrapPage = continueBootstrapAsync ()
                            let! replayReceipt = submitAsync submit
                            let! replayDescriptor = readAsync replayReceipt payload
                            let! after = LibraryActorSnapshots.read<RepositoryContentCounterDto> state "RepoContentCounter"
                            let! workflowsAfter = LibraryActorSnapshots.read<ManifestContributionWorkflowDto> state "ManifestContributionWorkflow"

                            let! controlsAfter = LibraryActorSnapshots.readFrom<LibraryControlDocument> state "grace-library-control" "Grace.Library.Control.v2"


                            let controlAfter =
                                controlsAfter
                                |> Array.find (fun value -> value.Catalog.RepositoryId = Guid.Parse repositoryId)

                            let counterAfter: RepositoryContentCounterDto =
                                after
                                |> Array.find (fun (value: RepositoryContentCounterDto) ->
                                    value.RepositoryId = Guid.Parse repositoryId
                                    && value.ManifestAddress = manifest.ManifestAddress)

                            let counterYAfter: RepositoryContentCounterDto =
                                after
                                |> Array.find (fun (value: RepositoryContentCounterDto) ->
                                    value.RepositoryId = Guid.Parse repositoryId
                                    && value.ManifestAddress = manifestY.ManifestAddress)

                            let workflowsXAfter: ManifestContributionWorkflowDto array =
                                workflowsAfter
                                |> Array.filter (fun value ->
                                    value.RepositoryId = Guid.Parse repositoryId
                                    && value.StoragePoolId = manifest.StoragePoolId
                                    && value.ManifestAddress = manifest.ManifestAddress)

                            let workflowYAfter: ManifestContributionWorkflowDto =
                                workflowsAfter
                                |> Array.find (fun value ->
                                    value.RepositoryId = Guid.Parse repositoryId
                                    && value.StoragePoolId = manifestY.StoragePoolId
                                    && value.ManifestAddress = manifestY.ManifestAddress)

                            Assert.Multiple(
                                Action (fun () ->
                                    Assert.That(replayReceipt, Is.EqualTo(firstReceipt))
                                    Assert.That(replayDescriptor.Content, Is.EqualTo(firstDescriptor.Content))
                                    Assert.That(historicalDescriptor.Content, Is.EqualTo(firstDescriptor.Content))
                                    Assert.That(historicalYDescriptor.Content, Is.EqualTo(yDescriptor.Content))
                                    Assert.That(historicalSecondXDescriptor.Content, Is.EqualTo(secondXDescriptor.Content))
                                    Assert.That(updateXReceipt.Change.Value.Item.Content, Is.EqualTo(firstReceipt.Change.Value.Item.Content))
                                    Assert.That(updateYReceipt.Change.Value.Item.Content, Is.Not.EqualTo(firstReceipt.Change.Value.Item.Content))

                                    Assert.That(
                                        updateYReceipt.Change.Value.Item.ContentRevision,
                                        Is.Not.EqualTo(firstReceipt.Change.Value.Item.ContentRevision)
                                    )

                                    Assert.That(
                                        updateXReceipt.Change.Value.Item.ContentRevision,
                                        Is.Not.EqualTo(updateYReceipt.Change.Value.Item.ContentRevision)
                                    )

                                    Assert.That(renameReceipt.Change.Value.Item.Namespace.Value.Name, Is.EqualTo("renamed.bin"))
                                    Assert.That(renameReceipt.Change.Value.Item.ContentRevision, Is.EqualTo(updateXReceipt.Change.Value.Item.ContentRevision))
                                    Assert.That(deleteReceipt.Change.Value.Item.Tombstone.IsSome, Is.True)
                                    Assert.That(deleteReceipt.Change.Value.Item.Content, Is.EqualTo(None))
                                    Assert.That(directoryReceipt.Outcome, Is.EqualTo(OutcomeKind.Accepted))
                                    Assert.That(directoryReceipt.Change.Value.Item.ItemKind, Is.EqualTo(ItemKind.Directory))
                                    Assert.That(bootstrapPage.BoundaryCursor, Is.EqualTo(directoryReceipt.Change.Value.Item.LastChangeCursor))
                                    Assert.That(bootstrapPage.Items.Length, Is.EqualTo(1))
                                    Assert.That(bootstrapPage.NextPageToken.IsSome, Is.True)
                                    Assert.That(secondBootstrapPage.Items.Length, Is.EqualTo(1))
                                    Assert.That(secondBootstrapPage.NextPageToken, Is.EqualTo(None))
                                    Assert.That(replayedSecondBootstrapPage, Is.EqualTo(secondBootstrapPage))

                                    Assert.That(
                                        Array.append bootstrapPage.Items secondBootstrapPage.Items
                                        |> Array.map (fun value -> value.ItemId)
                                        |> Set.ofArray,
                                        Is.EqualTo(
                                            box (
                                                Set.ofList [ deleteReceipt.Change.Value.Item.ItemId
                                                             directoryReceipt.Change.Value.Item.ItemId ]
                                            )
                                        )
                                    )

                                    Assert.That(repositoryStatus.State, Is.EqualTo("ready"))
                                    Assert.That(controlBefore.CommittedCursor, Is.EqualTo(6L))
                                    Assert.That(controlBefore.Pending, Is.EqualTo(None))

                                    Assert.That(
                                        currentSlotsBefore
                                        |> Array.filter (fun value ->
                                            value.LastCursor > 0L
                                            && value.Slot.Parent.LibraryPath = Some libraryPath),
                                        Has.Length.EqualTo(3)
                                    )

                                    Assert.That(baselineManifestBefore.Catalog, Is.EqualTo(configuredCatalog))

                                    Assert.That(
                                        baselineManifestBefore.Shards
                                        |> Array.sumBy (fun value -> value.ItemCount),
                                        Is.EqualTo(2)
                                    )

                                    Assert.That(counterBefore.Count, Is.EqualTo(2L))
                                    Assert.That(counterBefore.PendingTrackedAdd, Is.EqualTo(None))
                                    Assert.That(counterYBefore.Count, Is.EqualTo(2L))
                                    Assert.That(counterYBefore.PendingTrackedAdd, Is.EqualTo(None))
                                    Assert.That(workflowsXBefore, Has.Length.EqualTo(1))

                                    Assert.That(
                                        workflowsXBefore
                                        |> Array.forall (fun value ->
                                            value.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                                            && value.Ranges = expectedRanges
                                            && (value.CompletedRanges
                                                |> Array.map (fun progress -> progress.Range)) = expectedRanges
                                            && value.CounterRevision = counterBefore.Revision
                                            && Array.isEmpty value.FailedRanges),
                                        Is.True
                                    )

                                    Assert.That(workflowYBefore.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
                                    Assert.That(workflowYBefore.Ranges = expectedRangesY, Is.True)

                                    Assert.That(
                                        (workflowYBefore.CompletedRanges
                                         |> Array.map (fun value -> value.Range)) =
                                            expectedRangesY,
                                        Is.True
                                    )

                                    Assert.That(workflowYBefore.FailedRanges, Is.Empty)
                                    Assert.That(counterAfter.Count, Is.EqualTo(counterBefore.Count))
                                    Assert.That(counterAfter.Revision, Is.EqualTo(counterBefore.Revision))
                                    Assert.That(counterAfter.PendingTrackedAdd, Is.EqualTo(None))
                                    Assert.That(counterYAfter, Is.EqualTo(counterYBefore))
                                    Assert.That(workflowsXAfter.Length, Is.EqualTo(workflowsXBefore.Length))

                                    Assert.That(
                                        workflowsXAfter
                                        |> Array.forall (fun value -> workflowsXBefore |> Array.contains value),
                                        Is.True
                                    )

                                    Assert.That(workflowYAfter, Is.EqualTo(workflowYBefore))
                                    Assert.That(controlAfter, Is.EqualTo(controlBefore)))
                            )

                        }

                    return { PrepareWhileStoppedAsync = (fun () -> System.Threading.Tasks.Task.FromResult(())); VerifyAfterRestartAsync = verify }
                | Expiry -> return invalidOp "Expiry was handled before content-update preparation."
        }

    /// Prepares an independent 201-change stream so its gap cannot change content-replay snapshots.
    let prepareVisibilityGapAsync repositoryId =
        task {
            TestContext.Progress.WriteLine($"Preparing Library visibility-gap restart scenario in repository {repositoryId}.")
            let state = HostState.Value
            let correlationId = generateCorrelationId ()
            let libraryPath = $"LibraryGap{Guid.NewGuid():N}"
            let getCatalog = Parameters.Library.GetLibraryCatalogParameters()
            getCatalog.OwnerId <- ownerId
            getCatalog.OrganizationId <- organizationId
            getCatalog.RepositoryId <- repositoryId
            getCatalog.CorrelationId <- correlationId
            use! catalogResponse = Client.PostAsync("/libraries/catalog/get", createJsonContent getCatalog)
            let! catalogBody = catalogResponse.Content.ReadAsStringAsync()
            Assert.That(catalogResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), catalogBody)

            let catalog =
                (deserialize<GraceReturnValue<LibraryCatalogDto>> catalogBody)
                    .ReturnValue

            let addLibrary = Parameters.Library.AddLibraryParameters()
            addLibrary.OwnerId <- ownerId
            addLibrary.OrganizationId <- organizationId
            addLibrary.RepositoryId <- repositoryId
            addLibrary.ExpectedVersion <- catalog.Version
            addLibrary.LibraryPath <- libraryPath
            addLibrary.OperationId <- Guid.NewGuid()
            addLibrary.CorrelationId <- correlationId
            use! addResponse = Client.PostAsync("/libraries/add", createJsonContent addLibrary)
            let! addBody = addResponse.Content.ReadAsStringAsync()
            Assert.That(addResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), addBody)

            let configuredCatalogResult =
                (deserialize<GraceReturnValue<LibraryCatalogChangeResultDto>> addBody)
                    .ReturnValue

            let configuredCatalog = configuredCatalogResult.LibraryCatalog

            use! addReplayResponse = Client.PostAsync("/libraries/add", createJsonContent addLibrary)
            let! addReplayBody = addReplayResponse.Content.ReadAsStringAsync()
            Assert.That(addReplayResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), addReplayBody)

            let addReplay =
                (deserialize<GraceReturnValue<LibraryCatalogChangeResultDto>> addReplayBody)
                    .ReturnValue

            Assert.That(addReplay, Is.EqualTo(configuredCatalogResult))

            let parent = { Kind = "root"; LibraryPath = Some libraryPath; ItemId = None }

            /// Creates real accepted directory changes and includes server diagnostics on HTTP failure.
            let submitAsync (parameters: Parameters.Library.SubmitLibraryChangeParameters) =
                task {
                    use! response = Client.PostAsync("/libraries/changes/submit", createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()

                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /libraries/changes/submit")

                    return
                        (deserialize<GraceReturnValue<LibraryOperationReceiptDto>> body)
                            .ReturnValue
                }

            let mutable cursor199 = String.Empty
            let mutable cursor200OperationId = Guid.Empty
            let mutable cursor201OperationId = Guid.Empty

            for cursor in 1L .. 201L do
                let name = $"page-gap-{cursor:D3}"
                let operationId = Guid.NewGuid()
                let createPagedDirectory = Parameters.Library.SubmitLibraryChangeParameters()
                createPagedDirectory.OwnerId <- ownerId
                createPagedDirectory.OrganizationId <- organizationId
                createPagedDirectory.RepositoryId <- repositoryId
                createPagedDirectory.OperationId <- operationId
                createPagedDirectory.ChangeKind <- ChangeKind.CreateDirectory
                createPagedDirectory.ItemKind <- ItemKind.Directory

                createPagedDirectory.DestinationParent <- Some parent
                createPagedDirectory.DestinationName <- name
                createPagedDirectory.CorrelationId <- generateCorrelationId ()
                let! receipt = submitAsync createPagedDirectory

                if cursor = 199L then cursor199 <- receipt.Change.Value.Item.LastChangeCursor
                elif cursor = 200L then cursor200OperationId <- operationId
                elif cursor = 201L then cursor201OperationId <- operationId

            let mutable retainedCursor200 = None

            /// Removes the real cursor-200 document only after observing the stopped server.
            let offline () =
                task {
                    let! retained =
                        LibraryActorSnapshots.takeFrom<LibraryAcceptedChangeRecord>
                            state
                            "grace-library-changes"
                            "Grace.Library.Change.v2"
                            (fun record ->
                                record.Cursor = 200L
                                && record.Change.OperationId = cursor200OperationId)
                            "Library accepted change cursor 200"

                    retainedCursor200 <- Some retained
                }

            /// Restores the missing document and asks again from the same cursor, which now returns the missing change.
            let verify () =
                task {
                    /// Reads after cursor 199; there is no continuation token, so a retry always starts from that cursor.
                    let getChanges () =
                        task {
                            let parameters = Parameters.Library.GetLibraryChangesParameters()
                            parameters.OwnerId <- ownerId
                            parameters.OrganizationId <- organizationId
                            parameters.RepositoryId <- repositoryId
                            parameters.AfterCursor <- cursor199
                            parameters.PageSize <- 10
                            parameters.CorrelationId <- generateCorrelationId ()
                            use! response = Client.PostAsync("/libraries/changes/get", createJsonContent parameters)
                            let! body = response.Content.ReadAsStringAsync()

                            if response.StatusCode <> HttpStatusCode.OK then
                                return Choice2Of2(InvalidOperationException($"Library change-page request failed with {response.StatusCode}: {body}") :> exn)
                            else
                                return
                                    Choice1Of2(
                                        (deserialize<GraceReturnValue<LibraryChangePageDto>> body)
                                            .ReturnValue
                                    )
                        }

                    let! initialGapResult =
                        task {
                            try
                                return! getChanges ()
                            with
                            | error -> return Choice2Of2 error
                        }

                    do!
                        LibraryActorSnapshots.restoreTo
                            state
                            "grace-library-changes"
                            (retainedCursor200
                             |> Option.defaultWith (fun () -> invalidOp "The cursor-200 change was not retained while stopped."))

                    let initialGapPage =
                        match initialGapResult with
                        | Choice1Of2 page -> page
                        | Choice2Of2 error -> raise error

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(initialGapPage.Changes, Is.Empty)
                            Assert.That(initialGapPage.LastCursor, Is.EqualTo(cursor199))
                            Assert.That(initialGapPage.HasMore, Is.True))
                    )

                    let! resumedGapResult = getChanges ()

                    let resumedGapPage =
                        match resumedGapResult with
                        | Choice1Of2 page -> page
                        | Choice2Of2 error -> raise error

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(
                                resumedGapPage.Changes
                                |> Array.map (fun change -> change.OperationId),
                                Is.EqualTo(
                                    box [| cursor200OperationId
                                           cursor201OperationId |]
                                )
                            )

                            Assert.That(resumedGapPage.HasMore, Is.False))
                    )
                }

            return { PrepareWhileStoppedAsync = offline; VerifyAfterRestartAsync = verify }
        }
