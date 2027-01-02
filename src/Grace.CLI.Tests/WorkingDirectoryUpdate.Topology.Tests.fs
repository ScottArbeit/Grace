namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Constants
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text

/// Exercises the pure pre-mutation topology boundary against real temporary working trees.
module WorkingDirectoryUpdateTopologyTests =
    /// Extracts a successful private construction or reports its rejected reason.
    let private required =
        function
        | Ok value -> value
        | Error error -> failwith error

    /// Configures a disposable repository root so planner filesystem classification uses production configuration semantics.
    let private configureForRoot (root: string) =
        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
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
        Current()

    /// Runs one topology scenario with isolated configuration and a temporary filesystem root.
    let private withTempRepo action =
        let root = Path.Combine(Path.GetTempPath(), $"grace-wdu-topology-{Guid.NewGuid():N}")
        let originalDirectory = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult

        try
            Directory.CreateDirectory(root) |> ignore
            Environment.CurrentDirectory <- root
            Services.parseResult <- GraceCommand.fullRootCommand.Value.Parse(Array.empty<string>)
            let configuration = configureForRoot root
            action root configuration
        finally
            Services.clearShouldIgnoreCache ()
            Services.parseResult <- originalParseResult
            Environment.CurrentDirectory <- originalDirectory
            resetConfiguration ()

            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// Creates an exact target file entry whose declared hashes match the supplied prepared bytes.
    let private targetFile (path: string) (bytes: byte array) =
        let sha256Hash =
            SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        let blake3Hash = Blake3Hash(ContentAddress.computeBlake3Hex bytes)
        WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(RelativePath path, sha256Hash, blake3Hash)

    /// Builds an immutable manifest or stops the test at the exact manifest validation failure.
    let private manifest entries = WorkingDirectoryUpdateContracts.PreparedManifest.create entries |> required

    /// Builds one tracked local file with deterministic current-status hashes for topology classification.
    let private trackedFile (path: string) (bytes: byte array) =
        let sha256Hash =
            SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        LocalFileVersion.CreateWithHashes
            (RelativePath path)
            sha256Hash
            (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
            false
            (int64 bytes.Length)
            (Grace.Shared.Utilities.getCurrentInstant ())
            true
            DateTime.UtcNow

    /// Returns the direct tracked parent path for one normalized local status path.
    let private parentDirectoryPath path =
        if path = Constants.RootDirectoryPath then
            None
        else
            let separator = path.LastIndexOf('/')

            if separator < 0 then
                Some Constants.RootDirectoryPath
            else
                Some(path.Substring(0, separator))

    /// Returns every directory needed to root one normalized tracked path.
    let private directoryAncestors path =
        let rec collect currentPath ancestors =
            match parentDirectoryPath currentPath with
            | Some parent -> collect parent (parent :: ancestors)
            | None -> ancestors

        collect path []

    /// Builds a rooted, hash-complete production-valid status graph and checks it through the real complete-status validator.
    let private status (trackedDirectories: string list) (trackedFiles: LocalFileVersion list) =
        let paths =
            seq {
                yield Constants.RootDirectoryPath

                for directory in trackedDirectories do
                    yield directory
                    yield! directoryAncestors directory

                for file in trackedFiles do
                    yield! directoryAncestors (string file.RelativePath)
            }
            |> Seq.distinct
            |> Seq.sortByDescending (fun path ->
                if path = Constants.RootDirectoryPath then
                    0
                else
                    path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length)
            |> Seq.toArray

        let directoryIds = Dictionary<string, DirectoryVersionId>(StringComparer.Ordinal)

        for path in paths do
            directoryIds[path] <- Guid.NewGuid()

        let filesByDirectory =
            trackedFiles
            |> Seq.groupBy (fun file -> parentDirectoryPath (string file.RelativePath) |> Option.get)
            |> Seq.map (fun (path, files) -> path, files |> Seq.toArray)
            |> dict

        let directories = Dictionary<string, LocalDirectoryVersion>(StringComparer.Ordinal)
        let lastWrite = DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc)
        let current = Current()

        for path in paths do
            let directChildren =
                paths
                |> Array.filter (fun candidate -> parentDirectoryPath candidate = Some path)
                |> Array.map (fun childPath -> directories[childPath])

            let directFiles =
                match filesByDirectory.TryGetValue(path) with
                | true, files -> files
                | false, _ -> Array.empty

            let entries =
                seq {
                    yield!
                        directChildren
                        |> Seq.map (fun child ->
                            Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash)

                    yield!
                        directFiles
                        |> Seq.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)
                }
                |> Seq.toArray

            let directory =
                LocalDirectoryVersion.CreateWithHashes
                    directoryIds[path]
                    current.OwnerId
                    current.OrganizationId
                    current.RepositoryId
                    (RelativePath path)
                    (Services.computeSha256ForDirectoryEntries (RelativePath path) entries)
                    (Services.computeBlake3ForDirectory (RelativePath path) entries)
                    (List<DirectoryVersionId>(directChildren |> Array.map (fun child -> child.DirectoryVersionId)))
                    (List<LocalFileVersion>(directFiles))
                    (entries |> Array.sumBy (fun entry -> entry.Size))
                    lastWrite

            directories[path] <- directory

        let root = directories[Constants.RootDirectoryPath]
        let index = GraceIndex()

        for directory in directories.Values do
            index[directory.DirectoryVersionId] <- directory

        let completeStatus =
            { GraceStatus.Default with
                Index = index
                RootDirectoryId = root.DirectoryVersionId
                RootDirectorySha256Hash = root.Sha256Hash
                RootDirectoryBlake3Hash = root.Blake3Hash
            }

        match LocalStateDb.validateCompleteStatusTree completeStatus with
        | Ok() -> completeStatus
        | Error error -> invalidOp $"Topology test fixture must be a complete rooted Grace status graph: {error}"

    /// Executes planning synchronously so each real-filesystem test has one stable assertion point.
    let private plan currentStatus preparedManifest =
        match LocalStateDb.validateCompleteStatusTree currentStatus with
        | Ok() -> ()
        | Error error -> invalidOp $"Topology planner tests require a production-valid complete status graph: {error}"

        WorkingDirectoryUpdate.Topology.plan currentStatus preparedManifest
        |> fun task -> task.GetAwaiter().GetResult()

    /// Captures every path kind and file byte sequence before a rejection proof.
    let private snapshotTree root =
        DirectoryInfo(root).GetFileSystemInfos("*", SearchOption.AllDirectories)
        |> Array.map (fun entry ->
            let path = Grace.Shared.Utilities.normalizeFilePath (Path.GetRelativePath(root, entry.FullName))

            let value =
                if entry :? DirectoryInfo then
                    "directory"
                else
                    Convert.ToHexString(File.ReadAllBytes(entry.FullName))

            path, value)
        |> Array.sort

    /// Asserts a planning rejection leaves every working-tree path, kind, and byte sequence unchanged.
    let private shouldRejectWithoutTreeChange root before result =
        match result with
        | WorkingDirectoryUpdate.Topology.Rejected _ -> snapshotTree root |> should equal before
        | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("Expected a pre-mutation topology rejection.")

    /// Validate the server graph before excluding Library entries from the files Switch prepares and records.
    [<Test>]
    let ``Switch excludes incoming Library entries and preserves ordinary siblings on retry`` () =
        withTempRepo (fun root _ ->
            use _policy = Services.beginLibraryPolicy [| "nested/lib"; "absent" |]

            let incoming =
                status
                    []
                    [
                        trackedFile "nested/lib/edit" [| 1uy |]
                        trackedFile "absent/new" [| 2uy |]
                        trackedFile "nested/library.txt" [| 3uy |]
                    ]

            let dtos =
                incoming.Index.Values
                |> Seq.map (fun directory -> { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory.ToDirectoryVersion })
                |> Seq.toArray

            let select () =
                let validated = Branch.validatedSelectedTreeStatus GraceStatus.Default dtos |> required
                Services.excludeSwitchLibraries validated

            let selected = select ()

            selected.Index.Values
            |> Seq.collect (fun directory -> directory.Files)
            |> Seq.map (fun file -> string file.RelativePath)
            |> Seq.toList
            |> should equal [ "nested/library.txt" ]

            selected.Index.Count |> should equal 2
            LocalStateDb.validateCompleteStatusTree selected |> required
            selected.RootDirectoryId |> should not' (equal incoming.RootDirectoryId)
            let retry = select ()
            retry.RootDirectoryId |> should equal selected.RootDirectoryId
            Directory.Exists(Path.Combine(root, "absent")) |> should equal false)

    /// Hash diff must discard stale tracked entries without copying a Library edit into the object cache.
    [<Test>]
    let ``hash diff excludes stale Library files from the rebuilt tree`` () =
        withTempRepo (fun root _ ->
            use _policy = Services.beginLibraryPolicy [| "library" |]
            let stale = status [] [ trackedFile "library/edit" [| 1uy |] ]
            Directory.CreateDirectory(Path.Combine(root, "library")) |> ignore
            let path = Path.Combine(root, "library/edit")
            File.WriteAllBytes(path, [| 2uy |])
            let changes = (Services.scanForStatusUpdate stale).GetAwaiter().GetResult()
            let updated, _ = (Services.getNewGraceStatusAndDirectoryVersions stale changes).GetAwaiter().GetResult()

            updated.Index.Values
            |> Seq.collect (fun directory -> directory.Files)
            |> should be Empty

            updated.Index.Count |> should equal 1
            File.ReadAllBytes(path) |> should equal [| 2uy |])

    /// A scan, an init-style rebuild and a switch share one catalog even when status still contains Library files.
    [<Test>]
    let ``ordinary scans and switch leave stale Library paths alone`` () =
        withTempRepo (fun root _ ->
            let mutable reads = 0

            use _catalog =
                Services.beginLibraryCatalog (fun _ ->
                    reads <- reads + 1
                    System.Threading.Tasks.Task.FromResult [| "library" |])

            Directory.CreateDirectory(Path.Combine(root, "library")) |> ignore

            let path = Path.Combine(root, "library", "edited.txt")
            File.WriteAllText(path, "local edit")
            File.WriteAllText(Path.Combine(root, "library-other.txt"), "ordinary")

            let stale = status [] [ trackedFile "library/edited.txt" [| 1uy |] ]

            let changes = (Services.scanForDifferences stale).GetAwaiter().GetResult()

            changes
            |> Seq.map (fun change -> string change.RelativePath)
            |> Seq.toList
            |> should equal [ "library-other.txt" ]

            let rebuilt = (Services.createNewGraceStatusFile stale Services.parseResult).GetAwaiter().GetResult()

            rebuilt.Index.Values
            |> Seq.collect (fun directory -> directory.Files)
            |> Seq.map (fun file -> string file.RelativePath)
            |> Seq.toList
            |> should equal [ "library-other.txt" ]

            let empty = status [] []

            let dto =
                { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = empty.Index[empty.RootDirectoryId].ToDirectoryVersion }

            (Services.updateWorkingDirectory stale empty [| dto |] ReferenceId.Empty "library-switch").GetAwaiter().GetResult()

            File.ReadAllText(path) |> should equal "local edit"

            reads |> should equal 1

            use _policy = Services.beginLibraryPolicy [| "library" |]

            match plan stale (manifest []) with
            | WorkingDirectoryUpdate.Topology.Planned result -> WorkingDirectoryUpdate.Topology.Plan.actions result |> should be Empty
            | WorkingDirectoryUpdate.Topology.Rejected _ -> Assert.Fail("Stale Library entries must not block switching."))

    /// A retained ancestor protects only its Library subtree when a Branch drops the other files.
    [<Test>]
    let ``ordinary switch removes obsolete siblings beneath a Library parent`` () =
        withTempRepo (fun root _ ->
            use _policy = Services.beginLibraryPolicy [| "a/b/library" |]
            let library = Directory.CreateDirectory(Path.Combine(root, "a", "b", "library"))
            let path = Path.Combine(library.FullName, "local.txt")
            File.WriteAllText(path, "unchanged")
            let old = Path.Combine(root, "a", "b", "old.txt")
            File.WriteAllBytes(old, [| 1uy |])

            let previous = status [] [ trackedFile "a/b/old.txt" [| 1uy |] ]

            let empty = status [] []

            let dto =
                { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = empty.Index[empty.RootDirectoryId].ToDirectoryVersion }

            (Services.updateWorkingDirectory previous empty [| dto |] ReferenceId.Empty "switch").GetAwaiter().GetResult()

            File.Exists(old) |> should equal false
            File.ReadAllText(path) |> should equal "unchanged")

    /// Even an absent Library directory belongs to the Repository's catalog.
    [<Test>]
    let ``switch cannot create missing Library paths`` () =
        withTempRepo (fun root _ ->
            use _policy = Services.beginLibraryPolicy [| "library" |]
            let before = snapshotTree root

            plan (status [] []) (manifest [ targetFile "library/new.txt" [| 1uy |] ])
            |> shouldRejectWithoutTreeChange root before)

    /// Failed catalog reads must stop before a scan can return a clean result or a rebuild can replace status.
    [<Test>]
    let ``catalog failure stops scans and updates`` () =
        withTempRepo (fun _ _ ->
            use _catalog = Services.beginLibraryCatalog (fun _ -> invalidOp "catalog unavailable")
            let empty = status [] []

            let fails action =
                let error = Assert.Throws<InvalidOperationException>(fun () -> action ())

                error.Message |> should equal "catalog unavailable"

            fails (fun () -> (Services.scanForDifferences empty).GetAwaiter().GetResult() |> ignore)

            fails (fun () ->
                (Services.createNewGraceStatusFile empty Services.parseResult).GetAwaiter().GetResult()
                |> ignore)

            fails (fun () -> (Services.updateWorkingDirectory empty empty Array.empty ReferenceId.Empty "failure").GetAwaiter().GetResult()))

    /// An empty catalog leaves ordinary files eligible.
    [<Test>]
    let ``empty catalog keeps ordinary scan results`` () =
        withTempRepo (fun root _ ->
            use _catalog = Services.beginLibraryCatalog (fun _ -> System.Threading.Tasks.Task.FromResult Array.empty)
            File.WriteAllText(Path.Combine(root, "ordinary.txt"), "edit")

            let changes = (Services.scanForDifferences (status [] [])).GetAwaiter().GetResult()

            changes
            |> Seq.map (fun change -> string change.RelativePath)
            |> Seq.toList
            |> should equal [ "ordinary.txt" ])

    /// Proves ignored user bytes at a target file can never be planned for replacement.
    [<Test>]
    let ``topology rejects ignored target file without changing distinct user bytes`` () =
        withTempRepo (fun root configuration ->
            let targetPath = Path.Combine(root, "protected.txt")
            let userBytes = Encoding.UTF8.GetBytes("ignored user bytes must survive")
            File.WriteAllBytes(targetPath, userBytes)
            configuration.GraceFileIgnoreEntries <- [| "protected.txt" |]
            Services.clearShouldIgnoreCache ()

            let preparedManifest = manifest [ targetFile "protected.txt" (Encoding.UTF8.GetBytes("selected bytes")) ]
            let before = snapshotTree root
            let result = plan (status [] []) preparedManifest

            match result with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "protected.txt")
            | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("Ignored target bytes must reject before any mutation can be planned.")

            File.ReadAllBytes(targetPath) |> should equal userBytes

            snapshotTree root |> should equal before)

    /// Proves a configured Library namespace can never become a version-controlled Branch/WDU target.
    [<Test>]
    let ``topology rejects target beneath Library before mutation`` () =
        withTempRepo (fun root _ ->
            let libraryDirectory = Path.Combine(root, "library")

            Directory.CreateDirectory(libraryDirectory) |> ignore

            let existingPath = Path.Combine(libraryDirectory, "remote.txt")
            let existingBytes = Encoding.UTF8.GetBytes("remote-owned bytes")
            File.WriteAllBytes(existingPath, existingBytes)
            use _libraryPolicy = Services.beginLibraryPolicy [| "library" |]

            let preparedManifest =
                manifest
                    [
                        targetFile "library/remote.txt" (Encoding.UTF8.GetBytes("version-controlled bytes"))
                    ]

            let before = snapshotTree root

            match plan (status [] []) preparedManifest with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "library")
            | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("A Library target must reject before WDU mutation planning.")

            File.ReadAllBytes(existingPath) |> should equal existingBytes

            snapshotTree root |> should equal before)

    /// Proves absent targets and verified tracked matches make a complete materialization plan without destructive actions.
    [<Test>]
    let ``topology retains matching tracked files and plans absent files and directories`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let matchingBytes = Encoding.UTF8.GetBytes("matching")
            File.WriteAllBytes(Path.Combine(root, "matching.txt"), matchingBytes)

            let currentStatus = status [] [ trackedFile "matching.txt" matchingBytes ]

            let preparedManifest =
                manifest
                    [
                        targetFile "matching.txt" matchingBytes
                        WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "src")
                        targetFile "src/new.txt" (Encoding.UTF8.GetBytes("new"))
                    ]

            match plan currentStatus preparedManifest with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should
                    equal
                    [
                        WorkingDirectoryUpdate.Topology.EnsureDirectory(RelativePath "src")
                        WorkingDirectoryUpdate.Topology.CopyVerifiedFile(RelativePath "src/new.txt")
                    ]
            | WorkingDirectoryUpdate.Topology.Rejected _ -> Assert.Fail("Expected a safe absent/matching plan."))

    /// Proves tracked target files with a different verified version are copied without inventing a removal action.
    [<Test>]
    let ``topology copies a tracked target file when its verified bytes differ`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let localBytes = Encoding.UTF8.GetBytes("old tracked bytes")
            let selectedBytes = Encoding.UTF8.GetBytes("selected replacement bytes")
            File.WriteAllBytes(Path.Combine(root, "replace.txt"), localBytes)

            let currentStatus = status [] [ trackedFile "replace.txt" localBytes ]

            match plan currentStatus (manifest [ targetFile "replace.txt" selectedBytes ]) with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should equal [ WorkingDirectoryUpdate.Topology.CopyVerifiedFile(RelativePath "replace.txt") ]
            | WorkingDirectoryUpdate.Topology.Rejected _ -> Assert.Fail("Expected tracked file replacement plan."))

    /// Proves tracked replacement and directory-to-file transitions name all tracked removals before copying target bytes.
    [<Test>]
    let ``topology orders tracked directory to file replacement deepest first`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "replace", "nested")) |> ignore

            File.WriteAllText(Path.Combine(root, "replace", "nested", "old.txt"), "old")

            let currentStatus = status [ "replace"; "replace/nested" ] [ trackedFile "replace/nested/old.txt" (Encoding.UTF8.GetBytes("old")) ]

            let preparedManifest = manifest [ targetFile "replace" (Encoding.UTF8.GetBytes("new file")) ]

            match plan currentStatus preparedManifest with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should
                    equal
                    [
                        WorkingDirectoryUpdate.Topology.RemoveTrackedFile(RelativePath "replace/nested/old.txt")
                        WorkingDirectoryUpdate.Topology.RemoveTrackedDirectory(RelativePath "replace/nested")
                        WorkingDirectoryUpdate.Topology.RemoveTrackedDirectory(RelativePath "replace")
                        WorkingDirectoryUpdate.Topology.CopyVerifiedFile(RelativePath "replace")
                    ]
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                Assert.Fail(
                    $"Expected tracked directory replacement plan; rejected {WorkingDirectoryUpdate.Topology.Rejection.path rejection} as {WorkingDirectoryUpdate.Topology.Rejection.classification rejection}."
                ))

    /// Proves directory targets replace tracked files before shallow directory creation.
    [<Test>]
    let ``topology removes tracked file before creating target directory`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            File.WriteAllText(Path.Combine(root, "src"), "old file")

            let currentStatus = status [] [ trackedFile "src" (Encoding.UTF8.GetBytes("old file")) ]

            let preparedManifest =
                manifest
                    [
                        WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "src")
                    ]

            match plan currentStatus preparedManifest with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should
                    equal
                    [
                        WorkingDirectoryUpdate.Topology.RemoveTrackedFile(RelativePath "src")
                        WorkingDirectoryUpdate.Topology.EnsureDirectory(RelativePath "src")
                    ]
            | WorkingDirectoryUpdate.Topology.Rejected _ -> Assert.Fail("Expected tracked file replacement plan."))

    /// Proves an already tracked target directory remains in place and produces no deferred work.
    [<Test>]
    let ``topology retains an existing tracked target directory`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "retained")) |> ignore

            let currentStatus = status [ "retained" ] []

            match
                plan
                    currentStatus
                    (manifest
                        [
                            WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "retained")
                        ])
            with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> List.isEmpty
                |> should equal true
            | WorkingDirectoryUpdate.Topology.Rejected _ -> Assert.Fail("Expected tracked target directory retention."))

    /// Proves validated explicit directories produce the same plan when a descendant is enumerated before its parent.
    [<Test>]
    let ``topology planning is independent of explicit directory manifest order`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "nested", "deeper")) |> ignore

            let currentStatus = status [ "nested"; "nested/deeper" ] []

            let parent = WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "nested")

            let child = WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "nested/deeper")

            let plannedActions preparedManifest =
                match plan currentStatus preparedManifest with
                | WorkingDirectoryUpdate.Topology.Planned topologyPlan -> WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                    Assert.Fail(
                        $"Expected explicit directory order to be accepted; rejected {WorkingDirectoryUpdate.Topology.Rejection.path rejection} as {WorkingDirectoryUpdate.Topology.Rejection.classification rejection}."
                    )

                    []

            let childFirstActions = plannedActions (manifest [ child; parent ])
            let parentFirstActions = plannedActions (manifest [ parent; child ])

            childFirstActions |> should equal parentFirstActions

            childFirstActions |> List.isEmpty |> should equal true)

    /// Proves a late eligible descendant makes a retained target directory reject before another planned action can be returned.
    [<Test>]
    let ``topology rejects a late untracked descendant beneath a retained target directory without changing the full tree`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "retained")) |> ignore

            let acceptedStatus = status [ "retained" ] []
            let lateUserPath = Path.Combine(root, "retained", "late-user.txt")
            File.WriteAllText(lateUserPath, "created after accepted status")
            let before = snapshotTree root

            let result =
                plan
                    acceptedStatus
                    (manifest
                        [
                            WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "retained")
                            targetFile "other/new.txt" (Encoding.UTF8.GetBytes("would otherwise materialize"))
                        ])

            match result with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "retained/late-user.txt")

                WorkingDirectoryUpdate.Topology.Rejection.classification rejection
                |> should equal WorkingDirectoryUpdate.Topology.Untracked
            | WorkingDirectoryUpdate.Topology.Planned _ ->
                Assert.Fail("A retained target directory with a late untracked descendant must reject before any later mutation can be planned.")

            snapshotTree root |> should equal before)

    /// Proves a tracked file that became a directory cannot be silently omitted from the tracked removal plan.
    [<Test>]
    let ``topology rejects tracked file actual directory drift without changing the tree`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "former-file")) |> ignore

            let currentStatus = status [] [ trackedFile "former-file" (Encoding.UTF8.GetBytes("tracked file")) ]

            let before = snapshotTree root
            let result = plan currentStatus (manifest [])

            match result with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "former-file")

                WorkingDirectoryUpdate.Topology.Rejection.classification rejection
                |> should equal WorkingDirectoryUpdate.Topology.Untracked
            | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("A tracked file whose actual kind is directory must not be omitted from the plan.")

            snapshotTree root |> should equal before)

    /// Proves a tracked directory that became a file cannot be silently omitted from the tracked removal plan.
    [<Test>]
    let ``topology rejects tracked directory actual file drift without changing the tree`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            File.WriteAllText(Path.Combine(root, "former-directory"), "actual file")
            let currentStatus = status [ "former-directory" ] []
            let before = snapshotTree root
            let result = plan currentStatus (manifest [])

            match result with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "former-directory")

                WorkingDirectoryUpdate.Topology.Rejection.classification rejection
                |> should equal WorkingDirectoryUpdate.Topology.Untracked
            | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("A tracked directory whose actual kind is file must not be omitted from the plan.")

            snapshotTree root |> should equal before)

    /// Proves an ignored descendant blocks a tracked directory-to-file replacement before any action is returned.
    [<Test>]
    let ``topology rejects a tracked directory target file with an ignored descendant`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- [| "replace/user.txt" |]
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "replace", "nested")) |> ignore

            File.WriteAllText(Path.Combine(root, "replace", "nested", "tracked.txt"), "tracked")
            File.WriteAllText(Path.Combine(root, "replace", "user.txt"), "ignored user bytes")

            let currentStatus = status [ "replace"; "replace/nested" ] [ trackedFile "replace/nested/tracked.txt" (Encoding.UTF8.GetBytes("tracked")) ]

            let before = snapshotTree root

            plan currentStatus (manifest [ targetFile "replace" (Encoding.UTF8.GetBytes("selected file")) ])
            |> shouldRejectWithoutTreeChange root before)

    /// Proves target directories reject both ignored and untracked file blockers without deleting user bytes.
    [<Test>]
    let ``topology rejects ignored and untracked files where target directories are required`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- [| "ignored-directory-target" |]
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let ignoredPath = Path.Combine(root, "ignored-directory-target")
            File.WriteAllText(ignoredPath, "ignored user bytes")
            let ignoredBefore = snapshotTree root

            plan
                (status [] [])
                (manifest
                    [
                        WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "ignored-directory-target")
                    ])
            |> shouldRejectWithoutTreeChange root ignoredBefore

            File.Delete(ignoredPath)
            let untrackedPath = Path.Combine(root, "untracked-directory-target")
            File.WriteAllText(untrackedPath, "untracked user bytes")
            let untrackedBefore = snapshotTree root

            plan
                (status [] [])
                (manifest
                    [
                        WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "untracked-directory-target")
                    ])
            |> shouldRejectWithoutTreeChange root untrackedBefore)

    /// Proves an untracked target-file blocker produces a stable rejected path and preserves its exact user bytes.
    [<Test>]
    let ``topology rejects an untracked target file without changing its bytes`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let targetPath = Path.Combine(root, "untracked.txt")
            let userBytes = Encoding.UTF8.GetBytes("untracked user bytes must survive")
            File.WriteAllBytes(targetPath, userBytes)
            let before = snapshotTree root
            let result = plan (status [] []) (manifest [ targetFile "untracked.txt" (Encoding.UTF8.GetBytes("selected")) ])

            match result with
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                WorkingDirectoryUpdate.Topology.Rejection.path rejection
                |> should equal (RelativePath "untracked.txt")

                WorkingDirectoryUpdate.Topology.Rejection.classification rejection
                |> should equal WorkingDirectoryUpdate.Topology.Untracked
            | WorkingDirectoryUpdate.Topology.Planned _ -> Assert.Fail("Expected untracked target-file rejection.")

            File.ReadAllBytes(targetPath) |> should equal userBytes

            snapshotTree root |> should equal before)

    /// Proves implicit directory ancestors are planned shallowest first before later verified file copies.
    [<Test>]
    let ``topology plans implicit target directories shallowest first`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let preparedManifest = manifest [ targetFile "one/two/three.txt" (Encoding.UTF8.GetBytes("selected")) ]

            match plan (status [] []) preparedManifest with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should
                    equal
                    [
                        WorkingDirectoryUpdate.Topology.EnsureDirectory(RelativePath "one")
                        WorkingDirectoryUpdate.Topology.EnsureDirectory(RelativePath "one/two")
                        WorkingDirectoryUpdate.Topology.CopyVerifiedFile(RelativePath "one/two/three.txt")
                    ]
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                Assert.Fail(
                    $"Expected implicit target directory plan; rejected {WorkingDirectoryUpdate.Topology.Rejection.path rejection} as {WorkingDirectoryUpdate.Topology.Rejection.classification rejection}."
                ))

    /// Proves obsolete tracked empty directories are listed deepest first and user descendants prohibit removal.
    [<Test>]
    let ``topology removes obsolete tracked empty directories and rejects unsafe descendants`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "obsolete", "nested")) |> ignore

            let currentStatus = status [ "obsolete"; "obsolete/nested" ] []

            match plan currentStatus (manifest []) with
            | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan
                |> should
                    equal
                    [
                        WorkingDirectoryUpdate.Topology.RemoveTrackedDirectory(RelativePath "obsolete/nested")
                        WorkingDirectoryUpdate.Topology.RemoveTrackedDirectory(RelativePath "obsolete")
                    ]
            | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                Assert.Fail(
                    $"Expected obsolete empty tracked directory removal; rejected {WorkingDirectoryUpdate.Topology.Rejection.path rejection} as {WorkingDirectoryUpdate.Topology.Rejection.classification rejection}."
                )

            File.WriteAllText(Path.Combine(root, "obsolete", "nested", "user.txt"), "user")
            let before = snapshotTree root

            plan currentStatus (manifest []) |> shouldRejectWithoutTreeChange root before)

    /// Proves an ignored descendant blocks obsolete tracked-directory removal and preserves the whole subtree.
    [<Test>]
    let ``topology rejects obsolete tracked directory removal with an ignored descendant`` () =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- [| "obsolete/user.txt" |]
            configuration.GraceDirectoryIgnoreEntries <- Array.empty

            Directory.CreateDirectory(Path.Combine(root, "obsolete", "nested")) |> ignore

            File.WriteAllText(Path.Combine(root, "obsolete", "nested", "tracked.txt"), "tracked")
            File.WriteAllText(Path.Combine(root, "obsolete", "user.txt"), "ignored user bytes")

            let currentStatus =
                status
                    [ "obsolete"; "obsolete/nested" ]
                    [
                        trackedFile "obsolete/nested/tracked.txt" (Encoding.UTF8.GetBytes("tracked"))
                    ]

            let before = snapshotTree root
            let result = plan currentStatus (manifest [])
            shouldRejectWithoutTreeChange root before result)

    /// A tracked folder can be a link into another checkout. Its update has its own lock, so its temporary files must be left alone.
    [<TestCase("linked")>]
    [<TestCase("linked/nested")>]
    let ``topology refuses a leftover temporary file reached through a link`` (directory: string) =
        withTempRepo (fun root configuration ->
            configuration.GraceFileIgnoreEntries <- Array.empty
            configuration.GraceDirectoryIgnoreEntries <- Array.empty
            let link = Path.Combine(root, "linked")
            let otherCheckout = Path.Combine(Path.GetTempPath(), $"grace-wdu-other-{Guid.NewGuid():N}")
            let leftover = $"{directory}/file.txt.wdu-0123456789abcdef0123456789abcdef.gracetmp"

            try
                Directory.CreateDirectory(Path.Combine(otherCheckout, "nested")) |> ignore

                if OperatingSystem.IsWindows() then
                    use mklink = Diagnostics.Process.Start("cmd.exe", $"/c mklink /J \"{link}\" \"{otherCheckout}\"")
                    mklink.WaitForExit()
                else
                    Directory.CreateSymbolicLink(link, otherCheckout) |> ignore

                DirectoryInfo(link).LinkTarget |> should not' (be Null)

                File.WriteAllText(Path.Combine(root, leftover), "still being written")

                let result =
                    plan
                        (status [ "linked"; "linked/nested" ] [])
                        (manifest
                            [
                                WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "linked")
                                WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory(RelativePath "linked/nested")
                            ])

                match result with
                | WorkingDirectoryUpdate.Topology.Rejected rejection ->
                    WorkingDirectoryUpdate.Topology.Rejection.path rejection
                    |> should equal (RelativePath leftover)
                | WorkingDirectoryUpdate.Topology.Planned topologyPlan ->
                    Assert.Fail($"Expected a rejection, got {WorkingDirectoryUpdate.Topology.Plan.actions topologyPlan}.")
            finally
                if Directory.Exists(link) then
                    Directory.Delete(link)

                if Directory.Exists(otherCheckout) then
                    Directory.Delete(otherCheckout, true))
