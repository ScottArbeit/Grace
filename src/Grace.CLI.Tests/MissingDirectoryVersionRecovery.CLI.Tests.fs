namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI.Services
open Grace.Shared
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Reference
open NUnit.Framework
open System
open Grace.Shared.Client.Configuration
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// Proves a save recovers from DirectoryVersions the server no longer has (#1161), through the real CLI capture path
/// (`resolveCliCurrentStateTargetReference`) against a counting fake of Grace Server.
///
/// The fake applies the server's save rules: SaveDirectoryVersions creates entries deepest first, rejects an entry whose
/// child is absent or condemned, and answers with the typed `MissingDirectoryVersionIds` list (leaving out ids in the same
/// request); Reference create rejects an absent or condemned root the same way. Tests make DirectoryVersions missing by
/// removing them from the fake's store, since nothing on `main` reclaims one yet.
[<NonParallelizable>]
module MissingDirectoryVersionRecoveryTests =
    let private correlationId = "missing-directory-version-recovery-tests"

    /// One file in the synthetic working copy, with its bytes.
    type private TestFile = { Path: RelativePath; Bytes: byte array; Version: LocalFileVersion }

    /// Builds a local file version whose hashes are computed from its bytes.
    let private file (path: string) (text: string) =
        let bytes = Encoding.UTF8.GetBytes(text)

        let sha256 =
            SHA256.HashData(bytes)
            |> Convert.ToHexString
            |> fun value -> Sha256Hash(value.ToLowerInvariant())

        let blake3 = Blake3Hash(ContentAddress.computeBlake3Hex bytes)

        {
            Path = RelativePath path
            Bytes = bytes
            Version =
                LocalFileVersion.CreateWithHashes
                    (RelativePath path)
                    sha256
                    blake3
                    false
                    (int64 bytes.Length)
                    (Grace.Shared.Utilities.getCurrentInstant ())
                    true
                    DateTime.UtcNow
        }

    /// Builds a local DirectoryVersion with placeholder hashes; `withRealHashes` computes them.
    let private directory (id: DirectoryVersionId) (path: string) (children: DirectoryVersionId list) (files: TestFile list) =
        LocalDirectoryVersion.CreateWithHashes
            id
            OwnerId.Empty
            OrganizationId.Empty
            RepositoryId.Empty
            (RelativePath path)
            (Sha256Hash "placeholder")
            (Blake3Hash "placeholder")
            (List<DirectoryVersionId>(children))
            (List<LocalFileVersion>(files |> List.map (fun testFile -> testFile.Version)))
            (files |> List.sumBy (fun testFile -> int64 testFile.Bytes.Length))
            DateTime.UtcNow

    /// Computes real directory hashes for a complete local tree with the CLI's own hash code, and returns server copies.
    let private withRealHashes (directories: LocalDirectoryVersion list) =
        applyUploadedFileVersionsToDirectoryVersions Array.empty<FileVersion> directories
        |> Seq.toList

    /// Builds a GraceStatus over a set of local DirectoryVersions.
    let private statusOf (root: LocalDirectoryVersion) (directories: LocalDirectoryVersion list) =
        let index = GraceIndex()

        for directoryVersion in directories do
            index[directoryVersion.DirectoryVersionId] <- directoryVersion

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        }

    /// Counts how many path segments a relative path has, so the fake creates the deepest DirectoryVersions first.
    let private depth (path: RelativePath) =
        let text = (string path).Trim().TrimEnd('/')

        if text = "." || String.IsNullOrEmpty text then
            0
        else
            text.Split('/', StringSplitOptions.RemoveEmptyEntries).Length

    /// A counting fake of the Grace Server routes a save uses.
    type private FakeServer() =
        /// DirectoryVersions the server holds.
        member val Store = Dictionary<DirectoryVersionId, DirectoryVersion>()
        /// DirectoryVersions the server holds but has condemned (DeletedAt set).
        member val Condemned = HashSet<DirectoryVersionId>()
        /// File content the server holds, by BLAKE3 hash.
        member val Content = Dictionary<Blake3Hash, byte array>()
        /// Every SaveDirectoryVersions request.
        member val SaveRequests = List<DirectoryVersion list>()
        /// Every UploadFileVersions request, with the files the server lacked and so received bytes for.
        member val UploadRequests = List<LocalFileVersion list * LocalFileVersion list>()
        /// Every Reference create request's root DirectoryVersionId.
        member val ReferenceRequests = List<DirectoryVersionId>()
        /// Every GetSavedDirectoryVersions request.
        member val SavedReads = List<DirectoryVersionId>()
        /// Every single-DirectoryVersion read, which only recovery makes.
        member val DirectoryReads = List<DirectoryVersionId>()

        /// When set, SaveDirectoryVersions always answers that this DirectoryVersion is missing, as a server that keeps
        /// losing it would.
        member val AlwaysMissing: DirectoryVersionId option = None with get, set

        /// When set, Reference create always answers that this DirectoryVersion is missing from the root's tree.
        member val ReferenceAlwaysMissing: DirectoryVersionId option = None with get, set

        /// File content the server holds only as a manifest, with no whole-file blob, by BLAKE3 hash.
        member val ManifestOnly = Dictionary<Blake3Hash, FileManifest>()

        /// Answers /directory/get gives for an id instead of reading the store, as a misbehaving or stale server would.
        member val ReadOverrides = Dictionary<DirectoryVersionId, Result<DirectoryVersionDto, GraceError>>()

        member this.IsPresent(id: DirectoryVersionId) = this.Store.ContainsKey id && not (this.Condemned.Contains id)

        /// Applies the server's content check: a manifest reference needs the manifest, whole-file content needs the blob.
        member this.HasContent(fileVersion: FileVersion) =
            if
                not (isNull (box fileVersion.ContentReference))
                && fileVersion.ContentReference.ReferenceType = FileContentReferenceType.FileManifest
            then
                this.ManifestOnly.ContainsKey fileVersion.Blake3Hash
                || this.Content.ContainsKey fileVersion.Blake3Hash
            else
                this.Content.ContainsKey fileVersion.Blake3Hash

        /// Applies the server's SaveDirectoryVersions rules.
        member this.SaveDirectoryVersions(directoryVersions: List<DirectoryVersion>) =
            let request = directoryVersions |> Seq.toList
            this.SaveRequests.Add request

            let requestIds = request |> List.map (fun dv -> dv.DirectoryVersionId) |> HashSet

            let missing = List<DirectoryVersionId>()
            let errors = List<string>()

            match this.AlwaysMissing with
            | Some alwaysMissingId ->
                missing.Add alwaysMissingId
                errors.Add("references missing child")
            | None ->
                for directoryVersion in request |> List.sortByDescending (fun dv -> depth dv.RelativePath) do
                    if not (this.Store.ContainsKey directoryVersion.DirectoryVersionId) then
                        let missingChildren =
                            directoryVersion.Directories
                            |> Seq.filter (fun childId -> not (this.IsPresent childId))
                            |> Seq.toList

                        let missingContent =
                            directoryVersion.Files
                            |> Seq.filter (fun fileVersion -> not (this.HasContent fileVersion))
                            |> Seq.toList

                        if not missingChildren.IsEmpty then
                            errors.Add($"DirectoryVersion '{directoryVersion.RelativePath}' references missing child")

                            for childId in missingChildren do
                                if not (requestIds.Contains childId) then
                                    missing.Add childId
                        elif not missingContent.IsEmpty then
                            errors.Add($"DirectoryVersion '{directoryVersion.RelativePath}' has file content missing in storage")
                        else
                            this.Store[directoryVersion.DirectoryVersionId] <- directoryVersion

            if errors.Count = 0 then
                Task.FromResult(Ok())
            else
                let error =
                    GraceError.Create (String.Join("; ", errors)) correlationId
                    |> MissingDirectoryVersions.addTo missing

                Task.FromResult(Error error)

        /// Receives file content the server lacks, from the working copy's bytes.
        member this.UploadFileVersions (localBytes: Dictionary<RelativePath, byte array>) (fileVersions: seq<LocalFileVersion>) =
            let files = fileVersions |> Seq.toList

            let transferred =
                files
                |> List.filter (fun fileVersion ->
                    not (this.Content.ContainsKey fileVersion.Blake3Hash)
                    && not (this.ManifestOnly.ContainsKey fileVersion.Blake3Hash))

            for fileVersion in transferred do
                this.Content[fileVersion.Blake3Hash] <- localBytes[fileVersion.RelativePath]

            this.UploadRequests.Add((files, transferred))

            // The storage path answers with the reference the server holds: a manifest when that is all it has.
            let referenced (fileVersion: LocalFileVersion) =
                let serverFileVersion = fileVersion.ToFileVersion

                match this.ManifestOnly.TryGetValue fileVersion.Blake3Hash with
                | true, manifest -> serverFileVersion.ContentReference <- FileContentReference.FileManifest manifest
                | _ -> ()

                serverFileVersion

            Task.FromResult(Ok(files |> List.map referenced |> List.toArray))

        /// Applies the Reference rules: the Reference actor's root check, then the Reference route's check that its
        /// existing recursive traversal of the root is complete.
        member this.CreateReference(root: LocalDirectoryVersion) =
            this.ReferenceRequests.Add root.DirectoryVersionId

            let treeError (missing: DirectoryVersionId list) =
                GraceError.Create "Reference root DirectoryVersion's tree is missing DirectoryVersions." correlationId
                |> MissingDirectoryVersions.addTo missing

            match this.ReferenceAlwaysMissing, this.IsPresent root.DirectoryVersionId with
            | Some alwaysMissingId, _ -> Task.FromResult(Error(treeError [ alwaysMissingId ]))
            | None, true ->
                match this.Traverse root.DirectoryVersionId with
                | _, [] -> Task.FromResult(Ok(Guid.NewGuid()))
                | _, unreachable -> Task.FromResult(Error(treeError unreachable))
            | None, false ->
                let error =
                    GraceError.Create "Reference root DirectoryVersion does not exist." correlationId
                    |> MissingDirectoryVersions.addTo [ root.DirectoryVersionId ]

                Task.FromResult(Error error)

        /// Applies /directory/get: a held DirectoryVersion's state, with DeletedAt when condemned, or the typed missing
        /// answer naming the queried id.
        member this.GetDirectoryVersion(directoryVersionId: DirectoryVersionId) =
            this.DirectoryReads.Add directoryVersionId

            match this.ReadOverrides.TryGetValue directoryVersionId, this.Store.TryGetValue directoryVersionId with
            | (true, answer), _ -> Task.FromResult answer
            | _, (true, directoryVersion) ->
                let deletedAt =
                    if this.Condemned.Contains directoryVersionId then
                        Some(Grace.Shared.Utilities.getCurrentInstant ())
                    else
                        None

                Task.FromResult(Ok { DirectoryVersionDto.Default with DirectoryVersion = directoryVersion; DeletedAt = deletedAt })
            | _ ->
                let error =
                    GraceError.Create "The directory was not found." correlationId
                    |> MissingDirectoryVersions.addTo [ directoryVersionId ]

                Task.FromResult(Error error)

        /// Returns the previous root's recursive DirectoryVersions, or the typed missing answer when the root is gone.
        member this.GetSavedDirectoryVersions(rootId: DirectoryVersionId) =
            this.SavedReads.Add rootId

            if not (this.Store.ContainsKey rootId) then
                let error =
                    GraceError.Create "The directory was not found." correlationId
                    |> MissingDirectoryVersions.addTo [ rootId ]

                Task.FromResult(Error error)
            else
                let found = List<DirectoryVersion>()

                let rec visit id =
                    match this.Store.TryGetValue id with
                    | true, directoryVersion ->
                        found.Add directoryVersion
                        directoryVersion.Directories |> Seq.iter visit
                    | _ -> ()

                visit rootId
                Task.FromResult(Ok(found.ToArray()))

        /// Walks the stored graph from a root, returning every reachable DirectoryVersion and every id it could not reach.
        member this.Traverse(rootId: DirectoryVersionId) =
            let reached = List<DirectoryVersion>()
            let unreachable = List<DirectoryVersionId>()

            let rec visit id =
                if this.IsPresent id then
                    let directoryVersion = this.Store[id]
                    reached.Add directoryVersion
                    directoryVersion.Directories |> Seq.iter visit
                else
                    unreachable.Add id

            visit rootId
            reached |> Seq.toList, unreachable |> Seq.toList

    /// Counts the local-only calls a save makes.
    type private LocalCounters() =
        member val EnsureCalls = List<RelativePath>()
        member val FreshIds = List<DirectoryVersionId>()
        member val AppliedStatuses = List<GraceStatus * LocalDirectoryVersion list>()
        /// The local status revision a conditional write compares against.
        member val StatusRevision = 7L with get, set
        /// Simulates another writer, such as `grace watch`, committing local status just before a conditional write.
        member val ConcurrentStatusWrite = false with get, set

    /// The synthetic working copy: root ".", child "a", unchanged grandchild "a/b", and sibling "c".
    type private Fixture =
        {
            Server: FakeServer
            Counters: LocalCounters
            LocalBytes: Dictionary<RelativePath, byte array>
            UnavailableLocally: HashSet<RelativePath>
            PreviousStatus: GraceStatus
            UpdatedStatus: GraceStatus
            NewDirectoryVersions: List<LocalDirectoryVersion>
            Differences: List<FileSystemDifference>
            ChangedFiles: LocalFileVersion list
            GrandchildId: DirectoryVersionId
            ChildId: DirectoryVersionId
            NewChildId: DirectoryVersionId
            SiblingId: DirectoryVersionId
            PreviousRootId: DirectoryVersionId
            NewRootId: DirectoryVersionId
            GrandchildFile: TestFile
        }

    /// Builds a working copy whose previous save (root -> a -> a/b, and c) is fully on the server, and whose next save
    /// changes a file in "a", so "a" and the root get new DirectoryVersions while "a/b" and "c" stay unchanged.
    let private fixtureWithChildFiles (extraChildFiles: TestFile list) =
        let grandchildFile = file "a/b/grand.txt" "grandchild bytes that stay the same"
        let siblingFile = file "c/sibling.txt" "sibling bytes"
        let childFileBefore = file "a/child.txt" "child bytes before"
        let childFileAfter = file "a/child.txt" "child bytes after the edit"
        let rootFile = file "root.txt" "root bytes"

        let grandchildId = Guid.NewGuid()
        let childId = Guid.NewGuid()
        let siblingId = Guid.NewGuid()
        let previousRootId = Guid.NewGuid()
        let newChildId = Guid.NewGuid()
        let newRootId = Guid.NewGuid()

        let grandchild = directory grandchildId "a/b" [] [ grandchildFile ]
        let sibling = directory siblingId "c" [] [ siblingFile ]
        let child = directory childId "a" [ grandchildId ] (childFileBefore :: extraChildFiles)
        let previousRoot = directory previousRootId "." [ childId; siblingId ] [ rootFile ]

        let server = FakeServer()

        for stored in withRealHashes [ previousRoot; child; grandchild; sibling ] do
            server.Store[stored.DirectoryVersionId] <- stored

        for testFile in [ grandchildFile; siblingFile; childFileBefore; rootFile ] @ extraChildFiles do
            server.Content[testFile.Version.Blake3Hash] <- testFile.Bytes

        let previousStatus = statusOf previousRoot [ previousRoot; child; grandchild; sibling ]

        // The next save: "a/child.txt" changed, so "a" and the root are new; "a/b" and "c" keep their ids.
        let newChild = directory newChildId "a" [ grandchildId ] (childFileAfter :: extraChildFiles)
        let newRoot = directory newRootId "." [ newChildId; siblingId ] [ rootFile ]

        withRealHashes [ newRoot; newChild; grandchild; sibling ] |> ignore

        let updatedStatus = statusOf newRoot [ newRoot; newChild; grandchild; sibling ]

        let localBytes = Dictionary<RelativePath, byte array>()

        for testFile in [ grandchildFile; siblingFile; childFileAfter; rootFile ] @ extraChildFiles do
            localBytes[testFile.Path] <- testFile.Bytes

        {
            Server = server
            Counters = LocalCounters()
            LocalBytes = localBytes
            UnavailableLocally = HashSet<RelativePath>()
            PreviousStatus = previousStatus
            UpdatedStatus = updatedStatus
            NewDirectoryVersions = List<LocalDirectoryVersion>([ newChild; newRoot ])
            Differences =
                List<FileSystemDifference>(
                    [
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File (RelativePath "a/child.txt")
                    ]
                )
            ChangedFiles = [ childFileAfter.Version ]
            GrandchildId = grandchildId
            ChildId = childId
            NewChildId = newChildId
            SiblingId = siblingId
            PreviousRootId = previousRootId
            NewRootId = newRootId
            GrandchildFile = grandchildFile
        }

    /// The standard working copy.
    let private fixture () = fixtureWithChildFiles []

    /// The same working copy, but the next save changes a file in "c": the root and "c" get new DirectoryVersions while
    /// "a" and "a/b" are unchanged, so the new root points at the existing "a". Returns the new "c" id too.
    let private siblingChangeFixture () =
        let baseFixture = fixture ()
        let siblingFileAfter = file "c/sibling.txt" "sibling bytes after the edit"
        let newSiblingId = Guid.NewGuid()
        let newRootId = Guid.NewGuid()
        let previousStatus = baseFixture.PreviousStatus
        let previousRoot = getRootDirectoryVersion previousStatus
        let child = previousStatus.Index[baseFixture.ChildId]
        let grandchild = previousStatus.Index[baseFixture.GrandchildId]
        let newSibling = directory newSiblingId "c" [] [ siblingFileAfter ]

        let newRoot =
            LocalDirectoryVersion.CreateWithHashes
                newRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                (RelativePath ".")
                (Sha256Hash "placeholder")
                (Blake3Hash "placeholder")
                (List<DirectoryVersionId>([ baseFixture.ChildId; newSiblingId ]))
                (List<LocalFileVersion>(previousRoot.Files))
                previousRoot.Size
                DateTime.UtcNow

        withRealHashes [ newRoot; newSibling; child; grandchild ] |> ignore

        baseFixture.LocalBytes[siblingFileAfter.Path] <- siblingFileAfter.Bytes

        { baseFixture with
            UpdatedStatus = statusOf newRoot [ newRoot; child; grandchild; newSibling ]
            NewDirectoryVersions = List<LocalDirectoryVersion>([ newSibling; newRoot ])
            Differences =
                List<FileSystemDifference>(
                    [
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File (RelativePath "c/sibling.txt")
                    ]
                )
            ChangedFiles = [ siblingFileAfter.Version ]
            NewChildId = Guid.Empty
            NewRootId = newRootId
        },
        newSiblingId

    /// Builds the capture operations over the fake server and the fixture's local bytes.
    let private operationsFor (fixture: Fixture) (differences: List<FileSystemDifference>) =
        let branchDto = { BranchDto.Default with SaveEnabled = true }

        {
            GetBranch = fun () -> Task.FromResult(Ok(GraceReturnValue.Create branchDto correlationId))
            GetGraceWatchStatus = fun () -> Task.FromResult(None)
            ReadGraceStatus = fun () -> Task.FromResult(fixture.PreviousStatus)
            ScanForDifferences = fun _ -> Task.FromResult(differences)
            CopyUpdatedFilesToObjectCache = fun _ -> Task.FromResult(Seq.empty<LocalFileVersion>)
            BuildUpdatedGraceStatus =
                fun previous _ ->
                    if differences.Count = 0 then
                        Task.FromResult(previous, List<LocalDirectoryVersion>())
                    else
                        Task.FromResult(fixture.UpdatedStatus, fixture.NewDirectoryVersions)
            UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
            GetSavedDirectoryVersions = fun previous -> fixture.Server.GetSavedDirectoryVersions previous.RootDirectoryId
            UploadDirectoryVersions = fixture.Server.SaveDirectoryVersions
            ApplyGraceStatusIncremental =
                fun status directories _ ->
                    fixture.Counters.AppliedStatuses.Add((status, directories |> Seq.toList))
                    Task.FromResult(())
            ReadGraceStatusWithRevision = fun () -> Task.FromResult((fixture.PreviousStatus, fixture.Counters.StatusRevision))
            ApplyGraceStatusIncrementalIfRevision =
                fun expected status directories _ ->
                    let counters = fixture.Counters

                    if counters.ConcurrentStatusWrite then
                        counters.StatusRevision <- counters.StatusRevision + 1L

                    if expected <> counters.StatusRevision then
                        Task.FromResult(Error counters.StatusRevision)
                    else
                        counters.AppliedStatuses.Add((status, directories |> Seq.toList))
                        counters.StatusRevision <- counters.StatusRevision + 1L
                        Task.FromResult(Ok counters.StatusRevision)
            CreateSaveReference = fun root _ -> fixture.Server.CreateReference root
            EnsureLocalFileContent =
                fun fileVersion ->
                    fixture.Counters.EnsureCalls.Add fileVersion.RelativePath
                    Task.FromResult(not (fixture.UnavailableLocally.Contains fileVersion.RelativePath))
            NewDirectoryVersionId =
                fun () ->
                    let id = Guid.NewGuid()
                    fixture.Counters.FreshIds.Add id
                    id
            GetDirectoryVersion = fixture.Server.GetDirectoryVersion
        }

    /// Runs one save through the real CLI capture path.
    let private save (fixture: Fixture) (differences: List<FileSystemDifference>) =
        (resolveCliCurrentStateTargetReference (operationsFor fixture differences) None "save" correlationId).GetAwaiter().GetResult()

    /// A running `grace watch` reporting a clean working tree at the given root.
    let private watchStatusAt (root: DirectoryVersionId) (status: GraceStatus) : GraceWatchStatus =
        {
            UpdatedAt = Grace.Shared.Utilities.getCurrentInstant ()
            IsStartupClaim = false
            RepositoryId = RepositoryId.Empty
            RepositoryName = RepositoryName "repository"
            BranchId = BranchId.Empty
            BranchName = BranchName "main"
            ConfigurationVersionId = Guid.Empty
            RootDirectory = "."
            HasPendingWatchWork = false
            IsWorkingTreeClean = true
            RootDirectoryId = root
            RootDirectorySha256Hash = status.RootDirectorySha256Hash
            RootDirectoryBlake3Hash = status.RootDirectoryBlake3Hash
            LastFileUploadInstant = NodaTime.Instant.MinValue
            LastDirectoryVersionInstant = NodaTime.Instant.MinValue
            DirectoryIds = HashSet<DirectoryVersionId>(status.Index.Keys)
        }

    /// Runs an action with a temporary repository configuration, because the watch path reads repository ids from it.
    let internal withTemporaryConfiguration (action: unit -> 'T) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-missing-directory-versions-{Guid.NewGuid():N}")
        let previousDirectory = Environment.CurrentDirectory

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
            configuration.GraceDirectory <- Path.Combine(root, Constants.GraceConfigDirectory)
            configuration.ObjectDirectory <- Path.Combine(configuration.GraceDirectory, Constants.GraceObjectsDirectory)
            configuration.GraceStatusFile <- Path.Combine(configuration.GraceDirectory, Constants.GraceLocalStateDbFileName)
            configuration.GraceObjectCacheFile <- configuration.GraceStatusFile
            configuration.ConfigurationDirectory <- configuration.GraceDirectory

            Directory.CreateDirectory(configuration.ConfigurationDirectory) |> ignore

            saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration
            resetConfiguration ()
            action ()
        finally
            Environment.CurrentDirectory <- previousDirectory

            resetConfiguration ()

            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// Runs one save through the real CLI capture path while `grace watch` reports the given root.
    let private saveWithWatch (fixture: Fixture) (watchRoot: DirectoryVersionId) =
        let operations =
            { operationsFor fixture (List<FileSystemDifference>()) with
                GetGraceWatchStatus = fun () -> Task.FromResult(Some(watchStatusAt watchRoot fixture.PreviousStatus))
            }

        withTemporaryConfiguration (fun () -> (resolveCliCurrentStateTargetReference operations None "save" correlationId).GetAwaiter().GetResult())

    /// Returns the stored DirectoryVersion at a path among those reachable from a root.
    let private atPath (reached: DirectoryVersion list) (path: string) =
        reached
        |> List.find (fun directoryVersion -> string directoryVersion.RelativePath = path)

    /// Proofs 1-5: a missing, unchanged grandchild is rebuilt with a fresh id; fresh ids run up its ancestor path through
    /// the root; file bytes and hashes are unchanged; the sibling keeps its id; and the stored Reference reaches the whole
    /// replacement graph.
    [<Test>]
    let ``a save recovers a missing unchanged grandchild with fresh ancestor ids and an intact sibling`` () =
        let fixture = fixture ()
        // The server lost the grandchild and its bytes.
        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.Server.Content.Remove fixture.GrandchildFile.Version.Blake3Hash
        |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            // One failed save, then exactly one retry.
            fixture.Server.SaveRequests.Count |> should equal 2

            // The Reference names a fresh root, and the stored graph reaches every DirectoryVersion under it.
            fixture.Server.ReferenceRequests.Count |> should equal 1

            let referencedRoot = fixture.Server.ReferenceRequests[0]

            captured.RootDirectoryId |> should equal referencedRoot

            let reached, unreachable = fixture.Server.Traverse referencedRoot
            unreachable |> should be Empty

            reached
            |> List.map (fun directoryVersion -> string directoryVersion.RelativePath)
            |> List.sort
            |> should equal [ "."; "a"; "a/b"; "c" ]

            let root = atPath reached "."
            let child = atPath reached "a"
            let grandchild = atPath reached "a/b"
            let sibling = atPath reached "c"

            // Fresh ids along the grandchild's whole ancestor path through the root; none revives an old id.
            for (rebuilt, oldIds) in
                [
                    grandchild, [ fixture.GrandchildId ]
                    child, [ fixture.ChildId; fixture.NewChildId ]
                    root, [ fixture.PreviousRootId; fixture.NewRootId ]
                ] do
                oldIds |> should not' (contain rebuilt.DirectoryVersionId)

                fixture.Counters.FreshIds |> should contain rebuilt.DirectoryVersionId

            // The retry resends no id the server reported missing.
            fixture.Server.SaveRequests[1]
            |> List.map (fun dv -> dv.DirectoryVersionId)
            |> should not' (contain fixture.GrandchildId)

            // The unaffected sibling keeps its id, and the server got no new copy of it.
            sibling.DirectoryVersionId |> should equal fixture.SiblingId

            fixture.Server.SaveRequests
            |> Seq.collect id
            |> Seq.map (fun dv -> string dv.RelativePath)
            |> should not' (contain "c")

            // Same file bytes and hashes; only the bytes the server lacked were uploaded.
            let storedFile = grandchild.Files |> Seq.exactlyOne

            storedFile.Sha256Hash |> should equal fixture.GrandchildFile.Version.Sha256Hash

            storedFile.Blake3Hash |> should equal fixture.GrandchildFile.Version.Blake3Hash

            fixture.Server.Content[storedFile.Blake3Hash]
            |> should equal fixture.GrandchildFile.Bytes

            let transferred =
                fixture.Server.UploadRequests
                |> Seq.collect snd
                |> Seq.map (fun fileVersion -> string fileVersion.RelativePath)
                |> Seq.toList

            transferred |> should equal [ "a/child.txt"; "a/b/grand.txt" ]

            // Directory hashes are unchanged by the rebuild.
            let localRoot = getRootDirectoryVersion fixture.UpdatedStatus

            root.Sha256Hash |> should equal localRoot.Sha256Hash

            root.Blake3Hash |> should equal localRoot.Blake3Hash

            // Local status now names the replacement graph.
            let appliedStatus, appliedDirectories = fixture.Counters.AppliedStatuses |> Seq.exactlyOne

            appliedStatus.RootDirectoryId |> should equal root.DirectoryVersionId

            appliedStatus.Index.ContainsKey fixture.GrandchildId |> should equal false

            appliedStatus.Index.ContainsKey grandchild.DirectoryVersionId
            |> should equal true

            appliedStatus.Index.ContainsKey fixture.SiblingId |> should equal true

            appliedDirectories
            |> List.map (fun dv -> dv.DirectoryVersionId)
            |> should contain grandchild.DirectoryVersionId

    /// Proof 6: when the working copy no longer has a file the rebuild needs, the save fails, names the path, uploads
    /// nothing, and creates no Reference.
    [<Test>]
    let ``a save that cannot rebuild a missing DirectoryVersion names the unavailable paths and creates no Reference`` () =
        let fixture = fixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.UnavailableLocally.Add(fixture.GrandchildFile.Path) |> ignore

        match save fixture fixture.Differences with
        | Ok _ -> Assert.Fail("Expected the save to fail when local content is gone.")
        | Error error ->
            error.Error |> should contain "a/b/grand.txt"

            // The message states what is true: no Reference and no local status change. The save's own changed-file
            // upload already reached the server and stays there unreferenced, so the message must not claim nothing was
            // saved.
            error.Error |> should contain "stopped before creating a Reference"

            error.Error |> should not' (contain "Nothing was saved")

            fixture.Server.Content.ContainsKey(fixture.ChangedFiles.Head.Blake3Hash)
            |> should equal true

            fixture.Server.SaveRequests.Count |> should equal 1

            fixture.Server.ReferenceRequests |> should be Empty

            fixture.Counters.AppliedStatuses |> should be Empty

            fixture.Counters.FreshIds |> should be Empty
            // Only the save's own changed-file upload ran; recovery uploaded nothing.
            fixture.Server.UploadRequests.Count |> should equal 1

    /// Proof 7: recovery retries exactly once; a second missing answer ends the save without a Reference.
    [<Test>]
    let ``a save retries exactly once and fails when the retry is also missing DirectoryVersions`` () =
        let fixture = fixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.Server.AlwaysMissing <- Some fixture.GrandchildId

        match save fixture fixture.Differences with
        | Ok _ -> Assert.Fail("Expected the save to fail after its one retry.")
        | Error _ ->
            fixture.Server.SaveRequests.Count |> should equal 2

            fixture.Server.ReferenceRequests |> should be Empty

            fixture.Counters.AppliedStatuses |> should be Empty

    /// Proof 8: a healthy save makes exactly the calls it made before recovery existed, and no recovery work.
    [<Test>]
    let ``a healthy save makes no extra server calls and no recovery work`` () =
        let fixture = fixture ()

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected a healthy save to succeed, got: {error.Error}")
        | Ok captured ->
            fixture.Server.SavedReads.Count |> should equal 1

            fixture.Server.SaveRequests.Count |> should equal 1

            fixture.Server.UploadRequests.Count |> should equal 1

            fixture.Server.ReferenceRequests.Count |> should equal 1

            fixture.Counters.EnsureCalls |> should be Empty
            fixture.Counters.FreshIds |> should be Empty
            fixture.Server.DirectoryReads |> should be Empty

            captured.RootDirectoryId |> should equal fixture.NewRootId

            fixture.Server.SaveRequests[0]
            |> List.map (fun dv -> dv.DirectoryVersionId)
            |> List.sort
            |> should equal (List.sort [ fixture.NewChildId; fixture.NewRootId ])

    /// A save whose previous root the server reclaimed (the expired-Save case) does not fail on the read of its previous
    /// root: the save's own answer names what is missing, and recovery rebuilds only that and its ancestors.
    [<Test>]
    let ``a save whose previous root is gone rebuilds only what is missing and keeps the surviving sibling`` () =
        let fixture = fixture ()
        // The previous Save was reclaimed top-down: root, "a", and "a/b" are gone; "c" is held elsewhere.
        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.SaveRequests.Count |> should equal 2

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty
            reached.Length |> should equal 4

            for path in [ "."; "a"; "a/b" ] do
                fixture.Counters.FreshIds
                |> should contain (atPath reached path).DirectoryVersionId

            (atPath reached "c").DirectoryVersionId |> should equal fixture.SiblingId

    /// A save with no local changes whose root the server reclaimed rebuilds the tree, then retries the Reference once.
    [<Test>]
    let ``a save with no changes whose root is gone rebuilds the tree and retries the Reference once`` () =
        let fixture = fixture ()

        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        match save fixture (List<FileSystemDifference>()) with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Server.ReferenceRequests[0] |> should equal fixture.PreviousRootId

            fixture.Server.ReferenceRequests[1] |> should equal captured.RootDirectoryId

            fixture.Server.SaveRequests.Count |> should equal 1

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            // Every DirectoryVersion under the missing root is read once to classify it; the surviving "c" is reused.
            fixture.Server.DirectoryReads
            |> Seq.sort
            |> Seq.toList
            |> should equal (List.sort [ fixture.ChildId; fixture.GrandchildId; fixture.SiblingId ])

            (atPath reached "c").DirectoryVersionId |> should equal fixture.SiblingId

            let appliedStatus, _ = fixture.Counters.AppliedStatuses |> Seq.exactlyOne

            appliedStatus.RootDirectoryId |> should equal captured.RootDirectoryId

    /// A clean save while `grace watch` runs takes its root from the watch. When the server no longer has that root, the
    /// save rebuilds the tree from local status with fresh ids, saves once, and retries the Reference once.
    [<Test>]
    let ``a watch save whose root is gone rebuilds the tree from local status and retries the Reference once`` () =
        let fixture = fixture ()

        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        match saveWithWatch fixture fixture.PreviousRootId with
        | Error error -> Assert.Fail($"Expected the watch save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Server.ReferenceRequests[1] |> should equal captured.RootDirectoryId

            fixture.Server.SaveRequests.Count |> should equal 1

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            (atPath reached "c").DirectoryVersionId |> should equal fixture.SiblingId

            let appliedStatus, _ = fixture.Counters.AppliedStatuses |> Seq.exactlyOne

            appliedStatus.RootDirectoryId |> should equal captured.RootDirectoryId

    /// A manual save while `grace watch` runs reads local status to recover, and Watch can write local status before the
    /// recovery writes it. The write must commit only at the revision the recovery read, so it cannot mix two trees.
    [<Test>]
    let ``a watch save recovery does not write local status when another writer moved it`` () =
        let fixture = fixture ()

        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        fixture.Counters.ConcurrentStatusWrite <- true

        match saveWithWatch fixture fixture.PreviousRootId with
        | Ok captured -> Assert.Fail($"Expected the save to report that local status moved, got root {captured.RootDirectoryId}.")
        | Error error ->
            error.Error |> should haveSubstring "local status changed while it ran"

            fixture.Counters.AppliedStatuses |> should be Empty

    /// F1: a save that changes only "c" keeps pointing at the unchanged "a", but the server lost "a/b" under it. The
    /// Reference route's existing traversal finds the gap and answers with the typed id; recovery rebuilds "a/b" and
    /// relinks "a" and the root, keeping the new "c".
    [<Test>]
    let ``a save whose unchanged parent sits above a missing grandchild rebuilds it and relinks its ancestors`` () =
        let fixture, newSiblingId = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.Server.Content.Remove fixture.GrandchildFile.Version.Blake3Hash
        |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Server.SaveRequests.Count |> should equal 2

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            for path, oldIds in
                [
                    "a/b", [ fixture.GrandchildId ]
                    "a", [ fixture.ChildId ]
                    ".", [ fixture.PreviousRootId; fixture.NewRootId ]
                ] do
                let rebuilt = atPath reached path

                oldIds |> should not' (contain rebuilt.DirectoryVersionId)

                fixture.Counters.FreshIds |> should contain rebuilt.DirectoryVersionId

            (atPath reached "c").DirectoryVersionId |> should equal newSiblingId

            fixture.Server.DirectoryReads |> should be Empty

            fixture.Counters.EnsureCalls
            |> Seq.map string
            |> Seq.toList
            |> should equal [ "a/b/grand.txt" ]

    /// A working copy whose previous save is root -> "a" and root -> "b" -> "b/c", and whose next save changes only
    /// "root.txt", so the new root names the unchanged "a" and "b". Returns the fixture and the ids of "a", "b" and "b/c".
    let private mixedGapFixture () =
        let aFile = file "a/a.txt" "a bytes"
        let cFile = file "b/c/c.txt" "b/c bytes"
        let bFile = file "b/b.txt" "b bytes"
        let rootBefore = file "root.txt" "root bytes before"
        let rootAfter = file "root.txt" "root bytes after the edit"

        let aId, bId, cId, previousRootId, newRootId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        let a = directory aId "a" [] [ aFile ]
        let c = directory cId "b/c" [] [ cFile ]
        let b = directory bId "b" [ cId ] [ bFile ]
        let previousRoot = directory previousRootId "." [ aId; bId ] [ rootBefore ]
        let server = FakeServer()

        for stored in withRealHashes [ previousRoot; a; b; c ] do
            server.Store[stored.DirectoryVersionId] <- stored

        for testFile in [ aFile; bFile; cFile; rootBefore ] do
            server.Content[testFile.Version.Blake3Hash] <- testFile.Bytes

        let previousStatus = statusOf previousRoot [ previousRoot; a; b; c ]
        let newRoot = directory newRootId "." [ aId; bId ] [ rootAfter ]
        withRealHashes [ newRoot; a; b; c ] |> ignore

        let localBytes = Dictionary<RelativePath, byte array>()

        for testFile in [ aFile; bFile; cFile; rootAfter ] do
            localBytes[testFile.Path] <- testFile.Bytes

        {
            Server = server
            Counters = LocalCounters()
            LocalBytes = localBytes
            UnavailableLocally = HashSet<RelativePath>()
            PreviousStatus = previousStatus
            UpdatedStatus = statusOf newRoot [ newRoot; a; b; c ]
            NewDirectoryVersions = List<LocalDirectoryVersion>([ newRoot ])
            Differences =
                List<FileSystemDifference>(
                    [
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File (RelativePath "root.txt")
                    ]
                )
            ChangedFiles = [ rootAfter.Version ]
            GrandchildId = cId
            ChildId = aId
            NewChildId = Guid.Empty
            SiblingId = bId
            PreviousRootId = previousRootId
            NewRootId = newRootId
            GrandchildFile = cFile
        },
        (aId, bId, cId)

    /// The directory upload reports the missing child "a"; after that recovery, the Reference step reports "b/c" under
    /// the surviving "b". One save recovers from both: the Reference step's gap gets its own single recovery.
    [<Test>]
    let ``a save recovers when the directory upload and the Reference report different missing DirectoryVersions`` () =
        let fixture, (aId, bId, cId) = mixedGapFixture ()

        for missingId in [ aId; cId ] do
            fixture.Server.Store.Remove missingId |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover from both reports, got: {error.Error}")
        | Ok captured ->
            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            for path, oldIds in [ "a", [ aId ]; "b", [ bId ]; "b/c", [ cId ] ] do
                oldIds |> should not' (contain (atPath reached path).DirectoryVersionId)

            fixture.Server.SaveRequests.Count |> should equal 3

            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Counters.AppliedStatuses.Count |> should equal 1

    /// The Reference step's own recovery is also bounded: when its retry is still missing DirectoryVersions, the save
    /// fails without a third Reference request and writes no local status.
    [<Test>]
    let ``a save fails after one Reference-step recovery when the Reference keeps reporting missing DirectoryVersions`` () =
        let fixture, (aId, _, cId) = mixedGapFixture ()

        fixture.Server.Store.Remove aId |> ignore
        fixture.Server.Store.Remove cId |> ignore
        fixture.Server.ReferenceAlwaysMissing <- Some cId

        match save fixture fixture.Differences with
        | Ok _ -> Assert.Fail("Expected the save to fail after the Reference step's one recovery.")
        | Error error ->
            MissingDirectoryVersions.get error |> should equal [| cId |]

            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Counters.AppliedStatuses |> should be Empty

    /// Runs one of `grace watch`'s automatic saves through the chain its background status update uses.
    let private watchSave (fixture: Fixture) pending save =
        let recoveryOperations =
            {
                SaveDirectoryVersions = save
                EnsureLocalFileContent =
                    fun fileVersion ->
                        fixture.Counters.EnsureCalls.Add fileVersion.RelativePath
                        Task.FromResult(not (fixture.UnavailableLocally.Contains fileVersion.RelativePath))
                UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
                NewDirectoryVersionId =
                    fun () ->
                        let id = Guid.NewGuid()
                        fixture.Counters.FreshIds.Add id
                        id
                GetDirectoryVersion = fixture.Server.GetDirectoryVersion
            }

        // Watch uploads changed files before its status update runs.
        let uploadedFileVersions =
            match (fixture.Server.UploadFileVersions fixture.LocalBytes fixture.ChangedFiles).GetAwaiter().GetResult() with
            | Ok fileVersions -> fileVersions
            | Error error -> failwith error.Error

        (saveWatchChangesWithRecovery
            (ResyncUpload pending)
            recoveryOperations
            fixture.Server.GetSavedDirectoryVersions
            (fun _ -> true)
            (fun _ -> Task.FromResult true)
            (Some fixture.Server.CreateReference)
            fixture.PreviousStatus
            fixture.UpdatedStatus
            fixture.NewDirectoryVersions
            uploadedFileVersions
            correlationId)
            .GetAwaiter()
            .GetResult()

    /// Lose the rebuilt upload reply after storage. A second attempt must use the same child links and root.
    [<TestCase("StatusCode", "ServiceUnavailable")>]
    [<TestCase("TransportFailure", "true")>]
    let ``a watch automatic save reuses a rebuilt upload after a dropped reply`` key value =
        let fixture = fixture ()
        fixture.Server.Store.Remove fixture.GrandchildId |> ignore
        let pending = ref None

        /// Let the fake server store the recovered batch before returning the failure.
        let loseReply versions =
            task {
                let! result = fixture.Server.SaveDirectoryVersions versions

                if fixture.Server.SaveRequests.Count = 2 && Result.isOk result then
                    return Error((GraceError.Create "dropped" correlationId).enhance(key, value))
                else
                    return result
            }

        match watchSave fixture pending loseReply with
        | Error error -> error.Properties[key] |> should equal (box value)
        | _ -> Assert.Fail("The first recovered upload reply should have been lost.")

        fixture.Server.ReferenceRequests.Count |> should equal 0
        let stored = fixture.Server.Store.Count

        match watchSave fixture pending fixture.Server.SaveDirectoryVersions with
        | Ok(Some(outcome, Some _)) ->
            fixture.Server.SaveRequests.Count |> should equal 3
            fixture.Server.Store.Count |> should equal stored
            let ids index = fixture.Server.SaveRequests[index] |> List.map (fun dv -> dv.DirectoryVersionId)
            ids 2 |> should equal (ids 1)
            fixture.Server.ReferenceRequests.Count |> should equal 1

            fixture.Server.ReferenceRequests[0]
            |> should equal outcome.GraceStatus.RootDirectoryId

            let _, missing = fixture.Server.Traverse outcome.GraceStatus.RootDirectoryId
            missing |> should be Empty
        | _ -> Assert.Fail("The retry did not create a Reference.")

    /// Returns the Reference root and final outcome of a Watch save that must have recovered.
    let private watchSaveRecovered (fixture: Fixture) =
        match watchSave fixture (ref None) fixture.Server.SaveDirectoryVersions with
        | Ok(Some(outcome, Some _)) -> outcome
        | Ok other -> failwith $"Expected the Watch save to create a Reference, got: {other}"
        | Error error -> failwith $"Expected the Watch save to recover, got: {error.Error}"

    /// `grace watch`'s automatic save whose previous root the server no longer has proceeds from local status and
    /// rebuilds what its own answer names, instead of dropping the save on the failed previous-tree read.
    [<Test>]
    let ``a watch automatic save whose previous root is gone rebuilds what is missing`` () =
        let fixture = fixture ()

        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        let outcome = watchSaveRecovered fixture

        outcome.Recovered |> should equal true

        fixture.Server.SaveRequests.Count |> should equal 2

        let root = getRootDirectoryVersion outcome.GraceStatus

        fixture.Server.ReferenceRequests
        |> Seq.last
        |> should equal root.DirectoryVersionId

        let reached, unreachable = fixture.Server.Traverse root.DirectoryVersionId
        unreachable |> should be Empty

        for path in [ "."; "a"; "a/b" ] do
            fixture.Counters.FreshIds
            |> should contain (atPath reached path).DirectoryVersionId

        (atPath reached "c").DirectoryVersionId |> should equal fixture.SiblingId

    /// `grace watch`'s automatic save recovers when the directory upload and the Reference each answer with missing
    /// DirectoryVersions, and its outcome carries the rebuilt ids local status must take.
    [<Test>]
    let ``a watch automatic save recovers from the directory upload's and the Reference's missing answers`` () =
        let fixture, (aId, bId, cId) = mixedGapFixture ()

        for missingId in [ aId; cId ] do
            fixture.Server.Store.Remove missingId |> ignore

        let outcome = watchSaveRecovered fixture

        fixture.Server.SaveRequests.Count |> should equal 3

        fixture.Server.ReferenceRequests.Count |> should equal 2

        let root = getRootDirectoryVersion outcome.GraceStatus

        fixture.Server.ReferenceRequests[1] |> should equal root.DirectoryVersionId

        let reached, unreachable = fixture.Server.Traverse root.DirectoryVersionId
        unreachable |> should be Empty

        for path, oldId in [ "a", aId; "b", bId; "b/c", cId ] do
            (atPath reached path).DirectoryVersionId |> should not' (equal oldId)

            outcome.NewDirectoryVersions
            |> Seq.map (fun ldv -> ldv.DirectoryVersionId)
            |> should contain (atPath reached path).DirectoryVersionId

    /// What one save through Watch's background status update did locally.
    type private WatchBackgroundSave = { Result: GraceStatus option; ObjectCacheWrites: List<LocalDirectoryVersion list>; SaveMessages: List<string> }

    /// Runs one save through Watch's background status update, the caller `grace watch` uses, against the fake server.
    /// Watch's confidence in the update follows `trusted`.
    let private watchBackgroundAttempt upload (fixture: Fixture) (trusted: unit -> bool) =
        let objectCacheWrites = List<LocalDirectoryVersion list>()
        let saveMessages = List<string>()

        let recoveryOperations =
            {
                SaveDirectoryVersions = upload
                EnsureLocalFileContent =
                    fun fileVersion ->
                        fixture.Counters.EnsureCalls.Add fileVersion.RelativePath
                        Task.FromResult(not (fixture.UnavailableLocally.Contains fileVersion.RelativePath))
                UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
                NewDirectoryVersionId =
                    fun () ->
                        let id = Guid.NewGuid()
                        fixture.Counters.FreshIds.Add id
                        id
                GetDirectoryVersion = fixture.Server.GetDirectoryVersion
            }

        let clients: Grace.CLI.Command.Watch.WatchSaveClients =
            {
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult((fixture.UpdatedStatus, fixture.NewDirectoryVersions))
                Recovery = recoveryOperations
                ReadSavedTree = fixture.Server.GetSavedDirectoryVersions
                CreateSaveReference =
                    fun root message ->
                        task {
                            saveMessages.Add message

                            match! fixture.Server.CreateReference root with
                            | Ok referenceId -> return Ok(GraceReturnValue.Create (string referenceId) correlationId)
                            | Error error -> return Error error
                        }
                UpdateObjectCache =
                    fun directoryVersions ->
                        objectCacheWrites.Add(directoryVersions |> Seq.toList)
                        Task.FromResult(())
                ApplyGraceStatusIncremental =
                    fun status directoryVersions _ ->
                        fixture.Counters.AppliedStatuses.Add((status, directoryVersions |> Seq.toList))
                        Task.FromResult(())
            }

        // Watch uploads changed files before its status update runs, and records what it uploaded.
        match (fixture.Server.UploadFileVersions fixture.LocalBytes fixture.ChangedFiles).GetAwaiter().GetResult() with
        | Ok fileVersions ->
            for fileVersion in fileVersions do
                Grace.CLI.Command.Watch.recordUploadedFileVersionForWatchTests fileVersion
        | Error error -> failwith error.Error

        try
            let result =
                (Grace.CLI.Command.Watch.updateGraceStatusFromDifferencesWithClientsForWatchTests
                    trusted
                    clients
                    fixture.PreviousStatus
                    fixture.Differences
                    correlationId)
                    .GetAwaiter()
                    .GetResult()

            { Result = result; ObjectCacheWrites = objectCacheWrites; SaveMessages = saveMessages }
        finally
            Grace.CLI.Command.Watch.resetLocalCurrentBranchReferenceEchoLedgerForWatchTests ()

    /// Runs an independent Watch Save in an isolated configuration.
    let private watchBackgroundSave (fixture: Fixture) trusted =
        withTemporaryConfiguration (fun () -> watchBackgroundAttempt fixture.Server.SaveDirectoryVersions fixture trusted)

    /// A notification during the wait invalidates status even when the editor wrote identical bytes.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let WatchSlowDirectoryUpload (edited: bool) =
        withTemporaryConfiguration (fun () ->
            let first, _ = siblingChangeFixture ()
            let mutable now = TimeSpan.Zero
            let mutable sent = List<DirectoryVersion>()
            let finish = TimeSpan.FromSeconds 20.
            let mutable generation = 0
            let edit = file "c/sibling.txt" "edited while waiting"

            let timeout batch =
                sent <- batch
                now <- TimeSpan.FromSeconds 10.
                generation <- generation + 1

                if edited then
                    first.LocalBytes[edit.Path] <- edit.Bytes

                now <- TimeSpan.FromSeconds 15.
                Task.FromResult(Error(GraceError.Create "Timed out" correlationId))

            let failed = watchBackgroundAttempt timeout first (fun () -> generation = 0)
            failed.Result.IsNone |> should equal true
            first.Server.ReferenceRequests.Count |> should equal 0
            let sibling = first.NewDirectoryVersions |> Seq.find (fun dv -> string dv.RelativePath = "c")
            let fresh = sibling.CopyForUpdate()
            fresh.DirectoryVersionId <- Guid.NewGuid()

            if edited then
                fresh.Files[0] <- edit.Version

            let root = (getRootDirectoryVersion first.UpdatedStatus).CopyForUpdate()
            root.DirectoryVersionId <- Guid.NewGuid()
            root.Directories[root.Directories.IndexOf sibling.DirectoryVersionId] <- fresh.DirectoryVersionId

            let next =
                { first with
                    UpdatedStatus = statusOf root [ root; fresh ]
                    NewDirectoryVersions = List<_>([ root; fresh ])
                    ChangedFiles = [ fresh.Files[0] ]
                }

            now <- now + TimeSpan.FromSeconds 1.6
            let count = first.Server.Store.Count
            let mutable retry = List<DirectoryVersion>()

            let upload batch =
                retry <- batch
                // The retry starts before the first request commits. Model the first writer finishing first.
                (now < finish) |> should equal true
                now <- finish

                first.Server.SaveDirectoryVersions(sent).Result
                |> Result.isOk
                |> should equal true

                first.Server.SaveDirectoryVersions batch

            let saved = watchBackgroundAttempt upload next (fun () -> true)
            let ids (batch: List<DirectoryVersion>) = batch |> Seq.map (fun dv -> dv.DirectoryVersionId) |> Set.ofSeq
            (ids retry = ids sent) |> should equal (not edited)

            first.Server.Store.Count
            |> should equal (if edited then count + 4 else count + 2)

            first.Server.ReferenceRequests.Count |> should equal 1

            first.Server.ReferenceRequests[0]
            |> should equal saved.Result.Value.RootDirectoryId

            let stored = first.Server.Store[first.Server.ReferenceRequests[0]]

            let child =
                stored.Directories
                |> Seq.map (fun id -> first.Server.Store[id])
                |> Seq.find (fun dv -> string dv.RelativePath = "c")

            child.Files[0].Blake3Hash |> should equal fresh.Files[0].Blake3Hash)

#if !DEBUG
    /// Exercise the Release SDK deadline against a loopback server that finishes the first write after the client times out.
    [<Test>]
    let WatchSlowDirectoryUploadOverHttp () =
        withTemporaryConfiguration (fun () ->
            let first, _ = siblingChangeFixture ()
            let started, uri = ServerSelection.startListener ()
            use listener = started
            // The SDK closes its first connection before the server can reply.
            listener.IgnoreWriteExceptions <- true
            let key = Constants.EnvironmentVariables.GraceServerUri
            let prior = Environment.GetEnvironmentVariable key
            // An earlier CLI invocation may have installed the SDK token callback. Keep it from starting OIDC discovery.
            let tokenKey = Constants.EnvironmentVariables.GraceToken
            let priorToken = Environment.GetEnvironmentVariable tokenKey
            let token = Grace.Types.PersonalAccessToken.formatToken "watch-loopback" (Guid.NewGuid()) (Array.zeroCreate 32)
            let count = first.Server.Store.Count

            /// Read the whole request before starting the simulated server work.
            let receive () =
                task {
                    let! context = listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds 35.)
                    use reader = new StreamReader(context.Request.InputStream)
                    let! json = reader.ReadToEndAsync()

                    context.Request.Url.AbsolutePath
                    |> should equal "/directory/SaveDirectoryVersions"

                    let request = Utilities.deserialize<Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters> json
                    return context.Response, request.DirectoryVersions
                }

            /// Keep the production SDK request and error conversion on both attempts.
            let upload (batch: List<DirectoryVersion>) =
                task {
                    let! result = saveDirectoryVersions batch correlationId
                    return Result.map ignore result
                }

            try
                Environment.SetEnvironmentVariable(tokenKey, token)
                Environment.SetEnvironmentVariable(key, uri)

                let server =
                    task {
                        let! original, sent = receive ()
                        use originalResponse = original
                        let delay = Task.Delay(TimeSpan.FromSeconds 20.)
                        let retry = receive ()
                        do! delay
                        let! stored = first.Server.SaveDirectoryVersions sent
                        stored |> Result.isOk |> should equal true

                        let payload =
                            GraceReturnValue.Create "saved" correlationId
                            |> Utilities.serialize
                            |> Encoding.UTF8.GetBytes

                        originalResponse.ContentType <- "application/json"
                        originalResponse.Close(payload, false)
                        let! response, repeated = retry
                        use reply = response
                        let! accepted = first.Server.SaveDirectoryVersions repeated
                        accepted |> Result.isOk |> should equal true
                        reply.ContentType <- "application/json"
                        reply.Close(payload, false)
                        return sent, repeated
                    }

                let elapsed = Diagnostics.Stopwatch.StartNew()
                let failed = watchBackgroundAttempt upload first (fun () -> true)
                failed.Result.IsNone |> should equal true
                first.Server.ReferenceRequests.Count |> should equal 0
                let timeout = elapsed.Elapsed
                let child = (first.NewDirectoryVersions |> Seq.find (fun dv -> string dv.RelativePath = "c")).CopyForUpdate()
                let root = (getRootDirectoryVersion first.UpdatedStatus).CopyForUpdate()
                let index = root.Directories.IndexOf child.DirectoryVersionId
                child.DirectoryVersionId <- Guid.NewGuid()
                root.DirectoryVersionId <- Guid.NewGuid()
                root.Directories[index] <- child.DirectoryVersionId
                let next = { first with UpdatedStatus = statusOf root [ root; child ]; NewDirectoryVersions = List<_>([ root; child ]) }
                let saved = watchBackgroundAttempt upload next (fun () -> true)
                let sent, repeated = server.GetAwaiter().GetResult()
                timeout |> should be (greaterThanOrEqualTo (TimeSpan.FromSeconds 14.))
                Utilities.serialize repeated |> should equal (Utilities.serialize sent)
                first.Server.Store.Count |> should equal (count + 2)

                first.Server.ReferenceRequests
                |> Seq.exactlyOne
                |> should equal saved.Result.Value.RootDirectoryId

                TestContext.Progress.WriteLine($"Watch timeout {timeout}, Save completed {elapsed.Elapsed}, {sent.Count} DirectoryVersions, one Reference.")
            finally
                Environment.SetEnvironmentVariable(key, prior)
                Environment.SetEnvironmentVariable(tokenKey, priorToken))
#endif

    /// Checks every file through the Save's Reference, including files omitted from the message.
    [<Test>]
    let ``a watch save keeps all 200 new files when their long paths do not fit in the message`` () =
        let files =
            [
                for index in 1..200 -> file $"{index:D3}-{String('x', 92)}.txt" $"contents of file {index}"
            ]

        let server = FakeServer()
        let previous = directory (Guid.NewGuid()) "." [] []
        let root = directory (Guid.NewGuid()) "." [] files
        server.Store[previous.DirectoryVersionId] <- withRealHashes [ previous ] |> List.exactlyOne
        withRealHashes [ root ] |> ignore

        let localBytes = Dictionary<RelativePath, byte array>()
        let differences = List<FileSystemDifference>()

        for added in files do
            localBytes[added.Path] <- added.Bytes
            differences.Add(FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.File added.Path)

        let bulk =
            { fixture () with
                Server = server
                LocalBytes = localBytes
                PreviousStatus = statusOf previous [ previous ]
                UpdatedStatus = statusOf root [ root ]
                NewDirectoryVersions = List<LocalDirectoryVersion>([ root ])
                Differences = differences
                ChangedFiles = files |> List.map (fun added -> added.Version)
                PreviousRootId = previous.DirectoryVersionId
                NewRootId = root.DirectoryVersionId
            }

        let saved = watchBackgroundSave bulk (fun () -> true)
        saved.Result.IsSome |> should equal true
        let referencedRoot = server.ReferenceRequests |> Seq.exactlyOne
        let reached, missing = server.Traverse referencedRoot
        missing |> should be Empty

        let stored =
            (atPath reached ".").Files
            |> Seq.sortBy (fun entry -> string entry.RelativePath)
            |> Seq.toList

        stored.Length |> should equal 200

        for expected, actual in List.zip files stored do
            actual.RelativePath |> should equal expected.Path

            server.Content[actual.Blake3Hash] |> should equal expected.Bytes

        let message = saved.SaveMessages |> Seq.exactlyOne

        message.Length |> should be (lessThanOrEqualTo 4096)

        let lines = message.Split(Environment.NewLine)
        let listed = lines.Length - 1
        listed |> should be (greaterThan 0)
        listed |> should be (lessThan files.Length)

        for index in 0 .. listed - 1 do
            lines[index] |> should equal $"Add {files[index].Path}"

        lines[listed] |> should equal $"and {files.Length - listed} more files"

    /// Runs one Watch save that changes `c/sibling.txt` and deletes `deletedPaths`, and returns the Save message.
    let private watchSaveMessage (deletedPaths: string seq) =
        let fixture, _ = siblingChangeFixture ()
        let differences = List<FileSystemDifference>(fixture.Differences)

        for path in deletedPaths do
            differences.Add(FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File (RelativePath path))

        let saved = watchBackgroundSave { fixture with Differences = differences } (fun () -> true)
        saved.Result.IsSome |> should equal true
        saved.SaveMessages.Count |> should equal 1
        saved.SaveMessages[0]

    /// Grace Server refuses a Save message over 4,096 characters. A bulk change lists the files that fit and counts the
    /// rest, and a message of exactly 4,096 characters still lists every file.
    [<Test>]
    let ``a watch save message lists changed files up to the server's limit and counts the rest`` () =
        let line path = $"Delete {path}"
        let newLine = Environment.NewLine
        let firstLine = "c/sibling.txt"

        // Brackets and non-English text must arrive unchanged.
        let bulkPaths = [ for index in 1..200 -> $"src/[área] 資料/{index:D3}-{String('x', 80)}.txt" ]

        let bulkLines = (watchSaveMessage bulkPaths).Split(newLine)
        let listed = bulkLines[1 .. bulkLines.Length - 2]

        String.Join(newLine, bulkLines).Length |> should be (lessThanOrEqualTo 4096)

        bulkLines[0] |> should equal firstLine
        listed.Length |> should be (greaterThan 30)

        listed
        |> should equal (bulkPaths |> List.take listed.Length |> List.map line |> List.toArray)

        bulkLines[bulkLines.Length - 1]
        |> should equal $"and {200 - listed.Length} more files"

        // One deleted path that fills the message exactly, followed by nothing.
        let exactPath = String('y', 4096 - firstLine.Length - newLine.Length - (line "").Length)

        watchSaveMessage [ exactPath ]
        |> should equal $"{firstLine}{newLine}{line exactPath}"

        watchSaveMessage [ exactPath + "y" ]
        |> should equal $"{firstLine}{newLine}and 1 more file"

    /// A file event while the first Reference request is in flight costs Watch its confidence in the save. The Reference
    /// answers that a DirectoryVersion is missing, and recovery must not upload the rebuilt DirectoryVersions or send the
    /// replacement Reference after that.
    [<Test>]
    let ``a watch background save stops recovery when confidence is lost during the first Reference request`` () =
        let fixture, _ = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        let saved = watchBackgroundSave fixture (fun () -> fixture.Server.ReferenceRequests.Count = 0)

        saved.Result |> should equal None

        fixture.Server.ReferenceRequests.Count |> should equal 1

        fixture.Server.SaveRequests.Count |> should equal 1

        fixture.Counters.AppliedStatuses |> should be Empty

    /// A file event while the Reference step's rebuilt directory upload is in flight costs Watch its confidence. The
    /// upload then succeeds, and recovery must not send the replacement Reference after that.
    [<Test>]
    let ``a watch background save sends no replacement Reference when confidence is lost during the rebuilt directory upload`` () =
        let fixture, _ = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        // The first directory upload is the save's own; the second is the Reference step's rebuilt one.
        let saved = watchBackgroundSave fixture (fun () -> fixture.Server.SaveRequests.Count < 2)

        fixture.Server.SaveRequests.Count |> should equal 2

        fixture.Server.ReferenceRequests.Count |> should equal 1

        saved.Result |> should equal None

        fixture.Counters.AppliedStatuses |> should be Empty

    /// A file event while the first directory upload is in flight costs Watch its confidence. The upload answers that a
    /// DirectoryVersion is missing, and recovery must not resend its file content, upload rebuilt DirectoryVersions, or
    /// create a Reference after that.
    [<Test>]
    let ``a watch background save stops recovery when confidence is lost during the first directory upload`` () =
        let fixture = fixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.Server.Content.Remove fixture.GrandchildFile.Version.Blake3Hash
        |> ignore

        let uploadsBeforeLoss = ref 0

        let trusted () =
            if fixture.Server.SaveRequests.Count = 0 then
                uploadsBeforeLoss.Value <- fixture.Server.UploadRequests.Count
                true
            else
                false

        let saved = watchBackgroundSave fixture trusted

        // Recovery would resend the grandchild's bytes; no file upload follows the loss of confidence.
        fixture.Server.UploadRequests.Count |> should equal uploadsBeforeLoss.Value

        saved.Result |> should equal None

        fixture.Server.SaveRequests.Count |> should equal 1

        fixture.Server.ReferenceRequests |> should be Empty

        fixture.Counters.AppliedStatuses |> should be Empty

    /// When Watch no longer trusts the update, a save whose previous root is gone must not resend unchanged files for its
    /// incomplete previous tree before its first directory upload.
    [<Test>]
    let ``a watch background save without confidence resends no files for an incomplete previous tree`` () =
        let fixture = fixture ()

        for id in [ fixture.PreviousRootId; fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        let saved = watchBackgroundSave fixture (fun () -> false)

        saved.Result |> should equal None

        fixture.Server.UploadRequests.Count |> should equal 1

        fixture.Server.SaveRequests |> should be Empty

        fixture.Server.ReferenceRequests |> should be Empty

    /// An upload-step recovery leaves the Reference step's DirectoryVersions unchanged, so Watch writes them to the
    /// object cache once.
    [<Test>]
    let ``a watch background save writes the object cache once after an upload-only recovery`` () =
        let fixture = fixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        let saved = watchBackgroundSave fixture (fun () -> true)

        saved.Result |> should not' (equal None)

        fixture.Server.SaveRequests.Count |> should equal 2

        fixture.Server.ReferenceRequests.Count |> should equal 1

        saved.ObjectCacheWrites.Count |> should equal 1

        let _, appliedDirectories = fixture.Counters.AppliedStatuses |> Seq.exactlyOne

        saved.ObjectCacheWrites[0]
        |> List.map (fun ldv -> ldv.DirectoryVersionId)
        |> should equal (appliedDirectories |> List.map (fun ldv -> ldv.DirectoryVersionId))

    /// A Reference-step recovery rebuilds DirectoryVersions after the object cache was written, so Watch writes the
    /// rebuilt ones too.
    [<Test>]
    let ``a watch background save writes the object cache again after a Reference-step recovery`` () =
        let fixture, _ = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        let saved = watchBackgroundSave fixture (fun () -> true)

        saved.Result |> should not' (equal None)
        saved.ObjectCacheWrites.Count |> should equal 2

    /// `branch save`'s upload step can end on the recovery's retry still answering that DirectoryVersions are missing.
    /// The error it renders keeps their ids as `Properties.MissingDirectoryVersionIds`.
    [<Test>]
    let ``branch save upload error keeps the missing DirectoryVersionIds as a property`` () =
        let fixture = fixture ()

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        fixture.Server.AlwaysMissing <- Some fixture.GrandchildId

        let recoveryOperations =
            {
                SaveDirectoryVersions = fixture.Server.SaveDirectoryVersions
                EnsureLocalFileContent = fun _ -> Task.FromResult true
                UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
                NewDirectoryVersionId = fun () -> Guid.NewGuid()
                GetDirectoryVersion = fixture.Server.GetDirectoryVersion
            }

        let failure =
            try
                (Grace.CLI.Command.Branch.uploadSaveDirectoryVersionsWith
                    recoveryOperations
                    fixture.Server.GetSavedDirectoryVersions
                    fixture.PreviousStatus
                    fixture.UpdatedStatus
                    fixture.NewDirectoryVersions
                    Array.empty)
                    .GetAwaiter()
                    .GetResult()
                |> ignore

                None
            with ex ->
                Some ex

        let error =
            match failure with
            | Some ex -> Grace.CLI.Command.Branch.saveFailureError ex correlationId
            | None -> failwith "Expected the upload to fail."

        let parseResult = Grace.CLI.GraceCommand.fullRootCommand.Value.Parse([| "branch"; "save"; "--output"; "Json" |])

        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)

            Grace.CLI.Common.renderOutput parseResult (Error error: GraceResult<string>)
            |> ignore
        finally
            Console.SetOut(originalOut)

        let printed = Grace.Shared.Utilities.deserialize<GraceError>(writer.ToString())

        MissingDirectoryVersions.get printed |> should equal [| fixture.GrandchildId |]

    /// A save that ends on the server's typed missing answer prints `--output Json` as one GraceError, with the server's
    /// plain message in `Error` and the ids in `Properties.MissingDirectoryVersionIds`.
    [<Test>]
    let ``branch save Json output carries the missing DirectoryVersionIds as a property`` () =
        let missingId = Guid.NewGuid()
        let message = "Reference root DirectoryVersion's tree is missing DirectoryVersions."

        // The SDK hands a 400 answer to the CLI as the server's own GraceError.
        let sdkError =
            GraceError.Create message correlationId
            |> MissingDirectoryVersions.addTo [ missingId ]

        let parseResult = Grace.CLI.GraceCommand.fullRootCommand.Value.Parse([| "branch"; "save"; "--output"; "Json" |])

        use writer = new StringWriter()
        let originalOut = Console.Out

        let exitCode =
            try
                Console.SetOut(writer)
                Grace.CLI.Common.renderOutput parseResult (Error sdkError: GraceResult<string>)
            finally
                Console.SetOut(originalOut)

        exitCode |> should equal -1

        let printed = Grace.Shared.Utilities.deserialize<GraceError>(writer.ToString())

        printed.Error |> should equal message

        MissingDirectoryVersions.get printed |> should equal [| missingId |]

    /// F3: when "a" is lost but "a/b" survives, recovery reads "a/b" once, reuses it, and rebuilds only "a" and the root.
    [<Test>]
    let ``a save rebuilds a missing parent and reuses the surviving child under it`` () =
        let fixture, newSiblingId = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.ChildId |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.SaveRequests.Count |> should equal 2

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            (atPath reached "a/b").DirectoryVersionId |> should equal fixture.GrandchildId

            (atPath reached "c").DirectoryVersionId |> should equal newSiblingId

            fixture.Counters.FreshIds
            |> should contain (atPath reached "a").DirectoryVersionId

            fixture.Server.DirectoryReads
            |> Seq.toList
            |> should equal [ fixture.GrandchildId ]

            fixture.Counters.EnsureCalls
            |> Seq.map string
            |> Seq.toList
            |> should equal [ "a/child.txt" ]

    /// F3: when "a" and "a/b" are both lost, the server names only "a"; recovery classifies "a/b" with one read and
    /// rebuilds both before its one retry.
    [<Test>]
    let ``a save classifies a multi-depth loss in one attempt`` () =
        let fixture, newSiblingId = siblingChangeFixture ()

        for id in [ fixture.ChildId; fixture.GrandchildId ] do
            fixture.Server.Store.Remove id |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.SaveRequests.Count |> should equal 2

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            for path in [ "."; "a"; "a/b" ] do
                fixture.Counters.FreshIds
                |> should contain (atPath reached path).DirectoryVersionId

            (atPath reached "c").DirectoryVersionId |> should equal newSiblingId

            fixture.Server.DirectoryReads
            |> Seq.toList
            |> should equal [ fixture.GrandchildId ]

    /// Moves a file's content on the fake server from a whole-file blob to a manifest only, as large files are stored.
    let private storeAsManifestOnly (fixture: Fixture) (fileVersion: LocalFileVersion) =
        fixture.Server.Content.Remove fileVersion.Blake3Hash |> ignore

        fixture.Server.ManifestOnly[fileVersion.Blake3Hash] <- FileManifest.Create($"manifest-{fileVersion.RelativePath}", fileVersion.Size, [])

    /// Returns the stored file at a path among the DirectoryVersions reachable from a root.
    let private storedFile (reached: DirectoryVersion list) (directoryPath: string) (filePath: string) =
        (atPath reached directoryPath).Files
        |> Seq.find (fun fileVersion -> string fileVersion.RelativePath = filePath)

    /// Finding 2: when the previous root is gone, a changed save cannot take an unchanged file's reference from the
    /// previous tree. It resends that file through the storage path, so a manifest-only file keeps its manifest reference
    /// instead of claiming a whole-file blob the server does not have.
    [<Test>]
    let ``a changed save whose previous root is gone keeps a manifest-only file's reference`` () =
        let fixture = fixture ()

        let rootFile =
            (getRootDirectoryVersion fixture.UpdatedStatus).Files
            |> Seq.find (fun fileVersion -> string fileVersion.RelativePath = "root.txt")

        storeAsManifestOnly fixture rootFile

        fixture.Server.Store.Remove fixture.PreviousRootId |> ignore

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to succeed, got: {error.Error}")
        | Ok captured ->
            fixture.Server.SaveRequests.Count |> should equal 1

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            (storedFile reached "." "root.txt").ContentReference.ReferenceType
            |> should equal FileContentReferenceType.FileManifest

            fixture.Counters.EnsureCalls
            |> Seq.map string
            |> Seq.toList
            |> should equal [ "root.txt" ]

    /// Finding 2: watch recovery has no saved tree, so an existing ancestor it relinks resends its files through the
    /// storage path; a manifest-only file keeps its manifest reference and the single retry succeeds.
    [<Test>]
    let ``a watch save that relinks an ancestor keeps its manifest-only file's reference`` () =
        let fixture = fixture ()

        let childFile = fixture.PreviousStatus.Index[fixture.ChildId].Files |> Seq.exactlyOne

        storeAsManifestOnly fixture childFile

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        match saveWithWatch fixture fixture.PreviousRootId with
        | Error error -> Assert.Fail($"Expected the watch save to recover, got: {error.Error}")
        | Ok captured ->
            fixture.Server.ReferenceRequests.Count |> should equal 2

            fixture.Server.SaveRequests.Count |> should equal 1

            let reached, unreachable = fixture.Server.Traverse captured.RootDirectoryId
            unreachable |> should be Empty

            (atPath reached "a").DirectoryVersionId |> should not' (equal fixture.ChildId)

            (storedFile reached "a" "a/child.txt").ContentReference.ReferenceType
            |> should equal FileContentReferenceType.FileManifest

    /// A working copy whose "a" also holds an unchanged large file the server stores only as a manifest, and whose server
    /// lost the old "a" while keeping the previous root, so the previous-tree read answers 200 without "a".
    let private partialPreviousTreeFixture () =
        let largeFile = file "a/large.bin" "large bytes stored only as a manifest"
        let fixture = fixtureWithChildFiles [ largeFile ]
        storeAsManifestOnly fixture largeFile.Version

        fixture.Server.Store.Remove fixture.ChildId |> ignore

        fixture

    /// Asserts the save sent "a/large.bin" with the reference the storage path answered, resending only that file.
    let private assertLargeFileResent (fixture: Fixture) =
        let sentLargeFile =
            fixture.Server.SaveRequests[0]
            |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
            |> Seq.find (fun fileVersion -> string fileVersion.RelativePath = "a/large.bin")

        sentLargeFile.ContentReference.ReferenceType
        |> should equal FileContentReferenceType.FileManifest

        fixture.Counters.EnsureCalls
        |> Seq.map string
        |> Seq.toList
        |> should equal [ "a/large.bin" ]

        fixture.Server.DirectoryReads |> should be Empty

    /// Read the confirmed manifest from SQLite and give the next Save only the reloaded status.
    let private reloadManifestStatus (fixture: Fixture) path reference =
        withTemporaryConfiguration (fun () ->
            let db = (Current()).GraceStatusFile
            let status = fixture.PreviousStatus
            let child = status.Index[fixture.ChildId]

            // Locate the file by path because SQLite can return rows in any order.
            let checkReference (snapshot: GraceStatus) =
                let saved =
                    snapshot.Index[fixture.ChildId].Files
                    |> Seq.find (fun file -> file.RelativePath = path)

                trySavedContentReference fixture.ChildId saved
                |> should equal (Some reference)

                saved

            let roundTrip =
                task {
                    do! Grace.CLI.LocalStateDb.replaceStatusSnapshot db status
                    let! first = Grace.CLI.LocalStateDb.readStatusSnapshot db
                    checkReference first |> ignore
                    do! Grace.CLI.LocalStateDb.applyStatusIncremental db status [ child ] Seq.empty
                    do! Grace.CLI.LocalStateDb.upsertObjectCache db status.Index.Values
                    let! reloaded = Grace.CLI.LocalStateDb.readStatusSnapshot db
                    let saved = checkReference reloaded
                    use connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False")
                    connection.Open()
                    use command = connection.CreateCommand()
                    command.CommandText <- "SELECT saved_content_reference FROM object_cache_directory_files WHERE relative_path = $path;"

                    command.Parameters.AddWithValue("$path", string path)
                    |> ignore

                    command.ExecuteScalar()
                    |> should equal saved.SavedContentReference.Value

                    return reloaded
                }

            try
                roundTrip.GetAwaiter().GetResult()
            finally
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools())

    /// A small file can already have a manifest. Only a matching saved reference can replace the recursive read.
    [<TestCase("known", 0)>]
    [<TestCase("sqlite", 0)>]
    [<TestCase("5000", 0)>]
    [<TestCase("missing", 0)>]
    [<TestCase("stale", 1)>]
    [<TestCase("invalid", 1)>]
    [<TestCase("legacy", 1)>]
    [<TestCase("damaged", 1)>]
    [<TestCase("mismatched", 1)>]
    let ``branch save preserves the exact unchanged manifest across local metadata states`` (state: string, reads: int) =
        let unchanged = file "a/large.bin" "manifest bytes"

        let extra =
            if state = "5000" then
                [ for i in 1..4995 -> file $"a/other-{i}.txt" $"other {i}" ]
            else
                []

        let fixture = fixtureWithChildFiles (unchanged :: extra)
        let hash = unchanged.Version.Blake3Hash
        let size = unchanged.Version.Size
        let block = ContentBlock.Create(hash, 0L, size)
        let draft = FileManifest.Create("", RabinChunking.SuiteName, hash, size, [ block ])
        let manifest = { draft with ManifestAddress = ContentAddress.computeManifestAddressForManifest draft }
        let reference = FileContentReference.FileManifest manifest
        fixture.Server.ManifestOnly[hash] <- manifest
        fixture.Server.Content.Remove hash |> ignore
        let child = fixture.Server.Store[fixture.ChildId]
        child.Files[1].ContentReference <- reference

        for saved in fixture.Server.Store.Values do
            fixture.PreviousStatus.Index[saved.DirectoryVersionId] <- confirmedLocalDirectoryVersion saved DateTime.UtcNow

        let files = fixture.PreviousStatus.Index[fixture.ChildId].Files

        match state with
        | "5000" ->
            // The old content of the edited file will be replaced by this Save's upload.
            files[0] <- { files[0] with SavedContentReference = None }
        | "missing" ->
            fixture.Server.Store.Remove fixture.GrandchildId |> ignore

            fixture.Server.Content.Remove fixture.GrandchildFile.Version.Blake3Hash
            |> ignore
        | "stale" -> files[1] <- withConfirmedReference (Guid.NewGuid()) child.Files[1] files[1]
        | "invalid" ->
            let invalid = unchanged.Version.ToFileVersion
            invalid.ContentReference <- FileContentReference.FileManifest { manifest with ManifestAddress = "invalid" }
            files[1] <- withConfirmedReference fixture.ChildId invalid files[1]
        | "legacy" -> files[1] <- unchanged.Version
        | "damaged" -> files[1] <- { files[1] with SavedContentReference = Some "invalid" }
        | "mismatched" -> files[1] <- { files[1] with SavedContentReference = files[0].SavedContentReference }
        | _ -> ()

        let previousStatus =
            if state = "sqlite" then
                reloadManifestStatus fixture unchanged.Path reference
            else
                fixture.PreviousStatus

        let operations =
            {
                SaveDirectoryVersions = fixture.Server.SaveDirectoryVersions
                EnsureLocalFileContent = fun _ -> Task.FromResult true
                UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
                NewDirectoryVersionId = Guid.NewGuid
                GetDirectoryVersion = fixture.Server.GetDirectoryVersion
            }

        let uploaded =
            match (operations.UploadFileVersions fixture.ChangedFiles).GetAwaiter().GetResult() with
            | Ok versions -> versions
            | Error error -> failwith error.Error

        let outcome =
            (Grace.CLI.Command.Branch.uploadSaveDirectoryVersionsWith
                operations
                fixture.Server.GetSavedDirectoryVersions
                previousStatus
                fixture.UpdatedStatus
                fixture.NewDirectoryVersions
                uploaded)
                .GetAwaiter()
                .GetResult()

        fixture.Server.SavedReads.Count |> should equal reads

        outcome.Recovered |> should equal (state = "missing")

        if state = "missing" then
            fixture.Server.Content.ContainsKey fixture.GrandchildFile.Version.Blake3Hash
            |> should equal true
        else
            fixture.Server.UploadRequests.Count |> should equal 1

        fixture.Server.DirectoryReads |> should be Empty

        let sent =
            fixture.Server.SaveRequests[0]
            |> Seq.collect (fun directory -> directory.Files)
            |> Seq.find (fun f -> f.RelativePath = unchanged.Path)

        sent.ContentReference |> should equal reference

        let updated =
            outcome.NewDirectoryVersions
            |> Seq.find (fun directory -> directory.RelativePath = "a")

        trySavedContentReference updated.DirectoryVersionId updated.Files[1]
        |> should equal (Some reference)


    /// Finding 2 (round 4), capture path: a 200 previous-tree read that leaves out "a" is detected in memory, and the new
    /// "a"'s unchanged manifest-only file is resent instead of being sent as whole-file content the server lacks. The fake
    /// uploader answers with the stored manifest; this proves the resend and the use of its answer, not production manifest
    /// identity or transfer counts.
    [<Test>]
    let ``a changed save whose previous tree read is partial resends the affected unchanged files`` () =
        let fixture = partialPreviousTreeFixture ()

        match save fixture fixture.Differences with
        | Error error -> Assert.Fail($"Expected the save to succeed, got: {error.Error}")
        | Ok _ ->
            fixture.Server.SavedReads.Count |> should equal 1

            fixture.Server.SaveRequests.Count |> should equal 1

            assertLargeFileResent fixture

    /// Finding 2 (round 4), `grace branch save` path: the same partial read is detected before the DirectoryVersion upload.
    [<Test>]
    let ``branch save upload resends the affected unchanged files when the previous tree read is partial`` () =
        let fixture = partialPreviousTreeFixture ()

        let recoveryOperations =
            {
                SaveDirectoryVersions = fixture.Server.SaveDirectoryVersions
                EnsureLocalFileContent =
                    fun fileVersion ->
                        fixture.Counters.EnsureCalls.Add fileVersion.RelativePath
                        Task.FromResult(not (fixture.UnavailableLocally.Contains fileVersion.RelativePath))
                UploadFileVersions = fixture.Server.UploadFileVersions fixture.LocalBytes
                NewDirectoryVersionId =
                    fun () ->
                        let id = Guid.NewGuid()
                        fixture.Counters.FreshIds.Add id
                        id
                GetDirectoryVersion = fixture.Server.GetDirectoryVersion
            }

        let uploadedFileVersions =
            match (fixture.Server.UploadFileVersions fixture.LocalBytes fixture.ChangedFiles).GetAwaiter().GetResult() with
            | Ok fileVersions -> fileVersions
            | Error error -> failwith error.Error

        let outcome =
            (Grace.CLI.Command.Branch.uploadSaveDirectoryVersionsWith
                recoveryOperations
                fixture.Server.GetSavedDirectoryVersions
                fixture.PreviousStatus
                fixture.UpdatedStatus
                fixture.NewDirectoryVersions
                uploadedFileVersions)
                .GetAwaiter()
                .GetResult()

        outcome.Recovered |> should equal false
        fixture.Server.SavedReads.Count |> should equal 1

        fixture.Server.SaveRequests.Count |> should equal 1

        assertLargeFileResent fixture

    /// Runs the "a" missing, "a/b" surviving recovery with the server's answer for "a/b" replaced, and returns the result.
    let private saveWithGrandchildRead (answer: Fixture -> Result<DirectoryVersionDto, GraceError>) =
        let fixture, _ = siblingChangeFixture ()

        fixture.Server.Store.Remove fixture.ChildId |> ignore

        fixture.Server.ReadOverrides[fixture.GrandchildId] <- answer fixture
        fixture, save fixture fixture.Differences

    /// Asserts a recovery stopped after classifying, before any new id, retry, or Reference.
    let private assertStoppedBeforeRebuild (fixture: Fixture) (result: Result<_, GraceError>) =
        match result with
        | Ok _ -> Assert.Fail("Expected recovery to stop.")
        | Error error ->
            error.Error |> should contain "stopped before creating a Reference"

            fixture.Server.SaveRequests.Count |> should equal 1

            fixture.Counters.FreshIds |> should be Empty

            fixture.Server.ReferenceRequests |> should be Empty

    /// Finding 3: a condemned record for a different id is not evidence that the queried DirectoryVersion is gone.
    [<Test>]
    let ``recovery stops when a read returns a condemned record for a different id`` () =
        let fixture, result =
            saveWithGrandchildRead (fun fixture ->
                Ok
                    { DirectoryVersionDto.Default with
                        DirectoryVersion = fixture.Server.Store[fixture.SiblingId]
                        DeletedAt = Some(Grace.Shared.Utilities.getCurrentInstant ())
                    })

        assertStoppedBeforeRebuild fixture result

    /// Finding 3: a typed missing answer must name exactly the queried id; one naming others too is not trusted.
    [<Test>]
    let ``recovery stops when a read's missing answer names other ids too`` () =
        let fixture, result =
            saveWithGrandchildRead (fun fixture ->
                GraceError.Create "The directory was not found." correlationId
                |> MissingDirectoryVersions.addTo [ fixture.GrandchildId; fixture.SiblingId ]
                |> Error)

        assertStoppedBeforeRebuild fixture result

    /// A stale local DirectoryVersion hash must stop recovery before it retries the Save with a different hash.
    [<Test>]
    let ``recovery stops when relinking would change a directory hash`` () =
        let fixture, _ = siblingChangeFixture ()
        let localChild = fixture.UpdatedStatus.Index[fixture.ChildId]
        localChild.Blake3Hash <- ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes "stale child")

        fixture.Server.Store.Remove fixture.GrandchildId |> ignore

        match save fixture fixture.Differences with
        | Ok _ -> Assert.Fail("Expected recovery to stop when a hash would change.")
        | Error error ->
            error.Error |> should contain "changed their hashes"

            fixture.Server.ReferenceRequests.Count |> should equal 1

            fixture.Server.SaveRequests.Count |> should equal 1

            fixture.Counters.AppliedStatuses |> should be Empty

    /// When the watch's root is not the root local status records, the save cannot rebuild the watch's tree, so it returns
    /// the server's answer without saving or retrying.
    [<Test>]
    let ``a watch save whose root differs from local status returns the missing answer without recovery`` () =
        let fixture = fixture ()
        let watchOnlyRoot = Guid.NewGuid()

        match saveWithWatch fixture watchOnlyRoot with
        | Ok _ -> Assert.Fail("Expected the watch save to fail.")
        | Error error ->
            MissingDirectoryVersions.get error |> should equal [| watchOnlyRoot |]

            fixture.Server.ReferenceRequests.Count |> should equal 1

            fixture.Server.SaveRequests |> should be Empty
            fixture.Counters.FreshIds |> should be Empty

            fixture.Counters.AppliedStatuses |> should be Empty

