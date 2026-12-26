namespace Grace.Server.Tests

open System
open System.IO
open System.Net
open Azure.Storage.Blobs.Specialized
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ContentBlockMetadata
open Grace.Types.UploadSession
open NUnit.Framework

/// Calls the real Library and Storage HTTP routes the way a client does, for hosted Library tests.
module LibraryHttp =

    /// Requires the real HTTP success envelope while retaining its original bytes for operator replay.
    let post<'T> (path: string) (parameters: obj) =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            return
                (deserialize<GraceReturnValue<'T>> body)
                    .ReturnValue,
                body
        }

    /// Sets the explicit repository scope used by every Library operation.
    let inline scope repository (parameters: ^T) =
        (^T: (member set_OwnerId: string -> unit) (parameters, ownerId))
        (^T: (member set_OrganizationId: string -> unit) (parameters, organizationId))
        (^T: (member set_RepositoryId: string -> unit) (parameters, repository))

    /// Recovers the exact storage placement supplied in the server's upload URI.
    let placement (uri: Uri) etag : ContentBlockStoragePlacement =
        let segments =
            uri.AbsolutePath.Trim('/').Split('/')
            |> Array.map Uri.UnescapeDataString

        let pathStyle =
            uri.Host = "localhost"
            || (IPAddress.TryParse(uri.Host) |> fst)

        let account =
            uri.Fragment.TrimStart('#').Split('&')
            |> Array.tryPick (fun part ->
                let pair = part.Split('=', 2) in

                if pair.Length = 2 && pair[0] = "graceStorageAccount" then
                    Some(Uri.UnescapeDataString pair[1])
                else
                    None)
            |> Option.defaultWith (fun () -> if pathStyle then segments[0] else uri.Host.Split('.')[0])

        let index = if pathStyle && segments[0] = account then 1 else 0

        {
            StorageAccountName = account
            StorageContainerName = segments[index]
            ObjectKey = String.Join('/', segments |> Array.skip (index + 1))
            ETag = Some etag
        }

    /// Uploads real encoded bytes as the given (offset, length) blocks and finalizes their manifest through the ordinary
    /// Library and Storage routes. Returns the preparation and the finalized manifest.
    let prepareLayout repository operation (payload: byte array) (layout: (int64 * int) array) =
        task {
            let input = Parameters.Library.PrepareLibraryContentParameters()
            scope repository input
            input.OperationId <- operation
            input.Blake3Hash <- ContentAddress.computeBlake3Hex payload
            input.Sha256Hash <- Convert.ToHexStringLower(Security.Cryptography.SHA256.HashData payload)
            input.Size <- int64 payload.Length
            let! prepared, _ = post<LibraryContentPreparationDto> "/libraries/content/prepare" input
            let blocks = ResizeArray<ContentBlock>()
            let mutable index = 0

            while index < layout.Length do
                let offset, length = layout[index]

                let block =
                    match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = Array.sub payload (int offset) length } ] with
                    | Ok block -> block
                    | Error error -> failwithf "%A" error

                let register = Parameters.Storage.RegisterContentBlockUploadParameters()
                scope repository register
                register.UploadSessionId <- prepared.UploadSessionId
                register.AuthorizedScope <- prepared.AuthorizedScope
                register.OperationId <- string (Guid.NewGuid())
                register.ContentBlockAddress <- block.Address
                register.LogicalOffset <- offset
                register.LogicalLength <- int64 length
                register.ExpectedPayloadLength <- int64 block.Payload.Length
                let! _, _ = post<UploadSessionDecision> "/storage/registerContentBlockUpload" register
                let upload = Parameters.Storage.GetContentBlockUploadUriParameters()
                scope repository upload
                upload.UploadSessionId <- prepared.UploadSessionId
                upload.AuthorizedScope <- prepared.AuthorizedScope
                upload.ContentBlockAddress <- block.Address
                use! response = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent upload)
                let! uriText = response.Content.ReadAsStringAsync()
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), uriText)
                let uri = Uri uriText
                use stream = new MemoryStream(block.Payload, false)
                let! uploaded = BlockBlobClient(uri).UploadAsync(stream)
                let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
                scope repository confirm
                confirm.UploadSessionId <- prepared.UploadSessionId
                confirm.AuthorizedScope <- prepared.AuthorizedScope
                confirm.OperationId <- string (Guid.NewGuid())
                confirm.ContentBlockAddress <- block.Address
                confirm.Payload <- block.Payload
                confirm.StoragePlacement <- placement uri (uploaded.Value.ETag.ToString())
                let! _, _ = post<UploadSessionDecision> "/storage/confirmContentBlockUpload" confirm
                blocks.Add(ContentBlock.Create(block.Address, offset, int64 length))
                index <- index + 1

            let manifest = FileManifest.Create("", RabinChunking.SuiteName, input.Blake3Hash, int64 payload.Length, prepared.StoragePoolId, List.ofSeq blocks)
            let manifest = { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }
            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            scope repository finalize
            finalize.UploadSessionId <- prepared.UploadSessionId
            finalize.AuthorizedScope <- prepared.AuthorizedScope
            finalize.OperationId <- string (Guid.NewGuid())
            finalize.Manifest <- manifest
            let! _, _ = post<UploadSessionDecision> "/storage/finalizeManifestUpload" finalize
            return prepared, manifest
        }

    /// Uploads real encoded bytes as one block and finalizes their manifest through the ordinary Library and Storage
    /// routes, as an HTTP or SDK client that doesn't chunk does.
    let prepare repository operation (payload: byte array) =
        task {
            let! prepared, _ = prepareLayout repository operation payload [| 0L, payload.Length |]
            return prepared
        }

    /// Splits bytes the way the CLI does: one block per Rabin chunk.
    let rabinLayout (payload: byte array) =
        RabinChunking.chunkBytes payload
        |> Array.map (fun chunk -> chunk.Offset, chunk.Length)

