namespace Grace.Server.Tests

open Grace.Server
open Grace.Shared.AnnotationLineCore
open Grace.Types.Annotation
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

/// Covers annotation Materialization Server behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type AnnotationMaterializationServerTests() =

    let correlationId = "corr-annotation-materialization"

    /// Builds sha256 Hex test data for the server unit annotation Materialization scenarios in this file.
    let sha256Hex (bytes: byte array) =
        SHA256.HashData(bytes)
        |> Convert.ToHexString
        |> fun value -> value.ToLowerInvariant()

    let textBytes (text: string) = Encoding.UTF8.GetBytes text

    /// Builds gzip Bytes test data for the server unit annotation Materialization scenarios in this file.
    let gzipBytes (bytes: byte array) =
        use compressed = new MemoryStream()
        use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
        gzipStream.Write(bytes, 0, bytes.Length)
        gzipStream.Dispose()
        compressed.ToArray()

    let fileVersion relativePath isBinary (bytes: byte array) =
        FileVersion.CreateWithHashes relativePath (sha256Hex bytes) (ContentAddress.computeBlake3Hex bytes) String.Empty isBinary (int64 bytes.Length)

    /// Builds whole File Reader From test data for the server unit annotation Materialization scenarios in this file.
    let wholeFileReaderFrom (objects: IDictionary<string, byte array>) : AnnotationMaterialization.ObjectPayloadReader =
        fun objectKey correlationId _ ->
            task {
                match objects.TryGetValue objectKey with
                | true, payload -> return Ok payload
                | false, _ -> return Error(GraceError.Create $"missing object {objectKey}" correlationId)
            }

    let failingWholeFileReader: AnnotationMaterialization.ObjectPayloadReader =
        fun objectKey correlationId _ -> task { return Error(GraceError.Create $"whole-file reader should not be called for {objectKey}" correlationId) }

    /// Builds placement For test data for the server unit annotation Materialization scenarios in this file.
    let placementFor storagePoolId address =
        {
            StorageAccountName = $"account-{storagePoolId}"
            StorageContainerName = StorageContainerName $"container-{storagePoolId}"
            ObjectKey = $"stored/{storagePoolId}/{StorageKeys.contentBlockObjectKey address}"
            ETag = Some $"etag-{address}"
        }

    /// Builds metadata For test data for the server unit annotation Materialization scenarios in this file.
    let metadataFor storagePoolId (block: ContentBlock) placement =
        { ContentBlockMetadata.Empty with
            StoragePoolId = storagePoolId
            ContentBlockAddress = block.Address
            BlockFormatVersion = 1s
            StoragePlacement = placement
            Ranges =
                [|
                    { OrdinalStart = 0; OrdinalCount = 1; ActiveManifestCount = 1; PhysicalOffset = 0L; PhysicalLength = block.Size }
                |]
        }

    let metadataResolverFrom
        (metadata: IDictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>)
        : AnnotationMaterialization.ContentBlockMetadataResolver
        =
        fun manifest contentBlockAddress correlationId _ ->
            task {
                let key = (manifest.StoragePoolId, manifest.ManifestAddress, contentBlockAddress)

                match metadata.TryGetValue key with
                | true, value -> return Ok value
                | false, _ ->
                    return
                        Error(GraceError.Create $"missing metadata for {manifest.StoragePoolId}/{manifest.ManifestAddress}/{contentBlockAddress}" correlationId)
            }

    let contentBlockReaderFrom
        (objects: IDictionary<string, byte array>)
        (readPlacements: ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>)
        : AnnotationMaterialization.ContentBlockPlacementPayloadReader
        =
        fun placement contentBlockAddress correlationId _ ->
            task {
                readPlacements.Add(contentBlockAddress, placement)

                match objects.TryGetValue placement.ObjectKey with
                | true, payload -> return Ok payload
                | false, _ -> return Error(GraceError.Create $"missing placement object {placement.ObjectKey}" correlationId)
            }

    /// Builds expect Ok test data for the server unit annotation Materialization scenarios in this file.
    let expectOk result =
        match result with
        | Ok value -> value
        | Error error ->
            Assert.Fail($"Expected materialization to succeed, got {error.Error}.")
            Unchecked.defaultof<AnnotationMaterialization.MaterializedTextContent>

    /// Builds expect Error Contains test data for the server unit annotation Materialization scenarios in this file.
    let expectErrorContains expected result =
        match result with
        | Ok _ -> Assert.Fail("Expected materialization to fail.")
        | Error error -> Assert.That(error.Error, Does.Contain(expected))

    /// Exercises these tests by encoding Block coverage for the server unit annotation Materialization scenario.
    let encodeBlock bytes =
        match ContentBlockFormat.encode [ ContentBlockFormat.createChunk 0L bytes ] with
        | Ok block -> block
        | Error error ->
            Assert.Fail($"Expected test ContentBlock to encode, got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Builds manifest For With Storage Pool test data for the server unit annotation Materialization scenarios in this file.
    let manifestForWithStoragePool storagePoolId (bytes: byte array) (block: ContentBlockFormat.EncodedContentBlock) =
        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                storagePoolId,
                [ ContentBlock.Create(block.Address, 0L, int64 bytes.Length) ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    let manifestFor bytes block = manifestForWithStoragePool (StoragePoolId "pool-annotation") bytes block

    /// Builds manifest File test data for the server unit annotation Materialization scenarios in this file.
    let manifestFile relativePath bytes =
        let block = encodeBlock bytes
        let manifest = manifestFor bytes block
        let fileVersion = fileVersion relativePath false bytes
        fileVersion.ContentReference <- FileContentReference.FileManifest manifest
        fileVersion, block, manifest

    /// Builds materialize With Readers test data for the server unit annotation Materialization scenarios in this file.
    let materializeWithReaders wholeFileReader metadataResolver contentBlockReader fileVersion =
        AnnotationMaterialization.materializeTextWithReaders
            wholeFileReader
            metadataResolver
            contentBlockReader
            fileVersion
            correlationId
            CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()

    /// Builds materialize Whole File test data for the server unit annotation Materialization scenarios in this file.
    let materializeWholeFile reader fileVersion =
        AnnotationMaterialization.materializeTextWithObjectReader reader fileVersion correlationId CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()

    /// Builds materialize Manifest test data for the server unit annotation Materialization scenarios in this file.
    let materializeManifest metadata objects readPlacements fileVersion =
        materializeWithReaders failingWholeFileReader (metadataResolverFrom metadata) (contentBlockReaderFrom objects readPlacements) fileVersion

    /// Build a valid manifest with the supplied encoder, including repeated addresses.
    let blockFileUsing (encode: byte array -> ContentBlockFormat.EncodedContentBlock) (parts: byte array list) =
        let bytes = Array.concat parts
        let payloads = Dictionary<ContentBlockAddress, byte array>()
        let mutable offset = 0L

        let blocks =
            parts
            |> List.map (fun part ->
                let encoded = encode part
                payloads[encoded.Address] <- encoded.Payload
                let block = ContentBlock.Create(encoded.Address, offset, part.LongLength)
                offset <- offset + part.LongLength
                block)

        let manifest =
            FileManifest.Create(
                ManifestAddress "",
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                bytes.LongLength,
                StoragePoolId "pool-annotation",
                blocks
            )

        let file = fileVersion "/src/File.fs" false bytes
        file.ContentReference <- FileContentReference.FileManifest { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }
        file, bytes, payloads

    /// Encode a single chunk in each block.
    let blockFile parts = blockFileUsing encodeBlock parts

    /// Share the request state used by AnnotationPathReader with fabricated storage.
    let loadVersion request scope resolve read file =
        AnnotationMaterialization.materializeWithPayloads request scope failingWholeFileReader resolve read file correlationId CancellationToken.None
        |> fun pending -> pending.GetAwaiter().GetResult()

    /// Supply current placement evidence for the requested block of this manifest.
    let resolveBlock (manifest: FileManifest) address =
        let block = manifest.Blocks |> Seq.find (fun block -> block.Address = address)
        metadataFor manifest.StoragePoolId block (placementFor manifest.StoragePoolId address)

    /// Verifies that whole File Content Materializes Exact Utf8 Text.
    [<Test>]
    member _.WholeFileContentMaterializesExactUtf8Text() =
        let bytes = textBytes "line one\nline two\n"
        let target = fileVersion "/src/File.fs" false bytes
        let objectKey = StorageKeys.wholeFileContentObjectKey target
        let objects = Dictionary<string, byte array>()
        objects[objectKey] <- bytes

        let result = materializeWholeFile (wholeFileReaderFrom objects) target |> expectOk

        Assert.That(result.Text, Is.EqualTo("line one\nline two\n"))
        Assert.That(result.Bytes = bytes, Is.True)

    /// Verifies that whole File Content Materializes Gzip Compressed Utf8 Text.
    [<Test>]
    member _.WholeFileContentMaterializesGzipCompressedUtf8Text() =
        let bytes = textBytes "gzip line one\ngzip line two\n"
        let target = fileVersion "/src/Compressed.fs" false bytes
        let objectKey = StorageKeys.wholeFileContentObjectKey target
        let objects = Dictionary<string, byte array>()
        objects[objectKey] <- gzipBytes bytes

        let result = materializeWholeFile (wholeFileReaderFrom objects) target |> expectOk

        Assert.That(result.Text, Is.EqualTo("gzip line one\ngzip line two\n"))
        Assert.That(result.Bytes = bytes, Is.True)

    /// Verifies that manifest Backed Content Materializes Exact Utf8 Text From Stored Placement.
    [<Test>]
    member _.ManifestBackedContentMaterializesExactUtf8TextFromStoredPlacement() =
        let bytes = textBytes "manifest line one\nmanifest line two\n"
        let target, block, manifest = manifestFile "/src/Large.fs" bytes
        let objects = Dictionary<string, byte array>()
        let placement = placementFor manifest.StoragePoolId block.Address
        objects[placement.ObjectKey] <- block.Payload
        objects[StorageKeys.contentBlockObjectKey block.Address] <- textBytes "repository fallback must not be read"
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let otherPool = StoragePoolId "pool-other"
        let otherPlacement = placementFor otherPool block.Address
        metadata[(otherPool, manifest.ManifestAddress, block.Address)] <- metadataFor otherPool manifest.Blocks[0] otherPlacement
        objects[otherPlacement.ObjectKey] <- textBytes "same address in another pool must not be read"
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        let result = materializeManifest metadata objects readPlacements target |> expectOk

        Assert.That(result.Text, Is.EqualTo("manifest line one\nmanifest line two\n"))
        Assert.That(result.Bytes = bytes, Is.True)
        Assert.That(readPlacements, Has.Count.EqualTo(1))
        Assert.That(snd readPlacements[0], Is.EqualTo(placement))

    /// Verifies that manifest Backed Content Rejects Missing Finalized Placement Evidence.
    [<Test>]
    member _.ManifestBackedContentRejectsMissingFinalizedPlacementEvidence() =
        let bytes = textBytes "manifest placement evidence"
        let target, _, _ = manifestFile "/src/MissingPlacement.fs" bytes
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        let objects = Dictionary<string, byte array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "missing metadata"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Content Rejects Blank Stored Pool.
    [<Test>]
    member _.ManifestBackedContentRejectsBlankStoredPool() =
        let bytes = textBytes "manifest blank pool"
        let block = encodeBlock bytes
        let manifest = manifestForWithStoragePool (StoragePoolId String.Empty) bytes block
        let target = fileVersion "/src/BlankPool.fs" false bytes
        target.ContentReference <- FileContentReference.FileManifest manifest
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        let objects = Dictionary<string, byte array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "FileManifest StoragePoolId is required"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Content Rejects Wrong Pool Metadata.
    [<Test>]
    member _.ManifestBackedContentRejectsWrongPoolMetadata() =
        let bytes = textBytes "manifest wrong pool"
        let target, block, manifest = manifestFile "/src/WrongPool.fs" bytes
        let placement = placementFor (StoragePoolId "pool-other") block.Address
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor (StoragePoolId "pool-other") manifest.Blocks[0] placement
        let objects = Dictionary<string, byte array>()
        objects[placement.ObjectKey] <- block.Payload
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "StoragePoolId does not match FileManifest.StoragePoolId"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Content Rejects Incomplete Stored Placement.
    [<Test>]
    member _.ManifestBackedContentRejectsIncompleteStoredPlacement() =
        let bytes = textBytes "manifest incomplete placement"
        let target, block, manifest = manifestFile "/src/IncompletePlacement.fs" bytes
        let placement = { placementFor manifest.StoragePoolId block.Address with ObjectKey = String.Empty }
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let objects = Dictionary<string, byte array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "StoragePlacement is incomplete"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Content Returns Stored Placement Read Errors.
    [<Test>]
    member _.ManifestBackedContentReturnsStoredPlacementReadErrors() =
        let bytes = textBytes "manifest missing stored blob"
        let target, block, manifest = manifestFile "/src/MissingStoredBlob.fs" bytes
        let placement = placementFor manifest.StoragePoolId block.Address
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let objects = Dictionary<string, byte array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "missing placement object"

        Assert.That(readPlacements, Has.Count.EqualTo(1))

    /// Verifies that materialization Rejects Mismatched File Blake3 When Present.
    [<Test>]
    member _.MaterializationRejectsMismatchedFileBlake3WhenPresent() =
        let bytes = textBytes "manifest blake3 payload"
        let target, block, manifest = manifestFile "/src/Large.fs" bytes
        target.Blake3Hash <- Blake3Hash "wrong-blake3"
        let objects = Dictionary<string, byte array>()
        let placement = placementFor manifest.StoragePoolId block.Address
        objects[placement.ObjectKey] <- block.Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "FileVersion.Blake3Hash"

    /// Verifies that materialization rejects an empty file BLAKE3 hash.
    [<Test>]
    member _.MaterializationRejectsEmptyFileBlake3() =
        let bytes = textBytes "legacy manifest payload"
        let target, block, manifest = manifestFile "/src/LegacyLarge.fs" bytes
        target.Blake3Hash <- Blake3Hash String.Empty
        let objects = Dictionary<string, byte array>()
        let placement = placementFor manifest.StoragePoolId block.Address
        objects[placement.ObjectKey] <- block.Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "FileVersion.Blake3Hash"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that missing SHA-256 is rejected before annotation materialization reads storage.
    [<Test>]
    member _.MaterializationRejectsEmptyFileSha256BeforeStorageRead() =
        let bytes = textBytes "missing sha256"
        let target = fileVersion "/src/MissingSha.fs" false bytes
        target.Sha256Hash <- Sha256Hash String.Empty
        let mutable readerCalled = false

        let reader _ _ _ =
            readerCalled <- true
            task { return Ok bytes }

        materializeWholeFile reader target
        |> expectErrorContains "FileVersion.Sha256Hash"

        Assert.That(readerCalled, Is.False)

    /// Verifies that binary Target Is Rejected Before Storage Read.
    [<Test>]
    member _.BinaryTargetIsRejectedBeforeStorageRead() =
        let bytes = textBytes "binary flag wins"
        let target = fileVersion "/src/Binary.dat" true bytes
        let reader _ _ _ = task { return Error(GraceError.Create "reader should not be called" correlationId) }

        materializeWholeFile reader target |> expectErrorContains "is binary"

    /// Verifies that undecodable Utf8 Target Is Rejected.
    [<Test>]
    member _.UndecodableUtf8TargetIsRejected() =
        let bytes = [| 0xffuy; 0xfeuy; 0xfduy |]
        let target = fileVersion "/src/Invalid.txt" false bytes
        let objects = Dictionary<string, byte array>()
        objects[StorageKeys.wholeFileContentObjectKey target] <- bytes

        materializeWholeFile (wholeFileReaderFrom objects) target
        |> expectErrorContains "not valid UTF-8"

    /// Verifies that too Large Target Is Rejected Before Storage Read.
    [<Test>]
    member _.TooLargeTargetIsRejectedBeforeStorageRead() =
        let target =
            FileVersion.CreateWithHashes
                "/src/Huge.txt"
                String.Empty
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                String.Empty
                false
                (AnnotationMaterialization.MaxMaterializedTextBytes + 1L)

        let reader _ _ _ = task { return Error(GraceError.Create "reader should not be called" correlationId) }

        materializeWholeFile reader target |> expectErrorContains "too large"

    /// Verifies that missing Or Unreadable Content Is Returned As Materialization Error.
    [<Test>]
    member _.MissingOrUnreadableContentIsReturnedAsMaterializationError() =
        let bytes = textBytes "missing"
        let target = fileVersion "/src/Missing.txt" false bytes
        let objects = Dictionary<string, byte array>()

        materializeWholeFile (wholeFileReaderFrom objects) target
        |> expectErrorContains "missing object"

    /// Verifies that invalid Manifest Reconstruction Is Rejected Clearly.
    [<Test>]
    member _.InvalidManifestReconstructionIsRejectedClearly() =
        let bytes = textBytes "manifest payload"
        let target, block, manifest = manifestFile "/src/Manifest.fs" bytes
        let objects = Dictionary<string, byte array>()
        let corrupted = Array.copy block.Payload
        corrupted[0] <- corrupted[0] ^^^ 0xffuy
        let placement = placementFor manifest.StoragePoolId block.Address
        objects[placement.ObjectKey] <- corrupted
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor manifest.StoragePoolId manifest.Blocks[0] placement
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeManifest metadata objects readPlacements target
        |> expectErrorContains "Invalid manifest reconstruction"

    /// Compare independent materializations with one request. Run each case alone for test host memory context, including input construction.
    [<TestCase("shared", false)>]
    [<TestCase("shared", true)>]
    [<TestCase("distinct", false)>]
    [<TestCase("distinct", true)>]
    [<TestCase("alternating", false)>]
    [<TestCase("alternating", true)>]
    [<NonParallelizable>]
    member _.ManifestHistoryReadsAndReconstructsEachVersion(workload: string, reuse: bool) =
        let request = AnnotationMaterialization.RequestPayloads()
        let mutable peak = 0L
        let mutable resolutions = 0
        let mutable reads = 0
        let mutable transferred = 0L
        let distinct = HashSet<ContentBlockAddress>()
        let mutable expectedBytes = 0L
        let elapsed = System.Diagnostics.Stopwatch()
        let versions = if workload = "alternating" then 3 else 10
        let size = if workload = "alternating" then 2 * 1024 * 1024 else 16384

        for version in 0 .. versions - 1 do
            let group =
                match workload with
                | "shared" -> 0
                | "alternating" -> version % 2
                | _ -> version

            let file, bytes, payloads =
                blockFile
                    [
                        for i in 0..3 -> Array.create size (byte (if i = 3 then 97 + version else 33 + group * 3 + i))
                    ]

            expectedBytes <-
                expectedBytes
                + (if reuse && workload = "shared" && version > 0 then
                       (Seq.head payloads.Values).LongLength
                   else
                       payloads.Values |> Seq.sumBy (fun payload -> payload.LongLength))

            let resolve manifest address _ _ =
                resolutions <- resolutions + 1
                Task.FromResult(Ok(resolveBlock manifest address))

            let read placement address _ _ =
                reads <- reads + 1
                Assert.That(placementFor (StoragePoolId "pool-annotation") address = placement, Is.True)
                distinct.Add address |> ignore
                transferred <- transferred + payloads[address].LongLength
                Task.FromResult(Ok payloads[address])

            elapsed.Start()
            let state = if reuse then request else AnnotationMaterialization.RequestPayloads()
            let content = loadVersion state "/src/File.fs" resolve read file |> expectOk
            peak <- max peak request.RetainedBytes
            elapsed.Stop()
            Assert.That(content.Bytes = bytes, Is.True)
            Assert.That(content.Text, Is.EqualTo(Encoding.UTF8.GetString bytes))

        use testHost = System.Diagnostics.Process.GetCurrentProcess()

        TestContext.Out.WriteLine(
            $"{workload} reuse={reuse} retainedPeak={peak} files={versions} metadata={resolutions} reads={reads} bytes={transferred} elapsedMs={elapsed.Elapsed.TotalMilliseconds} testHostLifetimePeakBytes={testHost.PeakWorkingSet64}"
        )

        let expectedDistinct =
            match workload with
            | "shared" -> 13
            | "alternating" -> 9
            | _ -> 40

        Assert.That(distinct.Count, Is.EqualTo(expectedDistinct))
        Assert.That(resolutions, Is.EqualTo(versions * 4))
        Assert.That(reads, Is.EqualTo(if reuse && workload = "shared" then 13 else versions * 4))
        Assert.That(peak, Is.LessThanOrEqualTo(11L * 1024L * 1024L))

        if reuse then
            Assert.That(peak, Is.EqualTo(expectedBytes / (if workload = "shared" then 13L else int64 versions * 4L) * 4L))

        Assert.That(transferred, Is.EqualTo(expectedBytes))

    /// Repeated blocks contribute bytes at each offset. Stop at the first failed read before resolving later blocks.
    [<Test>]
    member _.ManifestReadsDistinctBlocksInOrderAndRetriesAfterFailure() =
        let first = textBytes "first\n"
        let second = textBytes "second\n"
        let last = textBytes "last\n"
        let file, bytes, payloads = blockFile [ first; second; first; last ]
        let addresses = [ first; second; last ] |> List.map (fun part -> (encodeBlock part).Address)
        let calls = ResizeArray<string * ContentBlockAddress>()

        let expected =
            addresses
            |> List.collect (fun address -> [ ("resolve", address); ("read", address) ])

        let resolve manifest address _ _ =
            calls.Add("resolve", address)
            Task.FromResult(Ok(resolveBlock manifest address))

        let read _ address _ _ =
            calls.Add("read", address)

            if address = addresses[1] then
                Task.FromResult(Error(GraceError.Create "second unavailable" correlationId))
            else
                Task.FromResult(Ok payloads[address])

        materializeWithReaders failingWholeFileReader resolve read file
        |> expectErrorContains "second unavailable"

        Assert.That(List.ofSeq calls = expected[..3], Is.True)
        calls.Clear()

        let content =
            materializeWithReaders
                failingWholeFileReader
                resolve
                (fun _ address _ _ ->
                    calls.Add("read", address)
                    Task.FromResult(Ok payloads[address]))
                file
            |> expectOk

        Assert.That(List.ofSeq calls = expected, Is.True)
        Assert.That(content.Bytes = bytes, Is.True)

    /// A legal 10 MiB file can exceed the retention limit once chunk records are counted.
    [<Test; NonParallelizable>]
    member _.EncodedBytesLimitRetentionEvenWhenTheFileFits() =
        let tiny = Array.create 25000 65uy
        let large = Array.create (10 * 1024 * 1024 - tiny.Length) 66uy

        let encode part =
            if obj.ReferenceEquals(part, tiny) then
                match
                    ContentBlockFormat.encode (
                        tiny
                        |> Seq.mapi (fun i value -> ContentBlockFormat.createChunk (int64 i) [| value |])
                    )
                with
                | Ok block -> block
                | Error error -> failwithf "%A" error
            else
                encodeBlock part

        let file, bytes, payloads = blockFileUsing encode [ large; tiny ]
        let request = AnnotationMaterialization.RequestPayloads()
        let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))
        let mutable reads = 0

        let read _ address _ _ =
            reads <- reads + 1
            Task.FromResult(Ok payloads[address])

        for _ in 1..2 do
            let content = loadVersion request "path" resolve read file |> expectOk
            Assert.That(content.Bytes = bytes, Is.True)
            Assert.That(request.RetainedBytes, Is.LessThanOrEqualTo(11L * 1024L * 1024L))

        Assert.That(reads, Is.EqualTo 3)

    /// No version evidence means a fresh read even if both placements omit the ETag.
    [<Test>]
    member _.UnversionedPlacementsAreNeverReused() =
        let request = AnnotationMaterialization.RequestPayloads()
        let file, _, payloads = blockFile [ textBytes "no etag" ]

        let resolve manifest address _ _ =
            let m = resolveBlock manifest address
            Task.FromResult(Ok { m with StoragePlacement = { m.StoragePlacement with ETag = None } })

        loadVersion request "path" resolve (fun _ address _ _ -> Task.FromResult(Ok payloads[address])) file
        |> expectOk
        |> ignore

        loadVersion request "path" resolve (fun _ _ _ _ -> Task.FromResult(Error(GraceError.Create "missing" correlationId))) file
        |> expectErrorContains "missing"

    /// Only an identical versioned placement with current evidence can avoid a failing read.
    [<Test>]
    member _.ReuseRequiresCurrentEvidenceAndExactPlacement() =
        let request = AnnotationMaterialization.RequestPayloads()
        let common = textBytes "shared\n"
        let shared = (encodeBlock common).Address
        let first, _, initial = blockFile [ common; textBytes "first" ]
        let older, bytes, payloads = blockFile [ common; textBytes "older" ]
        let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))

        loadVersion request "path" resolve (fun _ address _ _ -> Task.FromResult(Ok initial[address])) first
        |> expectOk
        |> ignore

        let unavailable _ address _ _ =
            if address = shared then
                Task.FromResult(Error(GraceError.Create "unavailable" correlationId))
            else
                Task.FromResult(Ok payloads[address])

        let load scope change =
            let lookup manifest address _ _ =
                let metadata = resolveBlock manifest address
                Task.FromResult(Ok(if address = shared then change metadata else metadata))

            loadVersion request scope lookup unavailable older

        load "other" id |> expectErrorContains "unavailable"

        load "path" (fun m -> { m with BlockFormatVersion = 2s })
        |> expectErrorContains "unavailable"

        load "path" (fun m -> { m with BlockFormatVersion = 0s })
        |> expectErrorContains "BlockFormatVersion"

        load "path" (fun m -> { m with StoragePoolId = StoragePoolId "other" })
        |> expectErrorContains "StoragePoolId"

        for change in
            [
                (fun (p: ContentBlockStoragePlacement) -> { p with ETag = None })
                (fun p -> { p with ETag = Some "changed" })
                (fun p -> { p with ObjectKey = "another" })
                (fun p -> { p with StorageAccountName = "other" })
                (fun p -> { p with StorageContainerName = StorageContainerName "other" })
            ] do
            load "path" (fun m -> { m with StoragePlacement = change m.StoragePlacement })
            |> expectErrorContains "unavailable"

        let denied _ _ _ _ = Task.FromResult(Error(GraceError.Create "no evidence" correlationId))

        loadVersion request "path" denied unavailable older
        |> expectErrorContains "no evidence"

        use source = new CancellationTokenSource()

        let cancel manifest address id token =
            source.Cancel()
            resolve manifest address id token

        let pending =
            AnnotationMaterialization.materializeWithPayloads request "path" failingWholeFileReader cancel unavailable older correlationId source.Token

        Assert.Catch<OperationCanceledException>(fun () -> pending.GetAwaiter().GetResult() |> ignore)
        |> ignore

        Assert.That((load "path" id |> expectOk).Bytes = bytes, Is.True)

        loadVersion (AnnotationMaterialization.RequestPayloads()) "path" resolve unavailable older
        |> expectErrorContains "unavailable"

    /// Failed reconstruction or text decoding must leave no reusable bytes.
    [<Test>]
    member _.FailedManifestDoesNotSeedReuse() =
        let request = AnnotationMaterialization.RequestPayloads()
        let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))

        for tail in [ [| 0xffuy |]; textBytes "ok" ] do
            let file, _, payloads = blockFile [ textBytes "same"; tail ]

            if tail[0] <> 0xffuy then
                file.Sha256Hash <- Sha256Hash "wrong"

            loadVersion request "path" resolve (fun _ address _ _ -> Task.FromResult(Ok payloads[address])) file
            |> expectErrorContains (if tail[0] = 0xffuy then "UTF-8" else "Sha256Hash")

            Assert.That(request.RetainedBytes, Is.Zero)

    /// Compare complete attribution and boundaries for restored, edited and unchanged text.
    [<Test>]
    member _.ReusePreservesAttributionAcrossEditsAndRestores() =
        let ids = Array.init 4 (fun _ -> Guid.NewGuid())
        let versions = [| "original"; "edit"; "original"; "original" |]
        let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))

        let annotate reuse boundary =
            let request = AnnotationMaterialization.RequestPayloads()

            let history =
                [|
                    for i in 3..-1..0 do
                        let file, _, payloads = blockFile [ textBytes "fixed\n"; textBytes versions[i] ]
                        let state = if reuse then request else AnnotationMaterialization.RequestPayloads()

                        let content =
                            loadVersion state "path" resolve (fun _ address _ _ -> Task.FromResult(Ok payloads[address])) file
                            |> expectOk

                        let reference =
                            { AnnotationSourceReference.Default with
                                ReferenceId = ids[i]
                                SourceReferenceId = string ids[i]
                                ReferenceType = "Commit"
                                DirectoryVersionId = ids[i]
                            }

                        yield
                            {
                                Document = { SourceReference = reference; Path = "path"; Content = content.Bytes }
                                BasedOnReferenceId = if i = 0 then None else Some ids[i - 1]
                                IsAuthorized = true
                                BoundaryKind = if i = 0 then boundary else None
                            }
                |]

            let traversal = traverseEffectiveBranchHistory ids[3] DefaultMaxReferences history

            match
                buildAnnotationFromEffectiveHistoryTraversal (
                    { StartLine = 1; EndLine = 2 },
                    ids[3],
                    "path",
                    [| ReferenceType.Commit |],
                    DefaultMaxReferences,
                    true,
                    traversal
                )
            with
            | Ok annotation -> annotation
            | Error errors -> failwithf "%A" errors

        for boundary in [ None; Some Grace.Server.Branch.unreadableAncestorBoundaryKind ] do
            let expected = annotate false boundary
            Assert.That(annotate true boundary = expected, Is.True)

            if boundary.IsNone then
                Assert.That(expected.SourceRows |> Array.map (fun row -> row.SourceReferenceId), Is.EqualTo([| string ids[0]; string ids[2] |]))

    /// Exercise independent calls with the same block address and different read outcomes.
    [<Test>]
    member _.ManifestSharedBlockObservesLaterFailures() =
        let common = textBytes "same\n"
        let first, _, payloads = blockFile [ common; textBytes "new\n" ]
        let older, olderBytes, olderPayloads = blockFile [ common; textBytes "old\n" ]
        let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))

        materializeWithReaders failingWholeFileReader resolve (fun _ address _ _ -> Task.FromResult(Ok payloads[address])) first
        |> expectOk
        |> ignore

        let shared = (encodeBlock common).Address

        let unavailable _ address _ _ =
            if address = shared then
                Task.FromResult(Error(GraceError.Create "no longer readable" correlationId))
            else
                Task.FromResult(Ok olderPayloads[address])

        materializeWithReaders failingWholeFileReader resolve unavailable older
        |> expectErrorContains "no longer readable"

        let corrupt _ address _ _ =
            let bytes = Array.copy olderPayloads[address]

            if address = shared then
                bytes[0] <- bytes[0] ^^^ 0xffuy

            Task.FromResult(Ok bytes)

        materializeWithReaders failingWholeFileReader resolve corrupt older
        |> expectErrorContains "Invalid manifest reconstruction"

        let recovered =
            materializeWithReaders failingWholeFileReader resolve (fun _ address _ _ -> Task.FromResult(Ok olderPayloads[address])) older
            |> expectOk

        Assert.That(recovered.Bytes = olderBytes, Is.True)

        let invalid manifest address _ _ =
            let metadata = resolveBlock manifest address
            Task.FromResult(Ok(if address = shared then { metadata with BlockFormatVersion = 0s } else metadata))

        materializeWithReaders failingWholeFileReader invalid unavailable older
        |> expectErrorContains "BlockFormatVersion"

        use source = new CancellationTokenSource()

        let cancel manifest address id token =
            if address = shared then
                source.Cancel()

            resolve manifest address id token

        let read _ (address: ContentBlockAddress) _ (token: CancellationToken) =
            Assert.That(address, Is.EqualTo(shared))
            token.ThrowIfCancellationRequested()
            Task.FromResult(Error(GraceError.Create "missed cancellation" correlationId))

        let pending = AnnotationMaterialization.materializeTextWithReaders failingWholeFileReader cancel read older correlationId source.Token

        Assert.Catch<OperationCanceledException>(fun () -> pending.GetAwaiter().GetResult() |> ignore)
        |> ignore

    /// Reject inconsistent size before storage, then check the hash and UTF-8 after reconstruction.
    [<Test>]
    member _.ManifestValidBlocksStillRequireExactSizeHashAndUtf8() =
        let check parts change expected (expectedReads: int) =
            let mutable reads = 0
            let file, _, payloads = blockFile parts
            change file
            let resolve manifest address _ _ = Task.FromResult(Ok(resolveBlock manifest address))

            let read _ address _ _ =
                reads <- reads + 1
                Task.FromResult(Ok payloads[address])

            materializeWithReaders failingWholeFileReader resolve read file
            |> expectErrorContains expected

            Assert.That(reads, Is.EqualTo(expectedReads))

        let parts = [ textBytes "a"; textBytes "b" ]
        check parts (fun file -> file.Size <- file.Size + 1L) "FileManifest.Size" 0
        check parts (fun file -> file.Sha256Hash <- Sha256Hash "incorrect") "FileVersion.Sha256Hash" 2
        check [ textBytes "a"; [| 0xffuy |] ] ignore "not valid UTF-8" 2
