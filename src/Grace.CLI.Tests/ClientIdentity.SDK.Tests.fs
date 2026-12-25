namespace Grace.CLI.Tests

open Grace.CLI
open Grace.SDK
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http

/// Exercises api contract version shared behavior.
[<Parallelizable(ParallelScope.All)>]
type ApiContractVersionSharedTests() =

    /// Verifies that current released version uses date only contract format.
    [<Test>]
    member _.CurrentReleasedVersionUsesDateOnlyContractFormat() =
        Assert.That(ApiContractVersion.CurrentReleased, Is.EqualTo("2023-10-01"))
        Assert.That(ApiContractVersion.CurrentReleasedDate, Is.EqualTo(System.DateOnly(2023, 10, 1)))

    /// Verifies that normalize pins released version and aliases.
    [<Test>]
    member _.NormalizePinsReleasedVersionAndAliases() =
        match ApiContractVersion.normalize "2023-10-01" with
        | Ok value -> Assert.That(value, Is.EqualTo(ApiContractVersion.CurrentReleased))
        | Error message -> Assert.Fail($"Expected the current released version to normalize, but got: {message}.")

        match ApiContractVersion.normalize "EDGE" with
        | Ok value -> Assert.That(value, Is.EqualTo(ApiContractVersion.Edge))
        | Error message -> Assert.Fail($"Expected the edge alias to normalize, but got: {message}.")

        match ApiContractVersion.normalize " Latest " with
        | Ok value -> Assert.That(value, Is.EqualTo(ApiContractVersion.Latest))
        | Error message -> Assert.Fail($"Expected the latest alias to normalize, but got: {message}.")

    /// Verifies that normalize rejects stale dates and invalid preview suffixes.
    [<Test>]
    member _.NormalizeRejectsStaleDatesAndInvalidPreviewSuffixes() =
        match ApiContractVersion.normalize "2022-01-01" with
        | Error message -> Assert.That(message, Does.Contain("Unsupported API contract version"))
        | Ok value -> Assert.Fail($"Expected a stale date to be rejected, but got {value}.")

        match ApiContractVersion.normalize "2023-10-01-preview" with
        | Error message -> Assert.That(message, Does.Contain("Invalid API contract version"))
        | Ok value -> Assert.Fail($"Expected a preview suffix to be rejected, but got {value}.")

