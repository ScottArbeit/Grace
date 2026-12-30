namespace Grace.Server

open Azure.Messaging.ServiceBus
open Azure.Storage.Blobs.Models
open Grace.Server.Security
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Automation
open Grace.Types.Events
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

    /// Reads one non-empty GUID property from the payload's top-level object.
    let private tryReadGuid (root: JsonElement) (name: string) =
        let mutable property = Unchecked.defaultof<JsonElement>

        if root.ValueKind = JsonValueKind.Object
           && root.TryGetProperty(name, &property)
           && property.ValueKind = JsonValueKind.String then
            match Guid.TryParse(property.GetString()) with
            | true, value when value <> Guid.Empty -> Option.Some value
            | _ -> Option.None
        else
            Option.None

    /// Reads the PromotionSet and terminal Reference named by a promotion-set.applied payload. Returns `None` when the
    /// payload does not name all three ids, so the recheck treats the source as unestablished.
    let internal tryReadPromotionSetAppliedDeliverySource (payloadJson: string) =
        try
            use document = JsonDocument.Parse(payloadJson)
            let tryReadGuid = tryReadGuid document.RootElement

            match tryReadGuid "repositoryId", tryReadGuid "promotionSetId", tryReadGuid "terminalPromotionReferenceId" with
            | Option.Some repositoryId, Option.Some promotionSetId, Option.Some terminalPromotionReferenceId ->
                Option.Some { RepositoryId = repositoryId; PromotionSetId = promotionSetId; TerminalPromotionReferenceId = terminalPromotionReferenceId }
            | _ -> Option.None
        with
        | :? JsonException -> Option.None

    /// Reads the Repository and PromotionSet named by a validation.requested payload. Returns `None` when either is missing.
    let private tryReadValidationRequestedSource (payloadJson: string) =
        try
            use document = JsonDocument.Parse(payloadJson)

            Option.map2
                (fun repositoryId promotionSetId -> repositoryId, promotionSetId)
                (tryReadGuid document.RootElement "repositoryId")
                (tryReadGuid document.RootElement "promotionSetId")
        with
        | :? JsonException -> Option.None

    /// Determines whether a PromotionSet may be named outside its private audience now. A logically deleted PromotionSet
    /// counts as hidden (Issue #638, decision 4).
    let internal promotionSetAllowsPublicProjection (promotionSet: PromotionSet.PromotionSetDto) =
        promotionSet.DeletedAt.IsNone
        && (promotionSet.Visibility = ResourceVisibility.Public
            || promotionSet.Ownership = ResourceOwnership.RepositoryOwned)

    /// Decides from current reads whether a promotion-set.applied source may be published now. The PromotionSet must
    /// exist and not be logically deleted, and the terminal Reference must be live, publicly projectable, in the same
    /// Repository, and linked as that PromotionSet's terminal. A private PromotionSet whose terminal Reference was
    /// revealed still qualifies, because reveal publishes only the terminal Reference.
    let internal promotionSetAppliedSourceAllowsDelivery
        (source: PromotionSetAppliedDeliverySource)
        (promotionSet: PromotionSet.PromotionSetDto option)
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
            ReadPromotionSet: RepositoryId -> PromotionSetId -> CorrelationId -> Task<PromotionSet.PromotionSetDto>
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

    /// Reads, with `reads`, the current source behind a delivery. promotion-set.applied reads the PromotionSet and terminal
    /// Reference and applies `promotionSetAppliedSourceAllowsDelivery`. validation.requested reads only the PromotionSet,
    /// which must be public itself: a revealed terminal Reference doesn't publish a private PromotionSet's validations. Any
    /// other event has no established source. The PromotionSet is read once: a missing one comes back with another id, which
    /// ends the check. Each call reads again, so initial delivery and every retry see current state.
    let internal recheckDeliverySourceWith (reads: CurrentSourceReads) : DeliverySourceRecheck =
        fun eventName payloadJson ->
            task {
                if String.Equals(eventName, ExternalWebhookEventRegistry.ValidationRequestedName, StringComparison.OrdinalIgnoreCase) then
                    match tryReadValidationRequestedSource payloadJson with
                    | Option.None -> return false
                    | Option.Some (repositoryId, promotionSetId) ->
                        let! promotionSet = reads.ReadPromotionSet repositoryId promotionSetId (generateCorrelationId ())

                        return
                            promotionSet.PromotionSetId = promotionSetId
                            && promotionSet.RepositoryId = repositoryId
                            && promotionSetAllowsPublicProjection promotionSet
                elif not (String.Equals(eventName, ExternalWebhookEventRegistry.PromotionSetAppliedName, StringComparison.OrdinalIgnoreCase)) then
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
    let private tryCreatePromotionSetAppliedDispatchEvent (promotionSetEvent: PromotionSet.PromotionSetEvent) =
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
        | PromotionSet.PromotionSetEventType.Applied terminalPromotionReferenceId when allowsPublicDispatch ->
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

    /// One AsyncCallback validation that Grace asks an external system to run for one computation of a PromotionSet's steps.
    type ValidationRequest =
        {
            Scope: WebhookScope
            TargetBranchName: BranchName
            PromotionSetId: PromotionSetId
            StepsComputationAttempt: int
            ValidationSetId: ValidationSetId
            ValidationName: string
            ValidationVersion: string
            SourceEventType: AutomationEventType
            SourceEventTime: Instant
            CorrelationId: CorrelationId
        }

    /// Creates the validation.requested payload and dedupe key. The key leaves out the source event, so two events for the
    /// same attempt ask once. The validation's name and version can contain the separator, so they are escaped.
    let private createValidationRequestedDispatchEvent (request: ValidationRequest) =
        let definition = ExternalWebhookEventRegistry.validationRequested
        let scope = request.Scope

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
                    $"{request.PromotionSetId}"
                    $"{request.ValidationSetId}"
                    $"{request.StepsComputationAttempt}"
                    Uri.EscapeDataString request.ValidationName
                    Uri.EscapeDataString request.ValidationVersion
                |]
            )

        let payload =
            {|
                eventName = definition.Name
                eventVersion = definition.Version
                eventTime = request.SourceEventTime
                correlationId = request.CorrelationId
                ownerId = scope.OwnerId
                organizationId = scope.OrganizationId
                repositoryId = scope.RepositoryId
                targetBranchId = scope.TargetBranchId
                targetBranchName = request.TargetBranchName
                promotionSetId = request.PromotionSetId
                stepsComputationAttempt = request.StepsComputationAttempt
                validationSetId = request.ValidationSetId
                validationName = request.ValidationName
                validationVersion = request.ValidationVersion
                sourceEventType = request.SourceEventType
            |}

        definition, scope, dedupeKey, serialize payload

    /// Returns the Repository of an event that can match a ValidationSet rule, or `None` for any other event.
    let private tryGetValidationRequestRepositoryId graceEvent =
        match graceEvent with
        | GraceEvent.PromotionSetEvent promotionSetEvent -> tryGetGuidFromMetadata (nameof RepositoryId) promotionSetEvent.Metadata
        | GraceEvent.QueueEvent queueEvent ->
            match queueEvent.Event with
            | Queue.PromotionQueueEventType.PromotionSetEnqueued _
            | Queue.PromotionQueueEventType.PromotionSetDequeued _ -> tryGetGuidFromMetadata (nameof RepositoryId) queueEvent.Metadata
            | _ -> Option.None
        | GraceEvent.ReferenceEvent referenceEvent ->
            match referenceEvent.Event with
            | ReferenceEventType.Created (_, _, _, repositoryId, _, _, _, _, ReferenceType.Promotion, _, links, _) when
                links
                |> Seq.exists (function
                    | ReferenceLinkType.PromotionSetTerminal _ -> true
                    | _ -> false)
                ->
                Option.Some repositoryId
            | _ -> Option.None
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

    /// Only waiting work crosses processes. Resolve the destination and signing key again at delivery time.
    type WaitingRetry = { Delivery: WebhookDelivery; Scope: WebhookScope; PayloadJson: string }

    /// The receiver owns the lock and settles the original together with any replacement.
    type LockedRetry =
        {
            Body: byte array
            LockedUntil: unit -> DateTimeOffset
            WaitForRenewal: TimeSpan -> CancellationToken -> Task
            Renew: CancellationToken -> Task
            Settle: (byte array * Instant) option -> CancellationToken -> Task
        }

    /// Only the server derives names under the reserved prefix. The read returns the version used for deletion.
    type RetryBlobs =
        {
            Write: string -> byte array -> CancellationToken -> Task
            Read: string -> CancellationToken -> Task<(byte array * string * DateTimeOffset) option>
            Delete: string -> string -> CancellationToken -> Task
        }

    /// Only the first enqueue uses Schedule. Replacements belong to the locked message.
    type RetryQueue =
        {
            Blobs: RetryBlobs
            Schedule: byte array -> Instant -> CancellationToken -> Task
            Receive: CancellationToken -> Task<LockedRetry option>
        }

    /// Compress the whole message, including JSON escaping and delivery metadata.
    let encodeRetry (retry: WaitingRetry) =
        use output = new IO.MemoryStream()

        do
            use compressor = new IO.Compression.BrotliStream(output, IO.Compression.CompressionLevel.Fastest, true)
            let bytes = Encoding.UTF8.GetBytes(serialize retry)
            compressor.Write(bytes, 0, bytes.Length)

        output.ToArray()

    /// Restore the exact payload string that was signed on the original attempt.
    let decodeRetry (body: byte array) =
        use input = new IO.MemoryStream(body)
        use decoder = new IO.Compression.BrotliStream(input, IO.Compression.CompressionMode.Decompress)
        use reader = new IO.StreamReader(decoder, Encoding.UTF8)
        deserialize<WaitingRetry> (reader.ReadToEnd())

    /// The retry topic carries mutable attempt state. The immutable original stays in Blob storage.
    type RetryReference = { Delivery: WebhookDelivery; Scope: WebhookScope; Length: int; Digest: string; ExpiresAt: Instant }

    let private referenceMarker = Encoding.ASCII.GetBytes("GraceWebhookBlob1:")

    /// A retry message cannot select an account, container, arbitrary path or URL.
    let private blobName (reference: RetryReference) =
        $"webhook-retries/{reference.Scope.RepositoryId:N}/{reference.Delivery.WebhookDeliveryId:N}/{reference.Digest}"

    /// Keep references distinct from the existing compressed inline encoding.
    let internal encodeReference (reference: RetryReference) = Array.append referenceMarker (Encoding.UTF8.GetBytes(serialize reference))

    /// Validate the only non-Guid path component before constructing a Blob client.
    let internal readReference (body: byte array) =
        if body.Length >= referenceMarker.Length
           && body[0 .. referenceMarker.Length - 1] = referenceMarker then
            let reference = deserialize<RetryReference> (Encoding.UTF8.GetString(body, referenceMarker.Length, body.Length - referenceMarker.Length))

            if String.IsNullOrEmpty reference.Digest
               || reference.Digest.Length <> 64
               || not (Seq.forall Char.IsAsciiHexDigitUpper reference.Digest)
               || reference.Length <= 0 then
                invalidOp "Invalid webhook Blob reference."

            Some reference
        else
            None

    /// Replaying the same enqueue derives the same immutable name. Never remove an ambiguously accepted upload.
    let offloadRetry (blobs: RetryBlobs) (body: byte array) token =
        task {
            let retry = decodeRetry body

            let reference =
                {
                    Delivery = retry.Delivery
                    Scope = retry.Scope
                    Length = body.Length
                    Digest = Convert.ToHexString(SHA256.HashData body)
                    ExpiresAt = (getCurrentInstant ()).Plus(Duration.FromDays(7))
                }

            do! blobs.Write (blobName reference) body token
            return encodeReference reference
        }

    /// Resolve only the existing private ZIP container. Never provision it during delivery.
    let private retryBlobs (configuration: IConfiguration) =
        let container =
            lazy
                let key = getConfigKey Grace.Shared.Constants.EnvironmentVariables.ZipFileContainerName
                let name = configuration[key]

                if String.IsNullOrWhiteSpace name then
                    invalidOp "Missing webhook retry Blob container."

                Grace.Actors.Context.blobServiceClient.GetBlobContainerClient(name)

        /// A previous upload may have committed before the sender lost its response.
        let write name (body: byte array) (token: CancellationToken) =
            task {
                let options = BlobUploadOptions(Conditions = BlobRequestConditions(IfNoneMatch = Azure.ETag.All))

                try
                    let! _ =
                        container
                            .Value
                            .GetBlobClient(name)
                            .UploadAsync(BinaryData(body), options, token)

                    ()
                with
                | :? Azure.RequestFailedException as error when
                    error.ErrorCode = "BlobAlreadyExists"
                    || error.ErrorCode = "ConditionNotMet"
                    ->
                    ()
            }
            :> Task

        /// Only a missing object is terminal. The retry processor handles temporary download failures.
        let read name (token: CancellationToken) =
            task {
                try
                    let! response =
                        container
                            .Value
                            .GetBlobClient(name)
                            .DownloadContentAsync(token)

                    let details = response.Value.Details
                    return Some(response.Value.Content.ToArray(), details.ETag.ToString(), details.CreatedOn)
                with
                | :? Azure.RequestFailedException as error when error.ErrorCode = "BlobNotFound" -> return None
            }

        /// Never remove a version other than the one verified for this delivery.
        let delete name (etag: string) (token: CancellationToken) =
            task {
                let conditions = BlobRequestConditions(IfMatch = Azure.ETag(etag))

                let! _ =
                    container
                        .Value
                        .GetBlobClient(name)
                        .DeleteIfExistsAsync(conditions = conditions, cancellationToken = token)

                ()
            }
            :> Task

        { Write = write; Read = read; Delete = delete }

    /// A retry topic has one subscription shared by all servers. Never publish retries to the Grace event stream.
    let internal retryRoute (eventTopic: string) (topic: string) (subscription: string) =
        if String.IsNullOrWhiteSpace topic
           && String.IsNullOrWhiteSpace subscription then
            None
        elif String.IsNullOrWhiteSpace topic
             || String.IsNullOrWhiteSpace subscription
             || topic.Contains('/')
             || subscription.Contains('/')
             || topic
                 .Trim()
                 .Equals(eventTopic, StringComparison.OrdinalIgnoreCase) then
            invalidOp "Webhook retries require a dedicated Service Bus topic and subscription."
        else
            Some(topic.Trim(), subscription.Trim())

    /// Keep transactional replacements on the partition that owns the subscription lock.
    let internal retryTopicMessage (receivedKey: string option) (due: Instant) (body: byte array) =
        let message = ServiceBusMessage(BinaryData(body), ScheduledEnqueueTime = due.ToDateTimeOffset())

        match receivedKey with
        | None -> message.PartitionKey <- Guid.NewGuid().ToString("N")
        | Some key -> message.PartitionKey <- key

        message

    /// Publish only to the dedicated topic and consume its single shared subscription.
    type RetryTopicConnection(configuration: IConfiguration) =
        // Validate when the host constructs its services, before any subscriber can handle an event.
        let eventTopic =
            ApplicationContext.pubSubSettings.AzureServiceBus
            |> Option.map (fun settings -> settings.TopicName)
            |> Option.defaultValue Grace.Shared.Constants.GraceEventStreamTopic

        let route =
            retryRoute
                eventTopic
                configuration[getConfigKey Grace.Shared.Constants.EnvironmentVariables.WebhookRetryTopic]
                configuration[getConfigKey Grace.Shared.Constants.EnvironmentVariables.WebhookRetrySubscription]

        let blobs = retryBlobs configuration

        // The sender publishes to the same topic that owns the subscription.
        let client =
            lazy
                match ApplicationContext.pubSubSettings.AzureServiceBus with
                | Some settings when settings.UseManagedIdentity ->
                    let endpoint =
                        if String.IsNullOrWhiteSpace settings.FullyQualifiedNamespace then
                            Grace.Shared.AzureEnvironment.tryGetServiceBusFullyQualifiedNamespace ()
                            |> Option.defaultWith (fun () -> invalidOp "Missing Service Bus namespace for webhook retries.")
                        else
                            settings.FullyQualifiedNamespace

                    new ServiceBusClient(endpoint, Azure.Identity.DefaultAzureCredential())
                | Some settings -> new ServiceBusClient(settings.ConnectionString)
                | None -> invalidOp "Missing Service Bus settings for webhook retries."

        let sender = lazy (client.Value.CreateSender(fst (Option.get route)))

        let receiver =
            lazy
                let topic, subscription = Option.get route
                client.Value.CreateReceiver(topic, subscription)

        /// Let the SDK account for AMQP headers before sending a scheduled message.
        let schedule receivedKey (body: byte array) (due: Instant) (token: CancellationToken) =
            task {
                let message = retryTopicMessage receivedKey due body
                use! batch = sender.Value.CreateMessageBatchAsync(token)

                if not (batch.TryAddMessage message) then
                    if (readReference body).IsSome then
                        invalidOp "Webhook reference exceeds the Service Bus message limit."

                    let! compact = offloadRetry blobs body token
                    let pointer = retryTopicMessage receivedKey due compact

                    if not (batch.TryAddMessage pointer) then
                        invalidOp "Webhook reference exceeds the Service Bus message limit."

                do! sender.Value.SendMessagesAsync(batch, token)
            }
            :> Task

        /// Take one lock at a time so later messages do not wait under lock during outbound HTTP.
        let receive (token: CancellationToken) =
            task {
                let! message = receiver.Value.ReceiveMessageAsync(TimeSpan.FromSeconds(1.0), token)

                if isNull message then
                    return None
                else
                    /// A rejected subscription completion must roll back the scheduled topic send.
                    let settle replacement (settlementToken: CancellationToken) =
                        task {
                            match replacement with
                            | None -> do! receiver.Value.CompleteMessageAsync(message, settlementToken)
                            | Some (body, due) ->
                                use transaction =
                                    new System.Transactions.TransactionScope(
                                        System.Transactions.TransactionScopeOption.RequiresNew,
                                        TimeSpan.FromSeconds(10.0),
                                        System.Transactions.TransactionScopeAsyncFlowOption.Enabled
                                    )

                                do! schedule (Some message.PartitionKey) body due settlementToken
                                do! receiver.Value.CompleteMessageAsync(message, settlementToken)
                                transaction.Complete()
                        }
                        :> Task

                    return
                        Some
                            {
                                Body = message.Body.ToArray()
                                LockedUntil = fun () -> message.LockedUntil
                                WaitForRenewal = fun delay token -> Task.Delay(delay, token)
                                Renew = fun renewalToken -> receiver.Value.RenewMessageLockAsync(message, renewalToken)
                                Settle = settle
                            }
            }

        /// Unconfigured servers keep their existing local retry loop.
        member _.Retries =
            route
            |> Option.map (fun _ -> { Blobs = blobs; Schedule = schedule None; Receive = receive })

        interface IAsyncDisposable with
            member _.DisposeAsync() = if client.IsValueCreated then client.Value.DisposeAsync() else ValueTask()

    /// Broker messages can contain caller data. Keep only the SDK reason or the exception type.
    let rec internal queueFailureReason (error: exn) =
        match error with
        | :? ServiceBusException as broker -> string broker.Reason
        | cause when not (isNull cause.InnerException) -> queueFailureReason cause.InnerException
        | cause -> cause.GetType().Name

    /// Publication failures must reach the event subscriber so it can retry the event.
    exception RetryScheduleFailed of WebhookDeliveryId * WebhookRuleId * string

    /// Exclude previous error text from the message. Only waiting deliveries need another send.
    let private replacementFor scope payload (delivery: WebhookDelivery) =
        match delivery.NextAttemptAt with
        | Some due when delivery.Status = WebhookDeliveryStatus.RetryScheduled ->
            let retry = { Delivery = { delivery with LastError = None }; Scope = scope; PayloadJson = payload }
            Some(encodeRetry retry, due)
        | _ -> None

    /// Keep the waiting row on this server until the broker accepts it, so replay can resume after the POST.
    let private enqueueWaiting (queue: RetryQueue) scope payload delivery token =
        task {
            try
                match replacementFor scope payload delivery with
                | Some (body, due) ->
                    do! queue.Schedule body due token
                    WebhookStore.forgetLocalDelivery delivery
                | None -> invalidOp "Expected a waiting webhook delivery."
            with
            | error ->
                WebhookStore.upsertDelivery delivery |> ignore
                token.ThrowIfCancellationRequested()
                return raise (RetryScheduleFailed(delivery.WebhookDeliveryId, delivery.WebhookRuleId, queueFailureReason error))
        }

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

    /// Log only server-defined reasons and identifiers. LastError can contain text from the endpoint.
    let private logAbandoned (logger: ILogger) (delivery: WebhookDelivery) (reason: string) =
        logger.LogWarning(
            "Abandoned webhook delivery {WebhookDeliveryId} for rule {WebhookRuleId} after {AttemptCount} attempts. Status {Status}, HTTP {HttpStatus}, reason {Reason}.",
            delivery.WebhookDeliveryId,
            delivery.WebhookRuleId,
            delivery.AttemptCount,
            delivery.Status,
            delivery.LastStatusCode,
            reason
        )

    /// Record a rejected destination without logging any part of its URL.
    let private recordValidationFailure (logger: ILogger) (delivery: WebhookDelivery) failure =
        let rejected =
            { delivery with
                Status = WebhookDeliveryStatus.DeadLettered
                LastAttemptAt = Option.Some(getCurrentInstant ())
                LastError = Option.Some(trimError $"Outbound URL rejected: {failure}")
            }

        logAbandoned logger rejected "Destination rejected"
        WebhookStore.upsertDelivery rejected |> ignore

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
                "Dispatching webhook delivery {WebhookDeliveryId} for rule {WebhookRuleId}, attempt {AttemptCount}.",
                delivery.WebhookDeliveryId,
                delivery.WebhookRuleId,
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

            return updatedDelivery
        }

    /// Delivers one committed event to one enabled rule. The source is rechecked immediately before the delivery is
    /// claimed, so a source hidden or deleted after the event committed leaves no delivery record and sends nothing. A
    /// recheck that cannot run is not a missing source: the delivery is claimed and scheduled for retry without an attempt.
    let private deliverRule
        queue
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
                // Only failed publishes leave a waiting row when this server uses the retry topic.
                match queue, WebhookStore.tryGetDeliveryByRuleAndDedupe rule.WebhookRuleId dedupeKey with
                | Some broker, Some waiting when waiting.Status = WebhookDeliveryStatus.RetryScheduled ->
                    match WebhookStore.tryClaimScheduledRetry waiting.WebhookDeliveryId Instant.MaxValue with
                    | Some claimed ->
                        try
                            let original =
                                WebhookStore.tryGetDeliveryPayload claimed.WebhookDeliveryId
                                |> Option.get

                            do! enqueueWaiting broker rule.Scope original claimed cancellationToken
                        finally
                            WebhookStore.releaseScheduledRetryClaim claimed.WebhookDeliveryId
                    | None -> ()
                | _ -> ()

                return DuplicateDelivery
            else
                WebhookStore.addDeliveryPayload delivery.WebhookDeliveryId payloadJson
                |> ignore

                WebhookStore.addDeliveryRuleSnapshot delivery.WebhookDeliveryId rule
                |> ignore

                /// Retain the original ID and payload when the subscriber must replay an enqueue.
                let publish (updated: WebhookDelivery) =
                    task {
                        match queue with
                        | Some broker when updated.Status = WebhookDeliveryStatus.RetryScheduled ->
                            do! enqueueWaiting broker rule.Scope payloadJson updated cancellationToken
                        | _ -> WebhookStore.upsertDelivery updated |> ignore
                    }

                match sourceDecision with
                | Error _ ->
                    // Unavailable is not missing: schedule the delivery without an attempt, so the retry pass rechecks
                    // the source and sends, stops or keeps waiting by the same rules as any other retry.
                    logger.LogWarning(
                        "Could not check the source of webhook delivery {WebhookDeliveryId} for rule {WebhookRuleId}.",
                        delivery.WebhookDeliveryId,
                        delivery.WebhookRuleId
                    )

                    let waiting =
                        { delivery with
                            Status = WebhookDeliveryStatus.RetryScheduled
                            NextAttemptAt =
                                Option.Some(
                                    getCurrentInstant()
                                        .Plus(Duration.FromSeconds(float (retryDelaySeconds 1 rule.RetryPolicy)))
                                )
                            LastError = Option.Some(trimError "The delivery source could not be checked; the delivery is scheduled for retry.")
                        }

                    do! publish waiting
                    return SourceCheckDeferred
                | Ok _ ->
                    match validateDeliveryUrl hostEnvironment configuration rule with
                    | Error failure ->
                        recordValidationFailure logger delivery failure
                        return AttemptFailed
                    | Ok validatedUrl ->
                        let! currentDelivery = sendDeliveryAttempt logger transport rule validatedUrl payloadJson delivery cancellationToken

                        do! publish currentDelivery

                        match currentDelivery.Status with
                        | WebhookDeliveryStatus.Succeeded -> return AttemptSucceeded
                        | WebhookDeliveryStatus.RetryScheduled -> return AttemptFailed
                        | _ ->
                            let reason =
                                if currentDelivery.Status = WebhookDeliveryStatus.Failed then
                                    "Permanent failure"
                                else
                                    "Attempts exhausted"

                            logAbandoned logger currentDelivery reason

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

    /// Check the rule and source for each attempt. A failed read leaves the attempt count unchanged.
    let private retryOne
        (readRules: RepositoryId -> CorrelationId -> Task<WebhookRule array>)
        (logger: ILogger)
        configuration
        hostEnvironment
        transport
        (recheckSource: DeliverySourceRecheck)
        (dueAt: Instant)
        (retry: WaitingRetry)
        (token: CancellationToken)
        =
        task {
            let delivery = retry.Delivery

            /// Stop without saving an outbound error or a destination in the queue.
            let stop reason = { delivery with Status = WebhookDeliveryStatus.DeadLettered; NextAttemptAt = None; LastError = Some reason }

            /// Move unavailable work behind the rest of the current batch.
            let defer (seconds: int) (reason: string) =
                let delayed =
                    (getCurrentInstant ())
                        .Plus(Duration.FromSeconds(float seconds))

                let next = if delayed > dueAt then delayed else dueAt.Plus(Duration.Epsilon)
                logger.LogWarning("Deferring webhook delivery {WebhookDeliveryId} until {NextAttemptAt}. {Reason}", delivery.WebhookDeliveryId, next, reason)
                { delivery with NextAttemptAt = Some next; LastError = Some reason }

            let! current =
                task {
                    try
                        let! rules = readRules retry.Scope.RepositoryId (generateCorrelationId ())
                        return Ok(Array.tryFind (fun (rule: WebhookRule) -> rule.WebhookRuleId = delivery.WebhookRuleId) rules)
                    with
                    | _ -> return Error()
                }

            token.ThrowIfCancellationRequested()

            match current with
            | Error _ -> return defer WebhookRetryPolicy.Default.InitialDelaySeconds "The webhook rules could not be read."
            | Ok None -> return stop "The webhook rule no longer exists."
            | Ok (Some rule) when
                rule.Status <> WebhookRuleStatus.Enabled
                || rule.Scope <> retry.Scope
                || rule.EventName <> delivery.EventName
                || rule.EventVersion <> delivery.EventVersion
                || delivery.AttemptCount
                   >= rule.RetryPolicy.MaxAttempts
                ->
                return stop "The current webhook rule no longer allows this attempt."
            | Ok (Some rule) ->
                let! visible =
                    task {
                        try
                            let! allowed = recheckSource delivery.EventName retry.PayloadJson
                            return Some allowed
                        with
                        | _ -> return None
                    }

                token.ThrowIfCancellationRequested()

                match visible with
                | None ->
                    let delay = retryDelaySeconds (max 1 delivery.AttemptCount) rule.RetryPolicy
                    return defer delay "The delivery source could not be checked; the delivery is scheduled for retry."
                | Some false -> return stop "Retry stopped because the delivery source is no longer available."
                | Some true ->
                    match validateDeliveryUrl hostEnvironment configuration rule with
                    | Error failure -> return stop (trimError $"Outbound URL rejected: {failure}")
                    | Ok url -> return! sendDeliveryAttempt logger transport rule url retry.PayloadJson delivery token
        }

    /// Report terminal failures without persisting a completed message.
    let private countRetry (logger: ILogger) (result: ScheduledRetryResult) (before: WebhookDelivery) (after: WebhookDelivery) =
        let processed = result.ProcessedCount + 1

        match after.Status with
        | WebhookDeliveryStatus.Succeeded -> { result with ProcessedCount = processed; DeliveredCount = result.DeliveredCount + 1 }
        | WebhookDeliveryStatus.RetryScheduled when before.AttemptCount = after.AttemptCount -> { result with SkippedCount = result.SkippedCount + 1 }
        | WebhookDeliveryStatus.RetryScheduled -> { result with ProcessedCount = processed; RescheduledCount = result.RescheduledCount + 1 }
        | _ ->
            let reason =
                if before.AttemptCount = after.AttemptCount then
                    match after.LastError with
                    | Some "The webhook rule no longer exists." -> "Missing rule"
                    | Some "The current webhook rule no longer allows this attempt." -> "Rule no longer permits retry"
                    | Some "Retry stopped because the delivery source is no longer available." -> "Source unavailable"
                    | Some "Missing retry scope or payload." -> "Missing retry data"
                    | Some "Missing webhook payload" -> "Missing webhook payload"
                    | Some "Webhook payload integrity failure" -> "Webhook payload integrity failure"
                    | Some "Webhook payload identity mismatch" -> "Webhook payload identity mismatch"
                    | Some "Webhook payload expired" -> "Webhook payload expired"
                    | _ -> "Destination rejected"
                elif after.Status = WebhookDeliveryStatus.Failed then
                    "Permanent failure"
                else
                    "Attempts exhausted"

            logAbandoned logger after reason
            { result with ProcessedCount = processed; FailedCount = result.FailedCount + 1 }

    /// Verify immutable fields against the original. Only attempt state changes between queue messages.
    let private matchesReference (reference: RetryReference) (original: WaitingRetry) =
        let before = original.Delivery
        let current = reference.Delivery

        original.Scope = reference.Scope
        && before.WebhookDeliveryId = current.WebhookDeliveryId
        && before.WebhookRuleId = current.WebhookRuleId
        && before.EventName = current.EventName
        && before.EventVersion = current.EventVersion
        && before.DedupeKey = current.DedupeKey
        && before.CreatedAt = current.CreatedAt
        && before.AttemptCount <= current.AttemptCount
        && current.Status = WebhookDeliveryStatus.RetryScheduled

    /// Distinguish a temporary storage outage from a missing or invalid payload.
    let rec private transientDownloadFailure (error: exn) =
        match error with
        | :? Azure.RequestFailedException as failure ->
            failure.Status = 0
            || failure.Status = 408
            || failure.Status = 429
            || failure.Status >= 500
        | :? TimeoutException
        | :? OperationCanceledException
        | :? HttpRequestException
        | :? IO.IOException -> true
        | :? AggregateException as failures ->
            failures.InnerExceptions
            |> Seq.forall transientDownloadFailure
        | _ -> false

    /// Only an unavailable payload can be retried. A rejected payload must never be sent.
    type private PayloadFailure =
        | PayloadUnavailable
        | PayloadRejected of string

    /// Keep the broker delivery count separate from storage availability. Never delete unverified content.
    let private resolveRetry (blobs: RetryBlobs) body reference (token: CancellationToken) =
        task {
            match reference with
            | None -> return decodeRetry body, None, None
            | Some pointer ->
                let path = blobName pointer
                let empty = { Delivery = pointer.Delivery; Scope = pointer.Scope; PayloadJson = "" }

                let! stored =
                    task {
                        if pointer.ExpiresAt <= getCurrentInstant () then
                            return Error(PayloadRejected "Webhook payload expired")
                        else
                            try
                                let! content = blobs.Read path token
                                return Ok content
                            with
                            | error when transientDownloadFailure error ->
                                token.ThrowIfCancellationRequested()
                                return Error PayloadUnavailable
                    }

                token.ThrowIfCancellationRequested()

                match stored with
                | Error reason -> return empty, None, Some reason
                | Ok None -> return empty, None, Some(PayloadRejected "Missing webhook payload")
                | Ok (Some (content, etag, created)) ->
                    if content.Length <> pointer.Length
                       || Convert.ToHexString(SHA256.HashData content)
                          <> pointer.Digest then
                        return empty, None, Some(PayloadRejected "Webhook payload integrity failure")
                    else
                        let original = decodeRetry content

                        if not (matchesReference pointer original) then
                            return empty, None, Some(PayloadRejected "Webhook payload identity mismatch")
                        elif created.AddDays(7.0) <= DateTimeOffset.UtcNow
                             || pointer.ExpiresAt <= getCurrentInstant () then
                            return empty, Some(path, etag), Some(PayloadRejected "Webhook payload expired")
                        else
                            return { original with Delivery = pointer.Delivery }, Some(path, etag), None
        }

    /// Renew near expiry while reads and HTTP are in flight. Never start settlement after a failed renewal.
    let private underLock (message: LockedRetry) (token: CancellationToken) (attempt: CancellationToken -> Task<'T>) =
        task {
            use work = CancellationTokenSource.CreateLinkedTokenSource(token)
            use timer = new CancellationTokenSource()

            /// The SDK updates LockedUntil after each successful renewal.
            let remaining () = message.LockedUntil() - DateTimeOffset.UtcNow
            let margin = TimeSpan.FromSeconds(5.0)

            if remaining () <= margin then do! message.Renew token

            let running = attempt work.Token

            try
                while not running.IsCompleted do
                    let lifetime = remaining ()
                    if lifetime <= TimeSpan.Zero then invalidOp "Webhook retry lock expired."
                    let delay = max (lifetime / 2.0) (lifetime - margin)
                    let! _ = Task.WhenAny(running :> Task, message.WaitForRenewal delay timer.Token)

                    if not running.IsCompleted then do! message.Renew work.Token

                timer.Cancel()
                return! running
            with
            | ex ->
                timer.Cancel()
                work.Cancel()
                // Observe a canceled POST before releasing the receiver to the next pass.
                try
                    let! _ = running
                    ()
                with
                | _ -> ()

                return raise ex
        }

    /// Use the hosted poll interval when a rule asks for an immediate retry.
    let internal retryPollInterval (configuration: IConfiguration) =
        let seconds = max 1 (configuration.GetValue<int>("grace:webhooks:retryProcessor:pollIntervalSeconds", 30))
        TimeSpan.FromSeconds(float seconds)

    /// Once HTTP returns, finish settlement independently of host shutdown. Only replacements require a transaction.
    let drainQueueOnceAsync
        (queue: RetryQueue)
        readRules
        (logger: ILogger)
        configuration
        hostEnvironment
        transport
        recheckSource
        maxDeliveries
        (token: CancellationToken)
        =
        task {
            let mutable result = ScheduledRetryResult.Empty
            let mutable remaining = maxDeliveries
            let attempted = HashSet<WebhookDeliveryId>()
            let interval = Duration.FromTimeSpan(retryPollInterval configuration)
            let nextPass = (getCurrentInstant ()).Plus(interval)

            while remaining > 0 && not token.IsCancellationRequested do
                token.ThrowIfCancellationRequested()
                let! message = queue.Receive token

                match message with
                | None -> remaining <- 0
                | Some locked ->
                    token.ThrowIfCancellationRequested()
                    let reference = readReference locked.Body

                    /// Include the Blob download in the renewed lock interval.
                    let processLocked workToken =
                        task {
                            let! retry, cleanup, failure = resolveRetry queue.Blobs locked.Body reference workToken

                            match failure with
                            | Some PayloadUnavailable ->
                                let due =
                                    (getCurrentInstant ())
                                        .Plus(Duration.FromSeconds(float WebhookRetryPolicy.Default.InitialDelaySeconds))

                                let waiting = { retry.Delivery with NextAttemptAt = Some due }

                                logger.LogWarning(
                                    "Deferring webhook delivery {WebhookDeliveryId} for rule {WebhookRuleId} because Blob storage is unavailable.",
                                    waiting.WebhookDeliveryId,
                                    waiting.WebhookRuleId
                                )

                                return retry, waiting, None, true
                            | Some (PayloadRejected reason) ->
                                let stopped = { retry.Delivery with Status = WebhookDeliveryStatus.DeadLettered; NextAttemptAt = None; LastError = Some reason }
                                return retry, stopped, cleanup, true
                            | None when attempted.Add retry.Delivery.WebhookDeliveryId ->
                                let! outcome =
                                    retryOne readRules logger configuration hostEnvironment transport recheckSource (getCurrentInstant ()) retry workToken

                                return retry, outcome, cleanup, true
                            | None -> return retry, retry.Delivery, cleanup, false
                        }

                    let! retry, outcome, cleanup, first = underLock locked token processLocked

                    let now = getCurrentInstant ()

                    let updated =
                        match outcome.NextAttemptAt with
                        | Some due when due <= now || not first ->
                            let later = if nextPass > now then nextPass else now.Plus(interval)
                            { outcome with NextAttemptAt = Some(max due later) }
                        | _ -> outcome

                    // Never move a replacement past the original upload deadline, even during a prolonged outage.
                    let updated =
                        match reference, updated.NextAttemptAt with
                        | Some pointer, Some due -> { updated with NextAttemptAt = Some(min due pointer.ExpiresAt) }
                        | _ -> updated

                    let replacement =
                        match reference, updated.NextAttemptAt with
                        | Some pointer, Some due when updated.Status = WebhookDeliveryStatus.RetryScheduled ->
                            Some(encodeReference { pointer with Delivery = { updated with LastError = None } }, due)
                        | Some _, _ -> None
                        | None, _ -> replacementFor retry.Scope retry.PayloadJson updated

                    use settlement = new CancellationTokenSource(TimeSpan.FromSeconds(10.0))
                    do! locked.Settle replacement settlement.Token
                    result <- countRetry logger result retry.Delivery updated

                    // An ambiguous settlement must leave the Blob readable for broker redelivery.
                    match replacement, cleanup with
                    | None, Some (path, etag) ->
                        try
                            use deletion = new CancellationTokenSource(TimeSpan.FromSeconds(10.0))
                            do! queue.Blobs.Delete path etag deletion.Token
                        with
                        | error ->
                            logger.LogWarning(
                                "Webhook payload cleanup deferred to lifecycle for delivery {WebhookDeliveryId} ({Reason}).",
                                updated.WebhookDeliveryId,
                                queueFailureReason error
                            )
                    | _ -> ()

                    remaining <- remaining - 1

            return result
        }

    /// Attempts up to `maxDeliveries` due scheduled retries, oldest first. Each retry rechecks its source first: a
    /// hidden, deleted or unestablished source dead-letters the delivery without an outbound attempt. A recheck that
    /// cannot run defers the retry past `dueAt` by its existing retry delay, without consuming an attempt or sending,
    /// so unavailable sources cannot hold every pass's batch and later due retries still proceed. Cancellation, including
    /// a recheck that fails after cancellation arrived, propagates without changing the retry.
    let processScheduledRetriesAsync
        readRules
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
                        | Some original, Some payloadJson ->
                            let retry = { Delivery = delivery; Scope = original.Scope; PayloadJson = payloadJson }
                            let! updated = retryOne readRules logger configuration hostEnvironment transport recheckSource dueAt retry cancellationToken
                            WebhookStore.upsertDelivery updated |> ignore
                            result <- countRetry logger result delivery updated
                        | _ ->
                            let stopped =
                                { delivery with
                                    Status = WebhookDeliveryStatus.DeadLettered
                                    NextAttemptAt = None
                                    LastError = Some "Missing retry scope or payload."
                                }

                            WebhookStore.upsertDelivery stopped |> ignore
                            result <- countRetry logger result delivery stopped
                    finally
                        WebhookStore.releaseScheduledRetryClaim delivery.WebhookDeliveryId

                index <- index + 1

            return result
        }

    /// Reads the saved webhook rules of the Repository an event belongs to. An event that can't send a webhook, either for
    /// itself or for a validation it requests, reads nothing.
    /// A failed read raises, so the event is retried instead of being treated as having no rules.
    let readRulesForEvent
        (readRules: RepositoryId -> CorrelationId -> Task<WebhookRule array>)
        currentSourceAllowsProjection
        (correlationId: CorrelationId)
        (graceEvent: GraceEvent)
        =
        task {
            match tryCreateDispatchEvent currentSourceAllowsProjection graceEvent with
            | Option.Some (_, scope, _, _) -> return! readRules scope.RepositoryId correlationId
            | Option.None ->
                match tryGetValidationRequestRepositoryId graceEvent with
                | Option.Some repositoryId when currentSourceAllowsProjection = Option.Some true -> return! readRules repositoryId correlationId
                | _ -> return Array.empty
        }

    /// Delivers the external event that `createEvent` returns, if any, to every enabled rule in `savedRules` that matches it.
    /// `recheckSource` runs for each rule just before its initial delivery.
    let private dispatchToRules
        queue
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        (savedRules: WebhookRule array)
        (createEvent: unit -> (ExternalWebhookEventDefinition * WebhookScope * ExternalWebhookDedupeKey * string) option)
        (cancellationToken: CancellationToken)
        =
        task {
            try
                match createEvent () with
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
                                queue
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
            | RetryScheduleFailed _ as failure -> return raise failure
            | ex ->
                logger.LogError("Webhook dispatch failed after source event commit ({ErrorType}).", ex.GetType().Name)
                return DispatchResult.Empty
        }

    /// Dispatches a committed event to every enabled rule in `savedRules` that matches it. The event-level current-source
    /// read gates the whole dispatch, and `recheckSource` runs again for each rule just before its initial delivery.
    let dispatchCommittedEventAsyncWithCurrentVisibility
        queue
        logger
        configuration
        hostEnvironment
        transport
        recheckSource
        currentSourceAllowsProjection
        savedRules
        (graceEvent: GraceEvent)
        cancellationToken
        =
        dispatchToRules
            queue
            logger
            configuration
            hostEnvironment
            transport
            recheckSource
            savedRules
            (fun () -> tryCreateDispatchEvent currentSourceAllowsProjection graceEvent)
            cancellationToken

    /// Dispatches one validation.requested webhook to every enabled rule in `savedRules` that matches it. A repeated request
    /// for the same attempt is a duplicate on this server.
    let dispatchValidationRequestAsync
        queue
        logger
        configuration
        hostEnvironment
        transport
        recheckSource
        savedRules
        (request: ValidationRequest)
        cancellationToken
        =
        dispatchToRules
            queue
            logger
            configuration
            hostEnvironment
            transport
            recheckSource
            savedRules
            (fun () -> Option.Some(createValidationRequestedDispatchEvent request))
            cancellationToken

    /// Runs one pass over scheduled retries that are due now, rechecking each delivery's source first.
    let drainScheduledRetriesOnceAsync
        readRules
        (logger: ILogger)
        (configuration: IConfiguration)
        (hostEnvironment: IHostEnvironment)
        (transport: IOutboundWebhookTransport)
        (recheckSource: DeliverySourceRecheck)
        maxDeliveries
        (cancellationToken: CancellationToken)
        =
        processScheduledRetriesAsync
            readRules
            logger
            configuration
            hostEnvironment
            transport
            recheckSource
            (getCurrentInstant ())
            maxDeliveries
            cancellationToken

