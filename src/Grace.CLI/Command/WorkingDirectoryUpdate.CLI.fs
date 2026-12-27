namespace Grace.CLI.Command

open System
open System.Collections.Generic
open System.IO
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Grace.CLI
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Types.Common

/// Owns the verified local working-directory update transaction after its private contracts and storage seams exist.
module internal WorkingDirectoryUpdate =
    /// Names the temporary files written beside their destinations in the working tree. A killed process can leave one behind, and the next update removes it.
    module private TemporaryFile =
        /// Ends every temporary file name. Scans and Watch already ignore this extension.
        let private extension = ".gracetmp"

        /// Matches only names made by `create`, so a person's own file is never mistaken for one.
        let private namePattern = Regex(@"\A.+\.wdu-[0-9a-f]{32}\.gracetmp\z", RegexOptions.CultureInvariant)

        /// Creates a new temporary path in the folder of its destination, which keeps that folder's permissions and volume.
        let create destination = $"{destination}.wdu-{Guid.NewGuid():N}{extension}"

        /// Returns whether a file name has the exact form made by `create`.
        let isMatch (fileName: string) = namePattern.IsMatch fileName

        /// Lists the leftover temporary files directly inside one folder.
        let list directoryPath =
            DirectoryInfo(directoryPath)
                .EnumerateFiles("*" + extension)
            |> Seq.filter (fun file -> isMatch file.Name)

    /// Classifies one immutable topology result before a later transaction can mutate the working tree.
    module Topology =
        /// Identifies why a local path cannot safely participate in a tracked-only topology plan.
        type RejectionClassification =
            | Ignored
            | Untracked
            | Deleted
            | AmbiguousTarget
            | EscapesLocalRoot

        /// Carries the stable repository-relative path and classification that prevented a pre-mutation plan.
        type Rejection = private { Path: RelativePath; Classification: RejectionClassification }

        /// Describes one tracked later transaction step without carrying a writer, callback, or mutable filesystem handle.
        type Action =
            | RemoveTrackedFile of RelativePath
            | RemoveTrackedDirectory of RelativePath
            | RemoveTargetFileConflict of RelativePath
            | RemoveTargetDirectoryConflict of RelativePath
            | RemoveLeftoverTemporaryFile of RelativePath
            | EnsureDirectory of RelativePath
            | CopyVerifiedFile of RelativePath

        /// Represents the complete immutable topology plan that a later transaction may apply without discovering blockers.
        type Plan = private Plan of Action list

        /// Represents either the complete immutable plan or one stable pre-mutation conflict.
        type Result =
            | Planned of Plan
            | Rejected of Rejection

        /// Returns the conflict path from a rejected topology decision.
        module Rejection =
            /// Gets the repository-relative path that prevents safe planning.
            let path rejection = rejection.Path

            /// Returns the safety classification that caused the topology decision to reject.
            let classification rejection = rejection.Classification

        /// Returns every deterministic action in a successful topology plan.
        module Plan =
            /// Gets the complete immutable action sequence in transaction order.
            let actions (Plan actions) = actions

        /// Represents the filesystem shape observed for one candidate repository path.
        type private ActualKind =
            | Missing
            | File
            | Directory

        /// Returns the Windows-normalized comparison key for one already-normalized relative path.
        let private pathKey (path: RelativePath) =
            string path
            |> fun value -> value.ToUpperInvariant()

        /// Counts path components so tracked removals and target directory creation have explicit stable ordering.
        let private depth (path: RelativePath) =
            if string path = Constants.RootDirectoryPath then
                0
            else
                (string path).Split(
                    '/',
                    StringSplitOptions.RemoveEmptyEntries
                )
                    .Length

        /// Compares two paths using the exact case-insensitive behavior required for Windows target shapes.
        let private comparePaths left right = StringComparer.OrdinalIgnoreCase.Compare((string left), (string right))

        /// Orders tracked directories by Windows comparison path so rejection selection never depends on dictionary enumeration.
        let private orderedTrackedDirectories (entries: seq<LocalDirectoryVersion>) =
            entries
            |> Seq.sortWith (fun left right -> comparePaths left.RelativePath right.RelativePath)

        /// Orders tracked files by Windows comparison path so rejection selection never depends on dictionary enumeration.
        let private orderedTrackedFiles (entries: seq<LocalFileVersion>) =
            entries
            |> Seq.sortWith (fun left right -> comparePaths left.RelativePath right.RelativePath)

        /// Orders target directories by Windows comparison path so rejection selection never depends on dictionary enumeration.
        let private orderedTargetDirectories (entries: seq<RelativePath>) = entries |> Seq.sortWith comparePaths

        /// Orders target files by Windows comparison path so rejection selection never depends on dictionary enumeration.
        let private orderedTargetFiles (entries: seq<Sha256Hash * Blake3Hash * RelativePath>) =
            entries
            |> Seq.sortWith (fun (_, _, left) (_, _, right) -> comparePaths left right)

        /// Returns the parent directories implied by one target file or directory path.
        let private parentDirectories (path: RelativePath) =
            let segments =
                (string path)
                    .Split('/', StringSplitOptions.RemoveEmptyEntries)

            [
                for index in 1 .. segments.Length - 1 do
                    RelativePath(String.Join('/', segments[0 .. index - 1]))
            ]

        /// Converts a repository-relative path into one fully-qualified candidate beneath the configured local root.
        let private fullPathUnderRoot localRoot (path: RelativePath) =
            let relative = string path

            let candidate =
                if relative = Constants.RootDirectoryPath then
                    localRoot
                else
                    Path.Combine(localRoot, relative.Replace('/', Path.DirectorySeparatorChar))
                    |> Path.GetFullPath

            if Services.isPathWithinDirectoryWithComparison StringComparison.OrdinalIgnoreCase localRoot candidate then
                Ok candidate
            else
                Error { Path = path; Classification = EscapesLocalRoot }

        /// Returns the actual filesystem kind without mutating the path.
        let private actualKind fullPath =
            if File.Exists(fullPath) then File
            elif Directory.Exists(fullPath) then Directory
            else Missing

        /// Builds the immutable current configuration snapshot consumed by the repository scan/ignore classifier.
        let private currentScanInput () : Services.WorkingTreeScanInput =
            let current = Current()

            {
                RootDirectory = current.RootDirectory
                GraceDirectory = current.GraceDirectory
                GraceStatusFile = current.GraceStatusFile
                DirectoryIgnoreEntries = current.GraceDirectoryIgnoreEntries
                FileIgnoreEntries = current.GraceFileIgnoreEntries
                Libraries = Services.currentLibraries ()
            }

        /// Builds the supported repository classifier input from one immutable scan snapshot.
        let private classifierInput (scanInput: Services.WorkingTreeScanInput) : Services.RepositoryPathClassifierInput =
            {
                RootDirectory = scanInput.RootDirectory
                GraceDirectory = scanInput.GraceDirectory
                GraceStatusFile = scanInput.GraceStatusFile
                DirectoryIgnoreEntries = scanInput.DirectoryIgnoreEntries
                FileIgnoreEntries = scanInput.FileIgnoreEntries
                Libraries = scanInput.Libraries
                PathComparison = StringComparison.OrdinalIgnoreCase
            }

        /// Returns whether one existing file has the prepared BLAKE3 bytes without recomputing SHA-256 metadata.
        let private hasVerifiedTargetBytes fullPath targetBlake3 =
            File.ReadAllBytes(fullPath)
            |> ContentAddress.computeBlake3Hex
            |> Blake3Hash
            |> (=) targetBlake3

        /// Builds the complete tracked file and directory maps from one status snapshot while rejecting Windows collisions.
        let private trackedTopology (status: GraceStatus) =
            let files = Dictionary<string, LocalFileVersion>(StringComparer.Ordinal)
            let directories = Dictionary<string, LocalDirectoryVersion>(StringComparer.Ordinal)
            let mutable rejection = None

            for directoryVersion in orderedTrackedDirectories status.Index.Values do
                let directoryKey = pathKey directoryVersion.RelativePath

                if
                    directories.ContainsKey(directoryKey)
                    || files.ContainsKey(directoryKey)
                then
                    rejection <- Some { Path = directoryVersion.RelativePath; Classification = AmbiguousTarget }
                else
                    directories[directoryKey] <- directoryVersion

                for fileVersion in orderedTrackedFiles directoryVersion.Files do
                    let fileKey = pathKey fileVersion.RelativePath

                    if
                        files.ContainsKey(fileKey)
                        || directories.ContainsKey(fileKey)
                    then
                        rejection <- Some { Path = fileVersion.RelativePath; Classification = AmbiguousTarget }
                    else
                        files[fileKey] <- fileVersion

            rejection, files, directories

        /// Classifies explicit manifest paths before deriving parents so target topology never depends on entry order.
        let private targetTopology manifest =
            let files = Dictionary<string, Sha256Hash * Blake3Hash * RelativePath>(StringComparer.Ordinal)
            let directories = Dictionary<string, RelativePath>(StringComparer.Ordinal)
            directories[pathKey (RelativePath Constants.RootDirectoryPath)] <- RelativePath Constants.RootDirectoryPath
            let mutable rejection = None

            for entry in WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest do
                match entry with
                | WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path ->
                    let key = pathKey path

                    if
                        files.ContainsKey(key)
                        || directories.ContainsKey(key)
                    then
                        rejection <- Some { Path = path; Classification = AmbiguousTarget }
                    else
                        directories[key] <- path
                | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, sha256Hash, blake3Hash) ->
                    let key = pathKey path

                    if
                        files.ContainsKey(key)
                        || directories.ContainsKey(key)
                    then
                        rejection <- Some { Path = path; Classification = AmbiguousTarget }
                    else
                        files[key] <- (sha256Hash, blake3Hash, path)

            for entry in WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest do
                let path =
                    match entry with
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, _) -> path

                for parent in parentDirectories path do
                    let parentKey = pathKey parent

                    if files.ContainsKey(parentKey) then
                        rejection <- Some { Path = parent; Classification = AmbiguousTarget }
                    else
                        directories[parentKey] <- parent

            rejection, files, directories

        /// Classifies an actual local entry through the supported ignore rules before it can be treated as tracked.
        let private localClassification
            (classifierInput: Services.RepositoryPathClassifierInput)
            (files: Dictionary<string, LocalFileVersion>)
            (directories: Dictionary<string, LocalDirectoryVersion>)
            (fullPath: string)
            (relativePath: RelativePath)
            kind
            =
            let pathKind =
                match kind with
                | File -> Services.RepositoryPathKind.FilePath
                | Directory -> Services.RepositoryPathKind.DirectoryPath
                | Missing -> Services.RepositoryPathKind.UnknownPath

            match Services.classifyRepositoryPath classifierInput pathKind fullPath with
            | Services.RepositoryPathClassification.Eligible ->
                let key = pathKey relativePath

                match kind, files.TryGetValue(key), directories.TryGetValue(key) with
                | File, (true, _), _ -> Ok "tracked-file"
                | Directory, _, (true, _) -> Ok "tracked-directory"
                | Missing, _, _ -> Ok "missing"
                | _ -> Error { Path = relativePath; Classification = Untracked }
            | _ -> Error { Path = relativePath; Classification = Ignored }

        /// Finds leftover temporary files directly inside tracked and target directories. The plan accepts only these and removes all of them.
        /// It skips a directory reached through a link, because the update lease does not cover files outside this working tree.
        let private removableLeftovers
            localRoot
            (trackedFiles: Dictionary<string, LocalFileVersion>)
            (trackedDirectories: Dictionary<string, LocalDirectoryVersion>)
            (targetFiles: Dictionary<string, Sha256Hash * Blake3Hash * RelativePath>)
            (targetDirectories: Dictionary<string, RelativePath>)
            =
            let isReachedThroughLink directoryPath =
                directoryPath :: parentDirectories directoryPath
                |> List.exists (fun path ->
                    string path <> Constants.RootDirectoryPath
                    && match fullPathUnderRoot localRoot path with
                       | Ok fullPath -> not (isNull (DirectoryInfo(fullPath).LinkTarget))
                       | Error _ -> true)

            let leftovers = Dictionary<string, RelativePath>(StringComparer.Ordinal)

            for directoryPath in
                Seq.append
                    targetDirectories.Values
                    (trackedDirectories.Values
                     |> Seq.map (fun directory -> directory.RelativePath)) do
                match fullPathUnderRoot localRoot directoryPath with
                | Ok fullPath when Directory.Exists(fullPath) ->
                    for file in TemporaryFile.list fullPath do
                        let path =
                            Path.GetRelativePath(localRoot, file.FullName)
                            |> Grace.Shared.Utilities.normalizeFilePath
                            |> RelativePath

                        if
                            not (trackedFiles.ContainsKey(pathKey path))
                            && not (targetFiles.ContainsKey(pathKey path))
                            && not (isReachedThroughLink directoryPath)
                        then
                            leftovers[pathKey path] <- path
                | _ -> ()

            leftovers

        /// Finds the first descendant that is not tracked, a leftover temporary file or, for a retry, an exact entry that the recorded operation already wrote.
        let private firstUnsafeDescendant
            classifierInput
            files
            directories
            (leftovers: Dictionary<string, RelativePath>)
            isExactTarget
            localRoot
            rootDirectory
            =
            let rec visit fullPath =
                let children =
                    DirectoryInfo(fullPath).GetFileSystemInfos()
                    |> Array.sortWith (fun left right -> StringComparer.OrdinalIgnoreCase.Compare(left.FullName, right.FullName))

                let mutable conflict = None
                let mutable index = 0

                while index < children.Length && Option.isNone conflict do
                    let child = children[index]

                    let childRelative =
                        Path.GetRelativePath(localRoot, child.FullName)
                        |> Grace.Shared.Utilities.normalizeFilePath
                        |> RelativePath

                    let childKind = if child :? DirectoryInfo then Directory else File

                    match localClassification classifierInput files directories child.FullName childRelative childKind with
                    | Error _ when leftovers.ContainsKey(pathKey childRelative) -> ()
                    | Error rejection when
                        rejection.Classification <> Untracked
                        || not (isExactTarget child.FullName childRelative childKind)
                        ->
                        conflict <- Some rejection
                    | _ when childKind = Directory -> conflict <- visit child.FullName
                    | _ -> ()

                    index <- index + 1

                conflict

            visit rootDirectory

        /// Classifies every target and removable tracked blocker without entering the asynchronous transaction workflow.
        let private planSynchronously allowExactAdoption allowTargetReplacement preserved (currentStatus: GraceStatus) manifest =
            let scanInput = currentScanInput ()
            let classifier = classifierInput scanInput
            let trackedRejection, trackedFiles, trackedDirectories = trackedTopology currentStatus
            let targetRejection, targetFiles, targetDirectories = targetTopology manifest

            match trackedRejection, targetRejection with
            | Some rejection, _
            | _, Some rejection -> Rejected rejection
            | None, None ->
                let leftovers = removableLeftovers scanInput.RootDirectory trackedFiles trackedDirectories targetFiles targetDirectories
                let mutable rejection = None
                let removals = Dictionary<string, Action>(StringComparer.Ordinal)
                let creates = Dictionary<string, Action>(StringComparer.Ordinal)
                let copies = Dictionary<string, Action>(StringComparer.Ordinal)

                // A retry of the recorded operation may find a path already in its new state: the same kind and, for a file, the same bytes.
                let isExactTarget fullPath path kind =
                    allowExactAdoption
                    && match kind, targetFiles.TryGetValue(pathKey path) with
                       | File, (true, (_, targetBlake3, _)) -> hasVerifiedTargetBytes fullPath targetBlake3
                       | Directory, _ -> targetDirectories.ContainsKey(pathKey path)
                       | _ -> false

                let firstUnsafeDescendant fullPath =
                    firstUnsafeDescendant classifier trackedFiles trackedDirectories leftovers isExactTarget scanInput.RootDirectory fullPath

                // A retry never recreates a tracked path that keeps its kind. The recorded operation does not remove one, so somebody else did.
                let isDeletedByUser isTracked = allowExactAdoption && isTracked

                /// Finds the first tracked path that is already gone from a directory that becomes a file.
                let firstMissingTrackedDescendant (directoryPath: RelativePath) =
                    Seq.append
                        (trackedDirectories.Values
                         |> Seq.map (fun directory -> directory.RelativePath))
                        (trackedFiles.Values
                         |> Seq.map (fun file -> file.RelativePath))
                    |> Seq.filter (fun path ->
                        (string path)
                            .StartsWith(string directoryPath + "/", StringComparison.OrdinalIgnoreCase))
                    |> Seq.sortWith comparePaths
                    |> Seq.tryPick (fun path ->
                        match fullPathUnderRoot scanInput.RootDirectory path with
                        | Error value -> Some value
                        | Ok fullPath when actualKind fullPath = Missing -> Some { Path = path; Classification = Deleted }
                        | Ok _ -> None)

                let addRemoval path action = removals[pathKey path] <- action
                let addCreate path = creates[pathKey path] <- EnsureDirectory path
                let addCopy path = copies[pathKey path] <- CopyVerifiedFile path

                for targetDirectory in orderedTargetDirectories targetDirectories.Values do
                    if Option.isNone rejection
                       && string targetDirectory
                          <> Constants.RootDirectoryPath then
                        match fullPathUnderRoot scanInput.RootDirectory targetDirectory with
                        | Error value -> rejection <- Some value
                        | Ok fullPath ->
                            match actualKind fullPath with
                            | Missing when isDeletedByUser (trackedDirectories.ContainsKey(pathKey targetDirectory)) ->
                                rejection <- Some { Path = targetDirectory; Classification = Deleted }
                            | Missing -> addCreate targetDirectory
                            | File ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath targetDirectory File with
                                | Error value when
                                    allowTargetReplacement
                                    && value.Classification = Untracked
                                    ->
                                    addRemoval targetDirectory (RemoveTargetFileConflict targetDirectory)
                                    addCreate targetDirectory
                                | Error value -> rejection <- Some value
                                | Ok "tracked-file" ->
                                    addRemoval targetDirectory (RemoveTrackedFile targetDirectory)
                                    addCreate targetDirectory
                                | Ok _ -> rejection <- Some { Path = targetDirectory; Classification = Untracked }
                            | Directory ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath targetDirectory Directory with
                                | Error value when
                                    allowTargetReplacement
                                    && value.Classification = Untracked
                                    ->
                                    ()
                                | Error value when
                                    value.Classification <> Untracked
                                    || not (isExactTarget fullPath targetDirectory Directory)
                                    ->
                                    rejection <- Some value
                                | Error _
                                | Ok "tracked-directory" -> rejection <- firstUnsafeDescendant fullPath
                                | Ok _ -> rejection <- Some { Path = targetDirectory; Classification = Untracked }

                for targetFile in orderedTargetFiles targetFiles.Values do
                    let _, _, targetPath = targetFile

                    if
                        Option.isNone rejection
                        && not (Set.contains targetPath preserved)
                    then

                        match fullPathUnderRoot scanInput.RootDirectory targetPath with
                        | Error value -> rejection <- Some value
                        | Ok fullPath ->
                            match actualKind fullPath with
                            | Missing when isDeletedByUser (trackedFiles.ContainsKey(pathKey targetPath)) ->
                                rejection <- Some { Path = targetPath; Classification = Deleted }
                            | Missing -> addCopy targetPath
                            | File ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath targetPath File with
                                | Error value when
                                    value.Classification = Untracked
                                    && isExactTarget fullPath targetPath File
                                    ->
                                    ()
                                | Error value when
                                    allowTargetReplacement
                                    && value.Classification = Untracked
                                    ->
                                    addCopy targetPath
                                | Error value -> rejection <- Some value
                                | Ok "tracked-file" when isExactTarget fullPath targetPath File -> ()
                                | Ok "tracked-file" ->
                                    let targetSha256, targetBlake3, _ = targetFile
                                    let tracked = trackedFiles[pathKey targetPath]

                                    if
                                        tracked.Sha256Hash <> targetSha256
                                        || tracked.Blake3Hash <> targetBlake3
                                        || not (hasVerifiedTargetBytes fullPath targetBlake3)
                                    then
                                        addCopy targetPath
                                | Ok _ -> rejection <- Some { Path = targetPath; Classification = Untracked }
                            | Directory ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath targetPath Directory with
                                | Error value when
                                    allowTargetReplacement
                                    && value.Classification = Untracked
                                    ->
                                    match firstUnsafeDescendant fullPath with
                                    | Some value -> rejection <- Some value
                                    | None ->
                                        addRemoval targetPath (RemoveTargetDirectoryConflict targetPath)
                                        addCopy targetPath
                                | Error value -> rejection <- Some value
                                | Ok "tracked-directory" ->
                                    // The loops below plan the removal of this directory and of whatever is still inside it.
                                    match firstUnsafeDescendant fullPath with
                                    | Some value -> rejection <- Some value
                                    // Only a retry explains an entry that is already gone from this directory.
                                    | None when not allowExactAdoption ->
                                        rejection <- firstMissingTrackedDescendant targetPath
                                        addCopy targetPath
                                    | None -> addCopy targetPath
                                | Ok _ -> rejection <- Some { Path = targetPath; Classification = Untracked }

                for fileVersion in orderedTrackedFiles trackedFiles.Values do
                    if
                        Option.isNone rejection
                        && not (targetFiles.ContainsKey(pathKey fileVersion.RelativePath))
                    then
                        match fullPathUnderRoot scanInput.RootDirectory fileVersion.RelativePath with
                        | Error value -> rejection <- Some value
                        | Ok fullPath ->
                            match actualKind fullPath with
                            | Missing -> ()
                            | File ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath fileVersion.RelativePath File with
                                | Ok "tracked-file" -> addRemoval fileVersion.RelativePath (RemoveTrackedFile fileVersion.RelativePath)
                                | Error value -> rejection <- Some value
                                | Ok _ -> rejection <- Some { Path = fileVersion.RelativePath; Classification = Untracked }
                            | Directory ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath fileVersion.RelativePath Directory with
                                | Error value when
                                    value.Classification = Untracked
                                    && isExactTarget fullPath fileVersion.RelativePath Directory
                                    ->
                                    ()
                                | Error value -> rejection <- Some value
                                | Ok _ -> rejection <- Some { Path = fileVersion.RelativePath; Classification = Untracked }

                for directoryVersion in orderedTrackedDirectories trackedDirectories.Values do
                    let directoryPath = directoryVersion.RelativePath

                    if
                        Option.isNone rejection
                        && string directoryPath
                           <> Constants.RootDirectoryPath
                        && not (targetDirectories.ContainsKey(pathKey directoryPath))
                    then
                        match fullPathUnderRoot scanInput.RootDirectory directoryPath with
                        | Error value -> rejection <- Some value
                        | Ok fullPath ->
                            match actualKind fullPath with
                            | Missing -> ()
                            | Directory ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath directoryPath Directory with
                                | Error value -> rejection <- Some value
                                | Ok "tracked-directory" ->
                                    match firstUnsafeDescendant fullPath with
                                    | Some value -> rejection <- Some value
                                    | None -> addRemoval directoryPath (RemoveTrackedDirectory directoryPath)
                                | Ok _ -> rejection <- Some { Path = directoryPath; Classification = Untracked }
                            | File ->
                                match localClassification classifier trackedFiles trackedDirectories fullPath directoryPath File with
                                | Error value when
                                    value.Classification = Untracked
                                    && isExactTarget fullPath directoryPath File
                                    ->
                                    ()
                                | Error value -> rejection <- Some value
                                | Ok _ -> rejection <- Some { Path = directoryPath; Classification = Untracked }

                match rejection with
                | Some value -> Rejected value
                | None ->
                    for path in leftovers.Values do
                        addRemoval path (RemoveLeftoverTemporaryFile path)

                    let orderedRemovals =
                        removals.Values
                        |> Seq.sortWith (fun left right ->
                            let leftPath =
                                match left with
                                | RemoveTrackedFile path
                                | RemoveTrackedDirectory path
                                | RemoveTargetFileConflict path
                                | RemoveTargetDirectoryConflict path
                                | RemoveLeftoverTemporaryFile path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            let rightPath =
                                match right with
                                | RemoveTrackedFile path
                                | RemoveTrackedDirectory path
                                | RemoveTargetFileConflict path
                                | RemoveTargetDirectoryConflict path
                                | RemoveLeftoverTemporaryFile path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            let byDepth = compare (depth rightPath) (depth leftPath)
                            if byDepth <> 0 then byDepth else comparePaths leftPath rightPath)
                        |> Seq.toList

                    let orderedCreates =
                        creates.Values
                        |> Seq.sortWith (fun left right ->
                            let leftPath =
                                match left with
                                | EnsureDirectory path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            let rightPath =
                                match right with
                                | EnsureDirectory path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            let byDepth = compare (depth leftPath) (depth rightPath)
                            if byDepth <> 0 then byDepth else comparePaths leftPath rightPath)
                        |> Seq.toList

                    let orderedCopies =
                        copies.Values
                        |> Seq.sortWith (fun left right ->
                            let leftPath =
                                match left with
                                | CopyVerifiedFile path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            let rightPath =
                                match right with
                                | CopyVerifiedFile path -> path
                                | _ -> RelativePath Constants.RootDirectoryPath

                            comparePaths leftPath rightPath)
                        |> Seq.toList

                    Planned(Plan(orderedRemovals @ orderedCreates @ orderedCopies))

        /// Produces one complete pre-mutation action list after classifying every target and removable tracked blocker.
        let plan (currentStatus: GraceStatus) manifest = task { return planSynchronously false false Set.empty currentStatus manifest }

        /// Reconciles exact target bytes produced by a retained exact-operation marker without weakening fresh admission.
        let planRetry preserved (currentStatus: GraceStatus) manifest = task { return planSynchronously true false preserved currentStatus manifest }

        /// Other operations adopt only exact target bytes on retry.
        let planExactAdoption (currentStatus: GraceStatus) manifest = planRetry Set.empty currentStatus manifest

        /// Allows Connect force to replace only exact eligible target conflicts while preserving every unrelated path.
        let planConnectForce (currentStatus: GraceStatus) manifest = task { return planSynchronously false true Set.empty currentStatus manifest }

    /// Recognizes only the empty local-state snapshot created before a fresh Connect has a rooted status graph.
    let private isFreshConnectBootstrapStatus operation (status: GraceStatus) =
        WorkingDirectoryUpdateContracts.Operation.callerKind operation = WorkingDirectoryUpdateContracts.CallerKind.Connect
        && not (isNull (box status.Index))
        && status.Index.Count = 0
        && status.RootDirectoryId = DirectoryVersionId.Empty
        && status.RootDirectorySha256Hash = Sha256Hash String.Empty
        && status.RootDirectoryBlake3Hash = Blake3Hash String.Empty

    /// Validates a complete rooted predecessor or the one pristine sentinel supported by fresh Connect bootstrap.
    let private validateAdmissibleStatus operation status =
        if isFreshConnectBootstrapStatus operation status then
            Ok()
        else
            LocalStateDb.validateCompleteStatusTree status

    /// Reads a complete rooted status, except for the exact pristine sentinel admitted only by fresh Connect bootstrap.
    let private readAdmissibleStatusSnapshot dbPath ownerId organizationId repositoryId operation =
        task {
            match! LocalStateDb.readCompleteStatusSnapshotReadOnly dbPath ownerId organizationId repositoryId with
            | Ok status -> return Ok status
            | Error error when
                WorkingDirectoryUpdateContracts.Operation.callerKind operation = WorkingDirectoryUpdateContracts.CallerKind.Connect
                && File.Exists(dbPath)
                ->
                let! status = LocalStateDb.readStatusSnapshot dbPath

                if isFreshConnectBootstrapStatus operation status then
                    return Ok status
                else
                    return Error error
            | Error error -> return Error error
        }

    /// Applies immutable prepared content through an opaque verified root without deciding selection finalization.
    module internal LocalApplication =
        /// Injects deterministic failures at the finite effect boundaries owned by the tracer tests.
        type FailurePoint =
            | BeforeMutation
            | AfterObjectPublication
            | DuringApplication
            | BeforeTargetVerification
            | BeforeCommit
            | AfterCommit
            | MarkerCleanup
            | BeforeTerminalRecording

        /// Supplies only deterministic test controls; production uses `none`.
        type FailureInjection = { ThrowAt: FailurePoint -> unit; DeleteMarker: string -> unit; BeforeAction: int -> unit }

        /// Uses normal production effects without injected failures.
        let none = { ThrowAt = ignore; DeleteMarker = File.Delete; BeforeAction = ignore }

        /// Converts a non-empty reason into the private failure contract.
        let failure reason =
            WorkingDirectoryUpdateContracts.Failure.create reason
            |> function
                | Ok value -> value
                | Error error -> invalidOp error

        /// Maps a normalized repository-relative path beneath the configured working root.
        let private workingPath root (relativePath: RelativePath) =
            Path.Combine(
                root,
                (string relativePath)
                    .Replace('/', Path.DirectorySeparatorChar)
            )

        /// Atomically publishes verified prepared bytes at one destination, through a temporary path in the same folder.
        let private publishPreparedFile preparedContent relativePath (temporary: string) (destination: string) =
            task {
                match WorkingDirectoryUpdateContracts.PreparedContent.openRead preparedContent relativePath with
                | Error error -> return invalidOp error
                | Ok source ->
                    use source = source

                    Directory.CreateDirectory(Path.GetDirectoryName(destination))
                    |> ignore

                    try
                        do!
                            task {
                                use output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                                do! source.CopyToAsync(output)
                                do! output.FlushAsync()
                                output.Flush(true)
                            }

                        File.Move(temporary, destination, true)
                    finally
                        if File.Exists(temporary) then File.Delete(temporary)
            }

        /// Skip files preserved on Rebase retry. For each verified file, capture its write time before reading its bytes.
        let private verifyApplication preserved root manifest =
            task {
                let mutable error = None
                let writeTimes = Dictionary<RelativePath, DateTime>()

                for entry in WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest do
                    if Option.isNone error then
                        match entry with
                        | WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path ->
                            if not (Directory.Exists(workingPath root path)) then
                                error <- Some $"Target directory '{path}' is missing after application."
                        | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, _) when Set.contains path preserved -> ()
                        | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, blake3Hash) ->
                            let fullPath = workingPath root path

                            if not (File.Exists(fullPath)) then
                                error <- Some $"Target file '{path}' is missing after application."
                            else
                                writeTimes[path] <- File.GetLastWriteTimeUtc(fullPath)
                                let bytes = File.ReadAllBytes(fullPath)

                                let actualBlake3 = Blake3Hash(ContentAddress.computeBlake3Hex bytes)

                                if actualBlake3 <> blake3Hash then
                                    error <- Some $"Target file '{path}' failed final BLAKE3 verification."

                return
                    match error with
                    | Some error -> Error error
                    | None -> Ok writeTimes
            }

        /// Verifies every target path and file BLAKE3 against the complete prepared manifest.
        let verifyTarget root manifest = verifyApplication Set.empty root manifest

        /// Checks the working tree against one ordered plan. The lookups are built once because one check runs before every action.
        type private PlanChecks(root, manifest, acceptedStatus: GraceStatus, plan, allowTargetReplacement, rebaseFiles) =
            let preserved = rebaseFiles |> Option.defaultValue Set.empty
            let actions = Topology.Plan.actions plan |> List.toArray
            let targetFiles = Dictionary<string, Blake3Hash>(StringComparer.OrdinalIgnoreCase)
            let acceptedFiles = Dictionary<string, Blake3Hash>(StringComparer.OrdinalIgnoreCase)
            let lastActionByPath = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            let trackedRemovals = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            let pathOf =
                function
                | Topology.RemoveTrackedFile path
                | Topology.RemoveTrackedDirectory path
                | Topology.RemoveTargetFileConflict path
                | Topology.RemoveTargetDirectoryConflict path
                | Topology.RemoveLeftoverTemporaryFile path
                | Topology.EnsureDirectory path
                | Topology.CopyVerifiedFile path -> path

            do
                for directory in acceptedStatus.Index.Values do
                    for file in directory.Files do
                        acceptedFiles[string file.RelativePath] <- file.Blake3Hash

                for entry in WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest do
                    match entry with
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, blake3Hash) -> targetFiles[string path] <- blake3Hash
                    | _ -> ()

                actions
                |> Array.iteri (fun index action ->
                    lastActionByPath[string (pathOf action)] <- index

                    match action with
                    | Topology.RemoveTrackedFile path
                    | Topology.RemoveTrackedDirectory path -> trackedRemovals.Add(string path) |> ignore
                    | _ -> ())

            let verifyFile path blake3Hash =
                let fullPath = workingPath root path

                if
                    not (File.Exists(fullPath))
                    || Directory.Exists(fullPath)
                then
                    Some $"Expected verified file '{path}' is not present."
                else
                    let bytes = File.ReadAllBytes(fullPath)

                    let actualBlake3 = Blake3Hash(ContentAddress.computeBlake3Hex bytes)

                    if actualBlake3 = blake3Hash then
                        None
                    elif Option.isSome rebaseFiles then
                        Some
                            $"Rebase stopped because '{path}' changed after the interruption. Grace left your edit in place. Keep a copy before resolving the conflict and retrying Rebase."
                    else
                        Some $"Expected verified file '{path}' changed during application."

            /// Checks the result of one action after every action has run. A later action may have replaced a removed path.
            let verifyCompletedAction index =
                let path = pathOf actions[index]
                let fullPath = workingPath root path

                let reappeared () =
                    lastActionByPath[string path] = index
                    && (File.Exists(fullPath)
                        || Directory.Exists(fullPath))

                match actions[index] with
                | Topology.RemoveTrackedFile _
                | Topology.RemoveTrackedDirectory _ -> if reappeared () then Some $"Removed predecessor '{path}' reappeared." else None
                | Topology.RemoveTargetFileConflict _
                | Topology.RemoveTargetDirectoryConflict _ ->
                    if reappeared () then
                        Some $"Removed target conflict '{path}' reappeared."
                    else
                        None
                | Topology.RemoveLeftoverTemporaryFile _ -> None
                | Topology.EnsureDirectory _ ->
                    if
                        not (Directory.Exists(fullPath))
                        || File.Exists(fullPath)
                    then
                        Some $"Created directory '{path}' changed during application."
                    else
                        None
                | Topology.CopyVerifiedFile _ -> verifyFile path targetFiles[string path]

            /// Checks everything one action will remove or overwrite, either before the first action or just before that action.
            let verifyPendingAction beforeFirstAction index =
                let path = pathOf actions[index]
                let fullPath = workingPath root path

                // A replaced path keeps its old kind until its own removal runs, and that removal checks the old entry.
                let awaitsRemoval =
                    beforeFirstAction
                    && trackedRemovals.Contains(string path)

                match actions[index] with
                | Topology.RemoveTrackedFile _ ->
                    if
                        not (File.Exists(fullPath))
                        || Directory.Exists(fullPath)
                    then
                        Some $"Tracked file '{path}' changed before removal."
                    else
                        verifyFile path acceptedFiles[string path]
                | Topology.RemoveTrackedDirectory _ ->
                    if
                        not (Directory.Exists(fullPath))
                        || File.Exists(fullPath)
                    then
                        Some $"Tracked directory '{path}' changed before removal."
                    else
                        None
                | Topology.RemoveTargetFileConflict _ ->
                    if
                        not (File.Exists(fullPath))
                        || Directory.Exists(fullPath)
                    then
                        Some $"Target file conflict '{path}' changed before replacement."
                    else
                        None
                | Topology.RemoveTargetDirectoryConflict _ ->
                    if not (Directory.Exists(fullPath))
                       || File.Exists(fullPath)
                       || (Directory.EnumerateFileSystemEntries(fullPath)
                           |> Seq.isEmpty
                           |> not) then
                        Some $"Target directory conflict '{path}' changed before replacement."
                    else
                        None
                | Topology.RemoveLeftoverTemporaryFile _ -> None
                | Topology.EnsureDirectory _ ->
                    if File.Exists(fullPath) && not awaitsRemoval then
                        Some $"Directory target '{path}' became a file before creation."
                    else
                        None
                | Topology.CopyVerifiedFile _ ->
                    if Directory.Exists(fullPath) && not awaitsRemoval then
                        Some $"File target '{path}' became a directory before copy."
                    elif not (File.Exists(fullPath)) then
                        None
                    else
                        match acceptedFiles.TryGetValue(string path) with
                        | true, blake3Hash -> verifyFile path blake3Hash
                        // Only Connect force plans to replace an untracked file. Otherwise somebody created this one after planning.
                        | false, _ when allowTargetReplacement -> None
                        | false, _ -> Some $"File '{path}' was created before copy."

            /// Checks what one action is about to remove or overwrite, so that it never destroys a concurrent edit.
            member _.VerifyPendingAction index = verifyPendingAction false index

            /// Checks every planned and retained path, either before the first action or after the last one.
            /// This reads and hashes the whole tree, so it must never run once per action.
            member _.VerifyWholeTree applied =
                let verifyAction = if applied then verifyCompletedAction else verifyPendingAction true

                let verifyRetained entry =
                    match entry with
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path when not (lastActionByPath.ContainsKey(string path)) ->
                        let fullPath = workingPath root path

                        if
                            not (Directory.Exists(fullPath))
                            || File.Exists(fullPath)
                        then
                            Some $"Retained target directory '{path}' changed during application."
                        else
                            None
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, blake3Hash) when
                        not (lastActionByPath.ContainsKey(string path))
                        && not (Set.contains path preserved)
                        ->
                        verifyFile path blake3Hash
                    | _ -> None

                seq { 0 .. actions.Length - 1 }
                |> Seq.tryPick verifyAction
                |> Option.orElseWith (fun () ->
                    WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest
                    |> Seq.tryPick verifyRetained)

        /// Applies one ordered plan. It checks the whole tree before the first action and after the last one, and before each
        /// action it checks only what that action removes or overwrites. Rebase retries leave unrelated edits for the next Save.
        let private applyPlan root preparedContent acceptedStatus allowTargetReplacement failureInjection beginMutation rebaseFiles plan =
            task {
                let checks =
                    PlanChecks(
                        root,
                        WorkingDirectoryUpdateContracts.PreparedContent.manifest preparedContent,
                        acceptedStatus,
                        plan,
                        allowTargetReplacement,
                        rebaseFiles
                    )

                let requireUnchanged =
                    function
                    | Some error -> invalidOp error
                    | None -> ()

                let mutable actionIndex = 0

                for action in Topology.Plan.actions plan do
                    failureInjection.BeforeAction actionIndex

                    if actionIndex = 0 then checks.VerifyWholeTree false |> requireUnchanged

                    checks.VerifyPendingAction actionIndex
                    |> requireUnchanged

                    beginMutation ()

                    match action with
                    | Topology.RemoveTrackedFile path ->
                        let fullPath = workingPath root path

                        if
                            not (File.Exists(fullPath))
                            || Directory.Exists(fullPath)
                        then
                            invalidOp $"Expected tracked file '{path}' changed before removal."

                        File.Delete(fullPath)
                    | Topology.RemoveTrackedDirectory path ->
                        let fullPath = workingPath root path

                        if
                            not (Directory.Exists(fullPath))
                            || File.Exists(fullPath)
                        then
                            invalidOp $"Expected tracked directory '{path}' changed before removal."

                        Directory.Delete(fullPath, false)
                    | Topology.RemoveTargetFileConflict path ->
                        let fullPath = workingPath root path

                        if
                            not (File.Exists(fullPath))
                            || Directory.Exists(fullPath)
                        then
                            invalidOp $"Expected target file conflict '{path}' changed before replacement."

                        File.Delete(fullPath)
                    | Topology.RemoveTargetDirectoryConflict path ->
                        let fullPath = workingPath root path

                        if not (Directory.Exists(fullPath))
                           || File.Exists(fullPath)
                           || (Directory.EnumerateFileSystemEntries(fullPath)
                               |> Seq.isEmpty
                               |> not) then
                            invalidOp $"Expected empty target directory conflict '{path}' changed before replacement."

                        Directory.Delete(fullPath, false)
                    | Topology.RemoveLeftoverTemporaryFile path -> File.Delete(workingPath root path)
                    | Topology.EnsureDirectory path ->
                        let fullPath = workingPath root path

                        if File.Exists(fullPath) then
                            invalidOp $"Expected directory path '{path}' became a file before creation."

                        Directory.CreateDirectory(fullPath) |> ignore
                    | Topology.CopyVerifiedFile path ->
                        let fullPath = workingPath root path

                        if Directory.Exists(fullPath) then
                            invalidOp $"Expected file path '{path}' became a directory before copy."

                        do! publishPreparedFile preparedContent path (TemporaryFile.create fullPath) fullPath

                    actionIndex <- actionIndex + 1
                    failureInjection.ThrowAt DuringApplication

                checks.VerifyWholeTree true |> requireUnchanged
            }

        /// Carries the terminal SQLite inputs after the working tree has been fully verified under the held lease.
        type VerifiedLocalRoot = private VerifiedLocalRoot of targetStatus: GraceStatus * objectMetadata: LocalDirectoryVersion array * bytesChanged: bool

        /// Names the only outcomes permitted before caller-specific SQLite completion.
        type Outcome =
            | Rejected of WorkingDirectoryUpdateContracts.Failure
            | UpdateIncomplete of WorkingDirectoryUpdateContracts.Failure
            | Verified of VerifiedLocalRoot

        /// Exposes verified-root facts only to the caller that retains the matching WDU lease.
        module VerifiedLocalRoot =
            /// Gets the complete target status accepted for the caller's later local completion transaction.
            let targetStatus (VerifiedLocalRoot (targetStatus, _, _)) = targetStatus

            /// Gets the verified object metadata for the caller's later local completion transaction.
            let objectMetadata (VerifiedLocalRoot (_, objectMetadata, _)) = objectMetadata

            /// Gets whether application changed bytes or adopted a retained exact operation.
            let bytesChanged (VerifiedLocalRoot (_, _, bytesChanged)) = bytesChanged

        /// Verifies one object-cache file against its prepared BLAKE3 bytes.
        let private verifyPublishedObject path blake3Hash =
            if not (File.Exists(path)) || Directory.Exists(path) then
                Error $"Published object '{path}' is missing or is not a file."
            else
                let bytes = File.ReadAllBytes(path)

                let actualBlake3 = Blake3Hash(ContentAddress.computeBlake3Hex bytes)

                if actualBlake3 = blake3Hash then
                    Ok()
                else
                    Error $"Published object '{path}' failed BLAKE3 verification."

        /// Keeps a cached object that already holds the right bytes and flushes it, because Save copies objects into the cache without a flush.
        /// Returns false when the object must be published instead, including when it cannot be read or flushed.
        let private tryKeepCachedObject path blake3Hash =
            try
                match verifyPublishedObject path blake3Hash with
                | Error _ -> false
                | Ok () ->
                    // Flush(true) does nothing on a handle opened only for reading.
                    use cachedObject = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)
                    cachedObject.Flush(true)
                    true
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

        /// Makes sure every required object is in the cache with the right bytes before any mutable local admission fact can authorize application.
        let private publishObjects
            (preparedContent: WorkingDirectoryUpdateContracts.PreparedContent)
            (objectMetadata: LocalDirectoryVersion array)
            (failureInjection: FailureInjection)
            =
            task {
                let mutable error = None
                let mutable directoryIndex = 0

                while directoryIndex < objectMetadata.Length
                      && Option.isNone error do
                    let directory = objectMetadata[directoryIndex]
                    let files = directory.Files |> Seq.toArray
                    let mutable fileIndex = 0

                    while fileIndex < files.Length && Option.isNone error do
                        let file = files[fileIndex]

                        let objectPath =
                            Path.Combine(
                                Current().ObjectDirectory,
                                string file.RelativePath,
                                Services.getLocalObjectCacheFileName file.RelativePath file.Sha256Hash file.Blake3Hash
                            )

                        try
                            if not (tryKeepCachedObject objectPath file.Blake3Hash) then
                                // Object names are already long, so the temporary name must stay short.
                                do! publishPreparedFile preparedContent file.RelativePath $"{objectPath}.wdu-{Guid.NewGuid():N}.tmp" objectPath
                                failureInjection.ThrowAt AfterObjectPublication

                                match verifyPublishedObject objectPath file.Blake3Hash with
                                | Ok () -> ()
                                | Error publishError -> error <- Some publishError
                        with
                        | ex -> error <- Some ex.Message

                        fileIndex <- fileIndex + 1

                    directoryIndex <- directoryIndex + 1

                return error
            }

        /// Compares the full rooted status identity used to reject stale post-publication planning facts.
        let internal statusFingerprintMatches (accepted: GraceStatus) (fresh: GraceStatus) =
            let fileMatches (left: LocalFileVersion) (right: LocalFileVersion) =
                left.RelativePath = right.RelativePath
                && left.Sha256Hash = right.Sha256Hash
                && left.Blake3Hash = right.Blake3Hash
                && left.IsBinary = right.IsBinary
                && left.Size = right.Size
                && left.UploadedToObjectStorage = right.UploadedToObjectStorage

            let directoryMatches (left: LocalDirectoryVersion) (right: LocalDirectoryVersion) =
                left.DirectoryVersionId = right.DirectoryVersionId
                && left.OwnerId = right.OwnerId
                && left.OrganizationId = right.OrganizationId
                && left.RepositoryId = right.RepositoryId
                && left.RelativePath = right.RelativePath
                && left.Sha256Hash = right.Sha256Hash
                && left.Blake3Hash = right.Blake3Hash
                && left.Size = right.Size
                && Seq.forall2 (=) left.Directories right.Directories
                && left.Files.Count = right.Files.Count
                && Seq.forall2 fileMatches left.Files right.Files

            accepted.RootDirectoryId = fresh.RootDirectoryId
            && accepted.RootDirectorySha256Hash = fresh.RootDirectorySha256Hash
            && accepted.RootDirectoryBlake3Hash = fresh.RootDirectoryBlake3Hash
            && accepted.Index.Count = fresh.Index.Count
            && (accepted.Index
                |> Seq.forall (fun entry ->
                    match fresh.Index.TryGetValue entry.Key with
                    | true, directory -> directoryMatches entry.Value directory
                    | false, _ -> false))

        /// Returns whether every tracked path still has its accepted kind and bytes and no new target path exists.
        let private predecessorIsIntact root manifest (acceptedStatus: GraceStatus) =
            let hasAcceptedBytes (file: LocalFileVersion) =
                let fullPath = workingPath root file.RelativePath

                File.Exists(fullPath)
                && Blake3Hash(ContentAddress.computeBlake3Hex (File.ReadAllBytes(fullPath))) = file.Blake3Hash

            let trackedPaths = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            for directory in acceptedStatus.Index.Values do
                trackedPaths.Add(string directory.RelativePath)
                |> ignore

                for file in directory.Files do
                    trackedPaths.Add(string file.RelativePath)
                    |> ignore

            try
                acceptedStatus.Index.Values
                |> Seq.forall (fun directory ->
                    Directory.Exists(workingPath root directory.RelativePath)
                    && directory.Files |> Seq.forall hasAcceptedBytes)
                && WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest
                   |> Seq.forall (function
                       | WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory path
                       | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, _, _) ->
                           trackedPaths.Contains(string path)
                           || not (Path.Exists(workingPath root path)))
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

        /// Refuses this attempt before it changes the working tree, and removes only the marker token that it created.
        /// A retry keeps the marker unless the tree is untouched, because only the marker explains a half changed tree.
        let private rejectAndClean root manifest acceptedStatus exactAdoption scope attemptToken reason =
            task {
                if not exactAdoption
                   || predecessorIsIntact root manifest acceptedStatus then
                    let! _ = WorkingDirectoryUpdateCoordination.Marker.tryRemoveOwned scope attemptToken
                    ()

                return Rejected(failure reason)
            }

        /// Save the filtered read-only marker before the first working-tree write, or before committing an already matching tree.
        let private persistFilteredConnect operation =
            if WorkingDirectoryUpdateContracts.Operation.callerKind operation = WorkingDirectoryUpdateContracts.CallerKind.Connect then
                let configuration = Current()

                if configuration.FilteredReferenceId <> Guid.Empty then
                    updateConfiguration configuration

        /// A matching Rebase already saved these exact files. Even an empty set distinguishes a retry from another operation.
        let private retainedRebaseFiles dbPath operation revision (accepted: GraceStatus) manifest =
            match LocalStateDb.readRebaseRecovery dbPath with
            | Some pending when
                not pending.Applied
                && pending.Revision = revision
                && pending.OperationId = WorkingDirectoryUpdateContracts.Operation.value operation
                ->
                let files =
                    accepted.Index.Values
                    |> Seq.collect (fun directory -> directory.Files)
                    |> Seq.map (fun file -> file.RelativePath, (file.Sha256Hash, file.Blake3Hash))
                    |> Map.ofSeq

                WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest
                |> Seq.choose (function
                    | WorkingDirectoryUpdateContracts.PreparedManifestEntry.File (path, sha, blake) when files.TryFind path = Some(sha, blake) -> Some path
                    | _ -> None)
                |> Set.ofSeq
                |> Some
            | _ -> None

        /// Performs final admission and application from only facts reread after object publication.
        let run
            request
            acceptedStatus
            targetStatus
            (objectMetadata: LocalDirectoryVersion array)
            (manifest: WorkingDirectoryUpdateContracts.PreparedManifest)
            (root: string)
            (dbPath: string)
            (acceptedRevision: int64)
            (scope: WorkingDirectoryUpdateCoordination.Scope)
            (attemptToken: WorkingDirectoryUpdateContracts.AttemptToken)
            (exactAdoption: bool)
            (allowTargetReplacement: bool)
            (cancellationToken: CancellationToken)
            (failureInjection: FailureInjection)
            =
            task {
                let target = WorkingDirectoryUpdateContracts.Request.target request
                let operation = WorkingDirectoryUpdateContracts.Request.operation request
                let preparedContent = WorkingDirectoryUpdateContracts.Request.preparedContent request
                let rejectAndClean = rejectAndClean root manifest acceptedStatus exactAdoption

                // Force approves replacing what was there before the update started. In a retry, a different entry may be newer work, so force does not apply.
                let allowTargetReplacement = allowTargetReplacement && not exactAdoption
                let mutable mutationStarted = false

                try
                    match! publishObjects preparedContent objectMetadata failureInjection with
                    | Some publishError -> return! rejectAndClean scope attemptToken publishError
                    | None ->
                        let! revisionBefore = LocalStateDb.readLocalStatusRevisionReadOnly dbPath

                        let! freshStatusResult =
                            readAdmissibleStatusSnapshot
                                dbPath
                                (Current().OwnerId)
                                (Current().OrganizationId)
                                (WorkingDirectoryUpdateContracts.Target.repositoryId target)
                                operation

                        let! revisionAfter = LocalStateDb.readLocalStatusRevisionReadOnly dbPath
                        let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation
                        let! markerInspection = WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation
                        let! markerEvidence = WorkingDirectoryUpdateCoordination.Marker.readEvidence scope

                        let markerMatchesAttempt =
                            match markerInspection, markerEvidence with
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch, Some evidence ->
                                evidence.AttemptToken = WorkingDirectoryUpdateContracts.AttemptToken.value attemptToken
                            | _ -> false

                        match freshStatusResult with
                        | Error error -> return! rejectAndClean scope attemptToken error
                        | Ok freshStatus when
                            revisionBefore <> acceptedRevision
                            || revisionAfter <> acceptedRevision
                            ->
                            return! rejectAndClean scope attemptToken "Local status changed while prepared objects were being published."
                        | Ok freshStatus when not (statusFingerprintMatches acceptedStatus freshStatus) ->
                            return! rejectAndClean scope attemptToken "Local status fingerprint changed while prepared objects were being published."
                        | Ok _ when completion.IsSome ->
                            return! rejectAndClean scope attemptToken "Working Directory Update completion changed while prepared objects were being published."
                        | Ok _ when not markerMatchesAttempt ->
                            return!
                                rejectAndClean
                                    scope
                                    attemptToken
                                    "Working Directory Update marker evidence changed while prepared objects were being published."
                        | Ok freshStatus ->
                            let rebaseFiles =
                                if exactAdoption
                                   && WorkingDirectoryUpdateContracts.Operation.callerKind operation = WorkingDirectoryUpdateContracts.CallerKind.Branch then
                                    retainedRebaseFiles dbPath operation acceptedRevision freshStatus manifest
                                else
                                    None

                            let preserved = rebaseFiles |> Option.defaultValue Set.empty

                            let planning =
                                if allowTargetReplacement then Topology.planConnectForce freshStatus manifest
                                elif exactAdoption then Topology.planRetry preserved freshStatus manifest
                                else Topology.plan freshStatus manifest

                            match! planning with
                            | Topology.Rejected rejection ->
                                return!
                                    rejectAndClean
                                        scope
                                        attemptToken
                                        $"Path '{Topology.Rejection.path rejection}' is {Topology.Rejection.classification rejection}."
                            | Topology.Planned plan ->
                                failureInjection.ThrowAt BeforeMutation
                                cancellationToken.ThrowIfCancellationRequested()

                                let beginMutation () =
                                    if not mutationStarted then
                                        persistFilteredConnect operation
                                        mutationStarted <- true

                                do! applyPlan root preparedContent freshStatus allowTargetReplacement failureInjection beginMutation rebaseFiles plan

                                failureInjection.ThrowAt BeforeTargetVerification

                                match! verifyApplication preserved root manifest with
                                | Error verifyError when not mutationStarted -> return! rejectAndClean scope attemptToken verifyError
                                | Error verifyError -> return UpdateIncomplete(failure verifyError)
                                | Ok writeTimes ->
                                    if not mutationStarted then persistFilteredConnect operation
                                    Services.recordVerifiedWriteTimes writeTimes targetStatus

                                    let changed =
                                        exactAdoption
                                        || not (Topology.Plan.actions plan |> List.isEmpty)

                                    return Verified(VerifiedLocalRoot(targetStatus, objectMetadata, changed))
                with
                | :? OperationCanceledException as ex when not mutationStarted -> return! rejectAndClean scope attemptToken ex.Message
                | ex when mutationStarted -> return UpdateIncomplete(failure ex.Message)
                | ex -> return! rejectAndClean scope attemptToken ex.Message
            }

    /// Shares the established exact-root terminal transaction between DirectoryVersion Branch switching and Connect.
    module private BranchTransaction =
        /// Preserves the existing Branch test-facing effect-boundary type while the application stage remains private.
        type FailurePoint = LocalApplication.FailurePoint

        /// Preserves the existing Branch test-facing deterministic effect controls.
        type FailureInjection = LocalApplication.FailureInjection

        /// Uses normal effects while retaining the Branch test-facing injection name.
        let none = LocalApplication.none

        /// Preserves existing Branch test-facing failure-point names.
        let BeforeMutation = LocalApplication.BeforeMutation

        /// Preserves existing Branch test-facing failure-point names.
        let AfterObjectPublication = LocalApplication.AfterObjectPublication

        /// Preserves existing Branch test-facing failure-point names.
        let DuringApplication = LocalApplication.DuringApplication

        /// Preserves existing Branch test-facing failure-point names.
        let BeforeCommit = LocalApplication.BeforeCommit

        /// Preserves existing Branch test-facing failure-point names.
        let AfterCommit = LocalApplication.AfterCommit

        /// Preserves existing Branch test-facing failure-point names.
        let MarkerCleanup = LocalApplication.MarkerCleanup

        /// Injects a failure immediately before Reference terminal recording in focused tests.
        let BeforeTerminalRecording = LocalApplication.BeforeTerminalRecording

        /// Creates the private outcome failure consumed by the preserved DirectoryVersion terminal behavior.
        let private failure = LocalApplication.failure

        /// Reuses complete target verification for terminal exact replay without changing its public outcome.
        let private verifyTarget = LocalApplication.verifyTarget

        /// Runs one complete exact-root update with caller-selected terminal completion details.
        let private runAtRevisionCoreImpl
            (request: WorkingDirectoryUpdateContracts.Request)
            (currentStatus: GraceStatus)
            (targetStatus: GraceStatus)
            (objectMetadata: LocalDirectoryVersion array)
            (manifest: WorkingDirectoryUpdateContracts.PreparedManifest)
            (root: string)
            (dbPath: string)
            (acceptedRevision: int64)
            (completionDetails: LocalStateDb.WorkingDirectoryUpdateCompletionDetails)
            (allowTargetReplacement: bool)
            (cancellationToken: CancellationToken)
            (failureInjection: FailureInjection)
            =
            task {
                let target = WorkingDirectoryUpdateContracts.Request.target request
                let operation = WorkingDirectoryUpdateContracts.Request.operation request
                let preparedContent = WorkingDirectoryUpdateContracts.Request.preparedContent request
                let attemptToken = WorkingDirectoryUpdateContracts.AttemptToken.create ()
                let mutable mutationStarted = false
                let mutable verifiedRoot = false
                let mutable verifiedBytesChanged = false
                let mutable committed = false

                try
                    match! LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation with
                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal ->
                        match WorkingDirectoryUpdateCoordination.Scope.create (WorkingDirectoryUpdateContracts.Target.repositoryId target) root with
                        | Error error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure error)
                        | Ok scope ->
                            try
                                use! lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken

                                match! LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation with
                                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal ->
                                    let! freshStatusResult =
                                        readAdmissibleStatusSnapshot
                                            dbPath
                                            (Current().OwnerId)
                                            (Current().OrganizationId)
                                            (WorkingDirectoryUpdateContracts.Target.repositoryId target)
                                            operation

                                    match freshStatusResult with
                                    | Error error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure error)
                                    | Ok freshStatus when
                                        freshStatus.Index.Count
                                        <> targetStatus.Index.Count
                                        ->
                                        return
                                            WorkingDirectoryUpdateContracts.Outcome.Rejected(
                                                failure "Terminal update facts no longer describe the complete local status."
                                            )
                                    | Ok freshStatus ->
                                        let statusMatchesTarget =
                                            targetStatus.Index
                                            |> Seq.forall (fun pair ->
                                                match freshStatus.Index.TryGetValue pair.Key with
                                                | true, actual -> actual.DirectoryVersionId = pair.Value.DirectoryVersionId
                                                | _ -> false)

                                        if not statusMatchesTarget then
                                            return
                                                WorkingDirectoryUpdateContracts.Outcome.Rejected(
                                                    failure "Terminal update facts no longer describe the complete local status."
                                                )
                                        else
                                            match! verifyTarget root manifest with
                                            | Error error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure error)
                                            | Ok _ ->
                                                let receipt =
                                                    WorkingDirectoryUpdateContracts.Receipt.create target operation false
                                                    |> Result.defaultWith invalidOp

                                                return WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
                                | _ ->
                                    return
                                        WorkingDirectoryUpdateContracts.Outcome.Rejected(
                                            failure "Terminal update facts were superseded while waiting for the Working Directory Update lease."
                                        )
                            with
                            | :? OperationCanceledException as ex -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure ex.Message)
                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                        return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure "An exact-root update cannot adopt pending finalization state.")
                    | None ->
                        match WorkingDirectoryUpdateCoordination.Scope.create (WorkingDirectoryUpdateContracts.Target.repositoryId target) root with
                        | Error error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure error)
                        | Ok scope ->
                            use! lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
                            let! revisionBeforeRead = LocalStateDb.readLocalStatusRevisionReadOnly dbPath

                            let! freshStatusResult =
                                readAdmissibleStatusSnapshot
                                    dbPath
                                    (Current().OwnerId)
                                    (Current().OrganizationId)
                                    (WorkingDirectoryUpdateContracts.Target.repositoryId target)
                                    operation

                            let! revisionAfterRead = LocalStateDb.readLocalStatusRevisionReadOnly dbPath

                            let gateError =
                                if revisionBeforeRead <> acceptedRevision
                                   || revisionAfterRead <> acceptedRevision then
                                    Some "Local status changed while the selected exact root was being prepared."
                                else
                                    match freshStatusResult with
                                    | Ok _ -> None
                                    | Error error -> Some error

                            let freshStatus =
                                freshStatusResult
                                |> Result.defaultValue currentStatus

                            let! markerInspection =
                                match gateError with
                                | Some _ -> Task.FromResult WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                | None -> WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation

                            let! admittedMarkerInspection =
                                task {
                                    match markerInspection with
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                        match! WorkingDirectoryUpdateCoordination.Marker.readEvidence scope with
                                        | Some evidence ->
                                            let! isTerminal = LocalStateDb.hasTerminalWorkingDirectoryUpdateEvidence dbPath evidence.OperationId evidence.Target

                                            if isTerminal then
                                                let! cleanup =
                                                    WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                                        scope
                                                        evidence.OperationId
                                                        evidence.Target
                                                        File.Delete

                                                return
                                                    if cleanup = WorkingDirectoryUpdateCoordination.MarkerCleanup.ExactMatchCleaned then
                                                        WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                                                    else
                                                        markerInspection
                                            else
                                                return markerInspection
                                        | None -> return markerInspection
                                    | _ -> return markerInspection
                                }

                            match admittedMarkerInspection with
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Unreadable
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                return
                                    WorkingDirectoryUpdateContracts.Outcome.Rejected(
                                        failure (
                                            gateError
                                            |> Option.defaultValue $"Working Directory Update marker evidence is {markerInspection}."
                                        )
                                    )
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch ->
                                match validateAdmissibleStatus operation freshStatus, LocalStateDb.validateCompleteStatusTree targetStatus with
                                | Error error, _
                                | _, Error error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure error)
                                | Ok (), Ok () ->
                                    let marker =
                                        WorkingDirectoryUpdateCoordination.Marker.create scope attemptToken target operation
                                        |> Result.defaultWith invalidOp

                                    do! WorkingDirectoryUpdateCoordination.Marker.write scope marker

                                    let exactAdoption = admittedMarkerInspection = WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch

                                    match!
                                        LocalApplication.run
                                            request
                                            freshStatus
                                            targetStatus
                                            objectMetadata
                                            manifest
                                            root
                                            dbPath
                                            acceptedRevision
                                            scope
                                            attemptToken
                                            exactAdoption
                                            allowTargetReplacement
                                            cancellationToken
                                            failureInjection
                                        with
                                    | LocalApplication.Rejected error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected error
                                    | LocalApplication.UpdateIncomplete error -> return WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete error
                                    | LocalApplication.Verified localRoot ->
                                        verifiedRoot <- true
                                        verifiedBytesChanged <- LocalApplication.VerifiedLocalRoot.bytesChanged localRoot

                                        let! _ =
                                            LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit
                                                dbPath
                                                (LocalApplication.VerifiedLocalRoot.targetStatus localRoot)
                                                (LocalApplication.VerifiedLocalRoot.objectMetadata localRoot)
                                                completionDetails
                                                target
                                                operation
                                                (fun () -> failureInjection.ThrowAt BeforeCommit)

                                        committed <- true
                                        failureInjection.ThrowAt AfterCommit
                                        do! WorkingDirectoryUpdateCoordination.Sidecar.write scope operation
                                        failureInjection.ThrowAt MarkerCleanup

                                        let! _ =
                                            WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                                scope
                                                (WorkingDirectoryUpdateContracts.Operation.value operation)
                                                (WorkingDirectoryUpdateContracts.Target.canonical target)
                                                failureInjection.DeleteMarker

                                        let receipt =
                                            WorkingDirectoryUpdateContracts.Receipt.create
                                                target
                                                operation
                                                (LocalApplication.VerifiedLocalRoot.bytesChanged localRoot)
                                            |> Result.defaultWith invalidOp

                                        return
                                            if WorkingDirectoryUpdateContracts.Receipt.bytesChanged receipt then
                                                WorkingDirectoryUpdateContracts.Outcome.Updated receipt
                                            else
                                                WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt

                with
                | ex when committed ->
                    let receipt =
                        WorkingDirectoryUpdateContracts.Receipt.create target operation verifiedBytesChanged
                        |> Result.defaultWith invalidOp

                    return
                        if verifiedBytesChanged then
                            WorkingDirectoryUpdateContracts.Outcome.Updated receipt
                        else
                            WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
                | ex when verifiedRoot -> return WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete(failure ex.Message)
                | ex when mutationStarted -> return WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete(failure ex.Message)
                | ex -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure ex.Message)
            }

        /// Disposes immutable prepared bytes after every terminal outcome without changing the local-application result.
        let private runAtRevisionCore
            request
            currentStatus
            targetStatus
            objectMetadata
            manifest
            root
            dbPath
            acceptedRevision
            completionDetails
            allowTargetReplacement
            cancellationToken
            failureInjection
            =
            task {
                let preparedContent = WorkingDirectoryUpdateContracts.Request.preparedContent request

                try
                    return!
                        runAtRevisionCoreImpl
                            request
                            currentStatus
                            targetStatus
                            objectMetadata
                            manifest
                            root
                            dbPath
                            acceptedRevision
                            completionDetails
                            allowTargetReplacement
                            cancellationToken
                            failureInjection
                finally
                    WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
            }

        /// Projects cancellation before lease admission as a non-mutating rejected Working Directory Update.
        let runAtRevision
            request
            currentStatus
            targetStatus
            objectMetadata
            manifest
            root
            dbPath
            acceptedRevision
            completionDetails
            allowTargetReplacement
            cancellationToken
            failureInjection
            =
            task {
                try
                    return!
                        runAtRevisionCore
                            request
                            currentStatus
                            targetStatus
                            objectMetadata
                            manifest
                            root
                            dbPath
                            acceptedRevision
                            completionDetails
                            allowTargetReplacement
                            cancellationToken
                            failureInjection
                with
                | :? OperationCanceledException as ex -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(failure ex.Message)
            }

        /// Runs a prepared update against the local-status revision current at direct invocation time.
        let run
            request
            currentStatus
            targetStatus
            objectMetadata
            manifest
            root
            dbPath
            completionDetails
            allowTargetReplacement
            cancellationToken
            failureInjection
            =
            task {
                let! acceptedRevision = LocalStateDb.readLocalStatusRevisionReadOnly dbPath

                return!
                    runAtRevision
                        request
                        currentStatus
                        targetStatus
                        objectMetadata
                        manifest
                        root
                        dbPath
                        acceptedRevision
                        completionDetails
                        allowTargetReplacement
                        cancellationToken
                        failureInjection
            }

    /// Names the private non-durable local completion evidence returned by the sole Branch transaction.
    type internal LocalCompletion =
        | DirectoryVersionTerminal of WorkingDirectoryUpdateContracts.Receipt
        | ReferencePending of WorkingDirectoryUpdateContracts.Receipt

    /// Names the only Reference publication outcomes permitted after verified local completion has been persisted.
    type internal ReferenceFinalization =
        | ReferenceTerminal of WorkingDirectoryUpdateContracts.Receipt
        | ReferenceIncomplete of WorkingDirectoryUpdateContracts.Receipt * WorkingDirectoryUpdateContracts.Failure

    /// Names the only private outcomes returned by the five-input Branch transaction.
    type internal RunOutcome =
        | Completed of LocalCompletion
        | Finalized of ReferenceFinalization
        | Rejected of WorkingDirectoryUpdateContracts.Failure
        | UpdateIncomplete of WorkingDirectoryUpdateContracts.Failure

    /// Creates a classified transaction failure without exposing a caller-provided completion callback.
    let private transactionFailure reason =
        WorkingDirectoryUpdateContracts.Failure.create reason
        |> Result.defaultWith invalidOp

    /// Projects the preserved DirectoryVersion transaction result into the private five-input transaction result.
    let private directoryVersionResult =
        function
        | WorkingDirectoryUpdateContracts.Outcome.Updated receipt -> Completed(DirectoryVersionTerminal receipt)
        | WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt -> Completed(DirectoryVersionTerminal receipt)
        | WorkingDirectoryUpdateContracts.Outcome.Rejected error -> Rejected error
        | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete error -> UpdateIncomplete error
        | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete (_, error) -> UpdateIncomplete error

    /// Converts a Reference finalization result into the established CLI outcome without widening its internal state space.
    let private projectReferenceFinalization =
        function
        | ReferenceTerminal receipt ->
            if WorkingDirectoryUpdateContracts.Receipt.bytesChanged receipt then
                WorkingDirectoryUpdateContracts.Outcome.Updated receipt
            else
                WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
        | ReferenceIncomplete (receipt, failure) -> WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(receipt, failure)

    /// Projects the private five-input result to the established Branch command outcome after Reference finalization is complete.
    let internal projectRunOutcome =
        function
        | Completed (DirectoryVersionTerminal receipt) ->
            if WorkingDirectoryUpdateContracts.Receipt.bytesChanged receipt then
                WorkingDirectoryUpdateContracts.Outcome.Updated receipt
            else
                WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
        | Completed (ReferencePending receipt) ->
            WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(
                receipt,
                transactionFailure "Reference completion remained pending without a finalization result."
            )
        | Finalized finalization -> projectReferenceFinalization finalization
        | Rejected failure -> WorkingDirectoryUpdateContracts.Outcome.Rejected failure
        | UpdateIncomplete failure -> WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure

    /// Adds repair guidance without reporting an unterminalized Reference completion as success.
    let private referenceIncomplete receipt reason =
        ReferenceIncomplete(receipt, transactionFailure $"{reason} Run `grace doctor --repair-local-state` before retrying the Branch switch.")

    /// Reads Branch configuration from disk so stale process state cannot decide Reference publication.
    let private readDurableBranchConfiguration () =
        try
            resetConfiguration ()
            Ok(Current())
        with
        | ex -> Error ex.Message

    /// Publishes only the selected Branch identity and clears the display name that pending facts cannot reconstruct.
    let private publishSelectedBranch selectedBranchId =
        try
            let configuration = Current()
            configuration.BranchId <- selectedBranchId
            configuration.BranchName <- String.Empty
            updateConfiguration configuration
            resetConfiguration ()

            let reread = Current()

            if reread.BranchId = selectedBranchId then
                Ok()
            else
                Error "Branch configuration did not retain the selected Branch identity."
        with
        | ex -> Error ex.Message

    /// Finalizes one Reference pending row while its caller retains the matching WDU lease.
    let private finalizeReferenceCompletionUnderLease scope receipt (cancellationToken: CancellationToken) beforeTerminalRecording =
        task {
            let target = WorkingDirectoryUpdateContracts.Receipt.target receipt
            let operation = WorkingDirectoryUpdateContracts.Receipt.operation receipt
            let mutable firstWriteStarted = false

            let throwIfCancellationStillControls () = if not firstWriteStarted then cancellationToken.ThrowIfCancellationRequested()

            let unchangedTerminal () =
                WorkingDirectoryUpdateContracts.Receipt.create target operation false
                |> Result.defaultWith invalidOp
                |> ReferenceTerminal

            try
                match! LocalStateDb.readWorkingDirectoryUpdateCompletion (Current().GraceStatusFile) target operation with
                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal -> return unchangedTerminal ()
                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                    match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization (Current().GraceStatusFile) with
                    | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingBranchFinalization (persistedTarget,
                                                                                                              persistedOperation,
                                                                                                              previousBranchId,
                                                                                                              WorkingDirectoryUpdateContracts.BranchSelection.Reference _)) when
                        WorkingDirectoryUpdateContracts.Target.canonical persistedTarget = WorkingDirectoryUpdateContracts.Target.canonical target
                        && WorkingDirectoryUpdateContracts.Operation.value persistedOperation = WorkingDirectoryUpdateContracts.Operation.value operation
                        ->
                        let! marker = WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation

                        let! markerResult =
                            task {
                                match marker with
                                | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation
                                | WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                | WorkingDirectoryUpdateCoordination.MarkerInspection.Unreadable ->
                                    return Error $"Reference finalization retained marker evidence: {marker}."
                                | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch ->
                                    throwIfCancellationStillControls ()
                                    firstWriteStarted <- true

                                    let! cleanup =
                                        WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                            scope
                                            (WorkingDirectoryUpdateContracts.Operation.value operation)
                                            (WorkingDirectoryUpdateContracts.Target.canonical target)
                                            File.Delete

                                    match cleanup with
                                    | WorkingDirectoryUpdateCoordination.MarkerCleanup.ExactMatchCleaned
                                    | WorkingDirectoryUpdateCoordination.MarkerCleanup.NoMarker -> return Ok()
                                    | result -> return Error $"Reference finalization could not clean its exact marker evidence: {result}."
                                | WorkingDirectoryUpdateCoordination.MarkerInspection.Missing -> return Ok()
                            }

                        match markerResult with
                        | Error error -> return referenceIncomplete receipt error
                        | Ok () ->
                            let branchResult =
                                match readDurableBranchConfiguration () with
                                | Error error -> Error $"Reference finalization could not read Branch configuration: {error}."
                                | Ok configuration when configuration.BranchId = WorkingDirectoryUpdateContracts.Target.branchId target -> Ok()
                                | Ok configuration when configuration.BranchId = previousBranchId ->
                                    throwIfCancellationStillControls ()
                                    firstWriteStarted <- true

                                    match publishSelectedBranch (WorkingDirectoryUpdateContracts.Target.branchId target) with
                                    | Ok () -> Ok()
                                    | Error error -> Error $"Reference finalization could not publish the selected Branch: {error}."
                                | Ok _ -> Error "Reference finalization found a third Branch identity and left the pending completion unchanged."

                            match branchResult with
                            | Error error -> return referenceIncomplete receipt error
                            | Ok () ->
                                match readDurableBranchConfiguration () with
                                | Ok configuration when configuration.BranchId = WorkingDirectoryUpdateContracts.Target.branchId target ->
                                    throwIfCancellationStillControls ()
                                    firstWriteStarted <- true

                                    do!
                                        LocalStateDb.finalizeWorkingDirectoryUpdateCompletionWithBeforeTerminalRecording
                                            configuration.GraceStatusFile
                                            target
                                            operation
                                            beforeTerminalRecording

                                    return ReferenceTerminal receipt
                                | Ok _ ->
                                    return
                                        referenceIncomplete
                                            receipt
                                            "Reference finalization could not durably reread the selected Branch before terminal recording."
                                | Error error ->
                                    return referenceIncomplete receipt $"Reference finalization could not durably reread Branch configuration: {error}."
                    | None ->
                        match! LocalStateDb.readWorkingDirectoryUpdateCompletion (Current().GraceStatusFile) target operation with
                        | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal -> return unchangedTerminal ()
                        | _ -> return referenceIncomplete receipt "The persisted Reference completion disappeared before finalization."
                    | Some _ -> return referenceIncomplete receipt "The persisted pending finalization does not match this Reference completion."
                | None -> return referenceIncomplete receipt "The persisted Reference completion is missing."
            with
            | :? OperationCanceledException -> return referenceIncomplete receipt "Reference finalization was canceled before its first applicable write."
            | ex -> return referenceIncomplete receipt $"Reference finalization failed: {ex.Message}"
        }

    /// Acquires the WDU lease before entering the shared Reference completion effect sequence.
    let private finalizeReferenceCompletion receipt (cancellationToken: CancellationToken) beforeTerminalRecording =
        task {
            let target = WorkingDirectoryUpdateContracts.Receipt.target receipt

            try
                match WorkingDirectoryUpdateCoordination.Scope.create (WorkingDirectoryUpdateContracts.Target.repositoryId target) (Current().RootDirectory)
                    with
                | Error error -> return referenceIncomplete receipt error
                | Ok scope ->
                    use! _lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
                    return! finalizeReferenceCompletionUnderLease scope receipt cancellationToken beforeTerminalRecording
            with
            | :? OperationCanceledException -> return referenceIncomplete receipt "Reference finalization was canceled before its first applicable write."
            | ex -> return referenceIncomplete receipt $"Reference finalization failed: {ex.Message}"
        }

    /// Verifies that SQLite still describes the complete selected root recorded by one pending Reference target.
    let private statusMatchesTarget target (status: GraceStatus) =
        status.RootDirectoryId = WorkingDirectoryUpdateContracts.Target.rootDirectoryVersionId target
        && status.RootDirectorySha256Hash = WorkingDirectoryUpdateContracts.Target.sha256Hash target
        && status.RootDirectoryBlake3Hash = WorkingDirectoryUpdateContracts.Target.blake3Hash target
        && match status.Index.TryGetValue status.RootDirectoryId with
           | true, root ->
               root.RepositoryId = WorkingDirectoryUpdateContracts.Target.repositoryId target
               && root.DirectoryVersionId = status.RootDirectoryId
               && root.Sha256Hash = status.RootDirectorySha256Hash
               && root.Blake3Hash = status.RootDirectoryBlake3Hash
           | _ -> false

    /// Hashes every tracked file and requires its current BLAKE3 bytes to match the selected status independently of timestamps.
    let private trackedFilesMatchExactBytes localRoot (status: GraceStatus) =
        let mutable matches = true

        for directoryVersion in status.Index.Values do
            for fileVersion in directoryVersion.Files do
                let fullPath =
                    Path.Combine(
                        localRoot,
                        (string fileVersion.RelativePath)
                            .Replace('/', Path.DirectorySeparatorChar)
                    )
                    |> Path.GetFullPath

                if not (Services.isPathWithinDirectoryWithComparison StringComparison.OrdinalIgnoreCase localRoot fullPath)
                   || not (File.Exists(fullPath))
                   || Directory.Exists(fullPath)
                   || (File.ReadAllBytes(fullPath)
                       |> ContentAddress.computeBlake3Hex
                       |> Blake3Hash)
                      <> fileVersion.Blake3Hash then
                    matches <- false

        matches

    /// Completes Doctor's applicable pending Reference only after lease-held persisted-state and exact-byte validation.
    let internal repairPendingReferenceFinalization (cancellationToken: CancellationToken) =
        task {
            let initialConfiguration =
                match readDurableBranchConfiguration () with
                | Ok configuration -> configuration
                | Error error -> invalidOp $"Doctor could not read durable WDU configuration before acquiring its lease: {error}."

            let localStatePath = initialConfiguration.GraceStatusFile

            match WorkingDirectoryUpdateCoordination.Scope.create initialConfiguration.RepositoryId initialConfiguration.RootDirectory with
            | Error error -> return invalidOp error
            | Ok scope ->
                use! _lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken

                let configuration =
                    match readDurableBranchConfiguration () with
                    | Ok configuration -> configuration
                    | Error error -> invalidOp $"Doctor could not reread durable Branch configuration: {error}."

                let durableScope =
                    WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                    |> Result.defaultWith (fun error -> invalidOp $"Doctor found invalid durable WDU configuration: {error}.")

                if
                    configuration.RepositoryId
                    <> initialConfiguration.RepositoryId
                    || WorkingDirectoryUpdateCoordination.Scope.value durableScope
                       <> WorkingDirectoryUpdateCoordination.Scope.value scope
                    || not (String.Equals(configuration.GraceStatusFile, localStatePath, StringComparison.OrdinalIgnoreCase))
                then
                    invalidOp "Doctor found configuration drift while waiting for the WDU lease."

                let inspection = LocalStateDb.inspectReadOnly localStatePath

                let canContainPendingCompletion =
                    inspection.OpenedReadOnly
                    && inspection.SchemaVersion = Some LocalStateDb.SchemaVersion
                    && Array.isEmpty inspection.MissingRequiredTables
                    && Array.isEmpty inspection.MissingRequiredIndexes
                    && inspection.IntegrityCheckRows.Length = 1
                    && String.Equals(inspection.IntegrityCheckRows[0], "ok", StringComparison.OrdinalIgnoreCase)
                    && Array.isEmpty inspection.ForeignKeyViolations

                if not canContainPendingCompletion then
                    return None
                else
                    match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization localStatePath with
                    | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingBranchFinalization (target,
                                                                                                              operation,
                                                                                                              _,
                                                                                                              WorkingDirectoryUpdateContracts.BranchSelection.Reference _)) ->
                        let receipt =
                            WorkingDirectoryUpdateContracts.Receipt.create target operation true
                            |> Result.defaultWith invalidOp

                        let incomplete reason =
                            referenceIncomplete receipt reason
                            |> projectReferenceFinalization
                            |> Some

                        if WorkingDirectoryUpdateContracts.Target.repositoryId target
                           <> configuration.RepositoryId then
                            return incomplete "Doctor found pending Reference facts for a different repository."
                        else
                            try
                                match! LocalStateDb.readWorkingDirectoryUpdateCompletion localStatePath target operation with
                                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal ->
                                    let! finalization = finalizeReferenceCompletionUnderLease scope receipt cancellationToken ignore
                                    return Some(projectReferenceFinalization finalization)
                                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                                    let! revisionBeforeValidation = LocalStateDb.readLocalStatusRevisionReadOnly localStatePath

                                    match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization localStatePath with
                                    | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingBranchFinalization (persistedTarget,
                                                                                                                              persistedOperation,
                                                                                                                              _,
                                                                                                                              WorkingDirectoryUpdateContracts.BranchSelection.Reference _)) when
                                        WorkingDirectoryUpdateContracts.Target.canonical persistedTarget = WorkingDirectoryUpdateContracts.Target.canonical
                                                                                                               target
                                        && WorkingDirectoryUpdateContracts.Operation.value persistedOperation = WorkingDirectoryUpdateContracts.Operation.value
                                                                                                                    operation
                                        ->
                                        match!
                                            LocalStateDb.readCompleteStatusSnapshotReadOnly
                                                localStatePath
                                                configuration.OwnerId
                                                configuration.OrganizationId
                                                configuration.RepositoryId
                                            with
                                        | Error error -> return incomplete $"Doctor could not read pending Reference local status: {error}."
                                        | Ok status when not (statusMatchesTarget target status) ->
                                            return incomplete "Doctor found local status that does not match the pending Reference target."
                                        | Ok status ->
                                            let! differences = Services.scanForDifferences status
                                            let exactBytesMatch = trackedFilesMatchExactBytes configuration.RootDirectory status
                                            let! revisionAfterValidation = LocalStateDb.readLocalStatusRevisionReadOnly localStatePath

                                            if revisionBeforeValidation
                                               <> revisionAfterValidation then
                                                return incomplete "Doctor found local status changed during pending Reference validation."
                                            elif not (Services.wasLastScanForDifferencesSuccessful ())
                                                 || differences.Count <> 0
                                                 || not exactBytesMatch then
                                                return incomplete "Doctor found working-tree bytes or paths do not match the pending Reference target."
                                            else
                                                let! finalization = finalizeReferenceCompletionUnderLease scope receipt cancellationToken ignore
                                                return Some(projectReferenceFinalization finalization)
                                    | _ -> return incomplete "Doctor found pending Reference facts that changed while holding the WDU lease."
                                | None -> return incomplete "Doctor found the pending Reference completion missing while holding the WDU lease."
                            with
                            | :? OperationCanceledException -> return incomplete "Reference finalization was canceled before its first applicable write."
                            | ex -> return incomplete $"Reference finalization failed: {ex.Message}"
                    | Some _
                    | None -> return None
        }

    /// Reconstructs and finalizes the sole persisted Reference row without preparing or writing working-tree content.
    let internal resumePendingReferenceFinalization (cancellationToken: CancellationToken) =
        task {
            let localStatePath =
                try
                    Current().GraceStatusFile
                with
                | _ -> Path.Combine(Environment.CurrentDirectory, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization localStatePath with
            | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingBranchFinalization (target,
                                                                                                      operation,
                                                                                                      _,
                                                                                                      WorkingDirectoryUpdateContracts.BranchSelection.Reference _)) ->
                let receipt =
                    WorkingDirectoryUpdateContracts.Receipt.create target operation true
                    |> Result.defaultWith invalidOp

                let! finalization = finalizeReferenceCompletion receipt cancellationToken ignore
                return Some(projectReferenceFinalization finalization)
            | Some _ -> return None
            | None -> return None
        }

    /// Applies and records the Reference-pending path after the shared local application stage has verified the root.
    let private runReference acceptedPhase selection resolvedTargetGraph request cancellationToken (failureInjection: BranchTransaction.FailureInjection) =
        task {
            let target = WorkingDirectoryUpdateContracts.Request.target request
            let operation = WorkingDirectoryUpdateContracts.Request.operation request
            let preparedContent = WorkingDirectoryUpdateContracts.Request.preparedContent request
            let attemptToken = WorkingDirectoryUpdateContracts.AttemptToken.create ()
            let mutable verifiedRoot = false

            try
                match WorkingDirectoryUpdateCoordination.Scope.create (WorkingDirectoryUpdateContracts.Target.repositoryId target) (Current().RootDirectory)
                    with
                | Error error -> return Rejected(transactionFailure error)
                | Ok scope ->
                    use! lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken

                    match! LocalStateDb.readWorkingDirectoryUpdateCompletion (Current().GraceStatusFile) target operation with
                    | Some _ ->
                        return
                            Rejected(
                                transactionFailure
                                    "Reference selection cannot replace an existing Working Directory Update completion after acquiring the Working Directory Update lease."
                            )
                    | None ->
                        let! pendingFinalization = LocalStateDb.readPendingWorkingDirectoryUpdateFinalization (Current().GraceStatusFile)

                        match pendingFinalization with
                        | Some _ ->
                            return
                                Rejected(
                                    transactionFailure
                                        "Reference selection cannot begin while a Branch finalization is pending after acquiring the Working Directory Update lease."
                                )
                        | None ->
                            let! revisionBeforeRead = LocalStateDb.readLocalStatusRevisionReadOnly (Current().GraceStatusFile)

                            let! freshStatusResult =
                                LocalStateDb.readCompleteStatusSnapshotReadOnly
                                    (Current().GraceStatusFile)
                                    (Current().OwnerId)
                                    (Current().OrganizationId)
                                    (WorkingDirectoryUpdateContracts.Target.repositoryId target)

                            let! revisionAfterRead = LocalStateDb.readLocalStatusRevisionReadOnly (Current().GraceStatusFile)

                            let gateError =
                                if revisionBeforeRead
                                   <> WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedRevision acceptedPhase
                                   || revisionAfterRead
                                      <> WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedRevision acceptedPhase then
                                    Some "Local status changed while the selected Reference was being prepared."
                                else
                                    match freshStatusResult with
                                    | Ok freshStatus when
                                        not
                                            (
                                                LocalApplication.statusFingerprintMatches
                                                    (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedStatus acceptedPhase)
                                                    freshStatus
                                            )
                                        ->
                                        Some "Local status changed while the selected Reference was being prepared."
                                    | Ok _ -> None
                                    | Error error -> Some error

                            let freshStatus =
                                freshStatusResult
                                |> Result.defaultValue (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedStatus acceptedPhase)

                            let! markerInspection =
                                match gateError with
                                | Some _ -> Task.FromResult WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                | None -> WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation

                            let! admittedMarkerInspection =
                                task {
                                    match markerInspection with
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                        match! WorkingDirectoryUpdateCoordination.Marker.readEvidence scope with
                                        | Some evidence ->
                                            let! isTerminal =
                                                LocalStateDb.hasTerminalWorkingDirectoryUpdateEvidence
                                                    (Current().GraceStatusFile)
                                                    evidence.OperationId
                                                    evidence.Target

                                            if isTerminal then
                                                let! cleanup =
                                                    WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                                        scope
                                                        evidence.OperationId
                                                        evidence.Target
                                                        File.Delete

                                                return
                                                    if cleanup = WorkingDirectoryUpdateCoordination.MarkerCleanup.ExactMatchCleaned then
                                                        WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                                                    else
                                                        markerInspection
                                            else
                                                return markerInspection
                                        | None -> return markerInspection
                                    | _ -> return markerInspection
                                }

                            match admittedMarkerInspection with
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Unreadable
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                return
                                    Rejected(
                                        transactionFailure (
                                            gateError
                                            |> Option.defaultValue $"Working Directory Update marker evidence is {markerInspection}."
                                        )
                                    )
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                            | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch ->
                                match LocalStateDb.validateCompleteStatusTree freshStatus,
                                      LocalStateDb.validateCompleteStatusTree (
                                          WorkingDirectoryUpdateContracts.ResolvedTargetGraph.targetStatus resolvedTargetGraph
                                      )
                                    with
                                | Error error, _
                                | _, Error error -> return Rejected(transactionFailure error)
                                | Ok (), Ok () ->
                                    let marker =
                                        WorkingDirectoryUpdateCoordination.Marker.create scope attemptToken target operation
                                        |> Result.defaultWith invalidOp

                                    do! WorkingDirectoryUpdateCoordination.Marker.write scope marker

                                    let exactAdoption = admittedMarkerInspection = WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch

                                    match!
                                        LocalApplication.run
                                            request
                                            (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedStatus acceptedPhase)
                                            (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.targetStatus resolvedTargetGraph)
                                            (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.objectMetadata resolvedTargetGraph)
                                            (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.manifest resolvedTargetGraph)
                                            (Current().RootDirectory)
                                            (Current().GraceStatusFile)
                                            (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedRevision acceptedPhase)
                                            scope
                                            attemptToken
                                            exactAdoption
                                            false
                                            cancellationToken
                                            failureInjection
                                        with
                                    | LocalApplication.Rejected error -> return Rejected error
                                    | LocalApplication.UpdateIncomplete error -> return UpdateIncomplete error
                                    | LocalApplication.Verified localRoot ->
                                        verifiedRoot <- true

                                        match selection with
                                        | WorkingDirectoryUpdateContracts.BranchSelection.Reference selectedReferenceId ->
                                            let! _ =
                                                LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit
                                                    (Current().GraceStatusFile)
                                                    (LocalApplication.VerifiedLocalRoot.targetStatus localRoot)
                                                    (LocalApplication.VerifiedLocalRoot.objectMetadata localRoot)
                                                    (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(
                                                        WorkingDirectoryUpdateContracts.AcceptedBranchPhase.previousBranchId acceptedPhase,
                                                        selectedReferenceId
                                                    ))
                                                    target
                                                    operation
                                                    (fun () -> failureInjection.ThrowAt BranchTransaction.BeforeCommit)

                                            let receipt =
                                                WorkingDirectoryUpdateContracts.Receipt.create
                                                    target
                                                    operation
                                                    (LocalApplication.VerifiedLocalRoot.bytesChanged localRoot)
                                                |> Result.defaultWith invalidOp

                                            return Completed(ReferencePending receipt)
                                        | WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion ->
                                            return Rejected(transactionFailure "Reference completion received DirectoryVersion selection.")
            with
            | ex when verifiedRoot -> return UpdateIncomplete(transactionFailure ex.Message)
            | :? OperationCanceledException as ex -> return Rejected(transactionFailure ex.Message)
            | ex -> return Rejected(transactionFailure ex.Message)
        }

    /// Executes the five semantic Branch inputs while retaining cancellation and failure injection as invocation controls.
    let run acceptedPhase selection resolvedTargetGraph preparedContent correlationId cancellationToken (failureInjection: BranchTransaction.FailureInjection) =
        task {
            let reject reason =
                WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                Rejected(transactionFailure reason)

            if not (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.belongsTo acceptedPhase resolvedTargetGraph) then
                return reject "Resolved target graph was not prepared from the accepted Branch phase."
            elif WorkingDirectoryUpdateContracts.PreparedContent.manifest preparedContent
                 <> WorkingDirectoryUpdateContracts.ResolvedTargetGraph.manifest resolvedTargetGraph then
                return reject "Prepared content does not match the resolved target graph manifest."
            else
                let target = WorkingDirectoryUpdateContracts.ResolvedTargetGraph.target resolvedTargetGraph

                if WorkingDirectoryUpdateContracts.Target.repositoryId target
                   <> Current().RepositoryId then
                    return reject "Resolved target graph does not belong to the current repository."
                else
                    let operationResult =
                        WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                            (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.previousBranchId acceptedPhase)
                            selection
                            target

                    match operationResult with
                    | Error error -> return reject error
                    | Ok operation ->
                        match WorkingDirectoryUpdateContracts.Request.create target operation preparedContent correlationId with
                        | Error error -> return reject error
                        | Ok request ->
                            match selection with
                            | WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion ->
                                let! outcome =
                                    BranchTransaction.runAtRevision
                                        request
                                        (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedStatus acceptedPhase)
                                        (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.targetStatus resolvedTargetGraph)
                                        (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.objectMetadata resolvedTargetGraph)
                                        (WorkingDirectoryUpdateContracts.ResolvedTargetGraph.manifest resolvedTargetGraph)
                                        (Current().RootDirectory)
                                        (Current().GraceStatusFile)
                                        (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.acceptedRevision acceptedPhase)
                                        (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchDirectoryVersionFinalization(
                                            WorkingDirectoryUpdateContracts.AcceptedBranchPhase.previousBranchId acceptedPhase
                                        ))
                                        false
                                        cancellationToken
                                        failureInjection

                                return directoryVersionResult outcome
                            | WorkingDirectoryUpdateContracts.BranchSelection.Reference _ ->
                                try
                                    match! runReference acceptedPhase selection resolvedTargetGraph request cancellationToken failureInjection with
                                    | Completed (ReferencePending receipt) ->
                                        let! finalization =
                                            finalizeReferenceCompletion receipt cancellationToken (fun () ->
                                                failureInjection.ThrowAt BranchTransaction.BeforeTerminalRecording)

                                        return Finalized finalization
                                    | outcome -> return outcome
                                finally
                                    WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
        }

    /// Preserves the existing DirectoryVersion test-facing adapter while routing it through the five-input transaction.
    module BranchDirectoryVersion =
        /// Preserves the established deterministic effect-boundary type for focused DirectoryVersion tests.
        type FailurePoint = BranchTransaction.FailurePoint

        /// Preserves the established deterministic effect controls for focused DirectoryVersion tests.
        type FailureInjection = BranchTransaction.FailureInjection

        /// Uses normal effects while preserving the existing DirectoryVersion test-facing name.
        let none = BranchTransaction.none

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let BeforeMutation = BranchTransaction.BeforeMutation

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let AfterObjectPublication = BranchTransaction.AfterObjectPublication

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let DuringApplication = BranchTransaction.DuringApplication

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let BeforeCommit = BranchTransaction.BeforeCommit

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let AfterCommit = BranchTransaction.AfterCommit

        /// Preserves the deterministic boundary immediately before Reference terminal recording.
        let BeforeTerminalRecording = BranchTransaction.BeforeTerminalRecording

        /// Preserves existing DirectoryVersion test-facing failure-point names.
        let MarkerCleanup = BranchTransaction.MarkerCleanup

        /// Converts the private five-input outcome back to the preserved DirectoryVersion outcome shape.
        let private project =
            function
            | Completed (DirectoryVersionTerminal receipt) ->
                if WorkingDirectoryUpdateContracts.Receipt.bytesChanged receipt then
                    WorkingDirectoryUpdateContracts.Outcome.Updated receipt
                else
                    WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
            | Completed (ReferencePending _) ->
                WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure "DirectoryVersion adapter cannot project Reference pending completion.")
            | Finalized finalization -> projectReferenceFinalization finalization
            | Rejected error -> WorkingDirectoryUpdateContracts.Outcome.Rejected error
            | UpdateIncomplete error -> WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete error

        /// Seals existing DirectoryVersion producer facts and delegates all transaction behavior to the five-input seam.
        let runAtRevision request currentStatus targetStatus objectMetadata manifest _root _dbPath acceptedRevision cancellationToken failureInjection =
            task {
                let target = WorkingDirectoryUpdateContracts.Request.target request
                let preparedContent = WorkingDirectoryUpdateContracts.Request.preparedContent request
                let correlationId = WorkingDirectoryUpdateContracts.Request.correlationId request

                match
                    WorkingDirectoryUpdateContracts.AcceptedBranchPhase.noSave
                        currentStatus
                        acceptedRevision
                        (WorkingDirectoryUpdateContracts.Target.branchId target)
                    with
                | Error error ->
                    WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                    return WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure error)
                | Ok acceptedPhase ->
                    match
                        WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                            (WorkingDirectoryUpdateContracts.AcceptedBranchPhase.previousBranchId acceptedPhase)
                            WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                            target
                        with
                    | Error error ->
                        WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                        return WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure error)
                    | Ok expectedOperation when
                        WorkingDirectoryUpdateContracts.Operation.value expectedOperation
                        <> (WorkingDirectoryUpdateContracts.Request.operation request
                            |> WorkingDirectoryUpdateContracts.Operation.value)
                        ->
                        WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent

                        return
                            WorkingDirectoryUpdateContracts.Outcome.Rejected(
                                transactionFailure "DirectoryVersion adapter request operation does not match its sealed selection."
                            )
                    | Ok _ ->
                        match
                            WorkingDirectoryUpdateContracts.ResolvedTargetGraph.create
                                acceptedPhase
                                WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                                target
                                targetStatus
                                objectMetadata
                                manifest
                            with
                        | Error error ->
                            WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                            return WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure error)
                        | Ok resolvedTargetGraph ->
                            let! result =
                                run
                                    acceptedPhase
                                    WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                                    resolvedTargetGraph
                                    preparedContent
                                    correlationId
                                    cancellationToken
                                    failureInjection

                            return project result
            }

        /// Reads the current local revision before sealing the preserved DirectoryVersion producer facts.
        let run request currentStatus targetStatus objectMetadata manifest root dbPath cancellationToken failureInjection =
            task {
                let! acceptedRevision = LocalStateDb.readLocalStatusRevisionReadOnly dbPath

                return! runAtRevision request currentStatus targetStatus objectMetadata manifest root dbPath acceptedRevision cancellationToken failureInjection
            }

    /// Owns Connect bootstrap construction and terminal completion through the shared local transaction.
    module Connect =
        /// Preserves the deterministic effect controls used by focused Connect transaction tests.
        type FailureInjection = LocalApplication.FailureInjection

        /// Uses normal WDU effects for Connect retrieval.
        let none = LocalApplication.none

        /// Exposes the deterministic boundary immediately before the atomic Connect completion commit.
        let BeforeCommit = LocalApplication.BeforeCommit

        /// Tells the user which directory a filtered Connect left incomplete and how to continue without losing anything in it.
        let incompleteMessage rootDirectory =
            $"Filtered Connect did not finish in '{rootDirectory}', so its files are incomplete. Grace kept the files that are there, including your edits. Connect in a new directory outside this one."

        /// Explains why a filtered directory cannot be used yet, or returns None when nothing shows that its Connect is unfinished.
        /// Connect writes its marker before the filtered configuration and removes it after saving its completion. So a Connect
        /// marker without that exact operation's completion is an unfinished Connect, even beside an earlier Connect's completion.
        /// A missing completion alone proves nothing, because a finished directory can lose its local database.
        let describeUnfinishedFiltered (configuration: GraceConfiguration) =
            task {
                if configuration.FilteredReferenceId = Guid.Empty then
                    return None
                else
                    match WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory with
                    | Error _ -> return None
                    | Ok scope ->
                        // Check the lease first. A Connect that finishes after this check has saved its completion.
                        let running = WorkingDirectoryUpdateCoordination.Lease.isHeld scope
                        let connect = WorkingDirectoryUpdateCoordination.callerKindText WorkingDirectoryUpdateContracts.CallerKind.Connect

                        match! WorkingDirectoryUpdateCoordination.Marker.readEvidence scope with
                        | Some evidence when evidence.CallerKind = connect ->
                            let! saved =
                                LocalStateDb.hasTerminalWorkingDirectoryUpdateEvidence configuration.GraceStatusFile evidence.OperationId evidence.Target

                            if saved
                               || WorkingDirectoryUpdateCoordination.Sidecar.records scope evidence.OperationId then
                                return None
                            elif running then
                                return Some $"Filtered Connect is still running in '{configuration.RootDirectory}'. Wait for it to finish."
                            else
                                return Some(incompleteMessage configuration.RootDirectory)
                        | _ -> return None
            }

        /// Explains why a command must not change a filtered directory, or returns None when the directory is not filtered.
        let describeFilteredRefusal (configuration: GraceConfiguration) =
            task {
                if configuration.FilteredReferenceId = Guid.Empty then
                    return None
                else
                    let! unfinished = describeUnfinishedFiltered configuration

                    return
                        unfinished
                        |> Option.orElse (Some "This filtered working directory is read-only. Use grace status or connect in a new directory.")
            }

        /// Requires prepared content to describe every selected directory and file exactly once.
        let private manifestMatchesTargetStatus (targetStatus: GraceStatus) manifest =
            let expected =
                targetStatus.Index
                |> Seq.collect (fun pair ->
                    seq {
                        let directory = pair.Value

                        if directory.DirectoryVersionId
                           <> targetStatus.RootDirectoryId then
                            yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                        for file in directory.Files do
                            yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                    })
                |> Seq.toArray

            let actual =
                WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest
                |> Seq.toArray

            expected.Length = actual.Length
            && expected
               |> Array.forall (fun entry -> actual |> Array.exists ((=) entry))

        /// Routes one exact Connect target through WDU using only the current configured local repository context.
        let run target currentStatus targetStatus preparedContent initialCursor force correlationId cancellationToken (failureInjection: FailureInjection) =
            task {
                let reject reason =
                    WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                    WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure reason)

                let current = Current()
                let manifest = WorkingDirectoryUpdateContracts.PreparedContent.manifest preparedContent

                if WorkingDirectoryUpdateContracts.Target.repositoryId target
                   <> current.RepositoryId
                   || WorkingDirectoryUpdateContracts.Target.branchId target
                      <> current.BranchId then
                    return reject "Connect target does not belong to the configured repository and branch."
                elif WorkingDirectoryUpdateContracts.Target.rootDirectoryVersionId target
                     <> targetStatus.RootDirectoryId
                     || WorkingDirectoryUpdateContracts.Target.sha256Hash target
                        <> targetStatus.RootDirectorySha256Hash
                     || WorkingDirectoryUpdateContracts.Target.blake3Hash target
                        <> targetStatus.RootDirectoryBlake3Hash then
                    return reject "Connect target does not match the selected status root."
                else
                    match LocalStateDb.validateCompleteStatusTree targetStatus with
                    | Error error -> return reject error
                    | Ok () when not (manifestMatchesTargetStatus targetStatus manifest) ->
                        return reject "Prepared Connect content does not exactly match the selected status."
                    | Ok () ->
                        match WorkingDirectoryUpdateContracts.LocalRootScope.create current.RootDirectory with
                        | Error error -> return reject error
                        | Ok localRootScope ->
                            match WorkingDirectoryUpdateContracts.Operation.connectBootstrap target initialCursor localRootScope with
                            | Error error -> return reject error
                            | Ok operation ->
                                match WorkingDirectoryUpdateContracts.Request.create target operation preparedContent correlationId with
                                | Error error -> return reject error
                                | Ok request ->
                                    let objectMetadata = targetStatus.Index.Values |> Seq.toArray

                                    return!
                                        BranchTransaction.run
                                            request
                                            currentStatus
                                            targetStatus
                                            objectMetadata
                                            manifest
                                            current.RootDirectory
                                            current.GraceStatusFile
                                            (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.ConnectCompletion(initialCursor, localRootScope))
                                            force
                                            cancellationToken
                                            failureInjection
            }

    /// Owns the narrow Watch replay adapter and its restart-safe completion sequence.
    module Watch =
        /// Preserves the established deterministic effect-boundary type for focused Watch tests.
        type FailurePoint = LocalApplication.FailurePoint

        /// Preserves the established deterministic effect controls for focused Watch tests.
        type FailureInjection = LocalApplication.FailureInjection

        /// Uses normal WDU effects for Watch replay.
        let none = LocalApplication.none

        /// Exposes the deterministic boundary immediately before Watch local completion commits.
        let BeforeCommit = LocalApplication.BeforeCommit

        /// Exposes the deterministic boundary immediately before Watch terminal recording.
        let BeforeTerminalRecording = LocalApplication.BeforeTerminalRecording

        /// Exposes the deterministic Watch marker-cleanup boundary.
        let MarkerCleanup = LocalApplication.MarkerCleanup

        /// Exposes the deterministic boundary after durable local completion but before Watch terminal recording.
        let AfterCommit = LocalApplication.AfterCommit

        /// Reports a pending Watch completion without misclassifying it as a successful replay.
        let private incomplete receipt reason =
            WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(
                receipt,
                transactionFailure $"{reason} Run `grace doctor --repair-local-state` before retrying Watch."
            )

        /// Projects one successful Watch completion without introducing a Watch-specific WDU outcome.
        let private completed receipt =
            if WorkingDirectoryUpdateContracts.Receipt.bytesChanged receipt then
                WorkingDirectoryUpdateContracts.Outcome.Updated receipt
            else
                WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt

        /// Requires prepared content to describe every target directory and file exactly once.
        let private manifestMatchesTargetStatus (targetStatus: GraceStatus) manifest =
            let expected =
                targetStatus.Index
                |> Seq.collect (fun pair ->
                    seq {
                        let directory = pair.Value

                        if directory.DirectoryVersionId
                           <> targetStatus.RootDirectoryId then
                            yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                        for file in directory.Files do
                            yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                    })
                |> Seq.toArray

            let actual =
                WorkingDirectoryUpdateContracts.PreparedManifest.entries manifest
                |> Seq.toArray

            expected.Length = actual.Length
            && expected
               |> Array.forall (fun entry -> actual |> Array.exists ((=) entry))

        /// Requires caller-resolved object metadata to reproduce the complete target status fingerprint.
        let private objectMetadataMatchesTargetStatus (targetStatus: GraceStatus) (objectMetadata: LocalDirectoryVersion array) =
            if
                isNull (box objectMetadata)
                || objectMetadata.Length <> targetStatus.Index.Count
            then
                false
            else
                let metadataIndex = GraceIndex()

                for directory in objectMetadata do
                    metadataIndex[directory.DirectoryVersionId] <- directory

                metadataIndex.Count = objectMetadata.Length
                && LocalApplication.statusFingerprintMatches targetStatus { targetStatus with Index = metadataIndex }

        /// Finalizes one exact pending Watch row while its caller retains the matching WDU lease.
        let private finalizeUnderLease scope receipt eventCursor (cancellationToken: CancellationToken) (failureInjection: FailureInjection) =
            task {
                let target = WorkingDirectoryUpdateContracts.Receipt.target receipt
                let operation = WorkingDirectoryUpdateContracts.Receipt.operation receipt
                let mutable firstWriteStarted = false

                let throwIfCancellationStillControls () = if not firstWriteStarted then cancellationToken.ThrowIfCancellationRequested()

                let unchangedTerminal () =
                    WorkingDirectoryUpdateContracts.Receipt.create target operation false
                    |> Result.defaultWith invalidOp
                    |> WorkingDirectoryUpdateContracts.Outcome.Unchanged

                try
                    match! LocalStateDb.readWorkingDirectoryUpdateCompletion (Current().GraceStatusFile) target operation with
                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal -> return unchangedTerminal ()
                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                        match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization (Current().GraceStatusFile) with
                        | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingWatchFinalization (persistedTarget,
                                                                                                                 persistedOperation,
                                                                                                                 persistedEventCursor)) when
                            WorkingDirectoryUpdateContracts.Target.canonical persistedTarget = WorkingDirectoryUpdateContracts.Target.canonical target
                            && WorkingDirectoryUpdateContracts.Operation.value persistedOperation = WorkingDirectoryUpdateContracts.Operation.value operation
                            && persistedEventCursor = eventCursor
                            ->
                            let! marker = WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation

                            let! markerResult =
                                task {
                                    match marker with
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.Unreadable ->
                                        return Error $"Watch finalization retained marker evidence: {marker}."
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch ->
                                        throwIfCancellationStillControls ()
                                        firstWriteStarted <- true
                                        failureInjection.ThrowAt MarkerCleanup

                                        let! cleanup =
                                            WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                                scope
                                                (WorkingDirectoryUpdateContracts.Operation.value operation)
                                                (WorkingDirectoryUpdateContracts.Target.canonical target)
                                                failureInjection.DeleteMarker

                                        match cleanup with
                                        | WorkingDirectoryUpdateCoordination.MarkerCleanup.ExactMatchCleaned
                                        | WorkingDirectoryUpdateCoordination.MarkerCleanup.NoMarker -> return Ok()
                                        | result -> return Error $"Watch finalization could not clean its exact marker evidence: {result}."
                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.Missing -> return Ok()
                                }

                            match markerResult with
                            | Error error -> return incomplete receipt error
                            | Ok () ->
                                throwIfCancellationStillControls ()
                                firstWriteStarted <- true

                                do!
                                    LocalStateDb.finalizeWorkingDirectoryUpdateCompletionWithBeforeTerminalRecording
                                        (Current().GraceStatusFile)
                                        target
                                        operation
                                        (fun () -> failureInjection.ThrowAt BeforeTerminalRecording)

                                return completed receipt
                        | None ->
                            match! LocalStateDb.readWorkingDirectoryUpdateCompletion (Current().GraceStatusFile) target operation with
                            | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal -> return unchangedTerminal ()
                            | _ -> return incomplete receipt "The persisted Watch completion disappeared before finalization."
                        | Some _ -> return incomplete receipt "The persisted pending finalization does not match this Watch completion."
                    | None -> return incomplete receipt "The persisted Watch completion is missing."
                with
                | :? OperationCanceledException -> return incomplete receipt "Watch finalization was canceled before its first applicable write."
                | ex -> return incomplete receipt $"Watch finalization failed: {ex.Message}"
            }

        /// Reconstructs and terminalizes the one pending Watch completion without entering local application again.
        let resumePendingFinalization (cancellationToken: CancellationToken) (failureInjection: FailureInjection) =
            task {
                match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization (Current().GraceStatusFile) with
                | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingWatchFinalization (target, operation, eventCursor)) ->
                    let receipt =
                        WorkingDirectoryUpdateContracts.Receipt.create target operation true
                        |> Result.defaultWith invalidOp

                    try
                        match
                            WorkingDirectoryUpdateCoordination.Scope.create
                                (WorkingDirectoryUpdateContracts.Target.repositoryId target)
                                (Current().RootDirectory)
                            with
                        | Error error -> return Some(eventCursor, incomplete receipt error)
                        | Ok scope ->
                            use! _lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
                            let! outcome = finalizeUnderLease scope receipt eventCursor cancellationToken failureInjection
                            return Some(eventCursor, outcome)
                    with
                    | :? OperationCanceledException ->
                        return Some(eventCursor, incomplete receipt "Watch finalization was canceled before its first applicable write.")
                    | ex -> return Some(eventCursor, incomplete receipt $"Watch finalization failed: {ex.Message}")
                | Some _
                | None -> return None
            }

        /// Reads the pending or latest terminal Watch completion whose exact target is the committed local status.
        let tryReadCompletionForStatus (targetStatus: GraceStatus) =
            task {
                let current = Current()

                match
                    WorkingDirectoryUpdateContracts.Target.create
                        current.RepositoryId
                        current.BranchId
                        targetStatus.RootDirectoryId
                        targetStatus.RootDirectorySha256Hash
                        targetStatus.RootDirectoryBlake3Hash
                    with
                | Error _ -> return None
                | Ok target ->
                    match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization current.GraceStatusFile with
                    | Some (LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingWatchFinalization (pendingTarget, operation, eventCursor)) when
                        WorkingDirectoryUpdateContracts.Target.canonical pendingTarget = WorkingDirectoryUpdateContracts.Target.canonical target
                        ->
                        match! LocalStateDb.readWorkingDirectoryUpdateCompletion current.GraceStatusFile target operation with
                        | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                            let receipt =
                                WorkingDirectoryUpdateContracts.Receipt.create target operation true
                                |> Result.defaultWith invalidOp

                            return Some(eventCursor, receipt, LocalStateDb.WorkingDirectoryUpdateCompletion.Pending)
                        | _ -> return None
                    | Some _ -> return None
                    | None ->
                        let connectionString =
                            let builder = Microsoft.Data.Sqlite.SqliteConnectionStringBuilder()
                            builder.DataSource <- current.GraceStatusFile
                            builder.Mode <- Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
                            builder.Cache <- Microsoft.Data.Sqlite.SqliteCacheMode.Private
                            builder.ToString()

                        use connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString)
                        connection.Open()
                        use command = connection.CreateCommand()

                        command.CommandText <-
                            "SELECT operation_value, watch_event_cursor FROM working_directory_update_completions WHERE caller_kind = 'Watch' AND finalization_state = 'Terminal' AND target_canonical = $target_canonical LIMIT 1;"

                        command.Parameters.AddWithValue("$target_canonical", WorkingDirectoryUpdateContracts.Target.canonical target)
                        |> ignore

                        use reader = command.ExecuteReader()

                        if
                            not (reader.Read()) || reader.IsDBNull(0)
                            || reader.IsDBNull(1)
                        then
                            return None
                        else
                            let operationValue = reader.GetString(0)
                            let eventCursor = reader.GetString(1)

                            match WorkingDirectoryUpdateContracts.Operation.watchReplay current.RepositoryId current.BranchId eventCursor with
                            | Error _ -> return None
                            | Ok operation when
                                WorkingDirectoryUpdateContracts.Operation.value operation
                                <> operationValue
                                ->
                                return None
                            | Ok operation ->
                                match! LocalStateDb.readWorkingDirectoryUpdateCompletion current.GraceStatusFile target operation with
                                | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal ->
                                    let receipt =
                                        WorkingDirectoryUpdateContracts.Receipt.create target operation false
                                        |> Result.defaultWith invalidOp

                                    return Some(eventCursor, receipt, LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)
                                | _ -> return None
            }

        /// Applies one accepted Watch replay target, records pending local completion, and terminalizes it under the same WDU lease.
        let runAtRevision
            (acceptedStatus: GraceStatus)
            (targetStatus: GraceStatus)
            (objectMetadata: LocalDirectoryVersion array)
            (preparedContent: WorkingDirectoryUpdateContracts.PreparedContent)
            eventCursor
            correlationId
            acceptedRevision
            (cancellationToken: CancellationToken)
            (failureInjection: FailureInjection)
            =
            task {
                let manifest = WorkingDirectoryUpdateContracts.PreparedContent.manifest preparedContent

                let reject reason =
                    WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                    WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure reason)

                if targetStatus.RootDirectoryId = Guid.Empty then
                    return reject "Watch replay requires a complete target root."
                elif not (manifestMatchesTargetStatus targetStatus manifest) then
                    return reject "Prepared Watch content does not exactly match the target status."
                elif not (objectMetadataMatchesTargetStatus targetStatus objectMetadata) then
                    return reject "Watch object metadata does not exactly match the target status."
                else
                    let current = Current()

                    match WorkingDirectoryUpdateContracts.Target.create
                              current.RepositoryId
                              current.BranchId
                              targetStatus.RootDirectoryId
                              targetStatus.RootDirectorySha256Hash
                              targetStatus.RootDirectoryBlake3Hash,
                          WorkingDirectoryUpdateContracts.Operation.watchReplay current.RepositoryId current.BranchId eventCursor
                        with
                    | Error error, _
                    | _, Error error -> return reject error
                    | Ok target, Ok operation ->
                        match WorkingDirectoryUpdateContracts.Request.create target operation preparedContent correlationId with
                        | Error error -> return reject error
                        | Ok request ->
                            use _preparedContentScope =
                                { new IDisposable with
                                    member _.Dispose() = WorkingDirectoryUpdateContracts.PreparedContent.dispose preparedContent
                                }

                            let mutable committedReceipt: WorkingDirectoryUpdateContracts.Receipt option = None
                            let mutable verifiedRoot = false

                            try
                                match WorkingDirectoryUpdateCoordination.Scope.create current.RepositoryId current.RootDirectory with
                                | Error error -> return reject error
                                | Ok scope ->
                                    use! _lease = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken

                                    let leasedConfiguration =
                                        match readDurableBranchConfiguration () with
                                        | Ok configuration -> configuration
                                        | Error error -> invalidOp $"Watch could not reread durable configuration after acquiring the WDU lease: {error}."

                                    if
                                        leasedConfiguration.RepositoryId
                                        <> current.RepositoryId
                                        || leasedConfiguration.BranchId <> current.BranchId
                                        || not (String.Equals(leasedConfiguration.RootDirectory, current.RootDirectory, StringComparison.OrdinalIgnoreCase))
                                        || not (String.Equals(leasedConfiguration.GraceStatusFile, current.GraceStatusFile, StringComparison.OrdinalIgnoreCase))
                                    then
                                        invalidOp "Watch repository or branch identity changed while waiting for the WDU lease."

                                    match! LocalStateDb.readWorkingDirectoryUpdateCompletion current.GraceStatusFile target operation with
                                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal ->
                                        let receipt =
                                            WorkingDirectoryUpdateContracts.Receipt.create target operation false
                                            |> Result.defaultWith invalidOp

                                        return WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
                                    | Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                                        let receipt =
                                            WorkingDirectoryUpdateContracts.Receipt.create target operation true
                                            |> Result.defaultWith invalidOp

                                        return! finalizeUnderLease scope receipt eventCursor cancellationToken failureInjection
                                    | None ->
                                        match! LocalStateDb.readPendingWorkingDirectoryUpdateFinalization current.GraceStatusFile with
                                        | Some _ -> return reject "Watch replay cannot begin while another WDU finalization is pending."
                                        | None ->
                                            let! revisionBeforeRead = LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

                                            let! freshStatusResult =
                                                LocalStateDb.readCompleteStatusSnapshotReadOnly
                                                    current.GraceStatusFile
                                                    current.OwnerId
                                                    current.OrganizationId
                                                    current.RepositoryId

                                            let! revisionAfterRead = LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

                                            let gateError =
                                                if revisionBeforeRead <> acceptedRevision
                                                   || revisionAfterRead <> acceptedRevision then
                                                    Some "Local status changed while the Watch target was being prepared."
                                                else
                                                    match freshStatusResult with
                                                    | Ok freshStatus when not (LocalApplication.statusFingerprintMatches acceptedStatus freshStatus) ->
                                                        Some "Local status changed while the Watch target was being prepared."
                                                    | Ok _ -> None
                                                    | Error error -> Some error

                                            let freshStatus =
                                                freshStatusResult
                                                |> Result.defaultValue acceptedStatus

                                            let! markerInspection =
                                                match gateError with
                                                | Some _ -> Task.FromResult WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                                | None -> WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation

                                            let! admittedMarkerInspection =
                                                task {
                                                    match markerInspection with
                                                    | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                                        match! WorkingDirectoryUpdateCoordination.Marker.readEvidence scope with
                                                        | Some evidence ->
                                                            let! isTerminal =
                                                                LocalStateDb.hasTerminalWorkingDirectoryUpdateEvidence
                                                                    current.GraceStatusFile
                                                                    evidence.OperationId
                                                                    evidence.Target

                                                            if isTerminal then
                                                                let! cleanup =
                                                                    WorkingDirectoryUpdateCoordination.Marker.tryRemoveTerminalEvidenceWithDelete
                                                                        scope
                                                                        evidence.OperationId
                                                                        evidence.Target
                                                                        File.Delete

                                                                return
                                                                    if cleanup = WorkingDirectoryUpdateCoordination.MarkerCleanup.ExactMatchCleaned then
                                                                        WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                                                                    else
                                                                        markerInspection
                                                            else
                                                                return markerInspection
                                                        | None -> return markerInspection
                                                    | _ -> return markerInspection
                                                }

                                            match admittedMarkerInspection with
                                            | WorkingDirectoryUpdateCoordination.MarkerInspection.MalformedOrUnsupported
                                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Unreadable
                                            | WorkingDirectoryUpdateCoordination.MarkerInspection.DifferentOperation ->
                                                return
                                                    reject (
                                                        gateError
                                                        |> Option.defaultValue $"Working Directory Update marker evidence is {markerInspection}."
                                                    )
                                            | WorkingDirectoryUpdateCoordination.MarkerInspection.Missing
                                            | WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch ->
                                                match LocalStateDb.validateCompleteStatusTree freshStatus, LocalStateDb.validateCompleteStatusTree targetStatus
                                                    with
                                                | Error error, _
                                                | _, Error error -> return reject error
                                                | Ok (), Ok () ->
                                                    let attemptToken = WorkingDirectoryUpdateContracts.AttemptToken.create ()

                                                    let marker =
                                                        WorkingDirectoryUpdateCoordination.Marker.create scope attemptToken target operation
                                                        |> Result.defaultWith invalidOp

                                                    do! WorkingDirectoryUpdateCoordination.Marker.write scope marker

                                                    let exactAdoption =
                                                        admittedMarkerInspection = WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch

                                                    match!
                                                        LocalApplication.run
                                                            request
                                                            acceptedStatus
                                                            targetStatus
                                                            objectMetadata
                                                            manifest
                                                            current.RootDirectory
                                                            current.GraceStatusFile
                                                            acceptedRevision
                                                            scope
                                                            attemptToken
                                                            exactAdoption
                                                            false
                                                            cancellationToken
                                                            failureInjection
                                                        with
                                                    | LocalApplication.Rejected error -> return WorkingDirectoryUpdateContracts.Outcome.Rejected error
                                                    | LocalApplication.UpdateIncomplete error ->
                                                        return WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete error
                                                    | LocalApplication.Verified localRoot ->
                                                        verifiedRoot <- true

                                                        let! _ =
                                                            LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit
                                                                current.GraceStatusFile
                                                                (LocalApplication.VerifiedLocalRoot.targetStatus localRoot)
                                                                (LocalApplication.VerifiedLocalRoot.objectMetadata localRoot)
                                                                (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.WatchFinalization eventCursor)
                                                                target
                                                                operation
                                                                (fun () -> failureInjection.ThrowAt LocalApplication.BeforeCommit)

                                                        let receipt =
                                                            WorkingDirectoryUpdateContracts.Receipt.create
                                                                target
                                                                operation
                                                                (LocalApplication.VerifiedLocalRoot.bytesChanged localRoot)
                                                            |> Result.defaultWith invalidOp

                                                        committedReceipt <- Some receipt
                                                        failureInjection.ThrowAt AfterCommit
                                                        return! finalizeUnderLease scope receipt eventCursor cancellationToken failureInjection
                            with
                            | ex when committedReceipt.IsSome -> return incomplete committedReceipt.Value $"Watch finalization failed: {ex.Message}"
                            | ex when verifiedRoot -> return WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete(transactionFailure ex.Message)
                            | :? OperationCanceledException as ex -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure ex.Message)
                            | ex -> return WorkingDirectoryUpdateContracts.Outcome.Rejected(transactionFailure ex.Message)
            }
