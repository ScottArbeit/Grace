namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Auth
open Grace.Shared.Parameters.Storage
open Grace.Types
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups auth coverage for the CLI test project.
[<NonParallelizable>]
module AuthTests =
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
            let exitCode = GraceCommand.main args
            exitCode, standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            setAnsiConsoleOutput originalOut

    /// Parses json output for test assertions.
    let private parseJsonOutput (output: string) =
        output
        |> (fun value -> value.Trim())
        |> JsonDocument.Parse

    /// Runs the supplied action with env applied.
    let private withEnv (name: string) (value: string option) (action: unit -> unit) =
        let original = Environment.GetEnvironmentVariable(name)

        match value with
        | Some v -> Environment.SetEnvironmentVariable(name, v)
        | None -> Environment.SetEnvironmentVariable(name, null)

        try
            action ()
        finally
            Environment.SetEnvironmentVariable(name, original)

    /// Runs the supplied action with cleared env applied.
    let private withClearedEnv names action =
        /// Runs the authentication loop until the callback scenario completes or fails.
        let rec loop remaining =
            match remaining with
            | [] -> action ()
            | name :: tail -> withEnv name None (fun () -> loop tail)

        loop names

    /// Clears oidc env for isolated test execution.
    let private clearOidcEnv (action: unit -> unit) =
        withClearedEnv
            [
                Constants.EnvironmentVariables.GraceAuthOidcAuthority
                Constants.EnvironmentVariables.GraceAuthOidcAudience
                Constants.EnvironmentVariables.GraceAuthOidcCliClientId
                Constants.EnvironmentVariables.GraceAuthOidcCliRedirectPort
                Constants.EnvironmentVariables.GraceAuthOidcCliScopes
                Constants.EnvironmentVariables.GraceAuthOidcM2mClientId
                Constants.EnvironmentVariables.GraceAuthOidcM2mClientSecret
                Constants.EnvironmentVariables.GraceAuthOidcM2mScopes
                Constants.EnvironmentVariables.GraceTokenFile
                Constants.EnvironmentVariables.GraceServerUri
                "USERPROFILE"
                "HOME"
                "LOCALAPPDATA"
                "APPDATA"
            ]
            action

    /// Runs the scenario with authentication environment variables removed from the process context.
    let private withoutAuthEnv (action: unit -> unit) = clearOidcEnv (fun () -> withEnv Constants.EnvironmentVariables.GraceToken None action)

    /// Consumes one HTTP/1.1 request, including any Content-Length body, so the loopback server never closes the socket with
    /// unread request bytes, which the client would observe as a connection reset instead of the scripted response.
    let private readFullRequestAsync (stream: NetworkStream) =
        task {
            let headerTerminator = Encoding.ASCII.GetBytes("\r\n\r\n")
            use received = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable headerEnd = -1
            let mutable streamOpen = true

            while headerEnd < 0 && streamOpen do
                let! read = stream.ReadAsync(buffer, 0, buffer.Length)

                if read = 0 then
                    streamOpen <- false
                else
                    received.Write(buffer, 0, read)

                    headerEnd <-
                        received
                            .ToArray()
                            .AsSpan()
                            .IndexOf(headerTerminator)

            if headerEnd >= 0 then
                let bytes = received.ToArray()
                let headerText = Encoding.ASCII.GetString(bytes, 0, headerEnd)

                /// Reads one request header value by case-insensitive name.
                let tryHeader (name: string) =
                    headerText.Split("\r\n")
                    |> Array.tryPick (fun line ->
                        let separator = line.IndexOf(':')

                        if separator > 0
                           && line
                               .Substring(0, separator)
                               .Trim()
                               .Equals(name, StringComparison.OrdinalIgnoreCase) then
                            Some(line.Substring(separator + 1).Trim())
                        else
                            None)

                let bodyStart = headerEnd + headerTerminator.Length

                match tryHeader "Transfer-Encoding" with
                | Some encoding when encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase) ->
                    // A chunked body ends with the zero-length chunk followed by an empty trailer line.
                    let chunkedTerminator = Encoding.ASCII.GetBytes("0\r\n\r\n")

                    let mutable complete =
                        received
                            .ToArray()
                            .AsSpan(bodyStart)
                            .EndsWith(chunkedTerminator)

                    while not complete && streamOpen do
                        let! read = stream.ReadAsync(buffer, 0, buffer.Length)

                        if read = 0 then
                            streamOpen <- false
                        else
                            received.Write(buffer, 0, read)

                            complete <-
                                received
                                    .ToArray()
                                    .AsSpan(bodyStart)
                                    .EndsWith(chunkedTerminator)
                | _ ->
                    let contentLength =
                        tryHeader "Content-Length"
                        |> Option.map int
                        |> Option.defaultValue 0

                    let mutable remaining = contentLength - (bytes.Length - bodyStart)

                    while remaining > 0 && streamOpen do
                        let! read = stream.ReadAsync(buffer, 0, min buffer.Length remaining)

                        if read = 0 then streamOpen <- false else remaining <- remaining - read

            let requestLine = Encoding.ASCII.GetString(received.ToArray(), 0, headerEnd)
            return requestLine.Split(' ')[1]
        }

    /// Records each request path before sending the scripted response.
    let private withRecordedResponses (statusCode: int) (reasonPhrase: string) (body: string) action =
        let paths = Collections.Concurrent.ConcurrentQueue<string>()
        use listener = new TcpListener(IPAddress.Loopback, 0)
        use cancellation = new CancellationTokenSource()
        listener.Start()

        /// Writes response needed by the test scenario.
        let writeResponse (client: TcpClient) =
            task {
                use client = client
                use stream = client.GetStream()
                let! path = readFullRequestAsync stream
                paths.Enqueue(path)
                let bodyBytes = Encoding.UTF8.GetBytes(body)

                let responseHeaders = $"HTTP/1.1 {statusCode} {reasonPhrase}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n"

                let headerBytes = Encoding.ASCII.GetBytes(responseHeaders)
                do! stream.WriteAsync(headerBytes, 0, headerBytes.Length)

                if bodyBytes.Length > 0 then
                    do! stream.WriteAsync(bodyBytes, 0, bodyBytes.Length)
            }

        /// Hosts the loopback callback endpoint used by browser-based authentication scenarios.
        let rec serve () =
            task {
                if not cancellation.IsCancellationRequested then
                    try
                        let! client =
                            listener
                                .AcceptTcpClientAsync(cancellation.Token)
                                .AsTask()

                        do! writeResponse client
                        return! serve ()
                    with
                    | :? OperationCanceledException -> return ()
                    | :? ObjectDisposedException -> return ()
            }

        let serverTask = Task.Run(Func<Task>(fun () -> serve ()))

        let port = (listener.LocalEndpoint :?> IPEndPoint).Port

        try
            action $"http://127.0.0.1:{port}" paths
        finally
            cancellation.Cancel()
            listener.Stop()

            if not (serverTask.Wait(TimeSpan.FromSeconds(5.0))) then
                Assert.Fail("Timed out waiting for the test HTTP responder to stop.")

    /// Sets the environment URI for tests that only need the response.
    let private withSingleHttpResponse statusCode reasonPhrase body action =
        withRecordedResponses statusCode reasonPhrase body (fun uri _ -> withEnv Constants.EnvironmentVariables.GraceServerUri (Some uri) action)

    /// Keeps configuration reads and SDK authentication inside a disposable test directory.
    let private withServerSelection action =
        let original = Environment.CurrentDirectory
        let root = Directory.CreateTempSubdirectory()
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        try
            Environment.CurrentDirectory <- root.FullName
            resetConfiguration ()
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) action
        finally
            resetConfiguration ()
            Environment.CurrentDirectory <- original
            root.Delete(true)

    /// Writes the server to graceconfig.json so the caller must load it from disk.
    let private configureServer uri =
        let directory = Directory.CreateDirectory(Constants.GraceConfigDirectory)
        let configuration = GraceConfiguration(ServerUri = uri, ObjectStorageProvider = ObjectStorageProvider.AzureBlobStorage)
        saveConfigFile (Path.Combine(directory.FullName, Constants.GraceConfigFileName)) configuration

    /// Waits for one request so the recorded paths have a known order.
    let private send (request: Task<_>) = request.GetAwaiter().GetResult() |> ignore

    /// Stops every storage request at the Grace endpoint, before any object storage transfer.
    [<Test>]
    let ``Storage requests use the environment server when the Repository names another server`` () =
        withServerSelection (fun () ->
            withRecordedResponses 401 "Unauthorized" String.Empty (fun uri paths ->
                configureServer $"{uri}/configured"

                withEnv Constants.EnvironmentVariables.GraceServerUri (Some $" {uri}/override ") (fun () ->
                    let file = FileVersion.CreateWithHashes (RelativePath "a.txt") (Sha256Hash "sha") (String.replicate 64 "a") String.Empty false 1L
                    let metadata = GetUploadMetadataForFilesParameters(FileVersions = [| file |])

                    send (Grace.SDK.Storage.GetUploadMetadataForFiles metadata)
                    send (Grace.SDK.Storage.GetFileFromObjectStorage (GetDownloadUriParameters()) file "download")
                    send (Grace.SDK.Storage.GetUploadUri(GetUploadUriParameters()))
                    send (Grace.SDK.Storage.GetDownloadUri(GetDownloadUriParameters()))
                    send (Grace.SDK.Storage.GetContentBlockUploadUri(GetContentBlockUploadUriParameters()))
                    send (Grace.SDK.Storage.GetContentBlockDownloadUri(GetContentBlockDownloadUriParameters()))
                    send (Grace.SDK.Storage.DiscoverContentBlocks(DiscoverContentBlocksParameters()))

                    paths.ToArray()
                    |> should
                        equal
                        [|
                            "/override/storage/getUploadMetadataForFiles"
                            "/override/storage/getDownloadUri"
                            "/override/storage/getUploadUri"
                            "/override/storage/getDownloadUri"
                            "/override/storage/getContentBlockUploadUri"
                            "/override/storage/getContentBlockDownloadUri"
                            "/override/storage/discoverContentBlocks"
                        |])))

    /// Exercises the login discovery step without opening a browser or reading a token store.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``Login discovers the configured server or the environment server outside a Repository`` (configured: bool) =
        withServerSelection (fun () ->
            withRecordedResponses 401 "Unauthorized" String.Empty (fun uri paths ->
                if configured then configureServer uri

                let environment = if configured then None else Some uri

                withEnv Constants.EnvironmentVariables.GraceServerUri environment (fun () ->
                    let result =
                        Auth.tryGetOidcCliConfigFromServer "login"
                        |> fun request -> request.GetAwaiter().GetResult()

                    paths.ToArray()
                    |> should equal [| "/authenticate/oidc/config" |]

                    Result.isError result |> should equal true

                    let config: Auth.OidcCliConfig = { Authority = "issuer"; Audience = "api"; ClientId = "cli"; RedirectPort = 1; Scopes = [] }

                    Auth.getTokenStoreNamespace config
                    |> should equal $"issuer|api|cli|{uri}")))

    /// Checks all three token routes when the environment supplies no server.
    [<Test>]
    let ``Personal access tokens use the configured server`` () =
        withServerSelection (fun () ->
            withRecordedResponses 401 "Unauthorized" String.Empty (fun uri paths ->
                configureServer uri

                withEnv Constants.EnvironmentVariables.GraceServerUri None (fun () ->
                    send (Grace.SDK.PersonalAccessToken.Create(CreatePersonalAccessTokenParameters()))
                    send (Grace.SDK.PersonalAccessToken.List(ListPersonalAccessTokensParameters()))
                    send (Grace.SDK.PersonalAccessToken.Revoke(RevokePersonalAccessTokenParameters()))

                    paths.ToArray()
                    |> should
                        equal
                        [|
                            "/authenticate/token/create"
                            "/authenticate/token/list"
                            "/authenticate/token/revoke"
                        |])))

    /// Checks the serialized result after the environment changes during Watch.
    [<TestCase(" https://override.example.test/grace ", "https://override.example.test/grace")>]
    [<TestCase(" ", "https://configured.example.test")>]
    let ``Watch JSON reports the server used for notifications`` (environment: string, expected: string) =
        withServerSelection (fun () ->
            configureServer "https://configured.example.test"

            withEnv Constants.EnvironmentVariables.GraceServerUri (Some environment) (fun () ->
                let server, notifications = Watch.resolveWatchServer ()

                notifications.AbsoluteUri
                |> should equal $"{expected}/notifications"

                withEnv Constants.EnvironmentVariables.GraceServerUri None (fun () ->
                    let dto = Watch.watchResult server true true "done"
                    use json = JsonDocument.Parse(JsonSerializer.Serialize(dto, Constants.JsonSerializerOptions))

                    json
                        .RootElement
                        .GetProperty("ServerUri")
                        .GetString()
                    |> should equal expected)))

    /// Asserts that auth status json matches the expected contract.
    let private assertAuthStatusJson (output: string) =
        use document = parseJsonOutput output

        document
            .RootElement
            .GetProperty("ReturnValue")
            .Clone()

    /// Determines whether missing or null for test assertions.
    let private isMissingOrNull (root: JsonElement) (name: string) =
        match root.TryGetProperty(name) with
        | false, _ -> true
        | true, property -> property.ValueKind = JsonValueKind.Null

    /// Asserts that boolean property matches the expected contract.
    let private assertBooleanProperty (root: JsonElement) (name: string) (expected: bool) =
        /// Tracks property changes so this scenario can assert the resulting side effect explicitly.
        let mutable property = Unchecked.defaultof<JsonElement>

        root.TryGetProperty(name, &property)
        |> should equal true

        (property.ValueKind = JsonValueKind.True
         || property.ValueKind = JsonValueKind.False)
        |> should equal true

        property.GetBoolean() |> should equal expected

    /// Parses output options without starting the CLI or loading the user's configuration.
    let private captureAuthOutputWithArgs (args: string array) render =
        let command = System.CommandLine.Command("authenticate")
        command.Options.Add(Grace.CLI.Common.Options.output)
        command.Options.Add(Grace.CLI.Common.Options.select)
        let parsed = command.Parse(args)
        parsed.Errors.Count |> should equal 0

        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let originalOut, originalError, originalConsole = Console.Out, Console.Error, AnsiConsole.Console

        try
            Console.SetOut(stdout)
            Console.SetError(stderr)
            setAnsiConsoleOutput stdout
            AnsiConsole.Console.Profile.Width <- 200
            let result = render parsed
            result, stdout.ToString(), stderr.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            AnsiConsole.Console <- originalConsole

    /// Removes Spectre styling only from human-readable stdout, leaving stderr and machine output untouched.
    let private captureAuthOutput mode render =
        let result, stdout, stderr = captureAuthOutputWithArgs [| "--output"; mode |] render

        let text =
            match mode with
            | "Normal"
            | "Verbose" -> System.Text.RegularExpressions.Regex.Replace(stdout, @"\x1b\[[0-9;]*m", String.Empty)
            | _ -> stdout

        result, text, stderr

    /// Exercises --select both with the default output mode and with explicit verbose output.
    let private captureSelection verbose field render =
        let output = if verbose then [| "--output"; "Verbose" |] else [||]
        captureAuthOutputWithArgs (Array.append output [| "--select"; field |]) render

    /// Renders a synthetic login result after the prompt so any extra stdout text breaks JSON parsing.
    let private captureLoginOutput mode prompt =
        let exitCode, stdout, stderr =
            captureAuthOutput mode (fun parsed ->
                prompt parsed
                Auth.renderLoginSuccess parsed "test-login" (Some "test-user"))

        exitCode |> should equal 0

        match mode with
        | "Json" ->
            let value = assertAuthStatusJson stdout
            value.GetString() |> should equal "Authenticated."
        | "Minimal"
        | "Silent" -> stdout |> should equal String.Empty
        | _ ->
            stderr |> should equal String.Empty
            stdout |> should contain "Signed in. test-user"

        stdout, stderr

    /// Supplies only synthetic device instructions and a distinct private polling code.
    let private deviceResponse complete : Auth.DeviceCodeResponse =
        {
            DeviceCode = "private-polling-code"
            UserCode = "TEST-1234"
            VerificationUri = "https://example.invalid/device"
            VerificationUriComplete = complete
            ExpiresIn = 300
            IntervalSeconds = 5
        }

    /// Checks both provider responses, including a complete URL that does not display the user code.
    [<TestCase("Json")>]
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``device login shows only the user instructions on the expected stream`` (mode: string) =
        let completeUrl = "https://example.invalid/complete"

        for complete in [ None; Some completeUrl ] do
            let device = deviceResponse complete
            let stdout, stderr = captureLoginOutput mode (fun parsed -> Auth.writeDevicePrompt parsed device)

            (stdout + stderr)
            |> should not' (contain device.DeviceCode)

            match mode, complete with
            | ("Normal"
              | "Verbose"),
              Some url ->
                stdout
                |> should contain $"Complete sign-in: {url}"

                stdout |> should not' (contain device.UserCode)
            | ("Normal"
              | "Verbose"),
              None ->
                stdout
                |> should contain $"Open: {device.VerificationUri}"

                stdout
                |> should contain $"Code: {device.UserCode}"
            | _ ->
                stderr
                |> should contain (defaultArg complete device.VerificationUri)

                stderr
                |> should contain $"Code: {device.UserCode}"

    /// Checks the manual browser instructions without opening a browser or listening for a callback.
    [<TestCase("Json")>]
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``failed browser launch shows the URL and reason on the expected stream`` (mode: string) =
        let url = "https://example.invalid/login"
        let reason = "No browser [test]"
        let stdout, stderr = captureLoginOutput mode (fun parsed -> Auth.writeBrowserPrompt parsed url reason)
        let prompt = if mode = "Normal" || mode = "Verbose" then stdout else stderr

        prompt
        |> should contain $"Open this URL in your browser to continue: {url}"

        prompt
        |> should contain $"Automatic launch failed: {reason}"

    /// Login returns a string, so a field selection must emit just the JSON error after either prompt.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``login keeps prompts and the signed in message out of selector errors`` (verbose: bool) =
        let device = deviceResponse None
        let url = "https://example.invalid/login"
        let reason = "No browser [test]"

        for useDevice in [ true; false ] do
            let exitCode, stdout, stderr =
                captureSelection verbose "Subject" (fun parsed ->
                    if useDevice then
                        Auth.writeDevicePrompt parsed device
                    else
                        Auth.writeBrowserPrompt parsed url reason

                    Auth.renderLoginSuccess parsed "test-login" (Some "test-user"))

            exitCode |> should equal -1
            use document = parseJsonOutput stdout

            document
                .RootElement
                .GetProperty("Error")
                .GetString()
            |> should contain "--select path 'Subject'"

            (stdout + stderr)
            |> should not' (contain "test-user")

            (stdout + stderr)
            |> should not' (contain device.DeviceCode)

            if useDevice then
                stderr |> should contain device.VerificationUri
                stderr |> should contain device.UserCode
            else
                stderr |> should contain url
                stderr |> should contain reason

    /// Selection must return a single JSON boolean, including false, or one JSON error for a missing field.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``token status keeps text out of selected values and selector errors`` (verbose: bool) =
        /// Reports the same synthetic invalid token for every field.
        let select field = captureSelection verbose field (fun parsed -> Auth.renderTokenStatus parsed "test-status" (Error "Invalid test token"))

        for field, expected in [ "Present", true; "Valid", false ] do
            let exitCode, stdout, stderr = select field
            exitCode |> should equal 0
            stderr |> should equal String.Empty
            use document = parseJsonOutput stdout

            document.RootElement.GetBoolean()
            |> should equal expected

        let exitCode, stdout, stderr = select "Missing"
        exitCode |> should equal -1
        stderr |> should equal String.Empty
        use document = parseJsonOutput stdout

        document
            .RootElement
            .GetProperty("Error")
            .GetString()
        |> should contain "--select path 'Missing'"

    /// Checks the JSON envelope for each outcome of the local token check, including explicit false values.
    [<Test>]
    let ``token status reports presence validity and errors without printing the token`` () =
        let token = "synthetic-token-never-print"
        let reason = "GRACE_TOKEN is invalid."

        for result, present, valid, error in
            [
                Ok None, false, false, None
                Ok(Some token), true, true, None
                Error reason, true, false, Some reason
            ] do
            let exitCode, stdout, stderr = captureAuthOutput "Json" (fun parsed -> Auth.renderTokenStatus parsed "test-status" result)
            exitCode |> should equal 0
            stderr |> should equal String.Empty
            stdout |> should not' (contain token)
            let value = assertAuthStatusJson stdout
            assertBooleanProperty value "Present" present
            assertBooleanProperty value "Valid" valid

            match error with
            | Some message ->
                value.GetProperty("Error").GetString()
                |> should equal message
            | None -> isMissingOrNull value "Error" |> should equal true

    /// Invalid tokens still produce a successful status report in the other output modes.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Silent")>]
    [<TestCase("Minimal")>]
    let ``token status keeps the existing text and exit code for an invalid token`` (mode: string) =
        let reason = "Invalid [test] token"
        let exitCode, stdout, stderr = captureAuthOutput mode (fun parsed -> Auth.renderTokenStatus parsed "test-status" (Error reason))
        exitCode |> should equal 0
        stderr |> should equal String.Empty

        if mode = "Normal" || mode = "Verbose" then
            stdout |> should contain "GRACE_TOKEN:"
            stdout |> should contain "GRACE_TOKEN valid:"

            stdout
            |> should contain $"GRACE_TOKEN error: {reason}"

            stdout
            |> should contain "Local token storage is disabled."
        else
            stdout |> should equal String.Empty

    /// Checks the fields scripts can discover before requesting token status.
    [<Test>]
    let ``token status schema describes the three status fields`` () =
        let identity = CommandOutputContract.commandIdentity [ "authenticate"; "token" ] "status"

        let entry =
            CommandOutputContract.tryFind identity
            |> Option.get

        use schema = JsonDocument.Parse(Grace.Shared.Utilities.serialize entry.ReturnValueContract.Schema)

        schema
            .RootElement
            .GetProperty("properties")
            .EnumerateObject()
        |> Seq.map (fun field -> field.Name)
        |> Set.ofSeq
        |> should equal (set [ "Present"; "Valid"; "Error" ])

    /// Asserts that serialized auth status json matches the expected contract.
    let private assertSerializedAuthStatusJson (status: Auth.AuthStatusOutput) =
        use document =
            JsonSerializer.Serialize(status, Constants.JsonSerializerOptions)
            |> parseJsonOutput

        document.RootElement.Clone()

    /// Builds the default authentication status context used by auth-status output assertions.
    let private defaultStatusContext now : Auth.AuthStatusContext =
        {
            GraceTokenPresent = false
            GraceTokenValid = false
            GraceTokenError = None
            GraceTokenFilePresent = false
            GraceTokenFileError = None
            M2mConfigured = false
            InteractiveConfigured = false
            InteractiveTokenPresent = false
            InteractiveExpiresAt = None
            InteractiveSubject = None
            SecureStoreAvailable = false
            SecureStoreError = None
            ConfigError = None
            Now = now
        }

    /// Verifies that try get access token returns error when auth is not configured.
    [<Test>]
    let ``tryGetAccessToken returns Error when auth is not configured`` () =
        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken None (fun () ->
                let result = Auth.tryGetAccessToken().GetAwaiter().GetResult()

                match result with
                | Ok _ -> Assert.Fail("Expected Error for missing auth configuration.")
                | Error _ -> ()))

    /// Verifies that try get access token prefers grace token env var.
    [<Test>]
    let ``tryGetAccessToken prefers GRACE_TOKEN env var`` () =
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                let result = Auth.tryGetAccessToken().GetAwaiter().GetResult()

                match result with
                | Ok (Some value) -> value |> should equal token
                | Ok None -> Assert.Fail("Expected GRACE_TOKEN to be returned.")
                | Error message -> Assert.Fail($"Unexpected error: {message}")))

    /// Verifies that try get access token rejects invalid grace token.
    [<Test>]
    let ``tryGetAccessToken rejects invalid GRACE_TOKEN`` () =
        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some "not-a-pat") (fun () ->
                let result = Auth.tryGetAccessToken().GetAwaiter().GetResult()

                match result with
                | Ok _ -> Assert.Fail("Expected Error for invalid GRACE_TOKEN.")
                | Error _ -> ()))

    /// Verifies that auth status human output writes authenticated banner before active source.
    [<Test>]
    let ``auth status human output writes authenticated banner before active source`` () =
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError =
                    runWithCapturedStdoutAndStderr [| "authenticate"
                                                      "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty

                let normalized = standardOut.Replace("\r\n", "\n")

                let authenticatedIndex = normalized.IndexOf("Authenticated")
                let activeSourceIndex = normalized.IndexOf("Active source:")
                let tokenIndex = normalized.IndexOf("GRACE_TOKEN:")

                authenticatedIndex
                |> should be (greaterThanOrEqualTo 0)

                activeSourceIndex
                |> should be (greaterThan authenticatedIndex)

                tokenIndex
                |> should be (greaterThan activeSourceIndex)

                normalized
                |> should contain "Environment (GRACE_TOKEN)"

                normalized |> should not' (contain token)))

    /// Verifies that auth status json emits structured authenticated return value.
    [<Test>]
    let ``auth status json emits structured authenticated return value`` () =
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError =
                    runWithCapturedStdoutAndStderr [| "--output"
                                                      "Json"
                                                      "authenticate"
                                                      "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty
                standardOut |> should not' (contain token)

                let returnValue = assertAuthStatusJson standardOut

                returnValue
                    .GetProperty("Authenticated")
                    .GetBoolean()
                |> should equal true

                returnValue.GetProperty("Status").GetString()
                |> should equal "Authenticated"

                returnValue
                    .GetProperty("ActiveSource")
                    .GetString()
                |> should equal "Environment (GRACE_TOKEN)"

                returnValue
                    .GetProperty("Sources")
                    .GetProperty("GraceToken")
                    .GetProperty("Valid")
                    .GetBoolean()
                |> should equal true

                returnValue
                    .GetProperty("Diagnostics")
                    .GetArrayLength()
                |> should equal 0

                isMissingOrNull returnValue "AccessTokenExpiresAt"
                |> should equal true

                isMissingOrNull returnValue "Subject"
                |> should equal true))

    /// Verifies that auth status json reports unauthenticated when no source is available.
    [<Test>]
    let ``auth status json reports unauthenticated when no source is available`` () =
        withoutAuthEnv (fun () ->
            /// Verifies that the CLI auth scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr [| "--output"
                                                  "Json"
                                                  "authenticate"
                                                  "status" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            let returnValue = assertAuthStatusJson standardOut

            assertBooleanProperty returnValue "Authenticated" false

            returnValue.GetProperty("Status").GetString()
            |> should equal "Not authenticated"

            returnValue
                .GetProperty("ActiveSource")
                .GetString()
            |> should equal "None"

            let sources = returnValue.GetProperty("Sources")
            let graceToken = sources.GetProperty("GraceToken")
            let graceTokenFile = sources.GetProperty("GraceTokenFile")
            let m2m = sources.GetProperty("M2m")
            let interactive = sources.GetProperty("Interactive")

            assertBooleanProperty graceToken "Present" false
            assertBooleanProperty graceToken "Valid" false
            assertBooleanProperty graceTokenFile "Present" false
            assertBooleanProperty graceTokenFile "Supported" false
            assertBooleanProperty m2m "Configured" false
            assertBooleanProperty interactive "Configured" false
            assertBooleanProperty interactive "TokenPresent" false
            assertBooleanProperty interactive "SecureStoreAvailable" false)

    /// Verifies that auth status json reports invalid grace token without leaking raw value.
    [<Test>]
    let ``auth status json reports invalid GRACE_TOKEN without leaking raw value`` () =
        let token = "not-a-pat-secret-value"

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError =
                    runWithCapturedStdoutAndStderr [| "--output"
                                                      "Json"
                                                      "authenticate"
                                                      "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty
                standardOut |> should not' (contain token)

                let returnValue = assertAuthStatusJson standardOut

                assertBooleanProperty returnValue "Authenticated" false

                returnValue
                    .GetProperty("ActiveSource")
                    .GetString()
                |> should equal "Environment (GRACE_TOKEN invalid)"

                let graceToken =
                    returnValue
                        .GetProperty("Sources")
                        .GetProperty("GraceToken")

                assertBooleanProperty graceToken "Present" true
                assertBooleanProperty graceToken "Valid" false

                returnValue
                    .GetProperty("Diagnostics")
                    .GetArrayLength()
                |> should be (greaterThan 0)))

    /// Verifies that auth status json reports configured m2 m as unverified and unauthenticated.
    [<Test>]
    let ``auth status json reports configured M2M as unverified and unauthenticated`` () =
        let m2mSecret = "m2m-client-secret-value"

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken None (fun () ->
                withEnv Constants.EnvironmentVariables.GraceAuthOidcAuthority (Some "https://tenant.example.com/") (fun () ->
                    withEnv Constants.EnvironmentVariables.GraceAuthOidcAudience (Some "https://api.example.com") (fun () ->
                        withEnv Constants.EnvironmentVariables.GraceAuthOidcM2mClientId (Some "m2m-client-id") (fun () ->
                            withEnv Constants.EnvironmentVariables.GraceAuthOidcM2mClientSecret (Some m2mSecret) (fun () ->
                                /// Verifies that the CLI auth scenario exits with the expected process status.
                                let exitCode, standardOut, standardError =
                                    runWithCapturedStdoutAndStderr [| "--output"
                                                                      "Json"
                                                                      "authenticate"
                                                                      "status" |]

                                exitCode |> should equal 0
                                standardError |> should equal String.Empty
                                standardOut |> should not' (contain m2mSecret)

                                let returnValue = assertAuthStatusJson standardOut

                                returnValue
                                    .GetProperty("Authenticated")
                                    .GetBoolean()
                                |> should equal false

                                returnValue.GetProperty("Status").GetString()
                                |> should equal "Not authenticated"

                                returnValue
                                    .GetProperty("ActiveSource")
                                    .GetString()
                                |> should equal "M2M (client credentials)"

                                returnValue
                                    .GetProperty("Sources")
                                    .GetProperty("M2m")
                                    .GetProperty("Configured")
                                    .GetBoolean()
                                |> should equal true

                                isMissingOrNull returnValue "AccessTokenExpiresAt"
                                |> should equal true

                                isMissingOrNull returnValue "Subject"
                                |> should equal true))))))

    /// Verifies that auth status json keeps stale interactive cache nested when grace token is active.
    [<Test>]
    let ``auth status json keeps stale interactive cache nested when GRACE_TOKEN is active`` () =
        let expiresAt = Instant.FromUtc(2024, 1, 1, 0, 0)
        let subject = "cached-user-1"

        let status =
            Auth.buildAuthStatus
                { defaultStatusContext (expiresAt.Plus(Duration.FromDays(30.0))) with
                    GraceTokenPresent = true
                    GraceTokenValid = true
                    InteractiveConfigured = true
                    InteractiveTokenPresent = true
                    SecureStoreAvailable = true
                    InteractiveExpiresAt = Some expiresAt
                    InteractiveSubject = Some subject
                }

        let returnValue = assertSerializedAuthStatusJson status

        returnValue
            .GetProperty("Authenticated")
            .GetBoolean()
        |> should equal true

        returnValue
            .GetProperty("ActiveSource")
            .GetString()
        |> should equal "Environment (GRACE_TOKEN)"

        isMissingOrNull returnValue "AccessTokenExpiresAt"
        |> should equal true

        isMissingOrNull returnValue "Subject"
        |> should equal true

        let interactive =
            returnValue
                .GetProperty("Sources")
                .GetProperty("Interactive")

        interactive
            .GetProperty("TokenPresent")
            .GetBoolean()
        |> should equal true

        interactive
            .GetProperty("AccessTokenExpiresAt")
            .GetString()
        |> should equal "2024-01-01T00:00:00Z"

        interactive.GetProperty("Subject").GetString()
        |> should equal subject

    /// Verifies that auth status json reports expired interactive cache as unauthenticated.
    [<Test>]
    let ``auth status json reports expired interactive cache as unauthenticated`` () =
        let expiresAt = Instant.FromUtc(2024, 1, 1, 0, 0)

        let status =
            Auth.buildAuthStatus
                { defaultStatusContext (expiresAt.Plus(Duration.FromDays(30.0))) with
                    InteractiveConfigured = true
                    InteractiveTokenPresent = true
                    SecureStoreAvailable = true
                    InteractiveExpiresAt = Some expiresAt
                    InteractiveSubject = Some "expired-user"
                }

        let returnValue = assertSerializedAuthStatusJson status

        returnValue
            .GetProperty("Authenticated")
            .GetBoolean()
        |> should equal false

        returnValue.GetProperty("Status").GetString()
        |> should equal "Not authenticated"

        returnValue
            .GetProperty("ActiveSource")
            .GetString()
        |> should equal "Interactive (cached token expired)"

        isMissingOrNull returnValue "AccessTokenExpiresAt"
        |> should equal true

        isMissingOrNull returnValue "Subject"
        |> should equal true

        returnValue
            .GetProperty("Sources")
            .GetProperty("Interactive")
            .GetProperty("AccessTokenExpiresAt")
            .GetString()
        |> should equal "2024-01-01T00:00:00Z"

    /// Verifies that auth status json promotes fresh interactive cache details when interactive is active.
    [<Test>]
    let ``auth status json promotes fresh interactive cache details when interactive is active`` () =
        let now = Instant.FromUtc(2024, 1, 1, 0, 0)
        let expiresAt = now.Plus(Duration.FromHours(2.0))
        let subject = "fresh-user"

        let status =
            Auth.buildAuthStatus
                { defaultStatusContext now with
                    InteractiveConfigured = true
                    InteractiveTokenPresent = true
                    SecureStoreAvailable = true
                    InteractiveExpiresAt = Some expiresAt
                    InteractiveSubject = Some subject
                }

        let returnValue = assertSerializedAuthStatusJson status

        returnValue
            .GetProperty("Authenticated")
            .GetBoolean()
        |> should equal true

        returnValue
            .GetProperty("ActiveSource")
            .GetString()
        |> should equal "Interactive (cached token)"

        returnValue
            .GetProperty("AccessTokenExpiresAt")
            .GetString()
        |> should equal "2024-01-01T02:00:00Z"

        returnValue.GetProperty("Subject").GetString()
        |> should equal subject

    /// Verifies that auth whoami reports empty unauthorized body without json parse exception.
    [<Test>]
    let ``auth whoami reports empty unauthorized body without json parse exception`` () =
        withoutAuthEnv (fun () ->
            withSingleHttpResponse 401 "Unauthorized" String.Empty (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError =
                    runWithCapturedStdoutAndStderr [| "--output"
                                                      "Verbose"
                                                      "authenticate"
                                                      "whoami" |]

                exitCode |> should not' (equal 0)
                standardOut |> should contain "401 Unauthorized"
                standardOut |> should contain "authenticate/me"

                standardOut
                |> should not' (contain "JsonException")

                standardOut
                |> should not' (contain "The input does not contain any JSON tokens")

                standardError |> should equal String.Empty))

    /// Verifies that auth token create reports empty unauthorized body without json parse exception.
    [<Test>]
    let ``auth token create reports empty unauthorized body without json parse exception`` () =
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                withSingleHttpResponse 401 "Unauthorized" String.Empty (fun () ->
                    /// Verifies that the CLI auth scenario exits with the expected process status.
                    let exitCode, standardOut, standardError =
                        runWithCapturedStdoutAndStderr [| "--output"
                                                          "Verbose"
                                                          "authenticate"
                                                          "token"
                                                          "create"
                                                          "--name"
                                                          "local-dev"
                                                          "--expires-in"
                                                          "30d" |]

                    exitCode |> should not' (equal 0)
                    standardOut |> should contain "401 Unauthorized"

                    standardOut
                    |> should contain "authenticate/token/create"

                    standardOut
                    |> should not' (contain "JsonException")

                    standardOut
                    |> should not' (contain "The input does not contain any JSON tokens")

                    standardError |> should equal String.Empty)))
