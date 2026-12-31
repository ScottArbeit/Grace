namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Notification
open Grace.Server.WebhookDispatch
open Grace.Shared.Parameters.Validation
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.PromotionSet
open Grace.Types.Queue
open Grace.Types.Reference
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.AspNetCore.SignalR
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.FileProviders
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Sends simulated PromotionSet events through the validation request path. The transport and the SignalR hub only record
/// what they are given, so nothing leaves the test process.
module private ValidationRequestedWebhookHelpers =

    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()
    let promotionSetId = Guid.NewGuid()

    let eventTime = Instant.FromUtc(2026, 12, 25, 12, 0)

    /// A production host, which accepts only public HTTPS destinations.
    let hostEnvironment =
        { new IHostEnvironment with
            member _.ApplicationName
                with get () = "Grace.Server.Unit.Tests"
                and set _ = ()

            member _.EnvironmentName
                with get () = Environments.Production
                and set _ = ()

            member _.ContentRootPath
                with get () = Environment.CurrentDirectory
                and set _ = ()

            member _.ContentRootFileProvider
                with get () = NullFileProvider() :> IFileProvider
                and set _ = ()
        }

    let configuration: IConfiguration = ConfigurationBuilder().Build()

    /// Answers each request with the next result, then with 200.
    type RecordingTransport(results: OutboundWebhookResult list) =
        let requests = List<OutboundWebhookRequest>()
        let remaining = Queue<OutboundWebhookResult>(results)

        /// The requests that would have been sent.
        member _.Requests = requests.ToArray()

        interface IOutboundWebhookTransport with
            /// Records the request instead of sending it.
            member _.SendAsync(request, _) =
                requests.Add request

                Task.FromResult(
                    if remaining.Count > 0 then
                        remaining.Dequeue()
                    else
                        OutboundWebhookResult.Succeeded 200
                )

    /// An enabled rule for one event, limited to a Branch when one is given.
    let rule eventName targetBranchId =
        { WebhookRule.Default with
            WebhookRuleId = Guid.NewGuid()
            EventName = eventName
            EventVersion = 1
            Scope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; TargetBranchId = targetBranchId }
            Url = { Url = "https://8.8.8.8/validation"; Safety = OutboundUrlSafety.PublicHttps }
            SigningSecretVersion = "test-secret-v1"
            RetryPolicy = { MaxAttempts = 3; InitialDelaySeconds = 1; MaxDelaySeconds = 8 }
            Status = WebhookRuleStatus.Enabled
        }

    /// The event name a CI system would register.
    let requestedRule targetBranchId = rule "validation.requested" targetBranchId

    /// A validation that an external system runs.
    let callback name version : Validation.Validation =
        { Name = name; Version = version; ExecutionMode = Validation.ValidationExecutionMode.AsyncCallback; RequiredForApply = true }

    /// A ValidationSet that asks for its validations when steps are updated or the PromotionSet is enqueued.
    let validationSet validations : Validation.ValidationSetDto =
        { Validation.ValidationSetDto.Default with
            ValidationSetId = Guid.NewGuid()
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            TargetBranchId = branchId
            Rules =
                [
                    {
                        EventTypes =
                            [
                                AutomationEventType.PromotionSetStepsUpdated
                                AutomationEventType.PromotionSetEnqueued
                            ]
                        BranchNameGlob = "main"
                    }
                ]
            Validations = validations
            OnBehalfOf = [ UserId "private-user" ]
        }

    /// Metadata that names the Repository and PromotionSet, as the actors stamp it.
    let metadata () =
        let properties = Dictionary<string, string>()
        properties[nameof RepositoryId] <- $"{repositoryId}"
        properties[nameof PromotionSetId] <- $"{promotionSetId}"

        {
            Timestamp = eventTime
            CorrelationId = "corr-validation"
            Principal = "private-user"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = properties
        }

    /// The event a recompute commits.
    let stepsUpdated = GraceEvent.PromotionSetEvent { Event = PromotionSetEventType.StepsUpdated([], Guid.NewGuid()); Metadata = metadata () }

    /// The event that adds the PromotionSet to the queue.
    let enqueued: GraceEvent = GraceEvent.QueueEvent { Event = PromotionQueueEventType.PromotionSetEnqueued promotionSetId; Metadata = metadata () }

    /// A hub that records every automation event. Its other members fail, because this path must not use them.
    let recordingHub (events: List<AutomationEventEnvelope>) =
        let client =
            { new IGraceClientConnection with
                member _.RegisterRepository _ = failwith "Unexpected SignalR call."
                member _.RegisterParentBranch _ _ = failwith "Unexpected SignalR call."
                member _.RegisterCurrentBranch _ _ = failwith "Unexpected SignalR call."
                member _.RegisterLibraryContent _ = failwith "Unexpected SignalR call."
                member _.NotifyRepository(_, _) = failwith "Unexpected SignalR call."
                member _.NotifyLibraryContentAvailable _ = failwith "Unexpected SignalR call."
                member _.NotifyLibraryCatalogChanged _ = failwith "Unexpected SignalR call."
                member _.NotifyParentBranchUpdated(_, _) = failwith "Unexpected SignalR call."
                member _.NotifyCurrentBranchReference _ = failwith "Unexpected SignalR call."
                member _.NotifyOnCommit(_, _, _, _) = failwith "Unexpected SignalR call."
                member _.NotifyOnCheckpoint(_, _, _, _) = failwith "Unexpected SignalR call."
                member _.NotifyOnSave(_, _, _, _) = failwith "Unexpected SignalR call."

                member _.NotifyAutomationEvent envelope =
                    events.Add envelope
                    Task.CompletedTask

                member _.ServerToClientMessage _ = failwith "Unexpected SignalR call."
            }

        let clients =
            { new IHubClients<IGraceClientConnection> with
                member _.All = failwith "A Repository event must go to the Repository's group."
                member _.AllExcept _ = client
                member _.Client _ = client
                member _.Clients _ = client
                member _.Group _ = client
                member _.GroupExcept(_, _) = client
                member _.Groups _ = client
                member _.User _ = client
                member _.Users _ = client
            }

        { new IHubContext<NotificationHub, IGraceClientConnection> with
            member _.Clients = clients
            member _.Groups = Unchecked.defaultof<IGroupManager>
        }

    /// A live PromotionSet that anyone may see.
    let publicPromotionSet =
        { PromotionSetDto.Default with
            PromotionSetId = promotionSetId
            RepositoryId = repositoryId
            Visibility = ResourceVisibility.Public
            Ownership = ResourceOwnership.ContributorOwned
        }

    /// Checks visibility against the PromotionSet `current` returns. Reading a Reference fails, because a public terminal
    /// Reference must not make a private PromotionSet eligible.
    let recheck (current: unit -> PromotionSetDto) =
        WebhookDispatch.recheckDeliverySourceWith
            {
                ReadPromotionSet = fun _ _ _ -> Task.FromResult(current ())
                ReadReference = fun _ _ _ -> failwith "A validation request must not read a Reference."
            }

    /// One simulated server: its saved rules, ValidationSets, PromotionSet, SignalR events and outbound requests.
    type Simulation(rules: WebhookRule list, validationSets: Validation.ValidationSetDto list, results: OutboundWebhookResult list) =
        let transport = RecordingTransport(results)
        let notifications = List<AutomationEventEnvelope>()

        /// The PromotionSet the actor would return now.
        member val PromotionSet = publicPromotionSet with get, set

        /// The queue that waiting deliveries go to. Without one they wait in memory.
        member val RetryQueue: RetryQueue option = Option.None with get, set

        /// The outbound requests recorded so far.
        member _.Requests = transport.Requests

        /// The SignalR events recorded so far.
        member _.Notifications = notifications.ToArray()

        /// Processes one event after a recompute has produced `attempt`.
        member this.Process(graceEvent, attempt: int option) =
            task {
                let envelope =
                    EventingPublisher.tryCreateEnvelopeWithCurrentVisibility (Some true) graceEvent
                    |> Option.get

                let resolveContext _ _ = Task.FromResult(Some(repositoryId, branchId, BranchName "main", Some promotionSetId, attempt))

                let readValidationSets _ eligible _ = Task.FromResult(validationSets |> List.filter eligible)

                let sendWebhook request =
                    WebhookDispatch.dispatchValidationRequestAsync
                        this.RetryQueue
                        NullLogger.Instance
                        configuration
                        hostEnvironment
                        transport
                        (recheck (fun () -> this.PromotionSet))
                        (List.toArray rules)
                        request
                        CancellationToken.None

                do! Subscriber.emitValidationRequestedEventsWith resolveContext readValidationSets sendWebhook (recordingHub notifications) envelope graceEvent
            }

        /// Handles one message from `queue`, as the server does for its Service Bus subscription.
        member this.DrainQueue queue =
            WebhookDispatch.drainQueueOnceAsync
                queue
                (fun _ _ -> Task.FromResult(List.toArray rules))
                NullLogger.Instance
                configuration
                hostEnvironment
                transport
                (recheck (fun () -> this.PromotionSet))
                1
                CancellationToken.None

        /// Runs the retries due by the far future.
        member this.Retry() =
            WebhookDispatch.processScheduledRetriesAsync
                (fun _ _ -> Task.FromResult(List.toArray rules))
                NullLogger.Instance
                configuration
                hostEnvironment
                transport
                (recheck (fun () -> this.PromotionSet))
                Instant.MaxValue
                10
                CancellationToken.None

    /// Reads the text of one property of a recorded body.
    let text (request: OutboundWebhookRequest) (name: string) =
        use body = JsonDocument.Parse request.PayloadJson
        body.RootElement.GetProperty(name).ToString()

