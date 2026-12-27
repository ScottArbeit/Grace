namespace Grace.Cache.Storage

open System
open System.Collections.Concurrent
open System.IO
open System.Security.Cryptography
open Blake3
open Microsoft.Data.Sqlite

/// Identifies the one immutable DirectoryVersion ZIP artifact accepted by the calibrated local store.
type CacheArtifactTuple = { Kind: string; CanonicalIdentity: string; RepositoryId: string; DirectoryVersionId: string; ExpectedBlake3: string }

/// Distinguishes the finite local outcomes available to an artifact commit or eligibility lookup.
type CacheArtifactOutcome =
    | Filled
    | Hit of finalPath: string
    | Absent
    | Conflict of message: string
    | RecoveryRequired of message: string
    | Rejected of message: string

/// Names the executable effect boundaries inherited from the GC-CAL-00 failure matrix.
type internal CacheArtifactEffect =
    | StagingAllocation
    | StagingFileCreation
    | ByteWriteAndClose
    | Blake3Verification
    | StagingStateTransaction
    | FinalFilePublication
    | CompleteStateTransaction
    | TerminalSuccessPublication

/// Identifies whether a test fault interrupts immediately before or after one durable effect boundary.
type internal CacheArtifactFailureMoment =
    | Before
    | After

/// Supplies one focused test fault without adding runtime retry or recovery machinery.
type internal CacheArtifactFailurePoint = { Effect: CacheArtifactEffect; Moment: CacheArtifactFailureMoment }

/// Signals a deliberate test interruption at one GC-CAL-00 effect boundary.
exception internal CacheArtifactInjectedFailure of CacheArtifactEffect * CacheArtifactFailureMoment

/// Holds one managed artifact root coupled to the already-owned private storage database.
type CacheArtifactStore = private { Store: CacheStore; ManagedRoot: string }

/// Holds staged bytes whose source hash matched. Publication checks the file on disk before renaming it.
type CacheStagedArtifact internal (tuple: CacheArtifactTuple, operationIdentity: string, path: string) =
    member internal _.Tuple = tuple
    member internal _.OperationIdentity = operationIdentity
    member internal _.Path = path

/// Holds pre-existing Cache locations without opening the writer store or taking its process lock.
type CacheArtifactReader internal (databasePath: string, managedRoot: string) =
    member internal _.DatabasePath = databasePath
    member internal _.ManagedRoot = managedRoot

