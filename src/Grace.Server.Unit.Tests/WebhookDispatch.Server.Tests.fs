namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.WebhookDispatch
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Events
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.FileProviders
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Text.Json

/// Groups server unit test helpers for webhook Dispatch Test Helpers.
module internal WebhookDispatchTestHelpers =

    /// Inline messages must never touch storage.
    let noBlobs: RetryBlobs =
        {
            Write = fun _ _ _ -> failwith "Unexpected Blob write"
            Read = fun _ _ -> failwith "Unexpected Blob read"
            Delete = fun _ _ _ -> failwith "Unexpected Blob delete"
        }

    /// Covers test Host Environment behavior in no-Aspire server unit tests.
    type TestHostEnvironment() =
        interface IHostEnvironment with
            /// Stores the test application Name value used by validation scenarios.
            member val ApplicationName = "Grace.Server.Tests" with get, set
            /// Stores the test environment Name value used by validation scenarios.
            member val EnvironmentName = Environments.Production with get, set
            /// Stores the test content Root Path value used by validation scenarios.
            member val ContentRootPath = Environment.CurrentDirectory with get, set
            /// Stores the test content Root File Provider value used by validation scenarios.
            member val ContentRootFileProvider = NullFileProvider() :> IFileProvider with get, set

    /// Use only an inert test key, independent of the public version.
    let signTestMaterial (material: byte array) = Task.FromResult(Some(WebhookSecrets.sign (Encoding.UTF8.GetBytes "fabricated-test-only") material))

    /// Covers recording Transport behavior in no-Aspire server unit tests.
    type RecordingTransport(results: OutboundWebhookResult list) =
        let requests = List<OutboundWebhookRequest>()
        let mutable remainingResults = results

        /// Exposes recorded outbound webhook requests for assertions.
        member _.Requests = requests |> Seq.toArray

        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(request, _) =
                task {
                    requests.Add request

                    match remainingResults with
                    | result :: tail ->
                        remainingResults <- tail
                        return result
                    | [] -> return OutboundWebhookResult.Succeeded 200
                }

    /// Covers throwing Transport behavior in no-Aspire server unit tests.
    type ThrowingTransport() =
        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(_, _) =
                task {
                    return
                        raise (
                            InvalidOperationException(
                                "simulated outbound failure token=super-secret-token url=https://example.test/hook?signature=signed-secret"
                            )
                        )
                }

    /// Covers scripted Transport behavior in no-Aspire server unit tests.
    type ScriptedTransport(steps: (OutboundWebhookRequest -> CancellationToken -> Task<OutboundWebhookResult>) list) =
        let requests = List<OutboundWebhookRequest>()
        let mutable remainingSteps = steps

        /// Exposes recorded outbound webhook requests for assertions.
        member _.Requests = requests |> Seq.toArray

        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(request, cancellationToken) =
                task {
                    requests.Add request

                    match remainingSteps with
                    | step :: tail ->
                        remainingSteps <- tail
                        return! step request cancellationToken
                    | [] -> return OutboundWebhookResult.Succeeded 200
                }

    /// Covers canceling Transport behavior in no-Aspire server unit tests.
    type CancelingTransport(cancellationTokenSource: CancellationTokenSource) =
        let requests = List<OutboundWebhookRequest>()

        /// Exposes recorded outbound webhook requests for assertions.
        member _.Requests = requests |> Seq.toArray

        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(request, cancellationToken) =
                task {
                    requests.Add request
                    cancellationTokenSource.Cancel()
                    return raise (OperationCanceledException(cancellationToken))
                }

    /// Covers cancel After Success Transport behavior in no-Aspire server unit tests.
    type CancelAfterSuccessTransport(cancellationTokenSource: CancellationTokenSource) =
        let requests = List<OutboundWebhookRequest>()

        /// Exposes recorded outbound webhook requests for assertions.
        member _.Requests = requests |> Seq.toArray

        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(request, _) =
                task {
                    requests.Add request
                    cancellationTokenSource.Cancel()
                    return OutboundWebhookResult.Succeeded 200
                }

    /// Covers blocking Success Transport behavior in no-Aspire server unit tests.
    type BlockingSuccessTransport() =
        let requests = ConcurrentBag<OutboundWebhookRequest>()
        let firstRequest = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        /// Exposes recorded outbound webhook requests for assertions.
        member _.Requests = requests.ToArray()

        /// Waits until the blocking transport records its first outbound request.
        member _.WaitForFirstRequestAsync() = firstRequest.Task

        /// Releases the blocking transport so the pending send can finish.
        member _.Release() = release.TrySetResult(()) |> ignore

        interface IOutboundWebhookTransport with
            member _.SignAsync(_, material) = signTestMaterial material

            /// Sends an outbound webhook request through the scripted test transport.
            member _.SendAsync(request, _) =
                task {
                    requests.Add request
                    firstRequest.TrySetResult(()) |> ignore

                    do! release.Task
                    return OutboundWebhookResult.Succeeded 200
                }

    let observeDrainsAsync timeout (drains: Task list) =
        task {
            let errors = ResizeArray<Exception>()

            for drain in drains do
                try
                    do! drain.WaitAsync(timeout: TimeSpan)
                with error ->
                    errors.Add(error)

            return List.ofSeq errors, drains |> List.forall (fun drain -> drain.IsCompleted)
        }

    let configuration: IConfiguration = ConfigurationBuilder().Build()

    let hostEnvironment = TestHostEnvironment() :> IHostEnvironment

    let logger = NullLogger.Instance

    /// Constructs metadata fixtures used by the server unit webhook Dispatch assertions.
    let metadata ownerId organizationId repositoryId targetBranchId promotionSetId correlationId =
        let properties = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        properties[nameof OwnerId] <- $"{ownerId}"
        properties[nameof OrganizationId] <- $"{organizationId}"
        properties[nameof RepositoryId] <- $"{repositoryId}"
        properties[nameof BranchId] <- $"{targetBranchId}"
        properties[nameof PromotionSetId] <- $"{promotionSetId}"
        properties["ActorId"] <- $"{promotionSetId}"

        {
            Timestamp = Instant.FromUtc(2026, 6, 2, 12, 0)
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Option.None
            Properties = properties
        }

    /// Builds applied Event test data for the server unit webhook Dispatch scenarios in this file.
    let appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId =
        let promotionSetEvent: PromotionSetEvent =
            {
                Event = PromotionSetEventType.Applied terminalReferenceId
                Metadata = metadata ownerId organizationId repositoryId targetBranchId promotionSetId "corr-webhook"
            }

        GraceEvent.PromotionSetEvent promotionSetEvent

    /// Builds a private applied event that must not reach external webhook fanout before reference reveal.
    let privateAppliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId =
        let eventMetadata = metadata ownerId organizationId repositoryId targetBranchId promotionSetId "corr-webhook-private"
        eventMetadata.Properties["Visibility"] <- $"{ResourceVisibility.Private}"
        eventMetadata.Properties["Ownership"] <- $"{ResourceOwnership.ContributorOwned}"

        GraceEvent.PromotionSetEvent { Event = PromotionSetEventType.Applied terminalReferenceId; Metadata = eventMetadata }

    /// Builds a reveal event that is the first public publication point for a private PromotionSet terminal reference.
    let terminalReferenceRevealEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId =
        let eventMetadata = metadata ownerId organizationId repositoryId targetBranchId promotionSetId "corr-webhook-reveal"
        eventMetadata.Properties[nameof ReferenceId] <- $"{terminalReferenceId}"
        eventMetadata.Properties["TerminalPromotionReferenceId"] <- $"{terminalReferenceId}"
        eventMetadata.Properties["ReferenceRevealOperationId"] <- "reveal-op-1"

        let referenceEvent: ReferenceEvent =
            {
                Event = ReferenceEventType.Revealed("reveal-op-1", "reviewer@example.test", "accepted", ResourceVisibility.Private, ResourceVisibility.Public)
                Metadata = eventMetadata
            }

        GraceEvent.ReferenceEvent referenceEvent

    /// Builds a non-terminal reference reveal event that must not publish PromotionSet apply.
    let genericReferenceRevealEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId =
        let eventMetadata = metadata ownerId organizationId repositoryId targetBranchId promotionSetId "corr-webhook-generic-reveal"
        eventMetadata.Properties[nameof ReferenceId] <- $"{terminalReferenceId}"

        let referenceEvent: ReferenceEvent =
            {
                Event = ReferenceEventType.Revealed("reveal-op-1", "reviewer@example.test", "accepted", ResourceVisibility.Private, ResourceVisibility.Public)
                Metadata = eventMetadata
            }

        GraceEvent.ReferenceEvent referenceEvent

    /// Builds rule test data for the server unit webhook Dispatch scenarios in this file.
    let rule ruleId ownerId organizationId repositoryId targetBranchId =
        { WebhookRule.Default with
            WebhookRuleId = ruleId
            EventName = ExternalWebhookEventRegistry.PromotionSetAppliedName
            EventVersion = 1
            Scope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; TargetBranchId = targetBranchId }
            Url = { Url = "https://8.8.8.8/grace?token=secret"; Safety = OutboundUrlSafety.PublicHttps }
            SigningSecretVersion = "test-secret-v1"
            RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
            Status = WebhookRuleStatus.Enabled
            CreatedBy = UserId "tester"
            CreatedAt = Instant.FromUtc(2026, 6, 2, 11, 0)
        }

    /// The rules dispatch is given, standing in for the Repository's saved rules.
    let private savedRules = ConcurrentDictionary<WebhookRuleId, WebhookRule>()

    /// Saves or replaces one rule.
    let saveRule (rule: WebhookRule) =
        savedRules[rule.WebhookRuleId] <- rule
        rule

    /// Returns the rules as saved now.
    let currentRules () = savedRules.Values |> Seq.toArray

    /// Reads the Repository again for each waiting delivery.
    let readRules repositoryId _ =
        currentRules ()
        |> Array.filter (fun rule -> rule.Scope.RepositoryId = repositoryId)
        |> Task.FromResult

    /// Forgets every rule and delivery.
    let clear () =
        savedRules.Clear()
        WebhookStore.clearForTests ()

    /// A source recheck that finds every delivery's source established and visible, for tests of ordinary delivery.
    let sourceVisible: DeliverySourceRecheck = fun _ _ -> Task.FromResult true

    /// Builds dispatch test data for the server unit webhook Dispatch scenarios in this file.
    let dispatch transport graceEvent =
        WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
            Option.None
            logger
            configuration
            hostEnvironment
            transport
            sourceVisible
            (Some true)
            (currentRules ())
            graceEvent
            CancellationToken.None

    /// Builds dispatch test data with a current source visibility decision for stale-projection assertions.
    let dispatchWithCurrentVisibility currentSourceAllowsProjection transport graceEvent =
        WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
            Option.None
            logger
            configuration
            hostEnvironment
            transport
            sourceVisible
            currentSourceAllowsProjection
            (currentRules ())
            graceEvent
            CancellationToken.None

