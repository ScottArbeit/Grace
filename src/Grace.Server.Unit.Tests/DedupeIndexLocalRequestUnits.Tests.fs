namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.UploadSession
open Microsoft.Azure.Cosmos
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

/// A local Cosmos DB emulator estimate of the dedupe index's request units (#1175), apart from the hosted fixture. It
/// writes synthetic dedupe records of its own to a local emulator and never starts one.
module DedupeIndexLocalRequestUnits =

    /// The only setting the local estimate reads: the local emulator's endpoint URI, such as https://localhost:8081/.
    [<Literal>]
    let EndpointVariable = "GRACE_TEST_LOCAL_COSMOS_EMULATOR_ENDPOINT"

    /// The Cosmos DB emulator's published account key, the same for every emulator. It opens only a local emulator and
    /// is not a secret.
    [<Literal>]
    let EmulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw=="

    /// Where the local estimate may run.
    type LocalEmulatorTarget =
        /// The setting is absent or blank.
        | NotConfigured
        /// The setting is not a loopback emulator endpoint.
        | Refused of reason: string
        /// A loopback endpoint, reduced to its scheme, host, and port.
        | LocalEmulator of endpoint: Uri

    /// Whether `host` is this machine: `localhost` or a loopback IP address. No name is resolved.
    let private isLoopbackHost (host: string) =
        let host = host.Trim('[', ']')

        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (match IPAddress.TryParse host with
            | true, address -> IPAddress.IsLoopback address
            | false, _ -> false)

    /// The raw text after the authority of an absolute URI, before `Uri` normalises it: the path, query, and fragment as
    /// written, so `/./` and `/a/..` are seen as given. A backslash starts it too, since `Uri` reads one as a slash.
    let private rawAfterAuthority (value: string) =
        let start =
            match value.IndexOf("://", StringComparison.Ordinal) with
            | -1 -> 0
            | index -> index + 3

        match value.IndexOfAny([| '/'; '?'; '#'; '\\' |], start) with
        | -1 -> ""
        | index -> value.Substring index

    /// Reads the setting's value as a local emulator endpoint. Anything but an http or https URI with a loopback host and
    /// no user information, path, query, or fragment is refused, as is a connection string. The path is checked as
    /// written, so one that `Uri` would normalise to `/`, such as `/a/..`, is refused too.
    let parseEndpoint (value: string) =
        if String.IsNullOrWhiteSpace value then
            NotConfigured
        else
            let value = value.Trim()

            if
                value.Contains(';')
                || value.Contains("AccountKey", StringComparison.OrdinalIgnoreCase)
                || value.Contains("AccountEndpoint", StringComparison.OrdinalIgnoreCase)
            then
                Refused "it looks like a connection string; give only the local emulator's endpoint URI"
            else
                match Uri.TryCreate(value, UriKind.Absolute) with
                | false, _ -> Refused "it is not an absolute URI"
                | true, uri when
                    uri.Scheme <> Uri.UriSchemeHttps
                    && uri.Scheme <> Uri.UriSchemeHttp
                    ->
                    Refused $"its scheme is {uri.Scheme}, not http or https"
                | true, uri when not (String.IsNullOrEmpty uri.UserInfo) -> Refused "it has user information"
                | true, _ when
                    (let raw = rawAfterAuthority value
                     raw <> "" && raw <> "/")
                    ->
                    Refused "it has a path, query, or fragment"
                | true, uri when
                    uri.AbsolutePath <> "/"
                    || uri.Query <> ""
                    || uri.Fragment <> ""
                    ->
                    Refused "it has a path, query, or fragment"
                | true, uri when not (isLoopbackHost uri.Host) -> Refused $"its host {uri.Host} is not this machine's loopback address"
                | true, uri -> LocalEmulator(Uri(uri.GetLeftPart(UriPartial.Authority) + "/"))

    /// The local estimate's target, from `EndpointVariable` only. No other setting, connection string, or secret is read.
    let targetFrom (getVariable: string -> string) = parseEndpoint (getVariable EndpointVariable)

    /// The addresses the local estimate may connect to for `host`: the loopback addresses for `localhost`, or a loopback
    /// IP address itself. No name is resolved, so DNS can't send a connection anywhere else.
    let loopbackAddresses (host: string) : Result<IPAddress array, string> =
        let host = host.Trim('[', ']')

        if host.Equals("localhost", StringComparison.OrdinalIgnoreCase) then
            Ok [| IPAddress.IPv6Loopback
                  IPAddress.Loopback |]
        else
            match IPAddress.TryParse host with
            | true, address when IPAddress.IsLoopback address -> Ok [| address |]
            | _ -> Error $"{host} is not a loopback address"

    /// Opens a TCP connection for the local estimate's HTTP transport, only to a loopback address of `endpoint`'s host.
    /// Any other host is refused before a socket is made.
    let connectLoopbackAsync (endpoint: DnsEndPoint) (cancellationToken: CancellationToken) : ValueTask<Stream> =
        match loopbackAddresses endpoint.Host with
        | Error message -> ValueTask<Stream>(Task.FromException<Stream>(HttpRequestException $"The local estimate connects only to loopback: {message}."))
        | Ok addresses ->
            ValueTask<Stream>(
                task {
                    let socket = new Socket(SocketType.Stream, ProtocolType.Tcp, NoDelay = true)

                    try
                        do! socket.ConnectAsync(addresses, endpoint.Port, cancellationToken)
                        return new NetworkStream(socket, ownsSocket = true) :> Stream
                    with
                    | ex ->
                        socket.Dispose()
                        Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
                        return Unchecked.defaultof<Stream>
                }
            )

    /// The local estimate's own HTTP transport: it follows no redirect, uses no proxy, and connects only to loopback.
    let localEmulatorHandler () =
        new SocketsHttpHandler(
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            ConnectCallback =
                Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>(fun context token -> connectLoopbackAsync context.DnsEndPoint token)
        )

    /// Cosmos client options for the local estimate: gateway mode, held to the given endpoint, over `localEmulatorHandler`.
    let localEmulatorClientOptions () =
        CosmosClientOptions(
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            RequestTimeout = TimeSpan.FromSeconds 30.0,
            HttpClientFactory = Func<HttpClient>(fun () -> new HttpClient(localEmulatorHandler (), disposeHandler = true))
        )

    /// One synthetic index record: its grain type, its key, which is also its partition key, and the grain documents
    /// written to it, in order. The first write creates the record; each later write replaces it.
    type SyntheticRecord = { GrainType: string; Key: string; Writes: string array }

    /// The synthetic records for one finalized and saved manifest, and the key chunks a discovery sends for it.
    type SyntheticRecords =
        {
            Manifest: SyntheticRecord
            BlockWindows: SyntheticRecord array
            Postings: SyntheticRecord array
            KeyChunkAddresses: ChunkAddress array
        }

    /// A grain document for `state` as Cosmos grain storage writes it, with its grain type and partition key.
    let grainDocument (grainType: string) (key: string) (state: 'T) =
        let document =
            JsonNode
                .Parse(ActorTestHarness.toCosmosGrainDocument state)
                .AsObject()

        for name in
            [
                "id"
                "GrainType"
                "PartitionKey"
                "State"
            ] do
            if not (document.ContainsKey name) then
                failwith $"The grain document has no {name} property."

        document["id"] <- JsonValue.Create $"{grainType}__{key}"
        document["GrainType"] <- JsonValue.Create grainType
        document["PartitionKey"] <- JsonValue.Create key
        document["PartitionKey2"] <- JsonValue.Create grainType
        document["PartitionKey3"] <- JsonValue.Create key
        document.ToJsonString()

    /// ContentBlockMetadata for a one-chunk block: its range is active once a saved manifest holds it.
    let private metadataFor storagePoolId (block: ContentBlockFormat.EncodedContentBlock) activeManifestCount metadataVersion =
        {
            Class = nameof ContentBlockMetadata
            StoragePoolId = storagePoolId
            ContentBlockAddress = block.Address
            BlockFormatVersion = 1s
            StoragePlacement =
                {
                    StorageAccountName = "local-ru-account"
                    StorageContainerName = StorageContainerName "local-ru-container"
                    ObjectKey = StorageKeys.contentBlockObjectKey block.Address
                    ETag = Some $"etag-{metadataVersion}"
                }
            Ranges =
                [|
                    {
                        OrdinalStart = 0
                        OrdinalCount = block.Chunks.Length
                        ActiveManifestCount = activeManifestCount
                        PhysicalOffset = 0L
                        PhysicalLength = block.Payload.LongLength
                    }
                |]
            TotalPhysicalBytes = block.Payload.LongLength
            ActivePhysicalBytes = if activeManifestCount > 0 then block.Payload.LongLength else 0L
            MetadataVersion = metadataVersion
            UpdatedAt = Instant.FromUtc(2026, 12, 9, 0, 0)
        }

    /// Builds the records one manifest of `blockCount` distinct one-chunk blocks leaves, finalized under `scope` in
    /// `repositoryId` and then saved, through the index's own functions:
    /// - the manifest record, written once at Finalize;
    /// - per block, a block-window record written three times: after Finalize, with metadata whose range is not active
    ///   and so no windows; when Save makes the range active, with the window unposted; and once its posting is written,
    ///   with the window posted;
    /// - per distinct key chunk, a posting written once, with one reference.
    let build (storagePoolId: StoragePoolId) (repositoryId: RepositoryId) (scope: string) (blockCount: int) =
        let blocks =
            Array.init blockCount (fun index ->
                let bytes = Encoding.UTF8.GetBytes $"local-request-units block {index:D4} {String('x', 32)}"

                match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = bytes } ] with
                | Ok block -> block
                | Error error -> failwith $"The synthetic content block did not encode: {error}")

        let mutable offset = 0L

        let contentBlocks =
            [
                for block in blocks do
                    let size =
                        block.Chunks
                        |> Array.sumBy (fun chunk -> int64 chunk.Length)

                    ContentBlock.Create(block.Address, offset, size)
                    offset <- offset + size
            ]

        let payload =
            blocks
            |> Array.collect (fun block -> block.Payload)

        let unaddressed =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex payload),
                offset,
                storagePoolId,
                contentBlocks
            )

        let manifest = { unaddressed with ManifestAddress = ContentAddress.computeManifestAddressForManifest unaddressed }

        let session =
            { UploadSessionDto.Default with
                RepositoryId = repositoryId
                FinalizedManifestAddress = Some manifest.ManifestAddress
                AuthorizedScope = RelativePath scope
            }

        let manifestRecord =
            match DedupeIndex.tryCreateManifestRecord storagePoolId session manifest with
            | Some record -> record
            | None -> failwith "The synthetic manifest record was not created."

        let manifestKey = DedupeIndex.manifestRecordKey storagePoolId repositoryId manifest.ManifestAddress

        let windowsAndPostings =
            blocks
            |> Array.map (fun block ->
                let chunkAddresses =
                    block.Chunks
                    |> Array.map (fun chunk -> chunk.Address)

                let indexed =
                    match DedupeIndex.indexBlock DedupeIndex.DedupeBlockWindowsState.Empty storagePoolId block.Address manifest.ManifestAddress chunkAddresses
                        with
                    | Ok state -> state
                    | Error error -> failwith error

                let finalized = DedupeIndex.applyMetadata indexed (metadataFor storagePoolId block 0 1L)
                let opened = DedupeIndex.applyMetadata finalized (metadataFor storagePoolId block 1 2L)
                let pending = DedupeIndex.pendingPostings opened

                let posted = DedupeIndex.markPosted opened (pending |> Array.map snd |> Array.distinct)

                let key = DedupeIndex.blockWindowsKey storagePoolId block.Address

                let windows =
                    {
                        GrainType = Grace.Actors.Constants.StateName.DedupeBlockWindows
                        Key = key
                        Writes =
                            [|
                                grainDocument Grace.Actors.Constants.StateName.DedupeBlockWindows key finalized
                                grainDocument Grace.Actors.Constants.StateName.DedupeBlockWindows key opened
                                grainDocument Grace.Actors.Constants.StateName.DedupeBlockWindows key posted
                            |]
                    }

                let postings =
                    pending
                    |> Array.map (fun (token, reference) ->
                        let postingKey = DedupeIndex.tokenPostingKey storagePoolId token

                        let state =
                            match DedupeIndex.addPostingReference DedupeIndex.DedupeTokenPostingState.Empty reference with
                            | Some state -> state
                            | None -> failwith "The synthetic posting reference was not added."

                        {
                            GrainType = Grace.Actors.Constants.StateName.DedupeTokenPosting
                            Key = postingKey
                            Writes =
                                [|
                                    grainDocument Grace.Actors.Constants.StateName.DedupeTokenPosting postingKey state
                                |]
                        })

                windows, postings)

        {
            Manifest =
                {
                    GrainType = Grace.Actors.Constants.StateName.DedupeManifest
                    Key = manifestKey
                    Writes =
                        [|
                            grainDocument Grace.Actors.Constants.StateName.DedupeManifest manifestKey manifestRecord
                        |]
                }
            BlockWindows = windowsAndPostings |> Array.map fst
            Postings = windowsAndPostings |> Array.collect snd
            KeyChunkAddresses =
                blocks
                |> Array.map (fun block -> block.Chunks[0].Address)
        }

    /// `document` with its `id` set to `scratchId`, as UTF-8 bytes to send.
    let withId (scratchId: string) (document: string) =
        let node = JsonNode.Parse(document).AsObject()
        node["id"] <- JsonValue.Create scratchId
        Encoding.UTF8.GetBytes(node.ToJsonString())

    /// One measured request: its charge, and the bytes of the payload actually sent for it (0 when none was sent).
    type Sample = { Charge: float; SentBytes: int }

    /// Sets `document`'s id to `scratchId`, sends that payload with `send`, and returns the charge `send` reports with
    /// the payload's own length.
    let sendAs (scratchId: string) (document: string) (send: byte array -> Task<float>) =
        task {
            let payload = withId scratchId document
            let! charge = send payload
            return { Charge = charge; SentBytes = payload.Length }
        }

    /// One table row: the request count, total and largest charge, and the largest payload sent.
    let tableRow (operation: string) (samples: Sample array) =
        let charges = samples |> Array.map (fun sample -> sample.Charge)

        let sent =
            samples
            |> Array.map (fun sample -> sample.SentBytes)

        $"| {operation} | {samples.Length} | {Array.sum charges:F2} | {Array.max charges:F2} | {Array.max sent} |"

    /// A scratch id no record uses. Cosmos ids can't hold some characters a key can, so it is a GUID only.
    let scratchId () = $"local-ru-{Guid.NewGuid():N}"

