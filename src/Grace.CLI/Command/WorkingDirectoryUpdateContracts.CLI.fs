namespace Grace.CLI.Command

open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.Common
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

/// Defines the private immutable contracts that precede every Working Directory Update mutation stage.
module internal WorkingDirectoryUpdateContracts =
    /// Identifies the caller policy that owns progress after local content is proven.
    type CallerKind =
        | Watch
        | Branch
        | Connect

    /// Represents a complete immutable selected update target.
    type Target =
        private | Target of
            repositoryId: RepositoryId *
            branchId: BranchId *
            rootDirectoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            canonical: string

    /// Represents the path-derived Connect scope that separates local working roots.
    type LocalRootScope = private LocalRootScope of string

    /// States whether a Branch update may publish a selected Reference or must preserve the current branch identity.
    type BranchSelection =
        | Reference of ReferenceId
        | DirectoryVersion

    /// Preserves the accepted no-Save Branch baseline until the WDU transaction performs its fresh admission.
    type AcceptedBranchPhase = private { AcceptedStatus: GraceStatus; AcceptedRevision: int64; PreviousBranchId: BranchId; SealedIdentity: Guid }

    /// Represents one deterministic caller-specific logical update identity.
    type Operation = private Operation of callerKind: CallerKind * target: Target option * repositoryId: RepositoryId * branchId: BranchId * value: string

    /// Represents one random marker token that never participates in logical operation identity.
    type AttemptToken = private AttemptToken of string

    /// Names a declared directory or a dual-hashed file in a prepared-content manifest.
    type PreparedManifestEntry =
        | Directory of RelativePath
        | File of RelativePath * Sha256Hash * Blake3Hash

    /// Represents a structurally valid immutable prepared-content manifest.
    type PreparedManifest = private PreparedManifest of PreparedManifestEntry array * PreparedFile array

    /// Holds one canonical file declaration used during actual-byte validation.
    and private PreparedFile = { RelativePath: RelativePath; Sha256Hash: Sha256Hash; Blake3Hash: Blake3Hash }

    /// Supplies only declared uncompressed paths and readable bytes to preparation.
    type IPreparedContentReader =
        inherit IDisposable

        /// Lists all non-directory paths that can be opened by this reader.
        abstract member FilePaths: seq<string>

        /// Opens uncompressed bytes for a normalized manifest file path.
        abstract member OpenReadAsync: RelativePath * CancellationToken -> Task<Stream>

    /// Represents immutable bytes verified by the prepared manifest's BLAKE3 value for a future update engine.
    type PreparedContent = private PreparedContent of PreparedManifest * Dictionary<string, byte array> * disposed: bool ref

    /// Binds one selected target graph to the accepted Branch admission that prepared it.
    type ResolvedTargetGraph =
        private { SealedIdentity: Guid; Target: Target; TargetStatus: GraceStatus; ObjectMetadata: LocalDirectoryVersion array; Manifest: PreparedManifest }

    /// Holds validated update inputs without exposing a mutation plan, writer, or transaction callback.
    type Request = private Request of Target * Operation * PreparedContent * CorrelationId

    /// Holds the target and operation facts proven by a completed update attempt.
    type Receipt = private Receipt of Target * Operation * bytesChanged: bool

    /// Holds one classified reason for a rejected or incomplete update.
    type Failure = private Failure of string

    /// Names every accepted Working Directory Update terminal outcome.
    type Outcome =
        | Unchanged of Receipt
        | Updated of Receipt
        | Rejected of Failure
        | UpdateIncomplete of Failure
        | FinalizationIncomplete of Receipt * Failure

    /// Encodes one canonical text field without delimiter ambiguity.
    let private canonicalField name (value: string) = $"{name}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}\n"

    /// Renders a Guid in stable lower-case compact form.
    let private guidText (value: Guid) = value.ToString("N")

    /// Requires an identifier to be present before it enters an update tuple.
    let private requireId name (value: Guid) = if value = Guid.Empty then Error $"{name} must not be empty." else Ok value

    /// Requires a full lower-case SHA-256 value.
    let private requireSha256 (value: Sha256Hash) =
        if Grace.Shared.Constants.Sha256FullHashRegex.IsMatch(string value) then
            Ok value
        else
            Error "SHA-256 must be a complete lowercase hexadecimal hash."

    /// Requires a full lower-case BLAKE3 value.
    let private requireBlake3 (value: Blake3Hash) =
        if Grace.Shared.Constants.Blake3FullHashRegex.IsMatch(string value) then
            Ok value
        else
            Error "BLAKE3 must be a complete lowercase hexadecimal hash."

    /// Requires an exact opaque server cursor without trimming or rewriting it.
    let private requireCursor name (value: string) =
        if String.IsNullOrWhiteSpace(value) || value <> value.Trim() then
            Error $"{name} must be present and canonical."
        else
            Ok value

    /// Computes the canonical SHA-256 operation identity from the accepted tuple encoding.
    let private operationValue (canonical: string) =
        SHA256.HashData(Encoding.UTF8.GetBytes(canonical))
        |> Convert.ToHexString
        |> fun hash -> $"sha256:{hash.ToLowerInvariant()}"

    /// Identifies DOS device basenames that Windows reserves even when an extension follows.
    let private isReservedWindowsDeviceName (segment: string) =
        let extensionIndex = segment.IndexOf('.')

        let baseName =
            (if extensionIndex < 0 then segment else segment.Substring(0, extensionIndex))
            |> fun value -> value.ToUpperInvariant()

        baseName = "CON"
        || baseName = "PRN"
        || baseName = "AUX"
        || baseName = "NUL"
        || (baseName.Length = 4
            && (baseName.StartsWith("COM", StringComparison.Ordinal)
                || baseName.StartsWith("LPT", StringComparison.Ordinal))
            && ((baseName[3] >= '1' && baseName[3] <= '9')
                || baseName[3] = '¹'
                || baseName[3] = '²'
                || baseName[3] = '³'))

    /// Validates a relative path and converts Windows separators to the canonical slash form.
    let private normalizeRelativePath (path: RelativePath) =
        let value = string path

        if String.IsNullOrWhiteSpace(value) then
            Error "Prepared-content paths must not be empty."
        elif value.IndexOf(char 0) >= 0 then
            Error "Prepared-content paths must not contain NUL."
        elif
            Path.IsPathRooted(value)
            || value.StartsWith("/", StringComparison.Ordinal)
            || value.StartsWith("\\", StringComparison.Ordinal)
        then
            Error "Prepared-content paths must be relative."
        else
            let normalized = normalizeFilePath value
            let segments = normalized.Split('/', StringSplitOptions.None)

            let invalid =
                segments
                |> Array.tryPick (fun segment ->
                    if String.IsNullOrWhiteSpace(segment) then
                        Some "Prepared-content paths must not contain empty segments."
                    elif segment = "." || segment = ".." then
                        Some "Prepared-content paths must not contain traversal segments."
                    elif segment |> Seq.exists (fun character -> int character < 32) then
                        Some "Prepared-content paths must not contain Windows control characters."
                    elif segment.IndexOfAny([| '<'; '>'; ':'; '"'; '|'; '?'; '*' |]) >= 0 then
                        Some "Prepared-content paths must be representable on Windows."
                    elif segment.EndsWith('.') || segment.EndsWith(' ') then
                        Some "Prepared-content paths must not end a Windows segment with a dot or space."
                    elif isReservedWindowsDeviceName segment then
                        Some "Prepared-content paths must not use a reserved Windows device name."
                    else
                        None)

            match invalid with
            | Some error -> Error error
            | None -> Ok(RelativePath normalized)

    /// Produces the canonical Windows comparison key used for manifest, reader, and verified-byte lookup.
    let private windowsPathKey (path: RelativePath) = string path |> fun value -> value.ToUpperInvariant()

    /// Supplies construction and access functions for complete selected targets.
    module Target =
        /// Creates a selected target only when every identifier and dual hash is complete and canonical.
        let create repositoryId branchId rootDirectoryVersionId sha256Hash blake3Hash =
            match
                requireId "RepositoryId" repositoryId,
                requireId "BranchId" branchId,
                requireId "RootDirectoryVersionId" rootDirectoryVersionId,
                requireSha256 sha256Hash,
                requireBlake3 blake3Hash
            with
            | Ok repositoryId, Ok branchId, Ok rootDirectoryVersionId, Ok sha256Hash, Ok blake3Hash ->
                let canonical =
                    "grace.working-directory-update.target.v1\n"
                    + canonicalField "repository" (guidText repositoryId)
                    + canonicalField "branch" (guidText branchId)
                    + canonicalField "root-directory-version" (guidText rootDirectoryVersionId)
                    + canonicalField "sha256" (string sha256Hash)
                    + canonicalField "blake3" (string blake3Hash)

                Ok(Target(repositoryId, branchId, rootDirectoryVersionId, sha256Hash, blake3Hash, canonical))
            | Error error, _, _, _, _ -> Error error
            | _, Error error, _, _, _ -> Error error
            | _, _, Error error, _, _ -> Error error
            | _, _, _, Error error, _ -> Error error
            | _, _, _, _, Error error -> Error error

        /// Returns the repository selected by this target.
        let repositoryId (Target(repositoryId, _, _, _, _, _)) = repositoryId

        /// Returns the branch selected by this target.
        let branchId (Target(_, branchId, _, _, _, _)) = branchId

        /// Returns the root DirectoryVersion selected by this target.
        let rootDirectoryVersionId (Target(_, _, rootDirectoryVersionId, _, _, _)) = rootDirectoryVersionId

        /// Returns the complete SHA-256 root selected by this target.
        let sha256Hash (Target(_, _, _, sha256Hash, _, _)) = sha256Hash

        /// Returns the complete BLAKE3 root selected by this target.
        let blake3Hash (Target(_, _, _, _, blake3Hash, _)) = blake3Hash

        /// Returns the canonical target encoding included in caller operation tuples.
        let canonical (Target(_, _, _, _, _, canonical)) = canonical

    /// Supplies construction and access functions for sealed accepted Branch admissions.
    module AcceptedBranchPhase =
        /// Creates the no-Save phase after the producer has accepted its complete local status and SQLite revision.
        let noSave acceptedStatus acceptedRevision previousBranchId =
            match requireId "PreviousBranchId" previousBranchId with
            | Error error -> Error error
            | Ok previousBranchId when acceptedRevision < 0L -> Error "Accepted Branch phase requires a non-negative local status revision."
            | Ok previousBranchId ->
                Ok
                    {
                        AcceptedStatus = acceptedStatus
                        AcceptedRevision = acceptedRevision
                        PreviousBranchId = previousBranchId
                        SealedIdentity = Guid.NewGuid()
                    }

        /// Returns the accepted status used only for the transaction's post-publication freshness comparison.
        let acceptedStatus (acceptedPhase: AcceptedBranchPhase) = acceptedPhase.AcceptedStatus

        /// Returns the SQLite revision that must still be current before local mutation begins.
        let acceptedRevision (acceptedPhase: AcceptedBranchPhase) = acceptedPhase.AcceptedRevision

        /// Returns the Branch identity that DirectoryVersion selection must retain.
        let previousBranchId (acceptedPhase: AcceptedBranchPhase) = acceptedPhase.PreviousBranchId

        /// Returns the private admission identity that binds target preparation to this exact phase.
        let sealedIdentity (acceptedPhase: AcceptedBranchPhase) = acceptedPhase.SealedIdentity

    /// Supplies construction and access functions for local-root scopes.
    module LocalRootScope =
        /// Builds a stable scope from an absolute local root without opening or mutating the filesystem.
        let create (localRoot: string) =
            if
                String.IsNullOrWhiteSpace(localRoot)
                || not (Path.IsPathFullyQualified(localRoot))
            then
                Error "Local root scope requires a full absolute path."
            else
                let fullPath = Path.GetFullPath(localRoot)
                let root = Path.GetPathRoot(fullPath)

                let trimmed =
                    if String.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) then
                        fullPath
                    else
                        fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

                let canonicalPath = normalizeFilePath trimmed |> fun path -> path.ToLowerInvariant()

                SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath))
                |> Convert.ToHexString
                |> fun hash -> hash.ToLowerInvariant()
                |> LocalRootScope
                |> Ok

        /// Returns the canonical path-derived scope value.
        let value (LocalRootScope scope) = scope

    /// Supplies construction and access functions for deterministic operation identities.
    module Operation =
        /// Constructs an operation from a complete caller tuple after repository and branch validation.
        let private create callerKind target repositoryId branchId canonical =
            match requireId "RepositoryId" repositoryId, requireId "BranchId" branchId with
            | Ok repositoryId, Ok branchId -> Ok(Operation(callerKind, target, repositoryId, branchId, operationValue canonical))
            | Error error, _ -> Error error
            | _, Error error -> Error error

        /// Creates the Watch identity from its exact opaque replay cursor.
        let watchReplay repositoryId branchId eventCursor =
            match requireCursor "Watch event cursor" eventCursor with
            | Error error -> Error error
            | Ok eventCursor ->
                let canonical =
                    "grace.working-directory-update.operation.v1\n"
                    + canonicalField "caller" "watch"
                    + canonicalField "repository" (guidText repositoryId)
                    + canonicalField "branch" (guidText branchId)
                    + canonicalField "event-cursor" eventCursor

                create Watch None repositoryId branchId canonical

        /// Creates the Branch identity from an exact transition Reference or an exact hash-selected target root.
        let branchSwitchWithSelection previousBranchId selection target =
            match requireId "PreviousBranchId" previousBranchId with
            | Ok previousBranchId ->
                let repositoryId = Target.repositoryId target
                let branchId = Target.branchId target

                let selectionCanonical =
                    match selection with
                    | Reference selectedReferenceId ->
                        match requireId "SelectedReferenceId" selectedReferenceId with
                        | Ok selectedReferenceId ->
                            Ok(
                                canonicalField "branch-selection" "reference"
                                + canonicalField "selected-reference" (guidText selectedReferenceId)
                            )
                        | Error error -> Error error
                    | DirectoryVersion when branchId = previousBranchId -> Ok(canonicalField "branch-selection" "directory-version")
                    | DirectoryVersion -> Error "DirectoryVersion Branch selection must retain the current Branch."

                match selectionCanonical with
                | Error error -> Error error
                | Ok selectionCanonical ->
                    let canonical =
                        "grace.working-directory-update.operation.v1\n"
                        + canonicalField "caller" "branch"
                        + canonicalField "repository" (guidText repositoryId)
                        + canonicalField "previous-branch" (guidText previousBranchId)
                        + canonicalField "selected-branch" (guidText branchId)
                        + selectionCanonical
                        + canonicalField "target" (Target.canonical target)

                    create Branch (Some target) repositoryId branchId canonical
            | Error error -> Error error

        /// Retains the existing private Reference-selected construction shorthand while callers migrate to typed selection.
        let branchSwitch previousBranchId selectedReferenceId target = branchSwitchWithSelection previousBranchId (Reference selectedReferenceId) target

        /// Creates the Connect identity from target, initial cursor, and local-root scope.
        let connectBootstrap target initialCursor localRootScope =
            match requireCursor "Connect initial cursor" initialCursor with
            | Error error -> Error error
            | Ok initialCursor ->
                let repositoryId = Target.repositoryId target
                let branchId = Target.branchId target

                let canonical =
                    "grace.working-directory-update.operation.v1\n"
                    + canonicalField "caller" "connect"
                    + canonicalField "repository" (guidText repositoryId)
                    + canonicalField "selected-branch" (guidText branchId)
                    + canonicalField "target" (Target.canonical target)
                    + canonicalField "initial-cursor" initialCursor
                    + canonicalField "local-root-scope" (LocalRootScope.value localRootScope)

                create Connect (Some target) repositoryId branchId canonical

        /// Returns the operation identity independently of diagnostic correlation.
        let value (Operation(_, _, _, _, value)) = value

        /// Returns the caller kind that owns completion progress.
        let callerKind (Operation(callerKind, _, _, _, _)) = callerKind

        /// Verifies Watch scope or the complete Branch and Connect target embedded by the operation.
        let matchesTarget target (Operation(callerKind, operationTarget, repositoryId, branchId, _)) =
            match callerKind, operationTarget with
            | Watch, None -> repositoryId = Target.repositoryId target && branchId = Target.branchId target
            | (Branch | Connect), Some operationTarget -> operationTarget = target
            | _ -> false

    /// Supplies construction and access functions for marker attempt tokens.
    module AttemptToken =
        /// Creates a fresh random marker token without changing logical retry identity.
        let create () = AttemptToken(Guid.NewGuid().ToString("N"))

        /// Returns the marker attempt token value.
        let value (AttemptToken token) = token

    /// Supplies structural validation and access functions for exact prepared manifests.
    module PreparedManifest =
        /// Creates an immutable manifest after validating paths, hashes, collisions, and file-directory conflicts.
        let create (entries: PreparedManifestEntry seq) =
            if isNull (box entries) then
                Error "Prepared-content manifest entries must not be null."
            else
                let paths = Dictionary<string, PreparedManifestEntry>(StringComparer.Ordinal)
                let canonicalEntries = ResizeArray<PreparedManifestEntry>()
                let files = ResizeArray<PreparedFile>()
                let mutable error = None

                use enumerator = entries.GetEnumerator()

                while enumerator.MoveNext() && Option.isNone error do
                    match enumerator.Current with
                    | Directory path ->
                        match normalizeRelativePath path with
                        | Error pathError -> error <- Some pathError
                        | Ok normalizedPath ->
                            let key = windowsPathKey normalizedPath

                            if paths.ContainsKey(key) then
                                error <- Some $"Prepared-content manifest contains a duplicate or case-colliding path '{key}'."
                            else
                                let entry = Directory normalizedPath
                                paths[key] <- entry
                                canonicalEntries.Add(entry)
                    | File(path, sha256Hash, blake3Hash) ->
                        match normalizeRelativePath path, requireSha256 sha256Hash, requireBlake3 blake3Hash with
                        | Error pathError, _, _ -> error <- Some pathError
                        | _, Error hashError, _ -> error <- Some hashError
                        | _, _, Error hashError -> error <- Some hashError
                        | Ok normalizedPath, Ok sha256Hash, Ok blake3Hash ->
                            let key = windowsPathKey normalizedPath

                            if paths.ContainsKey(key) then
                                error <- Some $"Prepared-content manifest contains a duplicate or case-colliding path '{key}'."
                            else
                                let entry = File(normalizedPath, sha256Hash, blake3Hash)
                                paths[key] <- entry
                                canonicalEntries.Add(entry)
                                files.Add({ RelativePath = normalizedPath; Sha256Hash = sha256Hash; Blake3Hash = blake3Hash })

                match error with
                | Some error -> Error error
                | None ->
                    // Check every ancestor against the validated Windows keys without copying path prefixes.
                    let lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>()
                    let filesWithChildren = HashSet<string>(StringComparer.Ordinal)

                    for path in paths.Keys do
                        let mutable slash = path.IndexOf('/')

                        while slash > 0 do
                            let mutable parent = String.Empty
                            let mutable entry = Unchecked.defaultof<PreparedManifestEntry>

                            if lookup.TryGetValue(path.AsSpan(0, slash), &parent, &entry) then
                                match entry with
                                | File _ -> filesWithChildren.Add(parent) |> ignore
                                | Directory _ -> ()

                            slash <- path.IndexOf('/', slash + 1)

                    // Preserve the first conflicting file in declaration order, regardless of child order.
                    match paths.Keys |> Seq.tryFind filesWithChildren.Contains with
                    | Some path -> Error $"Prepared-content file '{path}' conflicts with a contained path."
                    | None -> Ok(PreparedManifest(canonicalEntries.ToArray(), files.ToArray()))

        /// Returns the canonical file paths that must have readable bytes.
        let filePaths (PreparedManifest(_, files)) = files |> Seq.map (fun file -> file.RelativePath)

        /// Returns the immutable canonical manifest entries.
        let entries (PreparedManifest(entries, _)) = entries :> seq<PreparedManifestEntry>

        /// Checks the entry counts and requires an exact match for each status entry, including repeats.
        let matchesStatus (targetStatus: GraceStatus) (PreparedManifest(actual, _)) =
            let declared = HashSet<PreparedManifestEntry>(actual)
            let mutable count = 0
            let mutable matches = true

            /// Count each occurrence but allow repeated status entries to match the same declaration.
            let check entry =
                count <- count + 1
                matches <- matches && declared.Contains(entry)

            for KeyValue(_, directory) in targetStatus.Index do
                if directory.DirectoryVersionId <> targetStatus.RootDirectoryId then
                    check (Directory directory.RelativePath)

                for file in directory.Files do
                    check (File(file.RelativePath, file.Sha256Hash, file.Blake3Hash))

            matches && count = actual.Length

    /// Supplies actual-byte validation and lifetime functions for prepared content.
    module PreparedContent =
        /// Validates exact reader coverage and BLAKE3 bytes before a future lease can be acquired.
        let create manifest (reader: IPreparedContentReader) (cancellationToken: CancellationToken) =
            task {
                if isNull (box reader) then
                    return Error "Prepared-content reader must not be null."
                else
                    try
                        let files = PreparedManifest.filePaths manifest |> Seq.toArray
                        let declaredBlake3Hashes = Dictionary<string, Blake3Hash>(StringComparer.Ordinal)

                        PreparedManifest.entries manifest
                        |> Seq.iter (function
                            | File(path, _, blake3Hash) -> declaredBlake3Hashes[windowsPathKey path] <- blake3Hash
                            | Directory _ -> ())

                        let readerPaths = reader.FilePaths |> Seq.toArray
                        let readerKeys = HashSet<string>(StringComparer.Ordinal)
                        let mutable error = None
                        let mutable readerIndex = 0

                        while readerIndex < readerPaths.Length && Option.isNone error do
                            match normalizeRelativePath (RelativePath readerPaths[readerIndex]) with
                            | Error pathError -> error <- Some pathError
                            | Ok path when not (readerKeys.Add(windowsPathKey path)) ->
                                error <- Some $"Prepared-content reader contains a duplicate or case-colliding path '{path}'."
                            | Ok _ -> ()

                            readerIndex <- readerIndex + 1

                        let expected = HashSet<string>(files |> Seq.map windowsPathKey, StringComparer.Ordinal)

                        if Option.isNone error && not (readerKeys.SetEquals(expected)) then
                            error <- Some "Prepared-content reader paths do not exactly match the declared manifest files."

                        match error with
                        | Some error -> return Error error
                        | None ->
                            let bytesByPath = Dictionary<string, byte array>(StringComparer.Ordinal)
                            let mutable fileIndex = 0
                            let mutable byteError = None

                            while fileIndex < files.Length && Option.isNone byteError do
                                cancellationToken.ThrowIfCancellationRequested()
                                let path = files[fileIndex]

                                try
                                    let! stream = reader.OpenReadAsync(path, cancellationToken)

                                    if isNull stream then
                                        byteError <- Some $"Prepared-content reader returned no stream for '{path}'."
                                    else
                                        use stream = stream
                                        use copy = new MemoryStream()
                                        do! stream.CopyToAsync(copy, cancellationToken)
                                        let bytes = copy.ToArray()
                                        let blake3Hash = Blake3Hash(ContentAddress.computeBlake3Hex bytes)
                                        let expectedBlake3Hash = declaredBlake3Hashes[windowsPathKey path]

                                        if blake3Hash <> expectedBlake3Hash then
                                            byteError <- Some $"Prepared-content bytes do not match declared BLAKE3 for '{path}'."
                                        else
                                            // The last copy can succeed after cancellation, with no next file to check the token.
                                            cancellationToken.ThrowIfCancellationRequested()
                                            bytesByPath[windowsPathKey path] <- bytes
                                with
                                // The caller cancelled. A timeout inside the reader leaves this token alone, so it stays a read failure.
                                | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> raise ex
                                | ex -> byteError <- Some $"Prepared-content reader failed for '{path}': {ex.Message}"

                                fileIndex <- fileIndex + 1

                            match byteError with
                            | Some error -> return Error error
                            | None -> return Ok(PreparedContent(manifest, bytesByPath, ref false))
                    finally
                        reader.Dispose()
            }

        /// Opens a read-only stream over verified bytes for one declared file.
        let openRead (PreparedContent(_, bytesByPath, disposed)) path =
            match normalizeRelativePath path with
            | Error error -> Error error
            | Ok path when !disposed -> Error "Prepared-content has already been disposed."
            | Ok path ->
                match bytesByPath.TryGetValue(windowsPathKey path) with
                | true, bytes -> Ok(new MemoryStream(bytes, writable = false) :> Stream)
                | false, _ -> Error $"Prepared-content has no declared file '{path}'."

        /// Returns the immutable manifest whose exact bytes this prepared content owns.
        let manifest (PreparedContent(manifest, _, _)) = manifest

        /// Clears verified bytes when the owning update operation reaches a terminal path.
        let dispose (PreparedContent(_, bytesByPath, disposed)) =
            if not !disposed then
                bytesByPath.Values
                |> Seq.iter (fun bytes -> Array.Clear(bytes, 0, bytes.Length))

                bytesByPath.Clear()
                disposed := true

    /// Supplies construction and access functions for one exact prepared target graph.
    module ResolvedTargetGraph =
        /// Compares every persisted LocalFileVersion fact needed by the selected target graph.
        let private fileMatches (expected: LocalFileVersion) (actual: LocalFileVersion) =
            expected.Class = actual.Class
            && expected.RelativePath = actual.RelativePath
            && expected.Sha256Hash = actual.Sha256Hash
            && expected.Blake3Hash = actual.Blake3Hash
            && expected.IsBinary = actual.IsBinary
            && expected.Size = actual.Size
            && expected.CreatedAt = actual.CreatedAt
            && expected.UploadedToObjectStorage = actual.UploadedToObjectStorage
            && expected.LastWriteTimeUtc = actual.LastWriteTimeUtc

        /// Compares every persisted LocalDirectoryVersion fact and its exact child facts.
        let private directoryMatches (expected: LocalDirectoryVersion) (actual: LocalDirectoryVersion) =
            expected.Class = actual.Class
            && expected.DirectoryVersionId = actual.DirectoryVersionId
            && expected.OwnerId = actual.OwnerId
            && expected.OrganizationId = actual.OrganizationId
            && expected.RepositoryId = actual.RepositoryId
            && expected.RelativePath = actual.RelativePath
            && expected.Sha256Hash = actual.Sha256Hash
            && expected.Blake3Hash = actual.Blake3Hash
            && expected.Directories.Count = actual.Directories.Count
            && Seq.forall2 (=) expected.Directories actual.Directories
            && expected.Files.Count = actual.Files.Count
            && Seq.forall2 fileMatches expected.Files actual.Files
            && expected.Size = actual.Size
            && expected.CreatedAt = actual.CreatedAt
            && expected.LastWriteTimeUtc = actual.LastWriteTimeUtc

        /// Compare every candidate with the same DirectoryVersionId, including repeated IDs with different metadata.
        let private metadataMatchesStatus (targetStatus: GraceStatus) (objectMetadata: LocalDirectoryVersion array) =
            let candidates =
                if objectMetadata |> Array.exists (fun directory -> isNull (box directory)) then
                    // Preserve the original search order when a null entry might never be reached.
                    fun _ -> objectMetadata :> seq<LocalDirectoryVersion>
                else
                    let byId = System.Linq.Enumerable.ToLookup(objectMetadata, fun directory -> directory.DirectoryVersionId)
                    fun directoryVersionId -> byId[directoryVersionId]

            targetStatus.Index
            |> Seq.forall (fun pair ->
                candidates pair.Value.DirectoryVersionId
                |> Seq.exists (directoryMatches pair.Value))

        /// Creates a graph only when its target root, selection, metadata, and sealed admission agree.
        let create acceptedPhase selection target targetStatus (objectMetadata: LocalDirectoryVersion array) manifest =
            if isNull (box objectMetadata) then
                Error "Resolved target graph requires object metadata."
            elif
                Target.rootDirectoryVersionId target <> targetStatus.RootDirectoryId
                || Target.sha256Hash target <> targetStatus.RootDirectorySha256Hash
                || Target.blake3Hash target <> targetStatus.RootDirectoryBlake3Hash
            then
                Error "Resolved target graph does not match the selected target root."
            elif
                (match selection with
                 | DirectoryVersion -> Target.branchId target = AcceptedBranchPhase.previousBranchId acceptedPhase
                 | Reference referenceId -> referenceId <> Guid.Empty)
                |> not
            then
                Error "Resolved target graph does not match the accepted Branch selection."
            elif objectMetadata.Length <> targetStatus.Index.Count then
                Error "Resolved target graph does not contain complete object metadata."
            elif not (metadataMatchesStatus targetStatus objectMetadata) then
                Error "Resolved target graph object metadata does not match the selected status."
            elif not (PreparedManifest.matchesStatus targetStatus manifest) then
                Error "Resolved target graph manifest does not exactly match the selected status."
            else
                Ok
                    {
                        SealedIdentity = AcceptedBranchPhase.sealedIdentity acceptedPhase
                        Target = target
                        TargetStatus = targetStatus
                        ObjectMetadata = Array.copy objectMetadata
                        Manifest = manifest
                    }

        /// Returns whether this graph was prepared from the exact sealed admission supplied to the transaction.
        let belongsTo (acceptedPhase: AcceptedBranchPhase) (resolvedTargetGraph: ResolvedTargetGraph) =
            resolvedTargetGraph.SealedIdentity = AcceptedBranchPhase.sealedIdentity acceptedPhase

        /// Returns the selected target whose graph and prepared content must remain identical.
        let target (resolvedTargetGraph: ResolvedTargetGraph) = resolvedTargetGraph.Target

        /// Returns the complete target status accepted by the graph resolver.
        let targetStatus (resolvedTargetGraph: ResolvedTargetGraph) = resolvedTargetGraph.TargetStatus

        /// Returns a defensive copy of the exact object metadata required by local completion.
        let objectMetadata (resolvedTargetGraph: ResolvedTargetGraph) = Array.copy resolvedTargetGraph.ObjectMetadata

        /// Returns the manifest identity that immutable prepared content must match.
        let manifest (resolvedTargetGraph: ResolvedTargetGraph) = resolvedTargetGraph.Manifest

    /// Supplies construction and access functions for private update requests.
    module Request =
        /// Creates a request only when its deterministic operation belongs to the selected target scope.
        let create target operation preparedContent correlationId =
            if isNull (box preparedContent) then
                Error "Working Directory Update requires prepared content."
            elif Operation.matchesTarget target operation then
                Ok(Request(target, operation, preparedContent, correlationId))
            else
                Error "Working Directory Update operation does not match the selected target."

        /// Returns the logical operation independently of diagnostic correlation.
        let operation (Request(_, operation, _, _)) = operation

        /// Returns the exact selected target admitted by this request.
        let target (Request(target, _, _, _)) = target

        /// Returns the BLAKE3-verified prepared bytes owned by this request.
        let preparedContent (Request(_, _, preparedContent, _)) = preparedContent

        /// Returns the diagnostic correlation without making it part of replay identity.
        let correlationId (Request(_, _, _, correlationId)) = correlationId

    /// Supplies construction and access functions for completed update receipts.
    module Receipt =
        /// Creates a receipt only when the operation belongs to the selected target scope.
        let create target operation bytesChanged =
            if Operation.matchesTarget target operation then
                Ok(Receipt(target, operation, bytesChanged))
            else
                Error "Working Directory Update receipt operation does not match the selected target."

        /// Returns whether the receipt records a completed byte mutation.
        let bytesChanged (Receipt(_, _, bytesChanged)) = bytesChanged

        /// Returns the exact selected target retained by this completed update receipt.
        let target (Receipt(target, _, _)) = target

        /// Returns the retry-stable logical operation retained by this completed update receipt.
        let operation (Receipt(_, operation, _)) = operation

    /// Supplies construction functions for classified private update failures.
    module Failure =
        /// Creates a failure only when it supplies a non-empty reason for a terminal outcome.
        let create reason =
            if String.IsNullOrWhiteSpace(reason) then
                Error "Working Directory Update failure reason must not be empty."
            else
                Ok(Failure reason)

        /// Returns the classified terminal reason for truthful CLI projection.
        let reason (Failure reason) = reason