/// Covers webhook Dispatch Unit behavior in no-Aspire server unit tests.
[<NonParallelizable>]
type WebhookDispatchUnitTests() =

    /// Verifies that set Up.
    [<SetUp>]
    member _.SetUp() = WebhookDispatchTestHelpers.clear ()

    /// A preparation failure must leave the next rule and the next due retry runnable.
    [<TestCase("build")>]
    [<TestCase("lookup")>]
    [<TestCase("reject")>]
    member _.DeliveryContinuation(failure: string) =
        task {
            let owner, org, repo, branch = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let scope = { WebhookScope.Default with OwnerId = owner; OrganizationId = org; RepositoryId = repo; TargetBranchId = Some branch }

            let first =
                { WebhookRule.Default with
                    WebhookRuleId = Guid.NewGuid()
                    Scope = scope
                    EventName = ExternalWebhookEventRegistry.PromotionSetAppliedName
                    EventVersion = 1
                    Status = WebhookRuleStatus.Enabled
                    Url = { Url = "https://receiver.invalid/"; Safety = OutboundUrlSafety.PublicHttps }
                    RetryPolicy = { MaxAttempts = 2; InitialDelaySeconds = 2; MaxDelaySeconds = 2 }
                }

            let second = { first with WebhookRuleId = Guid.NewGuid(); RetryPolicy = { first.RetryPolicy with InitialDelaySeconds = 30; MaxDelaySeconds = 30 } }
            let rules = [| first; second |]
            let mutable pass = 0
            let calls = ResizeArray<Guid>()

            /// Simulate the first receiver's failure without preparing any headers or contacting a host.
            let prepare _ (rule: WebhookRule) (delivery: WebhookDelivery) _ _ =
                calls.Add rule.WebhookRuleId

                if rule.WebhookRuleId = first.WebhookRuleId && failure = "build" then
                    invalidOp "private construction detail"

                if rule.WebhookRuleId = first.WebhookRuleId && pass = 0 then
                    Error ValidationFailure.HostLookupFailed
                elif rule.WebhookRuleId = first.WebhookRuleId && failure = "reject" then
                    Error(ValidationFailure.UnsafeHostRejected "blocked")
                else
                    Ok
                        {
                            DeliveryId = delivery.WebhookDeliveryId
                            Url = Uri(rule.Url.Url)
                            UrlSafety = rule.Url.Safety
                            RedactedUrl = ""
                            Headers = Dictionary<string, string>()
                            PayloadJson = ""
                        }
                |> Result.map Some
                |> Task.FromResult

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ TransientFailure(Some 503, "busy") ])
            let log = WebhookDispatchTestHelpers.logger
            let event = WebhookDispatchTestHelpers.appliedEvent owner org repo branch (Guid.NewGuid()) (Guid.NewGuid())

            let! initial =
                dispatchWith prepare Option.None log transport WebhookDispatchTestHelpers.sourceVisible (Some true) rules event CancellationToken.None

            Assert.That(initial.FailedCount, Is.EqualTo(2))
            /// Inspect the persisted row after each pass.
            let row () = (WebhookStore.listDeliveries scope first.WebhookRuleId true)[0]
            let waiting = row ()
            Assert.That(waiting.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
            Assert.That(waiting.LastError.Value, Does.Not.Contain("private construction detail"))
            Assert.That(waiting.NextAttemptAt.Value - waiting.LastAttemptAt.Value, Is.GreaterThanOrEqualTo(Duration.FromSeconds(2.0)))

            if failure <> "build" then
                Assert.That(waiting.LastError.Value, Does.Contain("hostname"))

            pass <- 1

            let! result =
                processScheduledRetriesWith
                    prepare
                    (fun _ _ -> Task.FromResult rules)
                    log
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    Instant.MaxValue
                    2
                    CancellationToken.None

            Assert.That(
                calls.ToArray(),
                Is.EqualTo(
                    [|
                        first.WebhookRuleId
                        second.WebhookRuleId
                        first.WebhookRuleId
                        second.WebhookRuleId
                    |]
                )
            )

            Assert.That(result.DeliveredCount, Is.EqualTo(if failure = "lookup" then 2 else 1))
            Assert.That((row ()).AttemptCount, Is.EqualTo(if failure = "reject" then 1 else 2))
            Assert.That((row ()).NextAttemptAt.IsNone, Is.True)

            Assert.That(
                (row ()).Status,
                Is.EqualTo(
                    if failure <> "lookup" then
                        WebhookDeliveryStatus.DeadLettered
                    else
                        WebhookDeliveryStatus.Succeeded
                )
            )
        }

    /// Only temporary redirects with an allowed destination or unavailable lookup can retry the original URL.
    [<TestCase(301, "allowed")>]
    [<TestCase(308, "allowed")>]
    [<TestCase(302, "allowed")>]
    [<TestCase(303, "allowed")>]
    [<TestCase(307, "allowed")>]
    [<TestCase(301, "lookup")>]
    [<TestCase(308, "lookup")>]
    [<TestCase(302, "lookup")>]
    [<TestCase(303, "lookup")>]
    [<TestCase(307, "lookup")>]
    [<TestCase(307, "blocked")>]
    [<TestCase(302, "invalid")>]
    member _.DeliveryRedirectAdvice(code: int, destination: string) =
        task {
            let id = Guid.NewGuid()
            let url = Uri("https://original.invalid/")

            let rule =
                { WebhookRule.Default with
                    WebhookRuleId = Guid.NewGuid()
                    Status = WebhookRuleStatus.Enabled
                    Url = { Url = url.AbsoluteUri; Safety = OutboundUrlSafety.PublicHttps }
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 2 }
                }

            let due =
                { WebhookDelivery.Default with
                    WebhookDeliveryId = id
                    WebhookRuleId = rule.WebhookRuleId
                    EventName = rule.EventName
                    EventVersion = rule.EventVersion
                    Status = WebhookDeliveryStatus.RetryScheduled
                    NextAttemptAt = Some Instant.MinValue
                    AttemptCount = 1
                }

            WebhookStore.addDelivery due |> ignore
            WebhookStore.addDeliveryRuleSnapshot id rule |> ignore
            WebhookStore.addDeliveryPayload id "{}" |> ignore
            /// Capture only the server's abandonment reason.
            let reasons = ResizeArray<string>()

            let logger =
                { new Microsoft.Extensions.Logging.ILogger with
                    member _.BeginScope<'TState>(_: 'TState) = null
                    member _.IsEnabled _ = true
                    member _.Log<'TState>(_, _, state: 'TState, error, formatter) = reasons.Add(formatter.Invoke(state, error))
                }

            /// A synthetic request records which rule URL each attempt used.
            let prepare _ (current: WebhookRule) _ _ _ =
                Ok
                    {
                        DeliveryId = id
                        Url = Uri(current.Url.Url)
                        UrlSafety = current.Url.Safety
                        RedactedUrl = ""
                        Headers = Dictionary<string, string>()
                        PayloadJson = ""
                    }
                |> Result.map Some
                |> Task.FromResult

            let failure =
                match destination with
                | "lookup" -> Some ValidationFailure.HostLookupFailed
                | "blocked" -> Some(ValidationFailure.UnsafeHostRejected "blocked")
                | "invalid" -> Some ValidationFailure.InvalidUri
                | _ -> Option.None

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ redirectResult code failure ])

            /// Re-read the original rule for each due retry.
            let drain () =
                processScheduledRetriesWith
                    prepare
                    (fun _ _ -> Task.FromResult [| rule |])
                    logger
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    Instant.MaxValue
                    1
                    CancellationToken.None

            let! _ = drain ()
            let saved = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            Assert.That(saved.LastStatusCode, Is.EqualTo(Some code))

            if code = 301 || code = 308 then
                Assert.That(saved.Status, Is.EqualTo(WebhookDeliveryStatus.Failed))
                Assert.That(saved.NextAttemptAt.IsNone, Is.True)
                Assert.That(saved.LastError.Value, Does.Contain("Update"))
                Assert.That(reasons |> Seq.exists (fun line -> line.Contains("Update the webhook rule")), Is.True)
            elif destination = "blocked" || destination = "invalid" then
                Assert.That(saved.Status, Is.EqualTo(WebhookDeliveryStatus.Failed))
                Assert.That(saved.NextAttemptAt.IsNone, Is.True)
                Assert.That(saved.LastError.Value, Does.Contain("Redirect rejected"))
            else
                Assert.That(saved.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
                Assert.That(saved.LastError.Value, Does.Contain("original URL"))

                if destination = "lookup" then
                    Assert.That(saved.LastError.Value, Does.Contain("hostname"))

                let! retry = drain ()
                Assert.That(retry.DeliveredCount, Is.EqualTo(1))
                Assert.That(transport.Requests[1].Url, Is.EqualTo(url))
        }

    /// A partial route or a shared event topic could lose deliveries or expose retry bodies to event consumers.
    [<Test>]
    member _.WebhookRetrySubscriptionIsSeparateFromGraceEvents() =
        Assert.That((retryRoute "events" "" "").IsNone, Is.True)
        Assert.That(retryRoute "events" "retries" "grace-server", Is.EqualTo(Some("retries", "grace-server")))

        for topic, subscription in
            [
                "retries", ""
                "", "grace-server"
                "EVENTS", "other"
                "events/subscriptions/other", "server"
            ] do
            Assert.Throws<InvalidOperationException>(fun () -> retryRoute "events" topic subscription |> ignore)
            |> ignore

    /// Startup constructs the retry connection before hosted services begin receiving Grace events.
    [<Test>]
    member _.RetryTopicIsOptInAndRejectsPartialConfigurationAtConstruction() =
        task {
            let configuration = ConfigurationBuilder().AddInMemoryCollection().Build() :> IConfiguration

            let topic = "grace:azure_service_bus:webhook_retry_topic"
            let subscription = "grace:azure_service_bus:webhook_retry_subscription"
            use disabled = new RetryTopicConnection(configuration)
            Assert.That(disabled.Retries.IsNone, Is.True)

            for topicName, subscriptionName in [ "retries", ""; "", "grace-server" ] do
                configuration[topic] <- topicName
                configuration[subscription] <- subscriptionName

                Assert.Throws<InvalidOperationException>(fun () -> new RetryTopicConnection(configuration) |> ignore)
                |> ignore

            configuration[topic] <- "gracewebhookretries"
            configuration[subscription] <- "grace-server"
            use enabled = new RetryTopicConnection(configuration)
            Assert.That(enabled.Retries.IsSome, Is.True)
        }

    /// Both inline bytes and an oversized payload reference retain the received partition without a transfer hop.
    [<Test>]
    member _.WebhookReplacementStaysOnTheReceivedPartition() =
        let due = Instant.FromUtc(2026, 12, 27, 12, 0)
        let initial = retryTopicMessage Option.None due [| 1uy |]
        Assert.That(initial.PartitionKey, Is.Not.Null.And.Not.Empty)
        Assert.That(initial.ScheduledEnqueueTime, Is.EqualTo(due.ToDateTimeOffset()))

        for body in [ [| 2uy |]; Encoding.UTF8.GetBytes("GraceWebhookBlob1:reference") ] do
            let replacement = retryTopicMessage (Some initial.PartitionKey) due body
            Assert.That(replacement.Body.ToArray(), Is.EqualTo(body))
            Assert.That(replacement.PartitionKey, Is.EqualTo(initial.PartitionKey))
            Assert.That(replacement.TransactionPartitionKey, Is.Null)
            Assert.That(replacement.ScheduledEnqueueTime, Is.EqualTo(due.ToDateTimeOffset()))

    /// A failed rule read must reach the event consumer, which retries the event. An empty list would drop its webhooks.
    [<Test>]
    member _.``a failed rule read is an error and only webhook events read rules``() =
        task {
            let repositoryId = Guid.NewGuid()

            let applied =
                WebhookDispatchTestHelpers.appliedEvent (Guid.NewGuid()) (Guid.NewGuid()) repositoryId (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid())

            let read = List<RepositoryId>()

            let failingRead repositoryId _ =
                read.Add repositoryId
                Task.FromException<WebhookRule array>(TimeoutException "rules unavailable")

            let operation = Func<Task>(fun () -> WebhookDispatch.readRulesForEvent failingRead (Some true) "corr-rules" applied :> Task)
            let! _ = Assert.ThrowsAsync<TimeoutException>(operation)
            Assert.That(read, Is.EqualTo [| repositoryId |])

            let! hidden = WebhookDispatch.readRulesForEvent failingRead (Some false) "corr-rules" applied
            Assert.That(hidden, Is.Empty)
            Assert.That(read.Count, Is.EqualTo 1, "An event that sends no webhook must not read rules.")
        }

    /// Rule routes look only in the Repository the caller names, and a failed read isn't reported as a missing rule.
    [<Test>]
    member _.``finding a saved rule requires RepositoryId and reports a failed read``() =
        task {
            let repositoryId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) repositoryId Option.None

            let parameters repositoryId (webhookRuleId: Guid) =
                Grace.Shared.Parameters.Webhook.ShowWebhookRuleParameters(RepositoryId = repositoryId, WebhookRuleId = $"{webhookRuleId}")

            let readRules requested _ = Task.FromResult(if requested = repositoryId then [| rule |] else Array.empty)

            for missing in [ String.Empty; "not-a-guid"; $"{Guid.Empty}" ] do
                let! result = WebhookRule.findSavedRuleWith readRules "corr-rules" (parameters missing rule.WebhookRuleId)
                Assert.That(Result.isError result, Is.True, $"RepositoryId '{missing}' must be refused.")

            let! found = WebhookRule.findSavedRuleWith readRules "corr-rules" (parameters $"{repositoryId}" rule.WebhookRuleId)
            let! unknown = WebhookRule.findSavedRuleWith readRules "corr-rules" (parameters $"{repositoryId}" (Guid.NewGuid()))
            let! elsewhere = WebhookRule.findSavedRuleWith readRules "corr-rules" (parameters $"{Guid.NewGuid()}" rule.WebhookRuleId)
            Assert.That((found = Ok(Some rule)), Is.True)
            Assert.That((unknown = Ok Option.None), Is.True)
            Assert.That((elsewhere = Ok Option.None), Is.True)

            let failingRead _ _ = Task.FromException<WebhookRule array>(TimeoutException "rules unavailable")

            let operation =
                Func<Task>(fun () -> WebhookRule.findSavedRuleWith failingRead "corr-rules" (parameters $"{repositoryId}" rule.WebhookRuleId) :> Task)

            let! _ = Assert.ThrowsAsync<TimeoutException>(operation)
            ()
        }

    /// Verifies that committed Promotion Set Applied Creates Signed Versioned Delivery For Matching Rule.
    [<Test>]
    member _.CommittedPromotionSetAppliedCreatesSignedVersionedDeliveryForMatchingRule() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(1))
            Assert.That(result.DeliveredCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let request = transport.Requests[0]
            Assert.That(request.Headers["x-grace-webhook-event-name"], Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))
            Assert.That(request.Headers["x-grace-webhook-event-version"], Is.EqualTo("1"))
            Assert.That(request.Headers["x-grace-webhook-signature"], Does.StartWith("sha256="))
            Assert.That(request.Headers["x-grace-webhook-signature"], Does.Not.Contain(rule.SigningSecretVersion))
            Assert.That(request.RedactedUrl, Does.Contain("token=REDACTED"))
            Assert.That(request.RedactedUrl, Does.Not.Contain("secret"))

            use payload = JsonDocument.Parse(request.PayloadJson)

            Assert.That(payload.RootElement.GetProperty("eventName").GetString(), Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))

            Assert.That(payload.RootElement.GetProperty("eventVersion").GetInt32(), Is.EqualTo(1))

            Assert.That(payload.RootElement.GetProperty("promotionSetId").GetGuid(), Is.EqualTo(promotionSetId))

            Assert.That(payload.RootElement.GetProperty("terminalPromotionReferenceId").GetGuid(), Is.EqualTo(terminalReferenceId))

            Assert.That(request.PayloadJson, Does.Not.Contain("DataJson"))
            Assert.That(request.PayloadJson, Does.Not.Contain("AutomationEventEnvelope"))

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Has.Count.EqualTo(1))
            Assert.That(deliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
            Assert.That(deliveries[0].AttemptCount, Is.EqualTo(1))
            Assert.That(deliveries[0].LastStatusCode, Is.EqualTo(Option.Some 202))
        }

    /// Verifies that private PromotionSet apply is suppressed before webhook dispatch fanout.
    [<Test>]
    member _.PrivatePromotionSetAppliedDoesNotCreateWebhookDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.privateAppliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(result.DeliveredCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Is.Empty)
        }

    /// Verifies that stale public apply metadata cannot publish a webhook when the source is currently hidden.
    [<Test>]
    member _.CurrentHiddenPromotionSetAppliedDoesNotCreateWebhookDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatchWithCurrentVisibility
                    (Some false)
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(result.DeliveredCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Is.Empty)
        }

    /// Verifies that a PromotionSet whose current source cannot be established creates no webhook delivery, even with
    /// public apply metadata (Issue #638, decision 4).
    [<Test>]
    member _.MissingCurrentPromotionSetSnapshotSuppressesPublicWebhookDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatchWithCurrentVisibility
                    Option.None
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Is.Empty)
        }

    /// Verifies that current public visibility does not replay a private apply event as a public webhook.
    [<Test>]
    member _.CurrentPublicPromotionSetDoesNotReplayPrivateWebhookDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatchWithCurrentVisibility
                    (Some true)
                    transport
                    (WebhookDispatchTestHelpers.privateAppliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(result.DeliveredCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Is.Empty)
        }

    /// Verifies that terminal reference reveal publishes private PromotionSet apply exactly once.
    [<Test>]
    member _.TerminalReferenceRevealPublishesPrivatePromotionSetAppliedOnce() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202; OutboundWebhookResult.Succeeded 202 ])

            let graceEvent =
                WebhookDispatchTestHelpers.terminalReferenceRevealEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId

            let! first = WebhookDispatchTestHelpers.dispatch transport graceEvent
            let! second = WebhookDispatchTestHelpers.dispatch transport graceEvent

            Assert.That(first.DeliveryCount, Is.EqualTo(1))
            Assert.That(first.DeliveredCount, Is.EqualTo(1))
            Assert.That(second.SkippedDuplicateCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            use payload = JsonDocument.Parse(transport.Requests[0].PayloadJson)
            let root = payload.RootElement
            Assert.That(root.GetProperty("eventName").GetString(), Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))
            Assert.That(root.GetProperty("promotionSetId").GetGuid(), Is.EqualTo(promotionSetId))

            Assert.That(root.GetProperty("terminalPromotionReferenceId").GetGuid(), Is.EqualTo(terminalReferenceId))
        }

    /// Verifies that generic reference reveal does not replay private PromotionSet history into webhooks.
    [<Test>]
    member _.GenericReferenceRevealDoesNotPublishPromotionSetApplied() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let referenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.genericReferenceRevealEvent ownerId organizationId repositoryId targetBranchId promotionSetId referenceId)

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)
        }

    /// A missing key schedules a retry without sending, consuming an attempt or recording exception details.
    [<Test>]
    member _.UnavailableSigningSecretDefersWithoutSending() =
        task {
            let id (n: int) = Guid.Parse($"00000000-0000-0000-0000-{n:D12}")
            let rule = WebhookDispatchTestHelpers.rule (id 1) (id 2) (id 3) (id 4) (Some(id 5))
            WebhookDispatchTestHelpers.saveRule rule |> ignore
            let mutable sent = false

            let unavailable =
                { new IOutboundWebhookTransport with
                    member _.SignAsync(_, _) = Task.FromResult Option.None

                    member _.SendAsync(_, _) =
                        sent <- true
                        Task.FromResult(OutboundWebhookResult.Succeeded 200)
                }

            let! _ = WebhookDispatchTestHelpers.dispatch unavailable (WebhookDispatchTestHelpers.appliedEvent (id 2) (id 3) (id 4) (id 5) (id 6) (id 7))
            let saved = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true |> Seq.exactlyOne
            Assert.That(sent, Is.False)
            Assert.That(saved.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
            Assert.That(saved.AttemptCount, Is.Zero)
            Assert.That(saved.NextAttemptAt.IsSome, Is.True)
            Assert.That(saved.LastError.Value, Does.Contain("signing secret unavailable"))
        }

    /// A pending signature cannot send. An unavailable result must leave the next attempt for the current rule.
    [<Test>]
    member _.PendingSigningDefersThenRereadsRotatedVersion() =
        task {
            let id (n: int) = Guid.Parse($"00000000-0000-0000-0000-{n:D12}")
            let rule = WebhookDispatchTestHelpers.rule (id 11) (id 12) (id 13) (id 14) (Some(id 15))
            WebhookDispatchTestHelpers.saveRule rule |> ignore
            let entered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let answer = TaskCompletionSource<string option>(TaskCreationOptions.RunContinuationsAsynchronously)
            let versions = ResizeArray<string>()
            let requests = ResizeArray<OutboundWebhookRequest>()

            let transport =
                { new IOutboundWebhookTransport with
                    member _.SignAsync(current, _) =
                        versions.Add current.SigningSecretVersion

                        if versions.Count = 1 then
                            entered.SetResult(())
                            answer.Task
                        else
                            Task.FromResult(Some "fabricated-digest")

                    member _.SendAsync(request, _) =
                        requests.Add request
                        Task.FromResult(OutboundWebhookResult.Succeeded 200)
                }

            let pending =
                WebhookDispatchTestHelpers.dispatch transport (WebhookDispatchTestHelpers.appliedEvent (id 12) (id 13) (id 14) (id 15) (id 16) (id 17))

            do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.0)
            let completedEarly = pending.IsCompleted
            let premature = requests.Count
            let rotated = { rule with SigningSecretVersion = "version-two" }
            WebhookDispatchTestHelpers.saveRule rotated |> ignore
            answer.SetResult(Option.None)
            let! _ = pending.WaitAsync(TimeSpan.FromSeconds 5.0)
            Assert.That(completedEarly, Is.False)
            Assert.That(premature, Is.Zero)
            Assert.That(requests, Is.Empty)
            let saved = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true |> Seq.exactlyOne
            Assert.That(saved.AttemptCount, Is.Zero)
            Assert.That(saved.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))

            let! retry =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (saved.NextAttemptAt.Value.Plus(Duration.FromSeconds 1.0))
                    10
                    CancellationToken.None

            Assert.That(retry.DeliveredCount, Is.EqualTo(1))
            Assert.That(versions.ToArray(), Is.EqualTo([| rule.SigningSecretVersion; rotated.SigningSecretVersion |]))
            let request = requests |> Seq.exactlyOne
            Assert.That(request.Headers["x-grace-webhook-signature-key-id"], Is.EqualTo(rotated.SigningSecretVersion))
            Assert.That(request.Headers["x-grace-webhook-signature"], Is.EqualTo("sha256=fabricated-digest"))
            let finished = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true |> Seq.exactlyOne
            Assert.That(finished.AttemptCount, Is.EqualTo(1))
            Assert.That(finished.NextAttemptAt.IsNone, Is.True)
        }

    /// Verifies that committed Delivery Headers Use Stable Sha256 Payload Digest And Hmac Preimage.
    [<Test>]
    member _.CommittedDeliveryHeadersUseStableSha256PayloadDigestAndHmacPreimage() =
        task {
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let targetBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let promotionSetId = Guid.Parse("55555555-5555-5555-5555-555555555555")
            let terminalReferenceId = Guid.Parse("66666666-6666-6666-6666-666666666666")

            let rule =
                WebhookDispatchTestHelpers.rule
                    (Guid.Parse("77777777-7777-7777-7777-777777777777"))
                    ownerId
                    organizationId
                    repositoryId
                    (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 202 ])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)

            Assert.That(result.DeliveredCount, Is.EqualTo(1))
            let request = transport.Requests |> Array.exactlyOne
            let payloadBytes = Encoding.UTF8.GetBytes request.PayloadJson

            let payloadSha256 =
                SHA256.HashData payloadBytes
                |> Array.map (fun value -> value.ToString("x2", Globalization.CultureInfo.InvariantCulture))
                |> String.concat String.Empty

            Assert.That(request.Headers["x-grace-webhook-payload-sha256"], Is.EqualTo(payloadSha256))
            Assert.That(request.Headers["x-grace-webhook-payload-sha256"], Does.Match("^[a-f0-9]{64}$"))

            let deliveryId = request.Headers["x-grace-webhook-delivery-id"]
            let timestamp = request.Headers["x-grace-webhook-timestamp"]
            let keyId = request.Headers["x-grace-webhook-signature-key-id"]
            let signedMaterial = Encoding.UTF8.GetBytes($"{deliveryId}.{timestamp}.{keyId}.{payloadSha256}")

            use incorrect = new HMACSHA256(Encoding.UTF8.GetBytes keyId)

            Assert.That(
                request.Headers["x-grace-webhook-signature"],
                Is.Not.EqualTo("sha256=" + Convert.ToHexStringLower(incorrect.ComputeHash signedMaterial))
            )

            use hmac = new HMACSHA256(Encoding.UTF8.GetBytes "fabricated-test-only")

            let expectedSignature =
                hmac.ComputeHash signedMaterial
                |> Array.map (fun value -> value.ToString("x2", Globalization.CultureInfo.InvariantCulture))
                |> String.concat String.Empty

            Assert.That(keyId, Is.EqualTo(rule.SigningSecretVersion))
            Assert.That(request.Headers["x-grace-webhook-signature"], Is.EqualTo($"sha256={expectedSignature}"))

            let tamperedPayloadSha256 =
                SHA256.HashData(Encoding.UTF8.GetBytes(request.PayloadJson + " "))
                |> Array.map (fun value -> value.ToString("x2", Globalization.CultureInfo.InvariantCulture))
                |> String.concat String.Empty

            Assert.That(tamperedPayloadSha256, Is.Not.EqualTo(payloadSha256))
            Assert.That(Encoding.UTF8.GetString(signedMaterial), Is.EqualTo($"{deliveryId}.{timestamp}.{rule.SigningSecretVersion}.{payloadSha256}"))
        }

    /// Verifies that non Matching Rule And Non Canonical Reference Source Do Not Create Delivery.
    [<Test>]
    member _.NonMatchingRuleAndNonCanonicalReferenceSourceDoNotCreateDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let matchingBranchId = Guid.NewGuid()
            let otherBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some otherBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId matchingBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.DeliveryCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)

            let referenceEvent: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            Guid.NewGuid(),
                            ownerId,
                            organizationId,
                            repositoryId,
                            otherBranchId,
                            Guid.NewGuid(),
                            Sha256Hash String.Empty,
                            Blake3Hash String.Empty,
                            ReferenceType.Promotion,
                            "promotion",
                            [ ReferenceLinkType.PromotionSetTerminal promotionSetId ],
                            System.Text.Json.Serialization.Skippable.Skip
                        )
                    Metadata = WebhookDispatchTestHelpers.metadata ownerId organizationId repositoryId otherBranchId promotionSetId "corr-reference"
                }

            let! referenceResult = WebhookDispatchTestHelpers.dispatch transport (GraceEvent.ReferenceEvent referenceEvent)
            Assert.That(referenceResult.DeliveryCount, Is.EqualTo(0))
            Assert.That(transport.Requests, Is.Empty)
        }

    /// Verifies that duplicate Committed Event Skips Existing Dedupe Key.
    [<Test>]
    member _.DuplicateCommittedEventSkipsExistingDedupeKey() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId Option.None
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.Succeeded 200; OutboundWebhookResult.Succeeded 200 ])

            let graceEvent = WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId
            let! first = WebhookDispatchTestHelpers.dispatch transport graceEvent
            let! second = WebhookDispatchTestHelpers.dispatch transport graceEvent

            Assert.That(first.DeliveryCount, Is.EqualTo(1))
            Assert.That(second.SkippedDuplicateCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Has.Count.EqualTo(1))
        }

    /// Verifies that concurrent Duplicate Committed Event Only Sends Once For Dedupe Key.
    [<Test>]
    member _.ConcurrentDuplicateCommittedEventOnlySendsOnceForDedupeKey() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId Option.None
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.BlockingSuccessTransport()
            let graceEvent = WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId

            let dispatches = [| for _ in 1..16 -> WebhookDispatchTestHelpers.dispatch transport graceEvent |]

            do! transport.WaitForFirstRequestAsync()
            transport.Release()

            let! results = Task.WhenAll dispatches

            Assert.That(results |> Array.sumBy (fun result -> result.DeliveryCount), Is.EqualTo(1))

            Assert.That(results |> Array.sumBy (fun result -> result.DeliveredCount), Is.EqualTo(1))

            Assert.That(results |> Array.sumBy (fun result -> result.SkippedDuplicateCount), Is.EqualTo(15))

            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Has.Count.EqualTo(1))
            Assert.That(deliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
        }

    /// Verifies that transient Failure Schedules Retry Without Blocking Committed Event Dispatch.
    [<Test>]
    member _.TransientFailureSchedulesRetryWithoutBlockingCommittedEventDispatch() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let transientRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            WebhookDispatchTestHelpers.saveRule transientRule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable token=response-secret")
                        OutboundWebhookResult.Succeeded 200
                    ]
                )

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.DeliveredCount, Is.EqualTo(0))
            Assert.That(result.FailedCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))
            let deliveries = WebhookStore.listDeliveries transientRule.Scope transientRule.WebhookRuleId true
            let delivery = deliveries[0]
            Assert.That(delivery.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
            Assert.That(delivery.AttemptCount, Is.EqualTo(1))
            Assert.That(delivery.NextAttemptAt, Is.Not.EqualTo(Option.None))
            Assert.That(delivery.LastError.Value, Does.Not.Contain("response-secret"))

            let! retryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (delivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            Assert.That(retryResult.DeliveredCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(2))
            let updatedDeliveries = WebhookStore.listDeliveries transientRule.Scope transientRule.WebhookRuleId true
            Assert.That(updatedDeliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
            Assert.That(updatedDeliveries[0].AttemptCount, Is.EqualTo(2))
        }

    /// Verifies that timeout Like Cancellation Schedules Retry And Does Not Abort Committed Event Batch.
    [<Test>]
    member _.TimeoutLikeCancellationSchedulesRetryAndDoesNotAbortCommittedEventBatch() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let timeoutRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            let successRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule timeoutRule |> ignore

            WebhookDispatchTestHelpers.saveRule successRule |> ignore

            let timeoutStep _ _ = task { return raise (TaskCanceledException("simulated request timeout")) }

            let successStep _ _ = task { return OutboundWebhookResult.Succeeded 200 }

            let transport = WebhookDispatchTestHelpers.ScriptedTransport([ timeoutStep; successStep ])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.DeliveryCount, Is.EqualTo(2))
            Assert.That(result.DeliveredCount, Is.EqualTo(1))
            Assert.That(result.FailedCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(2))

            let deliveries =
                WebhookStore.listDeliveries timeoutRule.Scope WebhookRuleId.Empty true
                |> Seq.toArray

            Assert.That(deliveries, Has.Length.EqualTo(2))

            Assert.That(
                deliveries
                |> Seq.filter (fun delivery -> delivery.Status = WebhookDeliveryStatus.Succeeded),
                Has.Exactly(1).Items
            )

            let retryDelivery =
                deliveries
                |> Seq.find (fun delivery -> delivery.Status = WebhookDeliveryStatus.RetryScheduled)

            Assert.That(retryDelivery.AttemptCount, Is.EqualTo(1))
            Assert.That(retryDelivery.LastError.Value, Does.Contain("simulated request timeout"))
            Assert.That(retryDelivery.NextAttemptAt, Is.Not.EqualTo(Option.None))
        }

    /// Verifies that committed Event Cancellation Between Rules Does Not Claim Or Send Next Rule.
    [<Test>]
    member _.CommittedEventCancellationBetweenRulesDoesNotClaimOrSendNextRule() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let firstRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            let secondRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule firstRule |> ignore

            WebhookDispatchTestHelpers.saveRule secondRule |> ignore

            use cancellationTokenSource = new CancellationTokenSource()
            let transport = WebhookDispatchTestHelpers.CancelAfterSuccessTransport(cancellationTokenSource)

            let operation =
                Func<Task>(fun () ->
                    task {
                        let! _ =
                            WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                                Option.None
                                WebhookDispatchTestHelpers.logger
                                WebhookDispatchTestHelpers.configuration
                                WebhookDispatchTestHelpers.hostEnvironment
                                transport
                                WebhookDispatchTestHelpers.sourceVisible
                                (Some true)
                                (WebhookDispatchTestHelpers.currentRules ())
                                (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))
                                cancellationTokenSource.Token

                        return ()
                    }
                    :> Task)

            let! _ = Assert.ThrowsAsync<OperationCanceledException>(operation)

            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let deliveries =
                WebhookStore.listDeliveries firstRule.Scope WebhookRuleId.Empty true
                |> Seq.toArray

            Assert.That(deliveries, Has.Length.EqualTo(1))
            Assert.That(deliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
            Assert.That(deliveries[0].AttemptCount, Is.EqualTo(1))
        }

    /// A waiting delivery uses the URL and signing key saved after the first attempt.
    [<Test>]
    member _.ScheduledRetryUsesCurrentUrlAndSigningKey() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let originalRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    Url = { Url = "https://8.8.8.8/original?token=original-secret"; Safety = OutboundUrlSafety.PublicHttps }
                    SigningSecretVersion = "original-secret-version"
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            WebhookDispatchTestHelpers.saveRule originalRule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        OutboundWebhookResult.Succeeded 200
                    ]
                )

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.FailedCount, Is.EqualTo(1))
            let delivery = (WebhookStore.listDeliveries originalRule.Scope originalRule.WebhookRuleId true)[0]

            let updatedRule =
                { originalRule with
                    Url = { Url = "https://8.8.4.4/updated?token=updated-secret"; Safety = OutboundUrlSafety.PublicHttps }
                    SigningSecretVersion = "updated-secret-version"
                }

            WebhookDispatchTestHelpers.saveRule updatedRule |> ignore

            let! retryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (delivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            Assert.That(retryResult.DeliveredCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(2))
            Assert.That(transport.Requests[1].Url.AbsoluteUri, Is.EqualTo(updatedRule.Url.Url))
            Assert.That(transport.Requests[1].Headers["x-grace-webhook-signature-key-id"], Is.EqualTo(updatedRule.SigningSecretVersion))
        }

    /// Either status stops the very next retry without another HTTP request.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.ScheduledRetryStopsWhenRuleIsDisabledOrDeleted(deleted: bool) =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let originalRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 4; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            WebhookDispatchTestHelpers.saveRule originalRule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        OutboundWebhookResult.Succeeded 200
                    ]
                )

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.FailedCount, Is.EqualTo(1))
            let firstDelivery = (WebhookStore.listDeliveries originalRule.Scope originalRule.WebhookRuleId true)[0]

            let status = if deleted then WebhookRuleStatus.Deleted else WebhookRuleStatus.Disabled

            WebhookDispatchTestHelpers.saveRule { originalRule with Status = status }
            |> ignore

            let! disabledRetryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (firstDelivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            Assert.That(disabledRetryResult.FailedCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))
            Assert.That(WebhookStore.listScheduledRetries Instant.MaxValue 10, Is.Empty)
        }

    /// Losing process memory and failing to read the rule must leave one queued retry with its original body.
    [<Test>]
    member _.QueuedRetrySurvivesRestartAndFailedRuleRead() =
        task {
            let repositoryId = Guid.NewGuid()
            let branch = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) repositoryId (Some branch)

            let event =
                WebhookDispatchTestHelpers.appliedEvent rule.Scope.OwnerId rule.Scope.OrganizationId repositoryId branch (Guid.NewGuid()) (Guid.NewGuid())

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ TransientFailure(Some 503, "busy") ])
            let pending = Queue<byte array>()

            let queue: RetryQueue =
                {
                    Blobs = WebhookDispatchTestHelpers.noBlobs
                    Schedule =
                        fun body _ _ ->
                            pending.Enqueue body
                            Task.CompletedTask
                    Receive =
                        fun _ ->
                            task {
                                /// Apply the topic send and subscription completion together.
                                let settle replacement (token: CancellationToken) =
                                    token.ThrowIfCancellationRequested()
                                    pending.Dequeue() |> ignore

                                    replacement |> Option.iter (fun (body, _) -> pending.Enqueue body)

                                    Task.CompletedTask

                                if pending.Count = 0 then
                                    return Option.None
                                else
                                    return
                                        Some
                                            {
                                                Body = pending.Peek()
                                                LockedUntil = fun () -> DateTimeOffset.UtcNow.AddMinutes(1.0)
                                                WaitForRenewal = fun delay token -> Task.Delay(delay, token)
                                                Renew = fun _ -> failwith "Unexpected renewal"
                                                Settle = settle
                                            }
                            }
                }

            let! _ =
                dispatchCommittedEventAsyncWithCurrentVisibility
                    (Some queue)
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (Some true)
                    [| rule |]
                    event
                    CancellationToken.None

            Assert.That(pending.Count, Is.EqualTo(1))
            WebhookStore.clearForTests ()

            /// Run one pass with a replacement rule reader after each simulated restart.
            let drain read =
                drainQueueOnceAsync
                    queue
                    read
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    1
                    CancellationToken.None

            let! deferred = drain (fun _ _ -> Task.FromException<WebhookRule array>(TimeoutException()))
            Assert.That(deferred.SkippedCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(1))
            Assert.That(pending.Count, Is.EqualTo(1))
            WebhookStore.clearForTests ()
            let updated = { rule with SigningSecretVersion = "rotated" }

            WebhookDispatchTestHelpers.saveRule updated |> ignore

            let! sent = drain WebhookDispatchTestHelpers.readRules
            Assert.That(sent.DeliveredCount, Is.EqualTo(1))
            Assert.That(pending.Count, Is.Zero)
            Assert.That(transport.Requests[1].DeliveryId, Is.EqualTo(transport.Requests[0].DeliveryId))
            Assert.That(transport.Requests[1].PayloadJson, Is.EqualTo(transport.Requests[0].PayloadJson))
            Assert.That(transport.Requests[1].Headers["x-grace-webhook-signature-key-id"], Is.EqualTo("rotated"))
        }

    /// Replay on the same server must retry the enqueue without repeating the POST.
    [<Test>]
    member _.FailedEnqueueReusesWaitingDelivery() =
        task {
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) Option.None
            let scope = rule.Scope

            let event =
                WebhookDispatchTestHelpers.appliedEvent scope.OwnerId scope.OrganizationId scope.RepositoryId (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid())

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ TransientFailure(Some 503, "busy") ])
            let ids = ResizeArray<Guid>()

            let queue: RetryQueue =
                {
                    Blobs = WebhookDispatchTestHelpers.noBlobs
                    Receive = fun _ -> failwith "Unexpected receive"
                    Schedule =
                        fun body _ _ ->
                            ids.Add((decodeRetry body).Delivery.WebhookDeliveryId)

                            if ids.Count = 1 then
                                raise (TimeoutException())

                            Task.CompletedTask
                }

            /// Replay exactly the same event and rule.
            let dispatch () =
                dispatchCommittedEventAsyncWithCurrentVisibility
                    (Some queue)
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (Some true)
                    [| rule |]
                    event
                    CancellationToken.None

            let! _ = Assert.ThrowsAsync<RetryScheduleFailed>(Func<Task>(fun () -> dispatch () :> Task))
            let! _ = dispatch ()
            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            Assert.That(ids.ToArray(), Is.EqualTo([| transport.Requests[0].DeliveryId; transport.Requests[0].DeliveryId |]))
        }

    /// A lost lock rolls back the replacement. Shutdown after POST still permits settlement.
    [<TestCase("lost")>]
    [<TestCase("shutdown")>]
    [<TestCase("zero")>]
    [<TestCase("missing")>]
    [<TestCase("renew")>]
    [<TestCase("during")>]
    [<TestCase("failed")>]
    member _.QueueSettlementPreservesOneChain(scenario: string) =
        task {
            use shutdown = new CancellationTokenSource()
            let original = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) Option.None
            let rule = { original with RetryPolicy = { original.RetryPolicy with InitialDelaySeconds = 0 } }

            let delivery =
                { WebhookDelivery.Default with
                    WebhookDeliveryId = Guid.NewGuid()
                    WebhookRuleId = rule.WebhookRuleId
                    EventName = rule.EventName
                    EventVersion = rule.EventVersion
                    AttemptCount = 1
                    Status = WebhookDeliveryStatus.RetryScheduled
                    NextAttemptAt = Some(getCurrentInstant ())
                }

            let body = encodeRetry { Delivery = delivery; Scope = rule.Scope; PayloadJson = "{}" }
            let other = { rule with WebhookRuleId = Guid.NewGuid(); Scope = { rule.Scope with RepositoryId = Guid.NewGuid() } }
            let second = { delivery with WebhookDeliveryId = Guid.NewGuid(); WebhookRuleId = other.WebhookRuleId }
            let otherBody = encodeRetry { Delivery = second; Scope = other.Scope; PayloadJson = "{}" }
            let inFlight = TaskCompletionSource<OutboundWebhookResult>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable postToken = CancellationToken.None
            let mutable scheduled = Option.None
            let started = getCurrentInstant ()
            let mutable pending = Some body
            let mutable posts = 0
            let mutable renewals = 0
            let mutable settlements = 0

            let transport =
                { new IOutboundWebhookTransport with
                    member _.SignAsync(_, material) = WebhookDispatchTestHelpers.signTestMaterial material

                    member _.SendAsync(request, token) =
                        posts <- posts + 1

                        if scenario = "shutdown" then
                            shutdown.Cancel()

                        if scenario = "during" || scenario = "failed" then
                            postToken <- token
                            inFlight.Task.WaitAsync(token)
                        elif
                            scenario = "shutdown"
                            || scenario = "renew"
                            || request.DeliveryId = second.WebhookDeliveryId
                        then
                            Task.FromResult(OutboundWebhookResult.Succeeded 200)
                        else
                            Task.FromResult(TransientFailure(Some 503, "busy"))
                }

            /// Simulate a rejected completion after staging the replacement.
            let settle (replacement: (byte array * Instant) option) (token: CancellationToken) =
                token.ThrowIfCancellationRequested()
                settlements <- settlements + 1

                if scenario = "lost" then
                    Assert.That(Option.isSome replacement, Is.True)
                    raise (InvalidOperationException("lock lost"))

                if scenario = "zero" && settlements = 1 then
                    let bytes, due = Option.get replacement
                    Assert.That(due, Is.GreaterThanOrEqualTo(started.Plus(Duration.FromSeconds(30.0))))
                    Assert.That((decodeRetry bytes).Delivery.NextAttemptAt, Is.EqualTo(Some due))
                    scheduled <- Some bytes
                    pending <- Some otherBody
                else
                    pending <- Option.map fst replacement

                Task.CompletedTask

            let queue: RetryQueue =
                {
                    Blobs = WebhookDispatchTestHelpers.noBlobs
                    Schedule = fun _ _ _ -> failwith "Replacement outside settlement"
                    Receive =
                        fun _ ->
                            pending
                            |> Option.map (fun bytes ->
                                {
                                    Body = bytes
                                    LockedUntil = fun () -> DateTimeOffset.UtcNow.AddSeconds(if scenario = "renew" && renewals = 0 then 1.0 else 60.0)
                                    WaitForRenewal = fun _ token -> if renewals = 0 then Task.CompletedTask else Task.Delay(Timeout.Infinite, token)
                                    Renew =
                                        fun _ ->
                                            renewals <- renewals + 1

                                            if scenario = "during" || scenario = "failed" then
                                                Assert.That(posts, Is.EqualTo(1))
                                                Assert.That(inFlight.Task.IsCompleted, Is.False)

                                                if scenario = "failed" then
                                                    raise (TimeoutException("renewal failed"))

                                                inFlight.SetResult(OutboundWebhookResult.Succeeded 200)

                                            Task.CompletedTask
                                    Settle = settle
                                })
                            |> Task.FromResult
                }

            /// Allow enough receives to expose immediate replay in the same pass.
            let drain () =
                drainQueueOnceAsync
                    queue
                    (fun repositoryId _ ->
                        if scenario = "missing" then Task.FromResult [||]
                        elif repositoryId = other.Scope.RepositoryId then Task.FromResult [| other |]
                        else Task.FromResult [| rule |])
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    10
                    shutdown.Token

            if scenario = "failed" then
                let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> drain () :> Task))
                Assert.That(postToken.IsCancellationRequested, Is.True)
                Assert.That(pending.Value, Is.EqualTo(body))
            elif scenario = "lost" then
                let! _ = Assert.ThrowsAsync<InvalidOperationException>(Func<Task>(fun () -> drain () :> Task))
                Assert.That(pending.Value, Is.EqualTo(body))
            else
                let! result = drain ()

                if scenario = "zero" then
                    Assert.That((decodeRetry scheduled.Value).Delivery.AttemptCount, Is.EqualTo(2))

                    Assert.That(result.DeliveredCount, Is.EqualTo(1))
                    Assert.That(result.RescheduledCount, Is.EqualTo(1))

                Assert.That(pending.IsNone, Is.True)

            let expected = if scenario = "zero" then 2 else 1
            Assert.That(settlements, Is.EqualTo(if scenario = "failed" then 0 else expected))
            Assert.That(posts, Is.EqualTo(if scenario = "missing" then 0 else expected))
            Assert.That(renewals, Is.EqualTo(if List.contains scenario [ "renew"; "during"; "failed" ] then 1 else 0))
        }

    /// A failed upload must not produce a reference or try to delete an ambiguously committed Blob.
    [<Test>]
    member _.OversizedUploadFailureLeavesCleanupToLifecycle() =
        task {
            let mutable writes = 0

            let blobs =
                { WebhookDispatchTestHelpers.noBlobs with
                    Write =
                        fun _ _ _ ->
                            writes <- writes + 1
                            Task.FromException(TimeoutException())
                }

            let body = encodeRetry { Delivery = WebhookDelivery.Default; Scope = WebhookScope.Default; PayloadJson = "{}" }
            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> offloadRetry blobs body CancellationToken.None :> Task))
            Assert.That(writes, Is.EqualTo(1))
        }

    /// A replacement carries the same reference. Only confirmed terminal settlement permits deletion.
    [<TestCase("success")>]
    [<TestCase("missing")>]
    [<TestCase("expired")>]
    [<TestCase("corrupt")>]
    [<TestCase("truncated")>]
    [<TestCase("settlement")>]
    [<TestCase("disabled")>]
    [<TestCase("read-failure")>]
    [<TestCase("identity")>]
    [<TestCase("cleanup")>]
    [<TestCase("deadline")>]
    member _.OversizedRetryOwnsOneBlob(scenario: string) =
        task {
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) Option.None
            let bytes = Array.zeroCreate<byte> 350000
            Random(1669).NextBytes(bytes)
            let payload = Convert.ToBase64String(bytes)

            let delivery =
                { WebhookDelivery.Default with
                    WebhookDeliveryId = Guid.NewGuid()
                    WebhookRuleId = rule.WebhookRuleId
                    EventName = rule.EventName
                    EventVersion = rule.EventVersion
                    Status = WebhookDeliveryStatus.RetryScheduled
                    CreatedAt = getCurrentInstant ()
                    NextAttemptAt = Some(getCurrentInstant ())
                    AttemptCount = 1
                }

            let body = encodeRetry { Delivery = delivery; Scope = rule.Scope; PayloadJson = payload }
            Assert.That(body.Length, Is.GreaterThan(256 * 1024))
            let calls = ResizeArray<string>()
            let mutable path = ""

            let blobs: RetryBlobs =
                {
                    Write =
                        fun name content _ ->
                            calls.Add "write"
                            path <- name
                            Assert.That(name, Does.StartWith($"webhook-retries/{rule.Scope.RepositoryId:N}/{delivery.WebhookDeliveryId:N}/"))
                            Assert.That(content, Is.EqualTo(body))
                            Task.CompletedTask
                    Read =
                        fun name _ ->
                            calls.Add "read"
                            Assert.That(name, Is.EqualTo(path))
                            let content = Array.copy body

                            match scenario with
                            | "missing" -> Task.FromResult Option.None
                            | "read-failure" when calls.Count = 2 -> raise (TimeoutException())
                            | "deadline" -> failwith "An expired reference must not start a download."
                            | "expired" -> Task.FromResult(Some(content, "etag", DateTimeOffset.UtcNow.AddDays(-8.0)))
                            | "truncated" -> Task.FromResult(Some(content[1..], "etag", DateTimeOffset.UtcNow))
                            | _ ->
                                if scenario = "corrupt" then
                                    content[0] <- content[0] ^^^ 1uy

                                Task.FromResult(Some(content, "etag", DateTimeOffset.UtcNow))
                    Delete =
                        fun name etag _ ->
                            Assert.That((name, etag), Is.EqualTo((path, "etag")))
                            calls.Add "delete"

                            if scenario = "cleanup" then
                                raise (TimeoutException())

                            Task.CompletedTask
                }

            let! reference = offloadRetry blobs body CancellationToken.None
            Assert.That(reference.Length, Is.LessThan(256 * 1024))
            let pointer = readReference reference |> Option.get

            let mutable pending =
                match scenario with
                | "identity" -> Some(encodeReference { pointer with Delivery = { delivery with WebhookRuleId = Guid.NewGuid() } })
                | "deadline" -> Some(encodeReference { pointer with ExpiresAt = Instant.MinValue })
                | _ -> Some reference

            let queue: RetryQueue =
                {
                    Blobs = blobs
                    Schedule = fun _ _ _ -> failwith "Replacement must use settlement"
                    Receive =
                        fun _ ->
                            pending
                            |> Option.map (fun message ->
                                {
                                    Body = message
                                    LockedUntil = fun () -> DateTimeOffset.UtcNow.AddMinutes(1.0)
                                    WaitForRenewal = fun delay token -> Task.Delay(delay, token)
                                    Renew = fun _ -> failwith "Unexpected lock renewal"
                                    Settle =
                                        fun replacement _ ->
                                            calls.Add "settle"

                                            if scenario = "settlement" then
                                                raise (TimeoutException())

                                            pending <- Option.map fst replacement
                                            Task.CompletedTask
                                })
                            |> Task.FromResult
                }

            let replies =
                if scenario = "success" || scenario = "settlement" then
                    [ TransientFailure(Some 503, "busy"); OutboundWebhookResult.Succeeded 200 ]
                else
                    [ OutboundWebhookResult.Succeeded 200 ]

            let transport = WebhookDispatchTestHelpers.RecordingTransport(replies)

            let current =
                if scenario = "disabled" then
                    { rule with Status = WebhookRuleStatus.Disabled }
                else
                    rule

            /// One queue pass per simulated server.
            let drain () =
                drainQueueOnceAsync
                    queue
                    (fun _ _ -> Task.FromResult [| current |])
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    1
                    CancellationToken.None

            if scenario = "settlement" then
                let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> drain () :> Task))
                Assert.That(pending.Value, Is.EqualTo(reference))
                Assert.That(calls, Does.Not.Contain("delete"))
            else
                let! first = drain ()

                if scenario = "read-failure" then
                    Assert.That(first.SkippedCount, Is.EqualTo(1))
                    Assert.That(transport.Requests, Is.Empty)
                    let deferred = readReference pending.Value |> Option.get
                    Assert.That(deferred.Delivery.AttemptCount, Is.EqualTo(1))
                    Assert.That(deferred.Delivery.NextAttemptAt.Value, Is.GreaterThan(delivery.NextAttemptAt.Value))
                    Assert.That({ deferred with Delivery = { deferred.Delivery with NextAttemptAt = pointer.Delivery.NextAttemptAt } }, Is.EqualTo(pointer))
                    let! recovered = drain ()
                    Assert.That(recovered.DeliveredCount, Is.EqualTo(1))
                    Assert.That(transport.Requests[0].DeliveryId, Is.EqualTo(delivery.WebhookDeliveryId))

                    Assert.That(calls.ToArray(), Is.EqualTo([| "write"; "read"; "settle"; "read"; "settle"; "delete" |]))
                elif scenario = "cleanup" then
                    Assert.That(first.DeliveredCount, Is.EqualTo(1))

                    Assert.That(calls.ToArray(), Is.EqualTo([| "write"; "read"; "settle"; "delete" |]))
                elif scenario = "success" then
                    Assert.That(first.RescheduledCount, Is.EqualTo(1))
                    Assert.That(pending.Value.Length, Is.LessThan(256 * 1024))
                    let! last = drain ()
                    Assert.That(last.DeliveredCount, Is.EqualTo(1))
                    Assert.That(transport.Requests[1].DeliveryId, Is.EqualTo(delivery.WebhookDeliveryId))
                    Assert.That(transport.Requests[1].PayloadJson, Is.EqualTo(payload))

                    Assert.That(calls.ToArray(), Is.EqualTo([| "write"; "read"; "settle"; "read"; "settle"; "delete" |]))
                else
                    Assert.That(first.FailedCount, Is.EqualTo(1))
                    Assert.That(transport.Requests, Is.Empty)
                    Assert.That(calls.Contains "delete", Is.EqualTo(scenario = "disabled" || scenario = "expired"))

                Assert.That(pending.IsNone, Is.True)
        }

    /// A large body must survive compression byte for byte.
    [<Test>]
    member _.LargeRetryBodyRoundTrips() =
        let body = String('x', 300000)
        let retry = { Delivery = WebhookDelivery.Default; Scope = WebhookScope.Default; PayloadJson = body }
        let encoded = encodeRetry retry
        Assert.That(encoded.Length, Is.LessThan(256 * 1024))
        Assert.That((decodeRetry encoded).PayloadJson, Is.EqualTo(body))

    /// Verifies that drain Scheduled Retries Once Processes Due Retry Batch.
    [<Test>]
    member _.DrainScheduledRetriesOnceProcessesDueRetryBatch() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        OutboundWebhookResult.Succeeded 200
                    ]
                )

            let! dispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(dispatchResult.FailedCount, Is.EqualTo(1))
            let delivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            WebhookStore.upsertDelivery { delivery with NextAttemptAt = Some(getCurrentInstant().Minus(Duration.FromSeconds(1.0))) }
            |> ignore

            let! retryResult =
                WebhookDispatch.drainScheduledRetriesOnceAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    10
                    CancellationToken.None

            Assert.That(retryResult.DeliveredCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Has.Length.EqualTo(2))
        }

    /// Verifies that scheduled Retry Exhaustion Dead Letters Without Blocking Source Workflow.
    [<Test>]
    member _.ScheduledRetryExhaustionDeadLettersWithoutBlockingSourceWorkflow() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let transientRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 2; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            let exhaustedRule = { transientRule with WebhookRuleId = Guid.NewGuid() }

            WebhookDispatchTestHelpers.saveRule exhaustedRule |> ignore

            let exhaustedTransport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                    ]
                )

            let! exhaustedResult =
                WebhookDispatchTestHelpers.dispatch
                    exhaustedTransport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(exhaustedResult.FailedCount, Is.EqualTo(1))
            Assert.That(exhaustedTransport.Requests, Has.Length.EqualTo(1))
            let exhaustedDeliveries = WebhookStore.listDeliveries exhaustedRule.Scope exhaustedRule.WebhookRuleId true
            let exhaustedDelivery = exhaustedDeliveries[0]
            Assert.That(exhaustedDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
            Assert.That(exhaustedDelivery.AttemptCount, Is.EqualTo(1))

            let! retryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    exhaustedTransport
                    WebhookDispatchTestHelpers.sourceVisible
                    (exhaustedDelivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            Assert.That(retryResult.FailedCount, Is.EqualTo(1))
            Assert.That(exhaustedTransport.Requests, Has.Length.EqualTo(2))
            let retriedDeliveries = WebhookStore.listDeliveries exhaustedRule.Scope exhaustedRule.WebhookRuleId true
            let retriedDelivery = retriedDeliveries[0]
            Assert.That(retriedDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.DeadLettered))
            Assert.That(retriedDelivery.AttemptCount, Is.EqualTo(2))
        }

    /// Verifies that scheduled Retry Cancellation Propagates Without Mutating Due Delivery.
    [<Test>]
    member _.ScheduledRetryCancellationPropagatesWithoutMutatingDueDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let! dispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.RecordingTransport(
                        [
                            OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        ]
                    ))
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(dispatchResult.FailedCount, Is.EqualTo(1))

            let scheduledDelivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            let dueDelivery = { scheduledDelivery with NextAttemptAt = Some(getCurrentInstant().Minus(Duration.FromSeconds(1.0))) }

            WebhookStore.upsertDelivery dueDelivery |> ignore

            use cancellationTokenSource = new CancellationTokenSource()
            let transport = WebhookDispatchTestHelpers.CancelingTransport(cancellationTokenSource)

            let operation =
                Func<Task>(fun () ->
                    task {
                        let! _ =
                            WebhookDispatch.processScheduledRetriesAsync
                                WebhookDispatchTestHelpers.readRules
                                WebhookDispatchTestHelpers.logger
                                WebhookDispatchTestHelpers.configuration
                                WebhookDispatchTestHelpers.hostEnvironment
                                transport
                                WebhookDispatchTestHelpers.sourceVisible
                                (getCurrentInstant ())
                                10
                                cancellationTokenSource.Token

                        return ()
                    }
                    :> Task)

            let! _ = Assert.ThrowsAsync<OperationCanceledException>(operation)

            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let unchangedDelivery = WebhookStore.tryGetDelivery dueDelivery.WebhookDeliveryId |> Option.get

            Assert.That(unchangedDelivery.Status, Is.EqualTo(dueDelivery.Status))
            Assert.That(unchangedDelivery.AttemptCount, Is.EqualTo(dueDelivery.AttemptCount))
            Assert.That(unchangedDelivery.LastAttemptAt, Is.EqualTo(dueDelivery.LastAttemptAt))
            Assert.That(unchangedDelivery.LastStatusCode, Is.EqualTo(dueDelivery.LastStatusCode))
            Assert.That(unchangedDelivery.LastError, Is.EqualTo(dueDelivery.LastError))
            Assert.That(unchangedDelivery.NextAttemptAt, Is.EqualTo(dueDelivery.NextAttemptAt))
        }

    /// Verifies that scheduled Retry Cancellation Between Items Does Not Mutate Next Due Delivery.
    [<Test>]
    member _.ScheduledRetryCancellationBetweenItemsDoesNotMutateNextDueDelivery() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let firstTargetBranchId = Guid.NewGuid()
            let secondTargetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let firstRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some firstTargetBranchId)

            let secondRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some secondTargetBranchId)

            WebhookDispatchTestHelpers.saveRule firstRule |> ignore

            WebhookDispatchTestHelpers.saveRule secondRule |> ignore

            let! firstDispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.RecordingTransport(
                        [
                            OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        ]
                    ))
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId firstTargetBranchId promotionSetId (Guid.NewGuid()))

            let! secondDispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.RecordingTransport(
                        [
                            OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        ]
                    ))
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId secondTargetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(firstDispatchResult.FailedCount, Is.EqualTo(1))
            Assert.That(secondDispatchResult.FailedCount, Is.EqualTo(1))

            let now = getCurrentInstant ()

            let firstDueDelivery =
                { (WebhookStore.listDeliveries firstRule.Scope firstRule.WebhookRuleId true)[0] with
                    NextAttemptAt = Some(now.Minus(Duration.FromSeconds(2.0)))
                }

            let secondDueDelivery =
                { (WebhookStore.listDeliveries secondRule.Scope secondRule.WebhookRuleId true)[0] with
                    NextAttemptAt = Some(now.Minus(Duration.FromSeconds(1.0)))
                }

            WebhookStore.upsertDelivery firstDueDelivery |> ignore

            WebhookStore.upsertDelivery secondDueDelivery |> ignore

            use cancellationTokenSource = new CancellationTokenSource()
            let transport = WebhookDispatchTestHelpers.CancelAfterSuccessTransport(cancellationTokenSource)

            let operation =
                Func<Task>(fun () ->
                    task {
                        let! _ =
                            WebhookDispatch.processScheduledRetriesAsync
                                WebhookDispatchTestHelpers.readRules
                                WebhookDispatchTestHelpers.logger
                                WebhookDispatchTestHelpers.configuration
                                WebhookDispatchTestHelpers.hostEnvironment
                                transport
                                WebhookDispatchTestHelpers.sourceVisible
                                now
                                10
                                cancellationTokenSource.Token

                        return ()
                    }
                    :> Task)

            let! _ = Assert.ThrowsAsync<OperationCanceledException>(operation)

            Assert.That(transport.Requests, Has.Length.EqualTo(1))

            let firstRetriedDelivery = WebhookStore.tryGetDelivery firstDueDelivery.WebhookDeliveryId |> Option.get

            Assert.That(firstRetriedDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
            Assert.That(firstRetriedDelivery.AttemptCount, Is.EqualTo(2))

            let unchangedSecondDelivery = WebhookStore.tryGetDelivery secondDueDelivery.WebhookDeliveryId |> Option.get

            Assert.That(unchangedSecondDelivery.Status, Is.EqualTo(secondDueDelivery.Status))
            Assert.That(unchangedSecondDelivery.AttemptCount, Is.EqualTo(secondDueDelivery.AttemptCount))
            Assert.That(unchangedSecondDelivery.LastAttemptAt, Is.EqualTo(secondDueDelivery.LastAttemptAt))
            Assert.That(unchangedSecondDelivery.LastStatusCode, Is.EqualTo(secondDueDelivery.LastStatusCode))
            Assert.That(unchangedSecondDelivery.LastError, Is.EqualTo(secondDueDelivery.LastError))
            Assert.That(unchangedSecondDelivery.NextAttemptAt, Is.EqualTo(secondDueDelivery.NextAttemptAt))
        }

    /// Verifies that scheduled Retry Transport Exception Is Redacted And Dead Lettered At Max Attempts.
    [<Test>]
    member _.ScheduledRetryTransportExceptionIsRedactedAndDeadLetteredAtMaxAttempts() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 2; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
                }

            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let! dispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.RecordingTransport(
                        [
                            OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        ]
                    ))
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(dispatchResult.FailedCount, Is.EqualTo(1))

            let scheduledDelivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            WebhookStore.upsertDelivery { scheduledDelivery with NextAttemptAt = Some(getCurrentInstant().Minus(Duration.FromSeconds(1.0))) }
            |> ignore

            let! retryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    (WebhookDispatchTestHelpers.ThrowingTransport())
                    WebhookDispatchTestHelpers.sourceVisible
                    (getCurrentInstant ())
                    10
                    CancellationToken.None

            Assert.That(retryResult.FailedCount, Is.EqualTo(1))

            let retriedDelivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            Assert.That(retriedDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.DeadLettered))
            Assert.That(retriedDelivery.AttemptCount, Is.EqualTo(2))
            Assert.That(retriedDelivery.LastError.Value, Does.Not.Contain("super-secret-token"))
            Assert.That(retriedDelivery.LastError.Value, Does.Not.Contain("signed-secret"))
            Assert.That(retriedDelivery.LastError.Value, Does.Contain("token=REDACTED"))
            Assert.That(retriedDelivery.LastError.Value, Does.Contain("signature=REDACTED"))
        }

    /// Verifies that delivery Rejects Unsafe Url Without Calling Transport Or Leaking Secret Url.
    [<Test>]
    member _.DeliveryRejectsUnsafeUrlWithoutCallingTransportOrLeakingSecretUrl() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    Url = { Url = "https://127.0.0.1/hook?token=secret"; Safety = OutboundUrlSafety.PublicHttps }
                }

            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([])

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.FailedCount, Is.EqualTo(1))
            Assert.That(transport.Requests, Is.Empty)
            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            let delivery = deliveries[0]
            Assert.That(delivery.Status, Is.EqualTo(WebhookDeliveryStatus.DeadLettered))
            Assert.That(delivery.LastError.Value, Does.Contain("Outbound URL rejected"))
            Assert.That(delivery.LastError.Value, Does.Not.Contain("secret"))
        }

    /// Verifies that outbound Transport Exception Does Not Escape Committed Event Dispatch.
    [<Test>]
    member _.OutboundTransportExceptionDoesNotEscapeCommittedEventDispatch() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.ThrowingTransport())
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.FailedCount, Is.EqualTo(1))

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Has.Count.EqualTo(1))
            Assert.That(deliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
            Assert.That(deliveries[0].AttemptCount, Is.EqualTo(1))
            Assert.That(deliveries[0].LastError.Value, Does.Not.Contain("super-secret-token"))
            Assert.That(deliveries[0].LastError.Value, Does.Not.Contain("signed-secret"))
            Assert.That(deliveries[0].LastError.Value, Does.Contain("token=REDACTED"))
            Assert.That(deliveries[0].LastError.Value, Does.Contain("signature=REDACTED"))
        }

    /// Verifies that failed Response Error Is Redacted Before Persistence.
    [<Test>]
    member _.FailedResponseErrorIsRedactedBeforePersistence() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.PermanentFailure(
                            Option.Some 400,
                            "bad response from https://example.test/hook?token=response-token&signature=response-signature secret=response-secret"
                        )
                    ]
                )

            let! result =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(result.FailedCount, Is.EqualTo(1))

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true
            Assert.That(deliveries, Has.Count.EqualTo(1))
            Assert.That(deliveries[0].Status, Is.EqualTo(WebhookDeliveryStatus.Failed))
            Assert.That(deliveries[0].LastError.Value, Does.Not.Contain("response-token"))
            Assert.That(deliveries[0].LastError.Value, Does.Not.Contain("response-signature"))
            Assert.That(deliveries[0].LastError.Value, Does.Not.Contain("response-secret"))
            Assert.That(deliveries[0].LastError.Value, Does.Contain("token=REDACTED"))
            Assert.That(deliveries[0].LastError.Value, Does.Contain("signature=REDACTED"))
            Assert.That(deliveries[0].LastError.Value, Does.Contain("secret=REDACTED"))
        }

    /// Verifies that overlapping scheduled-retry drains atomically claim a due delivery once and dispatch it once.
    [<Test>]
    member _.ProcessScheduledRetriesClaimsEachDueDeliveryAtomicallyAcrossConcurrentDrains() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()

            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let! dispatchResult =
                WebhookDispatchTestHelpers.dispatch
                    (WebhookDispatchTestHelpers.RecordingTransport(
                        [
                            OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                        ]
                    ))
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId (Guid.NewGuid()))

            Assert.That(dispatchResult.FailedCount, Is.EqualTo(1))
            let scheduledDelivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            let now = scheduledDelivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0))

            let firstStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let releaseFirst = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let transport =
                WebhookDispatchTestHelpers.ScriptedTransport(
                    [
                        fun _ _ ->
                            task {
                                firstStarted.TrySetResult(()) |> ignore
                                do! releaseFirst.Task
                                return OutboundWebhookResult.Succeeded 200
                            }
                        fun _ _ -> Task.FromResult(OutboundWebhookResult.Succeeded 200)
                    ]
                )

            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10.0))

            let firstDrainTask =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    now
                    10
                    cancellation.Token

            let mutable secondDrain: Task = Task.CompletedTask
            let mutable failure: Exception option = Option.None

            try
                try
                    let! startedOrCompleted = Task.WhenAny(firstStarted.Task :> Task, firstDrainTask :> Task).WaitAsync(TimeSpan.FromSeconds(5.0))

                    if not (Object.ReferenceEquals(startedOrCompleted, firstStarted.Task)) then
                        let! _ = firstDrainTask
                        Assert.Fail("The first retry drain completed without starting the due delivery.")

                    let secondDrainTask =
                        WebhookDispatch.processScheduledRetriesAsync
                            WebhookDispatchTestHelpers.readRules
                            WebhookDispatchTestHelpers.logger
                            WebhookDispatchTestHelpers.configuration
                            WebhookDispatchTestHelpers.hostEnvironment
                            transport
                            WebhookDispatchTestHelpers.sourceVisible
                            now
                            10
                            cancellation.Token

                    secondDrain <- secondDrainTask :> Task
                    let! secondResult = secondDrainTask.WaitAsync(TimeSpan.FromSeconds(5.0))
                    releaseFirst.TrySetResult(()) |> ignore
                    let! firstResult = firstDrainTask.WaitAsync(TimeSpan.FromSeconds(5.0))

                    Assert.That(transport.Requests, Has.Length.EqualTo(1))

                    Assert.That(firstResult.DeliveredCount + secondResult.DeliveredCount, Is.EqualTo(1))

                    Assert.That(secondResult.DeliveredCount, Is.EqualTo(0))
                    Assert.That(secondResult.SkippedCount, Is.EqualTo(1))

                    let finalDelivery = WebhookStore.tryGetDelivery scheduledDelivery.WebhookDeliveryId |> Option.get

                    Assert.That(finalDelivery.Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                    Assert.That(finalDelivery.AttemptCount, Is.EqualTo(2))
                with error ->
                    failure <- Option.Some error
            finally
                releaseFirst.TrySetResult(()) |> ignore
                cancellation.Cancel()

            // Observe both owned drains after releasing the transport even when setup/assertions fail.
            let! cleanupErrors, allComplete = WebhookDispatchTestHelpers.observeDrainsAsync (TimeSpan.FromSeconds(5.0)) [ firstDrainTask :> Task; secondDrain ]

            if failure.IsNone then
                failure <- List.tryHead cleanupErrors

            Assert.That(allComplete, Is.True, "An owned retry drain did not settle after release/cancellation.")

            match failure with
            | Option.Some error -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
            | Option.None -> ()
        }

    /// Verifies that tryClaimScheduledRetry revalidates status and due time and releases rejected claims.
    [<Test>]
    member _.TryClaimScheduledRetryRevalidatesEligibilityAndReleasesRejectedClaim() =
        let baseInstant = Instant.FromUtc(2026, 6, 2, 12, 0)
        let dueAt = baseInstant.Plus(Duration.FromSeconds(10.0))

        let delivery =
            { WebhookDelivery.Default with
                WebhookDeliveryId = Guid.NewGuid()
                WebhookRuleId = Guid.NewGuid()
                DedupeKey = $"claim-boundary-{Guid.NewGuid():N}"
                Status = WebhookDeliveryStatus.RetryScheduled
                NextAttemptAt = Some dueAt
            }

        WebhookStore.addDelivery delivery |> ignore

        Assert.That(WebhookStore.tryClaimScheduledRetry delivery.WebhookDeliveryId baseInstant, Is.EqualTo(Option.None))

        let boundaryClaim = WebhookStore.tryClaimScheduledRetry delivery.WebhookDeliveryId dueAt
        Assert.That(boundaryClaim.IsSome, Is.True)
        Assert.That(boundaryClaim.Value.WebhookDeliveryId, Is.EqualTo(delivery.WebhookDeliveryId))

        WebhookStore.releaseScheduledRetryClaim delivery.WebhookDeliveryId

        WebhookStore.upsertDelivery { delivery with Status = WebhookDeliveryStatus.Succeeded; NextAttemptAt = Option.None }
        |> ignore

        Assert.That(WebhookStore.tryClaimScheduledRetry delivery.WebhookDeliveryId (baseInstant.Plus(Duration.FromSeconds(60.0))), Is.EqualTo(Option.None))

    /// Verifies that initial delivery rechecks the source for each rule before claiming, so a source hidden after the
    /// event committed leaves no delivery record and sends nothing, and that the recheck sees the event's own payload.
    [<Test>]
    member _.InitialDeliveryRechecksSourceBeforeClaimAndStaysSilentWhenHidden() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let rechecked = ConcurrentQueue<string * string>()

            let recordingHidden: DeliverySourceRecheck =
                fun eventName payloadJson ->
                    rechecked.Enqueue((eventName, payloadJson))
                    Task.FromResult false

            let transport = WebhookDispatchTestHelpers.RecordingTransport([])

            let! result =
                WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                    Option.None
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recordingHidden
                    (Some true)
                    (WebhookDispatchTestHelpers.currentRules ())
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)
                    CancellationToken.None

            let calls = rechecked.ToArray()

            Assert.Multiple(fun () ->
                Assert.That(transport.Requests, Is.Empty)
                Assert.That(WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true, Is.Empty)
                Assert.That(result.DeliveryCount, Is.EqualTo(0))
                Assert.That(calls.Length, Is.EqualTo(1))
                Assert.That(fst calls[0], Is.EqualTo(ExternalWebhookEventRegistry.PromotionSetAppliedName))

                Assert.That(
                    WebhookDispatch.tryReadPromotionSetAppliedDeliverySource (snd calls[0]),
                    Is.EqualTo(
                        Option.Some { RepositoryId = repositoryId; PromotionSetId = promotionSetId; TerminalPromotionReferenceId = terminalReferenceId }
                    )
                ))
        }

    /// Verifies that a scheduled retry rechecks the source from the stored payload before its outbound attempt, and that a
    /// hidden or deleted source stops retries silently: no request, no new attempt, and no further schedule.
    [<Test>]
    member _.ScheduledRetryRechecksSourceAndStopsWithoutAttemptWhenHidden() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.TransientFailure(Option.Some 503, "unavailable") ])

            let! _ =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId (Guid.NewGuid()) (Guid.NewGuid()))

            let delivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            Assert.That(delivery.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))

            let rechecked = ConcurrentQueue<string>()

            let recordingHidden: DeliverySourceRecheck =
                fun _ payloadJson ->
                    rechecked.Enqueue payloadJson
                    Task.FromResult false

            let! retryResult =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recordingHidden
                    (delivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            let stopped = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            Assert.Multiple(fun () ->
                Assert.That(transport.Requests, Has.Length.EqualTo(1), "The retry must not send after the source is hidden.")

                Assert.That(
                    rechecked.ToArray(),
                    Is.EqualTo(
                        [|
                            WebhookStore.tryGetDeliveryPayload delivery.WebhookDeliveryId |> Option.get
                        |]
                    )
                )

                Assert.That(retryResult.DeliveredCount, Is.EqualTo(0))
                Assert.That(stopped.Status, Is.EqualTo(WebhookDeliveryStatus.DeadLettered))
                Assert.That(stopped.AttemptCount, Is.EqualTo(1))
                Assert.That(stopped.NextAttemptAt, Is.EqualTo(Option<Instant>.None)))
        }

    /// Verifies that an initial source recheck that cannot run is kept apart from a missing source: that rule's delivery is
    /// scheduled for retry without an outbound attempt, the remaining rules are still delivered, and the retry pass sends
    /// once the source reads as visible.
    [<Test>]
    member _.InitialDeliveryWhoseSourceRecheckCannotRunIsScheduledAndOtherRulesStillDeliver() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let firstRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            let secondRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule firstRule |> ignore

            WebhookDispatchTestHelpers.saveRule secondRule |> ignore

            let mutable recheckCount = 0

            let unavailableOnce: DeliverySourceRecheck =
                fun _ _ ->
                    recheckCount <- recheckCount + 1

                    if recheckCount = 1 then
                        Task.FromException<bool>(InvalidOperationException("source read unavailable"))
                    else
                        Task.FromResult true

            let transport = WebhookDispatchTestHelpers.RecordingTransport([])

            let! result =
                WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                    Option.None
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    unavailableOnce
                    (Some true)
                    (WebhookDispatchTestHelpers.currentRules ())
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId (Guid.NewGuid()) (Guid.NewGuid()))
                    CancellationToken.None

            let deliveries =
                [ firstRule; secondRule ]
                |> List.collect (fun rule -> WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true |> Seq.toList)

            let scheduled =
                deliveries
                |> List.filter (fun delivery -> delivery.Status = WebhookDeliveryStatus.RetryScheduled)

            let succeeded =
                deliveries
                |> List.filter (fun delivery -> delivery.Status = WebhookDeliveryStatus.Succeeded)

            Assert.Multiple(fun () ->
                Assert.That(deliveries, Has.Length.EqualTo(2))
                Assert.That(scheduled, Has.Length.EqualTo(1))
                Assert.That(succeeded, Has.Length.EqualTo(1))
                Assert.That(transport.Requests, Has.Length.EqualTo(1), "Only the rule whose source was rechecked may send.")
                Assert.That(result.DeliveredCount, Is.EqualTo(1))
                Assert.That(result.DeliveryCount, Is.EqualTo(2)))

            let pending = scheduled.Head

            Assert.Multiple(fun () ->
                Assert.That(pending.AttemptCount, Is.EqualTo(0))
                Assert.That(pending.NextAttemptAt.IsSome, Is.True)
                Assert.That(pending.LastAttemptAt, Is.EqualTo(Option<Instant>.None)))

            let! retried =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    (pending.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            let delivered = WebhookStore.tryGetDelivery pending.WebhookDeliveryId |> Option.get

            Assert.Multiple(fun () ->
                Assert.That(retried.DeliveredCount, Is.EqualTo(1))
                Assert.That(delivered.Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                Assert.That(delivered.AttemptCount, Is.EqualTo(1))
                Assert.That(transport.Requests, Has.Length.EqualTo(2)))
        }

    /// Verifies that a scheduled retry whose source recheck cannot run stays scheduled, moves past the pass's due time
    /// without consuming an attempt, and is delivered on a later pass once the source reads as visible again.
    [<Test>]
    member _.ScheduledRetryDefersWhenSourceRecheckCannotRun() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport = WebhookDispatchTestHelpers.RecordingTransport([ OutboundWebhookResult.TransientFailure(Option.Some 503, "unavailable") ])

            let! _ =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId (Guid.NewGuid()) (Guid.NewGuid()))

            let delivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            let dueAt = delivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0))

            let unavailable: DeliverySourceRecheck = fun _ _ -> Task.FromException<bool>(InvalidOperationException("source read unavailable"))

            let! skipped =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    unavailable
                    dueAt
                    10
                    CancellationToken.None

            let stillScheduled = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            let! notYetDue =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    dueAt
                    10
                    CancellationToken.None

            let! delivered =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    stillScheduled.NextAttemptAt.Value
                    10
                    CancellationToken.None

            Assert.Multiple(fun () ->
                Assert.That(skipped.SkippedCount, Is.EqualTo(1))
                Assert.That(stillScheduled.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled))
                Assert.That(stillScheduled.AttemptCount, Is.EqualTo(1))
                Assert.That(stillScheduled.LastAttemptAt, Is.EqualTo(delivery.LastAttemptAt))
                Assert.That(stillScheduled.NextAttemptAt.Value, Is.GreaterThan(dueAt))
                Assert.That(notYetDue.ProcessedCount + notYetDue.SkippedCount, Is.EqualTo(0), "The deferred retry is not due again at the same instant.")
                Assert.That(delivered.DeliveredCount, Is.EqualTo(1))
                Assert.That(transport.Requests, Has.Length.EqualTo(2)))
        }

    /// Verifies that cancellation arriving while a scheduled retry's source recheck runs propagates even when the
    /// recheck then fails with an ordinary exception: the stored retry keeps its due time, error and attempts, nothing is
    /// sent, and the retry claim is released so a later pass delivers it.
    [<Test>]
    member _.ScheduledRetryCanceledDuringFailingSourceRecheckLeavesRetryUnchanged() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "service unavailable")
                    ]
                )

            let! _ =
                WebhookDispatchTestHelpers.dispatch
                    transport
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId (Guid.NewGuid()) (Guid.NewGuid()))

            let scheduledDelivery = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]
            let dueAt = scheduledDelivery.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0))

            use cancellationTokenSource = new CancellationTokenSource()

            // The read is canceled while it runs, then fails with an ordinary exception rather than a cancellation.
            let canceledThenFails: DeliverySourceRecheck =
                fun _ _ ->
                    cancellationTokenSource.Cancel()
                    Task.FromException<bool>(InvalidOperationException("source read unavailable"))

            // Capture the outcome instead of asserting it first, so the stored state is checked in every case.
            let! thrown =
                task {
                    try
                        let! _ =
                            WebhookDispatch.processScheduledRetriesAsync
                                WebhookDispatchTestHelpers.readRules
                                WebhookDispatchTestHelpers.logger
                                WebhookDispatchTestHelpers.configuration
                                WebhookDispatchTestHelpers.hostEnvironment
                                transport
                                canceledThenFails
                                dueAt
                                10
                                cancellationTokenSource.Token

                        return Option<exn>.None
                    with ex ->
                        return Option.Some ex
                }

            let unchanged = WebhookStore.tryGetDelivery scheduledDelivery.WebhookDeliveryId |> Option.get

            Assert.Multiple(fun () ->
                Assert.That(unchanged.Status, Is.EqualTo(scheduledDelivery.Status))
                Assert.That(unchanged.AttemptCount, Is.EqualTo(scheduledDelivery.AttemptCount))
                Assert.That(unchanged.LastAttemptAt, Is.EqualTo(scheduledDelivery.LastAttemptAt))
                Assert.That(unchanged.LastError, Is.EqualTo(scheduledDelivery.LastError))
                Assert.That(unchanged.NextAttemptAt, Is.EqualTo(scheduledDelivery.NextAttemptAt))
                Assert.That(transport.Requests, Has.Length.EqualTo(1), "Only the original attempt was sent.")

                Assert.That(
                    (match thrown with
                     | Option.Some(:? OperationCanceledException) -> true
                     | _ -> false),
                    Is.True,
                    "Cancellation propagates to the caller."
                ))

            // The claim was released: an ordinary pass at the same due time delivers the retry.
            let! delivered =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    WebhookDispatchTestHelpers.sourceVisible
                    dueAt
                    10
                    CancellationToken.None

            Assert.Multiple(fun () ->
                Assert.That(delivered.DeliveredCount, Is.EqualTo(1))
                Assert.That(transport.Requests, Has.Length.EqualTo(2)))
        }

    /// Verifies that a full default batch of overdue retries whose source checks are unavailable cannot hold back a later
    /// eligible retry. Each unavailable retry moves past the pass's due time by the existing retry delay, even when that
    /// delay is zero, without an attempt, an outbound request or a dead letter, and each pass checks at most the default
    /// batch of sources.
    [<Test>]
    member _.UnavailableSourceChecksDeferWithoutBlockingLaterEligibleRetry() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let batchSize = WebhookDispatch.DefaultMaxRetryDeliveriesPerTick

            // Zero delay is the hardest case: a deferral that only adds the policy delay would not move the row at all.
            let unavailableRule =
                { WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId) with
                    RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 0; MaxDelaySeconds = 0 }
                }

            let eligibleRule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)

            WebhookDispatchTestHelpers.saveRule unavailableRule |> ignore

            WebhookDispatchTestHelpers.saveRule eligibleRule |> ignore

            let start = getCurrentInstant ()
            let previousAttemptAt = start.Minus(Duration.FromMinutes(10.0))

            /// Stores one overdue scheduled retry with its own payload and rule snapshot, after one earlier attempt.
            let addScheduledRetry (rule: WebhookRule) (payloadJson: string) (nextAttemptAt: Instant) =
                let delivery =
                    { WebhookDelivery.Default with
                        WebhookDeliveryId = Guid.NewGuid()
                        WebhookRuleId = rule.WebhookRuleId
                        EventName = rule.EventName
                        EventVersion = rule.EventVersion
                        DedupeKey = $"dedupe-{Guid.NewGuid()}"
                        Status = WebhookDeliveryStatus.RetryScheduled
                        AttemptCount = 1
                        LastAttemptAt = Option.Some previousAttemptAt
                        NextAttemptAt = Option.Some nextAttemptAt
                        CreatedAt = previousAttemptAt
                    }

                WebhookStore.addDelivery delivery |> ignore

                WebhookStore.addDeliveryPayload delivery.WebhookDeliveryId payloadJson |> ignore

                WebhookStore.addDeliveryRuleSnapshot delivery.WebhookDeliveryId rule |> ignore

                delivery

            // The unavailable retries are all older than the eligible one, so oldest-first selection fills the batch with them.
            let unavailable =
                [ 0 .. batchSize - 1 ]
                |> List.map (fun index ->
                    addScheduledRetry
                        unavailableRule
                        $"{{\"unavailable\":{index}}}"
                        (start.Minus(Duration.FromMinutes(5.0)).Plus(Duration.FromMilliseconds(float index))))

            let eligible = addScheduledRetry eligibleRule "{\"eligible\":true}" (start.Minus(Duration.FromMinutes(1.0)))

            let sourceChecks = ResizeArray<string>()

            let unavailableUntilRecovered (recovered: bool) : DeliverySourceRecheck =
                fun _ payloadJson ->
                    sourceChecks.Add payloadJson

                    if payloadJson.Contains("unavailable") && not recovered then
                        Task.FromException<bool>(InvalidOperationException("source read unavailable"))
                    else
                        Task.FromResult true

            let transport = WebhookDispatchTestHelpers.RecordingTransport([])

            let drainOnce recheck =
                WebhookDispatch.drainScheduledRetriesOnceAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recheck
                    batchSize
                    CancellationToken.None

            let current (delivery: WebhookDelivery) = WebhookStore.tryGetDelivery delivery.WebhookDeliveryId |> Option.get

            /// Checks that every unavailable retry is still waiting with its earlier attempt untouched.
            let assertUnavailableStillAwaitRetry (afterPass: string) =
                for delivery in unavailable do
                    let stored = current delivery
                    Assert.That(stored.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled), $"{afterPass}: status")
                    Assert.That(stored.AttemptCount, Is.EqualTo(1), $"{afterPass}: a deferral must not consume an attempt")
                    Assert.That(stored.LastAttemptAt, Is.EqualTo(Option.Some previousAttemptAt), $"{afterPass}: no attempt time")

            // Pass 1: the batch holds only unavailable retries. Each one is checked once and deferred past this pass.
            let! first = drainOnce (unavailableUntilRecovered false)
            let afterFirst = getCurrentInstant ()

            Assert.Multiple(fun () ->
                Assert.That(sourceChecks, Has.Count.EqualTo(batchSize), "Pass 1 checks exactly one default batch of sources.")

                Assert.That(
                    sourceChecks |> Seq.exists (fun payloadJson -> payloadJson.Contains("eligible")),
                    Is.False,
                    "Pass 1 is filled by the older unavailable retries."
                )

                Assert.That(transport.Requests, Is.Empty, "An unavailable source check makes no outbound request.")
                Assert.That(first.ProcessedCount, Is.EqualTo(0))
                Assert.That(first.SkippedCount, Is.EqualTo(batchSize))
                assertUnavailableStillAwaitRetry "after pass 1"

                for delivery in unavailable do
                    let stored = current delivery
                    Assert.That(stored.NextAttemptAt.Value, Is.GreaterThan(start), "The deferred due time moves past the pass's due time.")
                    Assert.That(stored.NextAttemptAt.Value, Is.GreaterThan(eligible.NextAttemptAt.Value))

                Assert.That((current eligible).AttemptCount, Is.EqualTo(1), "The eligible retry was outside pass 1's batch."))

            // Pass 2: the eligible retry is now the oldest due row and is delivered while the unavailable ones keep waiting.
            sourceChecks.Clear()
            let! second = drainOnce (unavailableUntilRecovered false)

            Assert.Multiple(fun () ->
                Assert.That(sourceChecks, Has.Count.LessThanOrEqualTo(batchSize), "Pass 2 checks at most one default batch of sources.")
                Assert.That(sourceChecks[0], Is.EqualTo("{\"eligible\":true}"), "The eligible retry is selected first.")
                Assert.That(second.DeliveredCount, Is.EqualTo(1))
                Assert.That(transport.Requests, Has.Length.EqualTo(1))
                Assert.That(transport.Requests[0].DeliveryId, Is.EqualTo(eligible.WebhookDeliveryId))
                Assert.That((current eligible).Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                Assert.That((current eligible).AttemptCount, Is.EqualTo(2))
                assertUnavailableStillAwaitRetry "after pass 2")

            // Once sources can be checked again, every deferred retry is delivered with its own next attempt.
            let mutable recoveredDelivered = 0
            let mutable passes = 0

            while recoveredDelivered < batchSize && passes < 3 do
                let! recovered =
                    WebhookDispatch.processScheduledRetriesAsync
                        WebhookDispatchTestHelpers.readRules
                        WebhookDispatchTestHelpers.logger
                        WebhookDispatchTestHelpers.configuration
                        WebhookDispatchTestHelpers.hostEnvironment
                        transport
                        (unavailableUntilRecovered true)
                        (afterFirst.Plus(Duration.FromMinutes(1.0)))
                        batchSize
                        CancellationToken.None

                recoveredDelivered <- recoveredDelivered + recovered.DeliveredCount
                passes <- passes + 1

            Assert.Multiple(fun () ->
                Assert.That(recoveredDelivered, Is.EqualTo(batchSize))
                Assert.That(transport.Requests, Has.Length.EqualTo(batchSize + 1))

                for delivery in unavailable do
                    let stored = current delivery
                    Assert.That(stored.Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                    Assert.That(stored.AttemptCount, Is.EqualTo(2)))
        }

    /// Verifies the actor reads behind the promotion-set.applied source recheck on an initial delivery and on its
    /// scheduled retry: each recheck reads the PromotionSet once and then the terminal Reference, the first attempt fails
    /// and the retry succeeds. A missing PromotionSet stops after its one read and leaves no delivery, while a PromotionSet
    /// read that fails leaves the delivery scheduled without an attempt.
    [<Test>]
    member _.DeliverySourceRecheckReadsPromotionSetOnceOnInitialDeliveryAndRetry() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let promotionSetId = Guid.NewGuid()
            let terminalReferenceId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let promotionSet =
                { PromotionSetDto.Default with
                    PromotionSetId = promotionSetId
                    RepositoryId = repositoryId
                    Visibility = ResourceVisibility.Public
                    Ownership = ResourceOwnership.RepositoryOwned
                }

            let terminal =
                { ReferenceDto.Default with
                    ReferenceId = terminalReferenceId
                    RepositoryId = repositoryId
                    Visibility = ResourceVisibility.Public
                    Ownership = ResourceOwnership.RepositoryOwned
                    Links = [ ReferenceLinkType.PromotionSetTerminal promotionSetId ]
                }

            let calls = ConcurrentQueue<string>()

            // The stored PromotionSet and terminal Reference, answering a missing id as the actors do, with an empty id.
            let reads: CurrentSourceReads =
                {
                    ReadPromotionSet =
                        fun _ id _ ->
                            calls.Enqueue "PromotionSet.Get"
                            Task.FromResult(if id = promotionSetId then promotionSet else PromotionSetDto.Default)
                    ReadReference =
                        fun _ id _ ->
                            calls.Enqueue "Reference.Get"
                            Task.FromResult(if id = terminalReferenceId then terminal else ReferenceDto.Default)
                }

            let recheck = WebhookDispatch.recheckDeliverySourceWith reads

            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    [
                        OutboundWebhookResult.TransientFailure(Option.Some 503, "unavailable")
                        OutboundWebhookResult.Succeeded 200
                    ]
                )

            let dispatchWithRecheck graceEvent =
                WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                    Option.None
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recheck
                    (Option.Some true)
                    (WebhookDispatchTestHelpers.currentRules ())
                    graceEvent
                    CancellationToken.None

            let! initial =
                dispatchWithRecheck (
                    WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId
                )

            let initialCalls = calls.ToArray()
            calls.Clear()
            let scheduled = (WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true)[0]

            let! retried =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recheck
                    (scheduled.NextAttemptAt.Value.Plus(Duration.FromSeconds(1.0)))
                    10
                    CancellationToken.None

            let retryCalls = calls.ToArray()
            calls.Clear()

            let! missing =
                dispatchWithRecheck (
                    WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId (Guid.NewGuid()) terminalReferenceId
                )

            let missingCalls = calls.ToArray()

            // A PromotionSet read that fails is not a missing source: the delivery is kept and scheduled without an attempt.
            let failingReads =
                { reads with ReadPromotionSet = fun _ _ _ -> Task.FromException<PromotionSetDto>(TimeoutException "PromotionSet read timed out") }

            let failedReadPromotionSetId = Guid.NewGuid()

            let! failedRead =
                WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                    Option.None
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    (WebhookDispatch.recheckDeliverySourceWith failingReads)
                    (Option.Some true)
                    (WebhookDispatchTestHelpers.currentRules ())
                    (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId failedReadPromotionSetId terminalReferenceId)
                    CancellationToken.None

            let deliveries = WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true

            let delivered =
                deliveries
                |> Seq.filter (fun delivery -> delivery.WebhookDeliveryId = scheduled.WebhookDeliveryId)
                |> Seq.exactlyOne

            let deferred =
                deliveries
                |> Seq.filter (fun delivery -> delivery.WebhookDeliveryId <> scheduled.WebhookDeliveryId)
                |> Seq.exactlyOne

            TestContext.Out.WriteLine(
                $"Webhook source recheck actor calls: initial {initialCalls.Length} ({String.Join(',', initialCalls)}); retry {retryCalls.Length} ({String.Join(',', retryCalls)}); missing PromotionSet {missingCalls.Length}."
            )

            let oneRead = [| "PromotionSet.Get"; "Reference.Get" |]

            Assert.Multiple(fun () ->
                Assert.That(initialCalls, Is.EqualTo(oneRead), "initial delivery")
                Assert.That(retryCalls, Is.EqualTo(oneRead), "scheduled retry")
                Assert.That(missingCalls, Is.EqualTo([| "PromotionSet.Get" |]), "missing PromotionSet")
                Assert.That(initial.FailedCount, Is.EqualTo(1))
                Assert.That(retried.DeliveredCount, Is.EqualTo(1))
                Assert.That(missing.DeliveryCount, Is.EqualTo(0))
                Assert.That(deliveries, Has.Count.EqualTo(2), "The missing source leaves no delivery; the failed read leaves one.")
                Assert.That(delivered.Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                Assert.That(failedRead.DeliveredCount + failedRead.FailedCount, Is.EqualTo(0), "A failed read makes no attempt.")
                Assert.That(deferred.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled), "A failed read is retried, not dropped as missing.")
                Assert.That(deferred.AttemptCount, Is.EqualTo(0))
                Assert.That(transport.Requests, Has.Length.EqualTo(2)))
        }

    /// Verifies what a retry pass does with deliveries that were queued while their sources were public, after the
    /// webhook receiver was offline and some sources then changed. Every delivery's first attempt is sent and fails. A
    /// deleted PromotionSet, a deleted, missing or hidden terminal Reference then stops its delivery without a request or
    /// a new attempt, while the delivery whose source stayed public is sent in the same pass. No Grace command makes a
    /// public Reference private again, so the hidden case replaces the stored visibility directly.
    [<Test>]
    member _.OfflineDeliveriesQueuedWhilePublicStopWhenTheirSourcesAreHiddenOrDeleted() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let rule = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) ownerId organizationId repositoryId (Option.Some targetBranchId)
            WebhookDispatchTestHelpers.saveRule rule |> ignore

            let promotionSets = Dictionary<PromotionSetId, PromotionSetDto>()
            let references = Dictionary<ReferenceId, ReferenceDto>()

            // The stored sources, answering a missing id as the actors do, with an empty id.
            let recheck =
                WebhookDispatch.recheckDeliverySourceWith
                    {
                        ReadPromotionSet = fun _ id _ -> Task.FromResult(promotionSets.GetValueOrDefault(id, PromotionSetDto.Default))
                        ReadReference = fun _ id _ -> Task.FromResult(references.GetValueOrDefault(id, ReferenceDto.Default))
                    }

            let sourceNames =
                [
                    "deleted PromotionSet"
                    "deleted terminal"
                    "missing terminal"
                    "hidden terminal"
                    "public control"
                ]

            // The receiver is offline for every first attempt and answers 200 afterward.
            let transport =
                WebhookDispatchTestHelpers.RecordingTransport(
                    sourceNames
                    |> List.map (fun _ -> OutboundWebhookResult.TransientFailure(Option.Some 503, "receiver offline"))
                )

            let queued = Dictionary<string, PromotionSetId * ReferenceId * WebhookDelivery>()

            for name in sourceNames do
                let promotionSetId = Guid.NewGuid()
                let terminalReferenceId = Guid.NewGuid()

                promotionSets[promotionSetId] <-
                    { PromotionSetDto.Default with
                        PromotionSetId = promotionSetId
                        RepositoryId = repositoryId
                        Visibility = ResourceVisibility.Public
                        Ownership = ResourceOwnership.ContributorOwned
                    }

                references[terminalReferenceId] <-
                    { ReferenceDto.Default with
                        ReferenceId = terminalReferenceId
                        RepositoryId = repositoryId
                        Visibility = ResourceVisibility.Public
                        Ownership = ResourceOwnership.ContributorOwned
                        Links = [ ReferenceLinkType.PromotionSetTerminal promotionSetId ]
                    }

                let! _ =
                    WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                        Option.None
                        WebhookDispatchTestHelpers.logger
                        WebhookDispatchTestHelpers.configuration
                        WebhookDispatchTestHelpers.hostEnvironment
                        transport
                        recheck
                        (Option.Some true)
                        (WebhookDispatchTestHelpers.currentRules ())
                        (WebhookDispatchTestHelpers.appliedEvent ownerId organizationId repositoryId targetBranchId promotionSetId terminalReferenceId)
                        CancellationToken.None

                let delivery =
                    WebhookStore.tryGetDelivery (Array.last transport.Requests).DeliveryId
                    |> Option.get

                queued[name] <- (promotionSetId, terminalReferenceId, delivery)

            let firstAttempts = transport.Requests

            Assert.Multiple(fun () ->
                Assert.That(firstAttempts, Has.Length.EqualTo(sourceNames.Length), "Every source was public when its delivery was queued.")

                for name in sourceNames do
                    let _, _, delivery = queued[name]
                    Assert.That(delivery.Status, Is.EqualTo(WebhookDeliveryStatus.RetryScheduled), name)
                    Assert.That(delivery.AttemptCount, Is.EqualTo(1), name))

            let changedMetadata = EventMetadata.New "source-changed" "tester"

            let deletedSetId, _, _ = queued["deleted PromotionSet"]

            promotionSets[deletedSetId] <-
                PromotionSetDto.UpdateDto
                    { Event = PromotionSetEventType.LogicalDeleted(false, "test delete"); Metadata = changedMetadata }
                    promotionSets[deletedSetId]

            let _, deletedTerminalId, _ = queued["deleted terminal"]

            references[deletedTerminalId] <-
                ReferenceDto.UpdateDto
                    { Event = ReferenceEventType.LogicalDeleted(false, "test delete"); Metadata = changedMetadata }
                    references[deletedTerminalId]

            let _, missingTerminalId, _ = queued["missing terminal"]
            references.Remove missingTerminalId |> ignore

            let _, hiddenTerminalId, _ = queued["hidden terminal"]
            references[hiddenTerminalId] <- { references[hiddenTerminalId] with Visibility = ResourceVisibility.Private }

            let lastDueAt =
                queued.Values
                |> Seq.map (fun (_, _, delivery) -> delivery.NextAttemptAt.Value)
                |> Seq.max

            let! retried =
                WebhookDispatch.processScheduledRetriesAsync
                    WebhookDispatchTestHelpers.readRules
                    WebhookDispatchTestHelpers.logger
                    WebhookDispatchTestHelpers.configuration
                    WebhookDispatchTestHelpers.hostEnvironment
                    transport
                    recheck
                    lastDueAt
                    WebhookDispatch.DefaultMaxRetryDeliveriesPerTick
                    CancellationToken.None

            let replayed =
                transport.Requests
                |> Array.skip firstAttempts.Length
                |> Array.map (fun request -> request.DeliveryId)

            let current name =
                let _, _, delivery = queued[name]

                WebhookStore.tryGetDelivery delivery.WebhookDeliveryId |> Option.get

            for name in sourceNames do
                let stored = current name

                let wasReplayed = Array.contains stored.WebhookDeliveryId replayed

                TestContext.Out.WriteLine($"Offline webhook retry, {name}: replayed {wasReplayed}; status {stored.Status}; attempts {stored.AttemptCount}.")

            let _, _, control = queued["public control"]

            Assert.Multiple(fun () ->
                Assert.That(replayed, Is.EqualTo([| control.WebhookDeliveryId |]), "Only the public source's delivery is sent again.")
                Assert.That((current "public control").Status, Is.EqualTo(WebhookDeliveryStatus.Succeeded))
                Assert.That((current "public control").AttemptCount, Is.EqualTo(2))
                Assert.That(retried.DeliveredCount, Is.EqualTo(1))
                Assert.That(retried.FailedCount, Is.EqualTo(sourceNames.Length - 1))

                for name in sourceNames do
                    if name <> "public control" then
                        let _, _, before = queued[name]
                        let stopped = current name
                        Assert.That(stopped.Status, Is.EqualTo(WebhookDeliveryStatus.DeadLettered), name)
                        Assert.That(stopped.AttemptCount, Is.EqualTo(1), name)
                        Assert.That(stopped.LastAttemptAt, Is.EqualTo(before.LastAttemptAt), name)
                        Assert.That(stopped.NextAttemptAt, Is.EqualTo(Option<Instant>.None), name))
        }

    /// Verifies the current-source rule for promotion-set.applied: a live PromotionSet and a live, visible terminal
    /// Reference linked to it allow delivery, including a revealed terminal of a private PromotionSet; anything deleted,
    /// missing, hidden, foreign or unlinked does not.
    [<Test>]
    member _.PromotionSetAppliedSourceRequiresLiveSetAndVisibleLinkedTerminal() =
        let repositoryId = Guid.NewGuid()
        let promotionSetId = Guid.NewGuid()
        let terminalReferenceId = Guid.NewGuid()
        let source = { RepositoryId = repositoryId; PromotionSetId = promotionSetId; TerminalPromotionReferenceId = terminalReferenceId }
        let deletedAt = Some(Instant.FromUtc(2026, 12, 19, 10, 0))

        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = promotionSetId
                RepositoryId = repositoryId
                Visibility = ResourceVisibility.Public
                Ownership = ResourceOwnership.RepositoryOwned
            }

        let terminal =
            { ReferenceDto.Default with
                ReferenceId = terminalReferenceId
                RepositoryId = repositoryId
                Visibility = ResourceVisibility.Public
                Ownership = ResourceOwnership.RepositoryOwned
                Links = [ ReferenceLinkType.PromotionSetTerminal promotionSetId ]
            }

        let privateSet = { promotionSet with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }

        let privateTerminal = { terminal with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }

        let allows set reference = WebhookDispatch.promotionSetAppliedSourceAllowsDelivery source set reference

        Assert.Multiple(fun () ->
            Assert.That(allows (Some promotionSet) terminal, Is.True, "public set and terminal")
            Assert.That(allows (Some privateSet) terminal, Is.True, "revealed terminal of a private set")
            Assert.That(allows Option.None terminal, Is.False, "missing set")
            Assert.That(allows (Some { promotionSet with DeletedAt = deletedAt }) terminal, Is.False, "deleted set")
            Assert.That(allows (Some promotionSet) ReferenceDto.Default, Is.False, "missing terminal")
            Assert.That(allows (Some promotionSet) { terminal with DeletedAt = deletedAt }, Is.False, "deleted terminal")
            Assert.That(allows (Some privateSet) privateTerminal, Is.False, "hidden terminal")
            Assert.That(allows (Some promotionSet) { terminal with RepositoryId = Guid.NewGuid() }, Is.False, "foreign terminal")
            Assert.That(allows (Some promotionSet) { terminal with Links = [] }, Is.False, "unlinked terminal")

            Assert.That(
                allows (Some promotionSet) { terminal with Links = [ ReferenceLinkType.PromotionSetTerminal(Guid.NewGuid()) ] },
                Is.False,
                "terminal of another set"
            ))

    /// Verifies that a payload naming fewer than all three source ids, or not JSON at all, has no established source.
    [<Test>]
    member _.DeliverySourcePayloadWithoutAllIdsIsUnestablished() =
        Assert.Multiple(fun () ->
            Assert.That(WebhookDispatch.tryReadPromotionSetAppliedDeliverySource "not json", Is.EqualTo(Option<PromotionSetAppliedDeliverySource>.None))

            Assert.That(
                WebhookDispatch.tryReadPromotionSetAppliedDeliverySource $"""{{"repositoryId":"{Guid.NewGuid()}","promotionSetId":"{Guid.NewGuid()}"}}""",
                Is.EqualTo(Option<PromotionSetAppliedDeliverySource>.None)
            ))
