namespace Grace.CLI.Tests

open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Net.Http
open System.Threading.Tasks
open System.Security.Cryptography
open System.Text
open System.Threading

/// Exercises storage sdk behavior.
[<Parallelizable(ParallelScope.All)>]
type StorageSdkTests() =

    /// A deserialized FileVersion must not select a SHA-only name or insert malformed text into a path.
    [<Test>]
    member _.CacheNameRejectsInvalidRecordedBlake3() =
        let file = FileVersion(RelativePath = "a.bin", Sha256Hash = String.replicate 64 "a")

        for hash in
            [
                null
                ""
                String.replicate 64 "G"
                "../other"
            ] do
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
type ReceivedUpload = { Body: byte array; ContentEncoding: string; UncompressedSize: string }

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
                                    }

                                response.StatusCode <- int HttpStatusCode.Created
                                response.Headers[ "ETag" ] <- "\"loopback\""
                                response.Headers[ "Last-Modified" ] <- "Tue, 01 Jan 2030 00:00:00 GMT"
                                response.Headers[ "x-ms-request-server-encrypted" ] <- "true"
                            else
                                response.StatusCode <- int HttpStatusCode.NotFound
                                response.Headers[ "x-ms-error-code" ] <- "BlobNotFound"

                            response.ContentLength64 <- 0L
                    with
                    | :? OperationCanceledException when stop.IsCancellationRequested -> ()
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

                    if Directory.Exists root then Directory.Delete(root, true)

            Assert.That(uploads.Count, Is.EqualTo(1), "The file should be uploaded in one request.")
            return uploads[0]
        }

    /// A text file is stored as a complete gzip file, including its trailer, even when the file is empty or needs several blocks.
    [<TestCase(0)>]
    [<TestCase(100)>]
    [<TestCase(2000000)>]
    member _.TextUploadIsACompleteGzipFile(length: int) =
        task {
            let content = WholeFileUploadSdkTests.CreateText length
            let! upload = WholeFileUploadSdkTests.Upload "notes.txt" false content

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
            let! upload = WholeFileUploadSdkTests.Upload "image.bin" true content

            Assert.That(upload.ContentEncoding, Is.Null)
            Assert.That(upload.Body, Is.EqualTo(content))
        }

/// Exercises the Blob pipeline without opening a network connection.
type BlobTransferTimeoutTests() =

    /// A slow request should outlive the Release Grace timeout and still honor caller cancellation.
    [<Test>]
    member _.SlowTransferCanBeCancelledAfterFifteenSeconds() =
        task {
            use ordinary = getHttpClient "ordinary"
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

            use client = new HttpClient(handler, Timeout = ordinary.Timeout)
            use transport = Storage.createBlobTransferTransport client
            use caller = new CancellationTokenSource()
            let options = Azure.Storage.Blobs.BlobClientOptions(Transport = transport)
            options.Retry.MaxRetries <- 0
            let blob = Azure.Storage.Blobs.BlobClient(Uri "https://example.invalid/container/blob", options)
            let pending = blob.ExistsAsync(caller.Token)
            let! token = entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
            do! Task.Delay(TimeSpan.FromSeconds 16.0)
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
    member _.NetworkTimeoutEndsStalledTransfers() =
        task {
            let mutable attempts = 0

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, token) =
                        Interlocked.Increment(&attempts) |> ignore

                        task {
                            do! Task.Delay(Timeout.Infinite, token)
                            return new HttpResponseMessage()
                        }
                }

            use client = new HttpClient(handler)
            use transport = Storage.createBlobTransferTransport client
            let options = Azure.Storage.Blobs.BlobClientOptions(Transport = transport)
            options.Retry.NetworkTimeout <- TimeSpan.FromMilliseconds 200.0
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
