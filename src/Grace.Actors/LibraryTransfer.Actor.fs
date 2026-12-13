namespace Grace.Actors

open Grace.Shared
open Grace.Types.Common
open Grace.Types.Library
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.UploadSession
open NodaTime
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Maps accepted Library content onto the existing counter and manifest-workflow protocol.
module LibraryTransfer =

    /// Returns each unique block range in a completed manifest.
    let workflowRanges (manifest: FileManifest) =
        let seen = HashSet<ContentBlockAddress>()

        manifest.Blocks
        |> Seq.choose (fun block ->
            if seen.Add block.Address then
                Some { StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = block.Address }
            else
                None)
        |> Seq.toArray

    /// Builds the tracked counter identity shared by retry and acknowledgement.
    let counterOperationId operationId contentVersionId = $"library:{operationId:N}:content:{contentVersionId:N}"

    /// How long finished Library content stays consumable: counted from when its upload finished
    /// (UploadSessionDto.CompletedAt), not from when it was prepared, because first finalization is progress (#1276).
    let preparedContentWindow = Grace.Actors.Constants.UploadSessionInactivityWindow

    /// Names the test-only setting that makes one finished upload in each named repository in this server process see
    /// its window as passed, so a hosted test can expire an upload without waiting (#1145). Its value is a ';'-separated
    /// list of "repositoryId" (the first finished-upload check) or "repositoryId@n" (the nth check). The upload that
    /// check finds stays past its window for every later check, as it would once the clock passed it. It applies only
    /// while GRACE_TESTING is "1".
    [<Literal>]
    let ExpiredWindowRepositoryIdVariable = "GRACE_TEST_LIBRARY_UPLOAD_EXPIRED_REPOSITORY_ID"

    /// Returns, for each repository a hosted test named, the check that finds its window passed.
    let private expiredWindowChecks =
        lazy
            (if Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1" then
                 (Environment.GetEnvironmentVariable ExpiredWindowRepositoryIdVariable
                  |> Option.ofObj
                  |> Option.defaultValue String.Empty)
                     .Split(
                         ';',
                         StringSplitOptions.RemoveEmptyEntries
                         ||| StringSplitOptions.TrimEntries
                     )
                 |> Array.choose (fun entry ->
                     let repository, check =
                         match entry.Split('@') with
                         | [| repository; check |] -> repository, check
                         | _ -> entry, "1"

                     match Guid.TryParse repository, Int32.TryParse check with
                     | (true, repositoryId), (true, check) when check > 0 -> Some(repositoryId, check)
                     | _ -> None)
                 |> Map.ofArray
             else
                 Map.empty)

    /// Counts the finished-upload checks seen so far in each named repository.
    let private expiredWindowCounts = System.Collections.Concurrent.ConcurrentDictionary<Guid, int>()

    /// The uploads a named check found past their window.
    let private expiredWindowUploads = System.Collections.Concurrent.ConcurrentDictionary<UploadSessionId, unit>()

    /// The instant a finished upload in this repository is checked against: the clock, or, for the upload a hosted test's
    /// named check found in this repository, one window later, so that upload finds its window passed and others don't.
    let uploadCheckInstant (repositoryId: Guid) (uploadSessionId: UploadSessionId) =
        let now = SystemClock.Instance.GetCurrentInstant()

        match expiredWindowChecks.Value.TryFind repositoryId with
        | Some _ when expiredWindowUploads.ContainsKey uploadSessionId -> now + preparedContentWindow
        | Some expiredCheck when expiredWindowCounts.AddOrUpdate(repositoryId, 1, (fun _ count -> count + 1)) = expiredCheck ->
            expiredWindowUploads.TryAdd(uploadSessionId, ())
            |> ignore

            now + preparedContentWindow
        | _ -> now

    /// The upload session a Library operation's prepare derives (Library.Server.fs PrepareContent), so each operation
    /// has its own.
    let preparedUploadSessionId repositoryId operationId = LibraryDecision.deterministicGuid repositoryId operationId "upload-session"

    /// Whether a finished upload's window has passed at `now`.
    let windowPassed (now: Instant) (upload: UploadSessionDto) =
        let completedAt =
            upload.CompletedAt
            |> Option.defaultWith (fun () -> invalidOp "A completed upload session has no CompletedAt.")

        completedAt + preparedContentWindow <= now

    /// Checks the operation and principal before reporting inactivity expiry or consuming a completed upload. Cleanup's
    /// PhysicalStateDeleted leaves the session StateDeleted, with its identity but without its Library binding or
    /// manifest; a submit that finds this operation's session there is preparedContentExpired, not an exception (#1145).
    let validatePreparedUpload (now: Instant) repositoryId operationId principalId (upload: UploadSessionDto) =
        if upload.LifecycleState = UploadSessionLifecycleState.StateDeleted then
            // Cleanup removed the binding, so the session's derived identity is what ties it to this operation. Another
            // operation's cleaned-up session must not leave an expiry receipt under this one.
            if upload.RepositoryId <> repositoryId
               || upload.UploadSessionId
                  <> preparedUploadSessionId repositoryId operationId then
                invalidOp "The completed upload does not match this Library operation."

            Error RejectionReason.PreparedContentExpired
        else
            let binding =
                upload.LibraryPreparation
                |> Option.defaultWith (fun () -> invalidOp "The upload session has no Library binding.")

            if upload.RepositoryId <> repositoryId
               || binding.OperationId <> operationId
               || binding.PrincipalId <> principalId then
                invalidOp "The completed upload does not match this Library operation."

            match upload.LifecycleState with
            | UploadSessionLifecycleState.Expired ->
                if upload.UploadSessionId
                   <> preparedUploadSessionId repositoryId operationId then
                    invalidOp "The expired upload does not match this Library operation."

                Error RejectionReason.PreparedContentExpired
            | UploadSessionLifecycleState.Finalized
            | UploadSessionLifecycleState.RetentionPending ->
                let manifest =
                    upload.FinalizedManifest
                    |> Option.defaultWith (fun () -> invalidOp "The upload session has no completed manifest.")

                if manifest.FileContentHash <> upload.FileContentHash then
                    invalidOp "The completed upload does not match this Library operation."
                elif windowPassed now upload then
                    Error RejectionReason.PreparedContentExpired
                else
                    Ok(binding, manifest)
            | _ -> invalidOp "The completed upload does not match this Library operation."

    /// Reads a completed upload before observing the expiry clock used by the consuming Library decision.
    let readAndValidatePreparedUpload (readUpload: unit -> Task<UploadSessionDto>) (getCurrentInstant: unit -> Instant) repositoryId operationId principalId =
        task {
            let! upload = readUpload ()
            let now = getCurrentInstant ()
            return now, upload, validatePreparedUpload now repositoryId operationId principalId upload
        }

    /// Reports whether durable workflow state already proves the exact tracked Library contribution completed.
    let workflowCompletedForTrackedManifest repositoryId counterOperationId (manifest: FileManifest) ranges (workflow: ManifestContributionWorkflowDto) =
        workflow.RepositoryId = repositoryId
        && workflow.StoragePoolId = manifest.StoragePoolId
        && workflow.ManifestAddress = manifest.ManifestAddress
        && workflow.Direction = ManifestContributionDirection.Increment
        && workflow.StartOperationId = Some $"{counterOperationId}:fanout"
        && workflow.CounterRevision > 0L
        && workflow.Ranges = ranges
        && workflow.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
        && Array.isEmpty workflow.FailedRanges
        && workflow.CompletedRanges.Length = ranges.Length
        && (ranges
            |> Array.forall (fun expected ->
                workflow.CompletedRanges
                |> Array.exists (fun actual -> actual.Range = expected)))
