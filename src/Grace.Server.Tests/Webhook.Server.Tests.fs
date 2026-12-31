namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Webhooks
open NUnit.Framework
open System
open System.Net
open System.Net.Http

/// Groups shared helpers for webhook test helpers.
module private WebhookTestHelpers =

    /// Builds a deterministic authenticated client for integration setup fixture for the server integration webhook assertions.
    let createAuthenticatedClient (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Reads a GraceReturnValue envelope whose CorrelationId must match the correlation ID the server echoed for the request.
    let readEnvelope<'T> (response: HttpResponseMessage) (responseText: string) =
        let envelope = deserialize<GraceReturnValue<'T>> responseText

        let echoedCorrelationId = response.Headers.GetValues(Constants.CorrelationIdHeaderKey) |> Seq.exactlyOne

        Assert.That(envelope.CorrelationId, Is.Not.Empty, responseText)
        Assert.That(envelope.CorrelationId, Is.EqualTo(echoedCorrelationId), responseText)
        envelope.ReturnValue

    /// Reads a GraceReturnValue envelope from a response body and checks its CorrelationId.
    let readEnvelopeAsync<'T> (response: HttpResponseMessage) =
        task {
            let! responseText = response.Content.ReadAsStringAsync()
            return readEnvelope<'T> response responseText
        }

    /// Unwraps a Grace.SDK result and checks the envelope carries the CorrelationId the SDK sent.
    let requireSdkValue<'T> (operation: string) (correlationId: string) (result: GraceResult<'T>) =
        match result with
        | Ok envelope ->
            Assert.That(envelope.CorrelationId, Is.EqualTo(correlationId), operation)
            envelope.ReturnValue
        | Error error -> raise (AssertionException($"{operation} failed through Grace.SDK: {error.Error}"))

    let grantRoleAsync
        (client: HttpClient)
        (scopeKind: string)
        (ownerId: string)
        (organizationId: string)
        (repositoryId: string)
        (branchId: string)
        (principalId: string)
        (roleId: string)
        =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Builds rule parameters for route calls.
    let ruleParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Webhook.CreateWebhookRuleParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.Name <- $"webhook-{Guid.NewGuid():N}"
        parameters.EventName <- ExternalWebhookEventRegistry.PromotionSetAppliedName
        parameters.EventVersion <- 1
        parameters.Url <- "https://example.com/grace-webhook"
        parameters.SigningSecretVersion <- "test-secret-v1"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    let ruleIdParameters<'T when 'T :> Parameters.Webhook.WebhookRuleParameters and 'T: (new: unit -> 'T)>
        (repositoryId: string)
        (branchId: string)
        (ruleId: string)
        =
        let parameters = new 'T()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.WebhookRuleId <- ruleId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds update rule parameters for route calls.
    let updateRuleParameters repositoryId branchId ruleId =
        let parameters = ruleParameters repositoryId branchId
        parameters.WebhookRuleId <- ruleId
        parameters.Name <- $"updated-{Guid.NewGuid():N}"
        parameters

    /// Builds list rule parameters for route calls.
    let listRuleParameters repositoryId branchId =
        let parameters = Parameters.Webhook.ListWebhookRulesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds list delivery parameters for route calls.
    let listDeliveryParameters repositoryId branchId ruleId =
        let parameters = Parameters.Webhook.ListWebhookDeliveriesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.WebhookRuleId <- ruleId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds show delivery parameters for route calls.
    let showDeliveryParameters repositoryId branchId deliveryId =
        let parameters = Parameters.Webhook.ShowWebhookDeliveryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.WebhookDeliveryId <- deliveryId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds a deterministic rule for integration setup fixture for the server integration webhook assertions.
    let createRuleAsync (client: HttpClient) repositoryId branchId =
        task {
            let! createResponse = client.PostAsync("/webhook/rule/create", createJsonContent (ruleParameters repositoryId branchId))

            Assert.That(createResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            return! readEnvelopeAsync<WebhookRule> createResponse
        }

    /// Asserts rule matches scope for integration responses.
    let assertRuleMatchesScope (repositoryId: string) (branchId: string) (rule: WebhookRule) =
        Assert.That(rule.Class, Is.EqualTo(nameof WebhookRule))
        Assert.That(rule.Scope.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))
        Assert.That(rule.Scope.OrganizationId, Is.EqualTo(Guid.Parse(organizationId)))
        Assert.That(rule.Scope.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
        Assert.That(rule.Scope.TargetBranchId, Is.EqualTo(Some(Guid.Parse(branchId))))
        Assert.That(rule.EventName, Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))
        Assert.That(rule.EventVersion, Is.EqualTo(1))
        Assert.That(rule.SigningSecretVersion, Is.EqualTo("test-secret-v1"))