/// Exercises client identity sdk behavior.
[<NonParallelizable>]
type ClientIdentitySdkTests() =

    /// Sets ansi console output needed by the test scenario.
    let setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Captures output produced by the action.
    let captureOutput (action: unit -> unit) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            action ()
            writer.ToString()
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// Parses output for test assertions.
    let parseOutput outputFormat = GraceCommand.fullRootCommand.Value.Parse([| "--output"; outputFormat |])

    /// Parses normal output for test assertions.
    let parseNormalOutput () = parseOutput "Normal"

    /// Parses verbose output for test assertions.
    let parseVerboseOutput () = parseOutput "Verbose"

    /// Adds lifecycle headers to the test fixture.
    let addLifecycleHeaders
        (response: HttpResponseMessage)
        (status: string)
        (unsupportedAfter: string)
        (minimumVersion: string)
        (recommendedVersion: string option)
        (updateUrl: string)
        =
        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleStatusHeaderKey, status)
        |> ignore

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleUnsupportedAfterHeaderKey, unsupportedAfter)
        |> ignore

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleMinimumVersionHeaderKey, minimumVersion)
        |> ignore

        match recommendedVersion with
        | Some value ->
            response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleRecommendedVersionHeaderKey, value)
            |> ignore
        | None -> ()

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleUpdateUrlHeaderKey, updateUrl)
        |> ignore

    /// Builds lifecycle properties test data used to exercise CLI client Identity behavior.
    let lifecycleProperties status unsupportedAfter minimumVersion recommendedVersion updateUrl =
        let response = new HttpResponseMessage(HttpStatusCode.OK)

        addLifecycleHeaders response status unsupportedAfter minimumVersion recommendedVersion updateUrl

        match ClientIdentity.parseLifecycleDiagnostics response with
        | Some diagnostics -> ClientIdentity.lifecycleDiagnosticsToProperties diagnostics
        | None -> Dictionary<string, obj>()

    /// Prepares shared CLI test state before each test.
    [<SetUp>]
    member _.SetUp() =
        ClientIdentity.clear ()
        Common.resetLifecycleWarningSuppression ()

    /// Restores shared CLI test state after each test.
    [<TearDown>]
    member _.TearDown() =
        ClientIdentity.clear ()
        Common.resetLifecycleWarningSuppression ()

    /// Verifies that get http client pins released api contract version by default.
    [<Test>]
    member _.GetHttpClientPinsReleasedApiContractVersionByDefault() =
        use httpClient = ClientIdentity.getHttpClient "corr-sdk-default"

        let values = httpClient.DefaultRequestHeaders.GetValues(Constants.ServerApiVersionHeaderKey)

        Assert.That(values, Is.EquivalentTo([ ApiContractVersion.CurrentReleased ]))

    /// Verifies that get http client uses explicit edge and latest overrides.
    [<Test>]
    member _.GetHttpClientUsesExplicitEdgeAndLatestOverrides() =
        ClientIdentity.configureApiContractVersion ApiContractVersion.Edge

        use edgeClient = ClientIdentity.getHttpClient "corr-sdk-edge"

        Assert.That(edgeClient.DefaultRequestHeaders.GetValues(Constants.ServerApiVersionHeaderKey), Is.EquivalentTo([ ApiContractVersion.Edge ]))

        ClientIdentity.configureApiContractVersion ApiContractVersion.Latest

        use latestClient = ClientIdentity.getHttpClient "corr-sdk-latest"

        Assert.That(latestClient.DefaultRequestHeaders.GetValues(Constants.ServerApiVersionHeaderKey), Is.EquivalentTo([ ApiContractVersion.Latest ]))

    /// Verifies that configure api contract version rejects invalid and stale versions.
    [<Test>]
    member _.ConfigureApiContractVersionRejectsInvalidAndStaleVersions() =
        Assert.Throws<System.ArgumentException>(System.Action(fun () -> ClientIdentity.configureApiContractVersion "2022-01-01"))
        |> ignore

        Assert.Throws<System.ArgumentException>(System.Action(fun () -> ClientIdentity.configureApiContractVersion "2023-10-01-preview"))
        |> ignore

    /// Verifies that client identity headers remain separate from api contract version.
    [<Test>]
    member _.ClientIdentityHeadersRemainSeparateFromApiContractVersion() =
        ClientIdentity.configure (ClientType.CLI "1.2.3")

        use httpClient = ClientIdentity.getHttpClient "corr-sdk-identity"

        Assert.That(httpClient.DefaultRequestHeaders.GetValues(Constants.ServerApiVersionHeaderKey), Is.EquivalentTo([ ApiContractVersion.CurrentReleased ]))
        Assert.That(httpClient.DefaultRequestHeaders.GetValues(Constants.ClientTypeHeaderKey), Is.EquivalentTo([ "CLI" ]))
        Assert.That(httpClient.DefaultRequestHeaders.GetValues(Constants.ClientVersionHeaderKey), Is.EquivalentTo([ "1.2.3" ]))

    /// Verifies that get http client sends client identity by default.
    [<Test>]
    member _.GetHttpClientSendsClientIdentityByDefault() =
        use httpClient = ClientIdentity.getHttpClient "corr-sdk-default-identity"

        Assert.That(httpClient.DefaultRequestHeaders.GetValues(Constants.ClientTypeHeaderKey), Is.EquivalentTo([ "CLI" ]))
        Assert.That(httpClient.DefaultRequestHeaders.GetValues(Constants.ClientVersionHeaderKey), Is.Not.Empty)

    /// Verifies that Watch delivery identity is emitted only while the current process explicitly configures it.
    [<Test>]
    member _.WatchProcessIdentityHeaderIsOptionalAndClearable() =
        let processId = Guid.NewGuid()

        use clientWithoutWatchIdentity = ClientIdentity.getHttpClient "corr-sdk-no-watch"
        Assert.That(clientWithoutWatchIdentity.DefaultRequestHeaders.Contains(Constants.WatchProcessIdHeaderKey), Is.False)

        ClientIdentity.configureWatchProcessId processId
        use clientWithWatchIdentity = ClientIdentity.getHttpClient "corr-sdk-watch"

        Assert.That(clientWithWatchIdentity.DefaultRequestHeaders.GetValues(Constants.WatchProcessIdHeaderKey), Is.EquivalentTo([ processId.ToString("N") ]))

        ClientIdentity.clearWatchProcessId ()
        use clientAfterClear = ClientIdentity.getHttpClient "corr-sdk-watch-cleared"
        Assert.That(clientAfterClear.DefaultRequestHeaders.Contains(Constants.WatchProcessIdHeaderKey), Is.False)

    /// Verifies that lifecycle diagnostics are added to success and error results.
    [<Test>]
    member _.LifecycleDiagnosticsAreAddedToSuccessAndErrorResults() =
        use response = new HttpResponseMessage(HttpStatusCode.UpgradeRequired)
        addLifecycleHeaders response "unsupported" "2026-12-01" "0.1.0" (Some "0.2.0") "https://github.com/ScottArbeit/Grace/releases"

        let success = ClientIdentity.enhanceWithLifecycleDiagnostics response (Ok(GraceReturnValue.Create "ok" "corr-success"))

        let failure = ClientIdentity.enhanceWithLifecycleDiagnostics response (Error(GraceError.Create "UnsupportedClientVersion" "corr-failure"))

        match success with
        | Ok value ->
            Assert.That(value.Properties[ClientIdentity.LifecycleStatusPropertyKey], Is.EqualTo("unsupported"))
            Assert.That(value.Properties[ClientIdentity.LifecycleRecommendedVersionPropertyKey], Is.EqualTo("0.2.0"))
        | Error error -> Assert.Fail($"Expected success diagnostics, got {error.Error}.")

        match failure with
        | Error error ->
            Assert.That(error.Properties[ClientIdentity.LifecycleStatusPropertyKey], Is.EqualTo("unsupported"))
            Assert.That(error.Properties[ClientIdentity.LifecycleRecommendedVersionPropertyKey], Is.EqualTo("0.2.0"))
        | Ok _ -> Assert.Fail("Expected error diagnostics.")

    /// Verifies that direct sdk string response path preserves lifecycle diagnostics on success and error.
    [<Test>]
    member _.DirectSdkStringResponsePathPreservesLifecycleDiagnosticsOnSuccessAndError() =
        task {
            use successResponse = new HttpResponseMessage(HttpStatusCode.OK)
            successResponse.Content <- new StringContent("https://storage.example.test/upload")
            addLifecycleHeaders successResponse "deprecated" "2026-12-01" "0.1.0" (Some "0.2.0") "https://github.com/ScottArbeit/Grace/releases"

            let! success = Storage.readStringResponseWithLifecycle successResponse "corr-direct-success" "direct failure"

            match success with
            | Ok value ->
                Assert.That(value.ReturnValue, Is.EqualTo("https://storage.example.test/upload"))
                Assert.That(value.Properties[ClientIdentity.LifecycleStatusPropertyKey], Is.EqualTo("deprecated"))
                Assert.That(value.Properties[ClientIdentity.LifecycleRecommendedVersionPropertyKey], Is.EqualTo("0.2.0"))
            | Error error -> Assert.Fail($"Expected direct SDK success diagnostics, got {error.Error}.")

            use errorResponse = new HttpResponseMessage(HttpStatusCode.UpgradeRequired)
            errorResponse.Content <- new StringContent("UnsupportedClientVersion")
            addLifecycleHeaders errorResponse "unsupported" "2026-12-01" "0.1.0" (Some "0.2.0") "https://github.com/ScottArbeit/Grace/releases"

            let! failure = Storage.readStringResponseWithLifecycle errorResponse "corr-direct-error" "direct failure"

            match failure with
            | Error error ->
                Assert.That(error.Error, Does.Contain("direct failure"))
                Assert.That(error.Properties[ClientIdentity.LifecycleStatusPropertyKey], Is.EqualTo("unsupported"))
                Assert.That(error.Properties[ClientIdentity.LifecycleRecommendedVersionPropertyKey], Is.EqualTo("0.2.0"))
            | Ok _ -> Assert.Fail("Expected direct SDK error diagnostics.")
        }

    /// Verifies that lifecycle diagnostics handle missing recommended version malformed date and non https url.
    [<Test>]
    member _.LifecycleDiagnosticsHandleMissingRecommendedVersionMalformedDateAndNonHttpsUrl() =
        use response = new HttpResponseMessage(HttpStatusCode.OK)
        addLifecycleHeaders response "mystery" "not-a-date" "0.1.0" None "http://example.test/update"

        match ClientIdentity.parseLifecycleDiagnostics response with
        | Some diagnostics ->
            Assert.That(diagnostics.Status, Is.EqualTo(Some "mystery"))
            Assert.That(diagnostics.RecommendedVersion, Is.EqualTo(None))
            Assert.That(diagnostics.UnsupportedAfterIsMalformed, Is.True)
            Assert.That(diagnostics.UpdateUrlIsHttps, Is.EqualTo(Some false))
        | None -> Assert.Fail("Expected lifecycle diagnostics.")

    /// Verifies that cli lifecycle warning is rendered once per command.
    [<Test>]
    member _.CliLifecycleWarningIsRenderedOncePerCommand() =
        let parseResult = parseNormalOutput ()
        let properties = lifecycleProperties "deprecated" "2026-12-01" "0.1.0" (Some "0.2.0") "https://github.com/ScottArbeit/Grace/releases"

        let output =
            captureOutput (fun () ->
                let first = GraceReturnValue.Create "first" "corr-one"
                first.enhance properties |> ignore

                let second = GraceReturnValue.Create "second" "corr-two"
                second.enhance properties |> ignore

                Common.renderOutput parseResult (Ok first)
                |> ignore

                Common.renderOutput parseResult (Ok second)
                |> ignore)

        let firstIndex = output.IndexOf("This Grace client version is deprecated.", StringComparison.Ordinal)
        let lastIndex = output.LastIndexOf("This Grace client version is deprecated.", StringComparison.Ordinal)

        Assert.That(firstIndex, Is.GreaterThanOrEqualTo(0))
        Assert.That(lastIndex, Is.EqualTo(firstIndex))
        Assert.That(output, Does.Contain("Update to Grace CLI/SDK version 0.2.0 or newer."))

    /// Verifies that cli unsupported client guidance uses lifecycle metadata.
    [<Test>]
    member _.CliUnsupportedClientGuidanceUsesLifecycleMetadata() =
        let parseResult = parseNormalOutput ()
        let properties = lifecycleProperties "unsupported" "not-a-date" "0.1.0" None "http://example.test/update"
        let error = GraceError.Create "UnsupportedClientVersion" "corr-unsupported"
        error.enhance properties |> ignore

        let output =
            captureOutput (fun () ->
                Common.renderOutput parseResult (Error error)
                |> ignore)

        Assert.That(output, Does.Contain("This Grace client version is no longer supported."))
        Assert.That(output, Does.Contain("The server rejected this request because the client version is unsupported."))
        Assert.That(output, Does.Contain("Update to Grace CLI/SDK version 0.1.0 or newer."))
        Assert.That(output, Does.Contain("Unsupported-after value from server could not be parsed: not-a-date."))
        Assert.That(output, Does.Contain("Update URL from server was not HTTPS and was not displayed."))
        Assert.That(output, Does.Not.Contain("http://example.test/update"))

    /// Verifies that cli verbose success output redacts non https lifecycle update url.
    [<Test>]
    member _.CliVerboseSuccessOutputRedactsNonHttpsLifecycleUpdateUrl() =
        let parseResult = parseVerboseOutput ()
        let properties = lifecycleProperties "deprecated" "2026-12-01" "0.1.0" (Some "0.2.0") "http://example.test/update"
        let returnValue = GraceReturnValue.Create "ok" "corr-verbose-success"
        returnValue.enhance properties |> ignore

        let output =
            captureOutput (fun () ->
                Common.renderOutput parseResult (Ok returnValue)
                |> ignore)

        Assert.That(output, Does.Contain("Properties:"))
        Assert.That(output, Does.Contain(ClientIdentity.LifecycleStatusPropertyKey))
        Assert.That(output, Does.Not.Contain("http://example.test/update"))

    /// Verifies that cli verbose error output redacts non https lifecycle update url.
    [<Test>]
    member _.CliVerboseErrorOutputRedactsNonHttpsLifecycleUpdateUrl() =
        let parseResult = parseVerboseOutput ()
        let properties = lifecycleProperties "unsupported" "2026-12-01" "0.1.0" (Some "0.2.0") "http://example.test/update"
        let error = GraceError.Create "UnsupportedClientVersion" "corr-verbose-error"
        error.enhance properties |> ignore

        let output =
            captureOutput (fun () ->
                Common.renderOutput parseResult (Error error)
                |> ignore)

        Assert.That(output, Does.Contain("UnsupportedClientVersion"))
        Assert.That(output, Does.Contain(ClientIdentity.LifecycleStatusPropertyKey))
        Assert.That(output, Does.Not.Contain("http://example.test/update"))

