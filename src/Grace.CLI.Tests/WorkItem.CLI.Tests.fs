namespace Grace.CLI.Tests

open FsCheck.NUnit
open FsUnit
open Grace.CLI
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open NUnit.Framework

/// Groups work item command coverage for the CLI test project.
[<NonParallelizable>]
module WorkItemCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()

    /// Runs the supplied action with ids applied.
    let private withIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
            |]

    /// Runs the supplied action with ids and silent applied.
    let private withIdsAndSilent (args: string array) =
        args
        |> Array.append [| "--output"; "Silent" |]
        |> withIds

    /// Uses the configured loopback listener and a synthetic PAT so OIDC discovery cannot consume the expected request.
    let private withTemporaryGraceConfiguration (serverUri: string) (action: string -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-description-tests-{Guid.NewGuid():N}")
        let graceDirectory = Path.Combine(root, ".grace")
        let originalDirectory = Environment.CurrentDirectory
        let serverVariable = Grace.Shared.Constants.EnvironmentVariables.GraceServerUri
        let originalServerUri = Environment.GetEnvironmentVariable(serverVariable)
        let tokenVariable = Grace.Shared.Constants.EnvironmentVariables.GraceToken
        let originalToken = Environment.GetEnvironmentVariable(tokenVariable)
        let token = Grace.Types.PersonalAccessToken.formatToken "workitem" (Guid.NewGuid()) (Array.zeroCreate 32)

        Directory.CreateDirectory(graceDirectory)
        |> ignore

        let configuration = GraceConfiguration()
        configuration.OwnerId <- ownerId
        configuration.OrganizationId <- organizationId
        configuration.RepositoryId <- repositoryId
        configuration.ServerUri <- serverUri
        File.WriteAllText(Path.Combine(graceDirectory, "graceconfig.json"), serialize configuration)

        try
            Environment.SetEnvironmentVariable(serverVariable, null)
            Environment.SetEnvironmentVariable(tokenVariable, token)
            Environment.CurrentDirectory <- root
            resetConfiguration ()
            action root
        finally
            Environment.SetEnvironmentVariable(tokenVariable, originalToken)
            Environment.SetEnvironmentVariable(serverVariable, originalServerUri)
            Environment.CurrentDirectory <- originalDirectory
            resetConfiguration ()

            if Directory.Exists(root) then Directory.Delete(root, true)

    /// Captures standard output while leaving the caller responsible for any process-wide input setup.
    let private captureStandardOutput (action: unit -> unit) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            action ()
            writer.ToString()
        finally
            Console.SetOut(originalOut)

    /// Finds the next CRLF boundary in a raw HTTP request buffer.
    let private findCrLf (bytes: byte array) (startIndex: int) =
        let mutable index = startIndex

        while index + 1 < bytes.Length
              && (bytes[index] <> 13uy || bytes[index + 1] <> 10uy) do
            index <- index + 1

        if index + 1 < bytes.Length then index else -1

    /// Decodes the byte chunks sent by HttpClient when a request body uses HTTP chunked transfer encoding.
    let private readChunkedRequestBody (bytes: byte array) (startIndex: int) =
        use body = new MemoryStream()
        let mutable index = startIndex
        let mutable chunkLength = -1

        while chunkLength <> 0 do
            let chunkHeaderEnd = findCrLf bytes index

            if chunkHeaderEnd < 0 then
                invalidOp "Loopback description-set request ended before a chunk header completed."

            let chunkHeader = Encoding.ASCII.GetString(bytes, index, chunkHeaderEnd - index)
            chunkLength <- Convert.ToInt32(chunkHeader, 16)
            index <- chunkHeaderEnd + 2

            if chunkLength > 0 then
                if index + chunkLength + 2 > bytes.Length then
                    invalidOp "Loopback description-set request ended before a declared chunk completed."

                body.Write(bytes, index, chunkLength)
                index <- index + chunkLength + 2

        Encoding.UTF8.GetString(body.ToArray())

    /// Names the kind of failure in a JSON CLI error. It returns only fixed text and a known HTTP status name, because the
    /// error can quote a server response that looks like anything, including an exception.
    let private describeSdkError (cliOutput: string) =
        try
            use document = JsonDocument.Parse(cliOutput)

            let error =
                document
                    .RootElement
                    .GetProperty("Error")
                    .GetString()

            /// Reports whether the error text contains any of the phrases .NET uses for one kind of failure.
            let mentions phrases =
                phrases
                |> List.exists (fun (phrase: string) -> error.Contains(phrase, StringComparison.OrdinalIgnoreCase))

            let status =
                match document.RootElement.TryGetProperty("Properties") with
                | true, properties when properties.ValueKind = JsonValueKind.Object ->
                    match properties.TryGetProperty("StatusCode") with
                    | true, value ->
                        Enum.GetValues<HttpStatusCode>()
                        |> Array.tryFind (fun status -> string status = value.ToString())
                    | _ -> None
                | _ -> None

            match status with
            | Some status -> $"HTTP error response ({status})"
            | None when mentions [ "HttpClient.Timeout" ] -> "HTTP timeout"
            | None when
                mentions [ "actively refused"
                           "Connection refused" ]
                ->
                "connection refused"
            | None when
                mentions [ "ended prematurely"
                           "forcibly closed"
                           "Connection reset"
                           "Broken pipe" ]
                ->
                "connection dropped"
            | None -> "unrecognized error"
        with
        | _ -> "no readable error"

    /// Formats a loopback server address without user information, path, or query, and withholds any other address.
    let private describeServerAddress (address: string) =
        match Uri.TryCreate(address, UriKind.Absolute) with
        | true, uri when uri.IsLoopback && uri.Scheme = Uri.UriSchemeHttp -> $"{uri.Scheme}://{uri.Host}:{uri.Port}"
        | _ -> "not a loopback HTTP address"

    /// Names the expected request, or says that another one arrived. An unexpected request line could hold a credential.
    let private describeRequestLine (requestLine: string) =
        if requestLine.StartsWith("POST /work/description/set HTTP/", StringComparison.Ordinal) then
            "POST /work/description/set"
        else
            "an unexpected request"

    /// Runs one action against a response listener that owns its assigned loopback port for the listener lifetime. The
    /// action also gets a function that describes what the listener has received so far.
    let private observeDescriptionSetReply (status: string) (responseBody: string) (action: string -> (unit -> string) -> unit) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        use cancellation = new CancellationTokenSource()
        listener.Start()

        let mutable requestCount = 0
        let firstRequestLine = ref "none"
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port

        let requestTask =
            Task.Run (fun () ->
                try
                    use client =
                        listener
                            .AcceptTcpClientAsync(cancellation.Token)
                            .AsTask()
                            .GetAwaiter()
                            .GetResult()

                    Interlocked.Increment(&requestCount) |> ignore
                    use stream = client.GetStream()
                    use requestBuffer = new MemoryStream()
                    let readBuffer = Array.zeroCreate<byte> 8192
                    let mutable headerLength = -1
                    let mutable contentLength = None
                    let mutable isChunked = false
                    let mutable requestComplete = false

                    while not requestComplete do
                        let read = stream.Read(readBuffer, 0, readBuffer.Length)

                        if read = 0 then
                            invalidOp "Loopback description-set request ended before its body completed."

                        requestBuffer.Write(readBuffer, 0, read)
                        let rawRequest = requestBuffer.ToArray()

                        if headerLength < 0 then
                            let headerText = Encoding.ASCII.GetString(rawRequest)
                            let headerEnd = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal)

                            if headerEnd >= 0 then
                                headerLength <- headerEnd + 4

                                Volatile.Write(
                                    &firstRequestLine.contents,
                                    describeRequestLine (headerText.Substring(0, headerText.IndexOf("\r\n", StringComparison.Ordinal)))
                                )

                                isChunked <- headerText.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)

                                contentLength <-
                                    headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                                    |> Array.tryPick (fun header ->
                                        if header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                                            header.Substring("Content-Length:".Length).Trim()
                                            |> Int32.Parse
                                            |> Some
                                        else
                                            None)

                        if headerLength >= 0 then
                            requestComplete <-
                                match contentLength, isChunked with
                                | Some length, _ -> rawRequest.Length >= headerLength + length
                                | None, true ->
                                    Encoding
                                        .ASCII
                                        .GetString(rawRequest)
                                        .IndexOf("\r\n0\r\n\r\n", headerLength, StringComparison.Ordinal)
                                    >= 0
                                | None, false -> true

                    let rawRequest = requestBuffer.ToArray()
                    let requestHeader = Encoding.ASCII.GetString(rawRequest, 0, headerLength)
                    let requestLine = requestHeader.Substring(0, requestHeader.IndexOf("\r\n", StringComparison.Ordinal))

                    let requestBody =
                        match contentLength, isChunked with
                        | Some length, _ -> Encoding.UTF8.GetString(rawRequest, headerLength, length)
                        | None, true -> readChunkedRequestBody rawRequest headerLength
                        | None, false -> String.Empty

                    let responseBytes = Encoding.UTF8.GetBytes(responseBody)

                    let responseHeaders =
                        $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {responseBytes.Length}\r\nConnection: close\r\n\r\n"

                    let headerBytes = Encoding.ASCII.GetBytes(responseHeaders)
                    stream.Write(headerBytes, 0, headerBytes.Length)
                    stream.Write(responseBytes, 0, responseBytes.Length)
                    stream.Flush()

                    let requestSegments = requestLine.Split(' ')
                    Some(requestSegments[0], requestSegments[1], requestBody)
                with
                | :? SocketException
                | :? ObjectDisposedException
                | :? OperationCanceledException
                | :? InvalidOperationException -> None)

        /// Describes the accepted connection, its request, and whether another connection is still waiting.
        let describeListener () =
            $"listener: http://127.0.0.1:{port}; connections accepted: {Interlocked.CompareExchange(&requestCount, 0, 0)}; "
            + $"first request: {Volatile.Read(&firstRequestLine.contents)}; another connection waiting: {listener.Pending()}"

        try
            action $"http://127.0.0.1:{port}" describeListener
        finally
            cancellation.Cancel()
            listener.Stop()

        Interlocked.CompareExchange(&requestCount, 0, 0), requestTask.GetAwaiter().GetResult()

    /// Runs one action against a listener that answers with a successful SetDescription response.
    let private observeDescriptionSetDispatch action =
        observeDescriptionSetReply
            "200 OK"
            "{\"ReturnValue\":\"ok\",\"EventTime\":\"2026-08-10T00:00:00Z\",\"CorrelationId\":\"description-source-test\",\"Properties\":{}}"
            action

    /// Captures one SetDescription SDK request with a deterministic loopback response.
    let private captureDescriptionSetRequest (action: string -> (unit -> string) -> unit) =
        let requestCount, capturedRequest = observeDescriptionSetDispatch action
        requestCount |> should equal 1

        match capturedRequest with
        | Some request -> request
        | None -> invalidOp "Expected one description-set SDK request, but the loopback listener received none."

    /// Verifies that an action fails locally without sending any description-set SDK request.
    let private assertDescriptionSetDoesNotDispatch (action: string -> unit) =
        let requestCount, capturedRequest = observeDescriptionSetDispatch (fun serverUri _ -> action serverUri)
        requestCount |> should equal 0
        capturedRequest |> should equal None

    /// Invokes description set with one invalid source selection and proves the local failure occurs before SDK dispatch.
    let private assertDescriptionSetFailsWithoutDispatch (sourceArgs: string array) =
        assertDescriptionSetDoesNotDispatch (fun serverUri ->
            withTemporaryGraceConfiguration serverUri (fun _ ->
                let parseResult =
                    GraceCommand.fullRootCommand.Value.Parse(
                        withIdsAndSilent [| "workitem"
                                            "description"
                                            "set"
                                            "42"
                                            yield! sourceArgs |]
                    )

                parseResult.Errors.Count |> should equal 0
                parseResult.Invoke() |> should equal -1))

    /// Runs description set and returns its exit code with a description of what happened, for use when it fails (Issue #1635).
    let private invokeDescriptionSet (sourceArgs: string array) (describeListener: unit -> string) =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds [| "--output"
                           "Json"
                           "workitem"
                           "description"
                           "set"
                           "42"
                           yield! sourceArgs |]
            )

        parseResult.Errors.Count |> should equal 0

        let mutable exitCode = -99
        let elapsed = Diagnostics.Stopwatch.StartNew()
        let output = captureStandardOutput (fun () -> exitCode <- parseResult.Invoke())
        elapsed.Stop()

        exitCode,
        $"failure: {describeSdkError output}; elapsed: {elapsed.ElapsedMilliseconds} ms; "
        + $"server used: {describeServerAddress (Grace.SDK.Common.resolveGraceServerUri ())}\n{describeListener ()}"

    /// Verifies that one successful source reaches the existing SetDescription SDK route with its exact text payload.
    let private assertDescriptionSetDispatch (sourceArgs: string array) (expectedText: string) =
        let method, path, requestBody =
            captureDescriptionSetRequest (fun serverUri describeListener ->
                withTemporaryGraceConfiguration serverUri (fun _ ->
                    let exitCode, description = invokeDescriptionSet sourceArgs describeListener
                    Assert.That(exitCode, Is.EqualTo(0), description)))

        method |> should equal "POST"
        path |> should equal "/work/description/set"

        use request = JsonDocument.Parse(requestBody)

        request
            .RootElement
            .GetProperty("Text")
            .GetString()
        |> should equal expectedText

    /// Verifies that workitem show rejects invalid work item identifier.
    [<Test>]
    let ``workitem show rejects invalid work item identifier`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "show"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that set-status dispatches the existing work item validation handler.
    [<Test>]
    let ``workitem set-status rejects invalid work item identifier through its bound action`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "set-status"
                                    "not-a-work-item"
                                    "--status"
                                    "Done" |]
            )

        parseResult.Errors.Count |> should equal 0

        parseResult.CommandResult.Command.Name
        |> should equal "set-status"

        parseResult.CommandResult.Command.Action.GetType()
        |> should equal typeof<Grace.CLI.Command.WorkItemCommand.SetStatus>

        parseResult.Invoke() |> should equal -1

    /// Verifies that description set rejects an invalid work-item identifier through its bound action before a server call.
    [<Test>]
    let ``workitem description set rejects invalid work item identifier through its bound action`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "description"
                                    "set"
                                    "not-a-work-item"
                                    "--text"
                                    "Description" |]
            )

        parseResult.Errors.Count |> should equal 0

        parseResult.CommandResult.Command.Name
        |> should equal "set"

        parseResult.CommandResult.Command.Action.GetType()
        |> should equal typeof<Grace.CLI.Command.WorkItemCommand.SetDescription>

        parseResult.Invoke() |> should equal -1

    /// Verifies that description clear rejects an invalid work-item identifier through its bound action before a server call.
    [<Test>]
    let ``workitem description clear rejects invalid work item identifier through its bound action`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "description"
                                    "clear"
                                    "not-a-work-item" |]
            )

        parseResult.Errors.Count |> should equal 0

        parseResult.CommandResult.Command.Action.GetType()
        |> should equal typeof<Grace.CLI.Command.WorkItemCommand.ClearDescription>

        parseResult.Invoke() |> should equal -1

    /// Verifies that description set rejects every source combination except exactly one source before SDK dispatch.
    [<TestCase(false, false, false)>]
    [<TestCase(true, true, false)>]
    [<TestCase(true, false, true)>]
    [<TestCase(false, true, true)>]
    [<TestCase(true, true, true)>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects every invalid source combination before SDK dispatch`` (useFile: bool, useText: bool, useStdin: bool) =
        let args = List<string>()

        if useFile then
            args.Add("--file")
            args.Add(Path.Combine(Path.GetTempPath(), "description.md"))

        if useText then
            args.Add("--text")
            args.Add("inline description")

        if useStdin then args.Add("--stdin")

        assertDescriptionSetFailsWithoutDispatch (args.ToArray())

    /// Verifies that a missing description file fails through the bound action before SDK dispatch.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects a missing file through its bound action`` () =
        let filePath = Path.Combine(Path.GetTempPath(), $"missing-description-{Guid.NewGuid():N}.md")

        assertDescriptionSetFailsWithoutDispatch [| "--file"
                                                    filePath |]

    /// Verifies that an empty description file fails through the bound action before SDK dispatch.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects an empty file through its bound action`` () =
        let filePath = Path.Combine(Path.GetTempPath(), $"empty-description-{Guid.NewGuid():N}.md")
        File.WriteAllText(filePath, String.Empty)

        try
            assertDescriptionSetFailsWithoutDispatch [| "--file"
                                                        filePath |]
        finally
            if File.Exists(filePath) then File.Delete(filePath)

    /// Verifies that a locally unreadable description file fails through the bound action before SDK dispatch.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects an unreadable file through its bound action`` () =
        let filePath = Path.Combine(Path.GetTempPath(), $"locked-description-{Guid.NewGuid():N}.md")
        File.WriteAllText(filePath, "content")
        let lockedFile = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

        try
            assertDescriptionSetFailsWithoutDispatch [| "--file"
                                                        filePath |]
        finally
            lockedFile.Dispose()

            if File.Exists(filePath) then File.Delete(filePath)

    /// Verifies that an empty inline description fails locally instead of becoming an implicit clear operation.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects empty inline text through its bound action`` () =
        assertDescriptionSetFailsWithoutDispatch [| "--text"
                                                    String.Empty |]

    /// Verifies that empty standard input fails through the bound action without leaking process-global console state.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set rejects empty standard input through its bound action`` () =
        let originalIn = Console.In
        use input = new StringReader(String.Empty)

        try
            Console.SetIn(input)
            assertDescriptionSetFailsWithoutDispatch [| "--stdin" |]
        finally
            Console.SetIn(originalIn)

    /// Verifies that schema and examples declare the three exclusive input sources without reading local input or dispatching.
    [<TestCase("--schema")>]
    [<TestCase("--examples")>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set introspection exposes inert exclusive input sources`` (introspectionOption: string) =
        let inaccessibleFile = Path.Combine(Path.GetTempPath(), $"inaccessible-description-{Guid.NewGuid():N}.md")
        let expectedInput = "# input must remain unread\r\n🙂"
        let originalIn = Console.In
        use input = new StringReader(expectedInput)

        try
            Console.SetIn(input)

            let mutable exitCode = -99

            let output =
                captureStandardOutput (fun () ->
                    assertDescriptionSetDoesNotDispatch (fun serverUri ->
                        withTemporaryGraceConfiguration serverUri (fun _ ->
                            exitCode <-
                                TestUserDirectory.runMain (
                                    withIds [| "workitem"
                                               "description"
                                               "set"
                                               "42"
                                               "--file"
                                               inaccessibleFile
                                               introspectionOption |]
                                ))))

            exitCode |> should equal 0
            input.ReadToEnd() |> should equal expectedInput

            use document = JsonDocument.Parse(output)
            let inputContract = document.RootElement.GetProperty("Input")

            inputContract.GetProperty("Selection").GetString()
            |> should equal "ExactlyOne"

            inputContract.GetProperty("Options")
            |> fun options ->
                options.EnumerateArray()
                |> Seq.map (fun option -> option.GetProperty("Name").GetString())
                |> Set.ofSeq
            |> should
                equal
                (Set.ofList [ "--text"
                              "--file"
                              "--stdin" ])
        finally
            Console.SetIn(originalIn)

    /// Verifies that help leaves standard input untouched and does not invoke the bound description action.
    [<Test>]
    [<Category("DescriptionInputReviewFix")>]
    let ``workitem description set help leaves standard input unread`` () =
        let originalIn = Console.In
        let expectedInput = "# remains unread\r\n🙂"
        use input = new StringReader(expectedInput)

        try
            Console.SetIn(input)

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIds [| "workitem"
                               "description"
                               "set"
                               "42"
                               "--stdin"
                               "--help" |]
                )

            parseResult.Errors.Count |> should equal 0
            parseResult.Invoke() |> should equal 0
            input.ReadToEnd() |> should equal expectedInput
        finally
            Console.SetIn(originalIn)

    /// Verifies that inline, file, and standard-input sources each dispatch their exact multiline Unicode text once.
    [<Test>]
    [<Category("DescriptionInputPayload")>]
    let workitemDescriptionSetDispatchesEachSourceWithUnchangedText () =
        let expectedText = "# Heading\r\n\r\nRésumé 🙂\n"
        assertDescriptionSetDispatch [| "--text"; expectedText |] expectedText

        let filePath = Path.Combine(Path.GetTempPath(), $"description-payload-{Guid.NewGuid():N}.md")
        File.WriteAllText(filePath, expectedText)

        try
            assertDescriptionSetDispatch [| "--file"; filePath |] expectedText
        finally
            if File.Exists(filePath) then File.Delete(filePath)

        let originalIn = Console.In
        use input = new StringReader(expectedText)

        try
            Console.SetIn(input)
            assertDescriptionSetDispatch [| "--stdin" |] expectedText
        finally
            Console.SetIn(originalIn)

    /// Verifies that a failed description set names the failure without repeating the response, request text, or address
    /// credentials, even when the server's reply looks like an SDK exception.
    [<TestCase("Exception: Message: synthetic-secret")>]
    [<TestCase("Exception: Message: HttpClient.Timeout synthetic-secret")>]
    let ``workitem description set failure description omits secrets`` (responseBody: string) =
        observeDescriptionSetReply "400 Bad Request" responseBody (fun serverUri describeListener ->
            withTemporaryGraceConfiguration (serverUri.Replace("//", "//synthetic-secret:synthetic-secret@")) (fun _ ->
                let exitCode, description = invokeDescriptionSet [| "--text"; "synthetic-secret" |] describeListener
                exitCode |> should equal -1
                Assert.That(description, Does.Not.Contain "synthetic-secret")
                Assert.That(description, Does.StartWith "failure: HTTP error response (BadRequest); elapsed: ")
                Assert.That(description, Does.Contain $"server used: {serverUri}\nlistener: {serverUri}; ")
                Assert.That(description, Does.Contain "first request: POST /work/description/set;")))
        |> ignore

    /// Verifies that workitem link ref rejects invalid reference id.
    [<Test>]
    let ``workitem link ref rejects invalid reference id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "link"
                                    "ref"
                                    Guid.NewGuid().ToString()
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that work link prset rejects invalid promotion set id.
    [<Test>]
    let ``work link prset rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "work"
                                    "link"
                                    "prset"
                                    Guid.NewGuid().ToString()
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that workitem attachments download rejects invalid artifact id.
    [<Test>]
    let ``workitem attachments download rejects invalid artifact id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "attachments"
                                    "download"
                                    "58"
                                    "--artifact-id"
                                    "not-a-guid"
                                    "--output-file"
                                    "C:\\temp\\attachment.bin" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that workitem attachments download rejects invalid output file path.
    [<Test>]
    let ``workitem attachments download rejects invalid output file path`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "workitem"
                                    "attachments"
                                    "download"
                                    "59"
                                    "--artifact-id"
                                    Guid.NewGuid().ToString()
                                    "--output-file"
                                    "C:\\temp\\invalid|name.bin" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that workitem attachments add input source combinations are valid iff exactly one is selected.
    [<FsCheck.NUnit.Property(MaxTest = 64)>]
    let ``workitem attachments add input source combinations are valid iff exactly one is selected`` (useFile: bool) (useText: bool) (useStdin: bool) =
        let args = List<string>()
        args.Add("workitem")
        args.Add("attachments")
        args.Add("add")
        args.Add(Guid.NewGuid().ToString())
        args.Add("--type")
        args.Add("summary")

        if useFile then
            args.Add("--file")
            args.Add("C:\\temp\\summary.md")

        if useText then
            args.Add("--text")
            args.Add("inline summary")

        if useStdin then args.Add("--stdin")

        let selectedCount =
            (if useFile then 1 else 0)
            + (if useText then 1 else 0)
            + (if useStdin then 1 else 0)

        let parseResult =
            args.ToArray()
            |> withIdsAndSilent
            |> GraceCommand.fullRootCommand.Value.Parse

        if selectedCount = 1 then
            parseResult.Errors.Count = 0
        else
            parseResult.Invoke() = -1

/// Checks the requests built by the attachment commands. Every server call is a fake, so nothing opens a connection,
/// and the connected working copy is an in-memory configuration.
[<NonParallelizable>]
module WorkItemAttachmentRequestTests =
    open Grace.CLI.Command
    open Grace.Shared
    open Grace.Types.Common
    open Grace.Types.WorkItem

    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private workItemId = Guid.NewGuid()
    let private artifactId = Guid.NewGuid()

    let private nameOptions =
        [|
            "--owner-name"
            "named-owner"
            "--organization-name"
            "named-organization"
            "--repository-name"
            "named-repository"
        |]

    let private idOptions =
        [|
            "--owner-id"
            ownerId.ToString()
            "--organization-id"
            organizationId.ToString()
            "--repository-id"
            repositoryId.ToString()
        |]

    let private expectedNames =
        [
            ""
            "named-owner"
            ""
            "named-organization"
            ""
            "named-repository"
        ]

    let private expectedIds =
        [
            ownerId.ToString()
            ""
            organizationId.ToString()
            ""
            repositoryId.ToString()
            ""
        ]

    /// Lists the ID and name a request sends for the Owner, Organization, and Repository, with absent values as "".
    let private scopeOf (parameters: Parameters.WorkItem.WorkItemParameters) =
        [
            parameters.OwnerId
            parameters.OwnerName
            parameters.OrganizationId
            parameters.OrganizationName
            parameters.RepositoryId
            parameters.RepositoryName
        ]
        |> List.map (fun value -> if isNull value then String.Empty else value)

    /// Parses one attachment command with the real root command and Silent output.
    let private parse (args: string array) =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "--output"
                    "Silent"
                    "workitem"
                    "attachments"
                    yield! args
                |]
            )

        parseResult.Errors.Count |> should equal 0
        parseResult

    /// Runs an action as if the current directory were connected to a Repository with the given IDs.
    let private withConnectedConfiguration connectedOwnerId connectedOrganizationId connectedRepositoryId (action: unit -> unit) =
        try
            useDefaultConfiguration ()
            let configuration = Current()
            configuration.OwnerId <- connectedOwnerId
            configuration.OrganizationId <- connectedOrganizationId
            configuration.RepositoryId <- connectedRepositoryId
            action ()
        finally
            resetConfiguration ()

    /// Runs one attachment command against fakes and returns each request's route and scope in the order they were sent.
    let private requestsSentBy verb (scopeOptions: string array) =
        let requests = ResizeArray<string * string list>()

        /// Records a request and returns a successful server answer.
        let answer route parameters value =
            requests.Add(route, scopeOf parameters)
            Task.FromResult(Ok(GraceReturnValue.Create value "test"))

        match verb with
        | "add" ->
            let parseResult =
                parse [| "add"
                         "42"
                         "--type"
                         "summary"
                         "--text"
                         "inline summary"
                         yield! scopeOptions |]

            let result =
                (WorkItemCommand.attachmentsAddHandlerWith
                    (fun parameters -> answer "get" parameters { WorkItemDto.Default with WorkItemId = workItemId })
                    (fun graceIds uploadedWorkItemId _ input ->
                        uploadedWorkItemId |> should equal workItemId

                        Encoding.UTF8.GetString input.Bytes
                        |> should equal "inline summary"

                        let scope =
                            Parameters.WorkItem.WorkItemParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName
                            )

                        requests.Add("upload", scopeOf scope)
                        Task.FromResult(Ok artifactId))
                    (fun parameters -> answer "link" parameters "linked")
                    parseResult)
                    .GetAwaiter()
                    .GetResult()

            Result.isOk result |> should equal true
        | "delete" ->
            let parseResult =
                parse [| "delete"
                         "42"
                         "--artifact-id"
                         artifactId.ToString()
                         "--delete-reason"
                         "obsolete"
                         yield! scopeOptions |]

            let result =
                (WorkItemCommand.attachmentsDeleteHandlerWith
                    (fun parameters ->
                        parameters.ArtifactId
                        |> should equal (artifactId.ToString())

                        parameters.DeleteReason |> should equal "obsolete"

                        answer "delete" parameters Unchecked.defaultof<_>)
                    parseResult)
                    .GetAwaiter()
                    .GetResult()

            Result.isOk result |> should equal true
        | "undelete" ->
            let parseResult =
                parse [| "undelete"
                         "42"
                         "--artifact-id"
                         artifactId.ToString()
                         yield! scopeOptions |]

            let result =
                (WorkItemCommand.attachmentsUndeleteHandlerWith
                    (fun parameters ->
                        parameters.ArtifactId
                        |> should equal (artifactId.ToString())

                        answer "undelete" parameters "restored")
                    parseResult)
                    .GetAwaiter()
                    .GetResult()

            Result.isOk result |> should equal true
        | other -> invalidArg (nameof verb) other

        List.ofSeq requests

    /// Pairs each request a command must send with the scope that every one of them must carry.
    let private expectedRequests verb scope =
        match verb with
        | "add" ->
            [
                "get", scope
                "upload", scope
                "link", scope
            ]
        | route -> [ route, scope ]

    /// Verifies that names reach the server without IDs, even when the current directory is connected to another Repository.
    [<TestCase("add")>]
    [<TestCase("delete")>]
    [<TestCase("undelete")>]
    let ``workitem attachments send names in every request`` (verb: string) =
        withConnectedConfiguration (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (fun () ->
            requestsSentBy verb nameOptions
            |> should equal (expectedRequests verb expectedNames))

    /// Verifies that explicit IDs take priority over the connected Repository.
    [<TestCase("add")>]
    [<TestCase("delete")>]
    [<TestCase("undelete")>]
    let ``workitem attachments send explicit IDs in every request`` (verb: string) =
        withConnectedConfiguration (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (fun () ->
            requestsSentBy verb idOptions
            |> should equal (expectedRequests verb expectedIds))

    /// Verifies that a connected working copy supplies the IDs when the command names no scope.
    [<TestCase("add")>]
    [<TestCase("delete")>]
    [<TestCase("undelete")>]
    let ``workitem attachments send connected IDs in every request`` (verb: string) =
        withConnectedConfiguration ownerId organizationId repositoryId (fun () ->
            requestsSentBy verb [||]
            |> should equal (expectedRequests verb expectedIds))

    /// Runs attachments add with input it must reject, and checks the message and that no server call was made.
    let private assertAddRejectedLocally (inputOptions: string array) (expectedMessage: string) =
        let calls = ResizeArray<string>()

        /// Records an unexpected server call and answers as an unreachable server would.
        let unreachable route =
            calls.Add route
            Task.FromResult(Error(GraceError.Create "The server is unreachable." "test"))

        let parseResult =
            parse [| "add"
                     "42"
                     "--type"
                     "summary"
                     yield! inputOptions
                     yield! idOptions |]

        let result =
            (WorkItemCommand.attachmentsAddHandlerWith
                (fun _ -> unreachable "get")
                (fun _ _ _ _ -> unreachable "upload")
                (fun _ -> unreachable "link")
                parseResult)
                .GetAwaiter()
                .GetResult()

        match result with
        | Ok _ -> Assert.Fail("attachments add accepted invalid input.")
        | Error error -> error.Error |> should equal expectedMessage

        List.ofSeq calls
        |> should equal List.empty<string>

    /// Verifies that attachments add reports a missing or repeated input source without contacting the server.
    [<TestCase("")>]
    [<TestCase("--text content --stdin")>]
    let ``workitem attachments add checks its input source before any request`` (inputOptions: string) =
        assertAddRejectedLocally (inputOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries)) "Specify exactly one of --file, --text, or --stdin."

    /// Verifies that attachments add reports a missing file without contacting the server.
    [<Test>]
    let ``workitem attachments add reports a missing file before any request`` () =
        let missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.md")
        assertAddRejectedLocally [| "--file"; missingFile |] $"File does not exist: {missingFile}"

/// Checks what `grace workitem create` prints, using a stand-in for the server call.
[<NonParallelizable>]
module WorkItemCreateOutputTests =
    open Grace.CLI.Command
    open Grace.Shared
    open Grace.Types.Common
    open Spectre.Console

    /// Runs create against a stand-in server answer. Returns the WorkItemId in the request and everything the command printed.
    let private create (outputFormat: string) (extraArgs: string array) (answer: GraceResult<string>) =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "--output"
                    outputFormat
                    "workitem"
                    "create"
                    "--title"
                    "Synthetic WorkItem"
                    "--owner-id"
                    Guid.NewGuid().ToString()
                    "--organization-id"
                    Guid.NewGuid().ToString()
                    "--repository-id"
                    Guid.NewGuid().ToString()
                    yield! extraArgs
                |]
            )

        parseResult.Errors.Count |> should equal 0

        // The shared progress display keeps the console it was created with, so create it before redirecting output.
        Common.progress |> ignore

        use writer = new StringWriter()
        let originalOut = Console.Out
        let originalAnsiConsole = AnsiConsole.Console
        // Without the default enrichers, Spectre does not turn ANSI codes back on when it detects GitHub Actions.
        let settings =
            AnsiConsoleSettings(
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = AnsiConsoleOutput(writer),
                Enrichment = ProfileEnrichment(UseDefaultEnrichers = false)
            )

        let mutable requestedId = String.Empty

        /// Records the WorkItemId in the request and returns the chosen answer.
        let createWorkItem (parameters: Parameters.WorkItem.CreateWorkItemParameters) =
            requestedId <- parameters.WorkItemId
            Task.FromResult answer

        try
            Console.SetOut(writer)
            AnsiConsole.Console <- AnsiConsole.Create(settings)

            let result =
                (WorkItemCommand.createHandlerWith createWorkItem parseResult)
                    .GetAwaiter()
                    .GetResult()

            Common.renderOutput parseResult result |> ignore
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalAnsiConsole

        requestedId, writer.ToString()

    /// The server's answer to a successful create.
    let private created: GraceResult<string> = Ok(GraceReturnValue.Create "Synthetic success" "synthetic-correlation-id")

    /// Counts the lines that tell the user which WorkItemId was generated.
    let private countIdLines (workItemId: string) (output: string) =
        output.Split('\n')
        |> Array.filter (fun line -> line.Trim() = $"WorkItemId: {workItemId}")
        |> Array.length

    /// Verifies that the user sees the same generated WorkItemId that was sent to the server.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    [<TestCase("Verbose")>]
    let ``create without an ID prints the generated WorkItemId once`` (outputFormat: string) =
        let requestedId, output = create outputFormat [||] created

        Guid.Parse(requestedId)
        |> should not' (equal Guid.Empty)

        Assert.That(countIdLines requestedId output, Is.EqualTo(1), output)

    /// Verifies that JSON output is still one document holding the server's answer.
    [<Test>]
    let ``create without an ID keeps JSON output to one document`` () =
        let _, output = create "Json" [||] created
        use document = JsonDocument.Parse(output)

        document
            .RootElement
            .GetProperty("ReturnValue")
            .GetString()
        |> should equal "Synthetic success"

    /// Create returns a string, so selecting a property must print only the JSON projection error.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``create with select prints only the JSON projection error`` (outputFormat: string) =
        // The shared progress display uses the original console. Make progress visible even under a test runner.
        use progressOutput = new StringWriter()
        let profile = AnsiConsole.Console.Profile
        let originalOut = profile.Out
        let wasInteractive = profile.Capabilities.Interactive

        let requestedId, output =
            try
                profile.Out <- AnsiConsoleOutput(progressOutput)
                profile.Capabilities.Interactive <- true
                create outputFormat [| "--select"; "WorkItemId" |] created
            finally
                profile.Out <- originalOut
                profile.Capabilities.Interactive <- wasInteractive

        Guid.Parse(requestedId)
        |> should not' (equal Guid.Empty)

        use document = JsonDocument.Parse(output)

        document
            .RootElement
            .GetProperty("Error")
            .GetString()
        |> should haveSubstring "--select path 'WorkItemId'"

        progressOutput.ToString()
        |> should equal String.Empty

    /// Verifies that Silent output stays empty.
    [<Test>]
    let ``create without an ID prints nothing in Silent output`` () =
        let _, output = create "Silent" [||] created
        output |> should equal String.Empty

    /// Verifies that a failed create doesn't show an ID for a WorkItem that may not exist.
    [<Test>]
    let ``failed create does not print a WorkItemId`` () =
        let requestedId, output = create "Minimal" [||] (Error(GraceError.Create "Synthetic failure" "synthetic-correlation-id"))
        output |> should haveSubstring "Synthetic failure"
        output |> should not' (haveSubstring requestedId)

    /// Verifies that Minimal output doesn't repeat an ID the user supplied.
    [<Test>]
    let ``create with an ID does not repeat it`` () =
        let suppliedId = Guid.NewGuid().ToString()
        let requestedId, output = create "Minimal" [| "--work-item-id"; suppliedId |] created
        requestedId |> should equal suppliedId
        output |> should equal String.Empty
