namespace Grace.CLI.Command

open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Storage
open Grace.Types
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.UploadSession
open System

/// Adapts the existing manifest uploader to the actual Library-prepared UploadSession.
module internal LibraryManifestUpload =

    /// Keep the completion identity even when the SDK generates a new attempt ID.
    let private completionId (operationId: Guid) = $"Library-finalize:{operationId:D}"

    /// Start returns the current snapshot. Only Finalize can verify or repair the stored manifest's block metadata.
    let private replayCompleted
        (transport: ManifestUpload.ManifestUploadClient)
        (configuration: GraceConfiguration)
        operationId
        (prepared: LibraryContentPreparationDto)
        correlationId
        =
        /// Use the same prepared session for both storage calls. This generic helper stays outside the task because a Debug build
        /// can't statically compile a task that defines one (FS3511).
        let scoped (parameters: #UploadSessionStorageParameters) =
            parameters.OwnerId <- string configuration.OwnerId
            parameters.OrganizationId <- string configuration.OrganizationId
            parameters.RepositoryId <- string configuration.RepositoryId
            parameters.UploadSessionId <- prepared.UploadSessionId
            parameters.AuthorizedScope <- prepared.AuthorizedScope
            parameters.CorrelationId <- correlationId
            parameters

        task {
            /// Reject a new operation, a changed binding, or a snapshot for other content.
            let verified expectedId (result: GraceResult<UploadSessionDecision>) =
                let decision =
                    (result
                     |> Result.defaultWith (fun error -> invalidOp error.Error))
                        .ReturnValue

                let session = decision.Session

                let bound =
                    session.LibraryPreparation
                    |> Option.exists (fun binding ->
                        binding.OperationId = operationId
                        && binding.ExpectedSha256 = prepared.Sha256Hash
                        && not (String.IsNullOrWhiteSpace binding.PrincipalId))

                if not decision.WasIdempotentReplay
                   || not decision.Events.IsEmpty
                   || decision.OperationId <> expectedId
                   || not bound
                   || session.UploadSessionId
                      <> prepared.UploadSessionId
                   || session.OwnerId <> configuration.OwnerId
                   || session.OrganizationId
                      <> configuration.OrganizationId
                   || session.RepositoryId <> configuration.RepositoryId
                   || session.StoragePoolId <> prepared.StoragePoolId
                   || session.AuthorizedScope
                      <> prepared.AuthorizedScope
                   || session.FileContentHash <> prepared.Blake3Hash
                   || session.ExpectedSize <> prepared.Size
                   || session.ChunkingSuiteId <> RabinChunking.SuiteName then
                    invalidOp "The Library upload replay does not match the preparation."

                session

            let startId = $"Library-prepare:{operationId:D}"

            let start =
                scoped (
                    StartManifestUploadSessionParameters(
                        OperationId = startId,
                        FileContentHash = prepared.Blake3Hash,
                        ExpectedSize = prepared.Size,
                        ChunkingSuiteId = RabinChunking.SuiteName
                    )
                )

            let! started = transport.StartSession start
            let session = verified startId started

            match session.LifecycleState, session.FinalizedManifest with
            | (UploadSessionLifecycleState.Started
              | UploadSessionLifecycleState.Discovering
              | UploadSessionLifecycleState.UploadingBlocks
              | UploadSessionLifecycleState.ClaimingRanges),
              None when
                session.CompletedAt.IsNone
                && session.FinalizedManifestAddress.IsNone
                ->
                return false
            | (UploadSessionLifecycleState.Finalized
              | UploadSessionLifecycleState.RetentionPending),
              Some manifest when
                session.CompletedAt.IsSome
                && session.FinalizedManifestAddress = Some manifest.ManifestAddress
                && manifest.StoragePoolId = prepared.StoragePoolId
                && manifest.Size = prepared.Size
                && manifest.FileContentHash = prepared.Blake3Hash
                && manifest.ChunkingSuiteId = session.ChunkingSuiteId
                && manifest.ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest
                ->
                let id = completionId operationId
                let! finished = transport.FinalizeManifest(scoped (FinalizeManifestUploadParameters(OperationId = id, Manifest = manifest)))
                let confirmed = verified id finished

                if (confirmed.LifecycleState
                    <> UploadSessionLifecycleState.Finalized
                    && confirmed.LifecycleState
                       <> UploadSessionLifecycleState.RetentionPending)
                   || confirmed.CompletedAt <> session.CompletedAt
                   || confirmed.LibraryPreparation
                      <> session.LibraryPreparation
                   || confirmed.FinalizedManifestAddress
                      <> session.FinalizedManifestAddress
                   || confirmed.FinalizedManifest <> Some manifest then
                    invalidOp "The Library completion replay does not match the stored manifest."

                return true
            | _ -> return invalidOp "The Library upload replay has no verifiable completion or active session."
        }

    /// Uses the server's typed session/scope/pool response while retaining the ordinary manifest upload pipeline.
    let uploadPrepared
        (transport: ManifestUpload.ManifestUploadClient)
        (retry: bool)
        (configuration: GraceConfiguration)
        operationId
        (prepared: LibraryContentPreparationDto)
        (normalizedPath: string)
        stagedPath
        correlationId
        =
        let sessionId = prepared.UploadSessionId

        let client: ManifestUpload.ManifestUploadClient =
            { transport with
                StartSession =
                    fun parameters ->
                        task {
                            let session =
                                { UploadSessionDto.Default with
                                    UploadSessionId = sessionId
                                    OwnerId = configuration.OwnerId
                                    OrganizationId = configuration.OrganizationId
                                    RepositoryId = configuration.RepositoryId
                                    StoragePoolId = prepared.StoragePoolId
                                    AuthorizedScope = RelativePath prepared.AuthorizedScope
                                    FileContentHash = FileContentHash prepared.Blake3Hash
                                    ExpectedSize = prepared.Size
                                    ChunkingSuiteId = parameters.ChunkingSuiteId
                                }

                            return
                                Ok(
                                    GraceReturnValue.Create
                                        {
                                            Session = session
                                            OperationId = $"Library-prepare:{operationId:D}"
                                            Events = []
                                            WasIdempotentReplay = true
                                            Message = "The Library upload session is already prepared."
                                        }
                                        correlationId
                                )
                        }
                IssueDedupeDiscovery =
                    fun parameters ->
                        parameters.UploadSessionId <- sessionId
                        transport.IssueDedupeDiscovery parameters
                ClaimReuseRanges =
                    fun parameters ->
                        parameters.UploadSessionId <- sessionId
                        transport.ClaimReuseRanges parameters
                RegisterBlockUpload =
                    fun parameters ->
                        parameters.UploadSessionId <- sessionId
                        transport.RegisterBlockUpload parameters
                UploadContentBlock =
                    fun parameters bytes ->
                        parameters.UploadSessionId <- sessionId
                        transport.UploadContentBlock parameters bytes
                ConfirmBlockUploaded =
                    fun parameters ->
                        parameters.UploadSessionId <- sessionId
                        transport.ConfirmBlockUploaded parameters
                FinalizeManifest =
                    fun parameters ->
                        parameters.UploadSessionId <- sessionId
                        parameters.OperationId <- completionId operationId
                        transport.FinalizeManifest parameters
            }

        let fileVersion =
            FileVersion.CreateWithHashes normalizedPath (Sha256Hash prepared.Sha256Hash) (Blake3Hash prepared.Blake3Hash) String.Empty true prepared.Size

        let request: ManifestUpload.ManifestUploadRequest =
            {
                OwnerId = configuration.OwnerId
                OwnerName = configuration.OwnerName
                OrganizationId = configuration.OrganizationId
                OrganizationName = configuration.OrganizationName
                RepositoryId = configuration.RepositoryId
                RepositoryName = configuration.RepositoryName
                BranchId = String.Empty
                AuthorizedScope = RelativePath prepared.AuthorizedScope
                FileVersion = fileVersion
                LocalFilePath = stagedPath
                CorrelationId = correlationId
                PlannerOptions =
                    { LocalPlanner.Options.Default with EligibilityPolicy = { LocalPlanner.Options.Default.EligibilityPolicy with ThresholdBytes = 1L } }
            }

        task {
            let! completed =
                if retry then
                    replayCompleted transport configuration operationId prepared correlationId
                else
                    System.Threading.Tasks.Task.FromResult false

            if not completed then
                let! result = ManifestUpload.uploadFileWithClient client request

                result
                |> Result.defaultWith (fun error -> invalidOp error.Error)
                |> ignore
        }
