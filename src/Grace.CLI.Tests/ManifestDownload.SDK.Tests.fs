namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Services
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading.Tasks

/// Exercises manifest download sdk behavior.
[<NonParallelizable>]
type ManifestDownloadSdkTests() =
    static member private PseudoRandomBytes length =
        let bytes = Array.zeroCreate<byte> length
        /// Tracks state changes so this scenario can assert the resulting side effect explicitly.
        let mutable state = 0x7843ac21u

        for index in 0 .. length - 1 do
            state <- state ^^^ (state <<< 13)
            state <- state ^^^ (state >>> 17)
            state <- state ^^^ (state <<< 5)
            bytes[index] <- byte (state &&& 0xffu)

        bytes

    static member private BinaryPolicy thresholdBytes = { ManifestEligibilityPolicy.Default with ThresholdBytes = thresholdBytes; BinaryScanBytes = 16 }

    static member private ComputeSha256Hash(bytes: byte array) = Sha256Hash(byteArrayToString (SHA256.HashData(bytes).AsSpan()))

    static member private ManifestFor(plan: LocalPlanner.LocalFilePlan) =
        match plan.ManifestAddress with
        | None -> failwith "Expected manifest-backed plan."
        | Some manifestAddress ->
            let blocks =
                plan.Blocks
                |> Array.map (fun block -> ContentBlock.Create(block.Address, block.Offset, block.Size))
                |> List.ofArray

            FileManifest.Create(manifestAddress, plan.ChunkingSuiteId, plan.FileContentHash, plan.ExpectedSize, blocks)

    static member private EncodeBlocks(plan: LocalPlanner.LocalFilePlan) =
        let blocks = Dictionary<ContentBlockAddress, byte array>()

        for uploadPlan in plan.ContentBlockUploads do
            let block = plan.Blocks[uploadPlan.BlockIndex]

            let chunks =
                block.ChunkIndexes
                |> Array.map (fun chunkIndex ->
                    let chunk = plan.Chunks[chunkIndex]
                    let offset = chunk.Offset - block.Offset
                    ContentBlockFormat.createChunk offset (Array.sub uploadPlan.Bytes (int offset) chunk.Length))

            match ContentBlockFormat.encode chunks with
            | Error error -> failwith $"Failed to encode test ContentBlock: {error}."
            | Ok encodedBlock -> blocks[encodedBlock.Address] <- encodedBlock.Payload

        blocks

    static member private CreateManifestFileVersion relativePath payload manifest =
        let fileVersion =
            FileVersion.CreateWithHashes
                relativePath
                (ManifestDownloadSdkTests.ComputeSha256Hash payload)
                (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                String.Empty
                true
                (int64 payload.Length)

        fileVersion.ContentReference <- FileContentReference.FileManifest manifest
        fileVersion

    static member private CreateRequest fileVersion correlationId : ManifestDownload.ManifestDownloadRequest =
        {
            OwnerId = "22222222-2222-2222-2222-222222222222"
            OwnerName = "owner"
            OrganizationId = "33333333-3333-3333-3333-333333333333"
            OrganizationName = "org"
            RepositoryId = "11111111-1111-1111-1111-111111111111"
            RepositoryName = "repo"
            ReferenceId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            FileVersion = fileVersion
            OutputStream = None
            CorrelationId = correlationId
            ExpectedChunkingSuiteId = ChunkingSuiteId RabinChunking.SuiteName
        }

    static member private ConfigureForRoot root =
        let graceDirectory = System.IO.Path.Combine(root, Constants.GraceConfigDirectory)

        System.IO.Directory.CreateDirectory(graceDirectory) |> ignore

        let graceConfigPath = System.IO.Path.Combine(graceDirectory, Constants.GraceConfigFileName)

        if not (System.IO.File.Exists(graceConfigPath)) then
            System.IO.File.WriteAllText(graceConfigPath, "{}")

        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.Parse("22222222-2222-2222-2222-222222222222")
        configuration.OwnerName <- "owner"
        configuration.OrganizationId <- Guid.Parse("33333333-3333-3333-3333-333333333333")
        configuration.OrganizationName <- "org"
        configuration.RepositoryId <- Guid.Parse("11111111-1111-1111-1111-111111111111")
        configuration.RepositoryName <- "repo"
        configuration.RootDirectory <- root
        configuration.StandardizedRootDirectory <- normalizeFilePath root
        configuration.GraceDirectory <- graceDirectory
        configuration.ObjectDirectory <- System.IO.Path.Combine(configuration.GraceDirectory, Constants.GraceObjectsDirectory)
        configuration.ConfigurationDirectory <- configuration.GraceDirectory
        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
        configuration.IsPopulated <- true
        updateConfiguration configuration
        configuration

    static member private WithTempConfiguration(action: string -> Task<'T>) =
        task {
            let root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"grace-manifest-download-{Guid.NewGuid():N}")
            let previousDirectory = Environment.CurrentDirectory

            try
                System.IO.Directory.CreateDirectory(root) |> ignore

                Environment.CurrentDirectory <- root

                ManifestDownloadSdkTests.ConfigureForRoot root |> ignore

                return! action root
            finally
                Environment.CurrentDirectory <- previousDirectory

                resetConfiguration ()

                if System.IO.Directory.Exists(root) then
                    try
                        System.IO.Directory.Delete(root, true)
                    with _ ->
                        ()
        }

    /// Verifies that manifest download resolves blocks and reconstructs original bytes.
    [<Test>]
    member _.ManifestDownloadResolvesBlocksAndReconstructsOriginalBytes() =
        task {
            let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 4uy

            let plan = LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

            let manifest = ManifestDownloadSdkTests.ManifestFor plan
            let blockPayloads = ManifestDownloadSdkTests.EncodeBlocks plan
            let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "large.bin" payload manifest
            let requestedBlocks = ResizeArray<ContentBlockAddress>()
            let downloadedBlocks = ResizeArray<ContentBlockAddress>()
            let correlationId = "corr-sdk-manifest-download"
            use outputStream = new MemoryStream()

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri =
                        fun parameters ->
                            requestedBlocks.Add(parameters.ContentBlockAddress)
                            Assert.That(parameters.ReferenceId, Is.EqualTo(Guid.Parse("44444444-4444-4444-4444-444444444444")))
                            Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                            Assert.That(parameters.Sha256Hash, Is.EqualTo(fileVersion.Sha256Hash))
                            Assert.That(parameters.Blake3Hash, Is.EqualTo(fileVersion.Blake3Hash))
                            Assert.That(parameters.ManifestAddress, Is.EqualTo(manifest.ManifestAddress))
                            Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{parameters.ContentBlockAddress}" correlationId))
                    DownloadContentBlock =
                        fun contentBlockAddress uri ->
                            Assert.That(uri.AbsoluteUri, Does.Contain(contentBlockAddress))
                            downloadedBlocks.Add(contentBlockAddress)
                            Task.FromResult(Ok(GraceReturnValue.Create blockPayloads[contentBlockAddress] correlationId))
                }

            let request = { ManifestDownloadSdkTests.CreateRequest fileVersion correlationId with OutputStream = Some outputStream }

            let! result = ManifestDownload.downloadFileWithClient client request

            match result with
            | Error error -> Assert.Fail(error.Error)
            | Ok returnValue ->
                Assert.That(returnValue.ReturnValue.UsedManifestDownload, Is.True)
                Assert.That(returnValue.ReturnValue.BytesWritten, Is.EqualTo(payload.LongLength))
                let downloadedBytes = outputStream.ToArray()
                Assert.That(downloadedBytes.Length, Is.EqualTo(payload.Length))
                Assert.That(Array.forall2 (=) downloadedBytes payload, Is.True)

                let expectedBlocks = manifest.Blocks |> Seq.map (fun block -> block.Address) |> Seq.toArray

                Assert.That(requestedBlocks.ToArray() = expectedBlocks, Is.True)
                Assert.That(downloadedBlocks.ToArray() = expectedBlocks, Is.True)
        }

    /// Verifies that manifest download requests only manifest identity for each block uri.
    [<Test>]
    member _.ManifestDownloadRequestsOnlyManifestIdentityForEachBlockUri() =
        task {
            let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 9uy

            let plan = LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

            let manifest = ManifestDownloadSdkTests.ManifestFor plan
            let blockPayloads = ManifestDownloadSdkTests.EncodeBlocks plan
            let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "identity-only-large.bin" payload manifest
            /// Tracks request Count changes so this scenario can assert the resulting side effect explicitly.
            let mutable requestCount = 0
            let correlationId = "corr-sdk-manifest-download-identity-only"
            use outputStream = new MemoryStream()

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri =
                        fun parameters ->
                            requestCount <- requestCount + 1
                            Assert.That(parameters.ManifestAddress, Is.EqualTo(manifest.ManifestAddress))
                            Assert.That(parameters.StoragePoolId, Is.EqualTo(manifest.StoragePoolId))
                            Assert.That(parameters.ContentBlockAddress, Is.Not.EqualTo(String.Empty))
                            Assert.That(parameters.ReferenceId, Is.EqualTo(Guid.Parse("44444444-4444-4444-4444-444444444444")))
                            Assert.That(parameters.AuthorizedScope, Is.EqualTo(fileVersion.RelativePath))
                            let manifestProperty = parameters.GetType().GetProperty("Manifest")
                            Assert.That(manifestProperty, Is.Null)
                            let blocksProperty = parameters.GetType().GetProperty("Blocks")
                            Assert.That(blocksProperty, Is.Null)
                            Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{parameters.ContentBlockAddress}" correlationId))
                    DownloadContentBlock =
                        fun contentBlockAddress _ -> Task.FromResult(Ok(GraceReturnValue.Create blockPayloads[contentBlockAddress] correlationId))
                }

            let request = { ManifestDownloadSdkTests.CreateRequest fileVersion correlationId with OutputStream = Some outputStream }

            let! result = ManifestDownload.downloadFileWithClient client request

            match result with
            | Error error -> Assert.Fail(error.Error)
            | Ok returnValue ->
                Assert.That(returnValue.ReturnValue.DownloadedBlockCount, Is.EqualTo(manifest.Blocks.Count))
                Assert.That(requestCount, Is.EqualTo(manifest.Blocks.Count))
        }

    /// Verifies that whole file content download uses compatibility fallback without resolving blocks.
    [<Test>]
    member _.WholeFileContentDownloadUsesCompatibilityFallbackWithoutResolvingBlocks() =
        task {
            let payload = ManifestDownloadSdkTests.PseudoRandomBytes 128

            let fileVersion =
                FileVersion.CreateWithHashes
                    "small.txt"
                    (ManifestDownloadSdkTests.ComputeSha256Hash payload)
                    (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                    String.Empty
                    false
                    (int64 payload.Length)

            let correlationId = "corr-sdk-manifest-download-whole-file"

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri =
                        fun _ ->
                            Assert.Fail("WholeFileContent downloads must not resolve ContentBlock download URIs.")
                            Task.FromResult(Error(GraceError.Create "unexpected" correlationId))
                    DownloadContentBlock =
                        fun _ _ ->
                            Assert.Fail("WholeFileContent downloads must not download ContentBlock payloads.")
                            Task.FromResult(Error(GraceError.Create "unexpected" correlationId))
                }

            let! result = ManifestDownload.downloadFileWithClient client (ManifestDownloadSdkTests.CreateRequest fileVersion correlationId)

            match result with
            | Error error -> Assert.Fail(error.Error)
            | Ok returnValue ->
                Assert.That(returnValue.ReturnValue.UsedManifestDownload, Is.False)
                Assert.That(returnValue.ReturnValue.BytesWritten, Is.EqualTo(0L))
                Assert.That(returnValue.ReturnValue.DownloadedBlockCount, Is.EqualTo(0))
        }

    /// Verifies that cli object download preserves manifest reference before choosing download path.
    [<Test>]
    member _.CliObjectDownloadPreservesManifestReferenceBeforeChoosingDownloadPath() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
                payload[0] <- 6uy

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let manifest = ManifestDownloadSdkTests.ManifestFor plan
                let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "cli-large.bin" payload manifest
                let localFileVersion = fileVersion.ToLocalFileVersion DateTime.UtcNow
                let downloadFile = Services.objectStorageDownloadFileFromFileVersion fileVersion

                Assert.That(localFileVersion.ToFileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.WholeFileContent))

                Assert.That(
                    (Services.fileVersionForObjectStorageDownload downloadFile).ContentReference.ReferenceType,
                    Is.EqualTo(FileContentReferenceType.FileManifest)
                )

                let getDownloadUriParameters =
                    GetDownloadUriParameters(
                        OwnerId = String.Empty,
                        OwnerName = Current().OwnerName,
                        OrganizationId = String.Empty,
                        OrganizationName = Current().OrganizationName,
                        RepositoryId = String.Empty,
                        RepositoryName = Current().RepositoryName,
                        CorrelationId = "corr-cli-manifest-download"
                    )

                /// Tracks manifest Path Taken changes so this scenario can assert the resulting side effect explicitly.
                let mutable manifestPathTaken = false

                /// Builds manifest download test data used to exercise CLI manifest Download behavior.
                let manifestDownload (request: ManifestDownload.ManifestDownloadRequest) =
                    manifestPathTaken <- true
                    Assert.That(request.OwnerId, Is.EqualTo(String.Empty))
                    Assert.That(request.OrganizationId, Is.EqualTo(String.Empty))
                    Assert.That(request.RepositoryId, Is.EqualTo(String.Empty))
                    Assert.That(request.FileVersion.ContentReference.ReferenceType, Is.EqualTo(FileContentReferenceType.FileManifest))
                    Assert.That(request.FileVersion.ContentReference.Manifest, Is.EqualTo(Some manifest))

                    match request.OutputStream with
                    | None -> Assert.Fail("Manifest-backed CLI downloads must provide an output stream.")
                    | Some outputStream -> outputStream.Write(payload, 0, payload.Length)

                    let result: ManifestDownload.ManifestDownloadResult =
                        {
                            FileVersion = request.FileVersion
                            Manifest = Some manifest
                            BytesWritten = payload.LongLength
                            DownloadedBlockCount = manifest.Blocks.Count
                            UsedManifestDownload = true
                        }

                    Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

                /// Builds whole file download test data used to exercise CLI manifest Download behavior.
                let wholeFileDownload _ _ _ =
                    Assert.Fail("Manifest-backed CLI downloads must not use the WholeFileContent object-storage path.")
                    Task.FromResult(Error(GraceError.Create "unexpected whole-file download" getDownloadUriParameters.CorrelationId))

                let! result =
                    Services.downloadFilesFromObjectStorageWithClients
                        manifestDownload
                        wholeFileDownload
                        getDownloadUriParameters
                        [| downloadFile |]
                        getDownloadUriParameters.CorrelationId

                match result with
                | Error error -> Assert.Fail(error)
                | Ok() ->
                    Assert.That(manifestPathTaken, Is.True)
                    Assert.That(System.IO.File.Exists(localFileVersion.FullObjectPath), Is.True)
                    let downloadedBytes = System.IO.File.ReadAllBytes(localFileVersion.FullObjectPath)
                    Assert.That(downloadedBytes.Length, Is.EqualTo(payload.Length))
                    Assert.That(Array.forall2 (=) downloadedBytes payload, Is.True)
            })

    /// Retry beside a partial sibling with either a missing final file or a same-size corrupt one.
    [<TestCase("text", false)>]
    [<TestCase("text", true)>]
    [<TestCase("binary", false)>]
    [<TestCase("binary", true)>]
    [<TestCase("manifest", false)>]
    [<TestCase("manifest", true)>]
    member _.CliIgnoresInterruptedSibling(kind: string, corrupt: bool) =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload =
                    if kind = "text" then
                        System.Text.Encoding.UTF8.GetBytes("Grace text sample")
                    elif kind = "manifest" then
                        // Exceed the planner's 1.5 MiB maximum block size.
                        ManifestDownloadSdkTests.PseudoRandomBytes(2 * 1024 * 1024)
                    else
                        ManifestDownloadSdkTests.PseudoRandomBytes 220000

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let version =
                    if kind = "manifest" then
                        let manifest = ManifestDownloadSdkTests.ManifestFor plan
                        Assert.That(manifest.Blocks.Count, Is.GreaterThan 1)
                        ManifestDownloadSdkTests.CreateManifestFileVersion "retry.bin" payload manifest
                    else
                        let hash = Blake3Hash(ContentAddress.computeBlake3Hex payload)

                        FileVersion.CreateWithHashes
                            "retry"
                            (ManifestDownloadSdkTests.ComputeSha256Hash payload)
                            hash
                            String.Empty
                            (kind = "binary")
                            payload.LongLength

                let file = Services.objectStorageDownloadFileFromFileVersion version
                let path = file.LocalFileVersion.FullObjectPath
                let parent = Path.GetDirectoryName path
                Directory.CreateDirectory parent |> ignore
                let orphan = Path.Combine(parent, $"{Guid.NewGuid():N}.tmp")
                let partial = payload[0 .. payload.Length / 2]
                File.WriteAllBytes(orphan, partial)
                let mutable calls = 0

                /// Supply decoded bytes directly, bypassing the SDK's transfer, verification and publication.
                let whole _ _ correlationId =
                    calls <- calls + 1

                    if kind = "manifest" then
                        failwith "Unexpected whole-file fallback."

                    File.WriteAllBytes(path, payload)
                    Task.FromResult(Ok(GraceReturnValue.Create "downloaded" correlationId))

                /// Reconstruct blocks through the SDK with in-memory responses.
                let manifest (request: ManifestDownload.ManifestDownloadRequest) =
                    calls <- calls + 1

                    if kind <> "manifest" then
                        failwith "Unexpected manifest."

                    let blocks = ManifestDownloadSdkTests.EncodeBlocks plan

                    let client: ManifestDownload.ManifestDownloadClient =
                        {
                            GetContentBlockDownloadUri =
                                fun p -> Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{p.ContentBlockAddress}" request.CorrelationId))
                            DownloadContentBlock = fun address _ -> Task.FromResult(Ok(GraceReturnValue.Create blocks[address] request.CorrelationId))
                        }

                    ManifestDownload.downloadFileWithClient client request

                /// Ask for the same FileVersion on every attempt.
                let fetch () = Services.downloadFilesFromObjectStorageWithClients manifest whole (GetDownloadUriParameters()) [| file |] "retry"

                let providers =
                    [
                        ObjectStorageProvider.Unknown
                        ObjectStorageProvider.AWSS3
                        ObjectStorageProvider.GoogleCloudStorage
                    ]

                let damaged = Array.copy payload
                damaged[0] <- damaged[0] ^^^ 1uy

                if corrupt then
                    File.WriteAllBytes(path, damaged)

                for provider in providers do
                    Current().ObjectStorageProvider <- provider

                    match! fetch () with
                    | Ok() -> Assert.Fail "A required download succeeded."
                    | Error error -> Assert.That(error, Does.Contain(string provider))

                    Assert.That(calls, Is.Zero)
                    Assert.That(File.ReadAllBytes orphan, Is.EqualTo partial)

                    if corrupt then
                        Assert.That(File.ReadAllBytes path, Is.EqualTo damaged)
                    else
                        Assert.That(File.Exists path, Is.False)

                Current().ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                let! repaired = fetch ()
                Assert.That(Result.isOk repaired, Is.True)
                Assert.That(File.ReadAllBytes path, Is.EqualTo payload)
                Assert.That(calls, Is.EqualTo 1)

                for provider in providers do
                    Current().ObjectStorageProvider <- provider
                    let! hit = fetch ()
                    Assert.That(Result.isOk hit, Is.True)
                    Assert.That(File.ReadAllBytes path, Is.EqualTo payload)
                    Assert.That(calls, Is.EqualTo 1)

                Assert.That(File.ReadAllBytes orphan, Is.EqualTo partial)
                Assert.That(Directory.GetFiles parent, Is.EquivalentTo [| path; orphan |])
            })

    /// A same-length edit must trigger one repair, even when two entries request the same object. The next read stays local.
    [<Test>]
    member _.CliRepairsCorruptWholeFileOnce() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload = [| 65uy; 66uy; 67uy |]
                let hash = Blake3Hash(ContentAddress.computeBlake3Hex payload)
                let version = FileVersion.CreateWithHashes "abc" (ManifestDownloadSdkTests.ComputeSha256Hash payload) hash String.Empty false 3L

                let file = Services.objectStorageDownloadFileFromLocal (version.ToLocalFileVersion DateTime.UtcNow)
                let path = file.LocalFileVersion.FullObjectPath

                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore

                File.WriteAllText(path, "XYZ")
                let calls = ref 0

                /// Stand in for the SDK publishing a completed file.
                let download _ _ correlationId =
                    System.Threading.Interlocked.Increment calls |> ignore

                    File.WriteAllBytes(path, payload)
                    Task.FromResult(Ok(GraceReturnValue.Create "downloaded" correlationId))

                /// Exercise the same request before and after the repair.
                let fetch () =
                    Services.downloadFilesFromObjectStorageWithClients
                        (fun _ -> failwith "Unexpected manifest request.")
                        download
                        (GetDownloadUriParameters())
                        [| file; file |]
                        "repair"

                let! first = fetch ()
                Assert.That(Result.isOk first, Is.True)
                Assert.That(File.ReadAllBytes path, Is.EqualTo payload)
                let! second = fetch ()
                Assert.That(Result.isOk second, Is.True)
                Assert.That(calls.Value, Is.EqualTo 1)
            })

    /// A failed repair leaves the old bytes in place. A retry must still use the supplied manifest.
    [<Test>]
    member _.CliRetriesCorruptManifestAfterFailedRepair() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload = ManifestDownloadSdkTests.PseudoRandomBytes 220000

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let manifest = ManifestDownloadSdkTests.ManifestFor plan
                let version = ManifestDownloadSdkTests.CreateManifestFileVersion "retry.bin" payload manifest
                let file = Services.objectStorageDownloadFileFromFileVersion version
                let path = file.LocalFileVersion.FullObjectPath

                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore

                File.WriteAllText(path, "partial")
                let mutable attempts = 0

                /// Fail after writing one byte on the first request.
                let download (request: ManifestDownload.ManifestDownloadRequest) =
                    attempts <- attempts + 1
                    let output = request.OutputStream.Value

                    if attempts = 1 then
                        output.WriteByte payload[0]
                        Task.FromResult(Error(GraceError.Create "interrupted" request.CorrelationId))
                    else
                        output.Write(payload, 0, payload.Length)

                        let result: ManifestDownload.ManifestDownloadResult =
                            {
                                FileVersion = request.FileVersion
                                Manifest = Some manifest
                                BytesWritten = payload.LongLength
                                DownloadedBlockCount = manifest.Blocks.Count
                                UsedManifestDownload = true
                            }

                        Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

                /// Request this manifest without allowing whole-file fallback.
                let fetch () =
                    Services.downloadFilesFromObjectStorageWithClients
                        download
                        (fun _ _ _ -> failwith "Unexpected fallback.")
                        (GetDownloadUriParameters())
                        [| file |]
                        "retry"

                let! failed = fetch ()
                Assert.That(Result.isError failed, Is.True)
                Assert.That(File.ReadAllText path, Is.EqualTo "partial")
                Assert.That(Directory.GetFiles(Path.GetDirectoryName path), Is.EqualTo [| path |])
                let! repaired = fetch ()
                Assert.That(Result.isOk repaired, Is.True)
                Assert.That(File.ReadAllBytes path, Is.EqualTo payload)
                let! cached = fetch ()
                Assert.That(Result.isOk cached, Is.True)
                Assert.That(attempts, Is.EqualTo 2)
            })

    /// A second request for both files must leave their bytes readable without calling either download client again.
    [<Test>]
    member _.CliReusesCompletedWholeFileAndManifest() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let text = Text.Encoding.UTF8.GetBytes "cached text"
                let hash = Blake3Hash(ContentAddress.computeBlake3Hex text)

                let version =
                    FileVersion.CreateWithHashes "sample.txt" (ManifestDownloadSdkTests.ComputeSha256Hash text) hash String.Empty false text.LongLength

                let whole = Services.objectStorageDownloadFileFromLocal (version.ToLocalFileVersion DateTime.UtcNow)
                let binary = ManifestDownloadSdkTests.PseudoRandomBytes 220000

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } binary

                let manifest = ManifestDownloadSdkTests.ManifestFor plan

                let backed =
                    ManifestDownloadSdkTests.CreateManifestFileVersion "sample.bin" binary manifest
                    |> Services.objectStorageDownloadFileFromFileVersion

                let wholeCalls = ref 0
                let manifestCalls = ref 0

                /// Publish the text exactly where the whole-file client would put it.
                let downloadWhole _ _ correlationId =
                    System.Threading.Interlocked.Increment wholeCalls |> ignore
                    let path = whole.LocalFileVersion.FullObjectPath
                    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                    File.WriteAllBytes(path, text)
                    Task.FromResult(Ok(GraceReturnValue.Create "downloaded" correlationId))

                /// Write the binary payload through the stream supplied by the CLI.
                let downloadManifest (request: ManifestDownload.ManifestDownloadRequest) =
                    System.Threading.Interlocked.Increment manifestCalls |> ignore
                    request.OutputStream.Value.Write(binary, 0, binary.Length)

                    let result: ManifestDownload.ManifestDownloadResult =
                        {
                            FileVersion = request.FileVersion
                            Manifest = Some manifest
                            BytesWritten = binary.LongLength
                            DownloadedBlockCount = manifest.Blocks.Count
                            UsedManifestDownload = true
                        }

                    Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

                /// Check the downloaded bytes and then read them again after a separate cache lookup.
                let fetchAndRead correlationId =
                    task {
                        let! result =
                            Services.downloadFilesFromObjectStorageWithClients
                                downloadManifest
                                downloadWhole
                                (GetDownloadUriParameters())
                                [| whole; backed |]
                                correlationId

                        match result with
                        | Error error -> Assert.Fail error
                        | Ok() -> ()

                        Assert.That(wholeCalls.Value, Is.EqualTo 1)
                        Assert.That(manifestCalls.Value, Is.EqualTo 1)
                        Assert.That(File.ReadAllBytes whole.LocalFileVersion.FullObjectPath, Is.EqualTo text)
                        Assert.That(File.ReadAllBytes backed.LocalFileVersion.FullObjectPath, Is.EqualTo binary)
                    }

                do! fetchAndRead "fill"
                do! fetchAndRead "reuse"
            })

    /// Unsupported providers allow complete cache hits and refuse both missing and corrupt objects without modifying them.
    [<TestCase("Unknown")>]
    [<TestCase("AWSS3")>]
    [<TestCase("GoogleCloudStorage")>]
    member _.CliNeedsProviderOnlyForTransfers(name: string) =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                Current().ObjectStorageProvider <-
                    match name with
                    | "AWSS3" -> ObjectStorageProvider.AWSS3
                    | "GoogleCloudStorage" -> ObjectStorageProvider.GoogleCloudStorage
                    | _ -> ObjectStorageProvider.Unknown

                let payload = [| 42uy |]
                let hash = Blake3Hash(ContentAddress.computeBlake3Hex payload)
                let version = FileVersion.CreateWithHashes "answer" (ManifestDownloadSdkTests.ComputeSha256Hash payload) hash String.Empty true 1L
                let file = Services.objectStorageDownloadFileFromFileVersion version
                let path = file.LocalFileVersion.FullObjectPath
                let calls = ref 0

                /// No transfer should start, even for a cache miss.
                let unexpected () =
                    System.Threading.Interlocked.Increment calls |> ignore

                    failwith "Unexpected storage call."

                /// Repeat the same request with missing, damaged and complete cache content.
                let fetch () =
                    Services.downloadFilesFromObjectStorageWithClients
                        (fun _ -> unexpected ())
                        (fun _ _ _ -> unexpected ())
                        (GetDownloadUriParameters())
                        [| file |]
                        "provider"

                /// Require the provider name in the error shown to the caller.
                let checkFailure result =
                    match result with
                    | Ok() -> Assert.Fail "A required transfer succeeded."
                    | Error(error: string) -> Assert.That(error, Does.Contain name)

                let! missing = fetch ()
                checkFailure missing
                Assert.That(File.Exists path, Is.False)

                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore

                File.WriteAllBytes(path, [| 43uy |])
                let! corrupt = fetch ()
                checkFailure corrupt
                Assert.That(File.ReadAllBytes path, Is.EqualTo [| 43uy |])
                File.WriteAllBytes(path, payload)
                let! complete = fetch ()
                Assert.That(Result.isOk complete, Is.True)
                Assert.That(File.ReadAllBytes path, Is.EqualTo payload)
                Assert.That(calls.Value, Is.Zero)
            })

    /// Verifies that cli manifest download reports object cache write failures as grace errors.
    [<Test>]
    member _.CliManifestDownloadReportsObjectCacheWriteFailuresAsGraceErrors() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun root ->
            task {
                let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
                payload[0] <- 7uy

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let manifest = ManifestDownloadSdkTests.ManifestFor plan
                let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "cli-cache-write.bin" payload manifest
                let downloadFile = Services.objectStorageDownloadFileFromFileVersion fileVersion

                let objectCacheFile = Path.Combine(root, "object-cache-file")
                File.WriteAllText(objectCacheFile, "not a directory")

                let configuration = Current()
                configuration.ObjectDirectory <- objectCacheFile
                updateConfiguration configuration

                let getDownloadUriParameters =
                    GetDownloadUriParameters(
                        OwnerId = String.Empty,
                        OwnerName = Current().OwnerName,
                        OrganizationId = String.Empty,
                        OrganizationName = Current().OrganizationName,
                        RepositoryId = String.Empty,
                        RepositoryName = Current().RepositoryName,
                        CorrelationId = "corr-cli-manifest-cache-write"
                    )

                /// Builds manifest download test data used to exercise CLI manifest Download behavior.
                let manifestDownload (request: ManifestDownload.ManifestDownloadRequest) =
                    let result: ManifestDownload.ManifestDownloadResult =
                        {
                            FileVersion = request.FileVersion
                            Manifest = Some manifest
                            BytesWritten = payload.LongLength
                            DownloadedBlockCount = manifest.Blocks.Count
                            UsedManifestDownload = true
                        }

                    Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

                /// Builds whole file download test data used to exercise CLI manifest Download behavior.
                let wholeFileDownload _ _ _ =
                    Assert.Fail("Manifest cache write failures must not fall back to WholeFileContent downloads.")
                    Task.FromResult(Error(GraceError.Create "unexpected whole-file download" getDownloadUriParameters.CorrelationId))

                let! result =
                    Services.downloadFilesFromObjectStorageWithClients
                        manifestDownload
                        wholeFileDownload
                        getDownloadUriParameters
                        [| downloadFile |]
                        getDownloadUriParameters.CorrelationId

                match result with
                | Ok() -> Assert.Fail("Expected object-cache write failure to be returned as GraceError.")
                | Error error ->
                    Assert.That(error, Does.Contain("Some files could not be downloaded from object storage."))
                    Assert.That(error, Does.Contain("Failed writing manifest-backed file to object cache"))
            })

    /// Verifies that cli manifest download deletes partial object cache file on failure.
    [<Test>]
    member _.CliManifestDownloadDeletesPartialObjectCacheFileOnFailure() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
                payload[0] <- 8uy

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let manifest = ManifestDownloadSdkTests.ManifestFor plan
                let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "cli-partial-cache.bin" payload manifest
                let downloadFile = Services.objectStorageDownloadFileFromFileVersion fileVersion
                let localFileVersion = downloadFile.LocalFileVersion

                let getDownloadUriParameters =
                    GetDownloadUriParameters(
                        OwnerId = String.Empty,
                        OwnerName = Current().OwnerName,
                        OrganizationId = String.Empty,
                        OrganizationName = Current().OrganizationName,
                        RepositoryId = String.Empty,
                        RepositoryName = Current().RepositoryName,
                        CorrelationId = "corr-cli-manifest-partial-cache"
                    )

                /// Builds manifest download test data used to exercise CLI manifest Download behavior.
                let manifestDownload (request: ManifestDownload.ManifestDownloadRequest) =
                    match request.OutputStream with
                    | None -> Assert.Fail("Manifest-backed CLI downloads must provide an output stream.")
                    | Some outputStream -> outputStream.Write(payload, 0, 4096)

                    Task.FromResult(Error(GraceError.Create "simulated manifest reconstruction failure" request.CorrelationId))

                /// Builds whole file download test data used to exercise CLI manifest Download behavior.
                let wholeFileDownload _ _ _ =
                    Assert.Fail("Manifest reconstruction failures must not fall back to WholeFileContent downloads.")
                    Task.FromResult(Error(GraceError.Create "unexpected whole-file download" getDownloadUriParameters.CorrelationId))

                let! result =
                    Services.downloadFilesFromObjectStorageWithClients
                        manifestDownload
                        wholeFileDownload
                        getDownloadUriParameters
                        [| downloadFile |]
                        getDownloadUriParameters.CorrelationId

                match result with
                | Ok() -> Assert.Fail("Expected manifest reconstruction failure to be returned as GraceError.")
                | Error error ->
                    Assert.That(error, Does.Contain("simulated manifest reconstruction failure"))
                    Assert.That(File.Exists localFileVersion.FullObjectPath, Is.False)
            })

    /// A process can stop at any point in a manifest download. Until the file is complete, the object cache must not hold it under
    /// the name that the next command looks for and trusts.
    [<Test>]
    member _.CliManifestDownloadPublishesOnlyCompleteFiles() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let payload = ManifestDownloadSdkTests.PseudoRandomBytes 220000

                let plan =
                    LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

                let manifest = ManifestDownloadSdkTests.ManifestFor plan
                let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "cli-half-written.bin" payload manifest
                let downloadFile = Services.objectStorageDownloadFileFromFileVersion fileVersion
                let cachedPath = downloadFile.LocalFileVersion.FullObjectPath
                let parameters = GetDownloadUriParameters(CorrelationId = "corr-cli-manifest-half-written")
                let visibleHalfWay = ref true

                /// Writes the file in two halves and looks at the cache between them.
                let manifestDownload (request: ManifestDownload.ManifestDownloadRequest) =
                    let output = request.OutputStream.Value
                    let half = payload.Length / 2
                    output.Write(payload, 0, half)
                    output.Flush()
                    visibleHalfWay.Value <- File.Exists cachedPath
                    output.Write(payload, half, payload.Length - half)

                    let result: ManifestDownload.ManifestDownloadResult =
                        {
                            FileVersion = request.FileVersion
                            Manifest = Some manifest
                            BytesWritten = payload.LongLength
                            DownloadedBlockCount = manifest.Blocks.Count
                            UsedManifestDownload = true
                        }

                    Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

                let! result =
                    Services.downloadFilesFromObjectStorageWithClients
                        manifestDownload
                        Storage.GetFileFromObjectStorage
                        parameters
                        [| downloadFile |]
                        parameters.CorrelationId

                match result with
                | Error error -> Assert.Fail error
                | Ok() ->
                    Assert.That(visibleHalfWay.Value, Is.False, "A half-written file was in the object cache under its final name.")
                    Assert.That((File.ReadAllBytes cachedPath = payload), Is.True)
                    Assert.That(Directory.GetFiles(Path.GetDirectoryName cachedPath), Is.EqualTo [| cachedPath |])
            })

    /// A FileManifest can describe its own blocks correctly and still belong to other content than its FileVersion. The manifest download
    /// succeeds then, so Grace must compare the two hashes before the file enters the object cache.
    [<Test>]
    member _.CliManifestDownloadRejectsManifestForOtherContent() =
        ManifestDownloadSdkTests.WithTempConfiguration(fun _ ->
            task {
                let expected = ManifestDownloadSdkTests.PseudoRandomBytes 220000
                let other = Array.copy expected
                other[other.Length / 2] <- other[other.Length / 2] ^^^ 1uy
                let correlationId = "corr-cli-manifest-other-content"

                /// Downloads the expected FileVersion through the real manifest download, with a manifest and blocks made from the given content.
                let download content =
                    let plan =
                        LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } content

                    let blocks = ManifestDownloadSdkTests.EncodeBlocks plan

                    let fileVersion =
                        ManifestDownloadSdkTests.CreateManifestFileVersion "cli-other-content.bin" expected (ManifestDownloadSdkTests.ManifestFor plan)

                    let client: ManifestDownload.ManifestDownloadClient =
                        {
                            GetContentBlockDownloadUri =
                                fun parameters ->
                                    Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{parameters.ContentBlockAddress}" correlationId))
                            DownloadContentBlock = fun address _ -> Task.FromResult(Ok(GraceReturnValue.Create blocks[address] correlationId))
                        }

                    /// Stands in for a whole-file download that must not happen.
                    let wholeFileDownload _ _ _ = Task.FromResult(Error(GraceError.Create "unexpected whole-file download" correlationId))

                    Services.downloadFilesFromObjectStorageWithClients
                        (ManifestDownload.downloadFileWithClient client)
                        wholeFileDownload
                        (GetDownloadUriParameters(CorrelationId = correlationId))
                        [| Services.objectStorageDownloadFileFromFileVersion fileVersion |]
                        correlationId

                /// Lists everything in the object cache, including temporary files.
                let cachedFiles () = Directory.GetFiles(Current().ObjectDirectory, "*", SearchOption.AllDirectories)

                match! download other with
                | Ok() -> Assert.Fail "Grace accepted a manifest for other content."
                | Error error -> Assert.That(error, Does.Contain "The downloaded content of cli-other-content.bin does not match its hash.")

                Assert.That(cachedFiles (), Is.Empty)

                match! download expected with
                | Ok() -> ()
                | Error error -> Assert.Fail error

                let cached = cachedFiles ()
                Assert.That(cached.Length, Is.EqualTo 1)
                Assert.That((File.ReadAllBytes cached[0] = expected), Is.True)
                Assert.That(Path.GetExtension cached[0], Is.EqualTo ".bin")
            })

    /// Exercise the same block stream in the disposable writer and on retry.
    static member internal CheckManifestRetry interrupt worker =
        let payload = ManifestDownloadSdkTests.PseudoRandomBytes(2 * 1024 * 1024)
        let plan = LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload
        let manifest = ManifestDownloadSdkTests.ManifestFor plan
        Assert.That(manifest.Blocks.Count, Is.GreaterThan 1)
        let blocks = ManifestDownloadSdkTests.EncodeBlocks plan
        let mutable attempts = 0

        /// Use the manifest-bearing version because hash Switch reconstructs a whole-file version from local metadata.
        let fetch (file: LocalFileVersion) =
            let version = file.ToFileVersion
            version.ContentReference <- FileContentReference.FileManifest manifest
            let mutable supplied = 0
            let mutable staged = 0L

            /// Only the block responses are fabricated. The SDK decodes and writes each successful block.
            let download (request: ManifestDownload.ManifestDownloadRequest) =
                attempts <- attempts + 1

                let client: ManifestDownload.ManifestDownloadClient =
                    {
                        GetContentBlockDownloadUri = fun _ -> Task.FromResult(Ok(GraceReturnValue.Create "http://127.0.0.1/block" request.CorrelationId))
                        DownloadContentBlock =
                            fun address _ ->
                                if attempts = 1 && supplied = 1 then
                                    staged <- request.OutputStream.Value.Position

                                    if worker && staged = manifest.Blocks[0].Size then
                                        request.OutputStream.Value.Flush()
                                        Environment.Exit(43)

                                    Task.FromResult(Error(GraceError.Create "sample block unavailable" request.CorrelationId))
                                else
                                    supplied <- supplied + 1
                                    Task.FromResult(Ok(GraceReturnValue.Create blocks[address] request.CorrelationId))
                    }

                ManifestDownload.downloadFileWithClient client request

            let pending =
                Services.downloadFilesFromObjectStorageWithClients
                    download
                    (fun _ _ _ -> failwith "Unexpected whole-file download.")
                    (GetDownloadUriParameters())
                    [| Services.objectStorageDownloadFileFromFileVersion version |]
                    "manifest-retry"

            let result = pending.GetAwaiter().GetResult()

            if attempts = 1 then
                Assert.That(staged, Is.EqualTo manifest.Blocks[0].Size)
            else
                Assert.That(supplied, Is.EqualTo manifest.Blocks.Count)

            result

        /// The child exits inside the SDK callback. Only the parent retries and runs Switch.
        let attempt file =
            if interrupt && attempts = 0 then
                let start =
                    Diagnostics.ProcessStartInfo("dotnet", WorkingDirectory = Environment.CurrentDirectory, UseShellExecute = false, CreateNoWindow = true)

                TestUserDirectory.addTo start
                start.ArgumentList.Add(typeof<ManifestDownloadSdkTests>.Assembly.Location)
                start.ArgumentList.Add("interrupt-manifest")
                use child = Diagnostics.Process.Start start

                if not (child.WaitForExit(60000)) then
                    child.Kill()
                    child.WaitForExit()
                    Assert.Fail "Manifest writer timed out."

                Assert.That(child.ExitCode, Is.EqualTo 43)
                attempts <- attempts + 1
                Error "manifest writer exited"
            else
                fetch file

        if worker then
            if not (Path.GetFileName(Environment.CurrentDirectory).StartsWith("grace-branch-switch-tests-", StringComparison.Ordinal)) then
                invalidOp "Expected a temporary Switch repository."

            let version = ManifestDownloadSdkTests.CreateManifestFileVersion "manifest.bin" payload manifest
            fetch (version.ToLocalFileVersion DateTime.UtcNow) |> ignore
        else
            BranchCommandTests.checkDownloadRetry interrupt "manifest.bin" payload (Some attempt)
            Assert.That(attempts, Is.EqualTo 2)

    /// Return an in-memory error on block two, then retry the same manifest.
    [<Test>]
    member _.SwitchReadsRetriedManifestAfterBlockError() = ManifestDownloadSdkTests.CheckManifestRetry false false

    /// Recover a manifest after process exit with one block staged.
    [<Test>]
    member _.SwitchRepairsManifestAfterWriterExit() = ManifestDownloadSdkTests.CheckManifestRetry true false

    /// Verifies that manifest download rejects out of order manifest ranges.
    [<Test>]
    member _.ManifestDownloadRejectsOutOfOrderManifestRanges() =
        task {
            let payload = Array.zeroCreate<byte>(RabinChunking.MaximumChunkSize * 24)

            let plan = LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

            let validManifest = ManifestDownloadSdkTests.ManifestFor plan
            let blockPayloads = ManifestDownloadSdkTests.EncodeBlocks plan

            let invalidBlocks =
                validManifest.Blocks
                |> Seq.mapi (fun index block -> if index = 1 then ContentBlock.Create(block.Address, 0L, block.Size) else block)
                |> List.ofSeq

            let invalidManifestAddress =
                ContentAddress.computeManifestAddress validManifest.ChunkingSuiteId validManifest.FileContentHash validManifest.Size invalidBlocks

            let invalidManifest =
                FileManifest.Create(invalidManifestAddress, validManifest.ChunkingSuiteId, validManifest.FileContentHash, validManifest.Size, invalidBlocks)

            let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "out-of-order-large.bin" payload invalidManifest
            let correlationId = "corr-sdk-manifest-download-ranges"
            use outputStream = new MemoryStream()

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri =
                        fun parameters -> Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{parameters.ContentBlockAddress}" correlationId))
                    DownloadContentBlock =
                        fun contentBlockAddress _ -> Task.FromResult(Ok(GraceReturnValue.Create blockPayloads[contentBlockAddress] correlationId))
                }

            let request = { ManifestDownloadSdkTests.CreateRequest fileVersion correlationId with OutputStream = Some outputStream }

            let! result = ManifestDownload.downloadFileWithClient client request

            match result with
            | Error error ->
                Assert.That(error.Error, Does.Contain("Manifest download reconstruction failed"))
                Assert.That(error.Error, Does.Contain("BlockRangeOutOfOrder"))
            | Ok _ -> Assert.Fail("Expected out-of-order manifest ranges to be rejected.")
        }

    /// Verifies that manifest download rejects corrupt content block payload.
    [<Test>]
    member _.ManifestDownloadRejectsCorruptContentBlockPayload() =
        task {
            let payload = ManifestDownloadSdkTests.PseudoRandomBytes 1500000
            payload[0] <- 5uy

            let plan = LocalPlanner.analyzeBytes { LocalPlanner.Options.Default with EligibilityPolicy = ManifestDownloadSdkTests.BinaryPolicy 1024L } payload

            let manifest = ManifestDownloadSdkTests.ManifestFor plan
            let blockPayloads = ManifestDownloadSdkTests.EncodeBlocks plan
            let firstAddress = plan.ContentBlockUploads[0].BlockAddress
            let corruptPayload = Array.copy blockPayloads[firstAddress]
            corruptPayload[0] <- corruptPayload[0] ^^^ 0xffuy
            blockPayloads[firstAddress] <- corruptPayload

            let fileVersion = ManifestDownloadSdkTests.CreateManifestFileVersion "corrupt-large.bin" payload manifest
            let correlationId = "corr-sdk-manifest-download-corrupt"
            use outputStream = new MemoryStream()

            let client: ManifestDownload.ManifestDownloadClient =
                {
                    GetContentBlockDownloadUri =
                        fun parameters -> Task.FromResult(Ok(GraceReturnValue.Create $"https://example.test/{parameters.ContentBlockAddress}" correlationId))
                    DownloadContentBlock =
                        fun contentBlockAddress _ -> Task.FromResult(Ok(GraceReturnValue.Create blockPayloads[contentBlockAddress] correlationId))
                }

            let request = { ManifestDownloadSdkTests.CreateRequest fileVersion correlationId with OutputStream = Some outputStream }

            let! result = ManifestDownload.downloadFileWithClient client request

            match result with
            | Error error ->
                Assert.That(error.Error, Does.Contain("Manifest download reconstruction failed"))
                Assert.That(error.Error, Does.Contain("ContentBlock payload is invalid"))
            | Ok _ -> Assert.Fail("Expected corrupt ContentBlock payload to be rejected.")
        }
