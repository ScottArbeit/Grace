namespace Grace.Server.Tests

open Grace.Shared
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Reflection
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Grace.Types.Common
open Grace.Types
open FSharp.Control
open Grace.Shared.Validation.Errors

/// Groups shared helpers for common.
module Common =
    let okResult: Result<unit, TestError> = Result.Ok()
    let errorResult: Result<unit, TestError> = Result.Error TestError.TestFailed

    /// Tries to resolve get guid property without failing the caller.
    let tryGetGuidProperty (value: obj) =
        let mutable parsed = Guid.Empty

        match value with
        | :? Guid as guid -> Some guid
        | :? string as text when Guid.TryParse(text, &parsed) -> Some parsed
        | :? JsonElement as element ->
            if element.ValueKind = JsonValueKind.String then
                let text = element.GetString()
                if Guid.TryParse(text, &parsed) then Some parsed else None
            else
                None
        | _ -> None

    /// Requires guid property and fails the test when missing.
    let requireGuidProperty (name: string) (value: obj) =
        match tryGetGuidProperty value with
        | Some guid -> guid
        | None -> failwith $"Property '{name}' was not a GUID value."

    /// Writes one #1197 receipt line the way AspireTestHost's progress lines are written: to NUnit's progress stream and
    /// to standard error, which dotnet test's console output shows for a passing test, so a Validate Full log prints it.
    /// Callers pass only fixed-format messages built from literals, labels, and counts; never process output, paths,
    /// URLs, identifiers, or timestamps.
    let writeProgressReceipt (message: string) =
        let receipt = $"Grace.Server.Tests progress: #1197 receipt {message}"
        TestContext.Progress.WriteLine(receipt)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(receipt)
        Console.Error.Flush()

/// Groups shared helpers for services.
module Services =
    [<Literal>]
    let numberOfRepositories = 3

    /// Index of the fixture-owned Repository reserved for the Assign hash-prefix tests. It sits after the shared
    /// Repositories, so shared-Repository picks never reach it, and the fixture creates and deletes it with them.
    [<Literal>]
    let assignPrefixRepositoryIndex = numberOfRepositories

    let rnd = Random.Shared

    let mutable App: Aspire.Hosting.DistributedApplication option = None
    /// Retains the full shared Aspire host contract for focused durable-state assertions.
    let mutable HostState: TestHostState option = None
    let mutable Client: HttpClient = Unchecked.defaultof<HttpClient>

    let mutable ownerId = String.Empty
    let mutable organizationId = String.Empty
    let mutable repositoryIds: string [] = Array.empty
    let mutable repositoryDefaultBranchIds: string [] = Array.empty

    let mutable serviceBusConnectionString = String.Empty
    let mutable serviceBusTopic = String.Empty
    let mutable serviceBusServerSubscription = String.Empty
    let mutable serviceBusTestSubscription = String.Empty
    let mutable graceServerBaseAddress = String.Empty
    let mutable testUserId = String.Empty
    let mutable testUserClaims: string list = []

    /// Defines log to test console behavior for the surrounding tests used by the server integration general scenario.
    let logToTestConsole (message: string) =
        TestContext.Progress.WriteLine(message)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(message)
        Console.Error.Flush()

    /// Gets approximate test count from the running test server.
    let getApproximateTestCount () =
        Assembly.GetExecutingAssembly().GetTypes()
        |> Seq.collect (fun testType ->
            testType.GetMethods(
                BindingFlags.Instance
                ||| BindingFlags.Static
                ||| BindingFlags.Public
                ||| BindingFlags.NonPublic
            ))
        |> Seq.filter (fun methodInfo ->
            methodInfo
                .GetCustomAttributes(
                    typeof<TestAttribute>,
                    true
                )
                .Length > 0)
        |> Seq.length

    /// Creates a client for the test user that counts the connections it opens, so a test can prove that its
    /// requests shared one connection: a client quietly reconnects after a server drops a connection.
    let createConnectionCountingClient () =
        let opened = ref 0
        let handler = new SocketsHttpHandler(MaxConnectionsPerServer = 1)

        handler.ConnectCallback <-
            Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<IO.Stream>> (fun context cancellationToken ->
                Interlocked.Increment(&opened.contents) |> ignore

                ValueTask<IO.Stream>(
                    task {
                        let socket = new Sockets.Socket(Sockets.SocketType.Stream, Sockets.ProtocolType.Tcp, NoDelay = true)

                        try
                            do! socket.ConnectAsync(context.DnsEndPoint, cancellationToken)
                            return new Sockets.NetworkStream(socket, ownsSocket = true) :> IO.Stream
                        with
                        | ex ->
                            socket.Dispose()

                            Runtime
                                .ExceptionServices
                                .ExceptionDispatchInfo
                                .Capture(ex)
                                .Throw()

                            return Unchecked.defaultof<IO.Stream>
                    }
                ))

        let client = new HttpClient(handler, BaseAddress = Client.BaseAddress)
        client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)
        client, (fun () -> Volatile.Read(&opened.contents))

