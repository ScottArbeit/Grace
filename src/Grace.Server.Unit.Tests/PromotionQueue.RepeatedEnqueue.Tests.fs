namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Common
open Grace.Shared.Parameters.Queue
open Grace.Shared.Parameters.Review
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Policy
open Grace.Types.PromotionSet
open Grace.Types.Queue
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Issue #1735: a PromotionSet is in a Branch's PromotionQueue at most once, whichever route adds it.
///
/// Real: the Enqueue, Dequeue, Status and RetryCandidate handlers, the caller's permission check, and the PromotionQueue
/// grain over a stored document that enforces ETags. Events go through Grace's own publisher to a recording sender.
/// Substituted: the PromotionSet grains, which accept every recompute. Any Policy grain lookup fails.
[<NonParallelizable>]
type PromotionQueueRepeatedEnqueueTests() =
    let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let branchId, first, second = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let otherBranchId, otherPromotionSet = Guid.NewGuid(), Guid.NewGuid()

    /// Runs `body` with a way to call a handler, the stored events, the published events and a way to restart the grain.
    let withQueueExpecting
        (expectedStatus: int)
        (body:
            (HttpHandler -> CommonParameters -> Task<string>)
                -> (unit -> PromotionQueueEventType list)
                -> (unit -> PromotionQueueEventType list)
                -> (unit -> Task)
                -> IPromotionQueueActor
                -> Task)
        =
        task {
            let document =
                StoredGrainDocument<List<PromotionQueueEvent>>(
                    (ActorTestHarness.toCosmosGrainDocument >> box),
                    (unbox<string> >> ActorTestHarness.fromCosmosGrainDocument),
                    (fun () -> List<PromotionQueueEvent>())
                )

            document.EnforceEtag <- true
            let sender = RecordingServiceBusSender 0
            let mutable queue = Unchecked.defaultof<IPromotionQueueActor>

            let promotionSet (promotionSetId: PromotionSetId) =
                let dto =
                    { PromotionSetDto.Default with
                        PromotionSetId = promotionSetId
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        TargetBranchId = if promotionSetId = otherPromotionSet then otherBranchId else branchId
                        Visibility = ResourceVisibility.Public
                        Ownership = ResourceOwnership.RepositoryOwned
                    }

                ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult true)
                    | "Get" -> box (Task.FromResult dto)
                    | "Recompute" ->
                        let result: GraceResult<string> = Ok(GraceReturnValue.Create "Recomputed." (arguments[1] :?> EventMetadata).CorrelationId)
                        box (Task.FromResult result)
                    | name -> failwith $"Unexpected PromotionSet call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    let key = unbox<Guid> key

                    if grain = typeof<IPromotionQueueActor> && key = branchId then
                        box queue
                    elif
                        grain = typeof<IPromotionSetActor>
                        && (key = first || key = second || key = otherPromotionSet)
                    then
                        box (promotionSet key)
                    else
                        failwith $"Unexpected grain {grain.Name} {key}.")

            /// Starts a new activation from the stored document.
            let activate () : Task =
                task {
                    let grain = Grace.Actors.PromotionQueue.PromotionQueueActor(document.Activate())
                    ActorTestHarness.attachGrain grain (GrainId.Create("promotionqueue", string branchId)) factory ignore
                    do! grain.OnActivateAsync CancellationToken.None
                    queue <- grain
                }

            /// Sends one request with its own CorrelationId and checks the expected HTTP status.
            let send (handler: HttpHandler) (parameters: CommonParameters) =
                task {
                    let scope = Scope.Repository(ownerId, organizationId, repositoryId)
                    let context = EntityNotFoundAnswers.createContext [ EntityNotFoundAnswers.assignment scope "RepositoryAdmin" ]
                    let correlationId = generateCorrelationId ()
                    parameters.CorrelationId <- correlationId
                    context.Items[Constants.CorrelationId] <- correlationId

                    context.Items[nameof GraceIds] <-
                        { GraceIds.Default with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                            HasOwner = true
                            HasOrganization = true
                            HasRepository = true
                        }

                    context.Request.Method <- "POST"
                    context.Request.Path <- PathString "/queue-test"
                    context.Request.ContentType <- "application/json"
                    let json = System.Text.Json.JsonSerializer.Serialize(parameters, parameters.GetType(), Constants.JsonSerializerOptions)
                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes json)
                    let! answer = EntityNotFoundAnswers.run handler context
                    Assert.That(answer.Status, Is.EqualTo expectedStatus, answer.Body)
                    return answer.Body
                }

            let stored () =
                match document.Document with
                | Option.Some json ->
                    ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>>(unbox<string> json)
                    |> Seq.map (fun queueEvent -> queueEvent.Event)
                    |> Seq.toList
                | Option.None -> []

            let published () =
                sender.Accepted
                |> Seq.map (function
                    | GraceEvent.QueueEvent queueEvent -> queueEvent.Event
                    | other -> failwith $"Unexpected published event {other}.")
                |> Seq.toList

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
                        Grace.Server.ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                        let restore = ServiceBusPublishers.redirect sender

                        try
                            do! activate ()
                            do! body send stored published activate queue
                        finally
                            restore ()
                            Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
                    })
        }
        :> Task

    /// Runs a sequence of successful requests against one in-memory queue.
    let withQueue body = withQueueExpecting 200 body

    /// The Enqueue request, which also initializes a queue that was never set up.
    let enqueue promotionSetId = EnqueueParameters(TargetBranchId = string branchId, PromotionSetId = string promotionSetId)

    /// The queued PromotionSets that `grace queue status` reports.
    let status (send: HttpHandler -> CommonParameters -> Task<string>) =
        task {
            let! body = send Grace.Server.Queue.Status (QueueStatusParameters(TargetBranchId = string branchId))

            return (deserialize<GraceReturnValue<PromotionQueue>> body).ReturnValue.PromotionSetIds
        }

    /// The operations `grace candidate retry` reports for one PromotionSet.
    let retry (send: HttpHandler -> CommonParameters -> Task<string>) (promotionSetId: PromotionSetId) =
        task {
            let! body = send Grace.Server.Review.RetryCandidate (CandidateProjectionParameters(CandidateId = string promotionSetId))

            return (deserialize<GraceReturnValue<CandidateActionResult>> body).ReturnValue.AppliedOperations
        }

    let initialized = Initialized(branchId, PolicySnapshotId "")

    /// Checks the queue that status reports, and that the same events were stored and published. Every check reports, and
    /// comparing %A text makes a failure show both lists.
    let check
        (queued: PromotionSetId list)
        (expectedQueue: PromotionSetId list)
        (stored: PromotionQueueEventType list)
        (published: PromotionQueueEventType list)
        (expectedEvents: PromotionQueueEventType list)
        =
        use _ = Assert.EnterMultipleScope()
        Assert.That($"%A{queued}", Is.EqualTo $"%A{expectedQueue}", "queue")
        Assert.That($"%A{stored}", Is.EqualTo $"%A{expectedEvents}", "stored events")
        Assert.That($"%A{published}", Is.EqualTo $"%A{expectedEvents}", "published events")

    /// A visible PromotionSet for another Branch must leave the requested queue uninitialized.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnqueueForAnotherBranchLeavesQueueUninitialized() =
        withQueueExpecting 400 (fun send stored published _ queue ->
            task {
                let! body = send Grace.Server.Queue.Enqueue (enqueue otherPromotionSet)
                Assert.That(body, Does.Contain("The PromotionSet belongs to a different Branch."))
                let! exists = queue.Exists "read"
                Assert.That(exists, Is.False)
                Assert.That(stored (), Is.Empty)
                Assert.That(published (), Is.Empty)
            })

    /// Two first requests can both reach initialization before either enqueues. Replay the serialized grain turns.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterleavedFirstEnqueuesInitializeOnceAndKeepBothPromotionSets() =
        withQueue (fun _ stored published _ queue ->
            task {
                let metadata id = EventMetadata.New id "test"
                let! a = queue.InitializeForRoute branchId "" (metadata "a:initialize")
                let! b = queue.InitializeForRoute branchId "" (metadata "b:initialize")
                let! firstResult = queue.EnqueueForRoute first (metadata "a")
                let! secondResult = queue.EnqueueForRoute second (metadata "b")

                for result in [ a; b; firstResult; secondResult ] do
                    Assert.That(Result.isOk result, Is.True, $"%A{result}")

                let! current = queue.Get "read"

                check
                    current.PromotionSetIds
                    [ first; second ]
                    (stored ())
                    (published ())
                    [ initialized; PromotionSetEnqueued first; PromotionSetEnqueued second ]
            })

    /// A second enqueue succeeds without a second entry or event, and a dequeued PromotionSet can be enqueued again.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RepeatedEnqueueKeepsOneEntryUntilDequeued() =
        withQueue (fun send stored published restart _ ->
            task {
                let! _ = send Grace.Server.Queue.Enqueue (enqueue first)
                let! _ = send Grace.Server.Queue.Enqueue (enqueue second)
                let! repeated = send Grace.Server.Queue.Enqueue (enqueue first)
                do! restart ()
                let! _ = send Grace.Server.Queue.Enqueue (enqueue first)

                let once = [ initialized; PromotionSetEnqueued first; PromotionSetEnqueued second ]

                let! queued = status send
                check queued [ first; second ] (stored ()) (published ()) once

                Assert.That((deserialize<GraceReturnValue<string>> repeated).ReturnValue, Is.EqualTo "The PromotionSet is already queued.")

                let! _ = send Grace.Server.Queue.Dequeue (PromotionSetActionParameters(TargetBranchId = string branchId, PromotionSetId = string first))

                let! _ = send Grace.Server.Queue.Enqueue (enqueue first)

                let again = once @ [ PromotionSetDequeued first; PromotionSetEnqueued first ]

                let! requeued = status send
                check requeued [ second; first ] (stored ()) (published ()) again
            })

    /// Retrying a queued PromotionSet succeeds and leaves the queue, its events and its order alone.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CandidateRetryLeavesQueuedPromotionSetInPlace() =
        withQueue (fun send stored published _ _ ->
            task {
                let! _ = send Grace.Server.Queue.Enqueue (enqueue first)
                let! _ = send Grace.Server.Queue.Enqueue (enqueue second)
                let! _ = retry send first

                let once = [ initialized; PromotionSetEnqueued first; PromotionSetEnqueued second ]

                let! queued = status send
                check queued [ first; second ] (stored ()) (published ()) once
            })

    /// One retry sets up a missing queue and adds the PromotionSet to it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CandidateRetryInitializesMissingQueueAndEnqueues() =
        withQueue (fun send stored published _ _ ->
            task {
                let! operations = retry send first

                Assert.That(operations, Is.EqualTo [ "PromotionSet.RecomputeStepsIfStale"; "Queue.Initialize"; "Queue.Enqueue" ])

                let! queued = status send

                check queued [ first ] (stored ()) (published ()) [ initialized; PromotionSetEnqueued first ]
            })
