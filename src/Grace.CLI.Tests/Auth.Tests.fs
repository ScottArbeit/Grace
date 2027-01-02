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
open Microsoft.Identity.Client.Extensions.Msal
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
            let exitCode = TestUserDirectory.runMain args
            exitCode, standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            setAnsiConsoleOutput originalOut

    /// Parses json output for test assertions.
    let private parseJsonOutput (output: string) = output |> (fun value -> value.Trim()) |> JsonDocument.Parse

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

                    headerEnd <- received.ToArray().AsSpan().IndexOf(headerTerminator)

            if headerEnd >= 0 then
                let bytes = received.ToArray()
                let headerText = Encoding.ASCII.GetString(bytes, 0, headerEnd)

                /// Reads one request header value by case-insensitive name.
                let tryHeader (name: string) =
                    headerText.Split("\r\n")
                    |> Array.tryPick (fun line ->
                        let separator = line.IndexOf(':')

                        if
                            separator > 0
                            && line.Substring(0, separator).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
                        then
                            Some(line.Substring(separator + 1).Trim())
                        else
                            None)

                let bodyStart = headerEnd + headerTerminator.Length

                match tryHeader "Transfer-Encoding" with
                | Some encoding when encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase) ->
                    // A chunked body ends with the zero-length chunk followed by an empty trailer line.
                    let chunkedTerminator = Encoding.ASCII.GetBytes("0\r\n\r\n")

                    let mutable complete = received.ToArray().AsSpan(bodyStart).EndsWith(chunkedTerminator)

                    while not complete && streamOpen do
                        let! read = stream.ReadAsync(buffer, 0, buffer.Length)

                        if read = 0 then
                            streamOpen <- false
                        else
                            received.Write(buffer, 0, read)

                            complete <- received.ToArray().AsSpan(bodyStart).EndsWith(chunkedTerminator)
                | _ ->
                    let contentLength = tryHeader "Content-Length" |> Option.map int |> Option.defaultValue 0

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
                        let! client = listener.AcceptTcpClientAsync(cancellation.Token).AsTask()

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
                if configured then
                    configureServer uri

                let environment = if configured then None else Some uri

                withEnv Constants.EnvironmentVariables.GraceServerUri environment (fun () ->
                    let result =
                        Auth.tryGetOidcCliConfigFromServer "login"
                        |> fun request -> request.GetAwaiter().GetResult()

                    paths.ToArray() |> should equal [| "/authenticate/oidc/config" |]

                    Result.isError result |> should equal true

                    let config: Auth.OidcCliConfig = { Authority = "issuer"; Audience = "api"; ClientId = "cli"; RedirectPort = 1; Scopes = [] }

                    Auth.getTokenStoreNamespace config |> should equal $"issuer|api|cli|{uri}")))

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

    /// Runs real CLI processes against a stand-in server, in the current directory. Each answer is an HTTP status and a JSON body.
    /// The server records each request as its method, path and body.
    let private withCliProcesses (answer: string -> string -> int * string) action =
        let requests = Collections.Concurrent.ConcurrentQueue<string * string>()
        let listener, uri = ServerSelection.startListener ()

        let server =
            task {
                try
                    while listener.IsListening do
                        let! context = listener.GetContextAsync()
                        use reader = new StreamReader(context.Request.InputStream)
                        let! body = reader.ReadToEndAsync()
                        let route = context.Request.Url.AbsolutePath
                        requests.Enqueue($"{context.Request.HttpMethod} {route}", body)
                        let status, json = answer uri route
                        context.Response.StatusCode <- status
                        context.Response.ContentType <- "application/json"
                        context.Response.Close(Encoding.UTF8.GetBytes json, true)
                with
                // Stopping the listener ends the server.
                | :? HttpListenerException
                | :? ObjectDisposedException -> ()
            }

        /// Runs one command and returns its exit code and everything it printed. None leaves GRACE_SERVER_URI unset.
        let run (environmentUri: string option) arguments =
            let startInfo = ServerSelection.startInfo Environment.CurrentDirectory String.Empty arguments

            match environmentUri with
            | Some value -> startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- value
            | None ->
                startInfo.Environment.Remove Constants.EnvironmentVariables.GraceServerUri
                |> ignore

            // The sign-in settings must come from the server, not from the developer's environment.
            for name in
                [
                    Constants.EnvironmentVariables.GraceAuthOidcAuthority
                    Constants.EnvironmentVariables.GraceAuthOidcAudience
                    Constants.EnvironmentVariables.GraceAuthOidcCliClientId
                ] do
                startInfo.Environment.Remove name |> ignore

            use cli = Diagnostics.Process.Start startInfo
            let output = cli.StandardOutput.ReadToEndAsync()
            let error = cli.StandardError.ReadToEndAsync()

            if not (cli.WaitForExit(TimeSpan.FromSeconds 60.0)) then
                cli.Kill true
                cli.WaitForExit()
                Assert.Fail $"The command didn't exit: {output.Result}{error.Result}"

            cli.ExitCode, output.Result + error.Result

        try
            action uri run requests
        finally
            listener.Close()
            server.GetAwaiter().GetResult()

    /// Login asks the selected server for its sign-in settings and starts device sign-in with them. The stand-in identity provider
    /// refuses, so nobody signs in and no token is issued. Login opens secure storage first, which is a file in the throwaway
    /// profile on Windows but the developer's own keychain or keyring elsewhere.
    [<TestCase(true)>]
    [<TestCase(false)>]
    [<Platform("Win")>]
    let ``authenticate login starts sign-in through the configured server or the environment server outside a Repository`` (configured: bool) =
        let answer uri route =
            match route with
            | "/authenticate/oidc/config" ->
                let config: Grace.Types.Auth.OidcClientConfig = { Authority = $"{uri}/identity"; Audience = "stand-in-api"; CliClientId = "stand-in-cli" }
                200, Utilities.serialize (GraceReturnValue.Create config "login")
            | _ -> 403, """{"error":"access_denied","error_description":"The stand-in refuses every sign-in."}"""

        withServerSelection (fun () ->
            withCliProcesses answer (fun uri run requests ->
                if configured then
                    configureServer uri

                let exitCode, output = run (if configured then None else Some uri) [ "authenticate"; "login"; "--auth"; "device" ]

                Assert.That(requests |> Seq.map fst, Is.EqualTo [ "GET /authenticate/oidc/config"; "POST /identity/oauth/device/code" ], output)

                Assert.That(requests |> Seq.last |> snd, Does.StartWith "client_id=stand-in-cli&audience=stand-in-api&")
                Assert.That(exitCode, Is.Not.Zero, output)
                Assert.That(output, Does.Contain "access_denied")))

    /// The stand-in answers with made-up token records, so this shows where the commands go, not that Grace Server accepts them.
    [<Test>]
    let ``authenticate token create, list and revoke use the configured server`` () =
        let tokenId = Guid.NewGuid()

        let summary: PersonalAccessToken.PersonalAccessTokenSummary =
            { TokenId = tokenId; Name = "stand-in"; CreatedAt = Instant.FromUtc(2027, 1, 1, 0, 0); ExpiresAt = None; LastUsedAt = None; RevokedAt = None }

        let answer _ route =
            match route with
            | "/authenticate/token/create" ->
                let created: PersonalAccessToken.PersonalAccessTokenCreated = { Token = "made-up"; Summary = summary }
                200, Utilities.serialize (GraceReturnValue.Create created "token")
            | "/authenticate/token/list" -> 200, Utilities.serialize (GraceReturnValue.Create [ summary ] "token")
            | "/authenticate/token/revoke" -> 200, Utilities.serialize (GraceReturnValue.Create summary "token")
            | _ -> 404, "{}"

        withServerSelection (fun () ->
            withCliProcesses answer (fun uri run requests ->
                configureServer uri

                for arguments in [ [ "create"; "--name"; "stand-in" ]; [ "list" ]; [ "revoke"; string tokenId ] ] do
                    let exitCode, output = run None ("authenticate" :: "token" :: arguments)
                    Assert.That(exitCode, Is.Zero, output)

                Assert.That(
                    requests |> Seq.map fst,
                    Is.EqualTo
                        [
                            "POST /authenticate/token/create"
                            "POST /authenticate/token/list"
                            "POST /authenticate/token/revoke"
                        ]
                )

                Assert.That(requests |> Seq.last |> snd, Does.Contain(string tokenId))))

    /// Checks the serialized result after the environment changes during Watch.
    [<TestCase(" https://override.example.test/grace ", "https://override.example.test/grace")>]
    [<TestCase(" ", "https://configured.example.test")>]
    let ``Watch JSON reports the server used for notifications`` (environment: string, expected: string) =
        withServerSelection (fun () ->
            configureServer "https://configured.example.test"

            withEnv Constants.EnvironmentVariables.GraceServerUri (Some environment) (fun () ->
                let server, notifications = Watch.resolveWatchServer ()

                notifications.AbsoluteUri |> should equal $"{expected}/notifications"

                withEnv Constants.EnvironmentVariables.GraceServerUri None (fun () ->
                    let dto = Watch.watchResult server true true "done"
                    use json = JsonDocument.Parse(JsonSerializer.Serialize(dto, Constants.JsonSerializerOptions))

                    json.RootElement.GetProperty("ServerUri").GetString() |> should equal expected)))

    /// Asserts that auth status json matches the expected contract.
    let private assertAuthStatusJson (output: string) =
        use document = parseJsonOutput output

        document.RootElement.GetProperty("ReturnValue").Clone()

    /// Determines whether missing or null for test assertions.
    let private isMissingOrNull (root: JsonElement) (name: string) =
        match root.TryGetProperty(name) with
        | false, _ -> true
        | true, property -> property.ValueKind = JsonValueKind.Null

    /// Asserts that boolean property matches the expected contract.
    let private assertBooleanProperty (root: JsonElement) (name: string) (expected: bool) =
        /// Tracks property changes so this scenario can assert the resulting side effect explicitly.
        let mutable property = Unchecked.defaultof<JsonElement>

        root.TryGetProperty(name, &property) |> should equal true

        (property.ValueKind = JsonValueKind.True
         || property.ValueKind = JsonValueKind.False)
        |> should equal true

        property.GetBoolean() |> should equal expected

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
                | Ok(Some value) -> value |> should equal token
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
                let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "authenticate"; "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty

                let normalized = standardOut.Replace("\r\n", "\n")

                let authenticatedIndex = normalized.IndexOf("Authenticated")
                let activeSourceIndex = normalized.IndexOf("Active source:")
                let tokenIndex = normalized.IndexOf("GRACE_TOKEN:")

                authenticatedIndex |> should be (greaterThanOrEqualTo 0)

                activeSourceIndex |> should be (greaterThan authenticatedIndex)

                tokenIndex |> should be (greaterThan activeSourceIndex)

                normalized |> should contain "Environment (GRACE_TOKEN)"

                normalized |> should not' (contain token)))

    /// Verifies that auth status json emits structured authenticated return value.
    [<Test>]
    let ``auth status json emits structured authenticated return value`` () =
        let token = PersonalAccessToken.formatToken "user-1" (Guid.NewGuid()) (Array.zeroCreate 32)

        clearOidcEnv (fun () ->
            withEnv Constants.EnvironmentVariables.GraceToken (Some token) (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "authenticate"; "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty
                standardOut |> should not' (contain token)

                let returnValue = assertAuthStatusJson standardOut

                returnValue.GetProperty("Authenticated").GetBoolean() |> should equal true

                returnValue.GetProperty("Status").GetString() |> should equal "Authenticated"

                returnValue.GetProperty("ActiveSource").GetString()
                |> should equal "Environment (GRACE_TOKEN)"

                returnValue.GetProperty("Sources").GetProperty("GraceToken").GetProperty("Valid").GetBoolean()
                |> should equal true

                returnValue.GetProperty("Diagnostics").GetArrayLength() |> should equal 0

                isMissingOrNull returnValue "AccessTokenExpiresAt" |> should equal true

                isMissingOrNull returnValue "Subject" |> should equal true))

    /// Verifies that auth status json reports unauthenticated when no source is available.
    [<Test>]
    let ``auth status json reports unauthenticated when no source is available`` () =
        withoutAuthEnv (fun () ->
            /// Verifies that the CLI auth scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "authenticate"; "status" |]

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            let returnValue = assertAuthStatusJson standardOut

            assertBooleanProperty returnValue "Authenticated" false

            returnValue.GetProperty("Status").GetString()
            |> should equal "Not authenticated"

            returnValue.GetProperty("ActiveSource").GetString() |> should equal "None"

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
                let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "authenticate"; "status" |]

                exitCode |> should equal 0
                standardError |> should equal String.Empty
                standardOut |> should not' (contain token)

                let returnValue = assertAuthStatusJson standardOut

                assertBooleanProperty returnValue "Authenticated" false

                returnValue.GetProperty("ActiveSource").GetString()
                |> should equal "Environment (GRACE_TOKEN invalid)"

                let graceToken = returnValue.GetProperty("Sources").GetProperty("GraceToken")

                assertBooleanProperty graceToken "Present" true
                assertBooleanProperty graceToken "Valid" false

                returnValue.GetProperty("Diagnostics").GetArrayLength()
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
                                    runWithCapturedStdoutAndStderr [| "--output"; "Json"; "authenticate"; "status" |]

                                exitCode |> should equal 0
                                standardError |> should equal String.Empty
                                standardOut |> should not' (contain m2mSecret)

                                let returnValue = assertAuthStatusJson standardOut

                                returnValue.GetProperty("Authenticated").GetBoolean() |> should equal false

                                returnValue.GetProperty("Status").GetString()
                                |> should equal "Not authenticated"

                                returnValue.GetProperty("ActiveSource").GetString()
                                |> should equal "M2M (client credentials)"

                                returnValue.GetProperty("Sources").GetProperty("M2m").GetProperty("Configured").GetBoolean()
                                |> should equal true

                                isMissingOrNull returnValue "AccessTokenExpiresAt" |> should equal true

                                isMissingOrNull returnValue "Subject" |> should equal true))))))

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

        returnValue.GetProperty("Authenticated").GetBoolean() |> should equal true

        returnValue.GetProperty("ActiveSource").GetString()
        |> should equal "Environment (GRACE_TOKEN)"

        isMissingOrNull returnValue "AccessTokenExpiresAt" |> should equal true

        isMissingOrNull returnValue "Subject" |> should equal true

        let interactive = returnValue.GetProperty("Sources").GetProperty("Interactive")

        interactive.GetProperty("TokenPresent").GetBoolean() |> should equal true

        interactive.GetProperty("AccessTokenExpiresAt").GetString()
        |> should equal "2024-01-01T00:00:00Z"

        interactive.GetProperty("Subject").GetString() |> should equal subject

    /// Passes the saved sign-in read result to the command's status builder.
    let private statusFromRead (bundle: Auth.TokenBundle option, error: string option) graceTokenValid =
        Auth.buildAuthStatus
            { defaultStatusContext (Instant.FromUtc(2024, 1, 1, 0, 0)) with
                GraceTokenPresent = graceTokenValid
                GraceTokenValid = graceTokenValid
                InteractiveConfigured = true
                InteractiveTokenPresent = bundle.IsSome
                SecureStoreAvailable = error.IsNone
                SecureStoreError = error
            }

    /// Supplies synthetic bytes or exceptions without opening a token store.
    let private savedSignInStatus read graceTokenValid = statusFromRead (Auth.readSavedSignIn read) graceTokenValid

    /// MSAL can return an empty array when Windows denies a read of an existing cache.
    [<TestCase(FileShare.None)>]
    [<TestCase(FileShare.ReadWrite)>]
    [<Platform("Win")>]
    let ``authenticate status distinguishes a locked Windows cache from an absent or empty cache`` (sharing: FileShare) =
        task {
            let scratch = Directory.CreateTempSubdirectory("grace-status-")

            try
                let properties = StorageCreationPropertiesBuilder("synthetic.bin", scratch.FullName).Build()
                let! helper = MsalCacheHelper.CreateAsync(properties, null)
                let path = properties.CacheFilePath

                /// Exercise the same Windows read and status decisions as the command.
                let status valid = statusFromRead (Auth.readSavedSignInForStatus properties helper) valid

                (status false).Status |> should equal "Not authenticated"
                File.WriteAllBytes(path, Array.empty)
                (status false).Status |> should equal "Not authenticated"
                File.WriteAllText(path, "synthetic-token")
                use _locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, sharing)
                let result = status false
                result.Status |> should equal "Unable to determine sign-in status"
                result.Authenticated.IsNone |> should equal true
                result.Sources.Interactive.TokenPresent.IsNone |> should equal true

                result.Diagnostics
                |> Array.map _.Message
                |> should equal [| "An I/O error prevented reading the saved sign-in." |]

                let json = (assertSerializedAuthStatusJson result).GetRawText()
                json.Contains("synthetic-token") |> should equal false
                json.Contains("synthetic.bin") |> should equal false
                json.Contains(scratch.Name) |> should equal false
                (status true).Authenticated |> should equal (Some true)
            finally
                scratch.Delete(true)
        }

    /// A failed read must explain why the sign-in state is unknown without echoing private details.
    [<TestCase("denied", "Access to the saved sign-in was denied.")>]
    [<TestCase("io", "An I/O error prevented reading the saved sign-in.")>]
    [<TestCase("invalid", "The saved sign-in has an invalid format.")>]
    [<TestCase("null", "The saved sign-in has an invalid format.")>]
    [<TestCase("other", "Secure storage could not read the saved sign-in.")>]
    let ``authenticate status reports saved sign-in read failures safely`` (failure: string, reason: string) =
        let details = "synthetic-token C:\\private\\cache"

        let status =
            savedSignInStatus
                (fun () ->
                    match failure with
                    | "denied" -> raise (UnauthorizedAccessException(details))
                    | "io" -> raise (IOException(details))
                    | "invalid" -> Encoding.UTF8.GetBytes(details)
                    | "null" -> Encoding.UTF8.GetBytes("null")
                    | _ -> raise (InvalidOperationException(details)))
                false

        status.Status |> should equal "Unable to determine sign-in status"
        status.Authenticated.IsNone |> should equal true
        status.Sources.Interactive.TokenPresent.IsNone |> should equal true
        status.Sources.Interactive.Error |> should equal (Some reason)
        status.Diagnostics |> Array.map _.Message |> should equal [| reason |]
        let json = (assertSerializedAuthStatusJson status).GetRawText()
        json.Contains("synthetic-token") |> should equal false
        json.Contains("private") |> should equal false

    /// An empty store still means there is no cached sign-in.
    [<Test>]
    let ``authenticate status preserves an empty saved sign-in`` () =
        for bytes in [ null; Array.empty<byte> ] do
            let status = savedSignInStatus (fun () -> bytes) false
            status.Status |> should equal "Not authenticated"
            status.Authenticated |> should equal (Some false)
            status.ActiveSource |> should equal "Interactive (no cached token)"
            status.Sources.Interactive.TokenPresent |> should equal (Some false)
            status.Diagnostics.Length |> should equal 0

    /// A saved sign-in read failure does not override a valid environment token.
    [<Test>]
    let ``authenticate status keeps the environment token active when the saved sign-in read fails`` () =
        let status = savedSignInStatus (fun () -> raise (IOException())) true
        status.Authenticated |> should equal (Some true)
        status.ActiveSource |> should equal "Environment (GRACE_TOKEN)"
        status.Sources.Interactive.Error.IsSome |> should equal true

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

        returnValue.GetProperty("Authenticated").GetBoolean() |> should equal false

        returnValue.GetProperty("Status").GetString()
        |> should equal "Not authenticated"

        returnValue.GetProperty("ActiveSource").GetString()
        |> should equal "Interactive (cached token expired)"

        isMissingOrNull returnValue "AccessTokenExpiresAt" |> should equal true

        isMissingOrNull returnValue "Subject" |> should equal true

        returnValue.GetProperty("Sources").GetProperty("Interactive").GetProperty("AccessTokenExpiresAt").GetString()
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

        returnValue.GetProperty("Authenticated").GetBoolean() |> should equal true

        returnValue.GetProperty("ActiveSource").GetString()
        |> should equal "Interactive (cached token)"

        returnValue.GetProperty("AccessTokenExpiresAt").GetString()
        |> should equal "2024-01-01T02:00:00Z"

        returnValue.GetProperty("Subject").GetString() |> should equal subject

    /// Verifies that auth whoami reports empty unauthorized body without json parse exception.
    [<Test>]
    let ``auth whoami reports empty unauthorized body without json parse exception`` () =
        withoutAuthEnv (fun () ->
            withSingleHttpResponse 401 "Unauthorized" String.Empty (fun () ->
                /// Verifies that the CLI auth scenario exits with the expected process status.
                let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Verbose"; "authenticate"; "whoami" |]

                exitCode |> should not' (equal 0)
                standardOut |> should contain "401 Unauthorized"
                standardOut |> should contain "authenticate/me"

                standardOut |> should not' (contain "JsonException")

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
                        runWithCapturedStdoutAndStderr
                            [|
                                "--output"
                                "Verbose"
                                "authenticate"
                                "token"
                                "create"
                                "--name"
                                "local-dev"
                                "--expires-in"
                                "30d"
                            |]

                    exitCode |> should not' (equal 0)
                    standardOut |> should contain "401 Unauthorized"

                    standardOut |> should contain "authenticate/token/create"

                    standardOut |> should not' (contain "JsonException")

                    standardOut
                    |> should not' (contain "The input does not contain any JSON tokens")

                    standardError |> should equal String.Empty)))
