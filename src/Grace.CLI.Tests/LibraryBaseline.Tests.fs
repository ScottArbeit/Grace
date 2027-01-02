namespace Grace.CLI.Tests

open Grace.CLI.LibraryLocalState
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Library
open Microsoft.Data.Sqlite
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks

/// Checks baseline ancestry using path strings and in-memory directory entries only.
module LibraryBaselineParentTests =

    /// Uses the host's path syntax without looking up a drive or mounting a volume.
    let private driveRoot = if OperatingSystem.IsWindows() then @"Q:\" else "/"

    /// Both a direct Library and a nested one must reach the working root without walking past it.
    [<TestCase("")>]
    [<TestCase("copy")>]
    let ``baseline checks ordinary parents through the working root`` (copy: string) =
        let root = Path.Combine(driveRoot, copy)
        let parent = Path.Combine(root, "team")
        let directories = set [ root; parent ]
        let checkedPaths = ResizeArray<string>()

        /// Records which directories were checked for links.
        let attributes path =
            checkedPaths.Add(path)
            FileAttributes.Directory

        LibraryBaseline.requireParentsWith directories.Contains attributes root (Path.Combine(root, "Library"))
        Assert.That(checkedPaths, Has.Member(root))
        checkedPaths.Clear()
        LibraryBaseline.requireParentsWith directories.Contains attributes root (Path.Combine(parent, "Library"))
        Assert.That(checkedPaths, Has.Member(parent))
        Assert.That(checkedPaths, Has.Member(root))

    /// A file or junction blocks onboarding even when the next ancestor is the drive root.
    [<TestCase("")>]
    [<TestCase("copy")>]
    let ``baseline refuses files and links above a Library`` (copy: string) =
        let root = Path.Combine(driveRoot, copy)
        let parent = Path.Combine(root, "team")
        let library = Path.Combine(parent, "Library")

        /// Reports ordinary directories except for the specified file or directory link.
        let refuse obstruction kind =
            /// Supplies the attributes of the synthetic entry.
            let attributes path = if path = obstruction then kind else FileAttributes.Directory

            /// A regular file fails the directory check.
            let exists path = (attributes path).HasFlag(FileAttributes.Directory)

            Assert.Throws<InvalidOperationException>(Action(fun () -> LibraryBaseline.requireParentsWith exists attributes root library))
            |> ignore

        let link = FileAttributes.Directory ||| FileAttributes.ReparsePoint

        refuse parent FileAttributes.Normal
        refuse parent link
        refuse root link

/// Exercises the three synchronization parent walks with in-memory entries only.
module LibrarySynchronizationParentTests =

    /// A Library under an ordinary parent is usable. A file or junction in its place must stop the walk.
    let private checkParents (copy: string) check =
        let drive = if OperatingSystem.IsWindows() then @"Q:\" else "/"
        let root = Path.Combine(drive, copy)
        let configuration = GraceConfiguration(RootDirectory = root)
        let parent = Path.Combine(root, "team")
        let library = Path.Combine(parent, "Library")

        /// Only the synthetic working root, parent and Library exist.
        let run obstruction kind =
            let entries =
                Map
                    [
                        root, FileAttributes.Directory
                        parent, FileAttributes.Directory
                        library, FileAttributes.Directory
                    ]
                |> Map.add obstruction kind

            /// Models a regular file blocking the Library path.
            let fileExists path = Map.tryFind path entries = Some FileAttributes.Normal

            /// A directory link exists but must fail the subsequent attribute check.
            let directoryExists path = Map.containsKey path entries && not (fileExists path)

            check configuration library fileExists directoryExists (fun path -> entries[path])

        /// An obstructed path must cause the walk to refuse the operation.
        let refuse obstruction kind =
            Assert.Throws<InvalidOperationException>(Action(fun () -> run obstruction kind))
            |> ignore

        let link = FileAttributes.Directory ||| FileAttributes.ReparsePoint

        run parent FileAttributes.Directory
        refuse parent FileAttributes.Normal
        refuse parent link

        // The drive root itself must still be checked before the walk reaches its null parent.
        if root = drive then
            refuse root link

    /// Adoption checks the existing parents of a newly added Library.
    [<TestCase("")>]
    [<TestCase("copy")>]
    let ``Library adoption stops at the working root`` (copy: string) =
        checkParents copy (fun configuration _ fileExists directoryExists attributes ->
            LibrarySynchronization.requireOrdinaryAncestryWith fileExists directoryExists attributes configuration "team/Library")

    /// Rename checks the parents of the materialized source file.
    [<TestCase("")>]
    [<TestCase("copy")>]
    let ``Library rename stops at the working root`` (copy: string) =
        checkParents copy (fun configuration library _ directoryExists attributes ->
            LibrarySynchronization.requireRenameParentsWith directoryExists attributes configuration (Path.Combine(library, "before.bin")))

    /// Publication rechecks the parents of the incoming file.
    [<TestCase("")>]
    [<TestCase("copy")>]
    let ``Library publication stops at the working root`` (copy: string) =
        checkParents copy (fun configuration library _ directoryExists attributes ->
            LibrarySynchronization.requirePublicationParentsWith directoryExists attributes configuration (Path.Combine(library, "after.bin")))

/// Checks the pending queue after sync has recorded an older deletion from another copy.
module LibraryBaselinePendingTests =

    open Grace.CLI
    open Grace.CLI.LibraryOperation

    /// A waiting revision must not delay its sibling or replace the first create's captured bytes.
    [<Test>]
    let ``after a parent deletion sync submits sibling additions unchanged in capture order`` () =
        task {
            let root = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }
            let folder = { Parent = root; Name = "Drafts"; NamespaceVersion = Guid.NewGuid() }

            let prior: LibraryItemDto =
                {
                    ItemId = Guid.NewGuid()
                    ItemKind = ItemKind.Directory
                    LastChangeCursor = "before"
                    Namespace = Some folder
                    Content = None
                    ContentRevision = None
                    Tombstone = None
                }

            let parent = { Kind = "item"; LibraryPath = None; ItemId = Some prior.ItemId }
            let notes = { Parent = parent; Name = "notes.txt" }
            // Capture in reverse name order so a name sort would change the submission sequence.
            let other = { Parent = parent; Name = "appendix.txt" }

            /// Capture distinct synthetic objects without opening a working copy.
            let save ticks (placement: CreationPlacement) sourceBase (text: string) =
                let content = LibraryFilesystem.content (Encoding.UTF8.GetBytes(text))

                let saved =
                    { ObjectPath = $"object-{ticks}"; Content = { Size = content.Size; Sha256Hash = content.Sha256Hash; Blake3Hash = content.Blake3Hash } }

                let intent = { SourcePath = $"Library/Drafts/{placement.Name}"; Object = saved; Base = sourceBase }
                { OperationId = Guid.NewGuid(); CreatedAtTicks = ticks; Work = OperationWork.SavedFile(intent, SavedFileProgress.Captured) }

            let first = save 1L notes (SavedBase.NewFile notes) "draft"
            let revised = save 2L notes (SavedBase.PendingCreate(first.OperationId, notes)) "revision"
            let sibling = save 3L other (SavedBase.NewFile other) "other"

            let tombstone =
                { DeletedAt = getCurrentInstant (); DeletedBy = "another copy"; DeleteCursor = "after"; LastNamespace = folder; LastContentVersionId = None }

            let deletion: LibraryChangeDto =
                {
                    OperationId = Guid.NewGuid()
                    ChangeKind = ChangeKind.Delete
                    AcceptedAt = tombstone.DeletedAt
                    AcceptedBy = tombstone.DeletedBy
                    LibraryCatalogVersion = Guid.NewGuid()
                    Item = { prior with Namespace = None; Tombstone = Some tombstone; LastChangeCursor = tombstone.DeleteCursor }
                    Conflict = None
                }

            let checkpoint =
                {
                    ExpectedCursor = prior.LastChangeCursor
                    ExpectedAncestry = [||]
                    ExpectedTarget = TargetObservation.DirectoryPresent
                    SourcePath = "Library/Drafts"
                    TargetPath = "Library/Drafts"
                    Echo = EchoState.Clear
                }

            let received =
                {
                    OperationId = deletion.OperationId
                    CreatedAtTicks = 4L
                    Work = OperationWork.Incoming(deletion, checkpoint.SourcePath, Some prior, ApplicationProgress.Completed checkpoint)
                }

            let queue = [| first; revised; sibling; received |]
            let submitted = ResizeArray<Operation>()

            /// Observe selection only. No receipt has arrived for either create.
            let submit operation =
                submitted.Add(operation)
                Task.FromResult(operation)

            let! sent = LibrarySynchronization.submitReady CancellationToken.None submit queue
            Assert.That(sent, Is.True)
            // Compare the complete operations, including placement, saved object, base and progress.
            Assert.That(submitted.ToArray(), Is.EqualTo([| first; sibling |]))
            Assert.That(LibrarySynchronization.editBase queue revised, Is.EqualTo((Error first.OperationId: Result<LibraryItemDto option, Guid>)))
            Assert.That(LibraryConflictCopyMove.predecessorAt queue None "Library/Drafts/notes.txt", Is.EqualTo(Some revised))
            Assert.That(LibraryConflictCopyMove.predecessorAt queue None "Library/Drafts/appendix.txt", Is.EqualTo(Some sibling))
        }

