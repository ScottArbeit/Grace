namespace Grace.SDK

open Grace.SDK.Common
open Grace.Shared.Parameters.Webhook
open Grace.Types.Webhooks
open System.Collections.Generic

/// Server webhook-rule contract returned by webhook rule endpoints.
type WebhookRuleDto = Grace.Types.Webhooks.WebhookRule
/// Server webhook-delivery contract returned by webhook delivery endpoints.
type WebhookDeliveryDto = Grace.Types.Webhooks.WebhookDelivery

/// SDK entry point for webhook rule configuration and test-delivery recording.
type WebhookRule() =
    /// Registers a webhook rule and destination URL for the requested repository or branch scope.
    static member public Create(parameters: CreateWebhookRuleParameters) =
        postServer<CreateWebhookRuleParameters, WebhookRuleSecret>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/create")

    /// Replaces the rule's signing secret and returns it once.
    static member public RotateSecret(parameters: RotateWebhookSecretParameters) =
        postServer<RotateWebhookSecretParameters, WebhookRuleSecret>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/rotateSecret")

    /// Lists webhook rules for a repository or branch scope.
    static member public List(parameters: ListWebhookRulesParameters) =
        postServer<ListWebhookRulesParameters, IReadOnlyList<WebhookRuleDto>>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/list")

    /// Shows a single webhook rule.
    static member public Show(parameters: ShowWebhookRuleParameters) =
        postServer<ShowWebhookRuleParameters, WebhookRuleDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/show")

    /// Updates a webhook rule.
    static member public Update(parameters: UpdateWebhookRuleParameters) =
        postServer<UpdateWebhookRuleParameters, WebhookRuleDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/update")

    /// Enables a webhook rule.
    static member public Enable(parameters: EnableWebhookRuleParameters) =
        postServer<EnableWebhookRuleParameters, WebhookRuleDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/enable")

    /// Disables a webhook rule.
    static member public Disable(parameters: DisableWebhookRuleParameters) =
        postServer<DisableWebhookRuleParameters, WebhookRuleDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/disable")

    /// Deletes a webhook rule.
    static member public Delete(parameters: DeleteWebhookRuleParameters) =
        postServer<DeleteWebhookRuleParameters, WebhookRuleDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/delete")

    /// Records a pending test delivery for the webhook rule without dispatching it.
    static member public Test(parameters: TestWebhookRuleParameters) =
        postServer<TestWebhookRuleParameters, WebhookDeliveryDto>(parameters |> ensureCorrelationIdIsSet, "webhook/rule/test")

/// SDK entry point for inspecting recorded webhook delivery attempts.
type WebhookDelivery() =
    /// Lists webhook deliveries for a repository or branch scope.
    static member public List(parameters: ListWebhookDeliveriesParameters) =
        postServer<ListWebhookDeliveriesParameters, IReadOnlyList<WebhookDeliveryDto>>(parameters |> ensureCorrelationIdIsSet, "webhook/delivery/list")

    /// Shows a single webhook delivery.
    static member public Show(parameters: ShowWebhookDeliveryParameters) =
        postServer<ShowWebhookDeliveryParameters, WebhookDeliveryDto>(parameters |> ensureCorrelationIdIsSet, "webhook/delivery/show")
