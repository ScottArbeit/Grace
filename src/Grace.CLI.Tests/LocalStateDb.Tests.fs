namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Client.Configuration
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Data.Sqlite
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Text
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

module WorkingDirectoryUpdate = WorkingDirectoryUpdateContracts

/// Groups local state db coverage for the CLI test project.
[<NonParallelizable>]
module LocalStateDbTests =
    /// Configures verbose logging for the test scenario.
    let private configureVerboseLogging () =
        let value = Environment.GetEnvironmentVariable("GRACE_LOCALSTATE_DB_VERBOSE")

        if not (String.IsNullOrWhiteSpace(value)) then
            let enabled =
                value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase)

            LocalStateDb.setVerbose enabled

    /// Configures for root for the test scenario.
    let private configureForRoot (root: string) =
        let configuration = GraceConfiguration()
        configuration.OwnerId <- Guid.NewGuid()
        configuration.OrganizationId <- Guid.NewGuid()
        configuration.RepositoryId <- Guid.NewGuid()
        configuration.BranchId <- Guid.NewGuid()
        configuration.RootDirectory <- root
        configuration.StandardizedRootDirectory <- normalizeFilePath root
        configuration.GraceDirectory <- Path.Combine(root, Constants.GraceConfigDirectory)
        configuration.ObjectDirectory <- Path.Combine(configuration.GraceDirectory, Constants.GraceObjectsDirectory)
        configuration.GraceStatusFile <- Path.Combine(configuration.GraceDirectory, Constants.GraceLocalStateDbFileName)
        configuration.GraceObjectCacheFile <- configuration.GraceStatusFile
        configuration.ConfigurationDirectory <- configuration.GraceDirectory
        configuration.IsPopulated <- true
        updateConfiguration configuration
        configuration

    /// Builds ensure grace config test data used to exercise CLI local State Db behavior.
    let private ensureGraceConfig (root: string) =
        let graceDir = Path.Combine(root, Constants.GraceConfigDirectory)
        let configPath = Path.Combine(graceDir, Constants.GraceConfigFileName)

        if not (Directory.Exists(graceDir)) then
            Directory.CreateDirectory(graceDir) |> ignore

        if not (File.Exists(configPath)) then
            File.WriteAllText(configPath, "{}")

    /// Runs the supplied action with temp dir applied.
    let private withTempDir (action: string -> GraceConfiguration -> Task<'T>) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-tests-{Guid.NewGuid()}")
            Directory.CreateDirectory(root) |> ignore
            let previousDirectory = Environment.CurrentDirectory

            try
                Environment.CurrentDirectory <- root
                configureVerboseLogging ()
                ensureGraceConfig root
                let configuration = configureForRoot root
                return! action root configuration
            finally
                Environment.CurrentDirectory <- previousDirectory

                resetConfiguration ()

                if Directory.Exists(root) then
                    try
                        SqliteConnection.ClearAllPools()
                        Directory.Delete(root, true)
                    with _ ->
                        ()
        }

    /// Builds a deterministic file version for test scenarios fixture for the CLI local State Db assertions.
    let private createFileVersion relativePath sha256Hash isBinary size createdAt lastWriteTime =
        LocalFileVersion.CreateWithHashes relativePath sha256Hash (Blake3Hash(String.replicate 64 "0")) isBinary size createdAt true lastWriteTime

    /// Builds a deterministic file version with hashes for test scenarios fixture for the CLI local State Db assertions.
    let private createFileVersionWithHashes relativePath sha256Hash blake3Hash isBinary size createdAt lastWriteTime =
        LocalFileVersion.CreateWithHashes relativePath sha256Hash blake3Hash isBinary size createdAt true lastWriteTime

    let private createDirectoryVersion
        (configuration: GraceConfiguration)
        (directoryVersionId: DirectoryVersionId)
        relativePath
        sha256Hash
        (directoryIds: DirectoryVersionId array)
        (files: LocalFileVersion array)
        sizeBytes
        lastWriteTimeUtc
        : LocalDirectoryVersion
        =
        LocalDirectoryVersion.CreateWithHashes
            directoryVersionId
            configuration.OwnerId
            configuration.OrganizationId
            configuration.RepositoryId
            relativePath
            sha256Hash
            (Blake3Hash $"{sha256Hash}-blake3")
            (List<DirectoryVersionId>(directoryIds))
            (List<LocalFileVersion>(files))
            sizeBytes
            lastWriteTimeUtc

    /// Builds open raw connection test data used to exercise CLI local State Db behavior.
    let private openRawConnection (dbPath: string) =
        let connection = new SqliteConnection($"Data Source={dbPath}")
        connection.Open()
        connection

    /// Builds execute scalar string test data used to exercise CLI local State Db behavior.
    let private executeScalarString (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteScalar() :?> string

    /// Builds execute scalar int test data used to exercise CLI local State Db behavior.
    let private executeScalarInt (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteScalar() |> Convert.ToInt32

    /// Builds execute scalar int with text parameter test data used to exercise CLI local State Db behavior.
    let private executeScalarIntWithTextParameter (connection: SqliteConnection) (sql: string) parameterName parameterValue =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql

        cmd.Parameters.AddWithValue(parameterName, parameterValue) |> ignore

        cmd.ExecuteScalar() |> Convert.ToInt32

    /// Counts status file rows for test assertions.
    let private countStatusFileRows connection relativePath =
        executeScalarIntWithTextParameter connection "SELECT COUNT(*) FROM status_files WHERE relative_path = $relative_path;" "$relative_path" relativePath

    /// Counts status directory rows for test assertions.
    let private countStatusDirectoryRows connection relativePath =
        executeScalarIntWithTextParameter
            connection
            "SELECT COUNT(*) FROM status_directories WHERE relative_path = $relative_path;"
            "$relative_path"
            relativePath

    /// Builds execute scalar int64 test data used to exercise CLI local State Db behavior.
    let private executeScalarInt64 (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteScalar() |> Convert.ToInt64

    /// Builds execute non query test data used to exercise CLI local State Db behavior.
    let private executeNonQuery (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    /// Closes every SQLite handle so a pending-finalization assertion exercises the production restart reconstruction path.
    let private assertPendingFinalizationReopenRejects (configuration: GraceConfiguration) expectedMessage =
        SqliteConnection.ClearAllPools()
        LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile

        let corruptedRead = Func<Task>(fun () -> LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile :> Task)

        task {
            let! thrownException = Assert.ThrowsAsync<InvalidOperationException>(corruptedRead)

            thrownException.Message |> should equal expectedMessage
        }

    /// Allocates Watch journal sequences without adding replay semantics beyond the schema scaffold.
    let private insertWatchJournalRows (connection: SqliteConnection) throughSequence =
        [| 1L .. throughSequence |]
        |> Array.iter (fun sequence ->
            executeNonQuery
                connection
                $"INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path) VALUES ({sequence}, {sequence}, 'Change', 'File', 'file-{sequence}.txt');")

    /// Builds a replayable Watch journal observation for local-state ordering tests.
    let private watchJournalScope (configuration: GraceConfiguration) : LocalStateDb.WatchJournalScope =
        {
            RepositoryId = configuration.RepositoryId
            BranchId = configuration.BranchId
            WorkspaceRoot = configuration.RootDirectory
            WatchRoot = configuration.RootDirectory
            PathComparison = StringComparison.Ordinal
            RootDirectoryId = DirectoryVersionId("11111111-1111-1111-1111-111111111111")
            RootDirectorySha256Hash = Sha256Hash "test-root-sha256"
            RootDirectoryBlake3Hash = Blake3Hash "test-root-blake3"
            WatchMode = "repository-root"
        }

    /// Builds a replayable Watch journal observation for local-state ordering tests.
    let private watchJournalObservation differenceType entryType (relativePath: string) : LocalStateDb.WatchJournalObservation =
        { Scope = watchJournalScope (Current()); DifferenceType = differenceType; EntryType = entryType; RelativePath = RelativePath relativePath }

    /// Builds a scoped replayable Watch journal observation for startup recovery tests.
    let private scopedWatchJournalObservation scope differenceType entryType (relativePath: string) : LocalStateDb.WatchJournalObservation =
        { Scope = scope; DifferenceType = differenceType; EntryType = entryType; RelativePath = RelativePath relativePath }

    /// Gets corrupt backups needed by the test scenario.
    let private getCorruptBackups (dbPath: string) =
        let directoryPath = Path.GetDirectoryName(dbPath)

        if String.IsNullOrWhiteSpace(directoryPath) then
            Array.Empty<string>()
        else
            Directory.GetFiles(directoryPath, "grace-local.corrupt.*.db")

    /// Builds snapshot file test data used to exercise CLI local State Db behavior.
    let private snapshotFile (path: string) =
        if File.Exists(path) then
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            use reader = new BinaryReader(stream)
            Some(reader.ReadBytes(int stream.Length), File.GetLastWriteTimeUtc(path))
        else
            None

    /// Builds seed schema version only test data used to exercise CLI local State Db behavior.
    let private seedSchemaVersionOnly (dbPath: string) (schemaVersion: string) =
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)) |> ignore

        use connection = openRawConnection dbPath
        executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        executeNonQuery connection $"INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '{schemaVersion}');"

    /// Builds seed current schema with status meta test data used to exercise CLI local State Db behavior.
    let private seedCurrentSchemaWithStatusMeta (dbPath: string) (rootId: Guid) rootSha256Hash rootBlake3Hash ticks =
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)) |> ignore

        use connection = openRawConnection dbPath
        executeNonQuery connection "PRAGMA journal_mode = WAL;"
        executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS status_meta (id INTEGER PRIMARY KEY CHECK (id = 1), root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, root_directory_blake3_hash TEXT NOT NULL, last_successful_file_upload_unix_ticks INTEGER NOT NULL, last_successful_directory_version_upload_unix_ticks INTEGER NOT NULL);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS status_directories (relative_path TEXT PRIMARY KEY, parent_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_status_directories_parent ON status_directories(parent_path);"
        executeNonQuery connection "CREATE UNIQUE INDEX IF NOT EXISTS ix_status_directories_directory_version_id ON status_directories(directory_version_id);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS status_files (relative_path TEXT PRIMARY KEY, directory_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL, FOREIGN KEY (directory_version_id) REFERENCES status_directories(directory_version_id) ON DELETE CASCADE);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS remote_reference_boundaries (repository_id TEXT NOT NULL, branch_id TEXT NOT NULL, root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, root_directory_blake3_hash TEXT NOT NULL, event_cursor TEXT NOT NULL, PRIMARY KEY (repository_id, branch_id));"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS working_directory_update_completions (operation_value TEXT PRIMARY KEY, caller_kind TEXT NOT NULL CHECK (caller_kind IN ('Watch', 'Branch', 'Connect')), target_canonical TEXT NOT NULL, target_repository_id TEXT NOT NULL, target_branch_id TEXT NOT NULL, target_root_directory_version_id TEXT NOT NULL, target_root_directory_sha256_hash TEXT NOT NULL, target_root_directory_blake3_hash TEXT NOT NULL, branch_previous_branch_id TEXT NULL, branch_selection_kind TEXT NULL CHECK (branch_selection_kind IN ('Reference', 'DirectoryVersion')), branch_selected_reference_id TEXT NULL, watch_event_cursor TEXT NULL, finalization_state TEXT NOT NULL CHECK (finalization_state IN ('Pending', 'Terminal')), completed_at_unix_ticks INTEGER NOT NULL, CHECK ((caller_kind = 'Branch' AND branch_previous_branch_id IS NOT NULL AND ((branch_selection_kind = 'Reference' AND branch_selected_reference_id IS NOT NULL) OR (branch_selection_kind = 'DirectoryVersion' AND branch_selected_reference_id IS NULL)) AND watch_event_cursor IS NULL) OR (caller_kind = 'Watch' AND branch_previous_branch_id IS NULL AND branch_selection_kind IS NULL AND branch_selected_reference_id IS NULL AND watch_event_cursor IS NOT NULL) OR (caller_kind = 'Connect' AND branch_previous_branch_id IS NULL AND branch_selection_kind IS NULL AND branch_selected_reference_id IS NULL AND watch_event_cursor IS NULL)));"

        executeNonQuery
            connection
            "CREATE UNIQUE INDEX IF NOT EXISTS ux_working_directory_update_completions_pending ON working_directory_update_completions(finalization_state) WHERE finalization_state = 'Pending';"

        executeNonQuery
            connection
            "CREATE UNIQUE INDEX IF NOT EXISTS ux_working_directory_update_completions_terminal_caller ON working_directory_update_completions(caller_kind) WHERE finalization_state = 'Terminal';"

        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_status_files_directory_path ON status_files(directory_path);"
        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_status_files_directory_version_id ON status_files(directory_version_id);"
        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_status_files_sha256 ON status_files(sha256_hash);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS object_cache_directories (directory_version_id TEXT PRIMARY KEY, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_object_cache_directories_relative_path ON object_cache_directories(relative_path);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS object_cache_directory_children (parent_directory_version_id TEXT NOT NULL, child_directory_version_id TEXT NOT NULL, ordinal INTEGER NOT NULL, PRIMARY KEY (parent_directory_version_id, child_directory_version_id), FOREIGN KEY (parent_directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE CASCADE, FOREIGN KEY (child_directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE RESTRICT);"

        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_object_cache_children_parent ON object_cache_directory_children(parent_directory_version_id);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS object_cache_directory_files (directory_version_id TEXT NOT NULL, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL, PRIMARY KEY (directory_version_id, relative_path), FOREIGN KEY (directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE CASCADE);"

        executeNonQuery connection "CREATE INDEX IF NOT EXISTS ix_object_cache_files_path_hash ON object_cache_directory_files(relative_path, sha256_hash);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS watch_journal (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, difference_type TEXT NOT NULL, entry_type TEXT NOT NULL, relative_path TEXT NOT NULL, quarantined_at_unix_ticks INTEGER, quarantine_reason TEXT);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS watch_lifecycle_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, event_type TEXT NOT NULL, message TEXT NOT NULL, replayable INTEGER NOT NULL CHECK (replayable = 0));"

        executeNonQuery connection $"INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '{LocalStateDb.SchemaVersion}');"
        executeNonQuery connection "INSERT OR REPLACE INTO meta (key, value) VALUES ('AppliedThroughSequence', '0');"

        executeNonQuery
            connection
            $"INSERT OR REPLACE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, '{rootId}', '{rootSha256Hash}', '{rootBlake3Hash}', {ticks}, {ticks});"

    /// Seeds an unrelated object-cache row so journal-only resets prove they do not recreate local state.
    let private seedObjectCacheDirectory (connection: SqliteConnection) directoryVersionId relativePath sha256Hash blake3Hash =
        executeNonQuery
            connection
            $"INSERT OR REPLACE INTO object_cache_directories (directory_version_id, relative_path, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ('{directoryVersionId}', '{relativePath}', '{sha256Hash}', '{blake3Hash}', 10, 11, 12);"

    /// Builds a deterministic test status for test scenarios fixture for the CLI local State Db assertions.
    let private createTestStatus (rootId: Guid) (rootHash: string) (ticks: int64) =
        { GraceStatus.Default with
            RootDirectoryId = rootId
            RootDirectorySha256Hash = rootHash
            LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(ticks)
            LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(ticks)
        }

    /// Matching hashes alone cannot establish that a complete local snapshot has one entry per Repository path.
    [<TestCase("files"); TestCase("directories"); TestCase("mixed"); TestCase("distinct")>]
    let ``complete status refuses case collisions even with matching hashes`` (scenario: string) =
        let index = GraceIndex()

        /// Compute both hashes from the actual children, including any competing spellings.
        let directory path (children: LocalDirectoryVersion list) (files: LocalFileVersion list) =
            let entries =
                [
                    for child in children do
                        Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash
                    for file in files do
                        Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
                ]

            let version =
                LocalDirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    Guid.Empty
                    Guid.Empty
                    Guid.Empty
                    path
                    (Services.computeSha256ForDirectoryEntries path entries)
                    (Services.computeBlake3ForDirectory path entries)
                    (List<DirectoryVersionId>(children |> List.map (fun child -> child.DirectoryVersionId)))
                    (List<LocalFileVersion>(files))
                    (entries |> List.sumBy (fun entry -> entry.Size))
                    DateTime.UtcNow

            index[version.DirectoryVersionId] <- version
            version

        /// Give each file its own stored spelling, even when the content matches.
        let file path = createFileVersion path (String.replicate 64 "a") false 1L Instant.MinValue DateTime.UtcNow
        let root = directory Constants.RootDirectoryPath

        let version =
            match scenario with
            | "files" -> root [] [ file "Foo.fs"; file "foo.fs" ]
            | "directories" -> root [ directory "Src" [] []; directory "src" [] [] ] []
            | "mixed" -> root [ directory "Src" [] [] ] [ file "src" ]
            | _ -> root [ directory "Src" [] [] ] [ file "Foo.fs"; file "Foo.fsx" ]

        let status = { createTestStatus version.DirectoryVersionId version.Sha256Hash 0L with Index = index; RootDirectoryBlake3Hash = version.Blake3Hash }

        match LocalStateDb.validateCompleteStatusTree status with
        | Error error ->
            Assert.That(scenario, Is.Not.EqualTo "distinct")
            Assert.That(error, Does.Contain "colliding")
        | Ok() -> Assert.That(scenario, Is.EqualTo "distinct", "Accepted colliding siblings in a complete status tree.")

    /// Requires a successful private Working Directory Update contract construction in local-state tests.
    let private requiredWorkingDirectoryUpdate value =
        match value with
        | Ok result -> result
        | Error error -> failwith error

    /// Builds a status snapshot whose root exactly matches the Working Directory Update target.
    let private completionStatus (configuration: GraceConfiguration) rootId sha256Hash blake3Hash ticks =
        let lastWrite = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)

        let rootDirectory =
            LocalDirectoryVersion.CreateWithHashes
                rootId
                configuration.OwnerId
                configuration.OrganizationId
                configuration.RepositoryId
                Constants.RootDirectoryPath
                sha256Hash
                blake3Hash
                (List<DirectoryVersionId>())
                (List<LocalFileVersion>())
                0L
                lastWrite

        let index = GraceIndex()
        index.TryAdd(rootId, rootDirectory) |> ignore

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = rootId
            RootDirectorySha256Hash = sha256Hash
            RootDirectoryBlake3Hash = blake3Hash
            LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(ticks)
            LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(ticks)
        },
        rootDirectory

    /// Builds a complete Branch operation, exact target, and bounded finalization details for local completion tests.
    let private completionTargetAndOperation (configuration: GraceConfiguration) rootId sha256Hash blake3Hash =
        let target =
            WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
            |> requiredWorkingDirectoryUpdate

        let previousBranchId = Guid.NewGuid()
        let selectedReferenceId = Guid.NewGuid()

        let operation =
            WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
            |> requiredWorkingDirectoryUpdate

        let completionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId)

        target, operation, completionDetails

    /// Exercises private behavior.
    type private WorkerCommand = { FileName: string; ArgumentsPrefix: string }

    /// Attempts get worker command for test assertions.
    let private tryGetWorkerCommand () =
        try
            let baseDir = AppContext.BaseDirectory
            let tfm = DirectoryInfo(baseDir).Name
            let config = DirectoryInfo(baseDir).Parent.Name

            /// Tracks current changes so this scenario can assert the resulting side effect explicitly.
            let mutable current = DirectoryInfo(baseDir)
            /// Tracks src Dir changes so this scenario can assert the resulting side effect explicitly.
            let mutable srcDir = Unchecked.defaultof<DirectoryInfo>
            /// Tracks found changes so this scenario can assert the resulting side effect explicitly.
            let mutable found = false

            while (not found) && (not <| isNull current) do
                if current.Name.Equals("src", StringComparison.OrdinalIgnoreCase) then
                    srcDir <- current
                    found <- true
                else
                    current <- current.Parent

            if not found then
                None
            else
                let workerBinDir = Path.Combine(srcDir.FullName, "Grace.CLI.LocalStateDb.Worker", "bin", config, tfm)

                let exePath = Path.Combine(workerBinDir, "Grace.CLI.LocalStateDb.Worker.exe")
                let dllPath = Path.Combine(workerBinDir, "Grace.CLI.LocalStateDb.Worker.dll")

                if File.Exists(exePath) then
                    Some { FileName = exePath; ArgumentsPrefix = String.Empty }
                elif File.Exists(dllPath) then
                    Some { FileName = "dotnet"; ArgumentsPrefix = $"\"{dllPath}\"" }
                else
                    None
        with _ ->
            None

    /// Successful Connect persistence commits status and its matching branch cursor together.
    [<Test>]
    let ``status snapshot and remote reference boundary commit atomically`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.Parse("11111111-8020-4000-8000-111111111111")
                let rootHash = Sha256Hash "root-sha"
                let rootBlake3 = Blake3Hash "root-sha-blake3"
                let root = createDirectoryVersion configuration rootId Constants.RootDirectoryPath rootHash Array.empty Array.empty 0L DateTime.UtcNow
                let index = GraceIndex()
                index[rootId] <- root

                let status = { createTestStatus rootId rootHash 123L with RootDirectoryBlake3Hash = rootBlake3; Index = index }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = rootHash
                        Blake3Hash = rootBlake3
                        EventCursor = "branch-event-v1:7"
                    }

                let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary configuration.GraceStatusFile status boundary CancellationToken.None
                let! stored = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                Assert.That(stored, Is.EqualTo(Some boundary))
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(rootId))
                Assert.That(storedStatus.RootDirectorySha256Hash, Is.EqualTo(rootHash))
                Assert.That(storedStatus.RootDirectoryBlake3Hash, Is.EqualTo(rootBlake3))
            })

    /// Both local snapshots keep the confirmed reference, including after an incremental status write.
    [<Test>]
    let ``saved file metadata survives status and object cache writes`` () =
        withTempDir (fun _ configuration ->
            task {
                let path = configuration.GraceStatusFile
                let id = Guid.NewGuid()
                let file = createFileVersion "a" "sha" false 1L (getCurrentInstant ()) DateTime.UtcNow
                let root = createDirectoryVersion configuration id Constants.RootDirectoryPath "root" Array.empty [| file |] 1L DateTime.UtcNow
                let saved = Grace.CLI.Services.confirmedLocalDirectoryVersion root.ToDirectoryVersion DateTime.UtcNow
                let status = { createTestStatus id root.Sha256Hash 123L with Index = GraceIndex(); RootDirectoryBlake3Hash = root.Blake3Hash }
                status.Index[id] <- saved
                do! LocalStateDb.replaceStatusSnapshot path status
                let! first = LocalStateDb.readStatusSnapshot path

                Grace.CLI.Services.trySavedContentReference id first.Index[id].Files[0]
                |> should equal (Some FileContentReference.WholeFileContent)

                do! LocalStateDb.applyStatusIncremental path status [ saved ] Seq.empty
                do! LocalStateDb.upsertObjectCache path [ saved ]
                let! second = LocalStateDb.readStatusSnapshot path
                use connection = openRawConnection path
                use command = connection.CreateCommand()
                command.CommandText <- "SELECT saved_content_reference FROM object_cache_directory_files WHERE relative_path = 'a';"

                Assert.That(command.ExecuteScalar(), Is.EqualTo(second.Index[id].Files[0].SavedContentReference.Value))
            })


    /// Reopen after each write to check scope, cursor advancement, stale revisions and transaction rollback.
    [<TestCase("two"); TestCase("missing"); TestCase("mismatch"); TestCase("rollback"); TestCase("watch"); TestCase("noCursor"); TestCase("retry")>]
    [<Category("StoppedSave")>]
    let ``stopped Save commits only a matching boundary with status`` (scenario: string) =
        withTempDir (fun _ configuration ->
            task {
                let path = configuration.GraceStatusFile

                let statusFor hash =
                    let id = Guid.NewGuid()
                    let root = createDirectoryVersion configuration id Constants.RootDirectoryPath hash Array.empty Array.empty 0L DateTime.UtcNow
                    let index = GraceIndex()
                    index[id] <- root
                    { createTestStatus id hash 123L with Index = index; RootDirectoryBlake3Hash = root.Blake3Hash }

                let initial = statusFor "initial"

                let boundaryFor (status: GraceStatus) =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = status.RootDirectoryId
                        Sha256Hash = status.RootDirectorySha256Hash
                        Blake3Hash = status.RootDirectoryBlake3Hash
                        EventCursor = "reference-v1:2026-07-24T12:00:01Z"
                    }

                let other = { boundaryFor initial with BranchId = Guid.NewGuid() }
                let otherRepository = { boundaryFor initial with RepositoryId = Guid.NewGuid() }
                let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary path initial otherRepository CancellationToken.None
                let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary path initial other CancellationToken.None
                let original = boundaryFor initial

                if scenario <> "missing" then
                    let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary path initial original CancellationToken.None
                    ()

                if scenario = "mismatch" then
                    let changed = statusFor "changed"
                    do! LocalStateDb.applyStatusIncremental path changed changed.Index.Values Seq.empty

                for hash in [ "first"; "second" ] do
                    let! revision = LocalStateDb.readLocalStatusRevision path
                    let saved = if scenario = "retry" then initial else statusFor hash

                    let cursor =
                        if scenario = "retry" then "reference-v1:2026-07-24T12:00:00.9Z"
                        elif hash = "first" then "reference-v1:2026-07-24T12:00:01.1Z"
                        else "reference-v1:2026-07-24T12:00:02Z"

                    let mutable expected = saved

                    if scenario = "watch" then
                        expected <- statusFor "watch"
                        do! LocalStateDb.applyStatusIncremental path expected expected.Index.Values Seq.empty

                    let directories =
                        seq {
                            yield! saved.Index.Values

                            if scenario = "rollback" then
                                failwith "forced rollback"
                        }

                    let response = GraceReturnValue.Create "saved" "synthetic"

                    if scenario <> "noCursor" then
                        response.Properties.Add("ReferenceEventCursor", System.Text.Json.JsonSerializer.SerializeToElement(cursor))

                    try
                        do! Branch.applyStoppedReferenceStatus path original.RepositoryId original.BranchId revision response saved directories Seq.empty

                        if scenario = "noCursor" then
                            Assert.Fail("Expected missing cursor refusal")

                        if scenario = "watch" then
                            Assert.Fail("Expected stale revision refusal")

                        if scenario = "rollback" then
                            Assert.Fail("Expected rollback")
                    with
                    | ex when ex.Message = "forced rollback" -> expected <- initial
                    | :? InvalidOperationException as ex when scenario = "noCursor" && ex.Message.Contains("replay cursor") -> expected <- initial
                    | :? InvalidOperationException as ex when scenario = "watch" && ex.Message.Contains("local status changed") -> ()

                    let! meta = LocalStateDb.readStatusMeta path
                    Assert.That(meta.RootDirectoryId, Is.EqualTo(expected.RootDirectoryId))
                    let! stored = LocalStateDb.readRemoteReferenceBoundary path original.RepositoryId original.BranchId
                    let! untouched = LocalStateDb.readRemoteReferenceBoundary path other.RepositoryId other.BranchId
                    Assert.That(untouched, Is.EqualTo(Some other))
                    let! unrelated = LocalStateDb.readRemoteReferenceBoundary path otherRepository.RepositoryId original.BranchId
                    Assert.That(unrelated, Is.EqualTo(Some otherRepository))

                    if scenario = "missing" then
                        Assert.That(stored.IsNone, Is.True)
                    elif scenario = "two" then
                        Assert.That(stored, Is.EqualTo(Some { boundaryFor saved with EventCursor = cursor }))
                    else
                        Assert.That(stored, Is.EqualTo(Some original))
            })

    /// Missing-cursor recovery inserts a boundary only while the complete materialized status root remains current.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``missing remote reference boundary is established by exact local root CAS`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.Parse("aaaaaaaa-8040-4000-8000-aaaaaaaaaaaa")
                let rootHash = Sha256Hash "local-root-sha"
                let root = createDirectoryVersion configuration rootId Constants.RootDirectoryPath rootHash Array.empty Array.empty 0L DateTime.UtcNow
                let rootBlake3 = root.Blake3Hash
                let index = GraceIndex()
                index[rootId] <- root

                let status = { createTestStatus rootId rootHash 123L with RootDirectoryBlake3Hash = rootBlake3; Index = index }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = rootHash
                        Blake3Hash = rootBlake3
                        EventCursor = "branch-event-v1:4"
                    }

                // `grace branch create` passes only the root identity, so the saved root row must be checked by the insert.
                let statusWithoutIndex = { status with Index = GraceIndex() }

                let! stored =
                    LocalStateDb.establishRemoteReferenceBoundaryIfAbsent configuration.GraceStatusFile statusWithoutIndex boundary CancellationToken.None

                let! durable = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                Assert.That(stored, Is.EqualTo(boundary))
                Assert.That(durable, Is.EqualTo(Some boundary))
            })

    /// Cancellation at the missing-boundary commit seam rolls back the inserted cursor without changing local status.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``missing remote reference boundary cancellation rolls back the insert`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.Parse("dddddddd-8040-4000-8000-dddddddddddd")
                let rootHash = Sha256Hash "cancelled-root-sha"
                let root = createDirectoryVersion configuration rootId Constants.RootDirectoryPath rootHash Array.empty Array.empty 0L DateTime.UtcNow
                let index = GraceIndex()
                index[rootId] <- root

                let status = { createTestStatus rootId rootHash 123L with RootDirectoryBlake3Hash = root.Blake3Hash; Index = index }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = rootHash
                        Blake3Hash = root.Blake3Hash
                        EventCursor = "branch-event-v1:5"
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status
                use cancellation = new CancellationTokenSource()

                let! _ =
                    Assert.ThrowsAsync<OperationCanceledException>(
                        Func<Task>(fun () ->
                            LocalStateDb.establishRemoteReferenceBoundaryIfAbsentWithBeforeCommit
                                configuration.GraceStatusFile
                                status
                                boundary
                                cancellation.Token
                                cancellation.Cancel
                            :> Task)
                    )

                let! durable = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                let! durableStatus = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                Assert.That(durable, Is.EqualTo(None))
                Assert.That(durableStatus.RootDirectoryId, Is.EqualTo(rootId))
                Assert.That(durableStatus.RootDirectorySha256Hash, Is.EqualTo(rootHash))
                Assert.That(durableStatus.RootDirectoryBlake3Hash, Is.EqualTo(root.Blake3Hash))
            })

    /// A changed, recreated, or already-bounded database cannot accept a stale missing-cursor decision.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``missing remote reference boundary rejects stale local database state`` () =
        withTempDir (fun _ configuration ->
            task {
                let expectedRootId = Guid.Parse("bbbbbbbb-8040-4000-8000-bbbbbbbbbbbb")
                let expectedHash = Sha256Hash "expected-root-sha"

                let expectedRoot =
                    createDirectoryVersion configuration expectedRootId Constants.RootDirectoryPath expectedHash Array.empty Array.empty 0L DateTime.UtcNow

                let expectedBlake3 = expectedRoot.Blake3Hash

                let expectedIndex = GraceIndex()
                expectedIndex[expectedRootId] <- expectedRoot

                let expectedStatus = { createTestStatus expectedRootId expectedHash 123L with RootDirectoryBlake3Hash = expectedBlake3; Index = expectedIndex }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = expectedRootId
                        Sha256Hash = expectedHash
                        Blake3Hash = expectedBlake3
                        EventCursor = "branch-event-v1:5"
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile expectedStatus
                SqliteConnection.ClearAllPools()
                File.Delete(configuration.GraceStatusFile)
                File.Delete(configuration.GraceStatusFile + "-wal")
                File.Delete(configuration.GraceStatusFile + "-shm")

                let mutable staleDecisionRejected = false

                try
                    let! _ = LocalStateDb.establishRemoteReferenceBoundaryIfAbsent configuration.GraceStatusFile expectedStatus boundary CancellationToken.None

                    ()
                with _ ->
                    staleDecisionRejected <- true

                Assert.That(staleDecisionRejected, Is.True)

                use recreatedConnection = openRawConnection configuration.GraceStatusFile

                let boundaryTableCount =
                    executeScalarInt recreatedConnection "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'remote_reference_boundaries';"

                let boundaryRowCount = executeScalarInt recreatedConnection "SELECT COUNT(*) FROM remote_reference_boundaries;"

                Assert.That(boundaryTableCount, Is.EqualTo(1))
                Assert.That(boundaryRowCount, Is.EqualTo(0))
            })

    /// A concurrent or preexisting boundary prevents missing-cursor recovery from overwriting cursor authority.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``missing remote reference boundary rejects an existing boundary`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.Parse("cccccccc-8040-4000-8000-cccccccccccc")
                let rootHash = Sha256Hash "existing-root-sha"
                let root = createDirectoryVersion configuration rootId Constants.RootDirectoryPath rootHash Array.empty Array.empty 0L DateTime.UtcNow
                let index = GraceIndex()
                index[rootId] <- root

                let status = { createTestStatus rootId rootHash 123L with RootDirectoryBlake3Hash = root.Blake3Hash; Index = index }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = rootHash
                        Blake3Hash = root.Blake3Hash
                        EventCursor = "branch-event-v1:5"
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                let! _ = LocalStateDb.establishRemoteReferenceBoundaryIfAbsent configuration.GraceStatusFile status boundary CancellationToken.None

                do!
                    Assert.ThrowsAsync<InvalidOperationException>(
                        Func<Task>(fun () ->
                            LocalStateDb.establishRemoteReferenceBoundaryIfAbsent
                                configuration.GraceStatusFile
                                status
                                { boundary with EventCursor = "branch-event-v1:6" }
                                CancellationToken.None
                            :> Task)
                    )
                    :> Task
            })

    /// A mismatched cursor is rejected before it can replace the previously committed status snapshot.
    [<Test>]
    let ``mismatched remote reference boundary leaves status and cursor unchanged`` () =
        withTempDir (fun _ configuration ->
            task {
                let originalRoot = Guid.Parse("22222222-8020-4000-8000-222222222222")
                let originalStatus = createTestStatus originalRoot (Sha256Hash "original") 10L
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile originalStatus

                let replacementRoot = Guid.Parse("33333333-8020-4000-8000-333333333333")
                let replacementStatus = createTestStatus replacementRoot (Sha256Hash "replacement") 20L

                let mismatched =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = originalRoot
                        Sha256Hash = Sha256Hash "original"
                        Blake3Hash = Blake3Hash String.Empty
                        EventCursor = "branch-event-v1:1"
                    }

                let! _ =
                    Assert.ThrowsAsync<ArgumentException>(
                        Func<Task>(fun () ->
                            LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary
                                configuration.GraceStatusFile
                                replacementStatus
                                mismatched
                                CancellationToken.None
                            :> Task)
                    )

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                let! storedBoundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(originalRoot))
                Assert.That(storedBoundary, Is.EqualTo(None))
            })

    /// A cursor persistence failure rolls back the matching status replacement instead of acknowledging a false boundary.
    [<Test>]
    let ``remote reference boundary write failure rolls back status replacement`` () =
        withTempDir (fun _ configuration ->
            task {
                let originalRoot = Guid.Parse("44444444-8020-4000-8000-444444444444")
                let originalStatus = createTestStatus originalRoot (Sha256Hash "original") 10L
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile originalStatus

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        "CREATE TRIGGER reject_remote_reference_boundary BEFORE INSERT ON remote_reference_boundaries BEGIN SELECT RAISE(ABORT, 'forced boundary failure'); END;"

                let replacementRoot = Guid.Parse("55555555-8020-4000-8000-555555555555")
                let replacementBlake3 = Blake3Hash "replacement-blake3"

                let replacementStatus = { createTestStatus replacementRoot (Sha256Hash "replacement") 20L with RootDirectoryBlake3Hash = replacementBlake3 }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = replacementRoot
                        Sha256Hash = replacementStatus.RootDirectorySha256Hash
                        Blake3Hash = replacementBlake3
                        EventCursor = "branch-event-v1:2"
                    }

                let! _ =
                    Assert.ThrowsAsync<SqliteException>(
                        Func<Task>(fun () ->
                            LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary
                                configuration.GraceStatusFile
                                replacementStatus
                                boundary
                                CancellationToken.None
                            :> Task)
                    )

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                let! storedBoundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(originalRoot))
                Assert.That(storedBoundary, Is.EqualTo(None))
            })

    /// Cancellation after status and boundary staging rolls the entire SQLite transaction back before durable acceptance.
    [<Test>]
    let ``remote reference boundary cancellation before commit rolls back status replacement`` () =
        withTempDir (fun _ configuration ->
            task {
                let originalRoot = Guid.Parse("66666666-8020-4000-8000-666666666666")
                let originalStatus = createTestStatus originalRoot (Sha256Hash "original") 10L
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile originalStatus

                let replacementRoot = Guid.Parse("77777777-8020-4000-8000-777777777777")
                let replacementBlake3 = Blake3Hash "replacement-blake3"

                let replacementStatus = { createTestStatus replacementRoot (Sha256Hash "replacement") 20L with RootDirectoryBlake3Hash = replacementBlake3 }

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = replacementRoot
                        Sha256Hash = replacementStatus.RootDirectorySha256Hash
                        Blake3Hash = replacementBlake3
                        EventCursor = "branch-event-v1:3"
                    }

                use cancellation = new CancellationTokenSource()
                let mutable cancelled = false

                try
                    let! _ =
                        LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundaryWithBeforeCommit
                            configuration.GraceStatusFile
                            replacementStatus
                            boundary
                            cancellation.Token
                            cancellation.Cancel

                    ()
                with :? OperationCanceledException ->
                    cancelled <- true

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                let! storedBoundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                Assert.That(cancelled, Is.True)
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(originalRoot))
                Assert.That(storedBoundary, Is.EqualTo(None))
            })

    /// A writer that claims SQLite after Doctor's final validation remains authoritative and makes repair fail closed.
    [<Test; Category("LocalStateRepairWriterExclusion")>]
    let ``local state repair refuses writer claiming database before replacement`` () =
        withTempDir (fun _ configuration ->
            task {
                let writerRoot = Guid.Parse("67676767-8020-4000-8000-676767676767")
                let writerStatus = { createTestStatus writerRoot (Sha256Hash "writer") 11L with RootDirectoryBlake3Hash = Blake3Hash "writer-blake3" }

                let writerBoundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = writerRoot
                        Sha256Hash = writerStatus.RootDirectorySha256Hash
                        Blake3Hash = writerStatus.RootDirectoryBlake3Hash
                        EventCursor = "writer-boundary"
                    }

                let doctorRoot = Guid.Parse("68686868-8020-4000-8000-686868686868")
                let doctorStatus = { createTestStatus doctorRoot (Sha256Hash "doctor") 12L with RootDirectoryBlake3Hash = Blake3Hash "doctor-blake3" }

                let doctorBoundary =
                    { writerBoundary with
                        DirectoryId = doctorRoot
                        Sha256Hash = doctorStatus.RootDirectorySha256Hash
                        Blake3Hash = doctorStatus.RootDirectoryBlake3Hash
                        EventCursor = "doctor-boundary"
                    }

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                let! baseline = LocalStateDb.captureLocalStateRepairBaseline configuration.GraceStatusFile
                use writer = openRawConnection configuration.GraceStatusFile

                let beginAndStageWriter () =
                    executeNonQuery writer "BEGIN IMMEDIATE;"
                    executeNonQuery writer "DELETE FROM status_directories;"
                    executeNonQuery writer "DELETE FROM status_files;"

                    executeNonQuery
                        writer
                        $"UPDATE status_meta SET root_directory_version_id = '{writerRoot}', root_directory_sha256_hash = 'writer', root_directory_blake3_hash = 'writer-blake3' WHERE id = 1;"

                    executeNonQuery
                        writer
                        $"INSERT INTO status_directories (relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ('.', '', '{writerRoot}', 'writer', 'writer-blake3', 0, 0, 0);"

                    executeNonQuery
                        writer
                        $"INSERT OR REPLACE INTO remote_reference_boundaries (repository_id, branch_id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, event_cursor) VALUES ('{configuration.RepositoryId}', '{configuration.BranchId}', '{writerRoot}', 'writer', 'writer-blake3', 'writer-boundary');"

                let! _ =
                    Assert.ThrowsAsync<InvalidOperationException>(
                        Func<Task>(fun () ->
                            LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundaryForLocalStateRepairWithBeforeWriteClaim
                                configuration.GraceStatusFile
                                baseline
                                doctorStatus
                                doctorBoundary
                                CancellationToken.None
                                beginAndStageWriter
                            :> Task)
                    )

                executeNonQuery writer "COMMIT;"

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                let! storedBoundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(writerStatus.RootDirectoryId))
                Assert.That(storedBoundary, Is.EqualTo(Some writerBoundary))
            })

    /// Watch uploads only the changed parent after Doctor reconstructs a tree with an uncached child.
    [<Test; Category("LocalStateRepairWriterExclusion")>]
    let ``doctor repair caches an unchanged child for the next Watch parent write`` () =
        withTempDir (fun _ configuration ->
            task {
                let path = configuration.GraceStatusFile
                let now = DateTime.UtcNow
                let unrelated = createDirectoryVersion configuration (Guid.NewGuid()) "old" "old" [||] [||] 0L now
                do! LocalStateDb.upsertObjectCache path [ unrelated ]
                let childId = Guid.NewGuid()
                let file = createFileVersion "child/a" "sha" false 1L (getCurrentInstant ()) now
                let child = createDirectoryVersion configuration childId "child" "child" [||] [| file |] 1L now
                let confirmed = Grace.CLI.Services.confirmedLocalDirectoryVersion child.ToDirectoryVersion now
                let rootId = Guid.NewGuid()
                let root = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root" [| childId |] [||] 1L now
                let status = { createTestStatus rootId root.Sha256Hash 123L with Index = GraceIndex(); RootDirectoryBlake3Hash = root.Blake3Hash }
                status.Index[rootId] <- root
                status.Index[childId] <- confirmed

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = root.Sha256Hash
                        Blake3Hash = root.Blake3Hash
                        EventCursor = "repaired"
                    }

                let! baseline = LocalStateDb.captureLocalStateRepairBaseline path
                let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundaryForLocalStateRepair path baseline status boundary CancellationToken.None
                let edited = createFileVersion "edit" "edit" false 1L (getCurrentInstant ()) now
                let parent = createDirectoryVersion configuration (Guid.NewGuid()) Constants.RootDirectoryPath "changed" [| childId |] [| edited |] 2L now
                do! LocalStateDb.upsertObjectCache path [ parent ]

                for id in [ unrelated.DirectoryVersionId; rootId; childId; parent.DirectoryVersionId ] do
                    let! cached = LocalStateDb.isDirectoryVersionInObjectCache path id
                    Assert.That(cached, Is.True)

                use connection = openRawConnection path
                use command = connection.CreateCommand()
                command.CommandText <- "SELECT saved_content_reference FROM object_cache_directory_files WHERE relative_path = 'child/a';"
                Assert.That(command.ExecuteScalar(), Is.EqualTo(confirmed.Files[0].SavedContentReference.Value))
            })

    /// A cursor the server now rejects, such as one from the retired Branch-event format, never blocks Doctor repair:
    /// the repair write replaces it with the boundary the server just resolved.
    [<Test; Category("LocalStateRepairWriterExclusion")>]
    let ``local state repair replaces a rejected branch event cursor`` () =
        withTempDir (fun _ configuration ->
            task {
                let staleRoot = Guid.Parse("69696969-8020-4000-8000-696969696969")
                let staleStatus = { createTestStatus staleRoot (Sha256Hash "stale") 13L with RootDirectoryBlake3Hash = Blake3Hash "stale-blake3" }

                let staleBoundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = staleRoot
                        Sha256Hash = staleStatus.RootDirectorySha256Hash
                        Blake3Hash = staleStatus.RootDirectoryBlake3Hash
                        EventCursor = "branch-event-v1:7"
                    }

                let! _ =
                    LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary
                        configuration.GraceStatusFile
                        staleStatus
                        staleBoundary
                        CancellationToken.None

                let repairedRoot = Guid.Parse("6a6a6a6a-8020-4000-8000-6a6a6a6a6a6a")
                let repairedStatus = { createTestStatus repairedRoot (Sha256Hash "repaired") 14L with RootDirectoryBlake3Hash = Blake3Hash "repaired-blake3" }

                let repairedBoundary =
                    { staleBoundary with
                        DirectoryId = repairedRoot
                        Sha256Hash = repairedStatus.RootDirectorySha256Hash
                        Blake3Hash = repairedStatus.RootDirectoryBlake3Hash
                        EventCursor = "reference-v1:2026-12-07T12:00:00.123Z"
                    }

                let! baseline = LocalStateDb.captureLocalStateRepairBaseline configuration.GraceStatusFile

                let! _ =
                    LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundaryForLocalStateRepair
                        configuration.GraceStatusFile
                        baseline
                        repairedStatus
                        repairedBoundary
                        CancellationToken.None

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                let! storedBoundary = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(repairedRoot))
                Assert.That(storedBoundary, Is.EqualTo(Some repairedBoundary))
            })

    /// A terminal replay acknowledgement advances the exact cursor and accepted root without rewriting status tables.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``remote reference cursor acknowledgement advances exact boundary`` () =
        withTempDir (fun _ configuration ->
            task {
                let originalRoot = Guid.Parse("88888888-8030-4000-8000-888888888888")
                let originalStatus = { createTestStatus originalRoot (Sha256Hash "original") 10L with RootDirectoryBlake3Hash = Blake3Hash "original-blake3" }

                let originalBoundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = originalRoot
                        Sha256Hash = originalStatus.RootDirectorySha256Hash
                        Blake3Hash = originalStatus.RootDirectoryBlake3Hash
                        EventCursor = "opaque-original"
                    }

                let! _ =
                    LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary
                        configuration.GraceStatusFile
                        originalStatus
                        originalBoundary
                        CancellationToken.None

                let acceptedBoundary =
                    { originalBoundary with
                        DirectoryId = Guid.Parse("99999999-8030-4000-8000-999999999999")
                        Sha256Hash = Sha256Hash "accepted"
                        Blake3Hash = Blake3Hash "accepted-blake3"
                        EventCursor = "opaque-accepted"
                    }

                let! advanced =
                    LocalStateDb.advanceRemoteReferenceBoundaryCursor configuration.GraceStatusFile originalBoundary acceptedBoundary CancellationToken.None

                let! stored = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                let! storedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                Assert.That(advanced, Is.EqualTo(acceptedBoundary))
                Assert.That(stored, Is.EqualTo(Some acceptedBoundary))
                Assert.That(storedStatus.RootDirectoryId, Is.EqualTo(originalRoot))
            })

    /// A stale response interval cannot overwrite a cursor already acknowledged by another completion.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``stale remote reference cursor acknowledgement leaves newer boundary unchanged`` () =
        withTempDir (fun _ configuration ->
            task {
                let root = Guid.Parse("aaaaaaaa-8030-4000-8000-aaaaaaaaaaaa")
                let status = { createTestStatus root (Sha256Hash "root") 10L with RootDirectoryBlake3Hash = Blake3Hash "root-blake3" }

                let originalBoundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = root
                        Sha256Hash = status.RootDirectorySha256Hash
                        Blake3Hash = status.RootDirectoryBlake3Hash
                        EventCursor = "opaque-1"
                    }

                let! _ =
                    LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary configuration.GraceStatusFile status originalBoundary CancellationToken.None

                let newerBoundary = { originalBoundary with EventCursor = "opaque-2" }

                let! _ = LocalStateDb.advanceRemoteReferenceBoundaryCursor configuration.GraceStatusFile originalBoundary newerBoundary CancellationToken.None

                let! _ =
                    Assert.ThrowsAsync<InvalidOperationException>(
                        Func<Task>(fun () ->
                            LocalStateDb.advanceRemoteReferenceBoundaryCursor
                                configuration.GraceStatusFile
                                originalBoundary
                                { originalBoundary with EventCursor = "opaque-stale" }
                                CancellationToken.None
                            :> Task)
                    )

                let! stored = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                Assert.That(stored, Is.EqualTo(Some newerBoundary))
            })

    /// Cancellation or a SQLite failure before commit leaves the prior opaque cursor replayable.
    [<Test; Category("CurrentBranchCursorReplay")>]
    let ``remote reference cursor failure leaves prior boundary replayable`` () =
        withTempDir (fun _ configuration ->
            task {
                let root = Guid.Parse("bbbbbbbb-8030-4000-8000-bbbbbbbbbbbb")
                let status = { createTestStatus root (Sha256Hash "root") 10L with RootDirectoryBlake3Hash = Blake3Hash "root-blake3" }

                let originalBoundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = root
                        Sha256Hash = status.RootDirectorySha256Hash
                        Blake3Hash = status.RootDirectoryBlake3Hash
                        EventCursor = "opaque-before"
                    }

                let! _ =
                    LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary configuration.GraceStatusFile status originalBoundary CancellationToken.None

                use cancellation = new CancellationTokenSource()

                let! _ =
                    Assert.ThrowsAsync<OperationCanceledException>(
                        Func<Task>(fun () ->
                            LocalStateDb.advanceRemoteReferenceBoundaryCursorWithBeforeCommit
                                configuration.GraceStatusFile
                                originalBoundary
                                { originalBoundary with EventCursor = "opaque-cancelled" }
                                cancellation.Token
                                cancellation.Cancel
                            :> Task)
                    )

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        "CREATE TRIGGER reject_remote_reference_cursor BEFORE UPDATE ON remote_reference_boundaries BEGIN SELECT RAISE(ABORT, 'forced cursor failure'); END;"

                let! _ =
                    Assert.ThrowsAsync<SqliteException>(
                        Func<Task>(fun () ->
                            LocalStateDb.advanceRemoteReferenceBoundaryCursor
                                configuration.GraceStatusFile
                                originalBoundary
                                { originalBoundary with EventCursor = "opaque-failed" }
                                CancellationToken.None
                            :> Task)
                    )

                let! stored = LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                Assert.That(stored, Is.EqualTo(Some originalBoundary))
            })

    /// Verifies that initializes watch journal schema and applied through metadata.
    [<Test>]
    let ``initializes watch journal schema and applied through metadata`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                let journalTableCount = executeScalarInt connection "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'watch_journal';"

                journalTableCount |> should equal 1

                let sequencePk = executeScalarInt connection "SELECT pk FROM pragma_table_info('watch_journal') WHERE name = 'sequence';"

                let sequenceType = executeScalarString connection "SELECT UPPER(type) FROM pragma_table_info('watch_journal') WHERE name = 'sequence';"

                sequencePk |> should equal 1
                sequenceType |> should equal "INTEGER"

                let tableSql = executeScalarString connection "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'watch_journal';"

                tableSql.IndexOf("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase)
                |> should be (greaterThanOrEqualTo 0)

                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"

                appliedThrough |> should equal "0"

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 0L
            })

    /// Verifies that v5 initialization recreates meta tables that ignore the default Watch watermark insert.
    [<Test>]
    let ``initialization recreates constrained meta table when default watch watermark insert is ignored`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = getCurrentInstant().ToUnixTimeTicks()
                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile (Guid.NewGuid()) "root-sha" "root-blake3" now

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "ALTER TABLE meta RENAME TO meta_valid;"

                    executeNonQuery
                        connection
                        "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL, required_marker TEXT NOT NULL CHECK (required_marker = 'seeded'));"

                    executeNonQuery
                        connection
                        "INSERT INTO meta (key, value, required_marker) SELECT key, value, 'seeded' FROM meta_valid WHERE key <> 'AppliedThroughSequence';"

                    executeNonQuery connection "DROP TABLE meta_valid;"

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                do! LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile 0L

                use connection = openRawConnection configuration.GraceStatusFile

                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                appliedThrough |> should equal "0"

                let requiredMarkerColumns = executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('meta') WHERE name = 'required_marker';"
                requiredMarkerColumns |> should equal 0

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 0L

                getCorruptBackups configuration.GraceStatusFile |> should haveLength 1
            })

    /// Verifies that watch journal retention keeps unapplied rows and a bounded applied tail.
    [<Test>]
    let ``watch journal retention keeps unapplied rows and bounded applied tail`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                insertWatchJournalRows connection 1030L

                do! LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile 1026L
                do! LocalStateDb.pruneWatchJournalRetention configuration.GraceStatusFile

                let minSequence = executeScalarInt64 connection "SELECT MIN(sequence) FROM watch_journal;"
                let maxSequence = executeScalarInt64 connection "SELECT MAX(sequence) FROM watch_journal;"
                let rowCount = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                minSequence |> should equal 3L
                maxSequence |> should equal 1030L
                rowCount |> should equal 1028

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 1026L
            })

    /// Verifies that Watch recovery metadata cannot be moved behind the current applied sequence.
    [<Test>]
    let ``watch journal applied through sequence cannot rewind`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 5L

                do! LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile 5L

                let operation = Func<Task>(fun () -> LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile 4L :> Task)

                let! ex = Assert.ThrowsAsync<InvalidOperationException>(operation)

                ex.Message |> should contain "cannot move backward"

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 5L
            })

    /// Verifies that Watch recovery metadata cannot outrun SQLite's allocated journal sequence.
    [<Test>]
    let ``watch journal applied through sequence cannot exceed allocated sequence`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let operation = Func<Task>(fun () -> LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile 1L :> Task)

                let! ex = Assert.ThrowsAsync<InvalidOperationException>(operation)

                ex.Message |> should contain "only allocated through 0"

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 0L
            })

    /// Verifies that the explicit maintenance reset clears only Watch journal state.
    [<Test>]
    let ``clear watch journal resets only journal rows allocation and watermark`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let rootId = Guid.NewGuid()
                let rootHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                let status = createTestStatus rootId rootHash 123L
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 3L
                    executeNonQuery connection "UPDATE meta SET value = '2' WHERE key = 'AppliedThroughSequence';"

                let! result = LocalStateDb.clearWatchJournal configuration.GraceStatusFile

                result.RowsDeleted |> should equal 3L

                result.AppliedThroughSequenceBefore |> should equal 2L

                result.AppliedThroughSequenceAfter |> should equal 0L

                result.AllocatedSequenceBefore |> should equal 3L
                result.AllocatedSequenceAfter |> should equal 0L

                use connection = openRawConnection configuration.GraceStatusFile
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"
                let allocationRows = executeScalarInt connection "SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'watch_journal';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let statusMetaRows = executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"

                journalRows |> should equal 0
                allocationRows |> should equal 0
                appliedThrough |> should equal "0"
                statusMetaRows |> should equal 1

                let! statusAfter = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                statusAfter.RootDirectoryId |> should equal rootId

                statusAfter.RootDirectorySha256Hash |> should equal rootHash
            })

    /// Verifies that clear-journal treats malformed SQLite allocation metadata as resettable journal-only state.
    [<Test>]
    let ``clear watch journal clears malformed allocation metadata without recreating local state`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let objectCacheId = Guid.NewGuid()
                let rootHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                let rootBlake3Hash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                let objectHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
                let objectBlake3Hash = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId rootHash rootBlake3Hash 123L

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    seedObjectCacheDirectory connection objectCacheId "cache" objectHash objectBlake3Hash
                    executeNonQuery connection "UPDATE meta SET value = '1' WHERE key = 'AppliedThroughSequence';"
                    executeNonQuery connection "UPDATE sqlite_sequence SET seq = 'not-a-number' WHERE name = 'watch_journal';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let! result = LocalStateDb.clearWatchJournal configuration.GraceStatusFile

                result.RowsDeleted |> should equal 2L

                result.AppliedThroughSequenceBefore |> should equal 1L

                result.AllocatedSequenceBefore |> should equal 0L
                result.AllocatedSequenceAfter |> should equal 0L

                use connection = openRawConnection configuration.GraceStatusFile
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"
                let allocationRows = executeScalarInt connection "SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'watch_journal';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let statusRootId = executeScalarString connection "SELECT root_directory_version_id FROM status_meta WHERE id = 1;"
                let objectCacheRows = executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directories;"

                journalRows |> should equal 0
                allocationRows |> should equal 0
                appliedThrough |> should equal "0"
                statusRootId |> should equal (string rootId)
                objectCacheRows |> should equal 1

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal corruptBefore
            })

    /// Verifies that empty clear-journal does not create a partial local-state database.
    [<Test>]
    let ``clear watch journal no-ops without creating a missing local state database`` () =
        withTempDir (fun _ configuration ->
            task {
                File.Exists(configuration.GraceStatusFile) |> should equal false

                let! result = LocalStateDb.clearWatchJournal configuration.GraceStatusFile

                result.RowsDeleted |> should equal 0L

                result.AppliedThroughSequenceBefore |> should equal 0L

                result.AppliedThroughSequenceAfter |> should equal 0L

                result.AllocatedSequenceBefore |> should equal 0L
                result.AllocatedSequenceAfter |> should equal 0L

                File.Exists(configuration.GraceStatusFile) |> should equal false
            })

    /// Verifies that journal-only clear repairs untrusted Watch metadata without recreating unrelated local state.
    [<TestCase("missing")>]
    [<TestCase("malformed")>]
    let ``clear watch journal repairs journal metadata without recreating status or object cache`` metadataCase =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let objectCacheId = Guid.NewGuid()
                let rootHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                let rootBlake3Hash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                let objectHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
                let objectBlake3Hash = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId rootHash rootBlake3Hash 123L

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    seedObjectCacheDirectory connection objectCacheId "cache" objectHash objectBlake3Hash

                    match metadataCase with
                    | "missing" -> executeNonQuery connection "DELETE FROM meta WHERE key = 'AppliedThroughSequence';"
                    | "malformed" -> executeNonQuery connection "UPDATE meta SET value = 'not-a-sequence' WHERE key = 'AppliedThroughSequence';"
                    | value -> failwith $"Unsupported metadata case: {value}"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let! result = LocalStateDb.clearWatchJournal configuration.GraceStatusFile

                result.RowsDeleted |> should equal 2L

                result.AppliedThroughSequenceAfter |> should equal 0L

                result.AllocatedSequenceAfter |> should equal 0L

                use connection = openRawConnection configuration.GraceStatusFile
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"
                let allocationRows = executeScalarInt connection "SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'watch_journal';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let statusRootId = executeScalarString connection "SELECT root_directory_version_id FROM status_meta WHERE id = 1;"
                let objectCacheRows = executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directories;"

                journalRows |> should equal 0
                allocationRows |> should equal 0
                appliedThrough |> should equal "0"
                statusRootId |> should equal (string rootId)
                objectCacheRows |> should equal 1

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal corruptBefore
            })

    /// Verifies that concurrent Watch recovery watermark advances cannot let a lower stale write win.
    [<Test>]
    let ``watch journal applied through sequence is atomic under interleaved advances`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                do
                    use seedConnection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows seedConnection 4L

                use lockConnection = openRawConnection configuration.GraceStatusFile
                executeNonQuery lockConnection "BEGIN IMMEDIATE;"

                let runAdvance sequence =
                    task {
                        try
                            do! LocalStateDb.setWatchJournalAppliedThroughSequence configuration.GraceStatusFile sequence
                            return Some sequence
                        with :? InvalidOperationException as ex when ex.Message.Contains("cannot move backward", StringComparison.OrdinalIgnoreCase) ->
                            return None
                    }

                let startAdvance sequence = Task.Factory.StartNew(Func<Task<int64 option>>(fun () -> runAdvance sequence)).Unwrap()

                let highTask = startAdvance 4L
                do! Task.Delay(50)

                let lowerTasks = [| 1L .. 3L |] |> Array.map startAdvance

                do! Task.Delay(100)
                executeNonQuery lockConnection "ROLLBACK;"

                let! highResult = highTask
                let! lowerResults = Task.WhenAll lowerTasks

                highResult |> should equal (Some 4L)

                lowerResults
                |> Array.choose id
                |> Array.iter (fun sequence -> sequence |> should be (lessThanOrEqualTo 4L))

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 4L
            })

    /// Verifies that applied boundary advancement cannot skip lower pending journal rows.
    [<Test>]
    let ``watch journal contiguous advance does not skip pending lower sequence`` () =
        withTempDir (fun _ configuration ->
            task {
                let firstObservation = watchJournalObservation DifferenceType.Delete FileSystemEntryType.File "first.txt"
                let secondObservation = watchJournalObservation DifferenceType.Change FileSystemEntryType.File "second.txt"

                let! firstSequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ firstObservation ]
                let! secondSequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ secondObservation ]

                firstSequences |> should equal [| 1L |]
                secondSequences |> should equal [| 2L |]

                let! skippedAdvance = LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences configuration.GraceStatusFile secondSequences
                skippedAdvance |> should equal 0L

                let! afterSkippedAdvance = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                afterSkippedAdvance |> should equal 0L

                let! firstAdvance = LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences configuration.GraceStatusFile firstSequences
                firstAdvance |> should equal 1L

                let! secondAdvance = LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences configuration.GraceStatusFile secondSequences
                secondAdvance |> should equal 2L

                let! snapshot = LocalStateDb.readWatchJournalSnapshot configuration.GraceStatusFile "applied" None 10

                snapshot.Rows
                |> Array.map (fun row -> row.Sequence, row.DifferenceType, row.EntryType, row.RelativePath)
                |> should
                    equal
                    [|
                        2L, "Change", "File", Some "second.txt"
                        1L, "Delete", "File", Some "first.txt"
                    |]
            })

    /// Verifies that pending-work summaries report only unresolved non-quarantined durable journal rows.
    [<Test>]
    let ``watch journal pending work summary ignores applied and quarantined rows`` () =
        withTempDir (fun _ configuration ->
            task {
                let appliedObservation = watchJournalObservation DifferenceType.Change FileSystemEntryType.File "applied.txt"
                let pendingObservation = watchJournalObservation DifferenceType.Change FileSystemEntryType.File "pending.txt"
                let quarantinedObservation = watchJournalObservation DifferenceType.Delete FileSystemEntryType.File "quarantined.txt"

                let! appliedSequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ appliedObservation ]
                let! pendingSequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ pendingObservation ]
                let! quarantinedSequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ quarantinedObservation ]

                let! appliedThrough = LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences configuration.GraceStatusFile appliedSequences
                appliedThrough |> should equal 1L

                let! quarantineBoundary =
                    LocalStateDb.quarantineWatchJournalSequences configuration.GraceStatusFile quarantinedSequences "test quarantined stale identity"

                quarantineBoundary |> should equal 1L

                let! summary = LocalStateDb.readWatchJournalPendingWorkSummary configuration.GraceStatusFile

                summary.AppliedThroughSequence |> should equal 1L
                summary.PendingRowCount |> should equal 1L
                summary.HasPendingRows |> should equal true

                let! pendingAdvance = LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences configuration.GraceStatusFile pendingSequences
                pendingAdvance |> should equal 3L

                let! cleanSummary = LocalStateDb.readWatchJournalPendingWorkSummary configuration.GraceStatusFile

                cleanSummary.AppliedThroughSequence |> should equal 3L

                cleanSummary.PendingRowCount |> should equal 0L
                cleanSummary.HasPendingRows |> should equal false
            })

    /// Verifies that transition checks fail closed instead of trusting a missing local-state database as clean.
    [<Test>]
    let ``watch journal transition summary treats missing local-state database as uninspectable`` () =
        withTempDir (fun _ configuration ->
            task {
                let operation = Func<Task>(fun () -> LocalStateDb.readWatchJournalPendingWorkSummaryForTransitionCheck configuration.GraceStatusFile :> Task)

                let! ex = Assert.ThrowsAsync<InvalidDataException>(operation)

                ex.Message |> should contain "local-state database is missing"
            })

    /// Verifies the pending-work summary avoids full diagnostic schema/index inspection in Watch hot paths.
    [<Test>]
    let ``watch journal pending work summary ignores unrelated diagnostic index drift`` () =
        withTempDir (fun _ configuration ->
            task {
                let pendingObservation = watchJournalObservation DifferenceType.Change FileSystemEntryType.File "pending.txt"
                let! _ = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile [ pendingObservation ]

                use connection = openRawConnection configuration.GraceStatusFile
                executeNonQuery connection "DROP INDEX IF EXISTS ix_status_files_sha256;"

                let! summary = LocalStateDb.readWatchJournalPendingWorkSummary configuration.GraceStatusFile

                summary.AppliedThroughSequence |> should equal 0L
                summary.PendingRowCount |> should equal 1L
                summary.HasPendingRows |> should equal true
            })

    /// Verifies that startup recovery returns compatible pending rows without mutating them before Watch replays them.
    [<Test>]
    let ``watch journal startup recovery returns compatible pending rows`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "src/app.fs"
                        ]

                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L |]
                recovery.AppliedThroughSequence |> should equal 0L
                recovery.QuarantinedRows |> should haveLength 0

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.DifferenceType, row.EntryType, row.RelativePath)
                |> should
                    equal
                    [|
                        1L, DifferenceType.Change, FileSystemEntryType.File, RelativePath "src/app.fs"
                    |]

                let! snapshot = LocalStateDb.readWatchJournalSnapshot configuration.GraceStatusFile "pending" None 10
                snapshot.Rows |> should haveLength 1

                snapshot.Rows[0].State |> should equal LocalStateDb.WatchJournalRowState.Pending
            })

    /// Verifies that startup recovery quarantines persisted relative paths that would escape the watch root.
    [<Test>]
    let ``watch journal startup recovery quarantines relative paths that escape watch root`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "../outside.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "dir/../../outside.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "src/app.fs"
                        ]

                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L; 2L; 3L |]

                recovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should
                    equal
                    [|
                        1L, Some "../outside.txt", Some "relative path escapes watch root"
                        2L, Some "dir/../../outside.txt", Some "relative path escapes watch root"
                    |]

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath)
                |> should equal [| 3L, RelativePath "src/app.fs" |]

                let! appliedThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                appliedThrough |> should equal 2L
            })

    /// Verifies that startup recovery uses the repository path comparison when matching durable replay roots.
    [<Test>]
    let ``watch journal startup recovery matches roots with repository path comparison`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = { watchJournalScope configuration with PathComparison = StringComparison.OrdinalIgnoreCase }

                let differentlyCasedScope =
                    { scope with WorkspaceRoot = configuration.RootDirectory.ToUpperInvariant(); WatchRoot = configuration.RootDirectory.ToUpperInvariant() }

                let caseSensitiveScope = { watchJournalScope configuration with PathComparison = StringComparison.Ordinal }

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation differentlyCasedScope DifferenceType.Change FileSystemEntryType.File "compatible.txt"
                        ]

                let! insensitiveRecovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L |]

                insensitiveRecovery.QuarantinedRows |> should haveLength 0

                insensitiveRecovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath)
                |> should equal [| 1L, RelativePath "compatible.txt" |]

                let! sensitiveRecovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile caseSensitiveScope

                sensitiveRecovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should equal [| 1L, Some "compatible.txt", Some "wrong workspace root" |]
            })

    /// Verifies that startup recovery rejects non-canonical durable replay paths before they can become status keys.
    [<Test>]
    let ``watch journal startup recovery quarantines non canonical relative paths`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "./file.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "sub/../file.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "src/app.fs"
                        ]

                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L; 2L; 3L |]

                recovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should
                    equal
                    [|
                        1L, Some "./file.txt", Some "relative path is not canonical"
                        2L, Some "sub/../file.txt", Some "relative path is not canonical"
                    |]

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath)
                |> should equal [| 3L, RelativePath "src/app.fs" |]
            })

    /// Verifies that durable replay shape classification rejects rows Watch cannot emit before status mutation.
    [<Test>]
    let ``watch journal startup recovery classifies durable replay shapes before replay`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation scope DifferenceType.Delete FileSystemEntryType.File "."
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "dir/.."
                            scopedWatchJournalObservation scope DifferenceType.Add FileSystemEntryType.File "child/../."
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.Directory "changed-directory"
                            scopedWatchJournalObservation scope DifferenceType.Delete FileSystemEntryType.File "deleted-directory/"
                            scopedWatchJournalObservation scope DifferenceType.Add FileSystemEntryType.File "file-add.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "file-change.txt"
                            scopedWatchJournalObservation scope DifferenceType.Delete FileSystemEntryType.File "file-delete.txt"
                            scopedWatchJournalObservation scope DifferenceType.Add FileSystemEntryType.Directory "directory-add"
                            scopedWatchJournalObservation scope DifferenceType.Delete FileSystemEntryType.Directory "directory-delete"
                        ]

                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L; 2L; 3L; 4L; 5L; 6L; 7L; 8L; 9L; 10L |]

                recovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should
                    equal
                    [|
                        1L, Some ".", Some "watch root path cannot be replayed as a status difference"
                        2L, Some "dir/..", Some "watch root path cannot be replayed as a status difference"
                        3L, Some "child/../.", Some "watch root path cannot be replayed as a status difference"
                        4L, Some "changed-directory", Some "directory change rows are not emitted by Watch startup scan"
                        5L, Some "deleted-directory/", Some "file replay row targets a directory-shaped path"
                    |]

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.DifferenceType, row.EntryType, row.RelativePath)
                |> should
                    equal
                    [|
                        6L, DifferenceType.Add, FileSystemEntryType.File, RelativePath "file-add.txt"
                        7L, DifferenceType.Change, FileSystemEntryType.File, RelativePath "file-change.txt"
                        8L, DifferenceType.Delete, FileSystemEntryType.File, RelativePath "file-delete.txt"
                        9L, DifferenceType.Add, FileSystemEntryType.Directory, RelativePath "directory-add"
                        10L, DifferenceType.Delete, FileSystemEntryType.Directory, RelativePath "directory-delete"
                    |]

                let! appliedThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                appliedThrough |> should equal 5L
            })

    /// Verifies that startup recovery quarantines malformed durable roots instead of throwing during classification.
    [<Test>]
    let ``watch journal startup recovery quarantines malformed durable roots`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration
                let malformedRoot = "malformed" + string (char 0)
                let malformedWorkspace = { scope with WorkspaceRoot = malformedRoot }
                let malformedWatchRoot = { scope with WatchRoot = malformedRoot }

                let! sequences =
                    LocalStateDb.appendWatchJournalObservations
                        configuration.GraceStatusFile
                        [
                            scopedWatchJournalObservation malformedWorkspace DifferenceType.Change FileSystemEntryType.File "workspace.txt"
                            scopedWatchJournalObservation malformedWatchRoot DifferenceType.Change FileSystemEntryType.File "watch-root.txt"
                            scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "compatible.txt"
                        ]

                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L; 2L; 3L |]

                recovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should
                    equal
                    [|
                        1L, Some "workspace.txt", Some "invalid workspace root"
                        2L, Some "watch-root.txt", Some "invalid watch root"
                    |]

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath)
                |> should equal [| 3L, RelativePath "compatible.txt" |]
            })

    /// Verifies that startup recovery quarantines rows from stale identity scopes and retires only contiguous failures.
    [<Test>]
    let ``watch journal startup recovery quarantines incompatible identity rows`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                let wrongRepository = { scope with RepositoryId = Guid.NewGuid() }

                let wrongBranch = { scope with BranchId = Guid.NewGuid() }

                let wrongWorkspace = { scope with WorkspaceRoot = Path.Combine(configuration.RootDirectory, "other-workspace") }

                let wrongRoot = { scope with WatchRoot = Path.Combine(configuration.RootDirectory, "other-root") }

                let failedContinuity = { scope with RootDirectoryBlake3Hash = Blake3Hash "different-root-blake3" }

                let failedSha256Continuity = { scope with RootDirectorySha256Hash = Sha256Hash "different-root-sha256" }

                let observations =
                    [|
                        scopedWatchJournalObservation wrongRepository DifferenceType.Change FileSystemEntryType.File "wrong-repo.txt"
                        scopedWatchJournalObservation wrongBranch DifferenceType.Change FileSystemEntryType.File "wrong-branch.txt"
                        scopedWatchJournalObservation wrongWorkspace DifferenceType.Change FileSystemEntryType.File "wrong-workspace.txt"
                        scopedWatchJournalObservation wrongRoot DifferenceType.Change FileSystemEntryType.File "wrong-root.txt"
                        scopedWatchJournalObservation failedContinuity DifferenceType.Change FileSystemEntryType.File "failed-continuity.txt"
                        scopedWatchJournalObservation failedSha256Continuity DifferenceType.Change FileSystemEntryType.File "failed-sha256-continuity.txt"
                        scopedWatchJournalObservation scope DifferenceType.Change FileSystemEntryType.File "compatible.txt"
                    |]

                let! sequences = LocalStateDb.appendWatchJournalObservations configuration.GraceStatusFile observations
                let! recovery = LocalStateDb.recoverWatchJournalForStartup configuration.GraceStatusFile scope

                sequences |> should equal [| 1L; 2L; 3L; 4L; 5L; 6L; 7L |]

                recovery.QuarantinedRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath, row.QuarantineReason)
                |> should
                    equal
                    [|
                        1L, Some "wrong-repo.txt", Some "wrong repository"
                        2L, Some "wrong-branch.txt", Some "wrong branch"
                        3L, Some "wrong-workspace.txt", Some "wrong workspace root"
                        4L, Some "wrong-root.txt", Some "wrong watch root"
                        5L, Some "failed-continuity.txt", Some "failed root hash continuity"
                        6L, Some "failed-sha256-continuity.txt", Some "failed root SHA-256 continuity"
                    |]

                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row.Sequence, row.RelativePath)
                |> should equal [| 7L, RelativePath "compatible.txt" |]

                let! appliedThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                appliedThrough |> should equal 6L

                let! quarantinedSnapshot = LocalStateDb.readWatchJournalSnapshot configuration.GraceStatusFile "quarantined" None 10
                quarantinedSnapshot.Rows |> should haveLength 6

                let! pendingSnapshot = LocalStateDb.readWatchJournalSnapshot configuration.GraceStatusFile "pending" None 10

                pendingSnapshot.Rows
                |> Array.map (fun row -> row.Sequence)
                |> should equal [| 7L |]
            })

    /// Verifies that lifecycle diagnostics are durable and explicitly non-replayable.
    [<Test>]
    let ``watch lifecycle events are recorded as non replayable diagnostics`` () =
        withTempDir (fun _ configuration ->
            task {
                let scope = watchJournalScope configuration

                do!
                    LocalStateDb.recordWatchLifecycleEvent
                        configuration.GraceStatusFile
                        { Scope = scope; EventType = "startup-replay-complete"; Message = "Startup replay completed." }

                use connection = new SqliteConnection($"Data Source={configuration.GraceStatusFile}")
                connection.Open()
                let eventCount = executeScalarInt connection "SELECT COUNT(*) FROM watch_lifecycle_events WHERE event_type = 'startup-replay-complete';"
                let replayableTotal = executeScalarInt connection "SELECT SUM(replayable) FROM watch_lifecycle_events;"

                eventCount |> should equal 1
                replayableTotal |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"
                |> should equal 0
            })

    /// Verifies that current-schema initialization recreates malformed lifecycle tables before inserts trust them.
    [<Test>]
    let ``ensureDbInitialized recreates current schema database with malformed watch lifecycle table`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L
                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DROP TABLE watch_lifecycle_events;"
                    executeNonQuery connection "CREATE TABLE watch_lifecycle_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT);"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                let lifecycleColumns = executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('watch_lifecycle_events');"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                lifecycleColumns |> should equal 13

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)

                do!
                    LocalStateDb.recordWatchLifecycleEvent
                        configuration.GraceStatusFile
                        { Scope = watchJournalScope configuration; EventType = "startup-replay-complete"; Message = "Lifecycle table was repaired." }

                let lifecycleRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_lifecycle_events;"
                lifecycleRows |> should equal 1
            })

    /// Verifies that current-schema validation rejects lifecycle tables that allow replayable diagnostics.
    [<Test>]
    let ``ensureDbInitialized recreates current schema database with replayable lifecycle constraint`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L
                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DROP TABLE watch_lifecycle_events;"

                    executeNonQuery
                        connection
                        "CREATE TABLE watch_lifecycle_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, event_type TEXT NOT NULL, message TEXT NOT NULL, replayable INTEGER NOT NULL CHECK (replayable = 1));"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)

                do!
                    LocalStateDb.recordWatchLifecycleEvent
                        configuration.GraceStatusFile
                        { Scope = watchJournalScope configuration; EventType = "startup-replay-complete"; Message = "Lifecycle table was repaired." }

                let lifecycleRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_lifecycle_events WHERE replayable = 0;"
                lifecycleRows |> should equal 1

                (fun () ->
                    executeNonQuery
                        connection
                        "INSERT INTO watch_lifecycle_events (created_at_unix_ticks, event_type, message, replayable) VALUES (1, 'malformed', 'must fail', 1);")
                |> should throw typeof<SqliteException>
            })

    /// Verifies that round trips status snapshot.
    [<Test>]
    let ``round trips status snapshot`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = getCurrentInstant ()
                let lastWrite = DateTime.UtcNow
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()

                let rootFile = createFileVersion "root.txt" "root-hash" false 12L now lastWrite
                let srcFile = createFileVersionWithHashes "src/file.txt" "src-hash" (String.replicate 64 "3") false 34L now lastWrite

                let srcDirectory = createDirectoryVersion configuration srcId "src" "src-dir-hash" [||] [| srcFile |] srcFile.Size lastWrite

                let rootDirectory =
                    createDirectoryVersion
                        configuration
                        rootId
                        Constants.RootDirectoryPath
                        "root-dir-hash"
                        [| srcId |]
                        [| rootFile |]
                        (rootFile.Size + srcDirectory.Size)
                        lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDirectory) |> ignore
                index.TryAdd(srcId, srcDirectory) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDirectory.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status
                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                readBack.RootDirectoryId |> should equal rootId

                readBack.RootDirectorySha256Hash |> should equal rootDirectory.Sha256Hash

                use connection = openRawConnection configuration.GraceStatusFile
                let persistedRootBlake3 = executeScalarString connection "SELECT root_directory_blake3_hash FROM status_meta WHERE id = 1;"

                persistedRootBlake3 |> should equal (string rootDirectory.Blake3Hash)

                readBack.Index.Count |> should equal 2

                let files = readBack.Index.Values |> Seq.collect (fun dv -> dv.Files) |> Seq.toList

                files.Length |> should equal 2

                let srcRead = files |> Seq.find (fun file -> file.RelativePath = "src/file.txt")

                srcRead.Sha256Hash |> should equal "src-hash"

                srcRead.Blake3Hash |> should equal (String.replicate 64 "3")

                srcRead.Size |> should equal 34L
            })

    /// Verifies that applies incremental updates.
    [<Test>]
    let ``applies incremental updates`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = getCurrentInstant ()
                let lastWrite = DateTime.UtcNow
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()
                let oldId = Guid.NewGuid()

                let rootFile = createFileVersion "root.txt" "root-hash" false 10L now lastWrite
                let srcFile = createFileVersion "src/file.txt" "src-hash" false 20L now lastWrite

                let oldDirectory = createDirectoryVersion configuration oldId "old" "old-dir-hash" [||] [||] 0L lastWrite

                let srcDirectory = createDirectoryVersion configuration srcId "src" "src-dir-hash" [||] [| srcFile |] srcFile.Size lastWrite

                let rootDirectory =
                    createDirectoryVersion
                        configuration
                        rootId
                        Constants.RootDirectoryPath
                        "root-dir-hash"
                        [| srcId; oldId |]
                        [| rootFile |]
                        (rootFile.Size + srcDirectory.Size)
                        lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDirectory) |> ignore
                index.TryAdd(srcId, srcDirectory) |> ignore
                index.TryAdd(oldId, oldDirectory) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDirectory.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                let newRootId = Guid.NewGuid()
                let newSrcId = Guid.NewGuid()
                let changedFile = createFileVersionWithHashes "src/file.txt" "src-hash-2" (String.replicate 64 "4") false 25L now lastWrite
                let newFile = createFileVersion "src/new.txt" "new-hash" false 5L now lastWrite

                let newSrcDirectory =
                    createDirectoryVersion
                        configuration
                        newSrcId
                        "src"
                        "src-dir-hash-2"
                        [||]
                        [| changedFile; newFile |]
                        (changedFile.Size + newFile.Size)
                        lastWrite

                let newRootDirectory =
                    createDirectoryVersion
                        configuration
                        newRootId
                        Constants.RootDirectoryPath
                        "root-dir-hash-2"
                        [| newSrcId |]
                        [||]
                        (changedFile.Size + newFile.Size)
                        lastWrite

                let newIndex = GraceIndex()

                newIndex.TryAdd(newRootId, newRootDirectory) |> ignore

                newIndex.TryAdd(newSrcId, newSrcDirectory) |> ignore

                let updatedStatus = { status with Index = newIndex; RootDirectoryId = newRootId; RootDirectorySha256Hash = newRootDirectory.Sha256Hash }

                let differences =
                    [
                        FileSystemDifference.Create Change FileSystemEntryType.File "src/file.txt"
                        FileSystemDifference.Create Add FileSystemEntryType.File "src/new.txt"
                        FileSystemDifference.Create Delete FileSystemEntryType.File "root.txt"
                        FileSystemDifference.Create Delete FileSystemEntryType.Directory "old"
                    ]

                do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile updatedStatus [ newSrcDirectory; newRootDirectory ] differences

                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                readBack.RootDirectoryId |> should equal newRootId

                readBack.Index.ContainsKey(oldId) |> should equal false

                let srcRead = readBack.Index.Values |> Seq.find (fun dv -> dv.RelativePath = "src")

                srcRead.Files.Count |> should equal 2

                srcRead.Files
                |> Seq.exists (fun file -> file.RelativePath = "src/new.txt")
                |> should equal true

                let changedRead = srcRead.Files |> Seq.find (fun file -> file.RelativePath = "src/file.txt")

                changedRead.Blake3Hash |> should equal (String.replicate 64 "4")

                readBack.Index.Values
                |> Seq.collect (fun dv -> dv.Files)
                |> Seq.exists (fun file -> file.RelativePath = "root.txt")
                |> should equal false
            })

    /// Verifies that upserts object cache entries.
    [<Test>]
    let ``upserts object cache entries`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = getCurrentInstant ()
                let lastWrite = DateTime.UtcNow
                let directoryId = Guid.NewGuid()
                let fileVersion = createFileVersionWithHashes "src/cache.txt" "cache-hash" (String.replicate 64 "5") false 12L now lastWrite

                let directory = createDirectoryVersion configuration directoryId "src" "cache-dir-hash" [||] [| fileVersion |] fileVersion.Size lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ directory ]

                let! directoryExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile directoryId

                directoryExists |> should equal true

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarString connection "SELECT sha256_hash FROM object_cache_directory_files WHERE relative_path = 'src/cache.txt';"
                |> should equal "cache-hash"

                executeScalarString connection "SELECT blake3_hash FROM object_cache_directory_files WHERE relative_path = 'src/cache.txt';"
                |> should equal (String.replicate 64 "5")
            })

    /// Verifies that concurrent writers do not corrupt database.
    [<Test>]
    let ``concurrent writers do not corrupt database`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let rootHash = "root-hash"
                let baseTicks = getCurrentInstant().ToUnixTimeTicks()

                let tasks =
                    Array.init 8 (fun index ->
                        task {
                            let status =
                                { GraceStatus.Default with
                                    RootDirectoryId = rootId
                                    RootDirectorySha256Hash = rootHash
                                    LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(baseTicks + int64 index)
                                }

                            do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile status Seq.empty Seq.empty
                        })

                do! Task.WhenAll(tasks |> Array.map (fun task -> task :> Task))

                let! meta = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                meta.RootDirectoryId |> should equal rootId

                meta.RootDirectorySha256Hash |> should equal rootHash
            })

    /// Proves a complete prior v10 database is replaced instead of being read through as the current typed-selector shape.
    [<Test>]
    let ``ensureDbInitialized cleanly recreates v10 local state for typed Branch selectors`` () =
        withTempDir (fun _ configuration ->
            task {
                seedSchemaVersionOnly configuration.GraceStatusFile "10"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                |> should equal LocalStateDb.SchemaVersion

                let selectorColumn =
                    use command = connection.CreateCommand()

                    command.CommandText <-
                        "SELECT COUNT(*) FROM pragma_table_info('working_directory_update_completions') WHERE name = 'branch_selection_kind';"

                    command.ExecuteScalar() |> Convert.ToInt32

                selectorColumn |> should equal 1

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that two processes that find an obsolete schema wait for a third that holds the initialization lock, then upgrade once and keep the original.
    [<Test>]
    let ``competing processes upgrade an obsolete database once after the lock holder dies`` () =
        withTempDir (fun root configuration ->
            task {
                match tryGetWorkerCommand () with
                | None -> Assert.Ignore("Worker binary was not found; build the solution before running this test.")
                | Some worker ->
                    let dbPath = configuration.GraceStatusFile
                    let writesPerProcess = 25
                    seedSchemaVersionOnly dbPath "12"

                    do
                        use connection = openRawConnection dbPath
                        executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('original_marker', 'keep-me');"

                    SqliteConnection.ClearAllPools()
                    let originalBytes = File.ReadAllBytes(dbPath)

                    /// Starts one worker process with redirected error output.
                    let startWorker (arguments: string) =
                        let startInfo = ProcessStartInfo(worker.FileName, $"{worker.ArgumentsPrefix} {arguments}")
                        startInfo.RedirectStandardError <- true
                        startInfo.UseShellExecute <- false
                        startInfo.CreateNoWindow <- true
                        Process.Start(startInfo)

                    let processes = List<Process>()

                    try
                        let readyFile = Path.Combine(root, "lock-held.txt")
                        let holder = startWorker $"hold-file-lease \"{dbPath}.init.lock\" \"{readyFile}\""
                        processes.Add(holder)

                        let holderStarted = SpinWait.SpinUntil((fun () -> File.Exists(readyFile)), 30000)
                        holderStarted |> should equal true

                        // Each competitor writes its file when the initializer's own attempt to open the lock is refused.
                        let blockedFiles = Array.init 2 (fun index -> Path.Combine(root, $"competitor-{index}-blocked.txt"))

                        let competitors =
                            blockedFiles
                            |> Array.map (fun blockedFile ->
                                startWorker $"\"{dbPath}\" {Guid.NewGuid()} root-hash root-blake3 {writesPerProcess} \"{blockedFile}\"")

                        processes.AddRange(competitors)

                        SpinWait.SpinUntil(
                            (fun () ->
                                blockedFiles |> Array.forall File.Exists
                                || competitors |> Array.exists (fun competitor -> competitor.HasExited)),
                            30000
                        )
                        |> ignore

                        for blockedFile in blockedFiles do
                            Assert.That(File.Exists(blockedFile), Is.True, "A competitor did not wait for the initialization lock.")

                        for competitor in competitors do
                            competitor.HasExited |> should equal false

                        getCorruptBackups dbPath |> should be Empty

                        do
                            // Windows refuses this open if a waiting process already has the database open, which would also block the upgrade.
                            use exclusive = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.None)
                            let currentBytes = Array.zeroCreate<byte>(int exclusive.Length)
                            exclusive.ReadExactly(currentBytes)
                            currentBytes |> should equal originalBytes

                        holder.Kill()

                        for competitor in competitors do
                            let! errorOutput = competitor.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60.0))

                            do! competitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60.0))

                            Assert.That(competitor.ExitCode, Is.EqualTo(0), errorOutput)
                    finally
                        for proc in processes do
                            if not proc.HasExited then
                                proc.Kill(true)
                                proc.WaitForExit()

                            proc.Dispose()

                    use upgraded = openRawConnection dbPath

                    executeScalarString upgraded "SELECT value FROM meta WHERE key = 'schema_version';"
                    |> should equal LocalStateDb.SchemaVersion

                    // Each write advances the revision once, so a smaller number means a committed write was lost.
                    executeScalarString upgraded "SELECT value FROM meta WHERE key = 'LocalStatusRevision';"
                    |> should equal (string (2 * writesPerProcess))

                    let backups = getCorruptBackups dbPath
                    backups.Length |> should equal 1
                    use original = openRawConnection backups[0]

                    executeScalarString original "SELECT value FROM meta WHERE key = 'schema_version';"
                    |> should equal "12"

                    executeScalarString original "SELECT value FROM meta WHERE key = 'original_marker';"
                    |> should equal "keep-me"
            })

    /// Verifies that ensure db initialized recreates db when Watch recovery metadata is malformed.
    [<TestCase("not-a-number")>]
    [<TestCase("-1")>]
    let ``ensureDbInitialized recreates DB when schema v6 applied through metadata is invalid`` (appliedThroughValue: string) =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery connection $"UPDATE meta SET value = '{appliedThroughValue}' WHERE key = 'AppliedThroughSequence';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"

                let! readThrough = LocalStateDb.readWatchJournalAppliedThroughSequence configuration.GraceStatusFile
                readThrough |> should equal 0L

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects malformed SQLite journal allocation metadata.
    [<TestCase("not-a-number")>]
    [<TestCase("-1")>]
    let ``ensureDbInitialized recreates DB when schema v6 allocated journal sequence is invalid`` (allocatedSequence: string) =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    executeNonQuery connection "UPDATE meta SET value = '1' WHERE key = 'AppliedThroughSequence';"
                    executeNonQuery connection $"UPDATE sqlite_sequence SET seq = '{allocatedSequence}' WHERE name = 'watch_journal';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that empty schema v6 databases still reject malformed SQLite journal allocation metadata.
    [<TestCase("not-a-number")>]
    [<TestCase("-1")>]
    let ``ensureDbInitialized recreates DB when schema v6 empty journal has invalid allocation row`` (allocatedSequence: string) =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DELETE FROM meta WHERE key = 'AppliedThroughSequence';"
                    executeNonQuery connection $"INSERT INTO sqlite_sequence (name, seq) VALUES ('watch_journal', '{allocatedSequence}');"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"
                let allocationRows = executeScalarInt connection "SELECT COUNT(*) FROM sqlite_sequence WHERE name = 'watch_journal';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0
                allocationRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects missing SQLite journal allocation metadata when rows exist.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 journal rows have no allocation row`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    executeNonQuery connection "DELETE FROM sqlite_sequence WHERE name = 'watch_journal';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects stale SQLite journal allocation below the highest persisted row.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 allocated journal sequence is below journal max`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    executeNonQuery connection "UPDATE sqlite_sequence SET seq = 1 WHERE name = 'watch_journal';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects Watch recovery metadata beyond SQLite's allocated journal sequence.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 applied through metadata exceeds allocated sequence`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    insertWatchJournalRows connection 2L
                    executeNonQuery connection "UPDATE meta SET value = '3' WHERE key = 'AppliedThroughSequence';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects NULL Watch recovery metadata without throwing.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 applied through metadata is null`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DROP TABLE meta;"
                    executeNonQuery connection "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NULL);"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('schema_version', '6');"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('AppliedThroughSequence', NULL);"

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.WatchJournalAppliedThroughMetadataValid |> should equal (Some false)

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance skips expression indexes when proving metadata key uniqueness.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 meta uniqueness is expression index only`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DROP TABLE meta;"
                    executeNonQuery connection "CREATE TABLE meta (key TEXT NOT NULL, value TEXT NOT NULL);"
                    executeNonQuery connection "CREATE UNIQUE INDEX ux_meta_lower_key ON meta(lower(key));"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('schema_version', '6');"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('AppliedThroughSequence', '0');"

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.WatchJournalAppliedThroughMetadataValid |> should equal (Some false)

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects composite primary keys before trusting metadata key uniqueness.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 meta key is part of composite primary key`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "DROP TABLE meta;"
                    executeNonQuery connection "CREATE TABLE meta (key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY (key, value));"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('schema_version', '6');"
                    executeNonQuery connection "INSERT INTO meta (key, value) VALUES ('AppliedThroughSequence', '0');"

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.WatchJournalAppliedThroughMetadataValid |> should equal (Some false)

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema acceptance rejects journal rows whose SQLite sequence was not positively allocated.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 journal rows have non-positive sequence`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        "INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path) VALUES (0, 1, 'Change', 'File', 'zero.txt');"

                    executeNonQuery connection "UPDATE sqlite_sequence SET seq = 0 WHERE name = 'watch_journal';"

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.WatchJournalAppliedThroughMetadataValid |> should equal (Some false)

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that schema v6 databases with journal rows must carry trustworthy Watch recovery metadata.
    [<Test>]
    let ``ensureDbInitialized recreates DB when schema v6 has journal rows without applied through metadata`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId "root-sha" "root-blake3" ticks

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        "INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path) VALUES (1, 1, 'Change', 'File', 'one.txt');"

                    executeNonQuery connection "DELETE FROM meta WHERE key = 'AppliedThroughSequence';"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                let journalRows = executeScalarInt connection "SELECT COUNT(*) FROM watch_journal;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                appliedThrough |> should equal "0"
                journalRows |> should equal 0

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that ensure db initialized recovers from a corrupt non sqlite file.
    [<Test>]
    let ``ensureDbInitialized recovers from a corrupt non-sqlite file`` () =
        withTempDir (fun _ configuration ->
            task {
                Directory.CreateDirectory(Path.GetDirectoryName(configuration.GraceStatusFile))
                |> ignore

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let bytes = Encoding.UTF8.GetBytes("this is not a sqlite database")
                File.WriteAllBytes(configuration.GraceStatusFile, bytes)

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that ensure db initialized recreation refreshes sidecar files.
    [<Test>]
    let ``ensureDbInitialized recreation refreshes sidecar files`` () =
        withTempDir (fun _ configuration ->
            task {
                seedSchemaVersionOnly configuration.GraceStatusFile "0"
                let oldTime = DateTime.UtcNow.AddDays(-1)

                let journalPath = configuration.GraceStatusFile + "-journal"
                let walPath = configuration.GraceStatusFile + "-wal"
                let shmPath = configuration.GraceStatusFile + "-shm"

                File.WriteAllText(journalPath, "sentinel")
                File.WriteAllText(walPath, "sentinel")
                File.WriteAllText(shmPath, "sentinel")

                File.SetLastWriteTimeUtc(journalPath, oldTime)
                File.SetLastWriteTimeUtc(walPath, oldTime)
                File.SetLastWriteTimeUtc(shmPath, oldTime)

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                File.Exists(journalPath) |> should equal false

                if File.Exists(walPath) then
                    File.GetLastWriteTimeUtc(walPath) |> should be (greaterThan oldTime)

                if File.Exists(shmPath) then
                    File.GetLastWriteTimeUtc(shmPath) |> should be (greaterThan oldTime)
            })

    /// Verifies that read only inspection reports valid database metadata.
    [<Test>]
    let ``read-only inspection reports valid database metadata`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true
                inspection.OpenError |> should equal None

                inspection.SchemaVersion |> should equal (Some LocalStateDb.SchemaVersion)

                inspection.MissingRequiredTables |> should equal Array.empty<string>

                inspection.MissingRequiredIndexes |> should equal Array.empty<string>

                inspection.IntegrityCheckRows |> should equal [| "ok" |]

                inspection.ForeignKeyViolations |> should equal Array.empty<string>

                inspection.ObjectCacheReadable |> should equal (Some true)

                inspection.ObjectCacheError |> should equal None
            })

    /// Verifies that read only inspection opens checkpointed wal database without creating missing sidecars.
    [<Test>]
    let ``read-only inspection opens checkpointed wal database without creating missing sidecars`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                SqliteConnection.ClearAllPools()

                let walPath = configuration.GraceStatusFile + "-wal"
                let shmPath = configuration.GraceStatusFile + "-shm"

                [| walPath; shmPath |]
                |> Array.iter (fun sidecar ->
                    if File.Exists(sidecar) then
                        File.Delete(sidecar))

                File.Exists(walPath) |> should equal false
                File.Exists(shmPath) |> should equal false

                let dbBefore = snapshotFile configuration.GraceStatusFile

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true
                inspection.OpenError |> should equal None

                inspection.SchemaVersion |> should equal (Some LocalStateDb.SchemaVersion)

                inspection.IntegrityCheckRows |> should equal [| "ok" |]

                inspection.ObjectCacheReadable |> should equal (Some true)

                snapshotFile configuration.GraceStatusFile |> should equal dbBefore

                File.Exists(walPath) |> should equal false
                File.Exists(shmPath) |> should equal false
            })

    /// Verifies that read only inspection does not create missing parent or database.
    [<Test>]
    let ``read-only inspection does not create missing parent or database`` () =
        withTempDir (fun root _ ->
            task {
                let missingDbPath = Path.Combine(root, "missing-grace", Constants.GraceLocalStateDbFileName)

                let inspection = LocalStateDb.inspectReadOnly missingDbPath

                inspection.ParentDirectoryExists |> should equal false

                inspection.DbFileExists |> should equal false
                inspection.OpenedReadOnly |> should equal false

                Directory.Exists(Path.GetDirectoryName(missingDbPath)) |> should equal false

                File.Exists(missingDbPath) |> should equal false
            })

    /// Verifies that read only inspection preserves corrupt bytes sidecars and backups.
    [<Test>]
    let ``read-only inspection preserves corrupt bytes sidecars and backups`` () =
        withTempDir (fun _ configuration ->
            task {
                Directory.CreateDirectory(Path.GetDirectoryName(configuration.GraceStatusFile))
                |> ignore

                let corruptBytes = Encoding.UTF8.GetBytes("this is not a sqlite database")
                File.WriteAllBytes(configuration.GraceStatusFile, corruptBytes)

                let oldTime = DateTime.UtcNow.AddDays(-2.0)

                let sidecars =
                    [| "-journal"; "-wal"; "-shm" |]
                    |> Array.map (fun suffix -> configuration.GraceStatusFile + suffix)

                sidecars
                |> Array.iter (fun sidecar ->
                    File.WriteAllText(sidecar, $"sentinel-{Path.GetFileName(sidecar)}")
                    File.SetLastWriteTimeUtc(sidecar, oldTime))

                let dbBefore = snapshotFile configuration.GraceStatusFile
                let sidecarsBefore = sidecars |> Array.map snapshotFile

                let backupsBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal false
                inspection.OpenError.IsSome |> should equal true

                snapshotFile configuration.GraceStatusFile |> should equal dbBefore

                sidecars |> Array.map snapshotFile |> should equal sidecarsBefore

                let backupsAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                backupsAfter |> should equal backupsBefore
            })

    /// Verifies that read only inspection reports schema mismatch without corrupt backup.
    [<Test>]
    let ``read-only inspection reports schema mismatch without corrupt backup`` () =
        withTempDir (fun _ configuration ->
            task {
                seedSchemaVersionOnly configuration.GraceStatusFile "0"
                let dbBefore = snapshotFile configuration.GraceStatusFile

                let backupsBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.SchemaVersion |> should equal (Some "0")

                inspection.MissingRequiredTables |> should contain "status_meta"

                inspection.MissingRequiredIndexes
                |> should contain "ix_object_cache_files_path_hash"

                snapshotFile configuration.GraceStatusFile |> should equal dbBefore

                let backupsAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                backupsAfter |> should equal backupsBefore
            })

    /// Verifies that Watch journal diagnostics report stale schema without repairing or rotating the DB.
    [<Test>]
    let ``watch journal snapshot reports stale schema without mutating local state`` () =
        withTempDir (fun _ configuration ->
            task {
                seedSchemaVersionOnly configuration.GraceStatusFile "0"
                let dbBefore = snapshotFile configuration.GraceStatusFile

                let backupsBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                let operation = Func<Task>(fun () -> LocalStateDb.readWatchJournalSnapshot configuration.GraceStatusFile "all" None 10 :> Task)

                let! ex = Assert.ThrowsAsync<InvalidDataException>(operation)

                ex.Message |> should contain "healthy local state database"

                snapshotFile configuration.GraceStatusFile |> should equal dbBefore

                let backupsAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                backupsAfter |> should equal backupsBefore
            })

    /// Verifies that the Watch journal path filter ignores case beyond A to Z, and that the limit counts only matching rows.
    /// The database path is explicit, so this test never finds or saves a Grace configuration file.
    [<TestCase("ÉCOLE", 10, "2,1")>]
    [<TestCase("ÉCOLE", 1, "2")>]
    [<TestCase("ÉCOLE.TXT", 1, "1")>]
    [<TestCase("DOCS\\ÉCOLE.TXT", 1, "1")>]
    [<TestCase("привет", 1, "3")>]
    [<TestCase("SRC\\README", 1, "4")>]
    [<TestCase("ecole", 10, "5")>]
    [<TestCase("missing", 10, "")>]
    let ``watch journal path filter ignores non-English case before applying the limit`` (pathFilter: string, limit: int, expectedSequences: string) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-tests-{Guid.NewGuid()}")
            let dbPath = Path.Combine(root, Constants.GraceLocalStateDbFileName)
            Directory.CreateDirectory(root) |> ignore

            try
                do! LocalStateDb.ensureDbInitialized dbPath

                do
                    use connection = openRawConnection dbPath

                    [|
                        "docs/école.txt"
                        "docs/École-notes.txt"
                        "docs/ПРИВЕТ.txt"
                        "src/ReadMe.md"
                        "docs/ecole.md"
                    |]
                    |> Array.iteri (fun index relativePath ->
                        executeNonQuery
                            connection
                            $"INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path) VALUES ({index + 1}, {index + 1}, 'Change', 'File', '{relativePath}');")

                SqliteConnection.ClearAllPools()
                let dbBefore = snapshotFile dbPath

                let! snapshot = LocalStateDb.readWatchJournalSnapshot dbPath "all" (Some pathFilter) limit

                snapshot.Rows
                |> Array.map (fun row -> string row.Sequence)
                |> String.concat ","
                |> should equal expectedSequences

                snapshotFile dbPath |> should equal dbBefore
            finally
                SqliteConnection.ClearAllPools()
                Directory.Delete(root, true)
        }

    /// Verifies that read only inspection reports foreign key inconsistency without repair.
    [<Test>]
    let ``read-only inspection reports foreign-key inconsistency without repair`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                executeNonQuery connection "PRAGMA foreign_keys = OFF;"

                executeNonQuery
                    connection
                    "INSERT INTO object_cache_directory_files (directory_version_id, relative_path, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks) VALUES ('00000000-0000-0000-0000-000000000111', 'orphan.txt', 'hash', '', 0, 1, 0, 0, 0);"

                let inspection = LocalStateDb.inspectReadOnly configuration.GraceStatusFile

                inspection.OpenedReadOnly |> should equal true

                inspection.ForeignKeyViolations.Length |> should be (greaterThan 0)

                let orphanCount = executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directory_files WHERE relative_path = 'orphan.txt';"
                orphanCount |> should equal 1
            })

    /// Verifies that ensure db initialized creates expected tables and indexes.
    [<Test>]
    let ``ensureDbInitialized creates expected tables and indexes`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                use cmd = connection.CreateCommand()
                cmd.CommandText <- "SELECT type, name FROM sqlite_master WHERE type IN ('table', 'index');"
                use reader = cmd.ExecuteReader()

                let objects = HashSet<string>(StringComparer.OrdinalIgnoreCase)

                while reader.Read() do
                    let objectType = reader.GetString(0)
                    let name = reader.GetString(1)
                    objects.Add($"{objectType}:{name}") |> ignore

                let expected =
                    [|
                        "table:meta"
                        "table:status_meta"
                        "table:status_directories"
                        "index:ix_status_directories_directory_version_id"
                        "table:status_files"
                        "index:ix_status_files_directory_path"
                        "index:ix_status_files_directory_version_id"
                        "index:ix_status_files_sha256"
                        "table:object_cache_directories"
                        "index:ix_object_cache_directories_relative_path"
                        "table:object_cache_directory_children"
                        "index:ix_object_cache_children_parent"
                        "table:object_cache_directory_files"
                        "index:ix_object_cache_files_path_hash"
                        "table:watch_journal"
                    |]

                expected |> Array.iter (fun name -> objects.Contains(name) |> should equal true)
            })

    /// Verifies that ensure db initialized is idempotent and preserves created at.
    [<Test>]
    let ``ensureDbInitialized is idempotent and preserves created_at`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection1 = openRawConnection configuration.GraceStatusFile
                let createdAt1 = executeScalarInt64 connection1 "SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'created_at_unix_ticks';"
                let statusMetaCount1 = executeScalarInt connection1 "SELECT COUNT(*) FROM status_meta;"
                let appliedThrough1 = executeScalarString connection1 "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                statusMetaCount1 |> should equal 1
                appliedThrough1 |> should equal "0"

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection2 = openRawConnection configuration.GraceStatusFile
                let createdAt2 = executeScalarInt64 connection2 "SELECT CAST(value AS INTEGER) FROM meta WHERE key = 'created_at_unix_ticks';"
                createdAt2 |> should equal createdAt1

                let statusMetaCount2 = executeScalarInt connection2 "SELECT COUNT(*) FROM status_meta;"
                let appliedThrough2 = executeScalarString connection2 "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"
                statusMetaCount2 |> should equal 1
                appliedThrough2 |> should equal "0"
            })

    /// Verifies that process-local initialization cannot hide a genuinely deleted SQLite database.
    [<Test>]
    let ``ensureDbInitialized recreates a database deleted after initialization`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()

                [|
                    configuration.GraceStatusFile
                    configuration.GraceStatusFile + "-wal"
                    configuration.GraceStatusFile + "-shm"
                    configuration.GraceStatusFile + "-journal"
                |]
                |> Array.iter (fun path ->
                    if File.Exists(path) then
                        File.Delete(path))

                Assert.That(File.Exists(configuration.GraceStatusFile), Is.False)
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"
                |> should equal 1

                executeScalarInt connection "SELECT COUNT(*) FROM remote_reference_boundaries;"
                |> should equal 0
            })

    /// Verifies that ensure db initialized recreates legacy schema v2 database without blake3 columns.
    [<Test>]
    let ``ensureDbInitialized recreates legacy schema v2 database without blake3 columns`` () =
        withTempDir (fun _ configuration ->
            task {
                Directory.CreateDirectory(Path.GetDirectoryName(configuration.GraceStatusFile))
                |> ignore

                let rootId = Guid.NewGuid()
                let rootHash = "custom-root-hash"
                let ticks = 1234567890L

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_meta (id INTEGER PRIMARY KEY CHECK (id = 1), root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, last_successful_file_upload_unix_ticks INTEGER NOT NULL, last_successful_directory_version_upload_unix_ticks INTEGER NOT NULL);"

                    executeNonQuery connection "INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '2');"

                    executeNonQuery
                        connection
                        $"INSERT OR REPLACE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, '{rootId}', '{rootHash}', {ticks}, {ticks});"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection2 = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection2 "SELECT value FROM meta WHERE key = 'schema_version';"
                let readRootId = executeScalarString connection2 "SELECT root_directory_version_id FROM status_meta WHERE id = 1;"
                let readRootHash = executeScalarString connection2 "SELECT root_directory_sha256_hash FROM status_meta WHERE id = 1;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                readRootId |> should not' (equal (rootId.ToString()))

                readRootHash |> should not' (equal rootHash)

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that ensure db initialized preserves existing current schema status meta row.
    [<Test>]
    let ``ensureDbInitialized preserves existing current schema status_meta row`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let rootHash = "custom-root-hash"
                let ticks = 1234567890L

                let rootBlake3Hash = "custom-root-blake3"
                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId rootHash rootBlake3Hash ticks

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let readRootId = executeScalarString connection "SELECT root_directory_version_id FROM status_meta WHERE id = 1;"
                let readRootHash = executeScalarString connection "SELECT root_directory_sha256_hash FROM status_meta WHERE id = 1;"
                let readRootBlake3Hash = executeScalarString connection "SELECT root_directory_blake3_hash FROM status_meta WHERE id = 1;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                readRootId |> should equal (rootId.ToString())
                readRootHash |> should equal rootHash
                readRootBlake3Hash |> should equal rootBlake3Hash

                let blake3Columns = executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('status_files') WHERE name = 'blake3_hash';"

                let rootBlake3Columns =
                    executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('status_meta') WHERE name = 'root_directory_blake3_hash';"

                blake3Columns |> should equal 1
                rootBlake3Columns |> should equal 1

                let replacementStatus = createTestStatus (Guid.NewGuid()) "replacement-root-hash" (ticks + 1L)

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile replacementStatus

                let updatedRootHash = executeScalarString connection "SELECT root_directory_sha256_hash FROM status_meta WHERE id = 1;"

                updatedRootHash |> should equal "replacement-root-hash"

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal corruptBefore
            })

    /// Verifies that ensure db initialized recreates current schema databases with append-incompatible journal columns.
    [<Test>]
    let ``ensureDbInitialized recreates schema v6 database with hidden required watch journal column`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let rootHash = "required-journal-column-root-hash"
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId rootHash "root-blake3" ticks

                do
                    use seedConnection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery seedConnection "ALTER TABLE watch_journal RENAME TO watch_journal_valid;"

                    executeNonQuery
                        seedConnection
                        "CREATE TABLE watch_journal (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, difference_type TEXT NOT NULL, entry_type TEXT NOT NULL, relative_path TEXT NOT NULL, hidden_required TEXT NOT NULL);"

                    executeNonQuery
                        seedConnection
                        "INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path, hidden_required) SELECT sequence, created_at_unix_ticks, difference_type, entry_type, relative_path, 'seeded' FROM watch_journal_valid;"

                    executeNonQuery seedConnection "DROP TABLE watch_journal_valid;"

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                let hiddenRequiredColumns =
                    executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('watch_journal') WHERE name = 'hidden_required';"

                let journalColumns = executeScalarInt connection "SELECT COUNT(*) FROM pragma_table_info('watch_journal');"

                let appliedThrough = executeScalarString connection "SELECT value FROM meta WHERE key = 'AppliedThroughSequence';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                hiddenRequiredColumns |> should equal 0
                journalColumns |> should equal 15
                appliedThrough |> should equal "0"

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that ensure db initialized recreates current schema database with empty status blake3 rows.
    [<Test>]
    let ``ensureDbInitialized recreates current schema database with empty status blake3 rows`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let rootHash = "partial-empty-blake3-root-hash"
                let ticks = 1234567890L

                seedCurrentSchemaWithStatusMeta configuration.GraceStatusFile rootId rootHash "root-blake3" ticks

                use seedConnection = openRawConnection configuration.GraceStatusFile

                executeNonQuery
                    seedConnection
                    "INSERT OR REPLACE INTO status_directories (relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ('.', '', '00000000-0000-0000-0000-000000000001', 'root-sha', '', 0, 0, 0);"

                seedConnection.Dispose()

                let corruptBefore = getCorruptBackups configuration.GraceStatusFile |> Array.length

                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"
                let statusDirectoryCount = executeScalarInt connection "SELECT COUNT(*) FROM status_directories;"
                let statusMetaCount = executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                statusDirectoryCount |> should equal 0
                statusMetaCount |> should equal 1

                let corruptAfter = getCorruptBackups configuration.GraceStatusFile |> Array.length

                corruptAfter |> should equal (corruptBefore + 1)
            })

    /// Verifies that journal mode is wal after initialization.
    [<Test>]
    let ``journal mode is WAL after initialization`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                let journalMode = executeScalarString connection "PRAGMA journal_mode;"

                journalMode.ToLowerInvariant() |> should equal "wal"
            })

    /// Verifies that non busy sqlite failures are not retried.
    [<Test>]
    let ``non-busy sqlite failures are not retried`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeNonQuery connection "CREATE TRIGGER abort_status_meta BEFORE INSERT ON status_meta BEGIN SELECT RAISE(ABORT,'boom'); END;"

                let stopwatch = Stopwatch.StartNew()

                let rootId = Guid.NewGuid()
                let rootHash = "root-hash"
                let ticks = getCurrentInstant().ToUnixTimeTicks()
                let status = createTestStatus rootId rootHash ticks

                let operation =
                    Func<Task>(fun () -> task { do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile status Seq.empty Seq.empty } :> Task)

                let! _ = Assert.ThrowsAsync<SqliteException>(operation)

                stopwatch.Stop()

                stopwatch.ElapsedMilliseconds |> should be (lessThan 1500L)
            })

    /// Verifies that each committed status transaction returns and persists one monotonic local-status revision.
    [<Test>]
    let ``status transactions advance and return committed local-status revision`` () =
        withTempDir (fun _ configuration ->
            task {
                let! initialRevision = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile
                initialRevision |> should equal 0L

                let status = createTestStatus (Guid.NewGuid()) "revision-root" 100L

                let! replacementRevision = LocalStateDb.replaceStatusSnapshotWithRevision configuration.GraceStatusFile status
                replacementRevision |> should equal 1L

                let! incrementalRevision = LocalStateDb.applyStatusIncrementalWithRevision configuration.GraceStatusFile status Seq.empty Seq.empty

                incrementalRevision |> should equal 2L

                let! durableRevision = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                durableRevision |> should equal incrementalRevision
            })

    /// Verifies malformed local-status revision metadata is rejected instead of becoming an incremental baseline.
    [<Test>]
    let ``local-status revision reader rejects malformed durable evidence`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeNonQuery connection $"UPDATE meta SET value = 'invalid' WHERE key = '{LocalStateDb.LocalStatusRevisionMetaKey}';"

                let operation = Func<Task>(fun () -> LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile :> Task)

                do! Assert.ThrowsAsync<InvalidDataException>(operation) :> Task
            })

    /// Verifies that replace status snapshot is atomic (rollback on failure).
    [<Test>]
    let ``replaceStatusSnapshot is atomic (rollback on failure)`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(111L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()

                let rootDirectory = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-dir-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDirectory) |> ignore

                let statusA =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDirectory.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusA
                let! revisionBeforeFailure = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeNonQuery connection "CREATE TRIGGER abort_status_files BEFORE INSERT ON status_files BEGIN SELECT RAISE(ABORT,'boom'); END;"

                let rootFile = createFileVersion "root.txt" "root-file-hash-NEW" false 1L now lastWrite

                let rootDirectoryB =
                    createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-dir-hash-NEW" [||] [| rootFile |] rootFile.Size lastWrite

                let indexB = GraceIndex()
                indexB.TryAdd(rootId, rootDirectoryB) |> ignore

                let statusB =
                    { statusA with
                        Index = indexB
                        RootDirectorySha256Hash = rootDirectoryB.Sha256Hash
                        LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(999L)
                    }

                let operation = Func<Task>(fun () -> task { do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusB } :> Task)

                let! _ = Assert.ThrowsAsync<SqliteException>(operation)

                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                readBack.RootDirectorySha256Hash |> should equal statusA.RootDirectorySha256Hash

                readBack.LastSuccessfulFileUpload
                |> should equal statusA.LastSuccessfulFileUpload

                readBack.Index.Count |> should equal 1

                let! revisionAfterFailure = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                revisionAfterFailure |> should equal revisionBeforeFailure
            })

    /// Verifies a pending Working Directory Update completion durably joins the exact status and object-cache facts.
    [<Test>]
    let ``working directory update completion atomically persists matching local facts across sqlite restart`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "a")
                let blake3Hash = Blake3Hash(String.replicate 64 "b")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 123L
                let target, operation, completionDetails = completionTargetAndOperation configuration rootId sha256Hash blake3Hash

                let! revision =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        completionDetails
                        target
                        operation

                revision |> should equal 1L

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"
                |> should equal 1

                executeScalarIntWithTextParameter
                    connection
                    "SELECT COUNT(*) FROM status_directories WHERE directory_version_id = $root_id;"
                    "$root_id"
                    (rootId.ToString())
                |> should equal 1

                executeScalarIntWithTextParameter
                    connection
                    "SELECT COUNT(*) FROM object_cache_directories WHERE directory_version_id = $root_id;"
                    "$root_id"
                    (rootId.ToString())
                |> should equal 1

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions WHERE finalization_state = 'Pending';"
                |> should equal 1

                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation

                completion
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending)
            })

    /// Builds a complete two-level status from the supplied DirectoryVersions.
    let private switchStatus configuration hash ticks (children: LocalDirectoryVersion array) =
        let status, root = completionStatus configuration (Guid.NewGuid()) (String.replicate 64 hash) (String.replicate 64 "b") ticks

        for child in children do
            root.Directories.Add(child.DirectoryVersionId)

            status.Index.TryAdd(child.DirectoryVersionId, child) |> should equal true

        status

    /// Uses the ordinary status replacement and independent cache writer as the expected result.
    let private writeFullSnapshot dbPath (status: GraceStatus) =
        task {
            do! LocalStateDb.replaceStatusSnapshot dbPath status
            do! LocalStateDb.upsertObjectCache dbPath status.Index.Values
        }

    /// Compares every persisted column, including times, file ownership and cache rows retained from older versions.
    let private assertSwitchSnapshot (dbPath: string) (expectedPath: string) =
        SqliteConnection.ClearAllPools()
        use connection = new SqliteConnection($"Data Source={dbPath};Pooling=False")
        connection.Open()
        use attach = connection.CreateCommand()
        attach.CommandText <- "ATTACH DATABASE $expected AS expected;"

        attach.Parameters.AddWithValue("$expected", expectedPath) |> ignore

        attach.ExecuteNonQuery() |> ignore

        for table in
            [
                "status_meta"
                "status_directories"
                "status_files"
                "object_cache_directories"
                "object_cache_directory_children"
                "object_cache_directory_files"
            ] do
            for left, right in [ "main", "expected"; "expected", "main" ] do
                let extra = executeScalarInt connection $"SELECT COUNT(*) FROM (SELECT * FROM {left}.{table} EXCEPT SELECT * FROM {right}.{table});"
                Assert.That(extra, Is.Zero, $"{left}.{table} contains rows missing from {right}.{table}")

        executeScalarInt connection "SELECT COUNT(*) FROM pragma_foreign_key_check;"
        |> should equal 0

    /// Retry a failed completion and reopen SQLite between observations.
    [<Test>]
    let ``filtered Switch source commits with status and expires on replacement`` () =
        withTempDir (fun root configuration ->
            task {
                let db = Path.Combine(root, "source.db")
                let old = switchStatus configuration "a" 1L [||]
                let original = switchStatus configuration "b" 2L [||]
                let selected = switchStatus configuration "c" 3L [||]

                let target, operation, details =
                    completionTargetAndOperation configuration selected.RootDirectoryId selected.RootDirectorySha256Hash selected.RootDirectoryBlake3Hash

                let reference =
                    match details with
                    | LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(_, id) -> id
                    | _ -> failwith "Expected Reference"

                do! LocalStateDb.replaceStatusSnapshot db old

                let commit hook =
                    task {
                        use _scope = LocalStateDb.beginSwitchSource reference original selected

                        return!
                            LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit db selected selected.Index.Values details target operation hook
                    }

                try
                    let! _ = commit (fun () -> invalidOp "interrupted")
                    Assert.Fail("Expected rollback")
                with :? InvalidOperationException as ex ->
                    Assert.That(ex.Message, Is.EqualTo "interrupted")

                let! before = LocalStateDb.readStatusMeta db
                Assert.That(before.RootDirectoryId, Is.EqualTo old.RootDirectoryId)
                Assert.That(LocalStateDb.readSwitchSource db selected.RootDirectoryId, Is.EqualTo None)
                let! _ = commit ignore
                let! after = LocalStateDb.readStatusMeta db
                Assert.That(after.RootDirectoryId, Is.EqualTo selected.RootDirectoryId)
                let expected = Some(reference, original.RootDirectoryId, original.RootDirectorySha256Hash, original.RootDirectoryBlake3Hash)
                Assert.That(LocalStateDb.readSwitchSource db selected.RootDirectoryId, Is.EqualTo expected)
                do! LocalStateDb.replaceStatusSnapshot db old
                Assert.That(LocalStateDb.readSwitchSource db old.RootDirectoryId, Is.EqualTo None)
                Assert.That(LocalStateDb.readSwitchSource db selected.RootDirectoryId, Is.EqualTo None)
            })

    /// Stop the child without disposing SQLite connections or running the exception rollback path.
    let internal interruptSwitch repositoryId branchId previousId referenceId beforeCommit =
        task {
            let! result = LocalStateDb.readStatusSnapshotReadOnly (Path.GetFullPath("selected.db")) (Guid.NewGuid()) (Guid.NewGuid()) repositoryId
            let selected = result |> Result.defaultWith (fun error -> failwithf "%A" error)
            let root = selected.Index[selected.RootDirectoryId]

            let target =
                WorkingDirectoryUpdate.Target.create root.RepositoryId branchId root.DirectoryVersionId root.Sha256Hash root.Blake3Hash
                |> requiredWorkingDirectoryUpdate

            let operation =
                WorkingDirectoryUpdate.Operation.branchSwitch previousId referenceId target
                |> requiredWorkingDirectoryUpdate

            let details = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousId, referenceId)

            /// Exit only after SQLite has staged both the status and completion.
            let stop () =
                if beforeCommit then
                    Environment.Exit(41)

            let! _ =
                LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit
                    (Path.GetFullPath("switch.db"))
                    selected
                    selected.Index.Values
                    details
                    target
                    operation
                    stop

            Environment.Exit(42)
        }

    /// A fresh reader must see the entire old or new tree and the matching completion after process loss.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``Branch switch survives writer exit on either side of commit`` (beforeCommit: bool) =
        withTempDir (fun root configuration ->
            task {
                let dbPath = Path.Combine(root, "switch.db")
                let expectedPath = Path.Combine(root, "expected.db")
                let before = switchStatus configuration "a" 1L [||]
                let time = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let file = createFileVersion "src/a" "sha" false 1L (Instant.FromUnixTimeTicks(77L)) time
                let child = createDirectoryVersion configuration (Guid.NewGuid()) "src" "child" [||] [| file |] 1L time
                let selected = switchStatus configuration "c" 2L [| child |]
                do! writeFullSnapshot dbPath before
                do! writeFullSnapshot expectedPath before
                do! writeFullSnapshot (Path.Combine(root, "selected.db")) selected

                if not beforeCommit then
                    do! writeFullSnapshot expectedPath selected

                SqliteConnection.ClearAllPools()

                let previousId, referenceId = Guid.NewGuid(), Guid.NewGuid()
                let start = ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true)

                for arg in
                    [
                        typeof<WorkerCommand>.Assembly.Location
                        "interrupt-switch"
                        string configuration.RepositoryId
                        string configuration.BranchId
                        string previousId
                        string referenceId
                        string beforeCommit
                    ] do
                    start.ArgumentList.Add(arg)

                use writer = Process.Start(start)

                if not (writer.WaitForExit(60000)) then
                    writer.Kill()
                    writer.WaitForExit()
                    failwith "Switch writer timed out."

                writer.ExitCode |> should equal (if beforeCommit then 41 else 42)
                let! actual = LocalStateDb.readStatusSnapshot dbPath

                actual.RootDirectoryId
                |> should equal (if beforeCommit then before.RootDirectoryId else selected.RootDirectoryId)

                assertSwitchSnapshot dbPath expectedPath
                let! revision = LocalStateDb.readLocalStatusRevision dbPath
                revision |> should equal (if beforeCommit then 1L else 2L)

                let target =
                    WorkingDirectoryUpdate.Target.create
                        configuration.RepositoryId
                        configuration.BranchId
                        selected.RootDirectoryId
                        selected.RootDirectorySha256Hash
                        selected.RootDirectoryBlake3Hash
                    |> requiredWorkingDirectoryUpdate

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitch previousId referenceId target
                    |> requiredWorkingDirectoryUpdate

                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation

                completion
                |> should
                    equal
                    (if beforeCommit then
                         None
                     else
                         Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending)

                let! pending = LocalStateDb.readPendingWorkingDirectoryUpdateFinalization dbPath

                match beforeCommit, pending with
                | true, None -> ()
                | false, Some(LocalStateDb.PendingBranchFinalization(savedTarget, savedOperation, previous, selection)) ->
                    WorkingDirectoryUpdate.Target.canonical savedTarget
                    |> should equal (WorkingDirectoryUpdate.Target.canonical target)

                    WorkingDirectoryUpdate.Operation.value savedOperation
                    |> should equal (WorkingDirectoryUpdate.Operation.value operation)

                    previous |> should equal previousId

                    selection
                    |> should equal (WorkingDirectoryUpdate.BranchSelection.Reference referenceId)
                | _ -> failwith "The pending Branch finalization did not match the committed switch."
            })

    /// A Branch switch must copy or clear a confirmed reference even when the file and its parent keep the same hashes and IDs.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``Branch switch matches a full rewrite when only the saved content reference changes`` (saveReference: bool) =
        withTempDir (fun root configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                let expectedPath = Path.Combine(root, "full.db")
                let id = Guid.NewGuid()
                let sha = String.replicate 64 "a"
                let blake = String.replicate 64 "b"
                let status, directory = completionStatus configuration id sha blake 1L
                let file = createFileVersion "a" "sha" false 1L (getCurrentInstant ()) directory.LastWriteTimeUtc
                directory.Files.Add(file)
                let confirmed = Grace.CLI.Services.confirmedLocalDirectoryVersion directory.ToDirectoryVersion directory.LastWriteTimeUtc
                let reference = confirmed.Files[0].SavedContentReference.Value
                let saved = { file with SavedContentReference = Some reference }
                directory.Files[0] <- if saveReference then file else saved
                do! writeFullSnapshot dbPath status
                do! writeFullSnapshot expectedPath status

                directory.Files[0] <- if saveReference then saved else file
                do! writeFullSnapshot expectedPath status
                let target, operation, details = completionTargetAndOperation configuration id sha blake
                let! _ = LocalStateDb.commitWorkingDirectoryUpdateCompletion dbPath status status.Index.Values details target operation

                let! actual = LocalStateDb.readStatusSnapshot dbPath

                actual.Index[id].Files[0].SavedContentReference
                |> should equal directory.Files[0].SavedContentReference

                assertSwitchSnapshot dbPath expectedPath
            })

    /// A switch can select different DirectoryVersion IDs with identical hashes. Replay must also retain their creation times.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``Branch switch replay preserves DirectoryVersion identity and creation ticks`` (readOnly: bool) =
        withTempDir (fun root configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                let replayPath = Path.Combine(root, "replay.db")
                let time = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                /// Build two versions of the same tree with distinct IDs.
                let makeStatus () =
                    let file = createFileVersion "src/a" "sha" false 1L (Instant.FromUnixTimeTicks(77L)) time
                    let child = createDirectoryVersion configuration (Guid.NewGuid()) "src" "child" [||] [| file |] 1L time
                    let status = switchStatus configuration "a" 1L [| child |]
                    status.Index[status.RootDirectoryId].CreatedAt <- Instant.FromUnixTimeTicks(123456789L)
                    child.CreatedAt <- Instant.FromUnixTimeTicks(987654321L)
                    status, child.DirectoryVersionId

                let before, _ = makeStatus ()
                let selected, childId = makeStatus ()
                do! writeFullSnapshot dbPath before
                do! writeFullSnapshot replayPath before

                let target, operation, details =
                    completionTargetAndOperation configuration selected.RootDirectoryId selected.RootDirectorySha256Hash selected.RootDirectoryBlake3Hash

                let! _ = LocalStateDb.commitWorkingDirectoryUpdateCompletion dbPath selected selected.Index.Values details target operation

                let! actual =
                    task {
                        if readOnly then
                            let! result =
                                LocalStateDb.readStatusSnapshotReadOnly dbPath configuration.OwnerId configuration.OrganizationId configuration.RepositoryId

                            return result |> Result.defaultWith (fun error -> failwithf "%A" error)
                        else
                            return! LocalStateDb.readStatusSnapshot dbPath
                    }

                actual.RootDirectoryId |> should equal selected.RootDirectoryId
                let rootVersion = actual.Index[selected.RootDirectoryId]
                rootVersion.DirectoryVersionId |> should equal selected.RootDirectoryId
                rootVersion.Directories |> Seq.exactlyOne |> should equal childId
                actual.Index[childId].DirectoryVersionId |> should equal childId
                rootVersion.CreatedAt.ToUnixTimeTicks() |> should equal 123456789L
                actual.Index[childId].CreatedAt.ToUnixTimeTicks() |> should equal 987654321L
                do! writeFullSnapshot replayPath actual
                assertSwitchSnapshot dbPath replayPath
            })

    /// Counts writes for the 99 retained DirectoryVersions and their 9,900 files separately from the changed subtree.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``Branch switch with one changed file among 10000 counts writes for retained paths`` (refreshTimes: bool) =
        withTempDir (fun root configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                let expectedPath = Path.Combine(root, "full.db")
                let time = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let created = Instant.FromUnixTimeTicks(123L)

                /// Each DirectoryVersion owns 100 files, so changing its ID affects all 100 foreign keys.
                let makeChild i changed =
                    let path = $"group-{i}"

                    let files =
                        Array.init 100 (fun j ->
                            let hash = if changed && j = 0 then "edited" else "original"
                            createFileVersion $"{path}/{j}.txt" hash false 1L created time)

                    createDirectoryVersion configuration (Guid.NewGuid()) path (if changed then "changed" else "old") [||] files 100L time

                // Switch projects the same server versions again. Verification restores file write times only.
                let sources = Array.init 100 (fun i -> (makeChild i false).ToDirectoryVersion)
                let verifiedTimes = Dictionary<RelativePath, DateTime>()

                /// Fix both local timestamps so the result is independent of clock resolution.
                let project timestamp createdAt (source: DirectoryVersion) =
                    let local = Grace.CLI.Services.confirmedLocalDirectoryVersion source timestamp
                    local.CreatedAt <- createdAt

                    for file in local.Files do
                        verifiedTimes[file.RelativePath] <- time

                    local

                let children = sources |> Array.map (project time created)
                let before = switchStatus configuration "a" 1L children
                Grace.CLI.Services.recordVerifiedWriteTimes verifiedTimes before

                let nextTime = time.AddSeconds(1.0)
                let nextCreated = created + Duration.FromSeconds(1L)
                let edited = (makeChild 0 true).ToDirectoryVersion

                let selected =
                    sources
                    |> Array.mapi (fun i source ->
                        if i = 0 then project nextTime nextCreated edited
                        elif refreshTimes then project nextTime nextCreated source
                        else project time created source)

                let after = switchStatus configuration "c" 2L selected
                verifiedTimes[edited.Files[0].RelativePath] <- nextTime
                Grace.CLI.Services.recordVerifiedWriteTimes verifiedTimes after
                do! writeFullSnapshot dbPath before
                do! writeFullSnapshot expectedPath before
                use baseline = openRawConnection expectedPath
                executeScalarInt baseline "PRAGMA wal_checkpoint(TRUNCATE);" |> should equal 0
                do! LocalStateDb.replaceStatusSnapshot expectedPath after
                let statusBytes = FileInfo(expectedPath + "-wal").Length
                executeScalarInt baseline "PRAGMA wal_checkpoint(TRUNCATE);" |> should equal 0
                do! LocalStateDb.upsertObjectCache expectedPath after.Index.Values
                let fullBytes = statusBytes + FileInfo(expectedPath + "-wal").Length
                baseline.Close()

                use observer = openRawConnection dbPath
                executeNonQuery observer "CREATE TABLE retained_writes (source TEXT, action TEXT, path TEXT);"

                for table, filter in
                    [
                        "status_directories", "NOT IN ('.', 'group-0')"
                        "object_cache_directories", "NOT IN ('.', 'group-0')"
                        "status_files", "NOT GLOB 'group-0/*'"
                        "object_cache_directory_files", "NOT GLOB 'group-0/*'"
                    ] do
                    for action, row in [ "DELETE", "OLD"; "INSERT", "NEW"; "UPDATE", "NEW" ] do
                        executeNonQuery
                            observer
                            $"CREATE TRIGGER count_{table}_{action} AFTER {action} ON {table} WHEN {row}.relative_path {filter} BEGIN INSERT INTO retained_writes VALUES ('{table}', '{action}', {row}.relative_path); END;"

                let target =
                    WorkingDirectoryUpdate.Target.create
                        configuration.RepositoryId
                        configuration.BranchId
                        after.RootDirectoryId
                        after.RootDirectorySha256Hash
                        after.RootDirectoryBlake3Hash
                    |> requiredWorkingDirectoryUpdate

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitchWithSelection
                        configuration.BranchId
                        WorkingDirectoryUpdate.BranchSelection.DirectoryVersion
                        target
                    |> requiredWorkingDirectoryUpdate

                let details = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchDirectoryVersionFinalization configuration.BranchId
                // Start with an empty WAL and keep the observer open so SQLite cannot remove it on last close.
                executeScalarInt observer "PRAGMA wal_checkpoint(TRUNCATE);" |> should equal 0
                let! revision = LocalStateDb.commitWorkingDirectoryUpdateCompletion dbPath after after.Index.Values details target operation
                let bytes = FileInfo(dbPath + "-wal").Length
                TestContext.Out.WriteLine($"WAL bytes for full rewrite {fullBytes}, Branch switch {bytes}")
                // Each WAL frame can cost at most one more page when SQLite checkpoints the database.
                Assert.That(bytes * 2L, Is.InRange(1L, 1048576L))
                Assert.That(bytes, Is.LessThan(fullBytes))

                // Status compares all columns. The cache currently upserts every DirectoryVersion unconditionally.
                let statusUpdates = if refreshTimes then 99 else 0

                for table, expected in [ "status_directories", statusUpdates; "object_cache_directories", 99 ] do
                    executeScalarInt observer $"SELECT COUNT(DISTINCT path) FROM retained_writes WHERE source = '{table}' AND action = 'UPDATE';"
                    |> should equal expected

                executeScalarInt observer "SELECT COUNT(*) FROM retained_writes WHERE source IN ('status_files', 'object_cache_directory_files');"
                |> should equal 0

                executeScalarInt observer "SELECT COUNT(*) FROM retained_writes;"
                |> should equal (statusUpdates + 99)

                observer.Close()
                assertSwitchSnapshot dbPath expectedPath
                revision |> should equal 2L
                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation

                completion
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)
            })

    /// Exercises Reference switch rollback and retry with renamed paths, deleted rows and metadata-only edits.
    [<Test>]
    let ``Branch switch preserves the previous snapshot on rollback then commits exactly the full rewrite on retry`` () =
        withTempDir (fun root configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                let expectedPath = Path.Combine(root, "full.db")
                let time = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let created = Instant.FromUnixTimeTicks(123L)

                /// Each name is relative to its parent so case-only renames exercise SQLite's exact path keys.
                let child id path names =
                    let files =
                        names
                        |> Array.map (fun name -> createFileVersion $"{path}/{name}" "same" false 1L created time)

                    createDirectoryVersion configuration id path "child" [||] files (int64 files.Length) time

                let retainedId = Guid.NewGuid()
                // The old snapshot includes a stale file under an ID the switch keeps.
                let retained = child retainedId "src-old" [| "stamp"; "keep"; "stale" |]
                let refreshed = child retainedId "src-old" [| "stamp"; "keep" |]
                refreshed.LastWriteTimeUtc <- time.AddTicks(2L)
                refreshed.Files[0] <- { refreshed.Files[0] with LastWriteTimeUtc = time.AddTicks(1L); UploadedToObjectStorage = false }

                let before =
                    switchStatus
                        configuration
                        "a"
                        1L
                        [|
                            retained
                            child (Guid.NewGuid()) "src" [| "remove" |]
                            child (Guid.NewGuid()) "Old" [| "name" |]
                            child (Guid.NewGuid()) "edit" [| "old"; "delete"; "change" |]
                        |]

                let edited = child (Guid.NewGuid()) "edit" [| "new"; "add"; "change" |]
                edited.Files[2] <- { edited.Files[2] with Blake3Hash = "different"; IsBinary = true }

                let after =
                    switchStatus
                        configuration
                        "d"
                        2L
                        [|
                            refreshed
                            child (Guid.NewGuid()) "old" [| "name" |]
                            child (Guid.NewGuid()) "added" [||]
                            edited
                        |]

                // The cache can receive a separate copy with a different write time from the verified status.
                let cacheCopy = child edited.DirectoryVersionId "edit" [||]
                cacheCopy.Files <- List<LocalFileVersion>(edited.Files)
                cacheCopy.Files[0] <- { edited.Files[0] with LastWriteTimeUtc = time.AddSeconds(1.0) }

                let metadata =
                    after.Index.Values
                    |> Seq.map (fun d -> if d.DirectoryVersionId = edited.DirectoryVersionId then cacheCopy else d)

                do! writeFullSnapshot dbPath before
                do! writeFullSnapshot expectedPath before
                use observer = openRawConnection dbPath
                executeNonQuery observer "CREATE TABLE sibling_writes (action TEXT);"

                for action, row in [ "DELETE", "OLD"; "INSERT", "NEW"; "UPDATE", "NEW" ] do
                    executeNonQuery
                        observer
                        $"CREATE TRIGGER guard_{action} AFTER {action} ON status_files WHEN {row}.relative_path = 'src-old/keep' BEGIN INSERT INTO sibling_writes VALUES ('{action}'); END;"

                observer.Close()

                let target, operation, details =
                    completionTargetAndOperation configuration after.RootDirectoryId after.RootDirectorySha256Hash after.RootDirectoryBlake3Hash

                let failingCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit dbPath after metadata details target operation (fun () ->
                            invalidOp "stop before commit")
                        :> Task)

                let! failure = Assert.ThrowsAsync<InvalidOperationException>(failingCommit)

                failure.Message |> should equal "stop before commit"

                assertSwitchSnapshot dbPath expectedPath
                let! oldRevision = LocalStateDb.readLocalStatusRevision dbPath
                oldRevision |> should equal 1L
                let! absent = LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation
                absent |> should equal None

                do! LocalStateDb.replaceStatusSnapshot expectedPath after
                do! LocalStateDb.upsertObjectCache expectedPath metadata
                let! revision = LocalStateDb.commitWorkingDirectoryUpdateCompletion dbPath after metadata details target operation
                assertSwitchSnapshot dbPath expectedPath
                revision |> should equal 2L
                let! pending = LocalStateDb.readWorkingDirectoryUpdateCompletion dbPath target operation

                pending
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending)

                use reopened = openRawConnection dbPath

                executeScalarInt reopened "SELECT COUNT(*) FROM sibling_writes;"
                |> should equal 0
            })

    /// Verifies restart reconstructs exact Branch and Watch finalizers and rejects altered persisted facts.
    [<Test>]
    let ``working directory update pending finalization reconstructs typed Branch and Watch facts after restart`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "c")
                let blake3Hash = Blake3Hash(String.replicate 64 "d")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 223L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let previousBranchId = configuration.BranchId
                let selectedReferenceId = Guid.NewGuid()

                let branchOperation =
                    WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
                    |> requiredWorkingDirectoryUpdate

                let branchCompletionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId)

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        branchCompletionDetails
                        target
                        branchOperation

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let! branchPending = LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile

                match branchPending with
                | Some(LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingBranchFinalization(persistedTarget,
                                                                                                        persistedOperation,
                                                                                                        persistedPreviousBranchId,
                                                                                                        persistedSelection)) ->
                    WorkingDirectoryUpdate.Target.canonical persistedTarget
                    |> should equal (WorkingDirectoryUpdate.Target.canonical target)

                    WorkingDirectoryUpdate.Operation.value persistedOperation
                    |> should equal (WorkingDirectoryUpdate.Operation.value branchOperation)

                    persistedPreviousBranchId |> should equal previousBranchId

                    persistedSelection
                    |> should equal (WorkingDirectoryUpdate.BranchSelection.Reference selectedReferenceId)
                | _ -> failwith "Expected the persisted Branch finalizer after restart."

                do! LocalStateDb.finalizeWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target branchOperation

                let watchCursor = "typed-watch-cursor-001"

                let watchOperation =
                    WorkingDirectoryUpdate.Operation.watchReplay configuration.RepositoryId configuration.BranchId watchCursor
                    |> requiredWorkingDirectoryUpdate

                let watchCompletionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.WatchFinalization watchCursor

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        watchCompletionDetails
                        target
                        watchOperation

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let! watchPending = LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile

                match watchPending with
                | Some(LocalStateDb.PendingWorkingDirectoryUpdateFinalization.PendingWatchFinalization(persistedTarget, persistedOperation, persistedCursor)) ->
                    WorkingDirectoryUpdate.Target.canonical persistedTarget
                    |> should equal (WorkingDirectoryUpdate.Target.canonical target)

                    WorkingDirectoryUpdate.Operation.value persistedOperation
                    |> should equal (WorkingDirectoryUpdate.Operation.value watchOperation)

                    persistedCursor |> should equal watchCursor
                | _ -> failwith "Expected the persisted Watch finalizer after restart."

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        "UPDATE working_directory_update_completions SET watch_event_cursor = 'altered-watch-cursor' WHERE finalization_state = 'Pending';"

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile

                let alteredRead = Func<Task>(fun () -> LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile :> Task)

                do! Assert.ThrowsAsync<InvalidOperationException>(alteredRead) :> Task
            })

    /// Proves reopening a hash-selected Branch completion retains terminal state without a pending finalizer.
    [<Test>]
    let ``working directory update terminal DirectoryVersion Branch completion has no pending finalizer after restart`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "c")
                let blake3Hash = Blake3Hash(String.replicate 64 "d")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 224L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let previousBranchId = configuration.BranchId

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitchWithSelection previousBranchId WorkingDirectoryUpdate.BranchSelection.DirectoryVersion target
                    |> requiredWorkingDirectoryUpdate

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchDirectoryVersionFinalization previousBranchId)
                        target
                        operation

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let! pending = LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile
                pending |> should equal None

                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation

                completion
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)
            })

    /// Proves persisted Reference selections reject when their previous Branch no longer matches the operation identity.
    [<Test>]
    let ``working directory update pending Reference Branch corruption rejects on reopen`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "e")
                let blake3Hash = Blake3Hash(String.replicate 64 "f")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 225L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let selectedReferenceId = Guid.NewGuid()

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitch configuration.BranchId selectedReferenceId target
                    |> requiredWorkingDirectoryUpdate

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(configuration.BranchId, selectedReferenceId))
                        target
                        operation

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeNonQuery
                        connection
                        $"UPDATE working_directory_update_completions SET branch_previous_branch_id = '{Guid.NewGuid()}' WHERE finalization_state = 'Pending';"

                do!
                    assertPendingFinalizationReopenRejects
                        configuration
                        "Pending Working Directory Update finalization facts do not match their operation identity."
            })

    /// Proves impossible persisted selector and Reference combinations reject during strict pending-row reconstruction.
    [<Test>]
    let ``working directory update pending Branch selector corruption rejects on reopen`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "e")
                let blake3Hash = Blake3Hash(String.replicate 64 "f")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 225L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let previousBranchId = configuration.BranchId
                let selectedReferenceId = Guid.NewGuid()

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
                    |> requiredWorkingDirectoryUpdate

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId))
                        target
                        operation

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "PRAGMA ignore_check_constraints = ON;"

                    executeNonQuery
                        connection
                        "UPDATE working_directory_update_completions SET branch_selection_kind = 'DirectoryVersion' WHERE finalization_state = 'Pending';"

                    executeNonQuery connection "PRAGMA ignore_check_constraints = OFF;"

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile

                do! assertPendingFinalizationReopenRejects configuration "DirectoryVersion Branch finalization must not persist a Reference id."
            })

    /// Proves restart validation rejects independently mutated target, operation, and caller facts from an otherwise valid pending row.
    [<TestCase("target")>]
    [<TestCase("operation")>]
    [<TestCase("caller")>]
    let ``working directory update pending finalization rejects each corrupted persisted identity fact`` (corruptedFact: string) =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "a")
                let blake3Hash = Blake3Hash(String.replicate 64 "b")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 226L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let selectedReferenceId = Guid.NewGuid()

                let operation =
                    WorkingDirectoryUpdate.Operation.branchSwitch configuration.BranchId selectedReferenceId target
                    |> requiredWorkingDirectoryUpdate

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(configuration.BranchId, selectedReferenceId))
                        target
                        operation

                let expectedMessage =
                    use connection = openRawConnection configuration.GraceStatusFile

                    match corruptedFact with
                    | "target" ->
                        executeNonQuery
                            connection
                            "UPDATE working_directory_update_completions SET target_root_directory_sha256_hash = 'cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc' WHERE finalization_state = 'Pending';"

                        "Pending Working Directory Update finalization target facts do not match their canonical target."
                    | "operation" ->
                        executeNonQuery
                            connection
                            "UPDATE working_directory_update_completions SET operation_value = 'sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc' WHERE finalization_state = 'Pending';"

                        "Pending Working Directory Update finalization facts do not match their operation identity."
                    | "caller" ->
                        executeNonQuery connection "PRAGMA ignore_check_constraints = ON;"

                        executeNonQuery
                            connection
                            "UPDATE working_directory_update_completions SET caller_kind = 'Connect' WHERE finalization_state = 'Pending';"

                        executeNonQuery connection "PRAGMA ignore_check_constraints = OFF;"
                        "Connect completion must be terminal and cannot be a pending finalization."
                    | value -> failwith $"Unexpected persisted identity fact '{value}'."

                do! assertPendingFinalizationReopenRejects configuration expectedMessage
            })

    /// Verifies Connect cursor progress and its terminal completion cannot commit separately from matching local facts.
    [<Test>]
    let ``working directory update completion atomically persists connect cursor`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "c")
                let blake3Hash = Blake3Hash(String.replicate 64 "d")
                let cursor = "connect-cursor-001"
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 234L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let localRootScope =
                    WorkingDirectoryUpdate.LocalRootScope.create configuration.RootDirectory
                    |> requiredWorkingDirectoryUpdate

                let operation =
                    WorkingDirectoryUpdate.Operation.connectBootstrap target cursor localRootScope
                    |> requiredWorkingDirectoryUpdate

                let completionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.ConnectCompletion(cursor, localRootScope)

                let mismatchedIdentityCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.ConnectCompletion("different-connect-cursor", localRootScope))
                            target
                            operation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(mismatchedIdentityCommit)

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        completionDetails
                        target
                        operation

                let nextCursor = "connect-cursor-002"

                let nextOperation =
                    WorkingDirectoryUpdate.Operation.connectBootstrap target nextCursor localRootScope
                    |> requiredWorkingDirectoryUpdate

                let nextCompletionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.ConnectCompletion(nextCursor, localRootScope)

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        nextCompletionDetails
                        target
                        nextOperation

                SqliteConnection.ClearAllPools()
                LocalStateDb.invalidateInitializationCacheForLocalStateRepair configuration.GraceStatusFile
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                let! persistedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                let! persistedBoundary =
                    LocalStateDb.readRemoteReferenceBoundary configuration.GraceStatusFile configuration.RepositoryId configuration.BranchId

                persistedStatus.RootDirectoryId |> should equal rootId

                persistedStatus.RootDirectorySha256Hash |> should equal sha256Hash

                persistedStatus.RootDirectoryBlake3Hash |> should equal blake3Hash

                match persistedBoundary with
                | Some boundary ->
                    boundary.RepositoryId |> should equal configuration.RepositoryId

                    boundary.BranchId |> should equal configuration.BranchId

                    boundary.DirectoryId |> should equal rootId
                    boundary.Sha256Hash |> should equal sha256Hash
                    boundary.Blake3Hash |> should equal blake3Hash
                    boundary.EventCursor |> should equal nextCursor
                | None -> failwith "Expected Connect cursor boundary after reopening the local state database."

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    executeScalarIntWithTextParameter
                        connection
                        "SELECT COUNT(*) FROM object_cache_directories WHERE directory_version_id = $root_id;"
                        "$root_id"
                        (rootId.ToString())
                    |> should equal 1

                let! supersededCompletion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target operation
                let! completion = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target nextOperation

                supersededCompletion |> should equal None

                completion
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)
            })

    /// Proves completion writes reject selector disagreement and the impossible DirectoryVersion target/previous-Branch tuple.
    [<Test>]
    let ``working directory update completion rejects mismatched Branch selector and DirectoryVersion Branch retention on write`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "7")
                let blake3Hash = Blake3Hash(String.replicate 64 "8")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 344L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let previousBranchId = configuration.BranchId
                let selectedReferenceId = Guid.NewGuid()

                let directoryVersionOperation =
                    WorkingDirectoryUpdate.Operation.branchSwitchWithSelection previousBranchId WorkingDirectoryUpdate.BranchSelection.DirectoryVersion target
                    |> requiredWorkingDirectoryUpdate

                let referenceOperation =
                    WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
                    |> requiredWorkingDirectoryUpdate

                let referenceDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId)

                let directoryVersionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchDirectoryVersionFinalization previousBranchId

                let mismatchedReferenceWrite =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            referenceDetails
                            target
                            directoryVersionOperation
                        :> Task)

                let mismatchedDirectoryVersionWrite =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            directoryVersionDetails
                            target
                            referenceOperation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(mismatchedReferenceWrite)

                let! _ = Assert.ThrowsAsync<ArgumentException>(mismatchedDirectoryVersionWrite)

                let otherBranchTarget =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId (Guid.NewGuid()) rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let referenceOperationForOtherBranch =
                    WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId otherBranchTarget
                    |> requiredWorkingDirectoryUpdate

                let invalidDirectoryVersionWrite =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            (LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchDirectoryVersionFinalization previousBranchId)
                            otherBranchTarget
                            referenceOperationForOtherBranch
                        :> Task)

                let! thrownException = Assert.ThrowsAsync<ArgumentException>(invalidDirectoryVersionWrite)

                thrownException.Message
                |> should equal "DirectoryVersion Branch completion must retain the current Branch. (Parameter 'completionDetails')"
            })

    /// Verifies an injected pre-commit failure rolls back every local fact in the update completion transaction.
    [<Test>]
    let ``working directory update pre-commit failure leaves no completion facts`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                let! revisionBefore = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "e")
                let blake3Hash = Blake3Hash(String.replicate 64 "f")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 345L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let cursor = "rollback-connect-cursor"

                let localRootScope =
                    WorkingDirectoryUpdate.LocalRootScope.create configuration.RootDirectory
                    |> requiredWorkingDirectoryUpdate

                let operation =
                    WorkingDirectoryUpdate.Operation.connectBootstrap target cursor localRootScope
                    |> requiredWorkingDirectoryUpdate

                let completionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.ConnectCompletion(cursor, localRootScope)

                let failingCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletionWithBeforeCommit
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            completionDetails
                            target
                            operation
                            (fun () -> raise (InvalidOperationException("injected before commit")))
                        :> Task)

                let! _ = Assert.ThrowsAsync<InvalidOperationException>(failingCommit)

                let! persistedStatus = LocalStateDb.readStatusMeta configuration.GraceStatusFile
                let! revisionAfter = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                persistedStatus.RootDirectoryId |> should equal DirectoryVersionId.Empty

                revisionAfter |> should equal revisionBefore

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM status_directories;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directories;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM remote_reference_boundaries;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions;"
                |> should equal 0
            })

    /// Verifies one mismatched target hash rejects the whole completion before any durable row appears.
    [<Test>]
    let ``working directory update completion rejects one-hash status mismatch`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "1")
                let targetBlake3Hash = Blake3Hash(String.replicate 64 "2")
                let statusBlake3Hash = Blake3Hash(String.replicate 64 "3")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash statusBlake3Hash 456L
                let target, operation, completionDetails = completionTargetAndOperation configuration rootId sha256Hash targetBlake3Hash

                let mismatchedCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            completionDetails
                            target
                            operation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(mismatchedCommit)

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions;"
                |> should equal 0
            })

    /// Verifies object-cache root metadata cannot diverge by one hash from matching status and target facts.
    [<Test>]
    let ``working directory update completion rejects one-hash object metadata mismatch`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "6")
                let blake3Hash = Blake3Hash(String.replicate 64 "7")
                let mismatchedBlake3Hash = Blake3Hash(String.replicate 64 "8")
                let status, _ = completionStatus configuration rootId sha256Hash blake3Hash 457L
                let target, operation, completionDetails = completionTargetAndOperation configuration rootId sha256Hash blake3Hash

                let mismatchedRoot =
                    LocalDirectoryVersion.CreateWithHashes
                        rootId
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId
                        Constants.RootDirectoryPath
                        sha256Hash
                        mismatchedBlake3Hash
                        (List<DirectoryVersionId>())
                        (List<LocalFileVersion>())
                        0L
                        (DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc))

                let mismatchedCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ mismatchedRoot ]
                            completionDetails
                            target
                            operation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(mismatchedCommit)

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directories;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions;"
                |> should equal 0
            })

    /// Verifies repository and root identity mismatches reject completion before any durable local fact appears.
    [<Test>]
    let ``working directory update completion rejects direct repository and root mismatches`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "9")
                let blake3Hash = Blake3Hash(String.replicate 64 "a")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 478L

                let branchCompletion target =
                    let previousBranchId = Guid.NewGuid()
                    let selectedReferenceId = Guid.NewGuid()

                    let operation =
                        WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
                        |> requiredWorkingDirectoryUpdate

                    let completionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId)

                    operation, completionDetails

                let repositoryMismatchTarget =
                    WorkingDirectoryUpdate.Target.create (Guid.NewGuid()) configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let repositoryMismatchOperation, repositoryMismatchCompletionDetails = branchCompletion repositoryMismatchTarget

                let repositoryMismatchCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            repositoryMismatchCompletionDetails
                            repositoryMismatchTarget
                            repositoryMismatchOperation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(repositoryMismatchCommit)

                let rootMismatchTarget =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId (Guid.NewGuid()) sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let rootMismatchOperation, rootMismatchCompletionDetails = branchCompletion rootMismatchTarget

                let rootMismatchCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            rootMismatchCompletionDetails
                            rootMismatchTarget
                            rootMismatchOperation
                        :> Task)

                let! _ = Assert.ThrowsAsync<ArgumentException>(rootMismatchCommit)

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM status_directories;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM object_cache_directories;"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions;"
                |> should equal 0
            })

    /// Verifies pending completion is never displaced and terminal supersession stays scoped to one caller kind.
    [<Test>]
    let ``working directory update completion retention preserves pending and other callers`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "4")
                let blake3Hash = Blake3Hash(String.replicate 64 "5")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 567L

                let target =
                    WorkingDirectoryUpdate.Target.create configuration.RepositoryId configuration.BranchId rootId sha256Hash blake3Hash
                    |> requiredWorkingDirectoryUpdate

                let branchOperation () =
                    let previousBranchId = Guid.NewGuid()
                    let selectedReferenceId = Guid.NewGuid()

                    let operation =
                        WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target
                        |> requiredWorkingDirectoryUpdate

                    let completionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.BranchFinalization(previousBranchId, selectedReferenceId)

                    operation, completionDetails

                let firstBranch, firstBranchCompletionDetails = branchOperation ()

                let watch =
                    WorkingDirectoryUpdate.Operation.watchReplay configuration.RepositoryId configuration.BranchId "watch-cursor-001"
                    |> requiredWorkingDirectoryUpdate

                let watchCompletionDetails = LocalStateDb.WorkingDirectoryUpdateCompletionDetails.WatchFinalization "watch-cursor-001"

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        firstBranchCompletionDetails
                        target
                        firstBranch

                do! LocalStateDb.finalizeWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target firstBranch

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        watchCompletionDetails
                        target
                        watch

                do! LocalStateDb.finalizeWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target watch

                let secondBranch, secondBranchCompletionDetails = branchOperation ()

                let! _ =
                    LocalStateDb.commitWorkingDirectoryUpdateCompletion
                        configuration.GraceStatusFile
                        status
                        [ rootDirectory ]
                        secondBranchCompletionDetails
                        target
                        secondBranch

                let displacedPending, displacedPendingCompletionDetails = branchOperation ()

                let conflictingCommit =
                    Func<Task>(fun () ->
                        LocalStateDb.commitWorkingDirectoryUpdateCompletion
                            configuration.GraceStatusFile
                            status
                            [ rootDirectory ]
                            displacedPendingCompletionDetails
                            target
                            displacedPending
                        :> Task)

                let! _ = Assert.ThrowsAsync<InvalidOperationException>(conflictingCommit)

                let! pending = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target secondBranch
                let! firstBranchBeforeFinalization = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target firstBranch
                let! watchBeforeFinalization = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target watch

                pending
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Pending)

                firstBranchBeforeFinalization
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)

                watchBeforeFinalization
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)

                do! LocalStateDb.finalizeWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target secondBranch

                let! firstBranchAfterFinalization = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target firstBranch
                let! secondBranchAfterFinalization = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target secondBranch
                let! watchAfterFinalization = LocalStateDb.readWorkingDirectoryUpdateCompletion configuration.GraceStatusFile target watch

                firstBranchAfterFinalization |> should equal None

                secondBranchAfterFinalization
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)

                watchAfterFinalization
                |> should equal (Some LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal)

                use connection = openRawConnection configuration.GraceStatusFile

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions WHERE finalization_state = 'Pending';"
                |> should equal 0

                executeScalarInt connection "SELECT COUNT(*) FROM working_directory_update_completions WHERE finalization_state = 'Terminal';"
                |> should equal 2
            })

    /// Verifies that apply status incremental is atomic (rollback on failure).
    [<Test>]
    let ``applyStatusIncremental is atomic (rollback on failure)`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(1000L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()

                let rootDirectory = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-dir-hash" [| srcId |] [||] 0L lastWrite

                let srcDirectory = createDirectoryVersion configuration srcId "src" "src-dir-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDirectory) |> ignore
                index.TryAdd(srcId, srcDirectory) |> ignore

                let statusA =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDirectory.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusA
                let! revisionBeforeFailure = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile

                executeNonQuery connection "CREATE TRIGGER abort_status_files BEFORE INSERT ON status_files BEGIN SELECT RAISE(ABORT,'boom'); END;"

                let newFile = createFileVersion "src/file.txt" "hash-1" false 11L now lastWrite

                let updatedSrc = createDirectoryVersion configuration srcId "src" "src-dir-hash" [||] [| newFile |] newFile.Size lastWrite

                let updatedStatus = { statusA with RootDirectorySha256Hash = "root-dir-hash-NEW"; LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(2222L) }

                let differences = [ FileSystemDifference.Create Add FileSystemEntryType.File "src/file.txt" ]

                let operation =
                    Func<Task>(fun () ->
                        task { do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile updatedStatus [ updatedSrc ] differences } :> Task)

                let! _ = Assert.ThrowsAsync<SqliteException>(operation)

                let! meta = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                meta.RootDirectorySha256Hash |> should equal statusA.RootDirectorySha256Hash

                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                readBack.Index.Values
                |> Seq.collect (fun dv -> dv.Files)
                |> Seq.exists (fun file -> file.RelativePath = "src/file.txt")
                |> should equal false

                let! revisionAfterFailure = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                revisionAfterFailure |> should equal revisionBeforeFailure
            })

    /// Runs a test against a new temporary database without reading or replacing the current Grace configuration.
    let private withStandaloneDatabase (action: GraceConfiguration -> Task<unit>) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-tests-{Guid.NewGuid()}")
            let configuration = GraceConfiguration()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.BranchId <- Guid.NewGuid()
            configuration.GraceStatusFile <- Path.Combine(root, Constants.GraceLocalStateDbFileName)

            try
                do! action configuration
            finally
                SqliteConnection.ClearAllPools()

                if Directory.Exists(root) then
                    Directory.Delete(root, true)
        }

    /// Reads every row of every table, so a comparison detects any change to the stored data.
    let private readAllRows (dbPath: string) =
        use connection = openRawConnection dbPath

        let tables =
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;"
            use reader = command.ExecuteReader()

            [|
                while reader.Read() do
                    reader.GetString(0)
            |]

        [|
            for table in tables do
                use command = connection.CreateCommand()
                command.CommandText <- $"SELECT * FROM \"{table}\" ORDER BY 1, 2;"
                use reader = command.ExecuteReader()

                while reader.Read() do
                    let values = Array.init reader.FieldCount (fun index -> $"{reader.GetValue(index)}")
                    let row = String.Join("|", values)
                    $"{table}: {row}"
        |]

    /// An upgrade keeps both file rows and leaves the representation unknown until Save reads the previous tree.
    [<Test>]
    let ``adding saved content references preserves existing status and cache rows and falls back on Save`` () =
        withTempDir (fun _ configuration ->
            task {
                let path = configuration.GraceStatusFile
                let id = Guid.NewGuid()

                let file =
                    createFileVersionWithHashes
                        "kept.bin"
                        (String.replicate 64 "a")
                        (String.replicate 64 "b")
                        true
                        37L
                        (Instant.FromUnixTimeTicks(123L))
                        DateTime.UtcNow

                let entries =
                    [|
                        Grace.Shared.Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
                    |]

                let sha = Grace.Shared.Services.computeSha256ForDirectoryEntries Constants.RootDirectoryPath entries
                let blake = Grace.Shared.Services.computeBlake3ForDirectory Constants.RootDirectoryPath entries
                let status, root = completionStatus configuration id sha blake 123L
                root.Files.Add file
                root.Size <- file.Size
                do! LocalStateDb.replaceStatusSnapshot path status
                do! LocalStateDb.upsertObjectCache path [ root ]

                /// Compare every stored field in the two populated tables before and after the upgrade.
                let fileRows db =
                    readAllRows db
                    |> Array.filter (fun row ->
                        row.StartsWith("status_files: ")
                        || row.StartsWith("object_cache_directory_files: "))

                let original = fileRows path
                original.Length |> should equal 2

                // A fresh path makes the first read run initialization against the previous schema.
                let legacy = Path.ChangeExtension(path, "legacy.db")

                do
                    use source = openRawConnection path
                    use destination = openRawConnection legacy
                    source.BackupDatabase(destination)
                    executeNonQuery destination "ALTER TABLE status_files DROP COLUMN saved_content_reference;"
                    executeNonQuery destination "ALTER TABLE object_cache_directory_files DROP COLUMN saved_content_reference;"

                let! previous = LocalStateDb.readStatusSnapshot legacy
                fileRows legacy |> should equal original

                LocalStateDb.validateCompleteStatusTree previous
                |> Result.isOk
                |> should equal true

                previous.Index[id].Files[0].SavedContentReference
                |> Option.isNone
                |> should equal true

                use connection = openRawConnection legacy

                for table in [ "status_files"; "object_cache_directory_files" ] do
                    executeScalarInt connection $"SELECT COUNT(*) FROM {table} WHERE saved_content_reference IS NULL;"
                    |> should equal 1

                let operations: Grace.CLI.Services.MissingDirectoryVersionRecoveryOperations =
                    {
                        SaveDirectoryVersions = fun _ -> failwith "Unexpected Save during lookup"
                        EnsureLocalFileContent = fun _ -> failwith "Unexpected local file read"
                        UploadFileVersions = fun _ -> failwith "Unexpected upload"
                        NewDirectoryVersionId = fun () -> failwith "Unexpected rebuild"
                        GetDirectoryVersion = fun _ -> failwith "Unexpected recovery read"
                    }

                let reads = List<DirectoryVersionId>()

                /// Supply the complete previous tree to the production Save resolver.
                let readTree rootId =
                    reads.Add rootId
                    Task.FromResult(Ok [| root.ToDirectoryVersion |])

                let changed = previous.Index[id].CopyForUpdate()
                changed.DirectoryVersionId <- Guid.NewGuid()
                let! result = Grace.CLI.Services.resolveSaveInputs operations previous readTree [ changed ] Array.empty
                reads |> Seq.toList |> should equal [ id ]
                result |> Result.isOk |> should equal true
            })

    /// Verifies that a write reports SQLite's own error, and changes nothing, when SQLite has already cancelled the transaction.
    [<TestCase("replace status", "AFTER INSERT ON meta WHEN NEW.key = 'LocalStatusRevision'")>]
    [<TestCase("update status", "AFTER INSERT ON meta WHEN NEW.key = 'LocalStatusRevision'")>]
    [<TestCase("update object cache", "AFTER INSERT ON object_cache_directory_files")>]
    [<TestCase("remove from object cache", "AFTER DELETE ON object_cache_directories")>]
    [<TestCase("establish remote Reference boundary", "AFTER INSERT ON remote_reference_boundaries")>]
    [<TestCase("advance remote Reference boundary", "AFTER UPDATE ON remote_reference_boundaries")>]
    [<TestCase("finish working directory update", "AFTER UPDATE ON working_directory_update_completions")>]
    let ``a write reports the original error when SQLite cancels the transaction`` (write: string) (triggerEvent: string) =
        withStandaloneDatabase (fun configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                let rootId = Guid.NewGuid()
                let sha256Hash = Sha256Hash(String.replicate 64 "a")
                let blake3Hash = Blake3Hash(String.replicate 64 "b")
                let status, rootDirectory = completionStatus configuration rootId sha256Hash blake3Hash 123L
                let target, operation, completionDetails = completionTargetAndOperation configuration rootId sha256Hash blake3Hash

                let boundary =
                    { Grace.Types.Reference.ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = configuration.RepositoryId
                        BranchId = configuration.BranchId
                        DirectoryId = rootId
                        Sha256Hash = sha256Hash
                        Blake3Hash = blake3Hash
                        EventCursor = "cursor-before"
                    }

                let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary dbPath status boundary CancellationToken.None
                let! _ = LocalStateDb.commitWorkingDirectoryUpdateCompletion dbPath status [ rootDirectory ] completionDetails target operation

                let changedStatus = { status with LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(999L) }
                let lastWrite = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let file = createFileVersion "src/file.txt" "file-hash" false 1L (Instant.FromUnixTimeTicks(999L)) lastWrite
                let sourceDirectory = createDirectoryVersion configuration (Guid.NewGuid()) "src" "src-hash" [||] [| file |] file.Size lastWrite

                let runWrite () : Task =
                    match write with
                    | "replace status" -> LocalStateDb.replaceStatusSnapshot dbPath changedStatus
                    | "update status" -> LocalStateDb.applyStatusIncremental dbPath changedStatus Seq.empty Seq.empty
                    | "update object cache" -> LocalStateDb.upsertObjectCache dbPath [ sourceDirectory ]
                    | "remove from object cache" -> LocalStateDb.removeObjectCacheDirectory dbPath rootId
                    | "establish remote Reference boundary" ->
                        LocalStateDb.establishRemoteReferenceBoundaryIfAbsent dbPath status { boundary with BranchId = Guid.NewGuid() } CancellationToken.None
                    | "advance remote Reference boundary" ->
                        LocalStateDb.advanceRemoteReferenceBoundaryCursor dbPath boundary { boundary with EventCursor = "cursor-after" } CancellationToken.None
                    | "finish working directory update" -> LocalStateDb.finalizeWorkingDirectoryUpdateCompletion dbPath target operation
                    | unknown -> invalidArg (nameof write) $"Unknown write '{unknown}'."

                do
                    use connection = openRawConnection dbPath
                    executeNonQuery connection $"CREATE TRIGGER cancel_transaction {triggerEvent} BEGIN SELECT RAISE(ROLLBACK, 'original failure'); END;"

                let rowsBefore = readAllRows dbPath
                let! failure = Assert.ThrowsAsync<SqliteException>(Func<Task>(runWrite))

                Assert.That(failure.Message, Does.Contain("original failure"))
                Assert.That(readAllRows dbPath, Is.EqualTo<string array>(rowsBefore))

                // The same write must succeed once the cause is gone, which also shows the trigger caused the failure.
                do
                    use connection = openRawConnection dbPath
                    executeNonQuery connection "DROP TRIGGER cancel_transaction;"

                do! runWrite ()
                Assert.That(readAllRows dbPath, Is.Not.EqualTo<string array>(rowsBefore))
            })

    /// Verifies that each verbose local database log line closes the parenthesis around its time and level.
    [<Test>]
    let ``verbose log lines put the time and level in matching parentheses`` () =
        withStandaloneDatabase (fun configuration ->
            task {
                let originalOut = Console.Out
                use output = new StringWriter()

                try
                    Console.SetOut(output)
                    LocalStateDb.setVerbose true
                    do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile
                finally
                    LocalStateDb.setVerbose false
                    configureVerboseLogging ()
                    Console.SetOut(originalOut)

                let lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)

                Assert.That(lines, Is.Not.Empty)
                Assert.That(lines, Has.All.Matches(@"^\([^()]+ LogLevel\.Verbose\) \S"))
            })

    /// Verifies that concurrent ensure db initialized calls do not deadlock or corrupt.
    [<Test>]
    let ``concurrent ensureDbInitialized calls do not deadlock or corrupt`` () =
        withTempDir (fun _ configuration ->
            task {
                let tasks = Array.init 16 (fun _ -> LocalStateDb.ensureDbInitialized configuration.GraceStatusFile)

                do! Task.WhenAll(tasks |> Array.map (fun t -> t :> Task)).WaitAsync(TimeSpan.FromSeconds(15.0))

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion

                let statusMetaCount = executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"
                statusMetaCount |> should equal 1
            })

    /// Verifies that ensure db initialized treats paths case insensitively on windows.
    [<Test; Category("LocalStatePathComparison")>]
    let ``ensureDbInitialized treats paths case-insensitively on Windows`` () =
        withTempDir (fun _ configuration ->
            task {
                if not (OperatingSystem.IsWindows()) then
                    Assert.Ignore("Windows path aliases are case-insensitive only on Windows.")

                let pathA = configuration.GraceStatusFile.ToLowerInvariant()
                let pathB = configuration.GraceStatusFile.ToUpperInvariant()

                let tasks =
                    [|
                        LocalStateDb.ensureDbInitialized pathA
                        LocalStateDb.ensureDbInitialized pathB
                    |]

                do! Task.WhenAll(tasks |> Array.map (fun t -> t :> Task)).WaitAsync(TimeSpan.FromSeconds(15.0))

                use connection = openRawConnection configuration.GraceStatusFile
                let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                schemaVersion |> should equal LocalStateDb.SchemaVersion
            })

    /// Verifies non-Windows filesystems can initialize case-distinct local-state paths without rewriting the temp root.
    /// The NonWindows category keeps it out of the windows-cli job, where a skip counts as a failure.
    [<Test; Category("LocalStatePathComparison"); Category("NonWindows")>]
    let ``ensureDbInitialized preserves case-distinct paths on non-Windows`` () =
        withTempDir (fun root configuration ->
            task {
                if OperatingSystem.IsWindows() then
                    Assert.Ignore("Case-distinct local-state paths are a non-Windows contract.")

                let alternateGraceDirectory = Path.Combine(root, Constants.GraceConfigDirectory.ToUpperInvariant())

                Directory.CreateDirectory(alternateGraceDirectory) |> ignore

                let alternatePath = Path.Combine(alternateGraceDirectory, Constants.GraceLocalStateDbFileName)

                do!
                    Task
                        .WhenAll(
                            [|
                                LocalStateDb.ensureDbInitialized configuration.GraceStatusFile :> Task
                                LocalStateDb.ensureDbInitialized alternatePath :> Task
                            |]
                        )
                        .WaitAsync(TimeSpan.FromSeconds(15.0))

                File.Exists(configuration.GraceStatusFile) |> should equal true

                File.Exists(alternatePath) |> should equal true

                Path.GetFullPath(configuration.GraceStatusFile)
                |> should not' (equal (Path.GetFullPath(alternatePath)))
            })

    /// Verifies that replace status snapshot fully clears old snapshot rows.
    [<Test>]
    let ``replaceStatusSnapshot fully clears old snapshot rows`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(123L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                let rootId1 = Guid.NewGuid()
                let srcId1 = Guid.NewGuid()
                let utilId1 = Guid.NewGuid()

                let file1 = createFileVersion "src/a.txt" "a" false 1L now lastWrite
                let file2 = createFileVersion "src/b.txt" "b" false 2L now lastWrite
                let file3 = createFileVersion "src/utils/c.txt" "c" false 3L now lastWrite

                let utilDir1 = createDirectoryVersion configuration utilId1 "src/utils" "util-hash" [||] [| file3 |] file3.Size lastWrite

                let srcDir1 =
                    createDirectoryVersion
                        configuration
                        srcId1
                        "src"
                        "src-hash"
                        [| utilId1 |]
                        [| file1; file2 |]
                        (file1.Size + file2.Size + utilDir1.Size)
                        lastWrite

                let rootDir1 = createDirectoryVersion configuration rootId1 Constants.RootDirectoryPath "root-hash" [| srcId1 |] [||] srcDir1.Size lastWrite

                let index1 = GraceIndex()
                index1.TryAdd(rootId1, rootDir1) |> ignore
                index1.TryAdd(srcId1, srcDir1) |> ignore
                index1.TryAdd(utilId1, utilDir1) |> ignore

                let status1 =
                    { GraceStatus.Default with
                        Index = index1
                        RootDirectoryId = rootId1
                        RootDirectorySha256Hash = rootDir1.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status1

                let rootId2 = Guid.NewGuid()

                let rootDir2 = createDirectoryVersion configuration rootId2 Constants.RootDirectoryPath "root-hash-2" [||] [||] 0L lastWrite

                let index2 = GraceIndex()
                index2.TryAdd(rootId2, rootDir2) |> ignore

                let status2 = { status1 with Index = index2; RootDirectoryId = rootId2; RootDirectorySha256Hash = rootDir2.Sha256Hash }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status2

                use connection = openRawConnection configuration.GraceStatusFile
                let directoryCount = executeScalarInt connection "SELECT COUNT(*) FROM status_directories;"
                let fileCount = executeScalarInt connection "SELECT COUNT(*) FROM status_files;"
                directoryCount |> should equal 1
                fileCount |> should equal 0
            })

    /// Verifies that replace status snapshot writes correct parent path values.
    [<Test>]
    let ``replaceStatusSnapshot writes correct parent_path values`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(456L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()
                let utilId = Guid.NewGuid()

                let utilDir = createDirectoryVersion configuration utilId "src/utils" "util-hash" [||] [||] 0L lastWrite

                let srcDir = createDirectoryVersion configuration srcId "src" "src-hash" [| utilId |] [||] 0L lastWrite

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [| srcId |] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore
                index.TryAdd(srcId, srcDir) |> ignore
                index.TryAdd(utilId, utilDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                use connection = openRawConnection configuration.GraceStatusFile
                let rootParent = executeScalarString connection "SELECT parent_path FROM status_directories WHERE relative_path = '.';"
                let srcParent = executeScalarString connection "SELECT parent_path FROM status_directories WHERE relative_path = 'src';"
                let utilParent = executeScalarString connection "SELECT parent_path FROM status_directories WHERE relative_path = 'src/utils';"

                rootParent |> should equal String.Empty

                srcParent |> should equal Constants.RootDirectoryPath

                utilParent |> should equal "src"
            })

    /// Verifies that read status snapshot reconstructs child relationships.
    [<Test>]
    let ``readStatusSnapshot reconstructs child relationships`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(789L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()
                let utilId = Guid.NewGuid()

                let utilDir = createDirectoryVersion configuration utilId "src/utils" "util-hash" [||] [||] 0L lastWrite

                let srcDir = createDirectoryVersion configuration srcId "src" "src-hash" [| utilId |] [||] 0L lastWrite

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [| srcId |] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore
                index.TryAdd(srcId, srcDir) |> ignore
                index.TryAdd(utilId, utilDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status
                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                let rootRead = readBack.Index[rootId]

                rootRead.Directories.Contains(srcId) |> should equal true

                let srcRead = readBack.Index[srcId]

                srcRead.Directories.Contains(utilId) |> should equal true
            })

    /// Verifies that read status snapshot round trips last write ticks as utc.
    [<Test>]
    let ``readStatusSnapshot round-trips last write ticks as UTC`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(999L)
                let lastWrite = DateTime(2021, 10, 11, 12, 13, 14, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()

                let file = createFileVersion "root.txt" "hash" false 10L now lastWrite

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [| file |] file.Size lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status
                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                let rootRead = readBack.Index[rootId]

                rootRead.LastWriteTimeUtc.Ticks |> should equal lastWrite.Ticks

                rootRead.LastWriteTimeUtc.Kind |> should equal DateTimeKind.Utc

                let fileRead = rootRead.Files |> Seq.find (fun f -> f.RelativePath = "root.txt")

                fileRead.LastWriteTimeUtc.Ticks |> should equal lastWrite.Ticks

                fileRead.LastWriteTimeUtc.Kind |> should equal DateTimeKind.Utc
            })

    /// Verifies that read status snapshot read only preserves persisted file blake3 hashes.
    [<Test>]
    let ``readStatusSnapshotReadOnly preserves persisted file blake3 hashes`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(999L)
                let lastWrite = DateTime(2021, 10, 11, 12, 13, 14, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let blake3Hash = "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85"
                let file = createFileVersionWithHashes "root.txt" "sha256-hash" blake3Hash false 10L now lastWrite
                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [| file |] file.Size lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                let! readOnlyResult =
                    LocalStateDb.readStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                match readOnlyResult with
                | Ok readBack ->
                    let rootRead = readBack.Index[rootId]

                    let fileRead = rootRead.Files |> Seq.find (fun f -> f.RelativePath = "root.txt")

                    fileRead.Blake3Hash |> should equal (Blake3Hash blake3Hash)

                    rootRead.Blake3Hash |> should equal rootDir.Blake3Hash
                | Error error -> Assert.Fail($"Expected read-only snapshot to load, but got: {error}")
            })

    /// Verifies that read status snapshot read only rejects legacy sha only schema with reset guidance.
    [<Test>]
    let ``readStatusSnapshotReadOnly rejects legacy sha-only schema with reset guidance`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
                    executeNonQuery connection "INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '3');"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_meta (id INTEGER PRIMARY KEY CHECK (id = 1), root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, last_successful_file_upload_unix_ticks INTEGER NOT NULL, last_successful_directory_version_upload_unix_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        $"INSERT OR REPLACE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, '{rootId}', 'root-sha', {ticks}, {ticks});"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_directories (relative_path TEXT PRIMARY KEY, parent_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_files (relative_path TEXT PRIMARY KEY, directory_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

                let! readOnlyResult =
                    LocalStateDb.readStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                match readOnlyResult with
                | Ok _ -> Assert.Fail("Expected legacy SHA-only local state to be rejected.")
                | Error error ->
                    error |> should contain "schema version is incompatible"

                    error |> should contain "reset the local state database"
            })

    /// Verifies that read status snapshot read only rejects partial v4 object cache schema missing blake3 columns.
    [<Test>]
    let ``readStatusSnapshotReadOnly rejects partial v4 object-cache schema missing blake3 columns`` () =
        withTempDir (fun _ configuration ->
            task {
                let rootId = Guid.NewGuid()
                let ticks = 1234567890L

                do
                    use connection = openRawConnection configuration.GraceStatusFile
                    executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
                    executeNonQuery connection $"INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '{LocalStateDb.SchemaVersion}');"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_meta (id INTEGER PRIMARY KEY CHECK (id = 1), root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, root_directory_blake3_hash TEXT NOT NULL, last_successful_file_upload_unix_ticks INTEGER NOT NULL, last_successful_directory_version_upload_unix_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        $"INSERT OR REPLACE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, '{rootId}', 'root-sha', 'root-blake3', {ticks}, {ticks});"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_directories (relative_path TEXT PRIMARY KEY, parent_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS status_files (relative_path TEXT PRIMARY KEY, directory_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS object_cache_directories (directory_version_id TEXT PRIMARY KEY, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"

                    executeNonQuery
                        connection
                        "CREATE TABLE IF NOT EXISTS object_cache_directory_files (directory_version_id TEXT NOT NULL, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL, PRIMARY KEY (directory_version_id, relative_path));"

                let! readOnlyResult =
                    LocalStateDb.readStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                match readOnlyResult with
                | Ok _ -> Assert.Fail("Expected partial object-cache BLAKE3 schema to be rejected.")
                | Error error ->
                    error |> should contain "object_cache_directories.blake3_hash"

                    error |> should contain "object_cache_directory_files.blake3_hash"

                    error |> should contain "reset the local state database"
            })

    /// Verifies that read status snapshot read only rejects empty persisted blake3 values with reset guidance.
    [<Test>]
    let ``readStatusSnapshotReadOnly rejects empty persisted blake3 values with reset guidance`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(1001L)
                let lastWrite = DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let file = createFileVersionWithHashes "root.txt" "sha256-hash" (String.replicate 64 "6") false 10L now lastWrite
                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [| file |] file.Size lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                use connection = openRawConnection configuration.GraceStatusFile
                executeNonQuery connection "UPDATE status_directories SET blake3_hash = '' WHERE relative_path = '.';"

                let! readOnlyResult =
                    LocalStateDb.readStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                match readOnlyResult with
                | Ok _ -> Assert.Fail("Expected empty BLAKE3 local state to be rejected.")
                | Error error ->
                    error |> should contain "empty BLAKE3 values"

                    error |> should contain "reset the local state database"
            })

    /// Verifies Watch's shared local-state reader accepts a complete nested graph and rejects truncation or malformed relationships.
    [<TestCase("valid")>]
    [<TestCase("truncated")>]
    [<TestCase("disconnected")>]
    [<TestCase("duplicate-path")>]
    [<TestCase("malformed-file-parent")>]
    [<Category("CompleteLocalStatusTree")>]
    let ``complete status reader validates the full rooted graph`` shape =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(2001L)
                let lastWrite = DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let childId = Guid.NewGuid()
                let file = createFileVersionWithHashes "src/nested.txt" "file-sha" (String.replicate 64 "6") false 12L now lastWrite

                let childEntries =
                    [|
                        Grace.Shared.Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
                    |]

                let childSha = Grace.Shared.Services.computeSha256ForDirectoryEntries "src" childEntries
                let childBlake3 = Grace.Shared.Services.computeBlake3ForDirectory "src" childEntries

                let child =
                    LocalDirectoryVersion.CreateWithHashes
                        childId
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId
                        "src"
                        childSha
                        childBlake3
                        (List<DirectoryVersionId>())
                        (List<LocalFileVersion>([| file |]))
                        file.Size
                        lastWrite

                let rootEntries =
                    [|
                        Grace.Shared.Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash
                    |]

                let rootSha = Grace.Shared.Services.computeSha256ForDirectoryEntries Constants.RootDirectoryPath rootEntries
                let rootBlake3 = Grace.Shared.Services.computeBlake3ForDirectory Constants.RootDirectoryPath rootEntries

                let root =
                    LocalDirectoryVersion.CreateWithHashes
                        rootId
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId
                        Constants.RootDirectoryPath
                        rootSha
                        rootBlake3
                        (List<DirectoryVersionId>([| childId |]))
                        (List<LocalFileVersion>())
                        child.Size
                        lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, root) |> ignore
                index.TryAdd(childId, child) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootSha
                        RootDirectoryBlake3Hash = rootBlake3
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                do
                    use connection = openRawConnection configuration.GraceStatusFile

                    match shape with
                    | "valid" -> ()
                    | "truncated" ->
                        executeNonQuery connection "DELETE FROM status_files WHERE relative_path = 'src/nested.txt';"
                        executeNonQuery connection "DELETE FROM status_directories WHERE relative_path = 'src';"
                    | "disconnected" -> executeNonQuery connection "UPDATE status_directories SET parent_path = 'missing' WHERE relative_path = 'src';"
                    | "duplicate-path" ->
                        executeNonQuery
                            connection
                            $"UPDATE status_files SET relative_path = 'src', directory_path = '.', directory_version_id = '{rootId}' WHERE relative_path = 'src/nested.txt';"
                    | "malformed-file-parent" ->
                        executeNonQuery connection "UPDATE status_files SET directory_path = '.' WHERE relative_path = 'src/nested.txt';"
                    | _ -> invalidOp $"Unexpected complete-tree test shape: {shape}"

                let! result =
                    LocalStateDb.readCompleteStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                match shape, result with
                | "valid", Ok readBack -> readBack.Index.Count |> should equal 2
                | "valid", Error error -> Assert.Fail($"Expected a valid complete status tree, got: {error}")
                | _, Error error -> error |> should contain "status tree"
                | _, Ok _ -> Assert.Fail($"Expected malformed status shape '{shape}' to fail closed.")
            })

    /// Verifies that read status snapshot tolerates missing status meta row.
    [<Test>]
    let ``readStatusSnapshot tolerates missing status_meta row`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(1234L)
                let lastWrite = DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                use connection = openRawConnection configuration.GraceStatusFile
                executeNonQuery connection "DELETE FROM status_meta;"

                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                readBack.RootDirectoryId |> should equal DirectoryVersionId.Empty

                readBack.RootDirectorySha256Hash |> should equal (Sha256Hash String.Empty)

                readBack.Index.Count |> should equal 1
            })

    /// Verifies that status files enforces directory version id.
    [<Test>]
    let ``status_files enforces directory_version_id`` () =
        withTempDir (fun _ configuration ->
            task {
                do! LocalStateDb.ensureDbInitialized configuration.GraceStatusFile

                use connection = openRawConnection configuration.GraceStatusFile
                executeNonQuery connection "PRAGMA foreign_keys = ON;"

                executeNonQuery
                    connection
                    "INSERT OR REPLACE INTO status_directories (relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ('.', '', '00000000-0000-0000-0000-000000000001', 'root', '', 0, 0, 0);"

                let orphanId = Guid.NewGuid()

                Assert.Throws<SqliteException>(
                    Action(fun () ->
                        executeNonQuery
                            connection
                            $"INSERT OR REPLACE INTO status_files (relative_path, directory_path, directory_version_id, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks) VALUES ('orphan.txt', 'missing', '{orphanId}', 'hash', '', 0, 1, 0, 0, 0);")
                )
                |> ignore
            })

    /// Verifies that apply status incremental upserts add and change file values.
    [<Test>]
    let ``applyStatusIncremental upserts add and change file values`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(4000L)
                let lastWrite1 = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let lastWrite2 = DateTime(2022, 2, 3, 4, 5, 6, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [| srcId |] [||] 0L lastWrite1

                let file1 = LocalFileVersion.CreateWithHashes "src/file.txt" "hash-1" (String.replicate 64 "1") true 10L now false lastWrite1

                let srcDir1 = createDirectoryVersion configuration srcId "src" "src-hash" [||] [| file1 |] file1.Size lastWrite1

                let status1 =
                    { GraceStatus.Default with
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status1
                        [ rootDir; srcDir1 ]
                        [ FileSystemDifference.Create Add FileSystemEntryType.File "src/file.txt" ]

                let! readBack1 = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                let srcRead1 = readBack1.Index.Values |> Seq.find (fun dv -> dv.RelativePath = "src")

                let fileRead1 = srcRead1.Files |> Seq.find (fun f -> f.RelativePath = "src/file.txt")

                fileRead1.Sha256Hash |> should equal "hash-1"
                fileRead1.IsBinary |> should equal true

                fileRead1.UploadedToObjectStorage |> should equal false

                fileRead1.Size |> should equal 10L

                fileRead1.LastWriteTimeUtc.Ticks |> should equal lastWrite1.Ticks

                let file2 = LocalFileVersion.CreateWithHashes "src/file.txt" "hash-2" (String.replicate 64 "2") false 25L now true lastWrite2

                let srcDir2 = createDirectoryVersion configuration srcId "src" "src-hash-2" [||] [| file2 |] file2.Size lastWrite2

                let status2 = { status1 with LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(5000L) }

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status2
                        [ srcDir2 ]
                        [ FileSystemDifference.Create Change FileSystemEntryType.File "src/file.txt" ]

                let! readBack2 = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile

                let srcRead2 = readBack2.Index.Values |> Seq.find (fun dv -> dv.RelativePath = "src")

                let fileRead2 = srcRead2.Files |> Seq.find (fun f -> f.RelativePath = "src/file.txt")

                fileRead2.Sha256Hash |> should equal "hash-2"
                fileRead2.IsBinary |> should equal false

                fileRead2.UploadedToObjectStorage |> should equal true

                fileRead2.Size |> should equal 25L

                fileRead2.LastWriteTimeUtc.Ticks |> should equal lastWrite2.Ticks
            })

    /// Verifies that apply status incremental preserves root blake3 metadata for meta only status updates.
    [<Test>]
    let ``applyStatusIncremental preserves root blake3 metadata for meta-only status updates`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(5300L)
                let lastWrite = DateTime(2022, 2, 3, 4, 5, 6, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let statusWithRoot =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusWithRoot

                let metaOnlyStatus =
                    { statusWithRoot with
                        Index = GraceIndex()
                        LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(5400L)
                        LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(5400L)
                    }

                do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile metaOnlyStatus [] []

                let! meta = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                meta.RootDirectoryBlake3Hash |> should equal rootDir.Blake3Hash

                meta.LastSuccessfulFileUpload
                |> should equal metaOnlyStatus.LastSuccessfulFileUpload
            })

    /// A conditional incremental write commits only at the revision its caller read, so a write that raced another
    /// writer leaves that writer's status untouched.
    [<Test>]
    let ``applyStatusIncrementalIfRevision writes nothing when another writer moved the revision`` () =
        withTempDir (fun _ configuration ->
            task {
                let lastWrite = DateTime(2022, 2, 3, 4, 5, 6, DateTimeKind.Utc)

                let statusAt (rootHash: string) =
                    let rootId = Guid.NewGuid()
                    let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath rootHash [||] [||] 0L lastWrite
                    let index = GraceIndex()
                    index.TryAdd(rootId, rootDir) |> ignore

                    { GraceStatus.Default with Index = index; RootDirectoryId = rootId; RootDirectorySha256Hash = rootDir.Sha256Hash }, rootDir

                let readStatus, _ = statusAt "read-root"
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile readStatus
                let! readRevision = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                // Another writer commits after the read.
                let watchStatus, watchRoot = statusAt "watch-root"
                do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile watchStatus [ watchRoot ] []
                let! watchRevision = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile

                let staleStatus, staleRoot = statusAt "stale-root"

                let! staleResult = LocalStateDb.applyStatusIncrementalIfRevision configuration.GraceStatusFile readRevision staleStatus [ staleRoot ] []

                staleResult |> should equal (Error watchRevision: Result<int64, int64>)

                let! afterStale = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                afterStale.RootDirectoryId |> should equal watchStatus.RootDirectoryId

                let! revisionAfterStale = LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile
                revisionAfterStale |> should equal watchRevision

                // At the current revision the same write commits.
                let! currentResult = LocalStateDb.applyStatusIncrementalIfRevision configuration.GraceStatusFile watchRevision staleStatus [ staleRoot ] []

                currentResult |> should equal (Ok(watchRevision + 1L): Result<int64, int64>)

                let! afterCurrent = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                afterCurrent.RootDirectoryId |> should equal staleStatus.RootDirectoryId
            })

    /// Verifies that apply status incremental does not preserve root blake3 metadata for different root identity.
    [<Test>]
    let ``applyStatusIncremental does not preserve root blake3 metadata for different root identity`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(5350L)
                let lastWrite = DateTime(2022, 2, 3, 4, 5, 6, DateTimeKind.Utc)
                let originalRootId = Guid.NewGuid()
                let replacementRootId = Guid.NewGuid()

                let originalRoot = createDirectoryVersion configuration originalRootId Constants.RootDirectoryPath "original-root-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()

                index.TryAdd(originalRootId, originalRoot) |> ignore

                let statusWithRoot =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = originalRootId
                        RootDirectorySha256Hash = originalRoot.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusWithRoot

                let metaOnlyDifferentRootStatus =
                    { statusWithRoot with
                        Index = GraceIndex()
                        RootDirectoryId = replacementRootId
                        RootDirectorySha256Hash = Sha256Hash "replacement-root-hash"
                        LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(5360L)
                        LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(5360L)
                    }

                do! LocalStateDb.applyStatusIncremental configuration.GraceStatusFile metaOnlyDifferentRootStatus [] []

                let! meta = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                meta.RootDirectoryId |> should equal replacementRootId

                meta.RootDirectorySha256Hash
                |> should equal (Sha256Hash "replacement-root-hash")

                meta.RootDirectoryBlake3Hash |> should equal (Blake3Hash String.Empty)
            })

    /// Verifies that replace status snapshot writes empty root blake3 for default status.
    [<Test>]
    let ``replaceStatusSnapshot writes empty root blake3 for default status`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(5450L)
                let lastWrite = DateTime(2022, 2, 4, 5, 6, 7, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [||] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore

                let statusWithRoot =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile statusWithRoot
                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile GraceStatus.Default

                let! meta = LocalStateDb.readStatusMeta configuration.GraceStatusFile

                meta.RootDirectoryId |> should equal DirectoryVersionId.Empty

                meta.RootDirectoryBlake3Hash |> should equal (Blake3Hash String.Empty)
            })

    /// Verifies that apply status incremental keeps unchanged files when directory version id changes.
    [<Test>]
    let ``applyStatusIncremental keeps unchanged files when directory version id changes`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(5500L)
                let lastWrite1 = DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc)
                let lastWrite2 = DateTime(2022, 4, 5, 6, 7, 8, DateTimeKind.Utc)
                let rootId1 = Guid.NewGuid()
                let rootId2 = Guid.NewGuid()

                let originalLicense = createFileVersion "LICENSE.md" "license-hash-1" false 10L now lastWrite1
                let originalReadme = createFileVersion "README.md" "readme-hash-1" false 20L now lastWrite1

                let rootDir1 =
                    createDirectoryVersion
                        configuration
                        rootId1
                        Constants.RootDirectoryPath
                        "root-hash-1"
                        [||]
                        [| originalLicense; originalReadme |]
                        (originalLicense.Size + originalReadme.Size)
                        lastWrite1

                let index1 = GraceIndex()
                index1.TryAdd(rootId1, rootDir1) |> ignore

                let status1 =
                    { GraceStatus.Default with
                        Index = index1
                        RootDirectoryId = rootId1
                        RootDirectorySha256Hash = rootDir1.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status1

                let changedLicense = createFileVersion "LICENSE.md" "license-hash-2" false 15L now lastWrite2
                let unchangedReadme = createFileVersion "README.md" "readme-hash-1" false 20L now lastWrite1

                let rootDir2 =
                    createDirectoryVersion
                        configuration
                        rootId2
                        Constants.RootDirectoryPath
                        "root-hash-2"
                        [||]
                        [| changedLicense; unchangedReadme |]
                        (changedLicense.Size + unchangedReadme.Size)
                        lastWrite2

                let status2 =
                    { GraceStatus.Default with
                        RootDirectoryId = rootId2
                        RootDirectorySha256Hash = rootDir2.Sha256Hash
                        LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(5600L)
                        LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(5600L)
                    }

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status2
                        [ rootDir2 ]
                        [ FileSystemDifference.Create Change FileSystemEntryType.File "LICENSE.md" ]

                let! readBack = LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                readBack.RootDirectoryId |> should equal rootId2

                let rootRead =
                    readBack.Index.Values
                    |> Seq.find (fun dv -> dv.RelativePath = Constants.RootDirectoryPath)

                rootRead.Files.Count |> should equal 2

                rootRead.Files
                |> Seq.exists (fun file -> file.RelativePath = "LICENSE.md" && file.Sha256Hash = "license-hash-2")
                |> should equal true

                rootRead.Files
                |> Seq.exists (fun file -> file.RelativePath = "README.md" && file.Sha256Hash = "readme-hash-1")
                |> should equal true
            })

    /// Verifies that apply status incremental delete file removes only the matching status file row.
    [<Test>]
    let ``applyStatusIncremental delete file removes only the matching status file row`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(6000L)
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()

                let deletedFile = createFileVersion "src/delete-me.txt" "hash-delete" false 1L now lastWrite
                let siblingFile = createFileVersion "src/delete-me-too.txt" "hash-keep" false 2L now lastWrite

                let srcDir =
                    createDirectoryVersion
                        configuration
                        srcId
                        "src"
                        "src-hash"
                        [||]
                        [| deletedFile; siblingFile |]
                        (deletedFile.Size + siblingFile.Size)
                        lastWrite

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [| srcId |] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore
                index.TryAdd(srcId, srcDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status
                        Seq.empty
                        [
                            FileSystemDifference.Create Delete FileSystemEntryType.File "src/delete-me.txt"
                            FileSystemDifference.Create Delete FileSystemEntryType.File "src/delete-me.txt"
                            FileSystemDifference.Create Delete FileSystemEntryType.File "src/unknown.txt"
                        ]

                use connection = openRawConnection configuration.GraceStatusFile

                countStatusFileRows connection "src/delete-me.txt" |> should equal 0

                countStatusFileRows connection "src/delete-me-too.txt" |> should equal 1

                countStatusDirectoryRows connection "src" |> should equal 1
            })

    /// Verifies that apply status incremental delete directory removes only the matching status directory row.
    [<Test>]
    let ``applyStatusIncremental delete directory removes only the matching status directory row`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(7000L)
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()
                let srcOldId = Guid.NewGuid()

                let srcDir = createDirectoryVersion configuration srcId "src" "src-hash" [||] [||] 0L lastWrite
                let srcOldDir = createDirectoryVersion configuration srcOldId "src-old" "src-old-hash" [||] [||] 0L lastWrite

                let rootDir = createDirectoryVersion configuration rootId Constants.RootDirectoryPath "root-hash" [| srcId; srcOldId |] [||] 0L lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore
                index.TryAdd(srcId, srcDir) |> ignore
                index.TryAdd(srcOldId, srcOldDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status
                        Seq.empty
                        [
                            FileSystemDifference.Create Delete FileSystemEntryType.Directory "src"
                            FileSystemDifference.Create Delete FileSystemEntryType.Directory "src"
                            FileSystemDifference.Create Delete FileSystemEntryType.Directory "src-missing"
                        ]

                use connection = openRawConnection configuration.GraceStatusFile

                countStatusDirectoryRows connection "src" |> should equal 0

                countStatusDirectoryRows connection "src-old" |> should equal 1

                countStatusDirectoryRows connection Constants.RootDirectoryPath
                |> should equal 1
            })

    /// Verifies that apply status incremental subtree delete differences remove descendant status rows and preserve prefix siblings.
    [<Test>]
    let ``applyStatusIncremental subtree delete differences remove descendant status rows and preserve prefix siblings`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(8000L)
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let rootId = Guid.NewGuid()
                let srcId = Guid.NewGuid()
                let nestedId = Guid.NewGuid()
                let srcOldId = Guid.NewGuid()

                let srcFile = createFileVersion "src/delete-me.txt" "src-delete-hash" false 1L now lastWrite
                let nestedFile = createFileVersion "src/nested/delete-me.txt" "nested-delete-hash" false 2L now lastWrite
                let prefixSiblingFile = createFileVersion "src-old/keep-me.txt" "src-old-keep-hash" false 3L now lastWrite

                let nestedDir = createDirectoryVersion configuration nestedId "src/nested" "nested-hash" [||] [| nestedFile |] nestedFile.Size lastWrite

                let srcDir = createDirectoryVersion configuration srcId "src" "src-hash" [| nestedId |] [| srcFile |] (srcFile.Size + nestedDir.Size) lastWrite

                let srcOldDir =
                    createDirectoryVersion configuration srcOldId "src-old" "src-old-hash" [||] [| prefixSiblingFile |] prefixSiblingFile.Size lastWrite

                let rootDir =
                    createDirectoryVersion
                        configuration
                        rootId
                        Constants.RootDirectoryPath
                        "root-hash"
                        [| srcId; srcOldId |]
                        [||]
                        (srcDir.Size + srcOldDir.Size)
                        lastWrite

                let index = GraceIndex()
                index.TryAdd(rootId, rootDir) |> ignore
                index.TryAdd(srcId, srcDir) |> ignore
                index.TryAdd(nestedId, nestedDir) |> ignore
                index.TryAdd(srcOldId, srcOldDir) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = index
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootDir.Sha256Hash
                        LastSuccessfulFileUpload = now
                        LastSuccessfulDirectoryVersionUpload = now
                    }

                do! LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status

                do!
                    LocalStateDb.applyStatusIncremental
                        configuration.GraceStatusFile
                        status
                        Seq.empty
                        [
                            FileSystemDifference.Create Delete FileSystemEntryType.File "src/nested/delete-me.txt"
                            FileSystemDifference.Create Delete FileSystemEntryType.Directory "src"
                            FileSystemDifference.Create Delete FileSystemEntryType.File "src/delete-me.txt"
                            FileSystemDifference.Create Delete FileSystemEntryType.Directory "src/nested"
                        ]

                use connection = openRawConnection configuration.GraceStatusFile

                countStatusDirectoryRows connection "src" |> should equal 0

                countStatusDirectoryRows connection "src/nested" |> should equal 0

                countStatusFileRows connection "src/delete-me.txt" |> should equal 0

                countStatusFileRows connection "src/nested/delete-me.txt" |> should equal 0

                countStatusDirectoryRows connection "src-old" |> should equal 1

                countStatusFileRows connection "src-old/keep-me.txt" |> should equal 1
            })

    /// Verifies that upsert object cache enforces foreign keys.
    [<Test>]
    let ``upsertObjectCache enforces foreign keys`` () =
        withTempDir (fun _ configuration ->
            task {
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let parentId = Guid.NewGuid()
                let missingChildId = Guid.NewGuid()

                let parentDir = createDirectoryVersion configuration parentId "src" "parent-hash" [| missingChildId |] [||] 0L lastWrite

                let operation = Func<Task>(fun () -> task { do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ parentDir ] } :> Task)

                let! _ = Assert.ThrowsAsync<InvalidOperationException>(operation)

                let! exists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile parentId
                exists |> should equal false
            })

    /// A failed replacement restores the original parent. A retry can mix cached and later children and repeat an edge.
    [<Test>]
    let ``upsertObjectCache retries a parent with cached and later children and keeps the last ordinal`` () =
        withStandaloneDatabase (fun configuration ->
            task {
                let path = configuration.GraceStatusFile
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let parentId, cachedId, laterId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                let cached = createDirectoryVersion configuration cachedId "src/old" "cached" [||] [||] 0L lastWrite
                let file = createFileVersion "src/old.txt" "old" false 1L (Instant.FromUnixTimeTicks(9000L)) lastWrite
                let original = createDirectoryVersion configuration parentId "src" "original" [| cachedId |] [| file |] file.Size lastWrite
                do! LocalStateDb.upsertObjectCache path [ cached; original ]
                let before = readAllRows path
                let replacement = createDirectoryVersion configuration parentId "src" "replacement" [| cachedId; laterId; cachedId |] [||] 0L lastWrite

                /// Attempt the update before the second child is available.
                let replace () : Task = LocalStateDb.upsertObjectCache path [ replacement ]

                let! error = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(replace))

                error.Message
                |> should equal $"Cannot upsert object cache because child DirectoryVersionId {laterId} is missing. Parent DirectoryVersionId: {parentId}."

                Assert.That(readAllRows path, Is.EqualTo<string array>(before))

                let later = createDirectoryVersion configuration laterId "src/new" "later" [||] [||] 0L lastWrite
                do! LocalStateDb.upsertObjectCache path [ replacement; later ]
                use connection = openRawConnection path

                /// Read the persisted order for this parent's child.
                let ordinal childId =
                    executeScalarInt
                        connection
                        $"SELECT ordinal FROM object_cache_directory_children WHERE parent_directory_version_id = '{parentId}' AND child_directory_version_id = '{childId}';"

                ordinal laterId |> should equal 1
                ordinal cachedId |> should equal 2

                executeScalarInt connection $"SELECT COUNT(*) FROM object_cache_directory_files WHERE directory_version_id = '{parentId}';"
                |> should equal 0
            })

    /// A case-only match passes Grace's ID check, leaving SQLite to reject the mismatched foreign key.
    [<Test>]
    let ``upsertObjectCache preserves the SQLite error for a child ID stored in uppercase`` () =
        withStandaloneDatabase (fun configuration ->
            task {
                let path = configuration.GraceStatusFile
                let childId = Guid.Parse("abcdef12-abcd-4abc-8def-0123456789ab")
                let parent = createDirectoryVersion configuration (Guid.NewGuid()) "src" "parent" [| childId |] [||] 0L DateTime.UtcNow
                do! LocalStateDb.upsertObjectCache path Seq.empty

                do
                    use connection = openRawConnection path
                    seedObjectCacheDirectory connection (childId.ToString().ToUpperInvariant()) "src/child" "child" "child-blake3"

                let before = readAllRows path

                /// Write the edge using the normal Guid spelling against the uppercase row.
                let write () : Task = LocalStateDb.upsertObjectCache path [ parent ]

                let! error = Assert.ThrowsAsync<SqliteException>(Func<Task>(write))
                error.SqliteExtendedErrorCode |> should equal 787 // SQLITE_CONSTRAINT_FOREIGNKEY
                Assert.That(readAllRows path, Is.EqualTo<string array>(before))
            })

    /// Verifies that upsert object cache supports parent before child order.
    [<Test>]
    let ``upsertObjectCache supports parent before child order`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(9000L)
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                let parentId = Guid.NewGuid()
                let childId = Guid.NewGuid()

                let file = createFileVersion "src/parent.txt" "hash-parent" false 1L now lastWrite
                let childDir = createDirectoryVersion configuration childId "src/child" "child-hash" [||] [||] 0L lastWrite
                let parentDir = createDirectoryVersion configuration parentId "src" "parent-hash" [| childId |] [| file |] file.Size lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ parentDir; childDir ]

                let! parentExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile parentId
                parentExists |> should equal true

                let! childExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile childId
                childExists |> should equal true

                use connection = openRawConnection configuration.GraceStatusFile

                let childLinkCount =
                    executeScalarInt
                        connection
                        $"SELECT COUNT(*) FROM object_cache_directory_children WHERE parent_directory_version_id = '{parentId}' AND child_directory_version_id = '{childId}';"

                childLinkCount |> should equal 1

                let fileCount =
                    executeScalarInt
                        connection
                        $"SELECT COUNT(*) FROM object_cache_directory_files WHERE directory_version_id = '{parentId}' AND relative_path = 'src/parent.txt';"

                fileCount |> should equal 1
            })

    /// Verifies that upsert object cache updates referenced child without fk violation.
    [<Test>]
    let ``upsertObjectCache updates referenced child without FK violation`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(9100L)
                let lastWrite = DateTime(2022, 1, 3, 4, 5, 6, DateTimeKind.Utc)
                let parentId = Guid.NewGuid()
                let childId = Guid.NewGuid()

                let childDirV1 = createDirectoryVersion configuration childId "src/child" "child-hash-v1" [||] [||] 0L lastWrite
                let parentDir = createDirectoryVersion configuration parentId "src" "parent-hash" [| childId |] [||] 0L lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ parentDir; childDirV1 ]

                let childFile = createFileVersion "src/child/file.txt" "child-file-hash-v2" false 2L now lastWrite

                let childDirV2 = createDirectoryVersion configuration childId "src/child" "child-hash-v2" [||] [| childFile |] childFile.Size lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ childDirV2 ]

                use connection = openRawConnection configuration.GraceStatusFile

                let childLinkCount =
                    executeScalarInt
                        connection
                        $"SELECT COUNT(*) FROM object_cache_directory_children WHERE parent_directory_version_id = '{parentId}' AND child_directory_version_id = '{childId}';"

                childLinkCount |> should equal 1

                let childHash = executeScalarString connection $"SELECT sha256_hash FROM object_cache_directories WHERE directory_version_id = '{childId}';"

                childHash |> should equal "child-hash-v2"

                let childFileCount =
                    executeScalarInt
                        connection
                        $"SELECT COUNT(*) FROM object_cache_directory_files WHERE directory_version_id = '{childId}' AND relative_path = 'src/child/file.txt';"

                childFileCount |> should equal 1
            })

    /// Verifies that remove object cache directory cascades to children and files.
    [<Test>]
    let ``removeObjectCacheDirectory cascades to children and files`` () =
        withTempDir (fun _ configuration ->
            task {
                let now = Instant.FromUnixTimeTicks(9000L)
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                let parentId = Guid.NewGuid()
                let childId = Guid.NewGuid()

                let file = createFileVersion "src/cache.txt" "hash" false 1L now lastWrite

                let childDir = createDirectoryVersion configuration childId "src/child" "child-hash" [||] [||] 0L lastWrite

                let parentDir = createDirectoryVersion configuration parentId "src" "parent-hash" [| childId |] [| file |] file.Size lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ childDir; parentDir ]

                do! LocalStateDb.removeObjectCacheDirectory configuration.GraceStatusFile parentId

                use connection = openRawConnection configuration.GraceStatusFile

                use childrenCmd = connection.CreateCommand()
                childrenCmd.CommandText <- "SELECT COUNT(*) FROM object_cache_directory_children WHERE parent_directory_version_id = $id;"

                childrenCmd.Parameters.AddWithValue("$id", parentId.ToString()) |> ignore

                let childrenCount = childrenCmd.ExecuteScalar() |> Convert.ToInt32
                childrenCount |> should equal 0

                use filesCmd = connection.CreateCommand()
                filesCmd.CommandText <- "SELECT COUNT(*) FROM object_cache_directory_files WHERE directory_version_id = $id;"

                filesCmd.Parameters.AddWithValue("$id", parentId.ToString()) |> ignore

                let filesCount = filesCmd.ExecuteScalar() |> Convert.ToInt32
                filesCount |> should equal 0

                let! parentExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile parentId
                parentExists |> should equal false

                let! childExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile childId
                childExists |> should equal true
            })

    /// Verifies that remove object cache directory respects restrict when child is referenced.
    [<Test>]
    let ``removeObjectCacheDirectory respects RESTRICT when child is referenced`` () =
        withTempDir (fun _ configuration ->
            task {
                let lastWrite = DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc)

                let parentId = Guid.NewGuid()
                let childId = Guid.NewGuid()

                let childDir = createDirectoryVersion configuration childId "src/child" "child-hash" [||] [||] 0L lastWrite

                let parentDir = createDirectoryVersion configuration parentId "src" "parent-hash" [| childId |] [||] 0L lastWrite

                do! LocalStateDb.upsertObjectCache configuration.GraceStatusFile [ childDir; parentDir ]

                let operation = Func<Task>(fun () -> task { do! LocalStateDb.removeObjectCacheDirectory configuration.GraceStatusFile childId } :> Task)

                let! _ = Assert.ThrowsAsync<SqliteException>(operation)

                let! stillExists = LocalStateDb.isDirectoryVersionInObjectCache configuration.GraceStatusFile childId
                stillExists |> should equal true
            })

    /// Verifies that a process starting during first-time creation cannot mistake an unfinished schema for a damaged database.
    [<Test>]
    let ``first-time initialization never exposes a partly created schema`` () =
        withTempDir (fun _ configuration ->
            task {
                let dbPath = configuration.GraceStatusFile
                use observer = openRawConnection dbPath
                executeNonQuery observer "PRAGMA journal_mode = WAL;"

                /// Counts the schema objects that another connection can see at this moment.
                let countSchemaObjects () = executeScalarInt observer "SELECT COUNT(*) FROM sqlite_master;"

                let observedCounts = HashSet<int>([ countSchemaObjects () ])
                let initialization = Task.Run<unit>(fun () -> LocalStateDb.ensureDbInitialized dbPath)

                while not initialization.IsCompleted do
                    observedCounts.Add(countSchemaObjects ()) |> ignore

                do! initialization
                let completeCount = countSchemaObjects ()
                completeCount |> should be (greaterThan 0)

                observedCounts
                |> Seq.filter (fun count -> count <> 0 && count <> completeCount)
                |> Seq.toArray
                |> should be Empty
            })

    /// Verifies that multi process writers do not crash or corrupt database.
    [<Test>]
    let ``multi-process writers do not crash or corrupt database`` () =
        withTempDir (fun _ configuration ->
            Task.Run<unit>(fun () ->
                match tryGetWorkerCommand () with
                | None -> Assert.Ignore("Worker binary was not found; build the solution before running this test.")
                | Some worker ->
                    let dbPath = configuration.GraceStatusFile
                    let rootId = Guid.NewGuid()
                    let rootHash = "root-hash"
                    let processCount = 4
                    let iterationsPerProcess = 25

                    let processes =
                        Array.init processCount (fun _ ->
                            let startInfo = ProcessStartInfo()
                            startInfo.FileName <- worker.FileName

                            let rootBlake3Hash = "root-blake3"

                            startInfo.Arguments <- $"{worker.ArgumentsPrefix} \"{dbPath}\" {rootId} {rootHash} {rootBlake3Hash} {iterationsPerProcess}"

                            startInfo.RedirectStandardOutput <- true
                            startInfo.RedirectStandardError <- true
                            startInfo.UseShellExecute <- false
                            startInfo.CreateNoWindow <- true

                            let proc = new Process()
                            proc.StartInfo <- startInfo

                            if not (proc.Start()) then
                                failwith "Failed to start worker process."

                            proc)

                    /// Tracks failed changes so this scenario can assert the resulting side effect explicitly.
                    let mutable failed = false
                    let failures = List<string>()

                    processes
                    |> Array.iter (fun proc ->
                        if not failed then
                            if not (proc.WaitForExit(30000)) then
                                failed <- true

                                try
                                    proc.Kill(true)
                                with _ ->
                                    ()

                                failures.Add("Worker process timed out.")
                            elif proc.ExitCode <> 0 then
                                failed <- true
                                let stdout = proc.StandardOutput.ReadToEnd()
                                let stderr = proc.StandardError.ReadToEnd()
                                failures.Add($"Worker exit code {proc.ExitCode}. stdout={stdout} stderr={stderr}")

                        proc.Dispose())

                    if failed then
                        Assert.Fail(String.Join(Environment.NewLine, failures))

                    use connection = openRawConnection dbPath
                    let integrity = executeScalarString connection "PRAGMA integrity_check;"
                    integrity.ToLowerInvariant() |> should equal "ok"

                    let schemaVersion = executeScalarString connection "SELECT value FROM meta WHERE key = 'schema_version';"

                    schemaVersion |> should equal LocalStateDb.SchemaVersion

                    let statusMetaCount = executeScalarInt connection "SELECT COUNT(*) FROM status_meta;"
                    statusMetaCount |> should equal 1

                    let meta = LocalStateDb.readStatusMeta dbPath |> fun task -> task.GetAwaiter().GetResult()

                    meta.RootDirectoryId |> should equal rootId

                    meta.RootDirectorySha256Hash |> should equal rootHash

                ()))
