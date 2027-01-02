namespace Grace.Server

open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters.Webhook
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Webhooks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open NodaTime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading.Tasks

/// Decision 1668R1A. Deployment must supply a dedicated Base64-encoded 32-byte encryption key from Key Vault
/// through managed identity at startup or configuration refresh. Development uses a separate user secret.
/// IConfiguration holds the local snapshot. No delivery calls Key Vault. Only the per-rule signing secret
/// goes to the receiver. The Repository document contains ciphertext and the independent public version.
module internal WebhookSecrets =
    open System.Security.Cryptography
    open System.Text

    /// Bind each encrypted value to its Repository, rule and public version.
    let private binding (rule: WebhookRule) =
        Encoding.UTF8.GetBytes($"Grace.Webhook/{rule.Scope.RepositoryId:N}/{rule.WebhookRuleId:N}/{rule.SigningSecretVersion}")

    /// Never pass configuration or cryptographic errors to the caller or a delivery record.
    let private withKey (configuration: IConfiguration) action =
        try
            let key = Convert.FromBase64String(configuration["Grace:Webhooks:EncryptionKey"])

            try
                if key.Length <> 32 then
                    None
                else
                    use aes = new AesGcm(key, 16)
                    Some(action aes)
            finally
                CryptographicOperations.ZeroMemory(key)
        with _ ->
            None

    /// Encrypt the exact UTF-8 text the receiver will use as its HMAC key.
    let issue configuration (rule: WebhookRule) =
        withKey configuration (fun aes ->
            let versioned = { rule with SigningSecretVersion = Guid.NewGuid().ToString("N") }
            let secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            let plain = Encoding.UTF8.GetBytes secret

            try
                let nonce = RandomNumberGenerator.GetBytes(12)
                let tag = Array.zeroCreate<byte> 16
                let cipher = Array.zeroCreate<byte> plain.Length
                aes.Encrypt(nonce, plain, cipher, tag, binding versioned)
                versioned, secret, Convert.ToBase64String(Array.concat [ nonce; tag; cipher ])
            finally
                CryptographicOperations.ZeroMemory(plain))

    /// Compute the signature locally and return only the digest to dispatch.
    let sign (key: byte array) (material: byte array) = Convert.ToHexStringLower(HMACSHA256.HashData(key, material))

    /// A stale version, missing key or invalid ciphertext prevents sending.
    let signWith (readEncrypted: WebhookRule -> Task<string option>) configuration (rule: WebhookRule) material =
        task {
            try
                let! encrypted = readEncrypted rule

                return
                    encrypted
                    |> Option.bind (fun value ->
                        withKey configuration (fun aes ->
                            let bytes = Convert.FromBase64String(value)

                            if bytes.Length <> 72 then
                                invalidOp "Invalid encrypted webhook secret."

                            let plain = Array.zeroCreate<byte> 44

                            try
                                aes.Decrypt(bytes[0..11], bytes[28..], bytes[12..27], plain, binding rule)
                                sign plain material
                            finally
                                CryptographicOperations.ZeroMemory(plain)))
            with _ ->
                return None
        }

    /// Retrieve ciphertext only for the version selected for this attempt.
    let signAsync configuration rule material =
        let readEncrypted (current: WebhookRule) =
            let correlationId = generateCorrelationId ()
            let actor = WebhookRules.CreateActorProxy current.Scope.RepositoryId correlationId
            actor.GetEncryptedSecret current.WebhookRuleId current.SigningSecretVersion correlationId

        signWith readEncrypted configuration rule material

