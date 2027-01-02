namespace Grace.CLI.Tests

open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Net.Http
open System.Threading.Tasks
open System.Security.Cryptography
open System.Text
open System.Threading
open Microsoft.Extensions.Time.Testing

/// Exercises storage sdk behavior.
[<Parallelizable(ParallelScope.All)>]
type StorageSdkTests() =

    /// A deserialized FileVersion must not select a SHA-only name or insert malformed text into a path.
    [<Test>]
    member _.CacheNameRejectsInvalidRecordedBlake3() =
        let file = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a")

        for hash in [ null; ""; String.replicate 64 "G"; "../other" ] do
            file.Blake3Hash <- hash

            Assert.Throws<ArgumentException>(fun () -> Storage.getLocalObjectCacheFileName file |> ignore)
            |> ignore

    /// Refuse a missing digest before dispatching a whole file to another downloader.
    [<Test>]
    member _.ManifestDownloadRejectsMissingBlake3BeforeFallback() =
        task {
            let request: ManifestDownload.ManifestDownloadRequest =
                {
                    OwnerId = ""
                    OwnerName = ""
                    OrganizationId = ""
                    OrganizationName = ""
                    RepositoryId = ""
                    RepositoryName = ""
                    ReferenceId = Guid.Empty
                    FileVersion = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a")
                    OutputStream = None
                    CorrelationId = "missing-blake3"
                    ExpectedChunkingSuiteId = RabinChunking.SuiteName
                }

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri = fun _ -> failwith "Unexpected URI request."
                    DownloadContentBlock = fun _ _ -> failwith "Unexpected block request."
                }

            match! ManifestDownload.downloadFileWithClient client request with
            | Ok _ -> Assert.Fail "Missing BLAKE3 reached the whole-file fallback."
            | Error error -> Assert.That(error.Error, Does.Contain "BLAKE3")
        }

    /// Verifies that content block placement from uri uses configured account for custom blob endpoint.
    [<Test>]
    member _.ContentBlockPlacementFromUriUsesConfiguredAccountForCustomBlobEndpoint() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://cas.example.test")
                "configured-account"
                (Uri "https://cas.example.test/cas-container/cas/content/aaaaaaaa?sig=fake")
                (Some "etag-custom")

        Assert.That(placement.StorageAccountName, Is.EqualTo("configured-account"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("cas/content/aaaaaaaa"))
        Assert.That(placement.ETag, Is.EqualTo(Some "etag-custom"))

    /// Verifies that content block placement from production upload uri uses shard evidence fragment for custom blob endpoint.
    [<Test>]
    member _.ContentBlockPlacementFromProductionUploadUriUsesShardEvidenceFragmentForCustomBlobEndpoint() =
        let placement =
            Storage.contentBlockPlacementFromUri
                (Uri "https://cas.example.test/cas-container/staging/upload-sessions/session/content-blocks/aaaaaaaa?sig=fake#graceStorageAccount=cas-shard-a")
                (Some "etag-staged")

        Assert.That(placement.StorageAccountName, Is.EqualTo("cas-shard-a"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("staging/upload-sessions/session/content-blocks/aaaaaaaa"))
        Assert.That(placement.ETag, Is.EqualTo(Some "etag-staged"))

    /// Verifies that content block placement from cname endpoint uses shard evidence fragment.
    [<Test>]
    member _.ContentBlockPlacementFromCnameEndpointUsesShardEvidenceFragment() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://cas.cdn.example.test")
                "configured-account"
                (Uri "https://cas.cdn.example.test/cas-container/cas/content/bbbbbbbb?sig=fake#graceStorageAccount=cas-cname-shard")
                (Some "etag-cname")

        Assert.That(placement.StorageAccountName, Is.EqualTo("cas-cname-shard"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("cas/content/bbbbbbbb"))
        Assert.That(placement.ETag, Is.EqualTo(Some "etag-cname"))

    /// Verifies that content block placement from private link endpoint keeps private host and shard evidence.
    [<Test>]
    member _.ContentBlockPlacementFromPrivateLinkEndpointKeepsPrivateHostAndShardEvidence() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://cas-shard-a.privatelink.blob.core.windows.net")
                "configured-account"
                (Uri "https://cas-shard-a.privatelink.blob.core.windows.net/cas-container/cas/content/cccccccc?sig=fake#graceStorageAccount=cas-private-shard")
                None

        Assert.That(placement.StorageAccountName, Is.EqualTo("cas-private-shard"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("cas/content/cccccccc"))

    /// Verifies that content block placement from ip custom endpoint prefers shard fragment before path style parsing.
    [<Test>]
    member _.ContentBlockPlacementFromIpCustomEndpointPrefersShardFragmentBeforePathStyleParsing() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://10.10.0.15")
                "configured-account"
                (Uri "https://10.10.0.15/cas-container/staging/upload-sessions/session/content-blocks/aaaaaaaa?sig=fake#graceStorageAccount=cas-shard-ip")
                (Some "etag-ip")

        Assert.That(placement.StorageAccountName, Is.EqualTo("cas-shard-ip"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("staging/upload-sessions/session/content-blocks/aaaaaaaa"))
        Assert.That(placement.ETag, Is.EqualTo(Some "etag-ip"))

    /// Verifies that content block placement from azurite upload uri keeps path style parsing with shard fragment.
    [<Test>]
    member _.ContentBlockPlacementFromAzuriteUploadUriKeepsPathStyleParsingWithShardFragment() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "http://127.0.0.1:10000/devstoreaccount1")
                "configured-account"
                (Uri
                    "http://127.0.0.1:10000/devstoreaccount1/cas-container/staging/upload-sessions/session/content-blocks/aaaaaaaa?sig=fake#graceStorageAccount=devstoreaccount1")
                None

        Assert.That(placement.StorageAccountName, Is.EqualTo("devstoreaccount1"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("staging/upload-sessions/session/content-blocks/aaaaaaaa"))

    /// Verifies that content block placement from uri does not infer account from arbitrary custom host.
    [<Test>]
    member _.ContentBlockPlacementFromUriDoesNotInferAccountFromArbitraryCustomHost() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://configured.example.test")
                "configured-account"
                (Uri "https://tenant-storage.example.test/cas-container/cas/content/dddddddd?sig=fake")
                None

        Assert.That(placement.StorageAccountName, Is.EqualTo(String.Empty))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("cas/content/dddddddd"))
        Assert.That(placement.ETag, Is.EqualTo(None))

    /// Verifies that content block placement from uri keeps azure and azurite account evidence.
    [<Test>]
    member _.ContentBlockPlacementFromUriKeepsAzureAndAzuriteAccountEvidence() =
        let azurePlacement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "https://configured.example.test")
                "configured-account"
                (Uri "https://shardaccount.blob.core.windows.net/cas-container/cas/content/eeeeeeee?sig=fake")
                None

        let azuritePlacement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                (Uri "http://127.0.0.1:10000/devstoreaccount1")
                "configured-account"
                (Uri "http://127.0.0.1:10000/devstoreaccount1/cas-container/cas/content/ffffffff?sig=fake")
                None

        Assert.That(azurePlacement.StorageAccountName, Is.EqualTo("shardaccount"))
        Assert.That(string azurePlacement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(azurePlacement.ObjectKey, Is.EqualTo("cas/content/eeeeeeee"))
        Assert.That(azuritePlacement.StorageAccountName, Is.EqualTo("devstoreaccount1"))
        Assert.That(string azuritePlacement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(azuritePlacement.ObjectKey, Is.EqualTo("cas/content/ffffffff"))

    /// Verifies that content block placement from uri keeps standard account evidence without configured endpoint.
    [<Test>]
    member _.ContentBlockPlacementFromUriKeepsStandardAccountEvidenceWithoutConfiguredEndpoint() =
        let placement =
            Storage.contentBlockPlacementFromUriUsingConfiguredEndpoint
                null
                String.Empty
                (Uri "https://shardaccount.blob.core.windows.net/cas-container/cas/content/99999999?sig=fake")
                (Some "etag-standard")

        Assert.That(placement.StorageAccountName, Is.EqualTo("shardaccount"))
        Assert.That(string placement.StorageContainerName, Is.EqualTo("cas-container"))
        Assert.That(placement.ObjectKey, Is.EqualTo("cas/content/99999999"))
        Assert.That(placement.ETag, Is.EqualTo(Some "etag-standard"))

/// One file upload as the loopback listener received it.
type ReceivedUpload = { Body: byte array; ContentEncoding: string; UncompressedSize: string; Headers: Map<string, string> }

/// Uploads whole files to a loopback listener and checks the bytes that object storage would keep.
[<NonParallelizable>]
type WholeFileUploadSdkTests() =

    /// Computes the CRC-32 that RFC 1952 stores in a gzip trailer, because GZipStream does not report a missing trailer.
    static member private Crc32(bytes: byte array) =
        let mutable crc = 0xFFFFFFFFu

        for value in bytes do
            crc <- crc ^^^ uint32 value

            for _ in 1..8 do
                crc <- if (crc &&& 1u) = 1u then (crc >>> 1) ^^^ 0xEDB88320u else crc >>> 1

        ~~~crc

    /// Creates repeatable text that compresses poorly, so a large file needs several deflate blocks.
    static member private CreateText length =
        let alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 \n"
        let random = Random(1680)
        Array.init length (fun _ -> byte (alphabet[random.Next(alphabet.Length)]))

    /// Points the SDK at a temporary Repository root.
    static member private Configure root =
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)

        Directory.CreateDirectory graceDirectory |> ignore
        File.WriteAllText(Path.Combine(graceDirectory, Constants.GraceConfigFileName), "{}")

        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
        configuration.RepositoryName <- "repo"
        configuration.RootDirectory <- root
        configuration.StandardizedRootDirectory <- normalizeFilePath root
        configuration.GraceDirectory <- graceDirectory
        configuration.ObjectDirectory <- Path.Combine(graceDirectory, Constants.GraceObjectsDirectory)
        configuration.ConfigurationDirectory <- graceDirectory
        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
        configuration.IsPopulated <- true
        updateConfiguration configuration
        configuration

    /// Uploads content from the object cache after the working file has changed, and returns what the listener received.
    static member private Upload fileName isBinary (content: byte array) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-whole-file-upload-{Guid.NewGuid():N}")
            let previousDirectory = Environment.CurrentDirectory
            use port = new TcpListener(IPAddress.Loopback, 0)
            port.Start()
            let uri = $"http://127.0.0.1:{(port.LocalEndpoint :?> IPEndPoint).Port}"
            port.Stop()
            use listener = new HttpListener()
            listener.Prefixes.Add(uri + "/")
            listener.Start()
            use stop = new CancellationTokenSource()
            let uploads = ResizeArray<ReceivedUpload>()
            let expectedMetadata = Dictionary<string, string>()

            /// Reports every blob as missing and accepts every PUT.
            let serve () =
                task {
                    try
                        while true do
                            let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                            use response = context.Response
                            response.KeepAlive <- false
                            let request = context.Request

                            if request.HttpMethod = "PUT" then
                                use body = new MemoryStream()
                                do! request.InputStream.CopyToAsync body

                                uploads.Add
                                    {
                                        Body = body.ToArray()
                                        ContentEncoding = request.Headers["x-ms-blob-content-encoding"]
                                        UncompressedSize = request.Headers["x-ms-meta-UncompressedSize"]
                                        Headers =
                                            request.Headers.AllKeys
                                            |> Array.map (fun name -> name.ToLowerInvariant(), request.Headers[name])
                                            |> Map.ofArray
                                    }

                                response.StatusCode <- int HttpStatusCode.Created
                                response.Headers["ETag"] <- "\"loopback\""
                                response.Headers["Last-Modified"] <- "Tue, 01 Jan 2030 00:00:00 GMT"
                                response.Headers["x-ms-request-server-encrypted"] <- "true"
                            else
                                response.StatusCode <- int HttpStatusCode.NotFound
                                response.Headers["x-ms-error-code"] <- "BlobNotFound"

                            response.ContentLength64 <- 0L
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        ()
                }

            let server = serve ()

            try
                Directory.CreateDirectory root |> ignore
                Environment.CurrentDirectory <- root
                let configuration = WholeFileUploadSdkTests.Configure root

                let fileVersion =
                    FileVersion.CreateWithHashes
                        fileName
                        (Sha256Hash(byteArrayToString (SHA256.HashData(content).AsSpan())))
                        (Blake3Hash(ContentAddress.computeBlake3Hex content))
                        String.Empty
                        isBinary
                        (int64 content.Length)

                expectedMetadata["correlationid"] <- "whole-file-upload"
                expectedMetadata["ownerid"] <- string configuration.OwnerId
                expectedMetadata["organizationid"] <- string configuration.OrganizationId
                expectedMetadata["repositoryname"] <- string configuration.RepositoryName
                expectedMetadata["repositoryid"] <- string configuration.RepositoryId
                expectedMetadata["sha256hash"] <- string fileVersion.Sha256Hash
                expectedMetadata["blake3hash"] <- string fileVersion.Blake3Hash

                let cacheDirectory = Path.Combine(configuration.ObjectDirectory, fileName)
                Directory.CreateDirectory cacheDirectory |> ignore
                File.WriteAllBytes(Path.Combine(cacheDirectory, Storage.getLocalObjectCacheFileName fileVersion), content)
                File.WriteAllBytes(Path.Combine(root, fileName), Array.append content (Encoding.UTF8.GetBytes "edited after it was cached"))

                let blobUri = Uri($"{uri}/devstoreaccount1/container/{fileName}?sig=synthetic")
                let! result = Storage.SaveFileToObjectStorage configuration.RepositoryId fileVersion blobUri "whole-file-upload"

                match result with
                | Ok _ -> ()
                | Error error -> Assert.Fail($"The upload failed: {error.Error}")
            finally
                try
                    stop.Cancel()
                    server.GetAwaiter().GetResult()
                finally
                    // A listener failure must not leave its directory or configuration behind for later tests.
                    Environment.CurrentDirectory <- previousDirectory
                    resetConfiguration ()

                    if Directory.Exists root then
                        Directory.Delete(root, true)

            Assert.That(uploads.Count, Is.EqualTo(1), "The file should be uploaded in one request.")
            return uploads[0], expectedMetadata
        }

    /// A text file is stored as a complete gzip file, including its trailer, even when the file is empty or needs several blocks.
    [<TestCase(0)>]
    [<TestCase(100)>]
    [<TestCase(2000000)>]
    member _.TextUploadIsACompleteGzipFile(length: int) =
        task {
            let content = WholeFileUploadSdkTests.CreateText length
            let! upload, _ = WholeFileUploadSdkTests.Upload "notes.txt" false content

            Assert.That(upload.ContentEncoding, Is.EqualTo("gzip"))
            // A gzip file has a 10-byte header, at least 2 bytes of deflate data and an 8-byte trailer.
            Assert.That(upload.Body.Length, Is.GreaterThanOrEqualTo(20))

            use decompressed = new MemoryStream()
            use gzipStream = new GZipStream(new MemoryStream(upload.Body), CompressionMode.Decompress)
            do! gzipStream.CopyToAsync decompressed
            Assert.That((decompressed.ToArray() = content), Is.True, "The decompressed bytes should match the cached file.")

            let trailer = upload.Body.Length - 8
            Assert.That(BitConverter.ToUInt32(upload.Body, trailer), Is.EqualTo(WholeFileUploadSdkTests.Crc32 content))
            Assert.That(BitConverter.ToUInt32(upload.Body, trailer + 4), Is.EqualTo(uint32 length))

            if not (isNull upload.UncompressedSize) then
                Assert.That(upload.UncompressedSize, Is.EqualTo(string length), "A recorded size must describe the uploaded content.")
        }

    /// A binary file is stored exactly as it was cached.
    [<Test>]
    member _.BinaryUploadIsNotCompressed() =
        task {
            let content = Array.init 1000 byte
            let! upload, _ = WholeFileUploadSdkTests.Upload "image.bin" true content

            Assert.That(upload.ContentEncoding, Is.Null)
            Assert.That(upload.Body, Is.EqualTo(content))
        }

    /// With a managed identity, an upload link can't write blob tags unless Grace Server's role can, and Storage Blob Data
    /// Contributor can't. The upload sends its details as metadata only, with its content headers and no condition.
    [<TestCase("notes.txt", false, "text/plain")>]
    [<TestCase("image.bin", true, "application/octet-stream")>]
    member _.UploadSendsMetadataAndHeadersWithoutBlobTags(fileName: string, isBinary: bool, contentType: string) =
        task {
            let! upload, expectedMetadata = WholeFileUploadSdkTests.Upload fileName isBinary (WholeFileUploadSdkTests.CreateText 100)
            let metadataPrefix = "x-ms-meta-"

            let metadata =
                upload.Headers
                |> Map.toSeq
                |> Seq.filter (fun (name, _) -> name.StartsWith(metadataPrefix, StringComparison.Ordinal))
                |> Seq.map (fun (name, value) -> KeyValuePair(name.Substring metadataPrefix.Length, value))

            Assert.Multiple(fun () ->
                Assert.That(upload.Headers.ContainsKey "x-ms-tags", Is.False, "The upload must not write blob tags.")
                Assert.That(metadata, Is.EquivalentTo expectedMetadata)
                Assert.That(upload.Headers["x-ms-blob-content-type"], Is.EqualTo contentType)
                Assert.That(upload.Headers["x-ms-blob-cache-control"], Is.EqualTo Constants.BlobCacheControl)
                Assert.That(upload.Headers["x-ms-blob-content-disposition"], Does.StartWith "attachment; creation-date=")
                Assert.That(upload.Headers.ContainsKey "if-none-match", Is.False)
                Assert.That(upload.Headers.ContainsKey "if-match", Is.False))
        }

/// Exercises the Blob pipeline without opening a network connection.
type BlobTransferTimeoutTests() =

    /// Accept a buffered PUT slowly enough to require multiple renewals of the idle deadline.
    [<Test>]
    member _.WholeFilePutKeepsMovingPastTheIdleInterval() =
        task {
            let clock = FakeTimeProvider()
            let bytes = Array.init (4 * 65536) byte
            use received = new MemoryStream()

            use sink =
                { new MemoryStream() with
                    override _.WriteAsync(chunk: ReadOnlyMemory<byte>, token) =
                        clock.Advance(TimeSpan.FromSeconds 25.)
                        received.WriteAsync(chunk, token)
                }

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(request, token) =
                        task {
                            do! request.Content.CopyToAsync(sink, token)
                            token.ThrowIfCancellationRequested()
                            return new HttpResponseMessage(HttpStatusCode.Created)
                        }
                }

            use client = BlobTransfer.createClientWithClock clock handler BlobTransfer.idleTimeout "upload"
            use content = new ByteArrayContent(bytes)
            let start = clock.GetUtcNow()
            use! response = client.PutAsync("https://example.invalid/file", content)
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.Created)
            Assert.That(clock.GetUtcNow() - start, Is.GreaterThan BlobTransfer.idleTimeout)
            Assert.That(received.ToArray(), Is.EqualTo bytes)
        }

    /// A ContentBlock has time to send its bytes and a finite deadline across retries.
    [<Test>]
    member _.ContentBlockUploadCanOutlastAnOrdinaryRequest() =
        task {
            let clock = FakeTimeProvider()
            let bytes = Array.init 131072 byte
            use received = new MemoryStream()

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(request, token) =
                        task {
                            use! payload = request.Content.ReadAsStreamAsync(token)
                            let chunk = Array.zeroCreate<byte> 65536

                            for _ in 1..2 do
                                clock.Advance(TimeSpan.FromSeconds 8.)
                                do! payload.ReadExactlyAsync(chunk.AsMemory(), token)
                                do! received.WriteAsync(chunk.AsMemory(), token)

                            return new HttpResponseMessage(HttpStatusCode.Created)
                        }
                }

            use ordinary = getHttpClient "block"
            use client = new HttpClient(handler, false, Timeout = ordinary.Timeout)
            use deadline = Storage.contentBlockUploadDeadline clock client bytes.Length
            use content = new ByteArrayContent(bytes)
            let start = clock.GetUtcNow()
            use! response = client.PutAsync("https://example.invalid/block", content, deadline.Token)
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.Created)
            Assert.That(received.ToArray(), Is.EqualTo bytes)
            // HttpClient uses wall time, so compare its actual budget with the simulated duration.
            Assert.That(client.Timeout, Is.GreaterThan(clock.GetUtcNow() - start))
            clock.Advance(ordinary.Timeout)
            Assert.That(deadline.IsCancellationRequested, Is.False)
            clock.Advance(TimeSpan.FromSeconds 60.)
            Assert.That(deadline.IsCancellationRequested, Is.True)
        }

    /// The first read shares the header wait. Each completed byte then renews the idle interval.
    [<TestCase(20, true)>]
    [<TestCase(45, false)>]
    member _.DownloadProgressAfterDelayedHeaders(headerSeconds: int, succeeds: bool) =
        task {
            let clock = FakeTimeProvider()

            use body =
                { new MemoryStream([| 1uy; 2uy; 3uy |]) with
                    override this.ReadAsync(buffer: Memory<byte>, token) =
                        clock.Advance(TimeSpan.FromSeconds 25.)
                        token.ThrowIfCancellationRequested()
                        base.ReadAsync(buffer.Slice(0, 1), token)
                }

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, token) =
                        clock.Advance(TimeSpan.FromSeconds(float headerSeconds))
                        token.ThrowIfCancellationRequested()
                        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StreamContent(body)))
                }

            use client = BlobTransfer.createClientWithClock clock handler BlobTransfer.idleTimeout "download"
            use! response = client.GetAsync("https://example.invalid/block", HttpCompletionOption.ResponseHeadersRead)
            use! stream = response.Content.ReadAsStreamAsync()
            let bytes = Array.zeroCreate<byte> 3

            try
                for i in 0..2 do
                    let! count = stream.ReadAsync(bytes.AsMemory(i))
                    Assert.That(count, Is.EqualTo 1)

                Assert.That(succeeds, Is.True)
                Assert.That(bytes, Is.EqualTo([| 1uy; 2uy; 3uy |]))
            with :? IOException as ex ->
                Assert.That(succeeds, Is.False)
                Assert.That(ex.InnerException, Is.TypeOf<TimeoutException>())
                Assert.That(body.Position, Is.Zero)
        }

    /// A slow request should outlive the Release Grace timeout and still honor caller cancellation.
    [<Test>]
    member _.SlowTransferCanBeCancelledAfterFifteenSeconds() =
        task {
            let clock = FakeTimeProvider()
            use ordinary = ClientIdentity.getHttpClient "ordinary"
#if !DEBUG
            Assert.That(ordinary.Timeout, Is.EqualTo(TimeSpan.FromSeconds 15.0))
#endif
            let entered = TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, token) =
                        entered.SetResult token

                        task {
                            do! Task.Delay(Timeout.Infinite, token)
                            return new HttpResponseMessage()
                        }
                }

            use client = BlobTransfer.createClientWithClock clock handler BlobTransfer.idleTimeout "slow"
            Assert.That(client.Timeout, Is.EqualTo(Timeout.InfiniteTimeSpan))
            use transport = new Azure.Core.Pipeline.HttpClientTransport(client)
            use caller = new CancellationTokenSource()
            let options = Azure.Storage.Blobs.BlobClientOptions(Transport = transport)
            options.Retry.MaxRetries <- 0
            let blob = Azure.Storage.Blobs.BlobClient(Uri "https://example.invalid/container/blob", options)
            let pending = blob.ExistsAsync(caller.Token)
            let! token = entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
            clock.Advance(TimeSpan.FromSeconds 16.)
            Assert.That(token.IsCancellationRequested, Is.False)
            caller.Cancel()
            Assert.That(token.IsCancellationRequested, Is.True)

            try
                let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.0)
                Assert.Fail("The cancelled transfer completed.")
            with :? OperationCanceledException ->
                ()
        }


    /// Azure should retry a stalled request and report failure when the retry budget runs out.
    [<Test>]
    member _.IdleDeadlineEndsStalledTransfers() =
        task {
            let clock = FakeTimeProvider()
            let mutable attempts = 0

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, token) =
                        Interlocked.Increment(&attempts) |> ignore
                        clock.Advance(BlobTransfer.idleTimeout)

                        task {
                            do! Task.Delay(Timeout.Infinite, token)
                            return new HttpResponseMessage()
                        }
                }

            use client = BlobTransfer.createClientWithClock clock handler BlobTransfer.idleTimeout "retry"
            use transport = new Azure.Core.Pipeline.HttpClientTransport(client)
            let options = Azure.Storage.Blobs.BlobClientOptions(Transport = transport)
            options.Retry.NetworkTimeout <- Timeout.InfiniteTimeSpan
            options.Retry.Delay <- TimeSpan.Zero
            options.Retry.MaxRetries <- 1
            let blob = Azure.Storage.Blobs.BlobClient(Uri "https://example.invalid/container/blob", options)

            try
                let! _ = blob.ExistsAsync().WaitAsync(TimeSpan.FromSeconds 5.0)
                Assert.Fail("The stalled request succeeded.")
            with :? AggregateException as error ->
                Assert.That(error.InnerExceptions.Count, Is.EqualTo 2)

            Assert.That(attempts, Is.EqualTo 2)
        }

