namespace Grace.Server.Tests

// Grace's partition key provider implements the interface Orleans has deprecated.
#nowarn "44"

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
/// 8. An update that was prepared before a Disable or Delete turns the rule back on.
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

            let flags =
                BindingFlags.Instance
                ||| BindingFlags.Public
                ||| BindingFlags.NonPublic

            typeof<Grain>
                .GetProperty("GrainContext", flags)
                .SetValue(actor, context)

            typeof<Grain>
                .GetField("<Runtime>k__BackingField", flags)
                .SetValue(actor, runtime)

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
            with
            | ex -> return Some ex
        }

    let mutable originalLogger = Unchecked.defaultof<Microsoft.Extensions.Logging.ILoggerFactory>

    /// The settings come first, because reading the server's logger factory runs its static configuration.
    [<OneTimeSetUp>]
    member _.SetUp() =
        environment
        |> List.iter Environment.SetEnvironmentVariable

        originalLogger <- Grace.Server.ApplicationContext.loggerFactory
        Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        Grace.Server.ApplicationContext.loggerFactory <- originalLogger

        original
        |> List.iter Environment.SetEnvironmentVariable

    /// Failures 1, 2 and 3.
    [<Test>]
    member _.``rules and their settings survive a restart``() =
        task {
            let store = WebhookRulesTestStore()
            let first, second = rule "first" WebhookRuleStatus.Disabled, rule "second" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create first)
            let! _ = send store (WebhookRuleCommand.Create second)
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
            let! _ = send store (WebhookRuleCommand.Create enabled)
            let! _ = send store (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Deleted, later))
            let! saved = readAfterRestart store
            Assert.That(saved, Is.EqualTo [| { enabled with Status = WebhookRuleStatus.Deleted; UpdatedAt = Some later } |])

            // Even a write of the same document would fail here.
            store.WriteOutcome <- FailBeforeCommit
            let! stale = send store (WebhookRuleCommand.Update { enabled with Name = "stale" })
            Assert.That(stale, Is.EqualTo None)

            for status in
                [
                    WebhookRuleStatus.Enabled
                    WebhookRuleStatus.Disabled
                    WebhookRuleStatus.Deleted
                ] do
                let! result = send store (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, status, later))
                Assert.That(result, Is.EqualTo None)

            let! unchanged = readAfterRestart store
            Assert.That(unchanged, Is.EqualTo saved)
        }

    /// Failure 5. Only a Repository with no document has no rules.
    [<Test>]
    member _.``a document without its rule list is an error and not an empty list``() =
        task {
            let! missing = readAfterRestart (WebhookRulesTestStore())
            Assert.That(missing, Is.Empty)

            let noRuleList: WebhookRules.WebhookRulesState = { Rules = Unchecked.defaultof<_> }
            let noState: WebhookRules.WebhookRulesState = Unchecked.defaultof<_>

            for name, unreadable in
                [
                    "no rule list", noRuleList
                    "no state", noState
                ] do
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
            let! _ = send store (WebhookRuleCommand.Create enabled)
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
            let! _ = send store (WebhookRuleCommand.Create enabled)
            let! actor, deactivations = activate store
            store.WriteOutcome <- CommitThenLoseReply

            let! failure =
                failureOf (fun () -> actor.Handle (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Disabled, later)) correlationId)

            Assert.That(failure.IsSome, Is.True)
            Assert.That(deactivations.Requests, Is.GreaterThan 0)
            let! saved = readAfterRestart store
            Assert.That(saved |> Array.map (fun saved -> saved.Status), Is.EqualTo [| WebhookRuleStatus.Disabled |])
        }

    /// Failure 8. The update was built from the rule while it was still enabled.
    [<Test>]
    member _.``an update keeps the saved status, scope and creation details``() =
        task {
            let store = WebhookRulesTestStore()
            let enabled = rule "before" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create enabled)
            let! _ = send store (WebhookRuleCommand.SetStatus(enabled.WebhookRuleId, WebhookRuleStatus.Disabled, later))

            let update =
                { rule "after" WebhookRuleStatus.Enabled with
                    WebhookRuleId = enabled.WebhookRuleId
                    CreatedBy = UserId "bob"
                    CreatedAt = later
                    SigningSecretVersion = "v4"
                    UpdatedAt = Some(later.Plus(Duration.FromMinutes 1.0))
                }

            let! updated = send store (WebhookRuleCommand.Update update)

            let expected =
                { update with Status = WebhookRuleStatus.Disabled; Scope = enabled.Scope; CreatedBy = enabled.CreatedBy; CreatedAt = enabled.CreatedAt }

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
            let! _ = send store (WebhookRuleCommand.Create created)
            let! disabled = send store (WebhookRuleCommand.SetStatus(created.WebhookRuleId, WebhookRuleStatus.Disabled, later))
            let! repeated = send store (WebhookRuleCommand.Create created)
            Assert.That(repeated, Is.EqualTo disabled)
        }

    /// Known limit, not a goal: the last write wins, as it did when rules were only in memory. Grace doesn't resend these
    /// requests itself, so this happens only when a caller sends an old request again.
    [<Test>]
    member _.``a request sent again after a later change is applied again``() =
        task {
            let store = WebhookRulesTestStore()
            let saved = rule "original" WebhookRuleStatus.Enabled
            let! _ = send store (WebhookRuleCommand.Create saved)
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
            let! failure = failureOf (fun () -> send store (WebhookRuleCommand.Create misplaced))
            Assert.That(failure.IsSome, Is.True)
            Assert.That(store.Document, Is.EqualTo None)
        }

    /// Failure 12. Uses the serializer registrations Grace.Server uses. Compares %A text because equality can throw on an emptied union.
    [<Test>]
    member _.``rules and commands survive the Orleans copier and serializer``() =
        let services = ServiceCollection()

        services.AddSerializer (fun builder ->
            builder.AddAssembly(Assembly.Load "Grace.Orleans.CodeGen")
            |> ignore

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
                    with
                    | ex -> $"{ex.GetType().Name}: {ex.Message}"

                Assert.That(received, Is.EqualTo $"%A{value}", $"{name} {path}")

        let sent = rule "sent" WebhookRuleStatus.Enabled
        use _ = Assert.EnterMultipleScope()
        check "rules" [| sent |]
        check "optional rule" (Some sent)
        check "Create" (WebhookRuleCommand.Create sent)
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