/// Exercises production baseline orchestration against real SQLite and Windows filesystem effects.
/// Uses real SQLite and Windows publication plus controlled remote DTO responses. Keep its transaction interruptions
/// and partial-installation capture controls distinct from the actual hosted CLI scenario in
/// Grace.Server.Tests/LibrarySynchronization.Windows.Server.Tests.fs.
[<NonParallelizable; OwnTempDirectory>]
module LibraryBaselineTests =

    /// Retains only remote fixture inputs and observations; every invocation rereads production client state.
    type private Fixture =
        {
            Configuration: GraceConfiguration
            Pages: LibraryBootstrapPageDto array
            Bytes: byte array
            Remote: LibraryBaseline.Remote
            Catalog: LibraryCatalogDto ref
            Expired: bool ref
            Starts: int ref
            Reads: int ref
        }

    /// Builds unordered immutable pages including a tombstone whose historical parent does not exist.
    let private fixture () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Requires the selected Windows filesystem behavior.")

            let root = Path.Combine(Path.GetTempPath(), $"grace-baseline-{Guid.NewGuid():N}")
            let grace = Directory.CreateDirectory(Path.Combine(root, ".grace"))
            let configuration = GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.ObjectDirectory <- Path.Combine(grace.FullName, "objects")
            configuration.GraceDirectory <- grace.FullName
            configuration.GraceStatusFile <- Path.Combine(grace.FullName, "grace-local.db")
            configuration.RepositoryId <- Guid.NewGuid()
            do! initialize configuration.GraceStatusFile

            let catalog =
                {
                    RepositoryId = configuration.RepositoryId
                    Version = Guid.NewGuid()
                    Libraries = [| "Library" |]
                    CreatedAt = getCurrentInstant ()
                    CreatedBy = "test"
                    PreviousVersion = None
                }

            let rootParent = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }

            /// Makes a live directory selected by the immutable fixture baseline.
            let directory parent name =
                {
                    ItemId = Guid.NewGuid()
                    ItemKind = ItemKind.Directory
                    LastChangeCursor = "older-directory-cursor"
                    Namespace = Some { Parent = parent; Name = name; NamespaceVersion = Guid.NewGuid() }
                    Content = None
                    ContentRevision = None
                    Tombstone = None
                }

            let first = directory rootParent "one"
            let second = directory { Kind = "item"; LibraryPath = None; ItemId = Some first.ItemId } "two"
            let bytes = [| 0uy; 127uy; 255uy; 42uy |]
            let content = LibraryFilesystem.content bytes

            let file =
                {
                    ItemId = Guid.NewGuid()
                    ItemKind = ItemKind.File
                    LastChangeCursor = "selected-file-cursor"
                    Namespace =
                        Some
                            {
                                Parent = { Kind = "item"; LibraryPath = None; ItemId = Some second.ItemId }
                                Name = "selected.bin"
                                NamespaceVersion = Guid.NewGuid()
                            }
                    Content =
                        Some
                            {
                                ContentVersionId = Guid.NewGuid()
                                Blake3Hash = content.Blake3Hash
                                Sha256Hash = content.Sha256Hash
                                Size = content.Size
                                CreatedAt = getCurrentInstant ()
                            }
                    ContentRevision = Some "selected-file-revision"
                    Tombstone = None
                }

            let dead =
                { file with
                    ItemId = Guid.NewGuid()
                    Namespace = None
                    Content = None
                    ContentRevision = None
                    Tombstone =
                        Some
                            {
                                DeletedAt = getCurrentInstant ()
                                DeletedBy = "test"
                                DeleteCursor = "old-delete"
                                LastNamespace =
                                    { file.Namespace.Value with
                                        Parent = { Kind = "item"; LibraryPath = None; ItemId = Some(Guid.NewGuid()) }
                                        Name = "gone.bin"
                                    }
                                LastContentVersionId = file.Content |> Option.map (fun value -> value.ContentVersionId)
                            }
                }

            let selected =
                {
                    BootstrapId = Guid.NewGuid()
                    BoundaryCursor = "selected-boundary"
                    LibraryCatalog = catalog
                    Items = [| file; dead |]
                    NextPageToken = Some "second"
                }

            let pages =
                [|
                    selected
                    { selected with Items = [| second |]; NextPageToken = Some "third" }
                    { selected with Items = [| first |]; NextPageToken = None }
                |]

            let currentCatalog = ref catalog
            let expired = ref false
            let starts = ref 0
            let reads = ref 0

            let remote: LibraryBaseline.Remote =
                {
                    Catalog = fun () -> Task.FromResult(currentCatalog.Value)
                    Start =
                        fun () ->
                            starts.Value <- starts.Value + 1
                            Task.FromResult pages[0]
                    Continue =
                        fun id token ->
                            Assert.That(id, Is.EqualTo(selected.BootstrapId))

                            if expired.Value then
                                expired.Value <- false
                                Task.FromResult None
                            else
                                Task.FromResult(Some pages[if token = "second" then 1 else 2])
                    Read =
                        fun item ->
                            Assert.That(item.ContentRevision, Is.EqualTo(file.ContentRevision))
                            reads.Value <- reads.Value + 1
                            Task.FromResult bytes
                }

            return
                {
                    Configuration = configuration
                    Pages = pages
                    Bytes = bytes
                    Remote = remote
                    Catalog = currentCatalog
                    Expired = expired
                    Starts = starts
                    Reads = reads
                }
        }

    /// Reads the persisted selection after the previous invocation has unwound.
    let private state fixture =
        readRepository fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId
        |> Option.get

    /// Reads persisted work independently of the previous installer invocation.
    let private operations fixture = readOperations fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId

    /// Points at the selected nonempty file below two parent directories.
    let private target fixture = Path.Combine(fixture.Configuration.RootDirectory, "Library", "one", "two", "selected.bin")

    /// Runs production restart with optional interruption immediately around its effect boundaries.
    let private resume observe fixture = LibraryBaseline.resumeWith observe fixture.Remote fixture.Configuration CancellationToken.None

    /// Requires a real stopped invocation instead of accepting an accidentally successful failure scenario.
    let private fails (operation: Task) =
        task {
            let mutable failed = false

            try
                do! operation
            with :? InvalidOperationException ->
                failed <- true

            Assert.That(failed, Is.True, "The affected operation must stop.")
        }

    /// Counts bootstrap and catalog calls separately from reads, each of which needs a grant and a download.
    [<TestCase(1000, 0, false)>]
    [<TestCase(3, 1, false)>]
    [<TestCase(3, 1, true)>]
    [<TestCase(3, 3, false)>]
    [<TestCase(3, 3, true)>]
    let ``first sync checks the catalog once per file and before completion`` count changeAfter moved =
        task {
            let! fixture = fixture ()
            let page = fixture.Pages[0]
            let template = page.Items[0]
            let root = { Kind = "root"; LibraryPath = Some "Library"; ItemId = None }

            /// Give each path distinct bytes so swapped downloads cannot pass the comparison.
            let selected =
                Array.init count (fun index ->
                    let name = $"file-{index}.bin"
                    let bytes = Encoding.UTF8.GetBytes(name)
                    let content = LibraryFilesystem.content bytes

                    let item =
                        { template with
                            ItemId = Guid.NewGuid()
                            Namespace = Some { Parent = root; Name = name; NamespaceVersion = Guid.NewGuid() }
                            ContentRevision = Some name
                            Content =
                                Some
                                    { template.Content.Value with
                                        ContentVersionId = Guid.NewGuid()
                                        Size = content.Size
                                        Blake3Hash = content.Blake3Hash
                                        Sha256Hash = content.Sha256Hash
                                    }
                        }

                    item, bytes)

            let pages = selected |> Array.map fst |> Array.chunkBySize 100
            let mutable requests = 0
            let mutable reads = 0
            let mutable installed = 0

            /// Serve immutable pages using the next page index as the continuation token.
            let serve index =
                requests <- requests + 1
                { page with Items = pages[index]; NextPageToken = if index + 1 < pages.Length then Some(string (index + 1)) else None }

            let remote: LibraryBaseline.Remote =
                {
                    Start = fun () -> Task.FromResult(serve 0)
                    Continue = fun _ token -> Task.FromResult(Some(serve (int token)))
                    Catalog =
                        fun () ->
                            requests <- requests + 1
                            Task.FromResult fixture.Catalog.Value
                    Read =
                        fun item ->
                            reads <- reads + 1
                            Task.FromResult(Encoding.UTF8.GetBytes(item.ContentRevision.Value))
                }

            /// Change only the in-memory catalog after the chosen publication.
            let observe point =
                if point = "publish" then
                    installed <- installed + 1

                    if installed = changeAfter then
                        fixture.Catalog.Value <- { page.LibraryCatalog with Version = Guid.NewGuid(); Libraries = if moved then [| "Elsewhere" |] else [||] }

            do! LibraryBaseline.startWith ignore remote fixture.Configuration
            let run = resume observe { fixture with Remote = remote }
            let directory = Path.Combine(fixture.Configuration.RootDirectory, "Library")

            if changeAfter > 0 then
                do! fails run
                Assert.That(installed, Is.EqualTo(changeAfter))
                Assert.That(Directory.GetFiles(directory).Length, Is.EqualTo(changeAfter))
                Assert.That((state fixture).AppliedCursor, Is.Empty)
                Assert.That((state fixture).Baseline.Value.Applied, Is.False)
            else
                do! run
                Assert.That((state fixture).AppliedCursor, Is.EqualTo(page.BoundaryCursor))
                Assert.That(Directory.GetFiles(directory).Length, Is.EqualTo(count))

                for item, bytes in selected do
                    Assert.That(File.ReadAllBytes(Path.Combine(directory, item.Namespace.Value.Name)), Is.EqualTo(box bytes))

                Assert.That(reads, Is.EqualTo(count))
                Assert.That(requests + 2 * reads, Is.EqualTo(3030))
        }

    /// Verifies no acquired metadata masquerades as materialized state or an applied cursor.
    [<Test>]
    let ``received unordered pages remain unapplied until exact selected content and all parents are installed`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            Assert.That((state fixture).AppliedCursor, Is.Empty)
            Assert.That(readItems fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId, Is.Empty)

            Assert.That(
                operations fixture
                |> Array.forall (fun op -> op.Accepted.IsNone && op.BaselineItem.IsSome),
                Is.True
            )

            let! status = LibrarySynchronization.status fixture.Configuration
            Assert.That(status.State, Is.EqualTo("acquiringBaseline"))
            Assert.That(status.AppliedCursor, Is.EqualTo(None))
            do! resume ignore fixture
            Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))
            Assert.That((state fixture).AppliedCursor, Is.EqualTo("selected-boundary"))

            Assert.That(
                readItems fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId
                |> Array.length,
                Is.EqualTo(3)
            )

            Assert.That(
                Directory.GetFiles(Path.Combine(fixture.Configuration.RootDirectory, "Library"), "*", SearchOption.AllDirectories).Length,
                Is.EqualTo(1)
            )

            Assert.That(fixture.Reads.Value, Is.EqualTo(1))

            let tombstone =
                operations fixture
                |> Array.find (fun operation -> operation.BaselineItem.Value.Tombstone.IsSome)

            Assert.That(tombstone.Terminal, Is.True)
            Assert.That(tombstone.Prepared, Is.False)
            Assert.That(Grace.CLI.LibraryOperation.checkpoint tombstone, Is.EqualTo(None))
        }

    /// Reopens real SQLite after each interrupted stage and checks completion never rewrites published bytes.
    [<TestCase("page", 1)>]
    [<TestCase("page", 2)>]
    [<TestCase("prepare", 1)>]
    [<TestCase("prepare", 3)>]
    [<TestCase("beforePublish", 1)>]
    [<TestCase("publish", 1)>]
    [<TestCase("publish", 2)>]
    [<TestCase("publish", 3)>]
    [<TestCase("item", 1)>]
    [<TestCase("item", 4)>]
    [<TestCase("beforeBoundary", 1)>]
    [<TestCase("boundary", 1)>]
    let ``interrupted installation reuses prepared publication and never advances an individual item cursor`` point occurrence =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let mutable seen = 0

            /// Interrupts one selected production effect boundary.
            let observe value =
                if value = point then
                    seen <- seen + 1

                    if seen = occurrence then
                        invalidOp "Interrupted"

            do! fails (resume observe fixture)
            Assert.That(seen, Is.EqualTo(occurrence))

            if point <> "boundary" then
                Assert.That((state fixture).AppliedCursor, Is.Empty)

            let stamp =
                if File.Exists(target fixture) then
                    Some(File.GetLastWriteTimeUtc(target fixture))
                else
                    None

            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.False)
            do! resume ignore fixture

            stamp
            |> Option.iter (fun stamp -> Assert.That(File.GetLastWriteTimeUtc(target fixture), Is.EqualTo(stamp)))

            let stamp = File.GetLastWriteTimeUtc(target fixture)
            do! resume ignore fixture
            Assert.That(File.GetLastWriteTimeUtc(target fixture), Is.EqualTo(stamp))
            Assert.That(fixture.Reads.Value, Is.EqualTo(1))

            Assert.That(operations fixture |> Array.forall (fun op -> op.Terminal && op.Accepted.IsNone), Is.True)
        }

    /// Distinguishes expiry while pages are incomplete from expiry after the exact selected metadata is durable.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``only incomplete token expiry restarts acquisition before effects`` completeMetadata =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration

            if completeMetadata then
                let mutable pages = 0

                do!
                    fails (
                        resume
                            (fun point ->
                                if point = "page" then
                                    pages <- pages + 1

                                    if pages = 2 then
                                        invalidOp "Interrupted")
                            fixture
                    )

                Assert.That((state fixture).Baseline.Value.MetadataComplete, Is.True)

            fixture.Expired.Value <- true
            do! resume ignore fixture
            Assert.That(fixture.Starts.Value, Is.EqualTo(if completeMetadata then 1 else 2))
            Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))
        }

    /// Changes selected physical or catalog inputs at the last checked point and verifies repeated restart preserves them.
    [<TestCase("zero")>]
    [<TestCase("ordinary")>]
    [<TestCase("catalog")>]
    [<TestCase("published")>]
    [<TestCase("completed")>]
    [<TestCase("parent")>]
    [<TestCase("directoryChild")>]
    let ``local obstructions and catalog changes retain unapplied baseline work`` obstruction =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let mutable changed = false

            /// Interleaves a local or catalog change immediately before the affected production decision.
            let observe point =
                if not changed then
                    if
                        point = "beforePublish"
                        && Directory.Exists(Path.GetDirectoryName(target fixture))
                        && not (File.Exists(target fixture))
                        && (obstruction = "zero" || obstruction = "ordinary" || obstruction = "catalog")
                    then
                        changed <- true

                        match obstruction with
                        | "zero" -> File.WriteAllBytes(target fixture, [||])
                        | "ordinary" -> File.WriteAllBytes(target fixture, [| 99uy |])
                        | _ -> fixture.Catalog.Value <- { fixture.Catalog.Value with Version = Guid.NewGuid(); Libraries = [| "Moved" |] }
                    elif point = "publish" && obstruction = "published" && File.Exists(target fixture) then
                        changed <- true
                        fixture.Catalog.Value <- { fixture.Catalog.Value with Version = Guid.NewGuid(); Libraries = [| "Moved" |] }
                        invalidOp "Interrupted after file publication"
                    elif point = "beforeBoundary" && obstruction = "completed" then
                        changed <- true
                        File.WriteAllBytes(target fixture, [| 98uy |])
                    elif
                        point = "prepare"
                        && obstruction = "parent"
                        && Directory.Exists(Path.Combine(fixture.Configuration.RootDirectory, "Library", "one"))
                    then
                        changed <- true
                        let path = Path.Combine(fixture.Configuration.RootDirectory, "Library", "one")
                        Directory.Delete(path)
                        File.WriteAllBytes(path, [| 97uy |])
                    elif point = "publish" && obstruction = "directoryChild" then
                        changed <- true
                        File.WriteAllBytes(Path.Combine(fixture.Configuration.RootDirectory, "Library", "one", "local.bin"), [| 96uy |])
                        invalidOp "Interrupted after directory publication"

            do! fails (resume observe fixture)
            Assert.That(changed, Is.True)
            Assert.That((state fixture).AppliedCursor, Is.Empty)
            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.False)
            do! fails (resume ignore fixture)
            Assert.That((state fixture).AppliedCursor, Is.Empty)

            Assert.That(operations fixture |> Array.exists (fun op -> op.Direction = "local"), Is.False)

            if obstruction = "catalog" then
                Assert.That(File.Exists(target fixture), Is.False)

            if obstruction = "published" then
                Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))

                let file =
                    operations fixture
                    |> Array.find (fun op -> op.BaselineItem = Some fixture.Pages[0].Items[0])

                Assert.That(file.Terminal, Is.False)

            if obstruction = "zero" then
                Assert.That(FileInfo(target fixture).Length, Is.EqualTo(0L))

            if obstruction = "ordinary" then
                Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box [| 99uy |]))

            if obstruction = "completed" then
                Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box [| 98uy |]))
        }

    /// Changes one saved Library row as another process would, after a file is downloaded and before it is published. The
    /// unprepared case damages the file's row earlier, while its parent folder is being installed, because preparing the
    /// file rewrites that row. Damage to a row the file doesn't use may be noticed later, but always before the boundary
    /// is saved.
    [<TestCase("missingParent", true)>]
    [<TestCase("missingOperation", true)>]
    [<TestCase("damagedOperation", true)>]
    [<TestCase("unpreparedDamagedOperation", true)>]
    [<TestCase("otherDamagedOperation", false)>]
    let ``saved rows changed during installation stop the baseline before its boundary`` change beforePublication =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let mutable changed = 0

            /// Changes the selected row once, at the point its case describes.
            let observe point =
                if
                    changed = 0
                    && point = "beforePublish"
                    && (change = "unpreparedDamagedOperation"
                        || Directory.Exists(Path.GetDirectoryName(target fixture)))
                then
                    let named name =
                        operations fixture
                        |> Array.find (fun operation ->
                            operation.BaselineItem.Value.Namespace
                            |> Option.exists (fun value -> value.Name = name))

                    let sql, id =
                        match change with
                        | "missingParent" -> "DELETE FROM library_items WHERE item_id=$id;", (named "two").BaselineItem.Value.ItemId
                        | "missingOperation" -> "DELETE FROM library_operations WHERE operation_id=$id;", (named "selected.bin").OperationId
                        | "damagedOperation"
                        | "unpreparedDamagedOperation" ->
                            "UPDATE library_operations SET created_at_ticks=created_at_ticks+1 WHERE operation_id=$id;", (named "selected.bin").OperationId
                        | _ -> "UPDATE library_operations SET created_at_ticks=created_at_ticks+1 WHERE operation_id=$id;", (named "one").OperationId

                    use connection = openConnection fixture.Configuration.GraceStatusFile
                    use command = connection.CreateCommand()
                    command.CommandText <- sql

                    command.Parameters.AddWithValue("$id", id.ToString("D")) |> ignore

                    changed <- command.ExecuteNonQuery()

            let mutable stopped = false

            try
                do! resume observe fixture
            with _ ->
                stopped <- true

            Assert.That(changed, Is.EqualTo(1))
            Assert.That(stopped, Is.True, "The baseline must stop when its saved rows change.")
            Assert.That((state fixture).AppliedCursor, Is.Empty)

            if beforePublication then
                Assert.That(File.Exists(target fixture), Is.False)
        }

    /// Keeps coincidentally identical bytes and directories outside unprepared baseline work.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``unprepared occupied target blocks even when its expected content matches`` fileTarget =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration

            if fileTarget then
                do!
                    fails (
                        resume
                            (fun point ->
                                if point = "item" && Directory.Exists(Path.GetDirectoryName(target fixture)) then
                                    invalidOp "Interrupted before file")
                            fixture
                    )

                File.WriteAllBytes(target fixture, fixture.Bytes)
            else
                Directory.CreateDirectory(Path.Combine(fixture.Configuration.RootDirectory, "Library", "one"))
                |> ignore

            do! fails (resume ignore fixture)
            Assert.That((state fixture).AppliedCursor, Is.Empty)
        }

    /// Prevents expiry from adopting a catalog changed during metadata acquisition.
    [<Test>]
    let ``changed catalog wins over expired continuation and preserves original selection`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let before = state fixture
            fixture.Expired.Value <- true
            fixture.Catalog.Value <- { fixture.Catalog.Value with Version = Guid.NewGuid(); Libraries = [| "Moved" |] }
            do! fails (resume ignore fixture)
            Assert.That(state fixture, Is.EqualTo(before))
            Assert.That(fixture.Starts.Value, Is.EqualTo(1))
            Assert.That(fixture.Reads.Value, Is.Zero)
        }

    /// Gives the capture gate a positive control after the initial accepted-change catch-up releases onboarding.
    [<Test>]
    let ``baseline and initial catchup gate capture until completed onboarding then saved edits are captured`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.False)
            do! resume ignore fixture
            File.WriteAllBytes(target fixture, [| 88uy |])
            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.False)
            finishOnboarding fixture.Configuration.GraceStatusFile (state fixture)
            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.True)

            Assert.That(
                operations fixture
                |> Array.filter (fun op -> op.Direction = "local")
                |> Array.length,
                Is.EqualTo(1)
            )
        }

    /// Rejects bytes that do not match the selected descriptor before a target file is published.
    [<Test>]
    let ``incorrect retained bytes cannot complete or publish the selected baseline file`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let remote = { fixture.Remote with Read = fun _ -> Task.FromResult [| 1uy |] }
            do! fails (LibraryBaseline.resumeWith ignore remote fixture.Configuration CancellationToken.None)
            Assert.That(File.Exists(target fixture), Is.False)
            Assert.That((state fixture).AppliedCursor, Is.Empty)

            Assert.That(operations fixture |> Array.filter (fun op -> not op.Terminal) |> Array.length, Is.EqualTo(1))

            Assert.That(LibrarySynchronization.captureSaved fixture.Configuration, Is.False)
        }

    /// Checks the catalog again after a continuation response rather than persisting a page under a stale check.
    [<Test>]
    let ``catalog change while a continuation is received prevents page persistence`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let before = state fixture
            let pending = operations fixture

            let remote =
                { fixture.Remote with
                    Continue =
                        fun _ _ ->
                            fixture.Catalog.Value <- { fixture.Catalog.Value with Version = Guid.NewGuid(); Libraries = [| "Moved" |] }
                            Task.FromResult(Some fixture.Pages[1])
                }

            do! fails (LibraryBaseline.resumeWith ignore remote fixture.Configuration CancellationToken.None)
            Assert.That(state fixture, Is.EqualTo(before))
            Assert.That(operations fixture, Is.EqualTo(box pending))
            Assert.That(fixture.Reads.Value, Is.Zero)
        }

    /// Retains baseline work through partial onboarding and reuses existing Watch classification and bounded pruning afterward.
    [<Test>]
    let ``Watch classifies baseline echoes but pruning retains selection until initial catchup completes`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            do! resume ignore fixture

            let paths =
                operations fixture
                |> Array.filter (fun op -> op.EchoPending)
                |> Array.map (fun op -> Path.Combine(fixture.Configuration.RootDirectory, op.TargetPath.Replace('/', Path.DirectorySeparatorChar)))

            do! LibrarySynchronization.classifyWatchObservations ignore fixture.Configuration paths CancellationToken.None

            Assert.That(operations fixture |> Array.exists (fun op -> op.EchoPending), Is.False)

            pruneClassified fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId 0
            Assert.That(operations fixture |> Array.length, Is.EqualTo(4))
            finishOnboarding fixture.Configuration.GraceStatusFile (state fixture)
            pruneClassified fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId 0
            Assert.That(operations fixture, Is.Empty)
            Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))
        }

    /// Injects an actual statement failure inside the production transaction so all partial writes roll back.
    let private sqliteFailure (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "INSERT INTO library_items(repository_id,item_id,item_json) VALUES('missing','invalid','{}');"
        command.ExecuteNonQuery() |> ignore

    /// Fails inside the first page transaction and requires both selection and work rows to remain absent.
    [<Test>]
    let ``first page failure rolls back participation and received work together`` () =
        task {
            let! fixture = fixture ()
            let page = fixture.Pages[0]

            let selected =
                {
                    RepositoryId = fixture.Configuration.RepositoryId
                    Catalog = page.LibraryCatalog
                    AppliedCursor = ""
                    BaselinePageToken = None
                    State = "acquiringBaseline"
                    Paused = false
                    Baseline = Some { BootstrapId = page.BootstrapId; BoundaryCursor = page.BoundaryCursor; MetadataComplete = false; Applied = false }
                }

            Assert.Throws<SqliteException>(Action(fun () -> saveBaselinePageWith sqliteFailure fixture.Configuration.GraceStatusFile None selected page false))
            |> ignore

            Assert.That(readRepository fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId, Is.EqualTo(None))
            Assert.That(operations fixture, Is.Empty)
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            do! resume ignore fixture
            Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))
        }

    /// Tests page, reset, live-item and final-boundary rollback using the actual F# serializer and SQLite tables.
    [<TestCase("page")>]
    [<TestCase("reset")>]
    [<TestCase("item")>]
    [<TestCase("boundary")>]
    let ``SQLite interruption rolls back each baseline transaction as one unit`` boundary =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration

            if boundary = "item" then
                do!
                    fails (
                        resume
                            (fun point ->
                                if point = "publish" then
                                    invalidOp "Interrupted")
                            fixture
                    )
            elif boundary = "boundary" then
                do!
                    fails (
                        resume
                            (fun point ->
                                if point = "beforeBoundary" then
                                    invalidOp "Interrupted")
                            fixture
                    )

            let before = state fixture
            let pending = operations fixture
            let items = readItems fixture.Configuration.GraceStatusFile fixture.Configuration.RepositoryId
            let db = fixture.Configuration.GraceStatusFile

            Assert.Throws<SqliteException>(
                Action(fun () ->
                    match boundary with
                    | "page" -> saveBaselinePageWith sqliteFailure db (Some before) before fixture.Pages[1] false
                    | "reset" -> saveBaselinePageWith sqliteFailure db (Some before) { before with BaselinePageToken = None } fixture.Pages[0] true
                    | "item" -> completeBaselineItemWith sqliteFailure db before (pending |> Array.find (fun op -> op.Prepared && not op.Terminal))
                    | _ -> completeBaselineWith sqliteFailure db before pending)
            )
            |> ignore

            Assert.That(state fixture, Is.EqualTo(before))
            Assert.That(operations fixture, Is.EqualTo(box pending))
            Assert.That(readItems db fixture.Configuration.RepositoryId, Is.EqualTo(box items))
            do! resume ignore fixture
            Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes))
        }

    /// A repository with several Libraries can enable sync: initial enable creates an empty folder for each one.
    [<Test>]
    let ``initial enable creates an empty folder for every Library in the repository`` () =
        task {
            let! fixture = fixture ()

            let catalog = { fixture.Catalog.Value with Version = Guid.NewGuid(); Libraries = [| "Library"; "Second" |] }

            fixture.Catalog.Value <- catalog
            let page = { fixture.Pages[0] with LibraryCatalog = catalog; Items = [||]; NextPageToken = None }
            let remote = { fixture.Remote with Start = fun () -> Task.FromResult page }
            do! LibraryBaseline.startWith ignore remote fixture.Configuration
            do! LibraryBaseline.resumeWith ignore remote fixture.Configuration CancellationToken.None

            Assert.Multiple(
                Action(fun () ->
                    Assert.That((state fixture).Catalog, Is.EqualTo(catalog))
                    Assert.That((state fixture).Baseline.Value.Applied, Is.True)

                    for library in catalog.Libraries do
                        Assert.That(Directory.Exists(Path.Combine(fixture.Configuration.RootDirectory, library)), Is.True, library))
            )
        }

    /// A Library added while a baseline downloads doesn't stop it. The baseline finishes under the catalog it selected,
    /// and the copy switches to the larger catalog afterward.
    [<Test>]
    let ``a Library added during the baseline doesn't stop it`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let selected = (state fixture).Catalog

            fixture.Catalog.Value <- { selected with Version = Guid.NewGuid(); Libraries = [| "Added"; "Library" |]; PreviousVersion = Some selected.Version }

            do! resume ignore fixture

            Assert.Multiple(
                Action(fun () ->
                    Assert.That((state fixture).Baseline.Value.Applied, Is.True)
                    Assert.That((state fixture).Catalog, Is.EqualTo(selected))
                    Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes)))
            )
        }

    /// Answers Library requests from a loopback listener on a free port, so sync runs here without a server. `respond`
    /// gets each request line and gives the response body; a route it doesn't answer gets 404, which fails the caller.
    let internal withLibraryServer (respond: string -> string option) (action: unit -> Task) =
        task {
            use listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()
            let serverUri = $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}"
            use cancellation = new CancellationTokenSource()

            /// Reads bytes until the received ones end with `terminator`; None when the client closes first.
            let readUntil (stream: NetworkStream) (terminator: string) =
                let received = ResizeArray<byte>()
                let ending = Encoding.ASCII.GetBytes(terminator)
                let one = Array.zeroCreate<byte> 1

                let ended () =
                    received.Count >= ending.Length
                    && Seq.forall (fun index -> received[received.Count - ending.Length + index] = ending[index]) (seq { 0 .. ending.Length - 1 })

                while not (ended ()) && stream.Read(one, 0, 1) = 1 do
                    received.Add one[0]

                if ended () then Some(Encoding.ASCII.GetString(received.ToArray())) else None

            /// Reads one request's head and its whole body, sized or chunked, and returns its request line; None when
            /// the client closes before the request is whole.
            let readRequest (stream: NetworkStream) =
                match readUntil stream "\r\n\r\n" with
                | None -> None
                | Some head ->
                    let lines = head.Split("\r\n")

                    let header (name: string) =
                        lines
                        |> Array.tryPick (fun line ->
                            if line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase) then
                                Some(line.Substring(name.Length + 1).Trim())
                            else
                                None)

                    if header "Expect" = Some "100-continue" then
                        let continuing = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n")
                        stream.Write(continuing, 0, continuing.Length)

                    let whole =
                        match header "Transfer-Encoding", header "Content-Length" with
                        | Some encoding, _ when encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase) -> (readUntil stream "0\r\n\r\n").IsSome
                        | _, Some length ->
                            let body = Array.zeroCreate<byte>(int length)
                            let mutable read = 0
                            let mutable connected = true

                            while connected && read < body.Length do
                                let count = stream.Read(body, read, body.Length - read)

                                if count = 0 then connected <- false else read <- read + count

                            connected
                        | _ -> true

                    if whole then Some lines[0] else None

            // The connection being answered, so teardown can close it and end a read the client left waiting.
            let gate = obj ()
            let accepted: TcpClient option ref = ref None

            let serve =
                Task.Run(fun () ->
                    try
                        while not cancellation.IsCancellationRequested do
                            use client = listener.AcceptTcpClient()
                            lock gate (fun () -> accepted.Value <- Some client)

                            try
                                try
                                    use stream = client.GetStream()

                                    match readRequest stream with
                                    | None -> ()
                                    | Some line ->
                                        let status, body =
                                            match respond line with
                                            | Some body -> "200 OK", body
                                            | None -> "404 Not Found", line

                                        let bytes = Encoding.UTF8.GetBytes(body)

                                        let head =
                                            Encoding.ASCII.GetBytes(
                                                $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"
                                            )

                                        stream.Write(head, 0, head.Length)
                                        stream.Write(bytes, 0, bytes.Length)
                                with
                                // The client dropped the connection, or teardown closed it.
                                | :? IOException
                                | :? SocketException
                                | :? ObjectDisposedException -> ()
                            finally
                                lock gate (fun () -> accepted.Value <- None)
                    with
                    // Teardown stopped the listener while it waited for a connection.
                    | :? SocketException
                    | :? ObjectDisposedException -> ())

            let previous = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)
            let stopped = ref false

            try
                do! action ()
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, previous)
                cancellation.Cancel()
                listener.Stop()

                lock gate (fun () -> accepted.Value |> Option.iter (fun client -> client.Dispose()))

                stopped.Value <- (serve :> IAsyncResult).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5.0))

            // Reached only when the action succeeded, so a server that didn't stop can't hide the action's own failure.
            if not stopped.Value then
                invalidOp "The loopback Library server didn't stop."

            if serve.IsFaulted then
                raise serve.Exception
        }

    /// Even an unchanged file can't be declared current until capture can read it again.
    [<Test>]
    let ``a locked file is reported until a later sync reads it`` () =
        task {
            let! fixture = fixture ()
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)
            let page: LibraryChangePageDto = { Changes = [||]; LastCursor = (state fixture).AppliedCursor; HasMore = false }
            let run () = LibrarySynchronization.run configuration "lock-test" CancellationToken.None

            let relative = Path.GetRelativePath(configuration.RootDirectory, target fixture).Replace('\\', '/')

            do!
                withLibraryServer
                    (fun line ->
                        if line.StartsWith("POST /libraries/catalog/get ", StringComparison.Ordinal) then
                            Some(serialize (GraceReturnValue.Create fixture.Catalog.Value "lock-test"))
                        elif line.StartsWith("POST /libraries/changes/get ", StringComparison.Ordinal) then
                            Some(serialize (GraceReturnValue.Create page "lock-test"))
                        else
                            None)
                    (fun () ->
                        task {
                            use held = File.Open(target fixture, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                            let! partial = run ()
                            Assert.That(partial.State, Is.EqualTo("catchingUp"))
                            Assert.That(partial.LastErrorPath, Is.EqualTo(Some relative))
                            let! status = LibrarySynchronization.status configuration
                            Assert.That(status.LastError.Value, Does.Contain("locked"))
                            Assert.That(status.LastErrorPath, Is.EqualTo(Some relative))
                            held.Dispose()
                            let! current = run ()
                            Assert.That(current.State, Is.EqualTo("current"))
                            Assert.That(current.LastError, Is.EqualTo(None))
                            Assert.That(current.LastErrorPath, Is.EqualTo(None))
                        })
        }

    /// Answers the one route a Library apply calls, the catalog read, so apply runs here without a server.
    let private withCatalogServer (catalog: unit -> LibraryCatalogDto) (action: unit -> Task) =
        withLibraryServer
            (fun line ->
                if line.StartsWith("POST /libraries/catalog/get ", StringComparison.Ordinal) then
                    Some(serialize (GraceReturnValue.Create (catalog ()) "library-apply-test"))
                else
                    None)
            action

    /// Pulls the same deletes after each kind of local change, including an uncaptured obstruction.
    [<TestCase("edit")>]
    [<TestCase("file")>]
    [<TestCase("directory")>]
    [<TestCase("obstruction")>]
    let ``an incoming folder delete preserves local work and retries after an obstruction clears`` (kind: string) =
        task {
            let! fixture = fixture ()
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)

            let file = fixture.Pages[0].Items[0]
            let folder = fixture.Pages[1].Items[0]
            let folderPath = Path.GetDirectoryName(target fixture)
            let child = if kind = "edit" then target fixture else Path.Combine(folderPath, "new-child")
            let blocked = kind = "obstruction"

            if blocked then File.WriteAllText(child, "")
            elif kind = "directory" then Directory.CreateDirectory(child) |> ignore
            else File.WriteAllText(child, "saved before the deletes arrived")

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.EqualTo(not blocked))

            let original =
                operations fixture
                |> Array.filter (fun op -> op.Direction = "local" && not op.Terminal)
                |> Array.map (fun op -> op.OperationId)

            Assert.That(original.Length, Is.EqualTo(if blocked then 0 else 1))

            /// Builds the change another copy's delete of an item journals.
            let deleted (item: LibraryItemDto) cursor =
                {
                    OperationId = Guid.NewGuid()
                    ChangeKind = ChangeKind.Delete
                    AcceptedAt = getCurrentInstant ()
                    AcceptedBy = "another copy"
                    LibraryCatalogVersion = fixture.Catalog.Value.Version
                    Item =
                        { item with
                            LastChangeCursor = cursor
                            Namespace = None
                            Content = None
                            ContentRevision = None
                            Tombstone =
                                Some
                                    {
                                        DeletedAt = getCurrentInstant ()
                                        DeletedBy = "another copy"
                                        DeleteCursor = cursor
                                        LastNamespace = item.Namespace.Value
                                        LastContentVersionId = item.Content |> Option.map (fun content -> content.ContentVersionId)
                                    }
                        }
                    Conflict = None
                }

            let folderDelete = deleted folder "folder-delete-cursor"

            do!
                withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                    task {
                        do! LibrarySynchronization.applyChangeWith ignore configuration "file-delete" (state fixture) (deleted file "file-delete-cursor")

                        if blocked then
                            try
                                do! LibrarySynchronization.applyChangeWith ignore configuration "folder-delete" (state fixture) folderDelete
                                Assert.Fail("An uncaptured file must prevent removal.")
                            with :? IOException ->
                                ()

                            Assert.That(File.Exists(child), Is.True)

                            let pending =
                                operations fixture
                                |> Array.find (fun op -> op.OperationId = folderDelete.OperationId)

                            Assert.That(pending.Terminal, Is.False)
                            File.Delete(child)

                        do! LibrarySynchronization.applyChangeWith ignore configuration "folder-delete" (state fixture) folderDelete
                    })

            let applied =
                operations fixture
                |> Array.find (fun operation -> operation.OperationId = folderDelete.OperationId)

            let localFolder =
                readItems configuration.GraceStatusFile configuration.RepositoryId
                |> Array.find (fun item -> item.ItemId = folder.ItemId)

            let captured = LibrarySynchronization.captureSaved configuration
            let submissions = ResizeArray<Guid>()

            let! _ =
                LibrarySynchronization.submitReady
                    CancellationToken.None
                    (fun op ->
                        submissions.Add(op.OperationId)
                        Task.FromResult(op))
                    (operations fixture)

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(applied.Terminal, Is.True, "The folder delete completes.")
                    Assert.That(applied.EchoPending, Is.EqualTo(blocked), "Only an actual removal leaves a Watch echo.")
                    Assert.That(localFolder.Tombstone.IsSome, Is.True, "The folder is deleted on this copy.")
                    Assert.That(Directory.Exists(folderPath), Is.EqualTo(not blocked))

                    if kind = "directory" then
                        Assert.That(Directory.EnumerateFileSystemEntries(child), Is.Empty)
                    elif not blocked then
                        Assert.That(File.ReadAllText(child), Is.EqualTo("saved before the deletes arrived"))

                    if kind <> "edit" then
                        Assert.That(File.Exists(target fixture), Is.False)

                    Assert.That(submissions.ToArray(), Is.EqualTo(original))

                    Assert.That(
                        operations fixture
                        |> Array.filter (fun operation -> operation.Direction = "local" && not operation.Terminal)
                        |> Array.length,
                        Is.EqualTo(original.Length),
                        "Only the original local work remains."
                    )

                    Assert.That(captured, Is.False, "Rescanning must not queue the deleted ancestor."))
            )
        }

    /// Removes only the temporary working copy made for this test, including its SQLite database.
    let private removeAfterRenameTest fixture =
        { new IDisposable with
            /// Release the connection pooled during local state initialization before Windows removes the database.
            member _.Dispose() =
                SqliteConnection.ClearAllPools()
                Directory.Delete(fixture.Configuration.RootDirectory, true)
        }

    /// Changes only the spelling in the accepted namespace, keeping the item and content identities.
    let private receivedRename fixture (item: LibraryItemDto) name =
        {
            OperationId = Guid.NewGuid()
            ChangeKind = ChangeKind.Rename
            AcceptedAt = getCurrentInstant ()
            AcceptedBy = "another copy"
            LibraryCatalogVersion = fixture.Catalog.Value.Version
            Item = { item with LastChangeCursor = name; Namespace = Some { item.Namespace.Value with Name = name; NamespaceVersion = Guid.NewGuid() } }
            Conflict = None
        }

    /// Stop after the first rename reaches disk. Replay it from the saved cursor, then apply the next rename on the
    /// same page. Enumerate names because opening either spelling on Windows can return the same file.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``received case-only renames survive interruption and allow later changes`` fileFirst =
        task {
            let! fixture = fixture ()
            use _cleanup = removeAfterRenameTest fixture
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)

            let file = receivedRename fixture fixture.Pages[0].Items[0] "Selected.BIN"
            let folder = receivedRename fixture fixture.Pages[1].Items[0] "TwO"
            let first, second = if fileFirst then file, folder else folder, file
            let page = { Changes = [| first; second |]; LastCursor = second.Item.LastChangeCursor; HasMore = false }
            let before = state fixture
            let parent = Path.Combine(configuration.RootDirectory, "Library", "one")

            /// Checks the actual names and bytes, including the child of the renamed directory.
            let checkDisk (directoryName: string) (fileName: string) =
                let directory = DirectoryInfo(parent).GetFileSystemInfos() |> Array.exactlyOne

                Assert.That(directory.Name, Is.EqualTo(directoryName))

                let child = DirectoryInfo(directory.FullName).GetFileSystemInfos() |> Array.exactlyOne

                Assert.That(child.Name, Is.EqualTo(fileName))
                Assert.That(File.ReadAllBytes(child.FullName), Is.EqualTo(box fixture.Bytes))

            do!
                withLibraryServer
                    (fun line ->
                        if line.StartsWith("POST /libraries/catalog/get ", StringComparison.Ordinal) then
                            Some(serialize (GraceReturnValue.Create fixture.Catalog.Value "case-rename"))
                        elif line.StartsWith("POST /libraries/changes/get ", StringComparison.Ordinal) then
                            Some(serialize (GraceReturnValue.Create page "case-rename"))
                        else
                            None)
                    (fun () ->
                        task {
                            try
                                do! LibrarySynchronization.applyChangeWith (fun () -> invalidOp "interrupted") configuration "case-rename" before first
                                Assert.Fail("The first rename should stop before completion.")
                            with :? InvalidOperationException as ex ->
                                Assert.That(ex.Message, Is.EqualTo("interrupted"))

                            Assert.That((state fixture).AppliedCursor, Is.EqualTo(before.AppliedCursor))

                            if fileFirst then
                                checkDisk "two" "Selected.BIN"
                            else
                                checkDisk "TwO" "selected.bin"

                            let! result = LibrarySynchronization.run configuration "case-rename" CancellationToken.None
                            Assert.That(result.State, Is.EqualTo("current"))
                            Assert.That((state fixture).AppliedCursor, Is.EqualTo(page.LastCursor))
                            checkDisk "TwO" "Selected.BIN"
                        })
        }

    /// Windows stores both Garay spellings separately. The second directory is an obstruction, even though
    /// the two paths compare equal in Library sync. Completing would strand the child under the old name.
    [<Test>]
    let ``received case-only rename stops when both directories exist`` () =
        task {
            let! fixture = fixture ()
            use _cleanup = removeAfterRenameTest fixture
            let configuration = fixture.Configuration
            let capital = Char.ConvertFromUtf32(0x10D50)
            let small = Char.ConvertFromUtf32(0x10D70)
            let folder = fixture.Pages[1].Items[0]
            let original = { folder with Namespace = Some { folder.Namespace.Value with Name = capital } }
            fixture.Pages[1].Items[ 0 ] <- original
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)

            let parent = Path.Combine(configuration.RootDirectory, "Library", "one")
            let other = Directory.CreateDirectory(Path.Combine(parent, small))
            let before = state fixture
            let change = receivedRename fixture original small

            do!
                withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                    fails (LibrarySynchronization.applyChangeWith ignore configuration "case-collision" before change))

            Assert.That((state fixture).AppliedCursor, Is.EqualTo(before.AppliedCursor))
            Assert.That(other.GetFileSystemInfos(), Is.Empty)
            Assert.That(File.ReadAllBytes(Path.Combine(parent, capital, "selected.bin")), Is.EqualTo(box fixture.Bytes))
        }

    /// Exercise collisions both at the Library root and under a recreated parent.
    /// The accepted directory keeps its identity even when an ancestor ID changes.
    [<TestCase("top-file-direct")>]
    [<TestCase("top-file-nested")>]
    [<TestCase("top-rename-direct")>]
    [<TestCase("top-rename-nested")>]
    [<TestCase("leftover")>]
    [<TestCase("direct")>]
    [<TestCase("nested")>]
    [<TestCase("both")>]
    [<TestCase("after-file")>]
    [<TestCase("late")>]
    let ``an existing directory can take a retained name`` (scenario: string) =
        task {
            let! fixture = fixture ()
            use _cleanup = removeAfterRenameTest fixture
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)
            let file = fixture.Pages[0].Items[0]
            let deeper = scenario.StartsWith("top-", StringComparison.Ordinal)
            let fileCollision = scenario.StartsWith("top-file-", StringComparison.Ordinal)
            let top = fixture.Pages[2].Items[0]
            let second = fixture.Pages[1].Items[0]
            let outer = if deeper then second else top
            let newTop = { top with ItemId = Guid.NewGuid() }

            /// Use a distinct parent identity at the same disk path.
            let under (item: LibraryItemDto) = { Kind = "item"; LibraryPath = None; ItemId = Some item.ItemId }

            let inner =
                if deeper then
                    { second with ItemId = Guid.NewGuid(); Namespace = Some { second.Namespace.Value with Parent = under outer; Name = "Inner" } }
                else
                    second

            let parent = if deeper then under newTop else outer.Namespace.Value.Parent

            let drafts =
                { outer with
                    ItemId = if fileCollision then outer.ItemId else Guid.NewGuid()
                    Namespace = Some { outer.Namespace.Value with Parent = parent; Name = if fileCollision then "two.conflict-123456789" else "Drafts" }
                }

            let library = Path.Combine(configuration.RootDirectory, "Library")

            let root =
                if deeper then
                    Path.Combine(library, "one", "two")
                else
                    Path.Combine(library, "one")

            let finalRoot =
                if fileCollision then
                    Path.Combine(library, "one", drafts.Namespace.Value.Name)
                else
                    root

            let direct = Path.Combine(root, "x")
            let nested = Path.Combine(root, inner.Namespace.Value.Name, "nested")

            /// Builds another copy's accepted change of an item at `cursor`.
            let change kind cursor (item: LibraryItemDto) =
                {
                    OperationId = Guid.NewGuid()
                    ChangeKind = kind
                    AcceptedAt = getCurrentInstant ()
                    AcceptedBy = "another copy"
                    LibraryCatalogVersion = fixture.Catalog.Value.Version
                    Item = { item with LastChangeCursor = cursor }
                    Conflict = None
                }

            /// Builds the change another copy's delete of an item journals.
            let deleted cursor (item: LibraryItemDto) =
                change
                    ChangeKind.Delete
                    cursor
                    { item with
                        Namespace = None
                        Content = None
                        ContentRevision = None
                        Tombstone =
                            Some
                                {
                                    DeletedAt = getCurrentInstant ()
                                    DeletedBy = "another copy"
                                    DeleteCursor = cursor
                                    LastNamespace = item.Namespace.Value
                                    LastContentVersionId = item.Content |> Option.map (fun content -> content.ContentVersionId)
                                }
                    }

            /// Apply through the normal incoming row, filesystem preparation and SQLite completion.
            let apply event = LibrarySynchronization.applyChangeWith ignore configuration "reuse" (state fixture) event
            let rename = receivedRename fixture drafts outer.Namespace.Value.Name

            let deletes =
                [|
                    deleted "file" file
                    deleted "inner" inner
                    deleted "outer" outer
                    if deeper then
                        deleted "top" top
                |]

            let first = if deeper then inner else drafts
            do! withCatalogServer (fun () -> fixture.Catalog.Value) (fun () -> apply (change ChangeKind.CreateDirectory "first" first))

            if scenario = "late" then
                let mutable submitted: LibraryChangeDto option = None
                let mutable pulls = 0

                do!
                    withLibraryServer
                        (fun line ->
                            if line.StartsWith("POST /libraries/catalog/get ", StringComparison.Ordinal) then
                                Some(serialize (GraceReturnValue.Create fixture.Catalog.Value "late"))
                            elif line.StartsWith("POST /libraries/changes/get ", StringComparison.Ordinal) then
                                pulls <- pulls + 1

                                let changes =
                                    match submitted with
                                    | None ->
                                        Directory.CreateDirectory(direct) |> ignore
                                        Array.append deletes [| rename |]
                                    | Some child -> [| rename; child |]

                                let page = { Changes = changes; LastCursor = (Array.last changes).Item.LastChangeCursor; HasMore = false }
                                Some(serialize (GraceReturnValue.Create page "late"))
                            elif line.StartsWith("POST /libraries/changes/submit ", StringComparison.Ordinal) then
                                let op =
                                    operations fixture
                                    |> Array.find (fun row -> row.Direction = "local" && not row.Terminal)

                                let request = deserialize<Grace.Shared.Parameters.Library.SubmitLibraryChangeParameters> op.RequestJson.Value

                                let hash =
                                    match Grace.Shared.Validation.Library.toChangeCommand configuration.RepositoryId request with
                                    | LibraryChangeCommand.CreateDirectory(_, hash, _, _) -> hash
                                    | _ -> invalidOp "Expected a late directory create."

                                let child =
                                    { inner with ItemId = Guid.NewGuid(); Namespace = Some { inner.Namespace.Value with Parent = under drafts; Name = "x" } }

                                let accepted = { change ChangeKind.CreateDirectory "late-child" child with OperationId = op.OperationId }
                                submitted <- Some accepted

                                let receipt: LibraryOperationReceiptDto =
                                    {
                                        OperationId = op.OperationId
                                        RequestHash = hash
                                        Outcome = OutcomeKind.Accepted
                                        Change = Some accepted
                                        ReasonCode = None
                                        CurrentLibraryCatalog = None
                                    }

                                Some(serialize (GraceReturnValue.Create receipt "late"))
                            else
                                None)
                        (fun () ->
                            task {
                                let! result = LibrarySynchronization.run configuration "late" CancellationToken.None
                                Assert.That(result.State, Is.EqualTo("current"))
                            })

                Assert.That(pulls, Is.EqualTo(2))
                Assert.That((state fixture).AppliedCursor, Is.EqualTo("late-child"))
                Assert.That(Directory.Exists(direct), Is.True)
                Assert.That(operations fixture |> Array.exists (fun op -> not op.Terminal), Is.False)
                let live = readItems configuration.GraceStatusFile configuration.RepositoryId

                Assert.That(
                    live
                    |> Array.exists (fun i -> i.ItemId = drafts.ItemId && i.Namespace = rename.Item.Namespace),
                    Is.True
                )
            else
                let hasDirect = not (scenario.EndsWith("nested", StringComparison.Ordinal))

                let hasNested =
                    not (scenario.EndsWith("direct", StringComparison.Ordinal))
                    && scenario <> "leftover"

                if hasDirect then
                    File.WriteAllBytes(direct, fixture.Bytes)

                if hasNested then
                    Directory.CreateDirectory(nested) |> ignore

                Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

                let pending =
                    operations fixture
                    |> Array.filter (fun op -> op.Direction = "local" && not op.Terminal)

                let restored =
                    { inner with Namespace = Some { inner.Namespace.Value with Parent = { Kind = "item"; LibraryPath = None; ItemId = Some drafts.ItemId } } }

                do!
                    withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                        task {
                            for removal in deletes do
                                do! apply removal

                            let accepted = ResizeArray<LibraryChangeDto>()

                            for op in pending do
                                let name = Path.GetFileName(op.SourcePath)

                                let parent, template, kind =
                                    if name = "x" then
                                        drafts, file, ChangeKind.CreateFile
                                    else
                                        inner, inner, ChangeKind.CreateDirectory

                                let ns =
                                    { template.Namespace.Value with Name = name; Parent = { Kind = "item"; LibraryPath = None; ItemId = Some parent.ItemId } }

                                let child = { template with ItemId = Guid.NewGuid(); Namespace = Some ns }
                                let event = { change kind (string op.OperationId) child with OperationId = op.OperationId }
                                accepted.Add(event)
                                let receipt: Grace.CLI.LibraryOperation.AcceptedReceipt = { RequestHash = "synthetic"; Change = event }
                                let awaiting = Grace.CLI.LibraryOperation.ApplicationProgress.AwaitingPreparation

                                let work =
                                    match op.Work with
                                    | Grace.CLI.LibraryOperation.OperationWork.DirectoryCreate(intent, _) ->
                                        let progress = Grace.CLI.LibraryOperation.DirectoryProgress.Accepted("{}", receipt, awaiting)
                                        Grace.CLI.LibraryOperation.OperationWork.DirectoryCreate(intent, progress)
                                    | Grace.CLI.LibraryOperation.OperationWork.SavedFile(intent, _) ->
                                        let progress = Grace.CLI.LibraryOperation.SavedFileProgress.Accepted("{}", receipt, awaiting)
                                        Grace.CLI.LibraryOperation.OperationWork.SavedFile(intent, progress)
                                    | _ -> invalidOp "Expected pending child work."

                                updateOperation configuration.GraceStatusFile configuration.RepositoryId op { op with Work = work }

                            if deeper then
                                do! apply (change ChangeKind.CreateDirectory "recreated" newTop)

                            if deeper && not fileCollision then
                                do! apply (change ChangeKind.CreateDirectory "drafts" drafts)

                            if scenario = "leftover" then
                                File.WriteAllText(Path.Combine(root, "extra"), "not captured")

                            if scenario = "after-file" || fileCollision then
                                let occupant = { file with ItemId = Guid.NewGuid(); Namespace = Some { outer.Namespace.Value with Parent = parent } }
                                let incoming = change ChangeKind.CreateFile "occupant" occupant

                                try
                                    do! apply incoming
                                with _ when
                                    operations fixture
                                    |> Array.exists (fun op -> op.OperationId = incoming.OperationId && op.Prepared) ->
                                    ()

                                File.WriteAllBytes(root, fixture.Bytes)
                                do! apply incoming

                                if not fileCollision then
                                    do! apply (deleted "removed" occupant)

                            if fileCollision then
                                do! apply (change ChangeKind.CreateDirectory "conflict" drafts)
                            else
                                do! apply rename

                            Assert.That(LibrarySynchronization.captureSaved configuration, Is.EqualTo((scenario = "leftover")))

                            if hasNested then
                                do! apply (change ChangeKind.CreateDirectory "restore" restored)

                            for event in accepted do
                                do! apply event

                            Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
                        })

                let live = readItems configuration.GraceStatusFile configuration.RepositoryId
                let expected = if fileCollision then drafts.Namespace else rename.Item.Namespace

                Assert.That(
                    live
                    |> Array.exists (fun i -> i.ItemId = drafts.ItemId && i.Namespace = expected),
                    Is.True
                )

                if deeper then
                    Assert.That(live |> Array.exists (fun i -> i.ItemId = newTop.ItemId && i.Tombstone.IsNone), Is.True)
                    Assert.That(live |> Array.exists (fun i -> i.ItemId = top.ItemId && i.Tombstone.IsSome), Is.True)

                if fileCollision then
                    Assert.That(File.ReadAllBytes(root), Is.EqualTo(box fixture.Bytes))

                let finalDirect = Path.Combine(finalRoot, "x")
                Assert.That(File.Exists(finalDirect), Is.EqualTo(hasDirect))

                if hasDirect then
                    Assert.That(File.ReadAllBytes(finalDirect), Is.EqualTo(box fixture.Bytes))

                Assert.That(Directory.Exists(Path.Combine(finalRoot, inner.Namespace.Value.Name, "nested")), Is.EqualTo(hasNested))
                let remaining = operations fixture |> Array.filter (fun op -> not op.Terminal)

                if scenario = "leftover" then
                    let residual = Array.exactlyOne remaining
                    let extra = Path.Combine(configuration.RootDirectory, residual.SourcePath, "extra")
                    Assert.That(File.ReadAllText(extra), Is.EqualTo("not captured"))
                else
                    Assert.That(remaining, Is.Empty)
        }

    /// A retained tree can disappear or move before SQLite records the new pending paths.
    [<TestCase("apply")>]
    [<TestCase("rename")>]
    [<TestCase("restart")>]
    [<TestCase("missing")>]
    [<TestCase("residual")>]
    [<TestCase("levels")>]
    let ``an incoming file frees its name without losing retained descendants`` (scenario: string) =
        task {
            let! fixture = fixture ()
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)
            let file = fixture.Pages[0].Items[0]
            let inner = fixture.Pages[1].Items[0]
            let outer = fixture.Pages[2].Items[0]
            let root = Path.Combine(configuration.RootDirectory, "Library", "one")

            if scenario = "rename" then
                Directory.CreateDirectory(Path.Combine(root, "direct")) |> ignore
            else
                File.WriteAllText(target fixture, "newer")

            if scenario = "levels" then
                File.WriteAllText(Path.Combine(root, "direct"), "direct")

            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            /// Builds another copy's accepted change of an item at `cursor`.
            let change kind cursor (item: LibraryItemDto) =
                {
                    OperationId = Guid.NewGuid()
                    ChangeKind = kind
                    AcceptedAt = getCurrentInstant ()
                    AcceptedBy = "another copy"
                    LibraryCatalogVersion = fixture.Catalog.Value.Version
                    Item = { item with LastChangeCursor = cursor }
                    Conflict = None
                }

            /// Builds the change another copy's delete of an item journals.
            let deleted cursor (item: LibraryItemDto) =
                change
                    ChangeKind.Delete
                    cursor
                    { item with
                        Namespace = None
                        Content = None
                        ContentRevision = None
                        Tombstone =
                            Some
                                {
                                    DeletedAt = getCurrentInstant ()
                                    DeletedBy = "another copy"
                                    DeleteCursor = cursor
                                    LastNamespace = item.Namespace.Value
                                    LastContentVersionId = item.Content |> Option.map (fun content -> content.ContentVersionId)
                                }
                    }

            do!
                withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                    task {
                        for item in [ file; inner; outer ] do
                            let removal = deleted (string item.ItemId) item
                            do! LibrarySynchronization.applyChangeWith ignore configuration "delete" (state fixture) removal
                    })

            /// Read the pending rows again after each interruption.
            let pending () =
                operations fixture
                |> Array.filter (fun op -> op.Direction = "local" && not op.Terminal)

            let before = pending ()
            let incoming = change ChangeKind.CreateFile "replacement" { file with ItemId = Guid.NewGuid(); Namespace = outer.Namespace }

            /// Reproduce the row persisted before apply inspects disk.
            let enqueue (event: LibraryChangeDto) path =
                let row: PendingOperation =
                    {
                        OperationId = event.OperationId
                        CreatedAtTicks = DateTime.UtcNow.Ticks
                        Work =
                            Grace.CLI.LibraryOperation.OperationWork.Incoming(
                                event,
                                path,
                                None,
                                Grace.CLI.LibraryOperation.ApplicationProgress.AwaitingPreparation
                            )
                    }

                insertOperation configuration.GraceStatusFile configuration.RepositoryId row

            if scenario = "rename" then
                // The accepted parent was created under a different name and then renamed onto the retained path.
                let replacement = { outer with ItemId = Guid.NewGuid(); Namespace = Some { outer.Namespace.Value with Name = "other" } }
                let childParent = { Kind = "item"; LibraryPath = None; ItemId = Some replacement.ItemId }
                let child = { inner with ItemId = Guid.NewGuid(); Namespace = Some { inner.Namespace.Value with Parent = childParent; Name = "direct" } }

                let original = Array.exactlyOne before
                let accepted = { change ChangeKind.CreateDirectory "child" child with OperationId = original.OperationId }
                let receipt: Grace.CLI.LibraryOperation.AcceptedReceipt = { RequestHash = "synthetic"; Change = accepted }

                let progress =
                    Grace.CLI.LibraryOperation.DirectoryProgress.Accepted("{}", receipt, Grace.CLI.LibraryOperation.ApplicationProgress.AwaitingPreparation)

                match original.Work with
                | Grace.CLI.LibraryOperation.OperationWork.DirectoryCreate(intent, _) ->
                    updateOperation
                        configuration.GraceStatusFile
                        configuration.RepositoryId
                        original
                        { original with Work = Grace.CLI.LibraryOperation.OperationWork.DirectoryCreate(intent, progress) }
                | _ -> Assert.Fail("Expected the direct directory create.")

                do!
                    withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                        task {
                            let renamed = { replacement with Namespace = outer.Namespace }

                            for event in
                                [
                                    change ChangeKind.CreateDirectory "other" replacement
                                    change ChangeKind.Rename "back" renamed
                                    accepted
                                ] do
                                do! LibrarySynchronization.applyChangeWith ignore configuration "reuse" (state fixture) event
                                Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)
                        })

                Assert.That(Directory.Exists(Path.Combine(root, "direct")), Is.True)
                Assert.That(pending (), Is.Empty)
            elif scenario = "apply" then
                let original = Array.exactlyOne before
                let accepted = { change ChangeKind.CreateFile "saved" file with OperationId = original.OperationId }
                let receipt: Grace.CLI.LibraryOperation.AcceptedReceipt = { RequestHash = "synthetic"; Change = accepted }

                let progress =
                    Grace.CLI.LibraryOperation.SavedFileProgress.Accepted("{}", receipt, Grace.CLI.LibraryOperation.ApplicationProgress.AwaitingPreparation)

                match original.Work with
                | Grace.CLI.LibraryOperation.OperationWork.SavedFile(intent, _) ->
                    updateOperation
                        configuration.GraceStatusFile
                        configuration.RepositoryId
                        original
                        { original with Work = Grace.CLI.LibraryOperation.OperationWork.SavedFile(intent, progress) }
                | _ -> Assert.Fail("Expected the captured edit.")

                // The catalog-only peer refuses content download. Preparation must get past
                // the obstruction first. Replay with the accepted bytes already published.
                do!
                    withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                        task {
                            try
                                do! LibrarySynchronization.applyChangeWith ignore configuration "collision" (state fixture) incoming
                            with _ when
                                operations fixture
                                |> Array.exists (fun op -> op.OperationId = incoming.OperationId && op.Prepared && not op.Terminal) ->
                                ()

                            Assert.That(Directory.Exists(root), Is.False)
                            File.WriteAllBytes(root, fixture.Bytes)
                            do! LibrarySynchronization.applyChangeWith ignore configuration "retry" (state fixture) incoming
                        })

                Assert.That((state fixture).AppliedCursor, Is.EqualTo("replacement"))
                Assert.That(File.ReadAllText(Path.Combine(configuration.RootDirectory, (Array.exactlyOne (pending ())).SourcePath)), Is.EqualTo("newer"))
            else
                enqueue incoming "Library/one"

                if scenario = "missing" then
                    File.Delete(target fixture)
                    Directory.Delete(Path.GetDirectoryName(target fixture))
                    Directory.Delete(root)

                /// Stop immediately before the path transaction.
                let interrupt () =
                    Assert.Throws<OperationCanceledException>(
                        Action(fun () -> LibrarySynchronization.finishConflictCopyMovesWith (fun _ _ _ -> raise (OperationCanceledException())) configuration)
                    )
                    |> ignore

                interrupt ()
                Assert.That(Directory.Exists(root), Is.False)
                LibrarySynchronization.finishConflictCopyMoves configuration
                let moved = pending ()
                let name = Grace.Shared.Validation.Library.conflictName "Library" "one" before[0].OperationId 0
                let provisional = Path.Combine(configuration.RootDirectory, "Library", name)

                for op in before do
                    let current = moved |> Array.find (fun row -> row.OperationId = op.OperationId)
                    Assert.That(current.SourcePath, Is.EqualTo("Library/" + name + op.SourcePath.Substring("Library/one".Length)))

                Assert.That(LibrarySynchronization.captureSaved configuration, Is.False)

                if scenario <> "missing" then
                    Assert.That(File.ReadAllText(Path.Combine(provisional, "two", "selected.bin")), Is.EqualTo("newer"))

                if scenario = "residual" then
                    File.WriteAllText(Path.Combine(provisional, "extra"), "keep")

                if scenario <> "levels" then
                    let restored = change ChangeKind.CreateDirectory "restored" { inner with Namespace = Some { outer.Namespace.Value with Name = "restored" } }
                    enqueue restored "Library/restored"
                    // Stop before cleanup, then after cleanup but before SQLite commits.
                    Assert.Throws<OperationCanceledException>(
                        Action(fun () ->
                            LibrarySynchronization.finishConflictCopyMovesObserving
                                (fun () -> raise (OperationCanceledException()))
                                recordConflictCopyMove
                                configuration)
                    )
                    |> ignore

                    Assert.That(Directory.Exists(provisional), Is.EqualTo(scenario <> "missing"))
                    interrupt ()
                    LibrarySynchronization.finishConflictCopyMoves configuration
                    let restoredPending = pending ()
                    Assert.That(restoredPending[0].SourcePath, Is.EqualTo("Library/restored/selected.bin"))
                    Assert.That(Directory.Exists(provisional), Is.EqualTo((scenario = "residual")))

                    if scenario = "residual" then
                        Assert.That(File.ReadAllText(Path.Combine(provisional, "extra")), Is.EqualTo("keep"))
        }

    /// #1144 review: this copy saves `one/two/selected.bin`, then pulls a rename of `one` to `moved` and the deletes of the
    /// file, `two`, and `moved`, deepest first, before the save reaches the server. Every delete keeps the folders that
    /// hold the save where they sit now, completes, and leaves no removal for Watch to echo. On 0c333d90, the delete of
    /// `moved` threw "The directory is not empty.", because the save still named `one` and the kept path stopped at the
    /// deleted `two`.
    [<Test>]
    let ``incoming folder deletes keep a save whose folder was renamed before they arrived`` () =
        task {
            let! fixture = fixture ()
            let configuration = fixture.Configuration
            do! LibraryBaseline.startWith ignore fixture.Remote configuration
            do! resume ignore fixture
            finishOnboarding configuration.GraceStatusFile (state fixture)

            let file = fixture.Pages[0].Items[0]
            let inner = fixture.Pages[1].Items[0]
            let outer = fixture.Pages[2].Items[0]
            let text = "saved before the folder was renamed"
            File.WriteAllText(target fixture, text)
            Assert.That(LibrarySynchronization.captureSaved configuration, Is.True)

            /// Builds another copy's accepted change of an item at `cursor`.
            let change kind cursor (item: LibraryItemDto) =
                {
                    OperationId = Guid.NewGuid()
                    ChangeKind = kind
                    AcceptedAt = getCurrentInstant ()
                    AcceptedBy = "another copy"
                    LibraryCatalogVersion = fixture.Catalog.Value.Version
                    Item = { item with LastChangeCursor = cursor }
                    Conflict = None
                }

            /// Builds the change another copy's delete of an item journals.
            let deleted cursor (item: LibraryItemDto) =
                change
                    ChangeKind.Delete
                    cursor
                    { item with
                        Namespace = None
                        Content = None
                        ContentRevision = None
                        Tombstone =
                            Some
                                {
                                    DeletedAt = getCurrentInstant ()
                                    DeletedBy = "another copy"
                                    DeleteCursor = cursor
                                    LastNamespace = item.Namespace.Value
                                    LastContentVersionId = item.Content |> Option.map (fun content -> content.ContentVersionId)
                                }
                    }

            let renamed = { outer with Namespace = Some { outer.Namespace.Value with Name = "moved"; NamespaceVersion = Guid.NewGuid() } }
            let movedFolder = Path.Combine(configuration.RootDirectory, "Library", "moved")
            let movedFile = Path.Combine(movedFolder, "two", "selected.bin")

            let deletes =
                [
                    deleted "file-delete" file
                    deleted "inner-delete" inner
                    deleted "outer-delete" renamed
                ]

            do!
                withCatalogServer (fun () -> fixture.Catalog.Value) (fun () ->
                    task {
                        do!
                            LibrarySynchronization.applyChangeWith
                                ignore
                                configuration
                                "outer-rename"
                                (state fixture)
                                (change ChangeKind.Rename "outer-rename" renamed)

                        for delete in deletes do
                            do! LibrarySynchronization.applyChangeWith ignore configuration "delete" (state fixture) delete
                    })

            let applied =
                deletes
                |> List.map (fun delete ->
                    operations fixture
                    |> Array.find (fun operation -> operation.OperationId = delete.OperationId))

            Assert.Multiple(
                Action(fun () ->
                    Assert.That(applied |> List.forall (fun operation -> operation.Terminal), Is.True, "Every delete completes.")

                    Assert.That(applied |> List.exists (fun operation -> operation.EchoPending), Is.False, "No delete leaves an echo.")

                    Assert.That(File.ReadAllText(movedFile), Is.EqualTo(text), "The save stays where the rename put it.")

                    Assert.That(
                        operations fixture
                        |> Array.filter (fun operation -> operation.Direction = "local" && not operation.Terminal)
                        |> Array.length,
                        Is.EqualTo(1),
                        "The save is still pending, captured once."
                    )

                    Assert.That(LibrarySynchronization.captureSaved configuration, Is.False, "Capture finds the kept folders and save."))
            )
        }

    /// When the baseline's download window expires after a Library was added, the restart takes the larger catalog and
    /// creates the new folder. Nothing is installed before a restart, so nothing is lost.
    [<Test>]
    let ``an expired baseline restart takes a Library added during acquisition`` () =
        task {
            let! fixture = fixture ()
            do! LibraryBaseline.startWith ignore fixture.Remote fixture.Configuration
            let selected = (state fixture).Catalog

            let added = { selected with Version = Guid.NewGuid(); Libraries = [| "Added"; "Library" |]; PreviousVersion = Some selected.Version }

            fixture.Catalog.Value <- added
            fixture.Expired.Value <- true

            /// Serves pages under the server's current catalog, as a restarted bootstrap does.
            let current (page: LibraryBootstrapPageDto) = { page with LibraryCatalog = fixture.Catalog.Value }

            let remote =
                { fixture.Remote with
                    Start =
                        fun () ->
                            task {
                                let! page = fixture.Remote.Start()
                                return current page
                            }
                    Continue =
                        fun id token ->
                            task {
                                let! page = fixture.Remote.Continue id token
                                return page |> Option.map current
                            }
                }

            do! LibraryBaseline.resumeWith ignore remote fixture.Configuration CancellationToken.None

            Assert.Multiple(
                Action(fun () ->
                    Assert.That((state fixture).Catalog, Is.EqualTo(added))
                    Assert.That((state fixture).Baseline.Value.Applied, Is.True)
                    Assert.That(Directory.Exists(Path.Combine(fixture.Configuration.RootDirectory, "Added")), Is.True)
                    Assert.That(File.ReadAllBytes(target fixture), Is.EqualTo(box fixture.Bytes)))
            )
        }
