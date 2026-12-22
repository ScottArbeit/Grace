namespace Grace.Server.Tests

open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Serialization
open Orleans.Serialization.Invocation
open Orleans.Serialization.NodaTime
open System

/// Checks both directions of the PromotionSet actor call without starting a silo.
type PromotionSetVisibilitySerializationTests() =
    let assembly = Reflection.Assembly.Load("Grace.Orleans.CodeGen")

    /// Find the generated request by actor method without depending on Orleans' generated method hash.
    let createRequest () =
        assembly.GetTypes()
        |> Array.filter (fun t -> t.Name.StartsWith("Invokable_IPromotionSetActor_", StringComparison.Ordinal))
        |> Array.map (fun t -> Activator.CreateInstance(t) :?> IInvokable)
        |> Array.find (fun request -> request.GetMethodName() = "CreatePromotionSet")

    /// A default case can survive even when Orleans loses the union tag. Exercise each case independently.
    [<Test>]
    member _.CreatePromotionSetAndDtoPreserveVisibilityAndOwnership() =
        let services = ServiceCollection()

        services.AddSerializer (fun builder ->
            builder.AddAssembly(assembly) |> ignore
            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun t ->
                        not (String.IsNullOrEmpty t.Namespace)
                        && t.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        use provider = services.BuildServiceProvider()
        let serializer = provider.GetRequiredService<Serializer>()
        let copier = provider.GetRequiredService<DeepCopier>()

        /// Exercise the binary path separately from the in-process copy.
        let roundTrip (value: 'T) = serializer.Deserialize<'T>(serializer.SerializeToArray<'T>(value))

        use scope = Assert.EnterMultipleScope()

        for visibility in
            [
                ResourceVisibility.Private
                ResourceVisibility.Public
            ] do
            for ownership in
                [
                    ResourceOwnership.RepositoryOwned
                    ResourceOwnership.ContributorOwned
                ] do
                use request = createRequest ()
                request.SetArgument(5, visibility)
                request.SetArgument(6, ownership)
                request.SetArgument(8, EventMetadata.New "offline" "contributor")
                let dto = { PromotionSetDto.Default with Visibility = visibility; Ownership = ownership }

                for path, result in
                    [
                        "copy", copier.Copy request
                        "binary", roundTrip request
                    ] do
                    Assert.That(result.GetArgument(5), Is.EqualTo(visibility), $"CreatePromotionSet {path} visibility")
                    Assert.That(result.GetArgument(6), Is.EqualTo(ownership), $"CreatePromotionSet {path} ownership")

                for path, result in
                    [
                        "copy", copier.Copy dto
                        "binary", roundTrip dto
                    ] do
                    Assert.That(result.Visibility, Is.EqualTo(visibility), $"PromotionSetDto {path} visibility")
                    Assert.That(result.Ownership, Is.EqualTo(ownership), $"PromotionSetDto {path} ownership")

namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open Orleans.Runtime
open Orleans.Serialization
open System
open System.Text.Json
open System.Threading

/// Exercises the PromotionSet Get response from event replay through Orleans and API serialization.
type PromotionSetSerializationTests() =

    /// A blocked recomputation retains the previous steps and adds a failure reason.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GetPreservesPromotionIdentitiesAndComputationResult(blocked: bool) =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Get should not call another grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let id = Guid.NewGuid()
                let terminal = Guid.NewGuid()
                let pointer = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }

                let step =
                    {
                        StepId = Guid.NewGuid()
                        Order = 0
                        OriginalPromotion = pointer
                        OriginalBasePromotionReferenceId = Guid.NewGuid()
                        OriginalBaseDirectoryVersionId = Guid.NewGuid()
                        ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
                        AppliedDirectoryVersionId = Guid.NewGuid()
                        ConflictSummaryArtifactId = Option.None
                        ConflictStatus = NoConflicts
                    }

                let events = ResizeArray<PromotionSetEvent>()
                let append event = events.Add({ Event = event; Metadata = EventMetadata.New "get" "tester" })

                append (
                    Created(
                        id,
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Grace.Types.Visibility.ResourceVisibility.Private,
                        Grace.Types.Visibility.ResourceOwnership.ContributorOwned,
                        Option.None
                    )
                )

                append (InputPromotionsUpdated [ pointer ])
                append (StepsUpdated([ step ], terminal))

                let report = Guid.NewGuid()

                // Every case, so a reason that loses its step or numbers in the stored grain document fails here.
                let reasons =
                    [
                        BinaryConflictRequiresOverrideContent
                        BinaryConflictRequiresManualOverride
                        ConflictsNotAllowedByPolicy step.StepId
                        ModelResolutionFailed step.StepId
                        ModelResolutionReturnedNoContent step.StepId
                        ModelResolutionReturnedNoProposal step.StepId
                        ConfidenceBelowThreshold(step.StepId, 0.25, 0.9)
                    ]

                if blocked then
                    append (RecomputeStarted(Guid.NewGuid()))

                    for reason in reasons do
                        append (PromotionSetEventType.Blocked(reason, Some report))

                let document = ActorTestHarness.toCosmosGrainDocument events
                let state = ActorTestHarness.fromCosmosGrainDocument<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>> document

                // Histories written before receiving roots existed must replay without inferring a root.
                for item in state do
                    Assert.That(
                        item.ReceivingDirectoryVersionId,
                        Is.EqualTo(
                            System.Text.Json.Serialization.Skippable<DirectoryVersionId>
                                .Skip
                        )
                    )

                let storage =
                    ActorTestHarness.dispatchProxy<IPersistentState<ResizeArray<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>> (fun methodInfo _ ->
                        match methodInfo.Name with
                        | "get_RecordExists" -> box true
                        | "get_State" -> box state
                        | name -> failwith $"Unexpected storage call {name}.")

                let actor = Grace.Actors.PromotionSet.PromotionSetActor(storage)
                ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string id)) factory ignore
                do! actor.OnActivateAsync CancellationToken.None
                let! dto = (actor :> IPromotionSetActor).Get "get"
                Assert.That(dto.PromotionSetId, Is.EqualTo(id))
                Assert.That(dto.Steps, Is.EqualTo([ step ]))
                Assert.That(dto.Status, Is.EqualTo(if blocked then PromotionSetStatus.Blocked else Ready))
                Assert.That(dto.StepsComputationStatus, Is.EqualTo(if blocked then ComputeFailed else Computed))

                if blocked then
                    let! history = (actor :> IPromotionSetActor).GetEvents "get"
                    Assert.That(history.Count, Is.EqualTo(events.Count))

                    for index, reason in List.indexed reasons do
                        Assert.That(history[index + 4].Event, Is.EqualTo(PromotionSetEventType.Blocked(reason, Some report)))

                    // The DTO shows the last Blocked reason as its sentence, with no file path or provider text to carry.
                    Assert.That(dto.StepsComputationError, Is.EqualTo(Some $"Conflict confidence 0.25 is below threshold 0.90 at step {step.StepId}."))

                use services = CounterOrleansSerialization.productionServices ()
                let copier = services.GetRequiredService<DeepCopier>()
                let wire = CounterOrleansSerialization.roundTrip services dto

                for path, result in
                    [
                        "copy", copier.Copy dto
                        "wire", wire
                    ] do
                    Assert.That(result, Is.EqualTo(dto), path)
                    let json = JsonSerializer.Serialize(GraceReturnValue.Create result "get", Constants.JsonSerializerOptions)
                    let response = JsonSerializer.Deserialize<GraceReturnValue<PromotionSetDto>>(json, Constants.JsonSerializerOptions)
                    Assert.That(response.ReturnValue, Is.EqualTo(dto), path)
            })

