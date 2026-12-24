namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks

/// Stands in for the Service Bus topic. It refuses the given number of sends, then accepts and keeps every message.
type RecordingServiceBusSender(refusals: int) =
    inherit ServiceBusSender()

    let remaining = ref refusals
    let accepted = ConcurrentQueue<GraceEvent>()

    /// The events in the accepted messages, read back from each message body.
    member _.Accepted = accepted.ToArray()

    override _.SendMessageAsync(message: ServiceBusMessage, _: CancellationToken) =
        if Interlocked.Decrement(&remaining.contents) >= 0 then
            Task.FromException(ServiceBusException("The test refused the send.", ServiceBusFailureReason.ServiceCommunicationProblem))
        else
            accepted.Enqueue(message.Body.ToObjectFromJson<GraceEvent>(Grace.Shared.Constants.JsonSerializerOptions))
            Task.CompletedTask

/// Drives Branch Reveal from the Branch grain to the subscriber that publishes the Branch's earlier References (#1521).
/// The Branch and its References are real grains over stored documents, and the subscriber lists the References through a
/// recording Cosmos container that reads those same documents. Grace's own publisher sends to a recording sender.
[<NonParallelizable>]
type BranchRevealHistoryTests() =
    let ownerId = Guid.Parse("15210000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("15210000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("15210000-0000-4000-8000-000000000003")
    let branchId = Guid.Parse("15210000-0000-4000-8000-000000000004")
    let promotionSetId = Guid.Parse("15210000-0000-4000-8000-000000000005")

    /// When the Branch Reveal event was saved. The fraction is finer than a millisecond, which a truncated comparison loses.
    let revealedAt =
        Instant
            .FromUtc(2026, 12, 1, 12, 0, 0)
            .PlusNanoseconds(123_456_789L)

    let revealedBy = "user:branch-owner"

    /// Builds a Branch event saved at the given time, naming its Repository and Branch as the Branch grain records them.
    let branchEventAt timestamp (eventType: BranchEventType) : BranchEvent =
        let metadata = { EventMetadata.New "branch-reveal" revealedBy with Timestamp = timestamp }
        metadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"
        metadata.Properties[ nameof BranchId ] <- $"{branchId}"
        { Event = eventType; Metadata = metadata }

    /// The saved event of a Branch Reveal that asked for the Branch's existing References.
    let branchReveal = branchEventAt revealedAt (BranchEventType.Revealed("reveal-operation", true))

    /// Builds a Reference event stored at the given time.
    let eventAt timestamp correlationId (eventType: ReferenceEventType) : ReferenceEvent =
        { Event = eventType; Metadata = { EventMetadata.New correlationId "user:writer" with Timestamp = timestamp } }

    /// Builds the Created event of a Reference on the Branch with the given ReferenceId.
    let createdAs (referenceId: ReferenceId) (visibility: ResourceVisibility) (referenceType: ReferenceType) (links: ReferenceLinkType list) timestamp =
        let createdEvent =
            eventAt
                timestamp
                $"create-{referenceId}"
                (ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    Guid.NewGuid(),
                    Sha256Hash "reveal-sha256",
                    Blake3Hash "reveal-blake3",
                    referenceType,
                    ReferenceText $"{referenceType}",
                    links,
                    System.Text.Json.Serialization.Skippable.Skip
                ))

        createdEvent.Metadata.Properties[ "InheritedVisibility" ] <- $"{visibility}"
        createdEvent.Metadata.Properties[ "InheritedOwnership" ] <- $"{ResourceOwnership.ContributorOwned}"
        createdEvent

    /// Builds the Created event of a Reference on the Branch with a new ReferenceId.
    let created visibility referenceType links timestamp = createdAs (Guid.NewGuid()) visibility referenceType links timestamp

    let privateSave = created ResourceVisibility.Private ReferenceType.Save []
    let beforeReveal = revealedAt.PlusNanoseconds(-1L)
    let afterReveal = revealedAt.PlusNanoseconds(1L)

    /// The Branch's stored document: created with the given visibility and with Save and Commit enabled, then two more
    /// events. With the Reveal that makes four, enough for the Branch to refuse a CorrelationId it already stored.
    let branchDocumentWith (visibility: ResourceVisibility) (laterEvents: BranchEvent list) =
        let metadata = EventMetadata.New "branch-created" "user:branch-owner"

        let basedOn =
            { ReferenceDto.Default with
                ReferenceId = Guid.NewGuid()
                RepositoryId = repositoryId
                ReferenceType = ReferenceType.Promotion
                Sha256Hash = Sha256Hash "based-on-sha256"
                Blake3Hash = Blake3Hash "based-on-blake3"
            }

        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn

        BranchDeleteCascadeStorage.storedDocument<BranchEvent> (
            [
                {
                    Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "revealed",
                            Guid.NewGuid(),
                            basedOn.ReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            [
                                ReferenceType.Save
                                ReferenceType.Commit
                            ],
                            visibility,
                            ResourceOwnership.ContributorOwned,
                            UserId "branch-owner"
                        )
                    Metadata = metadata
                }
                { Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "branch-renamed" "user:branch-owner" }
                { Event = BranchEventType.NameSet(BranchName "revealed"); Metadata = EventMetadata.New "branch-renamed-back" "user:branch-owner" }
            ]
            @ laterEvents
        )

    /// The stored document of a Private Branch.
    let branchDocument () = branchDocumentWith ResourceVisibility.Private []

    /// The events a stored Branch document holds now.
    let branchEventsOf (document: StoredGrainDocument<List<BranchEvent>>) = BranchDeleteCascadeStorage.storedEvents document

    /// The Branch Reveal events a stored Branch document holds.
    let savedReveals document =
        branchEventsOf document
        |> List.filter (fun branchEvent ->
            match branchEvent.Event with
            | BranchEventType.Revealed _ -> true
            | _ -> false)

    /// The visibility a new activation, or a Branch listing, reads from a stored Branch document.
    let branchVisibilityOf document =
        (Grace.Actors.Services.foldPersistedBranchEvents (branchEventsOf document))
            .Visibility

    let stored (events: ReferenceEvent list) = BranchDeleteCascadeStorage.storedDocument<ReferenceEvent> events
    let eventsOf (document: StoredGrainDocument<List<ReferenceEvent>>) = BranchDeleteCascadeStorage.storedEvents document

    /// The Reference a stored document holds now.
    let project events =
        events
        |> List.fold (fun dto referenceEvent -> ReferenceDto.UpdateDto referenceEvent dto) ReferenceDto.Default

    let visibilityOf document = (project (eventsOf document)).Visibility

    /// How many Revealed events a stored document holds.
    let reveals document =
        eventsOf document
        |> List.filter (fun referenceEvent ->
            match referenceEvent.Event with
            | ReferenceEventType.Revealed _ -> true
            | _ -> false)
        |> List.length

    /// The Cosmos row for a Reference's events.
    let row (events: ReferenceEvent list) =
        let json = System.Text.Json.JsonSerializer.Serialize({| State = List.toArray events |}, Grace.Shared.Constants.JsonSerializerOptions)

        System.Text.Json.JsonSerializer.Deserialize<Grace.Actors.Services.ReferenceEventValue>(json, Grace.Shared.Constants.JsonSerializerOptions)

    /// Hands an event to the subscriber's dispatch as Service Bus carries it: serialized, then read back.
    let deliver (graceEvent: GraceEvent) =
        task {
            let delivered =
                graceEvent
                |> Grace.Shared.Utilities.serialize
                |> Grace.Shared.Utilities.deserialize<GraceEvent>

            try
                do! Grace.Server.Notification.Subscriber.handleEvent delivered
                return "Ok"
            with
            | ex -> return ex.Message
        }

    /// Points Grace's publisher at `sender` and returns a function that restores it. The publisher keeps its sender in a
    /// private Lazy that it fills on first use, so this fills that Lazy.
    let redirectPublisher (sender: ServiceBusSender) =
        let flags =
            System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.Static
            ||| System.Reflection.BindingFlags.Instance

        let services =
            typeof<Grace.Actors.Services.ReferenceEventValue>
                .DeclaringType

        let publisher =
            services
                .GetProperty("serviceBusSender", flags)
                .GetValue null

        let state = typeof<Lazy<ServiceBusSender>>.GetField ("_state", flags)
        let value = typeof<Lazy<ServiceBusSender>>.GetField ("_value", flags)
        let previousState, previousValue = state.GetValue publisher, value.GetValue publisher
        let previousSettings = Grace.Actors.Context.pubSubSettings

        let settings =
            {
                ConnectionString = String.Empty
                FullyQualifiedNamespace = String.Empty
                TopicName = "recorded"
                SubscriptionName = "recorded"
                UseManagedIdentity = false
            }

        Grace.Actors.Context.setPubSubSettings { System = GracePubSubSystem.AzureServiceBus; AzureServiceBus = Some settings }
        value.SetValue(publisher, sender)
        state.SetValue(publisher, null)

        fun () ->
            state.SetValue(publisher, previousState)
            value.SetValue(publisher, previousValue)
            Grace.Actors.Context.setPubSubSettings previousSettings

    /// Runs `body` with Grace's publisher sending to `sender`.
    let withSender sender (body: unit -> Task) =
        task {
            let restore = redirectPublisher sender

            try
                do! body ()
            finally
                restore ()
        }
        :> Task

    /// Runs `body` against fresh activations of the Branch and the given References, with Grace publishing to `sender`.
    /// `listed` gives the events the Reference listing shows for a document, so a test can make the listing lag.
    let withGrains
        (sender: RecordingServiceBusSender)
        (branch: StoredGrainDocument<List<BranchEvent>>)
        (references: (ReferenceId * StoredGrainDocument<List<ReferenceEvent>>) list)
        (listed: ReferenceId -> StoredGrainDocument<List<ReferenceEvent>> -> ReferenceEvent list)
        (body: Grace.Actors.Interfaces.IBranchActor -> (ReferenceId -> Grace.Actors.Interfaces.IReferenceActor) -> Task)
        =
        task {

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            /// The Repository an administrator made Private after the Branch Reveal was saved.
            let repository =
                ActorTestHarness.dispatchProxy<IGatedRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { RepositoryDto.Default with RepositoryId = repositoryId; RepositoryType = RepositoryType.Private })
                    | name -> failwith $"Unexpected Repository call {name}.")

            let grainId name (key: Guid) = GrainId.Create(GrainType.Create name, GrainIdKeyExtensions.CreateGuidKey key)
            let grains = ConcurrentDictionary<Type * Guid, Lazy<obj>>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            /// Activates the real grain a key names, over its stored document.
            let activate (grainInterface: Type) (key: Guid) =
                if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                    let _, document =
                        references
                        |> List.find (fun (referenceId, _) -> referenceId = key)

                    let grain = Grace.Actors.Reference.ReferenceActor(document.Activate(), exactRelationships)
                    ActorTestHarness.attachGrain grain (grainId "reference" key) factory.Value ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    let turns = SimulatedGrainTurns($"reference-{key}", TimeSpan.FromSeconds 30.0)
                    box (ActorTestHarness.turnGated<IGatedReferenceActor> turns (grainId "reference" key) grain)
                elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                    let grain = Grace.Actors.Branch.BranchActor(branch.Activate())
                    ActorTestHarness.attachGrain grain (grainId "branch" key) factory.Value ignore

                    (grain.OnActivateAsync CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()

                    let turns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
                    box (ActorTestHarness.turnGated<IGatedBranchActor> turns (grainId "branch" key) grain)
                elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                    box repository
                else
                    failwith $"Unexpected grain {grainInterface.Name}."

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    grains
                        .GetOrAdd(
                            (grainInterface, unbox<Guid> key),
                            (fun (requested, id) -> lazy (activate requested id))
                        )
                        .Value)

            /// Lists the Branch's References of the queried types, newest first, as Cosmos orders them.
            let answer (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition) (_: Microsoft.Azure.Cosmos.QueryRequestOptions) =
                let queriedTypes = RecordedReferenceStorage.queriedTypes queryDefinition

                [
                    references
                    |> List.map (fun (referenceId, document) -> listed referenceId document)
                    |> List.filter (fun events ->
                        not events.IsEmpty
                        && (queriedTypes.Length = 0
                            || queriedTypes
                               |> Array.contains (Grace.Shared.Utilities.getDiscriminatedUnionCaseName (project events).ReferenceType)))
                    |> List.sortByDescending (fun events -> events[0].Metadata.Timestamp)
                    |> List.map (row >> box)
                    |> List.toArray
                ]

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let previousServices = Grace.Server.ApplicationContext.serviceProvider
            use services = ServiceCollection().BuildServiceProvider()

            try
                // The dispatch looks up the SignalR hub, which this test doesn't host.
                Grace.Server.ApplicationContext.serviceProvider <- services
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer (Grace.Server.Unit.Tests.RecordingReferenceContainer answer)

                do!
                    ActorTestHarness.withActorContext factory.Value (fun () ->
                        withSender sender (fun () ->
                            body (factory.Value.GetGrain<Grace.Actors.Interfaces.IBranchActor> branchId) (fun referenceId ->
                                factory.Value.GetGrain<Grace.Actors.Interfaces.IReferenceActor> referenceId)))
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                Grace.Server.ApplicationContext.serviceProvider <- previousServices
        }
        :> Task

    /// Lists what each document holds now.
    let caughtUp _ (document: StoredGrainDocument<List<ReferenceEvent>>) = if document.Document.IsSome then eventsOf document else []

    /// Pairs each stored document with the ReferenceId its Created event names.
    let keyed documents =
        documents
        |> List.map (fun document -> (project (eventsOf document)).ReferenceId, document)

    /// Delivers a Branch event once to fresh activations. Returns its answer and the events that were published meanwhile.
    let deliverEventTo branchEvent references listed =
        task {
            let answer = ref String.Empty
            let sender = RecordingServiceBusSender 0

            do!
                withGrains sender (branchDocument ()) references listed (fun _ _ ->
                    task {
                        let! delivered = deliver (GraceEvent.BranchEvent branchEvent)
                        answer.Value <- delivered
                    }
                    :> Task)

            return answer.Value, sender.Accepted
        }

    /// Delivers the Branch Reveal once to fresh activations.
    let deliverTo references listed = deliverEventTo branchReveal references listed

    /// Sends one Reveal to a fresh activation of the Branch, at the given time.
    let reveal sender branch operationId revealAllReferences correlationId principal timestamp =
        task {
            let answer = ref (Error GraceError.Default)
            let metadata = { EventMetadata.New correlationId principal with Timestamp = timestamp }

            do!
                withGrains
                    sender
                    branch
                    []
                    (fun _ _ -> [])
                    (fun branchActor _ ->
                        task {
                            let! answered = branchActor.Handle (BranchCommand.Reveal(operationId, revealAllReferences)) metadata
                            answer.Value <- answered
                        }
                        :> Task)

            return answer.Value
        }

    /// Whether an answer is an error that tells the caller to repeat the command.
    let isRetryable (answer: GraceResult<string>) =
        match answer with
        | Error error ->
            match error.Properties.TryGetValue "IsRetryable" with
            | true, value -> string value = "true"
            | _ -> false
        | Ok _ -> false

    /// A Branch event as Service Bus would carry it, to compare every stored field.
    let asSent (branchEvent: BranchEvent) = Grace.Shared.Utilities.serialize (GraceEvent.BranchEvent branchEvent)

    /// Makes the next `count` writes of a stored document fail before they reach storage.
    let failWrites (count: int) (document: StoredGrainDocument<List<ReferenceEvent>>) =
        let remaining = ref count

        document.BeforeCommit <-
            fun _ ->
                if Interlocked.Decrement(&remaining.contents) >= 0 then
                    raise (IOException "The storage write failed.")

    /// The original Created time decides the cutoff, to the nanosecond, and equality is outside it. The links stored in the
    /// Created event decide the origin, so a PromotionSet's Reference stays Private even after its link is removed. The
    /// Repository is Private by now, which doesn't stop the job.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OnlyEarlierReferencesTheBranchCreatedBecomePublic() =
        task {
            let promotion links = created ResourceVisibility.Private ReferenceType.Promotion links beforeReveal
            let includedInSet = ReferenceLinkType.IncludedInPromotionSet promotionSetId
            let terminalOfSet = ReferenceLinkType.PromotionSetTerminal promotionSetId
            let later = revealedAt.Plus(Duration.FromHours 1)

            let expectedPublic =
                [
                    "Save 1 ns earlier", stored [ privateSave beforeReveal ]
                    "direct Promotion", stored [ promotion [] ]
                    "earlier Save updated after the Branch Reveal",
                    stored [ privateSave beforeReveal
                             eventAt later "add-link" (ReferenceEventType.LinkAdded(ReferenceLinkType.BasedOn(Guid.NewGuid()))) ]
                ]

            let expectedUntouched =
                [
                    "Save at the same instant", ResourceVisibility.Private, stored [ privateSave revealedAt ]
                    "Save 1 ns later", ResourceVisibility.Private, stored [ privateSave afterReveal ]
                    "PromotionSet step", ResourceVisibility.Private, stored [ promotion [ includedInSet ] ]
                    "PromotionSet terminal",
                    ResourceVisibility.Private,
                    stored [ promotion [ includedInSet
                                         terminalOfSet ] ]
                    "PromotionSet step whose link was removed",
                    ResourceVisibility.Private,
                    stored [ promotion [ includedInSet ]
                             eventAt beforeReveal "remove-link" (ReferenceEventType.LinkRemoved includedInSet) ]
                    "deleted Save",
                    ResourceVisibility.Private,
                    stored [ privateSave beforeReveal
                             eventAt beforeReveal "delete" (ReferenceEventType.LogicalDeleted(true, "test")) ]
                    "Public Save", ResourceVisibility.Public, stored [ created ResourceVisibility.Public ReferenceType.Save [] beforeReveal ]
                ]

            let documents =
                (expectedPublic |> List.map snd)
                @ (expectedUntouched
                   |> List.map (fun (_, _, document) -> document))

            let before = documents |> List.map eventsOf
            let! answer, published = deliverTo (keyed documents) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer, Is.EqualTo "Ok")
                    Assert.That(published, Is.Empty, "The Branch Reveal's own event is the only notification.")

                    for name, document in expectedPublic do
                        Assert.That(document.Writes, Is.EqualTo 1, name)
                        Assert.That(visibilityOf document, Is.EqualTo ResourceVisibility.Public, name)
                        Assert.That((project (eventsOf document)).RevealedBy, Is.EqualTo(Some revealedBy), name)

                    for name, visibility, document in expectedUntouched do
                        Assert.That(document.Writes, Is.Zero, name)
                        Assert.That(visibilityOf document, Is.EqualTo visibility, name)

                    // Everything stored before stays as it was, the Created timestamp included.
                    for document, earlier in List.zip documents before do
                        Assert.That(
                            eventsOf document
                            |> List.truncate earlier.Length
                            |> Grace.Shared.Utilities.serialize,
                            Is.EqualTo(Grace.Shared.Utilities.serialize earlier)
                        ))
            )
        }

    /// An ordinary Reference Reveal still publishes its event. The same Reference revealed with its Branch publishes none.
    [<TestCase(false, 1); TestCase(true, 0); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OnlyAnOrdinaryRevealPublishesTheReference(withBranch: bool, expectedEvents: int) =
        task {
            let document = stored [ privateSave beforeReveal ]
            let references = keyed [ document ]

            let sender = RecordingServiceBusSender 0

            do!
                withGrains sender (branchDocument ()) references caughtUp (fun _ reference ->
                    task {
                        if withBranch then
                            let! answer = deliver (GraceEvent.BranchEvent branchReveal)
                            Assert.That(answer, Is.EqualTo "Ok")
                        else
                            let! revealed =
                                (reference (fst references.Head)).Handle
                                    (ReferenceCommand.Reveal("one-reference", "test"))
                                    (EventMetadata.New "one-reference" revealedBy)

                            Assert.That(Result.isOk revealed, Is.True, $"{revealed}")
                    }
                    :> Task)

            Assert.That(visibilityOf document, Is.EqualTo ResourceVisibility.Public)
            Assert.That(sender.Accepted, Has.Length.EqualTo expectedEvents)
        }

    /// One Reference can't be written, so the delivery fails and Service Bus sends it again, after the owner has saved new
    /// private work. The redelivery publishes only the Reference that failed. The new Save and the Reference already
    /// published get no write.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARedeliveryPublishesOnlyWhatTheFailedDeliveryLeft() =
        task {
            let failing = stored [ privateSave beforeReveal ]
            let publishedFirst = stored [ privateSave (beforeReveal.Minus(Duration.FromHours 1)) ]
            let laterSave = stored [ privateSave (revealedAt.Plus(Duration.FromHours 1)) ]
            // The command's write fails, and so does the rewrite when the subscriber reads the Reference back.
            failWrites 2 failing

            let! failed, _ = deliverTo (keyed [ failing; publishedFirst ]) caughtUp
            let visibilityAfterFailure = visibilityOf failing, visibilityOf publishedFirst

            let! redelivered, _ =
                deliverTo
                    (keyed [ failing
                             publishedFirst
                             laterSave ])
                    caughtUp

            let! duplicate, _ =
                deliverTo
                    (keyed [ failing
                             publishedFirst
                             laterSave ])
                    caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(failed, Does.Contain $"{(project (eventsOf failing)).ReferenceId}", "The failed delivery names the Reference it left Private.")
                    Assert.That(visibilityAfterFailure, Is.EqualTo((ResourceVisibility.Private, ResourceVisibility.Public)))
                    Assert.That([ redelivered; duplicate ], Is.EqualTo [ "Ok"; "Ok" ])

                    Assert.That(
                        [
                            reveals failing
                            reveals publishedFirst
                            reveals laterSave
                        ],
                        Is.EqualTo [ 1; 1; 0 ]
                    )

                    Assert.That(
                        [
                            failing.Writes
                            publishedFirst.Writes
                            laterSave.Writes
                        ],
                        Is.EqualTo [ 1; 1; 0 ]
                    )

                    Assert.That(visibilityOf laterSave, Is.EqualTo ResourceVisibility.Private))
            )
        }

    /// The caller reuses one CorrelationId for a Save and then for the Branch Reveal. The Branch accepts it, because the Save
    /// is stored on its own Reference. The job still reveals that Save once, on the first delivery or, when its write
    /// fails, on the redelivery. A Save at the cutoff and a PromotionSet's Reference stay Private under the same
    /// CorrelationId.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReferenceThatSharesTheRevealsCorrelationIdIsRevealedOnce(firstWriteFails: bool) =
        task {
            let shared = "one-caller-session"
            let sharing (event: ReferenceEvent) = stored [ { event with Metadata = { event.Metadata with CorrelationId = shared } } ]
            let sharingSave = sharing (privateSave beforeReveal)
            let ordinarySave = stored [ privateSave beforeReveal ]
            let saveAtCutoff = sharing (privateSave revealedAt)

            let promotionSetStep =
                sharing (
                    created
                        ResourceVisibility.Private
                        ReferenceType.Promotion
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ]
                        beforeReveal
                )

            let documents =
                [
                    sharingSave
                    ordinarySave
                    saveAtCutoff
                    promotionSetStep
                ]

            let createdBefore = documents |> List.map (eventsOf >> List.head)
            let sender = RecordingServiceBusSender 0
            let! answer = reveal sender (branchDocument ()) "operation" true shared revealedBy revealedAt
            Assert.That(Result.isOk answer, Is.True, $"{answer}")

            let sent =
                match sender.Accepted |> Array.exactlyOne with
                | GraceEvent.BranchEvent branchEvent -> branchEvent
                | other -> failwith $"Unexpected event {other}."

            // The command's write fails, and so does the rewrite when the subscriber reads the Reference back.
            if firstWriteFails then failWrites 2 sharingSave

            let! first, publishedFirst = deliverEventTo sent (keyed documents) caughtUp
            let afterFirst = documents |> List.map reveals
            let! second, publishedSecond = deliverEventTo sent (keyed documents) caughtUp
            let! third, publishedThird = deliverEventTo sent (keyed documents) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    if firstWriteFails then
                        Assert.That(first, Does.Contain $"{(project (eventsOf sharingSave)).ReferenceId}")
                        Assert.That(afterFirst, Is.EqualTo [ 0; 1; 0; 0 ], "The failed delivery still revealed the other Save.")
                    else
                        Assert.That(first, Is.EqualTo "Ok")
                        Assert.That(afterFirst, Is.EqualTo [ 1; 1; 0; 0 ])

                    Assert.That([ second; third ], Is.EqualTo [ "Ok"; "Ok" ])
                    Assert.That(documents |> List.map reveals, Is.EqualTo [ 1; 1; 0; 0 ])

                    Assert.That(
                        documents
                        |> List.map (fun document -> document.Writes),
                        Is.EqualTo [ 1; 1; 0; 0 ]
                    )

                    Assert.That(
                        (project (eventsOf sharingSave))
                            .LastRevealOperationId,
                        Is.EqualTo(Some "branch-reveal-operation")
                    )

                    Assert.That(
                        documents
                        |> List.map (eventsOf >> List.head)
                        |> Grace.Shared.Utilities.serialize,
                        Is.EqualTo(Grace.Shared.Utilities.serialize createdBefore),
                        "The Created events are unchanged."
                    )

                    Assert.That(
                        Array.concat [ publishedFirst
                                       publishedSecond
                                       publishedThird ],
                        Is.Empty
                    ))
            )
        }

    /// A caller's own Reveal of one Reference is still refused when it reuses a CorrelationId that Reference stored.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnOrdinaryRevealStillRefusesAStoredCorrelationId() =
        task {
            let save = privateSave beforeReveal
            let document = stored [ save ]
            let references = keyed [ document ]
            let sender = RecordingServiceBusSender 0
            let answer = ref (Ok(GraceReturnValue.Create ReferenceDto.Default String.Empty))

            do!
                withGrains sender (branchDocument ()) references caughtUp (fun _ reference ->
                    task {
                        let! answered =
                            (reference (fst references.Head)).Handle
                                (ReferenceCommand.Reveal("one-reference", "test"))
                                (EventMetadata.New save.Metadata.CorrelationId revealedBy)

                        answer.Value <- answered
                    }
                    :> Task)

            match answer.Value with
            | Ok _ -> Assert.Fail "The Reveal was accepted."
            | Error error ->
                Assert.That(
                    error.Error,
                    Is.EqualTo(
                        Grace.Shared.Validation.Errors.ReferenceError.getErrorMessage Grace.Shared.Validation.Errors.ReferenceError.DuplicateCorrelationId
                    )
                )

            Assert.That(document.Writes, Is.Zero)
            Assert.That(sender.Accepted, Is.Empty)
        }

    /// Storage commits the write and its reply is lost. The subscriber reads the Reference back, finds it Public, and
    /// finishes without a second Revealed event.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALostWriteReplyStoresOneReveal() =
        task {
            let document = stored [ privateSave beforeReveal ]
            document.EnforceEtag <- true
            let replies = ref 1

            document.AfterCommit <-
                fun _ ->
                    if Interlocked.Decrement(&replies.contents) >= 0 then
                        raise (TimeoutException "The storage reply was lost.")

            let! answer, published = deliverTo (keyed [ document ]) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer, Is.EqualTo "Ok")
                    Assert.That(reveals document, Is.EqualTo 1)
                    Assert.That(published, Is.Empty))
            )
        }

    /// The listing still shows every Reference as a live Private one. Since then this Branch Reveal published the first,
    /// its owner revealed the second alone, the third was deleted, and the fourth expired and was erased. The delivery
    /// finishes and writes nothing, so Service Bus doesn't keep redelivering it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AStaleListingFinishesWithoutWriting() =
        task {
            let documents = List.init 4 (fun _ -> stored [ privateSave beforeReveal ])
            let references = keyed documents

            let staleRows =
                references
                |> List.map (fun (referenceId, document) -> referenceId, eventsOf document)
                |> dict

            let revealedWithBranch, revealedAlone, deleted, erased = documents[0], documents[1], documents[2], documents[3]

            let! first, _ = deliverTo [ references[0] ] caughtUp

            let append (document: StoredGrainDocument<List<ReferenceEvent>>) eventType =
                document.Document <-
                    (stored (
                        eventsOf document
                        @ [
                            eventAt (revealedAt.Plus(Duration.FromHours 1)) "since-listed" eventType
                        ]
                    ))
                        .Document

            append revealedAlone (ReferenceEventType.Revealed("own-reveal", revealedBy, "alone", ResourceVisibility.Private, ResourceVisibility.Public))
            append deleted (ReferenceEventType.LogicalDeleted(true, "test"))
            erased.Document <- None

            let! answer, published = deliverTo references (fun referenceId _ -> staleRows[referenceId])

            Assert.Multiple(
                Action (fun () ->
                    Assert.That([ first; answer ], Is.EqualTo [ "Ok"; "Ok" ])

                    Assert.That(
                        documents
                        |> List.map (fun document -> document.Writes),
                        Is.EqualTo [ 1; 0; 0; 0 ]
                    )

                    Assert.That(reveals revealedWithBranch, Is.EqualTo 1)

                    Assert.That(
                        (project (eventsOf revealedAlone))
                            .LastRevealOperationId,
                        Is.EqualTo(Some "own-reveal")
                    )

                    Assert.That(visibilityOf deleted, Is.EqualTo ResourceVisibility.Private)
                    Assert.That(erased.Document.IsNone, Is.True)
                    Assert.That(published, Is.Empty))
            )
        }

    /// An active Branch holds copies of its latest References. After the job, it returns its latest Commit as Public.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TheBranchReturnsItsRevealedReferencesAsPublic() =
        task {
            let commit = stored [ created ResourceVisibility.Private ReferenceType.Commit [] beforeReveal ]
            let commitId = (project (eventsOf commit)).ReferenceId
            let before = ref BranchDto.Default
            let after = ref BranchDto.Default

            do!
                withGrains (RecordingServiceBusSender 0) (branchDocument ()) (keyed [ commit ]) caughtUp (fun branch _ ->
                    task {
                        let! read = branch.Get "before"
                        before.Value <- read
                        let! answer = deliver (GraceEvent.BranchEvent branchReveal)
                        Assert.That(answer, Is.EqualTo "Ok")
                        let! read = branch.Get "after"
                        after.Value <- read
                    }
                    :> Task)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        (before.Value.LatestCommit.ReferenceId, before.Value.LatestCommit.Visibility),
                        Is.EqualTo((commitId, ResourceVisibility.Private))
                    )

                    Assert.That((after.Value.LatestCommit.ReferenceId, after.Value.LatestCommit.Visibility), Is.EqualTo((commitId, ResourceVisibility.Public))))
            )
        }

    /// A Commit is revealed, alone or with its Branch, and is then the Reference updated last. The Branch's latest
    /// Reference stays the one created last, and the higher ReferenceId when the Commit and the Save were created at the
    /// same instant. The active Branch, the same Branch after an exact retry of the Commit, a new activation, and a new
    /// activation whose first request is that retry all answer the same.
    [<TestCase(false, "10000000-1521-4000-8000-000000000001", 2L, false);
      TestCase(false, "10000000-1521-4000-8000-000000000001", 0L, false);
      TestCase(false, "f0000000-1521-4000-8000-000000000001", 0L, true);
      TestCase(true, "10000000-1521-4000-8000-000000000001", 2L, false);
      TestCase(true, "10000000-1521-4000-8000-000000000001", 0L, false);
      TestCase(true, "f0000000-1521-4000-8000-000000000001", 0L, true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TheLatestReferenceStaysTheOneCreatedLast(withBranch: bool, commitIdentity: string, saveNanosecondsLater: int64, commitIsLatest: bool) =
        task {
            let commitId = Guid.Parse commitIdentity
            let saveId = Guid.Parse "80000000-1521-4000-8000-000000000001"
            let commit = stored [ createdAs commitId ResourceVisibility.Private ReferenceType.Commit [] beforeReveal ]
            let save = stored [ createdAs saveId ResourceVisibility.Private ReferenceType.Save [] (beforeReveal.PlusNanoseconds saveNanosecondsLater) ]
            let documents = [ commit; save ]
            let createdBefore = documents |> List.map (eventsOf >> List.head)
            let branch = branchDocument ()
            let answers = List<string * BranchDto>()

            let get (branchActor: Grace.Actors.Interfaces.IBranchActor) step =
                task {
                    let! read = branchActor.Get step
                    answers.Add((step, read))
                }

            /// Sends the Branch the same Commit command again, as a caller whose first answer was lost does.
            let retryCommit (branchActor: Grace.Actors.Interfaces.IBranchActor) correlationId =
                task {
                    let dto = project (eventsOf commit)

                    let! retried =
                        branchActor.Handle
                            (BranchCommand.Commit(commitId, dto.DirectoryId, dto.Sha256Hash, dto.Blake3Hash, dto.ReferenceText, None))
                            (EventMetadata.New correlationId revealedBy)

                    Assert.That(Result.isOk retried, Is.True, $"{retried}")
                }

            do!
                withGrains (RecordingServiceBusSender 0) branch (keyed documents) caughtUp (fun branchActor reference ->
                    task {
                        do! get branchActor "before the Reveal"

                        if withBranch then
                            let! answer = deliver (GraceEvent.BranchEvent branchReveal)
                            Assert.That(answer, Is.EqualTo "Ok")
                        else
                            let! revealed =
                                (reference commitId).Handle (ReferenceCommand.Reveal("one-reference", "test")) (EventMetadata.New "one-reference" revealedBy)

                            Assert.That(Result.isOk revealed, Is.True, $"{revealed}")

                        do! get branchActor "after the Reveal"
                        do! retryCommit branchActor "retry-active"
                        do! get branchActor "after the retry"
                    }
                    :> Task)

            do! withGrains (RecordingServiceBusSender 0) branch (keyed documents) caughtUp (fun branchActor _ -> get branchActor "new activation")

            do!
                withGrains (RecordingServiceBusSender 0) branch (keyed documents) caughtUp (fun branchActor _ ->
                    task {
                        do! retryCommit branchActor "retry-new-activation"
                        do! get branchActor "retry on a new activation"
                    }
                    :> Task)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answers, Has.Count.EqualTo 5)

                    for step, answer in answers do
                        Assert.That(answer.LatestReference.ReferenceId, Is.EqualTo(if commitIsLatest then commitId else saveId), step)
                        Assert.That((answer.LatestCommit.ReferenceId, answer.LatestSave.ReferenceId), Is.EqualTo((commitId, saveId)), step)
                        Assert.That(answer.BasedOn.ReferenceId, Is.EqualTo((snd answers[0]).BasedOn.ReferenceId), step)

                        // An ordinary Reveal of a Commit doesn't tell the active Branch, which learns it at its next rebuild.
                        let knowsTheReveal =
                            step <> "before the Reveal"
                            && (withBranch || step <> "after the Reveal")

                        if knowsTheReveal then
                            Assert.That(answer.LatestCommit.Visibility, Is.EqualTo ResourceVisibility.Public, step)

                    Assert.That(reveals commit, Is.EqualTo 1)
                    Assert.That(commit.Writes, Is.EqualTo 1, "Only the Reveal wrote the Commit.")
                    Assert.That(branch.Writes, Is.Zero)

                    Assert.That(
                        documents
                        |> List.map (eventsOf >> List.head)
                        |> Grace.Shared.Utilities.serialize,
                        Is.EqualTo(Grace.Shared.Utilities.serialize createdBefore),
                        "The Created events are unchanged."
                    ))
            )
        }

    /// An active Branch returned a Commit as its latest Reference. The next rebuild's query omits it, after an exact retry
    /// moved the Commit slot to an older, revealed Commit, or while the query returns another Commit created at the same
    /// instant. The Branch still returns the same latest Reference, and once the query catches up its slot does too.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnActiveBranchKeepsItsLatestReferenceWhileTheQueryLags(retryOlder: bool) =
        task {
            let otherId = Guid.Parse "10000000-1521-4000-8000-000000000001"
            let latestId = Guid.Parse "80000000-1521-4000-8000-000000000001"
            let createdSecond = if retryOlder then afterReveal else beforeReveal
            let other = stored [ createdAs otherId ResourceVisibility.Private ReferenceType.Commit [] beforeReveal ]
            let latest = stored [ createdAs latestId ResourceVisibility.Private ReferenceType.Commit [] createdSecond ]
            let lagging = ref false

            let listed referenceId document =
                if lagging.Value && referenceId = latestId then
                    []
                else
                    caughtUp referenceId document

            let answers = List<ReferenceId * ReferenceId>()

            do!
                withGrains (RecordingServiceBusSender 0) (branchDocument ()) (keyed [ other; latest ]) listed (fun branch reference ->
                    task {
                        let get step =
                            task {
                                let! read = branch.Get step
                                answers.Add((read.LatestReference.ReferenceId, read.LatestCommit.ReferenceId))
                            }

                        do! get "before"
                        lagging.Value <- true

                        if retryOlder then
                            let! revealed =
                                (reference otherId).Handle (ReferenceCommand.Reveal("one-reference", "test")) (EventMetadata.New "one-reference" revealedBy)

                            Assert.That(Result.isOk revealed, Is.True, $"{revealed}")
                            let dto = project (eventsOf other)

                            let! retried =
                                branch.Handle
                                    (BranchCommand.Commit(otherId, dto.DirectoryId, dto.Sha256Hash, dto.Blake3Hash, dto.ReferenceText, None))
                                    (EventMetadata.New "retry-older" revealedBy)

                            Assert.That(Result.isOk retried, Is.True, $"{retried}")
                        else
                            do! branch.MarkForRecompute "rebuild-lagging"

                        do! get "lagging"
                        do! branch.MarkForRecompute "rebuild-lagging-again"
                        do! get "still lagging"
                        lagging.Value <- false
                        do! branch.MarkForRecompute "rebuild-caught-up"
                        do! get "caught up"
                    }
                    :> Task)

            Assert.That(
                answers,
                Is.EqualTo [ (latestId, latestId)
                             (latestId, otherId)
                             (latestId, otherId)
                             (latestId, latestId) ]
            )

            Assert.That(latest.Writes, Is.Zero)
        }

    /// Only a Branch Reveal that asked for existing References publishes them. A Reveal that didn't, and the event that
    /// publishing the default Branch stores, leave them Private.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherBranchEventLeavesExistingReferencesPrivate(isReveal: bool) =
        task {
            let document = stored [ privateSave beforeReveal ]

            let branchEvent =
                if isReveal then
                    BranchEventType.Revealed("reveal-operation", false)
                else
                    BranchEventType.VisibilitySet ResourceVisibility.Public

            let! answer, _ = deliverEventTo (branchEventAt revealedAt branchEvent) (keyed [ document ]) caughtUp
            Assert.That(reveals document, Is.Zero, "This event reveals no Reference.")

            let! control, _ = deliverTo (keyed [ document ]) caughtUp

            Assert.That([ answer; control ], Is.EqualTo [ "Ok"; "Ok" ])
            Assert.That(reveals document, Is.EqualTo 1, "Only the Reveal that asked for existing References revealed this one.")

            Assert.That(
                (project (eventsOf document))
                    .LastRevealOperationId,
                Is.EqualTo(Some "branch-reveal-reveal-operation")
            )
        }

    /// A Branch Reveal saves one event with everything the background job needs, and sends that same event. A new
    /// activation and the Branch listing read the Branch as Public. Delivering the sent event publishes the earlier
    /// Reference only when the Reveal asked for it.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ABranchRevealSavesAndSendsOneEvent(revealAllReferences: bool) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let earlierSave = stored [ privateSave beforeReveal ]

            let! answer = reveal sender branch "operation" revealAllReferences "reveal" revealedBy revealedAt
            Assert.That(Result.isOk answer, Is.True, $"{answer}")

            let saved = savedReveals branch |> List.exactlyOne
            let sent = sender.Accepted |> Array.exactlyOne

            let delivered =
                match sent with
                | GraceEvent.BranchEvent branchEvent -> branchEvent
                | other -> failwith $"Unexpected event {other}."

            let! job, publishedByJob = deliverEventTo delivered (keyed [ earlierSave ]) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.Revealed("operation", revealAllReferences)))
                    Assert.That(saved.Metadata.Timestamp, Is.EqualTo revealedAt)
                    Assert.That(saved.Metadata.Principal, Is.EqualTo revealedBy)
                    Assert.That(saved.Metadata.Properties[nameof RepositoryId], Is.EqualTo $"{repositoryId}")
                    Assert.That(saved.Metadata.Properties[nameof BranchId], Is.EqualTo $"{branchId}")
                    Assert.That(asSent delivered, Is.EqualTo(asSent saved))
                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Public)
                    Assert.That(job, Is.EqualTo "Ok")
                    Assert.That(publishedByJob, Is.Empty, "The Branch event is the only notification.")

                    Assert.That(
                        visibilityOf earlierSave,
                        Is.EqualTo(
                            if revealAllReferences then
                                ResourceVisibility.Public
                            else
                                ResourceVisibility.Private
                        )
                    ))
            )
        }

    /// Service Bus refuses the event after the Branch saved it, so the job hasn't started and the caller is told to repeat
    /// the Reveal. An hour later a repeat sends the saved event again, unchanged, whether it reuses the first request's
    /// CorrelationId, has a new one, or is a new request with its own operationId and caller. The original cutoff still
    /// applies, so a Save made in between stays Private.
    [<TestCase("operation", "reveal", "user:branch-owner");
      TestCase("operation", "repeat", "user:branch-owner");
      TestCase("another-operation", "repeat", "user:another-owner");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARepeatedRevealSendsTheSavedEventAgain(operationId: string, correlationId: string, principal: string) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 1
            let earlierSave = stored [ privateSave beforeReveal ]
            let laterSave = stored [ privateSave afterReveal ]

            let! refused = reveal sender branch "operation" true "reveal" revealedBy revealedAt
            let saved = savedReveals branch |> List.exactlyOne
            let acceptedAtFirst = sender.Accepted
            let hourLater = revealedAt.Plus(Duration.FromHours 1)

            let! repeated = reveal sender branch operationId true correlationId principal hourLater
            let! repeatedAgain = reveal sender branch operationId true correlationId principal hourLater

            let sent =
                sender.Accepted
                |> Array.map (function
                    | GraceEvent.BranchEvent branchEvent -> branchEvent
                    | other -> failwith $"Unexpected event {other}.")

            let references = keyed [ earlierSave; laterSave ]
            let jobs = List<string>()

            for branchEvent in sent do
                let! job, _ = deliverEventTo branchEvent references caughtUp
                jobs.Add job

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(isRetryable refused, Is.True, $"{refused}")
                    Assert.That(acceptedAtFirst, Is.Empty)
                    Assert.That(Result.isOk repeated, Is.True, $"{repeated}")
                    Assert.That(Result.isOk repeatedAgain, Is.True, $"{repeatedAgain}")

                    match repeated with
                    | Ok returnValue ->
                        Assert.That(returnValue.CorrelationId, Is.EqualTo correlationId, "The answer belongs to the repeated request.")
                        Assert.That(returnValue.Properties["OperationId"], Is.EqualTo "operation", "The answer names the saved operation.")
                    | Error _ -> ()

                    Assert.That(savedReveals branch |> List.map asSent, Is.EqualTo [ asSent saved ], "The repeat stores nothing.")

                    Assert.That(
                        sent |> Array.map asSent,
                        Is.EqualTo [| asSent saved
                                      asSent saved |]
                    )

                    Assert.That(jobs, Is.EqualTo [ "Ok"; "Ok" ])

                    Assert.That(
                        [
                            reveals earlierSave
                            reveals laterSave
                        ],
                        Is.EqualTo [ 1; 0 ]
                    ))
            )
        }

    /// The Branch's write fails before it commits, or commits and its reply is lost. Either way the caller gets an error
    /// and nothing is sent. The repeat then saves one Reveal, or sends the one the lost reply hid with its original time.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedBranchWriteIsSafeToRepeat(committed: bool) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let failures = ref 1

            let fail _ =
                if Interlocked.Decrement(&failures.contents) >= 0 then
                    raise (TimeoutException "The storage request timed out.")

            if committed then branch.AfterCommit <- fail else branch.BeforeCommit <- fail

            let! failed = reveal sender branch "operation" true "reveal" revealedBy revealedAt
            let sentAfterFailure = sender.Accepted
            let visibilityAfterFailure = branchVisibilityOf branch
            let hourLater = revealedAt.Plus(Duration.FromHours 1)
            let! repeated = reveal sender branch "operation" true "repeat" revealedBy hourLater

            let visibilityExpected, timestampExpected =
                if committed then
                    ResourceVisibility.Public, revealedAt
                else
                    ResourceVisibility.Private, hourLater

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isError failed, Is.True, $"{failed}")
                    Assert.That(sentAfterFailure, Is.Empty)
                    Assert.That(visibilityAfterFailure, Is.EqualTo visibilityExpected)
                    Assert.That(Result.isOk repeated, Is.True, $"{repeated}")
                    Assert.That(sender.Accepted, Has.Length.EqualTo 1)

                    Assert.That(
                        savedReveals branch
                        |> List.map (fun saved -> saved.Metadata.Timestamp),
                        Is.EqualTo [ timestampExpected ]
                    ))
            )
        }

    /// A Reveal that can't be carried out stores nothing and sends nothing: one without an operationId, one for a Branch
    /// that is deleted or already Public, and one that asks for something else than the Branch's saved Reveal did.
    [<TestCase("no operationId", "operationId is required");
      TestCase("deleted", "Deleted");
      TestCase("public", "already Public");
      TestCase("different choice", "already revealed");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARefusedRevealStoresAndSendsNothing(scenario: string, expectedError: string) =
        task {
            let earlier eventType = [ branchEventAt beforeReveal eventType ]

            let branch =
                match scenario with
                | "deleted" -> branchDocumentWith ResourceVisibility.Private (earlier (BranchEventType.LogicalDeleted(false, "test", false, None)))
                | "public" -> branchDocumentWith ResourceVisibility.Public []
                | "different choice" -> branchDocumentWith ResourceVisibility.Private (earlier (BranchEventType.Revealed("operation", false)))
                | _ -> branchDocument ()

            let before = branchEventsOf branch |> List.map asSent
            let sender = RecordingServiceBusSender 0
            let operationId = if scenario = "no operationId" then " " else "operation"
            let! answer = reveal sender branch operationId true "reveal" revealedBy revealedAt

            match answer with
            | Ok _ -> Assert.Fail "The Reveal was accepted."
            | Error error -> Assert.That(error.Error, Does.Contain expectedError)

            Assert.That(branchEventsOf branch |> List.map asSent, Is.EqualTo before)
            Assert.That(sender.Accepted, Is.Empty)
        }
