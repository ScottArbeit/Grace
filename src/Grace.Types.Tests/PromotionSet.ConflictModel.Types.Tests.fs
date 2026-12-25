namespace Grace.Types.Tests

open Grace.Types.PromotionSetConflictModel
open Microsoft.Extensions.Configuration
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Contains tests covering promotion set conflict model types behavior.
[<TestFixture>]
[<NonParallelizable>]
type PromotionSetConflictModelTypesTests() =

    let sampleRequest: ConflictResolutionModelRequest =
        { FilePath = "src/app.fs"; BaseContent = Some "let value = 1"; OursContent = Some "let value = 2"; TheirsContent = Some "let value = 3" }

    /// Asks an OpenRouter provider whose key variable is never set, so a request that passes the length check stops at the key error without using the network.
    let suggestWithoutApiKey (request: ConflictResolutionModelRequest) =
        let provider =
            OpenRouterConflictResolutionModelProvider(
                { ApiBase = "https://openrouter.invalid"; ApiKeyEnvVar = "GRACE_TEST_PROMOTIONSET_KEY_NEVER_SET"; Model = "test/none"; RequestHeaders = None }
            )
            :> IConflictResolutionModelProvider

        provider.SuggestResolution request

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

                let configuration =
                    ConfigurationBuilder()
                        .AddInMemoryCollection(settings)
                        .Build()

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

    /// Verifies that one version over the limit is refused before the provider looks for its API key, and that the error says how to continue.
    [<TestCase("base")>]
    [<TestCase("ours")>]
    [<TestCase("theirs")>]
    member _.OpenRouterProviderRefusesAnyVersionOverTheLimit(version: string) : Task =
        task {
            let tooLong = Some(String('x', 12001))

            let request =
                match version with
                | "base" -> { sampleRequest with BaseContent = tooLong }
                | "ours" -> { sampleRequest with OursContent = tooLong }
                | _ -> { sampleRequest with TheirsContent = tooLong }

            let! result = suggestWithoutApiKey request

            match result with
            | Ok _ -> Assert.Fail("Expected a version over the limit to be refused.")
            | Error errorText ->
                Assert.That(errorText, Does.Contain(sampleRequest.FilePath))
                Assert.That(errorText, Does.Contain($"{version} version"))
                Assert.That(errorText, Does.Contain("override content"))
        }

    /// Verifies that versions exactly at the limit, and versions that don't exist, pass the length check.
    [<Test>]
    member _.OpenRouterProviderAcceptsVersionsAtTheLimit() : Task =
        task {
            let atLimit = Some(String('x', 12000))

            for request in
                [
                    { sampleRequest with BaseContent = atLimit; OursContent = atLimit; TheirsContent = atLimit }
                    { sampleRequest with BaseContent = None; TheirsContent = None }
                ] do
                let! result = suggestWithoutApiKey request

                match result with
                | Ok _ -> Assert.Fail("Expected the missing API key to return an error.")
                | Error errorText -> Assert.That(errorText, Does.Contain("GRACE_TEST_PROMOTIONSET_KEY_NEVER_SET"))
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
