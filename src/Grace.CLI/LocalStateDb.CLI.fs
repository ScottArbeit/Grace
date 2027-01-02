namespace Grace.CLI

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Reference
open Microsoft.Data.Sqlite
open NodaTime
open SQLitePCL

module WorkingDirectoryUpdate = WorkingDirectoryUpdateContracts

/// Groups the local state db command parser, handlers, and output helpers.
module LocalStateDb =
    [<Literal>]
    let SchemaVersion = "13"

    /// Identifies the single local Watch journal metadata row that records applied-through progress.
    [<Literal>]
    let WatchJournalAppliedThroughSequenceMetaKey = "AppliedThroughSequence"

    /// Identifies the monotonic metadata value that coordinates committed local-status changes across Grace processes.
    [<Literal>]
    let LocalStatusRevisionMetaKey = "LocalStatusRevision"

    /// Keeps a bounded diagnostic tail of already-applied Watch journal rows.
    [<Literal>]
    let WatchJournalRetainedAppliedRows = 1024L

    /// Represents the only durable local completion states retained for a Working Directory Update operation.
    type internal WorkingDirectoryUpdateCompletion =
        | Pending
        | Terminal

    /// Carries the bounded caller facts that distinguish one pending finalization from another.
    type internal WorkingDirectoryUpdateCompletionDetails =
        | BranchFinalization of previousBranchId: BranchId * selectedReferenceId: ReferenceId
        | BranchDirectoryVersionFinalization of previousBranchId: BranchId
        | WatchFinalization of eventCursor: string
        | ConnectCompletion of initialCursor: string * localRootScope: WorkingDirectoryUpdate.LocalRootScope

    /// Reconstructs one exact pending finalizer without creating a general completion-history surface.
    type internal PendingWorkingDirectoryUpdateFinalization =
        | PendingBranchFinalization of
            target: WorkingDirectoryUpdate.Target *
            operation: WorkingDirectoryUpdate.Operation *
            previousBranchId: BranchId *
            selection: WorkingDirectoryUpdate.BranchSelection
        | PendingWatchFinalization of target: WorkingDirectoryUpdate.Target * operation: WorkingDirectoryUpdate.Operation * eventCursor: string

    [<Literal>]
    let private BusyTimeoutMs = 30000

    let private watchLifecycleEventInsertSql =
        "INSERT INTO watch_lifecycle_events (created_at_unix_ticks, repository_id, branch_id, workspace_root, watch_root, "
        + "root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, watch_mode, event_type, message, replayable) "
        + "VALUES ($created_at, $repository_id, $branch_id, $workspace_root, $watch_root, $root_directory_version_id, "
        + "$root_directory_sha256_hash, $root_directory_blake3_hash, $watch_mode, $event_type, $message, 0);"

    /// Limits how long one process waits for another to finish checking or recreating the local database.
    [<Literal>]
    let private InitLockTimeoutMs = 30000

    let private retryDelaysMs = [| 50; 100; 200; 400; 800; 1600 |]

    let mutable private verboseEnabled = false

    /// Coordinates local SQLite state for set verbose, including Grace status, object cache, or watch metadata.
    let setVerbose enabled = verboseEnabled <- enabled
    /// Reads trace file path from ParseResult, local configuration, or Grace ids.
    let private getTraceFilePath () = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceLocalStateDbTracePath)

    /// Resolves the local-state database should trace open connections value used to open .grace/grace-local.db.
    let private shouldTraceOpenConnections () =
        not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceLocalStateDbTraceOpen)))

    let private initLocks = ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase)
    let private initializedDbs = ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase)

    let private sqliteInitialized =
        lazy
            (Batteries_V2.Init()
             true)

    /// Coordinates local SQLite state for log verbose, including Grace status, object cache, or watch metadata.
    let private logVerbose message =
        if verboseEnabled then
            Log.LogVerbose message

    /// Coordinates local SQLite state for log trace, including Grace status, object cache, or watch metadata.
    let private logTrace message =
        let traceFilePath = getTraceFilePath ()

        if not (String.IsNullOrWhiteSpace(traceFilePath)) then
            try
                File.AppendAllText(traceFilePath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}")
            with _ ->
                ()

    /// Coordinates local SQLite state for log trace statement, including Grace status, object cache, or watch metadata.
    let private logTraceStatement label (statement: string) =
        let trimmed =
            if statement.Length > 240 then
                statement.Substring(0, 240) + "..."
            else
                statement

        logTrace $"{label}: {trimmed}"

    /// Evaluates is busy or locked against parsed options and command state.
    let private isBusyOrLocked (ex: SqliteException) = ex.SqliteErrorCode = 5 || ex.SqliteErrorCode = 6

    /// Executes a reusable command workflow.
    let private executeWithRetry (operation: unit -> Task<unit>) =
        /// Runs the command workflow with the supplied inputs.
        let rec run attempt =
            task {
                try
                    do! operation ()
                with
                | :? SqliteException as ex when isBusyOrLocked ex ->
                    if attempt >= retryDelaysMs.Length then
                        return raise ex
                    else
                        let jitter = Random.Shared.Next(0, 50)
                        let delayMs = retryDelaysMs[attempt] + jitter
                        do! Task.Delay(delayMs)
                        return! run (attempt + 1)
                | ex -> return raise ex
            }

        run 0

    /// Retries a local-state transaction that returns its exact committed revision.
    let private executeWithRevisionRetry (operation: unit -> Task<int64>) =
        /// Runs the revision-returning transaction until it commits or reaches the bounded busy retry limit.
        let rec run attempt =
            task {
                try
                    return! operation ()
                with
                | :? SqliteException as ex when isBusyOrLocked ex ->
                    if attempt >= retryDelaysMs.Length then
                        return raise ex
                    else
                        let jitter = Random.Shared.Next(0, 50)
                        let delayMs = retryDelaysMs[attempt] + jitter
                        do! Task.Delay(delayMs)
                        return! run (attempt + 1)
                | ex -> return raise ex
            }

        run 0

    /// Executes a reusable command workflow.
    let private executeNonQuery (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    /// Rolls back after a failed write without replacing the error that the caller is about to raise.
    /// SQLite can cancel the transaction itself, for example when the disk is full, and ROLLBACK then fails because no transaction is active.
    let private rollbackAfterFailure (connection: SqliteConnection) =
        try
            executeNonQuery connection "ROLLBACK;"
        with _ ->
            ()

    /// Executes a reusable command workflow.
    let private executePragma (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    /// Executes a reusable command workflow.
    let private executeNonQueryWithParams (connection: SqliteConnection) (sql: string) (configureParameters: SqliteParameterCollection -> unit) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        configureParameters cmd.Parameters
        cmd.ExecuteNonQuery() |> ignore

    /// Resolves the local-state database apply connection pragmas value used to open .grace/grace-local.db.
    let private applyConnectionPragmas (connection: SqliteConnection) =
        executePragma connection $"PRAGMA busy_timeout = {BusyTimeoutMs};"
        executePragma connection "PRAGMA foreign_keys = ON;"
        executePragma connection "PRAGMA synchronous = NORMAL;"
        executePragma connection "PRAGMA temp_store = MEMORY;"

    /// Ensures required command context is present.
    let private ensureJournalMode (connection: SqliteConnection) = executePragma connection "PRAGMA journal_mode = WAL;"

    /// Resolves the local-state database open connection value used to open .grace/grace-local.db.
    let private openConnection (dbPath: string) =
        sqliteInitialized.Value |> ignore
        let directoryPath = Path.GetDirectoryName(dbPath)
        let traceOpenConnections = shouldTraceOpenConnections ()
        logVerbose $"LocalStateDb.openConnection starting. dbPath={dbPath} dir={directoryPath}"

        if traceOpenConnections then
            logTrace $"openConnection starting. dbPath={dbPath} dir={directoryPath}"

        let stopwatch = Stopwatch.StartNew()
        Directory.CreateDirectory(directoryPath) |> ignore
        logVerbose $"LocalStateDb.openConnection directory ensured in {stopwatch.ElapsedMilliseconds}ms"

        if traceOpenConnections then
            logTrace $"openConnection directory ensured in {stopwatch.ElapsedMilliseconds}ms"

        let connectionString =
            let builder = SqliteConnectionStringBuilder()
            builder.DataSource <- dbPath
            builder.Mode <- SqliteOpenMode.ReadWriteCreate
            builder.Pooling <- true
            builder.DefaultTimeout <- BusyTimeoutMs / 1000
            builder.ToString()

        let connection = new SqliteConnection(connectionString)

        try
            connection.Open()
            applyConnectionPragmas connection
            logVerbose $"LocalStateDb.openConnection opened connection in {stopwatch.ElapsedMilliseconds}ms"

            if traceOpenConnections then
                logTrace $"openConnection opened connection in {stopwatch.ElapsedMilliseconds}ms"

            connection
        with ex ->
            try
                connection.Dispose()
            with _ ->
                ()

            raise ex

    /// Opens Doctor's final repair transaction without pooling or ordinary writer retry delays.
    let private openLocalStateRepairConnection (dbPath: string) =
        sqliteInitialized.Value |> ignore
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- dbPath
        builder.Mode <- SqliteOpenMode.ReadWriteCreate
        builder.Pooling <- false
        builder.DefaultTimeout <- 1
        let connection = new SqliteConnection(builder.ToString())

        try
            connection.Open()
            applyConnectionPragmas connection
            executePragma connection "PRAGMA busy_timeout = 1;"
            connection
        with ex ->
            connection.Dispose()
            raise ex

    let private schemaStatements =
        [|
            "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
            "CREATE TABLE IF NOT EXISTS status_meta (id INTEGER PRIMARY KEY CHECK (id = 1), root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, root_directory_blake3_hash TEXT NOT NULL, last_successful_file_upload_unix_ticks INTEGER NOT NULL, last_successful_directory_version_upload_unix_ticks INTEGER NOT NULL);"
            "CREATE TABLE IF NOT EXISTS status_directories (relative_path TEXT PRIMARY KEY, parent_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"
            "CREATE INDEX IF NOT EXISTS ix_status_directories_parent ON status_directories(parent_path);"
            "CREATE UNIQUE INDEX IF NOT EXISTS ix_status_directories_directory_version_id ON status_directories(directory_version_id);"
            "CREATE TABLE IF NOT EXISTS status_files (relative_path TEXT PRIMARY KEY, directory_path TEXT NOT NULL, directory_version_id TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL, saved_content_reference TEXT, FOREIGN KEY (directory_version_id) REFERENCES status_directories(directory_version_id) ON DELETE CASCADE);"
            "CREATE TABLE IF NOT EXISTS remote_reference_boundaries (repository_id TEXT NOT NULL, branch_id TEXT NOT NULL, root_directory_version_id TEXT NOT NULL, root_directory_sha256_hash TEXT NOT NULL, root_directory_blake3_hash TEXT NOT NULL, event_cursor TEXT NOT NULL, PRIMARY KEY (repository_id, branch_id));"
            "CREATE TABLE IF NOT EXISTS working_directory_update_completions (operation_value TEXT PRIMARY KEY, caller_kind TEXT NOT NULL CHECK (caller_kind IN ('Watch', 'Branch', 'Connect')), target_canonical TEXT NOT NULL, target_repository_id TEXT NOT NULL, target_branch_id TEXT NOT NULL, target_root_directory_version_id TEXT NOT NULL, target_root_directory_sha256_hash TEXT NOT NULL, target_root_directory_blake3_hash TEXT NOT NULL, branch_previous_branch_id TEXT NULL, branch_selection_kind TEXT NULL CHECK (branch_selection_kind IN ('Reference', 'DirectoryVersion')), branch_selected_reference_id TEXT NULL, watch_event_cursor TEXT NULL, finalization_state TEXT NOT NULL CHECK (finalization_state IN ('Pending', 'Terminal')), completed_at_unix_ticks INTEGER NOT NULL, CHECK ((caller_kind = 'Branch' AND branch_previous_branch_id IS NOT NULL AND ((branch_selection_kind = 'Reference' AND branch_selected_reference_id IS NOT NULL) OR (branch_selection_kind = 'DirectoryVersion' AND branch_selected_reference_id IS NULL)) AND watch_event_cursor IS NULL) OR (caller_kind = 'Watch' AND branch_previous_branch_id IS NULL AND branch_selection_kind IS NULL AND branch_selected_reference_id IS NULL AND watch_event_cursor IS NOT NULL) OR (caller_kind = 'Connect' AND branch_previous_branch_id IS NULL AND branch_selection_kind IS NULL AND branch_selected_reference_id IS NULL AND watch_event_cursor IS NULL)));"
            "CREATE UNIQUE INDEX IF NOT EXISTS ux_working_directory_update_completions_pending ON working_directory_update_completions(finalization_state) WHERE finalization_state = 'Pending';"
            "CREATE UNIQUE INDEX IF NOT EXISTS ux_working_directory_update_completions_terminal_caller ON working_directory_update_completions(caller_kind) WHERE finalization_state = 'Terminal';"
            "CREATE INDEX IF NOT EXISTS ix_status_files_directory_path ON status_files(directory_path);"
            "CREATE INDEX IF NOT EXISTS ix_status_files_directory_version_id ON status_files(directory_version_id);"
            "CREATE INDEX IF NOT EXISTS ix_status_files_sha256 ON status_files(sha256_hash);"
            "CREATE TABLE IF NOT EXISTS object_cache_directories (directory_version_id TEXT PRIMARY KEY, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL);"
            "CREATE INDEX IF NOT EXISTS ix_object_cache_directories_relative_path ON object_cache_directories(relative_path);"
            "CREATE TABLE IF NOT EXISTS object_cache_directory_children (parent_directory_version_id TEXT NOT NULL, child_directory_version_id TEXT NOT NULL, ordinal INTEGER NOT NULL, PRIMARY KEY (parent_directory_version_id, child_directory_version_id), FOREIGN KEY (parent_directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE CASCADE, FOREIGN KEY (child_directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE RESTRICT);"
            "CREATE INDEX IF NOT EXISTS ix_object_cache_children_parent ON object_cache_directory_children(parent_directory_version_id);"
            "CREATE TABLE IF NOT EXISTS object_cache_directory_files (directory_version_id TEXT NOT NULL, relative_path TEXT NOT NULL, sha256_hash TEXT NOT NULL, blake3_hash TEXT NOT NULL, is_binary INTEGER NOT NULL, size_bytes INTEGER NOT NULL, created_at_unix_ticks INTEGER NOT NULL, uploaded_to_object_storage INTEGER NOT NULL, last_write_time_utc_ticks INTEGER NOT NULL, saved_content_reference TEXT, PRIMARY KEY (directory_version_id, relative_path), FOREIGN KEY (directory_version_id) REFERENCES object_cache_directories(directory_version_id) ON DELETE CASCADE);"
            "CREATE INDEX IF NOT EXISTS ix_object_cache_files_path_hash ON object_cache_directory_files(relative_path, sha256_hash);"
            "CREATE TABLE IF NOT EXISTS watch_journal (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, difference_type TEXT NOT NULL, entry_type TEXT NOT NULL, relative_path TEXT NOT NULL, quarantined_at_unix_ticks INTEGER, quarantine_reason TEXT);"
            "CREATE TABLE IF NOT EXISTS watch_lifecycle_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, event_type TEXT NOT NULL, message TEXT NOT NULL, replayable INTEGER NOT NULL CHECK (replayable = 0));"
        |]

    let private requiredTableNames =
        [|
            "meta"
            "status_meta"
            "status_directories"
            "status_files"
            "remote_reference_boundaries"
            "working_directory_update_completions"
            "object_cache_directories"
            "object_cache_directory_children"
            "object_cache_directory_files"
            "watch_journal"
            "watch_lifecycle_events"
        |]

    let private requiredIndexNames =
        [|
            "ix_status_directories_parent"
            "ix_status_directories_directory_version_id"
            "ix_status_files_directory_path"
            "ix_status_files_directory_version_id"
            "ix_status_files_sha256"
            "ix_object_cache_directories_relative_path"
            "ix_object_cache_children_parent"
            "ix_object_cache_files_path_hash"
            "ux_working_directory_update_completions_pending"
            "ux_working_directory_update_completions_terminal_caller"
        |]

    /// Models read only local state inspection values passed between the parser and local state db handlers.
    type ReadOnlyLocalStateInspection =
        {
            DbPath: string
            ParentDirectoryExists: bool
            DbFileExists: bool
            DbPathIsDirectory: bool
            OpenedReadOnly: bool
            OpenError: string option
            SchemaVersion: string option
            MissingRequiredTables: string array
            MissingRequiredIndexes: string array
            IntegrityCheckRows: string array
            ForeignKeyViolations: string array
            WatchJournalShapeValid: bool option
            WatchJournalAppliedThroughMetadataValid: bool option
            ObjectCacheReadable: bool option
            ObjectCacheError: string option
        }

    /// Reads empty read only inspection data from the local SQLite state database.
    let private emptyReadOnlyInspection dbPath parentDirectoryExists dbFileExists dbPathIsDirectory openedReadOnly openError =
        {
            DbPath = dbPath
            ParentDirectoryExists = parentDirectoryExists
            DbFileExists = dbFileExists
            DbPathIsDirectory = dbPathIsDirectory
            OpenedReadOnly = openedReadOnly
            OpenError = openError
            SchemaVersion = None
            MissingRequiredTables = requiredTableNames
            MissingRequiredIndexes = requiredIndexNames
            IntegrityCheckRows = Array.empty
            ForeignKeyViolations = Array.empty
            WatchJournalShapeValid = None
            WatchJournalAppliedThroughMetadataValid = None
            ObjectCacheReadable = None
            ObjectCacheError = None
        }

    let private sqliteHeaderMagic = Encoding.ASCII.GetBytes("SQLite format 3" + string (char 0))

    /// Evaluates is wal mode header against parsed options and command state.
    let private isWalModeHeader (dbPath: string) =
        try
            use stream = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

            if stream.Length < 20L then
                false
            else
                let header = Array.zeroCreate<byte> 20
                let bytesRead = stream.Read(header, 0, header.Length)

                bytesRead = header.Length
                && header[0..15] = sqliteHeaderMagic
                && header[18] = 2uy
                && header[19] = 2uy
        with _ ->
            false

    /// Resolves the local-state database wal sidecar paths value used to open .grace/grace-local.db.
    let private walSidecarPaths (dbPath: string) = dbPath + "-wal", dbPath + "-shm"

    /// Coordinates local SQLite state for missing partial wal sidecars, including Grace status, object cache, or watch metadata.
    let private missingPartialWalSidecars (dbPath: string) =
        let walPath, shmPath = walSidecarPaths dbPath
        let walExists = File.Exists(walPath)
        let shmExists = File.Exists(shmPath)

        if walExists = shmExists then
            Array.empty
        else
            [|
                if not walExists then
                    Path.GetFileName(walPath)

                if not shmExists then
                    Path.GetFileName(shmPath)
            |]

    /// Reports whether a partial sidecar set is `-wal` without `-shm`. SQLite leaves that state for a moment while it closes
    /// its last connection, and a damaged sidecar set has the same shape, so only a caller that may wait it out asks.
    let private isWalWithoutShm (dbPath: string) (missingSidecars: string array) =
        let _, shmPath = walSidecarPaths dbPath
        missingSidecars = [| Path.GetFileName(shmPath) |]

    /// Reads should use immutable read only snapshot data from the local SQLite state database.
    let private shouldUseImmutableReadOnlySnapshot (dbPath: string) =
        let walPath, shmPath = walSidecarPaths dbPath

        isWalModeHeader dbPath
        && not (File.Exists(walPath))
        && not (File.Exists(shmPath))

    /// Resolves the local-state database open read only connection value used to open .grace/grace-local.db.
    let private openReadOnlyConnection (dbPath: string) immutableSnapshot =
        sqliteInitialized.Value |> ignore
        let traceOpenConnections = shouldTraceOpenConnections ()

        if traceOpenConnections then
            logTrace $"openReadOnlyConnection starting. dbPath={dbPath} immutableSnapshot={immutableSnapshot}"

        let connectionString =
            let builder = SqliteConnectionStringBuilder()

            builder.DataSource <- if immutableSnapshot then $"{Uri(dbPath).AbsoluteUri}?immutable=1" else dbPath

            builder.Mode <- SqliteOpenMode.ReadOnly
            builder.Pooling <- false
            builder.DefaultTimeout <- BusyTimeoutMs / 1000
            builder.ToString()

        let connection = new SqliteConnection(connectionString)

        try
            connection.Open()
            executePragma connection $"PRAGMA busy_timeout = {BusyTimeoutMs};"
            executePragma connection "PRAGMA query_only = ON;"

            if traceOpenConnections then
                logTrace $"openReadOnlyConnection opened connection. dbPath={dbPath} immutableSnapshot={immutableSnapshot}"

            connection
        with ex ->
            try
                connection.Dispose()
            with _ ->
                ()

            raise ex

    /// Reads text rows data needed by the CLI workflow.
    let private readTextRows (connection: SqliteConnection) (sql: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- sql
        use reader = cmd.ExecuteReader()
        let rows = ResizeArray<string>()

        while reader.Read() do
            rows.Add(reader.GetString(0))

        rows |> Seq.toArray

    /// Reads object names data needed by the CLI workflow.
    let private readObjectNames (connection: SqliteConnection) objectType =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "SELECT name FROM sqlite_master WHERE type = $type;"

        cmd.Parameters.AddWithValue("$type", objectType) |> ignore

        use reader = cmd.ExecuteReader()
        let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        while reader.Read() do
            names.Add(reader.GetString(0)) |> ignore

        names

    /// Reads schema version read only data needed by the CLI workflow.
    let private readSchemaVersionReadOnly (connection: SqliteConnection) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "SELECT value FROM meta WHERE key = 'schema_version' LIMIT 1;"
        let value = cmd.ExecuteScalar()

        if isNull value || value = DBNull.Value then
            None
        else
            Some(Convert.ToString(value))

    /// Reads foreign key violations data needed by the CLI workflow.
    let private readForeignKeyViolations (connection: SqliteConnection) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "PRAGMA foreign_key_check;"
        use reader = cmd.ExecuteReader()
        let violations = ResizeArray<string>()

        while reader.Read() do
            let tableName = reader.GetString(0)
            let rowId = reader.GetInt64(1)
            let parent = reader.GetString(2)
            let foreignKeyId = reader.GetInt32(3)
            violations.Add($"{tableName}:{rowId}->{parent}#{foreignKeyId}")

        violations |> Seq.toArray

    /// Coordinates local SQLite state for column exists, including Grace status, object cache, or watch metadata.
    let private columnExists (connection: SqliteConnection) tableName columnName =
        use command = connection.CreateCommand()
        command.CommandText <- $"PRAGMA table_info({tableName});"
        use reader = command.ExecuteReader()
        let mutable found = false

        while reader.Read() do
            if StringComparer.OrdinalIgnoreCase.Equals(reader.GetString(1), columnName) then
                found <- true

        found

    /// Reports whether a LocalStateDb table exists before writable operations trust the schema version.
    let private tableExists (connection: SqliteConnection) tableName =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $table_name LIMIT 1;"

        command.Parameters.AddWithValue("$table_name", tableName) |> ignore

        use reader = command.ExecuteReader()
        reader.Read()

    /// Captures the SQLite column shape that writable schema checks must trust before using a table.
    type private TableColumnShape = { Name: string; TypeName: string; NotNull: bool; DefaultValueSql: string option; PrimaryKeyOrdinal: int }

    /// Reads SQLite table column metadata so schema-version checks can reject partially created local databases.
    let private readTableColumnShapes (connection: SqliteConnection) tableName =
        use command = connection.CreateCommand()
        command.CommandText <- $"PRAGMA table_info({tableName});"
        use reader = command.ExecuteReader()
        let columns = ResizeArray<TableColumnShape>()

        while reader.Read() do
            columns.Add(
                {
                    Name = reader.GetString(1)
                    TypeName = reader.GetString(2)
                    NotNull = reader.GetInt32(3) <> 0
                    DefaultValueSql = if reader.IsDBNull(4) then None else Some(reader.GetString(4))
                    PrimaryKeyOrdinal = reader.GetInt32(5)
                }
            )

        columns |> Seq.toArray

    /// Reports whether SQLite declared a column with INTEGER affinity for a trusted local-state sequence.
    let private isIntegerColumnType (typeName: string) = StringComparer.OrdinalIgnoreCase.Equals(typeName.Trim(), "INTEGER")

    /// Reports whether SQLite declared a column with TEXT affinity for trusted local metadata.
    let private isTextColumnType (typeName: string) = StringComparer.OrdinalIgnoreCase.Equals(typeName.Trim(), "TEXT")

    /// Verifies that Grace-owned metadata can accept key/value writes without hidden required columns.
    let private hasRequiredMetaKeyValueShape (connection: SqliteConnection) =
        let columns = readTableColumnShapes connection "meta"

        let hasOnlyKeyAndValueColumns =
            columns.Length = 2
            && columns
               |> Array.exists (fun column ->
                   StringComparer.OrdinalIgnoreCase.Equals(column.Name, "key")
                   && isTextColumnType column.TypeName
                   && column.PrimaryKeyOrdinal = 1)
            && columns
               |> Array.exists (fun column ->
                   StringComparer.OrdinalIgnoreCase.Equals(column.Name, "value")
                   && isTextColumnType column.TypeName
                   && column.NotNull
                   && column.PrimaryKeyOrdinal = 0)

        hasOnlyKeyAndValueColumns

    /// Locates the top-level column list inside SQLite's stored CREATE TABLE statement.
    let private tryGetCreateTableColumnList (sql: string) =
        let mutable startIndex = -1
        let mutable endIndex = -1
        let mutable depth = 0
        let mutable quote = '\000'
        let mutable index = 0

        while index < sql.Length && endIndex < 0 do
            let ch = sql[index]

            if quote <> '\000' then
                if quote = ']' then
                    if ch = ']' then
                        quote <- '\000'
                elif ch = quote then
                    if index + 1 < sql.Length && sql[index + 1] = quote then
                        index <- index + 1
                    else
                        quote <- '\000'
            else
                match ch with
                | '\''
                | '"'
                | '`' -> quote <- ch
                | '[' -> quote <- ']'
                | '(' ->
                    if depth = 0 then
                        startIndex <- index + 1

                    depth <- depth + 1
                | ')' ->
                    if depth > 0 then
                        depth <- depth - 1

                        if depth = 0 then
                            endIndex <- index
                | _ -> ()

            index <- index + 1

        if startIndex >= 0 && endIndex > startIndex then
            Some(sql.Substring(startIndex, endIndex - startIndex))
        else
            None

    /// Splits SQLite column and constraint declarations without trusting text inside defaults or CHECK expressions.
    let private splitTopLevelSqlDeclarations (declarations: string) =
        let parts = ResizeArray<string>()
        let mutable startIndex = 0
        let mutable depth = 0
        let mutable quote = '\000'
        let mutable index = 0

        while index < declarations.Length do
            let ch = declarations[index]

            if quote <> '\000' then
                if quote = ']' then
                    if ch = ']' then
                        quote <- '\000'
                elif ch = quote then
                    if index + 1 < declarations.Length && declarations[index + 1] = quote then
                        index <- index + 1
                    else
                        quote <- '\000'
            else
                match ch with
                | '\''
                | '"'
                | '`' -> quote <- ch
                | '[' -> quote <- ']'
                | '(' -> depth <- depth + 1
                | ')' when depth > 0 -> depth <- depth - 1
                | ',' when depth = 0 ->
                    parts.Add(declarations.Substring(startIndex, index - startIndex).Trim())

                    startIndex <- index + 1
                | _ -> ()

            index <- index + 1

        let last = declarations.Substring(startIndex).Trim()

        if not (String.IsNullOrWhiteSpace(last)) then
            parts.Add(last)

        parts |> Seq.toArray

    /// Parses the leading SQLite identifier from a column declaration.
    let private tryReadLeadingSqlIdentifier (declaration: string) =
        let mutable index = 0

        while index < declaration.Length && Char.IsWhiteSpace(declaration[index]) do
            index <- index + 1

        if index >= declaration.Length then
            None
        else
            let ch = declaration[index]

            if ch = '"' || ch = '`' || ch = '[' then
                let terminator = if ch = '[' then ']' else ch
                let startIndex = index + 1
                index <- startIndex
                let mutable identifier = StringBuilder()
                let mutable closed = false

                while index < declaration.Length && not closed do
                    if declaration[index] = terminator then
                        if
                            terminator <> ']'
                            && index + 1 < declaration.Length
                            && declaration[index + 1] = terminator
                        then
                            identifier.Append(terminator) |> ignore
                            index <- index + 2
                        else
                            closed <- true
                            index <- index + 1
                    else
                        identifier.Append(declaration[index]) |> ignore
                        index <- index + 1

                if closed then
                    Some(identifier.ToString(), declaration.Substring(index))
                else
                    None
            else
                let startIndex = index

                while index < declaration.Length
                      && not (Char.IsWhiteSpace(declaration[index]))
                      && declaration[index] <> ',' do
                    index <- index + 1

                if index > startIndex then
                    Some(declaration.Substring(startIndex, index - startIndex), declaration.Substring(index))
                else
                    None

    /// Matches the actual Watch journal sequence column declaration that prevents rowid reuse after pruning.
    let private watchJournalSequenceAutoincrementDeclarationPattern =
        Regex(@"^\s+INTEGER\s+PRIMARY\s+KEY\s+AUTOINCREMENT\b", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

    /// Reports whether SQLite's stored CREATE TABLE statement gives the sequence column AUTOINCREMENT semantics.
    let private createSqlDeclaresSequenceAutoincrement (sql: string) =
        match tryGetCreateTableColumnList sql with
        | Some columnList ->
            splitTopLevelSqlDeclarations columnList
            |> Array.exists (fun declaration ->
                match tryReadLeadingSqlIdentifier declaration with
                | Some(identifier, remainder) when StringComparer.OrdinalIgnoreCase.Equals(identifier, "sequence") ->
                    watchJournalSequenceAutoincrementDeclarationPattern.IsMatch(remainder)
                | _ -> false)
        | None -> false

    /// Reports whether SQLite stored a local-state table as an AUTOINCREMENT sequence table.
    let private tableUsesAutoincrementSequence (connection: SqliteConnection) tableName =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $table_name LIMIT 1;"

        command.Parameters.AddWithValue("$table_name", tableName) |> ignore

        let value = command.ExecuteScalar()

        match value with
        | :? string as sql -> createSqlDeclaresSequenceAutoincrement sql
        | _ -> false

    /// Reports whether SQLite stored the Watch journal table as an AUTOINCREMENT sequence table.
    let private watchJournalUsesAutoincrement (connection: SqliteConnection) = tableUsesAutoincrementSequence connection "watch_journal"

    /// Matches the lifecycle diagnostics invariant that no row can become replayable Watch work.
    let private lifecycleReplayableCheckPattern = Regex(@"\bCHECK\s*\(\s*replayable\s*=\s*0\s*\)", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

    /// Reports whether SQLite stored the lifecycle replayability constraint that keeps diagnostics terminal.
    let private watchLifecycleReplayableColumnRejectsReplayableRows (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'watch_lifecycle_events' LIMIT 1;"

        match command.ExecuteScalar() with
        | :? string as sql ->
            match tryGetCreateTableColumnList sql with
            | Some columnList ->
                splitTopLevelSqlDeclarations columnList
                |> Array.exists (fun declaration ->
                    match tryReadLeadingSqlIdentifier declaration with
                    | Some(identifier, _) when StringComparer.OrdinalIgnoreCase.Equals(identifier, "replayable") ->
                        lifecycleReplayableCheckPattern.IsMatch(declaration)
                    | _ -> false)
            | None -> false
        | _ -> false

    /// Adds the lifecycle diagnostics table that records Watch recovery decisions without replay payloads.
    let private ensureWatchLifecycleEventTable (connection: SqliteConnection) =
        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS watch_lifecycle_events (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, event_type TEXT NOT NULL, message TEXT NOT NULL, replayable INTEGER NOT NULL CHECK (replayable = 0));"

        if not (columnExists connection "watch_lifecycle_events" "root_directory_sha256_hash") then
            executeNonQuery connection "ALTER TABLE watch_lifecycle_events ADD COLUMN root_directory_sha256_hash TEXT;"

    /// Verifies that the Watch journal table can support ordered local recovery and retention operations.
    let private hasRequiredWatchJournalShape (connection: SqliteConnection) =
        let columns = readTableColumnShapes connection "watch_journal"

        let expectedColumnNames =
            [|
                "sequence"
                "created_at_unix_ticks"
                "repository_id"
                "branch_id"
                "workspace_root"
                "watch_root"
                "root_directory_version_id"
                "root_directory_sha256_hash"
                "root_directory_blake3_hash"
                "watch_mode"
                "difference_type"
                "entry_type"
                "relative_path"
                "quarantined_at_unix_ticks"
                "quarantine_reason"
            |]

        let tryFindColumn columnName =
            columns
            |> Array.tryFind (fun column -> StringComparer.OrdinalIgnoreCase.Equals(column.Name, columnName))

        let hasExpectedColumnSet =
            columns.Length = expectedColumnNames.Length
            && expectedColumnNames
               |> Array.forall (fun columnName -> tryFindColumn columnName |> Option.isSome)

        let hasSequenceColumn =
            match tryFindColumn "sequence" with
            | Some column ->
                isIntegerColumnType column.TypeName
                && column.PrimaryKeyOrdinal = 1
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasCreatedAtColumn =
            match tryFindColumn "created_at_unix_ticks" with
            | Some column ->
                isIntegerColumnType column.TypeName
                && column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasRequiredTextColumn columnName =
            match tryFindColumn columnName with
            | Some column ->
                isTextColumnType column.TypeName
                && column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasOptionalTextColumn columnName =
            match tryFindColumn columnName with
            | Some column ->
                isTextColumnType column.TypeName
                && not column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasOptionalIntegerColumn columnName =
            match tryFindColumn columnName with
            | Some column ->
                isIntegerColumnType column.TypeName
                && not column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        hasExpectedColumnSet
        && hasSequenceColumn
        && hasCreatedAtColumn
        && hasOptionalTextColumn "repository_id"
        && hasOptionalTextColumn "branch_id"
        && hasOptionalTextColumn "workspace_root"
        && hasOptionalTextColumn "watch_root"
        && hasOptionalTextColumn "root_directory_version_id"
        && hasOptionalTextColumn "root_directory_sha256_hash"
        && hasOptionalTextColumn "root_directory_blake3_hash"
        && hasOptionalTextColumn "watch_mode"
        && hasRequiredTextColumn "difference_type"
        && hasRequiredTextColumn "entry_type"
        && hasRequiredTextColumn "relative_path"
        && hasOptionalIntegerColumn "quarantined_at_unix_ticks"
        && hasOptionalTextColumn "quarantine_reason"
        && watchJournalUsesAutoincrement connection

    /// Verifies that lifecycle diagnostics can be inserted without trusting a malformed existing table.
    let private hasRequiredWatchLifecycleEventShape (connection: SqliteConnection) =
        let columns = readTableColumnShapes connection "watch_lifecycle_events"

        let expectedColumnNames =
            [|
                "sequence"
                "created_at_unix_ticks"
                "repository_id"
                "branch_id"
                "workspace_root"
                "watch_root"
                "root_directory_version_id"
                "root_directory_sha256_hash"
                "root_directory_blake3_hash"
                "watch_mode"
                "event_type"
                "message"
                "replayable"
            |]

        let tryFindColumn columnName =
            columns
            |> Array.tryFind (fun column -> StringComparer.OrdinalIgnoreCase.Equals(column.Name, columnName))

        let hasExpectedColumnSet =
            columns.Length = expectedColumnNames.Length
            && expectedColumnNames
               |> Array.forall (fun columnName -> tryFindColumn columnName |> Option.isSome)

        let hasSequenceColumn =
            match tryFindColumn "sequence" with
            | Some column ->
                isIntegerColumnType column.TypeName
                && column.PrimaryKeyOrdinal = 1
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasCreatedAtColumn =
            match tryFindColumn "created_at_unix_ticks" with
            | Some column ->
                isIntegerColumnType column.TypeName
                && column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasOptionalTextColumn columnName =
            match tryFindColumn columnName with
            | Some column ->
                isTextColumnType column.TypeName
                && not column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasRequiredTextColumn columnName =
            match tryFindColumn columnName with
            | Some column ->
                isTextColumnType column.TypeName
                && column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        let hasReplayableColumn =
            match tryFindColumn "replayable" with
            | Some column ->
                isIntegerColumnType column.TypeName
                && column.NotNull
                && column.PrimaryKeyOrdinal = 0
                && column.DefaultValueSql.IsNone
            | None -> false

        hasExpectedColumnSet
        && hasSequenceColumn
        && hasCreatedAtColumn
        && hasOptionalTextColumn "repository_id"
        && hasOptionalTextColumn "branch_id"
        && hasOptionalTextColumn "workspace_root"
        && hasOptionalTextColumn "watch_root"
        && hasOptionalTextColumn "root_directory_version_id"
        && hasOptionalTextColumn "root_directory_sha256_hash"
        && hasOptionalTextColumn "root_directory_blake3_hash"
        && hasOptionalTextColumn "watch_mode"
        && hasRequiredTextColumn "event_type"
        && hasRequiredTextColumn "message"
        && hasReplayableColumn
        && tableUsesAutoincrementSequence connection "watch_lifecycle_events"
        && watchLifecycleReplayableColumnRejectsReplayableRows connection

    /// Reports whether the Watch journal contains rows that require trustworthy recovery metadata.
    let private hasWatchJournalRows (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT EXISTS(SELECT 1 FROM watch_journal LIMIT 1);"
        Convert.ToInt32(command.ExecuteScalar()) <> 0

    /// Tries to read SQLite's allocated Watch journal sequence without trusting malformed persisted values.
    let private tryReadAllocatedWatchJournalSequence (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT seq FROM sqlite_sequence WHERE name = 'watch_journal' LIMIT 1;"
        let value = command.ExecuteScalar()

        match value with
        | null
        | :? DBNull -> Some 0L
        | :? int64 as sequence when sequence >= 0L -> Some sequence
        | :? int as sequence when sequence >= 0 -> Some(int64 sequence)
        | :? string as value ->
            match Int64.TryParse(value) with
            | true, sequence when sequence >= 0L -> Some sequence
            | _ -> None
        | _ -> None

    /// Reads trusted Watch journal sequence bounds so malformed rows cannot be accepted by allocation checks.
    let private tryReadWatchJournalSequenceBounds (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT COUNT(*), MIN(sequence), MAX(sequence) FROM watch_journal;"

        use reader = command.ExecuteReader()

        if reader.Read() then
            let rowCount = reader.GetInt64(0)

            if rowCount = 0L then
                Some(0L, 0L)
            else
                let tryReadSequence ordinal =
                    if reader.IsDBNull(ordinal) then
                        None
                    else
                        match reader.GetValue(ordinal) with
                        | :? int64 as sequence -> Some sequence
                        | :? int as sequence -> Some(int64 sequence)
                        | :? string as value ->
                            match Int64.TryParse(value) with
                            | true, sequence -> Some sequence
                            | _ -> None
                        | _ -> None

                match tryReadSequence 1, tryReadSequence 2 with
                | Some minSequence, Some maxSequence when minSequence > 0L && maxSequence >= minSequence -> Some(minSequence, maxSequence)
                | _ -> None
        else
            None

    /// Accepts SQLite's Watch journal allocation only when it covers every currently persisted journal row.
    let private tryReadConsistentAllocatedWatchJournalSequence (connection: SqliteConnection) =
        match tryReadAllocatedWatchJournalSequence connection, tryReadWatchJournalSequenceBounds connection with
        | Some allocatedSequence, Some(_, maxJournalSequence) when allocatedSequence >= maxJournalSequence -> Some allocatedSequence
        | _ -> None

    /// Reads SQLite's allocated Watch journal sequence so recovery metadata cannot outrun future row ids.
    let private readAllocatedWatchJournalSequence (connection: SqliteConnection) =
        match tryReadAllocatedWatchJournalSequence connection with
        | Some sequence -> sequence
        | None -> raise (InvalidDataException("sqlite_sequence.seq for watch_journal must be a non-negative 64-bit integer."))

    /// Reads the clear-journal allocation watermark without trusting malformed journal-only metadata.
    let private readAllocatedWatchJournalSequenceForClear (connection: SqliteConnection) =
        match tryReadAllocatedWatchJournalSequence connection with
        | Some sequence -> sequence
        | None -> 0L

    /// Counts durable Watch journal rows without reading any replay payload.
    let private countWatchJournalRows (connection: SqliteConnection) =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT COUNT(*) FROM watch_journal;"
        command.ExecuteScalar() |> Convert.ToInt64

    /// Reports whether a journal sequence was retired by quarantine and can be skipped by the replay watermark.
    let private isWatchJournalSequenceQuarantined (connection: SqliteConnection) sequence =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT EXISTS(SELECT 1 FROM watch_journal WHERE sequence = $sequence AND quarantined_at_unix_ticks IS NOT NULL);"

        command.Parameters.AddWithValue("$sequence", sequence) |> ignore

        Convert.ToInt32(command.ExecuteScalar()) <> 0

    /// Reads local-state metadata for read-only inspection checks without writing default rows.
    let private tryGetMetaValueReadOnly (connection: SqliteConnection) (key: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "SELECT value FROM meta WHERE key = $key LIMIT 1;"
        cmd.Parameters.AddWithValue("$key", key) |> ignore
        use reader = cmd.ExecuteReader()

        if reader.Read() && not (reader.IsDBNull(0)) then
            Some(reader.GetString(0))
        else
            None

    /// Counts persisted metadata rows for a key so schema trust rejects duplicate recovery watermarks.
    let private countMetaValues (connection: SqliteConnection) (key: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "SELECT COUNT(*) FROM meta WHERE key = $key;"
        cmd.Parameters.AddWithValue("$key", key) |> ignore
        cmd.ExecuteScalar() |> Convert.ToInt32

    /// Parses read-only Watch recovery metadata using the same nonnegative sequence contract as writable acceptance.
    let private tryParseWatchJournalAppliedThroughSequenceReadOnly (value: string) =
        match Int64.TryParse(value) with
        | true, sequence when sequence >= 0L -> Some sequence
        | _ -> None

    /// Reads inspect object cache read only data from the local SQLite state database.
    let private inspectObjectCacheReadOnly (connection: SqliteConnection) =
        try
            for tableName in
                [|
                    "object_cache_directories"
                    "object_cache_directory_children"
                    "object_cache_directory_files"
                |] do
                use cmd = connection.CreateCommand()
                cmd.CommandText <- $"SELECT COUNT(*) FROM {tableName};"
                cmd.ExecuteScalar() |> ignore

            Some true, None
        with ex ->
            Some false, Some ex.Message

    /// Reads Watch journal schema and recovery metadata health without mutating local state.
    let private inspectWatchJournalReadOnly (connection: SqliteConnection) =
        if not (tableExists connection "watch_journal") then
            Some false, None
        else
            let shapeValid =
                try
                    hasRequiredWatchJournalShape connection
                with _ ->
                    false

            let metadataValid =
                if shapeValid && hasRequiredMetaKeyValueShape connection then
                    try
                        match countMetaValues connection WatchJournalAppliedThroughSequenceMetaKey with
                        | 1 ->
                            match tryGetMetaValueReadOnly connection WatchJournalAppliedThroughSequenceMetaKey with
                            | Some value ->
                                match tryParseWatchJournalAppliedThroughSequenceReadOnly value with
                                | Some sequence ->
                                    match tryReadConsistentAllocatedWatchJournalSequence connection with
                                    | Some allocatedSequence -> sequence <= allocatedSequence
                                    | None -> false
                                | None -> false
                            | None -> false
                        | count when count > 1 -> false
                        | _ ->
                            not (hasWatchJournalRows connection)
                            && tryReadConsistentAllocatedWatchJournalSequence connection |> Option.isSome
                    with _ ->
                        false
                else
                    false

            Some shapeValid, Some metadataValid

    /// Inspects local state read-only and reports whether this inspection refused because its own sidecar check found
    /// `-wal` without `-shm`, so Watch startup can tell SQLite's close window from other failures.
    let internal inspectReadOnlyReportingWalWithoutShm (dbPath: string) =
        let normalizedPath = Path.GetFullPath(dbPath)
        let directoryPath = Path.GetDirectoryName(normalizedPath)

        let parentDirectoryExists = String.IsNullOrWhiteSpace(directoryPath) || Directory.Exists(directoryPath)

        let dbFileExists = File.Exists(normalizedPath)
        let dbPathIsDirectory = Directory.Exists(normalizedPath)

        if
            not parentDirectoryExists
            || (not dbFileExists && not dbPathIsDirectory)
            || dbPathIsDirectory
        then
            emptyReadOnlyInspection normalizedPath parentDirectoryExists dbFileExists dbPathIsDirectory false None, false
        else
            let missingPartialWalSidecars = missingPartialWalSidecars normalizedPath

            if missingPartialWalSidecars.Length > 0 then
                let missingNames = String.concat ", " missingPartialWalSidecars

                emptyReadOnlyInspection
                    normalizedPath
                    parentDirectoryExists
                    dbFileExists
                    dbPathIsDirectory
                    false
                    (Some
                        $"Database has an incomplete WAL sidecar set; missing: {missingNames}. Doctor did not open the database to avoid creating sidecar files or ignoring live WAL content."),
                isWalWithoutShm normalizedPath missingPartialWalSidecars
            else
                let inspection =
                    try
                        let immutableSnapshot = shouldUseImmutableReadOnlySnapshot normalizedPath
                        use connection = openReadOnlyConnection normalizedPath immutableSnapshot
                        let tableNames = readObjectNames connection "table"
                        let indexNames = readObjectNames connection "index"

                        let missingRequiredTables =
                            requiredTableNames
                            |> Array.filter (fun tableName -> not (tableNames.Contains(tableName)))

                        let missingRequiredIndexes =
                            requiredIndexNames
                            |> Array.filter (fun indexName -> not (indexNames.Contains(indexName)))

                        let schemaVersion =
                            try
                                readSchemaVersionReadOnly connection
                            with _ ->
                                None

                        let integrityRows =
                            try
                                readTextRows connection "PRAGMA integrity_check;"
                            with ex ->
                                [| ex.Message |]

                        let foreignKeyViolations =
                            try
                                readForeignKeyViolations connection
                            with ex ->
                                [| ex.Message |]

                        let objectCacheReadable, objectCacheError = inspectObjectCacheReadOnly connection
                        let watchJournalShapeValid, watchJournalAppliedThroughMetadataValid = inspectWatchJournalReadOnly connection

                        {
                            DbPath = normalizedPath
                            ParentDirectoryExists = parentDirectoryExists
                            DbFileExists = dbFileExists
                            DbPathIsDirectory = dbPathIsDirectory
                            OpenedReadOnly = true
                            OpenError = None
                            SchemaVersion = schemaVersion
                            MissingRequiredTables = missingRequiredTables
                            MissingRequiredIndexes = missingRequiredIndexes
                            IntegrityCheckRows = integrityRows
                            ForeignKeyViolations = foreignKeyViolations
                            WatchJournalShapeValid = watchJournalShapeValid
                            WatchJournalAppliedThroughMetadataValid = watchJournalAppliedThroughMetadataValid
                            ObjectCacheReadable = objectCacheReadable
                            ObjectCacheError = objectCacheError
                        }
                    with ex ->
                        emptyReadOnlyInspection normalizedPath parentDirectoryExists dbFileExists dbPathIsDirectory false (Some ex.Message)

                inspection, false

    /// Reads inspect read only data from the local SQLite state database.
    let inspectReadOnly (dbPath: string) = fst (inspectReadOnlyReportingWalWithoutShm dbPath)

    /// Tries to map get meta value and returns a GraceError instead of throwing on unsupported input.
    let private tryGetMetaValue (connection: SqliteConnection) (key: string) =
        use cmd = connection.CreateCommand()
        cmd.CommandText <- "SELECT value FROM meta WHERE key = $key LIMIT 1;"
        cmd.Parameters.AddWithValue("$key", key) |> ignore
        use reader = cmd.ExecuteReader()

        if reader.Read() && not (reader.IsDBNull(0)) then
            Some(reader.GetString(0))
        else
            None

    /// Coordinates local SQLite state for set meta value, including Grace status, object cache, or watch metadata.
    let private setMetaValue (connection: SqliteConnection) (key: string) (value: string) =
        executeNonQueryWithParams connection "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value);" (fun parameters ->
            parameters.AddWithValue("$key", key) |> ignore
            parameters.AddWithValue("$value", value) |> ignore)

    /// Persists the watch journal applied-through metadata default without advancing recovery state.
    let private insertWatchJournalAppliedThroughIfMissing (connection: SqliteConnection) =
        executeNonQueryWithParams connection "INSERT OR IGNORE INTO meta (key, value) VALUES ($key, '0');" (fun parameters ->
            parameters.AddWithValue("$key", WatchJournalAppliedThroughSequenceMetaKey)
            |> ignore)

    /// Persists the initial local-status revision without treating schema initialization as a status mutation.
    let private insertLocalStatusRevisionIfMissing (connection: SqliteConnection) =
        executeNonQueryWithParams connection "INSERT OR IGNORE INTO meta (key, value) VALUES ($key, '0');" (fun parameters ->
            parameters.AddWithValue("$key", LocalStatusRevisionMetaKey) |> ignore)

    /// Parses a persisted local-status revision only when it preserves the monotonic nonnegative counter invariant.
    let private tryParseLocalStatusRevision (value: string) =
        match Int64.TryParse(value) with
        | true, revision when revision >= 0L -> Some revision
        | _ -> None

    /// Reads the committed local-status revision and rejects missing, duplicate, or malformed metadata.
    let private readLocalStatusRevisionInternal (connection: SqliteConnection) =
        if countMetaValues connection LocalStatusRevisionMetaKey <> 1 then
            raise (InvalidDataException($"{LocalStatusRevisionMetaKey} must have exactly one metadata row."))

        match tryGetMetaValue connection LocalStatusRevisionMetaKey with
        | Some value ->
            match tryParseLocalStatusRevision value with
            | Some revision -> revision
            | None -> raise (InvalidDataException($"{LocalStatusRevisionMetaKey} must be a non-negative 64-bit integer."))
        | None -> raise (InvalidDataException($"{LocalStatusRevisionMetaKey} is missing."))

    /// Advances the local-status revision inside the transaction that owns the corresponding status mutation.
    let private incrementLocalStatusRevision (connection: SqliteConnection) =
        let currentRevision = readLocalStatusRevisionInternal connection

        if currentRevision = Int64.MaxValue then
            raise (InvalidDataException($"{LocalStatusRevisionMetaKey} cannot advance beyond Int64.MaxValue."))

        let committedRevision = currentRevision + 1L
        setMetaValue connection LocalStatusRevisionMetaKey $"{committedRevision}"
        committedRevision

    /// The snapshots contain version metadata and object references. The object cache holds the bytes.
    [<CLIMutable>]
    type internal RebaseRecovery =
        {
            Scope: string
            RepositoryId: Guid
            BranchId: Guid
            ParentBranchId: Guid
            BasedOnId: Guid
            PromotionId: Guid
            ReferenceId: Guid
            SaveId: Guid
            SaveMessage: string
            OperationId: string
            Prior: GraceStatus
            Accepted: GraceStatus
            Merged: GraceStatus
            Revision: int64
            Applied: bool
            Saved: bool
        }

    [<Literal>]
    let private rebaseKey = "RebaseRecovery"

    /// Omit computed properties such as ToDirectoryVersion and include zero-length file metadata.
    let private recoveryJson =
        let options = System.Text.Json.JsonSerializerOptions(Constants.JsonSerializerOptions)
        options.IgnoreReadOnlyProperties <- true
        options.DefaultIgnoreCondition <- System.Text.Json.Serialization.JsonIgnoreCondition.Never
        options

    /// Read only the unfinished operation for this local database.
    let private readRecovery connection =
        tryGetMetaValue connection rebaseKey
        |> Option.map (fun value -> System.Text.Json.JsonSerializer.Deserialize<RebaseRecovery>(value, recoveryJson))

    /// Save inside the same transaction as the corresponding local status.
    let private writeRecovery connection (recovery: RebaseRecovery) =
        setMetaValue connection rebaseKey (System.Text.Json.JsonSerializer.Serialize(recovery, recoveryJson))

    /// A retry must see the last committed step even if the process died before removing the marker.
    let internal readRebaseRecovery dbPath =
        use connection = openConnection dbPath
        readRecovery connection

    /// A later Save must wait until the merged Save succeeds, even if the files have already committed.
    let internal rebaseSavePending dbPath =
        if File.Exists dbPath then
            use connection = openReadOnlyConnection dbPath (shouldUseImmutableReadOnlySnapshot dbPath)

            readRecovery connection
            |> Option.exists (fun pending -> not pending.Applied || not pending.Saved)
        else
            false

    /// Only the committed file application allows later local work while an acknowledgement is outstanding.
    let internal rebaseRevisionMatches (pending: RebaseRecovery) revision = revision = pending.Revision || (pending.Applied && revision > pending.Revision)

    /// Change only the exact operation and step whose request returned. Never replace a later status.
    let private changeRebase dbPath (expected: RebaseRecovery) change =
        use connection = openConnection dbPath
        executeNonQuery connection "BEGIN IMMEDIATE;"

        try
            match readRecovery connection with
            | Some actual when
                actual.ReferenceId = expected.ReferenceId
                && actual.OperationId = expected.OperationId
                && actual.Applied = expected.Applied
                && actual.Saved = expected.Saved
                && actual.Revision = expected.Revision
                && rebaseRevisionMatches actual (readLocalStatusRevisionInternal connection)
                ->
                change connection actual
                executeNonQuery connection "COMMIT;"
            | _ -> invalidOp "Local status or the unfinished Rebase changed during the request."
        with _ ->
            rollbackAfterFailure connection
            reraise ()

    /// Remove the local plan only after completion or a refusal before any working file changed.
    let private clearRebase connection =
        executeNonQueryWithParams connection "DELETE FROM meta WHERE key = $key;" (fun p -> p.AddWithValue("$key", rebaseKey) |> ignore)

    /// Invalidate any concurrent preparation that still holds the refused operation's revision.
    let internal cancelUnstartedRebase dbPath expected =
        changeRebase dbPath expected (fun connection actual ->
            if actual.Applied then
                invalidOp "Cannot cancel an applied Rebase."

            incrementLocalStatusRevision connection |> ignore
            clearRebase connection)

    /// A verified replay of an already committed root has no new status transaction.
    let internal confirmUnchangedRebase dbPath expected =
        changeRebase dbPath expected (fun connection actual ->
            if actual.Accepted.RootDirectoryId <> actual.Merged.RootDirectoryId then
                invalidOp "The unchanged Rebase does not match its saved root."

            writeRecovery connection { actual with Applied = true })

    /// Remember an acknowledged Save until the Rebase request also succeeds.
    let internal advanceRebase dbPath expected =
        changeRebase dbPath expected (fun connection actual ->
            if not actual.Applied then
                invalidOp "Cannot record a Rebase before applying its files."

            if actual.Saved then
                clearRebase connection
            else
                writeRecovery connection { actual with Saved = true })

    /// Parses Watch journal recovery metadata only when it preserves the nonnegative sequence invariant.
    let private tryParseWatchJournalAppliedThroughSequence (value: string) =
        match Int64.TryParse(value) with
        | true, sequence when sequence >= 0L -> Some sequence
        | _ -> None

    /// Verifies that the persisted Watch recovery metadata row can be trusted.
    let private hasPersistedValidWatchJournalAppliedThroughSequenceMeta (connection: SqliteConnection) =
        match countMetaValues connection WatchJournalAppliedThroughSequenceMetaKey with
        | 1 ->
            match tryGetMetaValue connection WatchJournalAppliedThroughSequenceMetaKey with
            | Some value ->
                match tryParseWatchJournalAppliedThroughSequence value with
                | Some sequence ->
                    match tryReadConsistentAllocatedWatchJournalSequence connection with
                    | Some allocatedSequence -> sequence <= allocatedSequence
                    | None -> false
                | None -> false
            | None -> false
        | _ -> false

    /// Verifies that existing Watch recovery metadata can be trusted before accepting the current schema.
    let private hasValidWatchJournalAppliedThroughSequenceMeta (connection: SqliteConnection) =
        match countMetaValues connection WatchJournalAppliedThroughSequenceMetaKey with
        | 1 -> hasPersistedValidWatchJournalAppliedThroughSequenceMeta connection
        | count when count > 1 -> false
        | _ ->
            not (hasWatchJournalRows connection)
            && tryReadConsistentAllocatedWatchJournalSequence connection |> Option.isSome

    /// Reads the applied-through journal sequence used by future Watch recovery work.
    let private readWatchJournalAppliedThroughSequenceInternal (connection: SqliteConnection) =
        match tryGetMetaValue connection WatchJournalAppliedThroughSequenceMetaKey with
        | Some value ->
            match tryParseWatchJournalAppliedThroughSequence value with
            | Some sequence -> sequence
            | None -> raise (InvalidDataException($"{WatchJournalAppliedThroughSequenceMetaKey} must be a non-negative 64-bit integer."))
        | None -> 0L

    /// Reads the clear-journal starting watermark without trusting malformed journal-only metadata.
    let private readWatchJournalAppliedThroughSequenceForClear (connection: SqliteConnection) =
        match countMetaValues connection WatchJournalAppliedThroughSequenceMetaKey with
        | 1 ->
            match tryGetMetaValue connection WatchJournalAppliedThroughSequenceMetaKey with
            | Some value ->
                match tryParseWatchJournalAppliedThroughSequence value with
                | Some sequence -> sequence
                | None -> 0L
            | None -> 0L
        | _ -> 0L

    /// Ensures clear-journal has the minimal journal tables it mutates without recreating unrelated local state.
    let private ensureWatchJournalClearSchema (connection: SqliteConnection) =
        ensureJournalMode connection
        executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"

        executeNonQuery
            connection
            "CREATE TABLE IF NOT EXISTS watch_journal (sequence INTEGER PRIMARY KEY AUTOINCREMENT, created_at_unix_ticks INTEGER NOT NULL, repository_id TEXT, branch_id TEXT, workspace_root TEXT, watch_root TEXT, root_directory_version_id TEXT, root_directory_sha256_hash TEXT, root_directory_blake3_hash TEXT, watch_mode TEXT, difference_type TEXT NOT NULL, entry_type TEXT NOT NULL, relative_path TEXT NOT NULL, quarantined_at_unix_ticks INTEGER, quarantine_reason TEXT);"

        ensureWatchLifecycleEventTable connection

    /// Replaces malformed or missing Watch recovery metadata with the clear-journal reset watermark.
    let private resetWatchJournalAppliedThroughSequenceForClear (connection: SqliteConnection) =
        executeNonQueryWithParams connection "DELETE FROM meta WHERE key = $key;" (fun parameters ->
            parameters.AddWithValue("$key", WatchJournalAppliedThroughSequenceMetaKey)
            |> ignore)

        setMetaValue connection WatchJournalAppliedThroughSequenceMetaKey "0"

    /// Defines the derived state used when showing journal rows without storing raw watcher events.
    type WatchJournalRowState =
        | Applied
        | Pending
        | Quarantined

    /// Identifies the repository, branch, workspace, root, and mode that make a Watch journal row replay-compatible.
    type WatchJournalScope =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            WorkspaceRoot: string
            WatchRoot: string
            PathComparison: StringComparison
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
            WatchMode: string
        }

    /// Models one durable Watch journal sequence row for diagnostics.
    type WatchJournalRow =
        {
            Sequence: int64
            CreatedAtUnixTicks: int64
            State: WatchJournalRowState
            DifferenceType: string
            EntryType: string
            RelativePath: string option
            QuarantineReason: string option
        }

    /// Models the replayable normalized Watch observation persisted before status application.
    type WatchJournalObservation = { Scope: WatchJournalScope; DifferenceType: DifferenceType; EntryType: FileSystemEntryType; RelativePath: RelativePath }

    /// Models one compatible unapplied Watch journal row that startup recovery can replay after reconciliation.
    type WatchJournalPendingReplay = { Sequence: int64; DifferenceType: DifferenceType; EntryType: FileSystemEntryType; RelativePath: RelativePath }

    /// Models startup recovery's durable quarantine and replay classification result.
    type WatchJournalStartupRecovery =
        { DbPath: string; AppliedThroughSequence: int64; CompatibleReplayRows: WatchJournalPendingReplay array; QuarantinedRows: WatchJournalRow array }

    /// Models a non-replayable Watch lifecycle diagnostic event.
    type WatchLifecycleEvent = { Scope: WatchJournalScope; EventType: string; Message: string }

    /// Models a filtered Watch journal diagnostic snapshot.
    type WatchJournalSnapshot =
        {
            DbPath: string
            AppliedThroughSequence: int64
            AllocatedSequence: int64
            TotalRows: int64
            RowCount: int
            StateFilter: string
            PathFilter: string option
            Limit: int
            Rows: WatchJournalRow array
        }

    /// Summarizes unresolved durable Watch journal evidence without decoding replay payloads.
    type WatchJournalPendingWorkSummary =
        {
            DbPath: string
            AppliedThroughSequence: int64
            PendingRowCount: int64
        }

        /// Reports whether any durable Watch observation still needs status/application convergence.
        member this.HasPendingRows = this.PendingRowCount > 0L

    /// Models the result of explicitly resetting only durable Watch journal state.
    type ClearWatchJournalResult =
        {
            DbPath: string
            RowsDeleted: int64
            AppliedThroughSequenceBefore: int64
            AppliedThroughSequenceAfter: int64
            AllocatedSequenceBefore: int64
            AllocatedSequenceAfter: int64
        }

    /// Normalizes the journal row state filter used by diagnostic show commands.
    let private normalizeWatchJournalStateFilter (stateFilter: string) =
        if String.IsNullOrWhiteSpace(stateFilter) then
            "all"
        else
            let normalized = stateFilter.Trim().ToLowerInvariant()

            match normalized with
            | "all"
            | "applied"
            | "pending"
            | "quarantined" -> normalized
            | _ -> invalidArg (nameof stateFilter) "Watch journal state must be one of: all, applied, pending, quarantined."

    /// Determines whether a journal path contains the path filter, ignoring case with .NET's ordinal rules.
    let private watchJournalPathMatches (pathFilter: string) (relativePath: string) = relativePath.Contains(pathFilter, StringComparison.OrdinalIgnoreCase)

    /// Determines whether a diagnostic journal row should be returned for the requested filters.
    let private watchJournalRowMatches stateFilter pathFilter (row: WatchJournalRow) =
        let stateMatches =
            match stateFilter, row.State with
            | "all", _ -> true
            | "applied", Applied -> true
            | "pending", Pending -> true
            | "quarantined", Quarantined -> true
            | _ -> false

        let pathMatches =
            match pathFilter, row.RelativePath with
            | None, _ -> true
            | Some filter, Some relativePath -> watchJournalPathMatches filter relativePath
            | Some _, None -> false

        stateMatches && pathMatches

    /// Persists insert status meta if missing changes in the local SQLite state database.
    let private insertStatusMetaIfMissing (connection: SqliteConnection) =
        let defaultStatus = GraceStatus.Default

        executeNonQueryWithParams
            connection
            "INSERT OR IGNORE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, $root_id, $root_sha256_hash, $root_blake3_hash, $last_file, $last_dir);"
            (fun parameters ->
                parameters.AddWithValue("$root_id", defaultStatus.RootDirectoryId.ToString())
                |> ignore

                parameters.AddWithValue("$root_sha256_hash", defaultStatus.RootDirectorySha256Hash)
                |> ignore

                parameters.AddWithValue("$root_blake3_hash", Blake3Hash String.Empty) |> ignore

                parameters.AddWithValue("$last_file", defaultStatus.LastSuccessfulFileUpload.ToUnixTimeTicks())
                |> ignore

                parameters.AddWithValue("$last_dir", defaultStatus.LastSuccessfulDirectoryVersionUpload.ToUnixTimeTicks())
                |> ignore)

    /// Evaluates has required writable schema against parsed options and command state.
    let private hasRequiredWritableSchema (connection: SqliteConnection) =
        columnExists connection "status_meta" "root_directory_blake3_hash"
        && hasRequiredMetaKeyValueShape connection
        && columnExists connection "status_directories" "blake3_hash"
        && columnExists connection "status_files" "blake3_hash"
        && columnExists connection "object_cache_directories" "blake3_hash"
        && columnExists connection "object_cache_directory_files" "blake3_hash"
        && columnExists connection "working_directory_update_completions" "branch_selection_kind"
        && columnExists connection "working_directory_update_completions" "branch_selected_reference_id"
        && tableExists connection "watch_journal"
        && tableExists connection "watch_lifecycle_events"
        && hasRequiredWatchJournalShape connection
        && hasRequiredWatchLifecycleEventShape connection
        && hasValidWatchJournalAppliedThroughSequenceMeta connection

    /// Evaluates has empty writable status blake3 rows against parsed options and command state.
    let private hasEmptyWritableStatusBlake3Rows (connection: SqliteConnection) =
        if
            columnExists connection "status_directories" "blake3_hash"
            && columnExists connection "status_files" "blake3_hash"
        then
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT EXISTS(SELECT 1 FROM status_directories WHERE TRIM(blake3_hash) = '' LIMIT 1) OR EXISTS(SELECT 1 FROM status_files WHERE TRIM(blake3_hash) = '' LIMIT 1);"

            Convert.ToInt32(command.ExecuteScalar()) <> 0
        else
            false

    /// Resolves the local-state database recreate database value used to open .grace/grace-local.db.
    let private recreateDatabase (dbPath: string) =
        try
            SqliteConnection.ClearAllPools()
        with _ ->
            ()

        if File.Exists(dbPath) then
            let timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
            let directoryPath = Path.GetDirectoryName(dbPath)
            let corruptPath = Path.Combine(directoryPath, $"grace-local.corrupt.{timestamp}.db")
            // Never overwrite an earlier backup. It may be the only copy of the original database.
            File.Move(dbPath, corruptPath, false)

        let sidecars = [| "-wal"; "-shm"; "-journal" |]

        sidecars
        |> Array.iter (fun suffix ->
            let sidecarPath = dbPath + suffix

            if File.Exists(sidecarPath) then
                File.Delete(sidecarPath))

    /// Waits for exclusive use of the lock file beside the local database. Windows cannot move a database that another process has open, so a process must take this lock before it opens SQLite to check the schema, and keep it until any recreation is complete.
    /// The operating system releases the lock when its holder exits. The empty file stays behind because deleting it could let two processes lock different files.
    let private acquireInitLock (dbPath: string) =
        let lockPath = dbPath + ".init.lock"

        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)) |> ignore

        let stopwatch = Stopwatch.StartNew()

        /// Opens the lock file, trying again until the time limit passes.
        let rec tryOpen () =
            task {
                try
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                with :? IOException as ex ->
                    if stopwatch.ElapsedMilliseconds >= int64 InitLockTimeoutMs then
                        return
                            raise (
                                IOException(
                                    $"Could not lock {lockPath} within {InitLockTimeoutMs / 1000} seconds. Another Grace process may still be preparing the local database. {ex.Message}",
                                    ex
                                )
                            )
                    else
                        do! Task.Delay(50)
                        return! tryOpen ()
            }

        tryOpen ()

    /// Prepares the local database once per process. The schema check and any recreation run under a lock shared with other Grace processes, so a process that waited checks the version again and uses the database the first process prepared.
    let ensureDbInitialized (dbPath: string) =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)
            let mutable loopCount = 0

            /// Invalidates process-local initialization when the SQLite file was genuinely deleted between Watch runs.
            let initializedDatabaseStillExists () =
                match initializedDbs.TryGetValue(normalizedPath) with
                | true, _ when File.Exists(normalizedPath) -> true
                | true, _ ->
                    initializedDbs.TryRemove(normalizedPath) |> ignore
                    false
                | _ -> false

            if not (initializedDatabaseStillExists ()) then
                let semaphore = initLocks.GetOrAdd(normalizedPath, (fun _ -> new SemaphoreSlim(1, 1)))

                do! semaphore.WaitAsync()

                try
                    if not (initializedDatabaseStillExists ()) then
                        use! _initLock = acquireInitLock normalizedPath

                        do!
                            executeWithRetry (fun () ->
                                task {
                                    /// Creates the whole schema in one transaction. Another Grace process that saw only some of the tables would treat the database as damaged and recreate it while this process still has it open.
                                    let runSchema (connection: SqliteConnection) =
                                        ensureJournalMode connection
                                        executeNonQuery connection "BEGIN IMMEDIATE;"
                                        let mutable committed = false

                                        try
                                            schemaStatements
                                            |> Array.iteri (fun index statement ->
                                                logTraceStatement $"schema[{index}] start" statement
                                                executeNonQuery connection statement
                                                logTrace $"schema[{index}] done")

                                            executeNonQuery connection "COMMIT;"
                                            committed <- true
                                        finally
                                            if not committed then
                                                try
                                                    executeNonQuery connection "ROLLBACK;"
                                                with _ ->
                                                    ()

                                    /// Coordinates local SQLite state for schema exists, including Grace status, object cache, or watch metadata.
                                    let schemaExists (connection: SqliteConnection) =
                                        use cmd = connection.CreateCommand()
                                        cmd.CommandText <- "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'meta' LIMIT 1;"
                                        use reader = cmd.ExecuteReader()
                                        reader.Read()

                                    let mutable recreate = false

                                    do
                                        do
                                            try
                                                use schemaConnection = openConnection normalizedPath

                                                if not (schemaExists schemaConnection) then
                                                    runSchema schemaConnection
                                            with :? SqliteException as ex when ex.SqliteErrorCode = 26 ->
                                                recreate <- true

                                        loopCount <- loopCount + 1
                                        logTrace $"Local state DB schema check attempt {loopCount} for {normalizedPath}"

                                        try
                                            use connection = openConnection normalizedPath

                                            try
                                                ensureJournalMode connection

                                                match tryGetMetaValue connection "schema_version" with
                                                | Some version when version = SchemaVersion -> ()
                                                | Some _ -> recreate <- true
                                                | None ->
                                                    logTrace "meta schema_version missing; writing defaults"
                                                    let createdAtTicks = getCurrentInstant().ToUnixTimeTicks()
                                                    setMetaValue connection "schema_version" SchemaVersion
                                                    setMetaValue connection "created_at_unix_ticks" $"{createdAtTicks}"

                                                if not recreate && not (hasRequiredWritableSchema connection) then
                                                    recreate <- true

                                                if not recreate && hasEmptyWritableStatusBlake3Rows connection then
                                                    recreate <- true

                                                if not recreate then
                                                    // Older databases have the same status rows without the optional reference.
                                                    for table in [ "status_files"; "object_cache_directory_files" ] do
                                                        if not (columnExists connection table "saved_content_reference") then
                                                            executeNonQuery connection "BEGIN IMMEDIATE;"

                                                            try
                                                                if not (columnExists connection table "saved_content_reference") then
                                                                    executeNonQuery connection $"ALTER TABLE {table} ADD COLUMN saved_content_reference TEXT;"

                                                                executeNonQuery connection "COMMIT;"
                                                            with ex ->
                                                                executeNonQuery connection "ROLLBACK;"
                                                                raise ex

                                                    logTrace "status_meta ensuring default row"
                                                    insertStatusMetaIfMissing connection
                                                    insertWatchJournalAppliedThroughIfMissing connection
                                                    insertLocalStatusRevisionIfMissing connection

                                                    if not (hasPersistedValidWatchJournalAppliedThroughSequenceMeta connection) then
                                                        recreate <- true
                                            with :? SqliteException as ex when ex.SqliteErrorCode = 26 ->
                                                recreate <- true
                                        with :? SqliteException as ex when ex.SqliteErrorCode = 26 ->
                                            recreate <- true

                                    if recreate then
                                        logVerbose $"Local state DB schema mismatch or corruption detected. Recreating {normalizedPath}."
                                        logTrace "recreateDatabase triggered"
                                        recreateDatabase normalizedPath

                                        do
                                            use schemaConnection = openConnection normalizedPath
                                            runSchema schemaConnection

                                        use connection = openConnection normalizedPath
                                        ensureJournalMode connection
                                        setMetaValue connection "schema_version" SchemaVersion
                                        setMetaValue connection "created_at_unix_ticks" $"{getCurrentInstant().ToUnixTimeTicks()}"
                                        insertWatchJournalAppliedThroughIfMissing connection

                                        if not (hasPersistedValidWatchJournalAppliedThroughSequenceMeta connection) then
                                            raise (InvalidDataException($"{WatchJournalAppliedThroughSequenceMetaKey} default could not be stored."))

                                        logTrace "status_meta ensuring default row"
                                        insertStatusMetaIfMissing connection
                                        insertLocalStatusRevisionIfMissing connection
                                })

                        initializedDbs[normalizedPath] <- true
                finally
                    semaphore.Release() |> ignore
        }

    /// Reads the local Watch journal recovery watermark from LocalStateDb metadata.
    let readWatchJournalAppliedThroughSequence (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            return readWatchJournalAppliedThroughSequenceInternal connection
        }

    /// Counts non-quarantined Watch journal rows that remain beyond the durable applied boundary.
    let private countPendingWatchJournalRows (connection: SqliteConnection) appliedThroughSequence =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT COUNT(*) FROM watch_journal WHERE sequence > $applied_through AND quarantined_at_unix_ticks IS NULL;"

        command.Parameters.AddWithValue("$applied_through", appliedThroughSequence)
        |> ignore

        command.ExecuteScalar() |> Convert.ToInt64

    /// Reads unresolved durable Watch journal evidence without repairing the database before transition checks.
    let readWatchJournalPendingWorkSummary (dbPath: string) =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)

            if not (File.Exists(normalizedPath)) && not (Directory.Exists(normalizedPath)) then
                return { DbPath = normalizedPath; AppliedThroughSequence = 0L; PendingRowCount = 0L }
            else
                let missingPartialWalSidecars = missingPartialWalSidecars normalizedPath

                if missingPartialWalSidecars.Length > 0 then
                    let missingNames = String.concat ", " missingPartialWalSidecars

                    raise (InvalidDataException($"Watch journal pending-work inspection requires a complete WAL sidecar set; missing: {missingNames}."))

                let immutableSnapshot = shouldUseImmutableReadOnlySnapshot normalizedPath
                use connection = openReadOnlyConnection normalizedPath immutableSnapshot

                let schemaVersion =
                    try
                        readSchemaVersionReadOnly connection
                    with _ ->
                        None

                if
                    schemaVersion <> Some SchemaVersion
                    || not (tableExists connection "watch_journal")
                    || not (hasRequiredWatchJournalShape connection)
                    || not (hasPersistedValidWatchJournalAppliedThroughSequenceMeta connection)
                then
                    raise (
                        InvalidDataException(
                            "Watch journal pending-work inspection requires readable journal schema and applied-boundary metadata; run grace doctor or a writable command to repair local state."
                        )
                    )

                let appliedThroughSequence = readWatchJournalAppliedThroughSequenceInternal connection
                let pendingRowCount = countPendingWatchJournalRows connection appliedThroughSequence

                return { DbPath = normalizedPath; AppliedThroughSequence = appliedThroughSequence; PendingRowCount = pendingRowCount }
        }

    /// Reads unresolved durable Watch journal evidence for branch transition trust checks that must fail closed.
    let readWatchJournalPendingWorkSummaryForTransitionCheck (dbPath: string) =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)

            if not (File.Exists(normalizedPath)) && not (Directory.Exists(normalizedPath)) then
                return
                    raise (
                        InvalidDataException(
                            "Watch journal pending-work inspection requires a readable local state database; the local-state database is missing."
                        )
                    )
            else
                return! readWatchJournalPendingWorkSummary normalizedPath
        }

    /// Reads a bounded diagnostic snapshot of the durable Watch journal.
    let readWatchJournalSnapshot (dbPath: string) (stateFilter: string) (pathFilter: string option) (limit: int) =
        task {
            if limit < 1 then
                invalidArg (nameof limit) "Watch journal limit must be greater than zero."

            let normalizedPath = Path.GetFullPath(dbPath)
            let inspection = inspectReadOnly normalizedPath

            if not inspection.OpenedReadOnly then
                let detail =
                    inspection.OpenError
                    |> Option.defaultValue "local state database does not exist or could not be opened read-only."

                raise (InvalidDataException($"Watch journal diagnostics require a readable local state database: {detail}"))

            if
                inspection.SchemaVersion <> Some SchemaVersion
                || inspection.MissingRequiredTables.Length > 0
                || inspection.MissingRequiredIndexes.Length > 0
                || inspection.WatchJournalShapeValid <> Some true
                || inspection.WatchJournalAppliedThroughMetadataValid <> Some true
            then
                raise (
                    InvalidDataException(
                        "Watch journal diagnostics require a healthy local state database; run grace doctor or a writable command to repair local state."
                    )
                )

            let immutableSnapshot = shouldUseImmutableReadOnlySnapshot normalizedPath
            use connection = openReadOnlyConnection normalizedPath immutableSnapshot
            let appliedThroughSequence = readWatchJournalAppliedThroughSequenceInternal connection
            let allocatedSequence = readAllocatedWatchJournalSequence connection
            let totalRows = countWatchJournalRows connection
            let normalizedStateFilter = normalizeWatchJournalStateFilter stateFilter

            let normalizedPathFilter =
                pathFilter
                |> Option.bind (fun value -> if String.IsNullOrWhiteSpace(value) then None else Some(value.Trim()))
                |> Option.map normalizeFilePath

            use command = connection.CreateCommand()

            let whereClauses = List<string>()

            match normalizedStateFilter with
            | "applied" ->
                whereClauses.Add("sequence <= $applied_through")
                whereClauses.Add("quarantined_at_unix_ticks IS NULL")

                command.Parameters.AddWithValue("$applied_through", appliedThroughSequence)
                |> ignore
            | "pending" ->
                whereClauses.Add("sequence > $applied_through")
                whereClauses.Add("quarantined_at_unix_ticks IS NULL")

                command.Parameters.AddWithValue("$applied_through", appliedThroughSequence)
                |> ignore
            | "quarantined" -> whereClauses.Add("quarantined_at_unix_ticks IS NOT NULL")
            | _ -> ()

            match normalizedPathFilter with
            | Some filter ->
                // SQLite's lower() changes only A to Z, so SQL calls the .NET comparison. It stays in the WHERE clause so LIMIT counts only matching rows.
                connection.CreateFunction("grace_path_matches", Func<string, bool>(watchJournalPathMatches filter), true)
                whereClauses.Add("grace_path_matches(relative_path)")
            | None -> ()

            let whereSql =
                if whereClauses.Count = 0 then
                    String.Empty
                else
                    let joinedWhereClauses = String.Join(" AND ", whereClauses)
                    $" WHERE {joinedWhereClauses}"

            command.CommandText <-
                $"SELECT sequence, created_at_unix_ticks, difference_type, entry_type, relative_path, quarantined_at_unix_ticks, quarantine_reason FROM watch_journal{whereSql} ORDER BY sequence DESC LIMIT $limit;"

            command.Parameters.AddWithValue("$limit", limit) |> ignore

            use reader = command.ExecuteReader()
            let rows = ResizeArray<WatchJournalRow>()

            /// Reads journal payload text for diagnostics without trusting SQLite dynamic typing.
            let readDiagnosticText ordinal fieldName =
                if reader.IsDBNull(ordinal) then
                    $"<missing {fieldName}>"
                else
                    match reader.GetValue(ordinal) with
                    | :? string as value -> value
                    | _ -> $"<non-text {fieldName}>"

            /// Reads optional journal payload text for diagnostics without throwing on malformed local rows.
            let readOptionalDiagnosticText ordinal fieldName =
                if reader.IsDBNull(ordinal) then
                    None
                else
                    match reader.GetValue(ordinal) with
                    | :? string as value -> Some value
                    | _ -> Some $"<non-text {fieldName}>"

            while reader.Read() do
                let sequence = reader.GetInt64(0)

                let state =
                    if not (reader.IsDBNull(5)) then Quarantined
                    elif sequence <= appliedThroughSequence then Applied
                    else Pending

                let row =
                    {
                        Sequence = sequence
                        CreatedAtUnixTicks = reader.GetInt64(1)
                        State = state
                        DifferenceType = readDiagnosticText 2 "difference_type"
                        EntryType = readDiagnosticText 3 "entry_type"
                        RelativePath = readOptionalDiagnosticText 4 "relative_path"
                        QuarantineReason = readOptionalDiagnosticText 6 "quarantine_reason"
                    }

                if watchJournalRowMatches normalizedStateFilter normalizedPathFilter row then
                    rows.Add(row)

            return
                {
                    DbPath = normalizedPath
                    AppliedThroughSequence = appliedThroughSequence
                    AllocatedSequence = allocatedSequence
                    TotalRows = totalRows
                    RowCount = rows.Count
                    StateFilter = normalizedStateFilter
                    PathFilter = normalizedPathFilter
                    Limit = limit
                    Rows = rows |> Seq.toArray
                }
        }

    /// Clears only the durable Watch journal rows, allocation metadata, and recovery watermark.
    let clearWatchJournal (dbPath: string) =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)

            if not (File.Exists(normalizedPath)) && not (Directory.Exists(normalizedPath)) then
                return
                    {
                        DbPath = normalizedPath
                        RowsDeleted = 0L
                        AppliedThroughSequenceBefore = 0L
                        AppliedThroughSequenceAfter = 0L
                        AllocatedSequenceBefore = 0L
                        AllocatedSequenceAfter = 0L
                    }
            else
                let mutable result = None

                do!
                    executeWithRetry (fun () ->
                        task {
                            use connection = openConnection normalizedPath
                            ensureWatchJournalClearSchema connection
                            executeNonQuery connection "BEGIN IMMEDIATE;"
                            let mutable committed = false

                            try
                                let rowsBefore = countWatchJournalRows connection
                                let appliedBefore = readWatchJournalAppliedThroughSequenceForClear connection
                                let allocatedBefore = readAllocatedWatchJournalSequenceForClear connection

                                executeNonQuery connection "DELETE FROM watch_journal;"
                                executeNonQuery connection "DELETE FROM sqlite_sequence WHERE name = 'watch_journal';"
                                resetWatchJournalAppliedThroughSequenceForClear connection

                                let rowsAfter = countWatchJournalRows connection
                                let appliedAfter = readWatchJournalAppliedThroughSequenceInternal connection
                                let allocatedAfter = readAllocatedWatchJournalSequenceForClear connection

                                executeNonQuery connection "COMMIT;"
                                committed <- true

                                result <-
                                    Some
                                        {
                                            DbPath = normalizedPath
                                            RowsDeleted = rowsBefore - rowsAfter
                                            AppliedThroughSequenceBefore = appliedBefore
                                            AppliedThroughSequenceAfter = appliedAfter
                                            AllocatedSequenceBefore = allocatedBefore
                                            AllocatedSequenceAfter = allocatedAfter
                                        }
                            finally
                                if not committed then
                                    try
                                        executeNonQuery connection "ROLLBACK;"
                                    with _ ->
                                        ()
                        })

                match result with
                | Some result -> return result
                | None -> return failwith "Watch journal clear did not produce a result."
        }

    /// Appends replayable normalized Watch observations before the corresponding status application begins.
    let appendWatchJournalObservations (dbPath: string) (observations: IEnumerable<WatchJournalObservation>) =
        task {
            let observationArray = observations |> Seq.toArray

            if observationArray.Length = 0 then
                return Array.empty<int64>
            else
                do! ensureDbInitialized dbPath
                let mutable sequences = Array.empty<int64>

                do!
                    executeWithRetry (fun () ->
                        task {
                            use connection = openConnection dbPath
                            executeNonQuery connection "BEGIN IMMEDIATE;"
                            let mutable committed = false

                            try
                                use command = connection.CreateCommand()

                                command.CommandText <-
                                    "INSERT INTO watch_journal (created_at_unix_ticks, repository_id, branch_id, workspace_root, watch_root, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, watch_mode, difference_type, entry_type, relative_path) VALUES ($created_at, $repository_id, $branch_id, $workspace_root, $watch_root, $root_directory_version_id, $root_directory_sha256_hash, $root_directory_blake3_hash, $watch_mode, $difference_type, $entry_type, $relative_path) RETURNING sequence;"

                                command.Parameters.Add("$created_at", SqliteType.Integer) |> ignore

                                command.Parameters.Add("$repository_id", SqliteType.Text) |> ignore

                                command.Parameters.Add("$branch_id", SqliteType.Text) |> ignore

                                command.Parameters.Add("$workspace_root", SqliteType.Text) |> ignore

                                command.Parameters.Add("$watch_root", SqliteType.Text) |> ignore

                                command.Parameters.Add("$root_directory_version_id", SqliteType.Text) |> ignore

                                command.Parameters.Add("$root_directory_sha256_hash", SqliteType.Text) |> ignore

                                command.Parameters.Add("$root_directory_blake3_hash", SqliteType.Text) |> ignore

                                command.Parameters.Add("$watch_mode", SqliteType.Text) |> ignore

                                command.Parameters.Add("$difference_type", SqliteType.Text) |> ignore

                                command.Parameters.Add("$entry_type", SqliteType.Text) |> ignore

                                command.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                let appendedSequences = ResizeArray<int64>()

                                for observation in observationArray do
                                    command.Parameters["$created_at"].Value <- getCurrentInstant().ToUnixTimeTicks()
                                    command.Parameters["$repository_id"].Value <- observation.Scope.RepositoryId.ToString()
                                    command.Parameters["$branch_id"].Value <- observation.Scope.BranchId.ToString()
                                    command.Parameters["$workspace_root"].Value <- observation.Scope.WorkspaceRoot
                                    command.Parameters["$watch_root"].Value <- observation.Scope.WatchRoot
                                    command.Parameters["$root_directory_version_id"].Value <- observation.Scope.RootDirectoryId.ToString()
                                    command.Parameters["$root_directory_sha256_hash"].Value <- string observation.Scope.RootDirectorySha256Hash
                                    command.Parameters["$root_directory_blake3_hash"].Value <- string observation.Scope.RootDirectoryBlake3Hash
                                    command.Parameters["$watch_mode"].Value <- observation.Scope.WatchMode
                                    command.Parameters["$difference_type"].Value <- getDiscriminatedUnionCaseName observation.DifferenceType
                                    command.Parameters["$entry_type"].Value <- getDiscriminatedUnionCaseName observation.EntryType
                                    command.Parameters["$relative_path"].Value <- string observation.RelativePath
                                    appendedSequences.Add(Convert.ToInt64(command.ExecuteScalar()))

                                executeNonQuery connection "COMMIT;"
                                committed <- true
                                sequences <- appendedSequences.ToArray()
                            finally
                                if not committed then
                                    try
                                        executeNonQuery connection "ROLLBACK;"
                                    with _ ->
                                        ()
                        })

                return sequences
        }

    /// Parses a durable journal difference type only when it matches the normalized Watch payload contract.
    let private tryParseWatchJournalDifferenceType value =
        match value with
        | "Add" -> Some DifferenceType.Add
        | "Change" -> Some DifferenceType.Change
        | "Delete" -> Some DifferenceType.Delete
        | _ -> None

    /// Parses a durable journal entry type only when it matches the normalized Watch payload contract.
    let private tryParseWatchJournalEntryType value =
        match value with
        | "Directory" -> Some FileSystemEntryType.Directory
        | "File" -> Some FileSystemEntryType.File
        | _ -> None

    /// Normalizes filesystem roots stored in journal identity fields before comparing startup compatibility.
    let private tryNormalizeWatchJournalRoot value =
        try
            if String.IsNullOrWhiteSpace(value) then
                Ok String.Empty
            else
                Ok(Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        with ex ->
            Error ex.Message

    /// Uses repository path rules when comparing workspace and watch roots from durable journal rows.
    let private tryWatchJournalRootEquals comparison expected actual =
        match tryNormalizeWatchJournalRoot expected, tryNormalizeWatchJournalRoot actual with
        | Ok normalizedExpected, Ok normalizedActual -> Ok(String.Equals(normalizedExpected, normalizedActual, comparison))
        | Error reason, _
        | _, Error reason -> Error reason

    /// Rejects persisted relative paths that would escape the current watch root or use non-canonical replay spelling.
    let private tryFindWatchJournalRelativePathIncompatibility watchRoot comparison relativePath =
        try
            if String.IsNullOrWhiteSpace(relativePath) then
                Some "invalid relative path"
            elif Path.IsPathRooted(relativePath) then
                Some "invalid relative path"
            else
                match tryNormalizeWatchJournalRoot watchRoot with
                | Error _ -> Some "invalid watch root"
                | Ok normalizedWatchRoot ->
                    let candidatePath =
                        Path.GetFullPath(Path.Combine(normalizedWatchRoot, relativePath)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

                    let rootWithSeparator = normalizedWatchRoot + string Path.DirectorySeparatorChar

                    if String.Equals(candidatePath, normalizedWatchRoot, comparison) then
                        Some "watch root path cannot be replayed as a status difference"
                    elif candidatePath.StartsWith(rootWithSeparator, comparison) then
                        let canonicalRelativePath =
                            Path
                                .GetRelativePath(normalizedWatchRoot, candidatePath)
                                .Replace(Path.DirectorySeparatorChar, '/')
                                .Replace(Path.AltDirectorySeparatorChar, '/')

                        let normalizedRelativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/')

                        if String.Equals(normalizedRelativePath, canonicalRelativePath, StringComparison.Ordinal) then
                            None
                        else
                            Some "relative path is not canonical"
                    else
                        Some "relative path escapes watch root"
        with _ ->
            Some "invalid relative path"

    /// Checks whether a durable Watch replay path names the repository root instead of a child path.
    let private isWatchJournalRootRelativePath (relativePath: string) =
        let trimmedPath = relativePath.Trim()

        String.Equals(trimmedPath, ".", StringComparison.Ordinal)

    /// Checks whether a durable Watch replay path uses directory-target spelling that file rows cannot consume.
    let private isWatchJournalDirectoryShapedRelativePath (relativePath: string) =
        relativePath.EndsWith(string Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || relativePath.EndsWith(string Path.AltDirectorySeparatorChar, StringComparison.Ordinal)

    /// Applies the Watch startup replay shape table that is independent of current filesystem state.
    let private tryFindWatchJournalReplayShapeIncompatibility differenceType entryType (relativePath: string) =
        match tryParseWatchJournalDifferenceType differenceType, tryParseWatchJournalEntryType entryType with
        | Some differenceType, Some entryType ->
            if isWatchJournalRootRelativePath relativePath then
                Some "watch root path cannot be replayed as a status difference"
            else
                match entryType, differenceType with
                | FileSystemEntryType.Directory, DifferenceType.Change -> Some "directory change rows are not emitted by Watch startup scan"
                | FileSystemEntryType.File, _ when isWatchJournalDirectoryShapedRelativePath relativePath ->
                    Some "file replay row targets a directory-shaped path"
                | FileSystemEntryType.File, (DifferenceType.Add | DifferenceType.Change | DifferenceType.Delete)
                | FileSystemEntryType.Directory, (DifferenceType.Add | DifferenceType.Delete) -> None
        | _ -> None

    /// Reads a nullable journal text field without trusting SQLite's dynamic type coercion.
    let private tryReadNullableJournalText (reader: SqliteDataReader) ordinal fieldName =
        if reader.IsDBNull(ordinal) then
            Ok None
        else
            match reader.GetValue(ordinal) with
            | :? string as value -> Ok(Some value)
            | _ -> Error $"non-text {fieldName}"

    /// Reads a required replay payload text field before parsing the row's Watch semantics.
    let private tryReadRequiredJournalText (reader: SqliteDataReader) ordinal fieldName =
        if reader.IsDBNull(ordinal) then
            Error $"missing {fieldName}"
        else
            match reader.GetValue(ordinal) with
            | :? string as value -> Ok value
            | _ -> Error $"non-text {fieldName}"

    /// Provides diagnostic text for rows already quarantined because their payload cannot be trusted.
    let private readJournalDiagnosticText (reader: SqliteDataReader) ordinal fieldName =
        match tryReadRequiredJournalText reader ordinal fieldName with
        | Ok value -> value
        | Error reason -> $"<{reason}>"

    /// Provides optional diagnostic text for rows already quarantined because their payload cannot be trusted.
    let private readOptionalJournalDiagnosticText (reader: SqliteDataReader) ordinal fieldName =
        match tryReadNullableJournalText reader ordinal fieldName with
        | Ok value -> value
        | Error reason -> Some $"<{reason}>"

    /// Builds a diagnostic row for a startup quarantine decision.
    let private quarantinedJournalRowFromReader appliedThroughSequence (reader: SqliteDataReader) =
        let sequence = reader.GetInt64(0)

        {
            Sequence = sequence
            CreatedAtUnixTicks = reader.GetInt64(1)
            State = Quarantined
            DifferenceType = readJournalDiagnosticText reader 10 "difference_type"
            EntryType = readJournalDiagnosticText reader 11 "entry_type"
            RelativePath = readOptionalJournalDiagnosticText reader 12 "relative_path"
            QuarantineReason = readOptionalJournalDiagnosticText reader 14 "quarantine_reason"
        }

    /// Reads the identity and payload fields needed to classify one startup replay row.
    let private tryReadWatchJournalReplayFields (reader: SqliteDataReader) =
        match
            tryReadNullableJournalText reader 2 "repository_id",
            tryReadNullableJournalText reader 3 "branch_id",
            tryReadNullableJournalText reader 4 "workspace_root",
            tryReadNullableJournalText reader 5 "watch_root",
            tryReadNullableJournalText reader 6 "root_directory_version_id",
            tryReadNullableJournalText reader 7 "root_directory_sha256_hash",
            tryReadNullableJournalText reader 8 "root_directory_blake3_hash",
            tryReadNullableJournalText reader 9 "watch_mode",
            tryReadRequiredJournalText reader 10 "difference_type",
            tryReadRequiredJournalText reader 11 "entry_type",
            tryReadRequiredJournalText reader 12 "relative_path"
        with
        | Ok repositoryId,
          Ok branchId,
          Ok workspaceRoot,
          Ok watchRoot,
          Ok rootDirectoryId,
          Ok rootDirectorySha256Hash,
          Ok rootDirectoryBlake3Hash,
          Ok watchMode,
          Ok differenceType,
          Ok entryType,
          Ok relativePath ->
            Ok(
                repositoryId,
                branchId,
                workspaceRoot,
                watchRoot,
                rootDirectoryId,
                rootDirectorySha256Hash,
                rootDirectoryBlake3Hash,
                watchMode,
                differenceType,
                entryType,
                relativePath
            )
        | Error reason, _, _, _, _, _, _, _, _, _, _
        | _, Error reason, _, _, _, _, _, _, _, _, _
        | _, _, Error reason, _, _, _, _, _, _, _, _
        | _, _, _, Error reason, _, _, _, _, _, _, _
        | _, _, _, _, Error reason, _, _, _, _, _, _
        | _, _, _, _, _, Error reason, _, _, _, _, _
        | _, _, _, _, _, _, Error reason, _, _, _, _
        | _, _, _, _, _, _, _, Error reason, _, _, _
        | _, _, _, _, _, _, _, _, Error reason, _, _
        | _, _, _, _, _, _, _, _, _, Error reason, _
        | _, _, _, _, _, _, _, _, _, _, Error reason -> Error reason

    /// Explains why an unapplied row cannot be trusted for startup replay in the current repository scope.
    let private tryFindWatchJournalReplayIncompatibility (scope: WatchJournalScope) row =
        let (repositoryId,
             branchId,
             workspaceRoot,
             watchRoot,
             rootDirectoryId,
             rootDirectorySha256Hash,
             rootDirectoryBlake3Hash,
             watchMode,
             differenceType,
             entryType,
             relativePath) =
            row

        let checks =
            [|
                match repositoryId with
                | Some value when String.Equals(value, scope.RepositoryId.ToString(), StringComparison.OrdinalIgnoreCase) -> None
                | Some _ -> Some "wrong repository"
                | None -> Some "missing repository identity"

                match branchId with
                | Some value when String.Equals(value, scope.BranchId.ToString(), StringComparison.OrdinalIgnoreCase) -> None
                | Some _ -> Some "wrong branch"
                | None -> Some "missing branch identity"

                match workspaceRoot with
                | Some value ->
                    match tryWatchJournalRootEquals scope.PathComparison scope.WorkspaceRoot value with
                    | Ok true -> None
                    | Ok false -> Some "wrong workspace root"
                    | Error _ -> Some "invalid workspace root"
                | None -> Some "missing workspace root"

                match watchRoot with
                | Some value ->
                    match tryWatchJournalRootEquals scope.PathComparison scope.WatchRoot value with
                    | Ok true -> None
                    | Ok false -> Some "wrong watch root"
                    | Error _ -> Some "invalid watch root"
                | None -> Some "missing watch root"

                match rootDirectoryId with
                | Some value when String.Equals(value, scope.RootDirectoryId.ToString(), StringComparison.OrdinalIgnoreCase) -> None
                | Some _ -> Some "failed root continuity"
                | None -> Some "missing root continuity"

                match rootDirectorySha256Hash with
                | Some value when String.Equals(value, string scope.RootDirectorySha256Hash, StringComparison.OrdinalIgnoreCase) -> None
                | Some _ -> Some "failed root SHA-256 continuity"
                | None -> Some "missing root SHA-256 continuity"

                match rootDirectoryBlake3Hash with
                | Some value when String.Equals(value, string scope.RootDirectoryBlake3Hash, StringComparison.OrdinalIgnoreCase) -> None
                | Some _ -> Some "failed root hash continuity"
                | None -> Some "missing root hash continuity"

                match watchMode with
                | Some value when String.Equals(value, scope.WatchMode, StringComparison.Ordinal) -> None
                | Some _ -> Some "wrong watch mode"
                | None -> Some "missing watch mode"

                if tryParseWatchJournalDifferenceType differenceType |> Option.isSome then
                    None
                else
                    Some "invalid difference type"

                if tryParseWatchJournalEntryType entryType |> Option.isSome then
                    None
                else
                    Some "invalid entry type"

                tryFindWatchJournalReplayShapeIncompatibility differenceType entryType relativePath

                tryFindWatchJournalRelativePathIncompatibility scope.WatchRoot scope.PathComparison relativePath
            |]

        checks |> Array.tryPick id

    /// Records one Watch lifecycle event as non-replayable diagnostics.
    let recordWatchLifecycleEvent (dbPath: string) (event: WatchLifecycleEvent) =
        task {
            do! ensureDbInitialized dbPath

            do!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath

                        executeNonQueryWithParams connection watchLifecycleEventInsertSql (fun parameters ->
                            parameters.AddWithValue("$created_at", getCurrentInstant().ToUnixTimeTicks())
                            |> ignore

                            parameters.AddWithValue("$repository_id", event.Scope.RepositoryId.ToString())
                            |> ignore

                            parameters.AddWithValue("$branch_id", event.Scope.BranchId.ToString()) |> ignore

                            parameters.AddWithValue("$workspace_root", event.Scope.WorkspaceRoot) |> ignore

                            parameters.AddWithValue("$watch_root", event.Scope.WatchRoot) |> ignore

                            parameters.AddWithValue("$root_directory_version_id", event.Scope.RootDirectoryId.ToString())
                            |> ignore

                            parameters.AddWithValue("$root_directory_sha256_hash", string event.Scope.RootDirectorySha256Hash)
                            |> ignore

                            parameters.AddWithValue("$root_directory_blake3_hash", string event.Scope.RootDirectoryBlake3Hash)
                            |> ignore

                            parameters.AddWithValue("$watch_mode", event.Scope.WatchMode) |> ignore

                            parameters.AddWithValue("$event_type", event.EventType) |> ignore

                            parameters.AddWithValue("$message", event.Message) |> ignore)
                    })
        }

    /// Classifies unapplied startup journal rows after reconciliation and quarantines rows that cannot be replayed safely.
    let recoverWatchJournalForStartup (dbPath: string) (scope: WatchJournalScope) =
        task {
            do! ensureDbInitialized dbPath
            let normalizedPath = Path.GetFullPath(dbPath)
            let mutable result = None

            do!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection normalizedPath
                        executeNonQuery connection "BEGIN IMMEDIATE;"
                        let mutable committed = false

                        try
                            let appliedThroughSequence = readWatchJournalAppliedThroughSequenceInternal connection

                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "SELECT sequence, created_at_unix_ticks, repository_id, branch_id, workspace_root, watch_root, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, watch_mode, difference_type, entry_type, relative_path, quarantined_at_unix_ticks, quarantine_reason FROM watch_journal WHERE sequence > $applied_through AND quarantined_at_unix_ticks IS NULL ORDER BY sequence ASC;"

                            command.Parameters.AddWithValue("$applied_through", appliedThroughSequence)
                            |> ignore

                            use reader = command.ExecuteReader()
                            let compatibleRows = ResizeArray<WatchJournalPendingReplay>()
                            let rowsToQuarantine = ResizeArray<int64 * string>()

                            while reader.Read() do
                                let sequence = reader.GetInt64(0)

                                match tryReadWatchJournalReplayFields reader with
                                | Error reason -> rowsToQuarantine.Add(sequence, reason)
                                | Ok rowIdentity ->
                                    try
                                        match tryFindWatchJournalReplayIncompatibility scope rowIdentity with
                                        | Some reason -> rowsToQuarantine.Add(sequence, reason)
                                        | None ->
                                            let (_, _, _, _, _, _, _, _, differenceTypeValue, entryTypeValue, relativePath) = rowIdentity

                                            compatibleRows.Add(
                                                {
                                                    Sequence = sequence
                                                    DifferenceType = tryParseWatchJournalDifferenceType differenceTypeValue |> Option.get
                                                    EntryType = tryParseWatchJournalEntryType entryTypeValue |> Option.get
                                                    RelativePath = RelativePath relativePath
                                                }
                                            )
                                    with :? InvalidOperationException as ex ->
                                        rowsToQuarantine.Add(sequence, ex.Message)

                            reader.Close()

                            if rowsToQuarantine.Count > 0 then
                                use quarantineCommand = connection.CreateCommand()

                                quarantineCommand.CommandText <-
                                    "UPDATE watch_journal SET quarantined_at_unix_ticks = $quarantined_at, quarantine_reason = $reason WHERE sequence = $sequence AND quarantined_at_unix_ticks IS NULL;"

                                quarantineCommand.Parameters.Add("$quarantined_at", SqliteType.Integer)
                                |> ignore

                                quarantineCommand.Parameters.Add("$reason", SqliteType.Text) |> ignore

                                quarantineCommand.Parameters.Add("$sequence", SqliteType.Integer) |> ignore

                                for sequence, reason in rowsToQuarantine do
                                    quarantineCommand.Parameters["$quarantined_at"].Value <- getCurrentInstant().ToUnixTimeTicks()
                                    quarantineCommand.Parameters["$reason"].Value <- reason
                                    quarantineCommand.Parameters["$sequence"].Value <- sequence
                                    quarantineCommand.ExecuteNonQuery() |> ignore

                                let mutable candidate = appliedThroughSequence + 1L
                                let mutable targetSequence = appliedThroughSequence

                                while isWatchJournalSequenceQuarantined connection candidate do
                                    targetSequence <- candidate
                                    candidate <- candidate + 1L

                                if targetSequence > appliedThroughSequence then
                                    setMetaValue connection WatchJournalAppliedThroughSequenceMetaKey $"{targetSequence}"

                                executeNonQueryWithParams connection watchLifecycleEventInsertSql (fun parameters ->
                                    parameters.AddWithValue("$created_at", getCurrentInstant().ToUnixTimeTicks())
                                    |> ignore

                                    parameters.AddWithValue("$repository_id", scope.RepositoryId.ToString())
                                    |> ignore

                                    parameters.AddWithValue("$branch_id", scope.BranchId.ToString()) |> ignore

                                    parameters.AddWithValue("$workspace_root", scope.WorkspaceRoot) |> ignore

                                    parameters.AddWithValue("$watch_root", scope.WatchRoot) |> ignore

                                    parameters.AddWithValue("$root_directory_version_id", scope.RootDirectoryId.ToString())
                                    |> ignore

                                    parameters.AddWithValue("$root_directory_sha256_hash", string scope.RootDirectorySha256Hash)
                                    |> ignore

                                    parameters.AddWithValue("$root_directory_blake3_hash", string scope.RootDirectoryBlake3Hash)
                                    |> ignore

                                    parameters.AddWithValue("$watch_mode", scope.WatchMode) |> ignore

                                    parameters.AddWithValue("$event_type", "startup-quarantine") |> ignore

                                    parameters.AddWithValue(
                                        "$message",
                                        $"Quarantined {rowsToQuarantine.Count} incompatible Watch journal rows before replay."
                                    )
                                    |> ignore)

                            use quarantinedCommand = connection.CreateCommand()

                            quarantinedCommand.CommandText <-
                                "SELECT sequence, created_at_unix_ticks, repository_id, branch_id, workspace_root, watch_root, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, watch_mode, difference_type, entry_type, relative_path, quarantined_at_unix_ticks, quarantine_reason FROM watch_journal WHERE sequence > $applied_through AND quarantined_at_unix_ticks IS NOT NULL ORDER BY sequence ASC;"

                            quarantinedCommand.Parameters.AddWithValue("$applied_through", appliedThroughSequence)
                            |> ignore

                            use quarantinedReader = quarantinedCommand.ExecuteReader()
                            let quarantinedRows = ResizeArray<WatchJournalRow>()

                            while quarantinedReader.Read() do
                                quarantinedRows.Add(quarantinedJournalRowFromReader appliedThroughSequence quarantinedReader)

                            executeNonQuery connection "COMMIT;"
                            committed <- true

                            result <-
                                Some
                                    {
                                        DbPath = normalizedPath
                                        AppliedThroughSequence = appliedThroughSequence
                                        CompatibleReplayRows = compatibleRows.ToArray()
                                        QuarantinedRows = quarantinedRows.ToArray()
                                    }
                        finally
                            if not committed then
                                try
                                    executeNonQuery connection "ROLLBACK;"
                                with _ ->
                                    ()
                    })

            return
                match result with
                | Some value -> value
                | None -> failwith "Watch journal startup recovery did not produce a result."
        }

    /// Quarantines known-stale Watch journal rows and advances the startup replay boundary through contiguous terminal rows.
    let quarantineWatchJournalSequences (dbPath: string) (sequences: IEnumerable<int64>) reason =
        task {
            let sequenceSet = sequences |> Seq.filter (fun sequence -> sequence > 0L) |> HashSet<int64>

            if sequenceSet.Count = 0 then
                return 0L
            else
                do! ensureDbInitialized dbPath
                let normalizedPath = Path.GetFullPath(dbPath)
                let mutable advancedThrough = 0L

                do!
                    executeWithRetry (fun () ->
                        task {
                            use connection = openConnection normalizedPath
                            executeNonQuery connection "BEGIN IMMEDIATE;"
                            let mutable committed = false

                            try
                                let currentSequence = readWatchJournalAppliedThroughSequenceInternal connection
                                let quarantineAt = getCurrentInstant().ToUnixTimeTicks()

                                use quarantineCommand = connection.CreateCommand()

                                quarantineCommand.CommandText <-
                                    "UPDATE watch_journal SET quarantined_at_unix_ticks = $quarantined_at, quarantine_reason = $reason WHERE sequence = $sequence AND sequence > $applied_through AND quarantined_at_unix_ticks IS NULL;"

                                quarantineCommand.Parameters.Add("$quarantined_at", SqliteType.Integer)
                                |> ignore

                                quarantineCommand.Parameters.Add("$reason", SqliteType.Text) |> ignore

                                quarantineCommand.Parameters.Add("$sequence", SqliteType.Integer) |> ignore

                                quarantineCommand.Parameters.Add("$applied_through", SqliteType.Integer)
                                |> ignore

                                for sequence in sequenceSet do
                                    quarantineCommand.Parameters["$quarantined_at"].Value <- quarantineAt
                                    quarantineCommand.Parameters["$reason"].Value <- reason
                                    quarantineCommand.Parameters["$sequence"].Value <- sequence
                                    quarantineCommand.Parameters["$applied_through"].Value <- currentSequence
                                    quarantineCommand.ExecuteNonQuery() |> ignore

                                let mutable candidate = currentSequence + 1L
                                let mutable targetSequence = currentSequence

                                while isWatchJournalSequenceQuarantined connection candidate do
                                    targetSequence <- candidate
                                    candidate <- candidate + 1L

                                if targetSequence > currentSequence then
                                    setMetaValue connection WatchJournalAppliedThroughSequenceMetaKey $"{targetSequence}"

                                executeNonQuery connection "COMMIT;"
                                committed <- true
                                advancedThrough <- targetSequence
                            finally
                                if not committed then
                                    try
                                        executeNonQuery connection "ROLLBACK;"
                                    with _ ->
                                        ()
                        })

                return advancedThrough
        }

    /// Advances the Watch journal watermark only across applied sequences that are contiguous from the current boundary.
    let advanceWatchJournalAppliedThroughContiguousSequences (dbPath: string) (appliedSequences: IEnumerable<int64>) =
        task {
            let appliedSequenceSet = appliedSequences |> Seq.filter (fun sequence -> sequence > 0L) |> HashSet<int64>

            if appliedSequenceSet.Count = 0 then
                return 0L
            else
                do! ensureDbInitialized dbPath
                let mutable advancedThrough = 0L

                do!
                    executeWithRetry (fun () ->
                        task {
                            use connection = openConnection dbPath
                            executeNonQuery connection "BEGIN IMMEDIATE;"
                            let mutable committed = false

                            try
                                let currentSequence = readWatchJournalAppliedThroughSequenceInternal connection
                                let mutable candidate = currentSequence + 1L
                                let mutable targetSequence = currentSequence

                                while appliedSequenceSet.Contains(candidate)
                                      || isWatchJournalSequenceQuarantined connection candidate do
                                    targetSequence <- candidate
                                    candidate <- candidate + 1L

                                if targetSequence > currentSequence then
                                    let allocatedSequence = readAllocatedWatchJournalSequence connection

                                    if targetSequence > allocatedSequence then
                                        invalidOp
                                            $"Applied-through sequence cannot advance to {targetSequence} because the Watch journal has only allocated through {allocatedSequence}."

                                    setMetaValue connection WatchJournalAppliedThroughSequenceMetaKey $"{targetSequence}"

                                executeNonQuery connection "COMMIT;"
                                committed <- true
                                advancedThrough <- targetSequence
                            finally
                                if not committed then
                                    try
                                        executeNonQuery connection "ROLLBACK;"
                                    with _ ->
                                        ()
                        })

                return advancedThrough
        }

    /// Persists the local Watch journal recovery watermark without changing journal rows.
    let setWatchJournalAppliedThroughSequence (dbPath: string) (sequence: int64) =
        task {
            if sequence < 0L then
                invalidArg (nameof sequence) "Applied-through sequence must be greater than or equal to zero."

            do! ensureDbInitialized dbPath

            return!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        executeNonQuery connection "BEGIN IMMEDIATE;"
                        let mutable committed = false

                        try
                            let currentSequence = readWatchJournalAppliedThroughSequenceInternal connection

                            if sequence < currentSequence then
                                invalidOp $"Applied-through sequence cannot move backward from {currentSequence} to {sequence}."

                            let allocatedSequence = readAllocatedWatchJournalSequence connection

                            if sequence > allocatedSequence then
                                invalidOp
                                    $"Applied-through sequence cannot advance to {sequence} because the Watch journal has only allocated through {allocatedSequence}."

                            setMetaValue connection WatchJournalAppliedThroughSequenceMetaKey $"{sequence}"
                            executeNonQuery connection "COMMIT;"
                            committed <- true
                        finally
                            if not committed then
                                try
                                    executeNonQuery connection "ROLLBACK;"
                                with _ ->
                                    ()
                    })
        }

    /// Prunes applied Watch journal rows while keeping a small diagnostic tail behind the watermark.
    let pruneWatchJournalRetention (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath

            return!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        let appliedThroughSequence = readWatchJournalAppliedThroughSequenceInternal connection

                        let pruneThroughSequence = max 0L (appliedThroughSequence - WatchJournalRetainedAppliedRows)

                        if pruneThroughSequence > 0L then
                            executeNonQueryWithParams connection "DELETE FROM watch_journal WHERE sequence <= $sequence;" (fun parameters ->
                                parameters.AddWithValue("$sequence", pruneThroughSequence) |> ignore)
                    })
        }

    /// Models status meta values passed between the parser and local state db handlers.
    type StatusMeta =
        {
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
            LastSuccessfulFileUpload: Instant
            LastSuccessfulDirectoryVersionUpload: Instant
        }

    /// Reads the committed local-status revision used to coalesce SQLite artifact callbacks.
    let readLocalStatusRevision (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            return readLocalStatusRevisionInternal connection
        }

    /// Reads the committed status revision without creating, migrating, or repairing local SQLite state.
    let internal readLocalStatusRevisionReadOnly (dbPath: string) =
        task {
            if not (File.Exists(dbPath)) then
                invalidOp "Local state database does not exist."

            let immutableSnapshot = shouldUseImmutableReadOnlySnapshot dbPath
            use connection = openReadOnlyConnection dbPath immutableSnapshot
            return readLocalStatusRevisionInternal connection
        }

    /// Reads status meta internal data needed by the CLI workflow.
    let private readStatusMetaInternal (connection: SqliteConnection) =
        use cmd = connection.CreateCommand()

        cmd.CommandText <-
            "SELECT root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks FROM status_meta WHERE id = 1;"

        use reader = cmd.ExecuteReader()

        if reader.Read() then
            let rootId = Guid.Parse(reader.GetString(0))
            let rootSha256Hash = reader.GetString(1)
            let rootBlake3Hash = reader.GetString(2)
            let lastFile = Instant.FromUnixTimeTicks(reader.GetInt64(3))
            let lastDir = Instant.FromUnixTimeTicks(reader.GetInt64(4))

            {
                RootDirectoryId = rootId
                RootDirectorySha256Hash = rootSha256Hash
                RootDirectoryBlake3Hash = rootBlake3Hash
                LastSuccessfulFileUpload = lastFile
                LastSuccessfulDirectoryVersionUpload = lastDir
            }
            |> Some
        else
            None

    /// Reads status meta data needed by the CLI workflow.
    let readStatusMeta (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath
            let connection = openConnection dbPath

            try
                match readStatusMetaInternal connection with
                | Some meta -> return meta
                | None ->
                    let defaultStatus = GraceStatus.Default

                    return
                        {
                            RootDirectoryId = defaultStatus.RootDirectoryId
                            RootDirectorySha256Hash = defaultStatus.RootDirectorySha256Hash
                            RootDirectoryBlake3Hash = Blake3Hash String.Empty
                            LastSuccessfulFileUpload = defaultStatus.LastSuccessfulFileUpload
                            LastSuccessfulDirectoryVersionUpload = defaultStatus.LastSuccessfulDirectoryVersionUpload
                        }
            finally
                connection.Dispose()
        }

    /// Reads root directory blake3 hash from ParseResult, local configuration, or Grace ids.
    let private getRootDirectoryBlake3Hash (graceStatus: GraceStatus) =
        let mutable rootDirectory = Unchecked.defaultof<LocalDirectoryVersion>

        if
            not (isNull graceStatus.Index)
            && graceStatus.Index.TryGetValue(graceStatus.RootDirectoryId, &rootDirectory)
        then
            rootDirectory.Blake3Hash
        elif not (String.IsNullOrWhiteSpace(string graceStatus.RootDirectoryBlake3Hash)) then
            graceStatus.RootDirectoryBlake3Hash
        else
            Blake3Hash String.Empty

    /// Carry the visible source only through the Switch that commits its filtered target.
    let private switchSource = AsyncLocal<(DirectoryVersionId * string) option>()

    /// Bind the source to this exact projection. Ordinary switches have no source mapping.
    let internal beginSwitchSource (referenceId: ReferenceId) (original: GraceStatus) (selected: GraceStatus) =
        let previous = switchSource.Value

        switchSource.Value <-
            if original.RootDirectoryId = selected.RootDirectoryId then
                None
            else
                let fields =
                    [|
                        string selected.RootDirectoryId
                        string referenceId
                        string original.RootDirectoryId
                        string original.RootDirectorySha256Hash
                        string original.RootDirectoryBlake3Hash
                    |]

                Some(selected.RootDirectoryId, System.Text.Json.JsonSerializer.Serialize fields)

        { new IDisposable with
            member _.Dispose() = switchSource.Value <- previous
        }

    /// A local mapping supplies comparison operands only. The server still checks both inputs.
    let internal readSwitchSource dbPath (rootId: DirectoryVersionId) =
        if not (File.Exists dbPath) then
            None
        else
            use connection = openReadOnlyConnection dbPath false

            match tryGetMetaValue connection "FilteredSwitchSource" with
            | None -> None
            | Some value ->
                match System.Text.Json.JsonSerializer.Deserialize<string array>(value) with
                | [| local; reference; original; sha; blake |] when local = string rootId ->
                    Some(Guid.Parse reference, Guid.Parse original, Sha256Hash sha, Blake3Hash blake)
                | [| _; _; _; _; _ |] -> None
                | _ -> invalidOp "Invalid filtered Switch source metadata."

    /// Coordinates local SQLite state for set status meta, including Grace status, object cache, or watch metadata.
    let private setStatusMeta (connection: SqliteConnection) (graceStatus: GraceStatus) =
        // This runs inside the status transaction, including incremental root changes.
        match switchSource.Value with
        | Some(id, value) when id = graceStatus.RootDirectoryId -> setMetaValue connection "FilteredSwitchSource" value
        | _ ->
            match tryGetMetaValue connection "FilteredSwitchSource" with
            | Some value when
                (System.Text.Json.JsonSerializer.Deserialize<string array>(value))[0]
                <> string graceStatus.RootDirectoryId
                ->
                executeNonQuery connection "DELETE FROM meta WHERE key = 'FilteredSwitchSource';"
            | _ -> ()

        let incomingRootDirectoryBlake3Hash = getRootDirectoryBlake3Hash graceStatus

        let statusHasRootIdentity =
            graceStatus.RootDirectoryId <> DirectoryVersionId.Empty
            || not (String.IsNullOrWhiteSpace(string graceStatus.RootDirectorySha256Hash))

        let rootDirectoryBlake3Hash =
            if not (String.IsNullOrWhiteSpace(string incomingRootDirectoryBlake3Hash)) then
                incomingRootDirectoryBlake3Hash
            elif not statusHasRootIdentity then
                incomingRootDirectoryBlake3Hash
            else
                match readStatusMetaInternal connection with
                | Some meta when
                    meta.RootDirectoryId = graceStatus.RootDirectoryId
                    && meta.RootDirectorySha256Hash = graceStatus.RootDirectorySha256Hash
                    && not (String.IsNullOrWhiteSpace(string meta.RootDirectoryBlake3Hash))
                    ->
                    meta.RootDirectoryBlake3Hash
                | _ -> incomingRootDirectoryBlake3Hash

        executeNonQueryWithParams
            connection
            "INSERT OR REPLACE INTO status_meta (id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, last_successful_file_upload_unix_ticks, last_successful_directory_version_upload_unix_ticks) VALUES (1, $root_id, $root_sha256_hash, $root_blake3_hash, $last_file, $last_dir);"
            (fun parameters ->
                parameters.AddWithValue("$root_id", graceStatus.RootDirectoryId.ToString())
                |> ignore

                parameters.AddWithValue("$root_sha256_hash", graceStatus.RootDirectorySha256Hash)
                |> ignore

                parameters.AddWithValue("$root_blake3_hash", rootDirectoryBlake3Hash) |> ignore

                parameters.AddWithValue("$last_file", graceStatus.LastSuccessfulFileUpload.ToUnixTimeTicks())
                |> ignore

                parameters.AddWithValue("$last_dir", graceStatus.LastSuccessfulDirectoryVersionUpload.ToUnixTimeTicks())
                |> ignore)

    /// Captures the durable local-state generation that explicit Doctor repair must not overwrite.
    type LocalStateRepairBaseline =
        | MissingLocalStateDatabase
        | ExistingLocalStateDatabase of revision: int64
        | UnreadableLocalStateDatabase of length: int64 * lastWriteTimeUtc: DateTime

    /// Reads the local-state generation without initializing, quarantining, or otherwise changing the database.
    let captureLocalStateRepairBaseline (dbPath: string) =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)

            if not (File.Exists(normalizedPath)) then
                return MissingLocalStateDatabase
            else
                try
                    sqliteInitialized.Value |> ignore
                    let builder = SqliteConnectionStringBuilder()
                    builder.DataSource <- normalizedPath
                    builder.Mode <- SqliteOpenMode.ReadOnly
                    builder.Pooling <- false
                    builder.DefaultTimeout <- 1
                    use connection = new SqliteConnection(builder.ToString())
                    connection.Open()
                    executePragma connection "PRAGMA busy_timeout = 1;"
                    return ExistingLocalStateDatabase(readLocalStatusRevisionInternal connection)
                with
                | :? SqliteException as ex when ex.SqliteErrorCode = 5 || ex.SqliteErrorCode = 6 ->
                    return invalidOp "Grace Doctor refused local-state repair because another SQLite writer is active."
                | _ ->
                    let file = FileInfo(normalizedPath)
                    return UnreadableLocalStateDatabase(file.Length, file.LastWriteTimeUtc)
        }

    /// Copies only changed files from the just-written Branch status, retaining cached files for other DirectoryVersions.
    let private syncSwitchCacheFiles (connection: SqliteConnection) (directoryVersionId: string) =
        let columns =
            "directory_version_id, relative_path, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, saved_content_reference"

        executeNonQueryWithParams
            connection
            $"""
            DELETE FROM object_cache_directory_files
            WHERE directory_version_id = $directory_version_id
              AND relative_path NOT IN (SELECT relative_path FROM status_files WHERE directory_version_id = $directory_version_id);

            INSERT OR REPLACE INTO object_cache_directory_files ({columns})
            SELECT {columns} FROM status_files WHERE directory_version_id = $directory_version_id
            EXCEPT
            SELECT {columns} FROM object_cache_directory_files WHERE directory_version_id = $directory_version_id;
            """
            (fun parameters -> parameters.AddWithValue("$directory_version_id", directoryVersionId) |> ignore)

    /// Write every DirectoryVersion before checking child links so parents may precede their children in the batch.
    /// Both passes and all child lookups use the caller's open transaction.
    let private upsertObjectCacheRows (connection: SqliteConnection) (directoriesToUpsert: LocalDirectoryVersion array) (switchIndex: GraceIndex option) =
        let knownDirectoryIds = HashSet<DirectoryVersionId>()

        directoriesToUpsert
        |> Array.iter (fun directory ->
            let directoryVersionId = directory.DirectoryVersionId.ToString()

            executeNonQueryWithParams
                connection
                "INSERT INTO object_cache_directories (directory_version_id, relative_path, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ($directory_version_id, $relative_path, $sha256_hash, $blake3_hash, $size_bytes, $created_at, $last_write) ON CONFLICT(directory_version_id) DO UPDATE SET relative_path = excluded.relative_path, sha256_hash = excluded.sha256_hash, blake3_hash = excluded.blake3_hash, size_bytes = excluded.size_bytes, created_at_unix_ticks = excluded.created_at_unix_ticks, last_write_time_utc_ticks = excluded.last_write_time_utc_ticks;"
                (fun parameters ->
                    parameters.AddWithValue("$directory_version_id", directoryVersionId) |> ignore

                    parameters.AddWithValue("$relative_path", directory.RelativePath) |> ignore

                    parameters.AddWithValue("$sha256_hash", directory.Sha256Hash) |> ignore

                    parameters.AddWithValue("$blake3_hash", directory.Blake3Hash) |> ignore

                    parameters.AddWithValue("$size_bytes", directory.Size) |> ignore

                    parameters.AddWithValue("$created_at", directory.CreatedAt.ToUnixTimeTicks())
                    |> ignore

                    parameters.AddWithValue("$last_write", directory.LastWriteTimeUtc.Ticks)
                    |> ignore)

            knownDirectoryIds.Add(directory.DirectoryVersionId) |> ignore)

        use findChild = connection.CreateCommand()
        findChild.CommandText <- "SELECT 1 FROM object_cache_directories WHERE directory_version_id = $id LIMIT 1;"
        let lookupId = findChild.Parameters.Add("$id", SqliteType.Text)

        // Reuse the edge insert as well as the lookup when a parent has many previously cached children.
        use upsertChild = connection.CreateCommand()

        upsertChild.CommandText <-
            "INSERT INTO object_cache_directory_children (parent_directory_version_id, child_directory_version_id, ordinal) VALUES ($parent_directory_version_id, $child_directory_version_id, $ordinal) ON CONFLICT(parent_directory_version_id, child_directory_version_id) DO UPDATE SET ordinal = excluded.ordinal;"

        let parentParameter = upsertChild.Parameters.Add("$parent_directory_version_id", SqliteType.Text)
        let childParameter = upsertChild.Parameters.Add("$child_directory_version_id", SqliteType.Text)
        let ordinalParameter = upsertChild.Parameters.Add("$ordinal", SqliteType.Integer)

        /// On an index miss, preserve the original case-insensitive check. SQLite still enforces the exact spelling of the foreign key.
        let hasCaseInsensitiveMatch childId =
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT directory_version_id FROM object_cache_directories;"
            use reader = command.ExecuteReader()
            let mutable found = false

            while not found && reader.Read() do
                found <- String.Equals(reader.GetString(0), childId, StringComparison.OrdinalIgnoreCase)

            found

        directoriesToUpsert
        |> Array.iter (fun directory ->
            let directoryVersionId = directory.DirectoryVersionId.ToString()

            executeNonQueryWithParams
                connection
                "DELETE FROM object_cache_directory_children WHERE parent_directory_version_id = $directory_version_id;"
                (fun parameters -> parameters.AddWithValue("$directory_version_id", directoryVersionId) |> ignore)

            // A separate cache copy may have different write times from the verified status.
            let mutable current = Unchecked.defaultof<LocalDirectoryVersion>

            let filesToInsert =
                match switchIndex with
                | Some index when
                    index.TryGetValue(directory.DirectoryVersionId, &current)
                    && obj.ReferenceEquals(current, directory)
                    ->
                    syncSwitchCacheFiles connection directoryVersionId
                    Seq.empty
                | _ ->
                    executeNonQueryWithParams
                        connection
                        "DELETE FROM object_cache_directory_files WHERE directory_version_id = $directory_version_id;"
                        (fun parameters -> parameters.AddWithValue("$directory_version_id", directoryVersionId) |> ignore)

                    directory.Files :> seq<LocalFileVersion>

            parentParameter.Value <- directoryVersionId

            directory.Directories
            |> Seq.iteri (fun ordinal childDirectoryVersionId ->
                let childId = childDirectoryVersionId.ToString()

                // The first pass and earlier lookups have already checked every ID in the set.
                if knownDirectoryIds.Add(childDirectoryVersionId) then
                    lookupId.Value <- childId

                    if isNull (findChild.ExecuteScalar()) && not (hasCaseInsensitiveMatch childId) then
                        invalidOp
                            $"Cannot upsert object cache because child DirectoryVersionId {childDirectoryVersionId} is missing. Parent DirectoryVersionId: {directory.DirectoryVersionId}."

                childParameter.Value <- childId
                ordinalParameter.Value <- ordinal
                upsertChild.ExecuteNonQuery() |> ignore)

            filesToInsert
            |> Seq.iter (fun file ->
                executeNonQueryWithParams
                    connection
                    "INSERT INTO object_cache_directory_files (directory_version_id, relative_path, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, saved_content_reference) VALUES ($directory_version_id, $relative_path, $sha256_hash, $blake3_hash, $is_binary, $size_bytes, $created_at, $uploaded, $last_write, $reference) ON CONFLICT(directory_version_id, relative_path) DO UPDATE SET sha256_hash = excluded.sha256_hash, blake3_hash = excluded.blake3_hash, is_binary = excluded.is_binary, size_bytes = excluded.size_bytes, created_at_unix_ticks = excluded.created_at_unix_ticks, uploaded_to_object_storage = excluded.uploaded_to_object_storage, last_write_time_utc_ticks = excluded.last_write_time_utc_ticks, saved_content_reference = excluded.saved_content_reference;"
                    (fun parameters ->
                        parameters.AddWithValue("$directory_version_id", directoryVersionId) |> ignore

                        parameters.AddWithValue("$relative_path", file.RelativePath) |> ignore

                        parameters.AddWithValue("$sha256_hash", file.Sha256Hash) |> ignore

                        parameters.AddWithValue("$blake3_hash", file.Blake3Hash) |> ignore

                        parameters.AddWithValue("$is_binary", (if file.IsBinary then 1 else 0))
                        |> ignore

                        parameters.AddWithValue("$size_bytes", file.Size) |> ignore

                        parameters.AddWithValue("$created_at", file.CreatedAt.ToUnixTimeTicks())
                        |> ignore

                        parameters.AddWithValue(
                            "$reference",
                            file.SavedContentReference
                            |> Option.map box
                            |> Option.defaultValue (box DBNull.Value)
                        )
                        |> ignore

                        parameters.AddWithValue("$uploaded", (if file.UploadedToObjectStorage then 1 else 0))
                        |> ignore

                        parameters.AddWithValue("$last_write", file.LastWriteTimeUtc.Ticks) |> ignore)))

    /// Converts one Working Directory Update caller kind into its bounded completion retention key.
    let private workingDirectoryUpdateCallerKindValue callerKind =
        match callerKind with
        | WorkingDirectoryUpdate.CallerKind.Watch -> "Watch"
        | WorkingDirectoryUpdate.CallerKind.Branch -> "Branch"
        | WorkingDirectoryUpdate.CallerKind.Connect -> "Connect"

    /// Verifies that completion input repeats one exact target through status, object metadata, and caller operation contracts.
    let private validateWorkingDirectoryUpdateCompletionInput
        (graceStatus: GraceStatus)
        (objectCacheDirectories: LocalDirectoryVersion array)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        (completionDetails: WorkingDirectoryUpdateCompletionDetails)
        =
        if not (WorkingDirectoryUpdate.Operation.matchesTarget target operation) then
            invalidArg (nameof operation) "The Working Directory Update operation must match its target."

        let statusTarget =
            WorkingDirectoryUpdate.Target.create
                (WorkingDirectoryUpdate.Target.repositoryId target)
                (WorkingDirectoryUpdate.Target.branchId target)
                graceStatus.RootDirectoryId
                graceStatus.RootDirectorySha256Hash
                (getRootDirectoryBlake3Hash graceStatus)

        match statusTarget with
        | Ok statusTarget when WorkingDirectoryUpdate.Target.canonical statusTarget = WorkingDirectoryUpdate.Target.canonical target -> ()
        | _ -> invalidArg (nameof graceStatus) "The local status root must exactly match the Working Directory Update target."

        let targetRepositoryId = WorkingDirectoryUpdate.Target.repositoryId target

        if
            objectCacheDirectories
            |> Array.exists (fun directory -> directory.RepositoryId <> targetRepositoryId)
        then
            invalidArg (nameof objectCacheDirectories) "Working Directory Update object metadata must belong to the target repository."

        let rootMetadata =
            objectCacheDirectories
            |> Array.filter (fun directory -> directory.DirectoryVersionId = graceStatus.RootDirectoryId)

        match rootMetadata with
        | [| root |] when
            root.RepositoryId = targetRepositoryId
            && root.RelativePath = Grace.Shared.Constants.RootDirectoryPath
            && root.Sha256Hash = graceStatus.RootDirectorySha256Hash
            && root.Blake3Hash = getRootDirectoryBlake3Hash graceStatus
            ->
            ()
        | _ -> invalidArg (nameof objectCacheDirectories) "Working Directory Update object metadata must contain the exact target root once."

        let operationMatches expectedOperation = WorkingDirectoryUpdate.Operation.value expectedOperation = WorkingDirectoryUpdate.Operation.value operation

        match WorkingDirectoryUpdate.Operation.callerKind operation, completionDetails with
        | WorkingDirectoryUpdate.CallerKind.Branch, BranchDirectoryVersionFinalization previousBranchId when
            WorkingDirectoryUpdate.Target.branchId target <> previousBranchId
            ->
            invalidArg (nameof completionDetails) "DirectoryVersion Branch completion must retain the current Branch."
        | WorkingDirectoryUpdate.CallerKind.Branch, BranchFinalization(previousBranchId, selectedReferenceId) ->
            match WorkingDirectoryUpdate.Operation.branchSwitch previousBranchId selectedReferenceId target with
            | Ok expectedOperation when operationMatches expectedOperation -> ()
            | _ -> invalidArg (nameof completionDetails) "Branch completion details must exactly match its target, previous branch, and typed selector."
        | WorkingDirectoryUpdate.CallerKind.Branch, BranchDirectoryVersionFinalization previousBranchId ->
            match
                WorkingDirectoryUpdate.Operation.branchSwitchWithSelection previousBranchId WorkingDirectoryUpdate.BranchSelection.DirectoryVersion target
            with
            | Ok expectedOperation when operationMatches expectedOperation -> ()
            | _ -> invalidArg (nameof completionDetails) "Branch completion details must exactly match its target, previous branch, and typed selector."
        | WorkingDirectoryUpdate.CallerKind.Watch, WatchFinalization eventCursor ->
            match
                WorkingDirectoryUpdate.Operation.watchReplay
                    (WorkingDirectoryUpdate.Target.repositoryId target)
                    (WorkingDirectoryUpdate.Target.branchId target)
                    eventCursor
            with
            | Ok expectedOperation when operationMatches expectedOperation -> ()
            | _ -> invalidArg (nameof completionDetails) "Watch completion details must exactly match its target repository, branch, and event cursor."
        | WorkingDirectoryUpdate.CallerKind.Connect, ConnectCompletion(cursor, localRootScope) ->
            match WorkingDirectoryUpdate.Operation.connectBootstrap target cursor localRootScope with
            | Ok expectedOperation when operationMatches expectedOperation -> ()
            | _ -> invalidArg (nameof completionDetails) "Connect completion details must exactly match its target, initial cursor, and local-root scope."
        | _ -> invalidArg (nameof completionDetails) "Working Directory Update completion details must match the operation caller."

    /// Stages the same rows as a full replacement. The connection stores temporary tables in memory.
    let private prepareSwitchStatus (connection: SqliteConnection) =
        executeNonQuery
            connection
            """
            CREATE TEMP TABLE switch_directories AS SELECT * FROM status_directories LIMIT 0;
            CREATE UNIQUE INDEX switch_directory_path ON switch_directories(relative_path);
            CREATE TEMP TABLE switch_files AS SELECT * FROM status_files LIMIT 0;
            CREATE UNIQUE INDEX switch_file_path ON switch_files(relative_path);
            """

    /// Removes obsolete IDs first so SQLite cascades their files and frees the unique IDs for renamed paths.
    /// A metadata change on a retained ID must update the row in place. REPLACE would delete its files.
    let private applySwitchStatus (connection: SqliteConnection) =
        executeNonQuery
            connection
            """
            DELETE FROM status_directories WHERE NOT EXISTS (
                SELECT 1 FROM switch_directories AS s
                WHERE s.relative_path = status_directories.relative_path
                  AND s.directory_version_id = status_directories.directory_version_id
            );
            DELETE FROM status_files WHERE relative_path NOT IN (SELECT relative_path FROM switch_files);

            INSERT INTO status_directories
            SELECT * FROM (SELECT * FROM switch_directories EXCEPT SELECT * FROM status_directories) WHERE true
            ON CONFLICT(relative_path) DO UPDATE SET
                parent_path = excluded.parent_path,
                sha256_hash = excluded.sha256_hash,
                blake3_hash = excluded.blake3_hash,
                size_bytes = excluded.size_bytes,
                created_at_unix_ticks = excluded.created_at_unix_ticks,
                last_write_time_utc_ticks = excluded.last_write_time_utc_ticks;

            INSERT OR REPLACE INTO status_files
            SELECT * FROM switch_files EXCEPT SELECT * FROM status_files;

            DROP TABLE switch_directories;
            DROP TABLE switch_files;
            """

    /// Coordinates local SQLite state for replace status snapshot, including Grace status, object cache, or watch metadata.
    let private replaceStatusSnapshotWithRevisionCore
        (unchangedWatchRevision: int64 option)
        (dbPath: string)
        (graceStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto option)
        (objectCacheDirectories: LocalDirectoryVersion array)
        (completion: (WorkingDirectoryUpdate.Target * WorkingDirectoryUpdate.Operation * WorkingDirectoryUpdateCompletionDetails) option)
        (cancellationToken: CancellationToken)
        (repairBaseline: LocalStateRepairBaseline option)
        (beforeWriteClaim: unit -> unit)
        (beforeCommit: unit -> unit)
        =
        task {
            match boundary with
            | Some boundary when
                boundary.DirectoryId <> graceStatus.RootDirectoryId
                || boundary.Sha256Hash <> graceStatus.RootDirectorySha256Hash
                || boundary.Blake3Hash <> getRootDirectoryBlake3Hash graceStatus
                || boundary.RepositoryId = RepositoryId.Empty
                || boundary.BranchId = BranchId.Empty
                || String.IsNullOrWhiteSpace boundary.EventCursor
                ->
                invalidArg (nameof boundary) "The remote Reference boundary must match the complete persisted status root identity."
            | _ -> ()

            match completion with
            | Some(target, operation, completionDetails) ->
                validateWorkingDirectoryUpdateCompletionInput graceStatus objectCacheDirectories target operation completionDetails
            | None -> ()

            cancellationToken.ThrowIfCancellationRequested()

            match repairBaseline with
            | Some MissingLocalStateDatabase when File.Exists(dbPath) -> invalidOp "Local state was created after Grace Doctor captured its repair baseline."
            | Some(ExistingLocalStateDatabase _) when not (File.Exists(dbPath)) ->
                invalidOp "Local state was removed after Grace Doctor captured its repair baseline."
            | Some(UnreadableLocalStateDatabase(expectedLength, expectedLastWriteTimeUtc)) ->
                let current = FileInfo(dbPath)

                if
                    not current.Exists
                    || current.Length <> expectedLength
                    || current.LastWriteTimeUtc <> expectedLastWriteTimeUtc
                then
                    invalidOp "Unreadable local state changed after Grace Doctor captured its repair baseline."
            | _ -> ()

            match repairBaseline with
            | Some(ExistingLocalStateDatabase _) -> ()
            | _ -> do! ensureDbInitialized dbPath

            cancellationToken.ThrowIfCancellationRequested()

            let replaceOnce () =
                task {
                    let connection =
                        match repairBaseline with
                        | Some _ -> openLocalStateRepairConnection dbPath
                        | None -> openConnection dbPath

                    try
                        cancellationToken.ThrowIfCancellationRequested()

                        beforeWriteClaim ()
                        executeNonQuery connection "BEGIN IMMEDIATE;"

                        try
                            match repairBaseline with
                            | Some baseline ->
                                let expectedRevision =
                                    match baseline with
                                    | ExistingLocalStateDatabase revision -> revision
                                    | MissingLocalStateDatabase
                                    | UnreadableLocalStateDatabase _ -> 0L

                                if readLocalStatusRevisionInternal connection <> expectedRevision then
                                    invalidOp "Local status changed after Grace Doctor captured its repair baseline."
                            | None -> ()

                            // Same-root replay still needs a recoverable Watch receipt. It does not own a new
                            // status snapshot. Check the sealed revision under the SQLite write lock instead.
                            match unchangedWatchRevision, completion with
                            | Some expected, Some(_, _, WatchFinalization _) ->
                                if readLocalStatusRevisionInternal connection <> expected then
                                    invalidOp "Local status changed before Watch could record the unchanged root."

                                upsertObjectCacheRows connection objectCacheDirectories None
                            | Some _, _ -> invalidOp "Only Watch may acknowledge an unchanged status."
                            | None, _ ->
                                let directoryTable, fileTable, switchIndex =
                                    match completion with
                                    | Some(_, _, BranchFinalization _)
                                    | Some(_, _, BranchDirectoryVersionFinalization _) ->
                                        prepareSwitchStatus connection
                                        "switch_directories", "switch_files", Some graceStatus.Index
                                    | _ ->
                                        executeNonQuery connection "DELETE FROM status_directories;"
                                        executeNonQuery connection "DELETE FROM status_files;"
                                        "status_directories", "status_files", None

                                setStatusMeta connection graceStatus

                                use directoryCommand = connection.CreateCommand()

                                directoryCommand.CommandText <-
                                    $"INSERT OR REPLACE INTO {directoryTable} (relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ($relative_path, $parent_path, $directory_version_id, $sha256_hash, $blake3_hash, $size_bytes, $created_at, $last_write);"

                                directoryCommand.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$parent_path", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$directory_version_id", SqliteType.Text)
                                |> ignore

                                directoryCommand.Parameters.Add("$sha256_hash", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$blake3_hash", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$size_bytes", SqliteType.Integer) |> ignore

                                directoryCommand.Parameters.Add("$created_at", SqliteType.Integer) |> ignore

                                directoryCommand.Parameters.Add("$last_write", SqliteType.Integer) |> ignore

                                use fileCommand = connection.CreateCommand()

                                fileCommand.CommandText <-
                                    $"INSERT OR REPLACE INTO {fileTable} (relative_path, directory_path, directory_version_id, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, saved_content_reference) VALUES ($relative_path, $directory_path, $directory_version_id, $sha256_hash, $blake3_hash, $is_binary, $size_bytes, $created_at, $uploaded, $last_write, $reference);"

                                fileCommand.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$directory_path", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$directory_version_id", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$sha256_hash", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$blake3_hash", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$is_binary", SqliteType.Integer) |> ignore

                                fileCommand.Parameters.Add("$size_bytes", SqliteType.Integer) |> ignore

                                fileCommand.Parameters.Add("$created_at", SqliteType.Integer) |> ignore

                                fileCommand.Parameters.Add("$reference", SqliteType.Text) |> ignore

                                fileCommand.Parameters.Add("$uploaded", SqliteType.Integer) |> ignore

                                fileCommand.Parameters.Add("$last_write", SqliteType.Integer) |> ignore

                                graceStatus.Index.Values
                                |> Seq.iter (fun directory ->
                                    let parentPath =
                                        match getParentPath directory.RelativePath with
                                        | Some path -> path
                                        | None -> String.Empty

                                    directoryCommand.Parameters["$relative_path"].Value <- directory.RelativePath
                                    directoryCommand.Parameters["$parent_path"].Value <- parentPath
                                    directoryCommand.Parameters["$directory_version_id"].Value <- directory.DirectoryVersionId.ToString()
                                    directoryCommand.Parameters["$sha256_hash"].Value <- directory.Sha256Hash
                                    directoryCommand.Parameters["$blake3_hash"].Value <- directory.Blake3Hash
                                    directoryCommand.Parameters["$size_bytes"].Value <- directory.Size
                                    directoryCommand.Parameters["$created_at"].Value <- directory.CreatedAt.ToUnixTimeTicks()
                                    directoryCommand.Parameters["$last_write"].Value <- directory.LastWriteTimeUtc.Ticks
                                    directoryCommand.ExecuteNonQuery() |> ignore

                                    directory.Files
                                    |> Seq.iter (fun file ->
                                        fileCommand.Parameters["$relative_path"].Value <- file.RelativePath
                                        fileCommand.Parameters["$directory_path"].Value <- directory.RelativePath
                                        fileCommand.Parameters["$directory_version_id"].Value <- directory.DirectoryVersionId.ToString()
                                        fileCommand.Parameters["$sha256_hash"].Value <- file.Sha256Hash
                                        fileCommand.Parameters["$blake3_hash"].Value <- file.Blake3Hash
                                        fileCommand.Parameters["$is_binary"].Value <- if file.IsBinary then 1 else 0
                                        fileCommand.Parameters["$size_bytes"].Value <- file.Size
                                        fileCommand.Parameters["$created_at"].Value <- file.CreatedAt.ToUnixTimeTicks()

                                        fileCommand.Parameters["$reference"].Value <-
                                            file.SavedContentReference
                                            |> Option.map box
                                            |> Option.defaultValue (box DBNull.Value)

                                        fileCommand.Parameters["$uploaded"].Value <- if file.UploadedToObjectStorage then 1 else 0
                                        fileCommand.Parameters["$last_write"].Value <- file.LastWriteTimeUtc.Ticks
                                        fileCommand.ExecuteNonQuery() |> ignore))

                                if switchIndex.IsSome then
                                    applySwitchStatus connection

                                upsertObjectCacheRows connection objectCacheDirectories switchIndex

                            match boundary with
                            | Some boundary ->
                                executeNonQueryWithParams
                                    connection
                                    "INSERT OR REPLACE INTO remote_reference_boundaries (repository_id, branch_id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, event_cursor) VALUES ($repository_id, $branch_id, $root_id, $root_sha256_hash, $root_blake3_hash, $event_cursor);"
                                    (fun parameters ->
                                        parameters.AddWithValue("$repository_id", boundary.RepositoryId.ToString())
                                        |> ignore

                                        parameters.AddWithValue("$branch_id", boundary.BranchId.ToString()) |> ignore

                                        parameters.AddWithValue("$root_id", boundary.DirectoryId.ToString()) |> ignore

                                        parameters.AddWithValue("$root_sha256_hash", boundary.Sha256Hash) |> ignore

                                        parameters.AddWithValue("$root_blake3_hash", boundary.Blake3Hash) |> ignore

                                        parameters.AddWithValue("$event_cursor", boundary.EventCursor) |> ignore)
                            | None -> ()

                            match completion with
                            | Some(target, operation, completionDetails) ->
                                let operationValue = WorkingDirectoryUpdate.Operation.value operation

                                let operationCallerKind = WorkingDirectoryUpdate.Operation.callerKind operation

                                let callerKind = workingDirectoryUpdateCallerKindValue operationCallerKind

                                let finalizationState =
                                    match completionDetails with
                                    | BranchDirectoryVersionFinalization _
                                    | ConnectCompletion _ -> "Terminal"
                                    | BranchFinalization _
                                    | WatchFinalization _ -> "Pending"

                                let targetCanonical = WorkingDirectoryUpdate.Target.canonical target

                                let branchPreviousBranchId, branchSelectionKind, branchSelectedReferenceId, watchEventCursor =
                                    match completionDetails with
                                    | BranchFinalization(previousBranchId, selectedReferenceId) ->
                                        Some(previousBranchId.ToString()), Some "Reference", Some(selectedReferenceId.ToString()), None
                                    | BranchDirectoryVersionFinalization previousBranchId ->
                                        Some(previousBranchId.ToString()), Some "DirectoryVersion", None, None
                                    | WatchFinalization eventCursor -> None, None, None, Some eventCursor
                                    | ConnectCompletion _ -> None, None, None, None

                                let nullableText value = value |> Option.map box |> Option.defaultValue (box DBNull.Value)

                                use pendingCommand = connection.CreateCommand()

                                pendingCommand.CommandText <-
                                    "SELECT operation_value FROM working_directory_update_completions WHERE finalization_state = 'Pending' AND operation_value <> $operation_value LIMIT 1;"

                                pendingCommand.Parameters.AddWithValue("$operation_value", operationValue)
                                |> ignore

                                if not (isNull (pendingCommand.ExecuteScalar())) then
                                    invalidOp "A different Working Directory Update finalization is already pending."

                                match completionDetails with
                                | ConnectCompletion(cursor, _) ->
                                    executeNonQueryWithParams
                                        connection
                                        "INSERT OR REPLACE INTO remote_reference_boundaries (repository_id, branch_id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, event_cursor) VALUES ($repository_id, $branch_id, $root_id, $root_sha256_hash, $root_blake3_hash, $event_cursor);"
                                        (fun parameters ->
                                            parameters.AddWithValue("$repository_id", WorkingDirectoryUpdate.Target.repositoryId target |> string)
                                            |> ignore

                                            parameters.AddWithValue("$branch_id", WorkingDirectoryUpdate.Target.branchId target |> string)
                                            |> ignore

                                            parameters.AddWithValue("$root_id", graceStatus.RootDirectoryId.ToString())
                                            |> ignore

                                            parameters.AddWithValue("$root_sha256_hash", graceStatus.RootDirectorySha256Hash)
                                            |> ignore

                                            parameters.AddWithValue("$root_blake3_hash", getRootDirectoryBlake3Hash graceStatus)
                                            |> ignore

                                            parameters.AddWithValue("$event_cursor", cursor) |> ignore)
                                | BranchFinalization _
                                | BranchDirectoryVersionFinalization _
                                | WatchFinalization _ -> ()

                                if finalizationState = "Terminal" then
                                    executeNonQueryWithParams
                                        connection
                                        "DELETE FROM working_directory_update_completions WHERE caller_kind = $caller_kind AND finalization_state = 'Terminal';"
                                        (fun parameters -> parameters.AddWithValue("$caller_kind", callerKind) |> ignore)

                                use completionCommand = connection.CreateCommand()

                                completionCommand.CommandText <-
                                    "INSERT INTO working_directory_update_completions (operation_value, caller_kind, target_canonical, target_repository_id, target_branch_id, target_root_directory_version_id, target_root_directory_sha256_hash, target_root_directory_blake3_hash, branch_previous_branch_id, branch_selection_kind, branch_selected_reference_id, watch_event_cursor, finalization_state, completed_at_unix_ticks) VALUES ($operation_value, $caller_kind, $target_canonical, $target_repository_id, $target_branch_id, $target_root_directory_version_id, $target_root_directory_sha256_hash, $target_root_directory_blake3_hash, $branch_previous_branch_id, $branch_selection_kind, $branch_selected_reference_id, $watch_event_cursor, $finalization_state, $completed_at) ON CONFLICT(operation_value) DO UPDATE SET completed_at_unix_ticks = excluded.completed_at_unix_ticks WHERE working_directory_update_completions.caller_kind = excluded.caller_kind AND working_directory_update_completions.target_canonical = excluded.target_canonical AND working_directory_update_completions.target_repository_id = excluded.target_repository_id AND working_directory_update_completions.target_branch_id = excluded.target_branch_id AND working_directory_update_completions.target_root_directory_version_id = excluded.target_root_directory_version_id AND working_directory_update_completions.target_root_directory_sha256_hash = excluded.target_root_directory_sha256_hash AND working_directory_update_completions.target_root_directory_blake3_hash = excluded.target_root_directory_blake3_hash AND working_directory_update_completions.branch_previous_branch_id IS excluded.branch_previous_branch_id AND working_directory_update_completions.branch_selection_kind IS excluded.branch_selection_kind AND working_directory_update_completions.branch_selected_reference_id IS excluded.branch_selected_reference_id AND working_directory_update_completions.watch_event_cursor IS excluded.watch_event_cursor AND working_directory_update_completions.finalization_state = excluded.finalization_state;"

                                completionCommand.Parameters.AddWithValue("$operation_value", operationValue)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$caller_kind", callerKind) |> ignore

                                completionCommand.Parameters.AddWithValue("$target_canonical", targetCanonical)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$target_repository_id", WorkingDirectoryUpdate.Target.repositoryId target |> string)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$target_branch_id", WorkingDirectoryUpdate.Target.branchId target |> string)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$target_root_directory_version_id", graceStatus.RootDirectoryId.ToString())
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$target_root_directory_sha256_hash", graceStatus.RootDirectorySha256Hash)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$target_root_directory_blake3_hash", getRootDirectoryBlake3Hash graceStatus)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$branch_previous_branch_id", nullableText branchPreviousBranchId)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$branch_selection_kind", nullableText branchSelectionKind)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$branch_selected_reference_id", nullableText branchSelectedReferenceId)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$watch_event_cursor", nullableText watchEventCursor)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$finalization_state", finalizationState)
                                |> ignore

                                completionCommand.Parameters.AddWithValue("$completed_at", getCurrentInstant().ToUnixTimeTicks())
                                |> ignore

                                let rowsWritten = completionCommand.ExecuteNonQuery()

                                if rowsWritten <> 1 then
                                    invalidOp "The existing Working Directory Update completion does not match the requested finalization state."
                            | None -> ()

                            let committedRevision =
                                match unchangedWatchRevision with
                                | Some revision -> revision
                                | None -> incrementLocalStatusRevision connection

                            // Roll back the status and the Rebase step together if the commit fails.
                            match completion with
                            | Some(_, operation, _) ->
                                match readRecovery connection with
                                | Some pending when pending.OperationId = WorkingDirectoryUpdate.Operation.value operation ->
                                    if pending.Revision <> committedRevision - 1L || pending.Applied then
                                        invalidOp "The local Rebase revision changed before commit."

                                    writeRecovery connection { pending with Applied = true; Revision = committedRevision }
                                | _ -> ()
                            | None -> ()

                            beforeCommit ()
                            cancellationToken.ThrowIfCancellationRequested()
                            executeNonQuery connection "COMMIT;"
                            return committedRevision
                        with ex ->
                            rollbackAfterFailure connection
                            return raise ex
                    finally
                        connection.Dispose()
                }

            match repairBaseline with
            | Some _ ->
                try
                    return! replaceOnce ()
                with :? SqliteException as ex when isBusyOrLocked ex ->
                    return invalidOp "Grace Doctor refused local-state repair because another SQLite writer is active."
            | None -> return! executeWithRevisionRetry replaceOnce
        }

    /// Replaces status and its matching branch-scoped remote Reference boundary in one SQLite transaction.
    let replaceStatusSnapshotWithRemoteReferenceBoundary
        (dbPath: string)
        (graceStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        =
        replaceStatusSnapshotWithRevisionCore None dbPath graceStatus (Some boundary) Array.empty None cancellationToken None ignore ignore

    /// Refuses exact local-state repair when another SQLite connection currently owns the write claim.
    let ensureNoActiveWriterForLocalStateRepair (dbPath: string) =
        if File.Exists(dbPath) then
            sqliteInitialized.Value |> ignore
            let builder = SqliteConnectionStringBuilder()
            builder.DataSource <- dbPath
            builder.Mode <- SqliteOpenMode.ReadWrite
            builder.Pooling <- false
            builder.DefaultTimeout <- 1

            use connection = new SqliteConnection(builder.ToString())

            try
                connection.Open()
                executePragma connection "PRAGMA busy_timeout = 1;"
                executeNonQuery connection "BEGIN IMMEDIATE;"
                executeNonQuery connection "ROLLBACK;"
            with
            | :? SqliteException as ex when ex.SqliteErrorCode = 5 || ex.SqliteErrorCode = 6 ->
                invalidOp "Grace Doctor refused local-state repair because another SQLite writer is active."
            | :? SqliteException as ex when ex.SqliteErrorCode = 26 ->
                // Corrupt databases remain eligible for explicit exact repair; initialization quarantines them later.
                ()

    /// Forces explicit exact repair to revalidate the current database file even when this process initialized an earlier file at the same path.
    let invalidateInitializationCacheForLocalStateRepair (dbPath: string) = initializedDbs.TryRemove(Path.GetFullPath(dbPath)) |> ignore

    /// Persists a matching status and boundary while exposing the final pre-commit seam for deterministic rollback proof.
    let internal replaceStatusSnapshotWithRemoteReferenceBoundaryWithBeforeCommit
        (dbPath: string)
        (graceStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        (beforeCommit: unit -> unit)
        =
        replaceStatusSnapshotWithRevisionCore None dbPath graceStatus (Some boundary) Array.empty None cancellationToken None ignore beforeCommit

    /// Replaces exact repair status only if no writer changed or owns the captured local-state generation.
    let replaceStatusSnapshotWithRemoteReferenceBoundaryForLocalStateRepair
        (dbPath: string)
        (baseline: LocalStateRepairBaseline)
        (graceStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        =
        replaceStatusSnapshotWithRevisionCore None dbPath graceStatus (Some boundary) Array.empty None cancellationToken (Some baseline) ignore ignore

    /// Exposes the final repair write-claim seam so deterministic tests can race a real SQLite writer.
    let internal replaceStatusSnapshotWithRemoteReferenceBoundaryForLocalStateRepairWithBeforeWriteClaim
        (dbPath: string)
        (baseline: LocalStateRepairBaseline)
        (graceStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        (beforeWriteClaim: unit -> unit)
        =
        replaceStatusSnapshotWithRevisionCore None dbPath graceStatus (Some boundary) Array.empty None cancellationToken (Some baseline) beforeWriteClaim ignore

    /// Replaces status without changing any branch-scoped remote Reference boundary.
    let replaceStatusSnapshotWithRevision (dbPath: string) (graceStatus: GraceStatus) =
        replaceStatusSnapshotWithRevisionCore None dbPath graceStatus None Array.empty None CancellationToken.None None ignore ignore

    /// Reads the boundary for one repository and branch without falling back to global metadata.
    let readRemoteReferenceBoundary (dbPath: string) repositoryId branchId =
        task {
            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, event_cursor FROM remote_reference_boundaries WHERE repository_id = $repository_id AND branch_id = $branch_id;"

            command.Parameters.AddWithValue("$repository_id", repositoryId.ToString())
            |> ignore

            command.Parameters.AddWithValue("$branch_id", branchId.ToString()) |> ignore

            use reader = command.ExecuteReader()

            if reader.Read() then
                return
                    Some
                        { ReferenceMaterializationBoundaryDto.Default with
                            RepositoryId = repositoryId
                            BranchId = branchId
                            DirectoryId = Guid.Parse(reader.GetString(0))
                            Sha256Hash = Sha256Hash(reader.GetString(1))
                            Blake3Hash = Blake3Hash(reader.GetString(2))
                            EventCursor = reader.GetString(3)
                        }
            else
                return None
        }

    /// Inserts a missing branch boundary only while the exact materialized status root and absent-row decision remain current.
    /// The expected status needs only its root identity, because the insert itself checks the saved status metadata and root
    /// DirectoryVersion row in one transaction.
    let private establishRemoteReferenceBoundaryIfAbsentCore
        (dbPath: string)
        (expectedStatus: GraceStatus)
        (boundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        (beforeCommit: unit -> unit)
        =
        task {
            let boundaryMatchesExpectedRoot =
                boundary.RepositoryId <> RepositoryId.Empty
                && boundary.BranchId <> BranchId.Empty
                && boundary.DirectoryId <> DirectoryVersionId.Empty
                && boundary.DirectoryId = expectedStatus.RootDirectoryId
                && boundary.Sha256Hash = expectedStatus.RootDirectorySha256Hash
                && boundary.Blake3Hash = getRootDirectoryBlake3Hash expectedStatus
                && not (String.IsNullOrWhiteSpace(string boundary.Sha256Hash))
                && not (String.IsNullOrWhiteSpace(string boundary.Blake3Hash))
                && not (String.IsNullOrWhiteSpace boundary.EventCursor)

            if not boundaryMatchesExpectedRoot then
                invalidArg (nameof expectedStatus) "Missing-cursor recovery requires a status root matching the boundary."

            cancellationToken.ThrowIfCancellationRequested()
            do! ensureDbInitialized dbPath
            cancellationToken.ThrowIfCancellationRequested()

            do!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        cancellationToken.ThrowIfCancellationRequested()
                        executeNonQuery connection "BEGIN IMMEDIATE;"

                        try
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "INSERT INTO remote_reference_boundaries (repository_id, branch_id, root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash, event_cursor) SELECT $repository_id, $branch_id, $root_id, $root_sha256_hash, $root_blake3_hash, $event_cursor WHERE EXISTS (SELECT 1 FROM status_meta WHERE id = 1 AND root_directory_version_id = $root_id AND root_directory_sha256_hash = $root_sha256_hash AND root_directory_blake3_hash = $root_blake3_hash) AND EXISTS (SELECT 1 FROM status_directories WHERE relative_path = $root_path AND directory_version_id = $root_id AND sha256_hash = $root_sha256_hash AND blake3_hash = $root_blake3_hash) AND NOT EXISTS (SELECT 1 FROM remote_reference_boundaries WHERE repository_id = $repository_id AND branch_id = $branch_id);"

                            command.Parameters.AddWithValue("$repository_id", boundary.RepositoryId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$branch_id", boundary.BranchId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$root_id", boundary.DirectoryId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$root_sha256_hash", boundary.Sha256Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$root_blake3_hash", boundary.Blake3Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$event_cursor", boundary.EventCursor) |> ignore

                            command.Parameters.AddWithValue("$root_path", Grace.Shared.Constants.RootDirectoryPath)
                            |> ignore

                            if command.ExecuteNonQuery() <> 1 then
                                invalidOp "The local status root or absent remote Reference boundary changed before recovery could commit."

                            beforeCommit ()
                            cancellationToken.ThrowIfCancellationRequested()
                            executeNonQuery connection "COMMIT;"
                            return ()
                        with ex ->
                            rollbackAfterFailure connection
                            return raise ex
                    })

            return boundary
        }

    /// Atomically establishes the first cursor for an exact materialized root without rewriting local status.
    let establishRemoteReferenceBoundaryIfAbsent dbPath expectedStatus boundary cancellationToken =
        establishRemoteReferenceBoundaryIfAbsentCore dbPath expectedStatus boundary cancellationToken ignore

    /// Exposes the final missing-boundary commit seam for deterministic cancellation and stale-state proof.
    let internal establishRemoteReferenceBoundaryIfAbsentWithBeforeCommit dbPath expectedStatus boundary cancellationToken beforeCommit =
        establishRemoteReferenceBoundaryIfAbsentCore dbPath expectedStatus boundary cancellationToken beforeCommit

    /// Advances one exact branch cursor and its accepted root only when the previously read boundary is still current.
    let private advanceRemoteReferenceBoundaryCursorCore
        requireMaterializedRoot
        (dbPath: string)
        (expectedBoundary: ReferenceMaterializationBoundaryDto)
        (acceptedBoundary: ReferenceMaterializationBoundaryDto)
        (cancellationToken: CancellationToken)
        (beforeCommit: unit -> unit)
        =
        task {
            if
                expectedBoundary.RepositoryId = RepositoryId.Empty
                || expectedBoundary.BranchId = BranchId.Empty
                || String.IsNullOrWhiteSpace expectedBoundary.EventCursor
            then
                invalidArg (nameof expectedBoundary) "The expected remote Reference boundary must contain exact scope and cursor identity."

            if
                acceptedBoundary.RepositoryId <> expectedBoundary.RepositoryId
                || acceptedBoundary.BranchId <> expectedBoundary.BranchId
                || acceptedBoundary.DirectoryId = DirectoryVersionId.Empty
                || String.IsNullOrWhiteSpace(string acceptedBoundary.Sha256Hash)
                || String.IsNullOrWhiteSpace(string acceptedBoundary.Blake3Hash)
                || String.IsNullOrWhiteSpace acceptedBoundary.EventCursor
            then
                invalidArg (nameof acceptedBoundary) "The accepted remote Reference boundary must preserve scope and contain complete root and cursor identity."

            cancellationToken.ThrowIfCancellationRequested()
            do! ensureDbInitialized dbPath
            cancellationToken.ThrowIfCancellationRequested()

            do!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        cancellationToken.ThrowIfCancellationRequested()
                        executeNonQuery connection "BEGIN IMMEDIATE;"

                        try
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                "UPDATE remote_reference_boundaries SET root_directory_version_id = $accepted_root_id, root_directory_sha256_hash = $accepted_root_sha256_hash, root_directory_blake3_hash = $accepted_root_blake3_hash, event_cursor = $accepted_event_cursor WHERE repository_id = $repository_id AND branch_id = $branch_id AND root_directory_version_id = $expected_root_id AND root_directory_sha256_hash = $expected_root_sha256_hash AND root_directory_blake3_hash = $expected_root_blake3_hash AND event_cursor = $expected_event_cursor;"

                            if requireMaterializedRoot then
                                match readStatusMetaInternal connection with
                                | Some status when
                                    status.RootDirectoryId = acceptedBoundary.DirectoryId
                                    && status.RootDirectorySha256Hash = acceptedBoundary.Sha256Hash
                                    && status.RootDirectoryBlake3Hash = acceptedBoundary.Blake3Hash
                                    ->
                                    ()
                                | _ -> invalidOp "The switched root changed before its Watch cursor could be recorded."

                            command.Parameters.AddWithValue("$accepted_root_id", acceptedBoundary.DirectoryId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$accepted_root_sha256_hash", acceptedBoundary.Sha256Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$accepted_root_blake3_hash", acceptedBoundary.Blake3Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$accepted_event_cursor", acceptedBoundary.EventCursor)
                            |> ignore

                            command.Parameters.AddWithValue("$repository_id", expectedBoundary.RepositoryId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$branch_id", expectedBoundary.BranchId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$expected_root_id", expectedBoundary.DirectoryId.ToString())
                            |> ignore

                            command.Parameters.AddWithValue("$expected_root_sha256_hash", expectedBoundary.Sha256Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$expected_root_blake3_hash", expectedBoundary.Blake3Hash)
                            |> ignore

                            command.Parameters.AddWithValue("$expected_event_cursor", expectedBoundary.EventCursor)
                            |> ignore

                            let affectedRows = command.ExecuteNonQuery()

                            if affectedRows <> 1 then
                                invalidOp "The remote Reference boundary changed before its cursor acknowledgement could commit."

                            beforeCommit ()
                            cancellationToken.ThrowIfCancellationRequested()
                            executeNonQuery connection "COMMIT;"
                            return ()
                        with ex ->
                            rollbackAfterFailure connection
                            return raise ex
                    })

            return acceptedBoundary
        }

    /// Persists a terminally acknowledged opaque cursor without rewriting the already accepted local status snapshot.
    let advanceRemoteReferenceBoundaryCursor dbPath expectedBoundary acceptedBoundary cancellationToken =
        advanceRemoteReferenceBoundaryCursorCore false dbPath expectedBoundary acceptedBoundary cancellationToken ignore

    /// Replace a stale Switch cursor only while both the prior boundary and the newly installed root still match.
    let internal advanceSwitchedBranchBoundary dbPath expectedBoundary acceptedBoundary cancellationToken =
        advanceRemoteReferenceBoundaryCursorCore true dbPath expectedBoundary acceptedBoundary cancellationToken ignore

    /// Exposes the final pre-commit seam so cancellation and persistence failures prove that cursor replay remains safe.
    let internal advanceRemoteReferenceBoundaryCursorWithBeforeCommit dbPath expectedBoundary acceptedBoundary cancellationToken beforeCommit =
        advanceRemoteReferenceBoundaryCursorCore false dbPath expectedBoundary acceptedBoundary cancellationToken beforeCommit

    /// Replaces the local status snapshot while preserving the existing unit-returning caller contract.
    let replaceStatusSnapshot (dbPath: string) (graceStatus: GraceStatus) =
        task {
            let! _ = replaceStatusSnapshotWithRevision dbPath graceStatus
            return ()
        }

    /// Atomically stores exact local facts and bounded caller-specific completion details.
    let internal commitWorkingDirectoryUpdateCompletion
        (dbPath: string)
        (graceStatus: GraceStatus)
        (objectCacheDirectories: IEnumerable<LocalDirectoryVersion>)
        (completionDetails: WorkingDirectoryUpdateCompletionDetails)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        =
        let directories =
            if isNull (box objectCacheDirectories) then
                invalidArg (nameof objectCacheDirectories) "Working Directory Update completion requires explicit object metadata."
            else
                objectCacheDirectories |> Seq.toArray

        replaceStatusSnapshotWithRevisionCore
            None
            dbPath
            graceStatus
            None
            directories
            (Some(target, operation, completionDetails))
            CancellationToken.None
            None
            ignore
            ignore

    /// Commits exact caller-specific completion through an injected pre-commit seam used by deterministic rollback proof.
    let internal commitWorkingDirectoryUpdateWithStatusRevision
        (unchangedWatchRevision: int64 option)
        (dbPath: string)
        (graceStatus: GraceStatus)
        (objectCacheDirectories: IEnumerable<LocalDirectoryVersion>)
        (completionDetails: WorkingDirectoryUpdateCompletionDetails)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        (beforeCommit: unit -> unit)
        =
        let directories =
            if isNull (box objectCacheDirectories) then
                invalidArg (nameof objectCacheDirectories) "Working Directory Update completion requires explicit object metadata."
            else
                objectCacheDirectories |> Seq.toArray

        replaceStatusSnapshotWithRevisionCore
            unchangedWatchRevision
            dbPath
            graceStatus
            None
            directories
            (Some(target, operation, completionDetails))
            CancellationToken.None
            None
            ignore
            beforeCommit

    /// A normal update always writes its verified status and advances the revision.
    let internal commitWorkingDirectoryUpdateCompletionWithBeforeCommit dbPath status directories details target operation beforeCommit =
        commitWorkingDirectoryUpdateWithStatusRevision None dbPath status directories details target operation beforeCommit

    /// Reads and validates the one pending Branch or Watch finalizer that survives process restart.
    let internal readPendingWorkingDirectoryUpdateFinalization (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT operation_value, caller_kind, target_canonical, target_repository_id, target_branch_id, target_root_directory_version_id, target_root_directory_sha256_hash, target_root_directory_blake3_hash, branch_previous_branch_id, branch_selection_kind, branch_selected_reference_id, watch_event_cursor FROM working_directory_update_completions WHERE finalization_state = 'Pending' LIMIT 1;"

            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                return None
            else
                let requiredText ordinal columnName =
                    if reader.IsDBNull(ordinal) then
                        invalidOp $"Pending Working Directory Update finalization is missing '{columnName}'."
                    else
                        reader.GetString(ordinal)

                let requiredGuid ordinal columnName =
                    match Guid.TryParse(requiredText ordinal columnName) with
                    | true, value -> value
                    | false, _ -> invalidOp $"Pending Working Directory Update finalization has invalid '{columnName}'."

                let operationValue = requiredText 0 "operation_value"
                let callerKind = requiredText 1 "caller_kind"
                let targetCanonical = requiredText 2 "target_canonical"

                let target =
                    WorkingDirectoryUpdate.Target.create
                        (requiredGuid 3 "target_repository_id")
                        (requiredGuid 4 "target_branch_id")
                        (requiredGuid 5 "target_root_directory_version_id")
                        (requiredText 6 "target_root_directory_sha256_hash")
                        (requiredText 7 "target_root_directory_blake3_hash")
                    |> function
                        | Ok value when WorkingDirectoryUpdate.Target.canonical value = targetCanonical -> value
                        | Ok _ -> invalidOp "Pending Working Directory Update finalization target facts do not match their canonical target."
                        | Error error -> invalidOp $"Pending Working Directory Update finalization target is invalid: {error}"

                let operation, pendingFinalization =
                    match callerKind with
                    | "Branch" ->
                        let previousBranchId = requiredGuid 8 "branch_previous_branch_id"

                        let selection =
                            match requiredText 9 "branch_selection_kind" with
                            | "Reference" ->
                                requiredGuid 10 "branch_selected_reference_id"
                                |> WorkingDirectoryUpdate.BranchSelection.Reference
                            | "DirectoryVersion" when reader.IsDBNull(10) -> WorkingDirectoryUpdate.BranchSelection.DirectoryVersion
                            | "DirectoryVersion" -> invalidOp "DirectoryVersion Branch finalization must not persist a Reference id."
                            | value -> invalidOp $"Pending Branch finalization has invalid selector kind '{value}'."

                        match WorkingDirectoryUpdate.Operation.branchSwitchWithSelection previousBranchId selection target with
                        | Ok operation -> operation, PendingBranchFinalization(target, operation, previousBranchId, selection)
                        | Error error -> invalidOp $"Pending Branch finalization is invalid: {error}"
                    | "Watch" ->
                        let eventCursor = requiredText 11 "watch_event_cursor"

                        match
                            WorkingDirectoryUpdate.Operation.watchReplay
                                (WorkingDirectoryUpdate.Target.repositoryId target)
                                (WorkingDirectoryUpdate.Target.branchId target)
                                eventCursor
                        with
                        | Ok operation -> operation, PendingWatchFinalization(target, operation, eventCursor)
                        | Error error -> invalidOp $"Pending Watch finalization is invalid: {error}"
                    | "Connect" -> invalidOp "Connect completion must be terminal and cannot be a pending finalization."
                    | value -> invalidOp $"Pending Working Directory Update finalization has invalid caller kind '{value}'."

                if WorkingDirectoryUpdate.Operation.value operation <> operationValue then
                    return raise (InvalidOperationException("Pending Working Directory Update finalization facts do not match their operation identity."))
                else
                    return Some pendingFinalization
        }

    /// Reads the exact retained completion state for one caller operation and its complete target.
    let internal readWorkingDirectoryUpdateCompletion (dbPath: string) (target: WorkingDirectoryUpdate.Target) (operation: WorkingDirectoryUpdate.Operation) =
        task {
            if not (WorkingDirectoryUpdate.Operation.matchesTarget target operation) then
                invalidArg (nameof operation) "The Working Directory Update operation must match its target."

            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT finalization_state FROM working_directory_update_completions WHERE operation_value = $operation_value AND caller_kind = $caller_kind AND target_canonical = $target_canonical LIMIT 1;"

            command.Parameters.AddWithValue("$operation_value", WorkingDirectoryUpdate.Operation.value operation)
            |> ignore

            command.Parameters.AddWithValue(
                "$caller_kind",
                WorkingDirectoryUpdate.Operation.callerKind operation
                |> workingDirectoryUpdateCallerKindValue
            )
            |> ignore

            command.Parameters.AddWithValue("$target_canonical", WorkingDirectoryUpdate.Target.canonical target)
            |> ignore

            match command.ExecuteScalar() with
            | :? string as "Pending" -> return Some WorkingDirectoryUpdateCompletion.Pending
            | :? string as "Terminal" -> return Some WorkingDirectoryUpdateCompletion.Terminal
            | null -> return None
            | value -> return invalidOp $"Invalid Working Directory Update completion state '{value}'."
        }

    /// Confirms a marker's exact operation and target belong to a terminal completion whose root is still the committed status root.
    let internal hasTerminalWorkingDirectoryUpdateEvidence (dbPath: string) (operationValue: string) (targetCanonical: string) =
        task {
            do! ensureDbInitialized dbPath
            use connection = openConnection dbPath
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT 1 FROM working_directory_update_completions AS completion JOIN status_meta AS status ON status.id = 1 WHERE completion.operation_value = $operation_value AND completion.target_canonical = $target_canonical AND completion.finalization_state = 'Terminal' AND completion.target_root_directory_version_id = status.root_directory_version_id AND completion.target_root_directory_sha256_hash = status.root_directory_sha256_hash AND completion.target_root_directory_blake3_hash = status.root_directory_blake3_hash LIMIT 1;"

            command.Parameters.AddWithValue("$operation_value", operationValue) |> ignore

            command.Parameters.AddWithValue("$target_canonical", targetCanonical) |> ignore

            return not (isNull (command.ExecuteScalar()))
        }

    /// Performs one exact pending-to-terminal SQLite transition and optionally exposes its pre-commit boundary to focused tests.
    let private finalizeWorkingDirectoryUpdateCompletionCore
        (dbPath: string)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        (beforeTerminalRecording: unit -> unit)
        =
        task {
            if not (WorkingDirectoryUpdate.Operation.matchesTarget target operation) then
                invalidArg (nameof operation) "The Working Directory Update operation must match its target."

            let operationValue = WorkingDirectoryUpdate.Operation.value operation

            let callerKind =
                WorkingDirectoryUpdate.Operation.callerKind operation
                |> workingDirectoryUpdateCallerKindValue

            let targetCanonical = WorkingDirectoryUpdate.Target.canonical target

            do! ensureDbInitialized dbPath

            return!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        executeNonQuery connection "BEGIN IMMEDIATE;"

                        try
                            use currentCommand = connection.CreateCommand()

                            currentCommand.CommandText <-
                                "SELECT finalization_state FROM working_directory_update_completions WHERE operation_value = $operation_value AND caller_kind = $caller_kind AND target_canonical = $target_canonical LIMIT 1;"

                            currentCommand.Parameters.AddWithValue("$operation_value", operationValue)
                            |> ignore

                            currentCommand.Parameters.AddWithValue("$caller_kind", callerKind) |> ignore

                            currentCommand.Parameters.AddWithValue("$target_canonical", targetCanonical)
                            |> ignore

                            match currentCommand.ExecuteScalar() with
                            | :? string as "Terminal" ->
                                executeNonQuery connection "COMMIT;"
                                return ()
                            | :? string as "Pending" ->
                                beforeTerminalRecording ()

                                executeNonQueryWithParams
                                    connection
                                    "DELETE FROM working_directory_update_completions WHERE caller_kind = $caller_kind AND finalization_state = 'Terminal';"
                                    (fun parameters -> parameters.AddWithValue("$caller_kind", callerKind) |> ignore)

                                use updateCommand = connection.CreateCommand()

                                updateCommand.CommandText <-
                                    "UPDATE working_directory_update_completions SET finalization_state = 'Terminal' WHERE operation_value = $operation_value AND caller_kind = $caller_kind AND target_canonical = $target_canonical AND finalization_state = 'Pending';"

                                updateCommand.Parameters.AddWithValue("$operation_value", operationValue)
                                |> ignore

                                updateCommand.Parameters.AddWithValue("$caller_kind", callerKind) |> ignore

                                updateCommand.Parameters.AddWithValue("$target_canonical", targetCanonical)
                                |> ignore

                                let updated = updateCommand.ExecuteNonQuery()

                                if updated <> 1 then
                                    invalidOp "The pending Working Directory Update completion changed before finalization."

                                executeNonQuery connection "COMMIT;"
                                return ()
                            | null -> invalidOp "The Working Directory Update completion is missing."
                            | value -> invalidOp $"Invalid Working Directory Update completion state '{value}'."
                        with ex ->
                            rollbackAfterFailure connection
                            return raise ex
                    })
        }

    /// Marks one exact pending completion terminal while retaining only the latest terminal result for its caller kind.
    let internal finalizeWorkingDirectoryUpdateCompletion
        (dbPath: string)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        =
        finalizeWorkingDirectoryUpdateCompletionCore dbPath target operation ignore

    /// Exposes the terminal-recording boundary so focused Reference finalization tests can retain pending facts after an injected SQLite failure.
    let internal finalizeWorkingDirectoryUpdateCompletionWithBeforeTerminalRecording
        (dbPath: string)
        (target: WorkingDirectoryUpdate.Target)
        (operation: WorkingDirectoryUpdate.Operation)
        (beforeTerminalRecording: unit -> unit)
        =
        finalizeWorkingDirectoryUpdateCompletionCore dbPath target operation beforeTerminalRecording

    /// Persists upsert object cache changes in the local SQLite state database.
    let upsertObjectCache (dbPath: string) (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>) =
        task {
            do! ensureDbInitialized dbPath

            let directoriesToUpsert =
                if isNull (box newDirectoryVersions) then
                    invalidArg (nameof newDirectoryVersions) "Object-cache directory metadata must not be null."
                else
                    newDirectoryVersions |> Seq.toArray

            return!
                executeWithRetry (fun () ->
                    task {
                        use connection = openConnection dbPath
                        executeNonQuery connection "BEGIN IMMEDIATE;"

                        try
                            upsertObjectCacheRows connection directoriesToUpsert None
                            executeNonQuery connection "COMMIT;"
                        with ex ->
                            rollbackAfterFailure connection
                            return raise ex
                    })
        }

    /// Evaluates is directory version in object cache against parsed options and command state.
    let isDirectoryVersionInObjectCache (dbPath: string) (directoryVersionId: DirectoryVersionId) =
        task {
            do! ensureDbInitialized dbPath
            let connection = openConnection dbPath

            try
                use cmd = connection.CreateCommand()
                cmd.CommandText <- "SELECT 1 FROM object_cache_directories WHERE directory_version_id = $id LIMIT 1;"

                cmd.Parameters.AddWithValue("$id", directoryVersionId.ToString()) |> ignore

                use reader = cmd.ExecuteReader()
                return reader.Read()
            finally
                connection.Dispose()
        }

    /// Persists remove object cache directory changes in the local SQLite state database.
    let removeObjectCacheDirectory (dbPath: string) (directoryVersionId: DirectoryVersionId) =
        task {
            do! ensureDbInitialized dbPath

            return!
                executeWithRetry (fun () ->
                    task {
                        let connection = openConnection dbPath

                        try
                            executeNonQuery connection "BEGIN IMMEDIATE;"

                            try
                                use cmd = connection.CreateCommand()
                                cmd.CommandText <- "DELETE FROM object_cache_directories WHERE directory_version_id = $id;"

                                cmd.Parameters.AddWithValue("$id", directoryVersionId.ToString()) |> ignore

                                cmd.ExecuteNonQuery() |> ignore
                                executeNonQuery connection "COMMIT;"
                            with ex ->
                                rollbackAfterFailure connection
                                return raise ex
                        finally
                            connection.Dispose()
                    })
        }

    /// Raised inside a conditional status transaction when the committed revision is not the one the caller read.
    exception private LocalStatusRevisionMovedException of expected: int64 * actual: int64

    /// Advance the cursor only on an initialized Branch that still names the pre-Save root.
    let private updateSavedBoundaryRoot (connection: SqliteConnection) (repositoryId: RepositoryId, branchId: BranchId, cursor: string) (status: GraceStatus) =
        use command = connection.CreateCommand()

        let matchingRoot =
            """
             WHERE repository_id = $repository AND branch_id = $branch
               AND (root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash) =
                   (SELECT root_directory_version_id, root_directory_sha256_hash, root_directory_blake3_hash FROM status_meta WHERE id = 1);
            """

        command.Parameters.AddWithValue("$repository", repositoryId.ToString())
        |> ignore

        command.Parameters.AddWithValue("$branch", branchId.ToString()) |> ignore

        command.Parameters.AddWithValue("$id", status.RootDirectoryId.ToString())
        |> ignore

        command.Parameters.AddWithValue("$sha", status.RootDirectorySha256Hash)
        |> ignore

        command.Parameters.AddWithValue("$blake", getRootDirectoryBlake3Hash status)
        |> ignore

        // BEGIN IMMEDIATE keeps the matched row stable through the status write.
        command.CommandText <-
            "SELECT event_cursor, root_directory_version_id = $id AND root_directory_sha256_hash = $sha AND root_directory_blake3_hash = $blake FROM remote_reference_boundaries"
            + matchingRoot

        let advance =
            use reader = command.ExecuteReader()

            if reader.Read() then
                match Grace.Shared.ReferenceCursor.parse (reader.GetString 0), Grace.Shared.ReferenceCursor.parse cursor with
                | Ok previous, Ok saved when saved > previous -> true
                | Ok _, Ok _ when reader.GetBoolean 1 -> false
                | _ -> invalidOp "The Reference was created, but its replay cursor could not advance the local boundary. Local status was left unchanged."
            else
                false

        if advance then
            command.CommandText <-
                "UPDATE remote_reference_boundaries SET root_directory_version_id = $id, root_directory_sha256_hash = $sha, root_directory_blake3_hash = $blake, event_cursor = $cursor"
                + matchingRoot

            command.Parameters.AddWithValue("$cursor", cursor) |> ignore
            command.ExecuteNonQuery() |> ignore

    /// Applies an incremental status mutation, first checking the committed revision when one is expected.
    let private applyStatusIncrementalCore
        savedBranch
        (dbPath: string)
        (expectedRevision: int64 option)
        (recovery: RebaseRecovery option)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        task {
            do! ensureDbInitialized dbPath

            return!
                executeWithRevisionRetry (fun () ->
                    task {
                        let connection = openConnection dbPath

                        try
                            executeNonQuery connection "BEGIN IMMEDIATE;"

                            try
                                match expectedRevision with
                                | Some expected ->
                                    let actual = readLocalStatusRevisionInternal connection

                                    if actual <> expected then
                                        raise (LocalStatusRevisionMovedException(expected, actual))
                                | None -> ()

                                savedBranch
                                |> Option.iter (fun scope -> updateSavedBoundaryRoot connection scope newGraceStatus)

                                setStatusMeta connection newGraceStatus

                                use directoryCommand = connection.CreateCommand()

                                directoryCommand.CommandText <-
                                    "INSERT OR REPLACE INTO status_directories (relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks) VALUES ($relative_path, $parent_path, $directory_version_id, $sha256_hash, $blake3_hash, $size_bytes, $created_at, $last_write);"

                                directoryCommand.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$parent_path", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$directory_version_id", SqliteType.Text)
                                |> ignore

                                directoryCommand.Parameters.Add("$sha256_hash", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$blake3_hash", SqliteType.Text) |> ignore

                                directoryCommand.Parameters.Add("$size_bytes", SqliteType.Integer) |> ignore

                                directoryCommand.Parameters.Add("$created_at", SqliteType.Integer) |> ignore

                                directoryCommand.Parameters.Add("$last_write", SqliteType.Integer) |> ignore

                                newDirectoryVersions
                                |> Seq.iter (fun directory ->
                                    let parentPath =
                                        match getParentPath directory.RelativePath with
                                        | Some path -> path
                                        | None -> String.Empty

                                    directoryCommand.Parameters["$relative_path"].Value <- directory.RelativePath
                                    directoryCommand.Parameters["$parent_path"].Value <- parentPath
                                    directoryCommand.Parameters["$directory_version_id"].Value <- directory.DirectoryVersionId.ToString()
                                    directoryCommand.Parameters["$sha256_hash"].Value <- directory.Sha256Hash
                                    directoryCommand.Parameters["$blake3_hash"].Value <- directory.Blake3Hash
                                    directoryCommand.Parameters["$size_bytes"].Value <- directory.Size
                                    directoryCommand.Parameters["$created_at"].Value <- directory.CreatedAt.ToUnixTimeTicks()
                                    directoryCommand.Parameters["$last_write"].Value <- directory.LastWriteTimeUtc.Ticks
                                    directoryCommand.ExecuteNonQuery() |> ignore)

                                use fileUpsertCommand = connection.CreateCommand()

                                fileUpsertCommand.CommandText <-
                                    "INSERT OR REPLACE INTO status_files (relative_path, directory_path, directory_version_id, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, saved_content_reference) VALUES ($relative_path, $directory_path, $directory_version_id, $sha256_hash, $blake3_hash, $is_binary, $size_bytes, $created_at, $uploaded, $last_write, $reference);"

                                fileUpsertCommand.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                fileUpsertCommand.Parameters.Add("$directory_path", SqliteType.Text) |> ignore

                                fileUpsertCommand.Parameters.Add("$directory_version_id", SqliteType.Text)
                                |> ignore

                                fileUpsertCommand.Parameters.Add("$sha256_hash", SqliteType.Text) |> ignore

                                fileUpsertCommand.Parameters.Add("$blake3_hash", SqliteType.Text) |> ignore

                                fileUpsertCommand.Parameters.Add("$is_binary", SqliteType.Integer) |> ignore

                                fileUpsertCommand.Parameters.Add("$size_bytes", SqliteType.Integer) |> ignore

                                fileUpsertCommand.Parameters.Add("$created_at", SqliteType.Integer) |> ignore

                                fileUpsertCommand.Parameters.Add("$reference", SqliteType.Text) |> ignore

                                fileUpsertCommand.Parameters.Add("$uploaded", SqliteType.Integer) |> ignore

                                fileUpsertCommand.Parameters.Add("$last_write", SqliteType.Integer) |> ignore

                                use fileDeleteCommand = connection.CreateCommand()
                                fileDeleteCommand.CommandText <- "DELETE FROM status_files WHERE relative_path = $relative_path;"

                                fileDeleteCommand.Parameters.Add("$relative_path", SqliteType.Text) |> ignore

                                use directoryDeleteCommand = connection.CreateCommand()
                                directoryDeleteCommand.CommandText <- "DELETE FROM status_directories WHERE relative_path = $relative_path;"

                                directoryDeleteCommand.Parameters.Add("$relative_path", SqliteType.Text)
                                |> ignore

                                // Upsert every file in each changed/new directory version. This keeps unchanged sibling files
                                // attached to the new directory_version_id when a directory row is replaced.
                                newDirectoryVersions
                                |> Seq.collect (fun directory -> directory.Files |> Seq.map (fun file -> (file, directory)))
                                |> Seq.iter (fun (file, directory) ->
                                    fileUpsertCommand.Parameters["$relative_path"].Value <- file.RelativePath
                                    fileUpsertCommand.Parameters["$directory_path"].Value <- directory.RelativePath
                                    fileUpsertCommand.Parameters["$directory_version_id"].Value <- directory.DirectoryVersionId.ToString()
                                    fileUpsertCommand.Parameters["$sha256_hash"].Value <- file.Sha256Hash
                                    fileUpsertCommand.Parameters["$blake3_hash"].Value <- file.Blake3Hash
                                    fileUpsertCommand.Parameters["$is_binary"].Value <- if file.IsBinary then 1 else 0
                                    fileUpsertCommand.Parameters["$size_bytes"].Value <- file.Size
                                    fileUpsertCommand.Parameters["$created_at"].Value <- file.CreatedAt.ToUnixTimeTicks()

                                    fileUpsertCommand.Parameters["$reference"].Value <-
                                        file.SavedContentReference
                                        |> Option.map box
                                        |> Option.defaultValue (box DBNull.Value)

                                    fileUpsertCommand.Parameters["$uploaded"].Value <- if file.UploadedToObjectStorage then 1 else 0
                                    fileUpsertCommand.Parameters["$last_write"].Value <- file.LastWriteTimeUtc.Ticks
                                    fileUpsertCommand.ExecuteNonQuery() |> ignore)

                                differences
                                |> Seq.iter (fun difference ->
                                    if difference.DifferenceType = Delete then
                                        if difference.FileSystemEntryType.IsFile then
                                            fileDeleteCommand.Parameters["$relative_path"].Value <- difference.RelativePath
                                            fileDeleteCommand.ExecuteNonQuery() |> ignore
                                        else
                                            directoryDeleteCommand.Parameters["$relative_path"].Value <- difference.RelativePath
                                            directoryDeleteCommand.ExecuteNonQuery() |> ignore)

                                let committedRevision = incrementLocalStatusRevision connection

                                match recovery with
                                | Some pending ->
                                    if (readRecovery connection).IsSome then
                                        invalidOp "Another Rebase is unfinished."

                                    // A later Promotion can return to a root applied by an earlier Rebase.
                                    // Its operation ID repeats, but the completed update no longer describes
                                    // the accepted files. Retire only that receipt as the new plan is saved.
                                    if pending.Accepted.RootDirectoryId <> pending.Merged.RootDirectoryId then
                                        executeNonQueryWithParams
                                            connection
                                            "DELETE FROM working_directory_update_completions WHERE operation_value = $operation_value AND finalization_state = 'Terminal';"
                                            (fun parameters -> parameters.AddWithValue("$operation_value", pending.OperationId) |> ignore)

                                    writeRecovery connection { pending with Revision = committedRevision }
                                | None -> ()

                                executeNonQuery connection "COMMIT;"
                                return committedRevision
                            with ex ->
                                rollbackAfterFailure connection
                                return raise ex
                        finally
                            connection.Dispose()
                    })
        }

    /// Commit a stopped-Watch Reference only if the original status revision still holds.
    let internal applySavedStatusIfRevision dbPath repositoryId branchId expectedRevision cursor status directories differences =
        task {
            try
                let! _ = applyStatusIncrementalCore (Some(repositoryId, branchId, cursor)) dbPath (Some expectedRevision) None status directories differences
                return ()
            with LocalStatusRevisionMovedException _ ->
                invalidOp "The Reference was created, but local status changed during the operation. The newer status was preserved."
        }

    /// Persist the saved child status and the exact plan before WorkingDirectoryUpdate can touch a file.
    let internal beginRebase dbPath (recovery: RebaseRecovery) directories differences =
        applyStatusIncrementalCore None dbPath (Some recovery.Revision) (Some recovery) recovery.Accepted directories differences

    /// Applies an incremental local status mutation and returns the revision it committed.
    let applyStatusIncrementalWithRevision
        (dbPath: string)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        applyStatusIncrementalCore None dbPath None None newGraceStatus newDirectoryVersions differences

    /// Applies an incremental local status mutation only if the committed revision is still `expectedRevision`, in the
    /// same transaction as the write. Returns the committed revision, or Error with the revision another writer committed.
    let applyStatusIncrementalIfRevision
        (dbPath: string)
        (expectedRevision: int64)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        task {
            try
                let! committed = applyStatusIncrementalCore None dbPath (Some expectedRevision) None newGraceStatus newDirectoryVersions differences
                return Ok committed
            with LocalStatusRevisionMovedException(_, actual) ->
                return Error actual
        }

    /// Applies an incremental local status mutation while preserving the existing unit-returning caller contract.
    let applyStatusIncremental
        (dbPath: string)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        task {
            let! _ = applyStatusIncrementalWithRevision dbPath newGraceStatus newDirectoryVersions differences
            return ()
        }

    /// Models the explicit access-assignment scope selected by mutually exclusive CLI options.
    type private StatusDirectoryRow =
        {
            RelativePath: string
            ParentPath: string
            DirectoryVersionId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            SizeBytes: int64
            CreatedAt: Instant
            LastWriteTimeUtc: DateTime
        }

    /// Models the explicit access-assignment scope selected by mutually exclusive CLI options.
    type private StatusFileRow =
        {
            RelativePath: string
            DirectoryPath: string
            DirectoryVersionId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            IsBinary: bool
            SizeBytes: int64
            CreatedAt: Instant
            UploadedToObjectStorage: bool
            SavedContentReference: string option
            LastWriteTimeUtc: DateTime
        }

    /// Reads status snapshot data needed by the CLI workflow.
    let readStatusSnapshot (dbPath: string) =
        task {
            do! ensureDbInitialized dbPath
            let connection = openConnection dbPath

            try
                let meta: StatusMeta =
                    match readStatusMetaInternal connection with
                    | Some value -> value
                    | None ->
                        let defaultStatus = GraceStatus.Default

                        {
                            RootDirectoryId = defaultStatus.RootDirectoryId
                            RootDirectorySha256Hash = defaultStatus.RootDirectorySha256Hash
                            RootDirectoryBlake3Hash = Blake3Hash String.Empty
                            LastSuccessfulFileUpload = defaultStatus.LastSuccessfulFileUpload
                            LastSuccessfulDirectoryVersionUpload = defaultStatus.LastSuccessfulDirectoryVersionUpload
                        }

                let directories = List<StatusDirectoryRow>()
                let files = List<StatusFileRow>()

                use directoryCommand = connection.CreateCommand()

                directoryCommand.CommandText <-
                    "SELECT relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks FROM status_directories;"

                use directoryReader = directoryCommand.ExecuteReader()

                while directoryReader.Read() do
                    let relativePath = directoryReader.GetString(0)
                    let parentPath = directoryReader.GetString(1)
                    let directoryVersionId = Guid.Parse(directoryReader.GetString(2))
                    let sha256Hash = directoryReader.GetString(3)
                    let blake3Hash = directoryReader.GetString(4)
                    let sizeBytes = directoryReader.GetInt64(5)
                    let createdAt = Instant.FromUnixTimeTicks(directoryReader.GetInt64(6))
                    let lastWriteTimeUtc = DateTime(directoryReader.GetInt64(7), DateTimeKind.Utc)

                    directories.Add(
                        {
                            RelativePath = relativePath
                            ParentPath = parentPath
                            DirectoryVersionId = directoryVersionId
                            Sha256Hash = sha256Hash
                            Blake3Hash = blake3Hash
                            SizeBytes = sizeBytes
                            CreatedAt = createdAt
                            LastWriteTimeUtc = lastWriteTimeUtc
                        }
                    )

                use fileCommand = connection.CreateCommand()

                fileCommand.CommandText <-
                    "SELECT relative_path, directory_path, directory_version_id, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, saved_content_reference FROM status_files;"

                use fileReader = fileCommand.ExecuteReader()

                while fileReader.Read() do
                    let relativePath = fileReader.GetString(0)
                    let directoryPath = fileReader.GetString(1)
                    let directoryVersionId = Guid.Parse(fileReader.GetString(2))
                    let sha256Hash = fileReader.GetString(3)
                    let blake3Hash = fileReader.GetString(4)
                    let isBinary = fileReader.GetInt64(5) = 1L
                    let sizeBytes = fileReader.GetInt64(6)
                    let createdAt = Instant.FromUnixTimeTicks(fileReader.GetInt64(7))
                    let uploaded = fileReader.GetInt64(8) = 1L
                    let lastWriteTimeUtc = DateTime(fileReader.GetInt64(9), DateTimeKind.Utc)

                    files.Add(
                        {
                            RelativePath = relativePath
                            DirectoryPath = directoryPath
                            DirectoryVersionId = directoryVersionId
                            Sha256Hash = sha256Hash
                            Blake3Hash = blake3Hash
                            IsBinary = isBinary
                            SizeBytes = sizeBytes
                            CreatedAt = createdAt
                            UploadedToObjectStorage = uploaded
                            SavedContentReference = if fileReader.IsDBNull(10) then None else Some(fileReader.GetString(10))
                            LastWriteTimeUtc = lastWriteTimeUtc
                        }
                    )

                let directoriesByParent = Dictionary<string, List<DirectoryVersionId>>()
                let filesByDirectory = Dictionary<DirectoryVersionId, List<LocalFileVersion>>()

                directories
                |> Seq.iter (fun directory ->
                    let parentPath = directory.ParentPath
                    let mutable existing = Unchecked.defaultof<List<DirectoryVersionId>>

                    if directoriesByParent.TryGetValue(parentPath, &existing) then
                        existing.Add(directory.DirectoryVersionId)
                    else
                        directoriesByParent.Add(parentPath, List<DirectoryVersionId>([ directory.DirectoryVersionId ])))

                files
                |> Seq.iter (fun file ->
                    let localFile =
                        LocalFileVersion.CreateWithHashes
                            file.RelativePath
                            file.Sha256Hash
                            file.Blake3Hash
                            file.IsBinary
                            file.SizeBytes
                            file.CreatedAt
                            file.UploadedToObjectStorage
                            file.LastWriteTimeUtc

                    let localFile = { localFile with SavedContentReference = file.SavedContentReference }

                    let mutable existing = Unchecked.defaultof<List<LocalFileVersion>>

                    if filesByDirectory.TryGetValue(file.DirectoryVersionId, &existing) then
                        existing.Add(localFile)
                    else
                        filesByDirectory.Add(file.DirectoryVersionId, List<LocalFileVersion>([ localFile ])))

                let index = GraceIndex()

                directories
                |> Seq.iter (fun directory ->
                    let directoriesForPath =
                        let mutable list = Unchecked.defaultof<List<DirectoryVersionId>>

                        if directoriesByParent.TryGetValue(directory.RelativePath, &list) then
                            list
                        else
                            List<DirectoryVersionId>()

                    let filesForPath =
                        let mutable list = Unchecked.defaultof<List<LocalFileVersion>>

                        if filesByDirectory.TryGetValue(directory.DirectoryVersionId, &list) then
                            list
                        else
                            List<LocalFileVersion>()

                    let localDirectory =
                        LocalDirectoryVersion.CreateWithHashes
                            directory.DirectoryVersionId
                            (Current().OwnerId)
                            (Current().OrganizationId)
                            (Current().RepositoryId)
                            directory.RelativePath
                            directory.Sha256Hash
                            directory.Blake3Hash
                            directoriesForPath
                            filesForPath
                            directory.SizeBytes
                            directory.LastWriteTimeUtc

                    localDirectory.CreatedAt <- directory.CreatedAt
                    index.TryAdd(directory.DirectoryVersionId, localDirectory) |> ignore)

                return
                    {
                        Index = index
                        RootDirectoryId = meta.RootDirectoryId
                        RootDirectorySha256Hash = meta.RootDirectorySha256Hash
                        RootDirectoryBlake3Hash = meta.RootDirectoryBlake3Hash
                        LastSuccessfulFileUpload = meta.LastSuccessfulFileUpload
                        LastSuccessfulDirectoryVersionUpload = meta.LastSuccessfulDirectoryVersionUpload
                    }
            finally
                connection.Dispose()
        }

    /// Reads the status snapshot read-only and reports whether this read refused because its own sidecar check found `-wal`
    /// without `-shm`, so Watch startup can tell SQLite's close window from other failures.
    let internal readStatusSnapshotReadOnlyReportingWalWithoutShm
        (dbPath: string)
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (repositoryId: RepositoryId)
        =
        task {
            let normalizedPath = Path.GetFullPath(dbPath)
            let directoryPath = Path.GetDirectoryName(normalizedPath)

            if
                not (String.IsNullOrWhiteSpace(directoryPath))
                && not (Directory.Exists(directoryPath))
            then
                return Error $"Local state directory was not found for {normalizedPath}.", false
            elif Directory.Exists(normalizedPath) then
                return Error $"Local state database path is a directory: {normalizedPath}.", false
            elif not (File.Exists(normalizedPath)) then
                return Error $"Local state database was not found at {normalizedPath}.", false
            else
                let missingPartialWalSidecars = missingPartialWalSidecars normalizedPath

                if missingPartialWalSidecars.Length > 0 then
                    let missingNames = String.concat ", " missingPartialWalSidecars

                    return
                        Error
                            $"Database has an incomplete WAL sidecar set; missing: {missingNames}. Doctor did not open the database to avoid creating sidecar files or ignoring live WAL content.",
                        isWalWithoutShm normalizedPath missingPartialWalSidecars
                else
                    try
                        let immutableSnapshot = shouldUseImmutableReadOnlySnapshot normalizedPath
                        use connection = openReadOnlyConnection normalizedPath immutableSnapshot
                        let schemaVersion = readSchemaVersionReadOnly connection

                        let missingBlake3Columns =
                            [|
                                if not (columnExists connection "status_meta" "root_directory_blake3_hash") then
                                    "status_meta.root_directory_blake3_hash"

                                if not (columnExists connection "status_directories" "blake3_hash") then
                                    "status_directories.blake3_hash"

                                if not (columnExists connection "status_files" "blake3_hash") then
                                    "status_files.blake3_hash"

                                if not (columnExists connection "object_cache_directories" "blake3_hash") then
                                    "object_cache_directories.blake3_hash"

                                if not (columnExists connection "object_cache_directory_files" "blake3_hash") then
                                    "object_cache_directory_files.blake3_hash"
                            |]

                        if schemaVersion <> Some SchemaVersion then
                            let foundSchemaVersion = defaultArg schemaVersion "<missing>"

                            return
                                Error
                                    $"Local state database schema version is incompatible with this Grace CLI. Expected {SchemaVersion}, found {foundSchemaVersion}. Run a normal Grace command to reset the local state database, or move the local state database aside and retry.",
                                false
                        elif missingBlake3Columns.Length > 0 then
                            let missingColumns = String.concat ", " missingBlake3Columns

                            return
                                Error
                                    $"Local state database is missing required BLAKE3 columns: {missingColumns}. Run a normal Grace command to reset the local state database, or move the local state database aside and retry.",
                                false
                        else
                            match readStatusMetaInternal connection with
                            | None -> return Error "Local state status_meta row is missing or unreadable.", false
                            | Some meta ->
                                let directories = List<StatusDirectoryRow>()
                                let files = List<StatusFileRow>()

                                use directoryCommand = connection.CreateCommand()

                                directoryCommand.CommandText <-
                                    "SELECT relative_path, parent_path, directory_version_id, sha256_hash, blake3_hash, size_bytes, created_at_unix_ticks, last_write_time_utc_ticks FROM status_directories;"

                                use directoryReader = directoryCommand.ExecuteReader()

                                while directoryReader.Read() do
                                    directories.Add(
                                        {
                                            RelativePath = directoryReader.GetString(0)
                                            ParentPath = directoryReader.GetString(1)
                                            DirectoryVersionId = Guid.Parse(directoryReader.GetString(2))
                                            Sha256Hash = directoryReader.GetString(3)
                                            Blake3Hash = directoryReader.GetString(4)
                                            SizeBytes = directoryReader.GetInt64(5)
                                            CreatedAt = Instant.FromUnixTimeTicks(directoryReader.GetInt64(6))
                                            LastWriteTimeUtc = DateTime(directoryReader.GetInt64(7), DateTimeKind.Utc)
                                        }
                                    )

                                use fileCommand = connection.CreateCommand()

                                let referenceColumn =
                                    if columnExists connection "status_files" "saved_content_reference" then
                                        "saved_content_reference"
                                    else
                                        "NULL"

                                fileCommand.CommandText <-
                                    $"SELECT relative_path, directory_path, directory_version_id, sha256_hash, blake3_hash, is_binary, size_bytes, created_at_unix_ticks, uploaded_to_object_storage, last_write_time_utc_ticks, {referenceColumn} FROM status_files;"

                                use fileReader = fileCommand.ExecuteReader()

                                while fileReader.Read() do
                                    files.Add(
                                        {
                                            RelativePath = fileReader.GetString(0)
                                            DirectoryPath = fileReader.GetString(1)
                                            DirectoryVersionId = Guid.Parse(fileReader.GetString(2))
                                            Sha256Hash = fileReader.GetString(3)
                                            Blake3Hash = fileReader.GetString(4)
                                            IsBinary = fileReader.GetInt64(5) = 1L
                                            SizeBytes = fileReader.GetInt64(6)
                                            CreatedAt = Instant.FromUnixTimeTicks(fileReader.GetInt64(7))
                                            UploadedToObjectStorage = fileReader.GetInt64(8) = 1L
                                            SavedContentReference = if fileReader.IsDBNull(10) then None else Some(fileReader.GetString(10))
                                            LastWriteTimeUtc = DateTime(fileReader.GetInt64(9), DateTimeKind.Utc)
                                        }
                                    )

                                let directoryPaths = HashSet<string>(directories |> Seq.map (fun directory -> directory.RelativePath), StringComparer.Ordinal)

                                let directoryIds = HashSet<DirectoryVersionId>()

                                let malformedStructureRows =
                                    seq {
                                        let roots =
                                            directories
                                            |> Seq.filter (fun directory -> directory.RelativePath = Grace.Shared.Constants.RootDirectoryPath)
                                            |> Seq.toArray

                                        if roots.Length <> 1 || roots[0].ParentPath <> String.Empty then
                                            yield "root"

                                        for directory in directories do
                                            if not (directoryIds.Add(directory.DirectoryVersionId)) then
                                                yield $"duplicate-directory-id:{directory.DirectoryVersionId}"

                                            if directory.RelativePath <> Grace.Shared.Constants.RootDirectoryPath then
                                                match getParentPath directory.RelativePath with
                                                | Some expectedParent when expectedParent = directory.ParentPath && directoryPaths.Contains(expectedParent) ->
                                                    ()
                                                | _ -> yield $"directory:{directory.RelativePath}"

                                        for file in files do
                                            match getParentPath file.RelativePath with
                                            | Some expectedParent when
                                                expectedParent = file.DirectoryPath
                                                && not (directoryPaths.Contains(file.RelativePath))
                                                && directories
                                                   |> Seq.exists (fun directory ->
                                                       directory.DirectoryVersionId = file.DirectoryVersionId
                                                       && directory.RelativePath = file.DirectoryPath)
                                                ->
                                                ()
                                            | _ -> yield $"file:{file.RelativePath}"
                                    }
                                    |> Seq.toArray

                                let emptyBlake3Rows =
                                    seq {
                                        yield!
                                            directories
                                            |> Seq.filter (fun directory -> String.IsNullOrWhiteSpace(string directory.Blake3Hash))
                                            |> Seq.map (fun directory -> $"directory:{directory.RelativePath}")

                                        yield!
                                            files
                                            |> Seq.filter (fun file -> String.IsNullOrWhiteSpace(string file.Blake3Hash))
                                            |> Seq.map (fun file -> $"file:{file.RelativePath}")
                                    }
                                    |> Seq.toArray

                                if malformedStructureRows.Length > 0 then
                                    let rows = String.concat ", " malformedStructureRows

                                    return
                                        Error
                                            $"Local state database contains a malformed or disconnected status tree: {rows}. Run materializing grace connect or grace doctor --repair-local-state.",
                                        false
                                elif emptyBlake3Rows.Length > 0 then
                                    let rows = String.concat ", " emptyBlake3Rows

                                    return
                                        Error
                                            $"Local state database contains empty BLAKE3 values in status rows: {rows}. Run a normal Grace command to reset the local state database, or move the local state database aside and retry.",
                                        false
                                else
                                    let directoriesByParent = Dictionary<string, List<DirectoryVersionId>>()
                                    let filesByDirectory = Dictionary<DirectoryVersionId, List<LocalFileVersion>>()

                                    directories
                                    |> Seq.iter (fun directory ->
                                        let mutable existing = Unchecked.defaultof<List<DirectoryVersionId>>

                                        if directoriesByParent.TryGetValue(directory.ParentPath, &existing) then
                                            existing.Add(directory.DirectoryVersionId)
                                        else
                                            directoriesByParent.Add(directory.ParentPath, List<DirectoryVersionId>([ directory.DirectoryVersionId ])))

                                    files
                                    |> Seq.iter (fun file ->
                                        let localFile =
                                            LocalFileVersion.CreateWithHashes
                                                file.RelativePath
                                                file.Sha256Hash
                                                file.Blake3Hash
                                                file.IsBinary
                                                file.SizeBytes
                                                file.CreatedAt
                                                file.UploadedToObjectStorage
                                                file.LastWriteTimeUtc

                                        let localFile = { localFile with SavedContentReference = file.SavedContentReference }

                                        let mutable existing = Unchecked.defaultof<List<LocalFileVersion>>

                                        if filesByDirectory.TryGetValue(file.DirectoryVersionId, &existing) then
                                            existing.Add(localFile)
                                        else
                                            filesByDirectory.Add(file.DirectoryVersionId, List<LocalFileVersion>([ localFile ])))

                                    let index = GraceIndex()

                                    directories
                                    |> Seq.iter (fun directory ->
                                        let directoriesForPath =
                                            let mutable list = Unchecked.defaultof<List<DirectoryVersionId>>

                                            if directoriesByParent.TryGetValue(directory.RelativePath, &list) then
                                                list
                                            else
                                                List<DirectoryVersionId>()

                                        let filesForPath =
                                            let mutable list = Unchecked.defaultof<List<LocalFileVersion>>

                                            if filesByDirectory.TryGetValue(directory.DirectoryVersionId, &list) then
                                                list
                                            else
                                                List<LocalFileVersion>()

                                        let localDirectory =
                                            LocalDirectoryVersion.CreateWithHashes
                                                directory.DirectoryVersionId
                                                ownerId
                                                organizationId
                                                repositoryId
                                                directory.RelativePath
                                                directory.Sha256Hash
                                                directory.Blake3Hash
                                                directoriesForPath
                                                filesForPath
                                                directory.SizeBytes
                                                directory.LastWriteTimeUtc

                                        localDirectory.CreatedAt <- directory.CreatedAt
                                        index.TryAdd(directory.DirectoryVersionId, localDirectory) |> ignore)

                                    return
                                        Ok
                                            {
                                                Index = index
                                                RootDirectoryId = meta.RootDirectoryId
                                                RootDirectorySha256Hash = meta.RootDirectorySha256Hash
                                                RootDirectoryBlake3Hash = meta.RootDirectoryBlake3Hash
                                                LastSuccessfulFileUpload = meta.LastSuccessfulFileUpload
                                                LastSuccessfulDirectoryVersionUpload = meta.LastSuccessfulDirectoryVersionUpload
                                            },
                                        false
                    with ex ->
                        return Error ex.Message, false
        }

    /// Reads status snapshot read only data needed by the CLI workflow.
    let readStatusSnapshotReadOnly (dbPath: string) (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) =
        task {
            let! result, _ = readStatusSnapshotReadOnlyReportingWalWithoutShm dbPath ownerId organizationId repositoryId
            return result
        }

    /// Verifies one rooted graph with unique Repository sibling paths and hashes covering every descendant.
    let validateCompleteStatusTree (status: GraceStatus) =
        try
            if isNull status.Index then
                Error "The status index is missing."
            else
                let visiting = HashSet<DirectoryVersionId>()
                let visited = HashSet<DirectoryVersionId>()

                let rec validateDirectory expectedParentPath directoryId =
                    if visiting.Contains(directoryId) then
                        invalidOp $"The status tree contains a directory cycle at {directoryId}."

                    let mutable directory = LocalDirectoryVersion.Default

                    if not (status.Index.TryGetValue(directoryId, &directory)) then
                        invalidOp $"The status tree references missing directory {directoryId}."

                    match expectedParentPath with
                    | None when directory.RelativePath <> Grace.Shared.Constants.RootDirectoryPath ->
                        invalidOp "The claimed status root does not use the repository root path."
                    | Some parentPath when getParentPath directory.RelativePath <> Some parentPath ->
                        invalidOp $"Directory {directory.RelativePath} is not a direct child of {parentPath}."
                    | _ -> ()

                    visiting.Add(directoryId) |> ignore

                    let childDirectories =
                        directory.Directories
                        |> Seq.map (fun childId ->
                            validateDirectory (Some directory.RelativePath) childId
                            status.Index[childId])
                        |> Seq.toArray

                    let entries =
                        seq {
                            yield!
                                childDirectories
                                |> Seq.map (fun child ->
                                    Grace.Shared.Services.DirectoryVersionPreimageEntry.Directory
                                        child.RelativePath
                                        child.Size
                                        child.Blake3Hash
                                        child.Sha256Hash)

                            yield!
                                directory.Files
                                |> Seq.map (fun file ->
                                    if getParentPath file.RelativePath <> Some directory.RelativePath then
                                        invalidOp $"File {file.RelativePath} is not a direct child of {directory.RelativePath}."

                                    Grace.Shared.Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)
                        }
                        |> Seq.toArray

                    if entries.Length > 1 then
                        match Grace.Shared.Services.tryFindRepositoryPathCollision (entries |> Seq.map (fun entry -> entry.RelativePath)) with
                        | Some error -> invalidOp error
                        | None -> ()

                    let expectedSha256 = Grace.Shared.Services.computeSha256ForDirectoryEntries directory.RelativePath entries
                    let expectedBlake3 = Grace.Shared.Services.computeBlake3ForDirectory directory.RelativePath entries

                    if directory.Sha256Hash <> expectedSha256 || directory.Blake3Hash <> expectedBlake3 then
                        invalidOp $"Directory {directory.RelativePath} does not match its complete child graph."

                    visiting.Remove(directoryId) |> ignore
                    visited.Add(directoryId) |> ignore

                validateDirectory None status.RootDirectoryId
                let mutable root = LocalDirectoryVersion.Default

                if
                    visited.Count <> status.Index.Count
                    || not (status.Index.TryGetValue(status.RootDirectoryId, &root))
                    || root.Sha256Hash <> status.RootDirectorySha256Hash
                    || root.Blake3Hash <> status.RootDirectoryBlake3Hash
                then
                    Error "The status tree is disconnected or does not match its claimed root identity."
                else
                    Ok()
        with ex ->
            Error ex.Message

    /// Like readCompleteStatusSnapshotReadOnly, and also reports whether the read refused because its own sidecar check
    /// found `-wal` without `-shm`.
    let internal readCompleteStatusSnapshotReadOnlyReportingWalWithoutShm dbPath ownerId organizationId repositoryId =
        task {
            match! readStatusSnapshotReadOnlyReportingWalWithoutShm dbPath ownerId organizationId repositoryId with
            | Error error, walWithoutShm -> return Error error, walWithoutShm
            | Ok status, _ ->
                match validateCompleteStatusTree status with
                | Ok() -> return Ok status, false
                | Error error -> return Error $"Local state database contains an incomplete status tree: {error}", false
        }

    /// Reads local status without mutation and accepts it only when its full rooted graph is internally complete.
    let readCompleteStatusSnapshotReadOnly dbPath ownerId organizationId repositoryId =
        task {
            let! result, _ = readCompleteStatusSnapshotReadOnlyReportingWalWithoutShm dbPath ownerId organizationId repositoryId
            return result
        }
