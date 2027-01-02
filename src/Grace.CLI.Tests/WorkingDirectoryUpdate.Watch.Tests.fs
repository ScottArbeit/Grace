namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Constants
open Grace.Types.Common
open Microsoft.Data.Sqlite
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

/// Exercises Watch replay completion through the shared Working Directory Update boundary.
module WorkingDirectoryUpdateWatchTests =
    /// Returns a private-contract value or fails at the construction boundary.
    let private required =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    /// Computes both supported content hashes for deterministic fixture bytes.
    let private hashes (bytes: byte array) =
        let sha256 =
            SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        sha256, Blake3Hash(ContentAddress.computeBlake3Hex bytes)

    /// Supplies one immutable in-memory prepared-content reader.
    type private ByteReader(path: string, bytes: byte array) =
        interface WorkingDirectoryUpdateContracts.IPreparedContentReader with
            member _.FilePaths = [ path ]
            member _.OpenReadAsync(_, _) = Task.FromResult(new MemoryStream(bytes, writable = false) :> Stream)
            member _.Dispose() = ()

    /// Describes a file with the same bytes and timestamp as the working copy.
    let private trackedFile (path: string) (bytes: byte array) modified =
        let sha256, blake3 = hashes bytes

        LocalFileVersion.CreateWithHashes
            (RelativePath path)
            sha256
            blake3
            false
            (int64 bytes.Length)
            (Grace.Shared.Utilities.getCurrentInstant ())
            true
            modified

    /// Creates a root status from its direct files.
    let private rootStatus (configuration: GraceConfiguration) (rootId: DirectoryVersionId) (files: LocalFileVersion array) =
        let entries =
            files
            |> Array.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

        let root =
            LocalDirectoryVersion.CreateWithHashes
                rootId
                configuration.OwnerId
                configuration.OrganizationId
                configuration.RepositoryId
                (RelativePath RootDirectoryPath)
                (Services.computeSha256ForDirectoryEntries (RelativePath RootDirectoryPath) entries)
                (Services.computeBlake3ForDirectory (RelativePath RootDirectoryPath) entries)
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>(files))
                (files |> Array.sumBy (fun file -> file.Size))
                DateTime.UtcNow

        let index = GraceIndex()
        index[root.DirectoryVersionId] <- root

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        },
        root

    /// Creates one complete root status containing a single direct file.
    let private status configuration rootId path bytes = rootStatus configuration rootId [| trackedFile path bytes DateTime.UtcNow |]

    /// Builds exact prepared content for one single-file target status.
    let private preparedContent (path: string) bytes =
        let sha256, blake3 = hashes bytes

        let manifest =
            WorkingDirectoryUpdateContracts.PreparedManifest.create
                [
                    WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(RelativePath path, sha256, blake3)
                ]
            |> required

        WorkingDirectoryUpdateContracts.PreparedContent.create manifest (new ByteReader(path, bytes)) CancellationToken.None
        |> fun task -> task.GetAwaiter().GetResult()
        |> required

    /// Persists one exact pending Watch completion and returns its retry identity.
    let private seedPendingWatchCompletion (configuration: GraceConfiguration) (targetStatus: GraceStatus) (targetRoot: LocalDirectoryVersion) eventCursor =
        let target =
            WorkingDirectoryUpdateContracts.Target.create
                configuration.RepositoryId
                configuration.BranchId
                targetStatus.RootDirectoryId
                targetStatus.RootDirectorySha256Hash
                targetStatus.RootDirectoryBlake3Hash
            |> required

        let operation =
            WorkingDirectoryUpdateContracts.Operation.watchReplay configuration.RepositoryId configuration.BranchId eventCursor
            |> required

        LocalStateDb.commitWorkingDirectoryUpdateCompletion
            configuration.GraceStatusFile
            targetStatus
            [| targetRoot |]
            (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.WatchFinalization eventCursor)
            target
            operation
        |> fun task -> task.GetAwaiter().GetResult()
        |> ignore

        target, operation

    /// Writes exact WDU marker evidence for one pending Watch completion.
    let private writeExactMarker (configuration: GraceConfiguration) root target operation =
        let scope =
            WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId root
            |> required

        let marker =
            WorkingDirectoryUpdateCoordination.Marker.create scope (WorkingDirectoryUpdateContracts.AttemptToken.create ()) target operation
            |> required

        WorkingDirectoryUpdateCoordination.Marker.write scope marker
        |> fun task -> task.GetAwaiter().GetResult()

        scope

    /// Configures one disposable Product V1 repository and restores process-global configuration afterward.
    let private withRepo action =
        let root = Path.Combine(Path.GetTempPath(), $"grace-wdu-watch-{Guid.NewGuid():N}")
        let originalDirectory = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult

        try
            Directory.CreateDirectory(root) |> ignore
            Environment.CurrentDirectory <- root
            let configuration = GraceConfiguration()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.BranchId <- Guid.NewGuid()
            configuration.RootDirectory <- root
            configuration.StandardizedRootDirectory <- Grace.Shared.Utilities.normalizeFilePath root
            configuration.GraceDirectory <- Path.Combine(root, GraceConfigDirectory)
            configuration.ObjectDirectory <- Path.Combine(configuration.GraceDirectory, GraceObjectsDirectory)
            configuration.GraceStatusFile <- Path.Combine(configuration.GraceDirectory, GraceLocalStateDbFileName)
            configuration.GraceObjectCacheFile <- configuration.GraceStatusFile
            configuration.ConfigurationDirectory <- configuration.GraceDirectory

            Directory.CreateDirectory(configuration.ConfigurationDirectory) |> ignore

            saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, GraceConfigFileName)) configuration
            resetConfiguration ()
            Services.parseResult <- GraceCommand.fullRootCommand.Value.Parse(Array.empty<string>)
            action root (Current())
        finally
            Services.clearShouldIgnoreCache ()
            Services.parseResult <- originalParseResult
            Environment.CurrentDirectory <- originalDirectory
            resetConfiguration ()
            SqliteConnection.ClearAllPools()

            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// A skipped refresh can leave both the status file and its parent directory absent.
    let private cleanWatchStatus (ipc: string) =
        if File.Exists(ipc) then
            File.Delete(ipc)

        let directory = Path.GetDirectoryName(ipc)

        if Directory.Exists(directory) then
            Directory.Delete(directory)

    /// Rebase must leave Watch status absent when no Watch owns the working directory, even if Watch just stopped.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``Rebase refresh leaves no status without a running Watch`` (stopDuringRefresh: bool) =
        withRepo (fun root configuration ->
            let ipc = Services.IpcFileNameForRootDirectory root
            let merged, _ = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("promoted"))
            let mutable stopped = false

            // The synthetic lock reports Held while the status file exists and Free after it is removed.
            let stopWatch () =
                if File.Exists(ipc) then
                    File.Delete(ipc)
                    stopped <- true

            Assert.That(File.Exists(ipc), Is.False)

            try
                if stopDuringRefresh then
                    let prior, _ = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("prior"))

                    (Services.updateGraceWatchInterprocessFile prior None).GetAwaiter().GetResult()

                    Assert.That(Services.inspectGraceWatchStatus().Result.WatchIsRunning, Is.True)

                    (Services.updateGraceWatchInterprocessFilePreservingLiveWorkStateAfterInspectionForWatchTests stopWatch merged None)
                        .GetAwaiter()
                        .GetResult()

                    Assert.That(stopped, Is.True)
                else
                    (Services.updateGraceWatchInterprocessFilePreservingLiveWorkState merged None).GetAwaiter().GetResult()

                Assert.That(File.Exists(ipc), Is.False, "Rebase published a Watch status without a running Watch.")
            finally
                cleanWatchStatus ipc)

    /// A Reference made after Rebase must include the next edit as well as both sides of the merge.
    [<NonParallelizable>]
    [<TestCase("save")>]
    [<TestCase("checkpoint")>]
    [<TestCase("commit")>]
    let ``the first Reference after Rebase without Watch includes the next edit`` (commandType: string) =
        withRepo (fun root configuration ->
            let ipc = Services.IpcFileNameForRootDirectory root

            /// Writes the expected bytes independently of the handler's scan.
            let write (path: string) (text: string) =
                let bytes = Encoding.UTF8.GetBytes(text)
                let fullPath = Path.Combine(root, path)
                File.WriteAllBytes(fullPath, bytes)
                trackedFile path bytes (File.GetLastWriteTimeUtc(fullPath))

            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let files = [| write "child.txt" "local"; write "parent.txt" "promoted" |]
            let merged, mergedRoot = rootStatus configuration (Guid.NewGuid()) files

            try
                let args =
                    [|
                        "branch"
                        commandType
                        "-m"
                        "after rebase"
                        "--owner-id"
                        string configuration.OwnerId
                        "--organization-id"
                        string configuration.OrganizationId
                        "--repository-id"
                        string configuration.RepositoryId
                        "--branch-id"
                        string configuration.BranchId
                        "--output"
                        "Silent"
                    |]

                let parsed = GraceCommand.fullRootCommand.Value.Parse(GraceCommand.normalizeArguments args false)
                Assert.That(parsed.Errors, Is.Empty)
                Services.parseResult <- parsed
                (Services.writeGraceStatusFile merged).GetAwaiter().GetResult()
                Assert.That(File.Exists(ipc), Is.False)
                Assert.That((Services.inspectGraceWatchStatus ()).Result.WatchIsRunning, Is.False)
                (Services.updateGraceWatchInterprocessFilePreservingLiveWorkState merged None).GetAwaiter().GetResult()
                Assert.That(File.Exists(ipc), Is.False)

                let after = write "after.txt" "after rebase"
                let saved = Dictionary<DirectoryVersionId, DirectoryVersion>()

                let savedRoot =
                    Services.applyUploadedFileVersionsToDirectoryVersions Array.empty [| mergedRoot |]
                    |> Seq.exactlyOne

                saved.Add(savedRoot.DirectoryVersionId, savedRoot)
                let requests = ResizeArray<Grace.Shared.Parameters.Branch.CreateReferenceParameters>()

                /// Records the DirectoryVersions sent for storage. A healthy save needs no recovery.
                let operations: Services.MissingDirectoryVersionRecoveryOperations =
                    {
                        SaveDirectoryVersions =
                            fun versions ->
                                for version in versions do
                                    saved.Add(version.DirectoryVersionId, version)

                                Task.FromResult(Ok())
                        EnsureLocalFileContent = fun _ -> failwith "Unexpected recovery"
                        UploadFileVersions = fun _ -> failwith "Unexpected recovery"
                        GetDirectoryVersion = fun _ -> failwith "Unexpected recovery"
                        NewDirectoryVersionId = fun () -> failwith "Unexpected recovery"
                    }

                /// Returns the pre-edit tree if the handler needs saved file metadata.
                let readTree (id: DirectoryVersionId) _ =
                    Assert.That(id, Is.EqualTo(merged.RootDirectoryId))

                    Task.FromResult(Ok [| savedRoot |])

                /// Supplies the successful SDK reply without dispatching the command.
                let reply value = Task.FromResult(Ok(GraceReturnValue.Create value "post-rebase"))

                let result =
                    Branch.createReferenceHandlerWith
                        (fun _ _ -> Task.FromResult(Array.empty))
                        (fun _ _ -> operations)
                        (fun parameters -> reply parameters.FileVersions)
                        readTree
                        parsed
                        "after rebase"
                        (fun request ->
                            requests.Add(request)
                            let created = GraceReturnValue.Create "created" "post-rebase"
                            created.Properties.Add("ReferenceEventCursor", ReferenceCursor.encode (Grace.Shared.Utilities.getCurrentInstant ()))
                            Task.FromResult(Ok created))
                        commandType
                    |> fun work -> work.GetAwaiter().GetResult()

                match result with
                | Error error -> Assert.Fail(error.Error)
                | Ok _ -> ()

                let request = requests |> Seq.exactlyOne
                let referenced = saved[request.DirectoryVersionId]
                Assert.That(request.Sha256Hash, Is.EqualTo(referenced.Sha256Hash))
                Assert.That(request.Blake3Hash, Is.EqualTo(referenced.Blake3Hash))

                let actual =
                    referenced.Files
                    |> Seq.map (fun file -> file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                    |> Seq.toArray

                let expected =
                    Array.append files [| after |]
                    |> Array.map (fun file -> file.RelativePath, file.Sha256Hash, file.Blake3Hash)

                Assert.That(actual, Is.EquivalentTo(expected))
            finally
                cleanWatchStatus ipc)

    /// Diff compares the Checkpoint with the scanned tree, including the edit made after the merge.
    [<Test; NonParallelizable>]
    let ``diff checkpoint lists the file added after Rebase without Watch`` () =
        withRepo (fun root configuration ->
            let ipc = Services.IpcFileNameForRootDirectory root
            let originalOut = Console.Out
            let originalConsole = Spectre.Console.AnsiConsole.Console
            use output = new StringWriter()

            /// Tracks the timestamp that the scan will see for each unchanged file.
            let write (path: string) (text: string) =
                let bytes = Encoding.UTF8.GetBytes(text)
                let fullPath = Path.Combine(root, path)
                File.WriteAllBytes(fullPath, bytes)
                trackedFile path bytes (File.GetLastWriteTimeUtc(fullPath))

            try
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                let child = write "child.txt" "local"
                let _, checkpoint = rootStatus configuration (Guid.NewGuid()) [| child |]
                let merged, mergedRoot = rootStatus configuration (Guid.NewGuid()) [| child; write "parent.txt" "promoted" |]

                let args =
                    [|
                        "diff"
                        "checkpoint"
                        "--owner-id"
                        string configuration.OwnerId
                        "--organization-id"
                        string configuration.OrganizationId
                        "--repository-id"
                        string configuration.RepositoryId
                        "--branch-id"
                        string configuration.BranchId
                    |]

                let parsed = GraceCommand.fullRootCommand.Value.Parse(GraceCommand.normalizeArguments args false)
                Assert.That(parsed.Errors, Is.Empty)
                Services.parseResult <- parsed
                (Services.writeGraceStatusFile merged).GetAwaiter().GetResult()
                Assert.That((Services.inspectGraceWatchStatus ()).Result.WatchIsRunning, Is.False)
                (Services.updateGraceWatchInterprocessFilePreservingLiveWorkState merged None).GetAwaiter().GetResult()
                Assert.That(File.Exists(ipc), Is.False)
                write "after.txt" "after rebase" |> ignore

                let trees = Dictionary<DirectoryVersionId, DirectoryVersion>()

                for tree in Services.applyUploadedFileVersionsToDirectoryVersions Array.empty [| checkpoint; mergedRoot |] do
                    trees.Add(tree.DirectoryVersionId, tree)

                let mutable savedId = DirectoryVersionId.Empty
                let requests = ResizeArray<DirectoryVersionId * DirectoryVersionId>()

                let reference =
                    { Grace.Types.Reference.ReferenceDto.Default with
                        ReferenceId = Guid.NewGuid()
                        ReferenceType = ReferenceType.Checkpoint
                        DirectoryId = checkpoint.DirectoryVersionId
                    }

                /// Returns an in-process response without sending an SDK request.
                let reply value = Task.FromResult(Ok(GraceReturnValue.Create value "checkpoint-diff"))

                /// Derives additions from the two requested roots. Each file is directly under its root.
                let compareTrees (request: Grace.Shared.Parameters.Diff.GetDiffParameters) =
                    let first, second = request.DirectoryVersionId1, request.DirectoryVersionId2
                    requests.Add(first, second)
                    let earlier = trees[first].Files |> Seq.map (fun file -> file.RelativePath) |> Set.ofSeq
                    let additions = List<FileSystemDifference>()

                    for file in trees[second].Files do
                        if not (earlier.Contains file.RelativePath) then
                            additions.Add(FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.File file.RelativePath)

                    reply { Grace.Types.Diff.DiffDto.Default with HasDifferences = additions.Count > 0; Differences = additions }

                let operations: Grace.CLI.Command.Diff.ReferenceDiffOperations =
                    {
                        UploadFiles = fun request -> reply request.FileVersions
                        ReadSavedTree = fun _ _ _ _ -> Task.FromResult(Ok [| trees[merged.RootDirectoryId] |])
                        SaveDirectories =
                            fun request ->
                                for tree in request.DirectoryVersions do
                                    trees.Add(tree.DirectoryVersionId, tree)

                                reply "saved"
                        CreateSave =
                            fun tree _ _ ->
                                savedId <- tree.DirectoryVersionId
                                reply "created"
                        GetCheckpoints = fun _ -> reply [| reference |]
                        GetDiff = compareTrees
                    }

                Console.SetOut output

                let settings =
                    Spectre.Console.AnsiConsoleSettings(
                        Ansi = Spectre.Console.AnsiSupport.No,
                        Out = Spectre.Console.AnsiConsoleOutput output,
                        Enrichment = Spectre.Console.ProfileEnrichment(UseDefaultEnrichers = false)
                    )

                Spectre.Console.AnsiConsole.Console <- Spectre.Console.AnsiConsole.Create settings
                let exitCode = (Grace.CLI.Command.Diff.runDiffToReferenceTypeWith operations parsed ReferenceType.Checkpoint).GetAwaiter().GetResult()
                Assert.That(exitCode, Is.Zero)
                Assert.That(savedId, Is.Not.EqualTo(merged.RootDirectoryId))
                Assert.That(requests |> Seq.exactlyOne, Is.EqualTo((checkpoint.DirectoryVersionId, savedId)))

                let rows =
                    output.ToString().Split('\n')
                    |> Array.map (fun row -> row.Trim())
                    |> Array.filter (fun row -> row.StartsWith("Add "))

                Assert.That(rows, Is.EquivalentTo([| "Add parent.txt"; "Add after.txt" |]))
            finally
                Spectre.Console.AnsiConsole.Console <- originalConsole
                Console.SetOut originalOut
                cleanWatchStatus ipc)

    /// Watch can remove its file after Rebase has observed the lock and read the last status.
    [<Test>]
    let ``Rebase does not recreate status deleted after the final inspection`` () =
        withRepo (fun root configuration ->
            let ipc = Services.IpcFileNameForRootDirectory root
            let prior, _ = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("prior"))
            let merged, mergedRoot = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("promoted"))
            let mutable deleted = false

            // Snapshot creation looks up the merged root after the final inspection and before opening the file.
            // Inserting the first key into an empty index needs no equality comparison.
            let comparer =
                { new IEqualityComparer<DirectoryVersionId> with
                    member _.GetHashCode(id) = id.GetHashCode()

                    member _.Equals(left, right) =
                        if not deleted && File.Exists(ipc) then
                            File.Delete(ipc)
                            deleted <- true

                        left = right
                }

            Assert.That(File.Exists(ipc), Is.False)
            let index = GraceIndex(comparer)
            index[merged.RootDirectoryId] <- mergedRoot

            try
                (Services.updateGraceWatchInterprocessFile prior None).GetAwaiter().GetResult()

                Assert.That(Services.inspectGraceWatchStatus().Result.WatchIsRunning, Is.True)

                (Services.updateGraceWatchInterprocessFilePreservingLiveWorkState { merged with Index = index } None).GetAwaiter().GetResult()

                Assert.That(deleted, Is.True, "The refresh never reached the merged root lookup.")
                Assert.That(File.Exists(ipc), Is.False, "Rebase recreated the status after Watch deleted it.")
            finally
                cleanWatchStatus ipc)

    /// A fresh status left by a killed Watch is not evidence that Watch still owns the working directory.
    [<Test>]
    let ``Rebase leaves an existing status untouched when the Watch lock is free or unknown`` () =
        withRepo (fun root configuration ->
            let ipc = Services.IpcFileNameForRootDirectory root
            let prior, _ = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("prior"))
            let merged, _ = status configuration (DirectoryVersionId.NewGuid()) "parent.txt" (Encoding.UTF8.GetBytes("promoted"))
            Assert.That(File.Exists(ipc), Is.False)

            try
                (Services.updateGraceWatchInterprocessFile prior None).GetAwaiter().GetResult()

                let original = File.ReadAllBytes(ipc)

                Assert.That(Services.inspectGraceWatchStatus().Result.IsLiveProcess, Is.True)

                for observation in [ WatchSession.Free; WatchSession.Unknown ] do
                    Services.setWatchLockOperationsForTests { Observe = (fun _ -> observation); TryTake = fun _ -> None }

                    (Services.updateGraceWatchInterprocessFilePreservingLiveWorkState merged None).GetAwaiter().GetResult()

                    Assert.That(File.ReadAllBytes(ipc), Is.EqualTo(original), string observation)
            finally
                SyntheticWatchLock.install ()
                cleanWatchStatus ipc)

    /// Proves restart consumes only pending Watch completion facts and cannot rewrite already-verified working bytes.
    [<Test>]
    let ``Watch restart terminalizes pending local completion without rewriting working files`` () =
        withRepo (fun root configuration ->
            let path = "watched.txt"
            let bytes = Encoding.UTF8.GetBytes("verified Watch replay bytes")
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) path bytes
            let eventCursor = "watch-cursor-0001"

            let target =
                WorkingDirectoryUpdateContracts.Target.create
                    configuration.RepositoryId
                    configuration.BranchId
                    targetStatus.RootDirectoryId
                    targetStatus.RootDirectorySha256Hash
                    targetStatus.RootDirectoryBlake3Hash
                |> required

            let operation =
                WorkingDirectoryUpdateContracts.Operation.watchReplay configuration.RepositoryId configuration.BranchId eventCursor
                |> required

            LocalStateDb.commitWorkingDirectoryUpdateCompletion
                configuration.GraceStatusFile
                targetStatus
                [| targetRoot |]
                (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.WatchFinalization eventCursor)
                target
                operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> ignore

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId root
                |> required

            let marker =
                WorkingDirectoryUpdateCoordination.Marker.create scope (WorkingDirectoryUpdateContracts.AttemptToken.create ()) target operation
                |> required

            WorkingDirectoryUpdateCoordination.Marker.write scope marker
            |> fun task -> task.GetAwaiter().GetResult()

            let workingPath = Path.Combine(root, path)
            File.WriteAllBytes(workingPath, bytes)

            let revisionBefore =
                LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                |> fun task -> task.Result

            use workingFileLock = new FileStream(workingPath, FileMode.Open, FileAccess.Read, FileShare.Read)

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.resumePendingFinalization CancellationToken.None Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | Some(actualCursor, WorkingDirectoryUpdateContracts.Outcome.Updated _) -> actualCursor |> should equal eventCursor
                | outcome -> Assert.Fail($"Expected resumed Watch completion, got {outcome}.")

            File.Exists(WorkingDirectoryUpdateCoordination.Scope.markerPath scope)
            |> should equal false

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)

            LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal revisionBefore)

    /// Proves failure after local completion resumes at terminal recording without a second mutation or status rewrite.
    [<Test>]
    let ``Watch local completion survives restart before terminal recording without reapplication`` () =
        withRepo (fun root configuration ->
            let path = "watched.txt"
            let currentBytes = Encoding.UTF8.GetBytes("current bytes")
            let targetBytes = Encoding.UTF8.GetBytes("accepted replay bytes")
            let currentStatus, _ = status configuration (DirectoryVersionId.NewGuid()) path currentBytes
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) path targetBytes
            let eventCursor = "watch-cursor-after-local-completion"

            LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile currentStatus
            |> fun task -> task.GetAwaiter().GetResult()
            |> ignore

            let workingPath = Path.Combine(root, path)
            File.WriteAllBytes(workingPath, currentBytes)

            let acceptedRevision =
                LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                |> fun task -> task.Result

            let injection =
                { Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none with
                    ThrowAt =
                        fun point ->
                            if point = Grace.CLI.Command.WorkingDirectoryUpdate.Watch.AfterCommit then
                                raise (IOException("injected exit after Watch local completion"))
                }

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.runAtRevision
                currentStatus
                targetStatus
                [| targetRoot |]
                (preparedContent path targetBytes)
                eventCursor
                acceptedRevision
                CancellationToken.None
                injection
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete _ -> ()
                | outcome -> Assert.Fail($"Expected pending Watch completion, got {outcome}.")

            File.ReadAllBytes(workingPath) |> should equal targetBytes

            let pendingRevision =
                LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                |> fun task -> task.Result

            use workingFileLock = new FileStream(workingPath, FileMode.Open, FileAccess.Read, FileShare.Read)

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.resumePendingFinalization CancellationToken.None Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | Some(actualCursor, WorkingDirectoryUpdateContracts.Outcome.Updated _) -> actualCursor |> should equal eventCursor
                | outcome -> Assert.Fail($"Expected resumed Watch terminal completion, got {outcome}.")

            LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal pendingRevision)

    /// Proves a Watch SQLite failure after verified local application remains truthfully incomplete and retryable.
    [<Test>]
    let ``Watch pre-commit failure after verified root returns update incomplete`` () =
        withRepo (fun root configuration ->
            let path = "watch-pre-commit.txt"
            let currentBytes = Encoding.UTF8.GetBytes("current Watch bytes")
            let targetBytes = Encoding.UTF8.GetBytes("verified Watch target bytes")
            let currentStatus, _ = status configuration (DirectoryVersionId.NewGuid()) path currentBytes
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) path targetBytes
            let eventCursor = "watch-cursor-before-local-commit"

            LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile currentStatus
            |> fun task -> task.GetAwaiter().GetResult()
            |> ignore

            let workingPath = Path.Combine(root, path)
            File.WriteAllBytes(workingPath, currentBytes)

            let acceptedRevision =
                LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                |> fun task -> task.Result

            let injection =
                { Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none with
                    ThrowAt =
                        fun point ->
                            if point = Grace.CLI.Command.WorkingDirectoryUpdate.Watch.BeforeCommit then
                                raise (IOException("injected Watch local completion failure"))
                }

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.runAtRevision
                currentStatus
                targetStatus
                [| targetRoot |]
                (preparedContent path targetBytes)
                eventCursor
                acceptedRevision
                CancellationToken.None
                injection
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete _ -> ()
                | outcome -> Assert.Fail($"Expected incomplete Watch local completion, got {outcome}.")

            File.ReadAllBytes(workingPath) |> should equal targetBytes

            let target =
                WorkingDirectoryUpdateContracts.Target.create
                    configuration.RepositoryId
                    configuration.BranchId
                    targetStatus.RootDirectoryId
                    targetStatus.RootDirectorySha256Hash
                    targetStatus.RootDirectoryBlake3Hash
                |> required

            let operation =
                WorkingDirectoryUpdateContracts.Operation.watchReplay configuration.RepositoryId configuration.BranchId eventCursor
                |> required

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal None

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId root
                |> required

            WorkingDirectoryUpdateCoordination.Marker.inspect scope target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal WorkingDirectoryUpdateCoordination.MarkerInspection.ExactMatch)

    /// A same-root acknowledgement must leave the revision sealed by a concurrent Reference Switch usable.
    [<Test>]
    let ``Watch same root newer cursor completes without rewriting working files`` () =
        withRepo (fun root configuration ->
            let path = "watched.txt"
            let bytes = Encoding.UTF8.GetBytes("same accepted root")
            let currentStatus, currentRoot = status configuration (DirectoryVersionId.NewGuid()) path bytes

            LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile currentStatus
            |> fun task -> task.GetAwaiter().GetResult()
            |> ignore

            let workingPath = Path.Combine(root, path)
            File.WriteAllBytes(workingPath, bytes)
            use workingFileLock = new FileStream(workingPath, FileMode.Open, FileAccess.Read, FileShare.Read)

            [ "watch-cursor-same-root-1"; "watch-cursor-same-root-2" ]
            |> List.iter (fun eventCursor ->
                let acceptedRevision =
                    LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                    |> fun task -> task.Result

                Grace.CLI.Command.WorkingDirectoryUpdate.Watch.runAtRevision
                    currentStatus
                    currentStatus
                    [| currentRoot |]
                    (preparedContent path bytes)
                    eventCursor
                    acceptedRevision
                    CancellationToken.None
                    Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none
                |> fun task -> task.GetAwaiter().GetResult()
                |> function
                    | WorkingDirectoryUpdateContracts.Outcome.Unchanged _ -> ()
                    | outcome -> Assert.Fail($"Expected same-root Watch completion, got {outcome}.")

                LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                |> fun task -> task.GetAwaiter().GetResult()
                |> should equal acceptedRevision)

            let finalCursor = "watch-cursor-same-root-2"

            let finalTarget =
                WorkingDirectoryUpdateContracts.Target.create
                    configuration.RepositoryId
                    configuration.BranchId
                    currentStatus.RootDirectoryId
                    currentStatus.RootDirectorySha256Hash
                    currentStatus.RootDirectoryBlake3Hash
                |> required

            let finalOperation =
                WorkingDirectoryUpdateContracts.Operation.watchReplay configuration.RepositoryId configuration.BranchId finalCursor
                |> required

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile finalTarget finalOperation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal))

    /// Proves malformed marker evidence retains pending Watch completion and never falls back to file mutation.
    [<Test>]
    let ``Watch finalizer retains pending completion for malformed marker evidence`` () =
        withRepo (fun root configuration ->
            let path = "watched.txt"
            let bytes = Encoding.UTF8.GetBytes("malformed marker bytes")
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) path bytes
            let target, operation = seedPendingWatchCompletion configuration targetStatus targetRoot "watch-cursor-malformed-marker"

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId root
                |> required

            let markerPath = WorkingDirectoryUpdateCoordination.Scope.markerPath scope

            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)) |> ignore

            File.WriteAllText(markerPath, "malformed marker evidence")
            let workingPath = Path.Combine(root, path)
            File.WriteAllBytes(workingPath, bytes)
            use workingFileLock = new FileStream(workingPath, FileMode.Open, FileAccess.Read, FileShare.Read)

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.resumePendingFinalization CancellationToken.None Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | Some(_, WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(_, failure)) ->
                    WorkingDirectoryUpdateContracts.Failure.reason failure
                    |> should contain "retained marker evidence"
                | outcome -> Assert.Fail($"Expected malformed-marker Watch completion, got {outcome}.")

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending))

    /// Proves cancellation before retry writes retains exact marker and pending Watch completion.
    [<Test>]
    let ``Watch finalizer cancellation before cleanup retains exact pending evidence`` () =
        withRepo (fun root configuration ->
            let bytes = Encoding.UTF8.GetBytes("cancel before cleanup")
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) "watched.txt" bytes
            let target, operation = seedPendingWatchCompletion configuration targetStatus targetRoot "watch-cursor-cancel-before-cleanup"
            let scope = writeExactMarker configuration root target operation
            use cancellation = new CancellationTokenSource()
            cancellation.Cancel()

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.resumePendingFinalization cancellation.Token Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | Some(_, WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete _) -> ()
                | outcome -> Assert.Fail($"Expected canceled Watch completion, got {outcome}.")

            File.Exists(WorkingDirectoryUpdateCoordination.Scope.markerPath scope)
            |> should equal true

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending))

    /// Proves cancellation after exact marker cleanup begins cannot interrupt terminal recording.
    [<Test>]
    let ``Watch finalizer ignores cancellation after exact cleanup begins`` () =
        withRepo (fun root configuration ->
            let bytes = Encoding.UTF8.GetBytes("cancel after cleanup begins")
            let targetStatus, targetRoot = status configuration (DirectoryVersionId.NewGuid()) "watched.txt" bytes
            let target, operation = seedPendingWatchCompletion configuration targetStatus targetRoot "watch-cursor-cancel-after-cleanup"
            let scope = writeExactMarker configuration root target operation
            use cancellation = new CancellationTokenSource()

            let injection =
                { Grace.CLI.Command.WorkingDirectoryUpdate.Watch.none with
                    DeleteMarker =
                        fun markerPath ->
                            cancellation.Cancel()
                            File.Delete(markerPath)
                }

            Grace.CLI.Command.WorkingDirectoryUpdate.Watch.resumePendingFinalization cancellation.Token injection
            |> fun task -> task.GetAwaiter().GetResult()
            |> function
                | Some(_, WorkingDirectoryUpdateContracts.Outcome.Updated _) -> ()
                | outcome -> Assert.Fail($"Expected terminal Watch completion after cleanup began, got {outcome}.")

            File.Exists(WorkingDirectoryUpdateCoordination.Scope.markerPath scope)
            |> should equal false

            LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
            |> fun task -> task.GetAwaiter().GetResult()
            |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal))
