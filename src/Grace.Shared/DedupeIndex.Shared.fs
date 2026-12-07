namespace Grace.Shared

open Grace.Shared.Parameters.Storage
open Grace.Types.ContentBlockMetadata
open Grace.Types.Repository
open Grace.Types.Common
open Grace.Types.UploadSession
open NodaTime
open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

/// Contains dedupe index helpers.
///
/// The index is three kinds of small keyed records, each read and written by its own key in its own partition:
///
/// - a manifest record, keyed `storagePoolId|repositoryId|manifestAddress`, written before Finalize returns. It is the
///   authoritative fact that the repository finalized the manifest under each scope it lists, and lists the manifest's
///   blocks once. Scoped metadata lookup reads it, then the block's ContentBlockMetadata.
/// - a block-window record, keyed `storagePoolId|contentBlockAddress`, holding the block's chunk addresses and the
///   discovery windows its current metadata allows.
/// - a token posting, keyed `storagePoolId|protectedToken`, holding a few references to windows that contain the chunk.
///
/// Block-window and posting upkeep runs after Finalize returns and is safe to repeat. Discovery reads postings, then the
/// block-window records they name, and drops a reference whose window the block-window record no longer has.
module DedupeIndex =

    /// The most chunk addresses one block-window record keeps. The SDK writes one chunk per block today; a larger block
    /// is indexed for discovery over its first chunks only, so the record stays bounded.
    [<Literal>]
    let MaxIndexedBlockChunks = 1024

    /// The most window references one token posting keeps. When a posting is full, the oldest reference is dropped.
    [<Literal>]
    let MaxPostingReferences = 8

    /// A candidate window ready for discovery ranking: one block's window and its protected chunk tokens.
    type DedupeIndexRecord =
        {
            StoragePoolId: StoragePoolId
            ManifestAddress: ManifestAddress
            ContentBlockAddress: ContentBlockAddress
            OrdinalStart: int
            OrdinalCount: int
            MetadataVersion: MetadataVersion
            ProtectedChunkAddresses: string array
        }

    /// The authoritative fact that a repository finalized a manifest under each listed scope, and the manifest's blocks.
    type DedupeManifestRecord =
        {
            StoragePoolId: StoragePoolId
            RepositoryId: RepositoryId
            /// The distinct normalized scopes the manifest was finalized under, in first-finalize order.
            AuthorizedScopes: RelativePath array
            ManifestAddress: ManifestAddress
            /// The manifest's distinct block addresses, in first-use order.
            ContentBlockAddresses: ContentBlockAddress array
        }

    /// One discovery window inside a block. `SinceMetadataVersion` is the metadata version at which the window first
    /// appeared; postings name it, so a window that is retired and later comes back is a new window.
    type DedupeBlockWindow =
        {
            OrdinalStart: int
            OrdinalCount: int
            SinceMetadataVersion: MetadataVersion
            /// Whether every token posting for this window has been written.
            Posted: bool
        }

    /// A block's chunk addresses and the discovery windows its current metadata allows.
    type DedupeBlockWindowsState =
        {
            StoragePoolId: StoragePoolId
            ContentBlockAddress: ContentBlockAddress
            /// A manifest that contains the block, returned with discovery candidates.
            ManifestAddress: ManifestAddress
            ChunkAddresses: ChunkAddress array
            /// The ContentBlockMetadata version the windows were computed from.
            MetadataVersion: MetadataVersion
            Windows: DedupeBlockWindow array
        }

        /// The state of a block that no Finalize has indexed yet.
        static member Empty =
            {
                StoragePoolId = String.Empty
                ContentBlockAddress = String.Empty
                ManifestAddress = String.Empty
                ChunkAddresses = Array.empty
                MetadataVersion = 0L
                Windows = Array.empty
            }

    /// A token posting's reference to one block window.
    type DedupePostingReference =
        {
            ContentBlockAddress: ContentBlockAddress
            OrdinalStart: int
            OrdinalCount: int
            /// The window's `SinceMetadataVersion`.
            MetadataVersion: MetadataVersion
        }

    /// The window references for one protected chunk token, oldest first.
    type DedupeTokenPostingState =
        {
            References: DedupePostingReference array
        }

        /// A posting with no references.
        static member Empty = { References = Array.empty }

    let private MinimumIssuedReuseRunLength = 1

    /// Builds the bounded, non-authoritative discovery policy returned with dedupe candidate responses.
    let discoveryPolicy () : ContentBlockDiscoveryPolicy =
        {
            MaxKeyChunkAddresses = MaxDiscoveryKeyChunkAddresses
            MaxCandidateWindowsPerKeyChunk = MaxCandidateWindowsPerKeyChunk
            MaxWindowChunks = MaxWindowChunks
            MaxResponseProtectedChunks = MaxResponseProtectedChunks
            ResponseTtlSeconds = ResponseTtlSeconds
            MinimumAcceptedReuseRunLength = MinimumIssuedReuseRunLength
            PositiveCandidatesEnabled = true
            EmptyResponseMeansAbsent = false
            IsAuthoritative = false
        }

    /// Derives the repository-scoped dedupe StoragePool identifier from the repository id.
    let storagePoolIdForRepositoryId (repositoryId: RepositoryId) = StoragePoolRouting.repositoryDedupeStoragePoolId repositoryId

    /// Reads the configured repository StoragePool id and fails closed when routing is unsupported.
    let storagePoolIdForRepository (repositoryDto: RepositoryDto) =
        if isNull (box repositoryDto) then
            invalidOp "Repository state is required before resolving a StoragePool route."
        elif String.IsNullOrWhiteSpace repositoryDto.StoragePoolId then
            invalidOp "Repository StoragePoolId is not configured."
        elif repositoryDto.StoragePoolId
             <> StoragePoolRouting.defaultStoragePoolId then
            invalidOp $"StoragePoolId '{repositoryDto.StoragePoolId}' is not configured. StoragePool routing fails closed."
        else
            repositoryDto.StoragePoolId

    /// Hashes a chunk address with the StoragePool id. Discovery responses carry these tokens, never raw chunk addresses,
    /// and token postings are keyed by them.
    let protectedChunkToken (storagePoolId: StoragePoolId) (chunkAddress: ChunkAddress) =
        let preimage = $"grace.dedupe-index.v1.protected-window\n{storagePoolId}\n{chunkAddress}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        $"protected-sha256:{Convert.ToHexString(hash).ToLowerInvariant()}"

    /// Normalizes scope path.
    let normalizeScopePath (path: RelativePath) =
        let normalized = (Utilities.normalizeFilePath $"{path}").Trim()

        if String.IsNullOrWhiteSpace normalized then
            String.Empty
        elif normalized = "/" then
            "/"
        else
            let withLeadingSlash =
                if normalized.StartsWith("/", StringComparison.Ordinal) then
                    normalized
                else
                    $"/{normalized}"

            withLeadingSlash.TrimEnd('/')

    /// The key of the manifest record for one repository and manifest.
    let manifestRecordKey (storagePoolId: StoragePoolId) (repositoryId: RepositoryId) (manifestAddress: ManifestAddress) =
        $"{storagePoolId}|{repositoryId:N}|{manifestAddress}"

    /// The key of one block's block-window record.
    let blockWindowsKey (storagePoolId: StoragePoolId) (contentBlockAddress: ContentBlockAddress) = $"{storagePoolId}|{contentBlockAddress}"

    /// The key of one protected token's posting.
    let tokenPostingKey (storagePoolId: StoragePoolId) (protectedToken: string) = $"{storagePoolId}|{protectedToken}"

    /// Builds the manifest record a finalized upload session proves, or None when the session did not finalize this
    /// manifest, the manifest lists no blocks, or the session has no scope.
    let tryCreateManifestRecord (storagePoolId: StoragePoolId) (session: UploadSessionDto) (manifest: FileManifest) =
        if
            isNull (box session)
            || isNull (box manifest)
            || session.FinalizedManifestAddress
               <> Some manifest.ManifestAddress
            || isNull manifest.Blocks
            || manifest.Blocks.Count = 0
            || manifest.Blocks
               |> Seq.exists (fun block ->
                   isNull (box block)
                   || String.IsNullOrWhiteSpace block.Address)
            || String.IsNullOrWhiteSpace(normalizeScopePath session.AuthorizedScope)
        then
            None
        else
            Some
                {
                    StoragePoolId = storagePoolId
                    RepositoryId = session.RepositoryId
                    AuthorizedScopes =
                        [|
                            RelativePath(normalizeScopePath session.AuthorizedScope)
                        |]
                    ManifestAddress = manifest.ManifestAddress
                    ContentBlockAddresses =
                        manifest.Blocks
                        |> Seq.map (fun block -> block.Address)
                        |> Seq.distinct
                        |> Seq.toArray
                }

    /// Merges one Finalize's manifest record into the stored record for the same repository and manifest. Returns None
    /// when the stored record already lists every registered scope, so a repeat Finalize writes nothing. Otherwise
    /// returns the stored record with the new scopes appended; its block list is kept as stored, because a manifest's
    /// address fixes its blocks. A missing or different stored record is replaced by the registration.
    let mergeManifestRecord (stored: DedupeManifestRecord) (registration: DedupeManifestRecord) =
        let sameManifest =
            not (isNull (box stored))
            && stored.StoragePoolId = registration.StoragePoolId
            && stored.RepositoryId = registration.RepositoryId
            && stored.ManifestAddress = registration.ManifestAddress
            && not (isNull stored.AuthorizedScopes)
            && not (isNull stored.ContentBlockAddresses)

        if not sameManifest then
            Some registration
        else
            let storedScopes =
                HashSet<string>(
                    stored.AuthorizedScopes
                    |> Seq.map normalizeScopePath,
                    StringComparer.Ordinal
                )

            let newScopes =
                registration.AuthorizedScopes
                |> Seq.map normalizeScopePath
                |> Seq.filter (fun scope ->
                    not (String.IsNullOrWhiteSpace scope)
                    && storedScopes.Add scope)
                |> Seq.map RelativePath
                |> Seq.toArray

            if newScopes.Length = 0 then
                None
            else
                Some { stored with AuthorizedScopes = Array.append stored.AuthorizedScopes newScopes }

    /// Checks that a manifest record proves the repository finalized the manifest under exactly the requested scope.
    let manifestRecordAuthorizesScope
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        (record: DedupeManifestRecord)
        =
        let requestedScope = normalizeScopePath authorizedScope

        not (isNull (box record))
        && not (String.IsNullOrWhiteSpace requestedScope)
        && record.StoragePoolId = storagePoolId
        && record.RepositoryId = repositoryId
        && record.ManifestAddress = manifestAddress
        && not (isNull record.AuthorizedScopes)
        && record.AuthorizedScopes
           |> Array.exists (fun scope -> String.Equals(normalizeScopePath scope, requestedScope, StringComparison.Ordinal))
        && not (isNull record.ContentBlockAddresses)

    /// Checks that a manifest record proves the repository finalized the manifest under exactly the requested scope, and
    /// that the manifest contains the block.
    let manifestRecordAuthorizesBlock
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        (contentBlockAddress: ContentBlockAddress)
        (record: DedupeManifestRecord)
        =
        manifestRecordAuthorizesScope storagePoolId repositoryId authorizedScope manifestAddress record
        && record.ContentBlockAddresses
           |> Array.contains contentBlockAddress

    /// Returns metadata read for an authorized block only when it is that block's metadata in that pool.
    let authoritativeMetadataForBlock (storagePoolId: StoragePoolId) (contentBlockAddress: ContentBlockAddress) (metadata: ContentBlockMetadata option) =
        metadata
        |> Option.filter (fun metadata ->
            not (isNull (box metadata))
            && metadata.StoragePoolId = storagePoolId
            && metadata.ContentBlockAddress = contentBlockAddress)

    /// The current metadata of each block a reuse claim proves the index served stale. Discovery issues a hint at its
    /// block-window record's metadata version, and the server reads the block's ContentBlockMetadata for the claim, so a
    /// hint older than that metadata means the record missed, or has not yet applied, a metadata change. One per block,
    /// its newest.
    let staleClaimedMetadata (ranges: ClaimReuseRange array) =
        if isNull ranges then
            Array.empty
        else
            ranges
            |> Array.filter (fun claimRange ->
                not (isNull (box claimRange))
                && not (isNull (box claimRange.Hint))
                && not (isNull (box claimRange.Metadata))
                && claimRange.Metadata.StoragePoolId = claimRange.Hint.StoragePoolId
                && claimRange.Metadata.ContentBlockAddress = claimRange.Hint.ContentBlockAddress
                && claimRange.Metadata.MetadataVersion > claimRange.Hint.MetadataVersion)
            |> Array.map (fun claimRange -> claimRange.Metadata)
            |> Array.sortByDescending (fun metadata -> metadata.MetadataVersion)
            |> Array.distinctBy (fun metadata -> metadata.StoragePoolId, metadata.ContentBlockAddress)

    /// Computes an ordinal range end with saturation to avoid integer overflow.
    let private rangeEnd (range: ContentBlockMetadataRange) =
        if range.OrdinalCount > Int32.MaxValue - range.OrdinalStart then
            Int32.MaxValue
        else
            range.OrdinalStart + range.OrdinalCount

    /// Clamps the accepted reuse-run length to the available chunk count.
    let private minimumAcceptedOrdinalCountForBlock chunkAddressCount =
        if chunkAddressCount <= 0 then
            MinimumAcceptedReuseRunLength
        else
            Math.Min(MinimumAcceptedReuseRunLength, chunkAddressCount)

    /// Splits an active metadata range into bounded candidate windows for discovery responses.
    let private splitRangeIntoDedupeWindows minimumAcceptedOrdinalCount (range: ContentBlockMetadataRange) =
        let output = ResizeArray<ContentBlockMetadataRange>()

        /// Interpolates a physical byte offset for an ordinal inside a metadata range.
        let physicalOffsetForOrdinal ordinalStart =
            let ordinalDelta = ordinalStart - range.OrdinalStart

            if ordinalDelta <= 0 then
                range.PhysicalOffset
            elif ordinalDelta >= range.OrdinalCount then
                range.PhysicalOffset + range.PhysicalLength
            else
                range.PhysicalOffset
                + int64 (
                    decimal range.PhysicalLength
                    * decimal ordinalDelta
                    / decimal range.OrdinalCount
                )

        if not (isNull (box range))
           && range.ActiveManifestCount > 0
           && range.OrdinalStart >= 0
           && range.OrdinalCount >= minimumAcceptedOrdinalCount
           && range.PhysicalOffset >= 0L
           && range.PhysicalLength > 0L then
            let mutable remainingOrdinalCount = range.OrdinalCount
            let mutable currentOrdinalStart = range.OrdinalStart
            let mutable currentPhysicalOffset = range.PhysicalOffset
            let mutable remainingPhysicalLength = range.PhysicalLength

            while remainingOrdinalCount
                  >= minimumAcceptedOrdinalCount
                  && remainingPhysicalLength > 0L do
                let windowOrdinalCount = Math.Min(remainingOrdinalCount, MaxWindowChunks)

                let windowPhysicalLength =
                    if windowOrdinalCount = remainingOrdinalCount then
                        remainingPhysicalLength
                    else
                        let proportionalLength =
                            decimal range.PhysicalLength
                            * decimal windowOrdinalCount
                            / decimal range.OrdinalCount
                            |> Math.Ceiling
                            |> int64

                        Math.Min(remainingPhysicalLength, Math.Max(1L, proportionalLength))

                output.Add
                    { range with
                        OrdinalStart = currentOrdinalStart
                        OrdinalCount = windowOrdinalCount
                        PhysicalOffset = currentPhysicalOffset
                        PhysicalLength = windowPhysicalLength
                    }

                remainingOrdinalCount <- remainingOrdinalCount - windowOrdinalCount
                currentOrdinalStart <- currentOrdinalStart + windowOrdinalCount
                currentPhysicalOffset <- currentPhysicalOffset + windowPhysicalLength
                remainingPhysicalLength <- remainingPhysicalLength - windowPhysicalLength

            if remainingOrdinalCount > 0 && output.Count > 0 then
                let tailOrdinalStart = Math.Max(range.OrdinalStart, rangeEnd range - MaxWindowChunks)

                let tailPhysicalOffset = physicalOffsetForOrdinal tailOrdinalStart

                let tailPhysicalLength =
                    Math.Max(
                        1L,
                        range.PhysicalOffset + range.PhysicalLength
                        - tailPhysicalOffset
                    )

                if output
                   |> Seq.exists (fun existing ->
                       existing.OrdinalStart = tailOrdinalStart
                       && existing.OrdinalCount = MaxWindowChunks)
                   |> not then
                    output.Add
                        { range with
                            OrdinalStart = tailOrdinalStart
                            OrdinalCount = MaxWindowChunks
                            PhysicalOffset = tailPhysicalOffset
                            PhysicalLength = tailPhysicalLength
                        }

        output.ToArray()

    /// Combines adjacent active metadata ranges into one candidate chain.
    let private mergeActiveChain (ranges: ContentBlockMetadataRange list) =
        let ordered = ranges |> List.rev
        let first = ordered.Head

        { first with
            OrdinalCount =
                ordered
                |> List.sumBy (fun range -> range.OrdinalCount)
            ActiveManifestCount =
                ordered
                |> List.map (fun range -> range.ActiveManifestCount)
                |> List.min
            PhysicalLength =
                ordered
                |> List.sumBy (fun range -> range.PhysicalLength)
        }

    /// Selects active contiguous ranges that can safely contribute dedupe windows.
    let private contiguousActiveRanges chunkAddressCount (ranges: ContentBlockMetadataRange array) =
        let output = ResizeArray<ContentBlockMetadataRange>()
        let minimumAcceptedOrdinalCount = minimumAcceptedOrdinalCountForBlock chunkAddressCount

        if not (isNull ranges) then
            let sortedRanges =
                ranges
                |> Array.filter (fun range ->
                    not (isNull (box range))
                    && range.ActiveManifestCount > 0
                    && range.OrdinalStart >= 0
                    && range.OrdinalCount > 0
                    && range.PhysicalOffset >= 0L
                    && range.PhysicalLength > 0L)
                |> Array.sortBy (fun range -> range.OrdinalStart, range.PhysicalOffset, range.PhysicalLength)

            /// Computes the exclusive physical byte end for a metadata range with overflow protection.
            let rangePhysicalEnd (range: ContentBlockMetadataRange) =
                if range.PhysicalLength > Int64.MaxValue - range.PhysicalOffset then
                    Int64.MaxValue
                else
                    range.PhysicalOffset + range.PhysicalLength

            let rangesByStart = Dictionary<int * int64, ResizeArray<ContentBlockMetadataRange>>()
            let rangesWithPredecessors = HashSet<int * int64>()

            for range in sortedRanges do
                let startKey = range.OrdinalStart, range.PhysicalOffset

                match rangesByStart.TryGetValue startKey with
                | true, ranges -> ranges.Add range
                | false, _ ->
                    let ranges = ResizeArray<ContentBlockMetadataRange>()
                    ranges.Add range
                    rangesByStart[startKey] <- ranges

                rangesWithPredecessors.Add(rangeEnd range, rangePhysicalEnd range)
                |> ignore

            /// Expands forward-linked active ranges into candidate chains.
            let rec collectChains (chain: ContentBlockMetadataRange list) =
                let current = chain.Head
                let activeChain = mergeActiveChain chain
                let currentEnd = rangeEnd current
                let currentPhysicalEnd = rangePhysicalEnd current

                let nextRanges =
                    let nextKey = currentEnd, currentPhysicalEnd

                    match rangesByStart.TryGetValue nextKey with
                    | true, ranges ->
                        ranges
                        |> Seq.filter (fun candidate ->
                            candidate.OrdinalCount
                            <= Int32.MaxValue - activeChain.OrdinalCount
                            && candidate.PhysicalLength
                               <= Int64.MaxValue - activeChain.PhysicalLength)
                        |> Seq.toArray
                    | false, _ -> Array.empty

                if nextRanges.Length = 0 then
                    output.Add(mergeActiveChain chain)
                else
                    for nextRange in nextRanges do
                        collectChains (nextRange :: chain)

            /// Identifies ranges already reachable from an earlier active range.
            let hasPredecessor (range: ContentBlockMetadataRange) =
                let startKey = range.OrdinalStart, range.PhysicalOffset

                rangesWithPredecessors.Contains startKey

            for range in sortedRanges do
                if not (hasPredecessor range) then collectChains [ range ]

        output
        |> Seq.distinctBy (fun range -> range.OrdinalStart, range.OrdinalCount, range.PhysicalOffset, range.PhysicalLength)
        |> Seq.collect (splitRangeIntoDedupeWindows minimumAcceptedOrdinalCount)
        |> Seq.distinctBy (fun range -> range.OrdinalStart, range.OrdinalCount, range.PhysicalOffset, range.PhysicalLength)
        |> Seq.toArray

    /// Lists the windows a block's metadata allows: active, contiguous, inside the block's indexed chunks, and at least
    /// the accepted run length.
    let private windowRangesForMetadata (state: DedupeBlockWindowsState) (metadata: ContentBlockMetadata) =
        let chunkCount = state.ChunkAddresses.Length
        let minimumAcceptedOrdinalCount = minimumAcceptedOrdinalCountForBlock chunkCount

        if isNull (box metadata)
           || isNull metadata.Ranges
           || chunkCount = 0
           || metadata.StoragePoolId <> state.StoragePoolId
           || metadata.ContentBlockAddress
              <> state.ContentBlockAddress then
            Array.empty
        else
            contiguousActiveRanges chunkCount metadata.Ranges
            |> Array.filter (fun range ->
                range.ActiveManifestCount > 0
                && range.OrdinalStart >= 0
                && range.OrdinalCount >= minimumAcceptedOrdinalCount
                && rangeEnd range <= chunkCount)
            |> Array.map (fun range -> range.OrdinalStart, Math.Min(range.OrdinalCount, MaxWindowChunks))
            |> Array.distinct

    /// Records a block's chunk addresses the first time a Finalize indexes it. Fails when the addresses are not the
    /// block's: a block address is derived from its ordered chunk addresses, so the list must reproduce it.
    let indexBlock
        (state: DedupeBlockWindowsState)
        (storagePoolId: StoragePoolId)
        (contentBlockAddress: ContentBlockAddress)
        (manifestAddress: ManifestAddress)
        (chunkAddresses: ChunkAddress array)
        =
        if isNull chunkAddresses || chunkAddresses.Length = 0 then
            Error "A block to index needs its chunk addresses."
        elif
            chunkAddresses
            |> Array.exists (ContentAddress.isValidAddress >> not)
        then
            Error "A block to index needs well-formed chunk addresses."
        elif ContentAddress.computeContentBlockAddress ContentBlockFormat.FormatName chunkAddresses
             <> contentBlockAddress then
            Error $"The chunk addresses do not derive ContentBlockAddress {contentBlockAddress}."
        elif state.ChunkAddresses.Length > 0 then
            Ok state
        else
            Ok
                { DedupeBlockWindowsState.Empty with
                    StoragePoolId = storagePoolId
                    ContentBlockAddress = contentBlockAddress
                    ManifestAddress = manifestAddress
                    ChunkAddresses =
                        chunkAddresses
                        |> Array.truncate MaxIndexedBlockChunks
                }

    /// Recomputes a block's windows from newer authoritative metadata. A window the metadata still allows keeps its
    /// version and posting state; a new window starts unposted at this metadata version; a retired window is gone. Older
    /// or equal metadata, or metadata for another block, changes nothing.
    let applyMetadata (state: DedupeBlockWindowsState) (metadata: ContentBlockMetadata) =
        if isNull (box metadata)
           || state.ChunkAddresses.Length = 0
           || metadata.StoragePoolId <> state.StoragePoolId
           || metadata.ContentBlockAddress
              <> state.ContentBlockAddress
           || metadata.MetadataVersion <= state.MetadataVersion then
            state
        else
            let windows =
                windowRangesForMetadata state metadata
                |> Array.map (fun (ordinalStart, ordinalCount) ->
                    match state.Windows
                          |> Array.tryFind (fun window ->
                              window.OrdinalStart = ordinalStart
                              && window.OrdinalCount = ordinalCount)
                        with
                    | Some existing -> existing
                    | None -> { OrdinalStart = ordinalStart; OrdinalCount = ordinalCount; SinceMetadataVersion = metadata.MetadataVersion; Posted = false })

            { state with MetadataVersion = metadata.MetadataVersion; Windows = windows }

    /// The chunk addresses inside one window.
    let private windowChunkAddresses (state: DedupeBlockWindowsState) (window: DedupeBlockWindow) =
        state.ChunkAddresses
        |> Array.skip window.OrdinalStart
        |> Array.truncate window.OrdinalCount

    /// The posting reference that names a window.
    let postingReference (state: DedupeBlockWindowsState) (window: DedupeBlockWindow) =
        {
            ContentBlockAddress = state.ContentBlockAddress
            OrdinalStart = window.OrdinalStart
            OrdinalCount = window.OrdinalCount
            MetadataVersion = window.SinceMetadataVersion
        }

    /// Whether any window still needs its token postings written.
    let hasPendingPostings (state: DedupeBlockWindowsState) =
        not (isNull state.Windows)
        && state.Windows
           |> Array.exists (fun window -> not window.Posted)

    /// The token postings that unposted windows still need, one per distinct token and window.
    let pendingPostings (state: DedupeBlockWindowsState) =
        state.Windows
        |> Array.filter (fun window -> not window.Posted)
        |> Array.collect (fun window ->
            let reference = postingReference state window

            windowChunkAddresses state window
            |> Array.map (protectedChunkToken state.StoragePoolId)
            |> Array.distinct
            |> Array.map (fun token -> token, reference))

    /// Marks the windows named by `references` as posted.
    let markPosted (state: DedupeBlockWindowsState) (references: DedupePostingReference array) =
        let posted = HashSet<DedupePostingReference>(references)

        { state with
            Windows =
                state.Windows
                |> Array.map (fun window ->
                    if posted.Contains(postingReference state window) then
                        { window with Posted = true }
                    else
                        window)
        }

    /// Whether a posting reference still names one of the block's current windows.
    let isLiveReference (state: DedupeBlockWindowsState) (reference: DedupePostingReference) =
        not (isNull (box state))
        && state.ContentBlockAddress = reference.ContentBlockAddress
        && state.Windows
           |> Array.exists (fun window -> postingReference state window = reference)

    /// The discovery candidate for one of the block's current windows, at the block's current metadata version.
    let private candidateRecord (state: DedupeBlockWindowsState) (window: DedupeBlockWindow) =
        {
            StoragePoolId = state.StoragePoolId
            ManifestAddress = state.ManifestAddress
            ContentBlockAddress = state.ContentBlockAddress
            OrdinalStart = window.OrdinalStart
            OrdinalCount = window.OrdinalCount
            MetadataVersion = state.MetadataVersion
            ProtectedChunkAddresses =
                windowChunkAddresses state window
                |> Array.map (protectedChunkToken state.StoragePoolId)
        }

    /// The discovery candidates for all of a block's current windows.
    let candidateRecords (state: DedupeBlockWindowsState) = state.Windows |> Array.map (candidateRecord state)

    /// Adds a window reference to a posting. Returns None when the posting already holds it. A reference to the same
    /// window at another version replaces the old one; a full posting drops its oldest reference.
    let addPostingReference (state: DedupeTokenPostingState) (reference: DedupePostingReference) =
        let references = if isNull state.References then Array.empty else state.References

        if references |> Array.contains reference then
            None
        else
            let others =
                references
                |> Array.filter (fun existing ->
                    not (
                        existing.ContentBlockAddress = reference.ContentBlockAddress
                        && existing.OrdinalStart = reference.OrdinalStart
                        && existing.OrdinalCount = reference.OrdinalCount
                    ))

            let kept =
                if others.Length >= MaxPostingReferences then
                    others
                    |> Array.skip (others.Length - MaxPostingReferences + 1)
                else
                    others

            Some { References = Array.append kept [| reference |] }

    /// Removes stale references from a posting. Returns None when none of them is there.
    let removePostingReferences (state: DedupeTokenPostingState) (stale: DedupePostingReference array) =
        let references = if isNull state.References then Array.empty else state.References
        let staleSet = HashSet<DedupePostingReference>(if isNull stale then Array.empty else stale)

        let kept =
            references
            |> Array.filter (staleSet.Contains >> not)

        if kept.Length = references.Length then None else Some { References = kept }

    /// Normalizes discovery key chunks: non-blank, distinct, and at most the request cap.
    let acceptedKeyChunkAddresses (keyChunkAddresses: ChunkAddress array) =
        (if isNull keyChunkAddresses then Array.empty else keyChunkAddresses)
        |> Array.filter (String.IsNullOrWhiteSpace >> not)
        |> Array.distinct
        |> Array.truncate MaxDiscoveryKeyChunkAddresses

    /// Projects an index record into a discovery candidate with the matching key-chunk count.
    let private candidateFromRecord matchingKeyChunkCount (record: DedupeIndexRecord) =
        {
            StoragePoolId = record.StoragePoolId
            ManifestAddress = record.ManifestAddress
            ContentBlockAddress = record.ContentBlockAddress
            OrdinalStart = record.OrdinalStart
            OrdinalCount = record.OrdinalCount
            MetadataVersion = record.MetadataVersion
            MatchingKeyChunkCount = matchingKeyChunkCount
            ProtectedChunkAddresses = Array.copy record.ProtectedChunkAddresses
        }

    /// Ranks bounded discovery candidates by protected key-chunk overlap and response budget.
    let private selectedCandidates (storagePoolId: StoragePoolId) (requested: ChunkAddress array) (records: DedupeIndexRecord array) =
        let requestedTokens =
            requested
            |> Array.map (protectedChunkToken storagePoolId)
            |> HashSet<string>

        let maxCandidateWindows = Math.Min(records |> Array.length, requested.Length * MaxCandidateWindowsPerKeyChunk)

        let candidates =
            records
            |> Array.choose (fun record ->
                if record.StoragePoolId <> storagePoolId then
                    None
                else
                    let matchingKeyChunkCount =
                        record.ProtectedChunkAddresses
                        |> Array.filter requestedTokens.Contains
                        |> Array.distinct
                        |> Array.length

                    if matchingKeyChunkCount = 0 then
                        None
                    else
                        Some(candidateFromRecord matchingKeyChunkCount record))
            |> Array.sortBy (fun candidate ->
                -candidate.MatchingKeyChunkCount, candidate.StoragePoolId, candidate.ContentBlockAddress, candidate.OrdinalStart, -candidate.MetadataVersion)

        let output = ResizeArray<ContentBlockDiscoveryCandidate>()
        let mutable protectedChunkBudget = MaxResponseProtectedChunks
        let mutable index = 0

        while index < candidates.Length
              && output.Count < maxCandidateWindows
              && protectedChunkBudget > 0 do
            let candidate = candidates[index]

            if candidate.ProtectedChunkAddresses.Length
               <= protectedChunkBudget then
                output.Add(candidate)

                protectedChunkBudget <-
                    protectedChunkBudget
                    - candidate.ProtectedChunkAddresses.Length

            index <- index + 1

        output.ToArray(), candidates.Length > output.Count

    /// Returns bounded non-authoritative dedupe candidates for accepted key chunk addresses.
    let discover (storagePoolId: StoragePoolId) (keyChunkAddresses: ChunkAddress array) (_now: Instant) (records: DedupeIndexRecord array) =
        let requested = if isNull keyChunkAddresses then Array.empty else keyChunkAddresses

        let accepted =
            requested
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.distinct
            |> Array.truncate MaxDiscoveryKeyChunkAddresses

        let candidates, candidatesPartial =
            if accepted.Length = 0
               || isNull records
               || records.Length = 0 then
                Array.empty, false
            else
                selectedCandidates storagePoolId accepted records

        let message =
            if candidates.Length = 0 then
                "No positive ContentBlock candidates are available. Empty discovery results are non-authoritative and do not prove absence."
            else
                "ContentBlock candidates are bounded, response-protected, and non-authoritative. Reuse still requires an authoritative range claim."

        {
            RequestedKeyChunkCount = requested.Length
            AcceptedKeyChunkCount = accepted.Length
            Policy = discoveryPolicy ()
            CandidateContentBlocks = candidates
            IsPartial =
                candidates.Length = 0
                || requested.Length > accepted.Length
                || candidatesPartial
            Message = message
        }

    /// Assembles discovery from the postings read for the request's tokens and the block-window records they name, as
    /// (block address, record) pairs. A reference whose window its block-window record no longer has comes back as
    /// stale, for its posting to drop; a reference to a block whose record could not be read is skipped, not stale.
    let discoverFromIndex
        (storagePoolId: StoragePoolId)
        (keyChunkAddresses: ChunkAddress array)
        (now: Instant)
        (postings: (string * DedupePostingReference array) array)
        (blocks: (ContentBlockAddress * DedupeBlockWindowsState) array)
        =
        let blocksByAddress = Dictionary<ContentBlockAddress, DedupeBlockWindowsState>()

        for address, block in (if isNull blocks then Array.empty else blocks) do
            blocksByAddress[address] <- block

        let records = Dictionary<ContentBlockAddress * int * int, DedupeIndexRecord>()
        let stale = ResizeArray<string * DedupePostingReference array>()

        for token, references in (if isNull postings then Array.empty else postings) do
            let staleForToken = ResizeArray<DedupePostingReference>()

            for reference in (if isNull references then Array.empty else references) do
                match blocksByAddress.TryGetValue reference.ContentBlockAddress with
                | false, _ -> ()
                | true, block when
                    block.StoragePoolId = storagePoolId
                    && isLiveReference block reference
                    ->
                    let key = reference.ContentBlockAddress, reference.OrdinalStart, reference.OrdinalCount

                    if not (records.ContainsKey key) then
                        let window =
                            block.Windows
                            |> Array.find (fun window -> postingReference block window = reference)

                        records[key] <- candidateRecord block window
                | true, _ -> staleForToken.Add reference

            if staleForToken.Count > 0 then stale.Add((token, staleForToken.ToArray()))

        discover storagePoolId keyChunkAddresses now (records.Values |> Seq.toArray), stale.ToArray()

    /// Converts reuse range hint.
    let toReuseRangeHint (candidate: ContentBlockDiscoveryCandidate) =
        {
            StoragePoolId = candidate.StoragePoolId
            ContentBlockAddress = candidate.ContentBlockAddress
            OrdinalStart = candidate.OrdinalStart
            OrdinalCount = candidate.OrdinalCount
            MetadataVersion = candidate.MetadataVersion
        }