/// Covers how the SDK reads a 404 from Grace Server (#1117).
[<Parallelizable(ParallelScope.All)>]
type NotFoundResponseSdkTests() =

    /// A missing or hidden organization, repository or branch comes back as a GraceError body; the caller sees its message.
    [<Test>]
    member _.``a 404 with a Grace error body keeps the server's message``() =
        let message = "The organization, repository, or branch in this request doesn't exist, or you don't have access to it."
        let body = serialize (GraceError.Create message "server-correlation")

        let error = ResponseErrors.fromNotFoundBody "client-correlation" "repository/get" body

        Assert.That(error.Error, Is.EqualTo message)
        Assert.That(error.CorrelationId, Is.EqualTo "server-correlation")

    /// A 404 for a route the server doesn't have carries no Grace error body, so it still names the endpoint.
    [<TestCase("")>]
    [<TestCase("Status Code: 404; Not Found")>]
    [<TestCase("{}")>]
    member _.``a 404 without a Grace error body names the missing endpoint``(body: string) =
        let error = ResponseErrors.fromNotFoundBody "client-correlation" "repository/get" body

        Assert.That(error.Error, Is.EqualTo "Server endpoint repository/get not found.")
        Assert.That(error.CorrelationId, Is.EqualTo "client-correlation")

