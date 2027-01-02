namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Data.Sqlite
open NodaTime
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups maintenance cli coverage for the CLI test project.
[<NonParallelizable>]
module MaintenanceCliTests =
    /// Sets ansi console output needed by the test scenario.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs with captured stdout and stderr for test scenarios.
    let private runWithCapturedStdoutAndStderr (args: string array) =
        use standardOutWriter = new StringWriter()
        use standardErrorWriter = new StringWriter()
        let originalOut = Console.Out
        let originalError = Console.Error

        try
            Console.SetOut(standardOutWriter)
            Console.SetError(standardErrorWriter)
            setAnsiConsoleOutput standardOutWriter
            use _policy = Services.beginLibraryPolicy Array.empty
            let exitCode = TestUserDirectory.runMain args
            exitCode, standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            setAnsiConsoleOutput originalOut

    /// Runs the supplied action with temp repo applied.
    let private withTempRepo (action: string -> unit) =
        let tempDir = Path.Combine(Path.GetTempPath(), $"grace-maintenance-cli-tests-{Guid.NewGuid():N}")
        let graceDir = Path.Combine(tempDir, Constants.GraceConfigDirectory)
        Directory.CreateDirectory(graceDir) |> ignore
        File.WriteAllText(Path.Combine(graceDir, Constants.GraceConfigFileName), "{}")
        File.WriteAllText(Path.Combine(tempDir, "tracked.txt"), "tracked content")

        let originalDir = Environment.CurrentDirectory

        try
            Environment.CurrentDirectory <- tempDir
            resetConfiguration ()
            action tempDir
        finally
            resetConfiguration ()
            Environment.CurrentDirectory <- originalDir

            if Directory.Exists(tempDir) then
                try
                    Directory.Delete(tempDir, true)
                with _ ->
                    ()

    /// Parses json output for test assertions.
    let private parseJsonOutput (output: string) =
        output.StartsWith("{", StringComparison.Ordinal) |> should equal true

        JsonDocument.Parse(output)

    /// Executes a scalar integer query against the local state database.
    let private executeScalarInt (connection: SqliteConnection) (sql: string) =
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteScalar() |> Convert.ToInt32

    /// Writes a SQL statement against the local state database for maintenance command setup.
    let private executeNonQuery (connection: SqliteConnection) (sql: string) =
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteNonQuery() |> ignore

    /// Seeds durable Watch journal rows without persisting raw watcher event payloads.
    let private seedWatchJournalRows root throughSequence appliedThrough =
        let dbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

        LocalStateDb.ensureDbInitialized dbPath
        |> Async.AwaitTask
        |> Async.RunSynchronously

        use connection = new SqliteConnection($"Data Source={dbPath}")
        connection.Open()

        for sequence in [| 1L .. throughSequence |] do
            executeNonQuery
                connection
                $"INSERT INTO watch_journal (sequence, created_at_unix_ticks, difference_type, entry_type, relative_path) VALUES ({sequence}, {sequence}, 'Change', 'File', 'file-{sequence}.txt');"

        executeNonQuery connection $"UPDATE meta SET value = '{appliedThrough}' WHERE key = 'AppliedThroughSequence';"

    /// Counts local state rows so maintenance reset tests can prove destructive scope.
    let private countRows root tableName =
        let dbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
        use connection = new SqliteConnection($"Data Source={dbPath}")
        connection.Open()
        executeScalarInt connection $"SELECT COUNT(*) FROM {tableName};"

    /// Gets corrupt backups needed by the maintenance command mutation assertions.
    let private getCorruptBackups root =
        let graceDir = Path.Combine(root, Constants.GraceConfigDirectory)

        if Directory.Exists(graceDir) then
            Directory.GetFiles(graceDir, "grace-local.corrupt.*.db")
        else
            Array.empty

    /// Captures database bytes so read-only diagnostic commands can prove they did not repair local state.
    let private snapshotFile path =
        if File.Exists(path) then
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            use reader = new BinaryReader(stream)
            Some(reader.ReadBytes(int stream.Length), File.GetLastWriteTimeUtc(path))
        else
            None

    /// Seeds only stale schema metadata so show-journal can prove read-only diagnostic behavior.
    let private seedSchemaVersionOnly root schemaVersion =
        let dbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
        use connection = new SqliteConnection($"Data Source={dbPath}")
        connection.Open()
        executeNonQuery connection "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        executeNonQuery connection $"INSERT OR REPLACE INTO meta (key, value) VALUES ('schema_version', '{schemaVersion}');"

    /// Writes a fresh Watch IPC snapshot so clear-journal can prove the v1 single-writer refusal.
    let private writeLiveWatchIpc () =
        let current = Current()

        let status: Services.GraceWatchStatus =
            {
                UpdatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                IsStartupClaim = false
                RepositoryId = current.RepositoryId
                RepositoryName = RepositoryName current.RepositoryName
                BranchId = current.BranchId
                BranchName = BranchName current.BranchName
                ConfigurationVersionId = current.ConfigurationVersionId
                RootDirectory = current.RootDirectory
                HasPendingWatchWork = false
                IsWorkingTreeClean = true
                RootDirectoryId = Guid.NewGuid()
                RootDirectorySha256Hash = Sha256Hash "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                RootDirectoryBlake3Hash = Blake3Hash "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
                LastFileUploadInstant = Instant.MinValue
                LastDirectoryVersionInstant = Instant.MinValue
                DirectoryIds = HashSet<DirectoryVersionId>()
            }

        let ipcFileName = Services.IpcFileName()

        Directory.CreateDirectory(Path.GetDirectoryName(ipcFileName)) |> ignore

        File.WriteAllText(ipcFileName, Grace.Shared.Utilities.serialize status)

    /// Writes an unreadable Watch IPC payload for conservative clear-journal refusal coverage.
    let private writeUnreadableWatchIpc () =
        let ipcFileName = Services.IpcFileName()

        Directory.CreateDirectory(Path.GetDirectoryName(ipcFileName)) |> ignore

        File.WriteAllText(ipcFileName, "{")

    /// Asserts that clean json stdout matches the expected contract.
    let private assertCleanJsonStdout (standardOut: string) =
        standardOut |> should not' (contain "Elapsed:")

        standardOut |> should not' (contain "Reading Grace index file")

        standardOut |> should not' (contain "Scanning working directory")

        standardOut
        |> should not' (contain "All values taken from the local Grace status file")

        standardOut |> should not' (contain "Number of differences")

        standardOut |> should not' (contain "Number of directories")

        parseJsonOutput standardOut

    /// Runs json maintenance for test scenarios.
    let private runJsonMaintenance args = runWithCapturedStdoutAndStderr (Array.append [| "--output"; "Json"; "maintenance" |] args)

    /// Records the working directory in local status and the object cache index. It calls Grace's own functions because the
    /// update-index command also uploads to a server.
    let internal createIndex () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "maintenance"; "update-index" |])

        (task {
            let! previousStatus = Services.readGraceStatusFile ()
            let! status = Services.createNewGraceStatusFile previousStatus parseResult
            do! Services.writeGraceStatusFile status
            do! Services.upsertObjectCache status.Index.Values
        })
            .GetAwaiter()
            .GetResult()

    /// Silent hides all six reports. Clearing the journal still removes the seeded rows.
    [<TestCase("scan")>]
    [<TestCase("stats")>]
    [<TestCase("list-contents")>]
    [<TestCase("show-journal")>]
    [<TestCase("clear-journal")>]
    [<TestCase("check-ignore-entries")>]
    let ``silent maintenance success writes nothing`` (command: string) =
        withTempRepo (fun root ->
            try
                createIndex ()

                if command = "show-journal" || command = "clear-journal" then
                    seedWatchJournalRows root 3L 2L

                if command = "scan" then
                    File.WriteAllText(Path.Combine(root, "added.txt"), "new content")

                let exitCode, output, errors = runWithCapturedStdoutAndStderr [| "--output"; "Silent"; "maintenance"; command |]
                exitCode |> should equal 0
                output |> should equal String.Empty
                errors |> should equal String.Empty

                if command = "clear-journal" then
                    countRows root "watch_journal" |> should equal 0
            finally
                // Windows keeps the database open in the local state and journal helpers' separate pools.
                let path = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
                let settings = SqliteConnectionStringBuilder(DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 30)
                use state = new SqliteConnection(settings.ToString())
                use journal = new SqliteConnection($"Data Source={path}")
                SqliteConnection.ClearPool state
                SqliteConnection.ClearPool journal)

    /// Writes status meta only snapshot needed by the test scenario.
    let private writeStatusMetaOnlySnapshot root =
        let status =
            { GraceStatus.Default with
                RootDirectoryId = DirectoryVersionId("11111111-1111-1111-1111-111111111111")
                RootDirectorySha256Hash = Sha256Hash "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                RootDirectoryBlake3Hash = Blake3Hash "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            }

        LocalStateDb.replaceStatusSnapshot (Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)) status
        |> Async.AwaitTask
        |> Async.RunSynchronously

    /// Writes status metadata whose root SHA-256 is known but whose root BLAKE3 is missing.
    let private writeStatusMetaWithoutBlake3Snapshot root =
        let status =
            { GraceStatus.Default with
                RootDirectoryId = DirectoryVersionId("11111111-1111-1111-1111-111111111111")
                RootDirectorySha256Hash = Sha256Hash "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                RootDirectoryBlake3Hash = Blake3Hash String.Empty
            }

        LocalStateDb.replaceStatusSnapshot (Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)) status
        |> Async.AwaitTask
        |> Async.RunSynchronously

    /// Runs a human-output maintenance command and returns stdout after asserting it exited cleanly.
    let private runHumanMaintenance args =
        let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr (Array.append [| "maintenance" |] args)
        exitCode |> should equal 0
        standardError |> should equal String.Empty
        standardOut

    /// Reads the full root hashes that maintenance stats JSON reports for the current index.
    let private readRootHashes () =
        let _, standardOut, _ = runJsonMaintenance [| "stats" |]
        use document = parseJsonOutput standardOut
        let returnValue = document.RootElement.GetProperty("ReturnValue")

        returnValue.GetProperty("RootBlake3Hash").GetString(), returnValue.GetProperty("RootSha256Hash").GetString()

    /// Returns the single root hash line without ANSI styling, so assertions pin its exact text and hash length.
    let private rootHashLine (output: string) =
        Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty).Split('\n')
        |> Array.map (fun line -> line.Trim())
        |> Array.filter (fun line -> line.Contains("Root BLAKE3 version hash:", StringComparison.Ordinal))
        |> Array.exactlyOne

    /// Returns the single root directory row of the list-contents directory listing without ANSI styling.
    let private rootDirectoryRow (output: string) =
        Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty).Split('\n')
        |> Array.filter (fun line -> Text.RegularExpressions.Regex.IsMatch(line, @"\s/\.(\s|$)"))
        |> Array.exactlyOne

    /// Removes ANSI styling, line wrapping, and spaces so full-hash assertions do not depend on console width.
    let private withoutWhitespace (value: string) = Text.RegularExpressions.Regex.Replace(value, @"\x1b\[[0-9;]*m|\s", String.Empty)

    /// Uses a valid Spectre color name in the path and an unknown tag in the file name.
    let private writeBracketedFile root =
        let directory = Directory.CreateDirectory(Path.Combine(root, "app", "[red]pages"))
        File.WriteAllText(Path.Combine(directory.FullName, "[id].tsx"), "page")

    /// Both the indexed RelativePath and the file name should be printable as written.
    [<Test>]
    let ``maintenance list-contents prints literal brackets in paths and file names`` () =
        withTempRepo (fun root ->
            writeBracketedFile root
            createIndex ()

            let output = runHumanMaintenance [| "list-contents" |] |> withoutWhitespace

            Assert.That(output, Does.Contain("/app/[red]pages"))
            Assert.That(output, Does.Contain("|-[id].tsx")))

    /// Scan prints differences and new DirectoryVersions separately, with and without progress.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    let ``maintenance scan prints literal brackets in differences and new DirectoryVersions`` (mode: string) =
        withTempRepo (fun root ->
            createIndex ()
            writeBracketedFile root

            let output = runHumanMaintenance [| "scan"; "--output"; mode |] |> withoutWhitespace

            Assert.That(output, Does.Contain("app/[red]pages/[id].tsx"))
            Assert.That(output, Does.Contain("RelativePath:app/[red]pages")))

    /// Check both kinds of ignore entry, including the wildcard Grace adds to directory patterns.
    [<Test>]
    let ``maintenance check-ignore-entries prints literal brackets in both lists`` () =
        withTempRepo (fun root ->
            File.WriteAllLines(Path.Combine(root, Constants.GraceIgnoreFileName), [| "app/[red]pages"; "[id].tsx" |])

            let output = runHumanMaintenance [| "check-ignore-entries" |] |> withoutWhitespace

            Assert.That(output, Does.Contain("Directoryignoreentries:*app/[red]pages"))
            Assert.That(output, Does.Contain("Fileignoreentries:[id].tsx")))

    /// Verifies that maintenance check ignore entries json emits one clean envelope.
    [<Test>]
    let ``maintenance check ignore entries json emits one clean envelope`` () =
        withTempRepo (fun _ ->
            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "check-ignore-entries" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            standardOut |> should not' (contain "Directory ignore entries:")

            use document = assertCleanJsonStdout standardOut
            let root = document.RootElement

            root.GetProperty("ReturnValue").GetProperty("DirectoryEntries").ValueKind
            |> should equal JsonValueKind.Array

            root.GetProperty("ReturnValue").GetProperty("FileEntries").ValueKind
            |> should equal JsonValueKind.Array

            root.GetProperty("Properties").ValueKind |> should equal JsonValueKind.Array)

    /// Verifies that maintenance update index json exception emits one clean error envelope.
    [<Test>]
    let ``maintenance update-index json exception emits one clean error envelope`` () =
        withTempRepo (fun root ->
            let localStateDbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            Directory.CreateDirectory(localStateDbPath) |> ignore

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "update-index" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            standardOut |> should not' (contain "Elapsed:")

            standardOut |> should not' (contain "Reading existing Grace index file")

            standardOut |> should not' (contain "Computing new Grace index file")

            standardOut |> should not' (contain "Writing new Grace index file")

            standardOut |> should not' (contain "Number of directories scanned")

            use document = assertCleanJsonStdout standardOut
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString()
            |> should contain "Exception in UpdateIndex:"

            /// Tracks return Value changes so this scenario can assert the resulting side effect explicitly.
            let mutable returnValue = Unchecked.defaultof<JsonElement>

            rootElement.TryGetProperty("ReturnValue", &returnValue) |> should equal false)

    /// Only fixed operation names may reach NUnit. Blob paths can include filenames and generated IDs.
    let private loopbackOperation (route: string) =
        match route.ToLowerInvariant() with
        | "/libraries/catalog/get" -> "catalog.get"
        | "/storage/getuploadmetadataforfiles" -> "getUploadMetadataForFiles"
        | "/storage/startmanifestuploadsession" -> "startManifestUploadSession"
        | "/storage/discovercontentblocks" -> "discoverContentBlocks"
        | "/storage/registercontentblockupload" -> "registerContentBlockUpload"
        | "/storage/getcontentblockuploaduri" -> "getContentBlockUploadUri"
        | "/storage/confirmcontentblockupload" -> "confirmContentBlockUpload"
        | "/storage/finalizemanifestupload" -> "finalizeManifestUpload"
        | "/directory/getdirectoryversionsrecursive" -> "getDirectoryVersionsRecursive"
        | "/directory/savedirectoryversions" -> "saveDirectoryVersions"
        | "/branch/save" -> "branch.save"
        | path when path.StartsWith("/blobs/", StringComparison.Ordinal) -> "blob"
        | _ -> "other"

    /// The last body each loopback server received for each blob, by the blob's full address. Every server has its own port.
    let private receivedBlobs = ConcurrentDictionary<string, byte array>()

    /// Gives `action` a repository with three files, and a function that runs the real CLI there against a loopback stand-in for
    /// Grace Server and its object storage and returns the exit code, stdout, and stderr.
    /// `refuse` receives each request path and returns the HTTP status and error text to answer with, or None to succeed.
    /// Status 0 loses the connection partway through the answer.
    let private withCatalogServer
        (record: DirectoryVersion -> unit)
        catalog
        observe
        (trace: string -> unit)
        (refuse: string -> (int * string) option)
        (action: string -> (string list -> int * string * string) -> unit)
        =
        withTempRepo (fun root ->
            File.WriteAllText(Path.Combine(root, "second.txt"), "second content")
            File.WriteAllText(Path.Combine(root, "third.txt"), "third content")

            let configuration = Current()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.BranchId <- Guid.NewGuid()
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

            use port = new TcpListener(IPAddress.Loopback, 0)
            port.Start()
            let uri = $"http://127.0.0.1:{(port.LocalEndpoint :?> IPEndPoint).Port}"
            port.Stop()
            configuration.ServerUri <- uri
            saveConfigFile (Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) configuration
            use listener = new HttpListener()
            listener.Prefixes.Add(uri + "/")
            listener.Start()
            trace "listener started"
            use stop = new CancellationTokenSource()

            let server =
                task {
                    try
                        while not stop.IsCancellationRequested do
                            trace "waiting for request"
                            let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                            use response = context.Response
                            let route = context.Request.Url.AbsolutePath
                            trace $"accepted {loopbackOperation route}"
                            response.KeepAlive <- false
                            use content = new MemoryStream()
                            do! context.Request.InputStream.CopyToAsync(content)
                            trace "request body read"
                            observe (route.ToLowerInvariant()) (Encoding.UTF8.GetString(content.ToArray()))

                            let body =
                                match refuse route with
                                | Some(0, _) -> null
                                | Some(status, error) ->
                                    response.StatusCode <- status
                                    serialize (GraceError.Create error "loopback")
                                | None when route.StartsWith("/blobs/", StringComparison.Ordinal) ->
                                    receivedBlobs[uri + route] <- content.ToArray()
                                    response.StatusCode <- 201
                                    response.Headers["ETag"] <- "\"loopback\""
                                    response.Headers["Last-Modified"] <- "Tue, 01 Jan 2030 00:00:00 GMT"
                                    String.Empty
                                | None when route.EndsWith("/isEmpty", StringComparison.OrdinalIgnoreCase) ->
                                    serialize (GraceReturnValue.Create true "loopback")
                                | None when route.EndsWith("/branch/get", StringComparison.OrdinalIgnoreCase) ->
                                    let branch = { Grace.Types.Branch.BranchDto.Default with BranchId = configuration.BranchId; SaveEnabled = true }
                                    serialize (GraceReturnValue.Create branch "loopback")
                                | None when route.EndsWith("/getUploadMetadataForFiles", StringComparison.OrdinalIgnoreCase) ->
                                    let request =
                                        deserialize<Grace.Shared.Parameters.Storage.GetUploadMetadataForFilesParameters>(
                                            Encoding.UTF8.GetString(content.ToArray())
                                        )

                                    let uploads =
                                        request.FileVersions
                                        |> Seq.map (fun file ->
                                            {
                                                RelativePath = file.RelativePath
                                                BlobUriWithSasToken = Uri($"{uri}/blobs/{file.RelativePath}")
                                                Sha256Hash = file.Sha256Hash
                                                Blake3Hash = file.Blake3Hash
                                                ContentReference = file.ContentReference
                                            }
                                            : Grace.Shared.Parameters.Storage.UploadMetadata)

                                    serialize (GraceReturnValue.Create (List<Grace.Shared.Parameters.Storage.UploadMetadata>(uploads)) "loopback")
                                | None when route.Equals("/repository/IsEmpty", StringComparison.OrdinalIgnoreCase) ->
                                    serialize (GraceReturnValue.Create true "loopback")
                                | None when route.EndsWith("/libraries/catalog/get", StringComparison.OrdinalIgnoreCase) ->
                                    let catalog: Grace.Types.Library.LibraryCatalogDto =
                                        {
                                            RepositoryId = configuration.RepositoryId
                                            Version = Guid.NewGuid()
                                            Libraries = catalog ()
                                            CreatedAt = getCurrentInstant ()
                                            CreatedBy = "loopback"
                                            PreviousVersion = None
                                        }

                                    serialize (GraceReturnValue.Create catalog "loopback")
                                | None when route.EndsWith("/discoverContentBlocks", StringComparison.OrdinalIgnoreCase) ->
                                    let discovery: Grace.Shared.Parameters.Storage.DiscoverContentBlocksResult =
                                        {
                                            RequestedKeyChunkCount = 0
                                            AcceptedKeyChunkCount = 0
                                            Policy =
                                                {
                                                    MaxKeyChunkAddresses = 256
                                                    MaxCandidateWindowsPerKeyChunk = 4
                                                    MaxWindowChunks = 256
                                                    MaxResponseProtectedChunks = 16384
                                                    ResponseTtlSeconds = 300
                                                    MinimumAcceptedReuseRunLength = 8
                                                    PositiveCandidatesEnabled = true
                                                    EmptyResponseMeansAbsent = false
                                                    IsAuthoritative = false
                                                }
                                            CandidateContentBlocks = Array.empty
                                            IsPartial = false
                                            Message = "none"
                                        }

                                    serialize (GraceReturnValue.Create discovery "loopback")
                                | None when route.EndsWith("/getContentBlockUploadUri", StringComparison.OrdinalIgnoreCase) ->
                                    $"{uri}/blobs/container/{Guid.NewGuid():N}"
                                | None when
                                    route.EndsWith("ManifestUploadSession", StringComparison.OrdinalIgnoreCase)
                                    || route.EndsWith("ContentBlockUpload", StringComparison.OrdinalIgnoreCase)
                                    || route.EndsWith("/finalizeManifestUpload", StringComparison.OrdinalIgnoreCase)
                                    ->
                                    let decision: Grace.Types.UploadSession.UploadSessionDecision =
                                        {
                                            Session = Grace.Types.UploadSession.UploadSessionDto.Default
                                            OperationId = "loopback"
                                            Events = []
                                            WasIdempotentReplay = false
                                            Message = "accepted"
                                        }

                                    serialize (GraceReturnValue.Create decision "loopback")
                                | None when route.EndsWith("/getDirectoryVersionsRecursive", StringComparison.OrdinalIgnoreCase) ->
                                    serialize (GraceReturnValue.Create Array.empty<Grace.Types.DirectoryVersion.DirectoryVersionDto> "loopback")
                                | None when route.EndsWith("/saveDirectoryVersions", StringComparison.OrdinalIgnoreCase) ->
                                    let request =
                                        deserialize<Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters>(
                                            Encoding.UTF8.GetString(content.ToArray())
                                        )

                                    request.DirectoryVersions |> Seq.iter record
                                    serialize (GraceReturnValue.Create "Saved." "loopback")
                                | None when route.Equals("/branch/save", StringComparison.OrdinalIgnoreCase) ->
                                    // A successful stopped Save needs the replay position of the accepted Reference.
                                    let saved = GraceReturnValue.Create "Saved." "loopback"
                                    saved.Properties.Add("ReferenceEventCursor", Grace.Shared.ReferenceCursor.encode (getCurrentInstant ()))
                                    serialize saved
                                | None -> serialize (GraceReturnValue.Create "Saved." "loopback")

                            if isNull body then
                                // Aborting before anything is sent makes HttpListener on Linux send an empty 200 answer instead.
                                response.ContentLength64 <- 2L
                                do! response.OutputStream.WriteAsync(Array.zeroCreate<byte> 1, 0, 1)
                                do! response.OutputStream.FlushAsync()
                                response.Abort()
                                trace "response deliberately aborted"
                            else
                                response.ContentType <- "application/json"
                                let bytes = Encoding.UTF8.GetBytes(body)
                                response.ContentLength64 <- int64 bytes.Length
                                do! response.OutputStream.WriteAsync(bytes, 0, bytes.Length)
                                trace "response written"
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        trace "listener wait cancelled"
                }

            /// Runs one CLI command. A separate process gets its own console; the CLI's shared progress display keeps the first console it sees.
            let run (arguments: string list) =
                let startInfo = ProcessStartInfo("dotnet", WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true)

                for argument in Path.Combine(AppContext.BaseDirectory, "grace.dll") :: arguments do
                    startInfo.ArgumentList.Add(argument)

                // A made-up token keeps real credentials out of the test.
                startInfo.Environment[Constants.EnvironmentVariables.GraceToken] <-
                    Grace.Types.PersonalAccessToken.formatToken "loopback" (Guid.NewGuid()) (Array.zeroCreate 32)

                startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri

                TestUserDirectory.addTo startInfo

                use cli = Process.Start(startInfo)
                let standardOut = cli.StandardOutput.ReadToEndAsync()
                let standardError = cli.StandardError.ReadToEndAsync()

                if not (cli.WaitForExit(TimeSpan.FromSeconds(60.0))) then
                    cli.Kill(true)
                    let command = String.Join(' ', arguments)
                    Assert.Fail($"grace {command} did not exit within 60 seconds.")

                /// Removes terminal colour codes.
                let plain (text: string) = RegularExpressions.Regex.Replace(text, @"\x1b\[[0-9;?]*[A-Za-z]", String.Empty)
                cli.ExitCode, plain (standardOut.GetAwaiter().GetResult()), plain (standardError.GetAwaiter().GetResult())

            try
                action root run
            finally
                trace $"requesting cancellation, listener task {server.Status}"
                stop.Cancel()

                try
                    server.GetAwaiter().GetResult()
                finally
                    trace $"listener task {server.Status}")

    /// Record uploaded directories for scenarios without Libraries.
    let private withRecordedDirectories record = withCatalogServer record (fun () -> Array.empty) (fun _ _ -> ())

    /// Run a command without retaining the DirectoryVersions sent to the server.
    let private withLoopbackServer trace refuse action = withRecordedDirectories ignore trace refuse action

    /// Compare the saved root and the uploaded content with one new file on disk.
    [<TestCase("Normal", false)>]
    [<TestCase("Verbose", false)>]
    [<TestCase("Minimal", false)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Json", false)>]
    [<TestCase("Json", true)>]
    let ``update-index saves and uploads one new file`` (mode: string) (retry: bool) =
        let saved = ConcurrentQueue<DirectoryVersion>()
        let mutable unavailable = retry

        /// Refuse only the first run's blob.
        let refuse route =
            if unavailable && route = "/blobs/tracked.txt" then
                Some(403, "refused")
            else
                None

        withRecordedDirectories saved.Enqueue ignore refuse (fun root run ->
            File.Delete(Path.Combine(root, "second.txt"))
            File.Delete(Path.Combine(root, "third.txt"))
            let args = [ "maintenance"; "update-index"; "--output"; mode ]
            let blob = Current().ServerUri + "/blobs/tracked.txt"
            receivedBlobs.TryRemove blob |> ignore

            if retry then
                let code, output, error = run args
                Assert.That(code, Is.Not.Zero, output + error)
                Assert.That(error, Is.Empty)
                use failure = JsonDocument.Parse(output)
                Assert.That(failure.RootElement.GetProperty("Error").GetString(), Does.Contain("Files that failed to upload: 1."))
                Assert.That(receivedBlobs.ContainsKey blob, Is.False)
                saved.Clear()
                unavailable <- false

            let code, output, error = run args
            Assert.That(code, Is.Zero, output + error)
            let status = Services.readGraceStatusFile().GetAwaiter().GetResult()
            let local = status.Index.Values |> Seq.exactlyOne
            let file = local.Files |> Seq.exactlyOne
            Assert.That(string file.RelativePath, Is.EqualTo("tracked.txt"))
            let indexed = LocalStateDb.isDirectoryVersionInObjectCache (Current().GraceStatusFile) status.RootDirectoryId
            Assert.That(indexed.GetAwaiter().GetResult(), Is.True)

            let cached =
                Directory.GetFiles(Path.Combine(Current().ObjectDirectory, "tracked.txt"))
                |> Array.exactlyOne

            Assert.That(File.ReadAllText cached, Is.EqualTo("tracked content"))
            use uploaded = new GZipStream(new MemoryStream(receivedBlobs[blob]), CompressionMode.Decompress)
            use reader = new StreamReader(uploaded)
            Assert.That(reader.ReadToEnd(), Is.EqualTo("tracked content"))
            let remote = saved |> Seq.exactlyOne
            Assert.That(remote.DirectoryVersionId, Is.EqualTo(status.RootDirectoryId))
            Assert.That((remote.Files |> Seq.exactlyOne).Sha256Hash, Is.EqualTo(file.Sha256Hash)))

    /// Keep the listener's ordered history in the test process and attach it only to a failed NUnit result.
    let private withLoopbackHistory refuse action =
        let elapsed = Stopwatch.StartNew()
        let history = ConcurrentQueue<string>()

        /// Record elapsed time for each listener event and command boundary.
        let trace (event: string) = history.Enqueue($"+{elapsed.ElapsedMilliseconds} ms  {event}")

        try
            withLoopbackServer trace refuse (action trace)
        with _ ->
            TestContext.Out.WriteLine(String.Join(Environment.NewLine, history.ToArray()))
            reraise ()

    /// Refuse an unsupported upload before writing the index, copying objects or asking storage for upload URLs.
    [<TestCase("Unknown", "repository")>]
    [<TestCase("AWSS3", "repository")>]
    [<TestCase("GoogleCloudStorage", "branch")>]
    let ``unsupported uploads leave the working files and cache alone`` (provider: string) (command: string) =
        let requests = ConcurrentQueue<string>()

        /// Record every request, including manifest discovery.
        let record route =
            requests.Enqueue route
            None

        withLoopbackServer ignore record (fun root run ->
            if command = "branch" then
                let indexed, output, error = run [ "maintenance"; "update-index" ]
                Assert.That(indexed, Is.Zero, output + error)
                requests.Clear()
                File.WriteAllText(Path.Combine(root, "second.txt"), "changed content")

            let configuration = Current()

            configuration.ObjectStorageProvider <-
                match provider with
                | "AWSS3" -> ObjectStorageProvider.AWSS3
                | "GoogleCloudStorage" -> ObjectStorageProvider.GoogleCloudStorage
                | _ -> ObjectStorageProvider.Unknown

            saveConfigFile (Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) configuration

            let arguments =
                match command with
                | "repository" -> [ "repository"; "init" ]
                | _ -> [ "branch"; "save"; "--message"; "changed"; "--output"; "Json" ]

            /// Compare the working files and all object bytes, including any newly created files.
            let snapshot () =
                Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                |> Array.filter (fun path ->
                    Path.GetDirectoryName path = root
                    || path.StartsWith(configuration.ObjectDirectory + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                |> Array.sort
                |> Array.map (fun path -> path, File.ReadAllBytes path)

            let before = snapshot ()
            let status = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
            let previousStatus = snapshotFile status
            let exitCode, output, error = run arguments
            Assert.That(exitCode, Is.Not.Zero, output + error)
            Assert.That(output + error, Does.Contain provider)
            Assert.That(snapshot () = before, Is.True)

            if command <> "branch" then
                Assert.That(snapshotFile status = previousStatus, Is.True)

            for route in requests do
                Assert.That(route, Does.Not.StartWith("/storage/").IgnoreCase)
                Assert.That(route, Does.Not.StartWith("/blobs/").IgnoreCase))

    /// Inspect the exact root offered for publication, even when the only change is Library ownership.
    [<TestCase("save", false)>]
    [<TestCase("commit", true)>]
    [<TestCase("init", false)>]
    let ``commands publish ordinary files without stale Library children`` (verb: string, edit: bool) =
        let mutable libraries = Array.empty<string>
        let requests = ConcurrentQueue<string * string>()
        let endpoint = if verb = "commit" then "/branch/commit" else "/branch/save"

        let refuse (route: string) =
            if route.ToLowerInvariant() = endpoint then
                Some(400, "publication inspected")
            else
                None

        withCatalogServer ignore (fun () -> libraries) (fun route body -> requests.Enqueue((route, body))) ignore refuse (fun root run ->
            let library = Directory.CreateDirectory(Path.Combine(root, "library"))
            let file = Path.Combine(library.FullName, "private.txt")
            File.WriteAllText(file, "original")

            if verb <> "init" then
                let code, output, _ = run [ "maintenance"; "update-index" ]
                Assert.That(code, Is.Zero, output)

                let previous = (Services.readGraceStatusFile ()).GetAwaiter().GetResult()

                Assert.That(
                    previous.Index.Values
                    |> Seq.exists (fun directory -> directory.RelativePath = "library"),
                    Is.True
                )

            libraries <- [| "library" |]
            File.WriteAllText(file, "local Library edit")

            if verb <> "init" then
                let code, output, _ = run [ "maintenance"; "scan"; "--output"; "Json" ]

                Assert.That(code, Is.Zero, output)
                use json = JsonDocument.Parse output

                Assert.That(json.RootElement.GetProperty("ReturnValue").GetProperty("DifferenceCount").GetInt32(), Is.Zero)

            if edit then
                File.WriteAllText(Path.Combine(root, "second.txt"), "ordinary edit")

            requests.Clear()

            let args =
                if verb = "init" then
                    [ "repository"; "init" ]
                else
                    [ "branch"; verb; "--message"; "catalog" ]

            let code, output, error = run (args @ [ "--output"; "Json" ])
            Assert.That(code, Is.Not.Zero)
            Assert.That(output + error, Does.Contain "publication inspected")

            let submitted =
                requests
                |> Seq.filter (fun (route, _) -> route = endpoint)
                |> Seq.exactlyOne
                |> snd
                |> deserialize<Grace.Shared.Parameters.Branch.CreateReferenceParameters>

            let versions =
                requests
                |> Seq.filter (fun (route, _) -> route = "/directory/savedirectoryversions")
                |> Seq.collect (fun (_, body) ->
                    (deserialize<Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters> body).DirectoryVersions)
                |> Seq.toArray

            let published =
                versions
                |> Array.find (fun version -> version.DirectoryVersionId = submitted.DirectoryVersionId)

            Assert.That(published.Directories, Is.Empty)

            Assert.That(published.Files |> Seq.map (fun item -> item.RelativePath), Does.Contain "second.txt")

            Assert.That(requests |> Seq.exists (fun (_, body) -> body.Contains("private.txt")), Is.False)

            Assert.That(File.ReadAllText(file), Is.EqualTo "local Library edit"))

    /// Runs the real CLI's update-index against the loopback server and returns its exit code and everything it printed.
    let private runUpdateIndexAgainstLoopback outputMode refuse =
        let mutable result = -1, String.Empty

        withLoopbackServer ignore refuse (fun _ run ->
            let exitCode, output, error = run [ "--output"; outputMode; "maintenance"; "update-index" ]

            result <- exitCode, output + error)

        result

    /// Block the cache directory for one scanned file so its copy fails before update-index can upload anything.
    [<TestCase("--output", "Json")>]
    [<TestCase("--select", "FileCount")>]
    let ``maintenance update-index includes cache copy errors in one JSON error`` (option: string) (value: string) =
        withLoopbackServer ignore (fun _ -> None) (fun _ run ->
            Directory.CreateDirectory(Current().ObjectDirectory) |> ignore

            let blocker = Path.Combine(Current().ObjectDirectory, "second.txt")
            File.WriteAllText(blocker, "blocks the cache directory")

            let exitCode, output, error = run [ "maintenance"; "update-index"; option; value ]

            Assert.That(exitCode, Is.Not.Zero, output + error)
            Assert.That(error, Is.Empty)
            use document = assertCleanJsonStdout output

            let message = document.RootElement.GetProperty("Error").GetString()

            Assert.That(message, Does.Contain("changed or could not be read after Grace scanned them: second.txt"))
            Assert.That(message, Does.Contain("Error copying "))
            Assert.That(message, Does.Contain("second.txt:"))
            Assert.That(File.ReadAllText(blocker), Is.EqualTo("blocks the cache directory")))

    /// Any file that object storage refuses makes the command fail and report how many files failed.
    [<TestCase("Normal", "", 3)>]
    [<TestCase("Normal", "second.txt", 1)>]
    [<TestCase("Silent", "", 3)>]
    [<TestCase("Silent", "second.txt", 1)>]
    [<TestCase("Json", "second.txt", 1)>]
    let ``maintenance update-index fails and counts the files that storage refuses`` (outputMode: string) (refusedFile: string) (failed: int) =
        let exitCode, output =
            runUpdateIndexAgainstLoopback outputMode (fun route ->
                if route.StartsWith($"/blobs/{refusedFile}", StringComparison.Ordinal) then
                    Some(403, "refused")
                else
                    None)

        Assert.That(exitCode, Is.Not.Zero, output)
        Assert.That(output, Does.Contain($"Files that failed to upload: {failed}."))

    /// Files whose upload URLs the server won't provide are never sent, so each one counts as a failed upload.
    [<TestCase("Normal")>]
    [<TestCase("Silent")>]
    [<TestCase("Json")>]
    let ``maintenance update-index counts every file when the server refuses upload URLs`` (outputMode: string) =
        let exitCode, output =
            runUpdateIndexAgainstLoopback outputMode (fun route ->
                if route.StartsWith("/storage/", StringComparison.OrdinalIgnoreCase) then
                    Some(400, "refused [not markup]")
                else
                    None)

        Assert.That(exitCode, Is.Not.Zero, output)
        Assert.That(output, Does.Contain("Files that failed to upload: 3."))
        Assert.That(output, Does.Contain("[not markup]"))

    /// Directory versions are uploads too, so a refused batch makes the command fail even when every file uploaded.
    [<Test>]
    let ``maintenance update-index fails when the server refuses directory versions`` () =
        let exitCode, output =
            runUpdateIndexAgainstLoopback "Normal" (fun route ->
                if route.StartsWith("/directory/", StringComparison.OrdinalIgnoreCase) then
                    Some(400, "refused")
                else
                    None)

        Assert.That(exitCode, Is.Not.Zero, output)
        Assert.That(output, Does.Contain("Directory version batches that failed to upload: 1."))
        Assert.That(output, Does.Not.Contain("Files that failed to upload"))

    /// A successful JSON run prints only its stats envelope.
    [<Test>]
    let ``maintenance update-index json emits stats envelope with clean stdout`` () =
        let exitCode, output = runUpdateIndexAgainstLoopback "Json" (fun _ -> None)
        Assert.That(exitCode, Is.Zero, output)

        use document = assertCleanJsonStdout output
        let returnValue = document.RootElement.GetProperty("ReturnValue")

        Assert.That(returnValue.GetProperty("DirectoryCount").GetInt32(), Is.EqualTo(1))

        Assert.That(returnValue.GetProperty("FileCount").GetInt32(), Is.EqualTo(3))

        for hash in [ "RootSha256Hash"; "RootBlake3Hash" ] do
            Assert.That(returnValue.GetProperty(hash).GetString().Length, Is.EqualTo(64))

    /// A run in which every upload succeeds still exits 0 and reports no failures.
    [<TestCase("Normal")>]
    [<TestCase("Silent")>]
    let ``maintenance update-index succeeds when every upload succeeds`` (outputMode: string) =
        let exitCode, output = runUpdateIndexAgainstLoopback outputMode (fun _ -> None)

        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Not.Contain("failed to upload"))

    /// Model a running Watch that last published the indexed tree and has not observed the edits yet.
    let private withSwitchWatchSnapshot action =
        let current = Current()

        let status =
            (LocalStateDb.readCompleteStatusSnapshotReadOnly current.GraceStatusFile current.OwnerId current.OrganizationId current.RepositoryId)
                .GetAwaiter()
                .GetResult()
            |> Result.defaultWith failwith

        let ipc = Services.IpcFileName()
        let directory = Path.GetDirectoryName(ipc)
        let lockPath = Path.Combine(directory, Constants.WatchLockFileName)
        let createdDirectory = not (Directory.Exists(directory))
        Assert.That(File.Exists(ipc), Is.False, ipc)
        Assert.That(File.Exists(lockPath), Is.False, lockPath)
        Directory.CreateDirectory(directory) |> ignore

        try
            use _watchLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            BranchCommandTests.writeSwitchWatchSnapshot status
            action ()
        finally
            File.Delete(ipc)
            File.Delete(lockPath)

            if createdDirectory then
                Directory.Delete(directory)

    /// A changed file in a subdirectory must stop the command before any upload, Reference, status replacement or switch.
    [<TestCase("branch commit --message test")>]
    [<TestCase("branch save --message test")>]
    [<TestCase("branch checkpoint --message test")>]
    [<TestCase("branch tag --message test")>]
    [<TestCase("branch create-external --message test")>]
    [<TestCase("branch switch --reference-id 62ca3599-9e43-4467-a5df-53b1eac31184")>]
    [<TestCase("diff commit")>]
    [<TestCase("maintenance scan")>]
    [<TestCase("maintenance scan --output Json")>]
    [<TestCase("maintenance update-index")>]
    [<TestCase("maintenance update-index --output Json")>]
    [<TestCase("maintenance update-index --output Silent")>]
    [<TestCase("repository init")>]
    let ``incomplete scan stops before publishing or replacing local state`` (command: string) =
        let requests = ConcurrentQueue<string>()

        /// Records requests without refusing them.
        let record route =
            requests.Enqueue(route)
            None

        withLoopbackServer ignore record (fun root run ->
            let nested = Directory.CreateDirectory(Path.Combine(root, "src"))
            let path = Path.Combine(nested.FullName, "edited.txt")
            File.WriteAllText(path, "original")
            let indexed, output, _ = run [ "maintenance"; "update-index" ]
            Assert.That(indexed, Is.Zero, output)

            /// Reads the committed revision without opening the database for writes.
            let revision () = (LocalStateDb.readLocalStatusRevisionReadOnly (Current().GraceStatusFile)).GetAwaiter().GetResult()

            let before = revision ()
            let config = Path.Combine(Current().GraceDirectory, Constants.GraceConfigFileName)
            let originalConfig = File.ReadAllText(config)
            File.WriteAllText(path, "a longer edit")
            File.WriteAllText(Path.Combine(root, "second.txt"), "another edit")
            requests.Clear()

            let code, stdout, stderr =
                use held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                let arguments = command.Split(' ') |> Array.toList

                match arguments with
                | "branch" :: "switch" :: _ -> withSwitchWatchSnapshot (fun () -> run arguments)
                | _ -> run arguments

            Assert.That(code, Is.Not.Zero, stdout)

            // Switch can log the locked path and then fail for a different reason. Require the read failure itself.
            if command.StartsWith("branch switch ", StringComparison.Ordinal) then
                Assert.That(stdout + stderr, Does.Contain("Error reading"))

            if not (command.EndsWith("Silent", StringComparison.Ordinal)) then
                // Spectre can wrap a long path inside the file name. Keep spaces and check each stream separately.
                Assert.That(
                    stdout.ReplaceLineEndings(String.Empty)
                    + "\n"
                    + stderr.ReplaceLineEndings(String.Empty),
                    Does.Contain("edited.txt")
                )

            if command.EndsWith("Json", StringComparison.Ordinal) then
                use document = JsonDocument.Parse(stdout)

                Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain("edited.txt"))

            Assert.That(revision (), Is.EqualTo(before))
            Assert.That(File.ReadAllText(config), Is.EqualTo(originalConfig))
            Assert.That(File.ReadAllText(path), Is.EqualTo("a longer edit"))
            Assert.That(File.ReadAllText(Path.Combine(root, "second.txt")), Is.EqualTo("another edit"))

            for route in requests do
                Assert.That(
                    [ "/libraries/catalog/get"; "/branch/get"; "/repository/isempty" ]
                    |> List.exists (fun suffix -> route.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)),
                    Is.True,
                    route
                ))

    /// A failed read must not affect the next scan, and an ignored file must never need to open.
    [<TestCase("scan")>]
    [<TestCase("update-index")>]
    let ``maintenance retries a locked addition and skips an ignored lock`` (command: string) =
        withLoopbackServer ignore (fun _ -> None) (fun root run ->
            File.WriteAllText(Path.Combine(root, Constants.GraceIgnoreFileName), "ignored.txt")
            let ignored = Path.Combine(root, "ignored.txt")
            use ignoredLock = new FileStream(ignored, FileMode.Create, FileAccess.Write, FileShare.None)
            let indexed, output, _ = run [ "maintenance"; "update-index" ]
            Assert.That(indexed, Is.Zero, output)

            let args = [ "maintenance"; command; "--output"; "Json" ]

            let failed, error, _ =
                use held = new FileStream(Path.Combine(root, "added.txt"), FileMode.Create, FileAccess.Write, FileShare.None)
                run args

            Assert.That(failed, Is.Not.Zero, error)
            Assert.That(error, Does.Contain("added.txt"))
            let retried, result, _ = run args
            Assert.That(retried, Is.Zero, result)
            Assert.That(result, Does.Not.Contain("ignored.txt"))

            if command = "scan" then
                Assert.That(result, Does.Contain("added.txt")))

    /// A cached file can have the right name and the wrong bytes. The next run must replace it, because uploads read their bytes from the
    /// object cache and object storage keeps the first upload of each name. The damage keeps the file's size, so only its hash shows it.
    [<TestCase("Normal", "maintenance", "update-index")>]
    [<TestCase("Verbose", "maintenance", "update-index")>]
    [<TestCase("Minimal", "maintenance", "update-index")>]
    [<TestCase("Silent", "maintenance", "update-index")>]
    [<TestCase("Json", "maintenance", "update-index")>]
    [<TestCase("Normal", "repository", "init")>]
    let ``a damaged file in the object cache is replaced before it is uploaded`` (outputMode: string) (group: string) (command: string) =
        withLoopbackServer ignore (fun _ -> None) (fun root run ->
            let indexed, indexOutput, indexError = run [ "maintenance"; "update-index" ]
            Assert.That(indexed, Is.Zero, indexOutput + indexError)

            let cachedFile =
                Directory.GetFiles(Path.Combine(Current().ObjectDirectory, "second.txt"))
                |> Array.exactlyOne

            Assert.That(File.ReadAllText cachedFile, Is.EqualTo "second content")
            File.WriteAllText(cachedFile, "damaged bytes!")
            let blob = Current().ServerUri + "/blobs/second.txt"
            receivedBlobs.TryRemove blob |> ignore

            let exitCode, output, error = run [ "--output"; outputMode; group; command ]

            Assert.That(File.ReadAllText cachedFile, Is.EqualTo "second content", output + error)

            use uploaded = new GZipStream(new MemoryStream(receivedBlobs[blob]), CompressionMode.Decompress)
            use reader = new StreamReader(uploaded)
            Assert.That(reader.ReadToEnd(), Is.EqualTo "second content", output + error)

            // The stand-in server doesn't answer the requests that repository init makes after its uploads.
            if group = "maintenance" then
                Assert.That(exitCode, Is.Zero, output + error))

    /// Release the Windows reader only after it blocks replacement. A peer can finish the repair while Grace waits.
    [<TestCase("release")>]
    [<TestCase("peer")>]
    [<TestCase("hold")>]
    let ``cache repair rechecks the file after a reader blocks replacement`` (scenario: string) =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows denies replacement while the reader is open.")

        withTempRepo (fun root ->
            let path = Path.Combine(root, "tracked.txt")

            let scanned =
                (Grace.CLI.Services.createLocalFileVersion (FileInfo path)).GetAwaiter().GetResult()
                |> Option.get

            let cached = Grace.CLI.Services.getLocalObjectCachePathForFileVersion scanned.ToFileVersion

            Directory.CreateDirectory(Path.GetDirectoryName cached) |> ignore

            File.WriteAllText(cached, "damaged content")
            use reader = File.OpenRead cached
            let waits = ResizeArray<int>()
            let mutable peer: FileStream = null

            /// Keep the peer's repaired file open so a blind second replacement would fail.
            let wait delayMs =
                waits.Add(delayMs)

                if waits.Count = 1 && scenario <> "hold" then
                    reader.Dispose()

                    if scenario = "peer" then
                        File.Copy(path, cached, true)
                        peer <- File.OpenRead cached

                Task.CompletedTask

            let result =
                try
                    (Grace.CLI.Services.copyToObjectDirectoryWithRetryDelay wait path).GetAwaiter().GetResult()
                finally
                    if not (isNull peer) then
                        peer.Dispose()

            if scenario = "hold" then
                Assert.That(waits.ToArray(), Is.EqualTo [| 50; 100; 200; 400 |])
                Assert.That(result.IsNone, Is.True)
                Assert.That(File.ReadAllText cached, Is.EqualTo "damaged content")
            else
                Assert.That(waits.ToArray(), Is.EqualTo [| 50 |])
                Assert.That(result.Value.Sha256Hash, Is.EqualTo scanned.Sha256Hash)
                Assert.That(result.Value.Blake3Hash, Is.EqualTo scanned.Blake3Hash)
                Assert.That(File.ReadAllText cached, Is.EqualTo "tracked content")

            Assert.That(Directory.GetFiles(Current().ObjectDirectory, "*.gracetmp"), Is.Empty))

    /// A file edited after the scan no longer has the bytes its recorded hash names. Caching it under that hash would upload the wrong content.
    [<Test>]
    let ``a file edited after the scan is named and never cached under its old hash`` () =
        withTempRepo (fun root ->
            let path = Path.Combine(root, "edited.txt")
            File.WriteAllText(path, "scanned content")

            let scanned =
                (Grace.CLI.Services.createLocalFileVersion (FileInfo path)).GetAwaiter().GetResult()
                |> Option.get

            File.WriteAllText(path, "edited content!")

            let error =
                Assert.Throws<InvalidOperationException>(fun () ->
                    (Grace.CLI.Services.ensureScannedFilesInObjectCache ignore [ scanned ]).GetAwaiter().GetResult())

            Assert.That(error.Message, Does.Contain "edited.txt")
            Assert.That(File.Exists(Grace.CLI.Services.getLocalObjectCachePathForFileVersion scanned.ToFileVersion), Is.False))

    /// A quiet save that can't read or upload changed files fails, creates no Reference, and prints only what its mode promises:
    /// one JSON document that names each file, or nothing for Silent.
    [<TestCase("Json", true)>]
    [<TestCase("Silent", true)>]
    [<TestCase("Json", false)>]
    [<TestCase("Silent", false)>]
    let ``branch save in quiet modes fails cleanly when a changed file can't be saved`` (outputMode: string) (heldByAnotherProcess: bool) =
        let requests = ConcurrentQueue<string>()
        let mutable refuseUploads = false

        let refuse (route: string) =
            requests.Enqueue(route)

            if refuseUploads && route.StartsWith("/blobs/", StringComparison.Ordinal) then
                Some(403, "refused")
            else
                None

        withLoopbackServer ignore refuse (fun root run ->
            // Records all three files in local status, so the save finds the two changed files.
            let indexed, indexOutput, _ = run [ "maintenance"; "update-index" ]
            Assert.That(indexed, Is.Zero, indexOutput)

            let changedFile = Path.Combine(root, "second.txt")
            let otherChangedFile = Path.Combine(root, "third.txt")
            File.WriteAllText(changedFile, "changed content")
            File.WriteAllText(otherChangedFile, "changed content")
            refuseUploads <- not heldByAnotherProcess

            use _held =
                if heldByAnotherProcess then
                    new FileStream(changedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                else
                    null

            use _otherHeld =
                if heldByAnotherProcess then
                    new FileStream(otherChangedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                else
                    null

            let exitCode, output, error = run [ "branch"; "save"; "--message"; "quiet"; "--output"; outputMode ]

            Assert.That(exitCode, Is.Not.Zero, output)

            Assert.That(
                requests
                |> Seq.exists (fun route -> route.EndsWith("/branch/save", StringComparison.OrdinalIgnoreCase)),
                Is.False,
                "A save that leaves out a changed file must not create a Reference."
            )

            if outputMode = "Json" then
                // Parsing the whole of stdout fails if anything but the JSON document was printed.
                use document = JsonDocument.Parse(output)

                let message = document.RootElement.GetProperty("Error").GetString()

                Assert.That(message, Does.StartWith("No save was created."))

                Assert.That(message, Does.Contain("second.txt").And.Contain("third.txt"))
            else
                Assert.That(output, Is.Empty)

            Assert.That(error, Is.Empty))

    /// A connection lost while a large file uploads in ContentBlocks never prints outside the result. Without an upload
    /// address the save fails and its error gives the cause. Without discovery the save uploads every block and succeeds.
    [<TestCase("Json", "/storage/getContentBlockUploadUri", false)>]
    [<TestCase("Silent", "/storage/getContentBlockUploadUri", false)>]
    [<TestCase("Normal", "/storage/getContentBlockUploadUri", false)>]
    [<TestCase("Json", "/storage/discoverContentBlocks", true)>]
    [<TestCase("Silent", "/storage/discoverContentBlocks", true)>]
    let ``branch save reports a dropped connection only in its result`` (outputMode: string) (droppedRoute: string) (succeeds: bool) =
        let requests = ConcurrentQueue<string>()

        let refuse (route: string) =
            requests.Enqueue(route)

            if route.Equals(droppedRoute, StringComparison.OrdinalIgnoreCase) then
                Some(0, String.Empty)
            else
                None

        withLoopbackHistory refuse (fun trace root run ->
            trace "maintenance update-index"
            let indexed, indexOutput, _ = run [ "maintenance"; "update-index" ]
            Assert.That(indexed, Is.Zero, indexOutput)

            let content = Array.zeroCreate<byte>(2 * 1024 * 1024)
            Random(1639).NextBytes(content)
            File.WriteAllBytes(Path.Combine(root, "second.txt"), content)

            trace "branch save"

            let exitCode, output, error = run [ "branch"; "save"; "--message"; "dropped"; "--output"; outputMode ]

            let sent (route: string) =
                requests
                |> Seq.exists (fun request -> request.Equals(route, StringComparison.OrdinalIgnoreCase))

            Assert.That(sent droppedRoute, Is.True, output)
            Assert.That((exitCode = 0), Is.EqualTo(succeeds), output)
            Assert.That(sent "/branch/save", Is.EqualTo(succeeds))
            Assert.That(error, Is.Empty)

            let cause = "Error while copying content to a stream."

            match outputMode with
            | "Json" ->
                // Parsing the whole of stdout fails if anything but the JSON document was printed.
                use document = JsonDocument.Parse(output)

                if not succeeds then
                    Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain(cause))
            | "Silent" -> Assert.That(output, Is.Empty)
            | _ -> Assert.That(output.ReplaceLineEndings(" "), Does.Contain(cause)))

    /// A Save sends its files, DirectoryVersions and Reference to the server that GRACE_SERVER_URI names, even when
    /// graceconfig.json names another one.
    [<Test>]
    let ``branch save uses the environment server when the Repository names another server`` () =
        let requests = ConcurrentQueue<string>()

        /// Records every request and accepts it.
        let record route =
            requests.Enqueue route
            None

        ServerSelection.withUncontactedServer (fun configuredUri ->
            withLoopbackServer ignore record (fun root run ->
                let environmentUri = Current().ServerUri
                ServerSelection.configureServer root configuredUri

                let indexed, indexOutput, indexError = run [ "maintenance"; "update-index" ]
                Assert.That(indexed, Is.Zero, indexOutput + indexError)
                requests.Clear()
                File.WriteAllText(Path.Combine(root, "second.txt"), "saved content")

                let exitCode, output, error = run [ "branch"; "save"; "--message"; "server selection" ]
                Assert.That(exitCode, Is.Zero, output + error)

                for route in
                    [
                        "/storage/getUploadMetadataForFiles"
                        "/directory/saveDirectoryVersions"
                        "/branch/save"
                    ] do
                    Assert.That(requests, Has.Some.EqualTo(route).IgnoreCase)

                use uploaded = new GZipStream(new MemoryStream(receivedBlobs[$"{environmentUri}/blobs/second.txt"]), CompressionMode.Decompress)
                use reader = new StreamReader(uploaded)
                Assert.That(reader.ReadToEnd(), Is.EqualTo "saved content")))

    /// Verifies that maintenance scan json emits scan envelope with clean stdout.
    [<Test>]
    let ``maintenance scan json emits scan envelope with clean stdout`` () =
        withTempRepo (fun root ->
            createIndex ()
            File.WriteAllText(Path.Combine(root, "changed.txt"), "changed content")

            Directory.CreateDirectory(Path.Combine(root, "added")) |> ignore

            File.WriteAllText(Path.Combine(root, "added", "new.txt"), "new content")

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "scan" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("DifferenceCount").ValueKind
            |> should equal JsonValueKind.Number

            returnValue.GetProperty("Differences").ValueKind
            |> should equal JsonValueKind.Array

            returnValue.GetProperty("NewDirectoryVersionCount").ValueKind
            |> should equal JsonValueKind.Number

            returnValue.GetProperty("NewDirectoryVersions").ValueKind
            |> should equal JsonValueKind.Array

            let newDirectoryVersions = returnValue.GetProperty("NewDirectoryVersions")

            newDirectoryVersions.GetArrayLength() |> should greaterThan 0

            let newDirectoryVersion = newDirectoryVersions[0]

            newDirectoryVersion.GetProperty("Sha256Hash").GetString().Length
            |> should equal 64

            newDirectoryVersion.GetProperty("Blake3Hash").GetString().Length
            |> should equal 64)

    /// Verifies that maintenance stats json emits stats envelope with clean stdout.
    [<Test>]
    let ``maintenance stats json emits stats envelope with clean stdout`` () =
        withTempRepo (fun _ ->
            createIndex ()

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "stats" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("DirectoryCount").ValueKind
            |> should equal JsonValueKind.Number

            returnValue.GetProperty("FileCount").ValueKind
            |> should equal JsonValueKind.Number

            returnValue.GetProperty("RootSha256Hash").ValueKind
            |> should not' (equal JsonValueKind.Undefined)

            returnValue.GetProperty("RootSha256Hash").GetString().Length |> should equal 64

            returnValue.GetProperty("RootBlake3Hash").GetString().Length |> should equal 64)

    /// Verifies that maintenance stats json includes root hashes from status metadata when root row is absent.
    [<Test>]
    let ``maintenance stats json includes root hashes from status metadata when root row is absent`` () =
        withTempRepo (fun root ->
            writeStatusMetaOnlySnapshot root

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "stats" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("RootSha256Hash").GetString()
            |> should equal "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"

            returnValue.GetProperty("RootBlake3Hash").GetString()
            |> should equal "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")

    /// Verifies that maintenance stats and list-contents human summaries show the BLAKE3 root hash by default.
    [<Test>]
    let ``maintenance root summaries show BLAKE3 root hash by default`` () =
        withTempRepo (fun _ ->
            createIndex ()
            let rootBlake3Hash, rootSha256Hash = readRootHashes ()

            rootBlake3Hash.Substring(0, 8)
            |> should not' (equal (rootSha256Hash.Substring(0, 8)))

            for command in [| [| "stats" |]; [| "list-contents"; "--list-directories"; "false" |] |] do
                let standardOut = runHumanMaintenance command

                rootHashLine standardOut
                |> should equal $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)}"

                standardOut |> should not' (contain "SHA-256")

                standardOut |> should not' (contain (rootSha256Hash.Substring(0, 8)))

                standardOut
                |> should contain "All values taken from the local Grace status file."

                standardOut |> should contain "Number of directories: 1."

                standardOut |> should contain "Number of files: 1; total file size: 15.")

    /// Verifies that maintenance root summaries show SHA-256 only with --show-sha256, and full values with --full-hashes.
    [<Test>]
    let ``maintenance root summaries show SHA-256 only with show-sha256`` () =
        withTempRepo (fun _ ->
            createIndex ()
            let rootBlake3Hash, rootSha256Hash = readRootHashes ()

            runHumanMaintenance [| "stats"; "--show-sha256" |]
            |> rootHashLine
            |> should equal $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)} (SHA-256 {rootSha256Hash.Substring(0, 8)})"

            runHumanMaintenance
                [|
                    "list-contents"
                    "--list-directories"
                    "false"
                    "--show-sha256"
                    "--full-hashes"
                |]
            |> withoutWhitespace
            |> should contain $"RootBLAKE3versionhash:{rootBlake3Hash}(SHA-256{rootSha256Hash})"

            let fullBlake3Only = runHumanMaintenance [| "stats"; "--full-hashes" |]

            fullBlake3Only
            |> withoutWhitespace
            |> should contain $"RootBLAKE3versionhash:{rootBlake3Hash}"

            fullBlake3Only |> should not' (contain "SHA-256"))

    /// Verifies that the default list-contents directory listing keeps the root SHA-256 opt-in, while other rows keep their hashes.
    [<Test>]
    let ``maintenance list-contents directory listing shows root SHA-256 only with show-sha256`` () =
        withTempRepo (fun _ ->
            createIndex ()
            let rootBlake3Hash, rootSha256Hash = readRootHashes ()

            let _, listContentsJson, _ = runJsonMaintenance [| "list-contents" |]
            use document = parseJsonOutput listContentsJson

            let directories = document.RootElement.GetProperty("ReturnValue").GetProperty("Directories")

            let files = directories[0].GetProperty("Files")
            let fileSha256Hash = files[0].GetProperty("Sha256Hash").GetString()

            rootSha256Hash.Substring(0, 8)
            |> should not' (equal (fileSha256Hash.Substring(0, 8)))

            let defaultOutput = runHumanMaintenance [| "list-contents" |]

            rootHashLine defaultOutput
            |> should equal $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)}"

            defaultOutput |> should not' (contain (rootSha256Hash.Substring(0, 8)))

            rootDirectoryRow defaultOutput
            |> should not' (contain (rootSha256Hash.Substring(0, 8)))

            defaultOutput |> should contain (fileSha256Hash.Substring(0, 8))

            let showSha256Output = runHumanMaintenance [| "list-contents"; "--show-sha256" |]

            rootHashLine showSha256Output
            |> should equal $"Root BLAKE3 version hash: {rootBlake3Hash.Substring(0, 8)} (SHA-256 {rootSha256Hash.Substring(0, 8)})"

            rootDirectoryRow showSha256Output
            |> should contain (rootSha256Hash.Substring(0, 8))

            showSha256Output |> should contain (fileSha256Hash.Substring(0, 8)))

    /// Verifies that maintenance update-index accepts the shared hash display options for its root summary.
    [<Test>]
    let ``maintenance update-index accepts hash display options`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "maintenance"; "update-index"; "--show-sha256"; "--full-hashes" |])

        parseResult.Errors.Count |> should equal 0

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult
        displayMode.ShowSha256 |> should equal true
        displayMode.FullHashes |> should equal true

    /// Verifies that root summaries read BLAKE3 from status metadata when the root index row is absent.
    [<Test>]
    let ``maintenance stats human summary reads BLAKE3 root hash from status metadata`` () =
        withTempRepo (fun root ->
            writeStatusMetaOnlySnapshot root

            let standardOut = runHumanMaintenance [| "stats" |]

            standardOut |> rootHashLine |> should equal "Root BLAKE3 version hash: bbbbbbbb"

            standardOut |> should not' (contain "aaaaaaaa"))

    /// Verifies that a missing BLAKE3 root hash renders as unavailable instead of falling back to SHA-256.
    [<Test>]
    let ``maintenance stats human summary never substitutes SHA-256 for a missing BLAKE3 root hash`` () =
        withTempRepo (fun root ->
            writeStatusMetaWithoutBlake3Snapshot root

            let standardOut = runHumanMaintenance [| "stats" |]

            standardOut
            |> rootHashLine
            |> should equal "Root BLAKE3 version hash: unavailable"

            standardOut |> should not' (contain "aaaaaaaa")
            standardOut |> should not' (contain "SHA-256")

            runHumanMaintenance [| "stats"; "--show-sha256" |]
            |> rootHashLine
            |> should equal "Root BLAKE3 version hash: unavailable (SHA-256 aaaaaaaa)")

    /// Verifies that a status without any root hash says the root entry is missing.
    [<Test>]
    let ``maintenance stats human summary reports missing root entry`` () =
        withTempRepo (fun _ ->
            let standardOut = runHumanMaintenance [| "stats" |]

            standardOut
            |> rootHashLine
            |> should equal "Root BLAKE3 version hash: unavailable (root directory entry missing)."

            standardOut |> should not' (contain "SHA-256"))

    /// Verifies that maintenance list contents json emits contents envelope with clean stdout.
    [<Test>]
    let ``maintenance list contents json emits contents envelope with clean stdout`` () =
        withTempRepo (fun _ ->
            createIndex ()

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "list-contents" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("Summary").GetProperty("DirectoryCount").ValueKind
            |> should equal JsonValueKind.Number

            returnValue.GetProperty("Directories").ValueKind
            |> should equal JsonValueKind.Array

            let directories = returnValue.GetProperty("Directories")

            directories.GetArrayLength() |> should greaterThan 0

            let directory = directories[0]

            directory.GetProperty("Sha256Hash").GetString().Length |> should equal 64

            directory.GetProperty("Blake3Hash").GetString().Length |> should equal 64

            let files = directory.GetProperty("Files")
            files.GetArrayLength() |> should greaterThan 0

            let file = files[0]

            file.GetProperty("Sha256Hash").GetString().Length |> should equal 64

            file.GetProperty("Blake3Hash").GetString().Length |> should equal 64)

    /// Verifies that maintenance list contents json with directories disabled emits dual hash summary.
    [<Test>]
    let ``maintenance list contents json with directories disabled emits dual hash summary`` () =
        withTempRepo (fun _ ->
            createIndex ()

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "list-contents"; "--list-directories"; "false" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")
            let summary = returnValue.GetProperty("Summary")

            summary.GetProperty("RootSha256Hash").GetString().Length |> should equal 64

            summary.GetProperty("RootBlake3Hash").GetString().Length |> should equal 64

            returnValue.GetProperty("Directories").GetArrayLength() |> should equal 0)

    /// Verifies that maintenance show journal emits filtered Watch journal rows in the JSON contract.
    [<Test>]
    let ``maintenance show journal json filters by pending state and limit`` () =
        withTempRepo (fun root ->
            seedWatchJournalRows root 4L 2L

            let dbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            use setupConnection = new SqliteConnection($"Data Source={dbPath}")
            setupConnection.Open()

            executeNonQuery setupConnection "UPDATE watch_journal SET relative_path = 'src/file-2.txt' WHERE sequence = 2;"

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "show-journal"; "--state"; "pending"; "--limit"; "1" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("AppliedThroughSequence").GetInt64() |> should equal 2L

            returnValue.GetProperty("AllocatedSequence").GetInt64() |> should equal 4L

            returnValue.GetProperty("TotalRows").GetInt64() |> should equal 4L

            returnValue.GetProperty("StateFilter").GetString() |> should equal "pending"

            returnValue.GetProperty("Limit").GetInt32() |> should equal 1

            let rows = returnValue.GetProperty("Rows")
            rows.GetArrayLength() |> should equal 1

            let row = rows[0]

            row.GetProperty("Sequence").GetInt64() |> should equal 4L

            row.GetProperty("State").GetString() |> should equal "pending"

            row.GetProperty("DifferenceType").GetString() |> should equal "Change"

            row.GetProperty("FileSystemEntryType").GetString() |> should equal "File"

            row.GetProperty("RelativePath").GetString() |> should equal "file-4.txt"

            /// Verifies that state filtering happens before limit selection.
            let appliedExitCode, appliedStandardOut, appliedStandardError = runJsonMaintenance [| "show-journal"; "--state"; "applied"; "--limit"; "1" |]

            appliedExitCode |> should equal 0
            appliedStandardError |> should equal String.Empty

            use appliedDocument = assertCleanJsonStdout appliedStandardOut

            let appliedRow = appliedDocument.RootElement.GetProperty("ReturnValue").GetProperty("Rows")[0]

            appliedRow.GetProperty("Sequence").GetInt64() |> should equal 2L

            /// Verifies that path filtering happens before limit selection.
            let pathExitCode, pathStandardOut, pathStandardError = runJsonMaintenance [| "show-journal"; "--path"; "src\\file-2"; "--limit"; "1" |]

            pathExitCode |> should equal 0
            pathStandardError |> should equal String.Empty

            use pathDocument = assertCleanJsonStdout pathStandardOut

            let pathRows = pathDocument.RootElement.GetProperty("ReturnValue").GetProperty("Rows")

            pathRows.GetArrayLength() |> should equal 1

            let pathRow = pathRows[0]

            pathRow.GetProperty("Sequence").GetInt64() |> should equal 2L

            pathRow.GetProperty("RelativePath").GetString() |> should equal "src/file-2.txt")

    /// Verifies that maintenance show journal exposes startup quarantine diagnostics in the JSON contract.
    [<Test>]
    let ``maintenance show journal json exposes quarantine reason`` () =
        withTempRepo (fun root ->
            seedWatchJournalRows root 2L 0L

            let dbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            use setupConnection = new SqliteConnection($"Data Source={dbPath}")
            setupConnection.Open()

            executeNonQuery setupConnection "UPDATE watch_journal SET quarantined_at_unix_ticks = 99, quarantine_reason = 'wrong branch' WHERE sequence = 1;"

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "show-journal"; "--state"; "quarantined"; "--limit"; "10" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut

            let rows = document.RootElement.GetProperty("ReturnValue").GetProperty("Rows")

            rows.GetArrayLength() |> should equal 1
            let row = rows[0]

            row.GetProperty("Sequence").GetInt64() |> should equal 1L

            row.GetProperty("State").GetString() |> should equal "quarantined"

            row.GetProperty("QuarantineReason").GetString() |> should equal "wrong branch")

    /// Verifies that maintenance show journal reports unhealthy local state without repairing or rotating the DB.
    [<Test>]
    let ``maintenance show journal json reports stale schema without mutating local db`` () =
        withTempRepo (fun root ->
            seedSchemaVersionOnly root "0"

            let localStateDbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
            let dbBefore = snapshotFile localStateDbPath
            let corruptBefore = getCorruptBackups root |> Array.length

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "show-journal" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut

            document.RootElement.GetProperty("Error").GetString()
            |> should contain "healthy local state database"

            snapshotFile localStateDbPath |> should equal dbBefore

            getCorruptBackups root |> Array.length |> should equal corruptBefore)

    /// Verifies that maintenance clear journal resets journal state without removing status data.
    [<Test>]
    let ``maintenance clear journal json clears only journal rows and metadata`` () =
        withTempRepo (fun root ->
            createIndex ()
            seedWatchJournalRows root 3L 2L

            let statusRowsBefore = countRows root "status_meta"

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "clear-journal" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("RowsDeleted").GetInt64() |> should equal 3L

            returnValue.GetProperty("AppliedThroughSequenceBefore").GetInt64()
            |> should equal 2L

            returnValue.GetProperty("AppliedThroughSequenceAfter").GetInt64()
            |> should equal 0L

            countRows root "watch_journal" |> should equal 0

            countRows root "status_meta" |> should equal statusRowsBefore)

    /// Verifies that maintenance clear journal does not create a partial local-state database when nothing exists.
    [<Test>]
    let ``maintenance clear journal json no-ops without creating local db`` () =
        withTempRepo (fun root ->
            let localStateDbPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

            File.Exists(localStateDbPath) |> should equal false

            /// Verifies that the CLI maintenance scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runJsonMaintenance [| "clear-journal" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = assertCleanJsonStdout standardOut
            let returnValue = document.RootElement.GetProperty("ReturnValue")

            returnValue.GetProperty("RowsDeleted").GetInt64() |> should equal 0L

            returnValue.GetProperty("AppliedThroughSequenceBefore").GetInt64()
            |> should equal 0L

            File.Exists(localStateDbPath) |> should equal false)

    /// Verifies that maintenance clear journal refuses while a fresh Watch process owns IPC.
    [<Test>]
    let ``maintenance clear journal refuses while watch is running`` () =
        withTempRepo (fun root ->
            seedWatchJournalRows root 2L 1L

            try
                writeLiveWatchIpc ()

                /// Verifies that the CLI maintenance scenario exits with the expected process status.
                let exitCode, standardOut, standardError = runJsonMaintenance [| "clear-journal" |]

                exitCode |> should equal -1
                standardError |> should equal String.Empty

                use document = assertCleanJsonStdout standardOut

                document.RootElement.GetProperty("Error").GetString()
                |> should contain "Grace Watch is running"

                countRows root "watch_journal" |> should equal 2
            finally
                let ipcFileName = Services.IpcFileName()

                if File.Exists(ipcFileName) then
                    File.Delete(ipcFileName))

    /// Verifies that maintenance clear journal treats unreadable Watch IPC as live to avoid racing a heartbeat write.
    [<Test>]
    let ``maintenance clear journal refuses when watch status exists but cannot be read`` () =
        withTempRepo (fun root ->
            seedWatchJournalRows root 2L 1L

            try
                writeUnreadableWatchIpc ()

                /// Verifies that the CLI maintenance scenario exits with the expected process status.
                let exitCode, standardOut, standardError = runJsonMaintenance [| "clear-journal" |]

                exitCode |> should equal -1
                standardError |> should equal String.Empty

                use document = assertCleanJsonStdout standardOut

                document.RootElement.GetProperty("Error").GetString()
                |> should contain "could not be read"

                countRows root "watch_journal" |> should equal 2
            finally
                let ipcFileName = Services.IpcFileName()

                if File.Exists(ipcFileName) then
                    File.Delete(ipcFileName))
