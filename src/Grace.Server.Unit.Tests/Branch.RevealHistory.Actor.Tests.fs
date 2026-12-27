namespace Grace.Server.Tests

open Azure.Messaging.ServiceBus
open Giraffe
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Security.Claims
open System.Threading
open System.Threading.Tasks

/// Stands in for the Service Bus topic. It refuses the given number of sends, then accepts and keeps every message.
type RecordingServiceBusSender(refusals: int) =
    inherit ServiceBusSender()

    let remaining = ref refusals
    let accepted = ConcurrentQueue<GraceEvent>()

    /// Refuses the events it answers true for, on top of the first `refusals` sends.
    member val Refuse: GraceEvent -> bool = (fun _ -> false) with get, set

    /// The events in the accepted messages, read back from each message body.
    member _.Accepted = accepted.ToArray()

    override this.SendMessageAsync(message: ServiceBusMessage, _: CancellationToken) =
        let graceEvent = message.Body.ToObjectFromJson<GraceEvent>(Grace.Shared.Constants.JsonSerializerOptions)

        if Interlocked.Decrement(&remaining.contents) >= 0
           || this.Refuse graceEvent then
            Task.FromException(ServiceBusException("The test refused the send.", ServiceBusFailureReason.ServiceCommunicationProblem))
        else
            accepted.Enqueue graceEvent
            Task.CompletedTask

/// Replaces the Service Bus senders that Grace's actors publish through.
module ServiceBusPublishers =

    /// Points Grace's two publishers, one for Reference Created events and one for every other event, at `sender` and returns
    /// a function that restores them. Each keeps its sender in a private Lazy that it fills on first use, so this fills both.
    let redirect (sender: ServiceBusSender) =
        let flags =
            System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.Static
            ||| System.Reflection.BindingFlags.Instance

        let state = typeof<Lazy<ServiceBusSender>>.GetField ("_state", flags)
        let value = typeof<Lazy<ServiceBusSender>>.GetField ("_value", flags)

        let publishers =
            [
                typeof<Grace.Actors.Services.ReferenceEventValue>, "serviceBusSender"
                typeof<Grace.Actors.Reference.ReferenceActor>, "referencePublicationSender"
            ]
            |> List.map (fun (memberOfModule, name) ->
                let publisher =
                    memberOfModule
                        .DeclaringType
                        .GetProperty(name, flags)
                        .GetValue null

                publisher, state.GetValue publisher, value.GetValue publisher)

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

        for publisher, _, _ in publishers do
            value.SetValue(publisher, sender)
            state.SetValue(publisher, null)

        fun () ->
            for publisher, previousState, previousValue in publishers do
                state.SetValue(publisher, previousState)
                value.SetValue(publisher, previousValue)

            Grace.Actors.Context.setPubSubSettings previousSettings