open Services

/// Defines the setup and teardown for all tests in the Grace.Server.Tests namespace.
///
/// Every fixture shares one Grace.Server and the owner, organization, and repositories created here. A fixture runs
/// `Parallelizable(ParallelScope.Self)` when another fixture's result can't depend on what it writes. A fixture or test
/// stays `NonParallelizable` when it uses state the whole run shares: the Service Bus test subscription (its receivers
/// delete what they read), a Grace.Server or Redis restart, the paused reminder service, the description-clear test
/// gate, an injected storage fault that another test's writes could trigger, a toggle on a shared Branch, the promotion
/// rules on a shared Branch (approval policies, validation sets, policy snapshots, and the promotion sets they gate), or
/// this process's SDK and CLI state (current directory, SDK configuration and token provider, Watch's registration). A
/// fault scoped to a repository only one test writes, such as the lost storage acknowledgement, doesn't count.
[<SetUpFixture>]
type Setup() =

    /// Resets shared test state before each integration test.
    [<OneTimeSetUp>]
    member public _.Setup() =
        task {
            let approximateTestCount = getApproximateTestCount ()

            logToTestConsole "Grace.Server.Tests progress: setup starting."
            logToTestConsole $"Grace.Server.Tests progress: approximately {approximateTestCount} tests will start after setup."
            logToTestConsole "Starting Aspire test host..."

            testUserId <- $"{Guid.NewGuid()}"
            let! hostState = AspireTestHost.startAsync testUserId
            logToTestConsole "Grace.Server.Tests progress: Aspire setup ready."

            App <- Some hostState.App
            HostState <- Some hostState
            Client <- hostState.Client
            graceServerBaseAddress <- hostState.GraceServerBaseAddress
            serviceBusConnectionString <- hostState.ServiceBusConnectionString
            serviceBusTopic <- hostState.ServiceBusTopic
            serviceBusServerSubscription <- hostState.ServiceBusServerSubscription
            serviceBusTestSubscription <- hostState.ServiceBusTestSubscription
            testUserClaims <- [ "engineering"; "contributors" ]

            Client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)

            logToTestConsole "Grace.Server.Tests progress: shared fixture data setup starting."
            logToTestConsole $"Grace.Server base address: {graceServerBaseAddress}"

            logToTestConsole
                $"Service Bus topic: {serviceBusTopic}; subscription: {serviceBusServerSubscription}; test subscription: {serviceBusTestSubscription}"


            let! drained = AspireTestHost.drainServiceBusAsync hostState

            if drained > 0 then
                logToTestConsole $"Drained {drained} message(s) from Service Bus test subscription before tests."

            let correlationId = generateCorrelationId ()

            ownerId <- $"{Guid.NewGuid()}"
            let ownerName = $"TestOwner{rnd.Next(65535):X4}"

            let ownerParameters = Parameters.Owner.CreateOwnerParameters()
            ownerParameters.OwnerId <- ownerId
            ownerParameters.OwnerName <- ownerName
            ownerParameters.CorrelationId <- correlationId

            let! ownerResponse = Client.PostAsync("/owner/create", createJsonContent ownerParameters)

            if ownerResponse.IsSuccessStatusCode then
                logToTestConsole $"Owner {ownerParameters.OwnerName} created successfully."
            else
                let! content = ownerResponse.Content.ReadAsStringAsync()
                Assert.That(content.Length, Is.GreaterThan(0))
                let error = deserialize<GraceError> content
                logToTestConsole $"StatusCode: {ownerResponse.StatusCode}; Content: {error}"

            ownerResponse.EnsureSuccessStatusCode() |> ignore

            let getOwnerParameters = Parameters.Owner.GetOwnerParameters()
            getOwnerParameters.OwnerId <- ownerId
            getOwnerParameters.CorrelationId <- correlationId

            let! getOwnerResponse = Client.PostAsync("/owner/get", createJsonContent getOwnerParameters)

            getOwnerResponse.EnsureSuccessStatusCode()
            |> ignore

            let! getOwnerReturnValue = deserializeContent<GraceReturnValue<Owner.OwnerDto>> getOwnerResponse
            Assert.That(getOwnerReturnValue.ReturnValue.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))
            Assert.That(getOwnerReturnValue.ReturnValue.OwnerName, Is.EqualTo(ownerName))

            let! _ = AspireTestHost.waitForOwnerCreatedEventAsync hostState ownerId
            logToTestConsole $"Owner Created event observed on Service Bus test subscription for {ownerId}."

            organizationId <- $"{Guid.NewGuid()}"
            // The shared Repositories plus the one reserved for the Assign hash-prefix tests.
            repositoryIds <- Array.init (numberOfRepositories + 1) (fun _ -> $"{Guid.NewGuid()}")
            repositoryDefaultBranchIds <- Array.zeroCreate (numberOfRepositories + 1)

            let organizationParameters = Parameters.Organization.CreateOrganizationParameters()
            organizationParameters.OwnerId <- ownerId
            organizationParameters.OrganizationId <- organizationId
            organizationParameters.OrganizationName <- $"TestOrganization{rnd.Next(65535):X4}"
            organizationParameters.CorrelationId <- correlationId

            let! organizationResponse = Client.PostAsync("/organization/create", createJsonContent organizationParameters)

            if organizationResponse.IsSuccessStatusCode then
                logToTestConsole $"Organization {organizationParameters.OrganizationName} created successfully."
            else
                let! content = organizationResponse.Content.ReadAsStringAsync()
                Assert.That(content.Length, Is.GreaterThan(0))
                let error = deserialize<GraceError> content
                logToTestConsole $"StatusCode: {organizationResponse.StatusCode}; Content: {error}"

            organizationResponse.EnsureSuccessStatusCode()
            |> ignore

            do!
                Parallel.ForEachAsync(
                    Array.indexed repositoryIds,
                    Constants.ParallelOptions,
                    (fun repositoryInfo ct ->
                        /// Defines repository index behavior for the surrounding tests used by the server integration general scenario.
                        let repositoryIndex, repositoryId = repositoryInfo

                        ValueTask(
                            task {
                                let repositoryParameters = Parameters.Repository.CreateRepositoryParameters()
                                repositoryParameters.OwnerId <- ownerId
                                repositoryParameters.OrganizationId <- organizationId
                                repositoryParameters.RepositoryId <- repositoryId
                                repositoryParameters.RepositoryName <- $"TestRepository{rnd.Next():X8}"
                                repositoryParameters.CorrelationId <- correlationId

                                let! response = Client.PostAsync("/repository/create", createJsonContent repositoryParameters)

                                if response.IsSuccessStatusCode then
                                    logToTestConsole $"Repository {repositoryParameters.RepositoryName} created successfully."
                                else
                                    let! content = response.Content.ReadAsStringAsync()
                                    Assert.That(content.Length, Is.GreaterThan(0))
                                    let error = deserialize<GraceError> content
                                    logToTestConsole $"StatusCode: {response.StatusCode}; Content: {error}"

                                response.EnsureSuccessStatusCode() |> ignore

                                let! returnValue = deserializeContent<GraceReturnValue<string>> response
                                let branchId = Common.requireGuidProperty (nameof BranchId) returnValue.Properties[nameof BranchId]
                                repositoryDefaultBranchIds[repositoryIndex] <- $"{branchId}"
                            }
                        ))
                )

            logToTestConsole $"Grace.Server.Tests progress: shared fixture data ready; approximately {approximateTestCount} tests starting."
        }

    /// Verifies the teardown scenario.
    [<OneTimeTearDown>]
    member public _.Teardown() =
        task {
            logToTestConsole "Grace.Server.Tests progress: tests concluded; teardown starting."

            let correlationId = generateCorrelationId ()
            /// Defines log cleanup failure behavior for the surrounding tests used by the server integration general scenario.
            let logCleanupFailure (label: string) (detail: string) = logToTestConsole $"Cleanup {label} failed: {detail}"

            let cleanupEnabled =
                /// Determines whether truthy environment value for test-host decisions.
                let isTruthyEnvironmentValue (value: string) =
                    value.Equals("1", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase)

                match Environment.GetEnvironmentVariable("GRACE_TEST_SERVER_CLEANUP") with
                | value when not (String.IsNullOrWhiteSpace value) -> isTruthyEnvironmentValue value
                | _ ->
                    match Environment.GetEnvironmentVariable("GRACE_TEST_CLEANUP") with
                    | value when not (String.IsNullOrWhiteSpace value) -> isTruthyEnvironmentValue value
                    | _ -> false

            /// Tries to resolve post without failing the caller.
            let tryPost (label: string) (path: string) (content: HttpContent) =
                task {
                    try
                        use cts = new CancellationTokenSource(TimeSpan.FromSeconds(15.0))
                        let! response = Client.PostAsync(path, content, cts.Token)

                        if response.IsSuccessStatusCode then
                            ()
                        else
                            let! body = response.Content.ReadAsStringAsync()
                            logCleanupFailure label $"StatusCode: {response.StatusCode}; Content: {body}"
                    with
                    | ex -> logCleanupFailure label ex.Message
                }

            if cleanupEnabled then
                try
                    if not <| String.IsNullOrWhiteSpace ownerId then
                        if repositoryIds.Length > 0 then
                            for repositoryId in repositoryIds do
                                let repositoryDeleteParameters = Parameters.Repository.DeleteRepositoryParameters()

                                repositoryDeleteParameters.OwnerId <- ownerId
                                repositoryDeleteParameters.OrganizationId <- organizationId
                                repositoryDeleteParameters.RepositoryId <- repositoryId
                                repositoryDeleteParameters.DeleteReason <- "Deleting test repository"
                                repositoryDeleteParameters.CorrelationId <- correlationId
                                repositoryDeleteParameters.Force <- true

                                do! tryPost $"repository {repositoryId}" "/repository/delete" (createJsonContent repositoryDeleteParameters)

                        if not <| String.IsNullOrWhiteSpace organizationId then
                            let organizationDeleteParameters = Parameters.Organization.DeleteOrganizationParameters()

                            organizationDeleteParameters.OwnerId <- ownerId
                            organizationDeleteParameters.OrganizationId <- organizationId
                            organizationDeleteParameters.DeleteReason <- "Deleting test organization"
                            organizationDeleteParameters.CorrelationId <- correlationId
                            organizationDeleteParameters.Force <- true

                            do! tryPost $"organization {organizationId}" "/organization/delete" (createJsonContent organizationDeleteParameters)

                        let ownerDeleteParameters = Parameters.Owner.DeleteOwnerParameters()
                        ownerDeleteParameters.OwnerId <- ownerId
                        ownerDeleteParameters.DeleteReason <- "Deleting test owner"
                        ownerDeleteParameters.CorrelationId <- generateCorrelationId ()
                        ownerDeleteParameters.Force <- true

                        do! tryPost $"owner {ownerId}" "/owner/delete" (createJsonContent ownerDeleteParameters)
                with
                | ex -> logCleanupFailure "cleanup" ex.Message
            else
                logToTestConsole "Skipping server-side cleanup (set GRACE_TEST_SERVER_CLEANUP=1 to enable)."

            if not (isNull Client) then Client.Dispose()

            do! AspireTestHost.stopAsync HostState

            logToTestConsole "Grace.Server.Tests progress: teardown concluded."

        }

