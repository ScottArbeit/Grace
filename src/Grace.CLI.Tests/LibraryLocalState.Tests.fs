namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.LibraryOperation
open Grace.CLI.LibraryLocalState
open Grace.Shared.Utilities
open Grace.Shared.Parameters.Library
open Grace.Types.Common
open System.Threading.Tasks
open Grace.Types.Library
open Microsoft.Data.Sqlite
open NUnit.Framework
open NUnit.Framework.Interfaces
open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open Microsoft.Win32.SafeHandles

/// Turns an ordinary file into a reparse point, which Windows lets any user do with a third-party tag. Tests use it
/// where a symbolic link would need a privilege the test account may not hold.
module internal ReparseFixture =

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private DeviceIoControl(
        SafeFileHandle device,
        uint32 controlCode,
        byte[] input,
        int inputSize,
        nativeint output,
        int outputSize,
        int& returned,
        nativeint overlapped
    )

    /// Adds a third-party reparse tag to an existing file. Its data stream, and so its bytes, stay as they were.
    let tag (path: string) =
        let backupSemantics = 0x02000000u
        let genericWrite = 0x40000000u
        let setReparsePoint = 0x000900A4u
        let data = [| 1uy; 2uy; 3uy; 4uy |]
        let buffer = Array.zeroCreate<byte>(24 + data.Length)

        BitConverter.GetBytes(0x00000123u).CopyTo(buffer, 0)

        BitConverter.GetBytes(uint16 data.Length).CopyTo(buffer, 4)

        Guid.NewGuid().ToByteArray().CopyTo(buffer, 8)
        data.CopyTo(buffer, 24)

        use handle =
            LibraryWin32.CreateFileW(
                LibraryWin32.extendedPath path,
                genericWrite,
                0u,
                0n,
                LibraryWin32.OpenExisting,
                LibraryWin32.OpenReparsePoint ||| backupSemantics,
                0n
            )

        if handle.IsInvalid then
            raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))

        let mutable returned = 0

        if not (DeviceIoControl(handle, setReparsePoint, buffer, buffer.Length, 0n, 0, &returned, 0n)) then
            raise (ComponentModel.Win32Exception(Marshal.GetLastWin32Error()))

/// Makes directory junctions, which need no privilege on Windows.
module internal Junction =

    /// Makes `link` a junction to `target`, and fails the test if it can't.
    let create (link: string) (target: string) =
        let start = Diagnostics.ProcessStartInfo("pwsh", UseShellExecute = false, CreateNoWindow = true)
        start.Environment["GRACE_JUNCTION_TEST_LINK"] <- link
        start.Environment["GRACE_JUNCTION_TEST_TARGET"] <- target

        [|
            "-NoProfile"
            "-NonInteractive"
            "-Command"
            "New-Item -ItemType Junction -Path $env:GRACE_JUNCTION_TEST_LINK -Target $env:GRACE_JUNCTION_TEST_TARGET -ErrorAction Stop | Out-Null"
        |]
        |> Array.iter start.ArgumentList.Add

        use made = Diagnostics.Process.Start(start)
        made.WaitForExit()
        Assert.That(made.ExitCode, Is.Zero, "PowerShell made the junction.")

        Assert.That(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint), Is.True, "The junction exists.")

/// Creates temporary directories inside one new root, and deletes only the directories it created. A path alone doesn't
/// show that, because another directory can take the same name. So each directory gets a marker file with a random ID that
/// only this instance knows. Without the right marker, cleanup reports an error and deletes nothing.
type internal OwnedTemporaryDirectories(parent: string) =
    let root = Path.Combine(Path.GetFullPath parent, $"grace-cli-tests-{Guid.NewGuid():N}")

    /// The ID in the marker of each directory that this instance created and hasn't deleted, the root included.
    let markers = Dictionary<string, string>(StringComparer.Ordinal)
    let mutable created = 0

    /// The path of the marker inside a directory.
    let markerPath directory = Path.Combine(directory, ".grace-cli-tests-owner")

    /// Creates and marks a directory whose name must be unused. A link counts as a use, even if what it points to is gone.
    let createMarked directory =
        if Path.Exists directory then
            invalidOp $"Refusing to use '{directory}': it already exists, and this test run didn't create it."

        Directory.CreateDirectory directory |> ignore
        let id = Guid.NewGuid().ToString("N")
        use marker = new StreamWriter(new FileStream(markerPath directory, FileMode.CreateNew, FileAccess.Write))
        marker.Write id
        markers.Add(directory, id)

    /// Refuses a directory unless it is the one this instance created: present, not a link, and holding its own marker.
    let verify (directory: string) =
        let refuse reason = invalidOp $"Refusing to delete '{directory}': {reason}"
        let info = DirectoryInfo directory

        if not info.Exists then
            refuse "it's missing, so its owner can't be checked."

        if info.Attributes.HasFlag FileAttributes.ReparsePoint then
            refuse "a link has taken its place."

        let marker = markerPath directory

        if not (File.Exists marker) || File.ReadAllText marker <> markers[directory] then
            refuse "it doesn't have the marker this test run wrote, so it may be a different directory."

    /// Deletes a verified directory that holds only its marker. This isn't recursive, so anything else keeps the directory.
    let deleteMarked directory =
        if Directory.GetFileSystemEntries(directory).Length <> 1 then
            invalidOp $"Refusing to delete '{directory}': it holds something this test run didn't record."

        File.Delete(markerPath directory)
        Directory.Delete directory
        markers.Remove directory |> ignore

    /// Closes the idle pooled connections of one database. Windows won't delete an open file. Clearing every pool would
    /// also affect databases that belong to other tests. The text must match LocalStateDb.openConnection, because SQLite
    /// finds a pool by its connection string.
    let closePool databasePath =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- databasePath
        builder.Mode <- SqliteOpenMode.ReadWriteCreate
        builder.Pooling <- true
        builder.DefaultTimeout <- 30
        use connection = new SqliteConnection(builder.ToString())
        SqliteConnection.ClearPool connection

    /// The directory that holds everything this instance creates. It exists only while it holds something.
    member _.Root = root

    /// Creates a directory and records that this instance owns it. The names are short because some tests need long paths.
    member _.Create() =
        lock markers (fun () ->
            if markers.ContainsKey root then verify root else createMarked root
            created <- created + 1
            let path = Path.Combine(root, string created)
            createMarked path
            path)

    /// Deletes a directory that Create returned, and the root once nothing is left in it. Any other path, and any
    /// directory that isn't provably the one Create made, is refused before anything is deleted. The marker goes last, so
    /// the caller can try again if a file couldn't be deleted.
    member _.Delete(path: string) =
        lock markers (fun () ->
            if
                path = root
                || not (markers.ContainsKey path)
                || Path.GetDirectoryName path <> root
            then
                invalidOp $"Refusing to delete '{path}': this test run didn't create it in '{root}'."

            verify root
            verify path

            let withoutLinks = EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint)

            Directory.EnumerateFiles(path, "*.db", withoutLinks) |> Seq.iter closePool

            // Deleting a link here removes the link and leaves what it points to. On Linux, DirectoryInfo.Delete can't
            // remove a link once its destination is gone, which happens when this loop deletes the destination first.
            // File.Delete removes any link there. Windows needs the directory delete for a junction.
            for entry in DirectoryInfo(path).GetFileSystemInfos() do
                match entry with
                | link when
                    link.Attributes.HasFlag FileAttributes.ReparsePoint
                    && not (OperatingSystem.IsWindows())
                    ->
                    File.Delete link.FullName
                | :? DirectoryInfo as directory -> directory.Delete true
                | file when file.FullName = markerPath path -> ()
                | file -> file.Delete()

            deleteMarked path

            if markers.Count = 1 then
                deleteMarked root)

/// Gives each test in a module its own temp directory, and deletes that directory when the test ends, even if it failed.
/// Grace's own temp files, such as the update leases under Grace/repositories, go there too. If the delete fails, NUnit
/// adds that error after the test's own error. It changes the temp directory of the whole process, so the module must also
/// be NonParallelizable.
[<AttributeUsage(AttributeTargets.Class)>]
type internal OwnTempDirectoryAttribute(directories: Lazy<OwnedTemporaryDirectories>) =
    inherit NUnitAttribute()

    /// The variables that choose the temp directory on Windows and Linux.
    static let variables = [| "TMP"; "TEMP"; "TMPDIR" |]

    /// Shared by every test in the run, so they all use one root in the original temp directory.
    static let shared = lazy (OwnedTemporaryDirectories(Path.GetTempPath()))

    let mutable current = None

    /// NUnit uses the shared root. Tests of the action supply a separate owner so they can retry a failed delete.
    new() = OwnTempDirectoryAttribute(shared)

    interface ITestAction with
        member _.Targets = ActionTargets.Test

        member _.BeforeTest _ =
            let directory = directories.Value.Create()

            let previous =
                variables
                |> Array.map (fun name -> name, Environment.GetEnvironmentVariable name)

            current <- Some(directory, previous)

            for name in variables do
                Environment.SetEnvironmentVariable(name, directory)

        member _.AfterTest _ =
            match current with
            | None -> ()
            | Some(directory, previous) ->
                current <- None

                for name, value in previous do
                    Environment.SetEnvironmentVariable(name, value)

                directories.Value.Delete directory

/// Checks that cleanup deletes what a test run created and nothing else. Every path is inside the test's own temp directory.
[<NonParallelizable; OwnTempDirectory>]
module OwnedTemporaryDirectoriesTests =

    open NUnit.Framework.Internal.Commands

    /// Creates a directory with one file in it, as if it had been there before the test run.
    let private existing path =
        Directory.CreateDirectory path |> ignore
        File.WriteAllText(Path.Combine(path, "keep.txt"), "keep")

    /// Makes a directory link without needing a privilege on Windows.
    let private linkTo (link: string) outside =
        if OperatingSystem.IsWindows() then
            Junction.create link outside
        else
            Directory.CreateSymbolicLink(link, outside) |> ignore

    /// Checks that cleanup refused instead of deleting.
    let private refuses (action: unit -> unit) = Assert.Throws<InvalidOperationException>(Action action) |> ignore

    /// Checks that a directory made by `existing` still has its file.
    let private kept path = Assert.That(File.Exists(Path.Combine(path, "keep.txt")), Is.True, $"'{path}' was kept.")

    /// The right path isn't enough. If another directory has taken the name, both it and the moved original stay.
    [<TestCase("directory"); TestCase("root"); TestCase("swapped"); TestCase("link to directory"); TestCase("link to root")>]
    let ``delete refuses a replacement with the same name`` (kind: string) =
        let parent = Path.GetTempPath()
        let directories = OwnedTemporaryDirectories parent
        let mine, second = directories.Create(), directories.Create()
        let aside = Path.Combine(parent, "aside")
        existing mine
        existing second

        match kind with
        | "directory" ->
            Directory.Move(mine, aside)
            existing mine
        | "root" ->
            Directory.Move(directories.Root, aside)
            existing directories.Root
            existing mine
            existing second
        | "link to directory" ->
            Directory.Move(mine, aside)
            linkTo mine aside
        | "link to root" ->
            Directory.Move(directories.Root, aside)
            linkTo directories.Root aside
        | _ ->
            Directory.Move(mine, aside)
            Directory.Move(second, mine)
            Directory.Move(aside, second)

        refuses (fun () -> directories.Delete mine)
        kept mine
        kept second

        if kind.EndsWith "directory" then
            kept aside

        if kind.EndsWith "root" then
            kept (Path.Combine(aside, Path.GetFileName mine))

    /// The root must be new. One that was already there, or that appeared after this run deleted its own, is left alone.
    [<TestCase("before"); TestCase("after"); TestCase("link")>]
    let ``create refuses a root it did not create`` kind =
        let parent = Path.GetTempPath()
        let directories = OwnedTemporaryDirectories parent
        let outside = Path.Combine(parent, "outside")
        existing outside

        if kind = "after" then
            directories.Create() |> directories.Delete

        if kind = "link" then
            linkTo directories.Root outside
        else
            existing directories.Root

        refuses (fun () -> directories.Create() |> ignore)
        kept directories.Root
        kept outside
        Assert.That(Directory.GetFileSystemEntries outside, Has.Length.EqualTo 1)
        Assert.That(Directory.GetFileSystemEntries directories.Root, Has.Length.EqualTo 1)

    /// Cleanup can't check a recorded directory that is gone, so it says so and leaves the root, or the link in its place.
    [<TestCase(false); TestCase(true)>]
    let ``delete refuses a missing directory`` rootIsLink =
        let parent = Path.GetTempPath()
        let directories = OwnedTemporaryDirectories parent
        let mine = directories.Create()
        let outside, aside = Path.Combine(parent, "outside"), Path.Combine(parent, "aside")
        existing outside

        if rootIsLink then
            Directory.Move(directories.Root, aside)
            linkTo directories.Root outside
        else
            Directory.Move(mine, aside)

        refuses (fun () -> directories.Delete mine)
        kept outside
        Assert.That(Directory.Exists directories.Root, Is.True)
        Assert.That(Directory.Exists aside, Is.True)

    /// Something in the root that this run didn't record keeps the root, and the error says so.
    [<Test>]
    let ``delete keeps a root that holds something else`` () =
        let directories = OwnedTemporaryDirectories(Path.GetTempPath())
        let mine = directories.Create()
        existing directories.Root
        refuses (fun () -> directories.Delete mine)
        Assert.That(Directory.Exists mine, Is.False)
        kept directories.Root

    /// Deleting one directory leaves the others, and deleting the last one removes the root too.
    [<Test>]
    let ``delete removes only the created directory and then the empty root`` () =
        let parent = Path.GetTempPath()
        let before = Path.Combine(parent, "grace-library-local-before")
        existing before
        let directories = OwnedTemporaryDirectories parent
        let first, second = directories.Create(), directories.Create()
        existing (Path.Combine(first, "nested"))
        existing second

        directories.Delete first
        Assert.That(Directory.Exists first, Is.False)
        Assert.That(File.Exists(Path.Combine(second, "keep.txt")), Is.True)

        directories.Delete second
        Assert.That(Directory.Exists directories.Root, Is.False)
        Assert.That(File.Exists(Path.Combine(before, "keep.txt")), Is.True)

    /// A path that Create didn't return is refused, wherever it is, and nothing is deleted.
    [<TestCase("outside"); TestCase("root"); TestCase("nested"); TestCase("unrecorded"); TestCase("respelled"); TestCase("another run")>]
    let ``delete refuses a path it did not create`` kind =
        let parent = Path.GetTempPath()
        let directories = OwnedTemporaryDirectories parent
        let mine = directories.Create()
        existing mine

        let path =
            match kind with
            | "outside" -> Path.Combine(parent, "outside")
            | "root" -> directories.Root
            | "nested" -> Path.Combine(mine, "nested")
            | "unrecorded" -> Path.Combine(directories.Root, "unrecorded")
            | "respelled" -> Path.Combine(mine, "..", Path.GetFileName mine)
            | _ -> OwnedTemporaryDirectories(parent).Create()

        existing path

        refuses (fun () -> directories.Delete path)
        kept path
        kept mine

    /// Cleanup never deletes through a link, whether the link is inside a created directory or has replaced it.
    [<TestCase(true); TestCase(false)>]
    let ``delete never follows a link`` replaced =
        let parent = Path.GetTempPath()
        let outside = Path.Combine(parent, "outside")
        existing outside
        let directories = OwnedTemporaryDirectories parent
        let mine = directories.Create()
        let link = if replaced then mine else Path.Combine(mine, "link")

        if replaced then
            Directory.Delete(mine, true)

        linkTo link outside

        if replaced then
            refuses (fun () -> directories.Delete mine)
        else
            directories.Delete mine
            Assert.That(Directory.Exists mine, Is.False)

        Assert.That(File.Exists(Path.Combine(outside, "keep.txt")), Is.True)

    /// Cleanup can delete a directory before the links that point to it. Windows lists names in order, so "z" comes after
    /// the directory. Linux lists them in any order, so many links make it all but certain that some come after it.
    [<Test>]
    let ``delete removes links whose destination was deleted first`` () =
        let parent = Path.GetTempPath()
        let outside = Path.Combine(parent, "outside")
        existing outside
        let directories = OwnedTemporaryDirectories parent
        let mine = directories.Create()
        let destination = Path.Combine(mine, "m")
        existing destination
        linkTo (Path.Combine(mine, "outside-link")) outside

        for name in (if OperatingSystem.IsWindows() then [ "a"; "z" ] else List.init 30 string) do
            linkTo (Path.Combine(mine, name)) destination

        directories.Delete mine
        Assert.That(Directory.Exists directories.Root, Is.False)
        kept outside

    /// Run one failing body through NUnit's action command and inspect its result after teardown.
    [<TestCase(false, TestName = "cleanup preserves the original error when deletion succeeds")>]
    [<TestCase(true, TestName = "cleanup reports the original error before the deletion error")>]
    let ``cleanup after failure keeps the original error even when deletion fails`` blockDelete =
        if blockDelete && not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Linux deletes open files.")

        let parent = Path.GetTempPath()
        let sibling = Path.Combine(parent, "unrelated")
        existing sibling
        let directories = OwnedTemporaryDirectories parent
        let action = OwnTempDirectoryAttribute(lazy directories)
        let original = "Deliberate failure in the test body"
        let mutable mine = ""
        let mutable held: FileStream option = None

        let result =
            use isolated = new NUnit.Framework.Internal.TestExecutionContext.IsolatedContext()
            let context = NUnit.Framework.Internal.TestExecutionContext.CurrentContext

            let body =
                { new TestCommand(context.CurrentTest) with
                    override _.Execute _ =
                        mine <- Path.TrimEndingDirectorySeparator(Path.GetTempPath())

                        if Path.GetDirectoryName mine <> directories.Root then
                            invalidOp "The action did not redirect the temporary directory."

                        existing (Path.Combine(mine, "nested"))

                        if blockDelete then
                            held <- Some(File.Create(Path.Combine(mine, "held.txt")))

                        invalidOp original
                }

            try
                TestActionCommand(body, action).Execute(context)
            finally
                held |> Option.iter (fun stream -> stream.Dispose())

        Assert.That(Path.GetTempPath(), Is.EqualTo parent)
        Assert.That(File.ReadAllText(Path.Combine(sibling, "keep.txt")), Is.EqualTo "keep")
        Assert.That(result.ResultState.Status, Is.EqualTo TestStatus.Failed)
        Assert.That(result.AssertionResults, Has.Count.EqualTo(if blockDelete then 2 else 1))
        Assert.That(result.AssertionResults[0].Message, Does.Contain original)
        Assert.That(result.Message, Does.Contain original)

        if blockDelete then
            let first = result.Message.IndexOf(original, StringComparison.Ordinal)
            let second = result.Message.IndexOf("IOException", StringComparison.Ordinal)
            Assert.That(result.AssertionResults[1].Message, Does.Contain "IOException")
            Assert.That(second, Is.GreaterThan first)
            Assert.That(File.Exists(Path.Combine(mine, "held.txt")), Is.True)
            directories.Delete mine
            Assert.That(File.ReadAllText(Path.Combine(sibling, "keep.txt")), Is.EqualTo "keep")

        Assert.That(Directory.Exists mine, Is.False)
        Assert.That(Directory.Exists directories.Root, Is.False)

    /// An open file makes the delete fail visibly. The directory stays recorded, so a later delete works.
    [<Test>]
    let ``failed delete is reported and can be tried again`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Linux deletes open files.")

        let directories = OwnedTemporaryDirectories(Path.GetTempPath())
        let mine = directories.Create()
        let held = File.Create(Path.Combine(mine, "held.txt"))

        try
            Assert.Throws<IOException>(Action(fun () -> directories.Delete mine)) |> ignore
        finally
            held.Dispose()

        directories.Delete mine
        Assert.That(Directory.Exists directories.Root, Is.False)

    /// Cleanup closes the pooled connections of the database it deletes, and leaves another database's pool open.
    [<Test>]
    let ``delete closes only its own database pool`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Linux deletes open files.")

            let directories = OwnedTemporaryDirectories(Path.GetTempPath())
            let mine, other = directories.Create(), directories.Create()
            let otherDatabase = Path.Combine(other, "grace-local.db")
            do! LocalStateDb.ensureDbInitialized (Path.Combine(mine, "grace-local.db"))
            do! LocalStateDb.ensureDbInitialized otherDatabase

            directories.Delete mine
            Assert.That(Directory.Exists mine, Is.False)

            Assert.Throws<IOException>(Action(fun () -> File.Delete otherDatabase), "The other pool is still open.")
            |> ignore

            directories.Delete other
            Assert.That(Directory.Exists directories.Root, Is.False)
        }

