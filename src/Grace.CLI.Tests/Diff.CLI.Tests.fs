namespace Grace.CLI.Tests

open DiffPlex.DiffBuilder.Model
open Grace.CLI
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Diff
open Grace.Shared.Parameters.Storage
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Diff
open Grace.Types.Reference
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Runs the registered `grace diff blake3` command through the real SDK against one saved loopback response.
[<NonParallelizable>]
type DiffCommandTests() =

    /// Drain the SDK's HTTP/1.1 request before closing the connection, even when the last chunk arrives separately.
    let readRequest (stream: Stream) =
        task {
            // Latin-1 maps each byte to one character, so HTTP byte counts also work for UTF-8 JSON.
            use reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks = false, leaveOpen = true)

            /// EOF before a complete request must not trigger a successful response.
            let readLine () =
                task {
                    let! line = reader.ReadLineAsync()

                    if isNull line then
                        raise (EndOfStreamException())

                    return line
                }

            /// Consume exactly the declared number of bytes, including any already buffered with the headers.
            let readBytes count =
                task {
                    let! read = reader.ReadBlockAsync(Array.zeroCreate<char> count, 0, count)

                    if read <> count then
                        raise (EndOfStreamException())
                }

            let mutable chunked = false
            let mutable length = 0
            let! firstLine = readLine ()
            let mutable line = firstLine

            while line <> "" do
                if line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) then
                    chunked <- line.Contains("chunked", StringComparison.OrdinalIgnoreCase)
                elif line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                    length <- int (line.Substring("Content-Length:".Length))

                let! next = readLine ()
                line <- next

            if chunked then
                let mutable more = true

                while more do
                    let! size = readLine ()
                    let count = Convert.ToInt32(size, 16)
                    more <- count <> 0

                    if more then
                        do! readBytes count
                        let! ending = readLine ()

                        if ending <> "" then
                            failwith "Expected a CRLF after the SDK request chunk."

                // The empty line after any trailers completes the zero-length chunk.
                let mutable trailers = true

                while trailers do
                    let! trailer = readLine ()
                    trailers <- trailer <> ""
            else
                do! readBytes length
        }

    /// Answers one request with the diff, and returns the exit code and everything the command printed.
    let runDiff (diff: DiffDto) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()

        let server =
            task {
                use! client = listener.AcceptTcpClientAsync()
                use stream = client.GetStream()
                do! readRequest stream

                let content = Encoding.UTF8.GetBytes(serialize (GraceReturnValue.Create diff "diff-command-test"))

                let head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"

                do! stream.WriteAsync(ReadOnlyMemory(Array.append (Encoding.ASCII.GetBytes head) content))
            }

        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let savedServer = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri
        let savedToken = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceToken
        let savedOut = Console.Out
        let savedConsole = AnsiConsole.Console
        use output = new StringWriter()

        try
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, $"http://127.0.0.1:{port}")

            Environment.SetEnvironmentVariable(
                Constants.EnvironmentVariables.GraceToken,
                Grace.Types.PersonalAccessToken.formatToken "diff" (Guid.NewGuid()) (Array.zeroCreate 32)
            )

            Console.SetOut output
            // Without the default enrichers, Spectre does not turn colour back on when it detects GitHub Actions.
            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings

            let exitCode =
                GraceCommand.fullRootCommand.Value
                    .Parse(
                        [|
                            "diff"
                            "blake3"
                            "--owner-id"
                            string (Guid.NewGuid())
                            "--organization-id"
                            string (Guid.NewGuid())
                            "--repository-id"
                            string (Guid.NewGuid())
                            "--blake3-hash-1"
                            String.replicate 64 "a"
                            "--blake3-hash-2"
                            String.replicate 64 "b"
                        |]
                    )
                    .Invoke()

            Assert.That(server.Wait(TimeSpan.FromSeconds 10.0), Is.True)
            exitCode, output.ToString()
        finally
            Console.SetOut savedOut
            AnsiConsole.Console <- savedConsole
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, savedServer)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, savedToken)

    /// Builds a diff of one changed text file from its path and inline lines.
    let oneFile (path: string) (lines: DiffPiece[]) =
        let now = getCurrentInstant ()
        let hash = Sha256Hash(String.replicate 64 "c")

        { DiffDto.Default with
            HasDifferences = true
            Differences =
                List
                    [
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File path
                    ]
            FileDiffs =
                List
                    [
                        FileDiff.Create path hash now hash now false (List [ lines ]) (List()) (List())
                    ]
        }

    /// Compare fresh text through the shared diff builder and the registered command's loopback response.
    [<TestCase(2); TestCase(3)>]
    member _.DiffPrintsContextAndSectionBreaks(firstEdit: int) =
        /// Leave the last line unterminated and exactly two unchanged lines between edits 12 and 15.
        let version edited =
            let lines =
                [ 1..15 ]
                |> List.map (fun n ->
                    if edited && List.contains n [ firstEdit; 10; 12; 15 ] then
                        $"edited {n}"
                    else
                        $"line {n}")

            new MemoryStream(Encoding.UTF8.GetBytes(String.concat "\n" lines))

        let sections = (Grace.Shared.Diff.diffTwoFiles (version false) (version true)).GetAwaiter().GetResult()

        let diff = oneFile "context.txt" [||]
        let file = diff.FileDiffs[0]
        diff.FileDiffs[0] <- { file with InlineDiff = sections.InlineDiff }
        let exitCode, output = runDiff diff
        Assert.That(exitCode, Is.Zero, output)

        // Keep the change marker and text, ignoring the line number column.
        let rows =
            output.ReplaceLineEndings("\n").Split('\n')
            |> Array.choose (fun row ->
                if row = "-------" then
                    Some row
                elif
                    row.Length >= 9
                    && (row.Substring(9).StartsWith("line ") || row.Substring(9).StartsWith("edited "))
                then
                    Some(string row[0] + row.Substring(9))
                else
                    None)
            |> Array.toList

        let expected =
            [
                " line 1"
                if firstEdit = 3 then
                    " line 2"
                $"-line {firstEdit}"
                $"+edited {firstEdit}"
                $" line {firstEdit + 1}"
                $" line {firstEdit + 2}"
                "-------"
                " line 8"
                " line 9"
                "-line 10"
                "+edited 10"
                " line 11"
                "-line 12"
                "+edited 12"
                " line 13"
                " line 14"
                "-------"
                " line 13"
                " line 14"
                "-line 15"
                "+edited 15"
            ]

        Assert.That(rows, Is.EqualTo(expected), output)

    /// A BLAKE3 failure prints brackets and percent signs as typed, and keeps each output mode's existing text and exit code.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    [<TestCase("Json")>]
    member _.``BLAKE3 errors print brackets and percent signs as typed``(mode: string) =
        let command = System.CommandLine.Command("blake3")
        command.Options.Add(Common.Options.output)
        let parseResult = command.Parse([| "--output"; mode |])
        let error = GraceError.Create "Cannot read app/[id]/my%20file.tsx [red]draft[/] [[copy]]." "diff-error-test"
        let savedOut = Console.Out
        let savedConsole = AnsiConsole.Console
        use output = new StringWriter()

        try
            Console.SetOut output

            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings
            AnsiConsole.Console.Profile.Width <- 512
            let exitCode = Command.Diff.renderBlake3Error parseResult error
            let text = output.ToString()

            match mode with
            | "Json" ->
                Assert.That(exitCode, Is.EqualTo -1)
                Assert.That(text.TrimEnd(), Is.EqualTo(serialize error))
            | "Silent" ->
                Assert.That(exitCode, Is.EqualTo 1)
                Assert.That(text, Is.Empty)
            | "Minimal" ->
                Assert.That(exitCode, Is.EqualTo 1)
                Assert.That(text.TrimEnd(), Is.EqualTo error.Error)
            | _ ->
                Assert.That(exitCode, Is.EqualTo 1)
                Assert.That(text, Does.Contain $"Failed to get diff by BLAKE3 hash. {error.Error}")
                Assert.That(text.Contains error.CorrelationId, Is.EqualTo((mode = "Verbose")))
        finally
            AnsiConsole.Console <- savedConsole
            Console.SetOut savedOut

    /// Other people write the files in a diff, so nothing in their text or paths may reach the terminal as a command.
    [<Test>]
    member _.``control characters in a file and its path are printed as visible text``() =
        let diff =
            oneFile
                "src/\u001b[2Jname.fs"
                [|
                    DiffPiece("one\u001b]0;title\u0007two\u009b2Jthree\u007f\rfour\tfive", ChangeType.Inserted, Nullable 7)
                |]

        let exitCode, output = runDiff diff
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain "+     7: one^[]0;title^Gtwo<U+009B>2Jthree^?^Mfour\tfive")
        Assert.That(output, Does.Contain "Change src/^[[2Jname.fs")

        let controls =
            output
            |> Seq.filter (fun character -> Char.IsControl character && not ("\r\n\t".Contains character))

        Assert.That(controls, Is.Empty)

    /// Square brackets are ordinary characters in both source text and file names such as `[id].tsx`.
    [<Test>]
    member _.``square brackets in a path and in file text are printed as they are``() =
        let diff =
            oneFile
                "src/pages/[id].tsx"
                [|
                    DiffPiece("let a = b[0] // [red]not a style[/]", ChangeType.Deleted, Nullable())
                |]

        let exitCode, output = runDiff diff
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain "Change src/pages/[id].tsx")
        Assert.That(output, Does.Contain "-        let a = b[0] // [red]not a style[/]")

    /// A saved or piped diff keeps every character of a line that is wider than the console.
    [<Test>]
    member _.``a line wider than the console is printed whole``() =
        let text = String.replicate 60 "word   "

        let exitCode, output = runDiff (oneFile "src/a.fs" [| DiffPiece(text, ChangeType.Unchanged, Nullable 123) |])

        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain $"    123: {text}{Environment.NewLine}")