/// #1177: identical Library bytes merge, and reuse the content already stored, whatever block layout each upload used.
[<Parallelizable(ParallelScope.Self)>]
module LibraryContentReuseServerTests =
    open System.Collections.Generic
    open System.Diagnostics
    open System.Net.Http
    open System.Text.Json
    open System.Threading
    open System.Threading.Tasks
    open Grace.Shared.Client.Configuration
    open Grace.Types.RepositoryContentCounter
    open Microsoft.AspNetCore.Builder
    open Microsoft.AspNetCore.Hosting
    open Microsoft.AspNetCore.Hosting.Server
    open Microsoft.AspNetCore.Hosting.Server.Features
    open Microsoft.Azure.Cosmos
    open Microsoft.Extensions.DependencyInjection

    /// Builds bytes larger than the largest Rabin chunk (128 KiB), so the CLI's layout always has more blocks than the
    /// one block an HTTP client sends.
    let private bytesFor (seed: int) =
        let bytes = Array.zeroCreate<byte> (300 * 1024)
        Random(seed).NextBytes bytes
        bytes

    /// Posts one request and requires an HTTP 200, for routes whose return value the tests don't read.
    let private requireOkAsync (path: string) (parameters: obj) =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    /// Creates an isolated repository with one empty Library named "Library", and grants the fixture principal
    /// repository administration so a CLI copy acting as that principal can use it.
    let private createRepositoryWithLibraryAsync () =
        task {
            let repositoryId = Guid.NewGuid()
            let repository = repositoryId.ToString("D")
            let create = Parameters.Repository.CreateRepositoryParameters()
            LibraryHttp.scope repository create
            create.RepositoryName <- $"LibraryReuse{repositoryId:N}"
            create.CorrelationId <- generateCorrelationId ()
            do! requireOkAsync "/repository/create" create

            let grant = Parameters.Access.GrantRoleParameters()
            LibraryHttp.scope repository grant
            grant.PrincipalType <- "User"
            grant.PrincipalId <- testUserId
            grant.ScopeKind <- "repo"
            grant.RoleId <- "RepositoryAdmin"
            grant.Source <- "test"
            grant.CorrelationId <- generateCorrelationId ()
            do! requireOkAsync "/authorize/grant-role" grant

            let catalog = Parameters.Library.GetLibraryCatalogParameters()
            LibraryHttp.scope repository catalog
            catalog.CorrelationId <- generateCorrelationId ()
            let! current, _ = LibraryHttp.post<LibraryCatalogDto> "/libraries/catalog/get" catalog
            let add = Parameters.Library.AddLibraryParameters()
            LibraryHttp.scope repository add
            add.ExpectedVersion <- current.Version
            add.LibraryPath <- "Library"
            add.OperationId <- Guid.NewGuid()
            add.CorrelationId <- generateCorrelationId ()
            let! added, _ = LibraryHttp.post<LibraryCatalogChangeResultDto> "/libraries/add" add
            Assert.That(added.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize added)
            return repositoryId
        }

    /// Uploads the bytes in the given layout and creates a file with them at the Library root, as an HTTP client would.
    /// Returns the receipt and the manifest the upload finalized.
    let private createFileAsync repository name (payload: byte array) layout =
        task {
            let operation = Guid.NewGuid()
            let! prepared, manifest = LibraryHttp.prepareLayout repository operation payload layout
            let create = Parameters.Library.SubmitLibraryChangeParameters()
            LibraryHttp.scope repository create
            create.OperationId <- operation
            create.ChangeKind <- ChangeKind.CreateFile
            create.ItemKind <- ItemKind.File
            create.UploadSessionId <- Nullable prepared.UploadSessionId
            create.DestinationParent <- Some { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }
            create.DestinationName <- name
            create.CorrelationId <- generateCorrelationId ()
            let! receipt, _ = LibraryHttp.post<LibraryOperationReceiptDto> "/libraries/changes/submit" create
            return receipt, manifest
        }

    /// The end of the Cosmos document id Orleans gives the ContentBlockMetadata actor for one pool and block:
    /// "{serviceId}__{grain type}_" followed by the actor key "{pool}|{block}", escaped as the Orleans Cosmos provider
    /// escapes ids. The escaped key holds no bare "_", so this suffix names exactly one actor.
    let private blockDocumentIdSuffix (storagePoolId: StoragePoolId) (address: ContentBlockAddress) =
        let escaped =
            (Grace.Actors.ContentBlockMetadataActorKey.Create storagePoolId address)
                .Replace("~", "~5")
                .Replace("/", "~0")
                .Replace("\\", "~1")
                .Replace("?", "~2")
                .Replace("#", "~3")
                .Replace("_", "~4")

        "_" + escaped

    /// Folds the ContentBlockMetadata actor of one pool and block into its current metadata, given candidate documents
    /// as their id and State JSON (null when the document has none). Only documents whose id names that actor are
    /// decoded, so another actor's document can't fail or satisfy the check. No such document, more than one, or one
    /// that can't be decoded, holds no events, folds to no metadata or names another block is an error, so the
    /// retention checks never run on a block that silently went missing.
    let private foldBlockMetadata (storagePoolId: StoragePoolId) (address: ContentBlockAddress) (streams: (string * string) array) =
        let decode (documentId: string, stateJson: string) =
            if String.IsNullOrWhiteSpace stateJson then
                Error $"ContentBlockMetadata document {documentId} has no State."
            else
                let events =
                    try
                        Ok(JsonSerializer.Deserialize<List<ContentBlockMetadataEvent>>(stateJson, Constants.JsonSerializerOptions))
                    with
                    | ex -> Error $"ContentBlockMetadata document {documentId} could not be decoded: {ex.Message}"

                match events with
                | Error message -> Error message
                | Ok events when isNull events || events.Count = 0 -> Error $"ContentBlockMetadata document {documentId} holds no events."
                | Ok events ->
                    match (events
                           |> Seq.fold (fun dto metadataEvent -> ContentBlockMetadataDto.UpdateDto metadataEvent dto) ContentBlockMetadataDto.Empty)
                        .Metadata
                        with
                    | Some metadata -> Ok metadata
                    | None -> Error $"ContentBlockMetadata document {documentId} folds to no metadata."

        let suffix = blockDocumentIdSuffix storagePoolId address

        let matching =
            streams
            |> Array.filter (fun (documentId, _) ->
                not (isNull documentId)
                && documentId.EndsWith(suffix, StringComparison.Ordinal))

        match matching with
        | [| documentId, stateJson |] ->
            match decode (documentId, stateJson) with
            | Ok metadata when
                metadata.StoragePoolId = storagePoolId
                && metadata.ContentBlockAddress = address
                ->
                Ok metadata
            | Ok metadata ->
                Error
                    $"ContentBlockMetadata document {documentId} holds block {metadata.ContentBlockAddress} in storage pool {metadata.StoragePoolId}, not block {address} in storage pool {storagePoolId}."
            | Error message -> Error message
        | [||] -> Error $"Block {address} in storage pool {storagePoolId} has no stored ContentBlockMetadata ({streams.Length} other documents)."
        | _ -> Error $"Block {address} in storage pool {storagePoolId} has {matching.Length} ContentBlockMetadata documents; expected one."

    /// Reads the current ContentBlockMetadata of each block from its persisted event stream in the shared actor
    /// container, the way the hosted accounting tests do, and fails the test when any block's stream is missing or
    /// unreadable.
    let private blockMetadataAsync (storagePoolId: StoragePoolId) (addresses: ContentBlockAddress array) =
        task {
            let state = HostState.Value
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            let blocks = ResizeArray<ContentBlockMetadata>()
            let mutable index = 0

            while index < addresses.Length do
                let address = addresses[index]

                let query =
                    // ContentBlockMetadata documents are partitioned by storage pool (GracePartitionKeyProvider).
                    QueryDefinition(
                        "SELECT c.id, c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @storagePoolId AND ENDSWITH(c.id, @idSuffix)"
                    )
                        .WithParameter("@grainType", "ContentBlockMetadata")
                        .WithParameter("@storagePoolId", string storagePoolId)
                        .WithParameter("@idSuffix", blockDocumentIdSuffix storagePoolId address)

                use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(query)
                let streams = ResizeArray<string * string>()

                while iterator.HasMoreResults do
                    let! page = iterator.ReadNextAsync()

                    page
                    |> Seq.iter (fun document ->
                        let text name =
                            match document.TryGetValue name with
                            | true, (:? JsonElement as value) when value.ValueKind = JsonValueKind.String -> value.GetString()
                            | true, (:? JsonElement as value) when value.ValueKind <> JsonValueKind.Null -> value.GetRawText()
                            | _ -> null

                        streams.Add((text "id", text "State")))

                match foldBlockMetadata storagePoolId address (streams.ToArray()) with
                | Ok metadata -> blocks.Add metadata
                | Error message -> Assert.Fail(message)

                index <- index + 1

            return blocks.ToArray()
        }

    /// Reads the repository's tracked-reference counter for one manifest through the hosted silo, and the stored
    /// metadata of every block that manifest names.
    let private retentionAsync (repositoryId: Guid) (manifest: FileManifest) =
        task {
            let counter = ref Unchecked.defaultof<RepositoryContentCounterDto>

            let addresses =
                manifest.Blocks
                |> Seq.map (fun block -> block.Address)
                |> Seq.distinct
                |> Seq.toArray

            do!
                AspireTestHost.OrleansClient.withClientAsync HostState.Value (fun client ->
                    task {
                        let counterActor =
                            client.GetGrain<Grace.Actors.Interfaces.IRepositoryContentCounterActor>(
                                Grace.Actors.RepositoryContentCounter.primaryKey repositoryId manifest.StoragePoolId manifest.ManifestAddress
                            )

                        let! current = counterActor.Get(generateCorrelationId ())
                        counter.Value <- current
                    }
                    :> Task)

            let! blocks = blockMetadataAsync manifest.StoragePoolId addresses
            return counter.Value, blocks
        }

    /// Reads the repository's retained manifest bytes through the public usage route; a 503 reads as None.
    let private readManifestBytesAsync (repository: string) =
        task {
            use! response = Client.GetAsync($"/usage/storage?OwnerId={ownerId}&OrganizationId={organizationId}&RepositoryId={repository}")
            let! body = response.Content.ReadAsStringAsync()

            if response.StatusCode = HttpStatusCode.ServiceUnavailable then
                return None
            else
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                use document = JsonDocument.Parse body

                let manifestClass =
                    document
                        .RootElement
                        .GetProperty("ReturnValue")
                        .GetProperty("ContentClasses")[0]

                return
                    Some(
                        manifestClass
                            .GetProperty("RetainedLogicalBytes")
                            .GetInt64()
                    )
        }

    /// Reads the repository's retained manifest bytes, retrying a 503 for up to 30 seconds; None means the meter never
    /// answered. Every tracked reference was committed before its create returned, and the meter applies committed
    /// changes before it answers, so the first answered read already holds every change these creates made.
    let private answeredManifestBytesAsync repository =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 30.0
            let! first = readManifestBytesAsync repository
            let mutable latest = first

            while latest.IsNone && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = readManifestBytesAsync repository
                latest <- next

            return latest
        }

    /// #1177: an HTTP client creates notes.txt as one block, then another client creates copy.txt with the same bytes in
    /// the CLI's Rabin layout. The second create is accepted and reuses the stored content. Both files hold tracked
    /// references to the stored manifest; the second upload's own manifest is never tracked, so its blocks stay
    /// unreferenced, as any finalized upload that no accepted change uses, and storage usage counts the bytes once.
    [<Test>]
    let ``the same bytes in another block layout at another name reuse the stored content`` () =
        task {
            let! repositoryId = createRepositoryWithLibraryAsync ()
            let repository = repositoryId.ToString("D")
            let bytes = bytesFor 1177
            let! first, stored = createFileAsync repository "notes.txt" bytes [| 0L, bytes.Length |]
            let! second, unused = createFileAsync repository "copy.txt" bytes (LibraryHttp.rabinLayout bytes)
            let! storedCounter, storedBlocks = retentionAsync repositoryId stored
            let! unusedCounter, unusedBlocks = retentionAsync repositoryId unused
            // Read, not asserted here, so every accounting assertion below is checked together.
            let! manifestBytes = answeredManifestBytesAsync repository

            // A block whose metadata holds no physical range reads as -1, so it can't pass as "unreferenced".
            let activeCounts (blocks: ContentBlockMetadata array) =
                blocks
                |> Array.map (fun metadata ->
                    if Array.isEmpty metadata.Ranges then
                        -1
                    else
                        metadata.Ranges
                        |> Array.sumBy (fun range -> range.ActiveManifestCount))

            Assert.Multiple (fun () ->
                Assert.That(unused.Blocks.Count, Is.GreaterThan(1), "The CLI's layout splits the bytes.")
                Assert.That(unused.ManifestAddress, Is.Not.EqualTo(stored.ManifestAddress))
                Assert.That(first.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize first)
                Assert.That(second.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize second)
                Assert.That(second.Change.Value.Item.Namespace.Value.Name, Is.EqualTo("copy.txt"))
                Assert.That(second.Change.Value.Item.ItemId, Is.Not.EqualTo(first.Change.Value.Item.ItemId))
                Assert.That(second.Change.Value.Item.Content, Is.EqualTo(first.Change.Value.Item.Content), "The second file reuses the stored content.")
                Assert.That(storedCounter.Count, Is.EqualTo(2L), "Both files hold a tracked reference to the stored manifest.")
                Assert.That(unusedCounter.Count, Is.EqualTo(0L), "The second upload's manifest is never tracked.")
                Assert.That($"%A{manifestBytes}", Is.EqualTo($"%A{Some(int64 bytes.Length)}"), "Storage usage counts the stored bytes once.")
                Assert.That(storedBlocks, Has.Length.EqualTo(1), "The stored manifest's one block has stored metadata.")
                Assert.That(unusedBlocks, Has.Length.EqualTo(unused.Blocks.Count), "Every block the second upload sent has stored metadata.")
                Assert.That(activeCounts storedBlocks, Has.All.GreaterThan(0), "The stored manifest's blocks are active.")
                Assert.That(activeCounts unusedBlocks, Has.All.EqualTo(0), "The second upload's blocks stay finalized and unreferenced."))
        }

    /// #1177 guard: different bytes at a taken name still get a conflict copy, whatever layout they were sent in.
    [<Test>]
    let ``different bytes at the same name still get a conflict copy in another block layout`` () =
        task {
            let! repositoryId = createRepositoryWithLibraryAsync ()
            let repository = repositoryId.ToString("D")
            let bytesA, bytesB = bytesFor 11771, bytesFor 11772
            let! first, _ = createFileAsync repository "notes.txt" bytesA [| 0L, bytesA.Length |]
            let! second, _ = createFileAsync repository "notes.txt" bytesB (LibraryHttp.rabinLayout bytesB)
            let original = first.Change.Value.Item

            Assert.Multiple (fun () ->
                Assert.That(first.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize first)
                Assert.That(second.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy), serialize second)

                Assert.That(
                    second.Change.Value.Conflict,
                    Is.EqualTo(Some { OriginalItemId = original.ItemId; BaseContentVersionId = None; BaseContentRevision = None })
                )

                Assert.That(
                    second.Change.Value.Item.Namespace.Value.Name,
                    Is.EqualTo(Grace.Shared.Validation.Library.conflictName "Library" "notes.txt" second.OperationId 0)
                )

                Assert.That(second.Change.Value.Item.Content, Is.Not.EqualTo(original.Content)))
        }

    /// Forwards a CLI process's requests to the hosted server as the fixture principal, the way the hosted Library sync
    /// tests authenticate their copies.
    type private PrincipalProxy(serverBaseAddress: string, principalId: string) =
        let client = new HttpClient()
        let builder = WebApplication.CreateBuilder()
        // Kestrel binds loopback port 0 itself, so no other process can take the port between choosing and binding it.
        do
            builder.WebHost.UseUrls("http://127.0.0.1:0")
            |> ignore

        let app = builder.Build()

        /// Forwards one request with its body and headers, replacing only the caller identity.
        let forwardAsync (context: Microsoft.AspNetCore.Http.HttpContext) =
            task {
                let relative =
                    context.Request.Path.ToString()
                    + context.Request.QueryString.ToString()

                use forward = new HttpRequestMessage(HttpMethod(context.Request.Method), Uri(Uri(serverBaseAddress), relative))

                if context.Request.Method <> "GET"
                   && context.Request.Method <> "HEAD" then
                    use buffer = new MemoryStream()
                    do! context.Request.Body.CopyToAsync(buffer)
                    forward.Content <- new ByteArrayContent(buffer.ToArray())

                for header in context.Request.Headers do
                    if
                        not (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        && not (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        && not (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    then
                        if
                            not (forward.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                            && not (isNull forward.Content)
                        then
                            forward.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())
                            |> ignore

                forward.Headers.Remove("x-grace-user-id")
                |> ignore

                forward.Headers.TryAddWithoutValidation("x-grace-user-id", principalId)
                |> ignore

                use! response = client.SendAsync(forward)
                let! bytes = response.Content.ReadAsByteArrayAsync()
                context.Response.StatusCode <- int response.StatusCode

                for header in response.Headers do
                    if not (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) then
                        context.Response.Headers[ header.Key ] <- Microsoft.Extensions.Primitives.StringValues(header.Value |> Seq.toArray)

                for header in response.Content.Headers do
                    if not (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) then
                        context.Response.Headers[ header.Key ] <- Microsoft.Extensions.Primitives.StringValues(header.Value |> Seq.toArray)

                context.Response.ContentLength <- Nullable(int64 bytes.Length)
                do! context.Response.Body.WriteAsync(bytes)
            }

        do
            app.Run(Microsoft.AspNetCore.Http.RequestDelegate(fun context -> forwardAsync context :> Task))
            app.StartAsync().GetAwaiter().GetResult()

        /// The address Kestrel actually bound, read once it has started.
        let boundAddress =
            app
                .Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()
                .Addresses
            |> Seq.exactlyOne

        /// The address a CLI copy uses as its server.
        member _.BaseAddress = boundAddress

        interface IDisposable with
            member _.Dispose() =
                app.StopAsync().GetAwaiter().GetResult()

                app
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()

                client.Dispose()

    /// Writes the minimal repository configuration a fresh CLI process reads, with an empty Library folder.
    let private configureWorkingCopy root (repositoryId: Guid) serverUri =
        let graceDirectory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))

        Directory.CreateDirectory(Path.Combine(root, "Library"))
        |> ignore

        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.Parse ownerId
        configuration.OrganizationId <- Guid.Parse organizationId
        configuration.RepositoryId <- repositoryId
        configuration.ServerUri <- serverUri
        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
        saveConfigFile (Path.Combine(graceDirectory.FullName, Constants.GraceConfigFileName)) configuration

    /// Runs `grace library sync <verb> --output Json` in a real CLI process from the copy and requires it to succeed.
    let private requireSyncAsync workingDirectory serverUri verb =
        task {
            let cliAssembly =
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

            let startInfo = ProcessStartInfo("dotnet")
            startInfo.WorkingDirectory <- workingDirectory
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.UseShellExecute <- false

            startInfo.Environment[
                Constants.EnvironmentVariables.GraceServerUri
            ] <- serverUri

            Grace.CLI.Tests.TestUserDirectory.addTo startInfo
            startInfo.ArgumentList.Add(cliAssembly)
            startInfo.ArgumentList.Add("library")
            startInfo.ArgumentList.Add("sync")
            startInfo.ArgumentList.Add(verb)
            startInfo.ArgumentList.Add("--output")
            startInfo.ArgumentList.Add("Json")
            use cliProcess = new Process(StartInfo = startInfo)

            if not (cliProcess.Start()) then invalidOp "Grace CLI process did not start."

            let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
            let standardError = cliProcess.StandardError.ReadToEndAsync()
            use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

            try
                do! cliProcess.WaitForExitAsync(timeout.Token)
            with
            | :? OperationCanceledException ->
                cliProcess.Kill(entireProcessTree = true)
                invalidOp $"Grace CLI timed out: library sync {verb}"

            let! output = standardOutput
            let! error = standardError

            Assert.That(
                cliProcess.ExitCode,
                Is.EqualTo(0),
                $"library sync {verb}{Environment.NewLine}stdout:{Environment.NewLine}{output}{Environment.NewLine}stderr:{Environment.NewLine}{error}"
            )

            return output
        }

    /// #1177: an HTTP client creates notes.txt as one block. A CLI copy then creates notes.txt with the same bytes, which
    /// it uploads in its Rabin layout. The CLI's create merges into the item already there: one item, no conflict copy,
    /// an accepted receipt, and nothing left pending on the copy.
    [<Test>]
    let ``a CLI create of bytes an HTTP client sent as one block merges into the same item`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! repositoryId = createRepositoryWithLibraryAsync ()
            let repository = repositoryId.ToString("D")
            use proxy = new PrincipalProxy(graceServerBaseAddress, testUserId)
            let copy = Path.Combine(Path.GetTempPath(), $"grace-library-reuse-{Guid.NewGuid():N}")
            Console.WriteLine($"Library working copy: {copy}")
            Directory.CreateDirectory(copy) |> ignore
            configureWorkingCopy copy repositoryId proxy.BaseAddress
            let! _ = requireSyncAsync copy proxy.BaseAddress "enable"
            let bytes = bytesFor 1178
            let! created, _ = createFileAsync repository "notes.txt" bytes [| 0L, bytes.Length |]
            Assert.That(created.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize created)
            let item = created.Change.Value.Item
            let library = Path.Combine(copy, "Library")
            File.WriteAllBytes(Path.Combine(library, "notes.txt"), bytes)
            let! _ = requireSyncAsync copy proxy.BaseAddress "run"
            let! status = requireSyncAsync copy proxy.BaseAddress "status"
            let localDb = Path.Combine(copy, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            let cliCreate =
                Grace.CLI.LibraryLocalState.readOperations localDb repositoryId
                |> Array.find (fun operation ->
                    operation.Direction = "local"
                    && operation.SourcePath = "Library/notes.txt")

            let liveItems =
                Grace.CLI.LibraryLocalState.readItems localDb repositoryId
                |> Array.filter (fun local -> local.Tombstone.IsNone)
                |> Array.map (fun local -> local.ItemId)

            let files =
                Directory.GetFiles(library, "*", SearchOption.AllDirectories)
                |> Array.map (fun path -> Path.GetRelativePath(library, path))

            Assert.Multiple (fun () ->
                Assert.That(LibraryHttp.rabinLayout bytes, Has.Length.GreaterThan(1), "The CLI's layout splits the bytes.")
                Assert.That(files, Is.EqualTo<string array>([| "notes.txt" |]), "No conflict copy.")
                Assert.That(File.ReadAllBytes(Path.Combine(library, "notes.txt")), Is.EqualTo(bytes))
                Assert.That(cliCreate.Accepted.IsSome, Is.True, "The CLI's create has an accepted receipt.")
                Assert.That(cliCreate.Accepted.Value.Conflict, Is.EqualTo(None: LibraryConflictProvenanceDto option))
                Assert.That(cliCreate.Accepted.Value.Item.ItemId, Is.EqualTo(item.ItemId))
                Assert.That(liveItems, Is.EqualTo<Guid array>([| item.ItemId |]), "One item.")
                Assert.That(status, Does.Contain("\"State\": \"current\""), status)
                Assert.That(status, Does.Contain("\"PendingOperationCount\": 0"), status))
        }

/// #1114: References created through routes that already read the Library catalog store the Library state they were
/// created against, as internal metadata on their own Created event: the committed cursor and the catalog version, taken
/// together from that one read.
[<Parallelizable(ParallelScope.Self)>]
module ReferenceLibraryAnchorServerTests =
    open System.Collections.Generic
    open System.Text.Json
    open System.Text.Json.Serialization
    open Grace.Types.Branch
    open Grace.Types.Reference
    open Microsoft.Azure.Cosmos

    /// Creates an isolated repository with one Library named "Library" and saves enabled on its main branch. Returns the
    /// repository and its main branch.
    let private createRepositoryAsync () =
        task {
            let repositoryId = Guid.NewGuid()
            let repository = repositoryId.ToString("D")
            let create = Parameters.Repository.CreateRepositoryParameters()
            LibraryHttp.scope repository create
            create.RepositoryName <- $"ReferenceAnchor{repositoryId:N}"
            create.CorrelationId <- generateCorrelationId ()
            let! _ = LibraryHttp.post<string> "/repository/create" create

            let catalog = Parameters.Library.GetLibraryCatalogParameters()
            LibraryHttp.scope repository catalog
            catalog.CorrelationId <- generateCorrelationId ()
            let! current, _ = LibraryHttp.post<LibraryCatalogDto> "/libraries/catalog/get" catalog
            let add = Parameters.Library.AddLibraryParameters()
            LibraryHttp.scope repository add
            add.ExpectedVersion <- current.Version
            add.LibraryPath <- "Library"
            add.OperationId <- Guid.NewGuid()
            add.CorrelationId <- generateCorrelationId ()
            let! added, _ = LibraryHttp.post<LibraryCatalogChangeResultDto> "/libraries/add" add
            Assert.That(added.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize added)

            let getBranch = Parameters.Branch.GetBranchParameters()
            LibraryHttp.scope repository getBranch
            getBranch.BranchName <- "main"
            getBranch.CorrelationId <- generateCorrelationId ()
            let! branch, _ = LibraryHttp.post<BranchDto> "/branch/get" getBranch

            let enableSave = Parameters.Branch.EnableFeatureParameters()
            LibraryHttp.scope repository enableSave
            enableSave.BranchId <- string branch.BranchId
            enableSave.Enabled <- true
            enableSave.CorrelationId <- generateCorrelationId ()
            let! _ = LibraryHttp.post<string> "/branch/enableSave" enableSave
            return repository, branch
        }

    /// Reads the repository's current catalog version through the public route.
    let private catalogVersionAsync repository =
        task {
            let catalog = Parameters.Library.GetLibraryCatalogParameters()
            LibraryHttp.scope repository catalog
            catalog.CorrelationId <- generateCorrelationId ()
            let! current, _ = LibraryHttp.post<LibraryCatalogDto> "/libraries/catalog/get" catalog
            return current.Version
        }

    /// Reads the anchor a Reference stored on its Created event, from that Reference's own event stream in its
    /// Repository prefix. The anchor is internal metadata, so no public route returns it.
    let private storedAnchorAsync (repository: string) (referenceId: ReferenceId) =
        task {
            let state = HostState.Value
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @grainType")
                    .WithParameter("@repo", repository)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.Reference)

            use iterator = container.GetItemQueryIterator<JsonElement>(query)
            let anchors = ResizeArray<Skippable<LibraryAnchor>>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    let id = document.GetProperty("id").GetString()

                    if
                        id.Contains($"{referenceId:N}", StringComparison.OrdinalIgnoreCase)
                        || id.Contains($"{referenceId:D}", StringComparison.OrdinalIgnoreCase)
                    then
                        for referenceEvent in deserialize<List<ReferenceEvent>> (document.GetProperty("State").GetRawText()) do
                            match referenceEvent.Event with
                            | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> anchors.Add libraryAnchor
                            | _ -> ()

            Assert.That(anchors.Count, Is.EqualTo(1), $"Reference {referenceId} should have exactly one stored Created event.")
            return anchors[0]
        }

    /// Saves the root of the branch's first promotion as a new Reference through /branch/save, then reads that Reference
    /// back from the branch's Reference list. Returns the Reference, the list's response body, and the stored anchor.
    let private saveAndReadAsync repository (branch: BranchDto) =
        task {
            let referenceId = Guid.NewGuid()
            let save = Parameters.Branch.CreateReferenceParameters()
            LibraryHttp.scope repository save
            save.BranchId <- string branch.BranchId
            save.ReferenceId <- referenceId
            save.DirectoryVersionId <- branch.LatestPromotion.DirectoryId
            save.Sha256Hash <- string branch.LatestPromotion.Sha256Hash
            save.Message <- "Library anchor proof save"
            save.CorrelationId <- generateCorrelationId ()
            let! _ = LibraryHttp.post<string> "/branch/save" save

            let list = Parameters.Branch.GetReferencesParameters()
            LibraryHttp.scope repository list
            list.BranchId <- string branch.BranchId
            list.CorrelationId <- generateCorrelationId ()
            let! references, body = LibraryHttp.post<ReferenceDto array> "/branch/getReferences" list

            let reference =
                references
                |> Array.tryFind (fun reference -> reference.ReferenceId = referenceId)

            Assert.That(reference, Is.Not.EqualTo(None), $"The branch's Reference list should include Reference {referenceId}. {body}")
            let! anchor = storedAnchorAsync repository referenceId
            return reference.Value, body, anchor
        }

    /// Creates one directory at the Library root through the public change route: one committed Library change.
    let private createLibraryDirectoryAsync repository name =
        task {
            let create = Parameters.Library.SubmitLibraryChangeParameters()
            LibraryHttp.scope repository create
            create.OperationId <- Guid.NewGuid()
            create.ChangeKind <- ChangeKind.CreateDirectory
            create.ItemKind <- ItemKind.Directory
            create.DestinationParent <- Some { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }
            create.DestinationName <- name
            create.CorrelationId <- generateCorrelationId ()
            let! receipt, _ = LibraryHttp.post<LibraryOperationReceiptDto> "/libraries/changes/submit" create
            Assert.That(receipt.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize receipt)
        }

    /// A Save after a Library change stores a cursor one change later than a Save before it, with the current catalog
    /// version. A Save after a catalog change, with no item change between, stores the new catalog version and the same
    /// cursor. The repository's first promotion never read the catalog, so it stays unanchored. The anchor is stored
    /// only on each Reference's own Created event: the Reference and Branch the public routes return carry none.
    [<Test>]
    let ``a saved Reference stores the Library cursor and catalog version from its catalog read`` () =
        task {
            let! repository, branch = createRepositoryAsync ()
            let! firstVersion = catalogVersionAsync repository
            let! _, beforeBody, beforeChange = saveAndReadAsync repository branch

            do! createLibraryDirectoryAsync repository "photos"
            let! _, afterBody, afterChange = saveAndReadAsync repository branch

            let add = Parameters.Library.AddLibraryParameters()
            LibraryHttp.scope repository add
            add.ExpectedVersion <- firstVersion
            add.LibraryPath <- "Second"
            add.OperationId <- Guid.NewGuid()
            add.CorrelationId <- generateCorrelationId ()
            let! added, _ = LibraryHttp.post<LibraryCatalogChangeResultDto> "/libraries/add" add
            let! secondVersion = catalogVersionAsync repository
            let! _, afterCatalogBody, afterCatalogChange = saveAndReadAsync repository branch
            let! firstPromotionAnchor = storedAnchorAsync repository branch.LatestPromotion.ReferenceId

            let getBranch = Parameters.Branch.GetBranchParameters()
            LibraryHttp.scope repository getBranch
            getBranch.BranchId <- string branch.BranchId
            getBranch.CorrelationId <- generateCorrelationId ()
            let! _, branchBody = LibraryHttp.post<BranchDto> "/branch/get" getBranch

            Assert.Multiple (fun () ->
                Assert.That(added.Outcome, Is.EqualTo(OutcomeKind.Accepted), serialize added)
                Assert.That(secondVersion, Is.Not.EqualTo(firstVersion))
                Assert.That(beforeChange, Is.EqualTo(Include({ CommittedCursor = 0L; CatalogVersion = firstVersion }: LibraryAnchor)))
                Assert.That(afterChange, Is.EqualTo(Include({ CommittedCursor = 1L; CatalogVersion = firstVersion }: LibraryAnchor)))
                Assert.That(afterCatalogChange, Is.EqualTo(Include({ CommittedCursor = 1L; CatalogVersion = secondVersion }: LibraryAnchor)))
                Assert.That(branch.LatestPromotion.ReferenceType, Is.EqualTo(ReferenceType.Promotion))
                Assert.That(firstPromotionAnchor, Is.EqualTo(Skippable<LibraryAnchor>.Skip), "The first promotion never read the catalog.")

                for body in
                    [
                        beforeBody
                        afterBody
                        afterCatalogBody
                        branchBody
                    ] do
                    Assert.That(body, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                    Assert.That(body, Does.Not.Contain("CommittedCursor").IgnoreCase))
        }
