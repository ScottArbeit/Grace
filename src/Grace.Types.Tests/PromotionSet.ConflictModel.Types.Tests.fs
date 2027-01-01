namespace Grace.Types.Tests

open Grace.Types.PromotionSetConflictModel
open Microsoft.Extensions.Configuration
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks

/// Contains tests covering promotion set conflict model types behavior.
[<TestFixture>]
[<NonParallelizable>]
type PromotionSetConflictModelTypesTests() =

    let sampleRequest: ConflictResolutionModelRequest =
        { FilePath = "src/app.fs"; BaseContent = Some "let value = 1"; OursContent = Some "let value = 2"; TheirsContent = Some "let value = 3" }

    /// A length-limited choice can contain valid JSON. Only a complete response may supply the replacement file.
    [<TestCase("length")>]
    [<TestCase("stop")>]
    member _.ProviderChecksFinishReasonBeforeAcceptingContent(finishReason: string) : Task =
        task {
            let text = String('x', 12000) + "\r\nlast line  \n"
            let content = JsonSerializer.Serialize({| proposedContent = text; shouldDelete = false; confidence = 0.95 |})
            let body = JsonSerializer.Serialize({| choices = [| {| finish_reason = finishReason; message = {| content = content |} |} |] |})

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(_, _) = Task.FromResult(new HttpResponseMessage(Content = new StringContent(body)))
                }

            use client = new HttpClient(handler)
            let settings = { ApiBase = "https://example.invalid"; ApiKeyEnvVar = ""; Model = "fake"; RequestHeaders = None }
            let provider = OpenRouterConflictResolutionModelProvider(settings, client, fun () -> "synthetic") :> IConflictResolutionModelProvider
            let! result = provider.SuggestResolution sampleRequest

            match finishReason, result with
            | "length", Error reason -> Assert.That(reason, Does.Contain("output limit"))
            | "length", Ok _ -> Assert.Fail("Accepted a length-limited proposal as a whole file.")
            | _, Error reason -> Assert.Fail(reason)
            | _, Ok proposal ->
                Assert.That(proposal.ProposedContent, Is.EqualTo(Some text))
                Assert.That(proposal.Confidence, Is.EqualTo(0.95))
                Assert.That(proposal.ShouldDelete, Is.False)
        }

    /// Select OpenRouter only when its API key setting names an environment variable.
    [<TestCase(null, false)>]
    [<TestCase("", false)>]
    [<TestCase("  \t", false)>]
    [<TestCase("SYNTHETIC_KEY_NAME", true)>]
    member _.OpenRouterRequiresApiKeyEnvVar(variableName: string, configured: bool) =
        let settings = Dictionary<string, string>()
        settings["Grace:PromotionSetModels:Provider"] <- "OpenRouter"
        settings["Grace:PromotionSetModels:OpenRouter:Model"] <- "fake"

        if not (isNull variableName) then
            settings["Grace:PromotionSetModels:OpenRouter:ApiKeyEnvVar"] <- variableName

        let configuration = ConfigurationBuilder().AddInMemoryCollection(settings).Build()
        let provider = createProvider configuration

        if configured then
            Assert.That(provider, Is.TypeOf<OpenRouterConflictResolutionModelProvider>())
        else
            Assert.That(provider, Is.TypeOf<NullConflictResolutionModelProvider>())
            Assert.That((provider :?> NullConflictResolutionModelProvider).MissingApiKeyEnvVar, Is.True)

    /// Naming the API key environment variable does not configure OpenRouter without a model.
    [<TestCase(null)>]
    [<TestCase("")>]
    [<TestCase("  \t")>]
    member _.OpenRouterRequiresModel(model: string) =
        let settings = Dictionary<string, string>()
        settings["Grace:PromotionSetModels:Provider"] <- "OpenRouter"
        settings["Grace:PromotionSetModels:OpenRouter:ApiKeyEnvVar"] <- "SYNTHETIC_KEY_NAME"

        if not (isNull model) then
            settings["Grace:PromotionSetModels:OpenRouter:Model"] <- model

        let configuration = ConfigurationBuilder().AddInMemoryCollection(settings).Build()
        let provider = createProvider configuration
        Assert.That(provider, Is.TypeOf<NullConflictResolutionModelProvider>())
        Assert.That((provider :?> NullConflictResolutionModelProvider).MissingApiKeyEnvVar, Is.False)

    /// Verifies that create provider defaults to null provider when not configured.
    [<Test>]
    member _.CreateProviderDefaultsToNullProviderWhenNotConfigured() : Task =
        task {
            let configuration = ConfigurationBuilder().Build()
            let provider = createProvider configuration

            Assert.That(provider.ProviderName, Is.EqualTo("none"))

            let! result = provider.SuggestResolution sampleRequest

            match result with
            | Ok _ -> Assert.Fail("Expected null provider to return error.")
            | Error errorText -> Assert.That(errorText, Does.Contain("not configured"))
        }

    /// Verifies that open router provider returns deterministic error when api key missing.
    [<Test>]
    member _.OpenRouterProviderReturnsDeterministicErrorWhenApiKeyMissing() : Task =
        task {
            let apiKeyEnvVarName = "GRACE_TEST_PROMOTIONSET_OPENROUTER_KEY_MISSING"
            let previousApiKeyValue = Environment.GetEnvironmentVariable(apiKeyEnvVarName)

            try
                Environment.SetEnvironmentVariable(apiKeyEnvVarName, null)

                let settings =
                    Dictionary<string, string>(
                        [
                            KeyValuePair("Grace:PromotionSetModels:Provider", "OpenRouter")
                            KeyValuePair("Grace:PromotionSetModels:OpenRouter:ApiBase", "https://openrouter.ai/api/v1")
                            KeyValuePair("Grace:PromotionSetModels:OpenRouter:ApiKeyEnvVar", apiKeyEnvVarName)
                            KeyValuePair("Grace:PromotionSetModels:OpenRouter:Model", "openrouter/auto")
                        ]
                    )

                let configuration = ConfigurationBuilder().AddInMemoryCollection(settings).Build()

                let provider = createProvider configuration

                Assert.That(provider.ProviderName, Is.EqualTo("OpenRouter"))

                let! result = provider.SuggestResolution sampleRequest

                match result with
                | Ok _ -> Assert.Fail("Expected missing API key to return an error.")
                | Error errorText ->
                    Assert.That(errorText, Does.Contain(apiKeyEnvVarName))
                    Assert.That(errorText, Does.Contain("not configured"))
            finally
                Environment.SetEnvironmentVariable(apiKeyEnvVarName, previousApiKeyValue)
        }

    /// Verifies that one version over the limit is an error that names the file, the version and its length, and says how to continue.
    [<TestCase("base")>]
    [<TestCase("ours")>]
    [<TestCase("theirs")>]
    member _.LengthCheckRefusesAnyVersionOverTheLimit(version: string) =
        let tooLong = Some(String('x', 12001))

        let request =
            match version with
            | "base" -> { sampleRequest with BaseContent = tooLong }
            | "ours" -> { sampleRequest with OursContent = tooLong }
            | _ -> { sampleRequest with TheirsContent = tooLong }

        match tryGetLengthError request with
        | None -> Assert.Fail("Expected a version over the limit to be refused.")
        | Some errorText ->
            Assert.That(errorText, Does.Contain(sampleRequest.FilePath))
            Assert.That(errorText, Does.Contain($"{version} version"))
            Assert.That(errorText, Does.Contain("12001"))
            Assert.That(errorText, Does.Contain("override content"))

    /// Verifies that versions exactly at the limit pass the length check.
    [<Test>]
    member _.LengthCheckAcceptsVersionsAtTheLimit() =
        let atLimit = Some(String('x', 12000))
        let request = { sampleRequest with BaseContent = atLimit; OursContent = atLimit; TheirsContent = atLimit }
        Assert.That(tryGetLengthError request, Is.EqualTo(None))

    /// Verifies that a version that doesn't exist passes the length check and doesn't hide another version that is over the limit.
    [<Test>]
    member _.LengthCheckHandlesAbsentVersions() =
        let absent = { sampleRequest with BaseContent = None; OursContent = None; TheirsContent = None }
        Assert.That(tryGetLengthError absent, Is.EqualTo(None))

        let onlyTheirs = { absent with TheirsContent = Some(String('x', 12001)) }
        Assert.That((tryGetLengthError onlyTheirs).IsSome, Is.True)

    /// Verifies that parse model response rejects missing confidence.
    [<Test>]
    member _.ParseModelResponseRejectsMissingConfidence() =
        let responseJson = """{"proposedContent":"let value = 2","shouldDelete":false,"explanation":"merge"}"""

        match tryParseModelResponse responseJson with
        | Ok _ -> Assert.Fail("Expected parser to reject missing confidence.")
        | Error errorText -> Assert.That(errorText, Does.Contain("confidence"))

    /// Verifies that parse model response rejects out of range confidence.
    [<Test>]
    member _.ParseModelResponseRejectsOutOfRangeConfidence() =
        let responseJson = """{"proposedContent":"let value = 2","shouldDelete":false,"confidence":1.5,"explanation":"merge"}"""

        match tryParseModelResponse responseJson with
        | Ok _ -> Assert.Fail("Expected parser to reject out-of-range confidence.")
        | Error errorText -> Assert.That(errorText, Does.Contain("[0.0, 1.0]"))

    /// Verifies that parse model response accepts delete without proposed content.
    [<Test>]
    member _.ParseModelResponseAcceptsDeleteWithoutProposedContent() =
        let responseJson = """{"proposedContent":null,"shouldDelete":true,"confidence":0.91,"explanation":"delete"}"""

        match tryParseModelResponse responseJson with
        | Error errorText -> Assert.Fail($"Expected delete response to parse successfully, but got error: {errorText}")
        | Ok parsed ->
            Assert.That(parsed.ShouldDelete, Is.True)
            Assert.That(parsed.ProposedContent, Is.EqualTo(None))
            Assert.That(parsed.Confidence, Is.EqualTo(0.91).Within(0.00001))
