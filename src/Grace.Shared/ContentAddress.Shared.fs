namespace Grace.Shared

open Blake3
open Grace.Types.Common
open System
open System.Text
open System.Text.RegularExpressions

/// Contains content address helpers.
module ContentAddress =
    [<Literal>]
    let AddressHexLength = 64

    [<Literal>]
    let private ContentBlockPreimageHeader = "grace.cas.v1.content-block"

    [<Literal>]
    let private FileManifestPreimageHeader = "grace.cas.v1.file-manifest"

    let private lowercaseAddressRegex =
        Regex(
            "^[0-9a-f]{64}\z",
            RegexOptions.Compiled
            ||| RegexOptions.CultureInvariant
        )

    let private anyCaseAddressRegex =
        Regex(
            "^[0-9a-fA-F]{64}\z",
            RegexOptions.Compiled
            ||| RegexOptions.CultureInvariant
        )

    /// Adds one named field to the canonical content-address preimage.
    let private appendLine (builder: StringBuilder) (value: string) = builder.Append(value).Append('\n') |> ignore

    /// Rejects negative numeric fields before they enter a content-address preimage.
    let private ensureNonNegative name value =
        if value < 0L then
            invalidArg name "Content address preimage values cannot be negative."

    /// Requires a non-empty lowercase 64-hex address for content-address inputs.
    let private requireValidAddress name (address: string) =
        if lowercaseAddressRegex.IsMatch(address) then
            address
        else
            invalidArg name "Content addresses must be lowercase 64-character hexadecimal BLAKE3 values."

    /// Requires a sequence field to contain at least one canonicalized item.
    let private requireNonEmptySequence name values =
        if isNull (box values) then nullArg name

        let valuesArray = values |> Seq.toArray

        if valuesArray.Length = 0 then
            invalidArg name "Content address preimages require at least one entry."

        valuesArray

    /// Computes the lowercase 64-hex BLAKE3 address for a byte payload.
    let computeBlake3Hex (bytes: byte array) =
        if isNull bytes then nullArg (nameof bytes)

        Hasher.Hash(bytes).ToString().ToLowerInvariant()

    /// Returns true when the supplied address is exactly lowercase 64-hex.
    let isValidAddress (address: string) =
        not (String.IsNullOrEmpty(address))
        && lowercaseAddressRegex.IsMatch(address)

    /// Normalizes a 64-hex BLAKE3 address for storage key construction.
    let tryNormalizeBlake3Address (address: string) =
        if String.IsNullOrWhiteSpace(address) then
            None
        else
            let candidate = address.Trim()

            if anyCaseAddressRegex.IsMatch(candidate) then
                Some(candidate.ToLowerInvariant())
            else
                None

    /// Requires a 64-hex BLAKE3 address and returns its lowercase storage-key representation.
    let requireBlake3Address name address =
        match tryNormalizeBlake3Address address with
        | Some normalized -> normalized
        | None -> invalidArg name "Content addresses must be 64-character hexadecimal BLAKE3 values."

    /// Computes the content address for one physical chunk payload.
    let computeChunkAddress (bytes: byte array) : ChunkAddress = ChunkAddress(computeBlake3Hex bytes)

    /// Builds the path-independent preimage for a content block from its ordered chunk addresses.
    let contentBlockPreimage (blockFormat: string) (chunkAddresses: ChunkAddress seq) =
        if String.IsNullOrWhiteSpace(blockFormat) then
            invalidArg (nameof blockFormat) "Content block format is required."

        let chunks = requireNonEmptySequence (nameof chunkAddresses) chunkAddresses
        let builder = StringBuilder()

        appendLine builder ContentBlockPreimageHeader
        appendLine builder $"format:{blockFormat}"
        appendLine builder $"chunk-count:{chunks.Length}"

        chunks
        |> Array.iteri (fun index address -> appendLine builder $"chunk:{index}:{requireValidAddress (nameof chunkAddresses) address}")

        builder.ToString()

    /// Computes the content address for a content block preimage.
    let computeContentBlockAddress blockFormat chunkAddresses : ContentBlockAddress =
        contentBlockPreimage blockFormat chunkAddresses
        |> System.Text.Encoding.UTF8.GetBytes
        |> computeBlake3Hex
        |> ContentBlockAddress

    /// Builds the path-independent preimage for a manifest from its content hash and ordered logical blocks.
    let manifestPreimage (chunkingSuiteId: ChunkingSuiteId) (fileContentHash: FileContentHash) (size: int64) (blocks: ContentBlock seq) =
        if String.IsNullOrWhiteSpace(chunkingSuiteId) then
            invalidArg (nameof chunkingSuiteId) "Chunking suite id is required."

        let fileContentHash = requireValidAddress (nameof fileContentHash) fileContentHash

        ensureNonNegative (nameof size) size

        let blockArray = requireNonEmptySequence (nameof blocks) blocks
        let builder = StringBuilder()

        appendLine builder FileManifestPreimageHeader
        appendLine builder $"chunking-suite:{chunkingSuiteId}"
        appendLine builder $"file-content-hash:{fileContentHash}"
        appendLine builder $"size:{size}"
        appendLine builder $"block-count:{blockArray.Length}"

        blockArray
        |> Array.iteri (fun index block ->
            if isNull (box block) then nullArg (nameof blocks)

            ensureNonNegative (nameof block.Offset) block.Offset
            ensureNonNegative (nameof block.Size) block.Size

            let address = requireValidAddress (nameof block.Address) block.Address
            appendLine builder $"block:{index}:{address}:{block.Offset}:{block.Size}")

        builder.ToString()

    /// Computes the manifest address from its path-independent logical block preimage.
    let computeManifestAddress chunkingSuiteId fileContentHash size blocks : ManifestAddress =
        manifestPreimage chunkingSuiteId fileContentHash size blocks
        |> System.Text.Encoding.UTF8.GetBytes
        |> computeBlake3Hex
        |> ManifestAddress

    /// Computes the manifest address from the stable fields carried by a FileManifest.
    let computeManifestAddressForManifest (manifest: FileManifest) : ManifestAddress =
        if isNull (box manifest) then nullArg (nameof manifest)

        computeManifestAddress manifest.ChunkingSuiteId manifest.FileContentHash manifest.Size manifest.Blocks
