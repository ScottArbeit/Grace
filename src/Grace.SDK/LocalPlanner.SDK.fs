namespace Grace.SDK

open Grace.Shared
open Grace.Types.Common
open System
open System.Collections.Generic
open System.IO

/// Pure local planning for manifest-backed file uploads.
module LocalPlanner =
    let DefaultBlockFormat = ContentBlockFormat.FormatName

    /// Manifest-planning knobs that choose eligibility, chunking, and block payload format.
    type Options =
        {
            EligibilityPolicy: ManifestEligibilityPolicy
            ChunkingSuiteId: ChunkingSuiteId
            BlockFormat: string
        }

        /// Default manifest planning settings used by the SDK upload path.
        static member Default =
            {
                EligibilityPolicy = ManifestEligibilityPolicy.Default
                ChunkingSuiteId = ChunkingSuiteId RabinChunking.SuiteName
                BlockFormat = DefaultBlockFormat
            }

    /// Whole-file payload retained when a file is not eligible for manifest-backed upload.
    type FallbackUploadPlan = { Bytes: byte array }

    /// Local Rabin chunk with its file offset, length, content address, and key-chunk status.
    type LocalChunkPlan = { ChunkIndex: int; Offset: int64; Length: int; Address: ChunkAddress; IsKeyChunk: bool }

    /// Distinct chunk address advertised to the server for dedupe discovery.
    type KeyChunkPlan = { ChunkIndex: int; Offset: int64; Length: int; Address: ChunkAddress }

    /// Logical manifest block built from consecutive chunks and tied back to file byte ranges. KeyChunkAddress is its first
    /// chunk, the one the SDK asks about to find out whether the server already has the block.
    type ContentBlockPlan =
        {
            BlockIndex: int
            Offset: int64
            Size: int64
            Address: ContentBlockAddress
            ChunkIndexes: int array
            ChunkAddresses: ChunkAddress array
            KeyChunkAddress: ChunkAddress
            DuplicateOfBlockIndex: int option
        }

    /// Encodable block payload the SDK may upload when the server cannot reuse the block.
    type ContentBlockUploadPlan = { BlockIndex: int; BlockAddress: ContentBlockAddress; Bytes: byte array }

    /// Complete local upload plan including manifest metadata, dedupe keys, block layout, and fallback bytes.
    type LocalFilePlan =
        {
            ReferenceType: FileContentReferenceType
            FileContentHash: FileContentHash
            ExpectedSize: int64
            ChunkingSuiteId: ChunkingSuiteId
            ManifestAddress: ManifestAddress option
            Chunks: LocalChunkPlan array
            KeyChunks: KeyChunkPlan array
            Blocks: ContentBlockPlan array
            ContentBlockUploads: ContentBlockUploadPlan array
            FallbackUpload: FallbackUploadPlan option
        }

    /// Copies a byte range into an isolated payload buffer for a planned ContentBlock upload.
    let private copyRange (bytes: byte array) offset length =
        let copied = Array.zeroCreate<byte> length
        Array.Copy(bytes, offset, copied, 0, length)
        copied

    /// Builds the whole-file upload plan used when manifest eligibility or chunking is unavailable.
    let private fallbackPlan (options: Options) (fileContentHash: FileContentHash) expectedSize bytes =
        {
            ReferenceType = FileContentReferenceType.WholeFileContent
            FileContentHash = fileContentHash
            ExpectedSize = expectedSize
            ChunkingSuiteId = options.ChunkingSuiteId
            ManifestAddress = None
            Chunks = Array.empty
            KeyChunks = Array.empty
            Blocks = Array.empty
            ContentBlockUploads = Array.empty
            FallbackUpload = Some { Bytes = Array.copy bytes }
        }

    /// Rejects planner options that request a chunking suite the SDK cannot reproduce locally.
    let private ensureSupportedChunkingSuite (options: Options) =
        if options.ChunkingSuiteId
           <> ChunkingSuiteId RabinChunking.SuiteName then
            invalidArg "ChunkingSuiteId" $"Only {RabinChunking.SuiteName} is supported by the local planner."

    /// The fewest chunks in a ContentBlock, except the last block of a file.
    [<Literal>]
    let private MinimumBlockChunks = 4

    /// The most chunks in a ContentBlock. With 128 KiB chunks a block is at most 1.5 MiB.
    [<Literal>]
    let private MaximumBlockChunks = 12

    /// Groups consecutive chunks into ContentBlocks of about seven chunks. A block ends at a chunk whose address ends in
    /// a hex digit divisible by four. Because the content picks the boundaries, blocks after an insertion or a deletion
    /// line up with the earlier version's blocks again and can be reused; a fixed count per block would shift them all.
    let private groupIntoBlocks (chunks: LocalChunkPlan array) =
        let blocks = ResizeArray<LocalChunkPlan array>()
        let mutable first = 0

        for index in 0 .. chunks.Length - 1 do
            let chunkCount = index - first + 1
            let address = chunks[index].Address

            if index = chunks.Length - 1
               || chunkCount = MaximumBlockChunks
               || (chunkCount >= MinimumBlockChunks
                   && "048c".Contains address[address.Length - 1]) then
                blocks.Add chunks[first..index]
                first <- index + 1

        blocks.ToArray()

    /// Chunks the file bytes, identifies key chunks, groups upload blocks, and computes the manifest address.
    let private planManifest (options: Options) (fileContentHash: FileContentHash) expectedSize (bytes: byte array) =
        ensureSupportedChunkingSuite options

        let firstChunkIndexesByAddress = Dictionary<ChunkAddress, int>()
        let firstBlockIndexesByAddress = Dictionary<ContentBlockAddress, int>()
        let uploadPlans = ResizeArray<ContentBlockUploadPlan>()

        let chunks =
            RabinChunking.chunkBytes bytes
            |> Array.mapi (fun index chunk ->
                let isKeyChunk =
                    if firstChunkIndexesByAddress.ContainsKey(chunk.Address) then
                        false
                    else
                        firstChunkIndexesByAddress[chunk.Address] <- index
                        true

                { ChunkIndex = index; Offset = chunk.Offset; Length = chunk.Length; Address = chunk.Address; IsKeyChunk = isKeyChunk })

        let blocks =
            groupIntoBlocks chunks
            |> Array.mapi (fun index members ->
                let chunkAddresses = members |> Array.map (fun chunk -> chunk.Address)
                let blockAddress = ContentAddress.computeContentBlockAddress options.BlockFormat chunkAddresses
                let offset = members[0].Offset
                let length = members |> Array.sumBy (fun chunk -> chunk.Length)

                let duplicateOfBlockIndex =
                    if firstBlockIndexesByAddress.ContainsKey(blockAddress) then
                        Some firstBlockIndexesByAddress[blockAddress]
                    else
                        firstBlockIndexesByAddress[blockAddress] <- index

                        uploadPlans.Add({ BlockIndex = index; BlockAddress = blockAddress; Bytes = copyRange bytes (int offset) length })

                        None

                {
                    BlockIndex = index
                    Offset = offset
                    Size = int64 length
                    Address = blockAddress
                    ChunkIndexes =
                        members
                        |> Array.map (fun chunk -> chunk.ChunkIndex)
                    ChunkAddresses = chunkAddresses
                    KeyChunkAddress = chunkAddresses[0]
                    DuplicateOfBlockIndex = duplicateOfBlockIndex
                })

        let contentBlocks =
            blocks
            |> Array.map (fun block -> ContentBlock.Create(block.Address, block.Offset, block.Size))

        let manifestAddress =
            if contentBlocks.Length = 0 then
                None
            else
                Some(ContentAddress.computeManifestAddress options.ChunkingSuiteId fileContentHash expectedSize contentBlocks)

        let keyChunks =
            chunks
            |> Array.choose (fun chunk ->
                if chunk.IsKeyChunk then
                    Some { ChunkIndex = chunk.ChunkIndex; Offset = chunk.Offset; Length = chunk.Length; Address = chunk.Address }
                else
                    None)

        {
            ReferenceType = FileContentReferenceType.FileManifest
            FileContentHash = fileContentHash
            ExpectedSize = expectedSize
            ChunkingSuiteId = options.ChunkingSuiteId
            ManifestAddress = manifestAddress
            Chunks = chunks
            KeyChunks = keyChunks
            Blocks = blocks
            ContentBlockUploads = uploadPlans.ToArray()
            FallbackUpload = None
        }

    /// Analyzes local bytes and returns the deterministic upload plan without contacting Grace Server.
    let analyzeBytes (options: Options) (bytes: byte array) =
        ArgumentNullException.ThrowIfNull(bytes)

        if String.IsNullOrWhiteSpace(options.BlockFormat) then
            invalidArg (nameof options.BlockFormat) "Content block format is required."

        let fileContentHash = FileContentHash(ContentAddress.computeBlake3Hex bytes)
        let expectedSize = int64 bytes.Length

        match bytes.Length, ManifestEligibility.evaluateContentReferenceType options.EligibilityPolicy bytes with
        | 0, _ -> fallbackPlan options fileContentHash expectedSize bytes
        | _, FileContentReferenceType.WholeFileContent -> fallbackPlan options fileContentHash expectedSize bytes
        | _, FileContentReferenceType.FileManifest -> planManifest options fileContentHash expectedSize bytes
        | _, unexpected -> invalidOp $"Unsupported file content reference type: {unexpected}."

    /// Analyzes a local file and returns the deterministic upload plan without contacting Grace Server.
    let analyzeFile options filePath =
        if String.IsNullOrWhiteSpace(filePath) then
            invalidArg (nameof filePath) "File path is required."

        File.ReadAllBytes(filePath)
        |> analyzeBytes options