/// Captures general values used by the test suite.
[<Parallelizable(ParallelScope.All)>]
type General() =

    /// Verifies the root path returns value scenario.
    [<Test>]
    member public _.RootPathReturnsValue() =
        task {
            let correlationId = generateCorrelationId ()
            use request = new HttpRequestMessage(HttpMethod.Get, "/")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)

            let! response = Services.Client.SendAsync(request)
            let! content = response.Content.ReadAsStringAsync()
            Console.WriteLine($"{content}")
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("text/html"))
            Assert.That(response.Headers.Contains(Constants.CorrelationIdHeaderKey), Is.True)

            Assert.That(
                response.Headers.GetValues(Constants.CorrelationIdHeaderKey)
                |> Seq.head,
                Is.EqualTo(correlationId)
            )

            Assert.That(content, Does.Contain("Grace"))
        }

    /// A caller that lists compressed encodings gets a large JSON reply compressed, and every other caller gets the
    /// same JSON with its length. A small reply is never compressed, even when the server doesn't send its length.
    [<Test>]
    member public _.LargeJsonRepliesAreCompressedOnlyForCallersThatAsk() =
        task {
            use client =
                new HttpClient(new SocketsHttpHandler(AutomaticDecompression = DecompressionMethods.None), true, BaseAddress = Services.Client.BaseAddress)

            client.DefaultRequestHeaders.Add("x-grace-user-id", Services.testUserId)

            /// The Content-Length header the server sent, if any. The typed property would measure a body that has
            /// already been read and report that instead.
            let sentLength (response: HttpResponseMessage) =
                match response.Content.Headers.NonValidated.TryGetValues "Content-Length" with
                | true, values -> Some(values.ToString())
                | _ -> None

            /// Reads a route and returns the reply, the length the server sent, and the body bytes exactly as they arrived.
            let get (path: string) (acceptEncoding: string) =
                task {
                    use request = new HttpRequestMessage(HttpMethod.Get, path)
                    request.Headers.Add(Constants.CorrelationIdHeaderKey, "compressed-replies")

                    if not (String.IsNullOrEmpty acceptEncoding) then
                        request.Headers.Add("Accept-Encoding", acceptEncoding)

                    let! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                    response.EnsureSuccessStatusCode() |> ignore
                    let length = sentLength response
                    let! bytes = response.Content.ReadAsByteArrayAsync()
                    return response, length, bytes
                }

            /// The roles in a reply body. The body also holds the time of the reply, which differs between requests.
            let roles (bytes: byte array) =
                use document = JsonDocument.Parse(ReadOnlyMemory bytes)

                document
                    .RootElement
                    .GetProperty("ReturnValue")
                    .GetRawText()

            let! plainResponse, plainLength, plainBytes = get "/authorize/list-roles" ""
            Assert.That(plainResponse.Content.Headers.ContentEncoding, Is.Empty)
            Assert.That(plainLength, Is.EqualTo(Some $"{plainBytes.Length}"))

            for acceptEncoding, expected in
                [
                    "gzip, deflate, br, zstd", "zstd"
                    "gzip", "gzip"
                ] do
                let! response, _, bytes = get "/authorize/list-roles" acceptEncoding
                Assert.That(response.Content.Headers.ContentEncoding, Is.EqualTo([ expected ]), acceptEncoding)
                Assert.That(bytes.Length, Is.LessThan(plainBytes.Length / 2), acceptEncoding)

                use body = new IO.MemoryStream(bytes)

                use decoder: IO.Stream =
                    if expected = "zstd" then
                        new IO.Compression.ZstandardStream(body, IO.Compression.CompressionMode.Decompress)
                    else
                        new IO.Compression.GZipStream(body, IO.Compression.CompressionMode.Decompress)

                use decoded = new IO.MemoryStream()
                do! decoder.CopyToAsync(decoded)
                Assert.That(roles (decoded.ToArray()), Is.EqualTo(roles plainBytes), acceptEncoding)

            let! smallResponse, smallLength, smallBytes = get "/authenticate/me" "gzip, deflate, br, zstd"
            Assert.That(smallResponse.Content.Headers.ContentEncoding, Is.Empty)
            Assert.That(smallLength, Is.EqualTo(Some $"{smallBytes.Length}"))

            // The reply to an unsupported client version is small JSON that the server sends without a length.
            use unsupportedRequest = new HttpRequestMessage(HttpMethod.Get, "/authenticate/me")
            unsupportedRequest.Headers.Add(Constants.ClientTypeHeaderKey, "CLI")
            unsupportedRequest.Headers.Add(Constants.ClientVersionHeaderKey, "0.0.1")
            unsupportedRequest.Headers.Add("Accept-Encoding", "gzip, deflate, br, zstd")
            use! unsupportedResponse = client.SendAsync(unsupportedRequest, HttpCompletionOption.ResponseHeadersRead)
            Assert.That(unsupportedResponse.StatusCode, Is.EqualTo(HttpStatusCode.UpgradeRequired))
            Assert.That(sentLength unsupportedResponse, Is.EqualTo(None))
            Assert.That(unsupportedResponse.Content.Headers.ContentEncoding, Is.Empty)
            let! unsupportedBytes = unsupportedResponse.Content.ReadAsByteArrayAsync()
            Assert.That(unsupportedBytes.Length, Is.LessThan(1024))
        }

    /// A reply that carries signed storage links stays uncompressed however large it is and whatever the caller asks
    /// for. The path is spelled the way the CLI sends it, which differs from the route in case.
    [<Test>]
    member public _.RepliesWithSignedLinksAreNeverCompressed() =
        task {
            use client =
                new HttpClient(new SocketsHttpHandler(AutomaticDecompression = DecompressionMethods.None), true, BaseAddress = Services.Client.BaseAddress)

            client.DefaultRequestHeaders.Add("x-grace-user-id", Services.testUserId)

            let parameters = Parameters.Storage.GetUploadMetadataForFilesParameters()
            parameters.OwnerId <- Services.ownerId
            parameters.OrganizationId <- Services.organizationId
            parameters.RepositoryId <- Services.repositoryIds[0]
            parameters.CorrelationId <- generateCorrelationId ()

            parameters.FileVersions <-
                [|
                    for index in 1..10 ->
                        FileVersion.CreateWithHashes
                            (RelativePath $"compressed-replies/{index}.txt")
                            (Sha256Hash(String('a', 64)))
                            (Blake3Hash(index.ToString("x64")))
                            String.Empty
                            false
                            1L
                |]

            use request = new HttpRequestMessage(HttpMethod.Post, "/storage/GetUploadMetadataForFiles", Content = createJsonContent parameters)
            request.Headers.Add("Accept-Encoding", "gzip, deflate, br, zstd")
            use! response = client.SendAsync(request)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            Assert.That(response.Content.Headers.ContentEncoding, Is.Empty)
            Assert.That(body.Length, Is.GreaterThan(1024))
            Assert.That(body, Does.Contain("sig="))
        }

    /// Verifies the metrics requires authentication scenario.
    [<Test>]
    member public _.MetricsRequiresAuthentication() =
        task {
            use client = new HttpClient()
            client.BaseAddress <- Services.Client.BaseAddress

            let! response = client.GetAsync("/metrics")
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))
        }

    /// Verifies the metrics requires system admin and returns prometheus text scenario.
    [<Test>]
    member public _.MetricsRequiresSystemAdminAndReturnsPrometheusText() =
        task {
            use nonAdminClient = new HttpClient()
            nonAdminClient.BaseAddress <- Services.Client.BaseAddress
            nonAdminClient.DefaultRequestHeaders.Add("x-grace-user-id", $"{Guid.NewGuid()}")

            let! denied = nonAdminClient.GetAsync("/metrics")
            Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
            let! deniedBody = denied.Content.ReadAsStringAsync()
            Assert.That(deniedBody, Does.Contain("SystemAdmin"))

            let! response = Services.Client.GetAsync("/metrics")
            let! content = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("text/plain"))
            Assert.That(content, Does.Contain("# HELP"))
            Assert.That(content, Does.Contain("# TYPE"))
        }
