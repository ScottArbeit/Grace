namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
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

/// Stops tracked updates between steps on disposable repositories, then retries the same recorded operation through each production entry.
[<NonParallelizable>]
module WorkingDirectoryUpdateReplacementTests =
    /// Stops the test when a fixture value is invalid.
    let private required =
        function
        | Ok value -> value
        | Error error -> invalidOp error

    /// Waits for one task.
    let private wait (task: Task<'T>) = task.GetAwaiter().GetResult()

    /// Supplies prepared bytes for every target file.
    type private Reader(files: Map<string, string>) =
        interface WorkingDirectoryUpdateContracts.IPreparedContentReader with
            member _.FilePaths = files |> Map.toSeq |> Seq.map fst
            member _.OpenReadAsync(path, _) = Task.FromResult(new MemoryStream(Encoding.UTF8.GetBytes(files[string path]), false) :> Stream)
            member _.Dispose() = ()

    /// Returns the files before and after one named update. "keep.txt" never changes.
    let private shape name =
        let files entries = Map.ofList (("keep.txt", "keep") :: entries)

        match name with
        | "file-to-directory" ->
            files [ "item", "old" ],
            files [ "item/new.txt", "new"
                    "item/sub/second.txt", "second" ]
        | "directory-to-file" ->
            files [ "item/deep/old.txt", "old"
                    "item/side.txt", "side" ],
            files [ "item", "new" ]
        | "edit-add-remove" ->
            files [ "src/edit.txt", "old"
                    "src/gone.txt", "gone"
                    "src/stay.txt", "stay" ],
            files [ "src/added.txt", "added"
                    "src/edit.txt", "new"
                    "src/more/extra.txt", "extra"
                    "src/stay.txt", "stay" ]
        | other -> invalidArg (nameof name) other

    /// Returns the parent of one normalized path.
    let private parent (path: string) =
        match path.LastIndexOf '/' with
        | -1 -> Constants.RootDirectoryPath
        | index -> path.Substring(0, index)

    /// Returns every non-root directory that the files need.
    let private directoriesOf (files: Map<string, string>) =
        let rec up path =
            match parent path with
            | value when value = Constants.RootDirectoryPath -> []
            | value -> value :: up value

        files
        |> Map.toList
        |> List.collect (fst >> up)
        |> List.distinct

    /// Builds one complete rooted status whose hashes come from the production functions.
    let private status (configuration: GraceConfiguration) (files: Map<string, string>) =
        let index = GraceIndex()

        let rec build (path: string) : LocalDirectoryVersion =
            let children: LocalDirectoryVersion list =
                directoriesOf files
                |> List.filter (fun value -> parent value = path)
                |> List.map build

            let direct =
                files
                |> Map.toList
                |> List.filter (fun (file, _) -> parent file = path)
                |> List.map (fun (file, text) ->
                    let bytes = Encoding.UTF8.GetBytes text

                    LocalFileVersion.CreateWithHashes
                        (RelativePath file)
                        (Sha256Hash(
                            Convert
                                .ToHexString(SHA256.HashData bytes)
                                .ToLowerInvariant()
                        ))
                        (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
                        false
                        (int64 bytes.Length)
                        (Grace.Shared.Utilities.getCurrentInstant ())
                        true
                        DateTime.UtcNow)

            let entries =
                [|
                    for child in children do
                        Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash
                    for file in direct do
                        Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
                |]

            let directory =
                LocalDirectoryVersion.CreateWithHashes
                    (DirectoryVersionId.NewGuid())
                    configuration.OwnerId
                    configuration.OrganizationId
                    configuration.RepositoryId
                    (RelativePath path)
                    (Services.computeSha256ForDirectoryEntries (RelativePath path) entries)
                    (Services.computeBlake3ForDirectory (RelativePath path) entries)
                    (List<DirectoryVersionId>(
                        children
                        |> List.map (fun child -> child.DirectoryVersionId)
                    ))
                    (List<LocalFileVersion>(direct))
                    (entries |> Array.sumBy (fun entry -> entry.Size))
                    DateTime.UtcNow

            index[directory.DirectoryVersionId] <- directory
            directory

        let root = build Constants.RootDirectoryPath

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        }

    /// Describes every path outside .grace with its kind and text.
    let private tree root =
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        |> Seq.map (fun path ->
            Path
                .GetRelativePath(root, path)
                .Replace('\\', '/'),
            path)
        |> Seq.filter (fun (relative, _) ->
            relative <> ".grace"
            && not (relative.StartsWith ".grace/"))
        |> Seq.map (fun (relative, path) ->
            if Directory.Exists path then
                relative + "/"
            else
                $"{relative}={File.ReadAllText path}")
        |> Seq.sort
        |> String.concat " "

    /// Describes the tree a finished update must leave.
    let private expected (files: Map<string, string>) =
        Seq.append
            (directoriesOf files
             |> Seq.map (fun path -> path + "/"))
            (files
             |> Map.toSeq
             |> Seq.map (fun (path, text) -> $"{path}={text}"))
        |> Seq.sort
        |> String.concat " "

    /// Shortens one outcome to its case and reason.
    let private describe outcome =
        let reason (failure: WorkingDirectoryUpdateContracts.Failure) = WorkingDirectoryUpdateContracts.Failure.reason failure

        match outcome with
        | WorkingDirectoryUpdateContracts.Outcome.Updated _ -> "Updated"
        | WorkingDirectoryUpdateContracts.Outcome.Unchanged _ -> "Unchanged"
        | WorkingDirectoryUpdateContracts.Outcome.Rejected failure -> $"Rejected: {reason failure}"
        | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure -> $"UpdateIncomplete: {reason failure}"
        | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete (_, failure) -> $"FinalizationIncomplete: {reason failure}"

    /// Holds one disposable repository that runs the same recorded operation as often as asked.
    type private Repository =
        {
            Root: string
            /// Runs one attempt at the given target files and returns the short outcome.
            Attempt: Map<string, string> -> WorkingDirectoryUpdate.LocalApplication.FailureInjection -> string
            /// Returns whether the local database now describes the given target files.
            Saved: Map<string, string> -> bool
            /// Returns the operation and target recorded by the marker, if there is one.
            Marker: unit -> (string * string) option
            /// Removes the marker, which leaves a tree that no recorded operation explains.
            ForgetMarker: unit -> unit
        }

    /// Creates a repository holding the starting files, runs the test, and removes the repository.
    let private withRepository caller (before: Map<string, string>) action =
        let root = Path.Combine(Path.GetTempPath(), $"grace-wdu-replacement-{Guid.NewGuid():N}")
        let originalDirectory = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult

        try
            Directory.CreateDirectory root |> ignore
            Environment.CurrentDirectory <- root
            let configuration = GraceConfiguration()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.BranchId <- Guid.NewGuid()
            configuration.RootDirectory <- root
            configuration.StandardizedRootDirectory <- Grace.Shared.Utilities.normalizeFilePath root
            configuration.GraceDirectory <- Path.Combine(root, Constants.GraceConfigDirectory)
            configuration.ObjectDirectory <- Path.Combine(configuration.GraceDirectory, Constants.GraceObjectsDirectory)
            configuration.GraceStatusFile <- Path.Combine(configuration.GraceDirectory, Constants.GraceLocalStateDbFileName)
            configuration.GraceObjectCacheFile <- configuration.GraceStatusFile
            configuration.ConfigurationDirectory <- configuration.GraceDirectory

            Directory.CreateDirectory configuration.GraceDirectory
            |> ignore

            saveConfigFile (Path.Combine(configuration.GraceDirectory, Constants.GraceConfigFileName)) configuration
            resetConfiguration ()
            Services.parseResult <- GraceCommand.fullRootCommand.Value.Parse(Array.empty<string>)
            let configuration = Current()

            for path in directoriesOf before do
                Directory.CreateDirectory(Path.Combine(root, path))
                |> ignore

            for KeyValue (path, text) in before do
                File.WriteAllText(Path.Combine(root, path), text)

            LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile (status configuration before)
            |> fun task -> task.GetAwaiter().GetResult() |> ignore

            let currentStatus =
                LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                |> wait

            // Every attempt at the same files must name the same target, so each target status is built once.
            let targets = Dictionary<Map<string, string>, GraceStatus>()

            let targetStatusOf files =
                match targets.TryGetValue files with
                | true, value -> value
                | _ ->
                    let value = status configuration files
                    targets[files] <- value
                    value

            let referenceId = ReferenceId.NewGuid()

            let attempt files injection =
                let targetStatus = targetStatusOf files
                let metadata = Seq.toArray targetStatus.Index.Values

                let manifest =
                    [
                        for directory in targetStatus.Index.Values do
                            if directory.DirectoryVersionId
                               <> targetStatus.RootDirectoryId then
                                WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                            for file in directory.Files do
                                WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                    ]
                    |> WorkingDirectoryUpdateContracts.PreparedManifest.create
                    |> required

                let target =
                    WorkingDirectoryUpdateContracts.Target.create
                        configuration.RepositoryId
                        configuration.BranchId
                        targetStatus.RootDirectoryId
                        targetStatus.RootDirectorySha256Hash
                        targetStatus.RootDirectoryBlake3Hash
                    |> required

                let prepared =
                    WorkingDirectoryUpdateContracts.PreparedContent.create manifest (new Reader(files)) CancellationToken.None
                    |> wait
                    |> required

                let revision =
                    LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                    |> wait

                let runBranch selection =
                    let acceptedPhase =
                        WorkingDirectoryUpdateContracts.AcceptedBranchPhase.noSave currentStatus revision configuration.BranchId
                        |> required

                    let graph =
                        WorkingDirectoryUpdateContracts.ResolvedTargetGraph.create acceptedPhase selection target targetStatus metadata manifest
                        |> required

                    WorkingDirectoryUpdate.run acceptedPhase selection graph prepared "replacement" CancellationToken.None injection
                    |> wait
                    |> WorkingDirectoryUpdate.projectRunOutcome

                let runConnect force =
                    WorkingDirectoryUpdate.Connect.run
                        target
                        currentStatus
                        targetStatus
                        prepared
                        "branch-event-v1:1"
                        force
                        "replacement"
                        CancellationToken.None
                        injection
                    |> wait

                match caller with
                | "Switch" -> runBranch WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                | "Reference" -> runBranch (WorkingDirectoryUpdateContracts.BranchSelection.Reference referenceId)
                | "Watch" ->
                    WorkingDirectoryUpdate.Watch.runAtRevision
                        currentStatus
                        targetStatus
                        metadata
                        prepared
                        "branch-event-v1:2"
                        "replacement"
                        revision
                        CancellationToken.None
                        injection
                    |> wait
                | "Connect" -> runConnect false
                | "ConnectForce" -> runConnect true
                | other -> invalidArg (nameof caller) other
                |> describe

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId root
                |> required

            action
                {
                    Root = root
                    Attempt = attempt
                    Saved =
                        fun files ->
                            (LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                             |> wait)
                                .RootDirectoryId = (targetStatusOf files).RootDirectoryId
                    Marker =
                        fun () ->
                            WorkingDirectoryUpdateCoordination.Marker.readEvidence scope
                            |> wait
                            |> Option.map (fun evidence -> evidence.OperationId, evidence.Target)
                    ForgetMarker = fun () -> File.Delete(WorkingDirectoryUpdateCoordination.Scope.markerPath scope)
                }
        finally
            Services.clearShouldIgnoreCache ()
            Services.parseResult <- originalParseResult
            Environment.CurrentDirectory <- originalDirectory
            resetConfiguration ()
            SqliteConnection.ClearAllPools()
            if Directory.Exists root then Directory.Delete(root, true)

    /// Uses normal effects.
    let private normal = WorkingDirectoryUpdate.LocalApplication.none

    /// Throws once the given number of file or directory steps has finished.
    let private stopAfter count =
        let mutable finished = 0

        { normal with
            ThrowAt =
                fun point ->
                    if point = WorkingDirectoryUpdate.LocalApplication.DuringApplication then
                        finished <- finished + 1
                        if finished = count then raise (IOException "injected stop")
        }

    /// Throws at one named boundary.
    let private stopAt boundary = { normal with ThrowAt = fun point -> if point = boundary then raise (IOException "injected stop") }

    /// Requires a finished update: the exact target tree, the saved target status, and no marker.
    let private assertFinished (repository: Repository) after (outcome: string) =
        Assert.Multiple (fun () ->
            Assert.That(outcome, Is.EqualTo "Updated")
            Assert.That(tree repository.Root, Is.EqualTo(expected after))
            Assert.That(repository.Saved after, Is.True)
            Assert.That(repository.Marker(), Is.EqualTo None))

    /// A stop after each step, and at both boundaries before the commit, resumes on the next attempt.
    [<Test>]
    let ``stopped tracked update resumes from every step``
        ([<Values("Switch", "Reference", "Watch", "Connect", "ConnectForce")>] caller: string)
        ([<Values("file-to-directory", "directory-to-file", "edit-add-remove")>] name: string)
        =
        let before, after = shape name

        /// Stops one new repository, then retries once. Returns false when the update finished before the stop.
        let stopAndResume injection =
            withRepository caller before (fun repository ->
                let first = repository.Attempt after injection

                if first = "Updated" then
                    assertFinished repository after first
                    false
                else
                    let half = tree repository.Root
                    let marker = repository.Marker()

                    Assert.Multiple (fun () ->
                        Assert.That(first, Is.EqualTo "UpdateIncomplete: injected stop")
                        Assert.That(marker.IsSome, Is.True)
                        Assert.That(repository.Saved after, Is.False))

                    TestContext.Out.WriteLine $"stopped at: {half}"
                    assertFinished repository after (repository.Attempt after normal)
                    true)

        let mutable step = 1

        while stopAndResume (stopAfter step) do
            step <- step + 1

        Assert.That(step, Is.GreaterThan 3, "The update must have several steps to stop between.")

        for boundary in
            [
                WorkingDirectoryUpdate.LocalApplication.BeforeTargetVerification
                WorkingDirectoryUpdate.LocalApplication.BeforeCommit
            ] do
            Assert.That(stopAndResume (stopAt boundary), Is.True)

    /// An update that is stopped after every single step still finishes.
    [<Test>]
    let ``tracked update stopped after each step in turn finishes``
        ([<Values("Switch", "Reference", "Watch", "Connect", "ConnectForce")>] caller: string)
        ([<Values("file-to-directory", "directory-to-file", "edit-add-remove")>] name: string)
        =
        let before, after = shape name

        withRepository caller before (fun repository ->
            let mutable outcome = repository.Attempt after (stopAfter 1)
            let mutable attempts = 1

            while outcome = "UpdateIncomplete: injected stop"
                  && attempts < 20 do
                outcome <- repository.Attempt after (stopAfter 1)
                attempts <- attempts + 1

            Assert.That(attempts, Is.GreaterThan 3)
            assertFinished repository after outcome)

    /// Writes one text file, creating its parents.
    let private write root path (text: string) =
        let full = Path.Combine(root, path)

        Directory.CreateDirectory(Path.GetDirectoryName full)
        |> ignore

        File.WriteAllText(full, text)

    /// Changes one already updated path so it is no longer the recorded new state, and returns how to undo that.
    let private mismatch root change =
        let full path = Path.Combine(root, path)

        match change with
        | "new file has other bytes" ->
            write root "item/new.txt" "mine"
            fun () -> write root "item/new.txt" "new"
        | "extra file in new directory" ->
            write root "item/mine.txt" "mine"
            fun () -> File.Delete(full "item/mine.txt")
        | "extra directory in new directory" ->
            Directory.CreateDirectory(full "item/mine")
            |> ignore

            fun () -> Directory.Delete(full "item/mine")
        | "file where a new directory was" ->
            Directory.Delete(full "item", true)
            write root "item" "mine"
            fun () -> File.Delete(full "item")
        | "replaced file has other bytes" ->
            write root "item" "mine"
            fun () -> write root "item" "new"
        | "directory where the new file was" ->
            File.Delete(full "item")
            write root "item/mine.txt" "mine"
            fun () -> Directory.Delete(full "item", true)
        | "edited file has neither old nor new bytes" ->
            write root "src/edit.txt" "mine"
            fun () -> write root "src/edit.txt" "new"
        | "added file has other bytes" ->
            write root "src/added.txt" "mine"
            fun () -> write root "src/added.txt" "added"
        | "extra file in retained directory" ->
            write root "src/more/mine.txt" "mine"
            fun () -> File.Delete(full "src/more/mine.txt")
        | "unchanged file was deleted" ->
            File.Delete(full "src/stay.txt")
            fun () -> write root "src/stay.txt" "stay"
        | "edited file was deleted" ->
            File.Delete(full "src/edit.txt")
            fun () -> write root "src/edit.txt" "new"
        | "retained directory was deleted" ->
            let files =
                Directory.GetFiles(full "src", "*", SearchOption.AllDirectories)
                |> Array.map (fun path -> path, File.ReadAllText path)

            Directory.Delete(full "src", true)

            fun () ->
                for path, text in files do
                    write root path text
        | other -> invalidArg (nameof change) other

    /// A retry refuses anything but the exact recorded new state, changes nothing, keeps the marker, and resumes once the change is undone.
    [<Test>]
    let ``retry refuses a mismatch and keeps the marker until it is undone``
        ([<Values("Switch", "Reference", "Watch", "Connect", "ConnectForce")>] caller: string)
        ([<Values("file-to-directory|new file has other bytes",
                  "file-to-directory|extra file in new directory",
                  "file-to-directory|extra directory in new directory",
                  "file-to-directory|file where a new directory was",
                  "directory-to-file|replaced file has other bytes",
                  "directory-to-file|directory where the new file was",
                  "edit-add-remove|edited file has neither old nor new bytes",
                  "edit-add-remove|added file has other bytes",
                  "edit-add-remove|extra file in retained directory",
                  "edit-add-remove|unchanged file was deleted",
                  "edit-add-remove|edited file was deleted",
                  "edit-add-remove|retained directory was deleted")>] case: string)
        =
        let parts = case.Split '|'
        let before, after = shape parts[0]

        withRepository caller before (fun repository ->
            let first = repository.Attempt after (stopAt WorkingDirectoryUpdate.LocalApplication.BeforeTargetVerification)
            Assert.That(first, Is.EqualTo "UpdateIncomplete: injected stop")
            let recorded = repository.Marker()
            Assert.That(recorded.IsSome, Is.True)
            let undo = mismatch repository.Root parts[1]
            let changed = tree repository.Root

            for _ in 1..2 do
                let refused = repository.Attempt after normal
                TestContext.Out.WriteLine refused

                Assert.Multiple (fun () ->
                    Assert.That(refused, Does.StartWith "Rejected")
                    Assert.That(tree repository.Root, Is.EqualTo changed)
                    Assert.That(repository.Marker(), Is.EqualTo recorded)
                    Assert.That(repository.Saved after, Is.False))

            undo ()
            assertFinished repository after (repository.Attempt after normal))

    /// Cancelling a retry before it changes anything keeps the marker that explains the half changed tree.
    [<TestCase("Switch")>]
    [<TestCase("Reference")>]
    [<TestCase("Watch")>]
    [<TestCase("Connect")>]
    [<TestCase("ConnectForce")>]
    let ``cancelled retry keeps the marker of a half changed tree`` (caller: string) =
        let before, after = shape "file-to-directory"

        withRepository caller before (fun repository ->
            repository.Attempt after (stopAfter 2) |> ignore
            let recorded = repository.Marker()
            let half = tree repository.Root

            let cancelled =
                repository.Attempt
                    after
                    { normal with
                        ThrowAt =
                            fun point ->
                                if point = WorkingDirectoryUpdate.LocalApplication.BeforeMutation then
                                    raise (OperationCanceledException "injected cancellation")
                    }

            Assert.Multiple (fun () ->
                Assert.That(recorded.IsSome, Is.True)
                Assert.That(cancelled, Does.StartWith "Rejected")
                Assert.That(tree repository.Root, Is.EqualTo half)
                Assert.That(repository.Marker(), Is.EqualTo recorded))

            assertFinished repository after (repository.Attempt after normal))

    /// Exact new bytes alone are not enough: without the marker, or for another target, the half changed tree is refused.
    [<Test>]
    let ``half changed tree is refused without its own recorded operation``
        ([<Values("Switch", "Reference", "Watch")>] caller: string)
        ([<Values("file-to-directory", "directory-to-file", "edit-add-remove")>] name: string)
        ([<Values(true, false)>] forget: bool)
        =
        let before, after = shape name

        withRepository caller before (fun repository ->
            repository.Attempt after (stopAt WorkingDirectoryUpdate.LocalApplication.BeforeTargetVerification)
            |> ignore

            let recorded = repository.Marker()
            Assert.That(recorded.IsSome, Is.True)
            let half = tree repository.Root
            if forget then repository.ForgetMarker()
            let requested = if forget then after else after.Add("other.txt", "other")
            let refused = repository.Attempt requested normal

            Assert.Multiple (fun () ->
                Assert.That(refused, Does.StartWith "Rejected")
                Assert.That(tree repository.Root, Is.EqualTo half)
                Assert.That(repository.Marker(), Is.EqualTo(if forget then None else recorded))
                Assert.That(repository.Saved requested, Is.False)))

    /// Without a marker, nothing explains a tracked path that is already gone from a directory that becomes a file, so a new update refuses.
    [<Test>]
    let ``new update refuses to replace a directory with a missing tracked entry``
        ([<Values("Switch", "Reference", "Watch", "Connect", "ConnectForce")>] caller: string)
        ([<Values("item/side.txt", "item/deep/old.txt", "item/deep")>] missing: string)
        =
        let before, after = shape "directory-to-file"

        withRepository caller before (fun repository ->
            let full = Path.Combine(repository.Root, missing)
            if Directory.Exists full then Directory.Delete(full, true) else File.Delete full
            let changed = tree repository.Root
            let refused = repository.Attempt after normal
            TestContext.Out.WriteLine refused

            Assert.Multiple (fun () ->
                Assert.That(refused, Does.StartWith "Rejected")
                Assert.That(tree repository.Root, Is.EqualTo changed)
                Assert.That(repository.Marker(), Is.EqualTo None)
                Assert.That(repository.Saved after, Is.False))

            for KeyValue (path, text) in before do
                write repository.Root path text

            assertFinished repository after (repository.Attempt after normal))

    /// A change made just before one step of a replacement is refused, and the changed file stays on disk.
    [<TestCase("file-to-directory", 0, "item")>]
    [<TestCase("file-to-directory", 1, "item")>]
    [<TestCase("directory-to-file", 0, "item/side.txt")>]
    [<TestCase("directory-to-file", 1, "item/deep/mine.txt")>]
    [<TestCase("directory-to-file", 3, "item/mine.txt")>]
    [<TestCase("directory-to-file", 4, "item/mine.txt")>]
    let ``change made before a replacement step survives`` (name: string, beforeAction: int, path: string) =
        let before, after = shape name

        withRepository "Switch" before (fun repository ->
            let mutable reached = false

            let outcome =
                repository.Attempt
                    after
                    { normal with
                        BeforeAction =
                            fun index ->
                                if index = beforeAction then
                                    reached <- true
                                    write repository.Root path "mine"
                    }

            TestContext.Out.WriteLine outcome

            Assert.Multiple (fun () ->
                Assert.That(reached, Is.True)

                Assert.That(
                    outcome,
                    Does
                        .StartWith("Rejected")
                        .Or.StartWith("UpdateIncomplete")
                )

                Assert.That(File.ReadAllText(Path.Combine(repository.Root, path)), Is.EqualTo "mine")
                Assert.That(repository.Saved after, Is.False)))