/// Represents webhook retry hosted service used by Grace Server APIs and background services.
type WebhookRetryHostedService
    (
        logger: ILogger<WebhookRetryHostedService>,
        configuration: IConfiguration,
        hostEnvironment: IHostEnvironment,
        transport: WebhookDispatch.IOutboundWebhookTransport,
        connection: WebhookDispatch.RetryTopicConnection
    ) =
    inherit BackgroundService()

    let initialDelaySeconds = max 0 (configuration.GetValue<int>("grace:webhooks:retryProcessor:initialDelaySeconds", 5))

    let maxDeliveriesPerTick =
        max 1 (configuration.GetValue<int>("grace:webhooks:retryProcessor:maxDeliveriesPerTick", WebhookDispatch.DefaultMaxRetryDeliveriesPerTick))

    let pollInterval = WebhookDispatch.retryPollInterval configuration
    let initialDelay = TimeSpan.FromSeconds(float initialDelaySeconds)

    /// Internal entry point used by tests to execute one webhook dispatch pass with supplied dependencies.
    member internal _.DrainOnceAsync(cancellationToken: CancellationToken) =
        let drain =
            match connection.Retries with
            | Some queue -> WebhookDispatch.drainQueueOnceAsync queue
            | None -> WebhookDispatch.drainScheduledRetriesOnceAsync

        drain
            WebhookCommon.readSavedRules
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
                    | ex -> logger.LogError("Webhook retry pass failed ({Reason}). Processing resumes next tick.", WebhookDispatch.queueFailureReason ex)

                    let! tick = periodicTimer.WaitForNextTickAsync(stoppingToken)
                    ticked <- tick
            with
            | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
        }
        :> Task