/// Selects saved webhook rules, and holds this server's webhook deliveries in memory.
module WebhookStore =

    /// Represents webhook rule dto used by Grace Server APIs and background services.
    type WebhookRuleDto = Grace.Types.Webhooks.WebhookRule
    /// Represents webhook delivery dto used by Grace Server APIs and background services.
    type WebhookDeliveryDto = Grace.Types.Webhooks.WebhookDelivery

    let private deliveries = ConcurrentDictionary<WebhookDeliveryId, WebhookDeliveryDto>()
    let private claimedScheduledRetries = ConcurrentDictionary<WebhookDeliveryId, byte>()
    let private deliveryDedupeIndex = ConcurrentDictionary<string, WebhookDeliveryId>()
    let private deliveryPayloads = ConcurrentDictionary<WebhookDeliveryId, string>()
    let private deliveryRuleSnapshots = ConcurrentDictionary<WebhookDeliveryId, WebhookRuleDto>()

    /// Coordinates delivery dedupe key processing for Grace Server.
    let private deliveryDedupeKey webhookRuleId dedupeKey = $"{webhookRuleId:N}:{dedupeKey}"

    /// Computes scope matches data used by Grace Server.
    let private scopeMatches (expected: WebhookScope) (actual: WebhookScope) =
        actual.OwnerId = expected.OwnerId
        && actual.OrganizationId = expected.OrganizationId
        && actual.RepositoryId = expected.RepositoryId
        && actual.TargetBranchId = expected.TargetBranchId

    /// Coordinates clear for tests processing for Grace Server.
    let clearForTests () =
        deliveries.Clear()
        claimedScheduledRetries.Clear()
        deliveryDedupeIndex.Clear()
        deliveryPayloads.Clear()
        deliveryRuleSnapshots.Clear()

    /// Selects the saved rules with exactly this scope.
    let listRules scope includeDeleted (rules: WebhookRuleDto array) =
        rules
        |> Seq.filter (fun rule ->
            scopeMatches scope rule.Scope
            && (includeDeleted || rule.Status <> WebhookRuleStatus.Deleted))
        |> Seq.toArray
        :> IReadOnlyList<WebhookRuleDto>

    /// Coordinates add delivery processing for Grace Server.
    let addDelivery (delivery: WebhookDeliveryDto) =
        deliveries[delivery.WebhookDeliveryId] <- delivery
        deliveryDedupeIndex[deliveryDedupeKey delivery.WebhookRuleId delivery.DedupeKey] <- delivery.WebhookDeliveryId
        delivery

    /// Attempts to claim delivery by rule and dedupe and returns an option or result instead of throwing.
    let tryClaimDeliveryByRuleAndDedupe (delivery: WebhookDeliveryDto) =
        if deliveryDedupeIndex.TryAdd(deliveryDedupeKey delivery.WebhookRuleId delivery.DedupeKey, delivery.WebhookDeliveryId) then
            deliveries[delivery.WebhookDeliveryId] <- delivery
            true
        else
            false

    /// A different server can finish queued work. Do not leave a stale waiting row on the sender.
    let forgetLocalDelivery (delivery: WebhookDeliveryDto) =
        deliveries.TryRemove(delivery.WebhookDeliveryId) |> ignore

        deliveryPayloads.TryRemove(delivery.WebhookDeliveryId) |> ignore

        deliveryRuleSnapshots.TryRemove(delivery.WebhookDeliveryId) |> ignore

    /// Coordinates add delivery payload processing for Grace Server.
    let addDeliveryPayload webhookDeliveryId payloadJson =
        deliveryPayloads[webhookDeliveryId] <- payloadJson
        payloadJson

    /// Gets try get delivery payload data needed by the server flow.
    let tryGetDeliveryPayload webhookDeliveryId =
        match deliveryPayloads.TryGetValue webhookDeliveryId with
        | true, payloadJson -> Some payloadJson
        | _ -> None

    /// Coordinates add delivery rule snapshot processing for Grace Server.
    let addDeliveryRuleSnapshot webhookDeliveryId (rule: WebhookRuleDto) =
        deliveryRuleSnapshots[webhookDeliveryId] <- rule
        rule

    /// Gets try get delivery rule snapshot data needed by the server flow.
    let tryGetDeliveryRuleSnapshot webhookDeliveryId =
        match deliveryRuleSnapshots.TryGetValue webhookDeliveryId with
        | true, rule -> Some rule
        | _ -> None

    /// Coordinates upsert delivery processing for Grace Server.
    let upsertDelivery (delivery: WebhookDeliveryDto) =
        deliveries[delivery.WebhookDeliveryId] <- delivery
        delivery

    /// Gets try get delivery data needed by the server flow.
    let tryGetDelivery webhookDeliveryId =
        match deliveries.TryGetValue webhookDeliveryId with
        | true, delivery -> Some delivery
        | _ -> None

    /// Gets try get delivery by rule and dedupe data needed by the server flow.
    let tryGetDeliveryByRuleAndDedupe webhookRuleId dedupeKey =
        match deliveryDedupeIndex.TryGetValue(deliveryDedupeKey webhookRuleId dedupeKey) with
        | true, webhookDeliveryId -> tryGetDelivery webhookDeliveryId
        | _ ->
            deliveries.Values
            |> Seq.tryFind (fun delivery -> delivery.WebhookRuleId = webhookRuleId && delivery.DedupeKey = dedupeKey)

    /// Selects the saved rules that are enabled for an event.
    let listEnabledRulesForEvent (scope: WebhookScope) eventName eventVersion (rules: WebhookRuleDto array) =
        rules
        |> Seq.filter (fun rule ->
            rule.Status = WebhookRuleStatus.Enabled
            && rule.EventName = eventName
            && rule.EventVersion = eventVersion
            && rule.Scope.OwnerId = scope.OwnerId
            && rule.Scope.OrganizationId = scope.OrganizationId
            && rule.Scope.RepositoryId = scope.RepositoryId
            && (rule.Scope.TargetBranchId.IsNone
                || rule.Scope.TargetBranchId = scope.TargetBranchId))
        |> Seq.toArray
        :> IReadOnlyList<WebhookRuleDto>

    /// Lists this server's deliveries for a scope. A rule's scope never changes, so the rule copy kept with each delivery
    /// gives the same answer as the saved rule.
    let listDeliveries scope webhookRuleId includeTerminal =
        deliveries.Values
        |> Seq.filter (fun delivery ->
            match tryGetDeliveryRuleSnapshot delivery.WebhookDeliveryId with
            | Some rule ->
                scopeMatches scope rule.Scope
                && (webhookRuleId = WebhookRuleId.Empty || delivery.WebhookRuleId = webhookRuleId)
                && (includeTerminal
                    || delivery.Status = WebhookDeliveryStatus.Pending
                    || delivery.Status = WebhookDeliveryStatus.RetryScheduled)
            | None -> false)
        |> Seq.toArray
        :> IReadOnlyList<WebhookDeliveryDto>

    /// Lists list scheduled retries data for the server response.
    let listScheduledRetries dueAt maxCount =
        deliveries.Values
        |> Seq.filter (fun delivery ->
            delivery.Status = WebhookDeliveryStatus.RetryScheduled
            && match delivery.NextAttemptAt with
               | Some nextAttemptAt -> nextAttemptAt <= dueAt
               | None -> false)
        |> Seq.sortBy (fun delivery -> delivery.NextAttemptAt)
        |> Seq.truncate maxCount
        |> Seq.toArray
        :> IReadOnlyList<WebhookDeliveryDto>

    /// Releases an in-flight scheduled-retry claim so a later drain can process the delivery if needed.
    let releaseScheduledRetryClaim (webhookDeliveryId: WebhookDeliveryId) = claimedScheduledRetries.TryRemove(webhookDeliveryId) |> ignore

    /// Atomically claims an in-flight lease for a due scheduled retry without mutating stored delivery state,
    /// re-reading authoritative store state after acquiring the lease so concurrent drains cannot dispatch twice
    /// and cancellation leaves the stored delivery untouched.
    let tryClaimScheduledRetry (webhookDeliveryId: WebhookDeliveryId) (dueAt: Instant) =
        if not (claimedScheduledRetries.TryAdd(webhookDeliveryId, 0uy)) then
            None
        else
            match deliveries.TryGetValue webhookDeliveryId with
            | true, current when
                current.Status = WebhookDeliveryStatus.RetryScheduled
                && match current.NextAttemptAt with
                   | Some nextAttemptAt -> nextAttemptAt <= dueAt
                   | None -> false
                ->
                Some current
            | _ ->
                releaseScheduledRetryClaim webhookDeliveryId
                None