/// Covers webhook API scenarios.
[<Parallelizable(ParallelScope.Self)>]
type WebhookApiIntegrationTests() =

    /// Resets shared test state before each integration test.
    [<SetUp>]
    member _.SetUp() = WebhookStore.clearForTests ()

    /// Verifies the rule lifecycle and delivery query happy path scenario.
    [<Test>]
    member _.RuleLifecycleAndDeliveryQueryHappyPath() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = WebhookTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = WebhookTestHelpers.createAuthenticatedClient adminUser
            let! created = WebhookTestHelpers.createRuleAsync adminClient repositoryId branchId

            Assert.That(created.Status, Is.EqualTo(WebhookRuleStatus.Disabled))
            Assert.That(created.Url.Url, Is.EqualTo("https://example.com/grace-webhook"))
            Assert.That(created.Url.Safety, Is.EqualTo(OutboundUrlSafety.PublicHttps))
            Assert.That(created.CreatedBy, Is.EqualTo(adminUser))
            WebhookTestHelpers.assertRuleMatchesScope repositoryId branchId created

            let showParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.ShowWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

            let enableParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.EnableWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

            let! enableResponse = adminClient.PostAsync("/webhook/rule/enable", createJsonContent enableParameters)
            Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! enabled = WebhookTestHelpers.readEnvelopeAsync<WebhookRule> enableResponse
            Assert.That(enabled.Status, Is.EqualTo(WebhookRuleStatus.Enabled))
            WebhookTestHelpers.assertRuleMatchesScope repositoryId branchId enabled

            let! showEnabledResponse = adminClient.PostAsync("/webhook/rule/show", createJsonContent showParameters)
            Assert.That(showEnabledResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! shownEnabled = WebhookTestHelpers.readEnvelopeAsync<WebhookRule> showEnabledResponse
            Assert.That(shownEnabled.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
            Assert.That(shownEnabled.Status, Is.EqualTo(WebhookRuleStatus.Enabled))
            WebhookTestHelpers.assertRuleMatchesScope repositoryId branchId shownEnabled

            let! listRulesResponse =
                adminClient.PostAsync("/webhook/rule/list", createJsonContent (WebhookTestHelpers.listRuleParameters repositoryId branchId))

            Assert.That(listRulesResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! listedRules = WebhookTestHelpers.readEnvelopeAsync<WebhookRule array> listRulesResponse

            let listedRule =
                listedRules
                |> Array.find (fun rule -> rule.WebhookRuleId = created.WebhookRuleId)

            Assert.That(listedRule.Status, Is.EqualTo(WebhookRuleStatus.Enabled))
            WebhookTestHelpers.assertRuleMatchesScope repositoryId branchId listedRule

            let testParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.TestWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

            testParameters.DedupeKey <- "test-dedupe-key"
            let! testResponse = adminClient.PostAsync("/webhook/rule/test", createJsonContent testParameters)
            Assert.That(testResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! testDelivery = WebhookTestHelpers.readEnvelopeAsync<WebhookDelivery> testResponse
            Assert.That(testDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.Pending))
            Assert.That(testDelivery.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
            Assert.That(testDelivery.DedupeKey, Is.EqualTo("test-dedupe-key"))
            Assert.That(testDelivery.EventName, Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))
            Assert.That(testDelivery.EventVersion, Is.EqualTo(1))
            Assert.That(testDelivery.AttemptCount, Is.EqualTo(0))

            let! listResponse =
                adminClient.PostAsync(
                    "/webhook/delivery/list",
                    createJsonContent (WebhookTestHelpers.listDeliveryParameters repositoryId branchId (created.WebhookRuleId.ToString()))
                )

            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! deliveries = WebhookTestHelpers.readEnvelopeAsync<WebhookDelivery array> listResponse

            Assert.That(deliveries |> Array.map (fun delivery -> delivery.WebhookDeliveryId), Is.EquivalentTo([| testDelivery.WebhookDeliveryId |]))

            let! showDeliveryResponse =
                adminClient.PostAsync(
                    "/webhook/delivery/show",
                    createJsonContent (WebhookTestHelpers.showDeliveryParameters repositoryId branchId (testDelivery.WebhookDeliveryId.ToString()))
                )

            Assert.That(showDeliveryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! shownDelivery = WebhookTestHelpers.readEnvelopeAsync<WebhookDelivery> showDeliveryResponse
            Assert.That(shownDelivery.WebhookDeliveryId, Is.EqualTo(testDelivery.WebhookDeliveryId))
            Assert.That(shownDelivery.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
            Assert.That(shownDelivery.DedupeKey, Is.EqualTo(testDelivery.DedupeKey))

            let disableParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DisableWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

            let deleteParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DeleteWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

            let! showResponse = adminClient.PostAsync("/webhook/rule/show", createJsonContent showParameters)
            Assert.That(showResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! shownBeforeDisable = WebhookTestHelpers.readEnvelopeAsync<WebhookRule> showResponse
            Assert.That(shownBeforeDisable.Status, Is.EqualTo(WebhookRuleStatus.Enabled))

            let! disableResponse = adminClient.PostAsync("/webhook/rule/disable", createJsonContent disableParameters)
            Assert.That(disableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! disabled = WebhookTestHelpers.readEnvelopeAsync<WebhookRule> disableResponse
            Assert.That(disabled.Status, Is.EqualTo(WebhookRuleStatus.Disabled))
            Assert.That(disabled.UpdatedAt.IsSome, Is.True)

            let! deleteResponse = adminClient.PostAsync("/webhook/rule/delete", createJsonContent deleteParameters)
            Assert.That(deleteResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! deleted = WebhookTestHelpers.readEnvelopeAsync<WebhookRule> deleteResponse
            Assert.That(deleted.Status, Is.EqualTo(WebhookRuleStatus.Deleted))
        }

    /// Verifies every Grace.SDK WebhookRule and WebhookDelivery method reads the running server's GraceReturnValue envelopes.
    [<Test; NonParallelizable>]
    member _.SdkRoundTripsWebhookRuleAndDeliveryEnvelopes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = $"{Guid.NewGuid()}"

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        let createParameters = WebhookTestHelpers.ruleParameters repositoryId branchId
                        let! createResult = Grace.SDK.WebhookRule.Create createParameters
                        let created = WebhookTestHelpers.requireSdkValue "WebhookRule.Create" createParameters.CorrelationId createResult
                        Assert.That(created.Name, Is.EqualTo(createParameters.Name))
                        Assert.That(created.Status, Is.EqualTo(WebhookRuleStatus.Disabled))
                        WebhookTestHelpers.assertRuleMatchesScope repositoryId branchId created
                        let ruleId = created.WebhookRuleId.ToString()

                        let listParameters = WebhookTestHelpers.listRuleParameters repositoryId branchId
                        let! listResult = Grace.SDK.WebhookRule.List listParameters
                        let listed = WebhookTestHelpers.requireSdkValue "WebhookRule.List" listParameters.CorrelationId listResult

                        Assert.That(listed |> Seq.map (fun rule -> rule.WebhookRuleId), Is.EquivalentTo([| created.WebhookRuleId |]))

                        let showParameters = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.ShowWebhookRuleParameters> repositoryId branchId ruleId
                        let! showResult = Grace.SDK.WebhookRule.Show showParameters
                        let shown = WebhookTestHelpers.requireSdkValue "WebhookRule.Show" showParameters.CorrelationId showResult
                        Assert.That(shown.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
                        Assert.That(shown.Name, Is.EqualTo(created.Name))

                        let updateParameters = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.UpdateWebhookRuleParameters> repositoryId branchId ruleId
                        updateParameters.Name <- $"updated-{Guid.NewGuid():N}"
                        updateParameters.EventName <- ExternalWebhookEventRegistry.PromotionSetAppliedName
                        updateParameters.EventVersion <- 1
                        updateParameters.Url <- "https://example.com/grace-webhook"
                        updateParameters.SigningSecretVersion <- "test-secret-v1"
                        let! updateResult = Grace.SDK.WebhookRule.Update updateParameters
                        let updated = WebhookTestHelpers.requireSdkValue "WebhookRule.Update" updateParameters.CorrelationId updateResult
                        Assert.That(updated.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
                        Assert.That(updated.Name, Is.EqualTo(updateParameters.Name))
                        Assert.That(updated.UpdatedAt.IsSome, Is.True)

                        let enableParameters = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.EnableWebhookRuleParameters> repositoryId branchId ruleId
                        let! enableResult = Grace.SDK.WebhookRule.Enable enableParameters
                        let enabled = WebhookTestHelpers.requireSdkValue "WebhookRule.Enable" enableParameters.CorrelationId enableResult
                        Assert.That(enabled.Status, Is.EqualTo(WebhookRuleStatus.Enabled))

                        let testParameters = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.TestWebhookRuleParameters> repositoryId branchId ruleId
                        testParameters.DedupeKey <- $"sdk-envelope-{Guid.NewGuid():N}"
                        let! testResult = Grace.SDK.WebhookRule.Test testParameters
                        let testDelivery = WebhookTestHelpers.requireSdkValue "WebhookRule.Test" testParameters.CorrelationId testResult
                        Assert.That(testDelivery.WebhookRuleId, Is.EqualTo(created.WebhookRuleId))
                        Assert.That(testDelivery.DedupeKey, Is.EqualTo(testParameters.DedupeKey))
                        Assert.That(testDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.Pending))

                        let deliveryListParameters = WebhookTestHelpers.listDeliveryParameters repositoryId branchId ruleId
                        let! deliveryListResult = Grace.SDK.WebhookDelivery.List deliveryListParameters

                        let deliveries = WebhookTestHelpers.requireSdkValue "WebhookDelivery.List" deliveryListParameters.CorrelationId deliveryListResult

                        Assert.That(deliveries |> Seq.map (fun delivery -> delivery.WebhookDeliveryId), Is.EquivalentTo([| testDelivery.WebhookDeliveryId |]))

                        let deliveryShowParameters =
                            WebhookTestHelpers.showDeliveryParameters repositoryId branchId (testDelivery.WebhookDeliveryId.ToString())

                        let! deliveryShowResult = Grace.SDK.WebhookDelivery.Show deliveryShowParameters

                        let shownDelivery = WebhookTestHelpers.requireSdkValue "WebhookDelivery.Show" deliveryShowParameters.CorrelationId deliveryShowResult

                        Assert.That(shownDelivery.WebhookDeliveryId, Is.EqualTo(testDelivery.WebhookDeliveryId))
                        Assert.That(shownDelivery.DedupeKey, Is.EqualTo(testParameters.DedupeKey))

                        let disableParameters =
                            WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DisableWebhookRuleParameters> repositoryId branchId ruleId

                        let! disableResult = Grace.SDK.WebhookRule.Disable disableParameters
                        let disabled = WebhookTestHelpers.requireSdkValue "WebhookRule.Disable" disableParameters.CorrelationId disableResult
                        Assert.That(disabled.Status, Is.EqualTo(WebhookRuleStatus.Disabled))

                        let deleteParameters = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DeleteWebhookRuleParameters> repositoryId branchId ruleId
                        let! deleteResult = Grace.SDK.WebhookRule.Delete deleteParameters
                        let deleted = WebhookTestHelpers.requireSdkValue "WebhookRule.Delete" deleteParameters.CorrelationId deleteResult
                        Assert.That(deleted.Status, Is.EqualTo(WebhookRuleStatus.Deleted))
                    })
        }

    /// `grace webhook create` saves a rule for `validation.requested`, and the server refuses a name it doesn't know. The rule
    /// stays Disabled and is deleted at the end, so this test sends no webhook.
    [<Test; NonParallelizable>]
    member _.CliCreatesValidationRequestedRule() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = $"{Guid.NewGuid()}"

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)

                        /// Runs `grace webhook create` for one event name and returns its exit code and JSON.
                        let create eventName =
                            BranchServerTestHelpers.runGraceCommandWithCapturedStdout
                                [|
                                    "webhook"
                                    "create"
                                    "--event"
                                    eventName
                                    "--url"
                                    "https://example.com/grace-webhook"
                                    "--owner-id"
                                    ownerId
                                    "--organization-id"
                                    organizationId
                                    "--repository-id"
                                    repositoryId
                                    "--branch-id"
                                    branchId
                                    "--output"
                                    "Json"
                                |]

                        let unknownExitCode, unknownOutput = create "validation.unknown"
                        Assert.That(unknownExitCode, Is.Not.Zero, unknownOutput)
                        Assert.That(unknownOutput, Does.Contain "validation.unknown")

                        let exitCode, output = create "validation.requested"
                        Assert.That(exitCode, Is.Zero, output)
                        use json = Text.Json.JsonDocument.Parse(output)

                        let ruleId = json.RootElement.GetProperty("ReturnValue").GetProperty("WebhookRuleId").GetString()

                        let! listResponse =
                            Client.PostAsync("/webhook/rule/list", createJsonContent (WebhookTestHelpers.listRuleParameters repositoryId branchId))

                        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                        let! rules = WebhookTestHelpers.readEnvelopeAsync<WebhookRule array> listResponse
                        let rule = Array.exactlyOne rules
                        Assert.That($"{rule.WebhookRuleId}", Is.EqualTo(ruleId))
                        Assert.That(rule.EventName, Is.EqualTo("validation.requested"))
                        Assert.That(rule.EventVersion, Is.EqualTo(1))
                        Assert.That(rule.Status, Is.EqualTo(WebhookRuleStatus.Disabled))

                        let delete = WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DeleteWebhookRuleParameters> repositoryId branchId ruleId
                        let! deleteResponse = Client.PostAsync("/webhook/rule/delete", createJsonContent delete)
                        Assert.That(deleteResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                    })
        }

    /// Verifies the create rejects unsafe public URL scenario.
    [<Test>]
    member _.CreateRejectsUnsafePublicUrl() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = WebhookTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = WebhookTestHelpers.createAuthenticatedClient adminUser
            let parameters = WebhookTestHelpers.ruleParameters repositoryId branchId
            parameters.Url <- "http://localhost:5000/webhook"

            let! response = adminClient.PostAsync("/webhook/rule/create", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the rule list returns only requested authorized scope scenario.
    [<Test>]
    member _.RuleListReturnsOnlyRequestedAuthorizedScope() =
        task {
            let repositoryId = repositoryIds[0]
            let allowedBranchId = $"{Guid.NewGuid()}"
            let otherBranchId = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = WebhookTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = WebhookTestHelpers.createAuthenticatedClient adminUser
            let! allowedRule = WebhookTestHelpers.createRuleAsync adminClient repositoryId allowedBranchId
            let! otherRule = WebhookTestHelpers.createRuleAsync adminClient repositoryId otherBranchId

            let! listResponse =
                adminClient.PostAsync("/webhook/rule/list", createJsonContent (WebhookTestHelpers.listRuleParameters repositoryId allowedBranchId))

            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! rules = WebhookTestHelpers.readEnvelopeAsync<WebhookRule array> listResponse

            Assert.That(rules |> Array.map (fun rule -> rule.WebhookRuleId), Is.EquivalentTo([| allowedRule.WebhookRuleId |]))

            Assert.That(rules |> Array.exists (fun rule -> rule.WebhookRuleId = otherRule.WebhookRuleId), Is.False)
        }

    /// Verifies the stored scope blocks body scope spoofing for rule and delivery show scenario.
    [<Test>]
    member _.StoredScopeBlocksBodyScopeSpoofingForRuleAndDeliveryShow() =
        task {
            let repositoryId = repositoryIds[0]
            let allowedBranchId = $"{Guid.NewGuid()}"
            let storedBranchId = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"
            let limitedUser = $"{Guid.NewGuid()}"

            let! grantAdmin = WebhookTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = WebhookTestHelpers.createAuthenticatedClient adminUser
            let! storedRule = WebhookTestHelpers.createRuleAsync adminClient repositoryId storedBranchId

            let testParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.TestWebhookRuleParameters>
                    repositoryId
                    storedBranchId
                    (storedRule.WebhookRuleId.ToString())

            let! testResponse = adminClient.PostAsync("/webhook/rule/test", createJsonContent testParameters)
            Assert.That(testResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! storedDelivery = WebhookTestHelpers.readEnvelopeAsync<WebhookDelivery> testResponse

            let! grantLimited = WebhookTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId allowedBranchId limitedUser "BranchAdmin"

            Assert.That(grantLimited.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use limitedClient = WebhookTestHelpers.createAuthenticatedClient limitedUser

            let spoofedShow =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.ShowWebhookRuleParameters>
                    repositoryId
                    allowedBranchId
                    (storedRule.WebhookRuleId.ToString())

            let! showResponse = limitedClient.PostAsync("/webhook/rule/show", createJsonContent spoofedShow)
            Assert.That(showResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let spoofedUpdate = WebhookTestHelpers.updateRuleParameters repositoryId allowedBranchId (storedRule.WebhookRuleId.ToString())

            let! updateResponse = limitedClient.PostAsync("/webhook/rule/update", createJsonContent spoofedUpdate)
            Assert.That(updateResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let spoofedDeliveryShow = WebhookTestHelpers.showDeliveryParameters repositoryId allowedBranchId (storedDelivery.WebhookDeliveryId.ToString())

            let! deliveryShowResponse = limitedClient.PostAsync("/webhook/delivery/show", createJsonContent spoofedDeliveryShow)
            Assert.That(deliveryShowResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
        }

    /// Verifies the approval notification delivery is not webhook delivery surface scenario.
    [<Test>]
    member _.ApprovalNotificationDeliveryIsNotWebhookDeliverySurface() =
        task {
            use client = WebhookTestHelpers.createAuthenticatedClient $"{Guid.NewGuid()}"
            let! response = client.PostAsync("/approval/notification-delivery/list", createJsonContent (obj ()))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
        }

/// Owns Webhook state carried across the shared Grace.Server restart fixture.
module internal WebhookRestartScenario =

    /// Identifies the saved rule and process-local delivery prepared before restart.
    type Context = { RepositoryId: string; BranchId: string; AdminUser: string; WebhookRuleId: Guid; WebhookDeliveryId: Guid }

    /// Creates and observes a Webhook rule and delivery before the shared Grace.Server restart.
    let prepareAsync () =
        task {
            try
                let repositoryId = repositoryIds[0]
                let branchId = repositoryDefaultBranchIds[0]
                let adminUser = $"{Guid.NewGuid()}"

                let! grant = WebhookTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"

                Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

                use adminClient = WebhookTestHelpers.createAuthenticatedClient adminUser
                let! created = WebhookTestHelpers.createRuleAsync adminClient repositoryId branchId

                let enableParameters =
                    WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.EnableWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

                let! enableResponse = adminClient.PostAsync("/webhook/rule/enable", createJsonContent enableParameters)
                let! enableText = enableResponse.Content.ReadAsStringAsync()
                Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), enableText)

                let testParameters =
                    WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.TestWebhookRuleParameters> repositoryId branchId (created.WebhookRuleId.ToString())

                testParameters.DedupeKey <- $"restart-contract-{Guid.NewGuid():N}"
                let! testResponse = adminClient.PostAsync("/webhook/rule/test", createJsonContent testParameters)
                let! testText = testResponse.Content.ReadAsStringAsync()
                Assert.That(testResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), testText)
                let createdDelivery = WebhookTestHelpers.readEnvelope<WebhookDelivery> testResponse testText

                let! deliveriesBeforeRestart =
                    adminClient.PostAsync(
                        "/webhook/delivery/list",
                        createJsonContent (WebhookTestHelpers.listDeliveryParameters repositoryId branchId (created.WebhookRuleId.ToString()))
                    )

                Assert.That(deliveriesBeforeRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                let! listedBeforeRestart = WebhookTestHelpers.readEnvelopeAsync<WebhookDelivery array> deliveriesBeforeRestart

                Assert.That(listedBeforeRestart |> Array.map (fun delivery -> delivery.WebhookDeliveryId), Does.Contain(createdDelivery.WebhookDeliveryId))

                return
                    {
                        RepositoryId = repositoryId
                        BranchId = branchId
                        AdminUser = adminUser
                        WebhookRuleId = created.WebhookRuleId
                        WebhookDeliveryId = createdDelivery.WebhookDeliveryId
                    }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart Webhook preparation failed.", ex))
        }

    /// Confirms the prepared Webhook rule is still enabled, and its delivery is gone, after the shared Grace.Server restart.
    let verifyAfterRestartAsync context =
        task {
            use adminClient = WebhookTestHelpers.createAuthenticatedClient context.AdminUser

            // Webhook rules are saved for each Repository. Deliveries, including those waiting for a retry, are still only
            // in this server's memory.
            let! rulesAfterRestart =
                adminClient.PostAsync("/webhook/rule/list", createJsonContent (WebhookTestHelpers.listRuleParameters context.RepositoryId context.BranchId))

            let! rulesAfterRestartText = rulesAfterRestart.Content.ReadAsStringAsync()
            Assert.That(rulesAfterRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK), rulesAfterRestartText)
            let listedRulesAfterRestart = WebhookTestHelpers.readEnvelope<WebhookRule array> rulesAfterRestart rulesAfterRestartText

            Assert.That(
                listedRulesAfterRestart
                |> Array.exists (fun rule ->
                    rule.WebhookRuleId = context.WebhookRuleId
                    && rule.Status = WebhookRuleStatus.Enabled),
                Is.True
            )

            let! deliveriesAfterRestart =
                adminClient.PostAsync(
                    "/webhook/delivery/list",
                    createJsonContent (WebhookTestHelpers.listDeliveryParameters context.RepositoryId context.BranchId (context.WebhookRuleId.ToString()))
                )

            let! deliveriesAfterRestartText = deliveriesAfterRestart.Content.ReadAsStringAsync()
            Assert.That(deliveriesAfterRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK), deliveriesAfterRestartText)
            let listedDeliveriesAfterRestart = WebhookTestHelpers.readEnvelope<WebhookDelivery array> deliveriesAfterRestart deliveriesAfterRestartText

            Assert.That(
                listedDeliveriesAfterRestart
                |> Array.exists (fun delivery -> delivery.WebhookDeliveryId = context.WebhookDeliveryId),
                Is.False
            )

            // The rule is saved, so delete it. Otherwise it stays enabled for events from later tests.
            let deleteParameters =
                WebhookTestHelpers.ruleIdParameters<Parameters.Webhook.DeleteWebhookRuleParameters>
                    context.RepositoryId
                    context.BranchId
                    (context.WebhookRuleId.ToString())

            let! deleteResponse = adminClient.PostAsync("/webhook/rule/delete", createJsonContent deleteParameters)
            Assert.That(deleteResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }
