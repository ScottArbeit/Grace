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

    /// Inspect the actual outgoing JSON and simulate the provider accepting or refusing a complete prompt.
    [<TestCase("accepted")>]
    [<TestCase("error")>]
    [<TestCase("exception")>]
    [<TestCase("unrelated")>]
    [<TestCase("malformed")>]
    [<TestCase("embedded")>]
    [<TestCase("plain")>]
    [<TestCase("context")>]
    [<TestCase("output")>]
    [<TestCase("prompt-count")>]
    [<TestCase("combined-count")>]
    [<TestCase("messages-count")>]
    [<TestCase("token-count")>]
    [<TestCase("metadata-input")>]
    [<TestCase("metadata-output")>]
    [<TestCase("rate")>]
    [<TestCase("plain-rate")>]
    [<TestCase("mixed-budget")>]
    [<TestCase("nested")>]
    member _.ProviderDecidesInputLength(scenario: string) =
        task {
            let version name = String('x', 16000) + name + "\r\n  "
            let request = { sampleRequest with BaseContent = Some(version "base"); OursContent = Some(version "ours"); TheirsContent = Some(version "theirs") }
            let mutable compressionDisabled = false
            let mutable prompt = ""
            let refusal = """{"error":{"message":"Maximum context length exceeded for private.txt"}}"""

            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(message, _) =
                        task {
                            let! payload = message.Content.ReadAsStringAsync()
                            use json = JsonDocument.Parse(payload)
                            prompt <- (json.RootElement.GetProperty("messages")[1]).GetProperty("content").GetString()

                            compressionDisabled <-
                                json.RootElement.EnumerateObject()
                                |> Seq.exists (fun field ->
                                    field.Name = "plugins"
                                    && (field.Value.EnumerateArray()
                                        |> Seq.exists (fun plugin ->
                                            plugin.GetProperty("id").GetString() = "context-compression"
                                            && not (plugin.GetProperty("enabled").GetBoolean()))))

                            let status, body =
                                match scenario with
                                | "accepted" ->
                                    let content = JsonSerializer.Serialize({| proposedContent = version "merged"; shouldDelete = false; confidence = 0.95 |})
                                    Net.HttpStatusCode.OK, JsonSerializer.Serialize({| choices = [| {| message = {| content = content |} |} |] |})
                                | "error" -> Net.HttpStatusCode.BadRequest, refusal
                                | "plain" -> Net.HttpStatusCode.BadRequest, "Input too long for private.txt"
                                | "context" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"This model's maximum context length is 4096 tokens. You requested 4900 tokens in the messages."}}"""
                                | "prompt-count"
                                | "combined-count" ->
                                    let count = if scenario = "prompt-count" then 150000 else 9000

                                    let message =
                                        $"This endpoint's maximum context length is 131072 tokens. However, you requested about 150000 tokens ({count} of text input)."

                                    Net.HttpStatusCode.BadRequest, JsonSerializer.Serialize({| error = {| message = message |} |})
                                | "plain-rate" -> Net.HttpStatusCode.TooManyRequests, "Prompt exceeds the token limit"
                                | "mixed-budget" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"Maximum context length is 4096 tokens. You requested 5000 tokens (3000 of text input).","param":"messages","metadata":{"error_type":"context_length_exceeded"}}}"""
                                | "messages-count" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"This model's maximum context length is 4096 tokens. However, your messages resulted in 4900 tokens."}}"""
                                | "token-count" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"The input token count (1200000) exceeds the maximum number of tokens allowed (1048576)."}}"""
                                | "rate" -> Net.HttpStatusCode.TooManyRequests, """{"error":{"message":"Prompt exceeds the token limit per minute"}}"""
                                | "metadata-input" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"Invalid request","param":"input","metadata":{"error_type":"context_length_exceeded"}}}"""
                                | "metadata-output" ->
                                    Net.HttpStatusCode.BadRequest,
                                    """{"error":{"message":"Maximum context length exceeded","param":"max_tokens","metadata":{"error_type":"context_length_exceeded"}}}"""
                                | "nested" ->
                                    Net.HttpStatusCode.BadRequest,
                                    JsonSerializer.Serialize({| error = {| message = "Upstream error"; metadata = {| raw = refusal |} |} |})
                                | "output" -> Net.HttpStatusCode.BadRequest, """{"error":{"message":"Output exceeds the maximum context length."}}"""
                                | "embedded" -> Net.HttpStatusCode.OK, refusal
                                | "exception" -> raise (HttpRequestException("Input is too long for private.txt"))
                                | "unrelated" -> Net.HttpStatusCode.BadRequest, """{"error":{"message":"Output too long for private.txt"}}"""
                                | _ -> Net.HttpStatusCode.BadRequest, "private.txt"

                            return new HttpResponseMessage(status, Content = new StringContent(body))
                        }
                }

            use client = new HttpClient(handler)
            let settings = { ApiBase = "https://example.invalid"; ApiKeyEnvVar = ""; Model = "fake"; RequestHeaders = None }
            let provider = OpenRouterConflictResolutionModelProvider(settings, client, fun () -> "synthetic") :> IConflictResolutionModelProvider
            let! result = provider.SuggestResolution request

            for name in [ "base"; "ours"; "theirs" ] do
                Assert.That(prompt.Contains(version name), Is.True, name)

            match scenario, result with
            | "accepted", Ok proposal ->
                Assert.That(compressionDisabled, Is.True)
                Assert.That(proposal.ProposedContent, Is.EqualTo(Some(version "merged")))
            | ("error" | "embedded" | "exception" | "plain" | "context" | "prompt-count" | "messages-count" | "token-count" | "metadata-input" | "nested"),
              Error message -> Assert.That(message, Is.EqualTo("Model input is too long."))
            | ("unrelated" | "malformed" | "output" | "combined-count" | "metadata-output" | "rate" | "plain-rate" | "mixed-budget"), Error message ->
                Assert.That(message, Is.Not.EqualTo("Model input is too long."))
                Assert.That(message, Does.Not.Contain("private.txt"))
            | _ -> Assert.Fail("Unexpected provider outcome.")
        }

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
