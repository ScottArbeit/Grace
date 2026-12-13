namespace Grace.Server.UnitTests

open Grace.Server
open Grace.Shared
open Grace.Shared.Parameters.Storage
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.UploadSession
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

/// Covers dedupe Index Server behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type DedupeIndexServerTests() =

    let timestamp = Instant.FromUtc(2026, 5, 24, 14, 0)
    let storagePoolId = StoragePoolId "pool-main"
    let repositoryId = Guid.Parse("f6494929-27ef-4f68-897c-442f5ead4941")

    let bytes (text: string) = Encoding.UTF8.GetBytes(text)

    /// Builds encoded Block test data for the server unit dedupe Index scenarios in this file.
    let encodedBlock name chunkCount =
        let mutable physicalOffset = 0L

        let chunks =
            [|
                for index in 0 .. chunkCount - 1 do
                    let chunkBytes = bytes $"{name}-chunk-{index:D2}-{String('x', 128)}"
                    let input: ContentBlockFormat.ContentBlockInputChunk = { PhysicalOffset = physicalOffset; Bytes = chunkBytes }
                    physicalOffset <- physicalOffset + int64 chunkBytes.Length
                    input
            |]

        match ContentBlockFormat.encode chunks with
        | Ok block -> block
        | Error error ->
            Assert.Fail($"Expected test content block to encode, got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Builds decoded Chunk Addresses test data for the server unit dedupe Index scenarios in this file.
    let decodedChunkAddresses (block: ContentBlockFormat.EncodedContentBlock) =
        block.Chunks
        |> Array.map (fun chunk -> chunk.Address)

    /// Builds manifest For test data for the server unit dedupe Index scenarios in this file.
    let manifestFor (block: ContentBlockFormat.EncodedContentBlock) =
        let size =
            block.Chunks
            |> Array.sumBy (fun chunk -> int64 chunk.Length)

        let fileHash = FileContentHash(ContentAddress.computeBlake3Hex block.Payload)

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                fileHash,
                size,
                [
                    ContentBlock.Create(block.Address, 0L, size)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Builds finalized Session test data for the server unit dedupe Index scenarios in this file.
    let finalizedSession manifest =
        { UploadSessionDto.Default with
            RepositoryId = repositoryId
            LifecycleState = UploadSessionLifecycleState.RetentionPending
            FinalizedManifestAddress = Some manifest.ManifestAddress
        }

    /// Builds non Finalized Session test data for the server unit dedupe Index scenarios in this file.
    let nonFinalizedSession () =
        { UploadSessionDto.Default with
            RepositoryId = repositoryId
            LifecycleState = UploadSessionLifecycleState.UploadingBlocks
            FinalizedManifestAddress = None
        }

    /// Builds metadata For test data for the server unit dedupe Index scenarios in this file.
    let metadataFor activeManifestCount metadataVersion (block: ContentBlockFormat.EncodedContentBlock) =
        {
            Class = nameof ContentBlockMetadata
            StoragePoolId = storagePoolId
            ContentBlockAddress = block.Address
            BlockFormatVersion = 1s
            StoragePlacement =
                {
                    StorageAccountName = "cas-account"
                    StorageContainerName = StorageContainerName "cas-container"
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
            UpdatedAt = timestamp
        }

    /// A block's block-window record after a Finalize indexed it, before any metadata.
    let indexedIn (pool: StoragePoolId) (block: ContentBlockFormat.EncodedContentBlock) (manifestAddress: ManifestAddress) =
        match DedupeIndex.indexBlock DedupeIndex.DedupeBlockWindowsState.Empty pool block.Address manifestAddress (decodedChunkAddresses block) with
        | Ok state -> state
        | Error error -> failwith error

    /// A block's block-window record after a Finalize indexed it and `metadata` arrived.
    let windowsFor (block: ContentBlockFormat.EncodedContentBlock) (manifest: FileManifest) (metadata: ContentBlockMetadata) =
        DedupeIndex.applyMetadata (indexedIn metadata.StoragePoolId block manifest.ManifestAddress) metadata

    /// The discovery candidates a block's metadata allows.
    let recordsFor block manifest metadata = DedupeIndex.candidateRecords (windowsFor block manifest metadata)

    let discover records requested = DedupeIndex.discover storagePoolId requested timestamp records

    /// The token postings upkeep would write for `states`, built through the real posting rule.
    let postingsFor (states: DedupeIndex.DedupeBlockWindowsState array) =
        let postings = Dictionary<string, DedupeIndex.DedupeTokenPostingState>()

        for state in states do
            for token, reference in DedupeIndex.pendingPostings state do
                let current =
                    match postings.TryGetValue token with
                    | true, posting -> posting
                    | false, _ -> DedupeIndex.DedupeTokenPostingState.Empty

                match DedupeIndex.addPostingReference current reference with
                | Some next -> postings[token] <- next
                | None -> ()

        postings

    /// Discovery through the index: read the postings for the requested tokens, then the block-window records they name.
    let discoverThroughIndex
        (pool: StoragePoolId)
        (postings: Dictionary<string, DedupeIndex.DedupeTokenPostingState>)
        (states: DedupeIndex.DedupeBlockWindowsState array)
        (requested: ChunkAddress array)
        =
        let read =
            DedupeIndex.acceptedKeyChunkAddresses requested
            |> Array.map (DedupeIndex.protectedChunkToken pool)
            |> Array.distinct
            |> Array.choose (fun token ->
                match postings.TryGetValue token with
                | true, posting -> Some(token, posting.References)
                | false, _ -> None)

        let blocks =
            states
            |> Array.map (fun state -> state.ContentBlockAddress, state)

        DedupeIndex.discoverFromIndex pool requested timestamp read blocks

    let defaultRepository repositoryId = { RepositoryDto.Default with RepositoryId = repositoryId; StoragePoolId = StoragePoolRouting.defaultStoragePoolId }

    /// Builds candidate Shape test data for the server unit dedupe Index scenarios in this file.
    let candidateShape (candidate: ContentBlockDiscoveryCandidate) =
        candidate.ContentBlockAddress, candidate.OrdinalStart, candidate.OrdinalCount, candidate.MetadataVersion, candidate.ProtectedChunkAddresses

    /// Builds protected Chunk Address test data for the server unit dedupe Index scenarios in this file.
    let protectedChunkAddress storagePoolId chunkAddress =
        let preimage = $"grace.dedupe-index.v1.protected-window\n{storagePoolId}\n{chunkAddress}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        $"protected-sha256:{Convert.ToHexString(hash).ToLowerInvariant()}"

    /// Verifies that protected Chunk Address Known Vector Keeps Sha256 Label And Preimage Stable.
    [<Test>]
    member _.ProtectedChunkAddressKnownVectorKeepsSha256LabelAndPreimageStable() =
        let chunkAddress = ChunkAddress "chunk-blake3-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        let protectedAddress = protectedChunkAddress storagePoolId chunkAddress

        Assert.That(protectedAddress, Is.EqualTo("protected-sha256:12ddb278d672194eeefe9d1bec08a381a8a514a40c65fc206296f68b213dab86"))

        Assert.That(protectedAddress, Does.StartWith("protected-sha256:"))
        Assert.That(protectedAddress, Does.Not.Contain("blake3"))

        Assert.That(DedupeIndex.protectedChunkToken storagePoolId chunkAddress, Is.EqualTo(protectedAddress))

    /// Only a finalized manifest proves a manifest record, and only active metadata gives a block discovery windows.
    [<Test>]
    member _.OnlyFinalizedManifestsAndActiveMetadataReachTheIndex() =
        let block = encodedBlock "primary" 12
        let manifest = manifestFor block
        let requestedChunk = (decodedChunkAddresses block)[0]

        Assert.That(DedupeIndex.tryCreateManifestRecord storagePoolId (nonFinalizedSession ()) manifest, Is.EqualTo(None))

        Assert.That(
            DedupeIndex.tryCreateManifestRecord storagePoolId ({ finalizedSession manifest with AuthorizedScope = "/a.bin" }) manifest,
            Is.Not.EqualTo(None)
        )

        Assert.That(recordsFor block manifest (metadataFor 0 7L block), Is.Empty, "Reclaimable ranges are not reusable candidates.")
        Assert.That(DedupeIndex.candidateRecords (indexedIn storagePoolId block manifest.ManifestAddress), Is.Empty)

        let active = recordsFor block manifest (metadataFor 1 7L block)
        let result = discover active [| requestedChunk |]
        let candidate = result.CandidateContentBlocks |> Array.exactlyOne

        Assert.That(candidate.ContentBlockAddress, Is.EqualTo(block.Address))
        Assert.That(candidate.ManifestAddress, Is.EqualTo(manifest.ManifestAddress))
        Assert.That(candidate.MetadataVersion, Is.EqualTo(7L))

        for rawChunkAddress in decodedChunkAddresses block do
            Assert.That(candidate.ProtectedChunkAddresses, Has.None.EqualTo(rawChunkAddress))

    /// A one-chunk block, the SDK's granularity, is discoverable from another repository in the same pool and its hint
    /// claims against authoritative metadata.
    [<Test>]
    member _.OneChunkBlocksAreDiscoverableAcrossRepositoriesAndClaimable() =
        let repoB = defaultRepository (Guid.Parse("40901fa3-3e69-4028-bf1d-2763d53a633e"))
        let block = encodedBlock "sdk-one-chunk" 1
        let manifest = manifestFor block

        let metadata =
            { metadataFor 1 12L block with
                StoragePoolId = StoragePoolRouting.defaultStoragePoolId
                Ranges =
                    [|
                        { OrdinalStart = 0; OrdinalCount = 1; ActiveManifestCount = 1; PhysicalOffset = 0L; PhysicalLength = block.Payload.LongLength }
                    |]
            }

        let state = windowsFor block manifest metadata
        let postings = postingsFor [| state |]
        let requestedChunk = (decodedChunkAddresses block)[0]

        let repoBResult, stale = discoverThroughIndex (DedupeIndex.storagePoolIdForRepository repoB) postings [| state |] [| requestedChunk |]

        let candidate =
            repoBResult.CandidateContentBlocks
            |> Array.exactlyOne

        Assert.That(stale, Is.Empty)
        Assert.That(candidate.StoragePoolId, Is.EqualTo(StoragePoolRouting.defaultStoragePoolId))
        Assert.That(candidate.OrdinalCount, Is.EqualTo(1))
        Assert.That(candidate.MetadataVersion, Is.EqualTo(metadata.MetadataVersion))
        Assert.That(candidate.ProtectedChunkAddresses[0], Is.EqualTo(protectedChunkAddress StoragePoolRouting.defaultStoragePoolId requestedChunk))
        Assert.That(repoBResult.Policy.MinimumAcceptedReuseRunLength, Is.LessThan(MinimumAcceptedReuseRunLength))

        let hint = DedupeIndex.toReuseRangeHint candidate

        let eventMetadata =
            {
                Timestamp = timestamp
                CorrelationId = "corr-one-chunk-claimable"
                Principal = "tester"
                ClientType = Microsoft.FSharp.Core.Option.None
                Properties = Dictionary<string, string>()
            }

        let started =
            { UploadSessionDto.Default with
                UploadSessionId = Guid.NewGuid()
                RepositoryId = repoB.RepositoryId
                StoragePoolId = StoragePoolRouting.defaultStoragePoolId
                LifecycleState = UploadSessionLifecycleState.Started
            }

        let discovery =
            UploadSessionCommand.IssueDedupeDiscovery
                {
                    OperationId = "op-one-chunk-discovery"
                    ExpiresAt = timestamp.Plus(Duration.FromMinutes(5L))
                    MinimumReuseRunLength = repoBResult.Policy.MinimumAcceptedReuseRunLength
                    Hints = [| hint |]
                }

        let issuedSession, discoveryEvents =
            match Grace.Actors.UploadSession.decideCommand [] started discovery eventMetadata with
            | Ok decision -> decision.Session, decision.Events
            | Error error -> failwith error.Error

        let claim =
            UploadSessionCommand.ClaimReuseRanges
                {
                    OperationId = "op-one-chunk-claim"
                    DiscoveryOperationId = "op-one-chunk-discovery"
                    Ranges =
                        [|
                            { Hint = hint; Metadata = metadata }
                        |]
                }

        match Grace.Actors.UploadSession.decideCommand discoveryEvents issuedSession claim eventMetadata with
        | Ok decision ->
            Assert.That(
                decision.Session.ClaimedReuseRanges[0]
                    .MetadataVersion,
                Is.EqualTo(metadata.MetadataVersion)
            )
        | Error error -> Assert.Fail($"Expected whole one-chunk reuse range claim to succeed, got {error.Error}.")

    /// A one-chunk fragment inside a larger block stays below the accepted run length.
    [<Test>]
    member _.OneChunkFragmentsInsideLargerBlocksStayBelowTheAcceptedReuseRunLength() =
        let block = encodedBlock "larger-block-short-fragment" 12

        let fragmentMetadata =
            { metadataFor 1 13L block with
                Ranges =
                    [|
                        { OrdinalStart = 0; OrdinalCount = 1; ActiveManifestCount = 1; PhysicalOffset = 0L; PhysicalLength = int64 block.Chunks[0].Length }
                    |]
            }

        Assert.That(recordsFor block (manifestFor block) fragmentMetadata, Is.Empty)

    /// Long active ranges split into bounded windows, with an overlapping tail window for a short remainder.
    [<Test>]
    member _.LongActiveRangesSplitIntoBoundedWindowsWithAnOverlappingTail() =
        let block = encodedBlock "short-tail-window" (MaxWindowChunks + 4)
        let records = recordsFor block (manifestFor block) (metadataFor 1 53L block)

        Assert.That(
            records
            |> Array.exists (fun record ->
                record.OrdinalStart = 0
                && record.OrdinalCount = MaxWindowChunks),
            Is.True
        )

        Assert.That(
            records
            |> Array.exists (fun record ->
                record.OrdinalStart = 4
                && record.OrdinalCount = MaxWindowChunks),
            Is.True
        )

        let result =
            discover
                records
                [|
                    (decodedChunkAddresses block)[MaxWindowChunks + 3]
                |]

        Assert.That(
            result.CandidateContentBlocks
            |> Array.exactlyOne
            |> (fun candidate -> candidate.OrdinalStart),
            Is.EqualTo(4)
        )

        let longer =
            encodedBlock
                "bounded-windows"
                (MaxWindowChunks
                 + MinimumAcceptedReuseRunLength
                 + 4)

        let longerRecords = recordsFor longer (manifestFor longer) (metadataFor 1 52L longer)

        Assert.That(
            longerRecords
            |> Array.exists (fun record -> record.OrdinalStart = MaxWindowChunks),
            Is.True
        )

    /// Per-chunk active ranges chain into one maximal window, and a duplicate physical copy does not break a chain.
    [<Test>]
    member _.ActiveRangesChainIntoMaximalWindows() =
        let block = encodedBlock "per-chunk-maximal-chain" (MinimumAcceptedReuseRunLength + 4)

        let ranges =
            block.Chunks
            |> Array.mapi (fun index chunk ->
                { OrdinalStart = index; OrdinalCount = 1; ActiveManifestCount = 1; PhysicalOffset = chunk.PhysicalOffset; PhysicalLength = int64 chunk.Length })

        let records = recordsFor block (manifestFor block) { metadataFor 1 55L block with Ranges = ranges }

        Assert.That(records, Has.Length.EqualTo(1))
        Assert.That(records[0].OrdinalCount, Is.EqualTo(block.Chunks.Length))

        let alternate = encodedBlock "alternate-chain" 12

        let alternateRecords =
            recordsFor
                alternate
                (manifestFor alternate)
                { metadataFor 1 54L alternate with
                    Ranges =
                        [|
                            { OrdinalStart = 0; OrdinalCount = 4; ActiveManifestCount = 1; PhysicalOffset = 0L; PhysicalLength = 400L }
                            { OrdinalStart = 0; OrdinalCount = 4; ActiveManifestCount = 1; PhysicalOffset = 1024L; PhysicalLength = 400L }
                            { OrdinalStart = 4; OrdinalCount = 4; ActiveManifestCount = 1; PhysicalOffset = 400L; PhysicalLength = 400L }
                        |]
                }

        Assert.That(
            alternateRecords
            |> Array.exists (fun record ->
                record.OrdinalStart = 0
                && record.OrdinalCount = MinimumAcceptedReuseRunLength),
            Is.True
        )

    /// Discovery caps candidates per key chunk, caps and deduplicates key chunks, and never calls an empty result absence.
    [<Test>]
    member _.DiscoveryKeepsItsResponseBounds() =
        let duplicateBlock = encodedBlock "duplicate-requested" 12
        let matchingChunk = (decodedChunkAddresses duplicateBlock)[0]

        let requested =
            [|
                yield matchingChunk
                yield matchingChunk
                yield String.Empty
                for index in 0 .. MaxDiscoveryKeyChunkAddresses + 10 do
                    yield $"missing-key-{index:D3}"
            |]

        let empty = discover Array.empty requested

        Assert.That(empty.AcceptedKeyChunkCount, Is.EqualTo(MaxDiscoveryKeyChunkAddresses))
        Assert.That(DedupeIndex.acceptedKeyChunkAddresses requested, Has.Length.EqualTo(MaxDiscoveryKeyChunkAddresses))
        Assert.That(empty.Policy.EmptyResponseMeansAbsent, Is.False)
        Assert.That(empty.IsPartial, Is.True)

        let blocks =
            [|
                for index in
                    0 .. MaxResponseProtectedChunks
                         / MinimumAcceptedReuseRunLength
                         + 8 do
                    encodedBlock $"budget-{index:D4}" MinimumAcceptedReuseRunLength
            |]

        let records =
            blocks
            |> Array.mapi (fun index block -> recordsFor block (manifestFor block) (metadataFor 1 (int64 index + 1L) block))
            |> Array.concat

        let result =
            discover
                records
                (blocks
                 |> Array.map (fun block -> (decodedChunkAddresses block)[0]))

        Assert.That(
            result.CandidateContentBlocks
            |> Array.sumBy (fun candidate -> candidate.ProtectedChunkAddresses.Length),
            Is.LessThanOrEqualTo(MaxResponseProtectedChunks)
        )

        Assert.That(result.IsPartial, Is.True)

    /// A stale candidate still has to pass the authoritative claim check.
    [<Test>]
    member _.StaleIndexCandidatesStillRequireAuthoritativeRangeClaims() =
        let block = encodedBlock "stale" 12

        let candidate =
            (discover (recordsFor block (manifestFor block) (metadataFor 1 7L block)) [| (decodedChunkAddresses block)[0] |])
                .CandidateContentBlocks
            |> Array.exactlyOne

        let hint = DedupeIndex.toReuseRangeHint candidate

        let eventMetadata =
            {
                Timestamp = timestamp
                CorrelationId = "corr-stale-candidate"
                Principal = "tester"
                ClientType = Microsoft.FSharp.Core.Option.None
                Properties = Dictionary<string, string>()
            }

        let started =
            { UploadSessionDto.Default with
                UploadSessionId = Guid.NewGuid()
                RepositoryId = repositoryId
                LifecycleState = UploadSessionLifecycleState.Started
            }

        let discovery =
            UploadSessionCommand.IssueDedupeDiscovery
                {
                    OperationId = "op-discovery"
                    ExpiresAt = timestamp.Plus(Duration.FromMinutes(5L))
                    MinimumReuseRunLength = MinimumAcceptedReuseRunLength
                    Hints = [| hint |]
                }

        let issuedSession, discoveryEvents =
            match Grace.Actors.UploadSession.decideCommand [] started discovery eventMetadata with
            | Ok decision -> decision.Session, decision.Events
            | Error error -> failwith error.Error

        let claim =
            UploadSessionCommand.ClaimReuseRanges
                {
                    OperationId = "op-claim"
                    DiscoveryOperationId = "op-discovery"
                    Ranges =
                        [|
                            { Hint = hint; Metadata = metadataFor 1 8L block }
                        |]
                }

        match Grace.Actors.UploadSession.decideCommand discoveryEvents issuedSession claim eventMetadata with
        | Ok _ -> Assert.Fail("Expected the stale candidate to be rejected by authoritative metadata at claim time.")
        | Error error -> Assert.That(error.Error, Does.Contain("stale"))

    /// A manifest record authorizes only its own pool, repository, normalized scope, manifest, and blocks.
    [<Test>]
    member _.ManifestRecordAuthorizesOnlyItsOwnRepositoryScopeAndBlocks() =
        let block = encodedBlock "scoped" 2
        let otherBlock = encodedBlock "scoped-other" 2
        let manifest = manifestFor block
        let otherRepositoryId = Guid.Parse("d12cf61c-d824-4199-98d0-b83b57e1ecc5")
        let session = { finalizedSession manifest with AuthorizedScope = "download/recorded.bin/" }

        let record =
            DedupeIndex.tryCreateManifestRecord storagePoolId session manifest
            |> Option.get

        let authorizes pool repo scope manifestAddress blockAddress =
            DedupeIndex.manifestRecordAuthorizesBlock pool repo scope manifestAddress blockAddress record

        Assert.That(
            record.AuthorizedScopes,
            Is.EqualTo(
                [|
                    RelativePath "/download/recorded.bin"
                |]
            )
        )

        Assert.That(authorizes storagePoolId repositoryId "/download/recorded.bin" manifest.ManifestAddress block.Address, Is.True)
        Assert.That(authorizes storagePoolId repositoryId "download/recorded.bin" manifest.ManifestAddress block.Address, Is.True)
        Assert.That(authorizes storagePoolId otherRepositoryId "/download/recorded.bin" manifest.ManifestAddress block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "/download" manifest.ManifestAddress block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "/download/recorded.bin.sibling" manifest.ManifestAddress block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "/" manifest.ManifestAddress block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "   " manifest.ManifestAddress block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "/download/recorded.bin" "manifest-other" block.Address, Is.False)
        Assert.That(authorizes storagePoolId repositoryId "/download/recorded.bin" manifest.ManifestAddress otherBlock.Address, Is.False)
        Assert.That(authorizes (StoragePoolId "pool-other") repositoryId "/download/recorded.bin" manifest.ManifestAddress block.Address, Is.False)

        let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId manifest.ManifestAddress

        Assert.That(key, Is.EqualTo($"{storagePoolId}|{repositoryId:N}|{manifest.ManifestAddress}"))
        Assert.That(DedupeIndex.manifestRecordKey storagePoolId otherRepositoryId manifest.ManifestAddress, Is.Not.EqualTo(key))
        Assert.That(DedupeIndex.manifestRecordKey (StoragePoolId "pool-other") repositoryId manifest.ManifestAddress, Is.Not.EqualTo(key))

        let metadata = metadataFor 1 7L block

        Assert.That(DedupeIndex.manifestRecordAuthorizesScope storagePoolId repositoryId "/download/recorded.bin" manifest.ManifestAddress record, Is.True)
        Assert.That(DedupeIndex.manifestRecordAuthorizesScope storagePoolId repositoryId "/download/other.bin" manifest.ManifestAddress record, Is.False)

        Assert.That(
            DedupeIndex.manifestRecordAuthorizesScope storagePoolId otherRepositoryId "/download/recorded.bin" manifest.ManifestAddress record,
            Is.False
        )

        Assert.That(
            DedupeIndex.manifestRecordAuthorizesScope storagePoolId repositoryId "/download/recorded.bin" manifest.ManifestAddress Unchecked.defaultof<_>,
            Is.False
        )

        Assert.That(DedupeIndex.authoritativeMetadataForBlock storagePoolId block.Address (Some metadata), Is.EqualTo(Some metadata))
        Assert.That(DedupeIndex.authoritativeMetadataForBlock storagePoolId block.Address None, Is.EqualTo(None))
        Assert.That(DedupeIndex.authoritativeMetadataForBlock storagePoolId otherBlock.Address (Some metadata), Is.EqualTo(None))

        Assert.That(
            DedupeIndex.authoritativeMetadataForBlock storagePoolId block.Address (Some { metadata with StoragePoolId = StoragePoolId "pool-other" }),
            Is.EqualTo(None)
        )

    /// One record per repository and manifest lists the manifest's blocks once and each distinct normalized scope once:
    /// a repeated scope changes nothing, a new scope adds one entry, and each listed scope authorizes exactly itself.
    [<Test>]
    member _.ManifestRecordListsEachScopeOnceAndItsBlocksOnce() =
        let block = encodedBlock "scopes" 2
        let otherBlock = encodedBlock "scopes-other" 2
        let manifest = manifestFor block

        let registered (scope: string) =
            DedupeIndex.tryCreateManifestRecord storagePoolId { finalizedSession manifest with AuthorizedScope = scope } manifest
            |> Option.get

        let first = registered "/src/a.bin"

        Assert.That(first.AuthorizedScopes, Is.EqualTo([| RelativePath "/src/a.bin" |]))
        Assert.That(first.ContentBlockAddresses, Is.EqualTo([| block.Address |]))
        Assert.That(DedupeIndex.mergeManifestRecord Unchecked.defaultof<_> first, Is.EqualTo(Some first), "A first Finalize stores its record.")

        Assert.That(DedupeIndex.mergeManifestRecord first (registered "/src/a.bin"), Is.EqualTo(None), "A repeated scope writes nothing.")
        Assert.That(DedupeIndex.mergeManifestRecord first (registered "src/a.bin/"), Is.EqualTo(None), "Scopes compare normalized.")

        let second =
            DedupeIndex.mergeManifestRecord first (registered "/src/b.bin")
            |> Option.get

        Assert.That(
            second.AuthorizedScopes,
            Is.EqualTo(
                [|
                    RelativePath "/src/a.bin"
                    RelativePath "/src/b.bin"
                |]
            )
        )

        Assert.That(second.ContentBlockAddresses, Is.EqualTo(first.ContentBlockAddresses), "The block list is kept once, as stored.")
        Assert.That({ second with AuthorizedScopes = first.AuthorizedScopes }, Is.EqualTo(first), "Only the scope list changes.")
        Assert.That(DedupeIndex.mergeManifestRecord second (registered "/src/a.bin"), Is.EqualTo(None))
        Assert.That(DedupeIndex.mergeManifestRecord second (registered "/src/b.bin"), Is.EqualTo(None))

        let mutable growing = second

        for index in 1..10 do
            match DedupeIndex.mergeManifestRecord growing (registered $"/src/many-{index}.bin") with
            | Some merged -> growing <- merged
            | None -> Assert.Fail("A new scope must be added.")

            match DedupeIndex.mergeManifestRecord growing (registered $"/src/many-{index}.bin") with
            | Some _ -> Assert.Fail("A repeated scope must not grow the list.")
            | None -> ()

        Assert.That(growing.AuthorizedScopes, Has.Length.EqualTo 12)
        Assert.That(growing.AuthorizedScopes |> Array.distinct, Has.Length.EqualTo 12)
        Assert.That(growing.ContentBlockAddresses, Is.EqualTo([| block.Address |]))

        let authorizes scope blockAddress =
            DedupeIndex.manifestRecordAuthorizesBlock storagePoolId repositoryId scope manifest.ManifestAddress blockAddress second

        Assert.That(authorizes "/src/a.bin" block.Address, Is.True)
        Assert.That(authorizes "src/b.bin/" block.Address, Is.True)
        Assert.That(authorizes "/src" block.Address, Is.False, "A parent of a listed scope is refused.")
        Assert.That(authorizes "/src/a.bin.sibling" block.Address, Is.False)
        Assert.That(authorizes "/src/c.bin" block.Address, Is.False)
        Assert.That(authorizes "/" block.Address, Is.False)
        Assert.That(authorizes "   " block.Address, Is.False)
        Assert.That(authorizes "/src/a.bin" otherBlock.Address, Is.False)

        // A stored record for another repository or manifest, or one with no scope list, is never merged into.
        let otherRepository = { first with RepositoryId = Guid.Parse("d12cf61c-d824-4199-98d0-b83b57e1ecc5") }
        Assert.That(DedupeIndex.mergeManifestRecord otherRepository (registered "/src/b.bin"), Is.EqualTo(Some(registered "/src/b.bin")))

        let noScopes = { first with AuthorizedScopes = null }
        Assert.That(DedupeIndex.manifestRecordAuthorizesScope storagePoolId repositoryId "/src/a.bin" manifest.ManifestAddress noScopes, Is.False)
        Assert.That(DedupeIndex.mergeManifestRecord noScopes (registered "/src/a.bin"), Is.EqualTo(Some(registered "/src/a.bin")))

    /// A block's chunk addresses must derive its address; a block indexed again by another manifest stays as it was.
    [<Test>]
    member _.IndexBlockAcceptsOnlyTheBlocksOwnChunksAndIgnoresRepeats() =
        let block = encodedBlock "index-repeat" 3
        let otherBlock = encodedBlock "index-repeat-other" 3
        let first = indexedIn storagePoolId block "manifest-first"

        match DedupeIndex.indexBlock DedupeIndex.DedupeBlockWindowsState.Empty storagePoolId block.Address "manifest-first" (decodedChunkAddresses otherBlock)
            with
        | Ok _ -> Assert.Fail("Chunk addresses of another block must be rejected.")
        | Error error -> Assert.That(error, Does.Contain(block.Address))

        match DedupeIndex.indexBlock DedupeIndex.DedupeBlockWindowsState.Empty storagePoolId block.Address "manifest-first" [| "not-an-address" |] with
        | Ok _ -> Assert.Fail("Malformed chunk addresses must be rejected.")
        | Error _ -> ()

        match DedupeIndex.indexBlock first storagePoolId block.Address "manifest-second" (decodedChunkAddresses block) with
        | Ok again -> Assert.That(again, Is.EqualTo(first), "A block's record does not change when another manifest contains it.")
        | Error error -> Assert.Fail(error)

    /// A block-window record keeps at most `MaxIndexedBlockChunks` chunk addresses and windows only inside them.
    [<Test>]
    member _.BlockWindowRecordsKeepABoundedChunkList() =
        let chunkAddresses = Array.init (DedupeIndex.MaxIndexedBlockChunks + 10) (fun index -> ContentAddress.computeBlake3Hex (bytes $"bounded-chunk-{index}"))

        let blockAddress = ContentAddress.computeContentBlockAddress ContentBlockFormat.FormatName chunkAddresses

        match DedupeIndex.indexBlock DedupeIndex.DedupeBlockWindowsState.Empty storagePoolId blockAddress "manifest-bounded" chunkAddresses with
        | Error error -> Assert.Fail(error)
        | Ok state ->
            Assert.That(state.ChunkAddresses, Has.Length.EqualTo(DedupeIndex.MaxIndexedBlockChunks))

            let metadata =
                { ContentBlockMetadata.Empty with
                    StoragePoolId = storagePoolId
                    ContentBlockAddress = blockAddress
                    MetadataVersion = 3L
                    Ranges =
                        [|
                            {
                                OrdinalStart = 0
                                OrdinalCount = chunkAddresses.Length
                                ActiveManifestCount = 1
                                PhysicalOffset = 0L
                                PhysicalLength = 1_000_000L
                            }
                        |]
                }

            let windowed = DedupeIndex.applyMetadata state metadata

            Assert.That(
                windowed.Windows
                |> Array.forall (fun window ->
                    window.OrdinalStart + window.OrdinalCount
                    <= DedupeIndex.MaxIndexedBlockChunks),
                Is.True
            )

    /// Windows a newer metadata version keeps keep their version and posting state, so a count change rewrites no
    /// postings; older metadata changes nothing; metadata from another pool changes nothing.
    [<Test>]
    member _.MetadataChangesKeepUnchangedWindowsPosted() =
        let block = encodedBlock "keep-posted" 12
        let manifest = manifestFor block
        let first = windowsFor block manifest (metadataFor 1 20L block)

        Assert.That(DedupeIndex.hasPendingPostings first, Is.True)
        Assert.That(DedupeIndex.pendingPostings first, Has.Length.EqualTo(12), "One posting per distinct chunk of the one window.")

        let posted = DedupeIndex.markPosted first (DedupeIndex.pendingPostings first |> Array.map snd)
        Assert.That(DedupeIndex.hasPendingPostings posted, Is.False)

        let counted = DedupeIndex.applyMetadata posted (metadataFor 2 21L block)

        Assert.That(counted.MetadataVersion, Is.EqualTo(21L))
        Assert.That(DedupeIndex.pendingPostings counted, Is.Empty, "A count change keeps the window and its postings.")
        let countedCandidates = DedupeIndex.candidateRecords counted
        Assert.That(countedCandidates[0].MetadataVersion, Is.EqualTo(21L), "Candidates carry the current version.")

        Assert.That(DedupeIndex.applyMetadata counted (metadataFor 1 19L block), Is.EqualTo(counted))

        Assert.That(DedupeIndex.applyMetadata counted { metadataFor 1 30L block with StoragePoolId = StoragePoolId "pool-foreign" }, Is.EqualTo(counted))

    /// A metadata change that retires a range removes its windows from discovery, and the posting reference comes back
    /// stale; when the range returns it is a new window, posted again.
    [<Test>]
    member _.RetiringARangeRemovesItsWindowsFromDiscovery() =
        let block = encodedBlock "retire" 12
        let manifest = manifestFor block
        let active = windowsFor block manifest (metadataFor 1 20L block)
        let postings = postingsFor [| active |]
        let requested = [| (decodedChunkAddresses block)[0] |]

        let before, beforeStale = discoverThroughIndex storagePoolId postings [| active |] requested
        Assert.That(before.CandidateContentBlocks, Has.Length.EqualTo(1))
        Assert.That(beforeStale, Is.Empty)

        let retired = DedupeIndex.applyMetadata active (metadataFor 0 21L block)
        Assert.That(retired.Windows, Is.Empty)

        let after, afterStale = discoverThroughIndex storagePoolId postings [| retired |] requested
        Assert.That(after.CandidateContentBlocks, Is.Empty, "A retired range must leave discovery.")
        Assert.That(afterStale, Has.Length.EqualTo(1), "The posting's reference to the retired window is stale.")

        let token, staleReferences = afterStale[0]
        let pruned = DedupeIndex.removePostingReferences postings[token] staleReferences
        Assert.That(pruned.Value.References, Is.Empty)

        let returned = DedupeIndex.applyMetadata retired (metadataFor 1 22L block)
        Assert.That(returned.Windows[0].SinceMetadataVersion, Is.EqualTo(22L))
        Assert.That(DedupeIndex.hasPendingPostings returned, Is.True, "A returning range is a new window that needs postings.")

        let oldReference = (staleReferences |> Array.exactlyOne)
        Assert.That(DedupeIndex.isLiveReference returned oldReference, Is.False, "The old reference stays stale.")

    /// Discovery skips references to blocks whose record it could not read, rather than calling them stale.
    [<Test>]
    member _.UnreadBlocksAreSkippedNotStale() =
        let block = encodedBlock "unread" 4
        let state = windowsFor block (manifestFor block) (metadataFor 1 5L block)
        let postings = postingsFor [| state |]

        let result, stale = discoverThroughIndex storagePoolId postings Array.empty [| (decodedChunkAddresses block)[0] |]

        Assert.That(result.CandidateContentBlocks, Is.Empty)
        Assert.That(stale, Is.Empty)

    /// A block-window record read as missing, or at an older metadata version than a posting's reference, is older than
    /// that posting, so discovery skips the reference instead of pruning it. A record at the reference's version or later
    /// that lacks the window still proves it stale.
    [<Test>]
    member _.AnOlderBlockWindowReadNeverPrunesANewerPosting() =
        let block = encodedBlock "older-read" 4
        let manifest = manifestFor block
        let current = windowsFor block manifest (metadataFor 1 20L block)
        let postings = postingsFor [| current |]
        let requested = [| (decodedChunkAddresses block)[0] |]

        let older = windowsFor block manifest (metadataFor 0 19L block)
        Assert.That(older.Windows, Is.Empty)

        let missing = DedupeIndex.DedupeBlockWindowsState.Empty

        for stored, label in
            [
                older, "older record"
                missing, "missing record"
            ] do
            let result, stale =
                discoverThroughIndex
                    storagePoolId
                    postings
                    [|
                        { stored with ContentBlockAddress = block.Address }
                    |]
                    requested

            Assert.That(result.CandidateContentBlocks, Is.Empty, label)
            Assert.That(stale, Is.Empty, $"An {label} must not prune the posting.")

        let missingByAddress =
            DedupeIndex.discoverFromIndex
                storagePoolId
                requested
                timestamp
                (postings
                 |> Seq.map (fun pair -> pair.Key, pair.Value.References)
                 |> Seq.toArray)
                [| block.Address, missing |]
            |> snd

        Assert.That(missingByAddress, Is.Empty, "A record read as missing must not prune the posting.")

        let retired = DedupeIndex.applyMetadata current (metadataFor 0 21L block)
        let _, stale = discoverThroughIndex storagePoolId postings [| retired |] requested
        Assert.That(stale, Has.Length.EqualTo(1), "A newer record without the window still proves it stale.")

    /// Identical blocks in two pools get different tokens; one pool's postings and windows never answer the other's.
    [<Test>]
    member _.IdenticalBlocksAreDiscoverableOnlyInsideTheirOwnPool() =
        let block = encodedBlock "identical-cross-pool" 12
        let poolA = StoragePoolId "pool-a"
        let poolB = StoragePoolId "pool-b"
        let manifest = manifestFor block
        let stateA = DedupeIndex.applyMetadata (indexedIn poolA block manifest.ManifestAddress) { metadataFor 1 31L block with StoragePoolId = poolA }
        let postings = postingsFor [| stateA |]
        let requested = [| (decodedChunkAddresses block)[0] |]

        let inA, _ = discoverThroughIndex poolA postings [| stateA |] requested
        let inB, _ = discoverThroughIndex poolB postings [| stateA |] requested

        Assert.That(inA.CandidateContentBlocks, Has.Length.EqualTo(1))
        Assert.That(inB.CandidateContentBlocks, Is.Empty)
        Assert.That(DedupeIndex.protectedChunkToken poolA requested[0], Is.Not.EqualTo(DedupeIndex.protectedChunkToken poolB requested[0]))

    /// A posting holds a reference once, replaces a window's older version, and drops its oldest reference when full.
    [<Test>]
    member _.TokenPostingsStayBounded() =
        let reference index : DedupeIndex.DedupePostingReference =
            { ContentBlockAddress = $"block-{index:D3}"; OrdinalStart = 0; OrdinalCount = 1; MetadataVersion = 1L }

        let mutable posting = DedupeIndex.DedupeTokenPostingState.Empty

        for index in 0 .. DedupeIndex.MaxPostingReferences * 4 do
            posting <-
                (DedupeIndex.addPostingReference posting (reference index))
                    .Value

        Assert.That(posting.References, Has.Length.EqualTo(DedupeIndex.MaxPostingReferences))
        Assert.That(posting.References |> Array.last, Is.EqualTo(reference (DedupeIndex.MaxPostingReferences * 4)))
        Assert.That(DedupeIndex.addPostingReference posting (reference (DedupeIndex.MaxPostingReferences * 4)), Is.EqualTo(None))

        let newer = { reference (DedupeIndex.MaxPostingReferences * 4) with MetadataVersion = 9L }

        let replaced =
            (DedupeIndex.addPostingReference posting newer)
                .Value

        Assert.That(replaced.References, Has.Length.EqualTo(DedupeIndex.MaxPostingReferences))

        Assert.That(
            replaced.References
            |> Array.filter (fun existing -> existing.ContentBlockAddress = newer.ContentBlockAddress),
            Is.EqualTo([| newer |])
        )

        Assert.That(DedupeIndex.removePostingReferences replaced [| reference 9999 |], Is.EqualTo(None))

    /// A discovery assembled from postings returns a window once however many of its tokens were requested.
    [<Test>]
    member _.DiscoveryReturnsEachWindowOnce() =
        let block = encodedBlock "window-once" 12
        let state = windowsFor block (manifestFor block) (metadataFor 1 4L block)
        let result, _ = discoverThroughIndex storagePoolId (postingsFor [| state |]) [| state |] (decodedChunkAddresses block)
        let candidate = result.CandidateContentBlocks |> Array.exactlyOne

        Assert.That(candidate.MatchingKeyChunkCount, Is.EqualTo(12))

    /// Every index path reads and writes keyed grain state only: nothing runs a Cosmos query, so nothing crosses
    /// partitions.
    [<Test>]
    member _.IndexPathsRunNoQuery() =
        let source relativePath = IO.File.ReadAllText(IO.Path.GetFullPath(IO.Path.Combine(__SOURCE_DIRECTORY__, "..", relativePath)))

        for relativePath in
            [
                IO.Path.Combine("Grace.Actors", "DedupeIndex.Actor.fs")
                IO.Path.Combine("Grace.Shared", "DedupeIndex.Shared.fs")
            ] do
            let text = source relativePath

            for queryMarker in
                [
                    "GetItemQueryIterator"
                    "QueryDefinition"
                    "CosmosClient"
                    "Snapshot"
                ] do
                Assert.That(text, Does.Not.Contain(queryMarker), $"{relativePath} must not use {queryMarker}.")

    /// A source scan: no production file that names the dedupe index mentions a Cosmos query API, and each index record
    /// is a grain with one string key, which grain storage maps to its own partition (see OrleansFiltersServerTests), so
    /// every index read and write is a single-partition point operation. Its limits: it reads source text, not a runtime
    /// trace. It finds a path only by the `DedupeIndex` or `DedupeIndexActor` name and query APIs only by name, so code
    /// that reaches the index or a query through another name is outside it.
    [<Test>]
    member _.SourceScanFindsNoQueryOnAnyPathThatNamesTheIndex() =
        let sourceRoot = IO.Path.GetFullPath(IO.Path.Combine(__SOURCE_DIRECTORY__, ".."))
        let usesIndex = Text.RegularExpressions.Regex(@"\bDedupeIndex(Actor)?\.|\bmodule DedupeIndex(Actor)? =")

        let indexUsers =
            [
                "Grace.Actors"
                "Grace.Server"
                "Grace.Shared"
            ]
            |> List.collect (fun project ->
                IO.Directory.GetFiles(IO.Path.Combine(sourceRoot, project), "*.fs", IO.SearchOption.AllDirectories)
                |> Array.filter (fun path ->
                    let relative =
                        IO
                            .Path
                            .GetRelativePath(sourceRoot, path)
                            .Replace('\\', '/')

                    not (relative.Contains("/obj/"))
                    && not (relative.Contains("/bin/")))
                |> Array.toList)
            |> List.filter (fun path -> usesIndex.IsMatch(IO.File.ReadAllText path))
            |> List.map (fun path ->
                IO
                    .Path
                    .GetRelativePath(sourceRoot, path)
                    .Replace('\\', '/'))

        for expected in
            [
                "Grace.Actors/ContentBlockMetadata.Actor.fs"
                "Grace.Actors/DedupeIndex.Actor.fs"
                "Grace.Actors/DirectoryVersion.Actor.fs"
                "Grace.Actors/UploadSession.Actor.fs"
                "Grace.Server/AnnotationMaterialization.Server.fs"
                "Grace.Server/NormalFileMaterialization.Server.fs"
                "Grace.Server/Storage.Server.fs"
                "Grace.Shared/DedupeIndex.Shared.fs"
            ] do
            Assert.That(indexUsers, Does.Contain(expected), "The scan must reach every known index path.")

        for relativePath in indexUsers do
            let text = IO.File.ReadAllText(IO.Path.Combine(sourceRoot, relativePath))

            for queryMarker in
                [
                    "GetItemQueryIterator"
                    "GetItemQueryStreamIterator"
                    "GetItemLinqQueryable"
                    "QueryDefinition"
                    "ReadManyItems"
                    "GetChangeFeed"
                    "CosmosClient"
                ] do
                Assert.That(text, Does.Not.Contain(queryMarker), $"{relativePath} uses the dedupe index and must not use {queryMarker}.")

        for grainInterface in
            [
                typeof<Grace.Actors.Interfaces.IDedupeManifestActor>
                typeof<Grace.Actors.Interfaces.IDedupeBlockWindowsActor>
                typeof<Grace.Actors.Interfaces.IDedupeTokenPostingActor>
            ] do
            Assert.That(typeof<Orleans.IGrainWithStringKey>.IsAssignableFrom grainInterface, Is.True, $"{grainInterface.Name} addresses one key.")

    /// Save and normal-file materialization check a whole manifest through the lookups that read its record once.
    [<Test>]
    member _.WholeManifestChecksUseTheReadOnceLookups() =
        let source relativePath = IO.File.ReadAllText(IO.Path.GetFullPath(IO.Path.Combine(__SOURCE_DIRECTORY__, "..", relativePath)))

        let directoryVersion = source (IO.Path.Combine("Grace.Actors", "DirectoryVersion.Actor.fs"))
        let materialization = source (IO.Path.Combine("Grace.Server", "NormalFileMaterialization.Server.fs"))

        Assert.That(directoryVersion, Does.Contain("DedupeIndexActor.scopedRangePresenceResolver correlationId"))
        Assert.That(directoryVersion, Does.Not.Contain("DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadata"))
        Assert.That(materialization, Does.Contain("DedupeIndexActor.tryGetFinalizedScopedContentBlockMetadatas"))
        Assert.That(materialization, Does.Not.Match(@"tryGetFinalizedScopedContentBlockMetadata\b"))
