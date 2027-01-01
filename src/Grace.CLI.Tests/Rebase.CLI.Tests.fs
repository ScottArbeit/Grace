namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Diff
open Grace.Types.DirectoryVersion
open Grace.Types.Reference
open Microsoft.Data.Sqlite
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

/// Runs the real rebase command, or its download step, against a stand-in Grace Server and object storage.
[<NonParallelizable>]
module RebaseTests =

    /// The names of the files that the parent branch changed.
    let private fileNames = [| "one.txt"; "two.txt"; "three.txt" |]

    /// Builds 200,000 bytes of text, more than one read of the blob, so a damaged one writes part of the file before it fails.
    let private createText (seed: int) =
        let bytes = Array.zeroCreate<byte> 100_000
        Random(seed).NextBytes bytes
        Encoding.UTF8.GetBytes(Convert.ToHexString bytes)

    /// Compresses content the way Grace stores text files.
    let private gzip (content: byte array) =
        use output = new MemoryStream()

        do
            use compressor = new GZipStream(output, CompressionLevel.Fastest, leaveOpen = true)
            compressor.Write(content, 0, content.Length)

        output.ToArray()

    /// Changes the checksum at the end of a gzip blob. Unpacking it then fails only after most of the file has been written.
    let private damage (blob: byte array) =
        blob
        |> Array.mapi (fun index value -> if index = blob.Length - 6 then value ^^^ 1uy else value)

    /// Creates a root DirectoryVersion that holds one text file for each name.
    let private createRoot (configuration: GraceConfiguration) (contents: Map<string, byte array>) =
        let files =
            contents
            |> Map.toArray
            |> Array.map (fun (name, bytes) ->
                LocalFileVersion.CreateWithHashes
                    (RelativePath name)
                    (Sha256Hash(Convert.ToHexStringLower(SHA256.HashData bytes)))
                    (Blake3Hash(ContentAddress.computeBlake3Hex bytes))
                    false
                    (int64 bytes.Length)
                    (getCurrentInstant ())
                    true
                    DateTime.UtcNow)

        let entries =
            files
            |> Array.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

        LocalDirectoryVersion.CreateWithHashes
            (DirectoryVersionId.NewGuid())
            configuration.OwnerId
            configuration.OrganizationId
            configuration.RepositoryId
            (RelativePath Constants.RootDirectoryPath)
            (Services.computeSha256ForDirectoryEntries (RelativePath Constants.RootDirectoryPath) entries)
            (Services.computeBlake3ForDirectory (RelativePath Constants.RootDirectoryPath) entries)
            (List<DirectoryVersionId>())
            (List<LocalFileVersion> files)
            (files |> Array.sumBy (fun file -> file.Size))
            DateTime.UtcNow

    /// Sends Spectre output to the writer.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs one Grace command in this process and returns its exit code and output.
    let private runGrace (arguments: string array) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut writer
            setAnsiConsoleOutput writer
            let exitCode = TestUserDirectory.runMain arguments
            exitCode, writer.ToString()
        finally
            Console.SetOut originalOut
            setAnsiConsoleOutput originalOut

    /// Reads every file in the working directory, apart from Grace's own.
    let private readWorkingFiles root =
        Directory.GetFiles root
        |> Array.map (fun path -> Path.GetFileName path, File.ReadAllBytes path)
        |> Map.ofArray

    /// Reads one HTTP request and returns its path and body, or None when the client sent nothing.
    /// Latin-1 keeps one character for each byte while lengths are counted.
    let private readRequest (stream: Stream) (cancellationToken: CancellationToken) =
        task {
            use reader = new StreamReader(stream, Encoding.Latin1, false, 4096, leaveOpen = true)
            let! requestLine = reader.ReadLineAsync cancellationToken
            let headers = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            let! firstHeader = reader.ReadLineAsync cancellationToken
            let mutable header = firstHeader

            while not (String.IsNullOrEmpty header) do
                let separator = header.IndexOf ':'
                headers[header.Substring(0, separator)] <- header.Substring(separator + 1).Trim()
                let! nextHeader = reader.ReadLineAsync cancellationToken
                header <- nextHeader

            let body = List<char>()

            /// Appends the given number of bytes to the body.
            let readBody length =
                task {
                    let buffer = Array.zeroCreate<char> length
                    let! read = reader.ReadBlockAsync(Memory(buffer), cancellationToken)

                    if read < length then
                        invalidOp "The request ended early."

                    body.AddRange buffer
                }

            if headers.ContainsKey "Transfer-Encoding" then
                let mutable remaining = true

                while remaining do
                    let! size = reader.ReadLineAsync cancellationToken
                    let length = Convert.ToInt32(size, 16)
                    do! readBody length
                    let! _ = reader.ReadLineAsync cancellationToken
                    remaining <- length > 0
            elif headers.ContainsKey "Content-Length" then
                do! readBody (Int32.Parse headers["Content-Length"])

            if isNull requestLine then
                return None
            else
                let path = requestLine.Split(' ', '?')[1]
                return Some(path, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(body.ToArray())))
        }

    /// Writes one HTTP response and tells the client to close the connection. A blob gets the headers that the Azure client needs.
    let private writeResponse (stream: Stream) isBlob (status: HttpStatusCode) (content: byte array) =
        task {
            let status =
                if isBlob && status = HttpStatusCode.OK then
                    HttpStatusCode.PartialContent
                else
                    status

            let headers =
                [
                    $"HTTP/1.1 {int status} {status}"
                    $"Content-Length: {content.Length}"
                    "Connection: close"
                    if isBlob then
                        "Content-Type: application/octet-stream"
                        "ETag: \"rebase\""
                        "Last-Modified: Tue, 01 Jan 2030 00:00:00 GMT"
                        "x-ms-blob-type: BlockBlob"

                        if status = HttpStatusCode.PartialContent then
                            $"Content-Range: bytes 0-{content.Length - 1}/{content.Length}"
                    else
                        "Content-Type: application/json"
                ]

            do! stream.WriteAsync(ReadOnlyMemory(Encoding.ASCII.GetBytes(String.Join("\r\n", headers) + "\r\n\r\n")))
            do! stream.WriteAsync(ReadOnlyMemory content)
        }

    /// Describes one Repository whose parent branch has moved on, and the requests its stand-in server received.
    type private RebaseFixture =
        {
            Configuration: GraceConfiguration
            Before: Map<string, byte array>
            After: Map<string, byte array>
            Requests: ConcurrentQueue<string>
        }

        /// Counts the requests received for one route.
        member this.Count route = this.Requests |> Seq.filter (fun request -> request = route) |> Seq.length

    /// Runs an action in a temporary Repository in which the parent branch changed every file. `answerBlob` receives a file name and
    /// its stored bytes, and returns the status and bytes that object storage sends.
    let private withRebase (answerBlob: string -> byte array -> HttpStatusCode * byte array) (action: RebaseFixture -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-rebase-tests-{Guid.NewGuid():N}")
        let originalDirectory = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult
        let savedToken = Environment.GetEnvironmentVariable("GRACE_TOKEN")
        let savedServer = Environment.GetEnvironmentVariable("GRACE_SERVER_URI")

        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        let uri = $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}"
        use stop = new CancellationTokenSource()
        let mutable server = Task.CompletedTask

        try
            let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
            let configurationPath = Path.Combine(graceDirectory, Constants.GraceConfigFileName)

            Directory.CreateDirectory graceDirectory |> ignore
            File.WriteAllText(configurationPath, "{}")
            Environment.CurrentDirectory <- root
            Services.parseResult <- GraceCommand.fullRootCommand.Value.Parse Array.empty<string>
            resetConfiguration ()

            let configuration = Current()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.RepositoryName <- "rebase-tests"
            configuration.BranchId <- Guid.NewGuid()
            configuration.BranchName <- "child"
            configuration.RootDirectory <- root
            configuration.ServerUri <- uri
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            saveConfigFile configurationPath configuration
            resetConfiguration ()
            let configuration = Current()

            let before =
                fileNames
                |> Array.mapi (fun index name -> name, createText index)
                |> Map.ofArray

            let after =
                fileNames
                |> Array.mapi (fun index name -> name, createText (index + 100))
                |> Map.ofArray

            before
            |> Map.iter (fun name bytes -> File.WriteAllBytes(Path.Combine(root, name), bytes))

            let beforeRoot = createRoot configuration before
            let afterRoot = createRoot configuration after
            let index = GraceIndex()
            index[beforeRoot.DirectoryVersionId] <- beforeRoot

            (Services.writeGraceStatusFile
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = beforeRoot.DirectoryVersionId
                    RootDirectorySha256Hash = beforeRoot.Sha256Hash
                    RootDirectoryBlake3Hash = beforeRoot.Blake3Hash
                })
                .GetAwaiter()
                .GetResult()

            /// Creates a Reference to one of the two root DirectoryVersions.
            let createReference (directory: LocalDirectoryVersion) =
                { ReferenceDto.Default with
                    ReferenceId = ReferenceId.NewGuid()
                    DirectoryId = directory.DirectoryVersionId
                    Sha256Hash = directory.Sha256Hash
                    Blake3Hash = directory.Blake3Hash
                    ReferenceType = ReferenceType.Promotion
                }

            let parent = { BranchDto.Default with BranchId = Guid.NewGuid(); BranchName = BranchName "parent"; LatestPromotion = createReference afterRoot }

            let childBranch =
                { BranchDto.Default with
                    BranchId = configuration.BranchId
                    BranchName = BranchName "child"
                    ParentBranchId = parent.BranchId
                    OwnerId = configuration.OwnerId
                    OrganizationId = configuration.OrganizationId
                    RepositoryId = configuration.RepositoryId
                    SaveEnabled = true
                    BasedOn = createReference beforeRoot
                }

            let branch = ref childBranch
            let latestReference = { createReference beforeRoot with BranchId = childBranch.BranchId; ReferenceType = ReferenceType.Save }
            let requests = ConcurrentQueue<string>()

            /// Serializes one successful SDK response.
            let envelope value = Encoding.UTF8.GetBytes(serialize (GraceReturnValue.Create value "rebase-tests"))

            /// Answers one request. A saved Rebase moves the branch, as it does on the real server.
            let answer (route: string) (body: string) =
                match route.ToLowerInvariant() with
                | "/libraries/catalog/get" ->
                    HttpStatusCode.OK, envelope (Grace.Types.Library.LibraryCatalogDto.CreateInitial(configuration.RepositoryId, getCurrentInstant (), "test"))
                | "/branch/get" -> HttpStatusCode.OK, envelope branch.Value
                | "/branch/getparentbranch" -> HttpStatusCode.OK, envelope parent
                | "/branch/getreferences" -> HttpStatusCode.OK, envelope [| latestReference |]
                | "/diff/getdiff" ->
                    let differences =
                        if body.Contains($"{afterRoot.DirectoryVersionId}", StringComparison.OrdinalIgnoreCase) then
                            fileNames
                            |> Array.map (fun name -> FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File (RelativePath name))
                        else
                            Array.empty

                    HttpStatusCode.OK, envelope { DiffDto.Default with Differences = List<FileSystemDifference> differences }
                | "/directory/getdirectoryversionsrecursive" ->
                    let directory =
                        if body.Contains($"{afterRoot.DirectoryVersionId}", StringComparison.OrdinalIgnoreCase) then
                            afterRoot
                        else
                            beforeRoot

                    HttpStatusCode.OK,
                    envelope
                        [|
                            { DirectoryVersionDto.Default with DirectoryVersion = directory.ToDirectoryVersion }
                        |]
                | "/storage/getdownloaduri" ->
                    let parameters = deserialize<GetDownloadUriParameters> body
                    HttpStatusCode.OK, Encoding.UTF8.GetBytes($"{uri}/blob/{parameters.RelativePath}")
                | "/directory/savedirectoryversions"
                | "/branch/save" -> HttpStatusCode.OK, envelope "saved"
                | "/branch/rebase" ->
                    branch.Value <- { branch.Value with BasedOn = parent.LatestPromotion }
                    HttpStatusCode.OK, envelope "rebased"
                | blob when blob.StartsWith("/blob/", StringComparison.Ordinal) ->
                    let name = blob.Substring 6
                    answerBlob name (gzip after[name])
                | _ -> HttpStatusCode.NotFound, Array.empty

            server <-
                task {
                    try
                        try
                            while not stop.IsCancellationRequested do
                                use! client = listener.AcceptTcpClientAsync stop.Token
                                use stream = client.GetStream()

                                match! readRequest stream stop.Token with
                                | None -> ()
                                | Some(route, body) ->
                                    requests.Enqueue(route.ToLowerInvariant())
                                    let status, content = answer route body
                                    do! writeResponse stream (route.StartsWith("/blob/", StringComparison.Ordinal)) status content
                        with :? OperationCanceledException when stop.IsCancellationRequested ->
                            ()
                    finally
                        // If the server fails, the command under test gets a refused connection instead of waiting for an answer.
                        listener.Stop()
                }

            Environment.SetEnvironmentVariable("GRACE_TOKEN", Grace.Types.PersonalAccessToken.formatToken "rebase" (Guid.NewGuid()) (Array.zeroCreate 32))
            Environment.SetEnvironmentVariable("GRACE_SERVER_URI", uri)
            action { Configuration = configuration; Before = before; After = after; Requests = requests }
        finally
            try
                // This rethrows a fault in the stand-in server, so that it fails the test.
                stop.Cancel()
                server.GetAwaiter().GetResult()
            finally
                Environment.SetEnvironmentVariable("GRACE_TOKEN", savedToken)
                Environment.SetEnvironmentVariable("GRACE_SERVER_URI", savedServer)
                Services.parseResult <- originalParseResult
                Environment.CurrentDirectory <- originalDirectory
                resetConfiguration ()
                SqliteConnection.ClearAllPools()

                if Directory.Exists root then
                    Directory.Delete(root, true)

    /// Reads the root DirectoryVersion recorded in Grace Status.
    let private readStatusRoot () = (Services.readGraceStatusFile ()).GetAwaiter().GetResult().RootDirectoryId

    /// A failed download must leave everything as it was, so that the same command can be run again. The two failures are a blob that
    /// can't be read and a blob that turns out to be damaged while it is being unpacked, which used to leave part of the file in the object cache.
    [<TestCase("missing")>]
    [<TestCase("damaged")>]
    let ``rebase changes nothing when a download fails and the same command then succeeds`` (failure: string) =
        let failing = ref true

        let answerBlob name blob =
            if failing.Value && name = "two.txt" then
                if failure = "missing" then
                    HttpStatusCode.NotFound, Array.empty
                else
                    HttpStatusCode.OK, damage blob
            else
                HttpStatusCode.OK, blob

        withRebase answerBlob (fun fixture ->
            let root = fixture.Configuration.RootDirectory
            let statusRoot = readStatusRoot ()

            let exitCode, output = runGrace [| "branch"; "rebase" |]

            Assert.Multiple(fun () ->
                Assert.That(exitCode, Is.Not.Zero, $"Rebase reported success after a failed download. {output}")
                Assert.That(output, Does.Contain "two.txt")
                Assert.That((readWorkingFiles root = fixture.Before), Is.True, "Rebase changed the working directory.")
                Assert.That(readStatusRoot (), Is.EqualTo statusRoot)
                Assert.That(fixture.Count "/directory/savedirectoryversions", Is.Zero)
                Assert.That(fixture.Count "/branch/save", Is.Zero)
                Assert.That(fixture.Count "/branch/rebase", Is.Zero)
                Assert.That(File.Exists(Services.updateInProgressFileName ()), Is.False))

            failing.Value <- false
            let exitCode, output = runGrace [| "branch"; "rebase" |]
            Assert.That(exitCode, Is.Zero, output)

            Assert.Multiple(fun () ->
                Assert.That((readWorkingFiles root = fixture.After), Is.True, "The working directory does not match the parent branch.")
                Assert.That(readStatusRoot (), Is.Not.EqualTo statusRoot)
                Assert.That(fixture.Count "/branch/save", Is.EqualTo 1)
                Assert.That(fixture.Count "/branch/rebase", Is.EqualTo 1)

                // Everything in the object cache must be a complete file, because a later command trusts it without reading it.
                let cached = Directory.GetFiles(fixture.Configuration.ObjectDirectory, "*", SearchOption.AllDirectories)
                Assert.That(cached.Length, Is.EqualTo fileNames.Length, String.Join(Environment.NewLine, cached))))

    /// Rebase downloads the parent's files from the server that GRACE_SERVER_URI names, even when graceconfig.json names another one.
    [<Test>]
    let ``rebase downloads files from the environment server when the Repository names another server`` () =
        ServerSelection.withUncontactedServer (fun configuredUri ->
            withRebase (fun _ blob -> HttpStatusCode.OK, blob) (fun fixture ->
                let root = fixture.Configuration.RootDirectory
                let environmentUri = fixture.Configuration.ServerUri
                ServerSelection.configureServer root configuredUri

                use rebase = Diagnostics.Process.Start(ServerSelection.startInfo root environmentUri [ "branch"; "rebase" ])
                let standardOut = rebase.StandardOutput.ReadToEndAsync()
                let standardError = rebase.StandardError.ReadToEndAsync()

                if not (rebase.WaitForExit(TimeSpan.FromSeconds 60.0)) then
                    rebase.Kill true
                    rebase.WaitForExit()
                    Assert.Fail "grace branch rebase did not exit within 60 seconds."

                Assert.That(rebase.ExitCode, Is.Zero, standardOut.Result + standardError.Result)
                Assert.That(fixture.Count "/storage/getdownloaduri", Is.Positive)
                Assert.That((readWorkingFiles root = fixture.After), Is.True, "The working directory does not match the parent branch.")))

    /// A download can finish without an error and still hold the wrong bytes. Later commands trust whatever is in the object cache, so
    /// Grace must refuse that file, leave nothing behind and accept the right content afterwards. The wrong content has the right length,
    /// and a text file arrives as a valid gzip blob, so only the content hash can tell them apart.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``a complete download with the wrong content never enters the object cache`` (isBinary: bool) =
        let expected = createText 1
        let wrong = Array.copy expected
        wrong[wrong.Length / 2] <- wrong[wrong.Length / 2] ^^^ 1uy
        let content = ref wrong

        /// Sends the current content the way Grace stores it.
        let answerBlob _ _ = HttpStatusCode.OK, (if isBinary then content.Value else gzip content.Value)

        withRebase answerBlob (fun fixture ->
            // The wrong bytes match SHA-256. Only BLAKE3 can reject them and accept the retry.
            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath "one.txt")
                    (Sha256Hash(Convert.ToHexStringLower(SHA256.HashData wrong)))
                    (Blake3Hash(ContentAddress.computeBlake3Hex expected))
                    String.Empty
                    isBinary
                    (int64 expected.Length)

            /// Downloads the file into the object cache with the real SDK download.
            let download () =
                (Services.downloadFileVersionsFromObjectStorage (GetDownloadUriParameters(CorrelationId = "wrong-content")) [| fileVersion |] "wrong-content")
                    .GetAwaiter()
                    .GetResult()

            /// Lists everything in the object cache, including temporary files.
            let cachedFiles () = Directory.GetFiles(fixture.Configuration.ObjectDirectory, "*", SearchOption.AllDirectories)

            match download () with
            | Ok() -> Assert.Fail "Grace accepted a download with the wrong content."
            | Error error -> Assert.That(error, Does.Contain "The downloaded content of one.txt does not match its hash.")

            Assert.That(cachedFiles (), Is.Empty)

            content.Value <- expected

            match download () with
            | Ok() -> ()
            | Error error -> Assert.Fail error

            let cachedPath = Services.getLocalObjectCachePathForFileVersion fileVersion
            Assert.That(cachedFiles (), Is.EqualTo [| cachedPath |])
            Assert.That((File.ReadAllBytes cachedPath = expected), Is.True))

    /// After one download fails, the running ones finish and no more start. A long list would otherwise keep the user waiting for an error.
    [<Test>]
    let ``downloads stop starting after one fails and the running ones finish`` () =
        withRebase (fun _ blob -> HttpStatusCode.OK, blob) (fun fixture ->
            let started = ref 0
            let running = ref 0
            let failed = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let files =
                [|
                    for index in 1..500 ->
                        LocalFileVersion.CreateWithHashes
                            (RelativePath $"file-{index}.txt")
                            (Sha256Hash $"{index:x64}")
                            (Blake3Hash $"{index:x64}")
                            false
                            1L
                            (getCurrentInstant ())
                            true
                            DateTime.UtcNow
                        |> Services.objectStorageDownloadFileFromLocal
                |]

            /// Fails the first file, and keeps every other download running until then.
            let download (_: GetDownloadUriParameters) (fileVersion: FileVersion) (correlationId: string) =
                task {
                    Interlocked.Increment started |> ignore
                    Interlocked.Increment running |> ignore

                    try
                        if string fileVersion.RelativePath = "file-1.txt" then
                            failed.SetResult()
                            return Error(GraceError.Create "made-up failure" correlationId)
                        else
                            do! failed.Task
                            // Leaves the loop ample time to see the failure before it could start the rest of the list.
                            do! Task.Delay 50
                            return Ok(GraceReturnValue.Create "downloaded" correlationId)
                    finally
                        Interlocked.Decrement running |> ignore
                }

            let result =
                (Services.downloadFilesFromObjectStorageWithClients
                    ManifestDownload.downloadFile
                    download
                    (GetDownloadUriParameters())
                    files
                    "stop-after-failure")
                    .GetAwaiter()
                    .GetResult()

            Assert.Multiple(fun () ->
                match result with
                | Ok() -> Assert.Fail "A failed download was reported as success."
                | Error error -> Assert.That(error, Does.Contain "file-1.txt")

                Assert.That(running.Value, Is.Zero, "Downloads were still running when the result was returned.")
                Assert.That(started.Value, Is.LessThan files.Length, "Every remaining download still started after the failure.")))

    /// Promote a synthetic Commit of the rebased root and inspect the exact request sent to the parent.
    let private promoteRebasedRoot (branch: BranchDto) (parent: BranchDto) (status: GraceStatus) (commit: ReferenceDto) =
        let args =
            [|
                "branch"
                "promote"
                "-m"
                "matching additions"
                "--output"
                "Silent"
                "--owner-id"
                string branch.OwnerId
                "--organization-id"
                string branch.OrganizationId
                "--repository-id"
                string branch.RepositoryId
                "--branch-id"
                string branch.BranchId
            |]

        let parsed = GraceCommand.fullRootCommand.Value.Parse(GraceCommand.normalizeArguments args false)
        Assert.That(parsed.Errors, Is.Empty)
        let child = { branch with LatestCommit = commit; BasedOn = parent.LatestPromotion }
        let mutable promoted = None
        let reply value = Task.FromResult(Ok(GraceReturnValue.Create value "test"))

        let result =
            Branch.promotionHandlerWith
                (fun () -> Task.FromResult status)
                (fun _ -> reply child)
                (fun _ -> reply parent)
                (fun _ -> reply (Seq.singleton commit))
                (fun request ->
                    promoted <- Some request
                    Task.FromResult(Ok((GraceReturnValue.Create "promoted" "test").enhance("ReferenceId", Guid.NewGuid()))))
                (fun _ -> reply "rebased")
                parsed
                "matching additions"

        result.GetAwaiter().GetResult()
        |> Result.defaultWith (fun error -> failwith error.Error)
        |> ignore

        promoted
        |> Option.defaultWith (fun () -> failwith "Promote did not send a request.")

    /// Runs only the shared logic with synthetic Branches, an isolated database and in-memory SDK calls.
    [<Test>]
    let ``Rebase preserves unsaved work and applies only parent changes``
        ([<Values(false, true)>] automatic: bool)
        ([<Values("clean",
                  "delete",
                  "older-parent",
                  "overlap",
                  "indexed",
                  "untracked",
                  "disjoint",
                  "vanished-edit",
                  "save-disabled",
                  "save-error",
                  "download-error",
                  "conflict",
                  "upload-error",
                  "merged-save-error",
                  "record-error",
                  "delete-change",
                  "change-delete",
                  "add-add",
                  "first-promotion-identical",
                  "first-promotion-two-unsaved",
                  "first-promotion-two-saved",
                  "invalid-parent-path",
                  "nested",
                  "parent-add",
                  "child-add",
                  "retry",
                  "retry-before-commit",
                  "retry-save",
                  "retry-record",
                  "retry-advanced-save",
                  "retry-advanced-record",
                  "retry-advanced-watch",
                  "retry-order",
                  "retry-diff",
                  "retry-annotate",
                  "retry-switch",
                  "retry-marker",
                  "retry-unrelated",
                  "retry-timer",
                  "retry-lost-save",
                  "retry-lost-record",
                  "retry-nested",
                  "retry-edited",
                  "retry-missing-tree",
                  "retry-missing-save",
                  "retry-changed-parent",
                  "retry-reparented",
                  "retry-reparented-refused",
                  "retry-reparented-new-base",
                  "retry-create",
                  "retry-abandon",
                  "retry-abandon-marker",
                  "retry-abandon-switch",
                  "retry-abandon-race",
                  "saved",
                  "late-edit",
                  "partial-tree")>] scenario: string)
        =
        let root = Path.Combine(Path.GetTempPath(), $"rebase-local-{Guid.NewGuid():N}")
        let original = Environment.CurrentDirectory
        let previous = Services.parseResult

        try
            let grace = Path.Combine(root, Constants.GraceConfigDirectory)
            Directory.CreateDirectory grace |> ignore
            Environment.CurrentDirectory <- root

            Services.parseResult <- System.CommandLine.RootCommand().Parse(Array.empty<string>)

            let config = GraceConfiguration()
            config.RootDirectory <- root
            config.OwnerId <- Guid.NewGuid()
            config.OrganizationId <- Guid.NewGuid()
            config.RepositoryId <- Guid.NewGuid()
            config.BranchId <- Guid.NewGuid()
            config.BranchName <- "child"
            config.RepositoryName <- "synthetic"
            // Capture checks the configured provider before calling the in-memory upload operations.
            config.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            saveConfigFile (Path.Combine(grace, Constants.GraceConfigFileName)) config
            resetConfiguration ()
            let cfg = Current()
            let bytes (text: string) = Encoding.UTF8.GetBytes text
            let draft = bytes "my draft"
            let interrupted = scenario.StartsWith("retry", StringComparison.Ordinal)
            let abandoning = scenario.StartsWith("retry-abandon", StringComparison.Ordinal)

            let leaveMarker = scenario = "retry-marker" || scenario = "retry-abandon-marker"

            let saveFailure =
                scenario = "retry-save"
                || scenario = "retry-create"
                || scenario = "retry-reparented"
                || scenario = "retry-reparented-refused"
                || scenario = "retry-order"
                || scenario = "retry-advanced-watch"
                || scenario = "retry-advanced-save"
                || scenario = "retry-marker"
                || scenario = "retry-lost-save"

            let recordFailure =
                scenario = "retry-record"
                || abandoning
                || scenario = "retry-advanced-record"
                || scenario = "retry-lost-record"

            let afterCommit = saveFailure || recordFailure
            let mutable restarting = false

            let originalFiles = Map.ofList [ "a.txt", bytes "old"; "b.txt", bytes "base" ]

            let added = scenario = "untracked" || scenario = "add-add"
            let savedPair = scenario = "first-promotion-two-saved"
            let matchingPair = savedPair || scenario = "first-promotion-two-unsaved"
            let firstPromotion = matchingPair || scenario = "first-promotion-identical"

            let starting =
                if firstPromotion then Map.empty
                elif added then originalFiles.Remove "a.txt"
                else originalFiles

            let child =
                match scenario with
                | _ when savedPair -> originalFiles
                | "upload-error"
                | "late-edit"
                | "conflict"
                | "saved" -> starting.Add("b.txt", bytes "child")
                | "delete-change"
                | "add-add" -> starting.Add("a.txt", bytes "child")
                | "change-delete" -> starting.Remove "a.txt"
                | _ -> starting

            let working =
                match scenario with
                | _ when matchingPair -> originalFiles
                | "first-promotion-identical" -> child.Add("a.txt", bytes "parent")
                | _ when interrupted -> child.Add("draft.txt", draft)
                | "vanished-edit" -> child.Add("a.txt", draft).Add("b.txt", bytes "another edit")
                | "disjoint" -> child.Add("b.txt", draft)
                | "indexed"
                | "overlap"
                | "untracked"
                | "save-disabled"
                | "save-error"
                | "download-error" -> child.Add("a.txt", draft)
                | "conflict" -> child.Add("draft.txt", draft)
                | _ -> child

            let parent =
                match scenario with
                | _ when matchingPair -> originalFiles
                | "invalid-parent-path" -> starting.Add("a.txt", bytes "parent").Add("notes.", bytes "n")
                | _ when interrupted -> starting.Add("a.txt", bytes "parent").Add("b.txt", bytes "parent b")
                | "delete"
                | "older-parent"
                | "delete-change" -> starting.Remove "a.txt"
                | "conflict" -> starting.Add("a.txt", bytes "parent").Add("b.txt", bytes "parent b")
                | _ -> starting.Add("a.txt", bytes "parent")

            working
            |> Map.iter (fun name data -> File.WriteAllBytes(Path.Combine(root, name), data))

            let latest = createRoot cfg child
            let before = if scenario = "indexed" then createRoot cfg working else latest

            let based =
                if child = starting && scenario <> "parent-add" && scenario <> "child-add" then
                    latest
                else
                    createRoot cfg starting

            let after = createRoot cfg parent
            let trees = Dictionary<Guid, DirectoryVersion>()

            for tree in [ latest; before; based; after ] do
                trees[tree.DirectoryVersionId] <- tree.ToDirectoryVersion

            if scenario = "older-parent" then
                trees[after.DirectoryVersionId].CreatedAt <- based.ToDirectoryVersion.CreatedAt - NodaTime.Duration.FromDays(1)

            if scenario = "partial-tree" then
                trees[after.DirectoryVersionId].Directories.Add(Guid.NewGuid())

            let index = GraceIndex()

            /// Adds the saved subtree and, for the child Branch, its working files.
            let addNested (directory: LocalDirectoryVersion) files =
                let nested = createRoot cfg files
                nested.RelativePath <- RelativePath "new"
                directory.Directories.Add nested.DirectoryVersionId
                let enriched = Services.applyUploadedFileVersionsToDirectoryVersions Array.empty [ nested; directory ]

                for dv in enriched do
                    trees[dv.DirectoryVersionId] <- dv

                if directory.DirectoryVersionId = before.DirectoryVersionId then
                    index[nested.DirectoryVersionId] <- nested
                    Directory.CreateDirectory("new") |> ignore

                    files |> Map.iter (fun name data -> File.WriteAllBytes(name, data))

            if
                scenario = "nested"
                || scenario = "retry-nested"
                || scenario = "retry-missing-tree"
            then
                addNested after (Map.ofList [ "new/c.txt", bytes "nested" ])

            if scenario = "parent-add" || scenario = "child-add" then
                let previous = Map.ofList [ "new/old.txt", bytes "remove" ]
                addNested based previous
                addNested (if scenario = "parent-add" then after else latest) (previous.Add("new/c.txt", bytes "nested"))

            index[before.DirectoryVersionId] <- before

            let initial =
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = before.DirectoryVersionId
                    RootDirectorySha256Hash = before.Sha256Hash
                    RootDirectoryBlake3Hash = before.Blake3Hash
                }

            (Services.writeGraceStatusFile initial).GetAwaiter().GetResult()

            /// Identifies the exact tree named by a synthetic Reference.
            let reference (tree: LocalDirectoryVersion) =
                { ReferenceDto.Default with
                    BranchId = cfg.BranchId
                    ReferenceId = Guid.NewGuid()
                    DirectoryId = tree.DirectoryVersionId
                    Sha256Hash = tree.Sha256Hash
                    Blake3Hash = tree.Blake3Hash
                }

            let parentBranch = { BranchDto.Default with BranchId = Guid.NewGuid(); BranchName = BranchName "main"; LatestPromotion = reference after }

            let branch =
                { BranchDto.Default with
                    BranchId = cfg.BranchId
                    RepositoryId = cfg.RepositoryId
                    OwnerId = cfg.OwnerId
                    OrganizationId = cfg.OrganizationId
                    ParentBranchId = parentBranch.BranchId
                    LatestReference = reference latest
                    BasedOn = reference based
                    SaveEnabled = (scenario <> "save-disabled")
                }

            let calls = ResizeArray<string>()
            let saves = ResizeArray<DirectoryVersion>()
            let mutable uploadedRoot = Guid.Empty
            let mutable retryRoot = Guid.Empty
            let fail reason = GraceError.Create reason "test"

            /// Records synthetic tree reads separately from the writes.
            let reads = ResizeArray<Guid>()

            /// Enumerates a stored root and its descendants.
            let rec tree id =
                seq {
                    match trees.TryGetValue id with
                    | true, dv ->
                        yield dv

                        for childId in dv.Directories do
                            yield! tree childId
                    | _ -> ()
                }

            /// A newly uploaded root normally has no visible Reference until the merged Save.
            let read id =
                reads.Add id

                if id = retryRoot then
                    calls.Add "unreferenced"
                    Task.FromResult(Error(fail "No visible Reference for the merged root."))
                else
                    Task.FromResult(Ok(tree id |> Seq.toArray))

            let capture =
                { Services.defaultCliCurrentStateCaptureOperations "test" with
                    GetBranch = fun () -> Task.FromResult(Ok(GraceReturnValue.Create branch "test"))
                    GetGraceWatchStatus = fun () -> failwith "Must scan disk"
                    GetSavedDirectoryVersions = fun status -> read status.RootDirectoryId
                    GetDirectoryVersion = fun _ -> failwith "Unexpected recovery"
                    UploadFileVersions =
                        fun files ->
                            if scenario = "vanished-edit" then
                                calls.Add "file upload"

                            Task.FromResult(Ok(files |> Seq.map (fun f -> f.ToFileVersion) |> Seq.toArray))
                    UploadDirectoryVersions =
                        fun directories ->
                            calls.Add "upload"

                            for dv in directories do
                                trees[dv.DirectoryVersionId] <- dv

                                if dv.RelativePath = Constants.RootDirectoryPath then
                                    uploadedRoot <- dv.DirectoryVersionId

                            if scenario = "late-edit" then
                                File.WriteAllText("a.txt", "late edit")

                            Task.FromResult(if scenario = "upload-error" then Error(fail "upload failed") else Ok())
                    CreateSaveReference =
                        fun dv _ ->
                            calls.Add "save"
                            saves.Add trees[dv.DirectoryVersionId]

                            Task.FromResult(
                                if
                                    scenario = "save-error"
                                    || scenario = "merged-save-error"
                                    || (saveFailure && not restarting && saves.Count = 2)
                                then
                                    Error(fail "save failed")
                                else
                                    Ok(Guid.NewGuid())
                            )
                }

            /// Writes synthetic objects without a transport.
            let download (files: FileVersion array) =
                calls.Add "download"

                for file in files do
                    let path = Services.getLocalObjectCachePathForFileVersion file

                    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore

                    File.WriteAllBytes(
                        path,
                        if file.RelativePath = "new/c.txt" then
                            bytes "nested"
                        else
                            parent[file.RelativePath]
                    )

                Task.FromResult(if scenario = "download-error" then Error "download a.txt failed" else Ok())

            let requestId = Guid.NewGuid()
            let saveIds = ResizeArray<Guid>()
            let recorded = ResizeArray<Guid * Guid>()
            let publications = ResizeArray<string>()
            let mutable mergedRoot = None

            /// Keep the request IDs even when the caller loses the reply.
            let saveMerged id (root: LocalDirectoryVersion) message =
                mergedRoot <- Some root.ToDirectoryVersion
                saveIds.Add id

                if restarting then
                    publications.Add "merged"

                capture.CreateSaveReference root message

            /// Records attempts to change BasedOn.
            let record id promotionId =
                recorded.Add(id, promotionId)
                calls.Add "rebase"

                Task.FromResult(
                    if
                        scenario = "record-error"
                        || scenario = "retry-reparented-refused"
                        || (recordFailure && not restarting)
                    then
                        Error(fail "record failed")
                    else
                        Ok()
                )

            let mutable result = None
            let mutable processed = false

            /// Drive the same timer path as Watch without a watcher, transport or replay.
            let timer () =
                let idle () = Task.FromResult(())

                Watch.processWatchTimerLocalRecoveryWithReplayForWatchTests
                    idle
                    (fun () ->
                        Watch.withWorkingTreeCapture () (fun () ->
                            processed <- true
                            publications.Add "Watch"
                            idle ()))
                    idle
                    (fun () -> true)
                    (fun () -> false)
                    (fun _ -> failwith "Unexpected replay")

            /// Run each command's capture step with a stand-in that records any attempt to read the working tree.
            let tryCommandCapture () =
                let mutable captured = false

                let capture () =
                    captured <- true
                    Task.FromResult(Error(fail "capture ran"))

                let result =
                    match scenario with
                    | "retry-diff" ->
                        Diff.runWorkingTreeDiff "test" (fun () ->
                            captured <- true
                            Task.FromResult 0)
                    | "retry-switch" -> Branch.runSwitchSave true "test" capture
                    | "retry-annotate" ->
                        task {
                            let! result = Branch.resolveAnnotateReferenceWith (fun _ _ -> capture ()) None "test"
                            return Result.map (fun _ -> 0) result
                        }
                    | _ -> failwith "Unexpected command"

                let outcome = result.GetAwaiter().GetResult()
                captured, outcome

            let commandCapture = List.contains scenario [ "retry-diff"; "retry-switch"; "retry-annotate" ]

            if interrupted then
                /// Count only file replacements, as the update can create a directory first.
                let changedFiles () =
                    [ "a.txt"; "b.txt" ]
                    |> List.filter (fun path -> File.ReadAllBytes(path) = parent[path])

                let stop =
                    { WorkingDirectoryUpdate.BranchDirectoryVersion.none with
                        ThrowAt =
                            fun point ->
                                if leaveMarker && point = WorkingDirectoryUpdate.BranchDirectoryVersion.AfterCommit then
                                    raise (IOException "interrupted before marker cleanup")

                                if
                                    scenario = "retry-before-commit"
                                    && point = WorkingDirectoryUpdate.BranchDirectoryVersion.BeforeCommit
                                then
                                    raise (IOException "interrupted before commit")

                                if
                                    not afterCommit
                                    && scenario <> "retry-before-commit"
                                    && point = WorkingDirectoryUpdate.BranchDirectoryVersion.DuringApplication
                                    && not (changedFiles ()).IsEmpty
                                then
                                    raise (IOException "interrupted after one file")
                    }

                let first = (Branch.rebaseWithInjection stop capture read download saveMerged record requestId branch parentBranch initial "first").Result

                let reason =
                    match first with
                    | Error e -> e
                    | Ok() -> failwith "Expected interruption"

                if afterCommit then
                    Assert.That(reason, Does.Contain(if saveFailure then "save failed" else "record failed"))
                    Assert.That(readStatusRoot (), Is.EqualTo uploadedRoot)
                    File.WriteAllText("a.txt", "later work")

                    if scenario = "retry-create" then
                        let mutable creates = 0

                        /// Exercise the action before any server request can create a Branch.
                        let create options =
                            let parsed =
                                GraceCommand.fullRootCommand.Value.Parse(Array.append [| "branch"; "create"; "-b"; "dev"; "--output"; "Json" |] options)

                            Assert.That(parsed.Errors, Is.Empty)

                            let action =
                                Grace.CLI.Command.Branch.Create(
                                    (fun request ->
                                        let reply =
                                            if request.BranchId = string parentBranch.BranchId then
                                                { parentBranch with PromotionEnabled = true }
                                            else
                                                branch

                                        Task.FromResult(Ok(GraceReturnValue.Create reply "test"))),
                                    (fun _ ->
                                        creates <- creates + 1
                                        Task.FromResult(Ok(GraceReturnValue.Create "created" "test")))
                                )

                            action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult()

                        Assert.That(create [||], Is.EqualTo(-1))
                        Assert.That(creates, Is.Zero)
                        Assert.That(create [| "--do-not-switch" |], Is.Zero)
                        Assert.That(creates, Is.EqualTo 1)

                        Assert.That(create [| "--repository-name"; "other" |], Is.Zero)

                        Assert.That(creates, Is.EqualTo 2)
                        Assert.That(Current().BranchId, Is.EqualTo branch.BranchId)
                        Assert.That(LocalStateDb.rebaseSavePending cfg.GraceStatusFile, Is.True)

                    if scenario = "retry-order" then
                        (timer ()).GetAwaiter().GetResult()

                    if scenario = "retry-record" then
                        (timer ()).GetAwaiter().GetResult()
                        Assert.That(processed, Is.True, "Watch should resume after the merged Save")

                    if
                        scenario.StartsWith("retry-advanced", StringComparison.Ordinal)
                        || (abandoning && automatic)
                    then
                        let later = createRoot cfg (parent.Add("draft.txt", draft).Add("a.txt", bytes "later work"))

                        let laterIndex = GraceIndex()
                        laterIndex[later.DirectoryVersionId] <- later

                        let advanced =
                            { initial with
                                Index = laterIndex
                                RootDirectoryId = later.DirectoryVersionId
                                RootDirectorySha256Hash = later.Sha256Hash
                                RootDirectoryBlake3Hash = later.Blake3Hash
                            }

                        (Services.writeGraceStatusFile advanced).GetAwaiter().GetResult()

                        Assert.That(readStatusRoot (), Is.EqualTo later.DirectoryVersionId)

                        if scenario = "retry-advanced-watch" then
                            publications.Add "Watch"
                else
                    Assert.That(reason, Does.Contain "interrupted")
                    Assert.That(saves.Count, Is.EqualTo 1)
                    Assert.That(calls.Contains "rebase", Is.False)
                    Assert.That(readStatusRoot (), Is.EqualTo saves[0].DirectoryVersionId)
                    let changed = changedFiles ()
                    Assert.That(changed, Has.Length.EqualTo(if scenario = "retry-before-commit" then 2 else 1))

                    if scenario = "retry-edited" then
                        File.WriteAllText(changed.Head, "later work")

                    if scenario = "retry-unrelated" then
                        File.WriteAllText("draft.txt", "later work")

                    if commandCapture then
                        let captured, outcome = tryCommandCapture ()
                        Assert.That(captured, Is.False, $"{scenario} captured a partial Rebase")

                        match outcome with
                        | Error e -> Assert.That(e.Error, Does.Contain "Retry Rebase")
                        | Ok _ -> Assert.Fail "Expected capture to stop"

                        if scenario = "retry-annotate" then
                            let explicitId = Guid.NewGuid()

                            let resolve (id: ReferenceId option) _ =
                                Assert.That(id, Is.EqualTo(Some explicitId))
                                Task.FromResult(Error(fail "explicit reference"))

                            match (Branch.resolveAnnotateReferenceWith resolve (Some explicitId) "test").Result with
                            | Error e -> Assert.That(e.Error, Is.EqualTo "explicit reference")
                            | Ok _ -> Assert.Fail "Expected the explicit resolver result"

                    if scenario = "retry-timer" && not automatic then
                        (timer ()).GetAwaiter().GetResult()
                        Assert.That(processed, Is.False, "Timer captured a partial Rebase")

                        match (Branch.tryAcquireWorkingTreeCapture ()).Result with
                        | Some lease ->
                            use _capture = lease
                            Assert.Fail "Save admitted a partial Rebase"
                        | None -> ()

                retryRoot <- uploadedRoot

                let recovery = LocalStateDb.readRebaseRecovery cfg.GraceStatusFile |> Option.get

                Assert.That(recovery.Applied, Is.EqualTo afterCommit)
                Assert.That(recovery.Saved, Is.EqualTo recordFailure)
                Assert.That(recovery.Prior.RootDirectoryId, Is.EqualTo initial.RootDirectoryId)
                Assert.That(recovery.Accepted.RootDirectoryId, Is.EqualTo saves[0].DirectoryVersionId)
                Assert.That(recovery.Merged.RootDirectoryId, Is.EqualTo retryRoot)
                Assert.That(recovery.ReferenceId, Is.EqualTo requestId)

                if scenario = "retry-save" then
                    let mutable reads = 0

                    let unexpected _ =
                        reads <- reads + 1
                        failwith "An unacknowledged Save must refuse before server reads."

                    let refused = Branch.abandonRebaseWith unexpected unexpected
                    Assert.That(Result.isError refused.Result, Is.True)
                    Assert.That(reads, Is.Zero)

                    Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsSome, Is.True)

                SqliteConnection.ClearAllPools()
                restarting <- true
                calls.Clear()

            let restart = (Services.readGraceStatusFile ()).Result
            let originalPromotionId = parentBranch.LatestPromotion.ReferenceId

            let branch =
                if scenario = "retry-lost-record" then
                    { branch with BasedOn = parentBranch.LatestPromotion }
                elif scenario = "retry-advanced-watch" then
                    let saved = reference (Services.getRootDirectoryVersion restart)
                    { branch with LatestSave = saved; LatestReference = saved }
                elif scenario = "retry-lost-save" then
                    let saved = reference (Services.getRootDirectoryVersion restart)
                    { branch with LatestSave = { saved with ReferenceId = saveIds[0] } }
                elif interrupted && scenario <> "retry-missing-save" then
                    { branch with LatestReference = reference (Services.getRootDirectoryVersion restart) }
                else
                    branch

            let parentBranch =
                if scenario = "retry-changed-parent" then
                    { parentBranch with LatestPromotion = reference based }
                elif scenario.StartsWith("retry-reparented", StringComparison.Ordinal) then
                    { parentBranch with BranchId = Guid.NewGuid(); LatestPromotion = reference based }
                else
                    parentBranch

            let branch =
                if scenario = "retry-reparented-new-base" then
                    { branch with ParentBranchId = parentBranch.BranchId; BasedOn = parentBranch.LatestPromotion }
                elif scenario.StartsWith("retry-reparented", StringComparison.Ordinal) then
                    { branch with ParentBranchId = parentBranch.BranchId }
                else
                    branch

            let beforeRetry = readWorkingFiles root

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create cfg.RepositoryId root
                |> Result.defaultWith failwith

            /// Read the marker independently of the invocation that produced it.
            let marker () = (WorkingDirectoryUpdateCoordination.Marker.readEvidence scope).Result

            let firstMarker = marker ()

            if interrupted then
                Assert.That(firstMarker.IsSome, Is.EqualTo(not afterCommit || leaveMarker))

            let mutable tick = Task.FromResult(())
            let mutable ranDuringRebase = false

            /// Captures the shared result even when Watch discards the return value.
            let run status =
                task {
                    if scenario = "retry-timer" && automatic then
                        tick <- timer ()
                        ranDuringRebase <- processed || tick.IsCompleted

                    use _listing =
                        if scenario = "vanished-edit" then
                            Services.afterCopiedScanListingForTests (fun () -> File.Delete(Path.Combine(root, "a.txt")))
                        else
                            null

                    let! outcome = Branch.rebaseWith capture read download saveMerged record (Guid.NewGuid()) branch parentBranch status "test"
                    result <- Some outcome
                }

            if abandoning then
                let pending = LocalStateDb.readRebaseRecovery cfg.GraceStatusFile |> Option.get

                let merged = Services.getRootDirectoryVersion pending.Merged

                let save =
                    { reference merged with
                        ReferenceId = pending.SaveId
                        ReferenceType = ReferenceType.Save
                        RepositoryId = cfg.RepositoryId
                        OwnerId = cfg.OwnerId
                        OrganizationId = cfg.OrganizationId
                    }

                /// Only an explicit request may retire the saved operation, even after a later edit.
                let abandon current saved promotion recordedReference =
                    let readReference id =
                        if id = pending.SaveId then Task.FromResult(Ok saved)
                        elif id = pending.PromotionId then Task.FromResult promotion
                        elif id = pending.ReferenceId then Task.FromResult(Ok recordedReference)
                        else failwith "Unexpected Reference lookup"

                    (Branch.abandonRebaseWith (fun () -> Task.FromResult(Ok current)) readReference).Result

                let missing = ReferenceDto.Default
                let unavailable = Ok missing
                let changed = { branch with BasedOn = parentBranch.LatestPromotion }
                let markerPath = WorkingDirectoryUpdateCoordination.Scope.markerPath scope
                let beforeMarker = if leaveMarker then Some(File.ReadAllText markerPath) else None

                for attempt in
                    [
                        (fun () -> abandon branch save (Ok parentBranch.LatestPromotion) missing)
                        (fun () -> abandon branch save (Error(fail "timeout")) missing)
                        (fun () -> abandon branch missing unavailable missing)
                        (fun () -> abandon branch { save with Blake3Hash = Blake3Hash String.Empty } unavailable missing)
                        (fun () -> abandon branch { save with ReferenceType = ReferenceType.Commit } unavailable missing)
                        (fun () -> abandon changed save unavailable missing)
                        (fun () -> abandon { branch with BranchId = Guid.NewGuid() } save unavailable missing)
                        (fun () -> abandon branch save unavailable { save with ReferenceId = pending.ReferenceId })
                    ] do
                    Assert.That(Result.isError (attempt ()), Is.True)

                    beforeMarker
                    |> Option.iter (fun content -> Assert.That(File.ReadAllText markerPath, Is.EqualTo content))

                    Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsSome, Is.True)

                let revision () = (LocalStateDb.readLocalStatusRevisionReadOnly cfg.GraceStatusFile).Result

                let beforeRevision = revision ()

                if leaveMarker then
                    let originalMarker = File.ReadAllText markerPath
                    let different = originalMarker.Replace(pending.OperationId, "sha256:" + String.replicate 64 "a")
                    Assert.That(different, Is.Not.EqualTo originalMarker)

                    for content in [ different; "{" ] do
                        File.WriteAllText(markerPath, content)
                        Assert.That(Result.isError (abandon branch save unavailable missing), Is.True)
                        Assert.That(File.ReadAllText markerPath, Is.EqualTo content)

                    File.WriteAllText(markerPath, originalMarker)

                    do
                        use locked = File.Open(markerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                        Assert.That(Result.isError (abandon branch save unavailable missing), Is.True)

                    Assert.That(File.ReadAllText markerPath, Is.EqualTo originalMarker)

                    Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsSome, Is.True)

                if scenario = "retry-abandon-switch" then
                    // A later Switch can select the same DirectoryVersion after the earlier terminal row was superseded.
                    let target =
                        WorkingDirectoryUpdateContracts.Target.create
                            cfg.RepositoryId
                            cfg.BranchId
                            merged.DirectoryVersionId
                            merged.Sha256Hash
                            merged.Blake3Hash
                        |> Result.defaultWith failwith

                    let operation =
                        WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                            cfg.BranchId
                            WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                            target
                        |> Result.defaultWith failwith

                    let switchMarker =
                        WorkingDirectoryUpdateCoordination.Marker.create scope (WorkingDirectoryUpdateContracts.AttemptToken.create ()) target operation
                        |> Result.defaultWith failwith

                    Assert.That(switchMarker.OperationId, Is.EqualTo pending.OperationId)
                    use db = new SqliteConnection($"Data Source={cfg.GraceStatusFile};Pooling=False")
                    db.Open()
                    use completion = db.CreateCommand()

                    completion.CommandText <-
                        if automatic then
                            "UPDATE working_directory_update_completions SET finalization_state = 'Pending' WHERE operation_value = $id AND finalization_state = 'Terminal';"
                        else
                            "DELETE FROM working_directory_update_completions WHERE operation_value = $id AND finalization_state = 'Terminal';"

                    completion.Parameters.AddWithValue("$id", pending.OperationId) |> ignore

                    Assert.That(completion.ExecuteNonQuery(), Is.EqualTo 1)

                    (WorkingDirectoryUpdateCoordination.Marker.write scope switchMarker).GetAwaiter().GetResult()

                    let bytesBefore = File.ReadAllBytes markerPath
                    use recovery = db.CreateCommand()
                    recovery.CommandText <- "SELECT value FROM meta WHERE key = 'RebaseRecovery';"
                    let rowBefore = recovery.ExecuteScalar()
                    Assert.That(rowBefore, Is.Not.Null)
                    let refused = abandon branch save unavailable missing
                    Assert.That(Result.isError refused, Is.True, "Abandon accepted an unfinished Switch")
                    Assert.That(File.ReadAllBytes markerPath, Is.EqualTo bytesBefore)
                    Assert.That(recovery.ExecuteScalar(), Is.EqualTo rowBefore)
                    result <- Some refused
                elif scenario = "retry-abandon-race" then
                    // All reads complete inline until the winner pauses inside its lease.
                    let operations = { capture with ReadGraceStatusWithRevision = fun () -> Task.FromResult(restart, beforeRevision) }
                    let gate = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                    let mutable submissions = 0
                    let mutable lookups = 0

                    let retry () =
                        let submit _ _ =
                            task {
                                submissions <- submissions + 1
                                do! gate.Task
                                return Ok()
                            }

                        Branch.rebaseWith operations read download saveMerged submit (Guid.NewGuid()) branch parentBranch restart "test"

                    let cancel () =
                        let lookup id =
                            task {
                                lookups <- lookups + 1
                                do! gate.Task
                                return Ok(if id = pending.SaveId then save else missing)
                            }

                        Branch.abandonRebaseWith (fun () -> Task.FromResult(Ok branch)) lookup

                    let first, second = if automatic then retry (), cancel () else cancel (), retry ()
                    let blocked = not second.IsCompleted
                    let counts = submissions, lookups
                    gate.SetResult()
                    Assert.That(Task.WaitAll([| first :> Task; second :> Task |], TimeSpan.FromSeconds 10.), Is.True)
                    Assert.That(blocked, Is.True)
                    Assert.That(counts, Is.EqualTo(if automatic then (1, 0) else (0, 1)))
                    Assert.That(Result.isError second.Result, Is.True)
                    Assert.That(submissions, Is.EqualTo(if automatic then 1 else 0))
                    Assert.That(lookups, Is.EqualTo(if automatic then 0 else 3))
                    result <- Some first.Result
                else
                    result <- Some(abandon branch save unavailable missing)

                let preserveMarker = scenario = "retry-abandon-switch"
                Assert.That(File.Exists markerPath, Is.EqualTo preserveMarker)
                Assert.That(revision (), Is.EqualTo beforeRevision)
                Assert.That(saveIds.Count, Is.EqualTo 1)
                Assert.That(Result.isError (abandon branch save unavailable missing), Is.True)
            elif automatic then
                let json =
                    System.Text.Json.JsonSerializer.Serialize(
                        {| targetBranchId = string parentBranch.BranchId; terminalPromotionReferenceId = string parentBranch.LatestPromotion.ReferenceId |}
                    )

                let event =
                    Grace.Types.Automation.AutomationEventEnvelope.Create
                        Grace.Types.Automation.AutomationEventType.PromotionSetApplied
                        (getCurrentInstant ())
                        "test"
                        cfg.OwnerId
                        cfg.OrganizationId
                        cfg.RepositoryId
                        (string parentBranch.BranchId)
                        json

                let old = Watch.signalRBranchSubscriptionForWatchTests ()

                try
                    Watch.setSignalRBranchSubscriptionForWatchTests cfg.BranchId parentBranch.BranchId

                    (Watch.handleSignalRAutomationEventForWatchTests Services.readGraceStatusFile run event).GetAwaiter().GetResult()
                finally
                    Watch.setSignalRBranchSubscriptionForWatchTests old.BranchId old.ParentBranchId
            else
                (run restart).GetAwaiter().GetResult()

            let outcome = Option.get result

            if commandCapture then
                Assert.That(fst (tryCommandCapture ()), Is.True, "Capture should resume after Rebase")

            if scenario = "retry-order" then
                if not processed then
                    (timer ()).GetAwaiter().GetResult()

                Assert.That(publications.ToArray(), Is.EqualTo [| "merged"; "Watch" |], "The later Watch Save must remain latest")

            if scenario = "retry-advanced-watch" then
                Assert.That(publications.ToArray(), Is.EqualTo [| "Watch" |], "An older Save replaced a later Watch Save")

            if scenario = "retry-timer" && automatic then
                Assert.That(ranDuringRebase, Is.False, "Timer did not wait for automatic Rebase")
                Assert.That(tick.Wait(TimeSpan.FromSeconds 5.), Is.True)
                Assert.That(processed, Is.True)

            let final = (Services.readGraceStatusFile ()).GetAwaiter().GetResult()

            let disk = readWorkingFiles root
            TestContext.Out.WriteLine(sprintf "%A %A" outcome (calls.ToArray()))

            if interrupted && Result.isOk outcome then
                Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsNone, Is.True)

                Assert.That(saveIds |> Seq.distinct |> Seq.length, Is.EqualTo 1)
                Assert.That(recorded, Is.Not.Empty)

                for id, promotionId in recorded do
                    Assert.That(id, Is.EqualTo requestId)
                    Assert.That(promotionId, Is.EqualTo originalPromotionId)

            /// Verifies the first Save points to the unsaved bytes, independent of later working files.
            let checkDraft () =
                let expected = Convert.ToHexStringLower(SHA256.HashData draft)

                Assert.That(saves[0].Files |> Seq.exists (fun f -> string f.Sha256Hash = expected), Is.True, "Save must contain the draft")

            match scenario with
            | "invalid-parent-path" ->
                match outcome with
                | Error error -> Assert.That(error, Does.Contain "dot or space")
                | Ok() -> Assert.Fail("Rebase accepted a trailing dot.")

                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(final.RootDirectoryId, Is.EqualTo initial.RootDirectoryId)
                Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsNone, Is.True, "Refusal left a recovery row")
                Assert.That((marker ()).IsNone, Is.True)
                Assert.That(calls.Contains "upload", Is.False)
                Assert.That(saves, Is.Empty)
                Assert.That(recorded, Is.Empty)

                let corrected = createRoot cfg (parent.Remove "notes.")
                trees[corrected.DirectoryVersionId] <- corrected.ToDirectoryVersion
                let fixedParent = { parentBranch with LatestPromotion = reference corrected }
                let retry = Branch.rebaseWith capture read download saveMerged record (Guid.NewGuid()) branch fixedParent final "retry"
                Assert.That(retry.Result, Is.EqualTo(Ok(): Result<unit, string>))
                Assert.That(recorded |> Seq.map snd, Is.EqualTo [| fixedParent.LatestPromotion.ReferenceId |])
                Assert.That((readWorkingFiles root = parent.Remove "notes."), Is.True)
                Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsNone, Is.True)
            | "retry-abandon-switch" ->
                Assert.That(Result.isError outcome, Is.True)
                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(final.RootDirectoryId, Is.EqualTo restart.RootDirectoryId)
                Assert.That(calls, Is.Empty)
                Assert.That(recorded.Count, Is.EqualTo 1)
            | "retry-abandon"
            | "retry-abandon-marker"
            | "retry-abandon-race" ->
                Assert.That(outcome, Is.EqualTo(Ok(): Result<unit, string>))
                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(final.RootDirectoryId, Is.EqualTo restart.RootDirectoryId)
                Assert.That(calls, Is.Empty)
                Assert.That(recorded.Count, Is.EqualTo 1)
            | "retry-order"
            | "retry-advanced-watch"
            | "retry-advanced-save"
            | "retry-advanced-record"
            | "retry-marker"
            | "retry-save"
            | "retry-create"
            | "retry-reparented"
            | "retry-lost-save"
            | "retry-lost-record"
            | "retry-record" ->
                Assert.That(outcome, Is.EqualTo(Ok(): Result<unit, string>))
                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(final.RootDirectoryId, Is.EqualTo restart.RootDirectoryId)
                Assert.That(saves[saves.Count - 1].DirectoryVersionId, Is.EqualTo retryRoot)
                Assert.That((marker ()).IsNone, Is.True, "Committed Rebase marker survived completion")

                let expected =
                    match scenario with
                    | "retry-order"
                    | "retry-marker"
                    | "retry-advanced-save"
                    | "retry-create"
                    | "retry-reparented"
                    | "retry-save" -> [| "save"; "rebase" |]
                    | "retry-lost-record" -> Array.empty
                    | _ -> [| "rebase" |]

                Assert.That(calls.ToArray(), Is.EqualTo expected)
                checkDraft ()
            | "retry-reparented-refused" ->
                Assert.That(Result.isError outcome, Is.True)
                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(recorded.ToArray(), Is.EqualTo [| (requestId, originalPromotionId) |])

                let pending = LocalStateDb.readRebaseRecovery cfg.GraceStatusFile |> Option.get

                Assert.That(pending.Saved, Is.True)
                Assert.That(pending.PromotionId, Is.EqualTo originalPromotionId)
                Assert.That(pending.ReferenceId, Is.EqualTo requestId)
            | "retry-reparented-new-base"
            | "retry-edited"
            | "retry-missing-save" ->
                Assert.That(Result.isError outcome, Is.True)

                if scenario = "retry-reparented-new-base" then
                    let pending = LocalStateDb.readRebaseRecovery cfg.GraceStatusFile |> Option.get

                    Assert.That(pending.PromotionId, Is.EqualTo originalPromotionId)
                    Assert.That(pending.Applied, Is.False)

                if scenario = "retry-edited" then
                    let changed = beforeRetry |> Map.findKey (fun _ data -> data = bytes "later work")

                    let reason =
                        match outcome with
                        | Error message -> message
                        | _ -> failwith "Expected refusal"

                    Assert.That(reason, Does.Contain changed)
                    Assert.That(reason, Does.Contain "Rebase stopped")
                    Assert.That(reason, Does.Contain "your edit")

                Assert.That((marker () |> Option.map (fun m -> m.OperationId)), Is.EqualTo(firstMarker |> Option.map (fun m -> m.OperationId)))
                Assert.That((disk = beforeRetry), Is.True)
                Assert.That(final.RootDirectoryId, Is.EqualTo restart.RootDirectoryId)
                Assert.That(saves.Count, Is.EqualTo 1)
                Assert.That(calls.Contains "upload" || calls.Contains "rebase", Is.False)
                checkDraft ()
            | "retry-diff"
            | "retry-switch"
            | "retry-annotate"
            | "retry-timer"
            | "retry-unrelated"
            | "retry-before-commit"
            | "retry-missing-tree"
            | "retry-changed-parent"
            | "retry-nested"
            | "retry"
            | "parent-add"
            | "child-add"
            | "first-promotion-identical"
            | "first-promotion-two-unsaved"
            | "first-promotion-two-saved"
            | "clean"
            | "delete"
            | "older-parent"
            | "nested"
            | "disjoint"
            | "saved" ->
                Assert.That(outcome, Is.EqualTo(Ok(): Result<unit, string>))

                let expected =
                    if scenario = "retry-unrelated" then
                        parent.Add("draft.txt", bytes "later work")
                    elif interrupted then
                        parent.Add("draft.txt", draft)
                    elif scenario = "disjoint" || scenario = "saved" then
                        parent.Add("b.txt", working["b.txt"])
                    else
                        parent

                Assert.That((disk = expected), Is.True, "Working bytes")

                if scenario = "clean" || scenario = "nested" || firstPromotion then
                    let saved = mergedRoot.Value
                    let operations = String.Join(",", calls)

                    TestContext.Progress.WriteLine(
                        $"Tree reads {reads.Count}, calls {operations}, parent {after.DirectoryVersionId}, saved {saved.DirectoryVersionId}, hash {saved.Blake3Hash}"
                    )

                    Assert.That(saved.Blake3Hash, Is.EqualTo after.Blake3Hash)
                    Assert.That(saved.DirectoryVersionId, Is.EqualTo after.DirectoryVersionId)
                    Assert.That(final.Index.Keys, Is.EquivalentTo(tree after.DirectoryVersionId |> Seq.map (fun dv -> dv.DirectoryVersionId)))
                    Assert.That(recorded |> Seq.map snd, Is.EqualTo [| originalPromotionId |])

                    if not firstPromotion then
                        Assert.That(calls.Contains "upload", Is.False)
                elif scenario = "saved" || scenario = "disjoint" then
                    Assert.That(final.RootDirectoryId, Is.Not.EqualTo after.DirectoryVersionId)
                    Assert.That(calls.Contains "upload", Is.True)

                if scenario = "nested" || scenario = "parent-add" || scenario = "child-add" then
                    Assert.That(File.ReadAllText("new/c.txt"), Is.EqualTo "nested")
                    Assert.That(File.Exists("new/old.txt"), Is.False)

                if interrupted then
                    Assert.That(final.RootDirectoryId, Is.EqualTo retryRoot)
                    Assert.That((marker ()).IsNone, Is.True)
                    Assert.That(calls.Contains "upload", Is.False)
                    Assert.That(calls.Contains "unreferenced", Is.False)

                    if scenario = "retry-nested" || scenario = "retry-missing-tree" then
                        Assert.That(final.Index.ContainsKey(trees[retryRoot].Directories[0]), Is.True)
                        Assert.That(File.ReadAllText("new/c.txt"), Is.EqualTo "nested")

                if firstPromotion then
                    let expectedFiles =
                        working
                        |> Map.toArray
                        |> Array.map (fun (path, data) -> path, Convert.ToHexStringLower(SHA256.HashData data), ContentAddress.computeBlake3Hex data)

                    /// Count the original entries before any lookup by path can hide duplicates.
                    let checkRoot (directory: DirectoryVersion) =
                        Assert.That(directory.Directories, Is.Empty)

                        let entries =
                            directory.Files
                            |> Seq.map (fun file -> file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                            |> Seq.toArray

                        Assert.That(entries, Has.Length.EqualTo(if matchingPair then 2 else 1))
                        Assert.That(entries, Is.EquivalentTo expectedFiles)
                        Assert.That(directory.Sha256Hash, Is.EqualTo after.Sha256Hash)
                        Assert.That(directory.Blake3Hash, Is.EqualTo after.Blake3Hash)

                    Assert.That(saves.Count, Is.EqualTo(if savedPair then 1 else 2), "Only unsaved files require a local Save before the merged Save")

                    for saved in saves do
                        checkRoot saved

                    checkRoot (Option.get mergedRoot)
                    let merged = Seq.last saves
                    Assert.That(recorded |> Seq.map snd, Is.EqualTo [| originalPromotionId |])
                    let commit = reference (Services.getRootDirectoryVersion final)
                    let promoted = promoteRebasedRoot branch parentBranch final commit
                    Assert.That(promoted.BranchId, Is.EqualTo(string parentBranch.BranchId))
                    Assert.That(promoted.DirectoryVersionId, Is.EqualTo merged.DirectoryVersionId)
                    Assert.That(promoted.Sha256Hash, Is.EqualTo merged.Sha256Hash)
                    Assert.That(promoted.Blake3Hash, Is.EqualTo merged.Blake3Hash)

                    // Apply the synthetic Promotion through the same Branch projection used by the actor.
                    let promotion =
                        { ReferenceDto.Default with
                            ReferenceId = promoted.ReferenceId
                            BranchId = Guid.Parse promoted.BranchId
                            ReferenceType = ReferenceType.Promotion
                            DirectoryId = promoted.DirectoryVersionId
                            Sha256Hash = promoted.Sha256Hash
                            Blake3Hash = promoted.Blake3Hash
                        }

                    let event = BranchEventType.Promoted(promotion, promotion.DirectoryId, promotion.Sha256Hash, promotion.Blake3Hash, promoted.Message)
                    let main = BranchDto.UpdateDto { Event = event; Metadata = EventMetadata.New "promote" "writer" } parentBranch
                    Assert.That(main.LatestPromotion.DirectoryId, Is.EqualTo merged.DirectoryVersionId)
                    Assert.That(main.LatestReference.DirectoryId, Is.EqualTo merged.DirectoryVersionId)
                    checkRoot trees[main.LatestPromotion.DirectoryId]
                elif scenario = "disjoint" || interrupted then
                    Assert.That(saves.Count, Is.EqualTo 2)
                    checkDraft ()
                else
                    Assert.That(saves.Count, Is.EqualTo 1)

                Assert.That(calls[calls.Count - 1], Is.EqualTo "rebase")
                Assert.That(saves[saves.Count - 1].DirectoryVersionId, Is.EqualTo final.RootDirectoryId)
                let differences = (Services.scanForDifferences final).Result

                if scenario = "retry-unrelated" then
                    Assert.That(differences |> Seq.map (fun d -> string d.RelativePath), Does.Contain "draft.txt")
                else
                    Assert.That(differences, Is.Empty)

                Assert.That(Services.wasLastScanForDifferencesSuccessful (), Is.True)

                if scenario = "clean" then
                    // A later Save and Promotion advance local status without another Working Directory Update.
                    // The next parent Promotion returns to the exact root applied by the first Rebase.
                    File.WriteAllText("a.txt", "later")
                    let later = createRoot cfg (originalFiles.Add("a.txt", bytes "later"))
                    trees[later.DirectoryVersionId] <- later.ToDirectoryVersion

                    let advanced =
                        Branch.selectedReferenceTargetStatus final [ later ]
                        |> Result.defaultWith failwith

                    (Services.writeGraceStatusFile advanced).GetAwaiter().GetResult()
                    let advancedBranch = { branch with LatestReference = reference later; BasedOn = reference later }
                    let returning = { parentBranch with LatestPromotion = reference after }
                    let again = Branch.rebaseWith capture read download saveMerged record (Guid.NewGuid()) advancedBranch returning advanced "return"
                    again.Result |> Result.defaultWith failwith
                    Assert.That(File.ReadAllText("a.txt"), Is.EqualTo "parent")
                    Assert.That(readStatusRoot (), Is.EqualTo after.DirectoryVersionId)
                    Assert.That(saves.Count, Is.EqualTo 2)
                    Assert.That(recorded |> Seq.map snd, Is.EqualTo [| originalPromotionId; returning.LatestPromotion.ReferenceId |])
            | _ ->
                let error =
                    match outcome with
                    | Error e -> e
                    | Ok() -> failwith "Rebase should have stopped"

                if scenario <> "record-error" then
                    Assert.That(calls.Contains "rebase", Is.False)

                match scenario with
                | "vanished-edit" ->
                    Assert.That(error, Does.Contain "a.txt")
                    // Rebase caches the parent edit before scanning local files. No upload, Save or Rebase may follow.
                    Assert.That(calls.ToArray(), Is.EqualTo [| "download" |])
                    Assert.That(saves, Is.Empty)
                    Assert.That((disk = working.Remove "a.txt"), Is.True)
                    Assert.That(final.RootDirectoryId, Is.EqualTo initial.RootDirectoryId)
                | "late-edit" ->
                    Assert.That(File.ReadAllText("a.txt"), Is.EqualTo "late edit")

                    Assert.That((LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsNone, Is.True, "A refused update must not block a later Rebase")
                | "record-error" -> Assert.That(error, Does.Contain "record failed")
                | "merged-save-error" -> Assert.That(error, Does.Contain "save failed")
                | _ ->
                    Assert.That((disk = working), Is.True, "Working bytes must survive")
                    Assert.That(final.RootDirectoryId, Is.EqualTo initial.RootDirectoryId)

                    match scenario with
                    | "save-disabled" -> Assert.That(calls, Is.Empty)
                    | "save-error" -> Assert.That(error, Does.Contain "save failed")
                    | "upload-error" -> Assert.That(error, Does.Contain "upload failed")
                    | "partial-tree" -> Assert.That(saves, Is.Empty)
                    | "download-error" ->
                        Assert.That(error, Does.Contain "a.txt")
                        Assert.That(saves, Is.Empty)
                    | _ ->
                        Assert.That(error, Does.Contain("conflict").IgnoreCase)
                        Assert.That(error, Does.Contain(if scenario = "conflict" then "b.txt" else "a.txt"))

                        if working <> child then
                            checkDraft ()
        finally
            Services.parseResult <- previous
            Environment.CurrentDirectory <- original
            resetConfiguration ()
            SqliteConnection.ClearAllPools()

            if Directory.Exists root then
                Directory.Delete(root, true)