open Grace.Types.Queue
open Grace.Types.Visibility

/// Supplies Orleans identity for the terminal lookup control.
type IPromotionLookupBranch =
    inherit IBranchActor
    inherit Orleans.IGrainBase

/// Replays both persisted histories at the boundary between Applied and dequeue.
type PromotionSetQueueRecoveryTests() =
    /// Each activation reads the last committed Cosmos document.
    let stored (events: 'T list) =
        let document =
            StoredGrainDocument<ResizeArray<'T>>(
                (ActorTestHarness.toCosmosGrainDocument >> box),
                (unbox<string>
                 >> ActorTestHarness.fromCosmosGrainDocument),
                fun () -> ResizeArray()
            )

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (ResizeArray events)))
        document.EnforceEtag <- true
        document

    /// Only a request from the queue itself can retire its activation between dispatches.
    [<TestCase("Rejected", "Succeeded")>]
    [<TestCase("LostReply", "Succeeded")>]
    [<TestCase("Acknowledged", "Succeeded")>]
    [<TestCase("Acknowledged", "Running")>]
    [<TestCase("Acknowledged", "Ready")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AutomaticRetryPreservesAppliedHistory(outcome: string, status: string) =
        let a, b, c, branch, terminal, repository = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let mutable queue = Unchecked.defaultof<IPromotionQueueActor>
        let actors = Collections.Generic.Dictionary<Guid, IPromotionSetActor>()
        let dispatched = ResizeArray<Guid>()
        let mutable reads = 0

        let lookup =
            ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
                Assert.That(methodInfo.Name, Is.EqualTo("Get"))
                reads <- reads + 1
                box (System.Threading.Tasks.Task.FromResult Grace.Types.Branch.BranchDto.Default))

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IPromotionQueueActor>
                   && key.Equals branch then
                    box queue
                elif kind = typeof<IPromotionSetActor> then
                    let id = unbox<Guid> key
                    dispatched.Add id
                    box actors[id]
                elif kind = typeof<IBranchActor> && key.Equals branch then
                    box (
                        ActorTestHarness.turnGated<IPromotionLookupBranch>
                            (SimulatedGrainTurns("branch", TimeSpan.FromSeconds 5.0))
                            (GrainId.Create("branch", string branch))
                            lookup
                    )
                else
                    failwith $"Unexpected lookup {kind} {key}")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let metadata id = EventMetadata.New id "tester"
                let q id event : PromotionQueueEvent = { Event = event; Metadata = metadata id }

                let queues =
                    stored [ q "init" (Initialized(branch, PromotionQueue.Default.PolicySnapshotId))
                             q "enqueue" (PromotionSetEnqueued a)
                             q "apply" (PromotionSetEnqueued b)
                             q "last" (PromotionSetEnqueued c) ]

                let mutable retired = false

                let activateQueue () =
                    task {
                        let qa = Grace.Actors.PromotionQueue.PromotionQueueActor(queues.Activate())
                        ActorTestHarness.attachGrain qa (GrainId.Create("promotionqueue", string branch)) factory (fun () -> retired <- true)
                        do! qa.OnActivateAsync CancellationToken.None
                        queue <- qa
                    }

                do! activateQueue ()

                let e id event : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                    { Event = event; Metadata = metadata id; ReceivingDirectoryVersionId = System.Text.Json.Serialization.Skippable.Skip }

                let documents =
                    [
                        for id in [ a; b; c ] ->
                            id,
                            stored [ e
                                         "create"
                                         (Created(
                                             id,
                                             Guid.NewGuid(),
                                             Guid.NewGuid(),
                                             repository,
                                             branch,
                                             ResourceVisibility.Public,
                                             ResourceOwnership.RepositoryOwned,
                                             Option.None
                                         ))
                                     e "input" (StepsUpdated([], Guid.Empty))
                                     if id = a then
                                         e "apply" ApplyStarted
                                         e "apply" (Applied terminal)
                                         if status <> "Succeeded" then e "old" (RecomputeStarted terminal)
                                         if status = "Ready" then e "old" (StepsUpdated([], terminal)) ]
                    ]

                for id, document in documents do
                    let sa = Grace.Actors.PromotionSet.PromotionSetActor(document.Activate())
                    ActorTestHarness.attachGrain sa (GrainId.Create("promotionset", string id)) factory ignore
                    do! sa.OnActivateAsync CancellationToken.None
                    actors.Add(id, sa)

                let actor = actors[a]
                let! rejected = queue.Handle (PromotionQueueCommand.Dequeue a) (metadata "apply")
                Assert.That(Result.isError rejected, Is.True)
                let! before = queue.Get "before"
                Assert.That(before.PromotionSetIds, Is.EqualTo([ a; b; c ]))

                if status = "Succeeded" then
                    let! repeat = actor.Handle (PromotionSetCommand.Apply []) (metadata "repeat")

                    match repeat with
                    | Error error -> Assert.That(error.Error, Is.EqualTo("PromotionSet has already been applied successfully."))
                    | Ok _ -> Assert.Fail("Repeat Apply unexpectedly succeeded.")

                if status = "Running" then
                    let! manual = actor.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "manual" Constants.GraceSystemUser)

                    match manual with
                    | Error error -> Assert.That(error.Error, Is.EqualTo("PromotionSet steps are already computing."))
                    | Ok _ -> Assert.Fail("Explicit recompute unexpectedly cleaned the queue.")

                Assert.That(queues.Writes, Is.Zero)

                let dispatch correlation =
                    Grace.Server.Notification.Subscriber.triggerQueuedPromotionSetRecompute
                        repository
                        branch
                        $"Target branch advanced to terminal promotion {terminal}."
                        correlation

                if outcome = "Rejected" then
                    queues.BeforeCommit <- fun _ -> failwith "Rejected dequeue"

                if outcome = "LostReply" then
                    queues.AfterCommit <- fun _ -> failwith "Lost dequeue acknowledgement"

                do! dispatch "notify"
                Assert.That(dispatched, Is.EqualTo([ a; b; c ]), "Dispatch must continue after A.")
                Assert.That(reads, Is.EqualTo(2), "Only B and C should check the terminal.")
                Assert.That(queues.Writes, Is.EqualTo(if outcome = "Rejected" then 0 else 1))
                queues.BeforeCommit <- ignore
                queues.AfterCommit <- ignore
                dispatched.Clear()
                if retired then do! activateQueue ()

                // Redeliver a rejected command with its original correlation. A later notification
                // with a new correlation exposes an activation still holding a stale ETag.
                do! dispatch (if outcome = "Rejected" then "notify" else "fresh")
                let! after = queue.Get "after"
                Assert.That(queues.RejectedWrites, Is.Zero, "Live notification retried with a stale ETag.")
                Assert.That(after.PromotionSetIds, Is.EqualTo([ b; c ]), "Live retry must remove A and preserve B/C order.")
                Assert.That(dispatched, Is.EqualTo(if outcome = "Rejected" then [ a; b; c ] else [ b; c ]))
                Assert.That(reads, Is.EqualTo(4))
                Assert.That(retired, Is.EqualTo(outcome <> "Acknowledged"))
                Assert.That(queues.Writes, Is.EqualTo(1))
                let! history = queue.GetEvents "history"
                Assert.That(history.Count, Is.EqualTo(5), "A rejected event must not leak into the next write.")

                for _, document in documents do
                    Assert.That(document.Writes, Is.Zero)

                let! dto = actor.Get "after"
                Assert.That(string dto.Status, Is.EqualTo(status))
            })
