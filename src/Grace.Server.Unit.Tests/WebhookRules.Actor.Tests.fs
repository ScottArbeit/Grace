namespace Grace.Server.Tests

// Grace's partition key provider implements the interface Orleans has deprecated.
#nowarn "44"

open Giraffe
open Grace.Server
open Grace.Server.WebhookDispatch
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Configuration
open System.Text
open System.Security.Cryptography
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Webhooks
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Persistence
open Orleans.Runtime
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System
open System.Reflection
open System.Threading
open System.Threading.Tasks

/// What the simulated store does with the next write.
type WebhookRulesWriteOutcome =
    | Commit
    | FailBeforeCommit
    | CommitThenLoseReply

/// The one saved document of a Repository's webhook rules, held as the text Cosmos grain storage would write.
type WebhookRulesTestStore() =
    /// The saved document, or None when the Repository has never had a rule.
    member val Document: string option = None with get, set

    /// What the next writes do.
    member val WriteOutcome = Commit with get, set

/// One activation's view of the store, loaded when the activation starts, as Orleans does.
type WebhookRulesTestState(store: WebhookRulesTestStore) =
    let mutable state =
        store.Document
        |> Option.map ActorTestHarness.fromCosmosGrainDocument<WebhookRules.WebhookRulesState>
        |> Option.defaultValue Unchecked.defaultof<_>

    let recordExists = store.Document.IsSome

    interface IPersistentState<WebhookRules.WebhookRulesState> with
        member _.State
            with get () = state
            and set value = state <- value

        member _.Etag = null
        member _.RecordExists = recordExists
        member _.ReadStateAsync() = Task.CompletedTask

        member _.WriteStateAsync() =
            let document = ActorTestHarness.toCosmosGrainDocument state

            match store.WriteOutcome with
            | Commit ->
                store.Document <- Some document
                Task.CompletedTask
            | FailBeforeCommit -> Task.FromException(InvalidOperationException "simulated write failure")
            | CommitThenLoseReply ->
                store.Document <- Some document
                Task.FromException(TimeoutException "simulated lost reply")

        member _.ClearStateAsync() = Task.FromException(NotSupportedException "Webhook rules are never cleared.")

