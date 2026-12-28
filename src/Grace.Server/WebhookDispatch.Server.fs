namespace Grace.Server

open Grace.Server.Security
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Events
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Collections.Generic
open System.Globalization
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// Contains Grace Server webhook dispatch behavior and supporting helpers.
module WebhookDispatch =

    /// Represents outbound webhook request used by Grace Server APIs and background services.
    type OutboundWebhookRequest =
        {
            DeliveryId: WebhookDeliveryId
            Url: Uri
            UrlSafety: OutboundUrlSafety
            RedactedUrl: string
            Headers: IReadOnlyDictionary<string, string>
            PayloadJson: string
        }

    /// Represents outbound webhook result used by Grace Server APIs and background services.
    type OutboundWebhookResult =
        | Succeeded of statusCode: int
        | TransientFailure of statusCode: int option * error: string
        | PermanentFailure of statusCode: int option * error: string

    /// Defines the contract for ioutbound webhook transport.
    type IOutboundWebhookTransport =
        /// Defines the send async operation for implementers.
        abstract member SendAsync: OutboundWebhookRequest * CancellationToken -> Task<OutboundWebhookResult>

    /// Represents http outbound webhook transport used by Grace Server APIs and background services.
    type HttpOutboundWebhookTransport(configuration: IConfiguration, hostEnvironment: IHostEnvironment) =
        let handler = new HttpClientHandler()

        do handler.AllowAutoRedirect <- false

        let client = new HttpClient(handler, disposeHandler = true)

        /// Computes classify status code data used by Grace Server.
        let classifyStatusCode (statusCode: HttpStatusCode) =
            let numericStatusCode = int statusCode

            if numericStatusCode >= 200
               && numericStatusCode <= 299 then
                Succeeded numericStatusCode
            elif numericStatusCode = 408
                 || numericStatusCode = 409
                 || numericStatusCode = 425
                 || numericStatusCode = 429
                 || numericStatusCode >= 500 then
                TransientFailure(Some numericStatusCode, $"HTTP {numericStatusCode}")
            else
                PermanentFailure(Some numericStatusCode, $"HTTP {numericStatusCode}")

        interface IDisposable with
            /// Releases the HTTP response object after a webhook send completes.
            member _.Dispose() = client.Dispose()

        interface IOutboundWebhookTransport with
            /// Sends an outbound webhook request with the supplied content and cancellation token.
            member _.SendAsync(request, cancellationToken) =
                task {
                    use message = new HttpRequestMessage(HttpMethod.Post, request.Url)
                    use content = new StringContent(request.PayloadJson, Encoding.UTF8, "application/json")
                    message.Content <- content

                    for header in request.Headers do
                        message.Headers.TryAddWithoutValidation(header.Key, header.Value)
                        |> ignore

                    use! response = client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)

                    match int response.StatusCode with
                    | statusCode when
                        statusCode >= 300
                        && statusCode <= 399
                        && response.Headers.Location <> null
                        ->
                        let original: OutboundUrlSafety.ValidatedOutboundUrl =
                            {
                                Uri = request.Url
                                ScopedUrl = { Url = request.Url.AbsoluteUri; Safety = request.UrlSafety }
                                RedirectPolicy = OutboundUrlSafety.RedirectPolicy.RevalidateEveryRedirect
                                ResolvedAddresses = Array.empty
                            }

                        match OutboundUrlSafety.validateRedirect hostEnvironment configuration original response.Headers.Location with
                        | Error failure -> return PermanentFailure(Some statusCode, $"Redirect rejected: {failure}")
                        | Ok _ -> return TransientFailure(Some statusCode, "Redirected delivery will be retried.")
                    | _ -> return classifyStatusCode response.StatusCode
                }

    /// Represents dispatch result used by Grace Server APIs and background services.
    type DispatchResult =
        {
            DeliveryCount: int
            DeliveredCount: int
            FailedCount: int
            SkippedDuplicateCount: int
        }

        static member Empty = { DeliveryCount = 0; DeliveredCount = 0; FailedCount = 0; SkippedDuplicateCount = 0 }

    /// The source a promotion-set.applied delivery publishes: the applied PromotionSet and its terminal Reference. It is
    /// read back from the stored delivery payload, so a scheduled retry rechecks the same source without new durable state.
    type PromotionSetAppliedDeliverySource = { RepositoryId: RepositoryId; PromotionSetId: PromotionSetId; TerminalPromotionReferenceId: ReferenceId }

    /// Rechecks, immediately before an outbound attempt, whether a delivery's source may still be published. It receives
    /// the external event name and the delivery payload, and answers `true` only for an established source that is
    /// visible now. A hidden, deleted or unestablished source answers `false`.
    type DeliverySourceRecheck = string -> string -> Task<bool>

    /// How one enabled rule handled a committed event: an outbound attempt that succeeded or failed, a dedupe key the
    /// rule already claimed, a source the per-delivery recheck refused, which leaves no delivery record, or a recheck that
    /// could not run, which leaves the delivery scheduled for retry without an attempt.
    type private RuleDeliveryOutcome =
        | AttemptSucceeded
        | AttemptFailed
        | DuplicateDelivery
        | SourceSuppressed
        | SourceCheckDeferred

    /// Reads the PromotionSet and terminal Reference named by a promotion-set.applied payload. Returns `None` when the
    /// payload does not name all three ids, so the recheck treats the source as unestablished.
    let internal tryReadPromotionSetAppliedDeliverySource (payloadJson: string) =
        try
            use document = JsonDocument.Parse(payloadJson)
            let root = document.RootElement

            /// Reads one non-empty GUID property from the payload's top-level object.
            let tryReadGuid (name: string) =
                let mutable property = Unchecked.defaultof<JsonElement>

                if root.ValueKind = JsonValueKind.Object
                   && root.TryGetProperty(name, &property)
                   && property.ValueKind = JsonValueKind.String then
                    match Guid.TryParse(property.GetString()) with
                    | true, value when value <> Guid.Empty -> Option.Some value
                    | _ -> Option.None
                else
                    Option.None

            match tryReadGuid "repositoryId", tryReadGuid "promotionSetId", tryReadGuid "terminalPromotionReferenceId" with
            | Option.Some repositoryId, Option.Some promotionSetId, Option.Some terminalPromotionReferenceId ->
                Option.Some { RepositoryId = repositoryId; PromotionSetId = promotionSetId; TerminalPromotionReferenceId = terminalPromotionReferenceId }
            | _ -> Option.None
        with
        | :? JsonException -> Option.None

    /// Decides from current reads whether a promotion-set.applied source may be published now. The PromotionSet must
    /// exist and not be logically deleted, and the terminal Reference must be live, publicly projectable, in the same
    /// Repository, and linked as that PromotionSet's terminal. A private PromotionSet whose terminal Reference was
    /// revealed still qualifies, because reveal publishes only the terminal Reference.
    let internal promotionSetAppliedSourceAllowsDelivery
        (source: PromotionSetAppliedDeliverySource)
        (promotionSet: PromotionSetDto option)
        (terminalReference: ReferenceDto)
        =
        match promotionSet with
        | Option.None -> false
        | Option.Some promotionSet ->
            promotionSet.PromotionSetId = source.PromotionSetId
            && promotionSet.RepositoryId = source.RepositoryId
            && promotionSet.DeletedAt.IsNone
            && terminalReference.ReferenceId = source.TerminalPromotionReferenceId
            && terminalReference.RepositoryId = source.RepositoryId
            && terminalReference.DeletedAt.IsNone
            && (terminalReference.Visibility = ResourceVisibility.Public
                || terminalReference.Ownership = ResourceOwnership.RepositoryOwned)
            && terminalReference.Links
               |> Seq.exists (function
                   | ReferenceLinkType.PromotionSetTerminal promotionSetId -> promotionSetId = source.PromotionSetId
                   | _ -> false)

    /// The current-source reads that public event processing and webhook delivery make before they publish. Each read
    /// returns the actor's current state, and a read that cannot run raises rather than answering missing.
    [<NoEquality; NoComparison>]
    type CurrentSourceReads =
        {
            /// Reads a PromotionSet. A missing PromotionSet comes back with an empty PromotionSetId.
            ReadPromotionSet: RepositoryId -> PromotionSetId -> CorrelationId -> Task<PromotionSetDto>
            /// Reads a Reference. A missing Reference comes back with an empty ReferenceId.
            ReadReference: RepositoryId -> ReferenceId -> CorrelationId -> Task<ReferenceDto>
        }

    /// The current-source reads served by the PromotionSet and Reference actors.
    let actorSourceReads =
        {
            ReadPromotionSet =
                fun repositoryId promotionSetId correlationId ->
                    let actorProxy = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy promotionSetId repositoryId correlationId
                    actorProxy.Get correlationId
            ReadReference =
                fun repositoryId referenceId correlationId ->
                    let actorProxy = Grace.Actors.Extensions.ActorProxy.Reference.CreateActorProxy referenceId repositoryId correlationId
                    actorProxy.Get correlationId
        }

    /// Reads, with `reads`, the current PromotionSet and terminal Reference behind a delivery and applies
    /// `promotionSetAppliedSourceAllowsDelivery`. Any event other than promotion-set.applied has no established source.
    /// The PromotionSet is read once: a missing one comes back with another id, which ends the check before the terminal
    /// Reference is read. Each call reads again, so initial delivery and every retry see current state.
    let internal recheckDeliverySourceWith (reads: CurrentSourceReads) : DeliverySourceRecheck =
        fun eventName payloadJson ->
            task {
                if not (String.Equals(eventName, ExternalWebhookEventRegistry.PromotionSetAppliedName, StringComparison.OrdinalIgnoreCase)) then
                    return false
                else
                    match tryReadPromotionSetAppliedDeliverySource payloadJson with
                    | Option.None -> return false
                    | Option.Some source ->
                        let correlationId = generateCorrelationId ()
                        let! promotionSet = reads.ReadPromotionSet source.RepositoryId source.PromotionSetId correlationId

                        if promotionSet.PromotionSetId
                           <> source.PromotionSetId then
                            return false
                        else
                            let! terminalReference = reads.ReadReference source.RepositoryId source.TerminalPromotionReferenceId correlationId
                            return promotionSetAppliedSourceAllowsDelivery source (Option.Some promotionSet) terminalReference
            }

    /// Rechecks a delivery's source from the PromotionSet and Reference actors.
    let recheckDeliverySourceAsync: DeliverySourceRecheck = recheckDeliverySourceWith actorSourceReads

    /// Gets try get guid from metadata data needed by the server flow.
    let private tryGetGuidFromMetadata propertyName (metadata: EventMetadata) =
        match metadata.Properties.TryGetValue(propertyName) with
        | true, rawValue ->
            match Guid.TryParse rawValue with
            | true, parsed when parsed <> Guid.Empty -> Option.Some parsed
            | _ -> Option.None
        | _ -> Option.None

    /// Gets try get promotion set id data needed by the server flow.
    let private tryGetPromotionSetId (metadata: EventMetadata) =
        match tryGetGuidFromMetadata (nameof PromotionSetId) metadata with
        | Option.Some promotionSetId -> Option.Some promotionSetId
        | Option.None -> tryGetGuidFromMetadata "ActorId" metadata

    /// Gets try get target branch id data needed by the server flow.
    let private tryGetTargetBranchId (metadata: EventMetadata) =
        match tryGetGuidFromMetadata (nameof BranchId) metadata with
        | Option.Some branchId -> Option.Some branchId
        | Option.None -> tryGetGuidFromMetadata "TargetBranchId" metadata

    /// Computes scope from metadata data used by Grace Server.
    let private scopeFromMetadata metadata =
        {
            OwnerId =
                tryGetGuidFromMetadata (nameof OwnerId) metadata
                |> Option.defaultValue OwnerId.Empty
            OrganizationId =
                tryGetGuidFromMetadata (nameof OrganizationId) metadata
                |> Option.defaultValue OrganizationId.Empty
            RepositoryId =
                tryGetGuidFromMetadata (nameof RepositoryId) metadata
                |> Option.defaultValue RepositoryId.Empty
            TargetBranchId = tryGetTargetBranchId metadata
        }

    /// Creates the external webhook dispatch payload and dedupe key for promotion-set-applied events.
    let private createPromotionSetAppliedDispatchEvent metadata terminalPromotionReferenceId =
        let definition = ExternalWebhookEventRegistry.promotionSetApplied
        let scope = scopeFromMetadata metadata

        let promotionSetId =
            tryGetPromotionSetId metadata
            |> Option.defaultValue PromotionSetId.Empty

        let dedupeKey =
            String.Join(
                ":",
                [|
                    definition.Name
                    $"{definition.Version}"
                    $"{scope.OwnerId}"
                    $"{scope.OrganizationId}"
                    $"{scope.RepositoryId}"
                    $"{scope.TargetBranchId
                       |> Option.defaultValue BranchId.Empty}"
                    $"{promotionSetId}"
                    $"{terminalPromotionReferenceId}"
                |]
            )

        let payload =
            {|
                eventName = definition.Name
                eventVersion = definition.Version
                eventTime = metadata.Timestamp
                correlationId = metadata.CorrelationId
                ownerId = scope.OwnerId
                organizationId = scope.OrganizationId
                repositoryId = scope.RepositoryId
                targetBranchId = scope.TargetBranchId
                promotionSetId = promotionSetId
                terminalPromotionReferenceId = terminalPromotionReferenceId
            |}

        Option.Some(definition, scope, dedupeKey, serialize payload)

    /// Creates the external webhook dispatch payload and dedupe key for promotion-set-applied events.
    let private tryCreatePromotionSetAppliedDispatchEvent (promotionSetEvent: PromotionSetEvent) =
        /// Checks durable metadata before external webhook dispatch observes a PromotionSet apply event.
        let allowsPublicDispatch =
            match promotionSetEvent.Metadata.Properties.TryGetValue("Visibility"), promotionSetEvent.Metadata.Properties.TryGetValue("Ownership") with
            | (true, visibility), (true, ownership) ->
                let parsedVisibility =
                    ResourceVisibility.TryParsePublicInput visibility
                    |> Option.defaultValue ResourceVisibility.Private

                let parsedOwnership =
                    ResourceOwnership.TryParsePublicInput ownership
                    |> Option.defaultValue ResourceOwnership.ContributorOwned

                parsedVisibility = ResourceVisibility.Public
                || parsedOwnership = ResourceOwnership.RepositoryOwned
            | _ -> true

        match promotionSetEvent.Event with
        | PromotionSetEventType.Applied terminalPromotionReferenceId when allowsPublicDispatch ->
            createPromotionSetAppliedDispatchEvent promotionSetEvent.Metadata terminalPromotionReferenceId
        | _ -> Option.None

    /// Creates reveal-time promotion-set-applied dispatch for terminal private PromotionSet publication.
    let private tryCreatePromotionSetAppliedDispatchEventFromReveal (referenceEvent: ReferenceEvent) =
        match referenceEvent.Event with
        | ReferenceEventType.Revealed (_, _, _, fromVisibility, ResourceVisibility.Public) when fromVisibility <> ResourceVisibility.Public ->
            match tryGetGuidFromMetadata "TerminalPromotionReferenceId" referenceEvent.Metadata with
            | Option.Some terminalPromotionReferenceId -> createPromotionSetAppliedDispatchEvent referenceEvent.Metadata terminalPromotionReferenceId
            | Option.None -> Option.None
        | _ -> Option.None

    /// Selects the external webhook event projection supported for a Grace domain event. Dispatch requires a current
    /// source read that is public; a hidden, deleted or unestablished source (`None`) produces no delivery.
    let private tryCreateDispatchEvent currentSourceAllowsProjection graceEvent =
        let currentSourceAllowsPublicProjection =
            match currentSourceAllowsProjection with
            | Option.Some true -> true
            | Option.Some false
            | Option.None -> false

        if not currentSourceAllowsPublicProjection then
            Option.None
        else
            match graceEvent with
            | GraceEvent.PromotionSetEvent promotionSetEvent -> tryCreatePromotionSetAppliedDispatchEvent promotionSetEvent
            | GraceEvent.ReferenceEvent referenceEvent -> tryCreatePromotionSetAppliedDispatchEventFromReveal referenceEvent
            | _ -> Option.None

    /// Computes hmac sha256 hex data used by Grace Server.
    let private hmacSha256Hex (key: string) (material: byte array) =
        use hmac = new HMACSHA256(Encoding.UTF8.GetBytes key)

        hmac.ComputeHash material
        |> Array.map (fun value -> value.ToString("x2", CultureInfo.InvariantCulture))
        |> String.concat String.Empty

    /// Implements headers for delivery for the server request pipeline.
    let private headersForDelivery (delivery: WebhookDelivery) (rule: WebhookRule) (payloadJson: string) (timestamp: string) =
        let payload = Encoding.UTF8.GetBytes payloadJson
        let signingInput = OutboundUrlSafety.Signing.createSigningInput $"{delivery.WebhookDeliveryId}" timestamp rule.SigningSecretVersion payload
        let signature = hmacSha256Hex rule.SigningSecretVersion signingInput.SignedMaterial

        Dictionary<string, string>(
            dict [ "x-grace-webhook-delivery-id", $"{delivery.WebhookDeliveryId}"
                   "x-grace-webhook-event-name", rule.EventName
                   "x-grace-webhook-event-version", $"{rule.EventVersion}"
                   "x-grace-webhook-timestamp", signingInput.Timestamp
                   "x-grace-webhook-signature-key-id", signingInput.KeyId
                   "x-grace-webhook-payload-sha256", signingInput.PayloadSha256Hex
                   "x-grace-webhook-signature", $"sha256={signature}" ]
        )
        :> IReadOnlyDictionary<string, string>

    /// Implements retry delay seconds for the server request pipeline.
    let private retryDelaySeconds attemptCount (policy: WebhookRetryPolicy) =
        if policy.InitialDelaySeconds <= 0 then
            0
        else
            let multiplier = Math.Pow(2.0, float (max 0 (attemptCount - 1)))
            min policy.MaxDelaySeconds (int (float policy.InitialDelaySeconds * multiplier))

    let private sensitiveErrorKeys =
        [|
            "access_token"
            "api_key"
            "apikey"
            "client_secret"
            "code"
            "credential"
            "key"
            "password"
            "secret"
            "sig"
            "signature"
            "signed"
            "token"
        |]

    /// Computes redact sensitive query values data used by Grace Server.
    let private redactSensitiveQueryValues (value: string) =
        Regex.Replace(
            value,
            @"(?i)([?&;](?:access_token|api_key|apikey|client_secret|code|credential|key|password|secret|sig|signature|signed|token)=)([^&#;\s]+)",
            "${1}REDACTED"
        )

    /// Computes redact sensitive assignments data used by Grace Server.
    let private redactSensitiveAssignments (value: string) =
        sensitiveErrorKeys
        |> Array.fold
            (fun current key ->
                let pattern = sprintf @"(?i)\b(%s)(\s*[:=]\s*)(""[^""]*""|'[^']*'|[^&#\s,;]+)" (Regex.Escape key)

                Regex.Replace(current, pattern, "${1}${2}REDACTED"))
            value

    /// Computes sanitize persisted error data used by Grace Server.
    let private sanitizePersistedError (value: string) =
        if String.IsNullOrWhiteSpace value then
            String.Empty
        else
            value
            |> redactSensitiveQueryValues
            |> redactSensitiveAssignments

    /// Computes trim error data used by Grace Server.
    let private trimError (value: string) =
        let sanitized = sanitizePersistedError value

        if sanitized.Length <= 256 then sanitized else sanitized.Substring(0, 256)

    /// Validates validate delivery url inputs before server processing continues.
    let private validateDeliveryUrl hostEnvironment configuration (rule: WebhookRule) =
        OutboundUrlSafety.validate
            hostEnvironment
            configuration
            {
                Url = rule.Url.Url
                RequestedSafety = rule.Url.Safety
                AcknowledgeUnsafeLocalDevelopment = rule.Url.Safety = OutboundUrlSafety.LocalUnsafeDevOnly
            }

    /// Implements terminal delivery status for the server request pipeline.
    let private terminalDeliveryStatus attempts (policy: WebhookRetryPolicy) result =
        match result with
        | Succeeded statusCode -> WebhookDeliveryStatus.Succeeded, Option.Some statusCode, Option.None, Option.None
        | PermanentFailure (statusCode, error) -> WebhookDeliveryStatus.Failed, statusCode, Option.Some(trimError error), Option.None
        | TransientFailure (statusCode, error) when attempts >= policy.MaxAttempts ->
            WebhookDeliveryStatus.DeadLettered, statusCode, Option.Some(trimError error), Option.None
        | TransientFailure (statusCode, error) ->
            let nextAttemptAt =
                getCurrentInstant()
                    .Plus(Duration.FromSeconds(float (retryDelaySeconds attempts policy)))

            WebhookDeliveryStatus.RetryScheduled, statusCode, Option.Some(trimError error), Option.Some nextAttemptAt

    /// Coordinates record validation failure processing for Grace Server.
    let private recordValidationFailure (logger: ILogger) (rule: WebhookRule) (delivery: WebhookDelivery) failure =
        let redactedUrl = OutboundUrlSafety.Redaction.redactUri rule.Url.Url

        logger.LogWarning(
            "Rejected webhook delivery {WebhookDeliveryId} for {EventName} to {RedactedUrl}: {Failure}.",
            delivery.WebhookDeliveryId,
            rule.EventName,
            redactedUrl,
            failure
        )

        WebhookStore.upsertDelivery
            { delivery with
                Status = WebhookDeliveryStatus.DeadLettered
                LastAttemptAt = Option.Some(getCurrentInstant ())
                LastError = Option.Some(trimError $"Outbound URL rejected: {failure}")
            }
        |> ignore

    /// Coordinates send delivery attempt processing for Grace Server.
    let private sendDeliveryAttempt
        (logger: ILogger)
        (transport: IOutboundWebhookTransport)
        (rule: WebhookRule)
        (validatedUrl: OutboundUrlSafety.ValidatedOutboundUrl)
        (payloadJson: string)
        (delivery: WebhookDelivery)
        cancellationToken
        =
        task {
            let attempt = delivery.AttemptCount + 1
            let attemptAt = getCurrentInstant ()

            let timestamp =
                attemptAt
                    .ToDateTimeUtc()
                    .ToString("O", CultureInfo.InvariantCulture)

            let request =
                {
                    DeliveryId = delivery.WebhookDeliveryId
                    Url = validatedUrl.Uri
                    UrlSafety = rule.Url.Safety
                    RedactedUrl = OutboundUrlSafety.Redaction.redactUri rule.Url.Url
                    Headers = headersForDelivery delivery rule payloadJson timestamp
                    PayloadJson = payloadJson
                }

            logger.LogInformation(
                "Dispatching webhook delivery {WebhookDeliveryId} for {EventName} to {RedactedUrl}, attempt {AttemptCount}.",
                delivery.WebhookDeliveryId,
                rule.EventName,
                request.RedactedUrl,
                attempt
            )

            let! result =
                task {
                    try
                        return! transport.SendAsync(request, cancellationToken)
                    with
                    | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> return raise ex
                    | :? OperationCanceledException as ex ->
                        let message =
                            if String.IsNullOrWhiteSpace ex.Message then
                                "Outbound request timed out or was canceled before completion."
                            else
                                ex.Message

                        return TransientFailure(Option.None, message)
                    | ex -> return TransientFailure(Option.None, ex.Message)
                }

            let status, statusCode, error, nextAttemptAt = terminalDeliveryStatus attempt rule.RetryPolicy result

            let updatedDelivery =
                { delivery with
                    AttemptCount = attempt
                    LastAttemptAt = Some attemptAt
                    LastStatusCode = statusCode
                    LastError = error
                    NextAttemptAt = nextAttemptAt
                    Status = status
                }

            WebhookStore.upsertDelivery updatedDelivery
            |> ignore

            return updatedDelivery
        }

    /// Delivers one committed event to one enabled rule. The source is rechecked immediately before the delivery is
    /// claimed, so a source hidden or deleted after the event committed leaves no delivery record and sends nothing. A
    /// recheck that cannot run is not a missing source: the delivery is claimed and scheduled for retry without an attempt.
    let private deliverRule
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        (definition: ExternalWebhookEventDefinition)
        dedupeKey
        (payloadJson: string)
        (rule: WebhookRule)
        (cancellationToken: CancellationToken)
        =
        task {
            let! sourceDecision =
                task {
                    try
                        let! sourceAllowsDelivery = recheckSource definition.Name payloadJson
                        return Ok sourceAllowsDelivery
                    with
                    | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> return raise ex
                    | ex -> return Error ex
                }

            let delivery =
                { WebhookDelivery.Default with
                    WebhookDeliveryId = Guid.NewGuid()
                    WebhookRuleId = rule.WebhookRuleId
                    EventName = definition.Name
                    EventVersion = definition.Version
                    DedupeKey = dedupeKey
                    Status = WebhookDeliveryStatus.Pending
                    CreatedAt = getCurrentInstant ()
                }

            if sourceDecision = Ok false then
                return SourceSuppressed
            elif WebhookStore.tryClaimDeliveryByRuleAndDedupe delivery
                 |> not then
                return DuplicateDelivery
            else
                WebhookStore.addDeliveryPayload delivery.WebhookDeliveryId payloadJson
                |> ignore

                WebhookStore.addDeliveryRuleSnapshot delivery.WebhookDeliveryId rule
                |> ignore

                match sourceDecision with
                | Error ex ->
                    // Unavailable is not missing: schedule the delivery without an attempt, so the retry pass rechecks
                    // the source and sends, stops or keeps waiting by the same rules as any other retry.
                    logger.LogWarning(
                        ex,
                        "Could not check the source of webhook delivery {WebhookDeliveryId} for {EventName}; it is scheduled for retry.",
                        delivery.WebhookDeliveryId,
                        delivery.EventName
                    )

                    WebhookStore.upsertDelivery
                        { delivery with
                            Status = WebhookDeliveryStatus.RetryScheduled
                            NextAttemptAt =
                                Option.Some(
                                    getCurrentInstant()
                                        .Plus(Duration.FromSeconds(float (retryDelaySeconds 1 rule.RetryPolicy)))
                                )
                            LastError = Option.Some(trimError "The delivery source could not be checked; the delivery is scheduled for retry.")
                        }
                    |> ignore

                    return SourceCheckDeferred
                | Ok _ ->
                    match validateDeliveryUrl hostEnvironment configuration rule with
                    | Error failure ->
                        recordValidationFailure logger rule delivery failure
                        return AttemptFailed
                    | Ok validatedUrl ->
                        let! currentDelivery = sendDeliveryAttempt logger transport rule validatedUrl payloadJson delivery cancellationToken

                        match currentDelivery.Status with
                        | WebhookDeliveryStatus.Succeeded -> return AttemptSucceeded
                        | _ ->
                            logger.LogWarning(
                                "Webhook delivery {WebhookDeliveryId} for {EventName} finished with {WebhookDeliveryStatus}.",
                                currentDelivery.WebhookDeliveryId,
                                currentDelivery.EventName,
                                currentDelivery.Status
                            )

                            return AttemptFailed
        }

    /// The number of due scheduled retries one retry pass selects, and so the most delivery source checks it makes, when
    /// `grace:webhooks:retryProcessor:maxDeliveriesPerTick` is not configured.
    [<Literal>]
    let DefaultMaxRetryDeliveriesPerTick = 25

    /// Represents scheduled retry result used by Grace Server APIs and background services.
    type ScheduledRetryResult =
        {
            ProcessedCount: int
            DeliveredCount: int
            FailedCount: int
            RescheduledCount: int
            SkippedCount: int
        }

        static member Empty = { ProcessedCount = 0; DeliveredCount = 0; FailedCount = 0; RescheduledCount = 0; SkippedCount = 0 }

    /// Attempts up to `maxDeliveries` due scheduled retries, oldest first. Each retry rechecks its source first: a
    /// hidden, deleted or unestablished source dead-letters the delivery without an outbound attempt. A recheck that
    /// cannot run defers the retry past `dueAt` by its existing retry delay, without consuming an attempt or sending,
    /// so unavailable sources cannot hold every pass's batch and later due retries still proceed. Cancellation, including
    /// a recheck that fails after cancellation arrived, propagates without changing the retry.
    let processScheduledRetriesAsync
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        dueAt
        maxDeliveries
        (cancellationToken: CancellationToken)
        =
        task {
            let batchSize = max 0 maxDeliveries
            let dueDeliveries = WebhookStore.listScheduledRetries dueAt batchSize
            let mutable result = ScheduledRetryResult.Empty
            let mutable index = 0

            while index < dueDeliveries.Count do
                cancellationToken.ThrowIfCancellationRequested()

                let candidate = dueDeliveries[index]

                match WebhookStore.tryClaimScheduledRetry candidate.WebhookDeliveryId dueAt with
                | Option.None -> result <- { result with SkippedCount = result.SkippedCount + 1 }
                | Option.Some delivery ->
                    try
                        match WebhookStore.tryGetDeliveryRuleSnapshot delivery.WebhookDeliveryId, WebhookStore.tryGetDeliveryPayload delivery.WebhookDeliveryId
                            with
                        | Some rule, Some payloadJson ->
                            let! sourceDecision =
                                task {
                                    try
                                        let! sourceAllowsDelivery = recheckSource delivery.EventName payloadJson
                                        return Ok sourceAllowsDelivery
                                    with
                                    | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> return raise ex
                                    // A read that fails after cancellation arrived is a cancellation, not an unavailable
                                    // source, so the pass stops without deferring or otherwise changing the retry.
                                    | _ when cancellationToken.IsCancellationRequested -> return raise (OperationCanceledException(cancellationToken))
                                    | ex -> return Error ex
                                }

                            match sourceDecision with
                            | Error ex ->
                                // Unavailable is not missing, and it is not an attempt. Move the retry behind this pass by
                                // the delay its attempts so far already earned, so oldest-first selection reaches later due
                                // retries instead of choosing the same unavailable rows on every pass.
                                let delayedAt =
                                    getCurrentInstant()
                                        .Plus(Duration.FromSeconds(float (retryDelaySeconds (max 1 delivery.AttemptCount) rule.RetryPolicy)))

                                let deferredUntil = if delayedAt > dueAt then delayedAt else dueAt.Plus(Duration.Epsilon)

                                logger.LogWarning(
                                    ex,
                                    "Could not recheck the source of webhook delivery {WebhookDeliveryId}; the retry is deferred to {NextAttemptAt}.",
                                    delivery.WebhookDeliveryId,
                                    deferredUntil
                                )

                                WebhookStore.upsertDelivery
                                    { delivery with
                                        NextAttemptAt = Option.Some deferredUntil
                                        LastError = Option.Some(trimError "The delivery source could not be checked; the delivery is scheduled for retry.")
                                    }
                                |> ignore

                                result <- { result with SkippedCount = result.SkippedCount + 1 }
                            | Ok false ->
                                WebhookStore.upsertDelivery
                                    { delivery with
                                        Status = WebhookDeliveryStatus.DeadLettered
                                        NextAttemptAt = Option.None
                                        LastError = Some(trimError "Retry stopped because the delivery source is no longer available.")
                                    }
                                |> ignore

                                result <- { result with ProcessedCount = result.ProcessedCount + 1; FailedCount = result.FailedCount + 1 }
                            | Ok true ->
                                match validateDeliveryUrl hostEnvironment configuration rule with
                                | Error failure ->
                                    recordValidationFailure logger rule delivery failure

                                    result <- { result with ProcessedCount = result.ProcessedCount + 1; FailedCount = result.FailedCount + 1 }
                                | Ok validatedUrl ->
                                    let! updatedDelivery = sendDeliveryAttempt logger transport rule validatedUrl payloadJson delivery cancellationToken

                                    result <-
                                        match updatedDelivery.Status with
                                        | WebhookDeliveryStatus.Succeeded ->
                                            { result with ProcessedCount = result.ProcessedCount + 1; DeliveredCount = result.DeliveredCount + 1 }
                                        | WebhookDeliveryStatus.RetryScheduled ->
                                            { result with ProcessedCount = result.ProcessedCount + 1; RescheduledCount = result.RescheduledCount + 1 }
                                        | _ -> { result with ProcessedCount = result.ProcessedCount + 1; FailedCount = result.FailedCount + 1 }
                        | _ ->
                            WebhookStore.upsertDelivery
                                { delivery with
                                    Status = WebhookDeliveryStatus.DeadLettered
                                    LastAttemptAt = Some(getCurrentInstant ())
                                    LastError =
                                        Some(trimError "Retry delivery could not be processed because its rule snapshot or payload is no longer available.")
                                    NextAttemptAt = Option.None
                                }
                            |> ignore

                            result <- { result with ProcessedCount = result.ProcessedCount + 1; FailedCount = result.FailedCount + 1 }
                    finally
                        WebhookStore.releaseScheduledRetryClaim delivery.WebhookDeliveryId

                index <- index + 1

            return result
        }

    /// Reads the saved webhook rules of the Repository an event belongs to. An event that sends no webhook reads nothing.
    /// A failed read raises, so the event is retried instead of being treated as having no rules.
    let readRulesForEvent
        (readRules: RepositoryId -> CorrelationId -> Task<WebhookRule array>)
        currentSourceAllowsProjection
        (correlationId: CorrelationId)
        (graceEvent: GraceEvent)
        =
        task {
            match tryCreateDispatchEvent currentSourceAllowsProjection graceEvent with
            | Option.None -> return Array.empty
            | Option.Some (_, scope, _, _) -> return! readRules scope.RepositoryId correlationId
        }

    /// Dispatches a committed event to every enabled rule in `savedRules` that matches it. The event-level current-source
    /// read gates the whole dispatch, and `recheckSource` runs again for each rule just before its initial delivery.
    let dispatchCommittedEventAsyncWithCurrentVisibility
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        currentSourceAllowsProjection
        (savedRules: WebhookRule array)
        (graceEvent: GraceEvent)
        (cancellationToken: CancellationToken)
        =
        task {
            try
                match tryCreateDispatchEvent currentSourceAllowsProjection graceEvent with
                | Option.None -> return DispatchResult.Empty
                | Option.Some (definition, scope, dedupeKey, payloadJson) ->
                    let rules = WebhookStore.listEnabledRulesForEvent scope definition.Name definition.Version savedRules
                    let mutable deliveredCount = 0
                    let mutable failedCount = 0
                    let mutable duplicateCount = 0
                    let mutable suppressedCount = 0
                    let mutable index = 0

                    while index < rules.Count do
                        cancellationToken.ThrowIfCancellationRequested()

                        let! result =
                            deliverRule
                                logger
                                configuration
                                hostEnvironment
                                transport
                                recheckSource
                                definition
                                dedupeKey
                                payloadJson
                                rules[index]
                                cancellationToken

                        match result with
                        | AttemptSucceeded -> deliveredCount <- deliveredCount + 1
                        | AttemptFailed -> failedCount <- failedCount + 1
                        | DuplicateDelivery -> duplicateCount <- duplicateCount + 1
                        | SourceSuppressed -> suppressedCount <- suppressedCount + 1
                        | SourceCheckDeferred -> ()

                        index <- index + 1

                    return
                        {
                            DeliveryCount = rules.Count - duplicateCount - suppressedCount
                            DeliveredCount = deliveredCount
                            FailedCount = failedCount
                            SkippedDuplicateCount = duplicateCount
                        }
            with
            | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> return raise ex
            | ex ->
                logger.LogError(ex, "Webhook dispatch failed after source event commit; source workflow will not be blocked.")
                return DispatchResult.Empty
        }

    /// Runs one pass over scheduled retries that are due now, rechecking each delivery's source first.
    let drainScheduledRetriesOnceAsync
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        maxDeliveries
        (cancellationToken: CancellationToken)
        =
        processScheduledRetriesAsync logger configuration hostEnvironment transport recheckSource (getCurrentInstant ()) maxDeliveries cancellationToken

