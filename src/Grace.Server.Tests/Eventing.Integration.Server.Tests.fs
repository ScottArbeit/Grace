namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.Webhook
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Validation
open Grace.Types.Webhooks
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Groups shared helpers for eventing integration helpers.
module private EventingIntegrationHelpers =

    /// Defines host state behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let hostState () =
        match App with
        | Microsoft.FSharp.Core.Option.Some app ->
            {
                App = app
                Client = Client
                GraceServerBaseAddress = graceServerBaseAddress
                CosmosConnectionString = String.Empty
                CosmosDatabaseName = String.Empty
                CosmosContainerName = String.Empty
                ServiceBusConnectionString = serviceBusConnectionString
                ServiceBusTopic = serviceBusTopic
                ServiceBusServerSubscription = serviceBusServerSubscription
                RunId = Microsoft.FSharp.Core.Option.None
                ServiceBusTestSubscription = serviceBusTestSubscription
            }
        | Microsoft.FSharp.Core.Option.None -> failwith "Aspire test host has not started."

    /// Defines metadata behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let metadata ownerId organizationId repositoryId branchId actorId correlationId =
        let properties = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        properties[nameof OwnerId] <- $"{ownerId}"
        properties[nameof OrganizationId] <- $"{organizationId}"
        properties[nameof RepositoryId] <- $"{repositoryId}"
        properties[nameof BranchId] <- $"{branchId}"
        properties[nameof PromotionSetId] <- $"{actorId}"
        properties["ActorId"] <- $"{actorId}"

        {
            Timestamp = Instant.FromUtc(2026, 6, 5, 12, 0)
            CorrelationId = correlationId
            Principal = "eventing-integration-test"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = properties
        }

    /// Builds create rule parameters for route calls.
    let createRuleParameters ownerId organizationId repositoryId branchId =
        let parameters = CreateWebhookRuleParameters()
        parameters.OwnerId <- $"{ownerId}"
        parameters.OrganizationId <- $"{organizationId}"
        parameters.RepositoryId <- $"{repositoryId}"
        parameters.TargetBranchId <- $"{branchId}"
        parameters.Name <- $"servicebus-proof-{Guid.NewGuid():N}"
        parameters.EventName <- ExternalWebhookEventRegistry.PromotionSetAppliedName
        parameters.EventVersion <- 1
        parameters.Url <- "http://127.0.0.1:9/grace-webhook?token=secret"
        parameters.UrlSafety <- OutboundUrlSafety.LocalUnsafeDevOnly
        parameters.AcknowledgeUnsafeLocalDevelopment <- true
        parameters.SigningSecretVersion <- "test-secret-v1"
        parameters.MaxAttempts <- 2
        parameters.InitialDelaySeconds <- 1
        parameters.MaxDelaySeconds <- 2
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Defines target branch text behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let private targetBranchText (rule: WebhookRule) =
        rule.Scope.TargetBranchId
        |> Microsoft.FSharp.Core.Option.map string
        |> Microsoft.FSharp.Core.Option.defaultValue String.Empty

    /// Builds enable rule parameters for route calls.
    let enableRuleParameters (rule: WebhookRule) =
        let parameters = EnableWebhookRuleParameters()
        parameters.OwnerId <- $"{rule.Scope.OwnerId}"
        parameters.OrganizationId <- $"{rule.Scope.OrganizationId}"
        parameters.RepositoryId <- $"{rule.Scope.RepositoryId}"
        parameters.TargetBranchId <- targetBranchText rule
        parameters.WebhookRuleId <- $"{rule.WebhookRuleId}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds list delivery parameters for route calls.
    let listDeliveryParameters (rule: WebhookRule) =
        let parameters = ListWebhookDeliveriesParameters()
        parameters.OwnerId <- $"{rule.Scope.OwnerId}"
        parameters.OrganizationId <- $"{rule.Scope.OrganizationId}"
        parameters.RepositoryId <- $"{rule.Scope.RepositoryId}"
        parameters.TargetBranchId <- targetBranchText rule
        parameters.WebhookRuleId <- $"{rule.WebhookRuleId}"
        parameters.IncludeTerminal <- true
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Posts ok to the running test server.
    let postOkAsync<'T, 'P> (route: string) (parameters: 'P) =
        task {
            let! response = Client.PostAsync(route, createJsonContent parameters)
            let! (body: string) = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            let envelope = deserialize<GraceReturnValue<'T>> body
            return envelope.ReturnValue
        }

    /// Builds a deterministic enabled rule for integration setup fixture for the server integration eventing Integration assertions.
    let createEnabledRuleAsync ownerId organizationId repositoryId branchId =
        task {
            let! created =
                postOkAsync<WebhookRule, CreateWebhookRuleParameters> "/webhook/rule/create" (createRuleParameters ownerId organizationId repositoryId branchId)

            let! enabled = postOkAsync<WebhookRule, EnableWebhookRuleParameters> "/webhook/rule/enable" (enableRuleParameters created)
            Assert.That(enabled.Status, Is.EqualTo(WebhookRuleStatus.Enabled))
            return enabled
        }

    /// Posts one route call, requires 200, and returns the raw response body.
    let private postOkBodyAsync (route: string) (parameters: 'P) =
        task {
            let! response = Client.PostAsync(route, createJsonContent parameters)
            let! (body: string) = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Scopes one PromotionSet route call to the fixture Repository and the given PromotionSet.
    let private scopePromotionSet (parameters: Parameters.PromotionSet.PromotionSetParameters) repositoryId (promotionSetId: Guid) =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.PromotionSetId <- $"{promotionSetId}"
        parameters.CorrelationId <- generateCorrelationId ()

    /// Builds a run-owned, ready-to-apply public PromotionSet: a based Promotion on its own receiving Branch, and a new
    /// target Branch with its own content. Returns the target Branch and the PromotionSet id; nothing has applied yet.
    let createVisiblePromotionSetAsync () =
        task {
            let repositoryId = repositoryIds[0]
            let! receivingFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "receiving.txt" $"receiving {Guid.NewGuid():N}\n"
            let! addedFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "servicebus-webhook.txt" $"webhook {Guid.NewGuid():N}\n"
            let! promotion = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "ServiceBusWebhook" [ receivingFile ] [ addedFile ]

            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId
            let! target = BranchServerTestHelpers.createBranchAsync repositoryId main $"ServiceBusWebhookTarget{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId target
            do! BranchServerTestHelpers.enableAssignAsync repositoryId target
            let! targetFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "target.txt" $"target {Guid.NewGuid():N}\n"
            let! targetRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ targetFile ]
            let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" target targetRoot

            let promotionSetId = Guid.NewGuid()
            let create = Parameters.PromotionSet.CreatePromotionSetParameters()
            scopePromotionSet create repositoryId promotionSetId
            create.TargetBranchId <- $"{target.BranchId}"
            create.Visibility <- "Public"
            let! _ = postOkBodyAsync "/promotion-set/create" create

            let inputs = Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters()
            scopePromotionSet inputs repositoryId promotionSetId

            inputs.PromotionPointers <-
                [
                    {
                        BranchId = promotion.Receiving.BranchId
                        ReferenceId = promotion.PromotionReferenceId
                        DirectoryVersionId = promotion.PromotedRoot.DirectoryVersionId
                    }
                ]

            let! _ = postOkBodyAsync "/promotion-set/update-input-promotions" inputs
            return target, promotionSetId
        }

    /// Applies the PromotionSet through the ordinary route and returns its terminal Reference, after checking that the
    /// set succeeded and is a live public source.
    let applyVisiblePromotionSetAsync (promotionSetId: Guid) =
        task {
            let repositoryId = repositoryIds[0]
            let apply = Parameters.PromotionSet.ApplyPromotionSetParameters()
            scopePromotionSet apply repositoryId promotionSetId
            let! _ = postOkBodyAsync "/promotion-set/apply" apply

            let get = Parameters.PromotionSet.GetPromotionSetParameters()
            scopePromotionSet get repositoryId promotionSetId
            let! getBody = postOkBodyAsync "/promotion-set/get" get

            let promotionSet =
                (deserialize<GraceReturnValue<PromotionSetDto>> getBody)
                    .ReturnValue

            Assert.That(promotionSet.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
            Assert.That(promotionSet.Visibility, Is.EqualTo(Grace.Types.Visibility.ResourceVisibility.Public))
            Assert.That(promotionSet.DeletedAt.IsNone, Is.True)

            let events = Parameters.PromotionSet.GetPromotionSetEventsParameters()
            scopePromotionSet events repositoryId promotionSetId
            let! eventsBody = postOkBodyAsync "/promotion-set/get-events" events

            return
                (deserialize<GraceReturnValue<PromotionSetEvent array>> eventsBody)
                    .ReturnValue
                |> Array.choose (fun promotionSetEvent ->
                    match promotionSetEvent.Event with
                    | PromotionSetEventType.Applied terminalReferenceId -> Microsoft.FSharp.Core.Option.Some terminalReferenceId
                    | _ -> Microsoft.FSharp.Core.Option.None)
                |> Array.exactlyOne
        }

    /// Writes an ordinary Reference of `referenceType` to a new run-owned child of the fixture's main Branch through its
    /// Branch route, under `correlationId`, so its Created event is a real, visible quick-scan source. Returns the
    /// Reference id after checking that the stored Reference is live and publicly projectable.
    let createVisibleReferenceAsync (referenceType: ReferenceType) (correlationId: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId

            let! branch =
                BranchServerTestHelpers.createBranchAsync repositoryId main $"QuickScan{getDiscriminatedUnionCaseName referenceType}{Guid.NewGuid():N}"

            let route, featureRoute, enabled =
                match referenceType with
                | ReferenceType.Commit -> "/branch/commit", "/branch/enableCommit", branch.CommitEnabled
                | ReferenceType.Checkpoint -> "/branch/checkpoint", "/branch/enableCheckpoint", branch.CheckpointEnabled
                | ReferenceType.Save -> "/branch/save", "/branch/enableSave", branch.SaveEnabled
                | other -> failwith $"No ordinary Branch route writes a {getDiscriminatedUnionCaseName other} Reference."

            if not enabled then
                let feature = Parameters.Branch.EnableFeatureParameters()
                feature.OwnerId <- ownerId
                feature.OrganizationId <- organizationId
                feature.RepositoryId <- repositoryId
                feature.BranchId <- $"{branch.BranchId}"
                feature.Enabled <- true
                feature.CorrelationId <- generateCorrelationId ()
                let! _ = postOkBodyAsync featureRoute feature
                ()

            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "quick-scan.txt" $"quick-scan {Guid.NewGuid():N}\n"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ file ]
            let referenceId = Guid.NewGuid()

            let parameters =
                Parameters.Branch.CommitReferenceParameters(
                    ReferenceId = referenceId,
                    DirectoryVersionId = root.DirectoryVersionId,
                    Sha256Hash = root.Sha256Hash,
                    Message = "Quick-scan source"
                )

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.CorrelationId <- correlationId

            use request = new HttpRequestMessage(HttpMethod.Post, route)
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            use! response = Client.SendAsync(request)
            let! (body: string) = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let! reference = BranchServerTestHelpers.getReferenceAsync repositoryId branch.BranchId referenceId
            Assert.That(reference.ReferenceType, Is.EqualTo(referenceType))
            Assert.That(reference.DeletedAt.IsNone, Is.True)

            Assert.That(
                reference.Visibility = Grace.Types.Visibility.ResourceVisibility.Public
                || reference.Ownership = Grace.Types.Visibility.ResourceOwnership.RepositoryOwned,
                Is.True,
                "The quick-scan source must be an ordinary visible Reference."
            )

            return referenceId
        }

    /// Defines promotion set applied event behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let promotionSetAppliedEvent ownerId organizationId repositoryId branchId promotionSetId terminalReferenceId correlationId =
        let eventMetadata = metadata ownerId organizationId repositoryId branchId promotionSetId correlationId

        let promotionSetEvent: PromotionSetEvent = { Event = PromotionSetEventType.Applied terminalReferenceId; Metadata = eventMetadata }

        GraceEvent.PromotionSetEvent promotionSetEvent, eventMetadata

    /// Waits for for delivery to become observable in the test host.
    let waitForDeliveryAsync rule dedupeKey timeout =
        task {
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let mutable found: WebhookDelivery option = Microsoft.FSharp.Core.Option.None

            while found.IsNone && sw.Elapsed < timeout do
                let! deliveries = postOkAsync<WebhookDelivery array, ListWebhookDeliveriesParameters> "/webhook/delivery/list" (listDeliveryParameters rule)

                found <-
                    deliveries
                    |> Array.tryFind (fun delivery ->
                        delivery.DedupeKey = dedupeKey
                        && delivery.Status <> WebhookDeliveryStatus.Pending)

                if found.IsNone then do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            match found with
            | Microsoft.FSharp.Core.Option.Some delivery -> return delivery
            | Microsoft.FSharp.Core.Option.None -> return raise (TimeoutException($"Timed out waiting for webhook delivery with dedupe key '{dedupeKey}'."))
        }

    /// Defines delivery count behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let deliveryCountAsync rule =
        task {
            let! deliveries = postOkAsync<WebhookDelivery array, ListWebhookDeliveriesParameters> "/webhook/delivery/list" (listDeliveryParameters rule)

            return deliveries.Length
        }

    /// Asserts delivery count remains for integration responses.
    let assertDeliveryCountRemainsAsync rule expectedCount timeout =
        task {
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let observedCounts = ResizeArray<int>()
            let mutable exceeded = false

            while not exceeded && sw.Elapsed < timeout do
                let! count = deliveryCountAsync rule
                observedCounts.Add(count)

                if count > expectedCount then
                    exceeded <- true
                else
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            let observedCountsText = String.Join(", ", observedCounts)

            Assert.That(
                exceeded,
                Is.False,
                $"Expected webhook delivery count to remain at {expectedCount} during the bounded duplicate processing window of {timeout.TotalSeconds:n1}s. Observed counts: {observedCountsText}"
            )
        }

    /// Defines validation result matches behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let validationResultMatches correlationId validationName ownerId organizationId repositoryId referenceType referenceId (graceEvent: GraceEvent) =
        match graceEvent with
        | GraceEvent.ValidationResultEvent validationResultEvent ->
            validationResultEvent.Metadata.CorrelationId = correlationId
            && match validationResultEvent.Event with
               | ValidationResultEventType.Recorded result ->
                   result.ValidationName.Equals(validationName, StringComparison.OrdinalIgnoreCase)
                   && result.OwnerId = ownerId
                   && result.OrganizationId = organizationId
                   && result.RepositoryId = repositoryId
                   && result.Output.Status = ValidationStatus.Pass
                   && result.Output.Summary.Contains(getDiscriminatedUnionCaseName referenceType, StringComparison.Ordinal)
                   && result.Output.Summary.Contains($"referenceId={referenceId}", StringComparison.Ordinal)
                   && result.Output.ArtifactIds = []
        | _ -> false

    /// Defines reference event matches behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let referenceEventMatches correlationId (graceEvent: GraceEvent) =
        match graceEvent with
        | GraceEvent.ReferenceEvent referenceEvent -> referenceEvent.Metadata.CorrelationId = correlationId
        | _ -> false

    /// Defines promotion set applied event matches behavior for the surrounding tests used by the server integration eventing Integration scenario.
    let promotionSetAppliedEventMatches correlationId terminalReferenceId (graceEvent: GraceEvent) =
        match graceEvent with
        | GraceEvent.PromotionSetEvent promotionSetEvent ->
            promotionSetEvent.Metadata.CorrelationId = correlationId
            && match promotionSetEvent.Event with
               | PromotionSetEventType.Applied referenceId -> referenceId = terminalReferenceId
               | _ -> false
        | _ -> false

/// Covers service bus eventing scenarios.
[<NonParallelizable>]
type ServiceBusEventingIntegrationTests() =

    /// Verifies that the Service Bus subscriber dispatches a webhook once for a real, visible PromotionSet apply, records
    /// the outbound failure without blocking, and does not deliver duplicates of the same apply again.
    [<Test>]
    member _.ServiceBusSubscriberDispatchesMatchingWebhookOnceAndDoesNotBlockOnOutboundFailure() =
        task {
            let state = EventingIntegrationHelpers.hostState ()
            let repositoryId = Guid.Parse repositoryIds[0]
            let ownerGuid = Guid.Parse ownerId
            let organizationGuid = Guid.Parse organizationId
            let! target, promotionSetId = EventingIntegrationHelpers.createVisiblePromotionSetAsync ()
            let branchId = target.BranchId

            // The genuine Apply publishes its own Applied event. An accounting rule takes that delivery first, so the
            // measured rule below starts with no delivery for this apply.
            let! accountingRule = EventingIntegrationHelpers.createEnabledRuleAsync ownerGuid organizationGuid repositoryId branchId
            let! terminalReferenceId = EventingIntegrationHelpers.applyVisiblePromotionSetAsync promotionSetId

            let dedupeKey =
                String.Join(
                    ":",
                    [|
                        ExternalWebhookEventRegistry.PromotionSetAppliedName
                        "1"
                        $"{ownerGuid}"
                        $"{organizationGuid}"
                        $"{repositoryId}"
                        $"{branchId}"
                        $"{promotionSetId}"
                        $"{terminalReferenceId}"
                    |]
                )

            let! genuineDelivery = EventingIntegrationHelpers.waitForDeliveryAsync accountingRule dedupeKey (TimeSpan.FromSeconds(60.0))
            Assert.That(genuineDelivery.AttemptCount, Is.GreaterThanOrEqualTo(1), "The genuine Apply should reach the accounting rule.")

            let! rule = EventingIntegrationHelpers.createEnabledRuleAsync ownerGuid organizationGuid repositoryId branchId

            /// The measured Applied event for the same visible PromotionSet and terminal Reference.
            let graceEvent, metadata =
                EventingIntegrationHelpers.promotionSetAppliedEvent
                    ownerGuid
                    organizationGuid
                    repositoryId
                    branchId
                    promotionSetId
                    terminalReferenceId
                    (generateCorrelationId ())

            do! AspireTestHost.sendGraceEventAsync state graceEvent metadata
            let! firstDelivery = EventingIntegrationHelpers.waitForDeliveryAsync rule dedupeKey (TimeSpan.FromSeconds(30.0))

            Assert.That(
                firstDelivery.Status,
                Is
                    .EqualTo(WebhookDeliveryStatus.RetryScheduled)
                    .Or.EqualTo(WebhookDeliveryStatus.DeadLettered)
            )

            Assert.That(firstDelivery.AttemptCount, Is.EqualTo(1), "Local-only webhook failure should be attempted once by the subscriber.")
            Assert.That(firstDelivery.LastError, Is.Not.EqualTo(Microsoft.FSharp.Core.Option.None))
            Assert.That(firstDelivery.LastError.Value, Does.Not.Contain("secret"))

            /// Defines duplicate grace event behavior for the surrounding tests used by the server integration eventing Integration scenario.
            let duplicateGraceEvent, duplicateMetadata =
                EventingIntegrationHelpers.promotionSetAppliedEvent
                    ownerGuid
                    organizationGuid
                    repositoryId
                    branchId
                    promotionSetId
                    terminalReferenceId
                    (generateCorrelationId ())

            do! AspireTestHost.sendGraceEventAsync state duplicateGraceEvent duplicateMetadata

            let! _ =
                AspireTestHost.waitForGraceEventAsync
                    state
                    (TimeSpan.FromSeconds(15.0))
                    "duplicate PromotionSet Applied echo"
                    (EventingIntegrationHelpers.promotionSetAppliedEventMatches duplicateMetadata.CorrelationId terminalReferenceId)

            do! EventingIntegrationHelpers.assertDeliveryCountRemainsAsync rule 1 (TimeSpan.FromSeconds(5.0))
            do! EventingIntegrationHelpers.assertDeliveryCountRemainsAsync accountingRule 1 (TimeSpan.FromSeconds(1.0))
        }

    /// Verifies the malformed service bus message does not block later quick scan work with retry order signal unavailable scenario.
    [<Test>]
    member _.MalformedServiceBusMessageDoesNotBlockLaterQuickScanWorkWithRetryOrderSignalUnavailable() =
        task {
            let state = EventingIntegrationHelpers.hostState ()
            let blockedCorrelationId = generateCorrelationId ()
            let malformedBody = """{ "not": "a GraceEvent" }"""
            let malformedMessageId = $"malformed-{Guid.NewGuid():N}"
            do! AspireTestHost.sendRawServiceBusMessageAsync state malformedBody malformedMessageId blockedCorrelationId

            let repositoryId = Guid.Parse repositoryIds[0]
            let correlationId = generateCorrelationId ()
            // The later valid work is a real Commit whose Created event carries this correlation id.
            let! referenceId = EventingIntegrationHelpers.createVisibleReferenceAsync ReferenceType.Commit correlationId

            let! _ =
                AspireTestHost.waitForGraceEventAsync
                    state
                    (TimeSpan.FromSeconds(45.0))
                    "quick-scan ValidationResultEvent"
                    (EventingIntegrationHelpers.validationResultMatches
                        correlationId
                        "quick-scan"
                        (Guid.Parse ownerId)
                        (Guid.Parse organizationId)
                        repositoryId
                        ReferenceType.Commit
                        referenceId)

            Assert.Pass(
                "Hosted fixture exposes no server-subscription abandon/retry ordering signal; this proves a malformed payload does not block a later valid quick-scan event."
            )
        }

    /// Verifies the derived quick scan records only supported reference events scenario.
    [<Test>]
    member _.DerivedQuickScanRecordsOnlySupportedReferenceEvents() =
        task {
            let state = EventingIntegrationHelpers.hostState ()
            let repositoryId = Guid.Parse repositoryIds[0]

            let supportedCorrelationId = generateCorrelationId ()

            // Each Reference is real and visible; its Created event from the Branch route carries the test's correlation id.
            let! supportedReferenceId = EventingIntegrationHelpers.createVisibleReferenceAsync ReferenceType.Checkpoint supportedCorrelationId

            /// Identify this Checkpoint's Created event on the test subscription.
            let isSource =
                function
                | GraceEvent.ReferenceEvent reference when reference.Metadata.CorrelationId = supportedCorrelationId ->
                    match reference.Event with
                    | ReferenceEventType.Created (id, _, _, _, _, _, _, _, ReferenceType.Checkpoint, _, _, _) -> id = supportedReferenceId
                    | _ -> false
                | _ -> false

            let! _ =
                AspireTestHost.waitForDerivedEventAsync
                    state
                    (TimeSpan.FromSeconds(45.0))
                    "quick-scan ValidationResultEvent for the supported Reference"
                    isSource
                    (EventingIntegrationHelpers.validationResultMatches
                        supportedCorrelationId
                        "quick-scan"
                        (Guid.Parse ownerId)
                        (Guid.Parse organizationId)
                        repositoryId
                        ReferenceType.Checkpoint
                        supportedReferenceId)

            let unsupportedCorrelationId = generateCorrelationId ()

            let! unsupportedReferenceId = EventingIntegrationHelpers.createVisibleReferenceAsync ReferenceType.Save unsupportedCorrelationId

            let! _ =
                AspireTestHost.waitForGraceEventAsync
                    state
                    (TimeSpan.FromSeconds(15.0))
                    "unsupported save ReferenceEvent echo"
                    (EventingIntegrationHelpers.referenceEventMatches unsupportedCorrelationId)

            let! unsupportedQuickScan =
                AspireTestHost.tryWaitForGraceEventAsync
                    state
                    (TimeSpan.FromSeconds(5.0))
                    (EventingIntegrationHelpers.validationResultMatches
                        unsupportedCorrelationId
                        "quick-scan"
                        (Guid.Parse ownerId)
                        (Guid.Parse organizationId)
                        repositoryId
                        ReferenceType.Save
                        unsupportedReferenceId)

            Assert.That(unsupportedQuickScan, Is.EqualTo(Microsoft.FSharp.Core.Option.None))
        }