/// Checks what `grace diff` does when a changed file can't be read while its new DirectoryVersions are built. Everything around
/// that step is made up, so no command, server, or repository is used.
type DiffFileReadFailureTests() =

    /// Builds made-up DirectoryVersions, then runs a made-up upload. Returns the result and whether the upload ran.
    let buildThenUpload (readError: string option) =
        let fileErrors = ConcurrentQueue<string>()
        let mutable uploaded = false

        /// Stands in for the step that reads each changed file again.
        let build () =
            readError |> Option.iter fileErrors.Enqueue
            Task.FromResult "new DirectoryVersions"

        let result =
            try
                let built = (Grace.CLI.Command.Diff.buildDirectoryVersions fileErrors build).GetAwaiter().GetResult()

                uploaded <- true
                Ok built
            with :? InvalidOperationException as ex ->
                Error ex.Message

        result, uploaded

    /// A read that fails here must stop the diff, or the Save would leave the file out.
    [<Test>]
    member _.``a read failure while building DirectoryVersions stops before the upload``() =
        let result, uploaded = buildThenUpload (Some "Could not read tracked.txt.")
        Assert.That(uploaded, Is.False)

        match result with
        | Error message -> Assert.That(message, Does.Contain "Could not read tracked.txt.")
        | Ok built -> Assert.Fail $"Continued with {built}."

    /// A build step that raises its read error must still be reported in the diff's own words.
    [<Test>]
    member _.``a build that raises a read error reports that the diff stopped``() =
        let fileErrors = ConcurrentQueue<string>()
        use _collect = Grace.CLI.Services.collectFileErrors fileErrors

        let failure =
            Assert.Throws<InvalidOperationException>(fun () ->
                (Grace.CLI.Command.Diff.buildDirectoryVersions fileErrors (fun () ->
                    Task.FromException<string>(System.IO.IOException "Error reading tracked.txt.")))
                    .GetAwaiter()
                    .GetResult()
                |> ignore)

        Assert.That(failure.Message, Is.EqualTo "The working directory could not be compared. Error reading tracked.txt.")

    /// Normal and Verbose output gather no errors, so they always continue.
    [<Test>]
    member _.``building DirectoryVersions without gathered errors continues to the upload``() =
        let result, uploaded = buildThenUpload None
        Assert.That(uploaded, Is.True)
        Assert.That((result = Ok "new DirectoryVersions"), Is.True)