/// Uses a real TCP connection without starting Grace or contacting object storage.
[<NonParallelizable>]
type BlobIdleTests() =
    /// A peer that stops during TLS, upload, response headers or download must release the pending operation.
    [<TestCase("tls")>]
    [<TestCase("write")>]
    [<TestCase("putHeaders")>]
    [<TestCase("getHeaders")>]
    [<TestCase("body")>]
    [<TestCase("caller")>]
    member _.StalledConnection(phase: string) =
        task {
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()
            use sockets = new SocketsHttpHandler(UseProxy = false)
            use client = BlobTransfer.createClient sockets (TimeSpan.FromSeconds 2.) "stall"
            use caller = new CancellationTokenSource()
            let scheme = if phase = "tls" then "https" else "http"
            let url = $"{scheme}://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}/blob"
            let put = phase = "write" || phase = "putHeaders"
            use request = new HttpRequestMessage((if put then HttpMethod.Put else HttpMethod.Get), url)

            if put then
                request.Content <- new ByteArrayContent(Array.zeroCreate (if phase = "write" then 32 * 1024 * 1024 else 3))

            let pending =
                task {
                    use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, caller.Token)
                    let! _ = response.Content.ReadAsByteArrayAsync(caller.Token)
                    return ()
                }

            use guard = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
            use! peer = listener.AcceptTcpClientAsync(guard.Token)
            use stream = peer.GetStream()

            if phase <> "tls" then
                let mutable tail = 0
                let one = Array.zeroCreate<byte> 1

                while tail <> 0x0d0a0d0a do
                    do! stream.ReadExactlyAsync(one.AsMemory(), guard.Token)
                    tail <- (tail <<< 8) ||| int one[0]

                if phase = "putHeaders" then
                    do! stream.ReadExactlyAsync(Memory<byte>(Array.zeroCreate 3), guard.Token)

                if phase = "body" || phase = "caller" then
                    do! stream.WriteAsync((Encoding.ASCII.GetBytes "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nx").AsMemory(), guard.Token)

            if phase = "caller" then
                caller.CancelAfter(100)

            try
                do! pending.WaitAsync(guard.Token)
                Assert.Fail("The stalled transfer completed.")
            with
            | :? OperationCanceledException when caller.IsCancellationRequested && not guard.IsCancellationRequested -> ()
            | ex when phase <> "caller" && (ex.GetBaseException() :? TimeoutException) -> ()
        }

    /// A buffered write must report partial progress even if the caller supplies the entire payload at once.
    [<Test>]
    member _.BufferedWriteAndReadOverloads() =
        task {
            let clock = FakeTimeProvider()
            use deadline = new BlobTransfer.Deadline(clock, BlobTransfer.idleTimeout, CancellationToken.None)
            use buffer = new MemoryStream()

            use sink =
                { new MemoryStream() with
                    override _.WriteAsync(bytes: ReadOnlyMemory<byte>, token) =
                        ValueTask(
                            task {
                                clock.Advance(TimeSpan.FromSeconds 25.)
                                do! buffer.WriteAsync(bytes, token)
                            }
                            :> Task
                        )
                }

            use output = new BlobTransfer.ProgressStream(sink, deadline, None)
            let bytes = Array.create (4 * 65536) 42uy
            do! output.WriteAsync(bytes, 0, bytes.Length, CancellationToken.None)
            output.Write(bytes, 0, 1)
            output.Write(bytes.AsSpan(0, 1))
            output.WriteByte(42uy)
            do! output.WriteAsync(bytes.AsMemory(0, 1))
            Assert.That(buffer.Length, Is.EqualTo(int64 bytes.Length + 4L))
            buffer.Position <- 0L
            use input = new BlobTransfer.ProgressStream(buffer, deadline, Some(new ByteArrayContent(bytes)))
            Assert.That(input.ReadByte(), Is.EqualTo 42)
            Assert.That(input.Read(bytes, 0, 1), Is.EqualTo 1)
            Assert.That(input.Read(bytes.AsSpan(0, 1)), Is.EqualTo 1)
            let! n = input.ReadAsync(bytes, 0, 1, CancellationToken.None)
            let! m = input.ReadAsync(bytes.AsMemory(0, 1))
            Assert.That(n + m, Is.EqualTo 2)
            Assert.That(deadline.Token.IsCancellationRequested, Is.False)
        }


    /// Let Azure resume an interrupted download. The second response takes longer than one interval in total.
    [<Test>]
    member _.ResumesAfterPartialBodyStalls() =
        task {
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()
            use sockets = new SocketsHttpHandler(UseProxy = false)
            use client = BlobTransfer.createClient sockets (TimeSpan.FromSeconds 2.) "resume"
            use transport = new Azure.Core.Pipeline.HttpClientTransport(client)
            let options = Azure.Storage.Blobs.BlobClientOptions(Transport = transport)
            options.Retry.NetworkTimeout <- Timeout.InfiniteTimeSpan
            options.Retry.Delay <- TimeSpan.Zero
            use guard = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
            let uri = Uri $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}/container/blob"
            let pending = Azure.Storage.Blobs.BlobClient(uri, options).DownloadContentAsync(guard.Token)

            /// Consume headers without buffering any subsequent response.
            let readRequest (peer: TcpClient) =
                task {
                    use reader = new StreamReader(peer.GetStream(), Encoding.ASCII, false, 1024, true)
                    let mutable line = "start"
                    let mutable range = false

                    while not (String.IsNullOrEmpty line) do
                        let! next = reader.ReadLineAsync(guard.Token)
                        line <- next

                        if not (isNull line) && line.EndsWith("bytes=1-", StringComparison.Ordinal) then
                            range <- true

                    return range
                }

            use! first = listener.AcceptTcpClientAsync(guard.Token)
            let! _ = readRequest first
            let headers = "ETag: \"test\"\r\nLast-Modified: Tue, 01 Jan 2030 00:00:00 GMT\r\n"
            let partial = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\n{headers}Content-Length: 4\r\n\r\na")
            do! first.GetStream().WriteAsync(partial.AsMemory(), guard.Token)
            use! second = listener.AcceptTcpClientAsync(guard.Token)
            let! resumed = readRequest second
            Assert.That(resumed, Is.True)
            let rest = Encoding.ASCII.GetBytes($"HTTP/1.1 206 Partial Content\r\n{headers}Content-Range: bytes 1-3/4\r\nContent-Length: 3\r\n\r\n")
            do! second.GetStream().WriteAsync(rest.AsMemory(), guard.Token)

            for b in Encoding.ASCII.GetBytes "bcd" do
                do! Task.Delay(800, guard.Token)
                do! second.GetStream().WriteAsync((Memory<byte>([| b |])), guard.Token)

            let! result = pending
            Assert.That(result.Value.Content.ToString(), Is.EqualTo "abcd")
            Assert.That(listener.Pending(), Is.False)
        }
