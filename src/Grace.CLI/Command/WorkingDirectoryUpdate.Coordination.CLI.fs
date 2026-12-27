namespace Grace.CLI.Command

open Grace.CLI
open Grace.Shared.Client
open Grace.Shared.Client.Configuration
open Grace.Shared.Constants
open Grace.Types.Common
open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module WorkingDirectoryUpdate = WorkingDirectoryUpdateContracts

/// Owns branch-independent leases and marker evidence for one repository and local working root.
module internal WorkingDirectoryUpdateCoordination =
    let private markerSchemaVersion = 1
    let private retryDelay = TimeSpan.FromMilliseconds(25.0)
    let private leaseFileName = "working-directory-update.lease"
    let private markerFileName = "working-directory-update.marker.json"
    let private sidecarFileName = "working-directory-update.sidecar.json"
    let private jsonOptions = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    /// Represents the immutable repository and normalized-local-root tuple used to serialize one update location.
    type Scope = private Scope of repositoryId: Guid * rootScope: string * directory: string

    /// Holds the exclusive OS file handle that protects one coordination scope.
    type Lease internal (stream: FileStream) =
        interface IDisposable with
            member _.Dispose() = stream.Dispose()

    /// Names every persisted marker disposition that decides whether an update may plan, adopt, or must preserve evidence.
    type MarkerInspection =
        | Missing
        | ExactMatch
        | DifferentOperation
        | MalformedOrUnsupported
        | Unreadable

    /// Names the exact cleanup result so callers never mistake foreign or damaged evidence for successful removal.
    type MarkerCleanup =
        | NoMarker
        | ExactMatchCleaned
        | DifferentOperationEvidence
        | MalformedOrUnsupportedEvidence
        | UnreadableEvidence
        | ExactCleanupFailed

    /// Holds one versioned marker record written only while its scope lease is held.
    type internal MarkerDocument =
        {
            SchemaVersion: int
            AttemptToken: string
            CallerKind: string
            OperationId: string
            RepositoryId: string
            BranchId: string
            Target: string
            LocalRootScope: string
            StartedUtc: string
            ProcessId: int
        }

    /// Carries the exact logical facts from one structurally valid marker without granting mutation ownership.
    type internal MarkerEvidence = { AttemptToken: string; CallerKind: string; OperationId: string; Target: string }

    /// Holds the derived completion evidence later consumers may use after marker cleanup.
    type private SidecarDocument = { SchemaVersion: int; OperationId: string; CompletedUtc: string }

    /// Extracts the repository identifier from a private scope before marker parsing validates persisted facts.
    let private scopeRepositoryId (Scope (repositoryId, _, _)) = repositoryId

    /// Extracts the lower-case root hash from a private scope before marker parsing validates persisted facts.
    let private scopeValue (Scope (_, rootScope, _)) = rootScope

    /// Converts private caller-kind tags to the stable marker vocabulary.
    let internal callerKindText =
        function
        | WorkingDirectoryUpdate.CallerKind.Watch -> "watch"
        | WorkingDirectoryUpdate.CallerKind.Branch -> "branch"
        | WorkingDirectoryUpdate.CallerKind.Connect -> "connect"

    /// Checks that a persisted caller-kind tag is one of the Product V1 operations.
    let private isKnownCallerKind =
        function
        | "watch"
        | "branch"
        | "connect" -> true
        | _ -> false

    /// Reads one required JSON string property without accepting an omitted or non-string value.
    let private requiredString (root: JsonElement) (name: string) =
        let mutable property = Unchecked.defaultof<JsonElement>

        if
            root.TryGetProperty(name, &property)
            && property.ValueKind = JsonValueKind.String
        then
            let value = property.GetString()

            if String.IsNullOrWhiteSpace(value) then None else Some value
        else
            None

    /// Requires a current Product V1 attempt token rather than a PID-derived identifier.
    let private isAttemptToken (value: string) =
        match Guid.TryParseExact(value, "N") with
        | true, _ -> true
        | _ -> false

    /// Requires the complete lower-case SHA-256 operation vocabulary defined by the update contracts.
    let private isOperationId (value: string) =
        value.StartsWith("sha256:", StringComparison.Ordinal)
        && Sha256FullHashRegex.IsMatch(value.Substring("sha256:".Length))

    /// Reads the saved root ID only after checking the complete marker encoding and scope.
    let private tryTargetRoot (repositoryId: string) (branchId: string) (target: string) =
        let lines = target.Split('\n', StringSplitOptions.None)

        /// Decodes one named canonical target field only when its Base64 spelling round-trips exactly.
        let tryDecode index name =
            let prefix = name + ":"

            if
                index >= lines.Length
                || not
                    (
                        lines[index]
                            .StartsWith(prefix, StringComparison.Ordinal)
                    )
            then
                None
            else
                try
                    let encoded = lines[ index ].Substring(prefix.Length)
                    let value = Encoding.UTF8.GetString(Convert.FromBase64String(encoded))

                    if lines[index] = prefix
                                      + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) then
                        Some value
                    else
                        None
                with
                | :? FormatException -> None

        if lines.Length <> 7
           || lines[0]
              <> "grace.working-directory-update.target.v1"
           || lines[6] <> String.Empty then
            None
        else
            match tryDecode 1 "repository", tryDecode 2 "branch", tryDecode 3 "root-directory-version", tryDecode 4 "sha256", tryDecode 5 "blake3" with
            | Some targetRepositoryId, Some targetBranchId, Some rootDirectoryVersionId, Some sha256Hash, Some blake3Hash ->
                match Guid.TryParseExact(targetRepositoryId, "N"), Guid.TryParseExact(targetBranchId, "N"), Guid.TryParseExact(rootDirectoryVersionId, "N") with
                | (true, parsedRepositoryId), (true, parsedBranchId), (true, parsedRootDirectoryVersionId) when
                    parsedRepositoryId <> Guid.Empty
                    && parsedBranchId <> Guid.Empty
                    && parsedRootDirectoryVersionId <> Guid.Empty
                    && targetRepositoryId = repositoryId
                    && targetBranchId = branchId
                    && Sha256FullHashRegex.IsMatch(sha256Hash)
                    && Blake3FullHashRegex.IsMatch(blake3Hash)
                    ->
                    Some parsedRootDirectoryVersionId
                | _ -> None
            | _ -> None

    /// Parses a marker only when every schema field and scope fact is complete and known.
    let private tryReadMarkerDocument (scope: Scope) (content: string) =
        try
            use document = JsonDocument.Parse(content)
            let root = document.RootElement

            let expectedNames =
                Set.ofList [ "schemaVersion"
                             "attemptToken"
                             "callerKind"
                             "operationId"
                             "repositoryId"
                             "branchId"
                             "target"
                             "localRootScope"
                             "startedUtc"
                             "processId" ]

            let actualNames =
                root.EnumerateObject()
                |> Seq.map (fun property -> property.Name)
                |> Set.ofSeq

            let mutable schemaElement = Unchecked.defaultof<JsonElement>
            let mutable processElement = Unchecked.defaultof<JsonElement>
            let mutable schemaVersion = 0
            let mutable processId = 0

            let validNumbers =
                root.TryGetProperty("schemaVersion", &schemaElement)
                && root.TryGetProperty("processId", &processElement)
                && schemaElement.TryGetInt32(&schemaVersion)
                && processElement.TryGetInt32(&processId)

            match requiredString root "attemptToken",
                  requiredString root "callerKind",
                  requiredString root "operationId",
                  requiredString root "repositoryId",
                  requiredString root "branchId",
                  requiredString root "target",
                  requiredString root "localRootScope",
                  requiredString root "startedUtc"
                with
            | Some attemptToken, Some callerKind, Some operationId, Some repositoryId, Some branchId, Some target, Some localRootScope, Some startedUtc when
                root.ValueKind = JsonValueKind.Object
                && actualNames = expectedNames
                && validNumbers
                && schemaVersion = markerSchemaVersion
                && processId > 0
                && isAttemptToken attemptToken
                && isKnownCallerKind callerKind
                && isOperationId operationId
                ->
                match Guid.TryParseExact(repositoryId, "N"),
                      Guid.TryParseExact(branchId, "N"),
                      tryTargetRoot repositoryId branchId target,
                      DateTimeOffset.TryParse(startedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    with
                | (true, markerRepositoryId), (true, markerBranchId), Some rootId, (true, _) when
                    markerRepositoryId <> Guid.Empty
                    && markerBranchId <> Guid.Empty
                    && markerRepositoryId = scopeRepositoryId scope
                    && localRootScope = scopeValue scope
                    ->
                    Ok(
                        {
                            SchemaVersion = schemaVersion
                            AttemptToken = attemptToken
                            CallerKind = callerKind
                            OperationId = operationId
                            RepositoryId = repositoryId
                            BranchId = branchId
                            Target = target
                            LocalRootScope = localRootScope
                            StartedUtc = startedUtc
                            ProcessId = processId
                        },
                        rootId
                    )
                | _ -> Error "Marker repository, branch, timestamp, or scope is not valid for this update."
            | _ -> Error "Marker does not match the supported Working Directory Update schema."
        with
        | :? JsonException
        | :? FormatException
        | :? InvalidOperationException -> Error "Marker is malformed."

    /// Supplies construction and path access for a stable repository/local-root coordination scope.
    module Scope =
        /// Creates a scope from a repository ID and normalized absolute local root, excluding selected branch identity.
        let create repositoryId localRoot =
            if repositoryId = Guid.Empty then
                Error "Working Directory Update coordination requires a repository id."
            else
                WorkingDirectoryUpdate.LocalRootScope.create localRoot
                |> Result.map (fun localRootScope ->
                    let rootScope = WorkingDirectoryUpdate.LocalRootScope.value localRootScope
                    Scope(repositoryId, rootScope, Services.workingDirectoryUpdateTempDirectory repositoryId rootScope))

        /// Returns the lower-case SHA-256 local-root component of a scope.
        let value (scope: Scope) = scopeValue scope

        /// Returns the repository component of a scope.
        let repositoryId (scope: Scope) = scopeRepositoryId scope

        /// Returns the directory that contains this scope's lease, marker, and sidecar files.
        let directory (Scope (_, _, directory)) = directory

        /// Returns the exclusive lease file path for this stable scope.
        let leasePath (scope: Scope) = Path.Combine(directory scope, leaseFileName)

        /// Returns the owned marker file path for this stable scope.
        let markerPath (scope: Scope) = Path.Combine(directory scope, markerFileName)

        /// Returns the derived completion-sidecar path for this stable scope.
        let sidecarPath (scope: Scope) = Path.Combine(directory scope, sidecarFileName)

    /// Supplies cancellable exclusive-handle acquisition for a coordination scope.
    module Lease =
        /// Waits for one real exclusive handle on the named lease file while respecting cancellation between contention retries.
        let private acquireFile (leasePath: string) (cancellationToken: CancellationToken) =
            task {
                Directory.CreateDirectory(Path.GetDirectoryName leasePath)
                |> ignore

                let mutable lease = None

                while Option.isNone lease do
                    cancellationToken.ThrowIfCancellationRequested()

                    try
                        lease <- Some(new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    with
                    | :? IOException -> do! Task.Delay(retryDelay, cancellationToken)

                return new Lease(Option.get lease)
            }

        /// Waits for the lease that serializes working-directory updates for one repository and local root.
        let acquire (scope: Scope) cancellationToken = acquireFile (Scope.leasePath scope) cancellationToken

        /// Returns the path of the lease shared by every Connect in one local root. It is in the user's Grace directory because
        /// processes can have different temporary directories, and a refused Connect must leave the working directory unchanged.
        let connectPath localRoot =
            match WorkingDirectoryUpdate.LocalRootScope.create localRoot with
            | Error error -> invalidOp error
            | Ok localRootScope ->
                Path.Combine(UserConfiguration.getUserGraceDirectory (), "connect", $"{WorkingDirectoryUpdate.LocalRootScope.value localRootScope}.lease")

        /// Waits for the lease that serializes every Connect in one local root, whichever repository each one selects.
        /// Connect takes it before the update lease, and nothing takes them in the other order.
        let acquireConnect localRoot cancellationToken = acquireFile (connectPath localRoot) cancellationToken

        /// Reports whether a running process holds this scope's lease, without creating the lease file.
        let isHeld (scope: Scope) =
            try
                use _ = new FileStream(Scope.leasePath scope, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                false
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> false
            | :? IOException -> true

        /// Releases the held operating-system handle without deleting durable coordination evidence.
        let dispose (lease: Lease) = (lease :> IDisposable).Dispose()

        /// Serialize working-tree capture and publication of a Rebase plan across processes.
        let acquireWorkingTree () =
            let config = Current()

            let scope =
                Scope.create config.RepositoryId config.RootDirectory
                |> Result.defaultWith invalidOp

            acquire scope CancellationToken.None

        /// A stopped Rebase releases its handle but leaves its unfinished Save in SQLite.
        let tryAcquireCapture () =
            task {
                let! lease = acquireWorkingTree ()
                let mutable handedOff = false

                try
                    if LocalStateDb.rebaseSavePending (Current().GraceStatusFile) then
                        return None
                    else
                        handedOff <- true
                        return Some lease
                finally
                    if not handedOff then dispose lease
            }

        /// Explain why a command cannot create a new Save yet.
        let captureError correlationId =
            GraceError.Create "Rebase has not finished saving the merged files. Retry Rebase before saving other changes." correlationId

        /// Keep the configured working copy available for Rebase until its merged Save succeeds.
        let selectionMessage = "Retry Rebase to save the merged files before changing the working copy configuration."

        /// Attach the refusing command's correlation ID.
        let selectionError correlationId = GraceError.Create selectionMessage correlationId

        /// Serialize a switching Create with Rebase from before the server write through local selection.
        let admitCreate switches correlationId validation =
            task {
                if Result.isError validation
                   || not switches
                   || (Current()).RepositoryId = Guid.Empty then
                    return (null: IDisposable), validation
                else
                    match! tryAcquireCapture () with
                    | None -> return null, Error(selectionError correlationId)
                    | Some lease -> return (lease :> IDisposable), validation
            }

        /// Hold the lease from before the first scan through the Save and its local status write.
        let withCapture correlationId (work: unit -> Task<Result<'a, GraceError>>) =
            task {
                match! tryAcquireCapture () with
                | None -> return Error(captureError correlationId)
                | Some lease ->
                    use _capture = lease
                    return! work ()
            }

    /// Supplies versioned marker serialization, inspection, and exact-token cleanup.
    module Marker =
        /// Before capturing working files, distinguish a missing marker from an unreadable or invalid one.
        let readForCapture scope =
            try
                File.ReadAllText(Scope.markerPath scope)
                |> tryReadMarkerDocument scope
                |> Result.defaultWith invalidOp
                |> Some
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> None

        /// Reads exact logical evidence only from a current, structurally valid marker in this scope.
        let readEvidence scope =
            task {
                let path = Scope.markerPath scope

                if not (File.Exists(path)) then
                    return None
                else
                    try
                        match tryReadMarkerDocument scope (File.ReadAllText(path)) with
                        | Ok (marker, _) ->
                            return
                                Some
                                    {
                                        AttemptToken = marker.AttemptToken
                                        CallerKind = marker.CallerKind
                                        OperationId = marker.OperationId
                                        Target = marker.Target
                                    }
                        | Error _ -> return None
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> return None
            }

        /// Creates an owned marker only when its target, operation, and repository facts bind to the same scope.
        let create scope attemptToken target operation =
            if WorkingDirectoryUpdate.Target.repositoryId target
               <> Scope.repositoryId scope then
                Error "Working Directory Update marker repository does not match its local-root scope."
            elif not (WorkingDirectoryUpdate.Operation.matchesTarget target operation) then
                Error "Working Directory Update marker operation does not match its target."
            else
                Ok
                    {
                        SchemaVersion = markerSchemaVersion
                        AttemptToken = WorkingDirectoryUpdate.AttemptToken.value attemptToken
                        CallerKind =
                            WorkingDirectoryUpdate.Operation.callerKind operation
                            |> callerKindText
                        OperationId = WorkingDirectoryUpdate.Operation.value operation
                        RepositoryId =
                            Scope.repositoryId scope
                            |> fun value -> value.ToString("N")
                        BranchId =
                            WorkingDirectoryUpdate.Target.branchId target
                            |> fun value -> value.ToString("N")
                        Target = WorkingDirectoryUpdate.Target.canonical target
                        LocalRootScope = Scope.value scope
                        StartedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                        ProcessId = Environment.ProcessId
                    }

        /// Publishes a complete owned marker atomically while exposing the pre-publication boundary to focused tests.
        let internal writeWithBeforePublish (scope: Scope) (marker: MarkerDocument) (beforePublish: unit -> unit) =
            task {
                Directory.CreateDirectory(Scope.directory scope)
                |> ignore

                let serialized =
                    JsonSerializer.Serialize(
                        {|
                            schemaVersion = marker.SchemaVersion
                            attemptToken = marker.AttemptToken
                            callerKind = marker.CallerKind
                            operationId = marker.OperationId
                            repositoryId = marker.RepositoryId
                            branchId = marker.BranchId
                            target = marker.Target
                            localRootScope = marker.LocalRootScope
                            startedUtc = marker.StartedUtc
                            processId = marker.ProcessId
                        |},
                        jsonOptions
                    )

                let markerPath = Scope.markerPath scope
                let temporaryPath = markerPath + $".{Guid.NewGuid():N}.tmp"

                try
                    do
                        use stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        use writer = new StreamWriter(stream, UTF8Encoding(false))
                        writer.Write(serialized)
                        writer.Flush()
                        stream.Flush(flushToDisk = true)

                    beforePublish ()
                    File.Move(temporaryPath, markerPath, overwrite = true)
                finally
                    if File.Exists(temporaryPath) then File.Delete(temporaryPath)
            }

        /// Writes a complete owned marker after the caller holds the matching scope lease.
        let write (scope: Scope) (marker: MarkerDocument) = writeWithBeforePublish scope marker ignore

        /// Classifies every marker state so a caller can adopt only exact evidence and preserve all Doctor-required evidence.
        let inspect scope expectedTarget operation =
            task {
                if not (WorkingDirectoryUpdate.Operation.matchesTarget expectedTarget operation) then
                    return DifferentOperation
                else
                    let path = Scope.markerPath scope

                    if not (File.Exists(path)) then
                        return Missing
                    else
                        try
                            let content = File.ReadAllText(path)

                            match tryReadMarkerDocument scope content with
                            | Ok (marker, _) when
                                marker.OperationId = WorkingDirectoryUpdate.Operation.value operation
                                && marker.Target = WorkingDirectoryUpdate.Target.canonical expectedTarget
                                && marker.CallerKind = (WorkingDirectoryUpdate.Operation.callerKind operation
                                                        |> callerKindText)
                                ->
                                return ExactMatch
                            | Ok _ -> return DifferentOperation
                            | Error _ -> return MalformedOrUnsupported
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException -> return Unreadable
            }

        /// Removes a marker with an injected deletion action so portable focused proofs can force the exact cleanup-failure boundary.
        let tryRemoveOwnedWithDelete scope attemptToken deleteMarker =
            task {
                let path = Scope.markerPath scope

                if not (File.Exists(path)) then
                    return NoMarker
                else
                    try
                        let content = File.ReadAllText(path)

                        match tryReadMarkerDocument scope content with
                        | Ok (marker, _) when marker.AttemptToken = WorkingDirectoryUpdate.AttemptToken.value attemptToken ->
                            try
                                deleteMarker path
                                return ExactMatchCleaned
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException -> return ExactCleanupFailed
                        | Ok _ -> return DifferentOperationEvidence
                        | Error _ -> return MalformedOrUnsupportedEvidence
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> return UnreadableEvidence
            }

        /// Removes a marker only after its currently persisted token exactly matches this attempt and reports every refusal distinctly.
        let tryRemoveOwned scope attemptToken = tryRemoveOwnedWithDelete scope attemptToken File.Delete

        /// Removes a structurally valid marker only when its operation and target match committed terminal evidence.
        let tryRemoveTerminalEvidenceWithDelete scope operationId target deleteMarker =
            task {
                match! readEvidence scope with
                | Some evidence when
                    evidence.OperationId = operationId
                    && evidence.Target = target
                    ->
                    try
                        deleteMarker (Scope.markerPath scope)
                        return ExactMatchCleaned
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException -> return ExactCleanupFailed
                | Some _ -> return DifferentOperationEvidence
                | None when File.Exists(Scope.markerPath scope) -> return MalformedOrUnsupportedEvidence
                | None -> return NoMarker
            }

    /// Supplies derived sidecar access without changing or deleting marker evidence.
    module Sidecar =
        /// Reports whether the sidecar records completion of this exact operation. Missing or unreadable evidence records nothing.
        let records scope operationId =
            try
                use document = JsonDocument.Parse(File.ReadAllText(Scope.sidecarPath scope))
                requiredString document.RootElement "operationId" = Some operationId
            with
            | :? JsonException
            | :? InvalidOperationException
            | :? IOException
            | :? UnauthorizedAccessException -> false

        /// Writes the completed operation identity as derived local notification evidence for the held scope.
        let write (scope: Scope) operation =
            task {
                Directory.CreateDirectory(Scope.directory scope)
                |> ignore

                let sidecar: SidecarDocument =
                    {
                        SchemaVersion = markerSchemaVersion
                        OperationId = WorkingDirectoryUpdate.Operation.value operation
                        CompletedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                    }

                let serialized =
                    JsonSerializer.Serialize(
                        {| schemaVersion = sidecar.SchemaVersion; operationId = sidecar.OperationId; completedUtc = sidecar.CompletedUtc |},
                        jsonOptions
                    )

                File.WriteAllText(Scope.sidecarPath scope, serialized)
            }