/// Proves the typed missing-DirectoryVersion answer survives Grace.SDK's HTTP error handling.
[<NonParallelizable>]
module MissingDirectoryVersionSdkTests =
    open Grace.SDK
    open Grace.Shared.Parameters.DirectoryVersion
    open Grace.Shared.Utilities
    open System.IO
    open System.Net
    open System.Net.Http
    open System.Net.Sockets
    open System.Threading

    let private correlationId = "missing-directory-version-sdk-tests"

    /// Reads the SDK's chunked JSON request or a body with an explicit length.
    let private readRequest (stream: NetworkStream) =
        task {
            use buffer = new MemoryStream()
            let scratch = Array.zeroCreate<byte> 8192
            let mutable complete = false

            while not complete do
                let! read = stream.ReadAsync(scratch, 0, scratch.Length)

                if read = 0 then
                    complete <- true
                else
                    buffer.Write(scratch, 0, read)
                    let text = Encoding.ASCII.GetString(buffer.ToArray())
                    let headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)

                    if headerEnd >= 0 then
                        let contentLength =
                            text.Substring(0, headerEnd).Split("\r\n")
                            |> Array.tryPick (fun line ->
                                if line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                                    Some(int (line.Substring("Content-Length:".Length).Trim()))
                                else
                                    None)
                            |> Option.defaultValue 0

                        complete <-
                            if text.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase) then
                                text.EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal)
                            else
                                buffer.Length >= int64 (headerEnd + 4 + contentLength)

            return Encoding.UTF8.GetString(buffer.ToArray())
        }

    /// Answers every request with one status code and body, and runs the action with Grace.SDK pointed at it and no
    /// bearer token.
    let private withCapturedRequest observe (statusCode: int) (reasonPhrase: string) (body: string) (action: unit -> unit) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        use cancellation = new CancellationTokenSource()
        listener.Start()

        let rec serve () =
            task {
                if not cancellation.IsCancellationRequested then
                    try
                        let! client = listener.AcceptTcpClientAsync(cancellation.Token).AsTask()

                        use client = client
                        use stream = client.GetStream()
                        let! request = readRequest stream
                        observe request
                        let bodyBytes = Encoding.UTF8.GetBytes(body)

                        let headerBytes =
                            Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 {statusCode} {reasonPhrase}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n"
                            )

                        do! stream.WriteAsync(headerBytes, 0, headerBytes.Length)
                        do! stream.WriteAsync(bodyBytes, 0, bodyBytes.Length)
                        return! serve ()
                    with
                    | :? OperationCanceledException -> return ()
                    | :? ObjectDisposedException -> return ()
            }

        let serverTask = Task.Run(Func<Task>(fun () -> serve ()))
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
        Auth.setTokenProvider (fun () -> Task.FromResult(None))

        try
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, $"http://127.0.0.1:{port}")
            action ()
        finally
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri)
            Auth.clearTokenProvider ()
            cancellation.Cancel()

            serverTask.Wait(TimeSpan.FromSeconds(5.0)) |> ignore

    /// Runs SDK response tests without retaining the request.
    let private withLoopbackResponse status reason body action = withCapturedRequest ignore status reason body action

    /// The parsed command selects the target for every batch, even without a literal Branch id.
    [<TestCase("maintenance", "update-index", false)>]
    [<TestCase("branch", "save", true)>]
    [<TestCase("diff", "sha", false)>]
    [<TestCase("diff", "commit", true)>]
    let ``Staging sends the configured or explicitly named Branch`` (command: string) (verb: string) named =
        MissingDirectoryVersionRecoveryTests.withTemporaryConfiguration (fun () ->
            let config = Current()
            let target = if named then Guid.NewGuid() else config.BranchId

            let args =
                [|
                    command
                    verb
                    "--owner-id"
                    string config.OwnerId
                    "--organization-id"
                    string config.OrganizationId
                    "--repository-id"
                    string config.RepositoryId
                    if named then
                        yield! [| "--branch-name"; "feature-a" |]
                    if verb = "sha" then
                        yield! [| "--sha256-hash-1"; String.replicate 64 "a" |]
                |]

            let parsed = Grace.CLI.GraceCommand.fullRootCommand.Value.Parse(args)
            Assert.That(parsed.Errors.Count, Is.Zero)
            let branch = { BranchDto.Default with BranchId = target; BranchName = "feature-a"; RepositoryId = config.RepositoryId }
            let mutable lookup = ""
            let mutable ids = GraceIds.Default

            withCapturedRequest (fun value -> lookup <- value) 200 "OK" (serialize (GraceReturnValue.Create branch correlationId)) (fun () ->
                ids <- (getDirectoryWriteIds parsed).GetAwaiter().GetResult())

            let mutable batch = ""

            withCapturedRequest (fun value -> batch <- value) 400 "Bad Request" (serialize (GraceError.Create "Rejected" correlationId)) (fun () ->
                if command = "branch" then
                    let recovery = Grace.CLI.Command.Branch.saveRecoveryOperations ids correlationId

                    recovery.SaveDirectoryVersions(List<_>()).GetAwaiter().GetResult() |> ignore
                else
                    DirectoryVersion.SaveDirectoryVersions(directoryWriteParameters ids correlationId).GetAwaiter().GetResult()
                    |> ignore)

            Assert.That(batch, Does.Contain("/directory/SaveDirectoryVersions").IgnoreCase)

            Assert.That(batch, Does.Match($"(?i)\"branchId\"\\s*:\\s*\"{target}\""))

            if named then
                Assert.That(lookup, Does.Contain("feature-a"))
            else
                Assert.That(lookup, Is.Empty))

    /// The single-create SDK must preserve the caller's Branch when forwarding a JSON request.
    [<Test>]
    let ``Single create forwards the destination Branch through the SDK`` () =
        let branchId = Guid.NewGuid()
        let parameters = deserialize<CreateParameters>(serialize {| BranchId = string branchId |})
        let mutable request = ""

        withCapturedRequest (fun value -> request <- value) 400 "Bad Request" (serialize (GraceError.Create "Rejected" correlationId)) (fun () ->
            DirectoryVersion.Create(parameters).GetAwaiter().GetResult() |> ignore)

        Assert.That(request, Does.Contain("/directory/Create").IgnoreCase)
        Assert.That(request, Does.Match($"(?i)\"branchId\"\\s*:\\s*\"{branchId}\""))

    /// The GraceError body Grace Server writes for a save that names missing DirectoryVersions.
    let private missingAnswer (missingIds: DirectoryVersionId list) =
        GraceError.Create "DirectoryVersion 'a' references missing child DirectoryVersionIds." correlationId
        |> MissingDirectoryVersions.addTo missingIds
        |> serialize

    /// Sends one SaveDirectoryVersions request through Grace.SDK.
    let private saveThroughSdk () =
        let parameters = SaveDirectoryVersionsParameters(CorrelationId = correlationId)
        parameters.DirectoryVersions <- List<Grace.Types.Common.DirectoryVersion>()

        DirectoryVersion.SaveDirectoryVersions(parameters).GetAwaiter().GetResult()

    /// Proof 9: a 400 answer, which Grace.SDK deserializes as a GraceError, keeps the typed missing ids.
    [<Test>]
    let ``SDK reads missing DirectoryVersionIds from a 400 SaveDirectoryVersions answer`` () =
        let missingA = Guid.NewGuid()
        let missingB = Guid.NewGuid()

        withLoopbackResponse 400 "Bad Request" (missingAnswer [ missingA; missingB ]) (fun () ->
            match saveThroughSdk () with
            | Ok _ -> Assert.Fail("Expected the save to fail.")
            | Error error -> MissingDirectoryVersions.get error |> should equal [| missingA; missingB |])

    /// Proof 9: a non-400 failure, which Grace.SDK deserializes as a GraceError, keeps the typed missing ids.
    [<Test>]
    let ``SDK reads missing DirectoryVersionIds from a deserialized error answer`` () =
        let missingId = Guid.NewGuid()

        withLoopbackResponse 409 "Conflict" (missingAnswer [ missingId ]) (fun () ->
            match saveThroughSdk () with
            | Ok _ -> Assert.Fail("Expected the save to fail.")
            | Error error -> MissingDirectoryVersions.get error |> should equal [| missingId |])

    /// An error that is not the typed answer yields no ids, so the CLI does not start recovery for it.
    [<Test>]
    let ``SDK reads no missing DirectoryVersionIds from an unrelated error`` () =
        withLoopbackResponse 400 "Bad Request" (serialize (GraceError.Create "Something else failed." correlationId)) (fun () ->
            match saveThroughSdk () with
            | Ok _ -> Assert.Fail("Expected the save to fail.")
            | Error error -> MissingDirectoryVersions.get error |> should be Empty)