/// Contains Grace Server webhook common behavior and supporting helpers.
module WebhookCommon =

    /// Parses try parse guid input into the server model.
    let tryParseGuid value =
        let mutable parsed = Guid.Empty

        if
            String.IsNullOrWhiteSpace value |> not
            && Guid.TryParse(value, &parsed)
            && parsed <> Guid.Empty
        then
            Some parsed
        else
            None

    /// Computes scope from rule parameters data used by Grace Server.
    let scopeFromRuleParameters (parameters: WebhookRuleParameters) =
        let ownerId = tryParseGuid parameters.OwnerId |> Option.defaultValue OwnerId.Empty

        let organizationId =
            tryParseGuid parameters.OrganizationId
            |> Option.defaultValue OrganizationId.Empty

        let repositoryId = tryParseGuid parameters.RepositoryId |> Option.defaultValue RepositoryId.Empty

        let targetBranchId = tryParseGuid parameters.TargetBranchId

        { WebhookScope.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; TargetBranchId = targetBranchId }

    /// Computes scope from delivery parameters data used by Grace Server.
    let scopeFromDeliveryParameters (parameters: WebhookDeliveryParameters) =
        let ownerId = tryParseGuid parameters.OwnerId |> Option.defaultValue OwnerId.Empty

        let organizationId =
            tryParseGuid parameters.OrganizationId
            |> Option.defaultValue OrganizationId.Empty

        let repositoryId = tryParseGuid parameters.RepositoryId |> Option.defaultValue RepositoryId.Empty

        let targetBranchId = tryParseGuid parameters.TargetBranchId

        { WebhookScope.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; TargetBranchId = targetBranchId }

    /// Computes resource from webhook scope data used by Grace Server.
    let resourceFromWebhookScope (scope: WebhookScope) =
        match scope.TargetBranchId with
        | Some branchId -> Resource.Branch(scope.OwnerId, scope.OrganizationId, scope.RepositoryId, branchId)
        | None -> Resource.Repository(scope.OwnerId, scope.OrganizationId, scope.RepositoryId)

    /// Computes scope equals data used by Grace Server.
    let scopeEquals (left: WebhookScope) (right: WebhookScope) =
        left.OwnerId = right.OwnerId
        && left.OrganizationId = right.OrganizationId
        && left.RepositoryId = right.RepositoryId
        && left.TargetBranchId = right.TargetBranchId

    /// Implements current user id for the server request pipeline.
    let currentUserId (context: HttpContext) =
        PrincipalMapper.tryGetUserId context.User
        |> Option.defaultValue "unknown"
        |> UserId

    /// Computes error data used by Grace Server.
    let error context message = GraceError.Create message (Services.getCorrelationId context)

    /// Reads every saved webhook rule of a Repository. Raises when the read fails, so a caller can't mistake that for a
    /// Repository with no rules.
    let readSavedRules (repositoryId: RepositoryId) (correlationId: CorrelationId) =
        (WebhookRules.CreateActorProxy repositoryId correlationId).GetAll correlationId