/// Represents webhook retry hosted service used by Grace Server APIs and background services.
type WebhookRetryHostedService
    (
        logger: ILogger<WebhookRetryHostedService>,
        configuration: IConfiguration,
        hostEnvironment: IHostEnvironment,
        transport: WebhookDispatch.IOutboundWebhookTransport
    ) =
    inherit BackgroundService()

    let pollIntervalSeconds = max 1 (configuration.GetValue<int>("grace:webhooks:retryProcessor:pollIntervalSeconds", 30))
    let initialDelaySeconds = max 0 (configuration.GetValue<int>("grace:webhooks:retryProcessor:initialDelaySeconds", 5))

    let maxDeliveriesPerTick =
        max 1 (configuration.GetValue<int>("grace:webhooks:retryProcessor:maxDeliveriesPerTick", WebhookDispatch.DefaultMaxRetryDeliveriesPerTick))

    let pollInterval = TimeSpan.FromSeconds(float pollIntervalSeconds)
    let initialDelay = TimeSpan.FromSeconds(float initialDelaySeconds)

    /// Internal entry point used by tests to execute one webhook dispatch pass with supplied dependencies.
    member internal _.DrainOnceAsync(cancellationToken: CancellationToken) =
        WebhookDispatch.drainScheduledRetriesOnceAsync
            logger
            configuration
            hostEnvironment
            transport
            WebhookDispatch.recheckDeliverySourceAsync
            maxDeliveriesPerTick
            cancellationToken

    /// Runs the hosted webhook dispatcher loop until cancellation or host shutdown.
    override this.ExecuteAsync(stoppingToken: CancellationToken) =
        task {
            try
                if initialDelay > TimeSpan.Zero then do! Task.Delay(initialDelay, stoppingToken)

                use periodicTimer = new PeriodicTimer(pollInterval)
                let mutable ticked = true

                while ticked
                      && not stoppingToken.IsCancellationRequested do
                    try
                        let! result = this.DrainOnceAsync(stoppingToken)

                        if result.ProcessedCount > 0 then
                            logger.LogInformation(
                                "Processed {ProcessedCount} scheduled webhook retries: {DeliveredCount} delivered, {FailedCount} failed, {RescheduledCount} rescheduled.",
                                result.ProcessedCount,
                                result.DeliveredCount,
                                result.FailedCount,
                                result.RescheduledCount
                            )
                    with
                    | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                    | ex -> logger.LogError(ex, "Scheduled webhook retry processing failed; the processor will continue on the next tick.")

                    let! tick = periodicTimer.WaitForNextTickAsync(stoppingToken)
                    ticked <- tick
            with
            | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
        }
        :> Task