/// Exercises the real Library SQLite completion boundary and Windows filesystem guards.
[<NonParallelizable; OwnTempDirectory>]
module LibraryLocalStateTests =

    /// Selects the NUnit Action overload without the deprecated TestDelegate conversion.
    let private throws<'T when 'T :> exn> action = Assert.Throws<'T>(Action action) |> ignore

    /// Creates a directory for one database. OwnTempDirectory deletes it when the test ends.
    let private location () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-library-local-{Guid.NewGuid():N}")
        Directory.CreateDirectory(root) |> ignore
        root, Path.Combine(root, "grace-local.db")

    /// Supplies the small nonempty payload used by SQLite-only accepted-operation fixtures.
    let private sampleBytes = [| 0uy; 127uy; 255uy |]

    /// Builds an immutable content reference without writing objects in SQLite-only tests.
    let private objectReference bytes =
        let content = LibraryFilesystem.content bytes
        { ObjectPath = "fixture-object"; Content = { Size = content.Size; Sha256Hash = content.Sha256Hash; Blake3Hash = content.Blake3Hash } }

    /// Constructs a prepared incoming record for tests of completion and echo authority.
    let private incoming cursor source target previous echo (change: LibraryChangeDto) =
        let checkpoint =
            {
                ExpectedCursor = cursor
                ExpectedAncestry = previous |> Option.toArray
                ExpectedTarget = TargetObservation.Absent
                SourcePath = source
                TargetPath = target
                Echo = echo
            }

        {
            OperationId = change.OperationId
            CreatedAtTicks = 1L
            Work = OperationWork.Incoming(change, source, previous, ApplicationProgress.Prepared checkpoint)
        }

    /// Gives a selected rename a receipt and prepared checkpoint without duplicating the accepted change.
    let private acceptedRename cursor (change: LibraryChangeDto) (operation: PendingOperation) =
        let checkpoint =
            {
                ExpectedCursor = cursor
                ExpectedAncestry = operation.MaterializedBase |> Option.toArray
                ExpectedTarget = TargetObservation.Absent
                SourcePath = operation.SourcePath
                TargetPath = operation.TargetPath
                Echo = EchoState.Pending
            }

        match operation.Work with
        | OperationWork.ExplicitRename(intent, _) ->
            { operation with
                Work =
                    OperationWork.ExplicitRename(
                        intent,
                        RenameProgress.Accepted("frozen namespace request", { RequestHash = "hash"; Change = change }, ApplicationProgress.Prepared checkpoint)
                    )
            }
        | _ -> invalidOp "Expected a selected rename."

    /// Supplies one exact accepted create with opaque cursors and independent content identity.
    let private prepared () =
        let repositoryId = Guid.NewGuid()
        let parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }

        let state =
            {
                RepositoryId = repositoryId
                Catalog =
                    {
                        RepositoryId = repositoryId
                        Version = Guid.NewGuid()
                        Libraries = [| "Library" |]
                        CreatedAt = getCurrentInstant ()
                        CreatedBy = "library-test"
                        PreviousVersion = None
                    }
                AppliedCursor = "opaque-before"
                BaselinePageToken = None
                State = "catchingUp"
                Paused = false
                Baseline = None
            }

        let bytes = sampleBytes
        let source = LibraryFilesystem.content bytes

        let item =
            {
                ItemId = Guid.NewGuid()
                ItemKind = ItemKind.File
                LastChangeCursor = "opaque-after"
                Namespace = Some { Parent = parent; Name = "item.bin"; NamespaceVersion = Guid.NewGuid() }
                Content =
                    Some
                        {
                            ContentVersionId = Guid.NewGuid()
                            Blake3Hash = source.Blake3Hash
                            Sha256Hash = source.Sha256Hash
                            Size = source.Size
                            CreatedAt = getCurrentInstant ()
                        }
                ContentRevision = Some "opaque-after"
                Tombstone = None
            }

        let change =
            {
                OperationId = Guid.NewGuid()
                ChangeKind = ChangeKind.CreateFile
                AcceptedAt = getCurrentInstant ()
                AcceptedBy = "library-test"
                LibraryCatalogVersion = state.Catalog.Version
                Item = item
                Conflict = None
            }

        let pending =
            {
                OperationId = change.OperationId
                Work =
                    OperationWork.SavedFile(
                        { SourcePath = "Library/item.bin"; Object = objectReference bytes; Base = SavedBase.NewFile { Parent = parent; Name = "item.bin" } },
                        SavedFileProgress.Accepted(
                            "exact-submitted-request",
                            { RequestHash = "hash"; Change = change },
                            ApplicationProgress.Prepared
                                {
                                    ExpectedCursor = state.AppliedCursor
                                    ExpectedAncestry = [||]
                                    ExpectedTarget = TargetObservation.Absent
                                    SourcePath = "Library/item.bin"
                                    TargetPath = "Library/item.bin"
                                    Echo = EchoState.Clear
                                }
                        )
                    )
                CreatedAtTicks = 1L
            }

        state, pending

    /// Creates actual materialized SQLite state and clean Windows bytes for explicit rename admission.
    let private renameCopy () =
        task {
            let root, db = location ()

            Directory.CreateDirectory(Path.Combine(root, "Library")) |> ignore

            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.ObjectDirectory <- Path.Combine(root, ".grace", "objects")
            configuration.GraceStatusFile <- db
            do! initialize db
            let initial, first = prepared ()
            configuration.RepositoryId <- initial.RepositoryId
            enable db initial
            insertOperation db initial.RepositoryId first
            File.WriteAllBytes(Path.Combine(root, first.SourcePath), sampleBytes)
            complete db initial first
            setState db (readRepository db initial.RepositoryId).Value "current"
            return configuration, (readRepository db initial.RepositoryId).Value, first.Accepted.Value.Item
        }

    /// An exclusive lock leaves the accepted item alone while the same scan saves a later file.
    [<Test>]
    let ``capture retries a locked edit without losing other saves`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, state, item = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let path = Path.Combine(library, "item.bin")
            let edit = [| 4uy; 5uy |]
            File.WriteAllBytes(path, edit)
            File.WriteAllText(Path.Combine(library, "another.bin"), "other save")

            let pending () =
                readOperations configuration.GraceStatusFile state.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            do
                use held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                let failure = Assert.Throws<IOException>(Action(fun () -> File.ReadAllBytes(path) |> ignore))
                Assert.That(failure.HResult, Is.EqualTo(0x80070020))
                let result = LibrarySynchronization.captureSavedAfter (LibrarySynchronization.composeNamesWith ignore) ignore configuration
                Assert.That(result.LeftForNextCapture, Is.True)
                Assert.That(pending () |> Array.map (fun op -> op.SourcePath), Is.EqualTo<string array>([| "Library/another.bin" |]))

            Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>(edit))
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
            let saves = pending ()
            Assert.That(saves.Length, Is.EqualTo(2))

            let recovered = saves |> Array.find (fun op -> op.SourcePath = "Library/item.bin")

            Assert.That(recovered.MaterializedBase, Is.EqualTo(Some item))
            Assert.That(File.ReadAllBytes(LibraryFilesystem.objectPath configuration recovered.SourceObject.Value), Is.EqualTo<byte array>(edit))
        }

    /// A byte-range lock after identification permits the open but stops a later read during staging.
    [<Test>]
    let ``a lock during the source copy leaves no partial object and permits retry`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let relative = "Library/item.bin"
            let path = Path.Combine(configuration.RootDirectory, relative)
            let bytes = Array.init 196609 (fun index -> byte (index % 251))
            File.WriteAllBytes(path, bytes)
            let identity = LibraryFilesystem.stableIdentity path

            do
                use held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                held.Lock(131072L, 1L)
                use probe = File.OpenRead(path)
                Assert.That(probe.ReadByte(), Is.EqualTo(0))
                probe.Position <- 131072L
                let failure = Assert.Throws<IOException>(Action(fun () -> probe.ReadByte() |> ignore))
                Assert.That(failure.HResult, Is.EqualTo(0x80070021))

                try
                    LibraryFilesystem.captureObject configuration relative identity |> ignore

                    Assert.Fail("The locked source was published.")
                with LibraryFilesystem.CaptureSourceLocked ->
                    ()

                Assert.That(Directory.GetFiles(configuration.ObjectDirectory, "*", SearchOption.AllDirectories), Is.Empty)

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let operation =
                readOperations configuration.GraceStatusFile configuration.RepositoryId
                |> Array.filter (fun op -> not op.Terminal)
                |> Array.exactlyOne

            Assert.That(File.ReadAllBytes(LibraryFilesystem.objectPath configuration operation.SourceObject.Value), Is.EqualTo<byte array>(bytes))
        }

    /// The same byte-range violation on the destination is a storage error, never a deferred working file.
    [<Test>]
    let ``a locked staging write still fails the copy`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let root, _ = location ()
        let path = Path.Combine(root, "staging.tmp")
        use held = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite)
        held.Lock(0L, 1L)
        use destination = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1)
        use source = new MemoryStream(sampleBytes)
        let failure = Assert.Throws<IOException>(Action(fun () -> LibraryFilesystem.copyCaptureSource source destination))
        Assert.That(failure.HResult, Is.EqualTo(0x80070021))
        Assert.That(destination.Length, Is.Zero)

    /// A sharing violation while verifying an existing object must still fail capture.
    [<Test>]
    let ``capture propagates a locked saved object`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let relative = "Library/item.bin"
            let path = Path.Combine(configuration.RootDirectory, relative)
            File.WriteAllText(path, "changed")
            let saved = LibraryFilesystem.captureObject configuration relative (LibraryFilesystem.stableIdentity path)
            use held = File.Open(LibraryFilesystem.objectPath configuration saved, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

            let failure = Assert.Throws<IOException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.HResult, Is.EqualTo(0x80070020))
        }

    /// Checks persisted pause against real saved/terminal rows, capture, classification and stale completion callers.
    [<Test>]
    let ``pause preserves progress and exact work while stale callers cannot complete`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db, repository = configuration.GraceStatusFile, configuration.RepositoryId
            let retained = readOperations db repository
            let! paused = LibrarySynchronization.pause configuration System.Threading.CancellationToken.None
            Assert.That(paused.Enabled && paused.Paused, Is.True)
            Assert.That(readRepository db repository, Is.EqualTo(Some { before with Paused = true }))
            let! _ = LibrarySynchronization.pause configuration System.Threading.CancellationToken.None
            File.WriteAllText(Path.Combine(configuration.RootDirectory, "Library", "latest.txt"), "paused save")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

            do!
                LibrarySynchronization.classifyWatchObservations
                    ignore
                    configuration
                    [| Path.Combine(configuration.RootDirectory, "Library", "item.bin") |]
                    System.Threading.CancellationToken.None

            Assert.That(readOperations db repository, Is.EqualTo<PendingOperation>(retained))
            throws<InvalidOperationException>(fun () -> setState db before "blocked")
            throws<InvalidOperationException>(fun () -> setPaused db before false)
            let! _ = LibrarySynchronization.changePause configuration false System.Threading.CancellationToken.None
            Assert.That(readRepository db repository, Is.EqualTo(Some before))
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            Assert.That((readOperations db repository).Length, Is.EqualTo(retained.Length + 1))
        }

    /// An interrupted SQLite pause commit retains the old value and exact operation rows.
    [<Test>]
    let ``pause update failure rolls back without changing retained work`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db = configuration.GraceStatusFile
            let operations = readOperations db configuration.RepositoryId
            use connection = openConnection db
            use command = connection.CreateCommand()

            command.CommandText <-
                "CREATE TRIGGER fail_pause BEFORE UPDATE OF paused ON library_repository_state BEGIN SELECT RAISE(ABORT,'pause interruption'); END;"

            command.ExecuteNonQuery() |> ignore

            try
                let! _ = LibrarySynchronization.pause configuration System.Threading.CancellationToken.None
                Assert.Fail("Injected pause commit unexpectedly succeeded.")
            with :? SqliteException ->
                ()

            Assert.That(readRepository db configuration.RepositoryId, Is.EqualTo(Some before))
            Assert.That(readOperations db configuration.RepositoryId, Is.EqualTo<PendingOperation>(operations))
        }

    /// Verifies cancellation while waiting changes nothing and a stale Watch tick rereads pause under exclusion.
    [<Test>]
    let ``pause cancellation and competing stale Watch run honor root lease`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            let! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope System.Threading.CancellationToken.None
            use cancellation = new System.Threading.CancellationTokenSource()
            let waiting = LibrarySynchronization.pause configuration cancellation.Token
            cancellation.Cancel()

            try
                let! _ = waiting
                Assert.Fail("Canceled pause unexpectedly committed.")
            with :? OperationCanceledException ->
                ()

            Assert.That(readRepository configuration.GraceStatusFile configuration.RepositoryId, Is.EqualTo(Some before))
            let stale = LibrarySynchronization.runFromWatch configuration "stale-watch" System.Threading.CancellationToken.None
            setPaused configuration.GraceStatusFile before true
            (held :> IDisposable).Dispose()
            let! retryPaths = stale
            Assert.That(retryPaths, Is.Empty)

            Assert.That((readRepository configuration.GraceStatusFile configuration.RepositoryId).Value.Paused, Is.True)
        }

    /// Rejects toggles before onboarding and rejects non-Boolean SQLite values without adding another table.
    [<TestCase(false); TestCase(true)>]
    let ``pause requires completed participation and constrained SQLite value`` incomplete =
        task {
            let root, db = location ()
            do! initialize db
            let current, _ = prepared ()
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.RepositoryId <- current.RepositoryId
            configuration.GraceStatusFile <- db

            let! disabled = LibrarySynchronization.status configuration
            let decoded = deserialize<LibrarySynchronization.LibrarySynchronizationStatus>(serialize disabled)
            Assert.That(decoded.Enabled, Is.False)

            if incomplete then
                enable
                    db
                    { current with Baseline = Some { BootstrapId = Guid.NewGuid(); BoundaryCursor = "boundary"; MetadataComplete = true; Applied = true } }

            for paused in [ true; false ] do
                try
                    let! _ = LibrarySynchronization.changePause configuration paused System.Threading.CancellationToken.None
                    Assert.Fail("Incomplete participation admitted a toggle.")
                with :? InvalidOperationException ->
                    ()

            if incomplete then
                use connection = openConnection db
                use command = connection.CreateCommand()
                command.CommandText <- "UPDATE library_repository_state SET paused=2;"
                throws<SqliteException>(fun () -> command.ExecuteNonQuery() |> ignore)
        }

    /// Retains one selected ID across interruption without changing files or replacing it with another requested name.
    [<Test>]
    let ``explicit rename intent survives interruption and exact same invocation resumes`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, item = renameCopy ()

            throws<OperationCanceledException>(fun () ->
                LibrarySynchronization.selectRenameWith (fun () -> raise (OperationCanceledException())) configuration "Library/item.bin" "ne\u0301w.bin"
                |> ignore)

            let selected = LibrarySynchronization.selectRenameWith ignore configuration "Library\\item.bin" "n\u00e9w.bin"
            Assert.That(selected.Rename, Is.True)

            Assert.That(
                selected.RequestJson.IsNone
                && selected.SourceObject.IsNone
                && not selected.Uploaded,
                Is.True
            )

            Assert.That(selected.MaterializedBase, Is.EqualTo(Some item))
            Assert.That(selected.Placement.Name, Is.EqualTo("n\u00e9w.bin"))

            throws<InvalidOperationException>(fun () ->
                LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "other.bin"
                |> ignore)

            let resumed = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "n\u00e9w.bin"
            Assert.That(serialize resumed, Is.EqualTo(serialize selected))
            Assert.That(readRepository configuration.GraceStatusFile before.RepositoryId, Is.EqualTo(Some before))
            Assert.That(File.Exists(Path.Combine(configuration.RootDirectory, "Library/item.bin")), Is.True)
            Assert.That(File.Exists(Path.Combine(configuration.RootDirectory, selected.TargetPath)), Is.False)
        }

    /// Observes an interrupted rename after root exclusion is released, suppressing exact publication while capturing real saved and untracked bytes.
    [<Test>]
    let ``prepared rename publication is not uploaded and positive saved observations remain capturable`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, item = renameCopy ()
            let selected = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"

            let change =
                {
                    OperationId = selected.OperationId
                    ChangeKind = ChangeKind.Rename
                    AcceptedAt = getCurrentInstant ()
                    AcceptedBy = "test"
                    LibraryCatalogVersion = before.Catalog.Version
                    Item =
                        { item with
                            Namespace = Some { item.Namespace.Value with Name = "new.bin"; NamespaceVersion = Guid.NewGuid() }
                            LastChangeCursor = "rename-after"
                        }
                    Conflict = None
                }

            let prepared = acceptedRename before.AppliedCursor change selected
            let source = Path.Combine(configuration.RootDirectory, "Library/item.bin")
            let destination = Path.Combine(configuration.RootDirectory, "Library/new.bin")

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            do!
                task {
                    use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope Threading.CancellationToken.None
                    updateOperation configuration.GraceStatusFile before.RepositoryId selected prepared
                    File.Copy(source, destination)
                }

            do! LibrarySynchronization.classifyWatchObservations ignore configuration [| destination |] Threading.CancellationToken.None
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

            Assert.That(
                (readOperations configuration.GraceStatusFile before.RepositoryId
                 |> Array.find (fun operation -> operation.OperationId = selected.OperationId))
                    .EchoPending,
                Is.True
            )

            File.WriteAllText(destination, "saved positive target")
            File.WriteAllText(Path.Combine(configuration.RootDirectory, "Library/untracked.bin"), "positive untracked")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let saved =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal && not operation.Rename)

            Assert.That(saved.Length, Is.EqualTo(2))

            Assert.That((saved |> Array.find (fun operation -> operation.SourcePath.EndsWith("new.bin"))).MaterializedBase, Is.EqualTo(Some item))

            Assert.That(
                (saved
                 |> Array.find (fun operation -> operation.SourcePath.EndsWith("untracked.bin")))
                    .MaterializedBase.IsNone,
                Is.True
            )

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
            Assert.That(readRepository configuration.GraceStatusFile before.RepositoryId, Is.EqualTo(Some before))
        }

    /// Rejects unsupported file states before a durable namespace operation can exist.
    [<TestCase("dirty");
      TestCase("zero");
      TestCase("absent");
      TestCase("directory");
      TestCase("occupied");
      TestCase("case");
      TestCase("cross-parent");
      TestCase("catalog");
      TestCase("reparse")>]
    let ``explicit rename admission preserves unsupported sources and destinations`` obstruction =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let path = Path.Combine(configuration.RootDirectory, "Library/item.bin")
            let mutable name = "new.bin"

            match obstruction with
            | "dirty" -> File.WriteAllText(path, "new saved bytes")
            | "zero" -> File.WriteAllBytes(path, [||])
            | "absent" -> File.Delete(path)
            | "directory" ->
                File.Delete(path)
                Directory.CreateDirectory(path) |> ignore
            | "occupied" -> File.WriteAllText(Path.Combine(configuration.RootDirectory, "Library/new.bin"), "occupied")
            | "case" -> name <- "ITEM.BIN"
            | "cross-parent" -> name <- "other/new.bin"
            | "catalog" -> setState configuration.GraceStatusFile before "blocked"
            | "reparse" ->
                let link = Path.Combine(configuration.RootDirectory, "Library")
                let destination = Path.Combine(configuration.RootDirectory, "junction-target")
                Directory.Move(link, destination)
                Junction.create link destination
            | _ -> invalidOp "Unknown admission case."

            let previous = readOperations configuration.GraceStatusFile before.RepositoryId

            Assert.That(
                Action(fun () ->
                    LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" name
                    |> ignore),
                Throws.Exception
            )

            Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(previous))
        }

    /// Separates all four command outcomes while retiring only receipt-backed unprepared namespace work.
    [<Test>]
    let ``rename rejection retirement retains receipt without item cursor or echo effects`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db = configuration.GraceStatusFile
            let selected = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
            let request = LibraryOperation.freezeRequest "frozen namespace request" selected
            updateOperation db before.RepositoryId selected request

            let receipt =
                {
                    OperationId = selected.OperationId
                    RequestHash = "exact hash"
                    Outcome = "rejected"
                    Change = None
                    ReasonCode = Some "NamespaceVersionMismatch"
                    CurrentLibraryCatalog = None
                }

            let rejected = LibraryOperation.receive receipt request
            updateOperation db before.RepositoryId request rejected
            let items = readItems db before.RepositoryId
            use connection = openConnection db
            use command = connection.CreateCommand()

            command.CommandText <-
                "CREATE TRIGGER fail_rename_retirement BEFORE UPDATE OF terminal ON library_operations BEGIN SELECT RAISE(ABORT, 'retirement interrupted'); END;"

            command.ExecuteNonQuery() |> ignore
            throws<SqliteException>(fun () -> retireRejectedRename db before.RepositoryId rejected)

            Assert.That(
                readOperations db before.RepositoryId
                |> Array.find (fun operation -> operation.OperationId = selected.OperationId),
                Is.EqualTo(rejected)
            )

            Assert.That(readRepository db before.RepositoryId, Is.EqualTo(Some before))
            command.CommandText <- "DROP TRIGGER fail_rename_retirement;"
            command.ExecuteNonQuery() |> ignore
            retireRejectedRename db before.RepositoryId rejected

            let terminal =
                readOperations db before.RepositoryId
                |> Array.find (fun operation -> operation.OperationId = selected.OperationId)

            Assert.That(terminal.Terminal && not terminal.EchoPending, Is.True)
            Assert.That(terminal.Receipt, Is.EqualTo(Some receipt))
            Assert.That(readItems db before.RepositoryId, Is.EqualTo<LibraryItemDto>(items))
            Assert.That(readRepository db before.RepositoryId, Is.EqualTo(Some before))

            Assert.That(
                (LibrarySynchronization.renameResult terminal None).Outcome,
                Is.EqualTo(LibrarySynchronization.RenameOutcome.Rejected(RejectionCode.Unknown "NamespaceVersionMismatch"))
            )

            Assert.That((LibrarySynchronization.renameResult selected None).Outcome, Is.EqualTo(LibrarySynchronization.RenameOutcome.Ambiguous None))

            let _, accepted = prepared ()

            Assert.That(
                (LibrarySynchronization.renameResult (acceptedRename before.AppliedCursor accepted.Accepted.Value selected) None).Outcome,
                Is.EqualTo(LibrarySynchronization.RenameOutcome.AcceptedButObstructed None)
            )

            Assert.That(
                (LibrarySynchronization.renameResult
                    (acceptedRename before.AppliedCursor accepted.Accepted.Value selected
                     |> LibraryOperation.complete)
                    None)
                    .Outcome,
                Is.EqualTo(LibrarySynchronization.RenameOutcome.Completed)
            )

            throws<InvalidOperationException>(fun () -> retireRejectedRename db before.RepositoryId rejected)
            pruneClassified db before.RepositoryId 0

            Assert.That(
                readOperations db before.RepositoryId
                |> Array.exists (fun operation -> operation.OperationId = selected.OperationId),
                Is.False
            )

            let saved = { accepted with OperationId = Guid.NewGuid() }
            insertOperation db before.RepositoryId saved
            throws<InvalidOperationException>(fun () -> retireRejectedRename db before.RepositoryId saved)

            Assert.That(
                readOperations db before.RepositoryId
                |> Array.find (fun operation -> operation.OperationId = saved.OperationId),
                Is.EqualTo(saved)
            )
        }

    /// Resumes a rejection that hasn't retired yet, then treats the retired one as a record: rerunning the same rename
    /// selects again under a new operation with first-run checks, and never reports the old rejection.
    [<TestCase(false); TestCase(true)>]
    let ``rerunning a retired rejected rename selects again like a first run`` sourceGone =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db = configuration.GraceStatusFile
            let selected = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
            let request = LibraryOperation.freezeRequest "frozen namespace request" selected
            updateOperation db before.RepositoryId selected request

            let receipt =
                {
                    OperationId = selected.OperationId
                    RequestHash = "exact hash"
                    Outcome = "rejected"
                    Change = None
                    ReasonCode = Some "NamespaceVersionMismatch"
                    CurrentLibraryCatalog = None
                }

            let rejected = LibraryOperation.receive receipt request
            updateOperation db before.RepositoryId request rejected

            // Until it retires, the rejection resumes on the same operation, so a rename never doubles.
            let resumed = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
            Assert.That(serialize resumed, Is.EqualTo(serialize rejected))

            retireRejectedRename db before.RepositoryId rejected

            let recorded = readOperations db before.RepositoryId

            let retired =
                recorded
                |> Array.find (fun operation -> operation.OperationId = selected.OperationId)

            if sourceGone then
                File.Delete(Path.Combine(configuration.RootDirectory, "Library/item.bin"))

                Assert.That(
                    Action(fun () ->
                        LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
                        |> ignore),
                    Throws.Exception
                )

                Assert.That(readOperations db before.RepositoryId, Is.EqualTo<PendingOperation>(recorded))
            else
                let retry = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
                Assert.That(retry.OperationId, Is.Not.EqualTo(selected.OperationId))
                Assert.That(retry.Terminal || retry.RequestJson.IsSome, Is.False)
                Assert.That(retry.MaterializedBase, Is.EqualTo(selected.MaterializedBase))
                Assert.That(retry.TargetPath, Is.EqualTo(selected.TargetPath))

                Assert.That(
                    readOperations db before.RepositoryId
                    |> Array.find (fun operation -> operation.OperationId = selected.OperationId),
                    Is.EqualTo(retired)
                )

                // The fresh attempt is now the intent the same command resumes.
                let again = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
                Assert.That(serialize again, Is.EqualTo(serialize retry))
        }

    /// Selects and freezes one rename in the fixture copy, so a test can drive the outcome its sync run would record.
    let private frozenRename () =
        task {
            let! configuration, before, _ = renameCopy ()
            let db = configuration.GraceStatusFile
            let selected = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
            let request = LibraryOperation.freezeRequest "frozen namespace request" selected
            updateOperation db before.RepositoryId selected request
            return configuration, before, request
        }

    /// Takes the steps submitLocal takes for a definitive rename rejection: retain the receipt, then retire.
    let private retireRejection (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) repositoryId (request: PendingOperation) =
        let receipt =
            {
                OperationId = request.OperationId
                RequestHash = "exact hash"
                Outcome = "rejected"
                Change = None
                ReasonCode = Some "NamespaceVersionMismatch"
                CurrentLibraryCatalog = None
            }

        let rejected = LibraryOperation.receive receipt request
        updateOperation configuration.GraceStatusFile repositoryId request rejected
        retireRejectedRename configuration.GraceStatusFile repositoryId rejected

    /// Fails the sync run the way runCounted does when submitLocal raises for a definitive rename rejection.
    let private failRejectedRun (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) (request: PendingOperation) =
        LibrarySynchronization.finishFailedRun
            configuration
            (Some request)
            Threading.CancellationToken.None
            (LibrarySynchronization.LibrarySyncFailureException(
                "Library rename was rejected; its receipt is retained and no local change was applied.",
                Some request.SourcePath,
                Some request.OperationId,
                "The rename was withdrawn and no filenames changed. Run 'grace library rename' again if you still want it."
            ))

    /// The run that receives a rename rejection fails, which leaves the copy blocked. First-run checks refuse a blocked
    /// copy, so the next rename attempt must sync first; once a normal sync succeeds, no further sync is paid for and
    /// the rename selects again under a new operation.
    [<Test>]
    let ``a rejected rename that left the copy blocked makes the next rename sync first`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, request = frozenRename ()
            let db = configuration.GraceStatusFile
            retireRejection configuration before.RepositoryId request
            failRejectedRun configuration request
            let syncFailure () = readSyncFailure db before.RepositoryId
            let operations () = readOperations db before.RepositoryId
            let blocked = (readRepository db before.RepositoryId).Value
            Assert.That(blocked.State, Is.EqualTo("blocked"))

            Assert.That(operations () |> Array.forall (fun operation -> operation.Terminal), Is.True)

            Assert.That(LibrarySynchronization.rejectedRenameLeftBlocked blocked syncFailure operations, Is.True)

            let refused =
                Assert.Throws<InvalidOperationException>(fun () ->
                    LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
                    |> ignore)

            Assert.That(
                refused.Message,
                Is.EqualTo("Library rename requires completed onboarding and no incompatible pending work. Resume the existing operation first.")
            )

            // What a successful normal sync records at its end.
            recordSyncSuccess db before.RepositoryId 1L
            setState db blocked "current"
            let synced = (readRepository db before.RepositoryId).Value
            Assert.That(LibrarySynchronization.rejectedRenameLeftBlocked synced syncFailure operations, Is.False)
            let retry = LibrarySynchronization.selectRenameWith ignore configuration "Library/item.bin" "new.bin"
            Assert.That(retry.OperationId, Is.Not.EqualTo(request.OperationId))
        }

    /// A blocked copy pays for a sync before a rename only when a retired rejection blocked it. An unresolved rename,
    /// or a rejection whose receipt was kept but whose retirement failed, resumes its own operation; a failure that names
    /// no retired rejection keeps today's refusal.
    [<TestCase("unresolved"); TestCase("rejected-unretired"); TestCase("unrelated")>]
    let ``a blocked copy syncs before a rename only when a retired rejection blocked it`` blockedBy =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, request = frozenRename ()
            let db = configuration.GraceStatusFile

            match blockedBy with
            | "unresolved" ->
                // A lost response: the failure names the rename, but it hasn't retired.
                LibrarySynchronization.finishFailedRun
                    configuration
                    (Some request)
                    Threading.CancellationToken.None
                    (Net.Http.HttpRequestException("response lost"))
            | "rejected-unretired" ->
                // submitLocal kept the rejection receipt, then retirement failed, so the run failed naming the rename.
                let receipt =
                    {
                        OperationId = request.OperationId
                        RequestHash = "exact hash"
                        Outcome = "rejected"
                        Change = None
                        ReasonCode = Some "NamespaceVersionMismatch"
                        CurrentLibraryCatalog = None
                    }

                let rejected = LibraryOperation.receive receipt request
                updateOperation db before.RepositoryId request rejected

                LibrarySynchronization.finishFailedRun
                    configuration
                    (Some rejected)
                    Threading.CancellationToken.None
                    (InvalidOperationException("Library rejected rename changed before retirement."))

                let kept =
                    readOperations db before.RepositoryId
                    |> Array.find (fun operation -> operation.OperationId = request.OperationId)

                Assert.That((LibraryOperation.rejection kept).IsSome && not kept.Terminal, Is.True)
            | "unrelated" ->
                retireRejection configuration before.RepositoryId request

                LibrarySynchronization.finishFailedRun configuration None Threading.CancellationToken.None (InvalidOperationException("unrelated failure"))
            | _ -> invalidOp "Unknown blocked case."

            let blocked = (readRepository db before.RepositoryId).Value
            Assert.That(blocked.State, Is.EqualTo("blocked"))

            Assert.That(
                LibrarySynchronization.rejectedRenameLeftBlocked blocked (fun () -> readSyncFailure db before.RepositoryId) (fun () ->
                    readOperations db before.RepositoryId),
                Is.False
            )
        }

    /// A healthy first attempt reads no failure record or operations to decide, and never pays for a sync first.
    [<Test>]
    let ``a healthy first rename attempt reads nothing more and never syncs first`` () =
        task {
            let! _, before, _ = renameCopy ()
            Assert.That(before.State, Is.EqualTo("current"))

            Assert.That(
                LibrarySynchronization.rejectedRenameLeftBlocked before (fun () -> failwith "A healthy rename attempt read the failure record.") (fun () ->
                    failwith "A healthy rename attempt read the operations."),
                Is.False
            )
        }

    /// Answers the rename command's catalog reads with the copy's own catalog, so no server is needed.
    let private copyCatalog (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) () =
        task { return (readRepository configuration.GraceStatusFile configuration.RepositoryId).Value.Catalog }

    /// Stands in for the normal sync on the rename command path. It runs under the real shared root lease and its
    /// proceed recheck, records how many explicit renames existed when it ran, and records success as a completed run
    /// does. beforeLease runs once, before the first sync takes the lease, to stand in for another command between leases.
    let private standInSync
        (configuration: Grace.Shared.Client.Configuration.GraceConfiguration)
        (events: Collections.Generic.List<string>)
        (beforeLease: unit -> unit)
        =
        let pending = ref (Some beforeLease)
        let db, repositoryId = configuration.GraceStatusFile, configuration.RepositoryId

        fun (proceed: RepositoryState -> bool) ->
            task {
                pending.Value |> Option.iter (fun action -> action ())

                pending.Value <- None

                return!
                    LibrarySynchronization.underLeaseWhen
                        proceed
                        (fun original ->
                            task {
                                let renames =
                                    readOperations db repositoryId
                                    |> Array.filter (fun operation -> operation.Rename)

                                events.Add($"sync with {renames.Length} explicit rename(s)")
                                recordSyncSuccess db repositoryId 1L
                                setState db original "current"
                                return false
                            })
                        configuration
                        Threading.CancellationToken.None
            }

    /// Runs the rename command path offline and keeps any failure as its message, so tests assert order before outcome.
    let private renameOffline configuration sync =
        task {
            try
                let! result =
                    LibrarySynchronization.renameWith
                        (copyCatalog configuration)
                        sync
                        configuration
                        "Library/item.bin"
                        "new.bin"
                        Threading.CancellationToken.None

                return Ok result
            with ex ->
                return Error ex.Message
        }

    /// On the real command path, a rejection that left the copy blocked makes the rename sync before it selects again:
    /// the sync runs while the retired rename is the only explicit rename, then a fresh one is selected and synced. A
    /// later Watch catalog failure doesn't hide the sync failure that blocked the copy.
    [<TestCase(false); TestCase(true)>]
    let ``rename syncs before selecting again when a rejection left the copy blocked`` laterCatalogFailure =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, request = frozenRename ()
            let db = configuration.GraceStatusFile
            retireRejection configuration before.RepositoryId request
            failRejectedRun configuration request

            if laterCatalogFailure then
                let blockedBy = (readSyncFailure db before.RepositoryId).Value

                recordFailure
                    db
                    before.RepositoryId
                    {
                        Source = SyncFailureSource.Catalog
                        Message = "Watch couldn't read the Library catalog."
                        Path = None
                        OperationId = None
                        NextStep = "Check the connection."
                        AtUnixTicks = blockedBy.AtUnixTicks + 1L
                    }

                Assert.That((readHealth db before.RepositoryId).LastFailure.Value.Source, Is.EqualTo(SyncFailureSource.Catalog))

            Assert.That((readRepository db before.RepositoryId).Value.State, Is.EqualTo("blocked"))

            let events = Collections.Generic.List<string>()
            let! outcome = renameOffline configuration (standInSync configuration events ignore)

            Assert.That(events.ToArray(), Is.EqualTo<string array>([| "sync with 1 explicit rename(s)"; "sync with 2 explicit rename(s)" |]))

            match outcome with
            | Ok result -> Assert.That(result.OperationId, Is.Not.EqualTo(request.OperationId))
            | Error message -> Assert.Fail(message)
        }

    /// The decision to sync is checked again under the sync's own lease. When another command left the copy blocked
    /// for an unrelated reason between the leases, the sync doesn't run, changes nothing, and the rename is refused
    /// just as it would be without this retry.
    [<Test>]
    let ``rename doesn't sync when the copy was blocked again for another reason between leases`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, request = frozenRename ()
            let db = configuration.GraceStatusFile
            retireRejection configuration before.RepositoryId request
            failRejectedRun configuration request
            let events = Collections.Generic.List<string>()

            let unrelated () =
                LibrarySynchronization.finishFailedRun configuration None Threading.CancellationToken.None (InvalidOperationException("unrelated failure"))

            let! outcome = renameOffline configuration (standInSync configuration events unrelated)
            Assert.That(events, Is.Empty)

            Assert.That(
                outcome,
                Is.EqualTo(
                    Error "Library rename requires completed onboarding and no incompatible pending work. Resume the existing operation first."
                    : Result<LibrarySynchronization.RenameResult, string>
                )
            )

            Assert.That((readRepository db before.RepositoryId).Value.State, Is.EqualTo("blocked"))

            Assert.That((readSyncFailure db before.RepositoryId).Value.Message, Is.EqualTo("unrelated failure"))

            Assert.That(
                readOperations db before.RepositoryId
                |> Array.filter (fun operation -> operation.Rename)
                |> Array.map (fun operation -> operation.OperationId),
                Is.EqualTo<Guid>([| request.OperationId |])
            )
        }

    /// On the real command path, a healthy first attempt selects without a sync first, then syncs once.
    [<Test>]
    let ``a healthy rename selects before its only sync`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let events = Collections.Generic.List<string>()
            let! outcome = renameOffline configuration (standInSync configuration events ignore)
            Assert.That(events.ToArray(), Is.EqualTo<string array>([| "sync with 1 explicit rename(s)" |]))
            Assert.That(outcome |> Result.isOk, Is.True, sprintf "%A" outcome)
        }

    /// Rolls back completion if repository or operation records change between the item write and progress commit.
    [<TestCase("repository"); TestCase("operation")>]
    let ``completion exact record changes roll back item operation and cursor`` changed =
        task {
            let _, db = location ()
            do! initialize db
            let state, pending = prepared ()
            enable db state
            insertOperation db state.RepositoryId pending

            throws<InvalidOperationException>(fun () ->
                completeWith
                    (fun connection transaction ->
                        use command = connection.CreateCommand()
                        command.Transaction <- transaction

                        command.CommandText <-
                            if changed = "repository" then
                                "UPDATE library_repository_state SET lifecycle_state='changed';"
                            else
                                "UPDATE library_operations SET operation_json=$changed;"

                        command.Parameters.AddWithValue("$changed", serialize (LibraryOperation.setEcho true pending))
                        |> ignore

                        command.ExecuteNonQuery() |> ignore)
                    db
                    state
                    pending)

            Assert.That(readItems db state.RepositoryId, Is.Empty)
            Assert.That(readRepository db state.RepositoryId, Is.EqualTo(Some state))
            Assert.That(readOperations db state.RepositoryId, Is.EqualTo<PendingOperation>([| pending |]))
        }

    /// Verifies the active Library connection, exact table count, and rollback after a real transaction statement fails.
    [<Test>]
    let ``completion rolls back item terminal and cursor after actual SQLite failure`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, pending = prepared ()
            enable db state
            insertOperation db state.RepositoryId pending
            use connection = openConnection db
            use command = connection.CreateCommand()

            for pragma, expected in [ "synchronous", "2"; "foreign_keys", "1"; "journal_mode", "wal" ] do
                command.CommandText <- $"PRAGMA {pragma};"
                Assert.That(string (command.ExecuteScalar()), Is.EqualTo(expected))

            command.CommandText <- "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'library_%';"
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(4))

            let fail (connection: SqliteConnection) (transaction: SqliteTransaction) =
                use invalid = connection.CreateCommand()
                invalid.Transaction <- transaction
                invalid.CommandText <- "INSERT INTO library_items(repository_id,item_id,item_json) VALUES('unknown','invalid','{}');"
                invalid.ExecuteNonQuery() |> ignore

            throws<SqliteException>(fun () -> completeWith fail db state pending) |> ignore

            Assert.That((readRepository db state.RepositoryId).Value.AppliedCursor, Is.EqualTo(state.AppliedCursor))

            Assert.That((readItems db state.RepositoryId).Length, Is.Zero)

            let operationsBefore = readOperations db state.RepositoryId
            Assert.That(operationsBefore[0].Terminal, Is.False)

            complete db state pending

            Assert.That((readRepository db state.RepositoryId).Value.AppliedCursor, Is.EqualTo("opaque-after"))

            let itemsAfter = readItems db state.RepositoryId
            Assert.That(itemsAfter[0].ContentRevision.Value, Is.EqualTo("opaque-after"))

            let operationsAfter = readOperations db state.RepositoryId
            Assert.That(operationsAfter[0].Terminal, Is.True)

            throws<InvalidOperationException>(fun () -> complete db state pending) |> ignore
        }

    /// Rejects stale predecessor/catalog and replacement of frozen saved bytes or request identity.
    [<Test>]
    let ``pending identity and completion authority remain exact`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, pending = prepared ()
            enable db state
            insertOperation db state.RepositoryId pending

            let changedObject =
                match pending.Work with
                | OperationWork.SavedFile(intent, progress) ->
                    { pending with Work = OperationWork.SavedFile({ intent with Object = objectReference [| 42uy |] }, progress) }
                | _ -> invalidOp "Expected a saved file fixture."

            throws<InvalidOperationException>(fun () -> updateOperation db state.RepositoryId pending changedObject)
            |> ignore

            let changedRequest =
                match pending.Work with
                | OperationWork.SavedFile(intent, SavedFileProgress.Accepted(_, receipt, progress)) ->
                    { pending with Work = OperationWork.SavedFile(intent, SavedFileProgress.Accepted("replacement-request", receipt, progress)) }
                | _ -> invalidOp "Expected an accepted saved file fixture."

            throws<InvalidOperationException>(fun () -> updateOperation db state.RepositoryId pending changedRequest)
            |> ignore

            throws<InvalidOperationException>(fun () -> complete db { state with AppliedCursor = "unrelated-predecessor" } pending)
            |> ignore

            throws<InvalidOperationException>(fun () -> complete db { state with Catalog = { state.Catalog with Version = Guid.NewGuid() } } pending)
            |> ignore

            Assert.That((readItems db state.RepositoryId).Length, Is.Zero)

            Assert.That((readRepository db state.RepositoryId).Value.AppliedCursor, Is.EqualTo(state.AppliedCursor))
        }

    /// Consumes the latest completed echo once even when earlier publications contain the same bytes.
    [<Test>]
    let ``terminal echoes follow completed publication rather than repeated byte ambiguity`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, first = prepared ()
            let first = LibraryOperation.setEcho true first
            enable db initial
            insertOperation db initial.RepositoryId first
            complete db initial first

            let fingerprint =
                first.Accepted.Value.Item.Content
                |> Option.map (fun content -> $"{content.Blake3Hash}:{content.Sha256Hash}:{content.Size}")

            Assert.That(consumeEcho db initial.RepositoryId first.TargetPath (Some "different"), Is.False)
            Assert.That(consumeEcho db initial.RepositoryId first.TargetPath fingerprint, Is.True)
            Assert.That(consumeEcho db initial.RepositoryId first.TargetPath fingerprint, Is.False)
            let mutable current = (readRepository db initial.RepositoryId).Value

            for ordinal in [ 2L; 3L ] do
                let operationId = Guid.NewGuid()

                let nextChange =
                    { first.Accepted.Value with
                        OperationId = operationId
                        Item = { first.Accepted.Value.Item with LastChangeCursor = $"opaque-{ordinal}"; ContentRevision = Some $"opaque-{ordinal}" }
                    }

                let next = { incoming current.AppliedCursor first.SourcePath first.TargetPath None EchoState.Pending nextChange with CreatedAtTicks = ordinal }

                insertOperation db initial.RepositoryId next
                complete db current next
                current <- (readRepository db initial.RepositoryId).Value

            Assert.That(consumeEcho db initial.RepositoryId first.TargetPath fingerprint, Is.True)
            Assert.That(consumeEcho db initial.RepositoryId first.TargetPath fingerprint, Is.False)
            pruneClassified db initial.RepositoryId 0
            let retained = readOperations db initial.RepositoryId
            Assert.That(retained.Length, Is.EqualTo(1))
            Assert.That(retained[0].Accepted.Value.Item.LastChangeCursor, Is.EqualTo(current.AppliedCursor))

            Assert.That(retained |> Array.forall (fun operation -> not operation.EchoPending), Is.True)
        }

    /// Exercises more than 128 coalesced Y/X pairs through actual SQLite completion and echo classification.
    [<Test>]
    let ``coalesced publications bound terminal history while preserving pending origins and the applied tip`` () =
        task {
            let root, db = location ()

            Directory.CreateDirectory(Path.Combine(root, "Library")) |> ignore

            let target = Path.Combine(root, "Library", "item.bin")
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.ObjectDirectory <- Path.Combine(root, ".grace", "objects")
            configuration.GraceStatusFile <- db
            do! initialize db
            let initial, first = prepared ()
            let first = { LibraryOperation.setEcho true first with CreatedAtTicks = -1000000L }
            configuration.RepositoryId <- initial.RepositoryId
            enable db initial
            insertOperation db initial.RepositoryId first
            complete db initial first

            let dependent =
                { first with
                    OperationId = Guid.NewGuid()
                    Work =
                        OperationWork.SavedFile(
                            {
                                SourcePath = first.SourcePath
                                Object = objectReference [| 99uy |]
                                Base = SavedBase.PendingCreate(first.OperationId, first.Placement)
                            },
                            SavedFileProgress.Captured
                        )
                    CreatedAtTicks = 1000000L
                }

            insertOperation db initial.RepositoryId dependent
            let mutable current = (readRepository db initial.RepositoryId).Value
            let otherId = Guid.NewGuid()

            let otherChange =
                { first.Accepted.Value with
                    OperationId = otherId
                    Item =
                        { first.Accepted.Value.Item with
                            ItemId = Guid.NewGuid()
                            LastChangeCursor = Guid.NewGuid().ToString("N")
                            Namespace = Some { first.Accepted.Value.Item.Namespace.Value with Name = "other.bin" }
                        }
                }

            let other =
                { incoming current.AppliedCursor "Library/other.bin" "Library/other.bin" None EchoState.Pending otherChange with CreatedAtTicks = -999999L }

            insertOperation db initial.RepositoryId other
            complete db current other
            File.WriteAllBytes(Path.Combine(root, "Library", "other.bin"), sampleBytes)
            current <- (readRepository db initial.RepositoryId).Value
            let mutable last = first

            for ordinal in 1..260 do
                let bytes = [| if ordinal % 2 = 0 then 88uy else 89uy |]

                let content = LibraryFilesystem.content bytes
                let operationId = Guid.NewGuid()
                let cursor = Guid.NewGuid().ToString("N")

                let item =
                    { first.Accepted.Value.Item with
                        LastChangeCursor = cursor
                        ContentRevision = Some cursor
                        Content =
                            Some
                                { first.Accepted.Value.Item.Content.Value with
                                    Blake3Hash = content.Blake3Hash
                                    Sha256Hash = content.Sha256Hash
                                    Size = content.Size
                                }
                    }

                let next =
                    { incoming
                          current.AppliedCursor
                          first.SourcePath
                          first.TargetPath
                          None
                          EchoState.Pending
                          { first.Accepted.Value with OperationId = operationId; Item = item } with
                        CreatedAtTicks = -(int64 ordinal)
                    }

                insertOperation db initial.RepositoryId next
                File.WriteAllBytes(target, bytes)
                complete db current next
                current <- (readRepository db initial.RepositoryId).Value
                last <- next

                if ordinal % 2 = 0 then
                    let fingerprint = Some $"{content.Blake3Hash}:{content.Sha256Hash}:{content.Size}"

                    if OperatingSystem.IsWindows() then
                        do! LibrarySynchronization.classifyWatchObservations ignore configuration [| target |] Threading.CancellationToken.None

                        Assert.That(
                            (readOperations db initial.RepositoryId
                             |> Array.find (fun operation -> operation.OperationId = next.OperationId))
                                .EchoPending,
                            Is.False
                        )
                    else
                        Assert.That(consumeEcho db initial.RepositoryId next.TargetPath fingerprint, Is.True)

                    pruneClassified db initial.RepositoryId 128

            let retained = readOperations db initial.RepositoryId

            Assert.That(retained |> Array.filter (fun operation -> operation.Terminal) |> Array.length, Is.LessThanOrEqualTo(131))

            Assert.That(
                retained
                |> Array.find (fun operation -> operation.OperationId = dependent.OperationId),
                Is.EqualTo(dependent)
            )

            Assert.That(
                retained
                |> Array.exists (fun operation -> operation.OperationId = first.OperationId && operation.Terminal),
                Is.True
            )

            Assert.That(
                retained
                |> Array.exists (fun operation -> operation.OperationId = last.OperationId && operation.Terminal),
                Is.True
            )

            Assert.That(
                retained
                |> Array.filter (fun operation -> operation.Terminal && operation.EchoPending)
                |> Array.map (fun operation -> operation.OperationId),
                Is.EqualTo<Guid>([| otherId |])
            )

            if OperatingSystem.IsWindows() then
                let laterBytes = [| 89uy |]
                File.WriteAllBytes(target, laterBytes)
                Assert.That(consumeEcho db initial.RepositoryId last.TargetPath (LibraryFilesystem.fingerprint target), Is.False)
                Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
                Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

                let captured =
                    readOperations db initial.RepositoryId
                    |> Array.find (fun operation -> not operation.Terminal && operation.OperationId <> dependent.OperationId)

                Assert.That(File.ReadAllBytes(LibraryFilesystem.objectPath configuration captured.SourceObject.Value), Is.EqualTo<byte array>(laterBytes))
                Assert.That(captured.MaterializedBase, Is.EqualTo(Some last.Accepted.Value.Item))
                Assert.That(captured.RequestJson.IsNone, Is.True)

                Assert.That(
                    readOperations db initial.RepositoryId
                    |> Array.find (fun operation -> operation.OperationId = dependent.OperationId),
                    Is.EqualTo(dependent)
                )
        }

    /// Retires echoes only with committed item progress and carries matching observable evidence through a no-rewrite completion.
    [<Test>]
    let ``echo retirement rolls back with completion and preserves an observable no rewrite result`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, first = prepared ()
            let first = LibraryOperation.setEcho true first
            enable db initial
            insertOperation db initial.RepositoryId first
            complete db initial first
            let current = (readRepository db initial.RepositoryId).Value
            let id = Guid.NewGuid()
            let change = { first.Accepted.Value with OperationId = id; Item = { first.Accepted.Value.Item with LastChangeCursor = "not-sortable-next" } }

            let next = { incoming current.AppliedCursor first.SourcePath first.TargetPath None EchoState.Clear change with CreatedAtTicks = -1L }

            insertOperation db initial.RepositoryId next
            use connection = openConnection db
            use command = connection.CreateCommand()

            command.CommandText <-
                "CREATE TRIGGER fail_echo_cursor BEFORE UPDATE OF applied_cursor ON library_repository_state BEGIN SELECT RAISE(ABORT, 'echo rollback'); END;"

            command.ExecuteNonQuery() |> ignore
            throws<SqliteException>(fun () -> complete db current next)

            Assert.That(
                (readOperations db initial.RepositoryId
                 |> Array.find (fun operation -> operation.OperationId = first.OperationId))
                    .EchoPending,
                Is.True
            )

            Assert.That(
                (readOperations db initial.RepositoryId
                 |> Array.find (fun operation -> operation.OperationId = id))
                    .Terminal,
                Is.False
            )

            Assert.That(readRepository db initial.RepositoryId, Is.EqualTo(Some current))
            command.CommandText <- "DROP TRIGGER fail_echo_cursor;"
            command.ExecuteNonQuery() |> ignore
            complete db current next

            let terminal =
                readOperations db initial.RepositoryId
                |> Array.find (fun operation -> operation.OperationId = id)

            Assert.That(terminal.EchoPending, Is.True)

            Assert.That(
                (readOperations db initial.RepositoryId
                 |> Array.find (fun operation -> operation.OperationId = first.OperationId))
                    .EchoPending,
                Is.False
            )

            pruneClassified db initial.RepositoryId 0
            Assert.That((readOperations db initial.RepositoryId).Length, Is.EqualTo(1))
            let descriptor = change.Item.Content.Value

            Assert.That(
                consumeEcho db initial.RepositoryId next.TargetPath (Some $"{descriptor.Blake3Hash}:{descriptor.Sha256Hash}:{descriptor.Size}"),
                Is.True
            )

            Assert.That(
                consumeEcho db initial.RepositoryId next.TargetPath (Some $"{descriptor.Blake3Hash}:{descriptor.Sha256Hash}:{descriptor.Size}"),
                Is.False
            )
        }

    /// Retires obsolete directory and descendant placements while preserving an unrelated observable publication.
    [<Test>]
    let ``completed directory placement retires old subtree echoes without losing another path`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, template = prepared ()
            enable db initial

            let folder =
                { template.Accepted.Value.Item with
                    ItemKind = ItemKind.Directory
                    Namespace = Some { template.Accepted.Value.Item.Namespace.Value with Name = "old" }
                    Content = None
                    ContentRevision = None
                }

            let directory =
                incoming
                    initial.AppliedCursor
                    "Library/old"
                    "Library/old"
                    None
                    EchoState.Pending
                    { template.Accepted.Value with ChangeKind = ChangeKind.CreateDirectory; Item = folder }

            insertOperation db initial.RepositoryId directory
            complete db initial directory
            let mutable current = (readRepository db initial.RepositoryId).Value
            let childId = Guid.NewGuid()

            let childItem =
                { template.Accepted.Value.Item with
                    ItemId = Guid.NewGuid()
                    Namespace =
                        Some { template.Accepted.Value.Item.Namespace.Value with Parent = { Kind = "item"; LibraryPath = None; ItemId = Some folder.ItemId } }
                    LastChangeCursor = "child-cursor"
                }

            let child =
                incoming
                    current.AppliedCursor
                    "Library/old/item.bin"
                    "Library/old/item.bin"
                    None
                    EchoState.Pending
                    { template.Accepted.Value with OperationId = childId; Item = childItem }

            insertOperation db initial.RepositoryId child
            complete db current child
            current <- (readRepository db initial.RepositoryId).Value
            let unrelatedId = Guid.NewGuid()

            let unrelatedItem =
                { template.Accepted.Value.Item with
                    ItemId = Guid.NewGuid()
                    Namespace = Some { template.Accepted.Value.Item.Namespace.Value with Name = "unrelated.bin" }
                    LastChangeCursor = "unrelated-cursor"
                }

            let unrelated =
                incoming
                    current.AppliedCursor
                    "Library/unrelated.bin"
                    "Library/unrelated.bin"
                    None
                    EchoState.Pending
                    { template.Accepted.Value with OperationId = unrelatedId; Item = unrelatedItem }

            insertOperation db initial.RepositoryId unrelated
            complete db current unrelated
            current <- (readRepository db initial.RepositoryId).Value
            let moveId = Guid.NewGuid()

            let moved =
                { folder with
                    Namespace = Some { folder.Namespace.Value with Name = "new"; NamespaceVersion = Guid.NewGuid() }
                    LastChangeCursor = "moved-cursor"
                }

            let move =
                incoming
                    current.AppliedCursor
                    "Library/old"
                    "Library/new"
                    (Some folder)
                    EchoState.Pending
                    { directory.Accepted.Value with OperationId = moveId; ChangeKind = ChangeKind.Rename; Item = moved }

            insertOperation db initial.RepositoryId move
            complete db current move
            pruneClassified db initial.RepositoryId 0
            let remaining = readOperations db initial.RepositoryId
            Assert.That(remaining.Length, Is.EqualTo(2))

            Assert.That(
                remaining
                |> Array.exists (fun operation -> operation.OperationId = unrelatedId && operation.EchoPending),
                Is.True
            )

            Assert.That(
                remaining
                |> Array.exists (fun operation -> operation.OperationId = moveId && operation.EchoPending),
                Is.True
            )

            Assert.That(
                (readItems db initial.RepositoryId
                 |> Array.find (fun item -> item.ItemId = childItem.ItemId))
                    .Namespace,
                Is.EqualTo(childItem.Namespace)
            )

            Assert.That(consumeEcho db initial.RepositoryId "Library/new" (Some "directory"), Is.True)
            Assert.That(consumeEcho db initial.RepositoryId "Library/old" None, Is.False)
        }

    /// Proves Library and Branch-style work share the same root exclusion without a Library WDU completion.
    [<Test>]
    let ``Library shares the existing working root lease`` () =
        task {
            let root, _ = location ()

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create (Guid.NewGuid()) root
                |> Result.defaultWith invalidOp

            use! library = WorkingDirectoryUpdateCoordination.Lease.acquire scope System.Threading.CancellationToken.None
            use cancellation = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(80.0))
            let branch = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellation.Token

            try
                use! unexpected = branch
                Assert.Fail("Branch entered the Library publication exclusion.")
            with :? OperationCanceledException ->
                ()

            (library :> IDisposable).Dispose()
            use! restarted = WorkingDirectoryUpdateCoordination.Lease.acquire scope System.Threading.CancellationToken.None
            Assert.That(restarted, Is.Not.Null)
        }

    /// Keeps the shared payload-free kind explicit while leaving existing Library wire strings unchanged.
    [<TestCase("file"); TestCase("directory")>]
    let ``shared item kind adapters preserve Library wire values`` wire =
        let kind = LibraryOperation.kindFromWire wire
        Assert.That(LibraryOperation.kindToWire kind, Is.EqualTo(wire))
        Assert.That((kind = Grace.Types.Common.ItemKind.File), Is.EqualTo((wire = "file")))
        throws<InvalidOperationException>(fun () -> LibraryOperation.kindFromWire "unknown" |> ignore)

    /// Rejects changing operation families or advancing without genuine acceptance, and keeps receipt replay idempotent.
    [<Test>]
    let ``typed operation transitions preserve intent checkpoint and retained receipt`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, accepted = prepared ()
            enable db state
            insertOperation db state.RepositoryId accepted
            let checkpoint = LibraryOperation.checkpoint accepted |> Option.get

            let changed =
                { accepted with Work = OperationWork.Incoming(accepted.Accepted.Value, accepted.SourcePath, None, ApplicationProgress.Prepared checkpoint) }

            throws<InvalidOperationException>(fun () -> updateOperation db state.RepositoryId accepted changed)

            let drifted =
                match accepted.Work with
                | OperationWork.SavedFile(intent, SavedFileProgress.Accepted(request, receipt, _)) ->
                    { accepted with
                        Work =
                            OperationWork.SavedFile(
                                intent,
                                SavedFileProgress.Accepted(request, receipt, ApplicationProgress.Prepared { checkpoint with ExpectedCursor = "changed" })
                            )
                    }
                | _ -> invalidOp "Expected an accepted saved file."

            throws<InvalidOperationException>(fun () -> updateOperation db state.RepositoryId accepted drifted)
            Assert.That(LibraryOperation.receive accepted.Receipt.Value accepted, Is.EqualTo(accepted))

            throws<InvalidOperationException>(fun () ->
                LibraryOperation.receive { accepted.Receipt.Value with Outcome = "rejected" } accepted
                |> ignore)

            throws<InvalidOperationException>(fun () -> LibraryOperation.freezeRequest "replacement" accepted |> ignore)

            Assert.That(readOperations db state.RepositoryId, Is.EqualTo<PendingOperation>([| accepted |]))
        }

    /// Serializes only envelope and typed work, with one accepted change and derived SQLite indexes on insert.
    [<Test>]
    let ``typed operations serialize one source and derive terminal indexes on insertion`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, accepted = prepared ()
            enable db state

            let terminal = accepted |> LibraryOperation.setEcho true |> LibraryOperation.complete

            let intent =
                match accepted.Work with
                | OperationWork.SavedFile(intent, _) -> intent
                | _ -> invalidOp "Expected a saved file."

            let captured = { accepted with Work = OperationWork.SavedFile(intent, SavedFileProgress.Captured) }

            let uploaded = captured |> LibraryOperation.freezeRequest "frozen" |> LibraryOperation.uploaded

            let rejection =
                {
                    OperationId = uploaded.OperationId
                    RequestHash = "hash"
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some RejectionReason.PreparedContentExpired
                    CurrentLibraryCatalog = None
                }

            let rejected = LibraryOperation.receive rejection uploaded

            // #1146: a save chained on an earlier unapplied save stores that save and the item it was captured against.
            let chained =
                { captured with
                    OperationId = Guid.NewGuid()
                    Work =
                        OperationWork.SavedFile(
                            { intent with Base = SavedBase.PendingSave(accepted.OperationId, accepted.Accepted.Value.Item) },
                            SavedFileProgress.Captured
                        )
                }

            Assert.That(serialize chained, Does.Contain("\"pendingSave\""))
            Assert.That(chained.MaterializedBase, Is.EqualTo(Some accepted.Accepted.Value.Item))

            for operation in [ captured; chained; uploaded; rejected; accepted; terminal ] do
                let json = serialize operation
                use document = System.Text.Json.JsonDocument.Parse json

                Assert.That(
                    document.RootElement.EnumerateObject()
                    |> Seq.map (fun property -> property.Name)
                    |> Seq.toArray,
                    Is.EquivalentTo([| "OperationId"; "CreatedAtTicks"; "Work" |])
                )

                Assert.That(deserialize<PendingOperation> json, Is.EqualTo(operation))
                Assert.That(json, Does.Not.Contain("SourceBytes"))

                if operation.Accepted.IsSome then
                    Assert.That(System.Text.RegularExpressions.Regex.Matches(json, "\"AcceptedAt\"").Count, Is.EqualTo(1))

            Assert.That(rejected.Terminal, Is.False)
            Assert.That(rejected.SourceObject, Is.EqualTo(captured.SourceObject))
            insertOperation db state.RepositoryId terminal
            Assert.That(readOperations db state.RepositoryId, Is.EqualTo<PendingOperation>([| terminal |]))
            use connection = openConnection db
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT direction || ':' || terminal || ':' || echo_pending FROM library_operations;"
            Assert.That(command.ExecuteScalar(), Is.EqualTo("local:1:1"))
            command.CommandText <- "UPDATE library_operations SET echo_pending=0;"
            command.ExecuteNonQuery() |> ignore
            throws<InvalidOperationException>(fun () -> readOperations db state.RepositoryId |> ignore)
        }

    /// Restarts capture from SQLite alone after the insert committed, then keeps a later save distinct.
    [<Test>]
    let ``saved object capture restart finds committed operation without caller identity`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            configuration.ObjectDirectory <- Path.Combine(configuration.RootDirectory, "configured-object-store")
            let source = Path.Combine(configuration.RootDirectory, "Library/item.bin")
            File.WriteAllBytes(source, Array.init 196609 (fun index -> byte (index % 251)))

            throws<OperationCanceledException>(fun () ->
                LibrarySynchronization.captureSavedWith (fun _ -> raise (OperationCanceledException())) configuration
                |> ignore)

            let pending =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            Assert.That(pending.Length, Is.EqualTo(1))
            let saved = pending[0].SourceObject.Value
            let locator = LibraryFilesystem.objectPath configuration saved
            let lastWrite = File.GetLastWriteTimeUtc locator
            Assert.That(locator.StartsWith(configuration.ObjectDirectory, StringComparison.OrdinalIgnoreCase), Is.True)
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

            Assert.That(
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal),
                Is.EqualTo<PendingOperation>(pending)
            )

            Assert.That(File.GetLastWriteTimeUtc locator, Is.EqualTo(lastWrite))
            File.WriteAllText(source, "a distinct later save")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let later =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)

            Assert.That(later.Length, Is.EqualTo(2))
            Assert.That(later[0], Is.EqualTo(pending[0]))
            Assert.That(later[1].SourceObject, Is.Not.EqualTo(later[0].SourceObject))
            Assert.That((FileInfo(locator)).Length, Is.EqualTo(196609L))
            Assert.That((serialize later[0]).Length, Is.LessThan(10000))
        }

    /// Reuses a published object after interruption and keeps its locator independent of a renamed working file.
    [<Test>]
    let ``object publication interruption reuses complete content without rewriting shared object`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let relative = "Library/item.bin"
            let source = Path.Combine(configuration.RootDirectory, relative)
            let identity = LibraryFilesystem.stableIdentity source

            throws<OperationCanceledException>(fun () ->
                LibraryFilesystem.captureObjectWith (fun _ -> raise (OperationCanceledException())) configuration relative identity
                |> ignore)

            let reference = LibraryFilesystem.captureObject configuration relative identity
            let locator = LibraryFilesystem.objectPath configuration reference
            let timestamp = File.GetLastWriteTimeUtc locator
            Assert.That(LibraryFilesystem.captureObject configuration relative identity, Is.EqualTo(reference))
            Assert.That(File.GetLastWriteTimeUtc locator, Is.EqualTo(timestamp))
            File.Move(source, Path.Combine(configuration.RootDirectory, "Library/renamed.bin"))
            use verified = LibraryFilesystem.openObject configuration reference
            Assert.That(verified.Length, Is.EqualTo(identity.Size))
            throws<IOException>(fun () -> File.WriteAllText(locator, "must not replace leased content"))
            pruneClassified configuration.GraceStatusFile before.RepositoryId 0
            Assert.That(File.Exists(locator), Is.True)
            Assert.That(Directory.GetFiles(configuration.ObjectDirectory, "library-capture-*.tmp"), Is.Empty)
        }

    /// Never repairs a committed content reference from newer working bytes, including a partial existing object.
    [<TestCase("missing"); TestCase("corrupt")>]
    let ``missing or corrupt saved object cannot recapture changed working bytes`` failure =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let source = Path.Combine(configuration.RootDirectory, "Library/item.bin")
            File.WriteAllText(source, "frozen saved content")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let pending =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.find (fun operation -> not operation.Terminal)

            let locator = LibraryFilesystem.objectPath configuration pending.SourceObject.Value

            if failure = "missing" then
                File.Delete(locator)
            else
                File.WriteAllText(locator, "partial")

            File.WriteAllText(source, "new working content")
            Assert.That(Action(fun () -> use stream = LibraryFilesystem.openObject configuration pending.SourceObject.Value in ()), Throws.Exception)

            Assert.That(
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.find (fun operation -> not operation.Terminal),
                Is.EqualTo(pending)
            )

            Assert.That(File.ReadAllText(source), Is.EqualTo("new working content"))

            if failure = "corrupt" then
                File.WriteAllText(source, "frozen saved content")

                throws<InvalidOperationException>(fun () ->
                    LibraryFilesystem.captureObject configuration "Library/item.bin" pending.SourceObject.Value.Content
                    |> ignore)

                Assert.That(File.ReadAllText(locator), Is.EqualTo("partial"))
        }

    /// Detects a stable-read interleaving and refuses to publish over bytes changed after preparation.
    [<Test>]
    let ``Windows source and publication guards preserve changed bytes`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let root, _ = location ()
        let target = Path.Combine(root, "item.bin")
        let staged = Path.Combine(root, "staged.tmp")
        File.WriteAllBytes(target, [| 1uy |])

        throws<InvalidOperationException>(fun () ->
            LibraryFilesystem.stableReadWith (fun () -> File.WriteAllBytes(target, [| 2uy |])) target
            |> ignore)
        |> ignore

        let expected = LibraryFilesystem.fingerprint target

        throws<InvalidOperationException>(fun () ->
            LibraryFilesystem.publishAtomic (fun () -> File.WriteAllBytes(target, [| 3uy |])) (Guid.NewGuid()) staged target expected [| 4uy |] root)
        |> ignore

        Assert.That(File.ReadAllBytes(target)[0], Is.EqualTo(3uy))
        Assert.That(File.Exists(staged), Is.False)

        LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged target (LibraryFilesystem.fingerprint target) [| 0uy; 255uy |] root

        Assert.That(File.ReadAllBytes(target).AsSpan().SequenceEqual([| 0uy; 255uy |]), Is.True)

    /// Runs an action with an editor's save landing just after sync's last check of a path and just before sync displaces
    /// it, the window #1122 closes, then restores the seam.
    let private withSaveBeforeDisplace (text: string) action =
        let previous = LibraryFilesystem.beforeDisplace
        LibraryFilesystem.beforeDisplace <- fun path -> File.WriteAllText(path, text)

        try
            action ()
        finally
            LibraryFilesystem.beforeDisplace <- previous

    /// Allocates an empty Library folder and the staging path sync publishes from.
    let private libraryFolder () =
        let root, _ = location ()
        let folder = Path.Combine(root, "Library")
        Directory.CreateDirectory(folder) |> ignore
        folder, Path.Combine(root, "staged.tmp")

    /// Lists the file names in a folder, sorted, so a test can say exactly what's left in it.
    let private namesIn folder = Directory.GetFiles(folder) |> Array.map Path.GetFileName |> Array.sort

    /// #1122: a file that appears where an incoming create expected nothing, after sync's last check, stops the
    /// publication and keeps the file.
    [<Test>]
    let ``an incoming create doesn't overwrite a file that appeared after the last check`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")

        withSaveBeforeDisplace "saved by an editor" (fun () ->
            throws<InvalidOperationException>(fun () ->
                LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged target None "incoming"B (Path.GetDirectoryName folder)))

        Assert.That(File.ReadAllText(target), Is.EqualTo("saved by an editor"))
        Assert.That(namesIn folder, Is.EqualTo([| "plan.txt" |]))
        Assert.That(File.Exists(staged), Is.False)

    /// #1122: when an editor saves a file just after sync's last check and before sync replaces it, the incoming bytes
    /// take the path and the save is kept next to it under the conflict-copy name.
    [<Test>]
    let ``an incoming replace keeps a save that landed after the last check as a conflict copy`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")
        let operationId = Guid.NewGuid()
        let copy = Grace.Shared.Validation.Library.conflictName "Library" "plan.txt" operationId 0

        withSaveBeforeDisplace "saved by an editor" (fun () ->
            LibraryFilesystem.publishAtomic ignore operationId staged target (LibraryFilesystem.fingerprint target) "incoming"B (Path.GetDirectoryName folder))

        Assert.That(File.ReadAllText(target), Is.EqualTo("incoming"))
        Assert.That(File.ReadAllText(Path.Combine(folder, copy)), Is.EqualTo("saved by an editor"))
        Assert.That(namesIn folder, Is.EquivalentTo([| "plan.txt"; copy |]))
        Assert.That(File.Exists(staged), Is.False)

    /// #1122: a replace whose displaced file is exactly what sync expected leaves nothing behind, and one whose displaced
    /// file an editor still has open keeps it, because the editor could still write to it.
    [<Test>]
    let ``an incoming replace leaves nothing behind unless an editor still has the old file open`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")

        LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged target (LibraryFilesystem.fingerprint target) "first"B (Path.GetDirectoryName folder)
        Assert.That(namesIn folder, Is.EqualTo([| "plan.txt" |]))

        let operationId = Guid.NewGuid()
        let copy = Path.Combine(folder, Grace.Shared.Validation.Library.conflictName "Library" "plan.txt" operationId 0)
        let expected = LibraryFilesystem.fingerprint target

        // The editor opens the file after sync's last check; sync's check itself can't read a file open for writing.
        let editor = ref None
        let previous = LibraryFilesystem.beforeDisplace

        LibraryFilesystem.beforeDisplace <-
            fun path -> editor.Value <- Some(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite ||| FileShare.Delete))

        try
            LibraryFilesystem.publishAtomic ignore operationId staged target expected "second"B (Path.GetDirectoryName folder)
        finally
            LibraryFilesystem.beforeDisplace <- previous

            editor.Value |> Option.iter (fun stream -> stream.Dispose())

        Assert.That(File.ReadAllText(target), Is.EqualTo("second"))
        Assert.That(File.ReadAllText(copy), Is.EqualTo("first"))

    /// #1122: when an editor saves a file just after sync's last check and before sync deletes it, for an incoming
    /// delete or a rename's old path, the save goes back to its path instead of being deleted. Without a save, the file
    /// is deleted and nothing is left behind.
    [<Test>]
    let ``removing a Library file puts back a save that landed after the last check`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, _ = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")
        let materialized = LibraryFilesystem.fingerprint target

        let kept =
            withSaveBeforeDisplace "saved by an editor" (fun () ->
                LibraryFilesystem.removeFile (Guid.NewGuid()) target materialized (Path.GetDirectoryName folder))

        Assert.That(kept, Is.True)
        Assert.That(File.ReadAllText(target), Is.EqualTo("saved by an editor"))
        Assert.That(namesIn folder, Is.EqualTo([| "plan.txt" |]))

        Assert.That(LibraryFilesystem.removeFile (Guid.NewGuid()) target (LibraryFilesystem.fingerprint target) (Path.GetDirectoryName folder), Is.False)
        Assert.That(namesIn folder, Is.Empty)

    /// Creates folders under a Library until the folder's repository-relative path is exactly this many bytes, and
    /// returns the folder and that path.
    let private libraryFolderOfBytes (folder: string) (bytes: int) =
        let relative =
            "Library/"
            + String.init (bytes - "Library/".Length) (fun index -> if index % 201 = 200 then "/" else "p")

        let full = Path.Combine(Path.GetDirectoryName(folder), relative.Replace('/', Path.DirectorySeparatorChar))
        Directory.CreateDirectory(full) |> ignore
        full, relative

    /// #1126: a save kept during an incoming replace of a file whose path is 1,010 bytes stays under a conflict-copy
    /// name whose path fits the 1,024-byte Library limit, so capture can send it. The stem is shortened; the suffix and
    /// the extension stay.
    [<Test>]
    let ``a save kept beside a file near the path limit gets a conflict copy that fits`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let deep, deepRelative = libraryFolderOfBytes folder 900
        let name = String.replicate 105 "n" + ".txt"
        let target = Path.Combine(deep, name)
        Assert.That(Text.Encoding.UTF8.GetByteCount(deepRelative + "/" + name), Is.EqualTo(1010))
        File.WriteAllText(target, "materialized")
        let operationId = Guid.NewGuid()

        withSaveBeforeDisplace "saved by an editor" (fun () ->
            LibraryFilesystem.publishAtomic ignore operationId staged target (LibraryFilesystem.fingerprint target) "incoming"B (Path.GetDirectoryName folder))

        let copy = namesIn deep |> Array.except [| name |] |> Array.exactlyOne

        let copyRelative = deepRelative + "/" + copy

        Assert.Multiple(
            Action(fun () ->
                Assert.That(File.ReadAllText(target), Is.EqualTo("incoming"))
                Assert.That(File.ReadAllText(Path.Combine(deep, copy)), Is.EqualTo("saved by an editor"))
                Assert.That(Text.Encoding.UTF8.GetByteCount copyRelative, Is.LessThanOrEqualTo(Grace.Shared.Validation.Library.MaximumPathBytes))
                Assert.That(copy, Does.StartWith("nnnn"))

                Assert.That(copy, Does.EndWith($".conflict-{operationId:N}".Substring(0, 19) + ".txt"))

                Assert.That(copy, Is.EqualTo(Grace.Shared.Validation.Library.conflictName deepRelative name operationId 0)))
        )

    /// #1126 review: a save kept beside a file whose ordinary conflict name drops a long extension, near the path limit,
    /// gets that same whole-name form shortened to fit, so capture can send it.
    [<Test>]
    let ``a save kept beside a file whose conflict name drops its extension near the limit gets a copy that fits`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let deep, deepRelative = libraryFolderOfBytes folder 773
        let name = "Console." + String.replicate 232 "a"
        let target = Path.Combine(deep, name)
        Assert.That(Text.Encoding.UTF8.GetByteCount(deepRelative + "/" + name), Is.EqualTo(1014))
        File.WriteAllText(target, "materialized")
        let operationId = Guid.NewGuid()

        withSaveBeforeDisplace "saved by an editor" (fun () ->
            LibraryFilesystem.publishAtomic ignore operationId staged target (LibraryFilesystem.fingerprint target) "incoming"B (Path.GetDirectoryName folder))

        let copy = namesIn deep |> Array.except [| name |] |> Array.exactlyOne

        Assert.Multiple(
            Action(fun () ->
                Assert.That(File.ReadAllText(Path.Combine(deep, copy)), Is.EqualTo("saved by an editor"))
                Assert.That(Text.Encoding.UTF8.GetByteCount(deepRelative + "/" + copy), Is.LessThanOrEqualTo(Grace.Shared.Validation.Library.MaximumPathBytes))
                Assert.That(copy, Does.StartWith("Console.aaa")))
        )

    /// #1126: capture treats a file whose path is over the 1,024-byte Library limit as it always has. Here neither has a
    /// synced folder to go in, so capture records nothing for it, keeps it, and doesn't stop. A conflict copy kept where
    /// its folder leaves no room is one of these; once its folder is synced, the server refuses it as too long and status
    /// reports that.
    [<TestCase("conflict copy")>]
    [<TestCase("ordinary file")>]
    let ``a file over the Library path limit is kept and doesn't stop capture`` (kind: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let db, repository = configuration.GraceStatusFile, configuration.RepositoryId
            let folder = Path.Combine(configuration.RootDirectory, "Library")
            let crowded, crowdedRelative = libraryFolderOfBytes folder 1001

            let name =
                if kind = "conflict copy" then
                    Grace.Shared.Validation.Library.conflictName crowdedRelative "a.txt" (Guid.NewGuid()) 0
                else
                    String.replicate 30 "o" + ".txt"

            File.WriteAllText(Path.Combine(crowded, name), "kept on this copy")
            let relative = crowdedRelative + "/" + name
            Assert.That(Text.Encoding.UTF8.GetByteCount relative, Is.GreaterThan(Grace.Shared.Validation.Library.MaximumPathBytes))

            let outcome = ref Unchecked.defaultof<LibrarySynchronization.CaptureOutcome>

            Assert.DoesNotThrow(fun () ->
                outcome.Value <- LibrarySynchronization.captureSavedAfter (LibrarySynchronization.composeNamesWith ignore) ignore configuration)

            let outcome = outcome.Value

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(outcome.LeftForNextCapture, Is.False)
                    Assert.That(File.ReadAllText(Path.Combine(crowded, name)), Is.EqualTo("kept on this copy"))

                    Assert.That(
                        readOperations db repository
                        |> Array.filter (fun operation -> operation.SourcePath = relative),
                        Is.Empty
                    ))
            )
        }

    /// #1126 review: a name that turns decomposed after composing runs is measured as the server measures it, composed.
    /// Here the decomposed path is 1,055 bytes and the composed one 1,005, so the save waits for the next capture to
    /// compose it, exactly as a short one does, instead of stopping on a length the server would accept.
    [<Test>]
    let ``a save near the limit that turns decomposed after composing waits for the next capture`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let folder = Path.Combine(configuration.RootDirectory, "Library")
            let deep, deepRelative = libraryFolderOfBytes folder 900
            let decomposed = String.replicate 50 "é" + ".txt"
            let raw = deepRelative + "/" + decomposed
            Assert.That(Text.Encoding.UTF8.GetByteCount raw, Is.EqualTo(1055))
            Assert.That(Text.Encoding.UTF8.GetByteCount(raw.Normalize(Text.NormalizationForm.FormC)), Is.EqualTo(1005))

            let composeThenSave configuration =
                LibrarySynchronization.composeNamesWith ignore configuration
                File.WriteAllText(Path.Combine(deep, decomposed), "saved just after composing")

            let deferred = ref Unchecked.defaultof<LibrarySynchronization.CaptureOutcome>
            Assert.DoesNotThrow(fun () -> deferred.Value <- LibrarySynchronization.captureSavedAfter composeThenSave ignore configuration)
            let deferred = deferred.Value

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(deferred.LeftForNextCapture, Is.True)

                    Assert.That(
                        readOperations configuration.GraceStatusFile before.RepositoryId
                        |> Array.filter (fun operation -> operation.SourcePath.StartsWith(deepRelative + "/e", StringComparison.Ordinal)),
                        Is.Empty
                    ))
            )
        }

    /// #1122 review: while sync checks a file it displaced, another program can't rename that file and put a different
    /// one at its name for sync to delete. The file sync deletes is the file it hashed.
    [<Test>]
    let ``the file sync deletes after its check is the file it checked`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")
        let operationId = Guid.NewGuid()
        let copy = Path.Combine(folder, Grace.Shared.Validation.Library.conflictName "Library" "plan.txt" operationId 0)
        let renamed = Path.Combine(folder, "renamed by another program.txt")
        let previous = LibraryFilesystem.afterDiscardCheck

        // Another program renames the checked file away and saves a new file under its name.
        LibraryFilesystem.afterDiscardCheck <-
            fun path ->
                try
                    File.Move(path, renamed, false)
                    File.WriteAllText(path, "saved by another program")
                with
                | :? IOException
                | :? UnauthorizedAccessException -> ()

        try
            LibraryFilesystem.publishAtomic ignore operationId staged target (LibraryFilesystem.fingerprint target) "incoming"B (Path.GetDirectoryName folder)
        finally
            LibraryFilesystem.afterDiscardCheck <- previous

        Assert.That(File.ReadAllText(target), Is.EqualTo("incoming"))
        Assert.That(File.Exists(copy) || not (File.Exists(renamed)), Is.True, "Sync deleted a file it never checked.")
        Assert.That(namesIn folder, Is.EqualTo([| "plan.txt" |]))

    /// #1123 review: sync checks and deletes a displaced file through Win32 directly, so a path over 260 characters must
    /// work even when Windows long paths are off. A clean replace and a clean removal leave nothing behind there too.
    [<Test>]
    let ``a displaced file deep in a Library is checked and removed like any other`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, staged = libraryFolder ()
        let deep = Path.Combine(folder, String('d', 120), String('e', 120))
        Directory.CreateDirectory(deep) |> ignore
        let target = Path.Combine(deep, "plan.txt")
        Assert.That(target.Length, Is.GreaterThan(260))
        File.WriteAllText(target, "materialized")

        LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged target (LibraryFilesystem.fingerprint target) "incoming"B (Path.GetDirectoryName folder)

        Assert.That(File.ReadAllText(target), Is.EqualTo("incoming"))
        Assert.That(namesIn deep, Is.EqualTo([| "plan.txt" |]))
        Assert.That(LibraryFilesystem.removeFile (Guid.NewGuid()) target (LibraryFilesystem.fingerprint target) (Path.GetDirectoryName folder), Is.False)
        Assert.That(namesIn deep, Is.Empty)

    /// #1123 review: a file swapped for a reparse point just before sync removes it is kept and put back, even when its
    /// bytes are exactly what sync expected, because sync doesn't follow or remove links anywhere in a Library.
    [<Test>]
    let ``removing a Library file keeps it when it became a reparse point after the last check`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, _ = libraryFolder ()
        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")
        let materialized = LibraryFilesystem.fingerprint target
        let previous = LibraryFilesystem.beforeDisplace
        LibraryFilesystem.beforeDisplace <- ReparseFixture.tag

        let kept =
            try
                LibraryFilesystem.removeFile (Guid.NewGuid()) target materialized (Path.GetDirectoryName folder)
            finally
                LibraryFilesystem.beforeDisplace <- previous

        Assert.That(kept, Is.True)
        Assert.That(namesIn folder, Is.EqualTo([| "plan.txt" |]))

        Assert.That(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint), Is.True)

    /// #1123 review: a Library file swapped for a symbolic link just before sync removes it can't lead sync to delete
    /// the file the link points to, outside the Library. Creating a file link needs Developer Mode or an elevated
    /// account, so this test is ignored without one.
    [<Test>]
    let ``removing a Library file never deletes the file a link put in its place points to`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let folder, _ = libraryFolder ()
        let outside = Path.Combine(Path.GetDirectoryName(folder), "outside.txt")
        File.WriteAllText(outside, "materialized")
        let probe = Path.Combine(Path.GetDirectoryName(folder), "probe.txt")

        try
            File.CreateSymbolicLink(probe, outside) |> ignore
            File.Delete(probe)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Assert.Ignore("Creating a file symbolic link needs Developer Mode or elevation.")

        let target = Path.Combine(folder, "plan.txt")
        File.WriteAllText(target, "materialized")
        let materialized = LibraryFilesystem.fingerprint target
        let previous = LibraryFilesystem.beforeDisplace

        // Someone moves the file out of the Library and leaves a link to it, after sync's last check.
        LibraryFilesystem.beforeDisplace <-
            fun path ->
                File.Delete(path)
                File.CreateSymbolicLink(path, outside) |> ignore

        let kept =
            try
                LibraryFilesystem.removeFile (Guid.NewGuid()) target materialized (Path.GetDirectoryName folder)
            finally
                LibraryFilesystem.beforeDisplace <- previous

        Assert.That(File.ReadAllText(outside), Is.EqualTo("materialized"), "Sync deleted the file a link pointed to.")
        Assert.That(kept, Is.True)
        Assert.That(File.ResolveLinkTarget(target, false), Is.Not.Null)

        // The same swap before an incoming replace: sync may keep the link as a conflict copy or stop, but the file it
        // points to stays untouched.
        File.Delete(target)
        File.WriteAllText(target, "materialized")
        let staged = Path.Combine(Path.GetDirectoryName(folder), "staged.tmp")

        LibraryFilesystem.beforeDisplace <-
            fun path ->
                File.Delete(path)
                File.CreateSymbolicLink(path, outside) |> ignore

        try
            try
                LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged target materialized "incoming"B (Path.GetDirectoryName folder)
            with
            | :? InvalidOperationException
            | :? IOException -> ()
        finally
            LibraryFilesystem.beforeDisplace <- previous

        Assert.That(File.ReadAllText(outside), Is.EqualTo("materialized"), "Sync changed or deleted the file a link pointed to.")

    /// #1123 review: the extended-length form of each Windows path form sync can meet.
    [<TestCase(@"C:\repo\Library\plan.txt", @"\\?\C:\repo\Library\plan.txt")>]
    [<TestCase(@"C:\repo\Library\..\Library\plan.txt", @"\\?\C:\repo\Library\plan.txt")>]
    [<TestCase(@"\\server\share\Library\plan.txt", @"\\?\UNC\server\share\Library\plan.txt")>]
    [<TestCase(@"\\.\C:\repo\Library\plan.txt", @"\\?\C:\repo\Library\plan.txt")>]
    [<TestCase(@"\\?\C:\repo\Library\plan.txt", @"\\?\C:\repo\Library\plan.txt")>]
    let ``a displaced file is opened by the extended-length form of its path`` (path: string) (expected: string) =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows path forms.")

        Assert.That(LibraryWin32.extendedPath path, Is.EqualTo(expected))

    /// Returns a catalog that adds the named Libraries to the one this copy selected.
    let private adding (current: RepositoryState) (libraries: string array) =
        { current.Catalog with
            Version = Guid.NewGuid()
            Libraries = Array.append current.Catalog.Libraries libraries |> Array.sort
            PreviousVersion = Some current.Catalog.Version
        }

    /// Runs the catalog switch against a fixed server catalog.
    let private adopt afterSwitch configuration (latest: LibraryCatalogDto) =
        LibrarySynchronization.adoptCatalogWith afterSwitch (fun () -> System.Threading.Tasks.Task.FromResult latest) configuration

    /// Requires the switch to stop with a typed failure and returns it.
    let private stopsWith (operation: System.Threading.Tasks.Task) =
        task {
            let mutable failure = None

            try
                do! operation
            with :? LibrarySynchronization.LibrarySyncFailureException as ex ->
                failure <- Some ex

            Assert.That(failure.IsSome, Is.True, "The catalog switch must stop with a failure that status can show.")
            return failure.Value
        }

    /// #1081: a copy switches to a catalog that added a Library, keeps every saved operation, applied cursor and item, and
    /// creates the new folder. A crash after the switch commits but before the folder exists finishes on the next run.
    [<Test>]
    let ``a copy switches to an added Library and creates its folder across a crash`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db, repository = configuration.GraceStatusFile, configuration.RepositoryId
            File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "Library", "saved.bin"), [| 7uy; 8uy |])
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            let operations = readOperations db repository
            let items = readItems db repository
            let latest = adding before [| "Added" |]
            let folder = Path.Combine(configuration.RootDirectory, "Added")

            let! crashed =
                task {
                    try
                        do! adopt (fun () -> raise (OperationCanceledException())) configuration latest
                        return false
                    with :? OperationCanceledException ->
                        return true
                }

            Assert.That(crashed, Is.True)
            Assert.That((readRepository db repository).Value, Is.EqualTo({ before with Catalog = latest }))
            Assert.That(Directory.Exists(folder), Is.False)

            do! adopt ignore configuration latest
            do! adopt ignore configuration latest

            Assert.Multiple(
                Action(fun () ->
                    Assert.That((readRepository db repository).Value, Is.EqualTo({ before with Catalog = latest }))
                    Assert.That(Directory.Exists(folder), Is.True)
                    Assert.That(readOperations db repository, Is.EqualTo(box operations))
                    Assert.That(readItems db repository, Is.EqualTo(box items)))
            )
        }

    /// An added Library whose folder already holds the user's own files isn't adopted: status gets a next step that
    /// names the folder, and the files are never touched or captured. Once the folder is empty, the switch goes ahead.
    [<Test>]
    let ``an added Library whose folder already has files waits and keeps them`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let db, repository = configuration.GraceStatusFile, configuration.RepositoryId
            let folder = Directory.CreateDirectory(Path.Combine(configuration.RootDirectory, "Added"))
            let mine = Path.Combine(folder.FullName, "mine.txt")
            File.WriteAllText(mine, "not a Library file")
            let latest = adding before [| "Added" |]

            let! failure = stopsWith (adopt ignore configuration latest)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(failure.Path, Is.EqualTo(Some "Added"))
                    Assert.That(failure.NextStep, Does.Contain("Move the files out of 'Added'"))
                    Assert.That((readRepository db repository).Value, Is.EqualTo(before))
                    Assert.That(File.ReadAllText(mine), Is.EqualTo("not a Library file")))
            )

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
            File.Delete(mine)
            do! adopt ignore configuration latest
            Assert.That((readRepository db repository).Value.Catalog, Is.EqualTo(latest))
        }

    /// A removed or moved Library is a catalog change a copy can't follow yet: it stops with the existing next step and
    /// keeps its state.
    [<Test>]
    let ``a removed Library stops the switch and keeps state`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()

            let moved = { before.Catalog with Version = Guid.NewGuid(); Libraries = [| "Elsewhere" |] }

            let! failure = stopsWith (adopt ignore configuration moved)
            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.catalogChangedNextStep))

            Assert.That((readRepository configuration.GraceStatusFile configuration.RepositoryId).Value, Is.EqualTo(before))
        }

    /// A missing Library folder that still holds synced files isn't recreated empty, because the next pass would then
    /// delete those files on every copy. A missing folder with nothing synced in it is recreated.
    [<Test>]
    let ``a missing Library folder is recreated only when nothing synced was in it`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let latest = adding before [| "Added" |]
            do! adopt ignore configuration latest
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let added = Path.Combine(configuration.RootDirectory, "Added")
            Directory.Delete(added)
            do! adopt ignore configuration latest
            Assert.That(Directory.Exists(added), Is.True)

            Directory.Delete(library, true)
            let! failure = stopsWith (adopt ignore configuration latest)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(failure.Path, Is.EqualTo(Some "Library"))
                    Assert.That(failure.NextStep, Does.Contain("Restore 'Library'"))
                    Assert.That(Directory.Exists(library), Is.False))
            )
        }

    /// An incoming change prepared before the copy switched catalogs still completes afterward: completion checks that
    /// the selected catalog owns the target path, not that the catalog version is unchanged.
    [<Test>]
    let ``a change prepared before a catalog switch completes after it`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, pending = prepared ()
            enable db state
            insertOperation db state.RepositoryId pending
            selectCatalogWith ignore db state (adding state [| "Added" |])
            let switched = (readRepository db state.RepositoryId).Value
            complete db switched pending

            Assert.That(
                readOperations db state.RepositoryId
                |> Array.forall (fun operation -> operation.Terminal),
                Is.True
            )
        }

    /// The composed (NFC) and decomposed spellings of the same accented name, built from code points so a formatter or an
    /// editor that normalizes text can't make them equal.
    let private composedCafe, decomposedCafe = "caf" + string (char 0x00E9), "cafe" + string (char 0x0301)

    /// Lists every entry name under a copy's Library folder, as written on disk.
    let private libraryNames (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) =
        Directory.GetFileSystemEntries(Path.Combine(configuration.RootDirectory, "Library"), "*", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(configuration.RootDirectory, path).Replace('\\', '/'))
        |> Array.sort

    /// Creates an empty folder outside any working copy, for a junction to point at.
    let private outsideFolder () =
        let outside = Path.Combine(Path.GetTempPath(), $"grace-library-outside-{Guid.NewGuid():N}")
        Directory.CreateDirectory(outside) |> ignore
        outside

    /// Removes a junction without following it, then the folder it pointed at. A link that never became a junction is
    /// left alone, so a test that failed before making it reports its own failure.
    let private removeJunction (link: string) (target: string) =
        try
            if
                Directory.Exists(link)
                && File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint)
            then
                Directory.Delete(link)
        finally
            if Directory.Exists(target) then
                Directory.Delete(target, true)

    /// #1133: a crash after Grace gives a decomposed name its composed spelling, but before capture records anything,
    /// leaves a name the next capture reads like any other. Nothing durable ever names the decomposed spelling.
    [<Test>]
    let ``a decomposed name is captured under its composed spelling after a crash between rename and capture`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            Assert.That(String.Equals(composedCafe, decomposedCafe, StringComparison.Ordinal), Is.False)
            let! configuration, before, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")

            Directory.CreateDirectory(Path.Combine(library, decomposedCafe)) |> ignore

            File.WriteAllText(Path.Combine(library, decomposedCafe + ".txt"), "saved with a decomposed name")
            let retained = readOperations configuration.GraceStatusFile before.RepositoryId

            throws<OperationCanceledException>(fun () -> LibrarySynchronization.composeNamesWith (fun _ -> raise (OperationCanceledException())) configuration)

            Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(retained))
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            Assert.That(
                libraryNames configuration,
                Is.EqualTo<string array>(
                    Array.sort
                        [|
                            "Library/item.bin"
                            $"Library/{composedCafe}"
                            $"Library/{composedCafe}.txt"
                        |]
                )
            )

            let captured =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)
                |> Array.map (fun operation -> operation.SourcePath, operation.Placement.Name)
                |> Array.sort

            Assert.That(
                captured,
                Is.EqualTo<(string * string) array>(
                    Array.sort
                        [|
                            $"Library/{composedCafe}", composedCafe
                            $"Library/{composedCafe}.txt", composedCafe + ".txt"
                        |]
                )
            )
        }

    /// #1133: an entry another program has open keeps its spelling, and capture stops with its path and a next step
    /// instead of recording it under a name no other copy will show. Once it's closed, capture renames and records it.
    [<TestCase(false); TestCase(true)>]
    let ``a decomposed name another program has open stops capture until it is closed`` inFolder =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")

            let entry, openPath =
                if inFolder then
                    let folder = Path.Combine(library, decomposedCafe)
                    Directory.CreateDirectory(folder) |> ignore
                    decomposedCafe, Path.Combine(folder, "cover.txt")
                else
                    decomposedCafe + ".txt", Path.Combine(library, decomposedCafe + ".txt")

            File.WriteAllText(openPath, "open in an editor")
            let retained = readOperations configuration.GraceStatusFile before.RepositoryId

            // Editors commonly share read and write, but not delete, which a rename needs.
            let held = new FileStream(openPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)

            try
                let failure =
                    Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(
                        Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore)
                    )

                Assert.That(failure.Path, Is.EqualTo(Some $"Library/{entry}"))
                Assert.That(failure.Message, Does.Contain("'cafe' + U+0301"))
                Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.composeBlockedNextStep))
                Assert.That(File.Exists(openPath), Is.True)
                Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(retained))
            finally
                held.Dispose()

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            let composedEntry = entry.Normalize(Text.NormalizationForm.FormC)
            Assert.That(libraryNames configuration, Does.Contain($"Library/{composedEntry}"))

            Assert.That(
                libraryNames configuration
                |> Array.exists (fun name -> name.Contains(decomposedCafe, StringComparison.Ordinal)),
                Is.False
            )
        }

    /// #1133: a message names each spelling so the two read differently, with every combining character written as a
    /// code point, including one outside the Basic Multilingual Plane.
    [<Test>]
    let ``spellOut writes combining characters as code points`` () =
        Assert.That(LibrarySynchronization.spellOut composedCafe, Is.EqualTo("'caf" + string (char 0x00E9) + "'"))
        Assert.That(LibrarySynchronization.spellOut (decomposedCafe + ".txt"), Is.EqualTo("'cafe' + U+0301 + '.txt'"))
        Assert.That(LibrarySynchronization.spellOut (string (char 0x212B) + ".txt"), Is.EqualTo("U+212B + '.txt'"))
        Assert.That(LibrarySynchronization.spellOut ("x" + Text.Rune(0x1D165).ToString()), Is.EqualTo("'x' + U+1D165"))

        Assert.That(LibrarySynchronization.spellOut (String([| char 0x1112; char 0x1161; char 0x11AB |])), Is.EqualTo("U+1112 + U+1161 + U+11AB"))

    /// #1133: the folder changes while Grace composes names. An entry removed after the listing is skipped, because there's
    /// nothing left to rename. A composed name that appears after the listing stops capture as two spellings of one
    /// name, not as a file another program has open.
    [<TestCase(false); TestCase(true)>]
    let ``composing names copes with entries that change after the listing`` composedAppears =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")

            let resume = "re" + string (char 0x0301) + "sume" + string (char 0x0301)

            for name in [ decomposedCafe; resume ] do
                File.WriteAllText(Path.Combine(library, name + ".txt"), name)

            // After the first rename, change whichever decomposed file is still waiting.
            let changeTheOther (renamed: string) =
                for name in [ decomposedCafe; resume ] do
                    let waiting = Path.Combine(library, name + ".txt")

                    if
                        File.Exists(waiting)
                        && not (String.Equals(Path.GetFileName(renamed), name.Normalize(Text.NormalizationForm.FormC) + ".txt", StringComparison.Ordinal))
                    then
                        if composedAppears then
                            File.WriteAllText(Path.Combine(library, name.Normalize(Text.NormalizationForm.FormC) + ".txt"), "made meanwhile")
                        else
                            File.Delete(waiting)

            if composedAppears then
                let failure =
                    Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(
                        Action(fun () -> LibrarySynchronization.composeNamesWith changeTheOther configuration)
                    )

                Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
                Assert.That(failure.Message, Does.Contain("two spellings of one name"))
            else
                LibrarySynchronization.composeNamesWith changeTheOther configuration
                let names = libraryNames configuration
                Assert.That(names, Has.Length.EqualTo(2), String.Join(", ", names))

                Assert.That(
                    names
                    |> Array.forall (fun name -> name.IsNormalized(Text.NormalizationForm.FormC)),
                    Is.True
                )
        }

    /// #1133: a name that turns decomposed after composing runs, but before capture reads the folder, isn't recorded under
    /// that spelling. The next capture composes it and records it once, under the composed path.
    [<Test>]
    let ``a save that turns decomposed after composing waits for the next capture`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let retained = readOperations configuration.GraceStatusFile before.RepositoryId

            let composeThenSave configuration =
                LibrarySynchronization.composeNamesWith ignore configuration
                File.WriteAllText(Path.Combine(library, decomposedCafe + ".txt"), "saved just after composing")

            let deferred = LibrarySynchronization.captureSavedAfter composeThenSave ignore configuration
            Assert.That(deferred.Captured, Is.False)
            // The run reads this to report catchingUp rather than current.
            Assert.That(deferred.LeftForNextCapture, Is.True)
            Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(retained))

            let next = LibrarySynchronization.captureSavedAfter (LibrarySynchronization.composeNamesWith ignore) ignore configuration
            Assert.That(next.Captured, Is.True)
            Assert.That(next.LeftForNextCapture, Is.False)

            let recorded =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)
                |> Array.map (fun operation -> operation.SourcePath)

            Assert.That(recorded, Is.EqualTo<string array>([| $"Library/{composedCafe}.txt" |]))
        }

    /// #1133 with #1039: an empty file stays untouched, so an empty decomposed file keeps its name and nothing is left for
    /// the next capture. Its name still counts, so an empty file beside the other spelling stops sync. Once it holds
    /// content, it's composed and captured like any other file.
    [<Test>]
    let ``an empty decomposed file keeps its name until it holds content`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let retained = readOperations configuration.GraceStatusFile before.RepositoryId
            let empty = Path.Combine(library, decomposedCafe + ".txt")
            let composed = Path.Combine(library, composedCafe + ".txt")
            File.WriteAllBytes(empty, [||])

            let untouched = LibrarySynchronization.captureSavedAfter (LibrarySynchronization.composeNamesWith ignore) ignore configuration
            Assert.That(untouched.Captured, Is.False)
            Assert.That(untouched.LeftForNextCapture, Is.False)
            Assert.That(libraryNames configuration, Does.Contain($"Library/{decomposedCafe}.txt"))
            Assert.That(libraryNames configuration, Does.Not.Contain($"Library/{composedCafe}.txt"))
            Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(retained))

            File.WriteAllText(composed, "the other spelling")

            let failure =
                Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
            Assert.That(File.Exists(empty), Is.True)
            Assert.That(File.ReadAllText(composed), Is.EqualTo("the other spelling"))

            File.Delete(composed)
            File.WriteAllText(empty, "now it holds content")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            Assert.That(File.ReadAllText(composed), Is.EqualTo("now it holds content"))
            Assert.That(libraryNames configuration, Does.Not.Contain($"Library/{decomposedCafe}.txt"))

            let recorded =
                readOperations configuration.GraceStatusFile before.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)
                |> Array.map (fun operation -> operation.SourcePath)

            Assert.That(recorded, Is.EqualTo<string array>([| $"Library/{composedCafe}.txt" |]))
        }

    /// #1133 with #1039: a file that becomes empty while earlier renames run keeps its name. Its size is read right
    /// before its rename, not from the listing.
    [<Test>]
    let ``a file that becomes empty before its rename keeps its name`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")

            let resume = "re" + string (char 0x0301) + "sume" + string (char 0x0301)

            for name in [ decomposedCafe; resume ] do
                File.WriteAllText(Path.Combine(library, name + ".txt"), name)

            // After the first rename, empty whichever decomposed file is still waiting.
            let emptied: string option ref = ref None

            let emptyTheOther (_: string) =
                for name in [ decomposedCafe; resume ] do
                    let waiting = Path.Combine(library, name + ".txt")

                    if emptied.Value.IsNone && File.Exists(waiting) then
                        File.WriteAllBytes(waiting, [||])
                        emptied.Value <- Some name

            LibrarySynchronization.composeNamesWith emptyTheOther configuration
            Assert.That(emptied.Value.IsSome, Is.True)
            let name = emptied.Value.Value
            let names = libraryNames configuration
            Assert.That(names, Does.Contain($"Library/{name}.txt"), String.Join(", ", names))

            Assert.That(names, Does.Not.Contain($"Library/{name.Normalize(Text.NormalizationForm.FormC)}.txt"), String.Join(", ", names))
        }

    /// #1133: an empty decomposed file that appears beside the composed spelling after composing ran is left for the next
    /// capture, so the run doesn't report current. The next capture stops on the two spellings.
    [<Test>]
    let ``an empty file beside the other spelling is left for the next capture`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let composed = Path.Combine(library, composedCafe + ".txt")
            let empty = Path.Combine(library, decomposedCafe + ".txt")
            File.WriteAllText(composed, "composed")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let composeThenEmpty configuration =
                LibrarySynchronization.composeNamesWith ignore configuration
                File.WriteAllBytes(empty, [||])

            let outcome = LibrarySynchronization.captureSavedAfter composeThenEmpty ignore configuration
            Assert.That(outcome.Captured, Is.False)
            Assert.That(outcome.LeftForNextCapture, Is.True)

            let failure =
                Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
            Assert.That(File.Exists(empty), Is.True)
            Assert.That(File.ReadAllText(composed), Is.EqualTo("composed"))
        }

    /// #1133: two empty files whose names both differ from their composed spelling, 'A' + U+030A and U+212B, are still two
    /// spellings of 'Å'. When the second appears after composing ran, capture leaves it for the next capture, which stops.
    [<Test>]
    let ``two empty spellings that are neither composed are left for the next capture`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let combining = Path.Combine(library, "A" + string (char 0x030A) + ".txt")
            let angstrom = Path.Combine(library, string (char 0x212B) + ".txt")
            File.WriteAllBytes(combining, [||])

            let composeThenEmpty configuration =
                LibrarySynchronization.composeNamesWith ignore configuration
                File.WriteAllBytes(angstrom, [||])

            let outcome = LibrarySynchronization.captureSavedAfter composeThenEmpty ignore configuration
            Assert.That(outcome.Captured, Is.False)
            Assert.That(outcome.LeftForNextCapture, Is.True)

            let failure =
                Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
            Assert.That(File.Exists(combining) && File.Exists(angstrom), Is.True)
        }

    /// #1164: a copy whose `Library/Archive/notes.txt` was deleted by another copy after this copy saved it. The save was
    /// captured at `savedAt`, before the delete arrived, and the delete kept the file. `saves` are the item's pending
    /// saves, oldest first, and the file holds the first one. With `arriving`, the copy's `Archive/other.txt` is being
    /// renamed onto `Archive/notes.txt`, and the pull stopped after preparing that rename and before writing it.
    let private keptSaveCopy (savedAt: string) (saves: string list) (arriving: bool) =
        task {
            let root, db = location ()
            let archive = Path.Combine(root, "Library", "Archive")
            Directory.CreateDirectory(archive) |> ignore
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.ObjectDirectory <- Path.Combine(root, ".grace", "objects")
            configuration.GraceStatusFile <- db
            do! initialize db
            let initial, template = prepared ()
            configuration.RepositoryId <- initial.RepositoryId
            enable db initial
            let accepted = template.Accepted.Value
            let bytes (text: string) = Text.Encoding.UTF8.GetBytes(text)

            /// Completes one incoming change, as a pull that applied it would.
            let apply (item: LibraryItemDto) changeKind path =
                let current = (readRepository db initial.RepositoryId).Value

                let operation =
                    incoming
                        current.AppliedCursor
                        path
                        path
                        None
                        EchoState.Clear
                        { accepted with OperationId = Guid.NewGuid(); ChangeKind = changeKind; Item = item }

                insertOperation db initial.RepositoryId operation
                complete db current operation

            let folder =
                { accepted.Item with
                    ItemId = Guid.NewGuid()
                    ItemKind = ItemKind.Directory
                    LastChangeCursor = "folder-created"
                    Namespace = Some { accepted.Item.Namespace.Value with Name = "Archive"; NamespaceVersion = Guid.NewGuid() }
                    Content = None
                    ContentRevision = None
                }

            let inFolder = { Kind = "item"; LibraryPath = None; ItemId = Some folder.ItemId }

            /// A file in Archive holding exactly these bytes.
            let file name (text: string) cursor =
                let content = LibraryFilesystem.content (bytes text)

                { accepted.Item with
                    ItemId = Guid.NewGuid()
                    LastChangeCursor = cursor
                    Namespace = Some { Parent = inFolder; Name = name; NamespaceVersion = Guid.NewGuid() }
                    Content =
                        Some
                            { accepted.Item.Content.Value with
                                ContentVersionId = Guid.NewGuid()
                                Blake3Hash = content.Blake3Hash
                                Sha256Hash = content.Sha256Hash
                                Size = content.Size
                            }
                    ContentRevision = Some cursor
                }

            let notes = file "notes.txt" "notes before the delete" "notes-created"
            let other = file "other.txt" "the arriving file" "other-created"
            apply folder ChangeKind.CreateDirectory "Library/Archive"
            apply notes ChangeKind.CreateFile "Library/Archive/notes.txt"
            apply other ChangeKind.CreateFile "Library/Archive/other.txt"

            let deleted =
                { notes with
                    LastChangeCursor = "notes-deleted"
                    Namespace = None
                    Tombstone =
                        Some
                            {
                                DeletedAt = getCurrentInstant ()
                                DeletedBy = "library-test"
                                DeleteCursor = "notes-deleted"
                                LastNamespace = notes.Namespace.Value
                                LastContentVersionId = notes.Content |> Option.map (fun content -> content.ContentVersionId)
                            }
                }

            apply deleted ChangeKind.Delete "Library/Archive/notes.txt"

            saves
            |> List.iteri (fun index text ->
                insertOperation
                    db
                    initial.RepositoryId
                    {
                        OperationId = Guid.NewGuid()
                        Work =
                            OperationWork.SavedFile(
                                { SourcePath = savedAt; Object = objectReference (bytes text); Base = SavedBase.MaterializedItem notes },
                                SavedFileProgress.Captured
                            )
                        CreatedAtTicks = 10L + int64 index
                    })

            let kept = Path.Combine(archive, "notes.txt")
            File.WriteAllBytes(kept, bytes saves.Head)
            File.WriteAllBytes(Path.Combine(archive, "other.txt"), bytes "the arriving file")

            if arriving then
                let items = readItems db initial.RepositoryId
                let stored id = items |> Array.find (fun item -> item.ItemId = id)
                let current = (readRepository db initial.RepositoryId).Value

                let renamed =
                    { other with
                        LastChangeCursor = "other-renamed"
                        Namespace = Some { other.Namespace.Value with Name = "notes.txt"; NamespaceVersion = Guid.NewGuid() }
                    }

                insertOperation
                    db
                    initial.RepositoryId
                    {
                        OperationId = Guid.NewGuid()
                        CreatedAtTicks = 100L
                        Work =
                            OperationWork.Incoming(
                                { accepted with OperationId = Guid.NewGuid(); ChangeKind = ChangeKind.Rename; Item = renamed },
                                "Library/Archive/other.txt",
                                Some(stored other.ItemId),
                                ApplicationProgress.Prepared
                                    {
                                        ExpectedCursor = current.AppliedCursor
                                        ExpectedAncestry = [| stored other.ItemId; stored folder.ItemId |]
                                        ExpectedTarget = LibraryOperation.targetObservation (LibraryFilesystem.fingerprint kept)
                                        SourcePath = "Library/Archive/other.txt"
                                        TargetPath = "Library/Archive/notes.txt"
                                        Echo = EchoState.Pending
                                    }
                            )
                    }

            return configuration
        }

    /// #1164: another copy deleted `notes.txt`, this copy saved it, and the save was captured and kept. Then another file
    /// is renamed onto `notes.txt`, and this copy's pull stops after preparing it and before writing it. Capture still
    /// finds the kept save, so it doesn't capture the save again as an edit of the arriving file, which would replace
    /// that file's bytes on every copy. With the save captured at `Drafts/notes.txt`, a folder rename has moved it since,
    /// and on main capture took it as an edit of the arriving file. With the save captured where it sits, main already
    /// found it by its path.
    /// Without an arriving file, the kept save is found where the folder rename moved it, as #1143 found it.
    [<TestCase("Library/Drafts/notes.txt", true); TestCase("Library/Archive/notes.txt", true); TestCase("Library/Drafts/notes.txt", false)>]
    let ``a kept save isn't captured again as an edit of a file arriving at its path`` (savedAt: string) (arriving: bool) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration = keptSaveCopy savedAt [ "saved on this copy" ] arriving
            let before = readOperations configuration.GraceStatusFile configuration.RepositoryId
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

            Assert.That(readOperations configuration.GraceStatusFile configuration.RepositoryId, Is.EqualTo<PendingOperation>(before))
        }

    /// #1164: only the latest save of a deleted file counts as kept. A file reverted to an earlier save's bytes is a new
    /// save, so capture records it.
    [<Test>]
    let ``a kept file reverted to an earlier save is captured`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration = keptSaveCopy "Library/Drafts/notes.txt" [ "first save"; "second save" ] false
            let before = readOperations configuration.GraceStatusFile configuration.RepositoryId
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let captured =
                readOperations configuration.GraceStatusFile configuration.RepositoryId
                |> Array.filter (fun operation -> not (before |> Array.exists (fun prior -> prior.OperationId = operation.OperationId)))
                |> Array.exactlyOne

            Assert.That(captured.SourcePath, Is.EqualTo("Library/Archive/notes.txt"))

            Assert.That(captured.SourceObject.Value.Content, Is.EqualTo((objectReference (Text.Encoding.UTF8.GetBytes("first save"))).Content))
        }

    /// #1151: a rename or move of a file finds this copy's accepted save of it by its item, even where a folder rename has
    /// moved the save away from the path it was captured at. The save still has to hold exactly the source bytes, be
    /// accepted with those bytes, and be unfinished. On main, a save captured at `Drafts/notes.txt` wasn't found once the
    /// file sat at `Archive/notes.txt`, and sync stopped on every run.
    [<Test>]
    let ``a moved file's accepted save is found by its item wherever it was captured`` () =
        let _, template = prepared ()
        let accepted = template.Accepted.Value
        let saved = Text.Encoding.UTF8.GetBytes("saved on B")
        let reference = objectReference saved
        let actual = Some(LibraryOperation.fingerprint reference.Content)

        let original = { accepted.Item with Namespace = Some { accepted.Item.Namespace.Value with Name = "notes.txt" } }

        let savedItem =
            { original with
                Content =
                    Some
                        { original.Content.Value with
                            ContentVersionId = Guid.NewGuid()
                            Blake3Hash = reference.Content.Blake3Hash
                            Sha256Hash = reference.Content.Sha256Hash
                            Size = reference.Content.Size
                        }
            }

        /// This copy's save of `original`, captured at `Drafts/notes.txt`, in the given progress.
        let save progress =
            {
                OperationId = template.OperationId
                CreatedAtTicks = 1L
                Work =
                    OperationWork.SavedFile(
                        { SourcePath = "Library/Drafts/notes.txt"; Object = reference; Base = SavedBase.MaterializedItem original },
                        progress
                    )
            }

        let checkpoint =
            {
                ExpectedCursor = "opaque-before"
                ExpectedAncestry = [| original |]
                ExpectedTarget = TargetObservation.Absent
                SourcePath = "Library/Drafts/notes.txt"
                TargetPath = "Library/Drafts/notes.txt"
                Echo = EchoState.Clear
            }

        let acceptedWith item application =
            SavedFileProgress.Accepted(
                "exact-submitted-request",
                { RequestHash = "hash"; Change = { accepted with ChangeKind = ChangeKind.UpdateContent; Item = item } },
                application
            )

        let acceptedSave = save (acceptedWith savedItem (ApplicationProgress.Prepared checkpoint))
        Assert.That(acceptedSave.SourcePath, Is.EqualTo("Library/Drafts/notes.txt"))

        Assert.Multiple(
            Action(fun () ->
                Assert.That(LibrarySynchronization.isAcceptedSaveOf original.ItemId actual acceptedSave, Is.True, "the accepted save, found by its item")
                Assert.That(LibrarySynchronization.isAcceptedSaveOf (Guid.NewGuid()) actual acceptedSave, Is.False, "another item")

                Assert.That(
                    LibrarySynchronization.isAcceptedSaveOf
                        original.ItemId
                        (Some(LibraryOperation.fingerprint (objectReference sampleBytes).Content))
                        acceptedSave,
                    Is.False,
                    "other bytes at the source"
                )

                Assert.That(LibrarySynchronization.isAcceptedSaveOf original.ItemId actual (save SavedFileProgress.Captured), Is.False, "not yet submitted")

                Assert.That(
                    LibrarySynchronization.isAcceptedSaveOf original.ItemId actual (save (SavedFileProgress.Uploaded "exact-submitted-request")),
                    Is.False,
                    "not yet accepted"
                )

                Assert.That(
                    LibrarySynchronization.isAcceptedSaveOf original.ItemId actual (save (acceptedWith original (ApplicationProgress.Prepared checkpoint))),
                    Is.False,
                    "accepted with other bytes"
                )

                Assert.That(
                    LibrarySynchronization.isAcceptedSaveOf original.ItemId actual (save (acceptedWith savedItem (ApplicationProgress.Completed checkpoint))),
                    Is.False,
                    "already applied"
                )

                let otherOperation =
                    SavedFileProgress.Accepted(
                        "exact-submitted-request",
                        {
                            RequestHash = "hash"
                            Change = { accepted with OperationId = Guid.NewGuid(); ChangeKind = ChangeKind.UpdateContent; Item = savedItem }
                        },
                        ApplicationProgress.Prepared checkpoint
                    )

                Assert.That(LibrarySynchronization.isAcceptedSaveOf original.ItemId actual (save otherOperation), Is.False, "accepted as another operation"))
        )

    /// #1133: a working copy opened through a junction at its root is refused before any rename, as publication refuses
    /// it, so composing names never renames through it.
    [<Test>]
    let ``composing names refuses a working-copy root that is a junction`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let realRoot = configuration.RootDirectory
            let decomposed = Path.Combine(realRoot, "Library", decomposedCafe + ".txt")
            File.WriteAllText(decomposed, "behind the junction")
            let link = Path.Combine(Path.GetTempPath(), $"grace-library-root-link-{Guid.NewGuid():N}")

            try
                Junction.create link realRoot
                configuration.RootDirectory <- link
                throws<InvalidOperationException>(fun () -> LibrarySynchronization.composeNamesWith ignore configuration)
                Assert.That(File.Exists(decomposed), Is.True)
                Assert.That(File.Exists(Path.Combine(realRoot, "Library", composedCafe + ".txt")), Is.False)
            finally
                configuration.RootDirectory <- realRoot

                // Removes only the junction; the working copy it points at stays.
                if
                    Directory.Exists(link)
                    && File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint)
                then
                    Directory.Delete(link)
        }

    /// #1133: two spellings of one name inside a decomposed folder stop sync before anything is renamed, so every path,
    /// the folder's included, is as the person left it.
    [<Test>]
    let ``two spellings inside a decomposed folder stop before anything is renamed`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()

            let resume = "re" + string (char 0x0301) + "sume" + string (char 0x0301)

            let folder = Path.Combine(configuration.RootDirectory, "Library", resume)
            Directory.CreateDirectory(folder) |> ignore
            File.WriteAllText(Path.Combine(folder, composedCafe + ".txt"), "composed")
            File.WriteAllText(Path.Combine(folder, decomposedCafe + ".txt"), "decomposed")
            let names = libraryNames configuration
            let retained = readOperations configuration.GraceStatusFile before.RepositoryId

            let failure =
                Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
            Assert.That(failure.Path, Is.EqualTo(Some $"Library/{resume}/{decomposedCafe}.txt"))
            Assert.That(libraryNames configuration, Is.EqualTo<string array>(names))
            Assert.That(readOperations configuration.GraceStatusFile before.RepositoryId, Is.EqualTo<PendingOperation>(retained))
        }

    /// #1133: a Library folder that has become a junction is refused before any rename, so composing names can't rename
    /// files outside the working copy.
    [<Test>]
    let ``composing names never renames through a junction`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let outside = outsideFolder ()
            let stranger = Path.Combine(outside, decomposedCafe + ".txt")
            File.WriteAllText(stranger, "not Grace's")
            Directory.Delete(library, true)

            try
                Junction.create library outside
                throws<InvalidOperationException>(fun () -> LibrarySynchronization.composeNamesWith ignore configuration)
                Assert.That(File.Exists(stranger), Is.True)

                Assert.That(Directory.GetFiles(outside) |> Array.map Path.GetFileName, Is.EqualTo<string array>([| decomposedCafe + ".txt" |]))
            finally
                removeJunction library outside
        }

    /// #1133: two spellings in one Library stop sync before a decomposed name in another Library is renamed, so a stop
    /// leaves every Library as the person left it.
    [<Test>]
    let ``two spellings in one Library stop before another Library is renamed`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            do! adopt ignore configuration (adding before [| "Second" |])
            let first = Path.Combine(configuration.RootDirectory, "Library", decomposedCafe + ".txt")
            File.WriteAllText(first, "in the first Library")
            let second = Path.Combine(configuration.RootDirectory, "Second")
            File.WriteAllText(Path.Combine(second, composedCafe + ".txt"), "composed")
            File.WriteAllText(Path.Combine(second, decomposedCafe + ".txt"), "decomposed")

            let failure =
                Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(Action(fun () -> LibrarySynchronization.captureSaved configuration |> ignore))

            Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
            Assert.That(File.Exists(first), Is.True)
            Assert.That(File.Exists(Path.Combine(configuration.RootDirectory, "Library", composedCafe + ".txt")), Is.False)
        }

    /// #1133: a junction that holds the composed name beside a decomposed folder still counts as a spelling of that name,
    /// so sync stops before renaming anything inside the folder. Grace never walks into or renames the junction.
    [<Test>]
    let ``a junction with the composed name stops sync before anything is renamed`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let outside = outsideFolder ()
            let folder = Path.Combine(library, decomposedCafe)
            Directory.CreateDirectory(folder) |> ignore
            let child = Path.Combine(folder, decomposedCafe + ".txt")
            File.WriteAllText(child, "inside the decomposed folder")
            let link = Path.Combine(library, composedCafe)

            try
                Junction.create link outside

                let failure =
                    Assert.Throws<LibrarySynchronization.LibrarySyncFailureException>(
                        Action(fun () -> LibrarySynchronization.composeNamesWith ignore configuration)
                    )

                Assert.That(failure.NextStep, Is.EqualTo(LibrarySynchronization.twoSpellingsNextStep))
                Assert.That(File.Exists(child), Is.True)
            finally
                removeJunction link outside
        }

    /// #1133: a Library that becomes a junction while Grace renames in another Library is refused right before its own
    /// rename, so composing names can't rename a file outside the working copy.
    [<Test>]
    let ``a Library that becomes a junction during renames elsewhere is refused`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, before, _ = renameCopy ()
            do! adopt ignore configuration (adding before [| "Second" |])
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let second = Path.Combine(configuration.RootDirectory, "Second")
            File.WriteAllText(Path.Combine(library, decomposedCafe + ".txt"), "in the first Library")
            File.WriteAllText(Path.Combine(second, decomposedCafe + ".txt"), "in the second Library")
            let outside = outsideFolder ()
            let stranger = Path.Combine(outside, decomposedCafe + ".txt")
            File.WriteAllText(stranger, "not Grace's")

            // After the rename in the first Library, swap the second Library for a junction to a folder outside.
            let swapSecond (renamed: string) =
                if
                    renamed.StartsWith(library, StringComparison.OrdinalIgnoreCase)
                    && not (File.GetAttributes(second).HasFlag(FileAttributes.ReparsePoint))
                then
                    Directory.Delete(second, true)
                    Junction.create second outside

            try
                throws<InvalidOperationException>(fun () -> LibrarySynchronization.composeNamesWith swapSecond configuration)
                Assert.That(File.Exists(stranger), Is.True)

                Assert.That(File.GetAttributes(second).HasFlag(FileAttributes.ReparsePoint), Is.True)
            finally
                removeJunction second outside
        }

    /// Reads a copy's own saves that haven't applied, oldest first.
    let private pendingSaves (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) =
        readOperations configuration.GraceStatusFile configuration.RepositoryId
        |> Array.filter (fun operation ->
            operation.Direction = "local"
            && not operation.Terminal
            && operation.SourceObject.IsSome)

    /// #1146: a second save of a file whose first save hasn't applied is based on that save, not on the materialized
    /// item both were made against. A crash right after the second save is recorded leaves the chain intact, and the
    /// next capture doesn't record it again. On main, the second save is based on the materialized item.
    [<Test>]
    let ``a save of a file with an unapplied save is based on that save`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, item = renameCopy ()
            let source = Path.Combine(configuration.RootDirectory, "Library/item.bin")
            File.WriteAllBytes(source, [| 1uy |])
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            File.WriteAllBytes(source, [| 2uy |])

            throws<OperationCanceledException>(fun () ->
                LibrarySynchronization.captureSavedWith (fun _ -> raise (OperationCanceledException())) configuration
                |> ignore)

            let saves = pendingSaves configuration
            Assert.That(saves.Length, Is.EqualTo(2))
            Assert.That(saves[0].MaterializedBase, Is.EqualTo(Some item))
            Assert.That(saves[0].PredecessorId, Is.EqualTo(None))
            Assert.That(saves[1].PredecessorId, Is.EqualTo(Some saves[0].OperationId))
            // The item still finds the save's file wherever a folder rename or a delete leaves it.
            Assert.That(saves[1].MaterializedBase, Is.EqualTo(Some item))
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
            Assert.That(pendingSaves configuration, Is.EqualTo<PendingOperation>(saves))
        }

    /// A synthetic file item at one content version, for the submit-after-acceptance tests.
    let private fileItem (itemId: Guid) name (bytes: byte array) revision =
        let content = LibraryFilesystem.content bytes

        {
            ItemId = itemId
            ItemKind = ItemKind.File
            LastChangeCursor = revision
            Namespace = Some { Parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }; Name = name; NamespaceVersion = Guid.NewGuid() }
            Content =
                Some
                    {
                        ContentVersionId = Guid.NewGuid()
                        Blake3Hash = content.Blake3Hash
                        Sha256Hash = content.Sha256Hash
                        Size = content.Size
                        CreatedAt = getCurrentInstant ()
                    }
            ContentRevision = Some revision
            Tombstone = None
        }

    /// A captured save of `Library/notes.txt` on the given base.
    let private savedNotes ticks bytes sourceBase =
        {
            OperationId = Guid.NewGuid()
            CreatedAtTicks = ticks
            Work = OperationWork.SavedFile({ SourcePath = "Library/notes.txt"; Object = objectReference bytes; Base = sourceBase }, SavedFileProgress.Captured)
        }

    /// Records Grace's acceptance of a captured save the way submit does: the request is frozen, the upload completes,
    /// and receive checks the receipt before storing it. The save isn't applied.
    let private acceptSave (item: LibraryItemDto) conflict (operation: PendingOperation) =
        let change: LibraryChangeDto =
            {
                OperationId = operation.OperationId
                ChangeKind = ChangeKind.UpdateContent
                AcceptedAt = getCurrentInstant ()
                AcceptedBy = "library-test"
                LibraryCatalogVersion = Guid.NewGuid()
                Item = item
                Conflict = conflict
            }

        let receipt: LibraryOperationReceiptDto =
            {
                OperationId = operation.OperationId
                RequestHash = "hash"
                Outcome = if conflict.IsSome then OutcomeKind.ConflictCopy else OutcomeKind.Accepted
                Change = Some change
                ReasonCode = None
                CurrentLibraryCatalog = None
            }

        operation
        |> LibraryOperation.freezeRequest "frozen-request"
        |> LibraryOperation.uploaded
        |> LibraryOperation.receive receipt

    /// A's update arrives between B's two saves. Only the later, deliberate edit belongs to A's item.
    [<TestCase("normal", "")>]
    [<TestCase("download", "")>]
    [<TestCase("normal", "new")>]
    [<TestCase("download", "new")>]
    [<TestCase("normal", "OLD")>]
    [<TestCase("interrupt", "new")>]
    [<TestCase("displace", "new")>]
    let ``second conflict save survives the next capture without editing the original`` (scenario: string, renamedParent: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, initial, template = renameCopy ()
            configuration.GraceDirectory <- Directory.CreateDirectory(Path.Combine(configuration.RootDirectory, ".grace")).FullName
            let db = configuration.GraceStatusFile
            let id = initial.RepositoryId
            let library = Path.Combine(configuration.RootDirectory, "Library")
            let mutable path = Path.Combine(library, "item.bin")
            let _, seed = prepared ()

            /// Materialize a synthetic namespace change without contacting the server.
            let place kind before after previous version =
                let state = (readRepository db id).Value
                let change = { seed.Accepted.Value with OperationId = Guid.NewGuid(); ChangeKind = kind; Item = version }
                let operation = incoming state.AppliedCursor before after previous EchoState.Pending change
                insertOperation db id operation
                complete db state operation

            let folder =
                { template with
                    ItemId = Guid.NewGuid()
                    ItemKind = ItemKind.Directory
                    Namespace = Some { template.Namespace.Value with Name = "old" }
                    Content = None
                    ContentRevision = None
                    LastChangeCursor = "folder"
                }

            let item =
                if renamedParent = "" then
                    template
                else
                    let parent = { Kind = "item"; LibraryPath = None; ItemId = Some folder.ItemId }

                    let child =
                        { template with
                            ItemId = Guid.NewGuid()
                            Namespace = Some { template.Namespace.Value with Parent = parent }
                            LastChangeCursor = "child"
                        }

                    Directory.CreateDirectory(Path.Combine(library, "old")) |> ignore
                    place ChangeKind.CreateDirectory "Library/old" "Library/old" None folder
                    path <- Path.Combine(library, "old", "item.bin")
                    File.WriteAllBytes(path, sampleBytes)
                    place seed.Accepted.Value.ChangeKind "Library/old/item.bin" "Library/old/item.bin" None child
                    child

            /// Capture the next local edit.
            let save (bytes: byte array) =
                File.WriteAllBytes(path, bytes)
                Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
                pendingSaves configuration |> Array.last

            let first = save [| 1uy |]
            let name = $"item.conflict-{first.OperationId:N}.bin"
            let copy = fileItem (Guid.NewGuid()) name [| 1uy |] "copy1"

            let conflict =
                Some
                    {
                        OriginalItemId = item.ItemId
                        BaseContentVersionId = Some item.Content.Value.ContentVersionId
                        BaseContentRevision = item.ContentRevision
                    }

            /// Store a synthetic server receipt.
            let accept operation version provenance =
                let accepted = acceptSave version provenance operation
                updateOperation db id operation accepted
                accepted.Accepted.Value

            let firstChange = accept first copy conflict
            let original = { fileItem item.ItemId "item.bin" [| 9uy |] "alice" with Namespace = item.Namespace }
            let versions = Map.ofList [ "alice", [| 9uy |]; "copy1", [| 1uy |]; "copy2", [| 2uy |] ]
            let editDuringApply = scenario = "download"
            let downloads = ResizeArray<string>()

            /// Simulate an editor writing during the conflict copy download.
            let download (version: LibraryItemDto) =
                downloads.Add(version.ContentRevision.Value)

                if editDuringApply && version.ContentRevision = Some "copy2" then
                    File.WriteAllBytes(path, [| 3uy |])

                Task.FromResult versions[version.ContentRevision.Value]

            /// Apply through the real local journal with both remote calls replaced.
            let applyWith afterPublication change =
                LibrarySynchronization.applyChangeUsing
                    (fun _ _ _ -> Task.FromResult())
                    download
                    afterPublication
                    System.Threading.CancellationToken.None
                    configuration
                    "synthetic"
                    (readRepository db id).Value
                    change

            let apply = applyWith ignore
            do! apply { firstChange with OperationId = Guid.NewGuid(); Item = original; Conflict = None }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>([| 9uy |]))
            let second = save [| 2uy |]
            Assert.That(LibrarySynchronization.editBase (readOperations db id) second, Is.EqualTo((Ok(Some copy): Result<LibraryItemDto option, Guid>)))
            do! apply firstChange

            if renamedParent <> "" then
                let moved =
                    { folder with
                        Namespace = Some { folder.Namespace.Value with Name = renamedParent; NamespaceVersion = Guid.NewGuid() }
                        LastChangeCursor = "moved"
                    }

                let temp = Path.Combine(library, "temp")
                Directory.Move(Path.Combine(library, "old"), temp)
                Directory.Move(temp, Path.Combine(library, renamedParent))
                place ChangeKind.Rename "Library/old" ("Library/" + renamedParent) (Some folder) moved
                path <- Path.Combine(library, renamedParent, "item.bin")

            let latest = fileItem copy.ItemId name [| 2uy |] "copy2"
            let change = accept second latest None
            let raced = scenario = "displace"
            let preservedName = Grace.Shared.Validation.Library.conflictName "Library/new" "item.bin" second.OperationId 0
            let preservedPath = Path.Combine(library, "new", preservedName)

            if scenario = "interrupt" then
                let cursor = (readRepository db id).Value.AppliedCursor

                /// Stop after the original is back on disk but before SQLite advances.
                let interrupt () =
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>([| 9uy |]))
                    Assert.That(File.ReadAllBytes(Path.Combine(library, name)), Is.EqualTo<byte array>([| 2uy |]))
                    raise (OperationCanceledException())

                try
                    do! applyWith interrupt change
                    Assert.Fail("Expected interruption before completion.")
                with :? OperationCanceledException ->
                    ()

                Assert.That((readRepository db id).Value.AppliedCursor, Is.EqualTo(cursor))
                Assert.That((pendingSaves configuration |> Array.exactlyOne).OperationId, Is.EqualTo(second.OperationId))
                do! apply change
                Assert.That(downloads, Is.EqualTo<string array>([| "alice"; "copy1"; "copy2"; "alice" |]))
            elif raced then
                let previous = LibraryFilesystem.beforeDisplace

                try
                    // Write only during restoration, after publishAtomic checks the original.
                    LibraryFilesystem.beforeDisplace <-
                        fun destination ->
                            if destination = path then
                                File.WriteAllBytes(destination, [| 4uy |])

                    do! apply change
                finally
                    LibraryFilesystem.beforeDisplace <- previous

                Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>([| 9uy |]))
                Assert.That(File.ReadAllBytes(preservedPath), Is.EqualTo<byte array>([| 4uy |]))
            else
                do! apply change

            Assert.That((readRepository db id).Value.AppliedCursor, Is.EqualTo(latest.LastChangeCursor))
            let items = readItems db id
            Assert.That(items |> Array.find (fun entry -> entry.ItemId = item.ItemId), Is.EqualTo(original))
            Assert.That(items |> Array.find (fun entry -> entry.ItemId = copy.ItemId), Is.EqualTo(latest))
            let captured = LibrarySynchronization.captureSaved configuration
            let pending = pendingSaves configuration

            if raced then
                let kept = Array.exactlyOne pending
                Assert.That(kept.SourcePath, Is.EqualTo("Library/new/" + preservedName))
                Assert.That(kept.SourceObject.Value.Content, Is.EqualTo((objectReference [| 4uy |]).Content))
                Assert.That(kept.MaterializedBase, Is.EqualTo(None))
            elif captured then
                let queued = Array.exactlyOne pending
                Assert.That(queued.MaterializedBase, Is.EqualTo(Some original))
                TestContext.WriteLine($"Queued edit of original with fingerprint {LibraryOperation.fingerprint queued.SourceObject.Value.Content}")
                TestContext.WriteLine($"B's second Save had fingerprint {LibraryOperation.fingerprint second.SourceObject.Value.Content}")

            Assert.That(captured, Is.EqualTo(editDuringApply || raced), "Only a later edit should be queued.")
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
            Assert.That(File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "Library", name)), Is.EqualTo<byte array>([| 2uy |]))

            if not editDuringApply then
                if not raced then
                    Assert.That(pending, Is.Empty)

                Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>([| 9uy |]))
                save [| 3uy |] |> ignore
            else
                Assert.That(downloads, Is.EqualTo<string array>([| "alice"; "copy1"; "copy2" |]))

            let third =
                pendingSaves configuration
                |> Array.filter (fun op -> op.SourcePath <> "Library/new/" + preservedName)
                |> Array.exactlyOne

            Assert.That(File.ReadAllBytes(path), Is.EqualTo<byte array>([| 3uy |]))
            Assert.That(third.SourceObject.Value.Content, Is.EqualTo((objectReference [| 3uy |]).Content))
            Assert.That(third.MaterializedBase, Is.EqualTo(Some original))
            Assert.That(third.PredecessorId, Is.EqualTo(None))
        }

    /// Checks that a request edits exactly the given item version.
    let private assertEdits (item: LibraryItemDto) (request: Grace.Shared.Parameters.Library.SubmitLibraryChangeParameters) =
        Assert.That(request.ChangeKind, Is.EqualTo(ChangeKind.UpdateContent))
        Assert.That(request.ItemId.Value, Is.EqualTo(item.ItemId))

        Assert.That(
            request.ContentPrecondition,
            Is.EqualTo(
                Some
                    {
                        ItemId = item.ItemId
                        ExpectedContentVersionId = item.Content.Value.ContentVersionId
                        ExpectedContentRevision = item.ContentRevision.Value
                    }
            )
        )

    /// #1146 option A: a save chained on a save is ready once this copy holds the predecessor's acceptance receipt,
    /// before the predecessor applies. It edits the exact item and version accepted, not the materialized item it was
    /// captured against. Before option A, it waited until the predecessor applied.
    [<Test>]
    let ``a save chained on a save submits once its predecessor is accepted, as an edit of the accepted version`` () =
        let itemId = Guid.NewGuid()
        let materialized = fileItem itemId "notes.txt" [| 0uy |] "opaque-v0"
        let first = savedNotes 1L [| 1uy |] (SavedBase.MaterializedItem materialized)
        let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingSave(first.OperationId, materialized))
        let acceptedVersion = fileItem itemId "notes.txt" [| 1uy |] "opaque-v1"
        let accepted = acceptSave acceptedVersion None first

        Assert.That(accepted.Terminal || accepted.Prepared, Is.False, "The predecessor is accepted but not applied.")

        let prior = LibrarySynchronization.editBase [| accepted; chained |] chained

        Assert.That(
            prior,
            Is.EqualTo((Ok(Some acceptedVersion): Result<LibraryItemDto option, Guid>)),
            "The chained save waits for its predecessor to apply although Grace has accepted it."
        )

        let request =
            LibrarySynchronization.changeRequest
                (Grace.Shared.Client.Configuration.GraceConfiguration())
                "chained-save"
                chained
                (Result.defaultValue None prior)
                (Some(Guid.NewGuid()))

        assertEdits acceptedVersion request

        Assert.That(request.ContentPrecondition.Value.ExpectedContentVersionId, Is.Not.EqualTo(materialized.Content.Value.ContentVersionId))

    /// #1146 option A: when Grace accepts the predecessor as a conflict copy, the chained save edits that conflict copy at
    /// its accepted version, not the item both saves were captured against.
    [<Test>]
    let ``a save chained on a save accepted as a conflict copy edits that conflict copy`` () =
        let itemId = Guid.NewGuid()
        let materialized = fileItem itemId "notes.txt" [| 0uy |] "opaque-v0"
        let first = savedNotes 1L [| 1uy |] (SavedBase.MaterializedItem materialized)
        let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingSave(first.OperationId, materialized))
        let copy = fileItem (Guid.NewGuid()) $"notes.conflict-{first.OperationId:N}.txt" [| 1uy |] "opaque-copy"

        let conflict =
            Some
                {
                    OriginalItemId = itemId
                    BaseContentVersionId = Some materialized.Content.Value.ContentVersionId
                    BaseContentRevision = materialized.ContentRevision
                }

        let accepted = acceptSave copy conflict first
        Assert.That(accepted.Receipt.Value.Outcome, Is.EqualTo(OutcomeKind.ConflictCopy))
        Assert.That(accepted.Terminal, Is.False)

        let prior = LibrarySynchronization.editBase [| accepted; chained |] chained

        Assert.That(prior, Is.EqualTo((Ok(Some copy): Result<LibraryItemDto option, Guid>)), "The chained save doesn't target the accepted conflict copy.")

        LibrarySynchronization.changeRequest
            (Grace.Shared.Client.Configuration.GraceConfiguration())
            "chained-save"
            chained
            (Result.defaultValue None prior)
            (Some(Guid.NewGuid()))
        |> assertEdits copy

    /// #1146 option A: a save chained on a save never submits while the predecessor has no acceptance receipt: captured,
    /// uploaded and waiting for its answer, rejected, or failing to submit in this pass.
    [<Test>]
    let ``a save chained on a save does not submit before its predecessor is accepted`` () =
        task {
            let itemId = Guid.NewGuid()
            let materialized = fileItem itemId "notes.txt" [| 0uy |] "opaque-v0"
            let first = savedNotes 1L [| 1uy |] (SavedBase.MaterializedItem materialized)
            let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingSave(first.OperationId, materialized))
            let waiting: Result<LibraryItemDto option, Guid> = Error first.OperationId

            let uploaded =
                first
                |> LibraryOperation.freezeRequest "frozen-request"
                |> LibraryOperation.uploaded

            let rejection: LibraryOperationReceiptDto =
                {
                    OperationId = first.OperationId
                    RequestHash = "hash"
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some RejectionReason.ContentChanged
                    CurrentLibraryCatalog = None
                }

            let rejected = LibraryOperation.receive rejection uploaded

            for predecessor in [ first; uploaded; rejected ] do
                Assert.That(LibrarySynchronization.editBase [| predecessor; chained |] chained, Is.EqualTo(waiting))

            let calls = ResizeArray<Guid>()

            let failing (operation: PendingOperation) =
                task {
                    calls.Add operation.OperationId
                    return raise (InvalidOperationException("The server is unavailable."))
                }

            let! failure =
                task {
                    try
                        let! _ = LibrarySynchronization.submitReady Threading.CancellationToken.None failing [| first; chained |]
                        return None
                    with ex ->
                        return Some ex
                }

            Assert.That(failure.IsSome, Is.True)
            Assert.That(calls, Is.EqualTo([ first.OperationId ]), "The chained save submitted before its predecessor was accepted.")
        }

    /// #1146 option A: one pass submits the first save, then, from the receipt that submit returned, the save chained on
    /// it, with no other call. The fake server below is the only server access the pass has, and it sees exactly one
    /// submit per save. Before option A, the chained save waited for a later pass, after the first save applied.
    [<Test>]
    let ``a save chained on a save submits in the same pass as its predecessor with no extra server call`` () =
        task {
            let itemId = Guid.NewGuid()
            let materialized = fileItem itemId "notes.txt" [| 0uy |] "opaque-v0"
            let first = savedNotes 1L [| 1uy |] (SavedBase.MaterializedItem materialized)
            let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingSave(first.OperationId, materialized))

            let versions =
                dict
                    [
                        first.OperationId, fileItem itemId "notes.txt" [| 1uy |] "opaque-v1"
                        chained.OperationId, fileItem itemId "notes.txt" [| 2uy |] "opaque-v2"
                    ]

            let calls = ResizeArray<Guid>()

            let server (operation: PendingOperation) =
                task {
                    calls.Add operation.OperationId
                    return acceptSave versions[operation.OperationId] None operation
                }

            let! submitted = LibrarySynchronization.submitReady Threading.CancellationToken.None server [| first; chained |]

            Assert.That(submitted, Is.True)

            Assert.That(
                calls,
                Is.EqualTo([ first.OperationId; chained.OperationId ]),
                "The chained save didn't submit in the pass that accepted its predecessor."
            )
        }

    /// #1146 option A: three saves of one file, each chained on the one before, submit in order, each exactly once, so
    /// each reaches the journal once. A later pass over what the first pass stored submits nothing again.
    [<Test>]
    let ``three chained saves submit once each, in order`` () =
        task {
            let itemId = Guid.NewGuid()
            let materialized = fileItem itemId "notes.txt" [| 0uy |] "opaque-v0"
            let first = savedNotes 1L [| 1uy |] (SavedBase.MaterializedItem materialized)
            let second = savedNotes 2L [| 2uy |] (SavedBase.PendingSave(first.OperationId, materialized))
            let third = savedNotes 3L [| 3uy |] (SavedBase.PendingSave(second.OperationId, materialized))
            let stored = Collections.Generic.Dictionary<Guid, PendingOperation>()
            let calls = ResizeArray<Guid>()

            let server (operation: PendingOperation) =
                task {
                    calls.Add operation.OperationId
                    let accepted = acceptSave (fileItem itemId "notes.txt" [| byte calls.Count |] $"opaque-v{calls.Count}") None operation
                    stored[operation.OperationId] <- accepted
                    return accepted
                }

            let! _ = LibrarySynchronization.submitReady Threading.CancellationToken.None server [| first; second; third |]

            Assert.That(calls, Is.EqualTo([ first.OperationId; second.OperationId; third.OperationId ]))

            Assert.That(
                LibrarySynchronization.editBase [| stored[first.OperationId]; stored[second.OperationId]; third |] third,
                Is.EqualTo((Ok(Some stored[second.OperationId].Accepted.Value.Item): Result<LibraryItemDto option, Guid>))
            )

            let! again =
                LibrarySynchronization.submitReady
                    Threading.CancellationToken.None
                    server
                    [|
                        stored[first.OperationId]
                        stored[second.OperationId]
                        stored[third.OperationId]
                    |]

            Assert.That(again, Is.False)
            Assert.That(calls.Count, Is.EqualTo(3))
        }

    /// #1146 option A leaves save-after-create as it was: a save chained on a create waits until the create applies, even
    /// once Grace has accepted the create, and then edits the item the create made.
    [<Test>]
    let ``a save chained on a create still waits until the create applies`` () =
        task {
            let placement = { Parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }; Name = "notes.txt" }
            let create = savedNotes 1L [| 1uy |] (SavedBase.NewFile placement)
            let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingCreate(create.OperationId, placement))
            let created = fileItem (Guid.NewGuid()) "notes.txt" [| 1uy |] "opaque-created"
            let calls = ResizeArray<Guid>()

            let server (operation: PendingOperation) =
                task {
                    calls.Add operation.OperationId
                    return acceptSave created None operation
                }

            let! _ = LibrarySynchronization.submitReady Threading.CancellationToken.None server [| create; chained |]
            Assert.That(calls, Is.EqualTo([ create.OperationId ]))

            let accepted = acceptSave created None create
            let waiting: Result<LibraryItemDto option, Guid> = Error create.OperationId
            Assert.That(LibrarySynchronization.editBase [| accepted; chained |] chained, Is.EqualTo(waiting))

            let applied =
                accepted
                |> LibraryOperation.prepare
                    {
                        ExpectedCursor = "opaque-before"
                        ExpectedAncestry = [||]
                        ExpectedTarget = TargetObservation.Absent
                        SourcePath = "Library/notes.txt"
                        TargetPath = "Library/notes.txt"
                        Echo = EchoState.Clear
                    }
                |> LibraryOperation.complete

            Assert.That(LibrarySynchronization.editBase [| applied; chained |] chained, Is.EqualTo((Ok(Some created): Result<LibraryItemDto option, Guid>)))
        }

    /// #1146: three saves of one file before any applies chain in order, each on the one before, for a synced file and
    /// for a new file whose create hasn't applied. The third waits for the second, not the first. On main, the third
    /// save of a synced file is based on the materialized item, and the third save of a new file on the create.
    [<TestCase("Library/item.bin"); TestCase("Library/new.bin")>]
    let ``three saves of one file chain in order`` (path: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            let source = Path.Combine(configuration.RootDirectory, path)

            for bytes in [ 1uy; 2uy; 3uy ] do
                File.WriteAllBytes(source, [| bytes |])
                Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            let saves = pendingSaves configuration
            Assert.That(saves.Length, Is.EqualTo(3))
            Assert.That(saves[0].PredecessorId, Is.EqualTo(None))
            Assert.That(saves[1].PredecessorId, Is.EqualTo(Some saves[0].OperationId))
            Assert.That(saves[2].PredecessorId, Is.EqualTo(Some saves[1].OperationId))
            Assert.That(LibrarySynchronization.editBase saves saves[2], Is.EqualTo((Error saves[1].OperationId: Result<LibraryItemDto option, Guid>)))
        }

    /// #1146: history pruning keeps a terminal save while a save chained on it is still pending, because the chained
    /// save's request is built from it. On main, only a pending create's successors keep it.
    [<Test>]
    let ``pruning keeps the save a chained save waits on`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, first = prepared ()
            enable db initial
            insertOperation db initial.RepositoryId first
            complete db initial first
            let item = first.Accepted.Value.Item

            let chained =
                {
                    OperationId = Guid.NewGuid()
                    CreatedAtTicks = 2L
                    Work =
                        OperationWork.SavedFile(
                            { SourcePath = first.SourcePath; Object = objectReference [| 2uy |]; Base = SavedBase.PendingSave(first.OperationId, item) },
                            SavedFileProgress.Captured
                        )
                }

            insertOperation db initial.RepositoryId chained

            // A later change moves the applied tip past the predecessor, so nothing else keeps it.
            let current = (readRepository db initial.RepositoryId).Value

            let laterChange =
                { first.Accepted.Value with
                    OperationId = Guid.NewGuid()
                    Item =
                        { item with
                            ItemId = Guid.NewGuid()
                            LastChangeCursor = "opaque-later"
                            Namespace = Some { item.Namespace.Value with Name = "other.bin" }
                        }
                }

            let later = { incoming current.AppliedCursor "Library/other.bin" "Library/other.bin" None EchoState.Clear laterChange with CreatedAtTicks = 3L }
            insertOperation db initial.RepositoryId later
            complete db current later
            pruneClassified db initial.RepositoryId 0

            Assert.That(
                readOperations db initial.RepositoryId
                |> Array.map (fun operation -> operation.OperationId),
                Is.EquivalentTo([| first.OperationId; chained.OperationId; later.OperationId |])
            )
        }

    /// #1145: Grace's answer to a save submitted after its upload's window passed, or after its upload session was
    /// cleaned up: a permanent preparedContentExpired receipt.
    let private expiredReceipt (operation: PendingOperation) : LibraryOperationReceiptDto =
        {
            OperationId = operation.OperationId
            RequestHash = "hash"
            Outcome = OutcomeKind.Rejected
            Change = None
            ReasonCode = Some RejectionReason.PreparedContentExpired
            CurrentLibraryCatalog = None
        }

    /// Count rows returned by SQLite, including reads whose results are discarded after validation.
    [<TestCase(false); TestCase(true)>]
    let ``submission reads follow capture order and refresh after replacement`` (expireFirst: bool) =
        task {
            let _, db = location ()
            do! initialize db
            let state, _ = prepared ()
            let repo = state.RepositoryId
            enable db state

            let saves =
                [|
                    for i in 1..4 do
                        let name = $"file{i}.txt"
                        let item = fileItem (Guid.NewGuid()) name [| 0uy |] "before"
                        let intent = { SourcePath = $"Library/{name}"; Object = objectReference [| byte i |]; Base = SavedBase.MaterializedItem item }
                        yield { OperationId = Guid.NewGuid(); CreatedAtTicks = int64 i; Work = OperationWork.SavedFile(intent, SavedFileProgress.Captured) }
                |]

            for save in Array.rev saves do
                insertOperation db repo save

            let reads = ResizeArray<Guid array>()
            let observe (rows: PendingOperation array) = reads.Add(rows |> Array.map _.OperationId)
            let calls = ResizeArray<Guid>()
            let replacement = Guid.NewGuid()
            let ids = saves |> Array.map _.OperationId

            let! submitted =
                withSubmissionOperationsObserved observe db repo (fun pending validate update ->
                    let reply (save: PendingOperation) =
                        task {
                            let rows = validate save
                            calls.Add save.OperationId

                            if expireFirst && calls.Count > 1 then
                                let original = rows |> Array.find (fun row -> row.OperationId = ids[0])
                                Assert.That(replacementOf original, Is.EqualTo(Some replacement))
                                Assert.That(rows.Length, Is.EqualTo 5)
                            else
                                Assert.That(rows, Is.Empty)

                            let frozen = LibraryOperation.freezeRequest "frozen-request" save
                            update save frozen
                            let uploaded = LibraryOperation.uploaded frozen
                            update frozen uploaded

                            if expireFirst && save.OperationId = ids[0] then
                                let rejected = LibraryOperation.receive (expiredReceipt uploaded) uploaded
                                update uploaded rejected
                                let noop _ _ = ()
                                return replaceExpiredSaveWith noop noop db repo rejected replacement
                            else
                                let i = int save.CreatedAtTicks

                                let item =
                                    match save.Work with
                                    | OperationWork.SavedFile({ Base = SavedBase.MaterializedItem item }, _) -> item
                                    | _ -> failwith "Expected an independent save."

                                let accepted = acceptSave (fileItem item.ItemId $"file{i}.txt" [| byte i |] "after") None save
                                update uploaded accepted
                                return accepted
                        }

                    LibrarySynchronization.submitReady Threading.CancellationToken.None reply pending)

            Assert.That(submitted, Is.True)
            let expected = if expireFirst then Array.insertAt 1 replacement ids else ids
            Assert.That(calls.ToArray(), Is.EqualTo expected)
            Assert.That(reads[0], Is.EqualTo ids)

            if expireFirst then
                Assert.That(reads |> Seq.map Array.length |> Seq.toArray, Is.EqualTo [| 4; 5; 5; 5; 5 |])
            else
                Assert.That(reads |> Seq.skip 1 |> Seq.toArray, Is.EqualTo [| for id in ids[..2] -> [| id |] |])

            let accepted = readOperations db repo |> Array.choose _.Accepted
            Assert.That(accepted |> Array.map _.OperationId, Is.EqualTo expected[expected.Length - 4 ..])
        }

    /// A normal transition committed by another connection makes the next validation reload the queue.
    [<Test>]
    let ``submission reads include another connection's committed progress`` () =
        task {
            let _, db = location ()
            do! initialize db
            let state, _ = prepared ()
            enable db state
            let capture tick = savedNotes tick [| 1uy |] (SavedBase.MaterializedItem(fileItem (Guid.NewGuid()) "notes.txt" [| 0uy |] "before"))
            let first, next = capture 1L, capture 2L
            let repo = state.RepositoryId
            insertOperation db repo first
            insertOperation db repo next

            do!
                withSubmissionOperations db repo (fun pending validate _ ->
                    task {
                        Assert.That(validate pending[0], Is.Empty)
                        let frozen = LibraryOperation.freezeRequest "frozen-request" first
                        updateOperation db repo first frozen
                        Assert.That(validate pending[1], Is.EqualTo [| frozen; next |])
                    })
        }

    /// Prepare committed before its reply was lost. Even a second lost reply must leave the original request replayable.
    [<Test>]
    let ``a lost Prepare before freeze recovers one Save after expiry and a lost receipt`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let root, db = location ()
            do! initialize db
            let initial, _ = prepared ()
            let repo = Guid.Parse "11111111-1111-1111-1111-111111111111"
            enable db { initial with RepositoryId = repo; Catalog = { initial.Catalog with RepositoryId = repo } }
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.RepositoryId <- repo
            configuration.ObjectDirectory <- root
            configuration.GraceStatusFile <- db
            let placement = { Parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }; Name = "notes.txt" }
            let save = { savedNotes 1L sampleBytes (SavedBase.NewFile placement) with OperationId = Guid.Parse "22222222-2222-2222-2222-222222222222" }
            File.WriteAllBytes(LibraryFilesystem.objectPath configuration save.SourceObject.Value, sampleBytes)
            insertOperation db repo save

            let read () =
                readOperations db repo
                |> Array.find (fun op -> op.OperationId = save.OperationId)

            let mutable replies = 0
            let mutable requests = []

            /// Only the specific expiry response permits submitting without an upload.
            let prepare (p: PrepareLibraryContentParameters) =
                Assert.That(p.OperationId, Is.EqualTo save.OperationId)
                replies <- replies + 1

                if replies = 1 then
                    raise (IOException "lost Prepare")

                let error = GraceError.Create "gone" "test"
                error.Properties["StatusCode"] <- "Gone"
                error.Properties["ReasonCode"] <- if replies = 2 then "other" else RejectionReason.PreparedContentExpired
                Task.FromResult(Error error)

            /// Check the server's known session identity and drop the first receipt.
            let submit (request: SubmitLibraryChangeParameters) =
                Assert.That(request.UploadSessionId.Value, Is.EqualTo(Guid.Parse "33cc4a90-bb3f-fc5a-9e8d-150b2e25fb2a"))
                Assert.That(request.OperationId, Is.EqualTo save.OperationId)
                requests <- serialize request :: requests

                if requests.Length = 1 then
                    raise (IOException "lost receipt")

                match Grace.Shared.Validation.Library.toChangeCommand repo request with
                | LibraryChangeCommand.CreateFile(_, hash, _, _, _) ->
                    Task.FromResult(Ok(GraceReturnValue.Create { expiredReceipt save with RequestHash = hash } "test"))
                | _ -> failwith "Expected CreateFile."

            let run () =
                LibrarySynchronization.submitLocalWith
                    (fun _ _ _ -> Task.FromResult())
                    prepare
                    submit
                    Grace.SDK.ManifestUpload.serverClient
                    configuration
                    (string replies)
                    (read ())
                |> fun work -> work.GetAwaiter().GetResult()

            throws<IOException>(run >> ignore)
            throws<InvalidOperationException>(run >> ignore)
            Assert.That(read (), Is.EqualTo save)
            throws<IOException>(run >> ignore)
            let frozen = (read ()).RequestJson.Value
            let retired = run ()

            let live =
                readOperations db repo
                |> Array.filter (fun op -> not op.Terminal)
                |> Array.exactlyOne

            Assert.That(requests, Is.EqualTo [ frozen; frozen ])
            Assert.That(replacementOf retired, Is.EqualTo(Some live.OperationId))
            Assert.That(live.SourceObject, Is.EqualTo save.SourceObject)
        }

    /// Stores a save's progress the way submit does before it hears back: its request frozen and its upload complete.
    let private storeUploaded (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) (save: PendingOperation) =
        let uploaded =
            save
            |> LibraryOperation.freezeRequest "frozen-request"
            |> LibraryOperation.uploaded

        updateOperation configuration.GraceStatusFile configuration.RepositoryId save uploaded
        uploaded

    /// The operations still live for one saved object: not terminal, and holding exactly that object.
    let private liveFor (configuration: Grace.Shared.Client.Configuration.GraceConfiguration) (saved: SavedObject) =
        readOperations configuration.GraceStatusFile configuration.RepositoryId
        |> Array.filter (fun operation -> not operation.Terminal && operation.SourceObject = Some saved)

    /// #1145 "Crash during the swap": a save of a new file is rejected as preparedContentExpired. The copy crashes after
    /// retiring it and before inserting its replacement, or after inserting the replacement and before the swap commits,
    /// or just after the swap commits. Each time, the save is still live exactly once, and after the next run's resubmit
    /// replays the same receipt, exactly one live operation carries the save: a new operation with the same intent and
    /// saved object, while the expired one keeps its request and receipt. The object is still there, and capture doesn't
    /// record the same bytes again. On main, the rejection raises and the save stays pending on every run.
    [<TestCase("after-retire"); TestCase("after-insert"); TestCase("after-commit")>]
    let ``a crash during an expired save's replacement leaves exactly one live operation for the save`` (crashPoint: string) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, _, _ = renameCopy ()
            File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "Library/new.bin"), [| 7uy; 8uy; 9uy |])
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)
            let save = pendingSaves configuration |> Array.exactlyOne
            let saved = save.SourceObject.Value
            let objectPath = LibraryFilesystem.objectPath configuration saved
            let uploaded = storeUploaded configuration save
            let crash _ _ = raise (IOException "The copy crashed.")
            let none _ _ = ()

            match crashPoint with
            | "after-retire" ->
                throws<IOException>(fun () ->
                    LibrarySynchronization.recordReceiptWith crash none configuration uploaded (expiredReceipt uploaded)
                    |> ignore)
            | "after-insert" ->
                throws<IOException>(fun () ->
                    LibrarySynchronization.recordReceiptWith none crash configuration uploaded (expiredReceipt uploaded)
                    |> ignore)
            | _ ->
                LibrarySynchronization.recordReceipt configuration uploaded (expiredReceipt uploaded)
                |> ignore

            let afterCrash = liveFor configuration saved
            Assert.That(afterCrash.Length, Is.EqualTo 1, "The crash left the save live exactly once.")
            Assert.That(File.Exists objectPath, Is.True, "The crash kept the saved object.")

            // The next run resubmits whatever is still live with its frozen request, and Grace replays its receipt.
            match afterCrash[0].Receipt with
            | Some _ when afterCrash[0].OperationId = save.OperationId ->
                LibrarySynchronization.recordReceipt configuration afterCrash[0] (expiredReceipt uploaded)
                |> ignore
            | _ -> ()

            let live = liveFor configuration saved |> Array.exactlyOne

            let retired =
                readOperations configuration.GraceStatusFile configuration.RepositoryId
                |> Array.find (fun operation -> operation.OperationId = save.OperationId)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(live.OperationId, Is.Not.EqualTo save.OperationId, "The save is carried by a new operation.")
                    Assert.That(live.CreatedAtTicks, Is.EqualTo save.CreatedAtTicks, "The replacement keeps the save's place.")

                    match live.Work, save.Work with
                    | OperationWork.SavedFile(replaced, progress), OperationWork.SavedFile(original, _) ->
                        Assert.That(replaced, Is.EqualTo original, "The replacement has the save's intent.")
                        Assert.That(progress, Is.EqualTo SavedFileProgress.Captured, "The replacement prepares its upload again.")
                    | _ -> Assert.Fail("The replacement isn't a saved file.")

                    Assert.That(retired.Terminal, Is.True, "The expired operation is retired.")
                    Assert.That(LibraryOperation.replacementOf retired, Is.EqualTo(Some live.OperationId))
                    Assert.That(retired.Receipt, Is.EqualTo(Some(expiredReceipt uploaded)), "The expired operation keeps its receipt.")
                    Assert.That(retired.RequestJson, Is.EqualTo(Some "frozen-request"), "The expired operation keeps its request.")
                    Assert.That(File.Exists objectPath, Is.True, "The saved object is still there.")
                    Assert.That(LibrarySynchronization.captureSaved configuration, Is.False, "Capture recorded the same bytes again."))
            )
        }

    /// #1145 "Chained save": a save of a new file chained on its create (SavedBase.PendingCreate) waits on the create's
    /// replacement after the create expires, not on the retired create, submits once the replacement applies, and edits
    /// the item the replacement created. Pruning keeps the retired create and its replacement while the chained save
    /// waits. On main, the chained save waits on the expired create forever.
    [<Test>]
    let ``a save chained on an expired create follows its replacement and submits once it applies`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, _ = prepared ()
            enable db initial
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.GraceStatusFile <- db
            configuration.RepositoryId <- initial.RepositoryId
            let placement = { Parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }; Name = "notes.txt" }
            let create = savedNotes 1L [| 1uy |] (SavedBase.NewFile placement)
            let chained = savedNotes 2L [| 2uy |] (SavedBase.PendingCreate(create.OperationId, placement))
            insertOperation db initial.RepositoryId create
            insertOperation db initial.RepositoryId chained
            let uploaded = storeUploaded configuration create

            let retired = LibrarySynchronization.recordReceipt configuration uploaded (expiredReceipt uploaded)
            let operations = readOperations db initial.RepositoryId

            let replacement = LibraryOperation.carrying operations create.OperationId |> Option.get

            Assert.That(replacement.OperationId, Is.Not.EqualTo create.OperationId)
            Assert.That(LibraryOperation.replacementOf retired, Is.EqualTo(Some replacement.OperationId))

            Assert.That(
                LibrarySynchronization.editBase operations chained,
                Is.EqualTo((Error replacement.OperationId: Result<LibraryItemDto option, Guid>)),
                "The chained save doesn't wait on the replacement create."
            )

            let calls = ResizeArray<Guid>()
            let created = fileItem (Guid.NewGuid()) "notes.txt" [| 1uy |] "opaque-created"

            let server (operation: PendingOperation) =
                task {
                    calls.Add operation.OperationId
                    return acceptSave created None operation
                }

            let! _ = LibrarySynchronization.submitReady Threading.CancellationToken.None server operations
            Assert.That(calls, Is.EqualTo([ replacement.OperationId ]), "Only the replacement submits while it hasn't applied.")

            // The replacement is accepted and applies.
            let accepted = acceptSave created None replacement
            updateOperation db initial.RepositoryId replacement accepted

            let preparedReplacement =
                accepted
                |> LibraryOperation.prepare
                    {
                        ExpectedCursor = initial.AppliedCursor
                        ExpectedAncestry = [||]
                        ExpectedTarget = TargetObservation.Absent
                        SourcePath = "Library/notes.txt"
                        TargetPath = "Library/notes.txt"
                        Echo = EchoState.Clear
                    }

            updateOperation db initial.RepositoryId accepted preparedReplacement
            complete db (readRepository db initial.RepositoryId).Value preparedReplacement

            // A later change moves the applied tip past the replacement, so only the chained save keeps it.
            let current = (readRepository db initial.RepositoryId).Value

            let laterChange =
                { accepted.Accepted.Value with
                    OperationId = Guid.NewGuid()
                    Item =
                        { created with
                            ItemId = Guid.NewGuid()
                            LastChangeCursor = "opaque-later"
                            Namespace = Some { created.Namespace.Value with Name = "other.bin" }
                        }
                }

            let later = { incoming current.AppliedCursor "Library/other.bin" "Library/other.bin" None EchoState.Clear laterChange with CreatedAtTicks = 3L }
            insertOperation db initial.RepositoryId later
            complete db current later
            pruneClassified db initial.RepositoryId 0
            let afterApply = readOperations db initial.RepositoryId

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(
                        afterApply |> Array.map (fun operation -> operation.OperationId),
                        Is.EquivalentTo(
                            [|
                                create.OperationId
                                replacement.OperationId
                                chained.OperationId
                                later.OperationId
                            |]
                        ),
                        "Pruning removed part of the chain the pending save waits on."
                    )

                    Assert.That(
                        LibrarySynchronization.editBase afterApply chained,
                        Is.EqualTo((Ok(Some created): Result<LibraryItemDto option, Guid>)),
                        "The chained save doesn't edit the item its predecessor's replacement created."
                    ))
            )

            calls.Clear()
            let! _ = LibrarySynchronization.submitReady Threading.CancellationToken.None server afterApply
            Assert.That(calls, Is.EqualTo([ chained.OperationId ]), "The chained save didn't submit once the replacement applied.")
        }

    /// #1145 "Prepare after cleanup": a save whose upload finished, but which crashed before recording it, prepares again
    /// after the window passed or cleanup ran, and Grace answers that the upload expired. Its frozen request goes in
    /// without an upload, Grace answers with the permanent preparedContentExpired receipt, and the save is replaced the
    /// same way. Before, a save had to be recorded as uploaded to take any rejection.
    [<Test>]
    let ``a save rejected as expired before its upload was recorded is replaced`` () =
        task {
            let _, db = location ()
            do! initialize db
            let initial, _ = prepared ()
            enable db initial
            let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
            configuration.GraceStatusFile <- db
            configuration.RepositoryId <- initial.RepositoryId
            let placement = { Parent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }; Name = "notes.txt" }
            let save = savedNotes 1L [| 1uy |] (SavedBase.NewFile placement)
            insertOperation db initial.RepositoryId save
            let frozen = LibraryOperation.freezeRequest "frozen-request" save
            updateOperation db initial.RepositoryId save frozen
            Assert.That(frozen.Uploaded, Is.False)

            let retired = LibrarySynchronization.recordReceiptAfterExpiredPrepare configuration frozen (expiredReceipt frozen)

            let live =
                readOperations db initial.RepositoryId
                |> Array.filter (fun operation -> not operation.Terminal)
                |> Array.exactlyOne

            Assert.That(LibraryOperation.replacementOf retired, Is.EqualTo(Some live.OperationId))
            Assert.That(live.SourceObject, Is.EqualTo save.SourceObject)

            let contentChanged = { expiredReceipt frozen with ReasonCode = Some RejectionReason.ContentChanged }

            throws<InvalidOperationException>(fun () -> LibraryOperation.receive contentChanged frozen |> ignore)
        }