/// Contains Grace Server webhook rule behavior and supporting helpers.
module WebhookRule =

    open WebhookCommon

    /// Validates validate url inputs before server processing continues.
    let private validateUrl (context: HttpContext) (parameters: CreateWebhookRuleParameters) =
        let configuration = context.RequestServices.GetRequiredService<IConfiguration>()
        let hostEnvironment = context.RequestServices.GetService<IHostEnvironment>()

        let request: OutboundUrlSafety.ValidationRequest =
            { Url = parameters.Url; RequestedSafety = parameters.UrlSafety; AcknowledgeUnsafeLocalDevelopment = parameters.AcknowledgeUnsafeLocalDevelopment }

        match OutboundUrlSafety.validate hostEnvironment configuration request with
        | Ok validated -> Ok validated.ScopedUrl
        | Error failure -> Error $"Url is not allowed: {failure}."

    /// Validates validate event inputs before server processing continues.
    let private validateEvent (parameters: CreateWebhookRuleParameters) =
        match ExternalWebhookEventRegistry.parse parameters.EventName with
        | Error message -> Error message
        | Ok definition when definition.Version <> parameters.EventVersion ->
            Error $"Webhook event '{parameters.EventName}' version {parameters.EventVersion} is not registered."
        | Ok _ -> Ok()

    /// Implements retry policy from parameters for the server request pipeline.
    let private retryPolicyFromParameters (parameters: CreateWebhookRuleParameters) =
        if parameters.MaxAttempts < 1 then
            Error "MaxAttempts must be at least 1."
        elif parameters.InitialDelaySeconds < 0 then
            Error "InitialDelaySeconds cannot be negative."
        elif parameters.MaxDelaySeconds < parameters.InitialDelaySeconds then
            Error "MaxDelaySeconds must be greater than or equal to InitialDelaySeconds."
        else
            Ok { MaxAttempts = parameters.MaxAttempts; InitialDelaySeconds = parameters.InitialDelaySeconds; MaxDelaySeconds = parameters.MaxDelaySeconds }

    /// Validates event, retry, and URL settings before materializing the webhook rule sent to the actor.
    let private buildRule context webhookRuleId status createdBy createdAt (parameters: CreateWebhookRuleParameters) =
        task {
            match validateEvent parameters, retryPolicyFromParameters parameters, validateUrl context parameters with
            | Error message, _, _
            | _, Error message, _
            | _, _, Error message -> return Error message
            | Ok(), Ok retryPolicy, Ok url ->
                return
                    Ok
                        { Grace.Types.Webhooks.WebhookRule.Default with
                            WebhookRuleId = webhookRuleId
                            Name = parameters.Name
                            EventName = parameters.EventName.Trim()
                            EventVersion = parameters.EventVersion
                            Scope = scopeFromRuleParameters parameters
                            Url = url
                            RetryPolicy = retryPolicy
                            Status = status
                            CreatedBy = createdBy
                            CreatedAt = createdAt
                        }
        }

    /// The error for a rule request that doesn't say which Repository it is about.
    [<Literal>]
    let private RepositoryIdRequired = "RepositoryId is required and must be a non-empty GUID."

    /// Finds the rule a request names among its Repository's saved rules. Returns Error when the request has no RepositoryId,
    /// and None when the Repository has no such rule. A failed read raises.
    let internal findSavedRuleWith
        (readRules: RepositoryId -> CorrelationId -> Task<Grace.Types.Webhooks.WebhookRule array>)
        correlationId
        (parameters: WebhookRuleParameters)
        =
        task {
            match tryParseGuid parameters.RepositoryId, tryParseGuid parameters.WebhookRuleId with
            | None, _ -> return Error RepositoryIdRequired
            | Some _, None -> return Ok None
            | Some repositoryId, Some webhookRuleId ->
                let! rules = readRules repositoryId correlationId

                return rules |> Array.tryFind (fun rule -> rule.WebhookRuleId = webhookRuleId) |> Ok
        }

    /// Finds the saved rule a request names.
    let private findSavedRule context parameters = findSavedRuleWith readSavedRules (Services.getCorrelationId context) parameters

    /// Saves one change to a Repository's rules. Raises when the change may not have been saved.
    let private saveChange (context: HttpContext) (repositoryId: RepositoryId) command =
        let correlationId = Services.getCorrelationId context

        (WebhookRules.CreateActorProxy repositoryId correlationId).Handle command correlationId

    /// Returns a saved rule, or 404 when its Repository has no such rule.
    let internal returnRule (context: HttpContext) (rule: Grace.Types.Webhooks.WebhookRule option) =
        match rule with
        | Some rule ->
            context
            |> Services.result200Ok (GraceReturnValue.Create rule (Services.getCorrelationId context))
        | None -> Services.result404NotFound context

    /// Implements rule from context for the server request pipeline.
    let private ruleFromContext<'T when 'T :> WebhookRuleParameters> (context: HttpContext) =
        task {
            context.Request.EnableBuffering()
            let! parameters = context.BindJsonAsync<'T>()

            context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

            return! findSavedRule context parameters
        }

    /// Resolves resolve stored rule for manage data from request or repository state.
    let resolveStoredRuleForManage<'T when 'T :> WebhookRuleParameters> (context: HttpContext) =
        task {
            let! rule = ruleFromContext<'T> context

            return
                match rule with
                | Ok(Some webhookRule) -> Ok(Operation.WebhookManage, resourceFromWebhookScope webhookRule.Scope)
                | Ok None -> Error(error context "Webhook rule was not found.")
                | Error message -> Error(error context message)
        }

    /// Return a newly issued secret only when the actor confirms that exact version was saved.
    let private issueSecret (save: WebhookRuleCommand -> Task<WebhookRule option>) (context: HttpContext) (rule: WebhookRule) command =
        task {
            let unavailable () = Services.returnResult 503 (error context "Webhook signing secret unavailable.") context

            match WebhookSecrets.issue (context.RequestServices.GetRequiredService<IConfiguration>()) rule with
            | None -> return! unavailable ()
            | Some(versioned, secret, encrypted) ->
                let! saved = save (command versioned encrypted)

                match saved with
                | Some current when current.SigningSecretVersion = versioned.SigningSecretVersion ->
                    context.Response.Headers.CacheControl <- "no-store"
                    let response = { Rule = current; SigningSecret = secret }
                    return! Services.result200Ok (GraceReturnValue.Create response (Services.getCorrelationId context)) context
                | None -> return! Services.result404NotFound context
                | _ -> return! unavailable ()
        }

    /// Save a new rule with its first encrypted secret.
    let internal createWith save context rule = issueSecret save context rule (fun updated encrypted -> WebhookRuleCommand.Create(updated, encrypted))

    /// Commit a replacement secret without modifying the rule settings.
    let internal rotateSecretWith save context rule =
        issueSecret save context rule (fun updated encrypted ->
            WebhookRuleCommand.RotateSecret(rule.WebhookRuleId, updated.SigningSecretVersion, encrypted, getCurrentInstant ()))

    /// Replace only the existing rule's secret and version under the same management permission as Update.
    let RotateSecret: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<RotateWebhookSecretParameters> context

                match! findSavedRule context parameters with
                | Error message -> return! Services.result400BadRequest (error context message) context
                | Ok None -> return! Services.result404NotFound context
                | Ok(Some rule) -> return! rotateSecretWith (saveChange context rule.Scope.RepositoryId) context rule
            }

    /// Handles the Grace Server create request.
    let Create: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<CreateWebhookRuleParameters> context
                let webhookRuleId = Guid.NewGuid()
                let createdAt = getCurrentInstant ()
                let createdBy = currentUserId context

                match tryParseGuid parameters.RepositoryId with
                | None -> return! context |> Services.result400BadRequest (error context RepositoryIdRequired)
                | Some _ ->
                    match! buildRule context webhookRuleId WebhookRuleStatus.Disabled createdBy createdAt parameters with
                    | Error message -> return! context |> Services.result400BadRequest (error context message)
                    | Ok rule -> return! createWith (saveChange context rule.Scope.RepositoryId) context rule
            }

    /// Handles the Grace Server list request.
    let List: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ListWebhookRulesParameters> context
                let scope = scopeFromRuleParameters parameters

                match tryParseGuid parameters.RepositoryId with
                | None -> return! context |> Services.result400BadRequest (error context RepositoryIdRequired)
                | Some repositoryId ->
                    let! rules = readSavedRules repositoryId (Services.getCorrelationId context)

                    return!
                        context
                        |> Services.result200Ok (
                            GraceReturnValue.Create (WebhookStore.listRules scope parameters.IncludeDeleted rules) (Services.getCorrelationId context)
                        )
            }

    /// Handles the Grace Server show request.
    let Show: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ShowWebhookRuleParameters> context

                match! findSavedRule context parameters with
                | Error message -> return! context |> Services.result400BadRequest (error context message)
                | Ok rule -> return! returnRule context rule
            }

    /// Handles the Grace Server update request.
    let Update: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<UpdateWebhookRuleParameters> context

                match! findSavedRule context parameters with
                | Error message -> return! context |> Services.result400BadRequest (error context message)
                | Ok None -> return! Services.result404NotFound context
                | Ok(Some existing) ->
                    let requestedScope = scopeFromRuleParameters parameters

                    if scopeEquals requestedScope existing.Scope |> not then
                        return!
                            context
                            |> Services.result400BadRequest (error context "Webhook rule scope cannot be changed.")
                    else
                        match! buildRule context existing.WebhookRuleId existing.Status existing.CreatedBy existing.CreatedAt parameters with
                        | Error message -> return! context |> Services.result400BadRequest (error context message)
                        | Ok rule ->
                            let! saved =
                                saveChange context existing.Scope.RepositoryId (WebhookRuleCommand.Update { rule with UpdatedAt = Some(getCurrentInstant ()) })

                            return! returnRule context saved
            }

    /// Handles the Grace Server set status request.
    let private setStatus status : HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<WebhookRuleParameters> context

                match tryParseGuid parameters.RepositoryId, tryParseGuid parameters.WebhookRuleId with
                | None, _ -> return! context |> Services.result400BadRequest (error context RepositoryIdRequired)
                | Some _, None -> return! Services.result404NotFound context
                | Some repositoryId, Some webhookRuleId ->
                    let! saved = saveChange context repositoryId (WebhookRuleCommand.SetStatus(webhookRuleId, status, getCurrentInstant ()))
                    return! returnRule context saved
            }

    /// Handles the Grace Server enable request.
    let Enable: HttpHandler = setStatus WebhookRuleStatus.Enabled

    /// Handles the Grace Server disable request.
    let Disable: HttpHandler = setStatus WebhookRuleStatus.Disabled

    /// Handles the Grace Server delete request.
    let Delete: HttpHandler = setStatus WebhookRuleStatus.Deleted

    /// Handles the Grace Server test request.
    let Test: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<TestWebhookRuleParameters> context

                match! findSavedRule context parameters with
                | Error message -> return! context |> Services.result400BadRequest (error context message)
                | Ok None -> return! Services.result404NotFound context
                | Ok(Some rule) ->
                    let delivery =
                        { Grace.Types.Webhooks.WebhookDelivery.Default with
                            WebhookDeliveryId = Guid.NewGuid()
                            WebhookRuleId = rule.WebhookRuleId
                            EventName = rule.EventName
                            EventVersion = rule.EventVersion
                            DedupeKey =
                                if String.IsNullOrWhiteSpace parameters.DedupeKey then
                                    $"test:{Guid.NewGuid():N}"
                                else
                                    parameters.DedupeKey.Trim()
                            Status = WebhookDeliveryStatus.Pending
                            CreatedAt = getCurrentInstant ()
                        }

                    WebhookStore.addDeliveryRuleSnapshot delivery.WebhookDeliveryId rule |> ignore

                    return!
                        context
                        |> Services.result200Ok (GraceReturnValue.Create (WebhookStore.addDelivery delivery) (Services.getCorrelationId context))
            }