/// Covers the local emulator estimate's target and synthetic records offline, and runs the estimate on request.
[<Parallelizable(ParallelScope.All)>]
type DedupeIndexLocalRequestUnitsTests() =

    let storagePoolId = StoragePoolId "pool-local-request-units"
    let repositoryId = Guid.Parse("2b0c6b7e-4f8f-4f0e-9a43-6a1d3f0c5e21")
    let scope = "/local/request-units.bin"

    /// The State object of a grain document.
    let stateOf (document: string) =
        let node = JsonNode.Parse document
        node[ "State" ].AsObject()

    /// Whether a block-window state's only window is posted.
    let onlyWindowPosted (state: JsonObject) =
        let windows = state[ "Windows" ].AsArray()
        let window = windows[0]
        window[ "Posted" ].GetValue<bool>()

    /// The block a posting state's first reference names.
    let firstReferencedBlock (state: JsonObject) =
        let references = state[ "References" ].AsArray()
        let reference = references[0]

        reference["ContentBlockAddress"]
            .GetValue<string>()

    [<TestCase("https://localhost:8081/")>]
    [<TestCase("https://localhost:8081")>]
    [<TestCase("https://LOCALHOST:8081/")>]
    [<TestCase("https://127.0.0.1:8081/")>]
    [<TestCase("http://127.0.0.1:8081/")>]
    [<TestCase("https://[::1]:8081/")>]
    member _.ALoopbackEmulatorEndpointIsAccepted(value: string) =
        match DedupeIndexLocalRequestUnits.parseEndpoint value with
        | DedupeIndexLocalRequestUnits.LocalEmulator endpoint ->
            Assert.That(endpoint.AbsolutePath, Is.EqualTo "/")
            Assert.That(endpoint.Port, Is.EqualTo 8081)
        | other -> Assert.Fail $"Expected a local emulator target, got {other}."

    [<TestCase("https://example.documents.azure.com:443/")>]
    [<TestCase("https://10.0.0.5:8081/")>]
    [<TestCase("https://192.168.1.20:8081/")>]
    [<TestCase("https://localhost.example.com:8081/")>]
    [<TestCase("https://user:pass@localhost:8081/")>]
    [<TestCase("https://localhost:8081/dbs/grace")>]
    [<TestCase("https://localhost:8081/?x=1")>]
    [<TestCase("ftp://localhost:8081/")>]
    [<TestCase("localhost:8081")>]
    [<TestCase("https://localhost:8081/./")>]
    [<TestCase("https://localhost:8081/.")>]
    [<TestCase("https://localhost:8081/a/..")>]
    [<TestCase("https://localhost:8081/a/../")>]
    [<TestCase("https://localhost:8081/%2e/")>]
    [<TestCase("https://localhost:8081\\")>]
    [<TestCase("https://localhost:8081//")>]
    [<TestCase("AccountEndpoint=https://localhost:8081/;AccountKey=abc==;")>]
    [<TestCase("AccountEndpoint=https://example.documents.azure.com:443/;AccountKey=abc==;")>]
    member _.AnythingButALoopbackEmulatorEndpointIsRefused(value: string) =
        match DedupeIndexLocalRequestUnits.parseEndpoint value with
        | DedupeIndexLocalRequestUnits.Refused reason -> Assert.That(reason, Is.Not.Empty)
        | other -> Assert.Fail $"Expected {value} to be refused, got {other}."

    [<TestCase(null)>]
    [<TestCase("")>]
    [<TestCase("   ")>]
    member _.AnAbsentOrBlankEndpointIsNotConfigured(value: string) =
        Assert.That(DedupeIndexLocalRequestUnits.parseEndpoint value, Is.EqualTo DedupeIndexLocalRequestUnits.NotConfigured)

    /// Other settings, a Cosmos connection string among them, never become the target.
    [<Test>]
    member _.TheTargetReadsOnlyItsOwnSetting() =
        let read = Collections.Generic.List<string>()

        let otherSettingsOnly (name: string) =
            read.Add name

            if name = DedupeIndexLocalRequestUnits.EndpointVariable then
                null
            else
                "AccountEndpoint=https://example.documents.azure.com:443/;AccountKey=abc==;"

        Assert.That(DedupeIndexLocalRequestUnits.targetFrom otherSettingsOnly, Is.EqualTo DedupeIndexLocalRequestUnits.NotConfigured)
        Assert.That(read, Is.EqualTo [ DedupeIndexLocalRequestUnits.EndpointVariable ])

    /// Each block-window record is created with no windows, replaced with its window unposted, and replaced with it
    /// posted; each posting holds one reference to that window; and the manifest record lists every block once.
    [<Test>]
    member _.SyntheticRecordsFollowEachIndexWriteInOrder() =
        let records = DedupeIndexLocalRequestUnits.build storagePoolId repositoryId scope 4

        let manifestState = stateOf records.Manifest.Writes[0]
        Assert.That(records.Manifest.Writes, Has.Length.EqualTo 1)
        Assert.That(manifestState[ "ContentBlockAddresses" ].AsArray(), Has.Count.EqualTo 4)
        Assert.That(manifestState[ "AuthorizedScopes" ].AsArray(), Has.Count.EqualTo 1)

        Assert.That(records.BlockWindows, Has.Length.EqualTo 4)
        Assert.That(records.Postings, Has.Length.EqualTo 4)

        for record in records.BlockWindows do
            Assert.That(record.Writes, Has.Length.EqualTo 3)
            let finalized, opened, posted = stateOf record.Writes[0], stateOf record.Writes[1], stateOf record.Writes[2]
            Assert.That(finalized[ "Windows" ].AsArray(), Is.Empty, "Finalize's upkeep stores no window before Save")
            Assert.That(opened[ "Windows" ].AsArray(), Has.Count.EqualTo 1)
            Assert.That(onlyWindowPosted opened, Is.False)
            Assert.That(posted[ "Windows" ].AsArray(), Has.Count.EqualTo 1)
            Assert.That(onlyWindowPosted posted, Is.True)

            Assert.That(opened[ "MetadataVersion" ].GetValue<int64>(), Is.GreaterThan(finalized[ "MetadataVersion" ].GetValue<int64>()))

        for record in records.Postings do
            Assert.That(record.Writes, Has.Length.EqualTo 1)
            let document = JsonNode.Parse(record.Writes[0])
            Assert.That(Measurement.DedupeIndexMeasurement.postingReferenceCount document, Is.EqualTo(Ok 1: Result<int, string>))

        let postedBlocks =
            records.Postings
            |> Array.map (fun record -> firstReferencedBlock (stateOf record.Writes[0]))

        let indexedBlocks =
            manifestState[ "ContentBlockAddresses" ].AsArray()
            |> Seq.map (fun address -> address.GetValue<string>())
            |> Seq.toArray

        Assert.That(postedBlocks, Is.EquivalentTo indexedBlocks, "Each posting names one of the manifest's blocks")

    /// Every synthetic document is a grain document keyed and partitioned by its record's own key, as production
    /// partitions each dedupe record, and reads back through Cosmos grain storage's serializer.
    [<Test>]
    member _.SyntheticDocumentsAreGrainDocumentsInTheirOwnPartition() =
        let records = DedupeIndexLocalRequestUnits.build storagePoolId repositoryId scope 4

        let all =
            Array.concat [ [| records.Manifest |]
                           records.BlockWindows
                           records.Postings ]

        for record in all do
            for write in record.Writes do
                let document = JsonNode.Parse(write).AsObject()
                Assert.That(document[ "PartitionKey" ].GetValue<string>(), Is.EqualTo record.Key)
                Assert.That(document[ "GrainType" ].GetValue<string>(), Is.EqualTo record.GrainType)

        let posted = ActorTestHarness.fromCosmosGrainDocument<DedupeIndex.DedupeBlockWindowsState> records.BlockWindows[0].Writes[2]

        Assert.That(
            posted.Windows
            |> Array.forall (fun window -> window.Posted),
            Is.True
        )

        let manifest = ActorTestHarness.fromCosmosGrainDocument<DedupeIndex.DedupeManifestRecord> records.Manifest.Writes[0]
        Assert.That(manifest.RepositoryId, Is.EqualTo repositoryId)

    /// The measured case: MaxDiscoveryKeyChunkAddresses blocks, each with its own key chunk, token, posting, and record.
    [<Test>]
    member _.SyntheticRecordsCoverTheMeasuredCase() =
        let blockCount = Parameters.Storage.MaxDiscoveryKeyChunkAddresses
        let records = DedupeIndexLocalRequestUnits.build storagePoolId repositoryId scope blockCount

        Assert.That(records.BlockWindows, Has.Length.EqualTo blockCount)
        Assert.That(records.Postings, Has.Length.EqualTo blockCount)
        Assert.That(records.KeyChunkAddresses |> Array.distinct, Has.Length.EqualTo blockCount)
        Assert.That(DedupeIndex.acceptedKeyChunkAddresses records.KeyChunkAddresses, Has.Length.EqualTo blockCount)

        let keys =
            Array.concat [ [| records.Manifest.Key |]
                           records.BlockWindows
                           |> Array.map (fun record -> record.Key)
                           records.Postings
                           |> Array.map (fun record -> record.Key) ]

        Assert.That(keys |> Array.distinct, Has.Length.EqualTo keys.Length, "Every record has its own key")

    /// The local estimate's transport follows no redirect, so a response can't move it to another host.
    [<Test>]
    member _.TheLocalTransportFollowsNoRedirect() =
        use handler = DedupeIndexLocalRequestUnits.localEmulatorHandler ()
        Assert.That(handler.AllowAutoRedirect, Is.False)

    /// The local estimate's transport uses no proxy, from settings or the environment.
    [<Test>]
    member _.TheLocalTransportUsesNoProxy() =
        use handler = DedupeIndexLocalRequestUnits.localEmulatorHandler ()
        Assert.That(handler.UseProxy, Is.False)
        Assert.That(handler.Proxy, Is.Null)

    /// The transport's connect callback is the loopback-only one; any other host is refused before a socket is made, and
    /// no name is resolved.
    [<TestCase("10.0.0.5")>]
    [<TestCase("192.168.1.20")>]
    [<TestCase("example.documents.azure.com")>]
    [<TestCase("localhost.example.com")>]
    member _.TheLocalTransportConnectsOnlyToLoopback(host: string) =
        use handler = DedupeIndexLocalRequestUnits.localEmulatorHandler ()
        Assert.That(handler.ConnectCallback, Is.Not.Null)

        let connect = DedupeIndexLocalRequestUnits.connectLoopbackAsync (DnsEndPoint(host, 8081)) CancellationToken.None

        let refused = connect.AsTask()
        Assert.That(refused.IsFaulted, Is.True, $"Connecting to {host} was not refused at once.")
        Assert.That(refused.Exception.InnerException, Is.InstanceOf<HttpRequestException>())

    /// Only loopback addresses are offered for a host the estimate may reach.
    [<Test>]
    member _.LoopbackHostsGiveOnlyLoopbackAddresses() =
        for host in [ "localhost"; "127.0.0.1"; "[::1]" ] do
            match DedupeIndexLocalRequestUnits.loopbackAddresses host with
            | Ok addresses ->
                Assert.That(addresses, Is.Not.Empty)
                Assert.That(addresses |> Array.forall IPAddress.IsLoopback, Is.True, host)
            | Error message -> Assert.Fail $"{host}: {message}"

        Assert.That(
            DedupeIndexLocalRequestUnits.loopbackAddresses "10.0.0.5"
            |> Result.isError,
            Is.True
        )

    /// The Cosmos client builds its HTTP client from the local transport, not the SDK's default one.
    [<Test>]
    member _.TheLocalClientUsesTheLocalTransport() =
        let options = DedupeIndexLocalRequestUnits.localEmulatorClientOptions ()
        Assert.That(options.HttpClientFactory, Is.Not.Null)
        Assert.That(options.ConnectionMode, Is.EqualTo ConnectionMode.Gateway)
        Assert.That(options.LimitToEndpoint, Is.True)
        use client = options.HttpClientFactory.Invoke()
        Assert.That(client, Is.Not.Null)

    /// A response that reports a charge gives that charge.
    [<Test>]
    member _.AReportedRequestChargeIsRead() =
        let headers = Headers()
        headers.Add(Measurement.DedupeIndexMeasurement.RequestChargeHeader, "12.34")
        Assert.That(Measurement.DedupeIndexMeasurement.requestChargeOf headers, Is.EqualTo(Ok 12.34: Result<float, string>))

    /// A response with no charge, or one that is not a number, is an error naming the missing RU data, never 0.
    [<TestCase(null)>]
    [<TestCase("")>]
    [<TestCase("not-a-number")>]
    member _.AMissingRequestChargeIsNotCountedAsZero(value: string) =
        let headers = Headers()

        if not (isNull value) then
            headers.Add(Measurement.DedupeIndexMeasurement.RequestChargeHeader, value)

        match Measurement.DedupeIndexMeasurement.requestChargeOf headers with
        | Error message -> Assert.That(message, Does.Contain "did not supply RU data")
        | Ok charge -> Assert.Fail $"A response without a charge read as {charge} RU."

    /// A charge of zero, a negative charge, or one that is not finite is placeholder data, not a measured charge, so it
    /// is an error and never enters a measurement table.
    [<TestCase("0")>]
    [<TestCase("0.0")>]
    [<TestCase("0.00")>]
    [<TestCase("-0")>]
    [<TestCase("-1.5")>]
    [<TestCase("NaN")>]
    [<TestCase("Infinity")>]
    member _.AZeroOrNegativeRequestChargeIsPlaceholderData(value: string) =
        let headers = Headers()
        headers.Add(Measurement.DedupeIndexMeasurement.RequestChargeHeader, value)

        match Measurement.DedupeIndexMeasurement.requestChargeOf headers with
        | Error message ->
            Assert.That(message, Does.Contain "did not supply RU data")
            Assert.That(message, Does.Contain $"'{value}'")
        | Ok charge -> Assert.Fail $"A placeholder charge '{value}' read as {charge} RU."

    /// A fresh-key Finalize and its upkeep activate every record grain once, and every record starts missing, so each
    /// activation's state read is one point read that finds no item: one for the manifest record, one per block-window
    /// record, and one per posting. With 256 one-chunk blocks that is 512 upkeep misses.
    [<Test>]
    member _.AFreshKeyReplayChargesOneActivationMissPerRecordGrain() =
        let blockCount = Parameters.Storage.MaxDiscoveryKeyChunkAddresses
        let misses = Measurement.DedupeIndexMeasurement.freshKeyActivationMisses blockCount blockCount

        Assert.That(misses.Manifest, Is.EqualTo 1)
        Assert.That(misses.BlockWindows, Is.EqualTo blockCount)
        Assert.That(misses.Postings, Is.EqualTo blockCount)
        Assert.That(misses.BlockWindows + misses.Postings, Is.EqualTo 512)

    /// A block whose chunks repeat still activates one posting per distinct token, and no block or posting is free.
    [<Test>]
    member _.FreshKeyActivationMissesFollowTheRecordCounts() =
        let misses = Measurement.DedupeIndexMeasurement.freshKeyActivationMisses 3 5
        Assert.That(misses, Is.EqualTo({ Manifest = 1; BlockWindows = 3; Postings = 5 }: Measurement.DedupeIndexMeasurement.ActivationMisses))

        Assert.Throws<ArgumentOutOfRangeException> (fun () ->
            Measurement.DedupeIndexMeasurement.freshKeyActivationMisses 0 1
            |> ignore)
        |> ignore

        Assert.Throws<ArgumentOutOfRangeException> (fun () ->
            Measurement.DedupeIndexMeasurement.freshKeyActivationMisses 1 0
            |> ignore)
        |> ignore

    /// The byte column counts the payload actually sent, with its scratch id, not the document as built.
    [<Test>]
    member _.TheByteColumnCountsThePayloadSent() =
        task {
            let records = DedupeIndexLocalRequestUnits.build storagePoolId repositoryId scope 1
            let document = records.Manifest.Writes[0]
            let scratchId = DedupeIndexLocalRequestUnits.scratchId ()
            let mutable sent: byte array = null

            let! sample =
                DedupeIndexLocalRequestUnits.sendAs scratchId document (fun payload ->
                    sent <- payload
                    Task.FromResult 3.5)

            Assert.That(Encoding.UTF8.GetByteCount document, Is.Not.EqualTo sent.Length, "The scratch id changes the size")
            Assert.That(sample.SentBytes, Is.EqualTo sent.Length)
            Assert.That(sample.Charge, Is.EqualTo 3.5)

            let row = DedupeIndexLocalRequestUnits.tableRow "op" [| sample |]
            Assert.That(row, Does.EndWith $"| {sent.Length} |")
        }

    /// Estimates, on a local Cosmos DB emulator, the request units the dedupe index spends on one Finalize of
    /// MaxDiscoveryKeyChunkAddresses one-chunk blocks, its upkeep, and one discovery of all its key chunks (#1175).
    ///
    /// It writes only synthetic records that `build` makes, to a database it creates on the emulator and deletes after,
    /// by its exact name. It runs no server, grains, Aspire, Docker, or Service Bus, and never starts an emulator.
    /// - Target: `GRACE_TEST_LOCAL_COSMOS_EMULATOR_ENDPOINT`, a loopback http or https endpoint such as
    ///   https://localhost:8081/, opened with the emulator's published key. Anything else is refused and fails the test.
    /// - Not set: the test is ignored as not configured. Set but not answering within 15 s: ignored as not reachable.
    ///
    /// Charges come from scratch copies, as in `MeasureDedupeIndexRequestUnits`: a create, a replace after an uncharged
    /// setup create of its before document matching that create's ETag, a point read after an uncharged setup create,
    /// and a point read of a missing id for each grain activation that finds no record. Setup creates and scratch
    /// deletes are not counted.
    ///
    /// Transport: the client's own HTTP handler follows no redirect, uses no proxy, and connects only to loopback. A
    /// response with no request-charge header fails the test as supplying no RU data, so it is never counted as 0.
    ///
    /// Output: a Markdown table labelled "local emulator estimate, not Azure service RU". Its byte column is the largest
    /// payload actually sent for each row, with its scratch id: the replacement for a replace, and the setup create's
    /// payload, the document then read, for a point read; 0 for a read of a missing item. These are the emulator's
    /// charges, not the Azure service's, and are not a claim that the two match.
    ///
    /// Modelling assumptions: indexing finishes before Save (when Save comes first, each block-window record is one
    /// create and one replace); fresh keys and successful operations with no retries; metadata versions 1 and 2 stand
    /// in for the real ones; each document's grain type and id follow the in-process harness's names, and its id is a
    /// scratch GUID when sent, so its bytes can differ from what grain storage writes; the container is a new one with
    /// the default indexing policy and primary three-level partition key.
    [<Test; Explicit("Measurement: run only by selecting MeasureDedupeIndexRequestUnitsOnLocalEmulator.")>]
    member _.MeasureDedupeIndexRequestUnitsOnLocalEmulator() =
        task {
            match DedupeIndexLocalRequestUnits.targetFrom Environment.GetEnvironmentVariable with
            | DedupeIndexLocalRequestUnits.NotConfigured ->
                Assert.Ignore
                    $"Not configured: set {DedupeIndexLocalRequestUnits.EndpointVariable} to a loopback Cosmos DB emulator endpoint, such as https://localhost:8081/."
            | DedupeIndexLocalRequestUnits.Refused reason ->
                Assert.Fail $"{DedupeIndexLocalRequestUnits.EndpointVariable} was refused: {reason}. Only a loopback Cosmos DB emulator endpoint is accepted."
            | DedupeIndexLocalRequestUnits.LocalEmulator endpoint ->
                let options = DedupeIndexLocalRequestUnits.localEmulatorClientOptions ()

                use client = new CosmosClient(endpoint.AbsoluteUri, DedupeIndexLocalRequestUnits.EmulatorKey, options)

                let! reachable =
                    task {
                        try
                            let! _ =
                                client
                                    .ReadAccountAsync()
                                    .WaitAsync(TimeSpan.FromSeconds 15.0)

                            return Ok()
                        with
                        | ex -> return Error ex.Message
                    }

                match reachable with
                | Error message -> Assert.Ignore $"Not reachable: the local Cosmos DB emulator at {endpoint} did not answer: {message}"
                | Ok () -> ()

                let blockCount = Parameters.Storage.MaxDiscoveryKeyChunkAddresses
                let records = DedupeIndexLocalRequestUnits.build storagePoolId repositoryId scope blockCount
                let databaseId = $"grace-local-ru-{Guid.NewGuid():N}"
                let mutable failure: Runtime.ExceptionServices.ExceptionDispatchInfo = null
                let rows = ResizeArray<string>()

                try
                    let! database = client.CreateDatabaseAsync(databaseId)

                    let! created =
                        database.Database.CreateContainerAsync(
                            ContainerProperties(
                                "dedupe-index",
                                [|
                                    "/PartitionKey"
                                    "/PartitionKey2"
                                    "/PartitionKey3"
                                |]
                            )
                        )

                    let container = created.Container

                    /// Build the complete point key independently of the scratch document id.
                    let point (record: DedupeIndexLocalRequestUnits.SyntheticRecord) =
                        PartitionKeyBuilder()
                            .Add(record.Key)
                            .Add(record.GrainType)
                            .Add(record.Key)
                            .Build()

                    let create (key: PartitionKey) (document: string) =
                        let id = DedupeIndexLocalRequestUnits.scratchId ()

                        DedupeIndexLocalRequestUnits.sendAs id document (Measurement.DedupeIndexMeasurement.createScratchChargeAsync container key id)

                    let replace (key: PartitionKey) (before: string) (after: string) =
                        let id = DedupeIndexLocalRequestUnits.scratchId ()
                        let beforePayload = DedupeIndexLocalRequestUnits.withId id before

                        DedupeIndexLocalRequestUnits.sendAs
                            id
                            after
                            (Measurement.DedupeIndexMeasurement.replaceScratchChargeAsync container key id beforePayload)

                    let read (key: PartitionKey) (document: string) =
                        let id = DedupeIndexLocalRequestUnits.scratchId ()

                        DedupeIndexLocalRequestUnits.sendAs id document (Measurement.DedupeIndexMeasurement.pointReadScratchChargeAsync container key id)

                    let missing (key: PartitionKey) =
                        task {
                            let id = DedupeIndexLocalRequestUnits.scratchId ()
                            let! charge = Measurement.DedupeIndexMeasurement.missingPointReadChargeAsync container key id
                            return ({ Charge = charge; SentBytes = 0 }: DedupeIndexLocalRequestUnits.Sample)
                        }

                    /// Measures once per record, in order.
                    let each (records: DedupeIndexLocalRequestUnits.SyntheticRecord array) measure =
                        task {
                            let samples = ResizeArray<DedupeIndexLocalRequestUnits.Sample>()

                            for record in records do
                                let! sample = measure record
                                samples.Add sample

                            return samples.ToArray()
                        }

                    let manifest = records.Manifest
                    let! manifestRead = each [| manifest |] (fun record -> missing (point record))
                    let! manifestCreate = each [| manifest |] (fun record -> create (point record) record.Writes[0])
                    let! windowRead = each records.BlockWindows (fun record -> missing (point record))
                    let! windowCreate = each records.BlockWindows (fun record -> create (point record) record.Writes[0])
                    let! windowOpen = each records.BlockWindows (fun record -> replace (point record) record.Writes[0] record.Writes[1])
                    let! windowPosted = each records.BlockWindows (fun record -> replace (point record) record.Writes[1] record.Writes[2])
                    let! postingRead = each records.Postings (fun record -> missing (point record))
                    let! postingCreate = each records.Postings (fun record -> create (point record) record.Writes[0])
                    let! discoveryPostings = each records.Postings (fun record -> read (point record) record.Writes[0])
                    let! discoveryWindows = each records.BlockWindows (fun record -> read (point record) record.Writes[2])
                    let row = DedupeIndexLocalRequestUnits.tableRow

                    let total (groups: DedupeIndexLocalRequestUnits.Sample array list) =
                        groups
                        |> List.sumBy (Array.sumBy (fun sample -> sample.Charge))

                    let upkeep =
                        [
                            windowRead
                            windowCreate
                            windowOpen
                            windowPosted
                            postingRead
                            postingCreate
                        ]

                    let upkeepRequests = upkeep |> List.sumBy Array.length
                    let upkeepCharge = total upkeep
                    let discoveryRequests = discoveryPostings.Length + discoveryWindows.Length

                    let discoveryCharge =
                        total [ discoveryPostings
                                discoveryWindows ]

                    rows.AddRange(
                        [
                            "MEASURE-TABLE-BEGIN"
                            $"Dedupe index request units, local emulator estimate, not Azure service RU: synthetic records for one manifest of {blockCount} one-chunk blocks and a discovery of {records.KeyChunkAddresses.Length} key chunks, at {endpoint}."
                            ""
                            "| Operation | Requests | Total RU | Max RU per request | Largest payload sent (B) |"
                            "|---|---|---|---|---|"
                            row "Finalize: manifest record activation read, no record yet (awaited)" manifestRead
                            row "Finalize: manifest record create (awaited)" manifestCreate
                            row "Upkeep: block-window record activation read, no record yet" windowRead
                            row "Upkeep: block-window record create, 1 per block (no windows yet)" windowCreate
                            row "Upkeep: block-window record replace 1 of 2 per block, Save opens the window" windowOpen
                            row "Upkeep: block-window record replace 2 of 2 per block, window marked posted" windowPosted
                            row "Upkeep: posting activation read, no record yet" postingRead
                            row "Upkeep: posting create, 1 per posting" postingCreate
                            row "Discovery: posting point reads" discoveryPostings
                            row "Discovery: block-window point reads" discoveryWindows
                            $"| Total: Finalize, awaited | 2 | {total [ manifestRead; manifestCreate ]:F2} | | |"
                            $"| Total: upkeep, after Finalize and Save return | {upkeepRequests} | {upkeepCharge:F2} | | |"
                            $"| Total: one discovery | {discoveryRequests} | {discoveryCharge:F2} | | |"
                            "MEASURE-TABLE-END"
                        ]
                    )
                with
                | ex -> failure <- Runtime.ExceptionServices.ExceptionDispatchInfo.Capture ex

                // Delete only the database this run created, by its exact name, whether or not the measurement passed.
                let! cleanup =
                    task {
                        try
                            use! deleted = client.GetDatabase(databaseId).DeleteStreamAsync()

                            if deleted.IsSuccessStatusCode
                               || deleted.StatusCode = HttpStatusCode.NotFound then
                                return None
                            else
                                return Some $"Deleting local database {databaseId} returned {deleted.StatusCode}."
                        with
                        | ex -> return Some $"Deleting local database {databaseId} threw: {ex.Message}"
                    }

                if not (isNull failure) then
                    cleanup
                    |> Option.iter (fun message -> TestContext.Out.WriteLine $"After a failed measurement: {message}")

                    failure.Throw()

                for line in rows do
                    TestContext.Out.WriteLine line

                match cleanup with
                | Some message -> Assert.Fail message
                | None -> ()
        }