/// Owns exact-tuple local artifact publication and finite restart classification.
module CacheArtifactStore =

    let private activeStagingDirectories = ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase)

    type private DurableState =
        | DurableAbsent
        | DurableStaging of CacheArtifactTuple * string
        | DurableComplete of CacheArtifactTuple

    /// Builds the one internal identity for an exact immutable DirectoryVersion ZIP generation.
    let canonicalIdentity repositoryId directoryVersionId blake3Hash =
        $"artifact://grace/repositories/{repositoryId}/directory-version-zips/{directoryVersionId}/blake3/{blake3Hash}"

    /// Returns the lowercase SHA-256 digest of a byte sequence used only for opaque managed filenames.
    let private sha256 (bytes: byte array) =
        Convert
            .ToHexString(SHA256.HashData(bytes))
            .ToLowerInvariant()

    /// Derives an opaque filename from kind plus canonical identity without treating caller text as a path.
    let private artifactKey tuple =
        $"{tuple.Kind}\n{tuple.CanonicalIdentity}"
        |> Text.Encoding.UTF8.GetBytes
        |> sha256

    /// Returns the managed staging root on the same filesystem as deterministic final files.
    let private stagingRoot (store: CacheArtifactStore) = Path.Combine(store.ManagedRoot, "staging")

    /// Returns the managed final-file root for one opaque artifact key.
    let private finalRoot (store: CacheArtifactStore) = Path.Combine(store.ManagedRoot, "artifacts")

    /// Returns the deterministic opaque final path for an immutable tuple.
    let private finalPath store tuple = Path.Combine(finalRoot store, artifactKey tuple + ".bin")

    /// Returns the deterministic opaque final path from a read-only managed root.
    let private readOnlyFinalPath (reader: CacheArtifactReader) tuple = Path.Combine(reader.ManagedRoot, "artifacts", artifactKey tuple + ".bin")

    /// Validates the exact Product V1 tuple without accepting alternate artifact kinds or digest forms.
    let private validateTuple tuple =
        if tuple.Kind <> "DirectoryVersionZip" then
            Error "Only DirectoryVersionZip artifacts are supported by the calibrated local store."
        elif not (fst (Guid.TryParse tuple.RepositoryId)) then
            Error "Repository identity must be a GUID."
        elif not (fst (Guid.TryParse tuple.DirectoryVersionId)) then
            Error "Directory version identity must be a GUID."
        elif tuple.ExpectedBlake3.Length <> 64
             || tuple.ExpectedBlake3
                |> Seq.exists (fun value ->
                    not (
                        (value >= '0' && value <= '9')
                        || (value >= 'a' && value <= 'f')
                    )) then
            Error "Expected BLAKE3 must be exactly 64 lowercase hexadecimal characters."
        elif tuple.CanonicalIdentity
             <> canonicalIdentity tuple.RepositoryId tuple.DirectoryVersionId tuple.ExpectedBlake3 then
            Error "Artifact identity must include the exact repository, directory version, and BLAKE3 generation."
        else
            Ok()

    /// Creates the reset table that holds only exact Staging and Complete artifact tuples.
    let private ensureArtifactSchema (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "CREATE TABLE IF NOT EXISTS cache_artifact_states (artifact_key TEXT PRIMARY KEY NOT NULL, kind TEXT NOT NULL, canonical_identity TEXT NOT NULL, repository_id TEXT NOT NULL, directory_version_id TEXT NOT NULL, expected_blake3 TEXT NOT NULL, state TEXT NOT NULL CHECK (state IN ('Staging', 'Complete')), operation_identity TEXT NULL);"

        command.ExecuteNonQuery() |> ignore

    /// Reconstructs a tuple from the fixed artifact-state column order.
    let private readTuple (reader: SqliteDataReader) =
        {
            Kind = reader.GetString(0)
            CanonicalIdentity = reader.GetString(1)
            RepositoryId = reader.GetString(2)
            DirectoryVersionId = reader.GetString(3)
            ExpectedBlake3 = reader.GetString(4)
        }

    /// Reads exactly one durable artifact state without exposing raw SQLite tables to callers.
    let private readState (connection: SqliteConnection) key =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT kind, canonical_identity, repository_id, directory_version_id, expected_blake3, state, operation_identity FROM cache_artifact_states WHERE artifact_key = @key;"

        command.Parameters.AddWithValue("@key", key)
        |> ignore

        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            DurableAbsent
        else
            let tuple = readTuple reader

            match reader.GetString(5) with
            | "Staging" when not (reader.IsDBNull(6)) -> DurableStaging(tuple, reader.GetString(6))
            | "Complete" when reader.IsDBNull(6) -> DurableComplete tuple
            | _ -> invalidOp "Cache artifact SQLite state does not satisfy the calibrated state shape."

    /// Verifies BLAKE3 from disk using streaming reads rather than trusting caller-provided bytes.
    let private verifyFile path tuple =
        if not (File.Exists path) then
            false
        else
            use stream = File.OpenRead(path)
            use hasher = Hasher.New()
            let buffer = Array.zeroCreate<byte> 81920
            let mutable read = stream.Read(buffer, 0, buffer.Length)

            while read > 0 do
                hasher.Update(buffer.AsSpan(0, read))
                read <- stream.Read(buffer, 0, buffer.Length)

            let digest = Array.zeroCreate<byte> Hash.Size
            hasher.Finalize(digest)
            Convert.ToHexString(digest).ToLowerInvariant() = tuple.ExpectedBlake3

    /// Opens SQLite without create or write capability for one read-only operation.
    let private openReadOnlyConnection databasePath =
        let connectionString =
            SqliteConnectionStringBuilder(
                DataSource = Uri(databasePath).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            )
                .ToString()

        let connection = new SqliteConnection(connectionString)
        connection.Open()
        connection

    /// Checks that the existing artifact-state table can support exact read queries without initializing schema.
    let private validateReadSchema (connection: SqliteConnection) =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT artifact_key, kind, canonical_identity, repository_id, directory_version_id, expected_blake3, state, operation_identity FROM cache_artifact_states LIMIT 0;"

        use _reader = command.ExecuteReader()
        ()

    /// Reads only an exact Complete row and never classifies or changes other durable residue.
    let private hasExactCompleteRow (connection: SqliteConnection) tuple =
        use command = connection.CreateCommand()

        command.CommandText <-
            "SELECT 1 FROM cache_artifact_states WHERE artifact_key = @key AND kind = @kind AND canonical_identity = @identity AND repository_id = @repositoryId AND directory_version_id = @directoryVersionId AND expected_blake3 = @blake3 AND state = 'Complete' AND operation_identity IS NULL LIMIT 1;"

        command.Parameters.AddWithValue("@key", artifactKey tuple)
        |> ignore

        command.Parameters.AddWithValue("@kind", tuple.Kind)
        |> ignore

        command.Parameters.AddWithValue("@identity", tuple.CanonicalIdentity)
        |> ignore

        command.Parameters.AddWithValue("@repositoryId", tuple.RepositoryId)
        |> ignore

        command.Parameters.AddWithValue("@directoryVersionId", tuple.DirectoryVersionId)
        |> ignore

        command.Parameters.AddWithValue("@blake3", tuple.ExpectedBlake3)
        |> ignore

        command.ExecuteScalar() <> null

    /// Deletes one staging entry when the filesystem allows it.
    /// A leftover entry has a unique name and is never published, so a failed delete waits for a later clearStaging.
    let private tryDeleteStagingEntry entry =
        try
            if Directory.Exists(entry) then
                Directory.Delete(entry, true)
            else
                File.Delete(entry)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    /// Deletes an operation's own staging directory, then gives up ownership.
    /// The directory stays registered during the delete so clearStaging cannot delete it at the same time.
    let private releaseStaging operationDirectory =
        try
            tryDeleteStagingEntry operationDirectory
        finally
            activeStagingDirectories.TryRemove(operationDirectory: string)
            |> ignore

    /// Clears unowned staging entries before a fresh classification or write advances.
    let private clearStaging store =
        let root = stagingRoot store

        if Directory.Exists root then
            for entry in Directory.EnumerateFileSystemEntries(root) do
                if not (activeStagingDirectories.ContainsKey(entry)) then
                    tryDeleteStagingEntry entry
        else
            Directory.CreateDirectory(root) |> ignore

    /// Deletes only the exact Staging row after its incomplete owned residue has been handled.
    let private deleteExactStaging (connection: SqliteConnection) tuple =
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "DELETE FROM cache_artifact_states WHERE artifact_key = @key AND kind = @kind AND canonical_identity = @identity AND repository_id = @repositoryId AND directory_version_id = @directoryVersionId AND expected_blake3 = @blake3 AND state = 'Staging';"

        command.Parameters.AddWithValue("@key", artifactKey tuple)
        |> ignore

        command.Parameters.AddWithValue("@kind", tuple.Kind)
        |> ignore

        command.Parameters.AddWithValue("@identity", tuple.CanonicalIdentity)
        |> ignore

        command.Parameters.AddWithValue("@repositoryId", tuple.RepositoryId)
        |> ignore

        command.Parameters.AddWithValue("@directoryVersionId", tuple.DirectoryVersionId)
        |> ignore

        command.Parameters.AddWithValue("@blake3", tuple.ExpectedBlake3)
        |> ignore

        if command.ExecuteNonQuery() <> 1 then
            invalidOp "Exact staging state disappeared during restart cleanup."

        transaction.Commit()

    /// Changes only the exact current Staging tuple and operation into the durable commit-point state.
    let private markComplete (connection: SqliteConnection) tuple operationIdentity =
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "UPDATE cache_artifact_states SET state = 'Complete', operation_identity = NULL WHERE artifact_key = @key AND kind = @kind AND canonical_identity = @identity AND repository_id = @repositoryId AND directory_version_id = @directoryVersionId AND expected_blake3 = @blake3 AND state = 'Staging' AND operation_identity = @operationIdentity;"

        command.Parameters.AddWithValue("@key", artifactKey tuple)
        |> ignore

        command.Parameters.AddWithValue("@kind", tuple.Kind)
        |> ignore

        command.Parameters.AddWithValue("@identity", tuple.CanonicalIdentity)
        |> ignore

        command.Parameters.AddWithValue("@repositoryId", tuple.RepositoryId)
        |> ignore

        command.Parameters.AddWithValue("@directoryVersionId", tuple.DirectoryVersionId)
        |> ignore

        command.Parameters.AddWithValue("@blake3", tuple.ExpectedBlake3)
        |> ignore

        command.Parameters.AddWithValue("@operationIdentity", operationIdentity)
        |> ignore

        if command.ExecuteNonQuery() <> 1 then
            invalidOp "Exact staging tuple was not current at the Complete transaction."

        transaction.Commit()

    /// Record an incomplete publication before moving a new ZIP or replacing an exact damaged one.
    let private beginStaging (connection: SqliteConnection) tuple operationIdentity replacing =
        use transaction = connection.BeginTransaction()
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            if replacing then
                "UPDATE cache_artifact_states SET state = 'Staging', operation_identity = @operationIdentity WHERE artifact_key = @key AND kind = @kind AND canonical_identity = @identity AND repository_id = @repositoryId AND directory_version_id = @directoryVersionId AND expected_blake3 = @blake3 AND state = 'Complete' AND operation_identity IS NULL;"
            else
                "INSERT INTO cache_artifact_states (artifact_key, kind, canonical_identity, repository_id, directory_version_id, expected_blake3, state, operation_identity) VALUES (@key, @kind, @identity, @repositoryId, @directoryVersionId, @blake3, 'Staging', @operationIdentity);"

        command.Parameters.AddWithValue("@key", artifactKey tuple)
        |> ignore

        command.Parameters.AddWithValue("@kind", tuple.Kind)
        |> ignore

        command.Parameters.AddWithValue("@identity", tuple.CanonicalIdentity)
        |> ignore

        command.Parameters.AddWithValue("@repositoryId", tuple.RepositoryId)
        |> ignore

        command.Parameters.AddWithValue("@directoryVersionId", tuple.DirectoryVersionId)
        |> ignore

        command.Parameters.AddWithValue("@blake3", tuple.ExpectedBlake3)
        |> ignore

        command.Parameters.AddWithValue("@operationIdentity", operationIdentity)
        |> ignore

        if command.ExecuteNonQuery() <> 1 then
            invalidOp "Could not stage the exact ZIP for publication."

        transaction.Commit()

    /// Keeps inspection and ordinary commits read-only when Complete bytes disagree.
    let private requireReset _ = RecoveryRequired "Complete SQLite state disagrees with the final file; explicit local reset is required."

    /// Always verify interrupted publications. Only an exact Complete row can use the caller's lookup policy.
    let private classifyWithConnection store tuple (connection: SqliteConnection) onComplete =
        ensureArtifactSchema connection
        let key = artifactKey tuple

        match readState connection key with
        | DurableAbsent ->
            let final = finalPath store tuple

            if File.Exists final then
                RecoveryRequired "An absent SQLite row has an owned final file; explicit local reset is required."
            else
                clearStaging store
                Absent
        | DurableStaging (current, _) when current <> tuple ->
            Conflict "A staging row already owns this opaque artifact key with a conflicting immutable tuple."
        | DurableStaging (current, operationIdentity) ->
            let final = finalPath store current

            try
                if verifyFile final current then
                    markComplete connection current operationIdentity
                    clearStaging store
                    Hit final
                else
                    if File.Exists final then File.Delete(final)

                    clearStaging store
                    deleteExactStaging connection current
                    Absent
            with
            // An open reader can still prevent cleanup after a refused replacement. Keep Staging for the next lookup.
            | :? IOException
            | :? UnauthorizedAccessException -> RecoveryRequired "The Cache could not recover the interrupted ZIP publication."
        | DurableComplete current when current <> tuple -> Conflict "Complete content already owns this opaque artifact key with a conflicting immutable tuple."
        | DurableComplete current -> onComplete (finalPath store current)

    /// Explicit inspection and ordinary commits still check the stored bytes.
    let private verifiedHit tuple path = if verifyFile path tuple then Hit path else requireReset path

    /// Interrupts one focused test execution immediately before or after its named effect boundary.
    let private executeEffect failurePoint effect action =
        match failurePoint with
        | Some point when point.Effect = effect && point.Moment = Before -> raise (CacheArtifactInjectedFailure(effect, Before))
        | _ -> ()

        action ()

        match failurePoint with
        | Some point when point.Effect = effect && point.Moment = After -> raise (CacheArtifactInjectedFailure(effect, After))
        | _ -> ()

    /// Streams source bytes into a staged file and returns the independently observed BLAKE3 digest.
    let private writeAndHash stagedPath (source: Stream) =
        use destination = new FileStream(stagedPath, FileMode.Open, FileAccess.Write, FileShare.None)
        use hasher = Hasher.New()
        let buffer = Array.zeroCreate<byte> 81920
        let mutable read = source.Read(buffer, 0, buffer.Length)

        while read > 0 do
            destination.Write(buffer, 0, read)
            hasher.Update(buffer.AsSpan(0, read))
            read <- source.Read(buffer, 0, buffer.Length)

        destination.Flush(true)

        let digest = Array.zeroCreate<byte> Hash.Size
        hasher.Finalize(digest)
        Convert.ToHexString(digest).ToLowerInvariant()

    /// Opens one managed artifact root after the private storage database has already gained process ownership.
    let create (store: CacheStore) managedRoot =
        if String.IsNullOrWhiteSpace managedRoot then
            invalidArg (nameof managedRoot) "Managed artifact root is required."

        let root =
            Path
                .GetFullPath(managedRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        CacheStore.withStoreOperation store (fun databasePath ->
            Directory.CreateDirectory(root) |> ignore

            Directory.CreateDirectory(Path.Combine(root, "staging"))
            |> ignore

            Directory.CreateDirectory(Path.Combine(root, "artifacts"))
            |> ignore

            use connection = CacheStore.openConnection databasePath
            ensureArtifactSchema connection)

        { Store = store; ManagedRoot = root }

    /// Finish the lookup under the publication lock, after closing SQLite so a busy retry cannot reopen a stream.
    let private lookupWith store tuple onComplete finish =
        match validateTuple tuple with
        | Error message -> finish (Rejected message)
        | Ok () ->
            try
                CacheStore.withStoreOperation store.Store (fun databasePath ->
                    CacheStore.withBusyRetry (fun () ->
                        use connection = CacheStore.openConnection databasePath
                        classifyWithConnection store tuple connection onComplete)
                    |> finish)
            with
            | :? InvalidOperationException -> finish (RecoveryRequired "Cache artifact metadata is invalid; explicit local reset is required.")

    /// Return the classification directly for inspection and fill decisions.
    let private lookup store tuple onComplete = lookupWith store tuple onComplete id

    /// Inspect the bytes even for a previously completed ZIP.
    let inspect store tuple = lookup store tuple (verifiedHit tuple)

    /// Never serve or replace a missing file or a link in the managed artifact directory.
    let private ownedFile (file: FileInfo) =
        file.Exists
        && not (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
        && not (file.Directory.Attributes.HasFlag(FileAttributes.ReparsePoint))

    /// Allow the overlap test to start a repair between selecting the ZIP and opening its handle.
    let internal locateForGetWith (beforeOpen: unit -> unit) store tuple =
        /// A file removed or locked by another process is unavailable to this GET.
        let openResponse outcome =
            match outcome with
            | Hit path ->
                try
                    if ownedFile (FileInfo path) then
                        beforeOpen ()
                        Ok(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read ||| FileShare.Delete))
                    else
                        Error(requireReset path)
                with
                | :? IOException
                | :? UnauthorizedAccessException -> Error(RecoveryRequired "The Cache could not open the ZIP.")
            | other -> Error other

        lookupWith store tuple Hit openResponse

    /// Open the selected ZIP before a repair can replace it. The response owns the handle and streams outside the lock.
    let internal locateForGet store tuple = locateForGetWith ignore store tuple

    /// The coordinator owns this tuple until publication. Remember which damaged file it checked before downloading.
    let internal inspectForFill store tuple =
        let mutable damaged = None

        let outcome =
            lookup store tuple (fun path ->
                try
                    let file = FileInfo path

                    if not (ownedFile file) then
                        requireReset path
                    elif verifyFile path tuple then
                        Hit path
                    else
                        damaged <- Some(file.Length, file.LastWriteTimeUtc)
                        Absent
                with
                | :? IOException
                | :? UnauthorizedAccessException -> RecoveryRequired "The Cache could not inspect the stored ZIP.")

        outcome, damaged

    /// Opens only pre-existing readable Cache locations and fails without creating a database, root, lock, or schema.
    let createReader databasePath managedRoot =
        if String.IsNullOrWhiteSpace databasePath then
            invalidArg (nameof databasePath) "Cache database path is required."

        if String.IsNullOrWhiteSpace managedRoot then
            invalidArg (nameof managedRoot) "Managed artifact root is required."

        let database = Path.GetFullPath(databasePath)

        let root =
            Path
                .GetFullPath(managedRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        let artifacts = Path.Combine(root, "artifacts")

        if not (File.Exists database) then
            invalidOp "The configured Cache database must already exist."

        if
            not (Directory.Exists root)
            || not (Directory.Exists artifacts)
        then
            invalidOp "The configured Cache managed root and artifact directory must already exist."

        Directory.EnumerateFileSystemEntries(root)
        |> Seq.tryHead
        |> ignore

        Directory.EnumerateFileSystemEntries(artifacts)
        |> Seq.tryHead
        |> ignore

        use connection = openReadOnlyConnection database
        validateReadSchema connection
        CacheArtifactReader(database, root)

    /// Returns a final path only when the request exactly selects Complete metadata and independently verified bytes.
    let read (reader: CacheArtifactReader) tuple =
        match validateTuple tuple with
        | Error message -> Rejected message
        | Ok () ->
            use connection = openReadOnlyConnection reader.DatabasePath

            if not (hasExactCompleteRow connection tuple) then
                Absent
            else
                let path = readOnlyFinalPath reader tuple

                try
                    if verifyFile path tuple then Hit path else Absent
                with
                | :? IOException
                | :? UnauthorizedAccessException -> Absent

    /// Commits one streamed immutable artifact in the proven effect order and exposes success only after recheck.
    let private commitInternal store tuple (source: Stream) failurePoint =
        match validateTuple tuple with
        | Error message -> Rejected message
        | Ok () ->
            CacheStore.withStoreOperation store.Store (fun databasePath ->
                CacheStore.withBusyRetry (fun () ->
                    use connection = CacheStore.openConnection databasePath

                    match classifyWithConnection store tuple connection (verifiedHit tuple) with
                    | Hit path -> Hit path
                    | Conflict message -> Conflict message
                    | RecoveryRequired message -> RecoveryRequired message
                    | Rejected message -> Rejected message
                    | Filled -> invalidOp "Artifact classification cannot report Filled before a write."
                    | Absent ->
                        let key = artifactKey tuple
                        let operationIdentity = Guid.NewGuid().ToString("N")
                        let operationDirectory = Path.Combine(stagingRoot store, operationIdentity)
                        let stagedPath = Path.Combine(operationDirectory, key + "." + operationIdentity + ".part")
                        let final = finalPath store tuple

                        executeEffect failurePoint StagingAllocation (fun () ->
                            Directory.CreateDirectory(operationDirectory)
                            |> ignore)

                        executeEffect failurePoint StagingFileCreation (fun () ->
                            use _stream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                            ())

                        let mutable observedBlake3 = String.Empty

                        executeEffect failurePoint ByteWriteAndClose (fun () -> observedBlake3 <- writeAndHash stagedPath source)

                        executeEffect failurePoint Blake3Verification (fun () ->
                            if
                                observedBlake3 <> tuple.ExpectedBlake3
                                || not (verifyFile stagedPath tuple)
                            then
                                invalidOp "Staged bytes failed exact lowercase BLAKE3 verification.")

                        executeEffect failurePoint StagingStateTransaction (fun () -> beginStaging connection tuple operationIdentity false)
                        executeEffect failurePoint FinalFilePublication (fun () -> File.Move(stagedPath, final, false))
                        executeEffect failurePoint CompleteStateTransaction (fun () -> markComplete connection tuple operationIdentity)
                        executeEffect failurePoint TerminalSuccessPublication ignore

                        if not (verifyFile final tuple) then
                            invalidOp "Terminal success requires verified final bytes."

                        match readState connection key with
                        | DurableComplete current when current = tuple -> Filled
                        | _ -> invalidOp "Terminal success requires exact Complete SQLite state."))

    /// Commits one immutable stream without exposing the test-only failure injector to production callers.
    let commit store tuple source = commitInternal store tuple source None

    /// Streams and verifies source bytes on the managed filesystem without holding the global store-operation lock.
    let stage store tuple (source: Stream) =
        match validateTuple tuple with
        | Error message -> Error message
        | Ok () ->
            let operationIdentity = Guid.NewGuid().ToString("N")
            let operationDirectory = Path.Combine(stagingRoot store, operationIdentity)

            let stagedPath =
                Path.Combine(
                    operationDirectory,
                    artifactKey tuple
                    + "."
                    + operationIdentity
                    + ".part"
                )

            if not (activeStagingDirectories.TryAdd(operationDirectory, 0uy)) then
                invalidOp "A generated Cache staging identity was already active."

            try
                Directory.CreateDirectory(operationDirectory)
                |> ignore

                use _created = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                _created.Dispose()
                let observedBlake3 = writeAndHash stagedPath source

                if observedBlake3 <> tuple.ExpectedBlake3 then
                    Error "Staged bytes failed exact lowercase BLAKE3 verification."
                else
                    Ok(CacheStagedArtifact(tuple, operationIdentity, stagedPath))
            with
            | _ ->
                releaseStaging operationDirectory
                reraise ()
            |> function
                | Ok staged -> Ok staged
                | Error message ->
                    releaseStaging operationDirectory
                    Error message

    /// Allow storage tests to model the files left behind by a failed replacement.
    let internal publishWithReplacement replace store damaged (staged: CacheStagedArtifact) =
        let tuple = staged.Tuple
        let operationDirectory = Path.GetDirectoryName(staged.Path)

        try
            CacheStore.withStoreOperation store.Store (fun databasePath ->
                CacheStore.withBusyRetry (fun () ->
                    use connection = CacheStore.openConnection databasePath

                    /// Verify the entire staged file before making its bytes visible.
                    let publish replaceCorrupt final =
                        if not (verifyFile staged.Path tuple) then
                            Rejected "Staged bytes changed after integrity verification."
                        elif replaceCorrupt then
                            // Replacement can fail after the old file disappears. Staging lets the next lookup recover either outcome.
                            beginStaging connection tuple staged.OperationIdentity true

                            try
                                replace staged.Path final
                                markComplete connection tuple staged.OperationIdentity
                                Filled
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException -> RecoveryRequired "The Cache could not replace the damaged ZIP."
                        else
                            beginStaging connection tuple staged.OperationIdentity false
                            File.Move(staged.Path, final, false)
                            markComplete connection tuple staged.OperationIdentity
                            Filled

                    /// A different publisher may have won while staging. Check changed files before replacing them.
                    let complete final =
                        let file = FileInfo(final)

                        if not (ownedFile file) then
                            requireReset final
                        elif damaged
                             <> Some(file.Length, file.LastWriteTimeUtc)
                             && verifyFile final tuple then
                            Hit final
                        else
                            clearStaging store
                            publish true final

                    match classifyWithConnection store tuple connection complete with
                    | Absent -> publish false (finalPath store tuple)
                    | outcome -> outcome))
        finally
            releaseStaging operationDirectory

    /// Replace a damaged ZIP on the same volume while existing readers keep their open handles.
    let internal publishAfterInspection store damaged staged =
        publishWithReplacement (fun source destination -> File.Replace(source, destination, null)) store damaged staged

    /// Independent publishers have no earlier inspection of the stored file.
    let publishStaged store staged = publishAfterInspection store None staged

    /// Commits one immutable stream with one focused GC-CAL-00 failure injection for production proof.
    let internal commitWithFailure store tuple source failurePoint = commitInternal store tuple source (Some failurePoint)

    /// Returns an opaque managed final path only for focused production tests that validate residue behavior.
    let internal finalPathForTest store tuple = finalPath store tuple

    /// Returns an opaque owned staging path only for focused production tests that create unknown residue.
    let internal unknownStagingPathForTest store tuple = Path.Combine(stagingRoot store, artifactKey tuple + ".unknown.part")
