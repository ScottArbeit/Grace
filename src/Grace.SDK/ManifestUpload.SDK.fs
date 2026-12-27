namespace Grace.SDK

open Grace.Shared
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.UploadSession
open NodaTime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Runtime.ExceptionServices
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

/// Plans manifest-backed file uploads, coordinates dedupe discovery, transfers missing blocks, and finalizes manifests.
/// Manifest-backed uploads are enabled by default for files that satisfy ManifestEligibilityPolicy. The flow plans
/// local ContentBlocks, uploads only new local blocks, confirms them, finalizes the manifest without reposting block
/// payload bytes, and returns FileVersion.ContentReference = FileManifest. Ineligible files still use the whole-file
/// compatibility path.
module ManifestUpload =
    [<Literal>]
    let OptInEnvironmentVariable = "GRACE_MANIFEST_UPLOADS"

    /// How many ContentBlocks of one file are registered or sent at the same time. The upload session handles one command at
    /// a time, so more would mostly wait there, and on a slow link each block's share of the bandwidth would shrink.
    [<Literal>]
    let private MaximumConcurrentBlocks = 4

    /// Repository identity, source file, FileVersion, correlation id, and planner options for a manifest upload.
    type ManifestUploadRequest =
        {
            OwnerId: OwnerId
            OwnerName: OwnerName
            OrganizationId: OrganizationId
            OrganizationName: OrganizationName
            RepositoryId: RepositoryId
            RepositoryName: RepositoryName
            BranchId: string
            AuthorizedScope: RelativePath
            FileVersion: FileVersion
            LocalFilePath: string
            CorrelationId: CorrelationId
            PlannerOptions: LocalPlanner.Options
        }

    /// Reports the returned FileVersion plus manifest session details and uploaded block count.
    type ManifestUploadResult =
        {
            FileVersion: FileVersion
            Manifest: FileManifest option
            UploadSessionId: UploadSessionId option
            UploadedBlockCount: int
            UsedManifestUpload: bool
        }

    /// Storage callbacks that let tests or hosts drive upload sessions, dedupe discovery, block transfer, and finalization.
    type ManifestUploadClient =
        {
            StartSession: StartManifestUploadSessionParameters -> Task<GraceResult<UploadSessionDecision>>
            DiscoverContentBlocks: DiscoverContentBlocksParameters -> Task<GraceResult<DiscoverContentBlocksResult>>
            IssueDedupeDiscovery: IssueDedupeDiscoveryParameters -> Task<GraceResult<UploadSessionDecision>>
            ClaimReuseRanges: ClaimReuseRangesParameters -> Task<GraceResult<UploadSessionDecision>>
            RegisterBlockUpload: RegisterContentBlockUploadParameters -> Task<GraceResult<UploadSessionDecision>>
            UploadContentBlock: GetContentBlockUploadUriParameters -> byte array -> Task<GraceResult<ContentBlockStoragePlacement>>
            ConfirmBlockUploaded: ConfirmContentBlockUploadParameters -> Task<GraceResult<UploadSessionDecision>>
            FinalizeManifest: FinalizeManifestUploadParameters -> Task<GraceResult<UploadSessionDecision>>
        }

    /// Indicates that manifest-backed uploads are enabled for SDK callers.
    let isOptedIn () = true

    /// Copies repository identity and correlation fields from an upload request into storage parameters.
    let private setStorageParameters (request: ManifestUploadRequest) (parameters: StorageParameters) =
        parameters.OwnerId <- $"{request.OwnerId}"
        parameters.OwnerName <- request.OwnerName
        parameters.OrganizationId <- $"{request.OrganizationId}"
        parameters.OrganizationName <- request.OrganizationName
        parameters.RepositoryId <- $"{request.RepositoryId}"
        parameters.RepositoryName <- request.RepositoryName
        parameters.CorrelationId <- request.CorrelationId

        match parameters with
        | :? UploadParameters as upload -> upload.BranchId <- request.BranchId
        | _ -> ()

        parameters

    /// Wraps a manifest upload validation or transfer failure in a correlated Grace error.
    let private error correlationId message = Error(GraceError.Create message correlationId)

    /// Converts a local manifest upload plan into the FileManifest sent during finalization.
    let private createManifest (plan: LocalPlanner.LocalFilePlan) =
        match plan.ManifestAddress with
        | None -> None
        | Some manifestAddress ->
            let blocks =
                plan.Blocks
                |> Array.map (fun block -> ContentBlock.Create(block.Address, block.Offset, block.Size))
                |> List.ofArray

            Some(FileManifest.Create(manifestAddress, plan.ChunkingSuiteId, plan.FileContentHash, plan.ExpectedSize, blocks))

    /// Encodes one planned ContentBlock payload and verifies that the encoded address still matches the plan.
    let private encodeBlock correlationId (plan: LocalPlanner.LocalFilePlan) (uploadPlan: LocalPlanner.ContentBlockUploadPlan) =
        let block = plan.Blocks[uploadPlan.BlockIndex]

        let inputChunks =
            block.ChunkIndexes
            |> Array.map (fun chunkIndex ->
                let chunk = plan.Chunks[chunkIndex]
                let offset = chunk.Offset - block.Offset
                ContentBlockFormat.createChunk offset (Array.sub uploadPlan.Bytes (int offset) chunk.Length))

        match ContentBlockFormat.encode inputChunks with
        | Error encodeError -> error correlationId $"Failed to encode ContentBlock {uploadPlan.BlockAddress}: {encodeError}."
        | Ok encodedBlock when encodedBlock.Address <> uploadPlan.BlockAddress ->
            error correlationId $"Encoded ContentBlock address mismatch. Expected {uploadPlan.BlockAddress}, actual {encodedBlock.Address}."
        | Ok encodedBlock -> Ok encodedBlock

    /// Builds the upload-session start request with manifest hash, size, chunking suite, and operation id.
    let private buildStartParameters request uploadSessionId (plan: LocalPlanner.LocalFilePlan) =
        let parameters = StartManifestUploadSessionParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.FileContentHash <- plan.FileContentHash
        parameters.ExpectedSize <- plan.ExpectedSize
        parameters.ChunkingSuiteId <- plan.ChunkingSuiteId
        parameters.SamplingPolicySnapshot <- "sdk-no-global-dedupe-v1"
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-start"
        parameters

    /// Builds the key-chunk discovery request used to find reusable ContentBlocks.
    let private buildDiscoveryParameters request keyChunkAddresses =
        let parameters = DiscoverContentBlocksParameters()
        setStorageParameters request parameters |> ignore
        parameters.KeyChunkAddresses <- keyChunkAddresses
        parameters

    /// Builds the positive-candidate dedupe discovery request with reusable range hints.
    let private buildIssueDiscoveryParameters request uploadSessionId operationIndex expiresAt minimumReuseRunLength keyChunkAddresses hints =
        let parameters = IssueDedupeDiscoveryParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-discovery-{operationIndex}"
        parameters.ExpiresAt <- expiresAt
        parameters.MinimumReuseRunLength <- minimumReuseRunLength
        parameters.KeyChunkAddresses <- keyChunkAddresses
        parameters.Hints <- hints
        parameters

    /// Builds the request that claims server-accepted reusable ContentBlock ranges for the upload session.
    let private buildClaimReuseRangesParameters request uploadSessionId operationIndex discoveryOperationId hints =
        let parameters = ClaimReuseRangesParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-claim-{operationIndex}"
        parameters.DiscoveryOperationId <- discoveryOperationId
        parameters.Hints <- hints
        parameters

    /// Builds the request that reserves a missing ContentBlock payload before direct object-storage upload.
    let private buildRegisterParameters request uploadSessionId operationIndex (block: ContentBlockFormat.EncodedContentBlock) logicalOffset logicalLength =
        let parameters = RegisterContentBlockUploadParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-register-{operationIndex}"
        parameters.ContentBlockAddress <- block.Address
        parameters.LogicalOffset <- logicalOffset
        parameters.LogicalLength <- logicalLength
        parameters.ExpectedPayloadLength <- int64 block.Payload.Length
        parameters

    /// Builds the request for a SAS-backed ContentBlock upload URI.
    let private buildUploadUriParameters request uploadSessionId contentBlockAddress =
        let parameters = GetContentBlockUploadUriParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.ContentBlockAddress <- contentBlockAddress
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters

    /// Send only the address and placement. Grace reads and verifies the payload from staged storage.
    let private buildConfirmParameters request uploadSessionId operationIndex contentBlockAddress placement =
        let parameters = ConfirmContentBlockUploadParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-confirm-{operationIndex}"
        parameters.ContentBlockAddress <- contentBlockAddress
        parameters.StoragePlacement <- placement
        parameters

    /// Builds the request that finalizes the upload session with the completed file manifest.
    let private buildFinalizeParameters request uploadSessionId manifest =
        let parameters = FinalizeManifestUploadParameters()
        setStorageParameters request parameters |> ignore
        parameters.UploadSessionId <- uploadSessionId
        parameters.AuthorizedScope <- request.AuthorizedScope
        parameters.OperationId <- $"manifest-upload-{uploadSessionId:N}-finalize"
        parameters.Manifest <- manifest
        parameters

    /// Produces the returned FileVersion that points at the finalized manifest instead of whole-file bytes.
    let private manifestFileVersion (fileVersion: FileVersion) (manifest: FileManifest) =
        let manifestVersion =
            FileVersion.CreateWithHashes
                fileVersion.RelativePath
                fileVersion.Sha256Hash
                (Blake3Hash $"{manifest.FileContentHash}")
                fileVersion.BlobUri
                fileVersion.IsBinary
                fileVersion.Size

        manifestVersion.CreatedAt <- fileVersion.CreatedAt
        manifestVersion.ContentReference <- FileContentReference.FileManifest manifest
        manifestVersion

    /// Hashes a storage-pool and chunk-address pair into the protected dedupe index address format.
    let private protectedChunkAddress storagePoolId chunkAddress =
        let preimage = $"grace.dedupe-index.v1.protected-window\n{storagePoolId}\n{chunkAddress}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        $"protected-sha256:{Convert.ToHexString(hash).ToLowerInvariant()}"

    /// Checks whether a discovery candidate proves reuse for one planned ContentBlock.
    let private candidateMatchesBlock (block: LocalPlanner.ContentBlockPlan) (candidate: ContentBlockDiscoveryCandidate) =
        candidate.ContentBlockAddress = block.Address
        && block.ChunkAddresses
           |> Array.exists (fun chunkAddress ->
               candidate.ProtectedChunkAddresses
               |> Array.exists (fun protectedAddress -> protectedAddress = protectedChunkAddress candidate.StoragePoolId chunkAddress))

    /// Selects dedupe reuse hints from discovery candidates that meet the policy run-length threshold, leaving out blocks an
    /// earlier batch claimed, because the server rejects a claim that repeats a claimed range.
    let private reusableHints
        (plan: LocalPlanner.LocalFilePlan)
        (coveredBlockAddresses: HashSet<ContentBlockAddress>)
        (discovery: DiscoverContentBlocksResult)
        =
        if isNull discovery.CandidateContentBlocks
           || isNull (box discovery.Policy)
           || discovery.Policy.PositiveCandidatesEnabled |> not then
            Array.empty
        else
            let minimumRunLength = discovery.Policy.MinimumAcceptedReuseRunLength
            let hints = ResizeArray<ContentBlockReuseRangeHint>()
            let claimedBlockAddresses = HashSet<ContentBlockAddress>(coveredBlockAddresses)
            let mutable candidateIndex = 0

            while candidateIndex < discovery.CandidateContentBlocks.Length do
                let candidate = discovery.CandidateContentBlocks[candidateIndex]

                if candidate.OrdinalCount >= minimumRunLength then
                    let matchingBlock =
                        plan.Blocks
                        |> Array.tryFind (fun block -> candidateMatchesBlock block candidate)

                    match matchingBlock with
                    | Some block when claimedBlockAddresses.Add block.Address -> hints.Add(DedupeIndex.toReuseRangeHint candidate)
                    | _ -> ()

                candidateIndex <- candidateIndex + 1

            hints.ToArray()

    let private addFullyClaimedBlockAddresses
        (plan: LocalPlanner.LocalFilePlan)
        (claimedBlockAddresses: HashSet<ContentBlockAddress>)
        (session: UploadSessionDto)
        =
        if
            not (isNull (box session))
            && not (isNull session.ClaimedReuseRanges)
        then
            let mutable claimedRangeIndex = 0

            while claimedRangeIndex < session.ClaimedReuseRanges.Length do
                let claimedRange = session.ClaimedReuseRanges[claimedRangeIndex]

                plan.Blocks
                |> Array.tryFind (fun block ->
                    block.Address = claimedRange.ContentBlockAddress
                    && block.Size = claimedRange.PhysicalLength)
                |> Option.iter (fun block -> claimedBlockAddresses.Add block.Address |> ignore)

                claimedRangeIndex <- claimedRangeIndex + 1

    /// Asks the server which planned blocks it already stores and claims them, adding each fully claimed block to
    /// `coveredBlockAddresses`. It asks with one chunk per block, in batches the server accepts. The session keeps only its
    /// latest discovery, so each batch is claimed before the next one is issued. A batch that fails claims nothing, and its
    /// blocks are uploaded.
    let private claimReusableBlocks
        (client: ManifestUploadClient)
        request
        (plan: LocalPlanner.LocalFilePlan)
        uploadSessionId
        (coveredBlockAddresses: HashSet<ContentBlockAddress>)
        =
        task {
            let batches =
                plan.Blocks
                |> Array.map (fun block -> block.KeyChunkAddress)
                |> Array.distinct
                |> Array.chunkBySize MaxDiscoveryKeyChunkAddresses

            for batchIndex in 0 .. batches.Length - 1 do
                let keyChunkAddresses = batches[batchIndex]

                match! client.DiscoverContentBlocks(buildDiscoveryParameters request keyChunkAddresses) with
                | Error _ -> ()
                | Ok discoveryResult ->
                    let reuseHints = reusableHints plan coveredBlockAddresses discoveryResult.ReturnValue

                    if reuseHints.Length > 0 then
                        let policy = discoveryResult.ReturnValue.Policy

                        let issueParameters =
                            buildIssueDiscoveryParameters
                                request
                                uploadSessionId
                                batchIndex
                                (getCurrentInstant()
                                    .Plus(Duration.FromSeconds(int64 policy.ResponseTtlSeconds)))
                                policy.MinimumAcceptedReuseRunLength
                                keyChunkAddresses
                                reuseHints

                        match! client.IssueDedupeDiscovery issueParameters with
                        | Error _ -> ()
                        | Ok _ ->
                            let claimParameters = buildClaimReuseRangesParameters request uploadSessionId batchIndex issueParameters.OperationId reuseHints

                            match! client.ClaimReuseRanges claimParameters with
                            | Ok claimResult -> addFullyClaimedBlockAddresses plan coveredBlockAddresses claimResult.ReturnValue.Session
                            | Error _ -> ()
        }

    /// Runs `send` for each item, up to `MaximumConcurrentBlocks` at once. After the first failure no further item starts.
    /// Items already started are awaited, because the server may be recording them. The first failure is then returned, or
    /// thrown again if it was an exception.
    let private sendConcurrently (items: 'T array) (send: 'T -> Task<GraceError option>) =
        task {
            let failures = ConcurrentQueue<Choice<GraceError, ExceptionDispatchInfo>>()
            let nextIndex = ref -1

            let stopAfter failure =
                failures.Enqueue failure

                Interlocked.Exchange(nextIndex, items.Length)
                |> ignore

            let sendUntilDone (_: int) =
                task {
                    let mutable index = Interlocked.Increment nextIndex

                    while index < items.Length do
                        try
                            match! send items[index] with
                            | None -> ()
                            | Some error -> stopAfter (Choice1Of2 error)
                        with
                        | ex -> stopAfter (Choice2Of2(ExceptionDispatchInfo.Capture ex))

                        index <- Interlocked.Increment nextIndex
                }

            let! _ = Task.WhenAll(Array.init (min MaximumConcurrentBlocks items.Length) sendUntilDone)

            match Seq.tryHead failures with
            | None -> return None
            | Some (Choice1Of2 error) -> return Some error
            | Some (Choice2Of2 thrown) ->
                thrown.Throw()
                return None
        }

    /// Uploads a local file through injected storage callbacks, reusing claimed blocks and uploading only missing payloads.
    let uploadFileWithClient (client: ManifestUploadClient) (request: ManifestUploadRequest) : Task<GraceResult<ManifestUploadResult>> =
        task {
            if isNull (box request.FileVersion) then
                return error request.CorrelationId "FileVersion is required for manifest upload."
            elif String.IsNullOrWhiteSpace request.LocalFilePath then
                return error request.CorrelationId "LocalFilePath is required for manifest upload."
            elif not (File.Exists request.LocalFilePath) then
                return error request.CorrelationId $"LocalFilePath does not exist: {request.LocalFilePath}."
            else
                let plan = LocalPlanner.analyzeFile request.PlannerOptions request.LocalFilePath

                match plan.ReferenceType, createManifest plan with
                | FileContentReferenceType.FileManifest, Some manifest ->
                    let encodedBlocks = ResizeArray<ContentBlockFormat.EncodedContentBlock>()
                    let encodedBlocksByAddress = Dictionary<ContentBlockAddress, ContentBlockFormat.EncodedContentBlock>()
                    let mutable encodeError = None

                    let mutable uploadPlanIndex = 0

                    while uploadPlanIndex < plan.ContentBlockUploads.Length do
                        match encodeBlock request.CorrelationId plan plan.ContentBlockUploads[uploadPlanIndex] with
                        | Ok encodedBlock ->
                            encodedBlocks.Add encodedBlock
                            encodedBlocksByAddress[encodedBlock.Address] <- encodedBlock
                        | Error error -> encodeError <- Some error

                        uploadPlanIndex <- uploadPlanIndex + 1

                    match encodeError with
                    | Some error -> return Error error
                    | None ->
                        let uploadSessionId = Guid.NewGuid()

                        match! client.StartSession(buildStartParameters request uploadSessionId plan) with
                        | Error error -> return Error error
                        | Ok startResult ->
                            let started = startResult.ReturnValue.Session
                            let manifest = { manifest with StoragePoolId = started.StoragePoolId }
                            let coveredBlockAddresses = HashSet<ContentBlockAddress>()

                            do! claimReusableBlocks client request plan uploadSessionId coveredBlockAddresses

                            let confirmations = ConcurrentQueue<ConfirmedBlockUpload array>()

                            /// Records where one block of the manifest goes and what its payload length must be.
                            let register (block: LocalPlanner.ContentBlockPlan) =
                                task {
                                    match encodedBlocksByAddress.TryGetValue block.Address with
                                    | false, _ ->
                                        return
                                            Some(
                                                GraceError.Create
                                                    $"Missing encoded ContentBlock payload for manifest block {block.Address}."
                                                    request.CorrelationId
                                            )
                                    | true, encodedBlock ->
                                        match!
                                            client.RegisterBlockUpload
                                                (buildRegisterParameters request uploadSessionId block.BlockIndex encodedBlock block.Offset block.Size)
                                            with
                                        | Error error -> return Some error
                                        | Ok registered ->
                                            // Library supplies the prepared session at Start, distinct from this attempt's generated ID.
                                            let session = registered.ReturnValue.Session

                                            if
                                                not (isNull (box session))
                                                && session.UploadSessionId = started.UploadSessionId
                                                && session.RepositoryId = started.RepositoryId
                                                && session.StoragePoolId = started.StoragePoolId
                                                && session.AuthorizedScope = started.AuthorizedScope
                                                && not (isNull session.ConfirmedBlockUploads)
                                            then
                                                confirmations.Enqueue session.ConfirmedBlockUploads

                                            return None
                                }

                            /// Sends one payload to object storage and asks the server to verify and record it.
                            let upload (index, encodedBlock: ContentBlockFormat.EncodedContentBlock) =
                                task {
                                    match!
                                        client.UploadContentBlock (buildUploadUriParameters request uploadSessionId encodedBlock.Address) encodedBlock.Payload
                                        with
                                    | Error error -> return Some error
                                    | Ok placementResult ->
                                        match!
                                            client.ConfirmBlockUploaded
                                                (buildConfirmParameters request uploadSessionId index encodedBlock.Address placementResult.ReturnValue)
                                            with
                                        | Error error -> return Some error
                                        | Ok _ -> return None
                                }

                            let blocksToRegister =
                                plan.Blocks
                                |> Array.filter (fun block -> not (coveredBlockAddresses.Contains block.Address))

                            match! sendConcurrently blocksToRegister register with
                            | Some error -> return Error error
                            | None ->
                                // Registration returns a full snapshot. Keep every logical intent, then skip confirmed payloads once per address.
                                for block in Seq.collect id confirmations do
                                    match encodedBlocksByAddress.TryGetValue block.ContentBlockAddress with
                                    | true, encoded when encoded.Payload.LongLength = block.PayloadLength ->
                                        coveredBlockAddresses.Add block.ContentBlockAddress
                                        |> ignore
                                    | _ -> ()

                                let blocksToUpload =
                                    encodedBlocks.ToArray()
                                    |> Array.indexed
                                    |> Array.filter (fun (_, encodedBlock) -> not (coveredBlockAddresses.Contains encodedBlock.Address))

                                match! sendConcurrently blocksToUpload upload with
                                | Some error -> return Error error
                                | None ->
                                    match! client.FinalizeManifest(buildFinalizeParameters request uploadSessionId manifest) with
                                    | Error error -> return Error error
                                    | Ok _ ->
                                        return
                                            Ok(
                                                GraceReturnValue.Create
                                                    {
                                                        FileVersion = manifestFileVersion request.FileVersion manifest
                                                        Manifest = Some manifest
                                                        UploadSessionId = Some uploadSessionId
                                                        UploadedBlockCount = blocksToUpload.Length
                                                        UsedManifestUpload = true
                                                    }
                                                    request.CorrelationId
                                            )
                | _ ->
                    return
                        Ok(
                            GraceReturnValue.Create
                                {
                                    FileVersion = request.FileVersion
                                    Manifest = None
                                    UploadSessionId = None
                                    UploadedBlockCount = 0
                                    UsedManifestUpload = false
                                }
                                request.CorrelationId
                        )
        }

    let serverClient =
        {
            StartSession = Storage.StartManifestUploadSession
            DiscoverContentBlocks = Storage.DiscoverContentBlocks
            IssueDedupeDiscovery = Storage.IssueDedupeDiscovery
            ClaimReuseRanges = Storage.ClaimReuseRanges
            RegisterBlockUpload = Storage.RegisterContentBlockUpload
            UploadContentBlock =
                fun parameters payload ->
                    task {
                        match! Storage.GetContentBlockUploadUri parameters with
                        | Error error -> return Error error
                        | Ok uri ->
                            match Uri.TryCreate(uri.ReturnValue, UriKind.Absolute) with
                            | false, _ ->
                                return
                                    Error(
                                        GraceError.Create
                                            $"Failed to get a valid ContentBlock upload URI for {parameters.ContentBlockAddress}."
                                            parameters.CorrelationId
                                    )
                            | true, uploadUri ->
                                return! Storage.SaveContentBlockToObjectStorage parameters.ContentBlockAddress payload uploadUri parameters.CorrelationId
                    }
            ConfirmBlockUploaded = Storage.ConfirmContentBlockUpload
            FinalizeManifest = Storage.FinalizeManifestUpload
        }

    /// Uploads a local file with the default server-backed manifest upload client.
    let uploadFile request = uploadFileWithClient serverClient request