/// Drives Branch Reveal from the Branch grain to the subscriber that publishes the Branch's earlier References (#1521).
/// The Branch and its References are real grains over stored documents, and the subscriber lists the References through a
/// recording Cosmos container that reads those same documents. Grace's own publishers send to a recording sender.
[<NonParallelizable>]
type BranchRevealHistoryTests() =
    let ownerId = Guid.Parse("15210000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("15210000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("15210000-0000-4000-8000-000000000003")
    let branchId = Guid.Parse("15210000-0000-4000-8000-000000000004")
    let promotionSetId = Guid.Parse("15210000-0000-4000-8000-000000000005")

    /// The documents of the References a test's grains asked storage for and the test didn't supply. A new Reference is
    /// saved here, and stays here for the test's later activations.
    let newReferences = ConcurrentDictionary<ReferenceId, StoredGrainDocument<List<ReferenceEvent>>>()

    /// Prepares each new Reference's document, so a test can make its writes fail.
    let mutable prepareNewReference: StoredGrainDocument<List<ReferenceEvent>> -> unit = ignore

    /// What the Repository answers when it's read. A test starts with it Private, as after an administrator made it Private
    /// once the Branch Reveal was saved.
    let mutable readRepositoryType: unit -> RepositoryType = fun () -> RepositoryType.Private

    /// How the next call to the Branch grain's Handle fails, if it does: "before" or "after" the grain handles it, and the
    /// exception the caller of the grain gets instead of an answer.
    let mutable grainCallFails: (string * (unit -> exn)) option = None

    /// The cancellation of the next request, which its caller triggers by aborting it.
    let mutable requestAborted = CancellationToken.None

    /// The response of the last request, for a test whose request ends in an exception.
    let mutable lastResponse = Unchecked.defaultof<HttpResponse>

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
    let branchReveal = branchEventAt revealedAt (BranchEventType.Revealed("reveal-operation", true, None))

    /// Builds a Reference event stored at the given time.
    let eventAt timestamp correlationId (eventType: ReferenceEventType) : ReferenceEvent =
        { Event = eventType; Metadata = { EventMetadata.New correlationId "user:writer" with Timestamp = timestamp } }

    /// Builds the Created event of a Reference on the given Branch with the given ReferenceId.
    let createdOn
        onBranch
        (referenceId: ReferenceId)
        (visibility: ResourceVisibility)
        (referenceType: ReferenceType)
        (links: ReferenceLinkType list)
        timestamp
        =
        let createdEvent =
            eventAt
                timestamp
                $"create-{referenceId}"
                (ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    onBranch,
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

    /// Builds the Created event of a Reference on the Branch with the given ReferenceId.
    let createdAs referenceId visibility referenceType links timestamp = createdOn branchId referenceId visibility referenceType links timestamp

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

    /// Runs `body` with Grace's publishers sending to `sender`.
    let withSender sender (body: unit -> Task) =
        task {
            let restore = ServiceBusPublishers.redirect sender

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

            /// The Repository, with the visibility the test gives it.
            let repository =
                ActorTestHarness.dispatchProxy<IGatedRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { RepositoryDto.Default with RepositoryId = repositoryId; RepositoryType = readRepositoryType () })
                    | name -> failwith $"Unexpected Repository call {name}.")

            /// Answers any DirectoryVersion as a live root with the hashes the test's References carry.
            let directoryVersion (key: Guid) =
                let root =
                    { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with
                        DirectoryVersion =
                            Grace.Types.Common.DirectoryVersion.CreateWithHashes
                                key
                                ownerId
                                organizationId
                                repositoryId
                                Grace.Shared.Constants.RootDirectoryPath
                                (Sha256Hash "reveal-sha256")
                                (Blake3Hash "reveal-blake3")
                                (List<DirectoryVersionId>())
                                (List<FileVersion>())
                                0L
                    }

                ActorTestHarness.dispatchProxy<IGatedDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult root)
                    | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| root |]))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let grainId name (key: Guid) = GrainId.Create(GrainType.Create name, GrainIdKeyExtensions.CreateGuidKey key)
            let grains = ConcurrentDictionary<Type * Guid, Lazy<obj>>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            /// Activates the real grain a key names, over its stored document.
            let activate (grainInterface: Type) (key: Guid) =
                if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                    let supplied =
                        references
                        |> List.tryFind (fun (referenceId, _) -> referenceId = key)

                    let document =
                        match supplied with
                        | Some (_, document) -> document
                        | None ->
                            newReferences.GetOrAdd(
                                key,
                                (fun _ ->
                                    let document = stored []
                                    document.Document <- None
                                    prepareNewReference document
                                    document)
                            )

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
                    let gated = ActorTestHarness.turnGated<IGatedBranchActor> turns (grainId "branch" key) grain

                    box (
                        ActorTestHarness.dispatchProxy<IGatedBranchActor> (fun methodInfo arguments ->
                            match methodInfo.Name, grainCallFails with
                            | "Handle", Some (moment, failure) ->
                                grainCallFails <- None

                                box (
                                    task {
                                        if moment = "after" then
                                            let! _ = methodInfo.Invoke(gated, arguments) :?> Task<GraceResult<string>>
                                            ()

                                        return raise (failure ())
                                    }: Task<GraceResult<string>>
                                )
                            | _ -> methodInfo.Invoke(gated, arguments))
                    )
                elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                    box repository
                elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                    box (directoryVersion key)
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

                let saved =
                    [
                        for KeyValue (referenceId, document) in newReferences do
                            if document.Document.IsSome then yield referenceId, document
                    ]

                [
                    references @ saved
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

    /// Sends one Reveal to a fresh activation of the Branch with the given References, at the given time.
    let revealOver references sender branch operationId revealAllReferences correlationId principal timestamp =
        task {
            let answer = ref (Error GraceError.Default)
            let metadata = { EventMetadata.New correlationId principal with Timestamp = timestamp }

            do!
                withGrains sender branch references caughtUp (fun branchActor _ ->
                    task {
                        let! answered = branchActor.Handle (BranchCommand.Reveal(operationId, revealAllReferences)) metadata
                        answer.Value <- answered
                    }
                    :> Task)

            return answer.Value
        }

    /// Sends one Reveal to a fresh activation of a Branch that has no References.
    let reveal sender branch operationId revealAllReferences correlationId principal timestamp =
        revealOver [] sender branch operationId revealAllReferences correlationId principal timestamp

    /// The documents of the new References saved so far.
    let savedNewReferences () =
        newReferences.Values
        |> Seq.filter (fun document -> document.Document.IsSome)
        |> Seq.toList

    /// The Branch events among the events a sender accepted.
    let branchEventsIn (events: GraceEvent array) =
        events
        |> Array.choose (function
            | GraceEvent.BranchEvent branchEvent -> Some branchEvent
            | _ -> None)

    /// The References whose Created events are among the events a sender accepted. No other Reference event may be sent.
    let createdReferencesIn (events: GraceEvent array) =
        events
        |> Array.choose (function
            | GraceEvent.ReferenceEvent { Event = ReferenceEventType.Created (referenceId, _, _, _, _, _, _, _, _, _, _, _) } -> Some referenceId
            | GraceEvent.BranchEvent _ -> None
            | other -> failwith $"Unexpected event {other}.")

    /// Whether an answer is an error that tells the caller to repeat the command.
    let isRetryable (answer: GraceResult<string>) =
        match answer with
        | Error error ->
            match error.Properties.TryGetValue "IsRetryable" with
            | true, value -> string value = "true"
            | _ -> false
        | Ok _ -> false

    /// What a caller should do after a Reveal that Grace couldn't finish or confirm, exactly as they read it.
    let retryGuidance revealAllReferences =
        if revealAllReferences then
            "The Branch may already be Public. While the Repository is Public, a BranchAdmin should retry the same Reveal in the same mode, with the same choice for existing References. If the Branch is already Public, the retry still covers only the existing References created before the original Reveal and leaves out newer work."
        else
            "The Branch may already be Public. While the Repository is Public, a BranchAdmin should retry the same Reveal in the same mode, with the same choice for existing References. If the Branch is already Public, the retry keeps the original Reference and leaves out newer work."

    /// The error text of an answer, or nothing for a success.
    let errorText (answer: GraceResult<string>) =
        match answer with
        | Error error -> error.Error
        | Ok _ -> String.Empty

    /// A Branch event as Service Bus would carry it, to compare every stored field.
    let asSent (branchEvent: BranchEvent) = Grace.Shared.Utilities.serialize (GraceEvent.BranchEvent branchEvent)

    /// Makes the next `count` writes of a stored document fail before they reach storage.
    let failWrites (count: int) (document: StoredGrainDocument<List<ReferenceEvent>>) =
        let remaining = ref count

        document.BeforeCommit <-
            fun _ ->
                if Interlocked.Decrement(&remaining.contents) >= 0 then
                    raise (IOException "The storage write failed.")

    /// The Branch the request names, as a role assignment's scope.
    let branchScope = Scope.Branch(ownerId, organizationId, repositoryId, branchId)

    let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)

    /// Runs one Branch route handler with its own checks over a fresh activation of the Branch, for a caller who holds
    /// `roles` and didn't create the Branch. The real permission evaluator reads those roles, or fails to when
    /// `rolesReadable` is false.
    let requestAs
        (handler: HttpHandler)
        (sender: RecordingServiceBusSender)
        branch
        references
        (signedIn: bool)
        (roles: (Scope * string) list)
        rolesReadable
        (correlationId: string)
        =
        task {
            let caller = { PrincipalType = PrincipalType.User; PrincipalId = "reveal-caller" }

            let assignmentsAt scope =
                roles
                |> List.filter (fun (assignedScope, _) -> assignedScope = scope)
                |> List.map (fun (assignedScope, roleId) ->
                    { Principal = caller; Scope = assignedScope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = beforeReveal })
                |> Task.FromResult

            let evaluator =
                GracePermissionEvaluator(
                    (fun (scope, _) ->
                        if rolesReadable || scope <> branchScope then
                            assignmentsAt scope
                        else
                            Task.FromException<RoleAssignment list>(IOException "The roles could not be read.")),
                    (fun _ -> Task.FromResult [])
                )

            let roleReader =
                { new IBranchScopeRoleReader with
                    member _.ReadCandidatesAsync(_, _, _) =
                        roles
                        |> List.choose (fun (scope, _) ->
                            match scope with
                            | Scope.Branch (_, _, _, assignedBranchId) -> Some assignedBranchId
                            | _ -> None)
                        |> Set.ofList
                        |> Task.FromResult

                    member _.ReadAssignmentsAsync(scope, _) = assignmentsAt scope
                }

            use services =
                ServiceCollection()
                    .AddLogging()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<IGracePermissionEvaluator>(evaluator)
                    .AddSingleton<IBranchScopeRoleReader>(roleReader)
                    .AddSingleton<IClock>(EntityNotFoundAnswers.clockAt EntityNotFoundAnswers.pinnedTime)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Response.Body <- new MemoryStream()
            context.RequestAborted <- requestAborted
            lastResponse <- context.Response
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(System.Text.Encoding.UTF8.GetBytes "{}")
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- correlationId

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = $"{ownerId}"
                    OrganizationId = organizationId
                    OrganizationIdString = $"{organizationId}"
                    RepositoryId = repositoryId
                    RepositoryIdString = $"{repositoryId}"
                    BranchId = branchId
                    BranchIdString = $"{branchId}"
                    HasBranch = true
                }

            if signedIn then
                context.User <-
                    ClaimsPrincipal(
                        ClaimsIdentity(
                            [
                                Claim(PrincipalMapper.GraceUserIdClaim, caller.PrincipalId)
                            ],
                            "test"
                        )
                    )

            let answer = ref Unchecked.defaultof<WrittenAnswer>
            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory

            try
                // The permission check logs its refusals.
                Grace.Server.ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

                do!
                    withGrains sender branch references caughtUp (fun _ _ ->
                        task {
                            let! written = EntityNotFoundAnswers.run handler context
                            answer.Value <- written
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            return answer.Value
        }

    /// Sends one Reveal through the server's own checks, as `requestAs` does.
    let revealAs sender branch references signedIn roles rolesReadable revealAllReferences correlationId =
        requestAs (Grace.Server.Branch.revealBranch "operation" revealAllReferences) sender branch references signedIn roles rolesReadable correlationId

    /// Sends one Reference Reveal to the real handler, as `requestAs` does, for a caller with one role.
    let revealReferenceAs sender branch references role (referenceId: ReferenceId) correlationId =
        let handler: HttpHandler =
            fun next context ->
                let parameters =
                    Grace.Shared.Parameters.Branch.RevealReferenceParameters(ReferenceId = referenceId, OperationId = "reveal-operation", Reason = "accepted")

                context.Request.Body <- new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
                Grace.Server.Branch.RevealReference next context

        requestAs handler sender branch references true [ role ] true correlationId

    /// Forgets the new References and the Repository of the test before.
    [<SetUp>]
    member _.ForgetNewReferences() =
        newReferences.Clear()
        prepareNewReference <- ignore
        readRepositoryType <- fun () -> RepositoryType.Private
        grainCallFails <- None
        requestAborted <- CancellationToken.None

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

    /// Only a Branch Reveal that asked for existing References publishes them. A Reveal that didn't, which copies one, and the event that
    /// publishing the default Branch stores, leave them Private.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnotherBranchEventLeavesExistingReferencesPrivate(isReveal: bool) =
        task {
            let document = stored [ privateSave beforeReveal ]

            let branchEvent =
                if isReveal then
                    BranchEventType.Revealed("reveal-operation", false, Some((project (eventsOf document)).ReferenceId))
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

            let! answer = revealOver (keyed [ earlierSave ]) sender branch "operation" revealAllReferences "reveal" revealedBy revealedAt
            Assert.That(Result.isOk answer, Is.True, $"{answer}")

            let saved = savedReveals branch |> List.exactlyOne
            let delivered = branchEventsIn sender.Accepted |> Array.exactlyOne

            let source =
                if revealAllReferences then
                    None
                else
                    Some((project (eventsOf earlierSave)).ReferenceId)

            let! job, publishedByJob = deliverEventTo delivered (keyed [ earlierSave ]) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.Revealed("operation", revealAllReferences, source)))
                    Assert.That(saved.Metadata.Timestamp, Is.EqualTo revealedAt)
                    Assert.That(saved.Metadata.Principal, Is.EqualTo revealedBy)
                    Assert.That(saved.Metadata.Properties[nameof RepositoryId], Is.EqualTo $"{repositoryId}")
                    Assert.That(saved.Metadata.Properties[nameof BranchId], Is.EqualTo $"{branchId}")
                    Assert.That(asSent delivered, Is.EqualTo(asSent saved))
                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Public)
                    Assert.That(job, Is.EqualTo "Ok")
                    Assert.That(branchEventsIn publishedByJob, Is.Empty, "The Branch event is the only Reveal notification.")

                    let expectedCopies = if revealAllReferences then 0 else 1
                    Assert.That(savedNewReferences (), Has.Length.EqualTo expectedCopies)
                    Assert.That(createdReferencesIn publishedByJob, Has.Length.EqualTo expectedCopies)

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
                    Assert.That(errorText refused, Is.EqualTo $"The Reveal has not finished. {retryGuidance true}")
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
    /// that says what to do next, and nothing is sent. The repeat then saves one Reveal, or sends the one the lost reply hid with its original time.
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
                    Assert.That(isRetryable failed, Is.True, $"{failed}")
                    Assert.That(errorText failed, Is.EqualTo $"The Reveal has not finished. {retryGuidance true}")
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
                | "different choice" ->
                    branchDocumentWith ResourceVisibility.Private (earlier (BranchEventType.Revealed("operation", false, Some(Guid.NewGuid()))))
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

    /// Decision 1521G1: only BranchAdmin on this Branch reveals it. Every other caller is refused before the Branch stores an
    /// event or sends a notification, in both modes. BranchWrite isn't enough, whether it comes from the Branch, the
    /// Repository or both, and neither is BranchAdmin on another Branch. A caller who can't see the Branch gets the answer a
    /// missing Branch gives, and a permission check that can't run refuses with a retryable 503.
    [<TestCase("branch writer", false, 403);
      TestCase("branch writer", true, 403);
      TestCase("branch and repository writer", true, 403);
      TestCase("administrator of another branch", true, 403);
      TestCase("repository writer who can't see the branch", false, 404);
      TestCase("repository writer who can't see the branch", true, 404);
      TestCase("not signed in", true, 401);
      TestCase("roles can't be read", true, 503);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARevealWithoutBranchAdminStoresAndSendsNothing(caller: string, revealAllReferences: bool, expectedStatus: int) =
        task {
            let roles =
                match caller with
                | "branch writer" -> [ branchScope, "BranchWriter" ]
                | "branch and repository writer" ->
                    [
                        branchScope, "BranchWriter"
                        repositoryScope, "RepositoryContributor"
                    ]
                | "administrator of another branch" ->
                    [
                        branchScope, "BranchWriter"
                        Scope.Branch(ownerId, organizationId, repositoryId, Guid.NewGuid()), "BranchAdmin"
                    ]
                | "repository writer who can't see the branch" ->
                    [
                        repositoryScope, "RepositoryContributor"
                    ]
                | "not signed in" -> []
                | "roles can't be read" -> [ branchScope, "BranchAdmin" ]
                | other -> invalidArg (nameof caller) other

            let branch = branchDocument ()
            let before = branchEventsOf branch |> List.map asSent
            let sender = RecordingServiceBusSender 0

            let save = stored [ privateSave beforeReveal ]

            let! answer =
                revealAs sender branch (keyed [ save ]) (caller <> "not signed in") roles (caller <> "roles can't be read") revealAllReferences "reveal"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer.Status, Is.EqualTo expectedStatus, answer.Body)
                    Assert.That(branch.Writes, Is.Zero, "The Branch's stored history isn't written.")
                    Assert.That(branchEventsOf branch |> List.map asSent, Is.EqualTo before)
                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Private)
                    Assert.That(savedNewReferences (), Is.Empty, "No Reference is created.")
                    Assert.That(save.Writes, Is.Zero)
                    Assert.That(sender.Accepted, Is.Empty, "No notification is sent."))
            )
        }

    /// A caller with BranchAdmin on the Branch, granted there or through RepositoryAdmin, reveals it: the Branch saves one
    /// event with the caller's choice and sends that event once. Without the existing References, the answer names the new
    /// Public Reference and not the Private one it copies. A repeat sends the saved event again, so a BranchWriter, who can
    /// now see the Public Branch, is refused the repeat and nothing more is sent.
    [<TestCase("BranchAdmin", false);
      TestCase("BranchAdmin", true);
      TestCase("RepositoryAdmin", true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ABranchAdminRevealsAndAWriterCannotRepeatIt(role: string, revealAllReferences: bool) =
        task {
            readRepositoryType <- fun () -> RepositoryType.Public
            let adminScope = if role = "RepositoryAdmin" then repositoryScope else branchScope
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0

            let references = keyed [ stored [ privateSave beforeReveal ] ]
            let sourceId = fst references.Head

            let! revealed = revealAs sender branch references true [ adminScope, role ] true revealAllReferences "reveal"
            let sentByAdmin = sender.Accepted
            let! repeatedByWriter = revealAs sender branch references true [ branchScope, "BranchWriter" ] true revealAllReferences "repeat"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(revealed.Status, Is.EqualTo 200, revealed.Body)
                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Public)

                    Assert.That(
                        savedReveals branch
                        |> List.map (fun saved -> saved.Event),
                        Is.EqualTo [ BranchEventType.Revealed("operation", revealAllReferences, (if revealAllReferences then None else Some sourceId)) ]
                    )

                    Assert.That(
                        branchEventsIn sentByAdmin
                        |> Array.map asSent
                        |> Array.toList,
                        Is.EqualTo(savedReveals branch |> List.map asSent),
                        "The saved event is the one notification."
                    )

                    Assert.That(repeatedByWriter.Status, Is.EqualTo 403, repeatedByWriter.Body)
                    Assert.That(branch.Writes, Is.EqualTo 1)
                    Assert.That(sender.Accepted, Has.Length.EqualTo sentByAdmin.Length, "The refused repeat sends nothing.")
                    Assert.That(createdReferencesIn sentByAdmin, Has.Length.EqualTo(if revealAllReferences then 0 else 1))
                    Assert.That(revealed.Body, Does.Not.Contain $"{sourceId}")

                    for copyId in createdReferencesIn sentByAdmin do
                        Assert.That(revealed.Body, Does.Contain $"{copyId}"))
            )
        }

    /// Issue #638, decision 7: a Branch Reveal requires a Public Repository. A BranchAdmin's Reveal in a Private one is
    /// refused before the Branch stores an event or sends a notification, in both modes. A caller without BranchAdmin gets
    /// the 403 they get in a Public Repository, so the answer doesn't tell them the Repository's visibility. When the
    /// Repository can't be read, the Reveal doesn't go ahead either.
    [<TestCase("BranchAdmin", false);
      TestCase("BranchAdmin", true);
      TestCase("BranchWriter", false);
      TestCase("unreadable repository", false);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARevealOutsideAPublicRepositoryStoresAndSendsNothing(scenario: string, revealAllReferences: bool) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let save = stored [ privateSave beforeReveal ]
            let role = if scenario = "BranchWriter" then "BranchWriter" else "BranchAdmin"

            let request () = revealAs sender branch (keyed [ save ]) true [ branchScope, role ] true revealAllReferences "reveal"

            if scenario = "unreadable repository" then
                readRepositoryType <- fun () -> raise (IOException "The Repository could not be read.")

                let! failure =
                    task {
                        try
                            let! answer = request ()
                            return $"{answer.Status}"
                        with
                        | ex -> return ex.Message
                    }

                Assert.That(failure, Does.Contain "The Repository could not be read.")
            else
                let! answer = request ()
                Assert.That(answer.Status, Is.EqualTo(if role = "BranchAdmin" then 400 else 403), answer.Body)
                Assert.That(answer.Body.Contains "Public Repository", Is.EqualTo((role = "BranchAdmin")), answer.Body)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(branch.Writes, Is.Zero)
                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Private)
                    Assert.That(savedNewReferences (), Is.Empty)
                    Assert.That(save.Writes, Is.Zero)
                    Assert.That(sender.Accepted, Is.Empty))
            )
        }

    /// Service Bus refuses a default Reveal's event, and the Repository becomes Private before the caller repeats it. The
    /// repeat is refused and sends nothing. Once the Repository is Public again, a repeat finishes the copy of the Reference
    /// the Reveal named, not of the work saved since.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARepeatWaitsForThePublicRepositoryAndKeepsItsReference() =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 1
            let source = stored [ privateSave beforeReveal ]
            // The Reveal is saved at the current time, so later work is dated after that.
            let laterSave =
                stored [ privateSave (
                             Grace
                                 .Shared
                                 .Utilities
                                 .getCurrentInstant()
                                 .Plus(Duration.FromHours 1)
                         ) ]

            let request references correlationId = revealAs sender branch (keyed references) true [ branchScope, "BranchAdmin" ] true false correlationId

            readRepositoryType <- fun () -> RepositoryType.Public
            let! interrupted = request [ source ] "reveal"
            let saved = savedReveals branch |> List.map asSent

            readRepositoryType <- fun () -> RepositoryType.Private
            let! refused = request [ source; laterSave ] "repeat-private"
            let sentWhilePrivate = sender.Accepted
            let copiesWhilePrivate = savedNewReferences ()

            readRepositoryType <- fun () -> RepositoryType.Public
            let! finished = request [ source; laterSave ] "repeat-public"
            let copyDto = project (eventsOf (savedNewReferences () |> List.exactlyOne))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(interrupted.Status, Is.EqualTo 400, interrupted.Body)
                    Assert.That(interrupted.Body, Does.Contain $"The Reveal has not finished. {retryGuidance false}", "A client shows this body as is.")
                    Assert.That(saved, Has.Length.EqualTo 1)
                    Assert.That(refused.Status, Is.EqualTo 400, refused.Body)
                    Assert.That(refused.Body, Does.Contain "Public Repository")
                    Assert.That(sentWhilePrivate, Is.Empty)
                    Assert.That(copiesWhilePrivate, Is.Empty)
                    Assert.That(finished.Status, Is.EqualTo 200, finished.Body)
                    Assert.That(savedReveals branch |> List.map asSent, Is.EqualTo saved)
                    Assert.That(copyDto.DirectoryId, Is.EqualTo (project (eventsOf source)).DirectoryId)
                    Assert.That(copyDto.Visibility, Is.EqualTo ResourceVisibility.Public)
                    Assert.That(createdReferencesIn sender.Accepted, Is.EqualTo [| copyDto.ReferenceId |])

                    for document in [ source; laterSave ] do
                        Assert.That(document.Writes, Is.Zero)
                        Assert.That(visibilityOf document, Is.EqualTo ResourceVisibility.Private))
            )
        }

    /// The call to the Branch grain fails before the grain handles a Reveal, or after it saved and sent it but before its
    /// answer arrived: the silo stops, the call times out, or something other than the caller cancels it. The server can't
    /// tell which, so its 500 says the Branch may be Public and how to retry in that mode. A retry succeeds either way. If
    /// the Reveal was saved, the retry stores nothing: a default Reveal keeps its original Reference, and one of the
    /// existing References keeps its cutoff. Otherwise the retry is the first Reveal, so a default one copies the latest
    /// Reference.
    [<TestCase("before", "silo", false);
      TestCase("after", "silo", false);
      TestCase("after", "silo", true);
      TestCase("before", "timeout", true);
      TestCase("after", "timeout", false);
      TestCase("after", "cancelled elsewhere", true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ALostRevealAnswerSaysHowToRetry(moment: string, failure: string, revealAllReferences: bool) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let source = stored [ privateSave beforeReveal ]
            // The Reveal is saved at the current time, so later work is dated after that.
            let later =
                Grace
                    .Shared
                    .Utilities
                    .getCurrentInstant()
                    .Plus(Duration.FromHours 1)

            let laterSave = stored [ privateSave later ]

            let request references correlationId =
                revealAs sender branch (keyed references) true [ branchScope, "BranchAdmin" ] true revealAllReferences correlationId

            readRepositoryType <- fun () -> RepositoryType.Public

            grainCallFails <-
                Some(
                    moment,
                    fun () ->
                        match failure with
                        | "silo" -> Orleans.Runtime.SiloUnavailableException "The silo stopped." :> exn
                        | "timeout" -> TimeoutException "The call timed out."
                        | _ -> OperationCanceledException "The silo cancelled the call."
                )

            let! lost = request [ source ] "reveal"
            let savedWhenLost = savedReveals branch |> List.map asSent
            let visibilityWhenLost = branchVisibilityOf branch
            let! retried = request [ source; laterSave ] "retry"
            let error = Grace.Shared.Utilities.deserialize<GraceError> lost.Body
            let saved = savedReveals branch |> List.exactlyOne
            let! delivered, _ = deliverEventTo saved (keyed [ source; laterSave ]) caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(lost.Status, Is.EqualTo 500, lost.Body)
                    Assert.That(error.Error, Is.EqualTo $"Grace cannot tell whether the Reveal finished. {retryGuidance revealAllReferences}")
                    Assert.That(isRetryable (Error error), Is.True, lost.Body)
                    Assert.That(error.CorrelationId, Is.EqualTo "reveal")
                    Assert.That(retried.Status, Is.EqualTo 200, retried.Body)
                    Assert.That(delivered, Is.EqualTo "Ok")

                    if moment = "after" then
                        Assert.That(visibilityWhenLost, Is.EqualTo ResourceVisibility.Public)
                        Assert.That(savedWhenLost, Is.EqualTo [ asSent saved ], "The retry stores no other Reveal.")
                    else
                        Assert.That(visibilityWhenLost, Is.EqualTo ResourceVisibility.Private)
                        Assert.That(savedWhenLost, Is.Empty)

                    let expectedSource =
                        if revealAllReferences then
                            None
                        else
                            Some(
                                (project (eventsOf (if moment = "after" then source else laterSave)))
                                    .ReferenceId
                            )

                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.Revealed("operation", revealAllReferences, expectedSource)))
                    Assert.That(savedNewReferences (), Has.Length.EqualTo(if revealAllReferences then 0 else 1))
                    Assert.That(reveals source, Is.EqualTo(if revealAllReferences then 1 else 0))
                    Assert.That(visibilityOf laterSave, Is.EqualTo ResourceVisibility.Private))
            )
        }

    /// The caller aborts the request while the Branch grain handles their Reveal, and the call is cancelled. The
    /// cancellation passes through: it isn't turned into a 500, and nothing is written to the response.
    [<TestCase("before"); TestCase("after"); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ACallersCancellationIsNotAFailedReveal(moment: string) =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let references = keyed [ stored [ privateSave beforeReveal ] ]
            use aborted = new CancellationTokenSource()
            requestAborted <- aborted.Token
            readRepositoryType <- fun () -> RepositoryType.Public

            let cancellation = OperationCanceledException("The caller aborted the request.", aborted.Token)

            grainCallFails <-
                Some(
                    moment,
                    fun () ->
                        aborted.Cancel()
                        cancellation
                )

            let! outcome =
                task {
                    try
                        let! answer = revealAs sender branch references true [ branchScope, "BranchAdmin" ] true false "reveal"
                        return Ok answer
                    with
                    | ex -> return Error ex
                }

            match outcome with
            | Ok answer -> Assert.Fail $"The cancellation became a {answer.Status}: {answer.Body}"
            | Error ex -> Assert.That(ex, Is.SameAs cancellation)

            Assert.That(lastResponse.HasStarted, Is.False)
            Assert.That(lastResponse.StatusCode, Is.EqualTo 200, "No status was set.")
            Assert.That(lastResponse.Body.Length, Is.Zero)
        }

    /// Decision 1521S1: when a default Reveal answers success, one new Public Reference with the latest Reference's type and
    /// content is stored and its Created event was sent. It carries no message, PromotionSet link or Private base. The
    /// existing References get no write. The Branch keeps the base it had, even when the copied Rebase's base is Private.
    [<TestCase("save");
      TestCase("commit");
      TestCase("promotion");
      TestCase("rebase on a public base");
      TestCase("rebase on a private base");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADefaultRevealSucceedsOnceItsPublicCopyIsSaved(latest: string) =
        task {
            let baseId = Guid.NewGuid()

            let baseVisibility =
                if latest.Contains "private" then
                    ResourceVisibility.Private
                else
                    ResourceVisibility.Public

            let parentPromotion =
                stored [ createdOn (Guid.NewGuid()) baseId baseVisibility ReferenceType.Promotion [] (beforeReveal.Minus(Duration.FromHours 2)) ]

            let basedOn = [ ReferenceLinkType.BasedOn baseId ]

            let source =
                match latest with
                | "save" ->
                    stored [ privateSave beforeReveal
                             eventAt beforeReveal "add-link" (ReferenceEventType.LinkAdded(ReferenceLinkType.IncludedInPromotionSet promotionSetId)) ]
                | "commit" -> stored [ created ResourceVisibility.Private ReferenceType.Commit [] beforeReveal ]
                | "promotion" -> stored [ created ResourceVisibility.Private ReferenceType.Promotion basedOn beforeReveal ]
                | _ -> stored [ created ResourceVisibility.Private ReferenceType.Rebase basedOn beforeReveal ]

            let earlier = stored [ privateSave (beforeReveal.Minus(Duration.FromHours 1)) ]

            let references =
                keyed [ source
                        earlier
                        parentPromotion ]

            let sourceDto = project (eventsOf source)

            /// Lists only this Branch's References. The base belongs to the parent Branch.
            let listed referenceId document = if referenceId = baseId then [] else caughtUp referenceId document

            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let answer = ref (Error GraceError.Default)
            let reads = List<BranchDto>()

            let read (branchActor: Grace.Actors.Interfaces.IBranchActor) =
                task {
                    let! dto = branchActor.Get "read"
                    reads.Add dto
                }

            do!
                withGrains sender branch references listed (fun branchActor _ ->
                    task {
                        do! read branchActor
                        let metadata = { EventMetadata.New "reveal" revealedBy with Timestamp = revealedAt }
                        let! answered = branchActor.Handle (BranchCommand.Reveal("operation", false)) metadata
                        answer.Value <- answered
                        do! read branchActor
                    }
                    :> Task)

            do! withGrains sender branch references listed (fun branchActor _ -> read branchActor)

            let copyDocument = savedNewReferences () |> List.exactlyOne
            let copy = project (eventsOf copyDocument)

            let publicLinks = if latest = "promotion" || latest.Contains "public" then basedOn else []

            Assert.Multiple(
                Action (fun () ->
                    match answer.Value with
                    | Ok returnValue -> Assert.That($"{returnValue.Properties[nameof ReferenceId]}", Is.EqualTo $"{copy.ReferenceId}")
                    | Error error -> Assert.Fail $"{error}"

                    Assert.That(copy.ReferenceId, Is.Not.EqualTo sourceDto.ReferenceId)
                    Assert.That(copy.Visibility, Is.EqualTo ResourceVisibility.Public)
                    Assert.That((copy.ReferenceType, copy.DirectoryId), Is.EqualTo((sourceDto.ReferenceType, sourceDto.DirectoryId)))
                    Assert.That((copy.Sha256Hash, copy.Blake3Hash), Is.EqualTo((sourceDto.Sha256Hash, sourceDto.Blake3Hash)))
                    Assert.That((copy.BranchId, copy.RepositoryId), Is.EqualTo((branchId, repositoryId)))
                    Assert.That((copy.CreatedAt, copy.CreatedBy), Is.EqualTo((revealedAt, Some revealedBy)))
                    Assert.That(string copy.ReferenceText, Is.Empty, "The Private message isn't copied.")
                    Assert.That(copy.Links |> Seq.toList, Is.EqualTo publicLinks)

                    // The copy's Created event goes to every subscriber, so nothing in it names the Private Reference.
                    let storedCopy =
                        eventsOf copyDocument
                        |> Grace.Shared.Utilities.serialize

                    Assert.That(storedCopy, Does.Not.Contain $"{sourceDto.ReferenceId}")

                    if publicLinks.IsEmpty then
                        Assert.That(storedCopy, Does.Not.Contain $"{baseId}")

                    Assert.That(createdReferencesIn sender.Accepted, Is.EqualTo [| copy.ReferenceId |])
                    Assert.That(branchEventsIn sender.Accepted, Has.Length.EqualTo 1)

                    for document in [ source; earlier ] do
                        Assert.That(document.Writes, Is.Zero)
                        Assert.That(visibilityOf document, Is.EqualTo ResourceVisibility.Private)

                    let expectedBase = if latest = "promotion" then copy.ReferenceId else reads[0].BasedOn.ReferenceId

                    if latest.StartsWith "rebase" then Assert.That(expectedBase, Is.EqualTo baseId)

                    for after in reads |> Seq.skip 1 do
                        Assert.That(after.LatestReference.ReferenceId, Is.EqualTo copy.ReferenceId)
                        Assert.That(after.BasedOn.ReferenceId, Is.EqualTo expectedBase))
            )
        }

    /// A default Reveal is interrupted after the Branch became Public: Service Bus refuses the Branch event, the copy's
    /// write fails, its write commits but the reply is lost, or Service Bus refuses the copy's Created event. The caller
    /// isn't told it succeeded. New Private work is saved. Then the caller repeats the Reveal, or only Service Bus delivers
    /// the event the first request sent. Either one finishes the same copy of the original Reference, whatever comes after.
    /// The copy's ReferenceId is derived with BLAKE3. The expected value was computed outside Grace, with a separate BLAKE3
    /// implementation, from this test's RepositoryId, BranchId, source ReferenceId and operationId.
    [<TestCase("branch event refused", "retry");
      TestCase("copy write failed", "retry");
      TestCase("copy write failed", "delivery");
      TestCase("copy reply lost", "retry");
      TestCase("copy reply lost", "delivery");
      TestCase("created event refused", "retry");
      TestCase("created event refused", "delivery");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnInterruptedDefaultRevealFinishesTheOriginalCopy(interruption: string, finishedBy: string) =
        task {
            let branch = branchDocument ()
            let sourceId = Guid.Parse("15210000-0000-4000-8000-000000000006")
            let expectedCopyId = Guid.Parse("dd8fc51b-22c8-583f-9b00-c63f8dcd8fe5")
            let source = stored [ createdAs sourceId ResourceVisibility.Private ReferenceType.Save [] beforeReveal ]
            let sourceDto = project (eventsOf source)
            let laterSave = stored [ privateSave (revealedAt.Plus(Duration.FromHours 1)) ]
            let laterId = (project (eventsOf laterSave)).ReferenceId
            let interruptions = ref 1

            let interrupt _ =
                if
                    Interlocked.Decrement(&interruptions.contents)
                    >= 0
                then
                    raise (TimeoutException "The storage request timed out.")

            let sender = RecordingServiceBusSender(if interruption = "branch event refused" then 1 else 0)

            match interruption with
            | "copy write failed" -> prepareNewReference <- fun document -> document.BeforeCommit <- interrupt
            | "copy reply lost" -> prepareNewReference <- fun document -> document.AfterCommit <- interrupt
            | "created event refused" ->
                sender.Refuse <-
                    function
                    | GraceEvent.ReferenceEvent _ -> true
                    | _ -> false
            | _ -> ()

            let! interrupted = revealOver (keyed [ source ]) sender branch "operation" false "reveal" revealedBy revealedAt
            let sentAtFirst = sender.Accepted
            sender.Refuse <- fun _ -> false
            let saved = savedReveals branch |> List.exactlyOne
            let references = keyed [ source; laterSave ]

            /// Repeats the Reveal, and returns the References whose Created events it sent.
            let retry () =
                task {
                    let sentBefore = sender.Accepted.Length

                    let! retried = revealOver references sender branch "operation" false "repeat" revealedBy (revealedAt.Plus(Duration.FromHours 2))

                    Assert.That(Result.isOk retried, Is.True, $"{retried}")
                    return createdReferencesIn (Array.skip sentBefore sender.Accepted)
                }

            /// Delivers the saved event, and returns the References whose Created events the delivery sent.
            let deliverSaved () =
                task {
                    let! delivered, published = deliverEventTo saved references caughtUp
                    Assert.That(delivered, Is.EqualTo "Ok")
                    Assert.That(branchEventsIn published, Is.Empty)
                    return createdReferencesIn published
                }

            if finishedBy = "delivery" then
                Assert.That(branchEventsIn sentAtFirst, Has.Length.EqualTo 1, "The interrupted request sent the event the subscriber needs.")

            let! createdEvents = if finishedBy = "retry" then retry () else deliverSaved ()
            let copy = savedNewReferences () |> List.exactlyOne
            let afterFinish = eventsOf copy |> Grace.Shared.Utilities.serialize

            // Whatever arrives later changes nothing.
            let! _ = deliverSaved ()
            let! _ = retry ()
            let! _ = deliverSaved ()

            let latest = ref BranchDto.Default

            do!
                withGrains sender branch references caughtUp (fun branchActor _ ->
                    task {
                        let! read = branchActor.Get "read"
                        latest.Value <- read
                    }
                    :> Task)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(isRetryable interrupted, Is.True, $"{interrupted}")

                    // Only a Reveal that Service Bus accepted also finishes without the caller.
                    Assert.That(
                        errorText interrupted,
                        Is.EqualTo(
                            if interruption = "branch event refused" then
                                $"The Reveal has not finished. {retryGuidance false}"
                            else
                                "The Branch is Public, but its new Public Reference is not finished. Grace is also trying to finish it in the background. While the Repository is Public, a BranchAdmin can retry the same Reveal in the same mode to finish it now. The retry keeps the original Reference."
                        )
                    )

                    Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Public)
                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.Revealed("operation", false, Some sourceDto.ReferenceId)))
                    Assert.That(savedReveals branch |> List.map asSent, Is.EqualTo [ asSent saved ])

                    let copyDto = project (eventsOf copy)
                    Assert.That(savedNewReferences (), Has.Length.EqualTo 1, "Every path creates the same Reference.")
                    Assert.That(copyDto.ReferenceId, Is.EqualTo expectedCopyId, "The ID is derived with BLAKE3.")
                    Assert.That(eventsOf copy |> Grace.Shared.Utilities.serialize, Is.EqualTo afterFinish)
                    Assert.That((copyDto.DirectoryId, copyDto.Visibility), Is.EqualTo((sourceDto.DirectoryId, ResourceVisibility.Public)))
                    Assert.That(copyDto.CreatedAt, Is.EqualTo revealedAt)
                    Assert.That(createdEvents, Is.EqualTo [| copyDto.ReferenceId |], "Its Created event reached Service Bus.")

                    for document in [ source; laterSave ] do
                        Assert.That(document.Writes, Is.Zero)
                        Assert.That(visibilityOf document, Is.EqualTo ResourceVisibility.Private)

                    Assert.That(latest.Value.LatestReference.ReferenceId, Is.EqualTo laterId, "The late copy doesn't replace later work."))
            )
        }

    /// The source was deleted, or expired and was erased, before the interrupted copy was created. The caller is told there
    /// is no Public Reference, with no advice to repeat. The delivery finishes, so Service Bus doesn't keep redelivering it.
    /// Nothing is copied from later work. A copy that was already created still counts when its source is gone.
    [<TestCase(false, false);
      TestCase(true, false);
      TestCase(true, true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADefaultRevealWhoseSourceIsGoneCopiesNothingElse(erased: bool, copiedBefore: bool) =
        task {
            let branch = branchDocument ()
            let source = stored [ privateSave beforeReveal ]
            let laterSave = stored [ privateSave afterReveal ]
            let references = keyed [ source; laterSave ]
            let sender = RecordingServiceBusSender(if copiedBefore then 0 else 1)
            let! first = revealOver [ references.Head ] sender branch "operation" false "reveal" revealedBy revealedAt
            let saved = savedReveals branch |> List.exactlyOne

            source.Document <-
                if erased then
                    None
                else
                    (stored (
                        eventsOf source
                        @ [
                            eventAt afterReveal "delete" (ReferenceEventType.LogicalDeleted(true, "test"))
                        ]
                    ))
                        .Document

            let! retried = revealOver references sender branch "operation" false "repeat" revealedBy (revealedAt.Plus(Duration.FromHours 1))
            let! delivered, _ = deliverEventTo saved references caughtUp

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isOk first, Is.EqualTo copiedBefore, $"{first}")
                    Assert.That(Result.isOk retried, Is.EqualTo copiedBefore, $"{retried}")
                    Assert.That(isRetryable retried, Is.False)
                    Assert.That(delivered, Is.EqualTo "Ok")
                    Assert.That(savedNewReferences (), Has.Length.EqualTo(if copiedBefore then 1 else 0))
                    Assert.That(visibilityOf laterSave, Is.EqualTo ResourceVisibility.Private)
                    Assert.That(laterSave.Writes, Is.Zero))
            )
        }

    /// A Branch whose latest Reference is still its parent's has nothing of its own to copy, so a default Reveal is refused
    /// and the Branch stays Private.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADefaultRevealWithNothingToCopyStoresAndSendsNothing() =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let! answer = reveal sender branch "operation" false "reveal" revealedBy revealedAt

            match answer with
            | Ok _ -> Assert.Fail "The Reveal was accepted."
            | Error error -> Assert.That(error.Error, Does.Contain "no Reference of its own")

            Assert.That(branch.Writes, Is.Zero)
            Assert.That(branchVisibilityOf branch, Is.EqualTo ResourceVisibility.Private)
            Assert.That(savedNewReferences (), Is.Empty)
            Assert.That(sender.Accepted, Is.Empty)
        }

    /// Anyone who can see the Public Branch can read its events. They show the Reveal without naming the Private Reference it
    /// copied.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TheBranchEventsRouteLeavesOutTheCopiedReference() =
        task {
            let branch = branchDocument ()
            let sender = RecordingServiceBusSender 0
            let references = keyed [ stored [ privateSave beforeReveal ] ]
            let! revealed = revealOver references sender branch "operation" false "reveal" revealedBy revealedAt
            let! answer = requestAs Grace.Server.Branch.GetEvents sender branch references true [] true "read"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isOk revealed, Is.True, $"{revealed}")
                    Assert.That(asSent (savedReveals branch |> List.exactlyOne), Does.Contain $"{fst references.Head}", "The stored event names it.")
                    Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
                    Assert.That(answer.Body, Does.Contain "revealAllReferences")
                    Assert.That(answer.Body, Does.Not.Contain $"{fst references.Head}"))
            )
        }

    /// Issue #638, decision 7: a Reference Reveal requires a Public Repository. The same Private Reference on the same Public
    /// Branch is revealed in a Public Repository. In a Private one the Reveal is refused, and nothing is stored or sent.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReferenceRevealRequiresAPublicRepository(publicRepository: bool) =
        task {
            readRepositoryType <- fun () -> if publicRepository then RepositoryType.Public else RepositoryType.Private
            let branch = branchDocumentWith ResourceVisibility.Public []
            let sender = RecordingServiceBusSender 0
            let reference = stored [ created ResourceVisibility.Private ReferenceType.Promotion [] beforeReveal ]
            let references = keyed [ reference ]
            let! answer = revealReferenceAs sender branch references (repositoryScope, "RepositoryAdmin") (fst references.Head) "reveal"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(answer.Status, Is.EqualTo(if publicRepository then 200 else 400), answer.Body)
                    Assert.That(answer.Body.Contains "Reference reveal requires a Public Repository.", Is.EqualTo(not publicRepository), answer.Body)
                    Assert.That((visibilityOf reference = ResourceVisibility.Public), Is.EqualTo publicRepository)
                    Assert.That(reveals reference, Is.EqualTo(if publicRepository then 1 else 0))
                    Assert.That(sender.Accepted, Has.Length.EqualTo(if publicRepository then 1 else 0)))
            )
        }

    /// The Repository is checked last. In a Private Repository, a Reference the caller can't see still answers exactly as a
    /// missing one, and a Reveal that was already refused for its private base keeps that answer.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.APrivateRepositoryDoesNotChangeEarlierReferenceRevealRefusals() =
        task {
            readRepositoryType <- fun () -> RepositoryType.Private
            let branch = branchDocumentWith ResourceVisibility.Public []
            let sender = RecordingServiceBusSender 0
            let basedOn = stored [ created ResourceVisibility.Private ReferenceType.Promotion [] beforeReveal ]
            let basedOnId = (project (eventsOf basedOn)).ReferenceId
            let reference = stored [ created ResourceVisibility.Private ReferenceType.Promotion [ ReferenceLinkType.BasedOn basedOnId ] beforeReveal ]
            let references = keyed [ reference; basedOn ]
            let referenceId = fst references.Head
            let missingId = Guid.NewGuid()

            let! hidden = revealReferenceAs sender branch references (repositoryScope, "RepositoryContributor") referenceId "hidden"
            let! missing = revealReferenceAs sender branch references (repositoryScope, "RepositoryContributor") missingId "hidden"
            let! privateBase = revealReferenceAs sender branch references (repositoryScope, "RepositoryAdmin") referenceId "private-base"

            /// An answer without the ReferenceId the caller sent and the time.
            let comparable (answer: WrittenAnswer) (id: ReferenceId) =
                let error = Grace.Shared.Utilities.deserialize<GraceError> answer.Body

                answer.Status,
                error.Error,
                [
                    for KeyValue (key, value) in error.Properties -> key, (string value).Replace(string id, "id")
                ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(hidden.Status, Is.EqualTo 400, hidden.Body)
                    Assert.That((comparable hidden referenceId = comparable missing missingId), Is.True, $"{hidden.Body} {missing.Body}")
                    Assert.That(privateBase.Status, Is.EqualTo 400, privateBase.Body)
                    Assert.That(privateBase.Body, Does.Contain "Reference reveal cannot disclose a private BasedOn reference.")
                    Assert.That(reveals reference + reveals basedOn, Is.Zero)
                    Assert.That(sender.Accepted, Is.Empty))
            )
        }

    /// A repeat of a finished Reveal is refused while the Repository is Private, as a Branch Reveal's is. Once the Repository
    /// is Public again, the repeat succeeds without revealing the Reference twice.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARepeatedReferenceRevealWaitsForThePublicRepository() =
        task {
            let branch = branchDocumentWith ResourceVisibility.Public []
            let sender = RecordingServiceBusSender 0
            let reference = stored [ created ResourceVisibility.Private ReferenceType.Promotion [] beforeReveal ]
            let references = keyed [ reference ]
            let request correlationId = revealReferenceAs sender branch references (repositoryScope, "RepositoryAdmin") (fst references.Head) correlationId

            readRepositoryType <- fun () -> RepositoryType.Public
            let! revealed = request "reveal"
            readRepositoryType <- fun () -> RepositoryType.Private
            let! refused = request "repeat-private"
            readRepositoryType <- fun () -> RepositoryType.Public
            let! repeated = request "repeat-public"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(revealed.Status, Is.EqualTo 200, revealed.Body)
                    Assert.That(refused.Status, Is.EqualTo 400, refused.Body)
                    Assert.That(refused.Body, Does.Contain "Reference reveal requires a Public Repository.")
                    Assert.That(repeated.Status, Is.EqualTo 200, repeated.Body)
                    Assert.That(reveals reference, Is.EqualTo 1))
            )
        }