/// Issue #1669: a Repository's webhook rules are saved in one document.
///
/// Ways this can fail, listed before the code was written:
/// 1. A rule, or a later change to its status, is only in memory and is gone after a restart.
/// 2. A saved field is lost or changed by grain storage, including a retry delay of zero.
/// 3. Saving one rule drops another rule in the same document.
/// 4. A deleted rule is dropped from the document, or comes back enabled after a restart.
/// 5. A document that can't be understood is reported as a Repository with no rules.
/// 6. A failed write is reported as success, or the activation keeps answering from the change it failed to save.
/// 7. A write that commits but loses its reply leaves the activation answering from the older rules.
/// 8. An ordinary update restores an old signing version or undoes a Disable or Delete.
/// 9. A change to an unknown rule creates one.
/// 10. A repeated Create replaces a rule that has changed since.
/// 11. A rule for another Repository is saved in this Repository's document.
/// 12. The rule or command loses fields when it crosses an Orleans grain call.
/// 13. The document's partition depends on what the caller put in the request context.
[<NonParallelizable>]
type WebhookRulesActorTests() =

    /// Grace.Server's static configuration needs a storage address, and nothing here connects to it.
    let environment =
        [
            Constants.EnvironmentVariables.DebugEnvironment, "Local"
            Constants.EnvironmentVariables.AzureStorageConnectionString, "BlobEndpoint=http://127.0.0.1:9/grace-unit-tests;"
        ]

    let original =
        environment
        |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

    let repositoryId = Guid.NewGuid()
    let correlationId = "webhook-rules"

    /// Every value differs from its CLR default and from WebhookRule.Default, except the zero delay, which is a valid setting.
    let rule name status =
        {
            Class = nameof WebhookRule
            WebhookRuleId = Guid.NewGuid()
            Name = name
            EventName = "promotion-set.applied"
            EventVersion = 2
            Scope = { OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = repositoryId; TargetBranchId = Some(Guid.NewGuid()) }
            Url = { Url = "http://localhost:9/hook"; Safety = OutboundUrlSafety.LocalUnsafeDevOnly }
            SigningSecretVersion = "v3"
            RetryPolicy = { MaxAttempts = 4; InitialDelaySeconds = 0; MaxDelaySeconds = 90 }
            Status = status
            CreatedBy = UserId "alice"
            CreatedAt = Instant.FromUtc(2026, 12, 25, 10, 0, 1)
            UpdatedAt = Some(Instant.FromUtc(2026, 12, 25, 11, 0, 2))
        }

    let later = Instant.FromUtc(2026, 12, 26, 9, 30)

    /// Starts one activation over the store, and returns it with what records its deactivation requests.
    let activate (store: WebhookRulesTestStore) =
        task {
            let actor = WebhookRules.WebhookRulesActor(WebhookRulesTestState store)
            let deactivations = PhysicalDeletionTestDeactivations()
            let context = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()
            let contextProxy = box context :?> PhysicalDeletionTestGrainProxy
            contextProxy.GrainId <- GrainId.Create(GrainType.Create "grace-test", GrainIdKeyExtensions.CreateGuidKey repositoryId)
            contextProxy.Deactivations <- deactivations
            let runtime = DispatchProxy.Create<IGrainRuntime, PhysicalDeletionTestGrainProxy>()
            (box runtime :?> PhysicalDeletionTestGrainProxy).Deactivations <- deactivations

            let flags = BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic

            typeof<Grain>.GetProperty("GrainContext", flags).SetValue(actor, context)

            typeof<Grain>.GetField("<Runtime>k__BackingField", flags).SetValue(actor, runtime)

            do! actor.OnActivateAsync CancellationToken.None
            return actor :> IWebhookRulesActor, deactivations
        }

    /// Sends one command to a fresh activation, so every command is also a restart.
    let send store command =
        task {
            let! actor, _ = activate store
            return! actor.Handle command correlationId
        }

    /// Reads the rules through a fresh activation.
    let readAfterRestart store =
        task {
            let! actor, _ = activate store
            return! actor.GetAll correlationId
        }

    /// Returns the exception a call raises, or None when it succeeds.
    let failureOf (call: unit -> Task<'T>) =
        task {
            try
                let! _ = call ()
                return None
            with ex ->
                return Some ex
        }

    /// Use a new in-memory configuration on every call, with no environment or developer settings.
    let configuration () =
        let config = ConfigurationBuilder().AddInMemoryCollection().Build()
        config["Grace:Webhooks:EncryptionKey"] <- Convert.ToBase64String(Array.init 32 byte)
        config :> IConfiguration

    /// Capture the production response entirely in memory, replacing only the actor call.
    let capture handler =
        task {
            use activity = (new Diagnostics.Activity("webhook-test")).Start()

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<IConfiguration>(configuration ())
                    .BuildServiceProvider()

            use body = new IO.MemoryStream()
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId
            context.Response.Body <- body
            let! _ = handler context
            return context.Response.StatusCode, string context.Response.Headers.CacheControl, Encoding.UTF8.GetString(body.ToArray())
        }

    /// Count decoded values so JSON escaping cannot hide a leak.
    let countValue (value: string) (body: string) =
        use json = System.Text.Json.JsonDocument.Parse body

        let rec occurrences (element: System.Text.Json.JsonElement) =
            match element.ValueKind with
            | System.Text.Json.JsonValueKind.Object -> element.EnumerateObject() |> Seq.sumBy (fun field -> occurrences field.Value)
            | System.Text.Json.JsonValueKind.Array -> element.EnumerateArray() |> Seq.sumBy occurrences
            | System.Text.Json.JsonValueKind.String when element.GetString() = value -> 1
            | _ -> 0

        occurrences json.RootElement

    /// Only a confirmed write may release one copy of the generated secret.
    let issue store operation rule =
        task {
            let! status, cache, body = capture (fun context -> operation (send store) context rule)
            Assert.That(status, Is.EqualTo(200))
            Assert.That(cache, Is.EqualTo("no-store"))
            let response = (deserialize<GraceReturnValue<WebhookRuleSecret>> body).ReturnValue
            Assert.That(Convert.FromBase64String(response.SigningSecret).Length, Is.EqualTo(32))
            Assert.That(response.SigningSecret <> response.Rule.SigningSecretVersion, Is.True)
            Assert.That(countValue response.SigningSecret body, Is.EqualTo(1))
            return response
        }

    /// Read only the requested ciphertext from a fresh activation.
    let encryptedFor store (current: WebhookRule) =
        task {
            let! actor, _ = activate store
            return! actor.GetEncryptedSecret current.WebhookRuleId current.SigningSecretVersion correlationId
        }

    let mutable originalLogger = Unchecked.defaultof<Microsoft.Extensions.Logging.ILoggerFactory>

    /// The settings come first, because reading the server's logger factory runs its static configuration.
    [<OneTimeSetUp>]
    member _.SetUp() =
        environment |> List.iter Environment.SetEnvironmentVariable

        originalLogger <- Grace.Server.ApplicationContext.loggerFactory
        Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        Grace.Server.ApplicationContext.loggerFactory <- originalLogger

        original |> List.iter Environment.SetEnvironmentVariable

    /// Failures 1, 2 and 3.
    [<Test>]
    member _.``rules and their settings survive a restart``() =
        task {
            let store = WebhookRulesTestStore()
            let first, second = rule "first" WebhookRuleStatus.Disabled, rule "second" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(first, "opaque-a"))
            let! _ = send store (WebhookRuleCommand.Create(second, "opaque-a"))
            let! enabled = send store (WebhookRuleCommand.SetStatus(first.WebhookRuleId, WebhookRuleStatus.Enabled, later))
            let expected = { first with Status = WebhookRuleStatus.Enabled; UpdatedAt = Some later }

            Assert.That(enabled, Is.EqualTo(Some expected))
            let! saved = readAfterRestart store
            Assert.That(saved, Is.EquivalentTo [| expected; second |])
        }

    /// Failure 4.
    [<Test>]
    member _.``a deleted rule stays in the document as deleted``() =
        task {
            let store = WebhookRulesTestStore()
            let enabled = rule "deleted" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(enabled, "opaque-a"))
            let! _ = send store (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Deleted, later))
            let! saved = readAfterRestart store

            Assert.That(
                saved,
                Is.EqualTo
                    [|
                        { enabled with Status = WebhookRuleStatus.Deleted; UpdatedAt = Some later }
                    |]
            )
        }

    /// Failure 5. Only a Repository with no document has no rules.
    [<Test>]
    member _.``a document without its rule list is an error and not an empty list``() =
        task {
            let! missing = readAfterRestart (WebhookRulesTestStore())
            Assert.That(missing, Is.Empty)

            let noRuleList: WebhookRules.WebhookRulesState = { Rules = Unchecked.defaultof<_>; EncryptedSecrets = [] }
            let noState: WebhookRules.WebhookRulesState = Unchecked.defaultof<_>

            for name, unreadable in [ "no rule list", noRuleList; "no state", noState ] do
                let store = WebhookRulesTestStore(Document = Some(ActorTestHarness.toCosmosGrainDocument unreadable))
                let! failure = failureOf (fun () -> readAfterRestart store)
                Assert.That(failure.IsSome, Is.True, $"A document with {name} must not look like a Repository without rules.")
        }

    /// Failure 6.
    [<Test>]
    member _.``a failed write is reported and retires the activation``() =
        task {
            let store = WebhookRulesTestStore()
            let enabled = rule "kept" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(enabled, "opaque-a"))
            let! actor, deactivations = activate store
            store.WriteOutcome <- FailBeforeCommit

            let! failure =
                failureOf (fun () -> actor.Handle (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Disabled, later)) correlationId)

            Assert.That(failure.IsSome, Is.True, "The caller must see the failed write.")
            Assert.That(deactivations.Requests, Is.GreaterThan 0, "The next call must reload the saved rules.")
            let! saved = readAfterRestart store
            Assert.That(saved, Is.EqualTo [| enabled |])
        }

    /// Failure 7. The caller sees an error, and the next activation has the Disable that did commit.
    [<Test>]
    member _.``a write that loses its reply retires the activation and the change is kept``() =
        task {
            let store = WebhookRulesTestStore()
            let enabled = rule "disabled" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(enabled, "opaque-a"))
            let! actor, deactivations = activate store
            store.WriteOutcome <- CommitThenLoseReply

            let! failure =
                failureOf (fun () -> actor.Handle (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Disabled, later)) correlationId)

            Assert.That(failure.IsSome, Is.True)
            Assert.That(deactivations.Requests, Is.GreaterThan 0)
            let! saved = readAfterRestart store
            Assert.That(saved |> Array.map (fun saved -> saved.Status), Is.EqualTo [| WebhookRuleStatus.Disabled |])
        }

    /// A stale update must not undo a rotation or expose ciphertext through a public rule.
    [<Test>]
    member _.``a saved signing version selects only its matching encrypted secret after restart``() =
        task {
            let store = WebhookRulesTestStore()
            let originalRule = rule "original" WebhookRuleStatus.Enabled
            let id = originalRule.WebhookRuleId
            let! _ = send store (WebhookRuleCommand.Create(originalRule, "opaque-a"))
            let! _ = send store (WebhookRuleCommand.RotateSecret(id, "v4", "opaque-b", later))
            let! _ = send store (WebhookRuleCommand.Update { originalRule with Name = "edited" })
            let! actor, _ = activate store
            let! stale = actor.GetEncryptedSecret id "v3" correlationId
            let! current = actor.GetEncryptedSecret id "v4" correlationId
            let! rules = actor.GetAll correlationId
            Assert.That(stale, Is.EqualTo(None: string option))
            Assert.That(current, Is.EqualTo(Some "opaque-b"))
            Assert.That(rules[0].SigningSecretVersion, Is.EqualTo("v4"))
            Assert.That(rules[0].Name, Is.EqualTo("edited"))
            Assert.That(store.Document.Value, Does.Not.Contain("opaque-a"))
            Assert.That(sprintf "%A" rules, Does.Not.Contain("opaque-b"))
        }

    /// Failure 8. The editor saw an older signing version while the rule was still enabled.
    [<Test>]
    member _.``an update keeps the saved signing version, status, scope and creation details``() =
        task {
            let store = WebhookRulesTestStore()
            let enabled = rule "before" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(enabled, "opaque-a"))
            let! _ = send store (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Disabled, later))

            let update =
                { rule "after" WebhookRuleStatus.Enabled with
                    WebhookRuleId = enabled.WebhookRuleId
                    CreatedBy = UserId "bob"
                    CreatedAt = later
                    SigningSecretVersion = "v2"
                    UpdatedAt = Some(later.Plus(Duration.FromMinutes 1.0))
                }

            let! updated = send store (WebhookRuleCommand.Update update)

            let expected =
                { update with
                    SigningSecretVersion = enabled.SigningSecretVersion
                    Status = WebhookRuleStatus.Disabled
                    Scope = enabled.Scope
                    CreatedBy = enabled.CreatedBy
                    CreatedAt = enabled.CreatedAt
                }

            Assert.That(updated.Value.SigningSecretVersion, Is.EqualTo("v3"))
            Assert.That(updated, Is.EqualTo(Some expected))
            let! saved = readAfterRestart store
            Assert.That(saved, Is.EqualTo [| expected |])
        }

    /// Failures 9 and 10.
    [<Test>]
    member _.``unknown rules are not created and a repeated Create changes nothing``() =
        task {
            let store = WebhookRulesTestStore()
            let! unknownUpdate = send store (WebhookRuleCommand.Update(rule "unknown" WebhookRuleStatus.Enabled))
            let! unknownStatus = send store (WebhookRuleCommand.SetStatus(Guid.NewGuid(), WebhookRuleStatus.Enabled, later))
            Assert.That(unknownUpdate, Is.EqualTo None)
            Assert.That(unknownStatus, Is.EqualTo None)
            Assert.That(store.Document, Is.EqualTo None)

            let created = rule "created" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(created, "opaque-a"))
            let! disabled = send store (WebhookRuleCommand.SetStatus(created.WebhookRuleId, WebhookRuleStatus.Disabled, later))
            let! repeated = send store (WebhookRuleCommand.Create(created, "opaque-a"))
            Assert.That(repeated, Is.EqualTo disabled)
        }

    /// Known limit, not a goal: the last write wins, as it did when rules were only in memory. Grace doesn't resend these
    /// requests itself, so this happens only when a caller sends an old request again.
    [<Test>]
    member _.``a request sent again after a later change is applied again``() =
        task {
            let store = WebhookRulesTestStore()
            let saved = rule "original" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create(saved, "opaque-a"))
            let alices = { saved with Name = "alice"; UpdatedAt = Some later }
            let bobs = { saved with Name = "bob"; UpdatedAt = Some(later.Plus(Duration.FromMinutes 1.0)) }
            let! _ = send store (WebhookRuleCommand.Update alices)
            let! _ = send store (WebhookRuleCommand.Update bobs)
            let! _ = send store (WebhookRuleCommand.Update alices)
            let! afterUpdate = readAfterRestart store
            Assert.That(afterUpdate, Is.EqualTo [| alices |])

            let enable = WebhookRuleCommand.SetStatus(saved.WebhookRuleId, WebhookRuleStatus.Enabled, later)
            let! _ = send store enable
            let! _ = send store (WebhookRuleCommand.SetStatus(saved.WebhookRuleId, WebhookRuleStatus.Disabled, later))
            let! _ = send store enable
            let! afterStatus = readAfterRestart store
            Assert.That(afterStatus |> Array.map (fun rule -> rule.Status), Is.EqualTo [| WebhookRuleStatus.Enabled |])
        }

    /// Failure 11.
    [<Test>]
    member _.``a rule for another Repository is refused``() =
        task {
            let store = WebhookRulesTestStore()
            let other = rule "other" WebhookRuleStatus.Enabled
            let misplaced = { other with Scope = { other.Scope with RepositoryId = Guid.NewGuid() } }
            let! failure = failureOf (fun () -> send store (WebhookRuleCommand.Create(misplaced, "opaque-a")))
            Assert.That(failure.IsSome, Is.True)
            Assert.That(store.Document, Is.EqualTo None)
        }

    /// Failure 12. Uses the serializer registrations Grace.Server uses. Compares %A text because equality can throw on an emptied union.
    [<Test>]
    member _.``rules and commands survive the Orleans copier and serializer``() =
        let services = ServiceCollection()

        services.AddSerializer(fun builder ->
            builder.AddAssembly(Assembly.Load "Grace.Orleans.CodeGen") |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidate ->
                        not (String.IsNullOrEmpty candidate.Namespace)
                        && candidate.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        use provider = services.BuildServiceProvider()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        let check name (value: 'T) =
            for path, transfer in
                [
                    "copy", (fun () -> copier.Copy<'T> value)
                    "round trip", (fun () -> serializer.Deserialize<'T>(serializer.SerializeToArray<'T> value))
                ] do
                let received =
                    try
                        $"%A{transfer ()}"
                    with ex ->
                        $"{ex.GetType().Name}: {ex.Message}"

                Assert.That(received, Is.EqualTo $"%A{value}", $"{name} {path}")

        let sent = rule "sent" WebhookRuleStatus.Enabled
        use _ = Assert.EnterMultipleScope()
        check "rules" [| sent |]
        check "optional rule" (Some sent)
        check "Create" (WebhookRuleCommand.Create(sent, "opaque-a"))
        check "RotateSecret" (WebhookRuleCommand.RotateSecret(sent.WebhookRuleId, "v5", "opaque-b", later))
        check "Update" (WebhookRuleCommand.Update sent)
        check "SetStatus" (WebhookRuleCommand.SetStatus(sent.WebhookRuleId, WebhookRuleStatus.Deleted, later))

    /// Failure 13. No RepositoryId is in the request context here.
    [<Test>]
    member _.``the document's partition is the Repository that owns the rules``() =
        task {
            let provider = Grace.Server.Orleans.GracePartitionKeyProvider() :> Cosmos.IPartitionKeyProvider
            let grainId = GrainId.Create(GrainType.Create "webhookrules", GrainIdKeyExtensions.CreateGuidKey repositoryId)
            let! partition = provider.GetPartitionKey(StateName.WebhookRules, grainId)
            Assert.That(partition, Is.EqualTo $"{repositoryId}")
        }

    /// A mismatched rotation confirmation must never disclose an uncommitted key.
    [<Test>]
    member _.UnconfirmedVersionWithholdsSecret() =
        task {
            let existing = rule "existing" WebhookRuleStatus.Disabled
            let! status, _, body = capture (fun context -> WebhookRule.rotateSecretWith (fun _ -> Task.FromResult(Some existing)) context existing)
            Assert.That(status, Is.EqualTo(503))
            Assert.That(body.Contains("SigningSecret", StringComparison.OrdinalIgnoreCase), Is.False)
        }

    /// A restart must recover the exact receiver key while ordinary responses expose only its version.
    [<Test>]
    member _.IssuedKeysSurviveEncryptedRestart() =
        task {
            let store = WebhookRulesTestStore()
            let! first = issue store WebhookRule.createWith (rule "restart" WebhookRuleStatus.Disabled)

            let verify (issued: WebhookRuleSecret) =
                task {
                    let current = issued.Rule
                    let! saved = readAfterRestart store
                    Assert.That(saved, Is.EqualTo([| current |]))
                    let! ciphertext = encryptedFor store current
                    let bytes = Convert.FromBase64String(ciphertext.Value)
                    Assert.That(bytes.Length, Is.EqualTo(72))
                    let key = Convert.FromBase64String((configuration ())["Grace:Webhooks:EncryptionKey"])
                    use aes = new AesGcm(key, 16)
                    let plain = Array.zeroCreate<byte> 44
                    let binding = Encoding.UTF8.GetBytes($"Grace.Webhook/{repositoryId:N}/{current.WebhookRuleId:N}/{current.SigningSecretVersion}")
                    aes.Decrypt(bytes[0..11], bytes[28..], bytes[12..27], plain, binding)
                    Assert.That(Encoding.UTF8.GetString(plain) = issued.SigningSecret, Is.True)
                    Assert.That(countValue issued.SigningSecret store.Document.Value, Is.Zero)
                    let! status, _, body = capture (fun context -> WebhookRule.returnRule context (Some(Array.exactlyOne saved)))
                    Assert.That(status, Is.EqualTo(200))

                    for publicBody in [ body; serialize saved ] do
                        Assert.That(publicBody.Contains(current.SigningSecretVersion), Is.True)

                        Assert.That(
                            countValue issued.SigningSecret publicBody
                            + countValue ciphertext.Value publicBody,
                            Is.Zero
                        )
                }

            do! verify first
            let! second = issue store WebhookRule.rotateSecretWith first.Rule
            Assert.That(first.SigningSecret <> second.SigningSecret, Is.True)
            Assert.That(first.Rule.SigningSecretVersion <> second.Rule.SigningSecretVersion, Is.True)
            do! verify second
            let! obsolete = encryptedFor store first.Rule
            Assert.That(obsolete.IsNone, Is.True)
        }

    /// A retry must authenticate with the new receiver key, never the public identifier or previous key.
    [<Test>]
    member _.RetryVerifiesWithRotatedReceiverKeyOnly() =
        task {
            WebhookDispatchTestHelpers.clear ()

            try
                let store = WebhookRulesTestStore()
                let initial = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) repositoryId (Some(Guid.NewGuid()))
                let! first = issue store WebhookRule.createWith initial
                let requests = ResizeArray<OutboundWebhookRequest>()

                let transport =
                    { new IOutboundWebhookTransport with
                        member _.SignAsync(current, material) = WebhookSecrets.signWith (encryptedFor store) (configuration ()) current material

                        member _.SendAsync(request, _) =
                            requests.Add request

                            Task.FromResult(
                                if requests.Count = 1 then
                                    TransientFailure(Some 503, "busy")
                                else
                                    OutboundWebhookResult.Succeeded 200
                            )
                    }

                let scope = first.Rule.Scope
                WebhookDispatchTestHelpers.saveRule first.Rule |> ignore

                let! _ =
                    WebhookDispatchTestHelpers.dispatch
                        transport
                        (WebhookDispatchTestHelpers.appliedEvent
                            scope.OwnerId
                            scope.OrganizationId
                            repositoryId
                            scope.TargetBranchId.Value
                            (Guid.NewGuid())
                            (Guid.NewGuid()))

                let pending = WebhookStore.listDeliveries scope initial.WebhookRuleId true |> Seq.exactlyOne
                Assert.That(pending.AttemptCount, Is.EqualTo(1))
                let! second = issue store WebhookRule.rotateSecretWith first.Rule

                let! retry =
                    WebhookDispatch.processScheduledRetriesAsync
                        (fun _ _ -> readAfterRestart store)
                        WebhookDispatchTestHelpers.logger
                        WebhookDispatchTestHelpers.configuration
                        WebhookDispatchTestHelpers.hostEnvironment
                        transport
                        WebhookDispatchTestHelpers.sourceVisible
                        (pending.NextAttemptAt.Value.Plus(Duration.FromSeconds 1.0))
                        10
                        CancellationToken.None

                Assert.That(retry.DeliveredCount, Is.EqualTo(1))
                Assert.That(requests.Count, Is.EqualTo(2))
                Assert.That(requests[0].Headers["x-grace-webhook-delivery-id"] = requests[1].Headers["x-grace-webhook-delivery-id"], Is.True)

                for request, issued, other in [ requests[0], first, second; requests[1], second, first ] do
                    let header name = request.Headers["x-grace-webhook-" + name]
                    let version = header "signature-key-id"
                    Assert.That((version = issued.Rule.SigningSecretVersion), Is.True)
                    let digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes request.PayloadJson))
                    let material = Encoding.UTF8.GetBytes(String.concat "." [ header "delivery-id"; header "timestamp"; version; digest ])

                    let matches (key: string) =
                        use mac = new HMACSHA256(Encoding.UTF8.GetBytes key)
                        header "signature" = "sha256=" + Convert.ToHexStringLower(mac.ComputeHash material)

                    Assert.That(matches issued.SigningSecret, Is.True)
                    Assert.That(matches version || matches other.SigningSecret, Is.False)
            finally
                WebhookDispatchTestHelpers.clear ()
        }

    /// Verify the bytes and headers received over HTTP, independently of Grace's signing helpers.
    [<Test>]
    member _.LoopbackReceiverVerifiesOnlyWithIssuedSecret() =
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
            let builder = WebApplication.CreateEmptyBuilder(WebApplicationOptions())
            builder.Services.AddRouting() |> ignore

            builder.WebHost.UseKestrelCore().ConfigureKestrel(fun options -> options.Listen(Net.IPAddress.Loopback, 0))
            |> ignore

            use app = builder.Build()
            let expected = TaskCompletionSource<WebhookRuleSecret>(TaskCreationOptions.RunContinuationsAsynchronously)

            app.MapPost(
                "/receive",
                RequestDelegate(fun context ->
                    task {
                        let! issued = expected.Task.WaitAsync(timeout.Token)
                        let header name = string context.Request.Headers["x-grace-webhook-" + name]
                        let version = header "signature-key-id"
                        let! hash = SHA256.HashDataAsync(context.Request.Body, timeout.Token)
                        let digest = Convert.ToHexStringLower hash
                        let material = Encoding.UTF8.GetBytes(String.concat "." [ header "delivery-id"; header "timestamp"; version; digest ])

                        let verifies (key: string) =
                            let mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes key, material)
                            header "signature" = "sha256=" + Convert.ToHexStringLower mac

                        context.Response.StatusCode <-
                            if
                                version = issued.Rule.SigningSecretVersion
                                && verifies issued.SigningSecret
                                && not (verifies version)
                            then
                                204
                            else
                                401
                    })
            )
            |> ignore

            do! app.StartAsync(timeout.Token)
            let url = Seq.exactlyOne app.Urls + "/receive"
            let proxy = Net.Http.HttpClient.DefaultProxy
            let destination = Uri url
            // Windows can return no proxy even when IsBypassed is false.
            Assert.That(proxy.IsBypassed destination || isNull (proxy.GetProxy destination), Is.True, "Loopback delivery requires a direct connection.")
            let store = WebhookRulesTestStore()
            let initial = WebhookDispatchTestHelpers.rule (Guid.NewGuid()) (Guid.NewGuid()) (Guid.NewGuid()) repositoryId (Some(Guid.NewGuid()))
            let! issued = issue store WebhookRule.createWith { initial with Url = { Url = url; Safety = OutboundUrlSafety.LocalUnsafeDevOnly } }
            expected.SetResult issued

            let config = configuration ()
            config[getConfigKey Grace.Server.Security.OutboundUrlSafety.UnsafeLocalDevelopmentConfigKey] <- "true"
            let host = WebhookDispatchTestHelpers.TestHostEnvironment() :> Microsoft.Extensions.Hosting.IHostEnvironment
            host.EnvironmentName <- Microsoft.Extensions.Hosting.Environments.Development
            use sender = new HttpOutboundWebhookTransport(config, host)
            // Only the actor lookup uses the test store. Send the actual request through Grace's HTTP transport.
            let transport =
                { new IOutboundWebhookTransport with
                    member _.SignAsync(current, material) = WebhookSecrets.signWith (encryptedFor store) config current material
                    member _.SendAsync(request, token) = (sender :> IOutboundWebhookTransport).SendAsync(request, token)
                }

            let scope = issued.Rule.Scope

            let event =
                WebhookDispatchTestHelpers.appliedEvent
                    scope.OwnerId
                    scope.OrganizationId
                    repositoryId
                    scope.TargetBranchId.Value
                    (Guid.NewGuid())
                    (Guid.NewGuid())

            WebhookDispatchTestHelpers.clear ()

            try
                let! result =
                    WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                        None
                        WebhookDispatchTestHelpers.logger
                        config
                        host
                        transport
                        WebhookDispatchTestHelpers.sourceVisible
                        (Some true)
                        [| issued.Rule |]
                        event
                        timeout.Token

                Assert.That(result.DeliveredCount, Is.EqualTo(1))

                let delivery =
                    WebhookStore.listDeliveries scope issued.Rule.WebhookRuleId true
                    |> Seq.exactlyOne

                Assert.That(delivery.LastStatusCode, Is.EqualTo(Some 204))
            finally
                WebhookDispatchTestHelpers.clear ()
        }