/// Checks the validation.requested webhook from a simulated event to the request Grace would send.
[<NonParallelizable>]
type ValidationRequestedWebhookTests() =

    /// Deliveries are kept in memory for the whole process.
    [<SetUp>]
    member _.SetUp() = WebhookStore.clearForTests ()

    /// A receiver gets one signed request for each callback validation, and its body is enough to record a result.
    [<Test>]
    member _.``each callback validation sends one signed webhook that can be answered``() =
        task {
            let set =
                ValidationRequestedWebhookHelpers.validationSet
                    [
                        ValidationRequestedWebhookHelpers.callback "tests" "1.0"
                        ValidationRequestedWebhookHelpers.callback "lint" "2"
                    ]

            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [])
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 3)

            Assert.That(
                server.Requests
                |> Array.map (fun request -> ValidationRequestedWebhookHelpers.text request "validationName"),
                Is.EqualTo [| "tests"; "lint" |]
            )

            let request = server.Requests[0]
            Assert.That(request.Headers["x-grace-webhook-event-name"], Is.EqualTo "validation.requested")
            Assert.That(request.Headers["x-grace-webhook-event-version"], Is.EqualTo "1")
            Assert.That(request.Headers["x-grace-webhook-signature"], Does.Match "^sha256=[0-9a-f]{64}$")

            let expected =
                [
                    "eventName", "validation.requested"
                    "eventVersion", "1"
                    "eventTime", "2026-12-25T12:00:00Z"
                    "correlationId", "corr-validation"
                    "ownerId", $"{ValidationRequestedWebhookHelpers.ownerId}"
                    "organizationId", $"{ValidationRequestedWebhookHelpers.organizationId}"
                    "repositoryId", $"{ValidationRequestedWebhookHelpers.repositoryId}"
                    "targetBranchId", $"{ValidationRequestedWebhookHelpers.branchId}"
                    "targetBranchName", "main"
                    "promotionSetId", $"{ValidationRequestedWebhookHelpers.promotionSetId}"
                    "stepsComputationAttempt", "3"
                    "validationSetId", $"{set.ValidationSetId}"
                    "validationName", "tests"
                    "validationVersion", "1.0"
                    "sourceEventType", "promotionSetStepsUpdated"
                ]

            use body = JsonDocument.Parse request.PayloadJson

            let actual =
                [
                    for property in body.RootElement.EnumerateObject() -> property.Name, property.Value.ToString()
                ]

            // The whole body is compared, so a field that isn't in this list fails the test.
            Assert.That(actual, Is.EquivalentTo expected)

            let parameters =
                RecordValidationResultParameters(
                    ValidationSetId = ValidationRequestedWebhookHelpers.text request "validationSetId",
                    PromotionSetId = ValidationRequestedWebhookHelpers.text request "promotionSetId",
                    StepsComputationAttempt = int (ValidationRequestedWebhookHelpers.text request "stepsComputationAttempt"),
                    ValidationName = ValidationRequestedWebhookHelpers.text request "validationName",
                    ValidationVersion = ValidationRequestedWebhookHelpers.text request "validationVersion",
                    Status = "Pass"
                )

            let! accepted =
                ValidationResult.validationsForRecord parameters
                |> Grace.Shared.Validation.Utilities.allPass

            Assert.That(accepted, Is.True, "/validation-result/record must accept the values in the body.")
        }

    /// SignalR clients see every request with the fields they have today, whether or not a webhook is sent.
    [<Test>]
    member _.``SignalR clients still get every request``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [])

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 0)
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)

            Assert.That(server.Requests, Has.Length.EqualTo 1)

            Assert.That(server.Notifications |> Array.map (fun event -> event.EventType), Is.EqualTo(Array.create 3 AutomationEventType.ValidationRequested))

            use data = JsonDocument.Parse server.Notifications[1].DataJson

            Assert.That(
                [
                    for property in data.RootElement.EnumerateObject() -> property.Name, property.Value.ToString()
                ],
                Is.EquivalentTo
                    [
                        "validationSetId", $"{set.ValidationSetId}"
                        "promotionSetId", $"{ValidationRequestedWebhookHelpers.promotionSetId}"
                        "stepsComputationAttempt", "1"
                        "targetBranchId", $"{ValidationRequestedWebhookHelpers.branchId}"
                        "targetBranchName", "main"
                        "validationName", "tests"
                        "validationVersion", "1.0"
                        "sourceEventType", "promotionSetStepsUpdated"
                    ]
            )
        }

    /// Two events for one attempt send one webhook. The next recompute asks again.
    [<Test>]
    member _.``a repeated event sends nothing more and a new attempt sends again``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [])

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            do! server.Process(ValidationRequestedWebhookHelpers.enqueued, Some 1)
            Assert.That(server.Requests, Has.Length.EqualTo 1)

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 2)

            Assert.That(
                server.Requests
                |> Array.map (fun request -> ValidationRequestedWebhookHelpers.text request "stepsComputationAttempt"),
                Is.EqualTo [| "1"; "2" |]
            )
        }

    /// Different validations are never taken for each other, even when their names contain the key's separator.
    [<Test>]
    member _.``validations whose names contain a colon each send a webhook``() =
        task {
            let set =
                ValidationRequestedWebhookHelpers.validationSet
                    [
                        ValidationRequestedWebhookHelpers.callback "build:x64" "1"
                        ValidationRequestedWebhookHelpers.callback "build" "x64:1"
                    ]

            let other = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "build" "x64:1" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set; other ], [])
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(server.Requests, Has.Length.EqualTo 3)
        }

    /// /validation-result/record refuses attempt 0, so a request sent before the first recompute could not be answered.
    [<Test>]
    member _.``no webhook is sent before the steps have been computed``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [])
            do! server.Process(ValidationRequestedWebhookHelpers.enqueued, Some 0)
            do! server.Process(ValidationRequestedWebhookHelpers.enqueued, Option.None)
            Assert.That(server.Requests, Is.Empty)
        }

    /// A PromotionSet that isn't public now is never sent, and leaves no delivery that could be sent later.
    [<TestCase("private")>]
    [<TestCase("deleted")>]
    [<TestCase("missing")>]
    [<TestCase("other Repository")>]
    member _.``a PromotionSet that is not public is never sent``(state: string) =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [])
            let visible = server.PromotionSet

            server.PromotionSet <-
                match state with
                | "private" -> { visible with Visibility = ResourceVisibility.Private }
                | "deleted" -> { visible with DeletedAt = Some ValidationRequestedWebhookHelpers.eventTime }
                | "missing" -> PromotionSetDto.Default
                | _ -> { visible with RepositoryId = Guid.NewGuid() }

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(server.Requests, Is.Empty)
            Assert.That(WebhookStore.listDeliveries rule.Scope rule.WebhookRuleId true, Is.Empty)
        }

    /// A waiting request is sent again while its PromotionSet stays public, and stops once it doesn't.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``a retry checks that the PromotionSet is still public``(staysPublic: bool) =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None

            let server =
                ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [ OutboundWebhookResult.TransientFailure(Some 503, "receiver offline") ])

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(server.Requests, Has.Length.EqualTo 1)

            if not staysPublic then
                server.PromotionSet <- { server.PromotionSet with Visibility = ResourceVisibility.Private }

            let! retried = server.Retry()
            Assert.That(retried.DeliveredCount, Is.EqualTo(if staysPublic then 1 else 0))
            Assert.That(server.Requests, Has.Length.EqualTo(if staysPublic then 2 else 1))

            if staysPublic then
                Assert.That(server.Requests[1].PayloadJson, Is.EqualTo server.Requests[0].PayloadJson)
        }

    /// A request waiting in the retry queue survives a restart. It is sent again with the same body while its PromotionSet
    /// stays public. Once the PromotionSet is private, the message is removed and nothing is sent.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``a queued retry checks that the PromotionSet is still public``(staysPublic: bool) =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None

            let server =
                ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [ OutboundWebhookResult.TransientFailure(Some 503, "receiver offline") ])

            let waiting = Queue<byte array>()

            let queue: RetryQueue =
                {
                    Blobs = WebhookDispatchTestHelpers.noBlobs
                    Schedule =
                        fun body _ _ ->
                            waiting.Enqueue body
                            Task.CompletedTask
                    Receive =
                        fun _ ->
                            Task.FromResult(
                                Some
                                    {
                                        Body = waiting.Peek()
                                        LockedUntil = fun () -> DateTimeOffset.UtcNow.AddMinutes 1.0
                                        WaitForRenewal = fun delay token -> Task.Delay(delay, token)
                                        Renew = fun _ -> failwith "Unexpected renewal."
                                        Settle =
                                            fun replacement _ ->
                                                waiting.Dequeue() |> ignore
                                                replacement |> Option.iter (fun (body, _) -> waiting.Enqueue body)
                                                Task.CompletedTask
                                    }
                            )
                }

            server.RetryQueue <- Some queue
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(waiting, Has.Count.EqualTo 1)

            // A restart forgets every delivery that is only in memory.
            WebhookStore.clearForTests ()

            if not staysPublic then
                server.PromotionSet <- { server.PromotionSet with Visibility = ResourceVisibility.Private }

            let! retried = server.DrainQueue queue
            Assert.That(retried.DeliveredCount, Is.EqualTo(if staysPublic then 1 else 0))
            Assert.That(waiting, Is.Empty)
            Assert.That(server.Requests, Has.Length.EqualTo(if staysPublic then 2 else 1))

            if staysPublic then
                Assert.That(server.Requests[1].DeliveryId, Is.EqualTo server.Requests[0].DeliveryId)
                Assert.That(server.Requests[1].PayloadJson, Is.EqualTo server.Requests[0].PayloadJson)
        }

    /// When a retry can't be queued, the event fails so it is delivered again. SignalR clients have already heard, and the
    /// second delivery of the event queues the waiting webhook without sending it twice.
    [<Test>]
    member _.``a retry that could not be queued is queued when the event is delivered again``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None

            let server =
                ValidationRequestedWebhookHelpers.Simulation([ rule ], [ set ], [ OutboundWebhookResult.TransientFailure(Some 503, "receiver offline") ])

            let queued = List<string>()
            let mutable available = false

            server.RetryQueue <-
                Some
                    {
                        Blobs = WebhookDispatchTestHelpers.noBlobs
                        Receive = fun _ -> failwith "Unexpected receive."
                        Schedule =
                            fun body _ _ ->
                                if available then
                                    queued.Add((decodeRetry body).PayloadJson)
                                    Task.CompletedTask
                                else
                                    Task.FromException(TimeoutException())
                    }

            let deliver () = server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            let! _ = Assert.ThrowsAsync<RetryScheduleFailed>(Func<Task>(fun () -> deliver () :> Task))
            Assert.That(server.Notifications, Has.Length.EqualTo 1)

            available <- true
            do! deliver ()
            Assert.That(server.Requests, Has.Length.EqualTo 1)
            Assert.That(queued, Is.EqualTo [| server.Requests[0].PayloadJson |])
        }

    /// A rule for the receiving Branch gets the request. Rules for other Branches, Repositories and events don't.
    [<Test>]
    member _.``only a rule for this event, Repository and Branch gets the webhook``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]
            let matching = ValidationRequestedWebhookHelpers.requestedRule (Some ValidationRequestedWebhookHelpers.branchId)
            let otherBranch = ValidationRequestedWebhookHelpers.requestedRule (Some(Guid.NewGuid()))
            let otherEvent = ValidationRequestedWebhookHelpers.rule "promotion-set.applied" Option.None
            let anyBranch = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let otherRepository = { anyBranch with Scope = { anyBranch.Scope with RepositoryId = Guid.NewGuid() } }

            let server = ValidationRequestedWebhookHelpers.Simulation([ otherBranch; otherEvent; otherRepository; matching ], [ set ], [])

            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(server.Requests, Has.Length.EqualTo 1)
            Assert.That(WebhookStore.listDeliveries matching.Scope matching.WebhookRuleId true, Has.Count.EqualTo 1)
        }

    /// A ValidationSet whose Branch name pattern doesn't match the receiving Branch asks for nothing.
    [<Test>]
    member _.``a ValidationSet for another Branch name sends nothing``() =
        task {
            let set = ValidationRequestedWebhookHelpers.validationSet [ ValidationRequestedWebhookHelpers.callback "tests" "1.0" ]

            let release = { set with Rules = [ { set.Rules.Head with BranchNameGlob = "release/*" } ] }

            let rule = ValidationRequestedWebhookHelpers.requestedRule Option.None
            let server = ValidationRequestedWebhookHelpers.Simulation([ rule ], [ release ], [])
            do! server.Process(ValidationRequestedWebhookHelpers.stepsUpdated, Some 1)
            Assert.That(server.Requests, Is.Empty)
            Assert.That(server.Notifications, Is.Empty)
        }

    /// A failed rule read must fail the event so it is retried. Treating it as no rules would lose the request.
    [<Test>]
    member _.``an event that can request a validation reads the Repository's rules``() =
        task {
            let read = List<RepositoryId>()

            let failingRead repositoryId _ =
                read.Add repositoryId
                Task.FromException<WebhookRule array>(TimeoutException "rules unavailable")

            for graceEvent in
                [
                    ValidationRequestedWebhookHelpers.stepsUpdated
                    ValidationRequestedWebhookHelpers.enqueued
                ] do
                let operation = Func<Task>(fun () -> WebhookDispatch.readRulesForEvent failingRead (Some true) "corr" graceEvent :> Task)
                let! _ = Assert.ThrowsAsync<TimeoutException>(operation)
                ()

            Assert.That(read, Is.EqualTo(Array.create 2 ValidationRequestedWebhookHelpers.repositoryId))
            let! hidden = WebhookDispatch.readRulesForEvent failingRead (Some false) "corr" ValidationRequestedWebhookHelpers.stepsUpdated
            Assert.That(hidden, Is.Empty)
        }
