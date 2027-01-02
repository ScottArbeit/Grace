namespace Grace.Server.Tests

open Grace.Server
open Grace.Actors
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Orleans.Serialization

/// Covers normal File Materialization Server behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type NormalFileMaterializationServerTests() =

    let correlationId = "corr-normal-file-materialization"

    let bytes (text: string) = Encoding.UTF8.GetBytes text

    /// Builds gunzip Bytes test data for the server unit normal File Materialization scenarios in this file.
    let gunzipBytes (payload: byte array) =
        use source = new MemoryStream(payload)
        use gzipStream = new GZipStream(source, CompressionMode.Decompress, leaveOpen = false)
        use output = new MemoryStream()
        gzipStream.CopyTo(output)
        output.ToArray()

    /// Builds looks Like Gzip test data for the server unit normal File Materialization scenarios in this file.
    let looksLikeGzip (payload: byte array) = payload.Length >= 2 && payload[0] = 0x1fuy && payload[1] = 0x8buy

    /// Builds sha256 Hex test data for the server unit normal File Materialization scenarios in this file.
    let sha256Hex (payload: byte array) =
        SHA256.HashData(payload)
        |> Convert.ToHexString
        |> fun value -> value.ToLowerInvariant()

    /// Builds expect Encoded Ok test data for the server unit normal File Materialization scenarios in this file.
    let expectEncodedOk result =
        match result with
        | Ok value -> value
        | Error error ->
            Assert.Fail($"Expected ContentBlockFormat.encode Ok but got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Exercises these tests by encoding Block coverage for the server unit normal File Materialization scenario.
    let encodeBlock payload =
        ContentBlockFormat.encode [ ContentBlockFormat.createChunk 0L payload ]
        |> expectEncodedOk

    /// Builds file Version test data for the server unit normal File Materialization scenarios in this file.
    let fileVersion (relativePath: string) (payload: byte array) =
        FileVersion.CreateWithHashes
            (RelativePath relativePath)
            (Sha256Hash(sha256Hex payload))
            (Blake3Hash(ContentAddress.computeBlake3Hex payload))
            String.Empty
            true
            (int64 payload.Length)

    /// Builds manifest For Blocks test data for the server unit normal File Materialization scenarios in this file.
    let manifestForBlocks (storagePoolId: StoragePoolId) (payload: byte array) (blocks: (ContentBlockFormat.EncodedContentBlock * int64 * int64) array) =
        let manifestBlocks =
            blocks
            |> Array.map (fun (block, offset, size) -> ContentBlock.Create(block.Address, offset, size))
            |> Array.toList

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex payload),
                int64 payload.Length,
                storagePoolId,
                manifestBlocks
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Builds manifest File test data for the server unit normal File Materialization scenarios in this file.
    let manifestFile (relativePath: string) (storagePoolId: StoragePoolId) (payload: byte array) =
        let block = encodeBlock payload
        let manifest = manifestForBlocks storagePoolId payload [| block, 0L, int64 payload.Length |]
        let fileVersion = fileVersion relativePath payload
        fileVersion.ContentReference <- FileContentReference.FileManifest manifest
        fileVersion, manifest, [| block |]

    /// Builds placement For test data for the server unit normal File Materialization scenarios in this file.
    let placementFor (storagePoolId: StoragePoolId) (address: ContentBlockAddress) (objectKey: string) =
        {
            StorageAccountName = $"account-{storagePoolId}"
            StorageContainerName = StorageContainerName $"container-{storagePoolId}"
            ObjectKey = objectKey
            ETag = Some $"etag-{address}"
        }

    /// Builds metadata For test data for the server unit normal File Materialization scenarios in this file.
    let metadataFor (storagePoolId: StoragePoolId) (block: ContentBlock) (placement: ContentBlockStoragePlacement) =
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
        (requests: ResizeArray<ContentBlockAddress array>)
        : NormalFileMaterialization.ContentBlockMetadataBatchResolver
        =
        fun manifest addresses correlationId _ ->
            task {
                requests.Add(Array.copy addresses)
                let records = ResizeArray<ContentBlockMetadata>()
                let mutable error = None
                let mutable index = 0

                while index < addresses.Length && Option.isNone error do
                    let key = (manifest.StoragePoolId, manifest.ManifestAddress, addresses[index])

                    match metadata.TryGetValue key with
                    | true, value -> records.Add value
                    | false, _ ->
                        error <-
                            Some(GraceError.Create $"missing metadata for {manifest.StoragePoolId}/{manifest.ManifestAddress}/{addresses[index]}" correlationId)

                    index <- index + 1

                match error with
                | Some error -> return Error error
                | None -> return Ok(records.ToArray())
            }

    let contentBlockReaderFrom
        (objects: IDictionary<string, byte array>)
        (readPlacements: ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>)
        : NormalFileMaterialization.ContentBlockPlacementPayloadReader
        =
        fun placement contentBlockAddress correlationId _ ->
            task {
                readPlacements.Add((contentBlockAddress, placement))

                match objects.TryGetValue placement.ObjectKey with
                | true, payload -> return Ok payload
                | false, _ -> return Error(GraceError.Create $"missing placement object {placement.ObjectKey}" correlationId)
            }

    /// Builds whole File Reader From test data for the server unit normal File Materialization scenarios in this file.
    let wholeFileReaderFrom (objects: IDictionary<string, byte array>) : NormalFileMaterialization.ObjectPayloadReader =
        fun objectKey correlationId _ ->
            task {
                match objects.TryGetValue objectKey with
                | true, payload -> return Ok payload
                | false, _ -> return Error(GraceError.Create $"missing object {objectKey}" correlationId)
            }

    let failingWholeFileReader: NormalFileMaterialization.ObjectPayloadReader =
        fun objectKey correlationId _ -> task { return Error(GraceError.Create $"whole-file reader should not be called for {objectKey}" correlationId) }

    /// Builds writer To test data for the server unit normal File Materialization scenarios in this file.
    let writerTo (objects: IDictionary<string, byte array>) (writes: ResizeArray<string * byte array>) : NormalFileMaterialization.ObjectPayloadWriter =
        fun objectKey payload _ _ ->
            task {
                writes.Add((objectKey, Array.copy payload))
                objects[objectKey] <- Array.copy payload
                return Ok()
            }

    /// Builds materialize Bytes test data for the server unit normal File Materialization scenarios in this file.
    let materializeBytes wholeFileReader metadataResolver contentBlockReader fileVersion objectKey =
        NormalFileMaterialization.materializeBytesWithReaders
            wholeFileReader
            metadataResolver
            contentBlockReader
            fileVersion
            objectKey
            correlationId
            CancellationToken.None
        |> fun operation -> operation.GetAwaiter().GetResult()

    /// Builds materialize For Download test data for the server unit normal File Materialization scenarios in this file.
    let materializeForDownload wholeFileReader writer metadataResolver contentBlockReader fileVersion objectKey =
        NormalFileMaterialization.materializeForDownloadWithReaders
            wholeFileReader
            writer
            metadataResolver
            contentBlockReader
            fileVersion
            objectKey
            correlationId
            CancellationToken.None
        |> fun operation -> operation.GetAwaiter().GetResult()

    /// Builds expect Ok test data for the server unit normal File Materialization scenarios in this file.
    let expectOk result =
        match result with
        | Ok value -> value
        | Error error ->
            Assert.Fail($"Expected normal file materialization to succeed, got {error.Error}.")
            Unchecked.defaultof<byte array>

    /// Builds expect Unit Ok test data for the server unit normal File Materialization scenarios in this file.
    let expectUnitOk result =
        match result with
        | Ok() -> ()
        | Error error -> Assert.Fail($"Expected normal file materialization to succeed, got {error.Error}.")

    /// Builds expect Error Contains test data for the server unit normal File Materialization scenarios in this file.
    let expectErrorContains expected result =
        match result with
        | Ok _ -> Assert.Fail("Expected normal file materialization to fail.")
        | Error error -> Assert.That(error.Error, Does.Contain(expected))

    let addMetadata
        (metadata: IDictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>)
        (manifest: FileManifest)
        (storagePoolId: StoragePoolId)
        (block: ContentBlock)
        (placement: ContentBlockStoragePlacement)
        =
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, block.Address)] <- metadataFor storagePoolId block placement

    /// Give each one-byte block its own recorded placement so tests can control the completion of individual reads.
    let downloadBlocksWithPlacement place count read write cancellationToken =
        let payload = Array.init count byte
        let blocks = payload |> Array.map (fun value -> encodeBlock [| value |])
        let ranges = blocks |> Array.mapi (fun index block -> block, int64 index, 1L)
        let manifest = manifestForBlocks (StoragePoolId "ordered-reads") payload ranges
        let file = fileVersion "/ordered.bin" payload
        file.ContentReference <- FileContentReference.FileManifest manifest
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        let positions = Dictionary<ContentBlockAddress, int>()

        for index in 0 .. blocks.Length - 1 do
            let block = manifest.Blocks[index]

            let placement =
                placementFor manifest.StoragePoolId block.Address $"stored/{index}"
                |> place index

            addMetadata metadata manifest manifest.StoragePoolId block placement
            positions.Add(block.Address, index)

        let readBlock (placement: ContentBlockStoragePlacement) address _ token =
            let index = positions[address]
            Assert.That(placement.ObjectKey, Is.EqualTo($"stored/{index}"))
            read index blocks[index].Payload token

        NormalFileMaterialization.materializeForDownloadWithReaders
            failingWholeFileReader
            write
            (metadataResolverFrom metadata (ResizeArray()))
            readBlock
            file
            "normal/ordered.bin"
            correlationId
            cancellationToken

    /// Use one container unless a case needs to exercise a change of storage location.
    let downloadBlocks count = downloadBlocksWithPlacement (fun _ placement -> placement) count

    /// Verifies that whole File Content Materializes Repository Object Including Empty File.
    [<Test>]
    member _.WholeFileContentMaterializesRepositoryObjectIncludingEmptyFile() =
        let payload = Array.empty<byte>
        let target = fileVersion "/empty.bin" payload
        let objectKey = StorageKeys.wholeFileContentObjectKey target
        let objects = Dictionary<string, byte array>()
        objects[objectKey] <- payload
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        let result =
            materializeBytes
                (wholeFileReaderFrom objects)
                (metadataResolverFrom (Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()) metadataRequests)
                (contentBlockReaderFrom objects readPlacements)
                target
                objectKey
            |> expectOk

        Assert.That(result, Is.Empty)
        Assert.That(metadataRequests, Is.Empty)
        Assert.That(readPlacements, Is.Empty)

    /// A manifest with no download projection must supply the same stored payload as normal download.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.ZipFromManifestOnly(binary: bool) =
        task {
            let payload = bytes "never downloaded\n"
            let target, manifest, blocks = manifestFile "nested/item" (StoragePoolId "zip-pool") payload
            target.IsBinary <- binary
            let placement = placementFor manifest.StoragePoolId blocks[0].Address "compacted/item"
            let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
            addMetadata metadata manifest manifest.StoragePoolId manifest.Blocks[0] placement
            let objects = Dictionary<string, byte array>()
            let reads = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()
            let resolve = metadataResolverFrom metadata (ResizeArray())

            let read location address correlation token =
                task {
                    match! contentBlockReaderFrom objects reads location address correlation token with
                    | Error _ -> return raise (Azure.RequestFailedException(404, "missing payload", "BlobNotFound", null))
                    | Ok payload -> return Ok payload
                }

            let mutable projections = 0

            let whole _ =
                projections <- projections + 1
                Task.FromResult(None: Stream option)

            let openSource = NormalFileMaterialization.openZipSourceWithReaders whole resolve read correlationId
            let mutable published = None

            let publish (stream: Stream) _ =
                task {
                    use output = new MemoryStream()
                    do! stream.CopyToAsync(output)
                    published <- Some(output.ToArray())
                }

            let id = Guid.NewGuid()

            let build () =
                Grace.Actors.DirectoryVersion.buildZip
                    id
                    []
                    [ target ]
                    (fun _ _ -> Task.FromResult None)
                    (fun _ -> failwith "unexpected child")
                    openSource
                    publish

            let mutable failed = false

            try
                do! build ()
            with :? FileNotFoundException as ex when NormalFileMaterialization.isMissingZipSource ex ->
                failed <- true

            Assert.That(failed && published.IsNone, Is.True)
            objects[placement.ObjectKey] <- blocks[0].Payload
            do! build ()
            Assert.That(projections, Is.Zero)
            Assert.That(reads, Has.Count.EqualTo(2))
            use input = new MemoryStream(published.Value)
            use zip = new ZipArchive(input, ZipArchiveMode.Read)
            let entry = zip.GetEntry(target.RelativePath)
            Assert.That(entry.Comment, Is.EqualTo(target.GetObjectFileName))
            use content = entry.Open()
            use stored = new MemoryStream()
            do! content.CopyToAsync(stored)
            let actual = if binary then stored.ToArray() else gunzipBytes (stored.ToArray())
            Assert.That(actual, Is.EqualTo(payload))
        }

    /// Only a known missing ZIP payload may let the rest of Commit handling continue.
    [<Test>]
    member _.CommitZipWarmupPreservesOtherFailures() =
        task {
            let services = ServiceCollection()

            services.AddSerializer(fun builder ->
                builder.AddJsonSerializer(
                    isSupported =
                        (fun t ->
                            not (isNull t.Namespace)
                            && t.Namespace.StartsWith("Grace", StringComparison.Ordinal)),
                    jsonSerializerOptions = Constants.JsonSerializerOptions
                )
                |> ignore)
            |> ignore

            use provider = services.BuildServiceProvider()
            let serializer = provider.GetRequiredService<Serializer>()
            let mutable failure = None

            try
                do!
                    Grace.Actors.DirectoryVersion.buildZip
                        (Guid.NewGuid())
                        []
                        [ fileVersion "item" (bytes "absent") ]
                        (fun _ _ -> Task.FromResult None)
                        (fun _ -> failwith "unexpected child")
                        (fun _ -> Task.FromResult None)
                        (fun _ _ -> failwith "unexpected publish")
            with ex ->
                failure <- Some ex

            let remote = serializer.Deserialize<exn>(serializer.SerializeToArray<exn>(failure.Value))
            let warm = Notification.warmCommitZip (Guid.NewGuid())

            for ex in
                [
                    IOException("provider") :> exn
                    FileNotFoundException("unrelated")
                    OperationCanceledException()
                ] do
                let mutable caught = None

                try
                    do! warm (Task.FromException<Uri>(ex))
                with error ->
                    caught <- Some error

                Assert.That(caught.Value, Is.SameAs(ex))

            do! warm (Task.FromException<Uri>(remote))
        }

    /// Verifies that manifest Backed Binary Normal Download Publishes Raw Bytes From Stored Placement.
    [<Test>]
    member _.ManifestBackedBinaryNormalDownloadPublishesRawBytesFromStoredPlacement() =
        let payload = bytes "manifest normal download bytes"
        let target, manifest, blocks = manifestFile "/nested/historical/file.bin" (StoragePoolId "pool-download") payload
        let objectKey = "normal/materialized/historical-file.bin"
        let recordedPlacement = placementFor manifest.StoragePoolId blocks[0].Address "recorded/compacted/block"
        let addressOnlyPlacement = placementFor manifest.StoragePoolId blocks[0].Address (StorageKeys.contentBlockObjectKey blocks[0].Address)
        let objects = Dictionary<string, byte array>()
        objects[recordedPlacement.ObjectKey] <- blocks[0].Payload
        objects[addressOnlyPlacement.ObjectKey] <- bytes "address-only fallback must not be read"
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest manifest.StoragePoolId manifest.Blocks[0] recordedPlacement
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()
        let writes = ResizeArray<string * byte array>()

        materializeForDownload
            failingWholeFileReader
            (writerTo objects writes)
            (metadataResolverFrom metadata metadataRequests)
            (contentBlockReaderFrom objects readPlacements)
            target
            objectKey
        |> expectUnitOk

        Assert.That(writes, Has.Count.EqualTo(1))
        Assert.That(fst writes[0], Is.EqualTo(objectKey))
        Assert.That(((snd writes[0]) = payload), Is.True)
        Assert.That(looksLikeGzip (snd writes[0]), Is.False)
        Assert.That(readPlacements, Has.Count.EqualTo(1))
        Assert.That(snd readPlacements[0], Is.EqualTo(recordedPlacement))
        Assert.That(metadataRequests, Has.Count.EqualTo(1))
        Assert.That((metadataRequests[0] = [| blocks[0].Address |]), Is.True)

    /// Verifies that whole-file materialization rejects missing mandatory hashes before selecting a storage reader.
    [<Test>]
    member _.WholeFileNormalDownloadRejectsMissingHashesBeforeStorageAccess() =
        let payload = bytes "whole file missing hashes"
        let target = fileVersion "/missing-hashes.bin" payload
        let objectKey = StorageKeys.wholeFileContentObjectKey target
        let wholeFileReads = ResizeArray<string>()
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let blockReads = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        let wholeFileReader: NormalFileMaterialization.ObjectPayloadReader =
            fun key correlationId _ ->
                task {
                    wholeFileReads.Add key
                    return Error(GraceError.Create $"whole-file reader should not be called for {key}" correlationId)
                }

        let materializeWithMissingHash expectedError setMissingHash =
            setMissingHash ()

            materializeBytes
                wholeFileReader
                (metadataResolverFrom (Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()) metadataRequests)
                (contentBlockReaderFrom (Dictionary<string, byte array>()) blockReads)
                target
                objectKey
            |> expectErrorContains expectedError

            Assert.That(wholeFileReads, Is.Empty)
            Assert.That(metadataRequests, Is.Empty)
            Assert.That(blockReads, Is.Empty)

        materializeWithMissingHash "FileVersion.Sha256Hash" (fun () -> target.Sha256Hash <- Sha256Hash String.Empty)
        target.Sha256Hash <- Sha256Hash(sha256Hex payload)
        materializeWithMissingHash "FileVersion.Blake3Hash" (fun () -> target.Blake3Hash <- Blake3Hash String.Empty)

    /// Verifies that manifest-backed materialization rejects missing mandatory hashes before any storage access.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsMissingHashesBeforeStorageAccess() =
        let payload = bytes "manifest missing sha256"
        let target, manifest, blocks = manifestFile "/missing-sha256.bin" (StoragePoolId "pool-missing-sha256") payload
        let placement = placementFor manifest.StoragePoolId blocks[0].Address "stored/missing-sha256"
        let objects = Dictionary<string, byte array>()
        objects[placement.ObjectKey] <- blocks[0].Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest manifest.StoragePoolId manifest.Blocks[0] placement
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let blockReads = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        let materializeWithMissingHash expectedError setMissingHash =
            setMissingHash ()

            materializeBytes
                failingWholeFileReader
                (metadataResolverFrom metadata metadataRequests)
                (contentBlockReaderFrom objects blockReads)
                target
                "normal/missing-hashes.bin"
            |> expectErrorContains expectedError

            Assert.That(metadataRequests, Is.Empty)
            Assert.That(blockReads, Is.Empty)

        materializeWithMissingHash "FileVersion.Sha256Hash" (fun () -> target.Sha256Hash <- Sha256Hash String.Empty)
        target.Sha256Hash <- Sha256Hash(sha256Hex payload)
        materializeWithMissingHash "FileVersion.Blake3Hash" (fun () -> target.Blake3Hash <- Blake3Hash String.Empty)

    /// Verifies that manifest Backed Non Binary Normal Download Publishes Gzip Payload For Whole File Compatibility.
    [<Test>]
    member _.ManifestBackedNonBinaryNormalDownloadPublishesGzipPayloadForWholeFileCompatibility() =
        let payload = bytes "manifest text download bytes\nline two\n"
        let target, manifest, blocks = manifestFile "/nested/historical/file.txt" (StoragePoolId "pool-download-text") payload
        target.IsBinary <- false
        let objectKey = "normal/materialized/historical-file.txt"
        let recordedPlacement = placementFor manifest.StoragePoolId blocks[0].Address "recorded/compacted/text-block"
        let objects = Dictionary<string, byte array>()
        objects[recordedPlacement.ObjectKey] <- blocks[0].Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest manifest.StoragePoolId manifest.Blocks[0] recordedPlacement
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()
        let writes = ResizeArray<string * byte array>()

        materializeForDownload
            failingWholeFileReader
            (writerTo objects writes)
            (metadataResolverFrom metadata metadataRequests)
            (contentBlockReaderFrom objects readPlacements)
            target
            objectKey
        |> expectUnitOk

        Assert.That(writes, Has.Count.EqualTo(1))
        Assert.That(fst writes[0], Is.EqualTo(objectKey))
        Assert.That(((snd writes[0]) = payload), Is.False)
        Assert.That(looksLikeGzip (snd writes[0]), Is.True)
        Assert.That((gunzipBytes (snd writes[0]) = payload), Is.True)
        Assert.That(readPlacements, Has.Count.EqualTo(1))
        Assert.That(snd readPlacements[0], Is.EqualTo(recordedPlacement))
        Assert.That(metadataRequests, Has.Count.EqualTo(1))
        Assert.That((metadataRequests[0] = [| blocks[0].Address |]), Is.True)

    /// Hold the first read until the second starts. A, B, A must still use one metadata batch and two reads, in order.
    [<Test; NonParallelizable>]
    member _.ManifestBackedMultiBlockDownloadBatchesMetadataAndReadsEachDistinctBlockOnce() =
        let first = bytes "first block "
        let second = bytes "second block "
        let payload = Array.concat [ first; second; first ]
        let firstBlock = encodeBlock first
        let secondBlock = encodeBlock second
        let storagePoolId = StoragePoolId "pool-multi"

        let manifest =
            manifestForBlocks
                storagePoolId
                payload
                [|
                    firstBlock, 0L, int64 first.Length
                    secondBlock, int64 first.Length, int64 second.Length
                    firstBlock, int64 first.Length + int64 second.Length, int64 first.Length
                |]

        let target = fileVersion "/history/repeated.bin" payload
        target.ContentReference <- FileContentReference.FileManifest manifest
        let firstPlacement = placementFor storagePoolId firstBlock.Address "recorded/first"
        let secondPlacement = placementFor storagePoolId secondBlock.Address "recorded/second"
        let objects = Dictionary<string, byte array>()
        objects[firstPlacement.ObjectKey] <- firstBlock.Payload
        objects[secondPlacement.ObjectKey] <- secondBlock.Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest storagePoolId manifest.Blocks[0] firstPlacement
        addMetadata metadata manifest storagePoolId manifest.Blocks[1] secondPlacement
        let metadataRequests = ResizeArray<ContentBlockAddress array>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()
        let secondStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let read = contentBlockReaderFrom objects readPlacements

        let readOutOfOrder placement address correlation token =
            let result = read placement address correlation token

            if address = firstBlock.Address then
                task {
                    do! secondStarted.Task.WaitAsync(TimeSpan.FromSeconds 10.0)
                    return! result
                }
            else
                secondStarted.SetResult()
                result

        let result =
            materializeBytes failingWholeFileReader (metadataResolverFrom metadata metadataRequests) readOutOfOrder target "normal/repeated.bin"
            |> expectOk

        Assert.That((result = payload), Is.True)
        Assert.That(metadataRequests, Has.Count.EqualTo(1))

        let expectedMetadataRequest = [| firstBlock.Address; secondBlock.Address |]

        Assert.That((metadataRequests[0] = expectedMetadataRequest), Is.True)

        Assert.That(readPlacements, Has.Count.EqualTo(2))

        let expectedReadAddresses = [| firstBlock.Address; secondBlock.Address |]

        Assert.That(((readPlacements |> Seq.map fst |> Seq.toArray) = expectedReadAddresses), Is.True)

    /// A later, synchronous failure stops new reads but cannot replace the earlier block's error or exception.
    [<TestCase(true); TestCase(false); NonParallelizable>]
    member _.EarlierBlockFailureWinsEvenWhenItFinishesLast(firstThrows: bool) =
        task {
            let first = TaskCompletionSource<Result<byte array, GraceError>>(TaskCreationOptions.RunContinuationsAsynchronously)
            let disconnected = IOException("connection dropped")
            let failure = GraceError.Create "missing block" correlationId
            let mutable starts = 0

            let read index _ _ =
                Interlocked.Increment(&starts) |> ignore

                if index = 0 then first.Task
                elif firstThrows then Task.FromResult(Error failure)
                else raise disconnected

            let operation = downloadBlocks 32 read (fun _ _ _ _ -> failwith "Unexpected write") CancellationToken.None
            let returnedEarly = operation.IsCompleted

            if firstThrows then
                first.SetException disconnected
            else
                first.SetResult(Error failure)

            try
                let! result = operation.WaitAsync(TimeSpan.FromSeconds 10.0)
                Assert.That(firstThrows, Is.False)
                expectErrorContains "missing block" result
            with :? IOException as ex ->
                Assert.That(firstThrows, Is.True)
                Assert.That(ex, Is.SameAs(disconnected))

            Assert.That(returnedEarly, Is.False)
            Assert.That(starts, Is.EqualTo(2))
        }

    /// The first read fails as the second starts. Its error must wait for the second read to finish.
    [<Test; NonParallelizable>]
    member _.FirstFailureWaitsForLaterRead() =
        task {
            let first = TaskCompletionSource<Result<byte array, GraceError>>()
            let second = TaskCompletionSource<Result<byte array, GraceError>>(TaskCreationOptions.RunContinuationsAsynchronously)

            let read index _ _ =
                if index = 0 then
                    first.Task
                else
                    first.SetResult(Error(GraceError.Create "first block missing" correlationId))
                    second.Task

            let operation = downloadBlocks 2 read (fun _ _ _ _ -> failwith "Unexpected write") CancellationToken.None
            let returnedEarly = operation.IsCompleted
            second.SetException(IOException("second read disconnected"))
            let! result = operation.WaitAsync(TimeSpan.FromSeconds 10.0)
            Assert.That(returnedEarly, Is.False)
            expectErrorContains "first block missing" result
        }

    /// Resolving a cold container can create it. Neither an account nor a container change may run ahead of failure.
    [<TestCase(true); TestCase(false); NonParallelizable>]
    member _.FailureDoesNotOpenAnotherStorageLocation(changeAccount: bool) =
        task {
            let first = TaskCompletionSource<Result<byte array, GraceError>>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable starts = 0

            let place index (placement: ContentBlockStoragePlacement) =
                if index = 0 then placement
                elif changeAccount then { placement with StorageAccountName = "other" }
                else { placement with StorageContainerName = StorageContainerName "other" }

            let read _ _ _ =
                Interlocked.Increment(&starts) |> ignore
                first.Task

            let operation = downloadBlocksWithPlacement place 2 read (fun _ _ _ _ -> failwith "Unexpected write") CancellationToken.None
            first.SetResult(Error(GraceError.Create "first read failed" correlationId))
            let! result = operation.WaitAsync(TimeSpan.FromSeconds 10.0)
            expectErrorContains "first read failed" result
            Assert.That(starts, Is.EqualTo(1))
        }

    /// An in-flight provider may return bytes after cancellation. Do not start a third read or publish those bytes.
    [<Test; NonParallelizable>]
    member _.CancellationDrainsStartedReadsWithoutPublishing() =
        task {
            use cancellation = new CancellationTokenSource()
            let first = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable starts = 0
            let mutable writes = 0

            let read index bytes (token: CancellationToken) =
                task {
                    Assert.That(token, Is.EqualTo(cancellation.Token))
                    Interlocked.Increment(&starts) |> ignore

                    if index = 0 then
                        do! first.Task
                    elif index = 1 then
                        cancellation.Cancel()

                    return Ok bytes
                }

            let write _ _ _ _ =
                Interlocked.Increment(&writes) |> ignore
                Task.FromResult(Ok())

            let operation = downloadBlocks 32 read write cancellation.Token
            let returnedEarly = operation.IsCompleted
            first.SetResult()

            try
                let! _ = operation.WaitAsync(TimeSpan.FromSeconds 10.0)
                Assert.Fail("Expected cancellation.")
            with :? OperationCanceledException as ex ->
                Assert.That(ex.CancellationToken, Is.EqualTo(cancellation.Token))

            Assert.That(returnedEarly, Is.False)
            Assert.That(starts, Is.EqualTo(2))
            Assert.That(writes, Is.Zero)
        }

    /// Competing downloads share one limit. A queued request can cancel while all of the storage reads are stalled.
    [<Test; NonParallelizable>]
    member _.SimultaneousFilesBoundStorageReadsAndCancelQueuedWork() =
        task {
            let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable active = 0
            let mutable peak = 0

            let read _ bytes _ =
                task {
                    lock release (fun () ->
                        active <- active + 1
                        peak <- max peak active)

                    try
                        do! release.Task
                        return Ok bytes
                    finally
                        lock release (fun () -> active <- active - 1)
                }

            let write _ _ _ _ = Task.FromResult(Ok())
            let downloads = Array.init 20 (fun _ -> downloadBlocks 4 read write CancellationToken.None)
            use cancellation = new CancellationTokenSource()
            let queued = downloadBlocks 1 (fun _ _ _ -> failwith "Canceled read started") write cancellation.Token
            cancellation.Cancel()

            try
                try
                    let! _ = queued.WaitAsync(TimeSpan.FromSeconds 10.0)
                    Assert.Fail("Expected queued request to cancel.")
                with :? OperationCanceledException as ex ->
                    Assert.That(ex.CancellationToken, Is.EqualTo(cancellation.Token))
            finally
                release.SetResult()

            let! results = Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds 10.0)
            results |> Array.iter expectUnitOk
            Assert.That(active, Is.Zero)
            Assert.That(peak, Is.InRange(2, Constants.ServerStorageParallelOptions.MaxDegreeOfParallelism))
        }

    /// Verifies that manifest Backed Normal Download Rejects Wrong Pool Metadata.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsWrongPoolMetadata() =
        let payload = bytes "wrong pool"
        let target, manifest, blocks = manifestFile "/wrong-pool.bin" (StoragePoolId "pool-correct") payload
        let wrongPool = StoragePoolId "pool-wrong"
        let placement = placementFor wrongPool blocks[0].Address "wrong-pool/object"
        let objects = Dictionary<string, byte array>()
        objects[placement.ObjectKey] <- blocks[0].Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest wrongPool manifest.Blocks[0] placement
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom metadata (ResizeArray<ContentBlockAddress array>()))
            (contentBlockReaderFrom objects readPlacements)
            target
            "normal/wrong-pool.bin"
        |> expectErrorContains "StoragePoolId does not match FileManifest.StoragePoolId"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Normal Download Rejects Missing Block Metadata.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsMissingBlockMetadata() =
        let payload = bytes "missing metadata"
        let target, _, _ = manifestFile "/missing.bin" (StoragePoolId "pool-missing") payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        let readPlacements = ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom metadata (ResizeArray<ContentBlockAddress array>()))
            (contentBlockReaderFrom (Dictionary<string, byte array>()) readPlacements)
            target
            "normal/missing.bin"
        |> expectErrorContains "missing metadata"

        Assert.That(readPlacements, Is.Empty)

    /// Verifies that manifest Backed Normal Download Rejects Wrong Block Hash.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsWrongBlockHash() =
        let payload = bytes "expected payload"
        let target, manifest, blocks = manifestFile "/wrong-hash.bin" (StoragePoolId "pool-hash") payload
        let otherBlock = encodeBlock (bytes "different valid block")
        let placement = placementFor manifest.StoragePoolId blocks[0].Address "stored/wrong-hash"
        let objects = Dictionary<string, byte array>()
        objects[placement.ObjectKey] <- otherBlock.Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest manifest.StoragePoolId manifest.Blocks[0] placement

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom metadata (ResizeArray<ContentBlockAddress array>()))
            (contentBlockReaderFrom objects (ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()))
            target
            "normal/wrong-hash.bin"
        |> expectErrorContains "Invalid manifest reconstruction"

    /// Verifies that manifest Backed Normal Download Rejects Invalid Range Order.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsInvalidRangeOrder() =
        let first = bytes "first"
        let second = bytes "second"
        let payload = Array.concat [ first; second ]
        let firstBlock = encodeBlock first
        let secondBlock = encodeBlock second
        let storagePoolId = StoragePoolId "pool-range-order"

        let manifest = manifestForBlocks storagePoolId payload [| firstBlock, 0L, int64 first.Length; secondBlock, 99L, int64 second.Length |]

        let target = fileVersion "/invalid-range.bin" payload
        target.ContentReference <- FileContentReference.FileManifest manifest
        let firstPlacement = placementFor storagePoolId firstBlock.Address "stored/range/first"
        let secondPlacement = placementFor storagePoolId secondBlock.Address "stored/range/second"
        let objects = Dictionary<string, byte array>()
        objects[firstPlacement.ObjectKey] <- firstBlock.Payload
        objects[secondPlacement.ObjectKey] <- secondBlock.Payload
        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        addMetadata metadata manifest storagePoolId manifest.Blocks[0] firstPlacement
        addMetadata metadata manifest storagePoolId manifest.Blocks[1] secondPlacement

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom metadata (ResizeArray<ContentBlockAddress array>()))
            (contentBlockReaderFrom objects (ResizeArray<ContentBlockAddress * ContentBlockStoragePlacement>()))
            target
            "normal/invalid-range.bin"
        |> expectErrorContains "BlockRangeOutOfOrder"

    /// Verifies that manifest Backed Normal Download Rejects Size Mismatch.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsSizeMismatch() =
        let payload = bytes "size mismatch"
        let target, manifest, _ = manifestFile "/size-mismatch.bin" (StoragePoolId "pool-size") payload
        let mismatchedManifest = { manifest with Size = manifest.Size + 1L }
        target.ContentReference <- FileContentReference.FileManifest mismatchedManifest

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom (Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()) (ResizeArray()))
            (contentBlockReaderFrom (Dictionary<string, byte array>()) (ResizeArray()))
            target
            "normal/size-mismatch.bin"
        |> expectErrorContains "FileManifest.Size"

    /// Verifies that manifest Backed Normal Download Rejects Stale Active Range Evidence.
    [<Test>]
    member _.ManifestBackedNormalDownloadRejectsStaleActiveRangeEvidence() =
        let payload = bytes "stale placement range"
        let target, manifest, blocks = manifestFile "/stale-range.bin" (StoragePoolId "pool-stale") payload
        let placement = placementFor manifest.StoragePoolId blocks[0].Address "recorded/stale-range"

        let staleMetadata =
            { metadataFor manifest.StoragePoolId manifest.Blocks[0] placement with
                Ranges =
                    [|
                        { OrdinalStart = 0; OrdinalCount = 1; ActiveManifestCount = 0; PhysicalOffset = 0L; PhysicalLength = manifest.Blocks[0].Size }
                    |]
            }

        let metadata = Dictionary<StoragePoolId * ManifestAddress * ContentBlockAddress, ContentBlockMetadata>()
        metadata[(manifest.StoragePoolId, manifest.ManifestAddress, blocks[0].Address)] <- staleMetadata

        materializeBytes
            failingWholeFileReader
            (metadataResolverFrom metadata (ResizeArray<ContentBlockAddress array>()))
            (contentBlockReaderFrom (Dictionary<string, byte array>()) (ResizeArray()))
            target
            "normal/stale-range.bin"
        |> expectErrorContains "active ranges do not cover"