/// Covers how the SDK reads a refused POST from Grace Server (#1726). Each response is built in memory, so no request is sent.
[<Parallelizable(ParallelScope.All)>]
type RefusedPostResponseSdkTests() =

    /// Reads a response the way postServer does and returns its error.
    let readError (statusCode: HttpStatusCode) (body: string) =
        task {
            use response = new HttpResponseMessage(statusCode, Content = new StringContent(body))

            match! Common.readPostResponse<string> "client-correlation" "repository/create" (NodaTime.Duration.FromMilliseconds 5.0) response with
            | Error error -> return error
            | Ok _ -> return failwith "Expected a refused response."
        }

    /// A refused command shows only the server's message, and the server's properties stay readable.
    [<Test>]
    member _.``a 400 with a Grace error body keeps the server's message and properties``() =
        task {
            let message = "The repository name is already in use."
            let missingId = Guid.NewGuid()

            let serverError =
                (GraceError.Create message "server-correlation")
                    .enhance ("ServerProperty", "server value")
                |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo [ missingId ]

            let! error = readError HttpStatusCode.BadRequest (serialize serverError)

            Assert.That(error.Error, Is.EqualTo message)
            Assert.That(error.CorrelationId, Is.EqualTo "server-correlation")
            Assert.That($"""{error.Properties["ServerProperty"]}""", Is.EqualTo "server value")
            Assert.That(Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error, Is.EqualTo [| missingId |])
            Assert.That($"""{error.Properties["StatusCode"]}""", Is.EqualTo "BadRequest")
            Assert.That($"""{error.Properties["ServerResponseTime"]}""", Is.EqualTo "5.000 ms")
        }

    /// A 400 that isn't a GraceError, even one that is valid JSON, still shows the body.
    [<TestCase("The request could not be read.")>]
    [<TestCase("""{"title":"One or more validation errors occurred."}""")>]
    [<TestCase("""{"Error":""}""")>]
    [<TestCase("{}")>]
    [<TestCase("null")>]
    member _.``a 400 without a Grace error body shows the body text``(body: string) =
        task {
            let! error = readError HttpStatusCode.BadRequest body

            Assert.That(error.Error, Is.EqualTo body)
            Assert.That(error.CorrelationId, Is.EqualTo "client-correlation")
            Assert.That($"""{error.Properties["StatusCode"]}""", Is.EqualTo "BadRequest")
        }

    /// A 404 for an unknown route names the route and never repeats the body.
    [<Test>]
    member _.``a 404 without a Grace error body does not show the body text``() =
        task {
            let! error = readError HttpStatusCode.NotFound "unexpected body"

            Assert.That(error.Error, Is.EqualTo "Server endpoint repository/create not found.")
        }