/// Runs the `grace diff` commands that compare with a Reference, in this process, against made-up server responses.
[<NonParallelizable>]
type DiffWithReferenceCommandTests() =

    /// The DirectoryVersion of the Reference that the made-up server returns.
    let referenceDirectoryId = Guid.NewGuid()

    /// The diff that the made-up server returns.
    let expectedDiff =
        { DiffDto.Default with
            HasDifferences = true
            Differences =
                List
                    [
                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File "from-server.txt"
                    ]
        }

    /// Runs a command in this process and returns its exit code, stdout, and stderr.
    let run (args: string array) =
        let savedOut = Console.Out
        let savedError = Console.Error
        let savedConsole = AnsiConsole.Console
        use output = new StringWriter()
        use error = new StringWriter()

        try
            Console.SetOut output
            Console.SetError error
            // Without the default enrichers, Spectre does not turn colour back on when it detects GitHub Actions.
            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings
            let exitCode = TestUserDirectory.runMain args
            exitCode, output.ToString(), error.ToString()
        finally
            Console.SetOut savedOut
            Console.SetError savedError
            AnsiConsole.Console <- savedConsole

    /// Gives `action` a temporary working directory whose one file is already in local status, and the requests the
    /// server received. `respond` can replace the status code and body for a route.
    let withRequestHandler (respond: string -> string -> (int * string) option) (action: string -> ConcurrentQueue<string * string> -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-diff-reference-tests-{Guid.NewGuid():N}")
        let repositoryId = Guid.NewGuid()
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
        let configurationPath = Path.Combine(graceDirectory, Constants.GraceConfigFileName)
        let savedDirectory = Environment.CurrentDirectory
        let savedServer = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri
        let savedToken = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceToken
        let requests = ConcurrentQueue<string * string>()
        Directory.CreateDirectory graceDirectory |> ignore
        File.WriteAllText(configurationPath, "{}")
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "tracked content")

        use port = new TcpListener(IPAddress.Loopback, 0)
        port.Start()
        let uri = $"http://127.0.0.1:{(port.LocalEndpoint :?> IPEndPoint).Port}"
        port.Stop()
        use listener = new HttpListener()
        listener.Prefixes.Add(uri + "/")
        listener.Start()
        use stop = new CancellationTokenSource()

        /// Builds the successful answer to one request.
        let success (route: string) (body: string) =
            let reference = { ReferenceDto.Default with ReferenceId = Guid.NewGuid(); DirectoryId = referenceDirectoryId }

            match route.ToLowerInvariant() with
            | "/libraries/catalog/get" ->
                let catalog = Grace.Types.Library.LibraryCatalogDto.CreateInitial(repositoryId, NodaTime.Instant.MinValue, "loopback")
                200, serialize (GraceReturnValue.Create { catalog with Libraries = [| "library" |] } "server")
            | "/branch/getsaves"
            | "/branch/getcommits"
            | "/branch/getcheckpoints" -> 200, serialize (GraceReturnValue.Create [| reference |] "server")
            | "/branch/gettags" ->
                let tag = { reference with ReferenceType = Tag; ReferenceText = "v1" }
                200, serialize (GraceReturnValue.Create [| tag |] "server")
            | "/branch/get" -> 200, serialize (GraceReturnValue.Create { BranchDto.Default with BasedOn = reference } "server")
            | "/diff/getdiff" -> 200, serialize (GraceReturnValue.Create expectedDiff "server")
            | "/storage/getuploadmetadataforfiles" ->
                let uploads =
                    (deserialize<GetUploadMetadataForFilesParameters> body).FileVersions
                    |> Seq.map (fun file ->
                        {
                            RelativePath = file.RelativePath
                            BlobUriWithSasToken = Uri($"{uri}/blobs/{file.RelativePath}")
                            Sha256Hash = file.Sha256Hash
                            Blake3Hash = file.Blake3Hash
                            ContentReference = file.ContentReference
                        }
                        : UploadMetadata)

                200, serialize (GraceReturnValue.Create (List<UploadMetadata> uploads) "server")
            | "/directory/getdirectoryversionsrecursive" ->
                200, serialize (GraceReturnValue.Create Array.empty<Grace.Types.DirectoryVersion.DirectoryVersionDto> "server")
            | blob when blob.StartsWith("/blobs/", StringComparison.Ordinal) -> 201, String.Empty
            | _ -> 200, serialize (GraceReturnValue.Create "Saved." "server")

        let server =
            task {
                try
                    while not stop.IsCancellationRequested do
                        let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                        use response = context.Response
                        response.KeepAlive <- false
                        use reader = new StreamReader(context.Request.InputStream)
                        let! body = reader.ReadToEndAsync()
                        let route = context.Request.Url.AbsolutePath
                        requests.Enqueue(route.ToLowerInvariant(), body)

                        let status, answer =
                            respond (route.ToLowerInvariant()) body
                            |> Option.defaultWith (fun () -> success route body)

                        response.StatusCode <- status
                        response.ContentType <- "application/json"

                        if status = 201 then
                            response.Headers["ETag"] <- "\"server\""
                            response.Headers["Last-Modified"] <- "Tue, 01 Jan 2030 00:00:00 GMT"

                        let bytes = Encoding.UTF8.GetBytes answer
                        response.ContentLength64 <- int64 bytes.Length
                        do! response.OutputStream.WriteAsync(bytes, 0, bytes.Length)
                with :? OperationCanceledException when stop.IsCancellationRequested ->
                    ()
            }

        try
            Environment.CurrentDirectory <- root
            resetConfiguration ()
            let configuration = Current()
            configuration.OwnerId <- Guid.NewGuid()
            configuration.OrganizationId <- Guid.NewGuid()
            configuration.RepositoryId <- repositoryId
            configuration.BranchId <- Guid.NewGuid()
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            configuration.ServerUri <- uri
            saveConfigFile configurationPath configuration
            resetConfiguration ()
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, uri)

            Environment.SetEnvironmentVariable(
                Constants.EnvironmentVariables.GraceToken,
                Grace.Types.PersonalAccessToken.formatToken "diff" (Guid.NewGuid()) (Array.zeroCreate 32)
            )

            // A test may refuse every upload. Build local status before exercising Diff.
            MaintenanceCliTests.createIndex ()
            action root requests
        finally
            stop.Cancel()
            server.GetAwaiter().GetResult()
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, savedServer)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, savedToken)
            Environment.CurrentDirectory <- savedDirectory
            resetConfiguration ()
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
            Directory.Delete(root, true)

    /// Most tests only need the route to choose a reply.
    let withServer respond action = withRequestHandler (fun route _ -> respond route) action

    /// Runs one diff command with JSON output.
    let runJson (verb: string) = run [| "diff"; verb; "--output"; "Json" |]

    /// Checks that a command failed, and that stdout is one GraceError document whose text contains `expected`.
    let assertJsonError (expected: string) (exitCode: int, output: string, error: string) =
        Assert.That(exitCode, Is.EqualTo -1, output)
        // Parsing the whole of stdout fails if anything but one JSON document was printed.
        use document = JsonDocument.Parse output

        Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain expected)

        Assert.That(error, Is.Empty)

    /// Lists the routes that the server received.
    let routes (requests: ConcurrentQueue<string * string>) = requests |> Seq.map fst |> Seq.toArray

    /// Check what the CLI prints and what the loopback server receives for the same clean root.
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    member _.``positive selector display through the CLI``(mode: string) =
        let firstHash = String.replicate 64 "a"
        let secondHash = String.replicate 64 "b"
        let secondId = Guid.NewGuid()

        /// Reply with the same fabricated change for both hash algorithms.
        let respond route =
            if route = "/diff/getdiffbysha256hash" || route = "/diff/getdiffbyblake3hash" then
                Some(200, serialize (GraceReturnValue.Create expectedDiff "server"))
            else
                None

        withServer respond (fun _ requests ->
            let root = (Services.readGraceStatusFile ()).GetAwaiter().GetResult()
            Assert.That(root.RootDirectoryId, Is.Not.EqualTo Guid.Empty)
            Assert.That(root.RootDirectorySha256Hash, Is.Not.Empty)

            /// Require exactly one comparison even when no text is expected.
            let compare (arguments: string array) (route: string) =
                requests.Clear()
                let exitCode, output, error = run (Array.concat [ [| "diff" |]; arguments; [| "--output"; mode |] ])
                Assert.That(exitCode, Is.Zero, output + error)
                Assert.That(error, Is.Empty)

                if mode = "Silent" then
                    Assert.That(output, Is.Empty)
                else
                    Assert.That(output.Trim().ReplaceLineEndings("\n"), Is.EqualTo "Differences found.\nChange from-server.txt")

                let actual, body =
                    requests
                    |> Seq.filter (fun (path, _) -> path.StartsWith("/diff/"))
                    |> Seq.exactlyOne

                Assert.That(actual, Is.EqualTo route)
                body

            let oneId = [| "directoryid"; "--directory-version-id-1"; string referenceDirectoryId |]
            let twoIds = Array.append oneId [| "--directory-version-id-2"; string secondId |]
            let tag = [| "tag"; "--tag"; "v1" |]

            for arguments, expected in [ tag, root.RootDirectoryId; oneId, root.RootDirectoryId; twoIds, secondId ] do
                let request = compare arguments "/diff/getdiff" |> deserialize<GetDiffParameters>
                Assert.That(request.DirectoryVersionId1, Is.EqualTo referenceDirectoryId)
                Assert.That(request.DirectoryVersionId2, Is.EqualTo expected)

            let oneHash = [| "sha"; "--sha256-hash-1"; firstHash |]
            let twoHashes = Array.append oneHash [| "--sha256-hash-2"; secondHash |]

            for arguments, expected in [ oneHash, root.RootDirectorySha256Hash; twoHashes, secondHash ] do
                let request =
                    compare arguments "/diff/getdiffbysha256hash"
                    |> deserialize<GetDiffBySha256HashParameters>

                Assert.That(request.Sha256Hash1, Is.EqualTo firstHash)
                Assert.That(request.Sha256Hash2, Is.EqualTo expected)

            let hashes = [| "blake3"; "--blake3-hash-1"; firstHash; "--blake3-hash-2"; secondHash |]

            let request =
                compare hashes "/diff/getdiffbyblake3hash"
                |> deserialize<GetDiffByBlake3HashParameters>

            Assert.That(request.Blake3Hash1, Is.EqualTo firstHash)
            Assert.That(request.Blake3Hash2, Is.EqualTo secondHash))

    /// With Watch stopped, editing only Library content must not stage it for a Reference diff.
    [<Test>]
    member _.``diff skips changed Library content without Watch``() =
        withServer (fun _ -> None) (fun root requests ->
            requests.Clear()

            Directory.CreateDirectory(Path.Combine(root, "library")) |> ignore

            File.WriteAllText(Path.Combine(root, "library", "private.txt"), "Library edit")

            let exitCode, output, error = run [| "diff"; "save"; "--output"; "Json" |]

            Assert.That(exitCode, Is.Zero, output + error)
            Assert.That(routes requests, Does.Contain "/diff/getdiff")

            Assert.That(requests |> Seq.exists (fun (_, body) -> body.Contains("private.txt")), Is.False))

    /// Every command that compares with a Reference prints the server's diff between that Reference and the working directory.
    [<TestCase("save")>]
    [<TestCase("checkpoint")>]
    [<TestCase("commit")>]
    [<TestCase("tag")>]
    [<TestCase("promotion")>]
    member _.``JSON output is the diff from the server``(verb: string) =
        withServer (fun _ -> None) (fun _ requests ->
            let arguments =
                [|
                    "diff"
                    verb
                    if verb = "tag" then
                        "--tag"
                        "v1"
                    "--output"
                    "Json"
                |]

            let exitCode, output, error = run arguments
            Assert.That(exitCode, Is.Zero, output + error)
            use document = JsonDocument.Parse output

            let returned =
                document.RootElement.GetProperty("ReturnValue").GetRawText()
                |> deserialize<DiffDto>

            Assert.That(returned.HasDifferences, Is.True)
            Assert.That(string returned.Differences[0].RelativePath, Is.EqualTo "from-server.txt")
            Assert.That(error, Is.Empty)

            let request =
                requests
                |> Seq.find (fun (route, _) -> route = "/diff/getdiff")
                |> snd
                |> deserialize<GetDiffParameters>

            Assert.That(request.DirectoryVersionId1, Is.EqualTo referenceDirectoryId)
            Assert.That(request.DirectoryVersionId2, Is.Not.EqualTo Guid.Empty))

    /// A rejected request is the command's JSON error.
    [<TestCase("save", "/branch/getsaves")>]
    [<TestCase("promotion", "/branch/get")>]
    [<TestCase("commit", "/diff/getdiff")>]
    member _.``JSON output reports a rejected request``(verb: string, refusedRoute: string) =
        withServer
            (fun route ->
                if route = refusedRoute then
                    Some(400, serialize (GraceError.Create "Refused by the server." "server"))
                else
                    None)
            (fun _ requests ->
                runJson verb |> assertJsonError "Refused by the server."

                if refusedRoute <> "/diff/getdiff" then
                    Assert.That(routes requests, Does.Not.Contain "/diff/getdiff"))

    /// Normal output prints the server's refusal as typed, with single brackets and percent signs, at each step that can be refused.
    [<TestCase("promotion", "/branch/get")>]
    [<TestCase("commit", "/branch/getcommits")>]
    [<TestCase("commit", "/diff/getdiff")>]
    member _.``Normal output prints a rejected request as typed``(verb: string, refusedRoute: string) =
        // The console wraps at spaces, so the expected text has none.
        let path = "app/[id]/my%20file.tsx"

        withServer
            (fun route ->
                if route = refusedRoute then
                    Some(400, serialize (GraceError.Create $"Cannot read {path}" "server"))
                else
                    None)
            (fun _ requests ->
                let exitCode, output, error = run [| "diff"; verb; "--output"; "Normal" |]
                Assert.That(exitCode, Is.EqualTo 1, output + error)
                Assert.That(routes requests, Does.Contain refusedRoute)
                Assert.That(output, Does.Contain path)
                Assert.That(output, Does.Not.Contain "[[id]]"))

    /// A Branch without a Reference of the requested type has nothing to compare with.
    [<Test>]
    member _.``JSON output reports that no Reference was found``() =
        withServer
            (fun route ->
                if route = "/branch/getcommits" then
                    Some(200, serialize (GraceReturnValue.Create Array.empty<ReferenceDto> "server"))
                else
                    None)
            (fun _ requests ->
                runJson "commit" |> assertJsonError "No matching references were found."

                Assert.That(routes requests, Does.Not.Contain "/diff/getdiff"))

    /// A changed file is uploaded and saved first, as in Normal output, and nothing but the result is printed.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``JSON output with a changed file saves it before comparing``(saveSucceeds: bool) =
        withServer
            (fun route ->
                if route = "/branch/save" && not saveSucceeds then
                    Some(400, serialize (GraceError.Create "Save refused." "server"))
                else
                    None)
            (fun root requests ->
                File.WriteAllText(Path.Combine(root, "tracked.txt"), "changed content")
                let exitCode, output, error = runJson "commit"
                Assert.That(routes requests, Does.Contain "/branch/save", output)

                if saveSucceeds then
                    Assert.That(exitCode, Is.Zero, output)
                    use document = JsonDocument.Parse output

                    Assert.That(document.RootElement.GetProperty("ReturnValue").GetProperty("HasDifferences").GetBoolean(), Is.True)
                else
                    assertJsonError "Save refused." (exitCode, output, error)
                    Assert.That(routes requests, Does.Not.Contain "/diff/getdiff"))

    /// A changed file that object storage refuses is named in the error, and no Save or diff leaves it out.
    [<Test>]
    member _.``JSON output names a changed file that cannot be uploaded``() =
        withServer
            (fun route ->
                if route.StartsWith("/blobs/", StringComparison.Ordinal) then
                    Some(403, "refused")
                else
                    None)
            (fun root requests ->
                File.WriteAllText(Path.Combine(root, "tracked.txt"), "changed content")
                runJson "commit" |> assertJsonError "tracked.txt"
                Assert.That(routes requests, Does.Not.Contain "/branch/save")
                Assert.That(routes requests, Does.Not.Contain "/diff/getdiff"))

    /// With Watch stopped, the first comparison shows the edit and the next one uses the new Save.
    [<Test>]
    member _.``diff save displays a tracked edit once and leaves clean files alone``() =
        let mutable latestRoot = Guid.Empty

        /// Remember each successful Save and compare the roots the CLI actually requested.
        let respond route body =
            match route with
            | "/branch/getsaves" ->
                let reference = { ReferenceDto.Default with ReferenceType = Save; DirectoryId = latestRoot }
                Some(200, serialize (GraceReturnValue.Create [| reference |] "server"))
            | "/branch/save" ->
                latestRoot <- (deserialize<Grace.Shared.Parameters.Branch.CreateReferenceParameters> body).DirectoryVersionId
                None
            | "/diff/getdiff" ->
                let request = deserialize<GetDiffParameters> body

                let diff =
                    if request.DirectoryVersionId1 = request.DirectoryVersionId2 then
                        DiffDto.Default
                    else
                        { DiffDto.Default with
                            HasDifferences = true
                            Differences =
                                List
                                    [
                                        FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File "tracked.txt"
                                    ]
                        }

                Some(200, serialize (GraceReturnValue.Create diff "server"))
            | _ -> None

        withRequestHandler respond (fun root requests ->
            let original = (Services.readGraceStatusFile ()).GetAwaiter().GetResult().RootDirectoryId
            Assert.That(original, Is.Not.EqualTo Guid.Empty)
            latestRoot <- original

            /// Check the displayed result, the exact pair of roots and the number of new Saves for this invocation.
            let compareFiles (expectedRoot: Guid) (expectedSaves: int) (expectedText: string) =
                requests.Clear()
                let code, output, error = run [| "diff"; "save" |]
                Assert.That(code, Is.Zero, output + error)
                Assert.That(output, Does.Contain expectedText)
                let saves = routes requests |> Array.filter ((=) "/branch/save")
                Assert.That(saves.Length, Is.EqualTo expectedSaves)

                let request =
                    requests
                    |> Seq.filter (fun (route, _) -> route = "/diff/getdiff")
                    |> Seq.exactlyOne
                    |> snd
                    |> deserialize<GetDiffParameters>

                Assert.That(request.DirectoryVersionId1, Is.EqualTo expectedRoot)
                Assert.That(request.DirectoryVersionId2, Is.EqualTo latestRoot)

            compareFiles original 0 "No differences found."
            File.WriteAllText(Path.Combine(root, "tracked.txt"), "edited tracked content")
            compareFiles original 1 "Change tracked.txt"
            Assert.That(latestRoot, Is.Not.EqualTo original)
            Assert.That(latestRoot, Is.Not.EqualTo Guid.Empty)
            compareFiles latestRoot 0 "No differences found.")

    /// Normal output still prints the diff as text.
    [<Test>]
    member _.``Normal output prints the diff as text``() =
        withServer (fun _ -> None) (fun _ _ ->
            let exitCode, output, _ = run [| "diff"; "save" |]
            Assert.That(exitCode, Is.Zero, output)
            Assert.That(output, Does.Contain "Change from-server.txt")
            Assert.That(output, Does.Not.Contain "ReturnValue"))
