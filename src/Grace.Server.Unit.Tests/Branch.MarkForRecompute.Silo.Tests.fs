namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Queue
open Grace.Types.Reference
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Configuration
open Orleans.Hosting
open Orleans.Runtime
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open Orleans.Storage
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Net
open System.Net.Sockets
open System.Reflection
open System.Threading
open System.Threading.Tasks

/// A PromotionQueue grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedQueueActor =
    inherit IPromotionQueueActor
    inherit IGrainBase

/// Grain storage for the in-process silo: one JSON document per grain, written with Grace's JSON options.
/// `BeforeWrite` runs before each write commits; throwing there models a write that never reached storage.
type SiloGrainStorage() =
    let documents = ConcurrentDictionary<GrainId, string>()

    /// Runs before each write commits.
    member val BeforeWrite: GrainId -> unit = ignore with get, set

    /// Stores `state` as the grain's committed document.
    member _.Seed<'T>(grainId: GrainId, state: 'T) = documents[grainId] <- serialize state

    /// The grain's committed document, if any.
    member _.Stored<'T>(grainId: GrainId) =
        match documents.TryGetValue grainId with
        | true, json -> Some(deserialize<'T> json)
        | _ -> Option.None

    interface IGrainStorage with
        member _.ReadStateAsync<'T>(_stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            match documents.TryGetValue grainId with
            | true, json ->
                grainState.State <- deserialize<'T> json
                grainState.RecordExists <- true
                grainState.ETag <- "stored"
            | _ ->
                grainState.State <- Activator.CreateInstance<'T>()
                grainState.RecordExists <- false
                grainState.ETag <- null

            Task.CompletedTask

        member this.WriteStateAsync<'T>(_stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            try
                this.BeforeWrite grainId
                documents[grainId] <- serialize grainState.State
                grainState.RecordExists <- true
                grainState.ETag <- "stored"
                Task.CompletedTask
            with
            | ex -> Task.FromException ex

        member _.ClearStateAsync<'T>(_stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            documents.TryRemove grainId |> ignore
            grainState.RecordExists <- false
            grainState.ETag <- null
            Task.CompletedTask

/// One Orleans 10 silo in the test process that hosts the real Branch and PromotionSet grains, so the Orleans runtime,
/// not a simulation, decides which request may run while another is suspended. Its response timeout stands in for
/// production's 60 s. `Incoming` and `Outgoing` see every grain call the silo dispatches or sends.
type InProcessSilo private (host: IHost, storage: SiloGrainStorage) =

    /// Runs around each call a hosted grain receives.
    static member val Incoming: Func<IIncomingGrainCallContext, Task> = Func<_, _>(fun context -> context.Invoke()) with get, set

    /// Runs around each call the silo sends.
    static member val Outgoing: Func<IOutgoingGrainCallContext, Task> = Func<_, _>(fun context -> context.Invoke()) with get, set

    /// The hosted grains' storage.
    member _.Storage = storage

    /// The silo's grain factory.
    member _.GrainFactory = host.Services.GetRequiredService<IGrainFactory>()

    /// The same activation context the production host exposes to scheduling predicates.
    member _.GrainContextAccessor = host.Services.GetRequiredService<IGrainContextAccessor>()

    /// Starts a single-node localhost silo whose calls time out after `responseTimeout`.
    static member Start(responseTimeout: TimeSpan) =
        task {
            let freePort () =
                use slot = new TcpListener(IPAddress.Loopback, 0)
                slot.Start()
                (slot.LocalEndpoint :?> IPEndPoint).Port

            let siloPort = freePort ()
            let gatewayPort = freePort ()
            let clusterId = $"mark-interleave-{Guid.NewGuid():N}"
            let storage = SiloGrainStorage()
            let builder = Host.CreateEmptyApplicationBuilder(HostApplicationBuilderSettings())

            builder.UseOrleans (fun silo ->
                silo
                    .UseLocalhostClustering(siloPort, gatewayPort, IPEndPoint(IPAddress.Loopback, siloPort), clusterId, clusterId)
                    .Configure<EndpointOptions>(fun (options: EndpointOptions) ->
                        options.AdvertisedIPAddress <- IPAddress.Loopback
                        options.SiloListeningEndpoint <- IPEndPoint(IPAddress.Loopback, siloPort)
                        options.GatewayListeningEndpoint <- IPEndPoint(IPAddress.Loopback, gatewayPort))
                    .Configure<SiloMessagingOptions>(fun (options: SiloMessagingOptions) -> options.ResponseTimeout <- responseTimeout)
                    .AddIncomingGrainCallFilter(IncomingGrainCallFilterDelegate(fun context -> InProcessSilo.Incoming.Invoke context))
                    .AddOutgoingGrainCallFilter(OutgoingGrainCallFilterDelegate(fun context -> InProcessSilo.Outgoing.Invoke context))
                |> ignore

                silo.Services.AddKeyedSingleton<IGrainStorage>(Grace.Shared.Constants.GraceActorStorage, storage :> IGrainStorage)
                |> ignore

                silo.Services.AddSerializer (fun serializer ->
                    serializer.AddAssembly(typeof<BranchDto>.Assembly)
                    |> ignore

                    serializer.AddAssembly(Assembly.Load("Grace.Orleans.CodeGen"))
                    |> ignore

                    serializer.AddNodaTimeSerializers() |> ignore

                    serializer.AddJsonSerializer(
                        isSupported =
                            (fun candidateType ->
                                not (String.IsNullOrEmpty candidateType.Namespace)
                                && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                        jsonSerializerOptions = Grace.Shared.Constants.JsonSerializerOptions
                    )
                    |> ignore)
                |> ignore)
            |> ignore

            let host = builder.Build()
            do! host.StartAsync()
            return new InProcessSilo(host, storage)
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            task {
                InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                InProcessSilo.Outgoing <- Func<_, _>(fun context -> context.Invoke())
                do! host.StopAsync()
                host.Dispose()
            }
            |> ValueTask

/// The state and test doubles one test runs against, with the real Branch and applied PromotionSet in the silo.
type Fixture private (ownerId: OwnerId, organizationId: OrganizationId, start: Instant) =
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()
    let earlierSetId = Guid.NewGuid()
    let appliedSetId = Guid.NewGuid()
    let otherSetId = Guid.NewGuid()
    let appliedDirectoryId = Guid.NewGuid()

    let references = ConcurrentQueue<ReferenceDto>()
    let marks = ConcurrentQueue<string * bool>()
    let branchCorrelations = ConcurrentQueue<string * string * string>()
    let branchReads = ConcurrentQueue<string>()
    let branchAskedAppliedSet = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let earlierSetAsked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let earlierSetRelease = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let reminderAsked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let reminderRelease = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable holdEarlierSetEvents = false
    let mutable holdReminder = false
    let mutable silo: InProcessSilo = Unchecked.defaultof<_>
    let mutable container: Grace.Server.Unit.Tests.RecordingReferenceContainer = Unchecked.defaultof<_>
    let mutable applyCorrelation = String.Empty
    let mutable hideFromQuery = ReferenceId.Empty

    let promotion (seconds: int64) links =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.NewGuid()
            Sha256Hash = Sha256Hash $"mark-interleave-sha256-{seconds}"
            Blake3Hash = Blake3Hash $"mark-interleave-blake3-{seconds}"
            ReferenceType = ReferenceType.Promotion
            ReferenceText = ReferenceText $"promotion {seconds}"
            Links = links
            CreatedAt = start.Plus(Duration.FromSeconds seconds)
        }

    let basedOn = { (promotion 0L []) with BranchId = Guid.NewGuid() }

    let earlierTerminal =
        promotion
            10L
            [
                ReferenceLinkType.IncludedInPromotionSet earlierSetId
                ReferenceLinkType.PromotionSetTerminal earlierSetId
            ]

    let queueDocument =
        StoredGrainDocument<List<PromotionQueueEvent>>(
            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>> (unbox<string> document)),
            (fun () -> List<PromotionQueueEvent>())
        )

    /// Reads the private correlation id the Branch activation will log and pass on.
    let actorCorrelation (grain: obj) =
        grain
            .GetType()
            .GetProperty("correlationId", BindingFlags.Instance ||| BindingFlags.NonPublic)
            .GetValue(grain)
        :?> string

    let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

    let isTerminalOf setId (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.exists (function
            | ReferenceLinkType.PromotionSetTerminal id -> id = setId
            | _ -> false)

    let storedSetEvents () =
        silo.Storage.Stored<List<PromotionSetEvent>>(
            silo
                .GrainFactory
                .GetGrain<IPromotionSetActor>(appliedSetId)
                .GetGrainId()
        )
        |> Option.defaultWith (fun () -> List<PromotionSetEvent>())

    /// Runs when Apply stores its terminal Reference, inside Apply's turn.
    member val OnTerminalStored: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    /// Hold the applying turn while a subscriber starts rebuilding from a previously stored terminal.
    member val OnApplyEntered: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    /// The mark to fail, counting from 1, or 0 for none.
    member val FailMark = 0 with get, set

    member _.RepositoryId = repositoryId
    member _.BranchId = branchId
    member _.AppliedSetId = appliedSetId
    member _.OtherSetId = otherSetId

    /// Simulate a query that has not caught up with the Branch's visible Promotion.
    member val EmptyReferenceQuery = false with get, set

    /// Read back the actual attempt and base recorded by the set, independently of the returned success.
    member _.AppliedSetState() =
        storedSetEvents ()
        |> Seq.fold (fun dto event -> PromotionSetDto.UpdateDto event dto) PromotionSetDto.Default

    /// A suspended operation must expose one complete Promotion slot.
    member this.CheckSuspendedPromotion(expected: ReferenceDto) =
        task {
            let! actual =
                this
                    .Branch("snapshot")
                    .GetLatestPromotion "snapshot"

            Assert.That(expected.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
            Assert.That(actual.ReferenceId, Is.EqualTo(expected.ReferenceId))
            Assert.That(actual.DirectoryId, Is.EqualTo(expected.DirectoryId))
        }

    /// The selected ID and root must belong to the same previously computed attempt.
    member this.AssertOriginalBase(expected: ReferenceDto) =
        let state = this.AppliedSetState()
        Assert.That(state.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some expected.ReferenceId))
        Assert.That(state.Steps.Head.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(expected.DirectoryId))
        Assert.That(state.StepsComputationAttempt, Is.EqualTo(1))

    /// Seed a retry after a failed terminal acknowledgement left the Reference in storage.
    member private this.SeedRetry(head: ReferenceDto) =
        let targetId = if head.BranchId = branchId then head.ReferenceId else ReferenceId.Empty
        let template = this.AppliedSetState().Steps.Head
        let step = { template with ComputedAgainstBaseDirectoryVersionId = head.DirectoryId }
        let terminalId = Grace.Actors.PromotionSet.buildPromotionReferenceId appliedSetId step true

        let terminal =
            promotion
                12L
                [
                    ReferenceLinkType.IncludedInPromotionSet appliedSetId
                    ReferenceLinkType.PromotionSetTerminal appliedSetId
                ]

        references.Enqueue({ terminal with ReferenceId = terminalId; DirectoryId = step.AppliedDirectoryVersionId })

        let events =
            [
                PromotionSetEventType.Created(appliedSetId, ownerId, organizationId, repositoryId, branchId)
                PromotionSetEventType.StepsUpdated([ step ], targetId)
                PromotionSetEventType.ApplyStarted
                PromotionSetEventType.ApplyFailed "terminal acknowledgement failed"
            ]
            |> List.map (fun event -> { Event = event; Metadata = EventMetadata.New (string (Guid.NewGuid())) "seed" }: PromotionSetEvent)

        silo.Storage.Seed(
            silo
                .GrainFactory
                .GetGrain<IPromotionSetActor>(appliedSetId)
                .GetGrainId(),
            List<PromotionSetEvent>(events)
        )

    /// Remove the prior set so the only possible starting root belongs to the parent.
    member this.FirstRetry() =
        references.Clear()
        this.SeedRetry basedOn
        basedOn.DirectoryId

    /// The Branch has seen the newer ordinary Promotion but the query still returns only the earlier terminal.
    member this.LagBehindBranch() =
        task {
            let newer = promotion 11L []
            references.Enqueue newer
            let! warm = this.Branch("warm").Get "warm"
            Assert.That(warm.LatestPromotion.ReferenceId, Is.EqualTo(newer.ReferenceId))
            hideFromQuery <- newer.ReferenceId
            this.SeedRetry newer
            return newer
        }

    /// A newer terminal link alone cannot replace the earlier set's recorded Applied Reference.
    member _.AddUnpublishedTerminals() =
        references.Enqueue(promotion 11L earlierTerminal.Links)

        references.Enqueue(
            promotion
                12L
                [
                    ReferenceLinkType.IncludedInPromotionSet appliedSetId
                    ReferenceLinkType.PromotionSetTerminal appliedSetId
                ]
        )

    /// How many Reference queries the container answered.
    member _.Queries = container.Received.Length

    /// How many marks the applied set sent.
    member _.MarkCount = marks.Count

    /// Creates a fixture.
    static member Create(ownerId, organizationId, start) = Fixture(ownerId, organizationId, start)

    /// A Branch proxy as Grace code makes one.
    member _.Branch(correlationId: string) : IBranchActor = Grace.Actors.Extensions.ActorProxy.Branch.CreateActorProxy branchId repositoryId correlationId

    /// Sends Apply as the HTTP route does.
    member _.Apply() =
        let appliedSet = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy appliedSetId repositoryId applyCorrelation
        appliedSet.Handle (PromotionSetCommand.Apply []) (EventMetadata.New applyCorrelation "apply-reviewer")

    /// Completes when the Branch grain asks the applied set for its outcome.
    member _.WhenBranchAsksAppliedSet() = branchAskedAppliedSet.Task

    /// Records Get completion and GetLatestCommit admission inside the Branch activation.
    member _.BranchReads = branchReads.ToArray()

    /// Suspend the Save's next outcome read. Apply has its own read of the same earlier set.
    member _.HoldNextEarlierSetEvents() =
        holdEarlierSetEvents <- true
        earlierSetAsked.Task

    /// Releases the suspended GetEvents call.
    member _.ReleaseEarlierSetEvents() = earlierSetRelease.TrySetResult() |> ignore

    /// Holds reminder creation from now on; completes when one is held.
    member _.HoldReminder() =
        holdReminder <- true
        reminderAsked.Task

    /// Releases held reminder creation.
    member _.ReleaseReminder() = reminderRelease.TrySetResult() |> ignore

    /// The terminal Reference Apply stored.
    member _.AppliedTerminal() = references |> Seq.find (isTerminalOf appliedSetId)

    /// The Applied events the applied set stored.
    member _.AppliedEvents() =
        storedSetEvents ()
        |> Seq.filter (fun e ->
            match e.Event with
            | PromotionSetEventType.Applied _ -> true
            | _ -> false)
        |> Seq.toArray

    /// The PromotionSets still queued on the Branch.
    member _.Queued() =
        let events = ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>> (unbox<string> queueDocument.Document.Value)

        (events
         |> Seq.fold (fun dto e -> PromotionQueueDto.UpdateDto e dto) PromotionQueue.Default)
            .PromotionSetIds

    /// Apply marked the Branch twice with its own correlation: once before Applied was stored and once after.
    member _.AssertMarksInOriginalOrder() =
        Assert.That(
            marks.ToArray(),
            Is.EqualTo(
                [|
                    applyCorrelation, false
                    applyCorrelation, true
                |]
            )
        )

    /// Apply removed only the applied set from the queue, with the Applied event's metadata.
    member this.AssertDequeued() =
        Assert.That(this.Queued(), Is.EqualTo([ otherSetId ]))
        let queueEvents = ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>> (unbox<string> queueDocument.Document.Value)
        let dequeued = queueEvents[queueEvents.Count - 1]
        Assert.That(dequeued.Event, Is.EqualTo(PromotionSetDequeued appliedSetId))
        Assert.That(dequeued.Metadata.CorrelationId, Is.EqualTo(applyCorrelation))
        Assert.That(dequeued.Metadata.Properties["ActorId"], Is.EqualTo(string appliedSetId))

    /// Every Branch request ended with the activation holding its own correlation.
    member _.AssertBranchCorrelationsKept() =
        for (methodName, expected, actual) in branchCorrelations do
            Assert.That(actual, Is.EqualTo(expected), $"{methodName} ended with another request's correlation.")

    /// Starts the silo and process context, runs `body`, and restores the context.
    member this.Run(responseTimeout: TimeSpan, gateLimit: TimeSpan, correlation: string, body: Fixture -> Task) =
        task {
            applyCorrelation <- correlation
            references.Enqueue earlierTerminal
            let! started = InProcessSilo.Start(responseTimeout)
            silo <- started
            let siloFactory = silo.GrainFactory

            let branchGrainId =
                siloFactory
                    .GetGrain<IBranchActor>(branchId)
                    .GetGrainId()

            let appliedSetGrainId =
                siloFactory
                    .GetGrain<IPromotionSetActor>(appliedSetId)
                    .GetGrainId()

            let createdMetadata = EventMetadata.New "mark-interleave-branch-created" Grace.Shared.Constants.GraceSystemUser
            createdMetadata.Properties[ "basedOnReferenceDto" ] <- serialize basedOn

            let created: BranchEvent =
                {
                    Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "mark-interleave",
                            Grace.Shared.Constants.DefaultParentBranchId,
                            basedOn.ReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            [| ReferenceType.Promotion |]
                        )
                    Metadata = createdMetadata
                }

            silo.Storage.Seed(branchGrainId, List<BranchEvent>([ created ]))

            let step =
                {
                    StepId = Guid.NewGuid()
                    Order = 0
                    OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = appliedDirectoryId }
                    OriginalBasePromotionReferenceId = earlierTerminal.ReferenceId
                    OriginalBaseDirectoryVersionId = Guid.NewGuid()
                    ComputedAgainstBaseDirectoryVersionId = earlierTerminal.DirectoryId
                    AppliedDirectoryVersionId = appliedDirectoryId
                    ConflictSummaryArtifactId = Option.None
                    ConflictStatus = StepConflictStatus.NoConflicts
                }

            let setEvent eventType : PromotionSetEvent =
                { Event = eventType; Metadata = EventMetadata.New "mark-interleave-set" Grace.Shared.Constants.GraceSystemUser }

            silo.Storage.Seed(
                appliedSetGrainId,
                List<PromotionSetEvent>(
                    [
                        setEvent (PromotionSetEventType.Created(appliedSetId, ownerId, organizationId, repositoryId, branchId))
                        setEvent (PromotionSetEventType.StepsUpdated([ step ], earlierTerminal.ReferenceId))
                    ]
                )
            )

            let seed event : PromotionQueueEvent = { Event = event; Metadata = EventMetadata.New (string (Guid.NewGuid())) "seed" }

            queueDocument.Document <-
                Some(
                    box (
                        ActorTestHarness.toCosmosGrainDocument (
                            List<PromotionQueueEvent>(
                                [
                                    seed (Initialized(branchId, String.replicate 64 "a"))
                                    seed (PromotionSetEnqueued appliedSetId)
                                    seed (PromotionSetEnqueued otherSetId)
                                ]
                            )
                        )
                    )
                )

            let isBranch (id: GrainId) = id = branchGrainId
            let isAppliedSet (id: GrainId) = id = appliedSetGrainId

            InProcessSilo.Outgoing <-
                Func<_, _> (fun context ->
                    let source = context.SourceId

                    if source.HasValue
                       && isBranch source.Value
                       && isAppliedSet context.TargetId then
                        branchAskedAppliedSet.TrySetResult() |> ignore

                    if source.HasValue
                       && isAppliedSet source.Value
                       && isBranch context.TargetId
                       && context.MethodName = "MarkForRecompute" then
                        let applied =
                            storedSetEvents ()
                            |> Seq.exists (fun e ->
                                match e.Event with
                                | PromotionSetEventType.Applied _ -> true
                                | _ -> false)

                        marks.Enqueue((context.Request.GetArgument(0) :?> string, applied))

                    context.Invoke())

            InProcessSilo.Incoming <-
                Func<_, _> (fun context ->
                    task {
                        if isAppliedSet context.TargetId
                           && context.MethodName = "Handle" then
                            do! this.OnApplyEntered()

                        if isBranch context.TargetId
                           && context.MethodName = "MarkForRecompute"
                           && this.FailMark > 0
                           && marks.Count = this.FailMark then
                            raise (InvalidOperationException "mark failed")

                        if isBranch context.TargetId
                           && context.MethodName = "GetLatestCommit" then
                            branchReads.Enqueue(context.Request.GetArgument(0) :?> string)

                        do! context.Invoke()

                        if isBranch context.TargetId then
                            let expected =
                                match context.MethodName with
                                | "Get" ->
                                    let correlationId = context.Request.GetArgument(0) :?> string
                                    branchReads.Enqueue correlationId
                                    Some correlationId
                                | "Handle" ->
                                    Some(
                                        (context.Request.GetArgument(1) :?> EventMetadata)
                                            .CorrelationId
                                    )
                                | "HandleWithDirectoryPermissions" ->
                                    Some(
                                        (context.Request.GetArgument(1) :?> EventMetadata)
                                            .CorrelationId
                                    )
                                | _ -> Option.None

                            match expected with
                            | Some correlationId -> branchCorrelations.Enqueue((context.MethodName, correlationId, actorCorrelation context.Grain))
                            | Option.None -> ()
                    }
                    :> Task)

            let queueTurns = SimulatedGrainTurns($"promotionqueue/{branchId:N}", responseTimeout)
            let queueGrain = lazy (Grace.Actors.PromotionQueue.PromotionQueueActor(queueDocument.Activate()))

            let referenceGrain (referenceId: ReferenceId) =
                ActorTestHarness.dispatchProxy<IReferenceActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Get" ->
                        Seq.append references [ basedOn ]
                        |> Seq.tryFind (fun r -> r.ReferenceId = referenceId)
                        |> Option.defaultValue ReferenceDto.Default
                        |> Task.FromResult
                        |> box
                    | "Exists" -> box (Task.FromResult false)
                    | "Handle" ->
                        match arguments[0] :?> ReferenceCommand with
                        | ReferenceCommand.Create (id, owner, organization, repository, branch, directory, sha, blake, referenceType, text, links, _) ->
                            let metadata = arguments[1] :?> EventMetadata

                            let stored =
                                { ReferenceDto.Default with
                                    ReferenceId = id
                                    OwnerId = owner
                                    OrganizationId = organization
                                    RepositoryId = repository
                                    BranchId = branch
                                    DirectoryId = directory
                                    Sha256Hash = sha
                                    Blake3Hash = blake
                                    ReferenceType = referenceType
                                    ReferenceText = text
                                    Links = links |> Seq.toList
                                    CreatedAt = metadata.Timestamp
                                    UpdatedAt = Some metadata.Timestamp
                                }

                            // The Reference grain stores the Created event and publishes it before replying.
                            references.Enqueue stored

                            task {
                                if isTerminalOf appliedSetId stored then do! this.OnTerminalStored()
                                return (Ok(GraceReturnValue.Create stored metadata.CorrelationId): GraceResult<ReferenceDto>)
                            }
                            |> box
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            let directoryGrain (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" when directoryVersionId = appliedDirectoryId ->
                        let directory =
                            DirectoryVersion(
                                DirectoryVersionId = appliedDirectoryId,
                                Sha256Hash = Sha256Hash "applied-sha256",
                                Blake3Hash = Blake3Hash "applied-blake3"
                            )

                        box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory })
                    | "Get" -> box (Task.FromResult Grace.Types.DirectoryVersion.DirectoryVersionDto.Default)
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let earlierSetGrain =
                ActorTestHarness.dispatchProxy<IPromotionSetActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        box (
                            Task.FromResult
                                { PromotionSetDto.Default with
                                    PromotionSetId = earlierSetId
                                    RepositoryId = repositoryId
                                    TargetBranchId = branchId
                                    Status = PromotionSetStatus.Succeeded
                                }
                        )
                    | "GetEvents" ->
                        let applied: PromotionSetEvent =
                            {
                                Event = PromotionSetEventType.Applied earlierTerminal.ReferenceId
                                Metadata = EventMetadata.New "earlier-apply" Grace.Shared.Constants.GraceSystemUser
                            }

                        box (
                            task {
                                if holdEarlierSetEvents
                                   && earlierSetAsked.TrySetResult() then
                                    do! earlierSetRelease.Task.WaitAsync(gateLimit)

                                return List<PromotionSetEvent>([ applied ]) :> IReadOnlyList<_>
                            }
                        )
                    | name -> failwith $"Unexpected earlier PromotionSet call {name}.")

            let reminderGrain =
                ActorTestHarness.dispatchProxy<IReminderActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Create" ->
                        box (
                            task {
                                if holdReminder then
                                    reminderAsked.TrySetResult() |> ignore
                                    do! reminderRelease.Task.WaitAsync(gateLimit)
                            }
                            :> Task
                        )
                    | name -> failwith $"Unexpected reminder call {name}.")

            let resolve (grainInterface: Type) (key: obj) : obj =
                let key = unbox<Guid> key

                if grainInterface = typeof<IBranchActor>
                   && key = branchId then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif grainInterface = typeof<IPromotionSetActor>
                     && key = appliedSetId then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif grainInterface = typeof<IPromotionSetActor>
                     && key = earlierSetId then
                    box (
                        ActorTestHarness.turnGated<IGatedPromotionSetActor>
                            (SimulatedGrainTurns($"promotionset/{key:N}", responseTimeout))
                            (grainId "promotionset" key)
                            earlierSetGrain
                    )
                elif grainInterface = typeof<IReferenceActor> then
                    box (
                        ActorTestHarness.turnGated<IGatedReferenceActor>
                            (SimulatedGrainTurns($"reference/{key:N}", responseTimeout))
                            (grainId "reference" key)
                            (referenceGrain key)
                    )
                elif grainInterface = typeof<IDirectoryVersionActor> then
                    box (
                        ActorTestHarness.turnGated<IGatedDirectoryVersionActor>
                            (SimulatedGrainTurns($"directoryversion/{key:N}", responseTimeout))
                            (grainId "directoryversion" key)
                            (directoryGrain key)
                    )
                elif grainInterface = typeof<IReminderActor> then
                    box (ActorTestHarness.turnGated<IGatedReminderActor> (SimulatedGrainTurns("reminder", gateLimit)) (grainId "reminder" key) reminderGrain)
                elif grainInterface = typeof<IPromotionQueueActor>
                     && key = branchId then
                    box (ActorTestHarness.turnGated<IGatedQueueActor> queueTurns (grainId "promotionqueue" key) queueGrain.Value)
                else
                    failwith $"Unexpected grain {grainInterface.Name} {key}."

            let factory = ActorTestHarness.grainFactory resolve

            let resolver =
                { new Grace.Actors.IApprovalPolicySnapshotResolver with
                    member _.GetCurrentApprovalPoliciesForPromotionApply(_, _, _, _, _) = Task.FromResult([]: PromotionSetApprovalPolicySnapshot list)
                }

            let services =
                ServiceCollection()
                    .AddSingleton<IGrainContextAccessor>(silo.GrainContextAccessor)
                    .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(resolver)
                    .BuildServiceProvider()

            container <-
                Grace.Server.Unit.Tests.RecordingReferenceContainer (fun query options ->
                    if
                        this.EmptyReferenceQuery
                        || query.QueryText.Contains("@parentBranchId")
                    then
                        [ Array.empty ]
                    else
                        RecordedReferenceStorage.answer
                            (references.ToArray()
                             |> Array.filter (fun reference -> reference.ReferenceId <> hideFromQuery))
                            query
                            options)

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let previousServices = Grace.Actors.Context.hostServiceProvider

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                Grace.Actors.Context.setHostServiceProvider services

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            ActorTestHarness.attachGrain queueGrain.Value (grainId "promotionqueue" branchId) factory ignore
                            do! queueGrain.Value.OnActivateAsync CancellationToken.None
                            do! body this
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                Grace.Actors.Context.setHostServiceProvider previousServices
                earlierSetRelease.TrySetResult() |> ignore
                reminderRelease.TrySetResult() |> ignore

                (silo :> IAsyncDisposable)
                    .DisposeAsync()
                    .AsTask()
                    .GetAwaiter()
                    .GetResult()
        }

