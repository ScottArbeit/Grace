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
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// Plans manifest-backed file uploads, coordinates dedupe discovery, transfers missing blocks, and finalizes manifests.
/// Manifest-backed uploads are enabled by default for files that satisfy ManifestEligibilityPolicy. The flow plans
/// local ContentBlocks, uploads only new local blocks, confirms them, finalizes the manifest without reposting block
/// payload bytes, and returns FileVersion.ContentReference = FileManifest. Ineligible files still use the whole-file
/// compatibility path.
module ManifestUpload =
    [<Literal>]
    let OptInEnvironmentVariable = "GRACE_MANIFEST_UPLOADS"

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
    let private encodeBlock correlationId (uploadPlan: LocalPlanner.ContentBlockUploadPlan) =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = uploadPlan.Bytes } ] with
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
    let private buildDiscoveryParameters request (plan: LocalPlanner.LocalFilePlan) =
        let parameters = DiscoverContentBlocksParameters()
        setStorageParameters request parameters |> ignore

        parameters.KeyChunkAddresses <-
            plan.KeyChunks
            |> Array.map (fun keyChunk -> keyChunk.Address)
            |> Array.distinct
            |> Array.truncate MaxDiscoveryKeyChunkAddresses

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

    /// Selects dedupe reuse hints from discovery candidates that meet the policy run-length threshold.
    let private reusableHints (plan: LocalPlanner.LocalFilePlan) (discovery: DiscoverContentBlocksResult) =
        if isNull discovery.CandidateContentBlocks
           || isNull (box discovery.Policy)
           || discovery.Policy.PositiveCandidatesEnabled |> not then
            Array.empty
        else
            let minimumRunLength = discovery.Policy.MinimumAcceptedReuseRunLength
            let hints = ResizeArray<ContentBlockReuseRangeHint>()
            let claimedBlockAddresses = HashSet<ContentBlockAddress>()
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
                        match encodeBlock request.CorrelationId plan.ContentBlockUploads[uploadPlanIndex] with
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

                            let discoveryParameters = buildDiscoveryParameters request plan

                            match! client.DiscoverContentBlocks discoveryParameters with
                            | Ok discoveryResult when
                                not (isNull discoveryResult.ReturnValue.CandidateContentBlocks)
                                && discoveryResult.ReturnValue.CandidateContentBlocks.Length > 0
                                ->
                                let reuseHints = reusableHints plan discoveryResult.ReturnValue

                                if reuseHints.Length > 0 then
                                    let issueParameters =
                                        buildIssueDiscoveryParameters
                                            request
                                            uploadSessionId
                                            0
                                            (getCurrentInstant()
                                                .Plus(Duration.FromSeconds(int64 discoveryResult.ReturnValue.Policy.ResponseTtlSeconds)))
                                            discoveryResult.ReturnValue.Policy.MinimumAcceptedReuseRunLength
                                            discoveryParameters.KeyChunkAddresses
                                            reuseHints

                                    match! client.IssueDedupeDiscovery issueParameters with
                                    | Ok _ ->
                                        let claimParameters = buildClaimReuseRangesParameters request uploadSessionId 0 issueParameters.OperationId reuseHints

                                        match! client.ClaimReuseRanges claimParameters with
                                        | Ok claimResult -> addFullyClaimedBlockAddresses plan coveredBlockAddresses claimResult.ReturnValue.Session
                                        | Error _ -> ()
                                    | Error _ -> ()
                            | _ -> ()

                            let errors = ResizeArray<GraceError>()
                            let mutable confirmations = Array.empty<ConfirmedBlockUpload>
                            let mutable registerIndex = 0

                            while registerIndex < plan.Blocks.Length do
                                let logicalBlockPlan = plan.Blocks[registerIndex]

                                if coveredBlockAddresses.Contains logicalBlockPlan.Address then
                                    ()
                                else
                                    match encodedBlocksByAddress.TryGetValue logicalBlockPlan.Address with
                                    | false, _ ->
                                        errors.Add(
                                            GraceError.Create
                                                $"Missing encoded ContentBlock payload for manifest block {logicalBlockPlan.Address}."
                                                request.CorrelationId
                                        )
                                    | true, encodedBlock ->
                                        match!
                                            client.RegisterBlockUpload
                                                (
                                                    buildRegisterParameters
                                                        request
                                                        uploadSessionId
                                                        registerIndex
                                                        encodedBlock
                                                        logicalBlockPlan.Offset
                                                        logicalBlockPlan.Size
                                                )
                                            with
                                        | Error error -> errors.Add error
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
                                                confirmations <- session.ConfirmedBlockUploads

                                registerIndex <- registerIndex + 1

                            // Registration returns a full snapshot. Keep every logical intent, then skip confirmed payloads once per address.
                            for block in confirmations do
                                match encodedBlocksByAddress.TryGetValue block.ContentBlockAddress with
                                | true, encoded when encoded.Payload.LongLength = block.PayloadLength ->
                                    coveredBlockAddresses.Add block.ContentBlockAddress
                                    |> ignore
                                | _ -> ()

                            let mutable index = 0
                            let mutable uploadedBlockCount = 0

                            while index < encodedBlocks.Count do
                                let encodedBlock = encodedBlocks[index]

                                if coveredBlockAddresses.Contains encodedBlock.Address then
                                    ()
                                else
                                    match!
                                        client.UploadContentBlock (buildUploadUriParameters request uploadSessionId encodedBlock.Address) encodedBlock.Payload
                                        with
                                    | Error error -> errors.Add error
                                    | Ok placementResult ->
                                        match!
                                            client.ConfirmBlockUploaded
                                                (buildConfirmParameters request uploadSessionId index encodedBlock.Address placementResult.ReturnValue)
                                            with
                                        | Error error -> errors.Add error
                                        | Ok _ -> uploadedBlockCount <- uploadedBlockCount + 1

                                index <- index + 1

                            if errors.Count > 0 then
                                return Error errors[0]
                            else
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
                                                    UploadedBlockCount = uploadedBlockCount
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
