namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Services
open Grace.Shared.Client.Configuration
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Parameters.Branch
open Grace.Types.Branch
open Grace.Types.DirectoryVersion
open Grace.Types.Common
open Grace.Types.Reference
open Microsoft.Data.Sqlite
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// Groups current state capture cli coverage for the CLI test project.
[<NonParallelizable>]
module CurrentStateCaptureCliTests =
    let private correlationId = "current-state-capture-tests"
    let private currentBranchId = Guid.NewGuid()
    let private parentBranchId = Guid.NewGuid()
    let private rootDirectoryId = Guid.NewGuid()
    let private rootSha = Sha256Hash "current-root-sha"
    let private rootBlake3 = Blake3Hash "current-root-blake3"
    let private savedReferenceId = Guid.NewGuid()

    /// Builds root directory version with hashes test data used to exercise CLI current State Capture behavior.
    let private rootDirectoryVersionWithHashes directoryVersionId sha256Hash blake3Hash =
        LocalDirectoryVersion.CreateWithHashes
            directoryVersionId
            OwnerId.Empty
            OrganizationId.Empty
            RepositoryId.Empty
            Constants.RootDirectoryPath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            (List<LocalFileVersion>())
            0L
            DateTime.UtcNow

    /// Builds root directory version test data used to exercise CLI current State Capture behavior.
    let private rootDirectoryVersion directoryVersionId sha256Hash = rootDirectoryVersionWithHashes directoryVersionId sha256Hash rootBlake3

    /// Builds grace status with root blake3 test data used to exercise CLI current State Capture behavior.
    let private graceStatusWithRootBlake3 directoryVersionId sha256Hash blake3Hash =
        let root = rootDirectoryVersionWithHashes directoryVersionId sha256Hash blake3Hash
        let index = GraceIndex()
        index.TryAdd(directoryVersionId, root) |> ignore

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = directoryVersionId
            RootDirectorySha256Hash = sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        }

    /// Builds grace status test data used to exercise CLI current State Capture behavior.
    let private graceStatus directoryVersionId sha256Hash = graceStatusWithRootBlake3 directoryVersionId sha256Hash rootBlake3

    /// Builds sha256 hash test data used to exercise CLI current State Capture behavior.
    let private sha256Hash (bytes: byte array) =
        SHA256.HashData(bytes)
        |> Convert.ToHexString
        |> fun value -> Sha256Hash(value.ToLowerInvariant())

    /// Builds directory version test data used to exercise CLI current State Capture behavior.
    let private directoryVersion
        (configuration: GraceConfiguration)
        (directoryVersionId: DirectoryVersionId)
        (relativePath: RelativePath)
        (directoryIds: DirectoryVersionId seq)
        (files: LocalFileVersion seq)
        =
        LocalDirectoryVersion.CreateWithHashes
            directoryVersionId
            configuration.OwnerId
            configuration.OrganizationId
            configuration.RepositoryId
            relativePath
            (Sha256Hash $"sha-{directoryVersionId:N}")
            (Blake3Hash $"blake3-{directoryVersionId:N}")
            (List<DirectoryVersionId>(directoryIds))
            (List<LocalFileVersion>(files))
            (files |> Seq.sumBy (fun file -> int64 file.Size))
            DateTime.UtcNow

    /// Builds a directory version whose hashes describe its complete direct-child graph.
    let private completeDirectoryVersion
        (configuration: GraceConfiguration)
        (directoryVersionId: DirectoryVersionId)
        (relativePath: RelativePath)
        (directories: LocalDirectoryVersion seq)
        (files: LocalFileVersion seq)
        =
        let directoryArray = directories |> Seq.toArray
        let fileArray = files |> Seq.toArray

        let entries =
            seq {
                yield!
                    directoryArray
                    |> Seq.map (fun directory ->
                        Services.DirectoryVersionPreimageEntry.Directory directory.RelativePath directory.Size directory.Blake3Hash directory.Sha256Hash)

                yield!
                    fileArray
                    |> Seq.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)
            }
            |> Seq.toArray

        LocalDirectoryVersion.CreateWithHashes
            directoryVersionId
            configuration.OwnerId
            configuration.OrganizationId
            configuration.RepositoryId
            relativePath
            (Services.computeSha256ForDirectoryEntries relativePath entries)
            (Services.computeBlake3ForDirectory relativePath entries)
            (List<DirectoryVersionId>(directoryArray |> Seq.map (fun directory -> directory.DirectoryVersionId)))
            (List<LocalFileVersion>(fileArray))
            (entries |> Seq.sumBy (fun entry -> entry.Size))
            DateTime.UtcNow

    /// Builds file version test data used to exercise CLI current State Capture behavior.
    let private fileVersion (relativePath: RelativePath) (contents: string) =
        let bytes = Encoding.UTF8.GetBytes(contents)

        LocalFileVersion.CreateWithHashes
            relativePath
            (sha256Hash bytes)
            (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
            false
            (int64 bytes.Length)
            (Grace.Shared.Utilities.getCurrentInstant ())
            true
            DateTime.UtcNow

    /// Builds grace status from directories test data used to exercise CLI current State Capture behavior.
    let private graceStatusFromDirectories (root: LocalDirectoryVersion) (directories: LocalDirectoryVersion seq) =
        let index = GraceIndex()

        for directoryVersion in directories do
            index.TryAdd(directoryVersion.DirectoryVersionId, directoryVersion) |> ignore

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        }

    /// Enumerates the current directory tree strictly through RootDirectoryId-reachable child identities.
    let private reachableDirectoryVersions (status: GraceStatus) =
        let rec visit directoryId =
            seq {
                let directory = status.Index[directoryId]
                yield directory

                for childId in directory.Directories do
                    yield! visit childId
            }

        visit status.RootDirectoryId

    /// Builds reference dto test data used to exercise CLI current State Capture behavior.
    let private referenceDto referenceId directoryVersionId sha256Hash =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            BranchId = currentBranchId
            ReferenceType = ReferenceType.Save
            DirectoryId = directoryVersionId
            Sha256Hash = sha256Hash
            Blake3Hash = rootBlake3
        }

    /// Builds branch test data used to exercise CLI current State Capture behavior.
    let private branch saveEnabled latestReference =
        { BranchDto.Default with BranchId = currentBranchId; SaveEnabled = saveEnabled; LatestReference = latestReference; LatestSave = latestReference }

    /// Builds manifest reference for test data used to exercise CLI current State Capture behavior.
    let private manifestReferenceFor bytes =
        let blockAddress = ContentBlockAddress(ContentAddress.computeBlake3Hex bytes)

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                [ ContentBlock.Create(blockAddress, 0L, int64 bytes.Length) ]
            )

        FileContentReference.FileManifest { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Configures for root for the test scenario.
    let private configureForRoot (root: string) =
        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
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
        Current()

    /// Runs the supplied action with temp repo applied.
    let private withTempRepo (action: string -> GraceConfiguration -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-current-state-{Guid.NewGuid():N}")
        let previousDirectory = Environment.CurrentDirectory
        let previousParseResult = parseResult

        try
            Directory.CreateDirectory(root) |> ignore
            Environment.CurrentDirectory <- root
            parseResult <- GraceCommand.fullRootCommand.Value.Parse(Array.empty<string>)
            let configuration = configureForRoot root
            action root configuration
        finally
            parseResult <- previousParseResult
            Environment.CurrentDirectory <- previousDirectory

            resetConfiguration ()

            if Directory.Exists(root) then
                SqliteConnection.ClearAllPools()
                Directory.Delete(root, true)

    /// Counts rows in the local state database so tests can assert persisted structure without model shortcuts.
    let private countLocalStateRows dbPath commandText parameterName parameterValue =
        use connection = new SqliteConnection($"Data Source={dbPath}")
        connection.Open()

        use command = connection.CreateCommand()
        command.CommandText <- commandText

        command.Parameters.Add(parameterName, SqliteType.Text) |> ignore

        command.Parameters[parameterName].Value <- parameterValue
        Convert.ToInt32(command.ExecuteScalar())

    /// Verifies that a same-batch directory change and descendant file add replace the prior child identity.
    [<Test>]
    let ``issue1020 directory change plus descendant file add replaces prior same-path child identity`` () =
        withTempRepo (fun root configuration ->
            let nestedRelativePath = RelativePath "src/nested"
            let addedFileRelativePath = RelativePath "src/nested/added.txt"
            let nestedPath = Path.Combine(root, "src", "nested")
            Directory.CreateDirectory(nestedPath) |> ignore
            File.WriteAllText(Path.Combine(root, string addedFileRelativePath), "added content")

            let nestedId = Guid.NewGuid()
            let srcId = Guid.NewGuid()
            let rootId = Guid.NewGuid()
            let nested = completeDirectoryVersion configuration nestedId nestedRelativePath Seq.empty Seq.empty
            let src = completeDirectoryVersion configuration srcId (RelativePath "src") [| nested |] Seq.empty
            let previousRoot = completeDirectoryVersion configuration rootId Constants.RootDirectoryPath [| src |] Seq.empty
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot; src; nested |]

            match LocalStateDb.validateCompleteStatusTree previousStatus with
            | Ok() -> ()
            | Error error -> Assert.Fail($"Prior status fixture must be production-valid: {error}")

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.Directory nestedRelativePath
                        FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.File addedFileRelativePath
                    |]
                )

            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            let rebuiltNested =
                newDirectoryVersions
                |> Seq.filter (fun directory -> directory.RelativePath = nestedRelativePath)
                |> Seq.exactlyOne

            let rebuiltSrc =
                newDirectoryVersions
                |> Seq.filter (fun directory -> directory.RelativePath = RelativePath "src")
                |> Seq.exactlyOne

            rebuiltSrc.Directories
            |> Seq.toArray
            |> should equal [| rebuiltNested.DirectoryVersionId |]

            reachableDirectoryVersions updatedStatus
            |> Seq.countBy (fun directory -> directory.RelativePath)
            |> Seq.filter (fun (_, count) -> count <> 1)
            |> Seq.toArray
            |> should equal Array.empty

            match LocalStateDb.validateCompleteStatusTree updatedStatus with
            | Ok() -> ()
            | Error error -> Assert.Fail($"Updated status must be one complete rooted graph: {error}"))

    /// Builds the directory versions a branch save would upload, through the same scan and merge steps as the save command.
    let private buildSaveDirectoryVersions (previousStatus: GraceStatus) (savedDirectoryVersions: DirectoryVersion array) =
        let differences = (scanForDifferences previousStatus).GetAwaiter().GetResult()

        let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).GetAwaiter().GetResult()

        let uploadedDirectoryVersions =
            applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions Array.empty<FileVersion> savedDirectoryVersions newDirectoryVersions

        updatedStatus, uploadedDirectoryVersions

    /// Saves an edit to `src/edited.txt` with the steps of a branch save, and returns local status as the next command reads it.
    /// `duringUpload` runs after the save hashed its files and before it finished.
    let private saveEditAndReadStatus root (duringUpload: unit -> unit) =
        let write name (contents: string) (lastWriteTimeUtc: DateTime) =
            let path = Path.Combine(root, "src", name)
            File.WriteAllText(path, contents)
            File.SetLastWriteTimeUtc(path, lastWriteTimeUtc)

        Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore

        let firstWrite = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
        write "edited.txt" "first" firstWrite
        write "unchanged.txt" "unchanged" (firstWrite.AddMinutes(1.0))

        let previousStatus = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

        write "edited.txt" "second" (firstWrite.AddMinutes(2.0))

        let differences = (scanForDifferences previousStatus).GetAwaiter().GetResult()

        let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).GetAwaiter().GetResult()

        duringUpload ()

        applyUploadedFileVersionsToDirectoryVersions Array.empty<FileVersion> newDirectoryVersions
        |> ignore

        (writeGraceStatusFile (syncGraceStatusRootDirectoryHash updatedStatus)).GetAwaiter().GetResult()
        |> ignore

        (readGraceStatusFile ()).GetAwaiter().GetResult()

    /// Scans the working tree of a temporary repository. The scan answers with an error when it has to read a file it can't open.
    let private scanReadOnly (configuration: GraceConfiguration) status =
        let scanInput: WorkingTreeScanInput =
            {
                RootDirectory = configuration.RootDirectory
                GraceDirectory = configuration.GraceDirectory
                GraceStatusFile = configuration.GraceStatusFile
                DirectoryIgnoreEntries = Array.empty
                FileIgnoreEntries = Array.empty
                Libraries = Array.empty
            }

        match (scanWorkingTreeForDifferencesReadOnly scanInput status).GetAwaiter().GetResult() with
        | Ok differences ->
            differences
            |> Seq.map (fun difference -> difference.DifferenceType, difference.RelativePath)
            |> Seq.toArray
        | Error error -> failwith $"The scan read a file: {error}"

    /// After a save, a scan opens no unchanged file, and still finds an edit made later.
    [<Test>]
    let ``scan after a save reads no unchanged file and finds a later edit`` () =
        withTempRepo (fun root configuration ->
            let status = saveEditAndReadStatus root ignore
            let edited = Path.Combine(root, "src", "edited.txt")
            let unchanged = Path.Combine(root, "src", "unchanged.txt")

            let whileLocked =
                use _edited = new FileStream(edited, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                use _unchanged = new FileStream(unchanged, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                scanReadOnly configuration status

            Assert.That(whileLocked, Is.Empty)

            File.WriteAllText(unchanged, "edited later")

            Assert.That(scanReadOnly configuration status, Is.EqualTo<_ array>([| DifferenceType.Change, RelativePath "src/unchanged.txt" |])))

    /// Edits made while a save uploads aren't in that save, so the next scan must find them.
    [<Test>]
    let ``scan after a save finds edits made during the upload`` () =
        withTempRepo (fun root configuration ->
            let status =
                saveEditAndReadStatus root (fun () ->
                    File.WriteAllText(Path.Combine(root, "src", "edited.txt"), "third")
                    File.WriteAllText(Path.Combine(root, "src", "unchanged.txt"), "edited during the upload"))

            Assert.That(
                scanReadOnly configuration status,
                Is.EquivalentTo(
                    [|
                        DifferenceType.Change, RelativePath "src/edited.txt"
                        DifferenceType.Change, RelativePath "src/unchanged.txt"
                    |]
                )
            ))

    /// Scans with the scan that `useSaveScan` chooses: the one a save uses, or the read-only one Watch and Doctor use.
    let private scanWith useSaveScan configuration status =
        if useSaveScan then
            (scanForDifferences status).GetAwaiter().GetResult()
            |> Seq.map (fun difference -> difference.DifferenceType, difference.RelativePath)
            |> Seq.toArray
        else
            scanReadOnly configuration status

    /// An edit that puts the file's old write time back is still found when it changes the file's size.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``scan after a save finds an edit with the same write time and another size`` (useSaveScan: bool) =
        withTempRepo (fun root configuration ->
            let status = saveEditAndReadStatus root ignore
            let path = Path.Combine(root, "src", "edited.txt")
            let lastWriteTimeUtc = File.GetLastWriteTimeUtc path
            File.WriteAllText(path, "second, and longer")
            File.SetLastWriteTimeUtc(path, lastWriteTimeUtc)

            Assert.That(scanWith useSaveScan configuration status, Is.EqualTo<_ array>([| DifferenceType.Change, RelativePath "src/edited.txt" |])))

    /// Editing the file a link points to changes neither the link's own write time nor its size, so a scan must read it. A link whose file is
    /// gone can't be read, and must not make the scan fail.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``scan finds an edit made through a file link`` (useSaveScan: bool) =
        withTempRepo (fun root configuration ->
            let content = Path.Combine(configuration.GraceDirectory, "content.txt")
            File.WriteAllText(content, "first")

            try
                File.CreateSymbolicLink(Path.Combine(root, "link.txt"), content) |> ignore
            with :? IOException as ex when OperatingSystem.IsWindows() && ex.HResult = 0x80070522 ->
                Assert.Ignore("Windows requires permission to create file symlinks.")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            Assert.That(scanWith useSaveScan configuration status, Is.Empty)

            File.WriteAllText(content, "other")

            Assert.That(scanWith useSaveScan configuration status, Is.EqualTo<_ array>([| DifferenceType.Change, RelativePath "link.txt" |]))

            File.Delete content
            Assert.That(scanWith useSaveScan configuration status, Is.Empty))

    /// The recorded write time is the one read before the file is opened. A time read later can belong to a file that replaced the hashed one,
    /// and the next scan would then skip the new file.
    [<Test>]
    let ``recorded write time is read before the file is opened`` () =
        withTempRepo (fun root _ ->
            let path = Path.Combine(root, "replaced.txt")
            let before = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
            File.WriteAllText(path, "content")
            File.SetLastWriteTimeUtc(path, before)

            // Reading Exists makes FileInfo read the write time, as every scan does before it opens a file.
            let fileInfo = FileInfo path
            Assert.That(fileInfo.Exists, Is.True)
            File.SetLastWriteTimeUtc(path, before.AddMinutes(1.0))

            match (createLocalFileVersion fileInfo).GetAwaiter().GetResult() with
            | Some file -> Assert.That(file.LastWriteTimeUtc, Is.EqualTo(before))
            | None -> Assert.Fail("The file could not be read."))

    /// Checks that Save records the size of the content it hashes, including when a file link has zero length on Windows.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let FileVersionSizeMatchesHashedBytes (useLink: bool) =
        withTempRepo (fun root _ ->
            let path = Path.Combine(root, "content.txt")
            let bytes = Encoding.UTF8.GetBytes("followed bytes")
            File.WriteAllBytes(path, bytes)

            if useLink then
                try
                    File.CreateSymbolicLink(Path.Combine(root, "link.txt"), path) |> ignore
                with :? IOException as ex when OperatingSystem.IsWindows() && ex.HResult = 0x80070522 ->
                    Assert.Ignore("Windows requires permission to create file symlinks.")

            let relativePath = if useLink then RelativePath "link.txt" else RelativePath "content.txt"
            let previousStatus = (readGraceStatusFile ()).GetAwaiter().GetResult()
            let _, versions = buildSaveDirectoryVersions previousStatus Array.empty

            let file =
                versions
                |> Seq.collect (fun version -> version.Files)
                |> Seq.find (fun file -> file.RelativePath = relativePath)

            Assert.That(file.Sha256Hash, Is.EqualTo(sha256Hash bytes))
            Assert.That(file.Size, Is.EqualTo(bytes.LongLength)))

    /// A sibling update keeps a working link but restores cached bytes when the linked file is gone.
    [<TestCase(false, TestName = "updateWorkingDirectoryPreservesUnchangedFileLink")>]
    [<TestCase(true, TestName = "updateWorkingDirectoryReplacesBrokenFileLink")>]
    let updateWorkingDirectoryFileLink (removeContent: bool) =
        withTempRepo (fun root configuration ->
            let content = Path.Combine((if removeContent then configuration.GraceDirectory else root), "content.txt")
            let link = Path.Combine(root, "link.txt")
            let sibling = Path.Combine(root, "sibling.txt")
            File.WriteAllText(content, "followed bytes")

            try
                File.CreateSymbolicLink(link, content) |> ignore
            with :? IOException as ex when OperatingSystem.IsWindows() && ex.HResult = 0x80070522 ->
                Assert.Ignore("Windows requires permission to create file symlinks.")

            let empty = (readGraceStatusFile ()).GetAwaiter().GetResult()
            File.WriteAllText(sibling, "incoming")
            let incoming, versions = buildSaveDirectoryVersions empty Array.empty
            let directory = versions |> Seq.exactlyOne

            for file in directory.Files do
                let local = file.ToLocalFileVersion DateTime.UtcNow

                Directory.CreateDirectory(Path.GetDirectoryName(local.FullObjectPath)) |> ignore

                File.Copy(local.FullName, local.FullObjectPath, true)

            File.WriteAllText(sibling, "old")
            let previous, _ = buildSaveDirectoryVersions empty Array.empty
            let dto = { DirectoryVersionDto.Default with DirectoryVersion = directory }

            if removeContent then
                File.Delete(content)

            updateWorkingDirectory previous incoming [| dto |] ReferenceId.Empty correlationId
            |> fun task -> task.GetAwaiter().GetResult()

            Assert.That(File.ReadAllText(sibling), Is.EqualTo("incoming"))

            if removeContent then
                Assert.That(FileInfo(link).LinkTarget, Is.Null)
                Assert.That(File.ReadAllText(link), Is.EqualTo("followed bytes"))
                Assert.That(File.Exists(content), Is.False)
            else
                Assert.That(FileInfo(link).LinkTarget, Is.EqualTo(content))
                File.WriteAllText(content, "later edit")
                Assert.That(File.ReadAllText(link), Is.EqualTo("later edit")))

    /// Asserts that every directory version carries the owner, organization, and repository the CLI is configured for.
    let private assertConfiguredIdentity (configuration: GraceConfiguration) (directoryVersions: DirectoryVersion seq) =
        for directoryVersion in directoryVersions do
            Assert.That(directoryVersion.OwnerId, Is.EqualTo(configuration.OwnerId), $"OwnerId of '{directoryVersion.RelativePath}'")
            Assert.That(directoryVersion.OrganizationId, Is.EqualTo(configuration.OrganizationId), $"OrganizationId of '{directoryVersion.RelativePath}'")
            Assert.That(directoryVersion.RepositoryId, Is.EqualTo(configuration.RepositoryId), $"RepositoryId of '{directoryVersion.RelativePath}'")

    /// Verifies that the first save in a new repository, with no local status yet, uploads root and nested directory versions for the configured repository.
    [<Test>]
    let ``issue1142 first save in a new repository builds every directory version with the configured identity`` () =
        withTempRepo (fun root configuration ->
            Directory.CreateDirectory(Path.Combine(root, "docs", "nested")) |> ignore

            File.WriteAllText(Path.Combine(root, "first.txt"), "first save")
            File.WriteAllText(Path.Combine(root, "docs", "nested", "second.txt"), "nested first save")

            let previousStatus = (readGraceStatusFile ()).GetAwaiter().GetResult()

            Assert.That(previousStatus.RootDirectoryId, Is.EqualTo(DirectoryVersionId.Empty), "A new repository has no saved root yet.")
            Assert.That(previousStatus.Index.Count, Is.EqualTo(0), "A new repository has no local status yet.")

            // With no previous root, the save command asks for no saved directory versions and makes no server call.
            let savedDirectoryVersions =
                match (getSavedDirectoryVersionsForRootDirectory previousStatus.RootDirectoryId correlationId).GetAwaiter().GetResult() with
                | Ok saved -> saved
                | Error error -> failwith $"Expected no saved directory versions for a new repository, got: {error.Error}"

            Assert.That(savedDirectoryVersions, Is.Empty)

            let updatedStatus, uploadedDirectoryVersions = buildSaveDirectoryVersions previousStatus savedDirectoryVersions

            uploadedDirectoryVersions
            |> Seq.map (fun directoryVersion -> string directoryVersion.RelativePath)
            |> Seq.sort
            |> Seq.toArray
            |> should equal [| Constants.RootDirectoryPath; "docs"; "docs/nested" |]

            assertConfiguredIdentity configuration uploadedDirectoryVersions

            let uploadedRoot =
                uploadedDirectoryVersions
                |> Seq.filter (fun directoryVersion -> directoryVersion.RelativePath = Constants.RootDirectoryPath)
                |> Seq.exactlyOne

            Assert.That(uploadedRoot.DirectoryVersionId, Is.EqualTo(updatedStatus.RootDirectoryId))

            uploadedRoot.Files
            |> Seq.map (fun file -> string file.RelativePath)
            |> Seq.toArray
            |> should equal [| "first.txt" |]

            uploadedDirectoryVersions
            |> Seq.filter (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "docs/nested")
            |> Seq.exactlyOne
            |> fun nested -> nested.Files |> Seq.map (fun file -> string file.RelativePath) |> Seq.toArray
            |> should equal [| "docs/nested/second.txt" |]

            for localDirectoryVersion in reachableDirectoryVersions updatedStatus do
                Assert.That(
                    localDirectoryVersion.RepositoryId,
                    Is.EqualTo(configuration.RepositoryId),
                    $"Local status RepositoryId of '{localDirectoryVersion.RelativePath}'"
                )

            match LocalStateDb.validateCompleteStatusTree updatedStatus with
            | Ok() -> ()
            | Error error -> Assert.Fail($"First-save status must be one complete rooted graph: {error}"))

    /// Verifies that a save in an already-initialized repository keeps the configured identity on new and rebuilt directory versions.
    [<Test>]
    let ``issue1142 save in an initialized repository keeps the configured identity on new and rebuilt directories`` () =
        withTempRepo (fun root configuration ->
            File.WriteAllText(Path.Combine(root, "existing.txt"), "already saved")

            let initializedStatus = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            Assert.That(initializedStatus.RootDirectoryId, Is.Not.EqualTo(DirectoryVersionId.Empty))

            for localDirectoryVersion in initializedStatus.Index.Values do
                Assert.That(localDirectoryVersion.RepositoryId, Is.EqualTo(configuration.RepositoryId))

            Directory.CreateDirectory(Path.Combine(root, "added")) |> ignore

            File.WriteAllText(Path.Combine(root, "added", "new.txt"), "added after initialization")

            // The root holds no unchanged child directories, so the save needs no saved directory versions from the server.
            let updatedStatus, uploadedDirectoryVersions = buildSaveDirectoryVersions initializedStatus Array.empty

            uploadedDirectoryVersions
            |> Seq.map (fun directoryVersion -> string directoryVersion.RelativePath)
            |> Seq.sort
            |> Seq.toArray
            |> should equal [| Constants.RootDirectoryPath; "added" |]

            assertConfiguredIdentity configuration uploadedDirectoryVersions

            Assert.That(updatedStatus.RootDirectoryId, Is.Not.EqualTo(initializedStatus.RootDirectoryId), "Adding a directory rebuilds the root.")

            match LocalStateDb.validateCompleteStatusTree updatedStatus with
            | Ok() -> ()
            | Error error -> Assert.Fail($"Updated status must be one complete rooted graph: {error}"))

    /// Verifies that directory delete removes subtree reference from nearest surviving parent.
    [<Test>]
    let ``directory delete removes subtree reference from nearest surviving parent`` () =
        withTempRepo (fun root configuration ->
            Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore

            let rootId = Guid.NewGuid()
            let srcId = Guid.NewGuid()
            let deletedId = Guid.NewGuid()
            let nestedDeletedId = Guid.NewGuid()
            let deletedFile = fileVersion (RelativePath "src/old/file.txt") "deleted file"
            let nestedDeleted = directoryVersion configuration nestedDeletedId (RelativePath "src/old/nested") Seq.empty Seq.empty
            let deleted = directoryVersion configuration deletedId (RelativePath "src/old") [| nestedDeletedId |] [| deletedFile |]
            let src = directoryVersion configuration srcId (RelativePath "src") [| deletedId |] Seq.empty
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath [| srcId |] Seq.empty

            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot; src; deleted; nestedDeleted |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File (RelativePath "src/old/file.txt")
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "src/old/nested")
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "src/old")
                    |]
                )

            /// Builds updated status test data used to exercise CLI current State Capture behavior.
            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "src/old")
            |> should equal false

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "src/old/nested")
            |> should equal false

            let updatedRoot = updatedStatus.Index[updatedStatus.RootDirectoryId]

            updatedRoot.DirectoryVersionId |> should not' (equal rootId)

            updatedRoot.Directories.Count |> should equal 1

            let updatedSrc = updatedStatus.Index[updatedRoot.Directories[0]]

            updatedSrc.RelativePath |> should equal (RelativePath "src")

            updatedSrc.DirectoryVersionId |> should not' (equal srcId)

            updatedSrc.Directories
            |> Seq.exists (fun directoryId -> directoryId = deletedId || directoryId = nestedDeletedId)
            |> should equal false

            newDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.RelativePath)
            |> should equivalent [ RelativePath "src"; Constants.RootDirectoryPath ])

    /// Verifies that directory delete preserves sibling that differs only by case.
    [<Test>]
    let ``directory delete preserves sibling that differs only by case`` () =
        withTempRepo (fun root configuration ->
            Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore

            let rootId = Guid.NewGuid()
            let srcId = Guid.NewGuid()
            let deletedId = Guid.NewGuid()
            let deletedNestedId = Guid.NewGuid()
            let survivingId = Guid.NewGuid()
            let deletedNested = directoryVersion configuration deletedNestedId (RelativePath "src/Foo/nested") Seq.empty Seq.empty
            let deleted = directoryVersion configuration deletedId (RelativePath "src/Foo") [| deletedNestedId |] Seq.empty
            let surviving = directoryVersion configuration survivingId (RelativePath "src/foo") Seq.empty Seq.empty
            let src = directoryVersion configuration srcId (RelativePath "src") [| deletedId; survivingId |] Seq.empty
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath [| srcId |] Seq.empty

            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot; src; deleted; deletedNested; surviving |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "src/Foo/nested")
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "src/Foo")
                    |]
                )

            /// Builds updated status test data used to exercise CLI current State Capture behavior.
            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "src/Foo")
            |> should equal false

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "src/Foo/nested")
            |> should equal false

            updatedStatus.Index.ContainsKey(survivingId) |> should equal true

            let updatedRoot = updatedStatus.Index[updatedStatus.RootDirectoryId]
            updatedRoot.Directories.Count |> should equal 1

            let updatedSrc = updatedStatus.Index[updatedRoot.Directories[0]]

            updatedSrc.RelativePath |> should equal (RelativePath "src")

            updatedSrc.Directories
            |> Seq.map (fun directoryId -> updatedStatus.Index[directoryId].RelativePath)
            |> should equivalent [ RelativePath "src/foo" ]

            newDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.RelativePath)
            |> should equivalent [ RelativePath "src"; Constants.RootDirectoryPath ])

    /// Verifies that directory delete for unknown path is ignored without changing root.
    [<Test>]
    let ``directory delete for unknown path is ignored without changing root`` () =
        withTempRepo (fun _ configuration ->
            let rootId = Guid.NewGuid()
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath Seq.empty Seq.empty
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "missing")
                    |]
                )

            /// Builds updated status test data used to exercise CLI current State Capture behavior.
            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            updatedStatus.RootDirectoryId |> should equal previousStatus.RootDirectoryId

            updatedStatus.RootDirectorySha256Hash
            |> should equal previousStatus.RootDirectorySha256Hash

            updatedStatus.RootDirectoryBlake3Hash
            |> should equal previousStatus.RootDirectoryBlake3Hash

            updatedStatus.Index.Count |> should equal previousStatus.Index.Count

            newDirectoryVersions.Count |> should equal 0)

    /// Verifies that file delete still removes file reference and rebuilds root.
    [<Test>]
    let ``file delete still removes file reference and rebuilds root`` () =
        withTempRepo (fun _ configuration ->
            let rootId = Guid.NewGuid()
            let deletedFile = fileVersion (RelativePath "deleted.txt") "deleted file"
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath Seq.empty [| deletedFile |]
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File (RelativePath "deleted.txt")
                    |]
                )

            /// Builds updated status test data used to exercise CLI current State Capture behavior.
            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            let updatedRoot = updatedStatus.Index[updatedStatus.RootDirectoryId]

            updatedRoot.DirectoryVersionId |> should not' (equal rootId)

            updatedRoot.Files.Count |> should equal 0
            newDirectoryVersions.Count |> should equal 1

            newDirectoryVersions[0].RelativePath |> should equal Constants.RootDirectoryPath)

    /// Verifies that empty directory delete removes child reference from root.
    [<Test>]
    let ``empty directory delete removes child reference from root`` () =
        withTempRepo (fun _ configuration ->
            let rootId = Guid.NewGuid()
            let emptyId = Guid.NewGuid()
            let empty = directoryVersion configuration emptyId (RelativePath "empty") Seq.empty Seq.empty
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath [| emptyId |] Seq.empty
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot; empty |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory (RelativePath "empty")
                    |]
                )

            /// Builds updated status test data used to exercise CLI current State Capture behavior.
            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "empty")
            |> should equal false

            let updatedRoot = updatedStatus.Index[updatedStatus.RootDirectoryId]

            updatedRoot.DirectoryVersionId |> should not' (equal rootId)

            updatedRoot.Directories.Count |> should equal 0
            newDirectoryVersions.Count |> should equal 1

            newDirectoryVersions[0].RelativePath |> should equal Constants.RootDirectoryPath)

    /// Verifies that empty directory additions create directory-version status without uploaded files.
    [<Test>]
    let ``empty directory add creates GraceStatus directory version without uploaded files`` () =
        withTempRepo (fun root configuration ->
            let emptyPath = Path.Combine(root, "empty")

            Directory.CreateDirectory(emptyPath) |> ignore

            let rootId = Guid.NewGuid()
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath Seq.empty Seq.empty
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory (RelativePath "empty")
                    |]
                )

            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            let emptyDirectory =
                updatedStatus.Index.Values
                |> Seq.find (fun directoryVersion -> directoryVersion.RelativePath = RelativePath "empty")

            emptyDirectory.Directories.Count |> should equal 0
            emptyDirectory.Files.Count |> should equal 0
            emptyDirectory.Size |> should equal 0L

            let updatedRoot = updatedStatus.Index[updatedStatus.RootDirectoryId]

            updatedRoot.Directories
            |> Seq.exists (fun directoryVersionId -> directoryVersionId = emptyDirectory.DirectoryVersionId)
            |> should equal true

            getChangedFileVersionsReferencedByUpdatedDirectories differences newDirectoryVersions
            |> Seq.isEmpty
            |> should equal true)

    /// Verifies that a directory rename modeled as delete plus add preserves empty children in the added subtree.
    [<Test>]
    let ``directory rename delete plus add preserves empty child directories in added subtree`` () =
        withTempRepo (fun root configuration ->
            let oldRootRelativePath = RelativePath "old-assets"
            let oldContentRelativePath = RelativePath "old-assets/content"
            let oldEmptyChildRelativePath = RelativePath "old-assets/empty-child"
            let oldFileRelativePath = RelativePath "old-assets/content/asset.txt"
            let newRootRelativePath = RelativePath "new-assets"
            let newContentRelativePath = RelativePath "new-assets/content"
            let newEmptyChildRelativePath = RelativePath "new-assets/empty-child"

            Directory.CreateDirectory(Path.Combine(root, string newContentRelativePath))
            |> ignore

            Directory.CreateDirectory(Path.Combine(root, string newEmptyChildRelativePath))
            |> ignore

            let rootId = Guid.NewGuid()
            let oldRootId = Guid.NewGuid()
            let oldContentId = Guid.NewGuid()
            let oldEmptyChildId = Guid.NewGuid()
            let oldFile = fileVersion oldFileRelativePath "old subtree content"
            let oldContent = directoryVersion configuration oldContentId oldContentRelativePath Seq.empty [| oldFile |]
            let oldEmptyChild = directoryVersion configuration oldEmptyChildId oldEmptyChildRelativePath Seq.empty Seq.empty
            let oldRoot = directoryVersion configuration oldRootId oldRootRelativePath [| oldContentId; oldEmptyChildId |] Seq.empty
            let previousRoot = directoryVersion configuration rootId Constants.RootDirectoryPath [| oldRootId |] Seq.empty

            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot; oldRoot; oldContent; oldEmptyChild |]

            let differences =
                List<FileSystemDifference>(
                    [|
                        FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.Directory oldRootRelativePath
                        FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory newRootRelativePath
                        FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory newContentRelativePath
                        FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory newEmptyChildRelativePath
                    |]
                )

            let updatedStatus, newDirectoryVersions = (getNewGraceStatusAndDirectoryVersions previousStatus differences).Result

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = oldRootRelativePath)
            |> should equal false

            updatedStatus.Index.Values
            |> Seq.exists (fun directoryVersion -> directoryVersion.RelativePath = oldEmptyChildRelativePath)
            |> should equal false

            let newRoot =
                updatedStatus.Index.Values
                |> Seq.find (fun directoryVersion -> directoryVersion.RelativePath = newRootRelativePath)

            let newEmptyChild =
                updatedStatus.Index.Values
                |> Seq.find (fun directoryVersion -> directoryVersion.RelativePath = newEmptyChildRelativePath)

            newEmptyChild.Directories.Count |> should equal 0
            newEmptyChild.Files.Count |> should equal 0
            newEmptyChild.Size |> should equal 0L

            newRoot.Directories
            |> Seq.map (fun directoryId -> updatedStatus.Index[directoryId].RelativePath)
            |> should equivalent [| newContentRelativePath; newEmptyChildRelativePath |]

            let newContent =
                updatedStatus.Index.Values
                |> Seq.find (fun directoryVersion -> directoryVersion.RelativePath = newContentRelativePath)

            newContent.Directories.Count |> should equal 0
            newContent.Files.Count |> should equal 0

            newDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.RelativePath)
            |> should
                equivalent
                [|
                    newRootRelativePath
                    newContentRelativePath
                    newEmptyChildRelativePath
                    Constants.RootDirectoryPath
                |])

    /// Verifies that empty LocalDirectoryVersion rows survive local status and object-cache persistence.
    [<Test>]
    let ``empty directory version persists to status and object cache without child rows`` () =
        withTempRepo (fun _ configuration ->
            let rootId = Guid.NewGuid()
            let emptyId = Guid.NewGuid()
            let empty = directoryVersion configuration emptyId (RelativePath "empty") Seq.empty Seq.empty
            let root = directoryVersion configuration rootId Constants.RootDirectoryPath [| emptyId |] Seq.empty
            let status = graceStatusFromDirectories root [| root; empty |]

            (writeGraceStatusFile status).GetAwaiter().GetResult()

            (upsertObjectCache status.Index.Values).GetAwaiter().GetResult()

            let readBack = (readGraceStatusFile ()).GetAwaiter().GetResult()

            readBack.Index.ContainsKey(emptyId) |> should equal true

            let readBackEmpty = readBack.Index[emptyId]

            readBackEmpty.RelativePath |> should equal (RelativePath "empty")

            readBackEmpty.Directories.Count |> should equal 0
            readBackEmpty.Files.Count |> should equal 0
            readBackEmpty.Size |> should equal 0L

            readBack.Index[rootId].Directories
            |> Seq.exists (fun directoryVersionId -> directoryVersionId = emptyId)
            |> should equal true

            countLocalStateRows
                configuration.GraceStatusFile
                "SELECT COUNT(*) FROM object_cache_directories WHERE directory_version_id = $directory_version_id;"
                "$directory_version_id"
                $"{emptyId}"
            |> should equal 1

            countLocalStateRows
                configuration.GraceStatusFile
                "SELECT COUNT(*) FROM object_cache_directory_children WHERE parent_directory_version_id = $parent_directory_version_id;"
                "$parent_directory_version_id"
                $"{emptyId}"
            |> should equal 0

            countLocalStateRows
                configuration.GraceStatusFile
                "SELECT COUNT(*) FROM object_cache_directory_files WHERE directory_version_id = $directory_version_id;"
                "$directory_version_id"
                $"{emptyId}"
            |> should equal 0)

    /// Verifies that read-only current-state scans track non-ignored empty directories and skip ignored ones.
    [<Test>]
    let ``read-only current-state scan excludes configured Library`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-current-state-scan-{Guid.NewGuid():N}")
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)

        try
            Directory.CreateDirectory(Path.Combine(root, "empty")) |> ignore

            Directory.CreateDirectory(Path.Combine(root, "ignored")) |> ignore

            Directory.CreateDirectory(Path.Combine(root, "library")) |> ignore

            Directory.CreateDirectory(graceDirectory) |> ignore

            let previousRoot = rootDirectoryVersion rootDirectoryId rootSha
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot |]

            let scanInput =
                {
                    RootDirectory = root
                    GraceDirectory = graceDirectory
                    GraceStatusFile = Path.Combine(graceDirectory, Constants.GraceLocalStateDbFileName)
                    DirectoryIgnoreEntries = [| "ignored" |]
                    FileIgnoreEntries = Array.empty
                    Libraries = [| "library" |]
                }

            match (scanWorkingTreeForDifferencesReadOnly scanInput previousStatus).Result with
            | Error error -> Assert.Fail($"Expected scan success, got: {error}")
            | Ok differences ->
                differences
                |> Seq.map (fun difference -> difference.DifferenceType, difference.FileSystemEntryType, difference.RelativePath)
                |> should equal [| DifferenceType.Add, FileSystemEntryType.Directory, RelativePath "empty" |]
        finally
            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// Verifies that materialization creates empty directories carried by directory-version DTOs.
    [<Test>]
    let ``updateWorkingDirectory materializes empty directory version`` () =
        withTempRepo (fun root configuration ->
            let previousRootId = Guid.NewGuid()
            let updatedRootId = Guid.NewGuid()
            let emptyId = Guid.NewGuid()
            let previousRoot = directoryVersion configuration previousRootId Constants.RootDirectoryPath Seq.empty Seq.empty
            let empty = directoryVersion configuration emptyId (RelativePath "empty") Seq.empty Seq.empty
            let updatedRoot = directoryVersion configuration updatedRootId Constants.RootDirectoryPath [| emptyId |] Seq.empty
            let previousStatus = graceStatusFromDirectories previousRoot [| previousRoot |]
            let updatedStatus = graceStatusFromDirectories updatedRoot [| updatedRoot; empty |]

            let directoryVersionDtos =
                [|
                    { DirectoryVersionDto.Default with DirectoryVersion = updatedRoot.ToDirectoryVersion }
                    { DirectoryVersionDto.Default with DirectoryVersion = empty.ToDirectoryVersion }
                |]

            updateWorkingDirectory previousStatus updatedStatus directoryVersionDtos ReferenceId.Empty correlationId
            |> fun task -> task.GetAwaiter().GetResult()

            let emptyPath = Path.Combine(root, "empty")

            Directory.Exists(emptyPath) |> should equal true

            Directory.EnumerateFileSystemEntries(emptyPath)
            |> Seq.isEmpty
            |> should equal true)

    /// Builds default operations test data used to exercise CLI current State Capture behavior.
    let private defaultOperations branchDto =
        {
            GetBranch = fun () -> Task.FromResult(Ok(GraceReturnValue.Create branchDto correlationId))
            GetGraceWatchStatus = fun () -> Task.FromResult(None)
            ReadGraceStatus = fun () -> Task.FromResult(graceStatus rootDirectoryId rootSha)
            ScanForDifferences = fun _ -> Task.FromResult(List<FileSystemDifference>())
            CopyUpdatedFilesToObjectCache = fun _ -> Task.FromResult(Seq.empty<LocalFileVersion>)
            BuildUpdatedGraceStatus = fun status _ -> Task.FromResult(status, List<LocalDirectoryVersion>())
            UploadFileVersions = fun _ -> Task.FromResult(Ok Array.empty<FileVersion>)
            GetSavedDirectoryVersions = fun _ -> Task.FromResult(Ok Array.empty<DirectoryVersion>)
            UploadDirectoryVersions = fun _ -> Task.FromResult(Ok())
            ApplyGraceStatusIncremental = fun _ _ _ -> Task.FromResult(())
            ReadGraceStatusWithRevision = fun () -> Task.FromResult((graceStatus rootDirectoryId rootSha, 0L))
            ApplyGraceStatusIncrementalIfRevision = fun revision _ _ _ -> Task.FromResult(Ok(revision + 1L))
            CreateSaveReference = fun _ _ -> Task.FromResult(Ok(Guid.NewGuid()))
            EnsureLocalFileContent = fun _ -> Task.FromResult(true)
            NewDirectoryVersionId = fun () -> Guid.NewGuid()
            GetDirectoryVersion = fun _ -> Task.FromResult(Error(GraceError.Create "Not used by these tests." "current-state-tests"))
        }

    /// A failed scan must stop implicit Save before it copies files or uses an older Reference.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``capture refuses unreadable edits and additions before copying`` (tracked: bool) =
        withTempRepo (fun root _ ->
            let path = Path.Combine(root, "locked.txt")

            if tracked then
                File.WriteAllText(path, "original")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            File.WriteAllText(path, "changed and longer")
            use held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

            let operations =
                { defaultOperations (branch true ReferenceDto.Default) with
                    ReadGraceStatus = fun () -> Task.FromResult(status)
                    ScanForDifferences = scanForDifferences
                    CopyUpdatedFilesToObjectCache = fun _ -> failwith "Copied after an incomplete scan."
                    CreateSaveReference = fun _ _ -> failwith "Created a partial Save."
                }

            match (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).GetAwaiter().GetResult() with
            | Error error -> Assert.That(error.Error, Does.Contain("locked.txt"))
            | Ok _ -> Assert.Fail("Capture succeeded with an unreadable file."))

    /// A file can become unreadable between the scan and the second read that builds DirectoryVersions.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``building DirectoryVersions refuses a file locked after scanning`` (tracked: bool) =
        withTempRepo (fun root _ ->
            let path = Path.Combine(root, "late.txt")

            if tracked then
                File.WriteAllText(path, "original")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            File.WriteAllText(path, "changed and longer")

            let differences = (scanForDifferences status).GetAwaiter().GetResult()

            use held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

            let error =
                Assert.Catch<IOException>(fun () ->
                    (getNewGraceStatusAndDirectoryVersions status differences).GetAwaiter().GetResult()
                    |> ignore)

            Assert.That(error.Message, Does.Contain("late.txt")))

    /// A copy failure must include the underlying filesystem reason even when the command collects diagnostics.
    [<Test>]
    let ``capture copy retains the operating system error`` () =
        withTempRepo (fun root configuration ->
            // Grace refuses to copy files for a storage provider it can't upload to.
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let path = Path.Combine(root, "edit.txt")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            File.WriteAllText(path, "changed")

            let changes = (scanForDifferences status).GetAwaiter().GetResult()

            File.Delete(path)
            let errors = System.Collections.Concurrent.ConcurrentQueue<string>()
            use _collect = collectFileErrors errors

            let failure =
                Assert.Catch<IOException>(fun () ->
                    (copyUpdatedFilesToObjectCacheWithoutProgress changes).GetAwaiter().GetResult()
                    |> ignore)

            Assert.That(failure.Message, Does.Contain("edit.txt"))
            Assert.That(failure.InnerException, Is.Not.Null)
            Assert.That(failure.Message, Does.Contain(failure.InnerException.Message)))

    /// Changes two indexed files, makes both fail in one step of a save, and returns the step's error. A quiet save gathers file errors.
    let private failOnTwoChangedFiles (step: string) (quiet: bool) =
        let mutable failure: exn = null

        withTempRepo (fun root configuration ->
            // Grace refuses to copy files for a storage provider it can't upload to.
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let paths = [ "first.txt"; "second.txt" ] |> List.map (fun name -> Path.Combine(root, name))

            for path in paths do
                File.WriteAllText(path, "original")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            for path in paths do
                File.WriteAllText(path, "changed and longer")

            /// Finds the changed files, and fails while they are held open.
            let scan () = scanForDifferences status

            let errors = System.Collections.Concurrent.ConcurrentQueue<string>()
            use _collect = if quiet then collectFileErrors errors else null

            /// Runs a step the way `grace branch save` does.
            let run (action: unit -> Task<'T>) =
                try
                    (stopOnFailedRead (fun () -> Grace.CLI.Command.Branch.stopSaveOnFileErrors "save" correlationId errors) action).GetAwaiter().GetResult()
                    |> ignore
                with ex ->
                    failure <- ex

            if step = "scan" then
                let held =
                    paths
                    |> List.map (fun path -> new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))

                try
                    run scan
                finally
                    for file in held do
                        file.Dispose()

                // The same scan must find both files once they can be read.
                Assert.That(scan().GetAwaiter().GetResult().Count, Is.EqualTo(2))
            elif step = "build" then
                let differences = scan().GetAwaiter().GetResult()

                let held =
                    paths
                    |> List.map (fun path -> new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))

                try
                    run (fun () -> getNewGraceStatusAndDirectoryVersions status differences)
                finally
                    for file in held do
                        file.Dispose()
            else
                // A missing file fails the copy at once. A locked one would be retried for minutes.
                let differences = scan().GetAwaiter().GetResult()

                for path in paths do
                    File.Delete(path)

                run (fun () -> copyUpdatedFilesToObjectCacheWithoutProgress differences))

        failure

    /// A quiet save prints only its result, so that one error has to say that nothing was created and name every file.
    [<TestCase("scan")>]
    [<TestCase("copy")>]
    [<TestCase("build")>]
    let ``quiet save names every changed file that failed`` (step: string) =
        match Grace.CLI.Command.Branch.saveFailureError (failOnTwoChangedFiles step true) correlationId with
        | error ->
            Assert.That(error.Error, Does.StartWith("No save was created."))

            Assert.That(error.Error, Does.Contain("first.txt").And.Contain("second.txt"))

    /// Normal output gathers nothing, so the step's own error names every file.
    [<TestCase("scan")>]
    [<TestCase("copy")>]
    [<TestCase("build")>]
    let ``normal save names every changed file that failed`` (step: string) =
        let failure = failOnTwoChangedFiles step false
        Assert.That(failure, Is.InstanceOf<IOException>())

        Assert.That(failure.Message, Does.Contain("first.txt").And.Contain("second.txt"))

    /// The new index shares its LocalDirectoryVersions with the earlier Grace Status, so a build that fails on a later file must not
    /// have applied an earlier one. The same Grace Status must then work once the file can be read.
    [<Test>]
    let ``a failed build leaves the earlier Grace Status unchanged`` () =
        withTempRepo (fun root _ ->
            for name in [ "first.txt"; "second.txt" ] do
                File.WriteAllText(Path.Combine(root, name), "original")

            let status = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            for name in [ "first.txt"; "second.txt"; "third.txt" ] do
                File.WriteAllText(Path.Combine(root, name), "changed and longer")

            let differences =
                [
                    FileSystemDifference.Create Change FileSystemEntryType.File "first.txt"
                    FileSystemDifference.Create Add FileSystemEntryType.File "third.txt"
                    FileSystemDifference.Create Change FileSystemEntryType.File "second.txt"
                ]

            /// Reads the root's size and files.
            let contents (graceStatus: GraceStatus) =
                let directoryVersion = getRootDirectoryVersion graceStatus

                directoryVersion.Size,
                directoryVersion.Files
                |> Seq.map (fun file -> $"{file.RelativePath} {file.Sha256Hash}")
                |> Seq.sort
                |> Seq.toList

            /// Builds the new DirectoryVersions from the same Grace Status each time.
            let build () = (getNewGraceStatusAndDirectoryVersions status differences).GetAwaiter().GetResult()

            let before = contents status

            do
                use _held = new FileStream(Path.Combine(root, "second.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)

                Assert.Catch<IOException>(fun () -> build () |> ignore) |> ignore

            Assert.That((contents status = before), Is.True, $"{contents status}")
            let updated, _ = build ()
            Assert.That(contents updated |> snd |> List.length, Is.EqualTo(3)))

    /// A directory removed after the parent listed it cannot contribute an empty subtree.
    [<Test>]
    let ``rebuilding status refuses a directory that disappeared`` () =
        withTempRepo (fun _ _ ->
            let previous = Dictionary<RelativePath, LocalDirectoryVersion>()

            let error =
                Assert.Catch<IOException>(fun () ->
                    (collectDirectoriesAndFiles (RelativePath "vanished") previous GraceStatus.Default parseResult).GetAwaiter().GetResult()
                    |> ignore)

            Assert.That(error.Message, Does.Contain("vanished")))

    /// Exercise the Annotate handler and current state capture together. All status and Reference operations run in memory.
    let private runBranchAnnotate (configuration: GraceConfiguration) localReference lookup selectors =
        configuration.BranchId <- currentBranchId
        configuration.BranchName <- "work"

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                Array.append
                    [|
                        "branch"
                        "annotate"
                        "--path"
                        "src/App.fs"
                        "--correlation-id"
                        correlationId
                    |]
                    selectors
            )

        Assert.That(parsed.Errors, Is.Empty)
        let saves = ResizeArray<BranchId * DirectoryVersionId * string>()
        let requests = ResizeArray<AnnotateParameters>()
        let configuredBranch = { branch true localReference with BranchName = configuration.BranchName }

        let operations =
            { defaultOperations configuredBranch with
                CreateSaveReference =
                    fun root message ->
                        saves.Add(Current().BranchId, root.DirectoryVersionId, message)
                        Task.FromResult(Ok savedReferenceId)
            }

        /// Use the same capture logic as Annotate, with synthetic status and Reference operations.
        let resolve referenceId correlation = resolveCliCurrentStateTargetReference operations referenceId branchAnnotateImplicitSaveMessage correlation

        /// Record the outgoing request without contacting Grace Server.
        let annotate (request: AnnotateParameters) =
            requests.Add request

            let response =
                Grace.Types.Annotation.BranchAnnotationDto.Create(
                    { StartLine = 1; EndLine = 1 },
                    request.TargetReferenceId,
                    request.Path,
                    [||],
                    1,
                    true,
                    [||],
                    [||],
                    [||],
                    [||],
                    [||]
                )

            Task.FromResult(Ok(GraceReturnValue.Create response request.CorrelationId))

        let result = (Grace.CLI.Command.Branch.annotateHandlerWith annotate resolve lookup parsed).GetAwaiter().GetResult()

        match result with
        | Error error -> Assert.Fail(error.Error)
        | Ok _ -> ()

        Seq.exactlyOne requests, saves

    /// The configured Branch and an explicit Reference need no additional Branch lookup.
    let private unexpectedLookup (_: GetBranchParameters) = failwith "Unexpected Branch lookup."

    /// The configured Branch still captures an unsaved root and annotates that Save.
    [<Test>]
    let ``branch annotate on the configured Branch keeps local capture`` () =
        withTempRepo (fun _ configuration ->
            let request, saves = runBranchAnnotate configuration ReferenceDto.Default unexpectedLookup [||]
            Assert.That(Seq.exactlyOne saves, Is.EqualTo((currentBranchId, rootDirectoryId, branchAnnotateImplicitSaveMessage)))
            Assert.That(request.BranchId, Is.EqualTo(string currentBranchId))
            Assert.That(request.TargetReferenceId, Is.EqualTo(savedReferenceId)))

    /// Explicitly naming the configured Branch still reuses a matching Reference.
    [<Test>]
    let ``branch annotate naming the configured Branch reuses its existing Reference`` () =
        withTempRepo (fun _ configuration ->
            let existing = referenceDto (Guid.NewGuid()) rootDirectoryId rootSha
            let request, saves = runBranchAnnotate configuration existing unexpectedLookup [| "--branch-name"; "work" |]
            Assert.That(saves, Is.Empty)
            Assert.That(request.BranchName, Is.EqualTo("work"))
            Assert.That(request.TargetReferenceId, Is.EqualTo(existing.ReferenceId)))

    /// Naming a Reference on another Branch must bypass the configured Branch's unsaved root.
    [<Test>]
    let ``branch annotate on another Branch keeps an explicit Reference`` () =
        withTempRepo (fun _ configuration ->
            let referenceId = Guid.NewGuid()

            let request, saves =
                runBranchAnnotate configuration ReferenceDto.Default unexpectedLookup [| "--branch-name"; "main"; "--reference-id"; string referenceId |]

            Assert.That(saves, Is.Empty)
            Assert.That(request.BranchName, Is.EqualTo("main"))
            Assert.That(request.BranchId, Is.Empty)
            Assert.That(request.TargetReferenceId, Is.EqualTo(referenceId)))

    /// A request for another Branch must use that Branch's latest Reference, even if work already has a Save.
    [<TestCase("name", false)>]
    [<TestCase("name", true)>]
    [<TestCase("id", false)>]
    [<TestCase("other repository", false)>]
    let ``branch annotate on another Branch without a Reference uses its latest version`` selection hasLocalReference =
        withTempRepo (fun _ configuration ->
            configuration.RepositoryName <- "local"
            let existing = referenceDto (Guid.NewGuid()) rootDirectoryId rootSha
            let localReference = if hasLocalReference then existing else ReferenceDto.Default
            let selectedId = Guid.NewGuid()
            let selectedName = if selection = "other repository" then "work" else "main"

            let repositoryId =
                if selection = "other repository" then
                    Guid.NewGuid()
                else
                    configuration.RepositoryId

            let selectors =
                match selection with
                | "id" -> [| "--branch-id"; string selectedId |]
                | "other repository" -> [| "--repository-name"; "other"; "-b"; selectedName |]
                | _ -> [| "--branch-name"; selectedName |]

            let latest =
                { ReferenceDto.Default with
                    OwnerId = configuration.OwnerId
                    OrganizationId = configuration.OrganizationId
                    RepositoryId = repositoryId
                    BranchId = selectedId
                    DirectoryId = Guid.NewGuid()
                    ReferenceId = Guid.NewGuid()
                    ReferenceType = ReferenceType.Commit
                }

            let selected =
                { BranchDto.Default with
                    OwnerId = configuration.OwnerId
                    OrganizationId = configuration.OrganizationId
                    RepositoryId = repositoryId
                    BranchId = selectedId
                    BranchName = selectedName
                    LatestReference = latest
                }

            let lookups = ResizeArray<GetBranchParameters>()

            /// Return one fixed version so we can check both requests against it.
            let lookup (parameters: GetBranchParameters) =
                lookups.Add parameters
                Task.FromResult(Ok(GraceReturnValue.Create selected correlationId))

            let request, saves = runBranchAnnotate configuration localReference lookup selectors

            Assert.Multiple(fun () ->
                Assert.That(saves, Is.Empty)
                Assert.That(request.TargetReferenceId, Is.EqualTo(latest.ReferenceId))
                Assert.That(request.BranchId, Is.EqualTo(string selectedId))
                Assert.That(request.RepositoryId, Is.EqualTo(string repositoryId))
                Assert.That(request.CorrelationId, Is.EqualTo(correlationId))
                Assert.That(configuration.BranchId, Is.EqualTo(currentBranchId)))

            let lookupRequest = Seq.exactlyOne lookups
            Assert.That(lookupRequest.CorrelationId, Is.EqualTo(correlationId))
            Assert.That(lookupRequest.OwnerId, Is.EqualTo(string configuration.OwnerId))
            Assert.That(lookupRequest.OrganizationId, Is.EqualTo(string configuration.OrganizationId))

            if selection = "other repository" then
                Assert.That(lookupRequest.RepositoryId, Is.Empty)
                Assert.That(lookupRequest.RepositoryName, Is.EqualTo("other"))
            else
                Assert.That(lookupRequest.RepositoryId, Is.EqualTo(string repositoryId))

            if selection = "id" then
                Assert.That(lookupRequest.BranchId, Is.EqualTo(string selectedId))
            else
                Assert.That(lookupRequest.BranchId, Is.Empty)
                Assert.That(lookupRequest.BranchName, Is.EqualTo(selectedName)))

    /// Verifies that explicit reference bypasses local state capture.
    [<Test>]
    let ``explicit reference bypasses local state capture`` () =
        let explicitReferenceId = Guid.NewGuid()
        /// Tracks get Branch Called changes so this scenario can assert the resulting side effect explicitly.
        let mutable getBranchCalled = false

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                GetBranch =
                    fun () ->
                        getBranchCalled <- true
                        Task.FromResult(Ok(GraceReturnValue.Create BranchDto.Default correlationId))
            }

        let result = (resolveCliCurrentStateTargetReference operations (Some explicitReferenceId) branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal explicitReferenceId

            captured.Source |> should equal ExplicitReference
            captured.CreatedSaveMessage |> should equal None
            getBranchCalled |> should equal false
        | Error error -> Assert.Fail($"Expected explicit reference success, got: {error.Error}")

    /// Verifies that grace watch state uses matching existing branch reference.
    [<Test>]
    let ``GraceWatch state uses matching existing branch reference`` () =
        let latest = referenceDto savedReferenceId rootDirectoryId rootSha

        let watchStatus: GraceWatchStatus =
            {
                UpdatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                IsStartupClaim = false
                RepositoryId = RepositoryId.Empty
                RepositoryName = RepositoryName String.Empty
                BranchId = BranchId.Empty
                BranchName = BranchName String.Empty
                ConfigurationVersionId = Guid.Empty
                RootDirectory = Environment.CurrentDirectory
                HasPendingWatchWork = false
                IsWorkingTreeClean = true
                RootDirectoryId = rootDirectoryId
                RootDirectorySha256Hash = rootSha
                RootDirectoryBlake3Hash = rootBlake3
                LastFileUploadInstant = NodaTime.Instant.MinValue
                LastDirectoryVersionInstant = NodaTime.Instant.MinValue
                DirectoryIds = HashSet<DirectoryVersionId>([| rootDirectoryId |])
            }

        /// Tracks read Status Called changes so this scenario can assert the resulting side effect explicitly.
        let mutable readStatusCalled = false

        let operations =
            { defaultOperations (branch true latest) with
                GetGraceWatchStatus = fun () -> Task.FromResult(Some watchStatus)
                ReadGraceStatus =
                    fun () ->
                        readStatusCalled <- true
                        Task.FromResult(graceStatus rootDirectoryId rootSha)
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal savedReferenceId

            captured.RootDirectoryId |> should equal rootDirectoryId

            captured.RootDirectoryBlake3Hash |> should equal rootBlake3

            captured.Source |> should equal GraceWatch
            readStatusCalled |> should equal false
        | Error error -> Assert.Fail($"Expected GraceWatch success, got: {error.Error}")

    /// Verifies that unchanged local state reuses same root reference when local blake3 is unknown.
    [<Test>]
    let ``unchanged local state reuses same root reference when local BLAKE3 is unknown`` () =
        let latest = referenceDto savedReferenceId rootDirectoryId rootSha
        let unknownRootBlake3 = Blake3Hash String.Empty
        /// Tracks create Save Called changes so this scenario can assert the resulting side effect explicitly.
        let mutable createSaveCalled = false

        let operations =
            { defaultOperations (branch false latest) with
                ReadGraceStatus = fun () -> Task.FromResult(graceStatusWithRootBlake3 rootDirectoryId rootSha unknownRootBlake3)
                CreateSaveReference =
                    fun _ _ ->
                        createSaveCalled <- true
                        Task.FromResult(Ok(Guid.NewGuid()))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal savedReferenceId

            captured.RootDirectoryId |> should equal rootDirectoryId

            captured.RootDirectorySha256Hash |> should equal rootSha

            captured.RootDirectoryBlake3Hash |> should equal rootBlake3

            captured.Source |> should equal ExistingReference
            createSaveCalled |> should equal false
        | Error error -> Assert.Fail($"Expected unknown local BLAKE3 to reuse existing reference, got: {error.Error}")

    /// Verifies that unchanged local state does not reuse same sha 256 reference with different blake3.
    [<Test>]
    let ``unchanged local state does not reuse same SHA-256 reference with different BLAKE3`` () =
        let staleReferenceId = Guid.NewGuid()
        let createdSaveId = Guid.NewGuid()
        let differentBlake3 = Blake3Hash "different-root-blake3"
        let staleReference = { referenceDto staleReferenceId rootDirectoryId rootSha with Blake3Hash = differentBlake3 }
        /// Tracks created Save Root changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSaveRoot = Unchecked.defaultof<LocalDirectoryVersion>

        let operations =
            { defaultOperations (branch true staleReference) with
                CreateSaveReference =
                    fun rootDirectoryVersion _ ->
                        createdSaveRoot <- rootDirectoryVersion
                        Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            captured.TargetReferenceId |> should not' (equal staleReferenceId)

            captured.RootDirectoryId |> should equal rootDirectoryId

            captured.RootDirectorySha256Hash |> should equal rootSha

            captured.RootDirectoryBlake3Hash |> should equal rootBlake3

            captured.Source |> should equal CreatedSave

            createdSaveRoot.Sha256Hash |> should equal rootSha

            createdSaveRoot.Blake3Hash |> should equal rootBlake3
        | Error error -> Assert.Fail($"Expected mismatched BLAKE3 reference to create a new save, got: {error.Error}")

    /// Verifies that unchanged child branch does not use parent based on reference.
    [<Test>]
    let ``unchanged child branch does not use parent BasedOn reference`` () =
        let parentReferenceId = Guid.NewGuid()
        let createdSaveId = Guid.NewGuid()
        /// Tracks created Save changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSave = false

        let parentBasedOn = { referenceDto parentReferenceId rootDirectoryId rootSha with BranchId = parentBranchId }

        let branchDto = { branch true ReferenceDto.Default with BasedOn = parentBasedOn }

        let operations =
            { defaultOperations branchDto with
                CreateSaveReference =
                    fun rootDirectoryVersion _ ->
                        createdSave <- true

                        rootDirectoryVersion.DirectoryVersionId |> should equal rootDirectoryId

                        rootDirectoryVersion.Sha256Hash |> should equal rootSha

                        rootDirectoryVersion.Blake3Hash |> should equal rootBlake3

                        Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            captured.Source |> should equal CreatedSave
            createdSave |> should equal true
        | Error error -> Assert.Fail($"Expected implicit Save success, got: {error.Error}")

    /// A switch may prepare a rename in either order, but may not start building a colliding tree.
    [<TestCase("collision")>]
    [<TestCase("addFirst")>]
    [<TestCase("deleteFirst")>]
    let SwitchSaveSiblings (scenario: string) =
        let status = graceStatus rootDirectoryId rootSha

        status.Index[rootDirectoryId].Files.Add(fileVersion "Foo.fs" "old")

        let add = FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.File "foo.fs"
        let remove = FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File "Foo.fs"

        let changes =
            match scenario with
            | "addFirst" -> [ add; remove ]
            | "deleteFirst" -> [ remove; add ]
            | _ -> [ add ]

        let mutable built = false
        let build _ _ = built <- true
        let command = System.CommandLine.Command("switch")
        command.Options.Add(Common.Options.output)
        let parsed = command.Parse([| "--output"; "Json" |])

        let result =
            try
                Grace.CLI.Command.Branch.prepareSwitchSave correlationId build status (List<FileSystemDifference>(changes))
            with :? InvalidOperationException as ex ->
                Assert.Fail($"Switch preflight threw instead of returning GraceError: {ex.Message}")
                reraise ()

        if scenario = "collision" then
            Assert.That(built, Is.False)
            use output = new StringWriter()
            let original = Console.Out

            try
                Console.SetOut(output)

                match result with
                | Ok _ -> Assert.Fail("Allowed a colliding switch Save.")
                | Error error ->
                    let exitCode = Grace.CLI.Command.Branch.reportSwitchError parsed error
                    Assert.That(exitCode, Is.EqualTo(-1))
            finally
                Console.SetOut(original)

            use document = System.Text.Json.JsonDocument.Parse(output.ToString())
            let root = document.RootElement
            Assert.That(root.GetProperty("CorrelationId").GetString(), Is.EqualTo(correlationId))
            Assert.That(root.GetProperty("Error").GetString(), Does.Contain("colliding").And.Contain("foo.fs"))
            Assert.That(output.ToString(), Does.Not.Contain("Stack trace"))
        else
            Assert.That(Result.isOk result, Is.True)
            Assert.That(built, Is.True)

    /// All update-index output modes must validate the newly scanned status before replacing local state.
    [<TestCase("foo.fs", false)>]
    [<TestCase("Other.fs", true)>]
    let UpdateIndexSiblings (second: string, allowed: bool) =
        let status = graceStatus rootDirectoryId rootSha
        let files = status.Index[rootDirectoryId].Files
        files.Add(fileVersion "Foo.fs" "first")
        files.Add(fileVersion second "second")
        let mutable written = false
        let write () = Grace.CLI.Command.Maintenance.writeUpdatedIndexStatus (fun _ -> written <- true) status

        try
            write ()
        with :? InvalidOperationException as ex when not allowed ->
            Assert.That(ex.Message, Does.Contain("colliding"))

        Assert.That(written, Is.EqualTo(allowed))

    /// Exercise the last point before cache writes, including a repair and both rename orders.
    [<TestCase("collision", false)>]
    [<TestCase("directory", false)>]
    [<TestCase("repair", true)>]
    [<TestCase("addFirst", true)>]
    [<TestCase("deleteFirst", true)>]
    let SiblingPreflight (scenario: string, allowed: bool) =
        let status = graceStatus rootDirectoryId rootSha
        let files = status.Index[rootDirectoryId].Files
        files.Add(fileVersion "Foo.fs" "existing")

        if scenario = "repair" then
            files.Add(fileVersion "foo.fs" "other")

        let kind =
            if scenario = "directory" then
                FileSystemEntryType.Directory
            else
                FileSystemEntryType.File

        let add = FileSystemDifference.Create DifferenceType.Add kind "foo.fs"
        let remove = FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File "Foo.fs"

        let changes =
            match scenario with
            | "repair" -> [ remove ]
            | "addFirst" -> [ add; remove ]
            | "deleteFirst" -> [ remove; add ]
            | _ -> [ add ]

        let mutable cached = false

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ReadGraceStatus = fun () -> Task.FromResult(status)
                ScanForDifferences = fun _ -> Task.FromResult(List<FileSystemDifference>(changes))
                CopyUpdatedFilesToObjectCache =
                    fun _ ->
                        cached <- true
                        Task.FromResult(Seq.empty<LocalFileVersion>)
                UploadFileVersions = fun _ -> Task.FromResult(Error(GraceError.Create "Reached upload" correlationId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        Assert.That(cached, Is.EqualTo(allowed), "Unexpected cache write decision")

        match result with
        | Error error when allowed -> Assert.That(error.Error, Is.EqualTo("Reached upload"))
        | Error error -> Assert.That(error.Error, Does.Contain("colliding"))
        | Ok _ -> Assert.Fail("Unexpected Save.")

    /// Verifies that local changes auto create save with annotate message.
    [<Test>]
    let ``local changes auto-create save with annotate message`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let createdSaveId = Guid.NewGuid()
        /// Tracks uploaded Directories changes so this scenario can assert the resulting side effect explicitly.
        let mutable uploadedDirectories = false
        /// Tracks applied Status changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedStatus = false
        /// Tracks save Message changes so this scenario can assert the resulting side effect explicitly.
        let mutable saveMessage = String.Empty
        /// Tracks created Save Root changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSaveRoot = Unchecked.defaultof<LocalDirectoryVersion>

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory (RelativePath "new-folder")
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha
        let updatedRoot = rootDirectoryVersion updatedRootId updatedRootSha

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadDirectoryVersions =
                    fun _ ->
                        uploadedDirectories <- true
                        Task.FromResult(Ok())
                ApplyGraceStatusIncremental =
                    fun _ _ _ ->
                        appliedStatus <- true
                        Task.FromResult(())
                CreateSaveReference =
                    fun rootDirectoryVersion message ->
                        createdSaveRoot <- rootDirectoryVersion
                        saveMessage <- message
                        Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            captured.RootDirectoryId |> should equal updatedRootId

            captured.RootDirectoryBlake3Hash |> should equal createdSaveRoot.Blake3Hash

            createdSaveRoot.Blake3Hash |> should not' (equal (Blake3Hash String.Empty))

            captured.Source |> should equal CreatedSave

            captured.CreatedSaveMessage
            |> should equal (Some branchAnnotateImplicitSaveMessage)

            saveMessage |> should equal branchAnnotateImplicitSaveMessage

            uploadedDirectories |> should equal true
            appliedStatus |> should equal true
        | Error error -> Assert.Fail($"Expected auto-save success, got: {error.Error}")

    /// Annotate's implicit Save must preserve the times of both uploaded files and unchanged siblings for the next scan.
    [<Test>]
    let ``scan after annotate skips unchanged files and finds edits to either size or write time`` () =
        withTempRepo (fun root configuration ->
            let sibling = Path.Combine(root, "sibling.txt")
            let added = Path.Combine(root, "added.txt")
            let firstWrite = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
            File.WriteAllText(sibling, "first")
            File.SetLastWriteTimeUtc(sibling, firstWrite)

            let previousStatus = (createNewGraceStatusFile GraceStatus.Default parseResult).GetAwaiter().GetResult()

            let savedRoot = (getRootDirectoryVersion previousStatus).ToDirectoryVersion

            File.WriteAllText(added, "second")
            File.SetLastWriteTimeUtc(added, firstWrite.AddMinutes(1.0))
            let siblingTime = File.GetLastWriteTimeUtc sibling
            let addedTime = File.GetLastWriteTimeUtc added
            let mutable appliedStatus = GraceStatus.Default
            let mutable appliedRoot = LocalDirectoryVersion.Default

            let operations =
                { defaultOperations (branch true ReferenceDto.Default) with
                    ReadGraceStatus = fun () -> Task.FromResult(previousStatus)
                    ScanForDifferences = scanForDifferences
                    BuildUpdatedGraceStatus = getNewGraceStatusAndDirectoryVersions
                    UploadFileVersions = fun files -> Task.FromResult(Ok(files |> Seq.map (fun file -> file.ToFileVersion) |> Seq.toArray))
                    GetSavedDirectoryVersions = fun _ -> Task.FromResult(Ok [| savedRoot |])
                    ApplyGraceStatusIncremental =
                        fun status versions _ ->
                            appliedStatus <- status
                            appliedRoot <- Seq.exactlyOne versions
                            Task.FromResult(())
                }

            match (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).GetAwaiter().GetResult() with
            | Error error -> Assert.Fail(error.Error)
            | Ok captured -> Assert.That(captured.Source, Is.EqualTo(CreatedSave))

            for directory in [ appliedRoot; getRootDirectoryVersion appliedStatus ] do
                let times =
                    directory.Files
                    |> Seq.map (fun file -> file.RelativePath, file.LastWriteTimeUtc)
                    |> dict

                Assert.That(times[RelativePath "added.txt"], Is.EqualTo(addedTime))
                Assert.That(times[RelativePath "sibling.txt"], Is.EqualTo(siblingTime))

            let whileLocked =
                use _added = new FileStream(added, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                use _sibling = new FileStream(sibling, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                scanReadOnly configuration appliedStatus

            Assert.That(whileLocked, Is.Empty)
            File.WriteAllText(added, "edited")
            File.SetLastWriteTimeUtc(added, addedTime.AddMinutes(1.0))
            File.WriteAllText(sibling, "longer")
            File.SetLastWriteTimeUtc(sibling, siblingTime)

            Assert.That(
                scanReadOnly configuration appliedStatus,
                Is.EquivalentTo(
                    [|
                        DifferenceType.Change, RelativePath "added.txt"
                        DifferenceType.Change, RelativePath "sibling.txt"
                    |]
                )
            ))

    /// Verifies that delete only file changes create save after directory upload and then apply local status.
    [<Test>]
    let ``delete-only file changes create save after directory upload and then apply local status`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-delete-sha"
        let createdSaveId = Guid.NewGuid()
        let saveMessage = "Delete deleted.txt"
        let operationOrder = ResizeArray<string>()
        /// Tracks uploaded File Versions changes so this scenario can assert the resulting side effect explicitly.
        let mutable uploadedFileVersions = Seq.empty<LocalFileVersion>
        /// Tracks saved Directory Versions changes so this scenario can assert the resulting side effect explicitly.
        let mutable savedDirectoryVersions = List<DirectoryVersion>()
        /// Tracks created Save Root changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSaveRoot = Unchecked.defaultof<LocalDirectoryVersion>
        /// Tracks created Save Message changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSaveMessage = String.Empty
        /// Tracks applied Status changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedStatus = GraceStatus.Default
        /// Tracks applied Directory Versions changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedDirectoryVersions = Seq.empty<LocalDirectoryVersion>
        /// Tracks applied Differences changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedDifferences = Seq.empty<FileSystemDifference>

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File (RelativePath "deleted.txt")
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot = rootDirectoryVersion updatedRootId updatedRootSha

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions =
                    fun fileVersions ->
                        uploadedFileVersions <- fileVersions |> Seq.toArray
                        Task.FromResult(Ok Array.empty<FileVersion>)
                UploadDirectoryVersions =
                    fun directoryVersions ->
                        operationOrder.Add("upload-directories")
                        savedDirectoryVersions <- directoryVersions
                        Task.FromResult(Ok())
                CreateSaveReference =
                    fun rootDirectoryVersion message ->
                        operationOrder.Add("create-save")
                        createdSaveRoot <- rootDirectoryVersion
                        createdSaveMessage <- message
                        Task.FromResult(Ok(createdSaveId))
                ApplyGraceStatusIncremental =
                    fun status directoryVersions applied ->
                        operationOrder.Add("apply-status")
                        appliedStatus <- status
                        appliedDirectoryVersions <- directoryVersions |> Seq.toArray
                        appliedDifferences <- applied |> Seq.toArray
                        Task.FromResult(())
            }

        let result = (resolveCliCurrentStateTargetReference operations None saveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            captured.Source |> should equal CreatedSave

            captured.RootDirectoryId |> should equal updatedRootId

            uploadedFileVersions |> Seq.isEmpty |> should equal true

            savedDirectoryVersions.Count |> should equal 1

            savedDirectoryVersions[0].DirectoryVersionId |> should equal updatedRootId

            createdSaveRoot.DirectoryVersionId |> should equal updatedRootId

            createdSaveMessage |> should equal saveMessage

            appliedStatus.RootDirectoryId |> should equal updatedRootId

            appliedDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
            |> should equal [| updatedRootId |]

            appliedDifferences
            |> Seq.map (fun difference -> difference.DifferenceType, difference.FileSystemEntryType, difference.RelativePath)
            |> should
                equal
                [|
                    DifferenceType.Delete, FileSystemEntryType.File, RelativePath "deleted.txt"
                |]

            operationOrder
            |> Seq.toArray
            |> should equal [| "upload-directories"; "create-save"; "apply-status" |]
        | Error error -> Assert.Fail($"Expected delete-only auto-save success, got: {error.Error}")

    /// Verifies that changed file upload selection comes from updated directory versions.
    [<Test>]
    let ``changed file upload selection comes from updated directory versions`` () =
        let changedPath = RelativePath "src/cached-large.bin"
        let unchangedPath = RelativePath "src/unchanged-large.bin"

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (Sha256Hash "changed-file-sha")
                (Blake3Hash(String.replicate 64 "a"))
                true
                42L
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let unchangedFile =
            LocalFileVersion.CreateWithHashes
                unchangedPath
                (Sha256Hash "unchanged-file-sha")
                (Blake3Hash(String.replicate 64 "b"))
                true
                43L
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                    FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory (RelativePath "src/new-folder")
                |]
            )

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                rootDirectoryId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                rootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile; unchangedFile |]))
                (changedFile.Size + unchangedFile.Size)
                DateTime.UtcNow

        let selected = getChangedFileVersionsReferencedByUpdatedDirectories differences (List<LocalDirectoryVersion>([| updatedRoot |]))

        selected |> should equal [ changedFile ]

    /// Verifies that local changes upload changed file versions already present in object cache.
    [<Test>]
    let ``local changes upload changed file versions already present in object cache`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let createdSaveId = Guid.NewGuid()
        let changedPath = RelativePath "src/file.txt"

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (Sha256Hash "changed-file-sha")
                (Blake3Hash(String.replicate 64 "a"))
                false
                12L
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        /// Tracks uploaded Files changes so this scenario can assert the resulting side effect explicitly.
        let mutable uploadedFiles = List<LocalFileVersion>()

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                updatedRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                updatedRootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile |]))
                changedFile.Size
                DateTime.UtcNow

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                CopyUpdatedFilesToObjectCache = fun _ -> Task.FromResult(Seq.empty<LocalFileVersion>)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions =
                    fun fileVersions ->
                        uploadedFiles <- List<LocalFileVersion>(fileVersions)

                        Task.FromResult(
                            Ok(
                                fileVersions
                                |> Seq.map (fun fileVersion -> fileVersion.ToFileVersion)
                                |> Seq.toArray
                            )
                        )
                CreateSaveReference = fun _ _ -> Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            uploadedFiles.Count |> should equal 1

            uploadedFiles[0].RelativePath |> should equal changedPath

            uploadedFiles[0].Sha256Hash |> should equal changedFile.Sha256Hash
        | Error error -> Assert.Fail($"Expected auto-save success, got: {error.Error}")

    /// Verifies that local changes save directory versions with enriched uploaded file versions.
    [<Test>]
    let ``local changes save directory versions with enriched uploaded file versions`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let createdSaveId = Guid.NewGuid()
        let changedPath = RelativePath "src/large.bin"
        let payload = Encoding.UTF8.GetBytes("large manifest-backed payload")

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (sha256Hash payload)
                (Blake3Hash(ContentAddress.computeBlake3Hex payload))
                true
                (int64 payload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let uploadedFile = changedFile.ToFileVersion
        uploadedFile.Blake3Hash <- Blake3Hash(ContentAddress.computeBlake3Hex payload)
        uploadedFile.ContentReference <- manifestReferenceFor payload

        /// Tracks saved Directory Files changes so this scenario can assert the resulting side effect explicitly.
        let mutable savedDirectoryFiles = List<FileVersion>()

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                updatedRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                updatedRootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile |]))
                changedFile.Size
                DateTime.UtcNow

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions = fun _ -> Task.FromResult(Ok [| uploadedFile |])
                UploadDirectoryVersions =
                    fun directoryVersions ->
                        savedDirectoryFiles <- directoryVersions[0].Files
                        Task.FromResult(Ok())
                CreateSaveReference = fun _ _ -> Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            savedDirectoryFiles.Count |> should equal 1

            savedDirectoryFiles[0].Blake3Hash |> should equal uploadedFile.Blake3Hash

            savedDirectoryFiles[0].ContentReference.ReferenceType
            |> should equal FileContentReferenceType.FileManifest
        | Error error -> Assert.Fail($"Expected auto-save success, got: {error.Error}")

    /// An unchanged file without BLAKE3 cannot borrow a saved manifest using only its path and SHA-256.
    [<Test>]
    let ``local changes refuse an unchanged sibling without BLAKE3 before saving`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let changedPath = RelativePath "src/changed.txt"
        let unchangedPath = RelativePath "src/unknown-blake3-large.bin"
        let changedPayload = Encoding.UTF8.GetBytes("changed whole-file payload")
        let unchangedPayload = Encoding.UTF8.GetBytes("unchanged manifest-backed payload with unknown local blake3")

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (sha256Hash changedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex changedPayload))
                false
                (int64 changedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let trustedUnchangedFile =
            LocalFileVersion.CreateWithHashes
                unchangedPath
                (sha256Hash unchangedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex unchangedPayload))
                true
                (int64 unchangedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let uploadedChangedFile = changedFile.ToFileVersion
        let unchangedLocalFile = { trustedUnchangedFile with Blake3Hash = String.Empty }
        let savedManifestFile = trustedUnchangedFile.ToFileVersion
        savedManifestFile.ContentReference <- manifestReferenceFor unchangedPayload

        let savedRoot =
            DirectoryVersion.CreateWithHashes
                rootDirectoryId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                rootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<FileVersion>([| savedManifestFile |]))
                trustedUnchangedFile.Size


        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                updatedRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                updatedRootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile; unchangedLocalFile |]))
                (changedFile.Size + unchangedLocalFile.Size)
                DateTime.UtcNow

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions = fun _ -> Task.FromResult(Ok [| uploadedChangedFile |])
                GetSavedDirectoryVersions = fun _ -> Task.FromResult(Ok [| savedRoot |])
                UploadDirectoryVersions = fun _ -> failwith "Uploaded a DirectoryVersion with an invalid file."
                CreateSaveReference = fun _ _ -> failwith "Created a Save with an invalid file."
            }

        let error =
            Assert.Throws<ArgumentException>(fun () ->
                (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).GetAwaiter().GetResult()
                |> ignore)

        Assert.That(error.ParamName, Is.EqualTo "blake3Hash")

    /// Verifies that local changes do not preserve trusted manifest reference when populated blake3 conflicts.
    [<Test>]
    let ``local changes do not preserve trusted manifest reference when populated BLAKE3 conflicts`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let createdSaveId = Guid.NewGuid()
        let changedPath = RelativePath "src/changed.txt"
        let unchangedPath = RelativePath "src/conflicting-blake3-large.bin"
        let changedPayload = Encoding.UTF8.GetBytes("changed whole-file payload")
        let unchangedPayload = Encoding.UTF8.GetBytes("unchanged manifest-backed payload with conflicting local blake3")

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (sha256Hash changedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex changedPayload))
                false
                (int64 changedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let conflictingLocalFile =
            LocalFileVersion.CreateWithHashes
                unchangedPath
                (sha256Hash unchangedPayload)
                (Blake3Hash(String.replicate 64 "c"))
                true
                (int64 unchangedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let trustedUnchangedFile =
            LocalFileVersion.CreateWithHashes
                unchangedPath
                (sha256Hash unchangedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex unchangedPayload))
                true
                (int64 unchangedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let uploadedChangedFile = changedFile.ToFileVersion
        let savedManifestFile = trustedUnchangedFile.ToFileVersion
        savedManifestFile.ContentReference <- manifestReferenceFor unchangedPayload

        let savedRoot =
            DirectoryVersion.CreateWithHashes
                rootDirectoryId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                rootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<FileVersion>([| savedManifestFile |]))
                trustedUnchangedFile.Size

        /// Tracks saved Directory Files changes so this scenario can assert the resulting side effect explicitly.
        let mutable savedDirectoryFiles = List<FileVersion>()

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                updatedRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                updatedRootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile; conflictingLocalFile |]))
                (changedFile.Size + conflictingLocalFile.Size)
                DateTime.UtcNow

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions = fun _ -> Task.FromResult(Ok [| uploadedChangedFile |])
                GetSavedDirectoryVersions = fun _ -> Task.FromResult(Ok [| savedRoot |])
                UploadDirectoryVersions =
                    fun directoryVersions ->
                        savedDirectoryFiles <- directoryVersions[0].Files
                        Task.FromResult(Ok())
                CreateSaveReference = fun _ _ -> Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            let unchangedSavedFile =
                savedDirectoryFiles
                |> Seq.find (fun fileVersion -> fileVersion.RelativePath = unchangedPath)

            unchangedSavedFile.Blake3Hash |> should equal conflictingLocalFile.Blake3Hash

            unchangedSavedFile.ContentReference.ReferenceType
            |> should equal FileContentReferenceType.WholeFileContent
        | Error error -> Assert.Fail($"Expected conflicting local BLAKE3 to avoid manifest preservation, got: {error.Error}")

    /// Verifies that local changes preserve saved manifest references and dual hash save identity.
    [<Test>]
    let ``local changes preserve saved manifest references and dual-hash save identity`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        let createdSaveId = Guid.NewGuid()
        let changedPath = RelativePath "src/changed.txt"
        let unchangedPath = RelativePath "src/unchanged-large-proof.bin"
        let changedPayload = Encoding.UTF8.GetBytes("changed whole-file payload")
        let unchangedPayload = Encoding.UTF8.GetBytes("unchanged manifest-backed payload with current dual hashes")

        let changedFile =
            LocalFileVersion.CreateWithHashes
                changedPath
                (sha256Hash changedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex changedPayload))
                false
                (int64 changedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let unchangedFile =
            LocalFileVersion.CreateWithHashes
                unchangedPath
                (sha256Hash unchangedPayload)
                (Blake3Hash(ContentAddress.computeBlake3Hex unchangedPayload))
                true
                (int64 unchangedPayload.Length)
                (Grace.Shared.Utilities.getCurrentInstant ())
                true
                DateTime.UtcNow

        let savedManifestFile = unchangedFile.ToFileVersion
        savedManifestFile.ContentReference <- manifestReferenceFor unchangedPayload

        let savedRoot =
            DirectoryVersion.CreateWithHashes
                rootDirectoryId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                rootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<FileVersion>([| savedManifestFile |]))
                unchangedFile.Size

        /// Tracks saved Directory Versions changes so this scenario can assert the resulting side effect explicitly.
        let mutable savedDirectoryVersions = List<DirectoryVersion>()
        /// Tracks created Save Root changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSaveRoot = Unchecked.defaultof<LocalDirectoryVersion>
        /// Tracks applied Status changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedStatus = GraceStatus.Default
        /// Tracks applied Directory Versions changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedDirectoryVersions = List<LocalDirectoryVersion>()

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File changedPath
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha

        let updatedRoot =
            LocalDirectoryVersion.CreateWithHashes
                updatedRootId
                OwnerId.Empty
                OrganizationId.Empty
                RepositoryId.Empty
                Constants.RootDirectoryPath
                updatedRootSha
                rootBlake3
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>([| changedFile; unchangedFile |]))
                (changedFile.Size + unchangedFile.Size)
                DateTime.UtcNow

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                UploadFileVersions = fun _ -> Task.FromResult(Ok [| changedFile.ToFileVersion |])
                GetSavedDirectoryVersions = fun _ -> Task.FromResult(Ok [| savedRoot |])
                UploadDirectoryVersions =
                    fun directoryVersions ->
                        savedDirectoryVersions <- directoryVersions
                        Task.FromResult(Ok())
                ApplyGraceStatusIncremental =
                    fun status directoryVersions _ ->
                        appliedStatus <- status
                        appliedDirectoryVersions <- List<LocalDirectoryVersion>(directoryVersions)
                        Task.FromResult(())
                CreateSaveReference =
                    fun rootDirectoryVersion _ ->
                        createdSaveRoot <- rootDirectoryVersion
                        Task.FromResult(Ok(createdSaveId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured ->
            captured.TargetReferenceId |> should equal createdSaveId

            captured.RootDirectoryId |> should equal updatedRootId

            savedDirectoryVersions.Count |> should equal 1

            let savedDirectoryVersion = savedDirectoryVersions[0]

            savedDirectoryVersion.Files.Count |> should equal 2

            let unchangedSavedFile =
                savedDirectoryVersion.Files
                |> Seq.find (fun fileVersion -> fileVersion.RelativePath = unchangedPath)

            unchangedSavedFile.Blake3Hash |> should equal savedManifestFile.Blake3Hash

            unchangedSavedFile.ContentReference.ReferenceType
            |> should equal FileContentReferenceType.FileManifest

            createdSaveRoot.Sha256Hash |> should equal savedDirectoryVersion.Sha256Hash

            createdSaveRoot.Blake3Hash |> should equal savedDirectoryVersion.Blake3Hash

            appliedStatus.RootDirectorySha256Hash
            |> should equal savedDirectoryVersion.Sha256Hash

            appliedStatus.RootDirectoryBlake3Hash
            |> should equal savedDirectoryVersion.Blake3Hash

            let appliedRoot =
                appliedDirectoryVersions
                |> Seq.find (fun directoryVersion -> directoryVersion.DirectoryVersionId = updatedRootId)

            appliedRoot.Sha256Hash |> should equal savedDirectoryVersion.Sha256Hash

            appliedRoot.Blake3Hash |> should equal savedDirectoryVersion.Blake3Hash
        | Error error -> Assert.Fail($"Expected auto-save success, got: {error.Error}")

    /// Verifies that local changes do not apply local status when save reference creation fails.
    [<Test>]
    let ``local changes do not apply local status when save reference creation fails`` () =
        let updatedRootId = Guid.NewGuid()
        let updatedRootSha = Sha256Hash "updated-root-sha"
        /// Tracks applied Status changes so this scenario can assert the resulting side effect explicitly.
        let mutable appliedStatus = false

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory (RelativePath "new-folder")
                |]
            )

        let updatedStatus = graceStatus updatedRootId updatedRootSha
        let updatedRoot = rootDirectoryVersion updatedRootId updatedRootSha

        let operations =
            { defaultOperations (branch true ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                BuildUpdatedGraceStatus = fun _ _ -> Task.FromResult(updatedStatus, List<LocalDirectoryVersion>([| updatedRoot |]))
                ApplyGraceStatusIncremental =
                    fun _ _ _ ->
                        appliedStatus <- true
                        Task.FromResult(())
                CreateSaveReference = fun _ _ -> Task.FromResult(Error(GraceError.Create "save reference failed" correlationId))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured -> Assert.Fail($"Expected save-reference failure, got: {captured}")
        | Error error ->
            error.Error |> should contain "save reference failed"

            appliedStatus |> should equal false

    /// Verifies that read only current state scan detects changed blake3 when sha 256 still matches.
    [<Test>]
    let ``read-only current-state scan detects changed BLAKE3 when SHA-256 still matches`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-current-state-scan-{Guid.NewGuid():N}")
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
        let filePath = Path.Combine(root, "same-sha-different-blake3.txt")
        let relativePath = RelativePath "same-sha-different-blake3.txt"

        try
            Directory.CreateDirectory(root) |> ignore

            Directory.CreateDirectory(graceDirectory) |> ignore

            let payload = Encoding.UTF8.GetBytes("same sha, different blake3")
            File.WriteAllBytes(filePath, payload)

            let fileInfo = FileInfo(filePath)

            let priorFile =
                LocalFileVersion.CreateWithHashes
                    relativePath
                    (sha256Hash payload)
                    (Blake3Hash(String.replicate 64 "d"))
                    false
                    fileInfo.Length
                    (Grace.Shared.Utilities.getCurrentInstant ())
                    true
                    (fileInfo.LastWriteTimeUtc.AddSeconds(-10.0))

            let previousRoot = rootDirectoryVersion rootDirectoryId rootSha

            previousRoot.Files <- List<LocalFileVersion>([| priorFile |])
            previousRoot.Size <- priorFile.Size

            let index = GraceIndex()

            index.TryAdd(rootDirectoryId, previousRoot) |> ignore

            let previousStatus =
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = rootDirectoryId
                    RootDirectorySha256Hash = rootSha
                    RootDirectoryBlake3Hash = rootBlake3
                }

            let scanInput =
                {
                    RootDirectory = root
                    GraceDirectory = graceDirectory
                    GraceStatusFile = Path.Combine(graceDirectory, Constants.GraceLocalStateDbFileName)
                    DirectoryIgnoreEntries = Array.empty
                    FileIgnoreEntries = Array.empty
                    Libraries = Array.empty
                }

            match (scanWorkingTreeForDifferencesReadOnly scanInput previousStatus).Result with
            | Error error -> Assert.Fail($"Expected scan success, got: {error}")
            | Ok differences ->
                differences.Count |> should equal 1

                differences[0].DifferenceType |> should equal DifferenceType.Change

                differences[0].RelativePath |> should equal relativePath
        finally
            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// Verifies that update working directory replaces same sha file when blake3 changes.
    [<Test>]
    let ``updateWorkingDirectory replaces same-sha file when blake3 changes`` () =
        withTempRepo (fun root configuration ->
            let relativePath = RelativePath "collision.txt"
            let sharedSha256Hash = Sha256Hash "same-sha256"
            let previousBlake3Hash = Blake3Hash(String.replicate 64 "e")
            let updatedBlake3Hash = Blake3Hash(String.replicate 64 "f")
            let previousBytes = Encoding.UTF8.GetBytes("old-bytes")
            let updatedBytes = Encoding.UTF8.GetBytes("new-bytes")
            let workingFilePath = Path.Combine(root, string relativePath)

            File.WriteAllBytes(workingFilePath, previousBytes)

            let previousFile =
                LocalFileVersion.CreateWithHashes
                    relativePath
                    sharedSha256Hash
                    previousBlake3Hash
                    false
                    (int64 previousBytes.Length)
                    (Grace.Shared.Utilities.getCurrentInstant ())
                    true
                    DateTime.UtcNow

            let previousRoot =
                LocalDirectoryVersion.CreateWithHashes
                    rootDirectoryId
                    configuration.OwnerId
                    configuration.OrganizationId
                    configuration.RepositoryId
                    Constants.RootDirectoryPath
                    rootSha
                    (Blake3Hash "previous-root-blake3")
                    (List<DirectoryVersionId>())
                    (List<LocalFileVersion>([| previousFile |]))
                    (int64 previousBytes.Length)
                    DateTime.UtcNow

            let previousIndex = GraceIndex()

            previousIndex.TryAdd(rootDirectoryId, previousRoot) |> ignore

            let previousStatus = { GraceStatus.Default with Index = previousIndex; RootDirectoryId = rootDirectoryId; RootDirectorySha256Hash = rootSha }

            let updatedFile = FileVersion.CreateWithHashes relativePath sharedSha256Hash updatedBlake3Hash String.Empty false (int64 updatedBytes.Length)

            let updatedRoot =
                DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    configuration.OwnerId
                    configuration.OrganizationId
                    configuration.RepositoryId
                    Constants.RootDirectoryPath
                    (Sha256Hash "updated-root-sha")
                    (Blake3Hash "updated-root-blake3")
                    (List<DirectoryVersionId>())
                    (List<FileVersion>([| updatedFile |]))
                    (int64 updatedBytes.Length)

            let updatedDto = { DirectoryVersionDto.Default with DirectoryVersion = updatedRoot; RecursiveSize = int64 updatedBytes.Length }

            let updatedLocalFile = updatedFile.ToLocalFileVersion DateTime.UtcNow

            let previousObjectPath = previousFile.FullObjectPath
            let updatedObjectPath = updatedLocalFile.FullObjectPath

            previousObjectPath |> should not' (equal updatedObjectPath)

            Directory.CreateDirectory(Path.GetDirectoryName(previousObjectPath)) |> ignore

            File.WriteAllBytes(previousObjectPath, previousBytes)

            Directory.CreateDirectory(Path.GetDirectoryName(updatedLocalFile.FullObjectPath))
            |> ignore

            File.WriteAllBytes(updatedLocalFile.FullObjectPath, updatedBytes)

            let updatedStatus = graceStatus updatedRoot.DirectoryVersionId updatedRoot.Sha256Hash

            updateWorkingDirectory previousStatus updatedStatus [| updatedDto |] ReferenceId.Empty correlationId
            |> fun task -> task.GetAwaiter().GetResult()

            File.ReadAllBytes(workingFilePath) |> should equal updatedBytes)

    /// Verifies that read only current state scan treats missing stored blake3 as unknown when sha 256 still matches.
    [<Test>]
    let ``read-only current-state scan treats missing stored BLAKE3 as unknown when SHA-256 still matches`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-current-state-scan-{Guid.NewGuid():N}")
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
        let filePath = Path.Combine(root, "missing-blake3.txt")
        let relativePath = RelativePath "missing-blake3.txt"

        try
            Directory.CreateDirectory(root) |> ignore

            Directory.CreateDirectory(graceDirectory) |> ignore

            let payload = Encoding.UTF8.GetBytes("same sha, missing blake3")
            File.WriteAllBytes(filePath, payload)

            let fileInfo = FileInfo(filePath)

            let recordedFile =
                LocalFileVersion.CreateWithHashes
                    relativePath
                    (sha256Hash payload)
                    (ContentAddress.computeBlake3Hex payload)
                    false
                    fileInfo.Length
                    (Grace.Shared.Utilities.getCurrentInstant ())
                    true
                    (fileInfo.LastWriteTimeUtc.AddSeconds(-10.0))

            let priorFile = { recordedFile with Blake3Hash = String.Empty }
            let previousRoot = rootDirectoryVersion rootDirectoryId rootSha

            previousRoot.Files <- List<LocalFileVersion>([| priorFile |])
            previousRoot.Size <- priorFile.Size

            let index = GraceIndex()

            index.TryAdd(rootDirectoryId, previousRoot) |> ignore

            let previousStatus =
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = rootDirectoryId
                    RootDirectorySha256Hash = rootSha
                    RootDirectoryBlake3Hash = rootBlake3
                }

            let scanInput =
                {
                    RootDirectory = root
                    GraceDirectory = graceDirectory
                    GraceStatusFile = Path.Combine(graceDirectory, Constants.GraceLocalStateDbFileName)
                    DirectoryIgnoreEntries = Array.empty
                    FileIgnoreEntries = Array.empty
                    Libraries = Array.empty
                }

            match (scanWorkingTreeForDifferencesReadOnly scanInput previousStatus).Result with
            | Error error -> Assert.Fail($"Expected scan success, got: {error}")
            | Ok differences -> differences.Count |> should equal 0
        finally
            if Directory.Exists(root) then
                Directory.Delete(root, true)

    /// Verifies that created save reference id is parsed from response properties.
    [<Test>]
    let ``created save reference id is parsed from response properties`` () =
        let createdSaveId = Guid.NewGuid()
        let properties = Dictionary<string, obj>()
        properties.Add(nameof ReferenceId, createdSaveId)
        let returnValue = GraceReturnValue.CreateWithMetadata "Branch command succeeded." correlationId properties

        match parseCreatedReferenceId correlationId returnValue with
        | Ok referenceId -> referenceId |> should equal createdSaveId
        | Error error -> Assert.Fail($"Expected ReferenceId property parse success, got: {error.Error}")

    /// Verifies that save disabled fails before uploading local changes.
    [<Test>]
    let ``save disabled fails before uploading local changes`` () =
        /// Tracks uploaded Files changes so this scenario can assert the resulting side effect explicitly.
        let mutable uploadedFiles = false
        /// Tracks created Save changes so this scenario can assert the resulting side effect explicitly.
        let mutable createdSave = false

        let differences =
            List<FileSystemDifference>(
                [|
                    FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory (RelativePath "new-folder")
                |]
            )

        let operations =
            { defaultOperations (branch false ReferenceDto.Default) with
                ScanForDifferences = fun _ -> Task.FromResult(differences)
                UploadFileVersions =
                    fun _ ->
                        uploadedFiles <- true
                        Task.FromResult(Ok Array.empty<FileVersion>)
                CreateSaveReference =
                    fun _ _ ->
                        createdSave <- true
                        Task.FromResult(Ok(Guid.NewGuid()))
            }

        let result = (resolveCliCurrentStateTargetReference operations None branchAnnotateImplicitSaveMessage correlationId).Result

        match result with
        | Ok captured -> Assert.Fail($"Expected Save-disabled failure, got: {captured}")
        | Error error ->
            error.Error |> should contain "Save is disabled on this branch"

            uploadedFiles |> should equal false
            createdSave |> should equal false

    /// Verifies that helper does not write diagnostics to stdout.
    [<Test>]
    let ``helper does not write diagnostics to stdout`` () =
        let explicitReferenceId = Guid.NewGuid()
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)

            let result =
                (resolveCliCurrentStateTargetReference
                    (defaultOperations (branch true ReferenceDto.Default))
                    (Some explicitReferenceId)
                    branchAnnotateImplicitSaveMessage
                    correlationId)
                    .Result

            match result with
            | Ok _ -> writer.ToString() |> should equal String.Empty
            | Error error -> Assert.Fail($"Expected explicit reference success, got: {error.Error}")
        finally
            Console.SetOut(originalOut)