/// Drives the real PromotionSet grain's Apply against the real Branch grain while another request holds the Branch, all
/// in a real Orleans silo. Issue #1342: Apply awaits Branch.MarkForRecompute inside its turn, so a Branch request
/// suspended on anything Apply holds used to wait on Apply while Apply waited on it, until the response timeout.
///
/// Production code under test: PromotionSetActor.Handle(Apply) and BranchActor (Get, MarkForRecompute, Save through
/// HandleWithDirectoryPermissions, DeleteLogical, Undelete), scheduled by Orleans. The PromotionQueue grain is the real
/// actor in simulated turns. References, DirectoryVersions, the reminder service and an earlier PromotionSet are test
/// doubles, and Reference queries are answered from the test's References by a recording Cosmos container.
[<NonParallelizable>]
type BranchMarkForRecomputeSiloTests() =
    let ownerId = Guid.Parse("22222222-1342-4000-8000-000000000342")
    let organizationId = Guid.Parse("33333333-1342-4000-8000-000000000342")
    let start = Instant.FromUtc(2026, 12, 7, 12, 0, 0)
    let responseTimeout = TimeSpan.FromSeconds 5.0
    let gateLimit = TimeSpan.FromSeconds 10.0
    let applyCorrelation = "apply-1342"

    /// Runs `work` on a thread pool thread outside every grain turn and request context, as an HTTP route or a Service
    /// Bus subscriber does.
    let outside (work: unit -> Task<'T>) =
        use _ = ExecutionContext.SuppressFlow()
        Task.Run<'T>(Func<Task<'T>>(work))


    /// One fixture: a Branch with an earlier PromotionSet's terminal Promotion, and a PromotionSet computed against it
    /// that is queued ahead of another set.
    let runFixture (body: Fixture -> Task) =
        task {
            let fixture = Fixture.Create(ownerId, organizationId, start)
            do! fixture.Run(responseTimeout, gateLimit, applyCorrelation, body)
        }

    /// A cold Branch has no earlier eligible Promotion and rebuilding would ask this busy set for its own outcome.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FirstRetryKeepsInheritedRootWithoutReenteringApply() =
        runFixture (fun fixture ->
            task {
                let inherited = fixture.FirstRetry()
                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                Assert.That(fixture.WhenBranchAsksAppliedSet().IsCompleted, Is.False)
                let state = fixture.AppliedSetState()
                Assert.That(state.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some ReferenceId.Empty))
                Assert.That(state.Steps.Head.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(inherited))
                Assert.That(state.StepsComputationAttempt, Is.EqualTo(1))
            })

    /// A subscriber can already be waiting on this retry when Apply needs the inherited root.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FirstRetryFinishesWhileBranchRebuildWaitsOnTheApplyingSet() =
        runFixture (fun fixture ->
            task {
                let inherited = fixture.FirstRetry()
                let mutable subscriber: Task<BranchDto> = null

                fixture.OnApplyEntered <-
                    fun () ->
                        task {
                            subscriber <- outside (fun () -> fixture.Branch("busy-rebuild").Get "busy-rebuild")

                            do!
                                fixture
                                    .WhenBranchAsksAppliedSet()
                                    .WaitAsync(gateLimit)

                            Assert.That(subscriber.IsCompleted, Is.False)
                        }

                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                let! rebuilt = subscriber.WaitAsync(gateLimit)
                let state = fixture.AppliedSetState()
                Assert.That(state.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some ReferenceId.Empty))
                Assert.That(state.Steps.Head.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo(inherited))
                Assert.That(state.StepsComputationAttempt, Is.EqualTo(1))
                Assert.That(rebuilt.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()
            })

    /// A stale query containing a genuine earlier terminal must not replace a newer ordinary Promotion.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryKeepsNewerPromotionDespiteNonemptyLaggingQuery() =
        runFixture (fun fixture ->
            task {
                let! newer = fixture.LagBehindBranch()
                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                fixture.AssertOriginalBase newer
            })

    /// An empty query must not discard the identity of the Promotion returned by the fallback Branch read.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyKeepsThePromotionFromTheFallbackBranchRead() =
        runFixture (fun fixture ->
            task {
                let! before = fixture.Branch("warm").Get "warm"
                Assert.That(before.LatestPromotion.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
                fixture.EmptyReferenceQuery <- true
                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                fixture.AssertOriginalBase before.LatestPromotion
                fixture.AssertDequeued()
            })

    /// The newest links belong to an unconfirmed attempt and a superseded terminal. Neither can force a recompute.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyIgnoresItsOwnUnpublishedTerminalAndSupersededTerminals() =
        runFixture (fun fixture ->
            task {
                fixture.AddUnpublishedTerminals()
                let! before = fixture.Branch("before").Get "before"
                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                let! after = fixture.Branch("after").Get "after"
                Assert.That(after.LatestPromotion.ReferenceId, Is.Not.EqualTo(before.LatestPromotion.ReferenceId))
                Assert.That(fixture.AppliedEvents().Length, Is.EqualTo(1))
            })

    /// Apply finishes while a notification-side Branch.Get is suspended reading the applied set; the queued set leaves
    /// the queue, the suspended Get keeps its correlation, an ordinary Branch call still waits its turn, and the next Get
    /// rebuilds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhileABranchGetWaitsOnTheAppliedSet() =
        runFixture (fun fixture ->
            task {
                let mutable subscriber: Task<BranchDto> = null
                let mutable ordinary: Task<ReferenceDto> = null

                // When Apply stores its terminal Reference, the subscriber reads the Branch, which reads the applied set.
                fixture.OnTerminalStored <-
                    fun () ->
                        task {
                            let asked = fixture.WhenBranchAsksAppliedSet()

                            subscriber <-
                                outside (fun () ->
                                    fixture
                                        .Branch("subscriber-get")
                                        .Get "subscriber-get")

                            do! asked.WaitAsync(gateLimit)

                            // Issue the ordinary call before letting Apply resume. Waiting for its reply here would
                            // keep Apply from releasing the subscriber Get.
                            let! pending =
                                outside (fun () ->
                                    Task.FromResult(
                                        fixture
                                            .Branch("ordinary")
                                            .GetLatestCommit "ordinary"
                                    ))

                            ordinary <- pending
                        }

                let! apply = fixture.Apply()
                Assert.That(Result.isOk apply, Is.True, $"{apply}")

                let! subscribed = subscriber.WaitAsync(gateLimit)
                let! _ = ordinary.WaitAsync(gateLimit)
                let terminal = fixture.AppliedTerminal()

                Assert.That(subscribed.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                // Caller continuations may run in either order. Check the two boundaries in the silo.
                Assert.That(
                    fixture.BranchReads,
                    Is.EqualTo([| "subscriber-get"; "ordinary" |]),
                    "GetLatestCommit must enter the Branch after the subscriber Get finishes."
                )

                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()

                let queriesBefore = fixture.Queries
                let! next = fixture.Branch("next-get").Get "next-get"
                Assert.That(fixture.Queries, Is.GreaterThan(queriesBefore), "The mark admitted during the Get must make the next Get rebuild.")
                Assert.That(next.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
            })

    /// A failed first or second mark fails Apply as before: the set stays queued, Applied is stored only when the
    /// first mark succeeded, and the Branch projects the terminal only when Applied is stored.
    [<TestCase(1); TestCase(2); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedMarkFailsApplyAndKeepsTheSetQueued(failedMark: int) =
        runFixture (fun fixture ->
            task {
                fixture.FailMark <- failedMark

                let! failure =
                    task {
                        try
                            let! result = fixture.Apply()
                            return Choice1Of2 result
                        with
                        | ex -> return Choice2Of2 ex
                    }

                match failure with
                | Choice2Of2 ex -> Assert.That(ex.Message, Does.Contain("mark failed"))
                | Choice1Of2 result -> Assert.Fail($"Apply should fail when mark {failedMark} fails, but returned {result}.")

                Assert.That(fixture.MarkCount, Is.EqualTo(failedMark))

                Assert.That(
                    fixture.Queued(),
                    Is.EqualTo(
                        [
                            fixture.AppliedSetId
                            fixture.OtherSetId
                        ]
                    )
                )

                let applied = fixture.AppliedEvents()
                Assert.That(applied.Length, Is.EqualTo(failedMark - 1))

                let! read =
                    fixture
                        .Branch("after-failure")
                        .Get "after-failure"

                let terminal = fixture.AppliedTerminal()

                if failedMark = 2 then
                    Assert.That(read.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                else
                    Assert.That(read.LatestPromotion.ReferenceId, Is.Not.EqualTo(terminal.ReferenceId))
            })

    /// Apply finishes while a Save is suspended in the Branch's rebuild; the Save then installs the projection it
    /// computed before the marks and fails its directory check, keeps its correlation, and the next Get rebuilds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhileASaveIsSuspended() =
        runFixture (fun fixture ->
            task {
                let! warm = fixture.Branch("warm").Get "warm"
                let held = fixture.HoldNextEarlierSetEvents()

                let save =
                    outside (fun () ->
                        task {
                            let command =
                                BranchCommand.Save(Guid.NewGuid(), Guid.NewGuid(), Sha256Hash "test", Blake3Hash "test", ReferenceText "save", Option.None)

                            return!
                                fixture
                                    .Branch(
                                        "save-correlation"
                                    )
                                    .HandleWithDirectoryPermissions
                                    command
                                    (EventMetadata.New "save-correlation" "writer")
                                    (Some(fixture.RepositoryId, fixture.BranchId, [| "src" |], Array.empty))
                        })

                do! held.WaitAsync(gateLimit)

                let! apply =
                    task {
                        try
                            do! fixture.CheckSuspendedPromotion warm.LatestPromotion
                            return! fixture.Apply()
                        finally
                            fixture.ReleaseEarlierSetEvents()
                    }

                Assert.That(Result.isOk apply, Is.True, $"{apply}")
                fixture.AssertOriginalBase warm.LatestPromotion

                match! save.WaitAsync(gateLimit) with
                | Error graceError -> Assert.That(graceError.Error, Does.Contain("DirectoryVersion does not exist"))
                | Ok returnValue -> Assert.Fail($"The Save should fail its directory check, but returned {returnValue}.")

                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()

                let! next = fixture.Branch("next-get").Get "next-get"
                Assert.That(next.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
            })

    /// Apply finishes while a logical delete is suspended scheduling its reminder; the delete completes with its own
    /// correlation, and after an undelete the next Get shows the applied terminal.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhileALogicalDeleteIsSuspended() =
        runFixture (fun fixture ->
            task {
                let! warm = fixture.Branch("warm").Get "warm"
                let held = fixture.HoldReminder()

                let delete =
                    outside (fun () ->
                        task {
                            let metadata = EventMetadata.New "logical-delete" "writer"
                            metadata.Properties[ "RepositoryLogicalDeleteDays" ] <- "1"

                            return! fixture.Branch("logical-delete").Handle (BranchCommand.DeleteLogical(false, "owned fixture", false, Option.None)) metadata
                        })

                do! held.WaitAsync(gateLimit)

                // A history reader arriving during a delete must wait for the stored outcome.
                let history =
                    fixture
                        .Branch("during-delete")
                        .GetEvents "during-delete"

                let! apply =
                    task {
                        try
                            do! fixture.CheckSuspendedPromotion warm.LatestPromotion
                            return! fixture.Apply()
                        finally
                            fixture.ReleaseReminder()
                    }

                Assert.That(Result.isOk apply, Is.True, $"{apply}")
                fixture.AssertOriginalBase warm.LatestPromotion

                let! deleted = delete.WaitAsync(gateLimit)
                Assert.That(Result.isOk deleted, Is.True, $"{deleted}")
                let! events = history.WaitAsync(gateLimit)
                Assert.That(events[events.Count - 1].Metadata.CorrelationId, Is.EqualTo("logical-delete"))

                let! isDeleted =
                    fixture
                        .Branch("check-deleted")
                        .IsDeleted "check-deleted"

                Assert.That(isDeleted, Is.True)

                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()

                let! restored = fixture.Branch("restore").Handle BranchCommand.Undelete (EventMetadata.New "restore" "writer")
                Assert.That(Result.isOk restored, Is.True, $"{restored}")

                let! next = fixture.Branch("next-get").Get "next-get"
                Assert.That(next.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
            })