/// Contains Grace Server webhook delivery behavior and supporting helpers.
module WebhookDelivery =

    open WebhookCommon

    /// Coordinates delivery from context processing for Grace Server.
    let private deliveryFromContext<'T when 'T :> WebhookDeliveryParameters> (context: HttpContext) =
        task {
            context.Request.EnableBuffering()
            let! parameters = context.BindJsonAsync<'T>()

            context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

            return
                tryParseGuid parameters.WebhookDeliveryId
                |> Option.bind WebhookStore.tryGetDelivery
        }

    /// Resolves resolve stored delivery for read data from request or repository state.
    let resolveStoredDeliveryForRead<'T when 'T :> WebhookDeliveryParameters> (context: HttpContext) =
        task {
            let! delivery = deliveryFromContext<'T> context

            return
                match delivery with
                | Some webhookDelivery ->
                    match WebhookStore.tryGetDeliveryRuleSnapshot webhookDelivery.WebhookDeliveryId with
                    | Some webhookRule -> Ok(Operation.WebhookDeliveryRead, resourceFromWebhookScope webhookRule.Scope)
                    | None -> Error(error context "Webhook delivery rule was not found.")
                | None -> Error(error context "Webhook delivery was not found.")
        }

    /// Handles the Grace Server list request.
    let List: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ListWebhookDeliveriesParameters> context
                let scope = scopeFromDeliveryParameters parameters

                let webhookRuleId = tryParseGuid parameters.WebhookRuleId |> Option.defaultValue WebhookRuleId.Empty

                return!
                    context
                    |> Services.result200Ok (
                        GraceReturnValue.Create (WebhookStore.listDeliveries scope webhookRuleId parameters.IncludeTerminal) (Services.getCorrelationId context)
                    )
            }

    /// Handles the Grace Server show request.
    let Show: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ShowWebhookDeliveryParameters> context

                match
                    tryParseGuid parameters.WebhookDeliveryId
                    |> Option.bind WebhookStore.tryGetDelivery
                with
                | Some delivery ->
                    return!
                        context
                        |> Services.result200Ok (GraceReturnValue.Create delivery (Services.getCorrelationId context))
                | None -> return! Services.result404NotFound context
            }
