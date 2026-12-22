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
                let state = ActorTestHarness.fromCosmosGrainDocument<ResizeArray<PromotionSetEvent>> document

                let storage =
                    ActorTestHarness.dispatchProxy<IPersistentState<ResizeArray<PromotionSetEvent>>> (fun methodInfo _ ->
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

    /// Match the system principal and actor metadata sent by Notification.Server.
    let notification (id: Guid) correlation =
        let metadata = EventMetadata.New correlation Constants.GraceSystemUser
        metadata.Properties[ "ActorId" ] <- string id
        metadata

    /// A failed dequeue must never let an automatic notification reopen an applied set.
    [<TestCase(false, "Succeeded")>]
    [<TestCase(true, "Succeeded")>]
    [<TestCase(false, "Running")>]
    [<TestCase(false, "Ready")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AutomaticRetryPreservesAppliedHistory(loseReply: bool, status: string) =
        let mutable queue = Unchecked.defaultof<IPromotionQueueActor>

        let factory =
            ActorTestHarness.grainFactory (fun kind _ ->
                Assert.That(kind, Is.EqualTo(typeof<IPromotionQueueActor>), "Applied must be checked before looking up the next terminal.")
                box queue)

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let a, b, c, branch, terminal = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                let metadata id = EventMetadata.New id "tester"
                let q id event : PromotionQueueEvent = { Event = event; Metadata = metadata id }

                let queues =
                    stored [ q "init" (Initialized(branch, PromotionQueue.Default.PolicySnapshotId))
                             q "first" (PromotionSetEnqueued c)
                             q "enqueue" (PromotionSetEnqueued a)
                             q "apply" (PromotionSetEnqueued b) ]

                let e id event : PromotionSetEvent = { Event = event; Metadata = metadata id }

                let sets =
                    stored [ e
                                 "create"
                                 (Created(
                                     a,
                                     Guid.NewGuid(),
                                     Guid.NewGuid(),
                                     Guid.NewGuid(),
                                     branch,
                                     ResourceVisibility.Public,
                                     ResourceOwnership.RepositoryOwned,
                                     Option.None
                                 ))
                             e "input" (StepsUpdated([], Guid.NewGuid()))
                             e "apply" ApplyStarted
                             e "apply" (Applied terminal)
                             if status <> "Succeeded" then e "old" (RecomputeStarted terminal)
                             if status = "Ready" then e "old" (StepsUpdated([], terminal)) ]

                /// Reconstruct both actors without carrying over their in-memory projections.
                let restart () =
                    task {
                        let qa = Grace.Actors.PromotionQueue.PromotionQueueActor(queues.Activate())
                        let sa = Grace.Actors.PromotionSet.PromotionSetActor(sets.Activate())
                        ActorTestHarness.attachGrain qa (GrainId.Create("promotionqueue", string branch)) factory ignore
                        ActorTestHarness.attachGrain sa (GrainId.Create("promotionset", string a)) factory ignore
                        do! qa.OnActivateAsync CancellationToken.None
                        do! sa.OnActivateAsync CancellationToken.None
                        queue <- qa
                        return sa :> IPromotionSetActor
                    }

                let! actor = restart ()
                let! rejected = queue.Handle (PromotionQueueCommand.Dequeue a) (metadata "apply")
                Assert.That(Result.isError rejected, Is.True)
                let! before = queue.Get "before"
                Assert.That(before.PromotionSetIds, Is.EqualTo([ c; a; b ]))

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

                if loseReply then
                    queues.AfterCommit <- fun _ -> failwith "Lost dequeue acknowledgement"

                let automatic = PromotionSetCommand.RecomputeStepsIfStale(Some $"Target branch advanced to terminal promotion {terminal}.")

                let! result = actor.Handle automatic (notification a $"apply-recompute-{a:N}")
                Assert.That(queues.Writes, Is.EqualTo(1))
                Assert.That(Result.isError result, Is.EqualTo(loseReply))
                queues.AfterCommit <- ignore
                let! reactivated = restart ()
                let! retry = reactivated.Handle automatic (notification a "fresh")
                Assert.That(Result.isOk retry, Is.True)
                let! after = queue.Get "after"
                Assert.That(after.PromotionSetIds, Is.EqualTo([ c; b ]))
                Assert.That(queues.Writes, Is.EqualTo(1))
                Assert.That(sets.Writes, Is.Zero)
                let! dto = reactivated.Get "after"
                Assert.That(string dto.Status, Is.EqualTo(status))
            })

    /// A terminal notification alone must still follow the ordinary recompute path.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.TerminalWithoutAppliedDoesNotDequeue() =
        let mutable reads = 0

        let branch =
            ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo _ ->
                Assert.That(methodInfo.Name, Is.EqualTo("Get"))
                reads <- reads + 1
                box (System.Threading.Tasks.Task.FromResult Grace.Types.Branch.BranchDto.Default))

        let factory =
            ActorTestHarness.grainFactory (fun kind _ ->
                Assert.That(kind, Is.EqualTo(typeof<IBranchActor>))

                box (
                    ActorTestHarness.turnGated<IPromotionLookupBranch>
                        (SimulatedGrainTurns("branch", TimeSpan.FromSeconds 5.0))
                        (GrainId.Create("branch", string (Guid.NewGuid())))
                        branch
                ))

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let a = Guid.NewGuid()
                let e event : PromotionSetEvent = { Event = event; Metadata = EventMetadata.New "prior" "tester" }

                let sets =
                    stored [ e (
                                 Created(
                                     a,
                                     Guid.NewGuid(),
                                     Guid.NewGuid(),
                                     Guid.NewGuid(),
                                     Guid.NewGuid(),
                                     ResourceVisibility.Public,
                                     ResourceOwnership.RepositoryOwned,
                                     Option.None
                                 )
                             )
                             e (StepsUpdated([], Guid.Empty))
                             e ApplyStarted ]

                let actor = Grace.Actors.PromotionSet.PromotionSetActor(sets.Activate())
                ActorTestHarness.attachGrain actor (GrainId.Create("promotionset", string a)) factory ignore
                do! actor.OnActivateAsync CancellationToken.None

                let! result =
                    (actor :> IPromotionSetActor).Handle
                        (PromotionSetCommand.RecomputeStepsIfStale(Some $"Target branch advanced to terminal promotion {Guid.NewGuid()}."))
                        (notification a "notify")

                Assert.That(Result.isOk result, Is.True)
                Assert.That(reads, Is.EqualTo(1))
                Assert.That(sets.Writes, Is.Zero)
            })
