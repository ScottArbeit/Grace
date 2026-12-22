namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Queue
open Grace.Types.Reference
open Grace.Types.Visibility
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
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open System.Security.Claims
open Grace.Shared.Parameters
open Giraffe

/// The validation set required by the interrupted Apply test.
type IGatedValidationSetActor =
    inherit IValidationSetActor
    inherit IGrainBase

/// The passing result belongs to one computation attempt.
type IGatedValidationResultActor =
    inherit IValidationResultActor
    inherit IGrainBase

/// Conflict reports stay offline in the silo.
type IGatedArtifactActor =
    inherit IArtifactActor
    inherit IGrainBase

/// A PromotionQueue grain reference that Orleans can identify.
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
type Fixture private (ownerId: OwnerId, organizationId: OrganizationId, start: Instant, threeSteps: bool) =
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
    let validationId = Guid.NewGuid()
    let resultId = Guid.NewGuid()
    let mutable passedAttempt = Option.None
    let mutable validate = false
    let mutable conflict = false
    let overrideReads = ConcurrentQueue<Guid>()
    let mutable advancedContent = Option.None
    let mutable holdReminder = false
    let mutable silo: InProcessSilo = Unchecked.defaultof<_>
    let mutable container: Grace.Server.Unit.Tests.RecordingReferenceContainer = Unchecked.defaultof<_>
    let mutable applyCorrelation = String.Empty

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

    let nextParent =
        { (promotion
              20L
              [
                  ReferenceLinkType.BasedOn basedOn.ReferenceId
              ]) with
            BranchId = basedOn.BranchId
        }

    let earlierTerminal =
        promotion
            10L
            [
                ReferenceLinkType.IncludedInPromotionSet earlierSetId
                ReferenceLinkType.PromotionSetTerminal earlierSetId
            ]

    let input =
        { (promotion
              11L
              [
                  ReferenceLinkType.BasedOn earlierTerminal.ReferenceId
              ]) with
            BranchId = Guid.NewGuid()
            DirectoryId = appliedDirectoryId
        }

    let mutable addedPromotion: ReferenceDto option = Option.None

    let roots =
        [|
            earlierTerminal.DirectoryId
            Guid.NewGuid()
            Guid.NewGuid()
            appliedDirectoryId
        |]

    /// Model independent, flat DirectoryVersions. Each new step preserves every earlier file.
    let trees =
        roots
        |> Array.mapi (fun index id ->
            let sha, blake =
                if index = 0 then
                    earlierTerminal.Sha256Hash, earlierTerminal.Blake3Hash
                else
                    $"root-{index}", $"tree-{index}"

            let directory = DirectoryVersion(DirectoryVersionId = id, RepositoryId = repositoryId, Sha256Hash = sha, Blake3Hash = blake)

            for path in
                [|
                    "keep.txt"
                    "a.txt"
                    "b.txt"
                    "c.txt"
                |][0..index] do
                directory.Files.Add(FileVersion(RelativePath = path, Sha256Hash = $"sha-{path}", Blake3Hash = $"blake-{path}"))

            { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory })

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
        silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(
            silo
                .GrainFactory
                .GetGrain<IPromotionSetActor>(appliedSetId)
                .GetGrainId()
        )
        |> Option.defaultWith (fun () -> List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>())

    /// Runs when Apply stores its terminal Reference, inside Apply's turn.
    member val OnTerminalStored: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    /// Visibility for the receiving Branch created at silo startup.
    member val BranchVisibility = ResourceVisibility.Public with get, set

    /// The mark to fail, counting from 1, or 0 for none.
    member val FailMark = 0 with get, set

    /// Observe the modeled Reference store before the create call replies.
    member val OnStored: int -> Task = (fun _ -> Task.CompletedTask) with get, set
    /// Pause once the Branch has accepted its first recompute mark, before Applied.
    member val OnMarked: unit -> Task = (fun () -> Task.CompletedTask) with get, set
    member _.Stored = references.ToArray()
    member _.Roots = roots
    member _.RepositoryId = repositoryId
    member _.BranchId = branchId
    member _.AppliedSetId = appliedSetId
    member _.OtherSetId = otherSetId

    /// How many Reference queries the container answered.
    member _.Queries = container.Received.Length

    /// How many marks the applied set sent.
    member _.MarkCount = marks.Count

    /// Creates a fixture.
    static member Create(ownerId, organizationId, start, ?threeSteps) = Fixture(ownerId, organizationId, start, defaultArg threeSteps false)

    /// A Branch proxy as Grace code makes one.
    member _.Branch(correlationId: string) = Grace.Actors.Extensions.ActorProxy.Branch.CreateActorProxy branchId repositoryId correlationId

    /// Advances the receiving Branch after the queued step was computed.
    member _.AddPromotion(visibility, ownership, links) =
        let next =
            { (promotion
                  20L
                  (ReferenceLinkType.BasedOn earlierTerminal.ReferenceId
                   :: links)) with
                Visibility = visibility
                Ownership = ownership
            }

        addedPromotion <- Some next
        references.Enqueue next
        next

    /// Publish a later direct Promotion with a different version of x.bin after the conflict was reviewed.
    member _.AdvanceAfterReview(reviewed: ReferenceDto, matchesInput: bool) =
        let next =
            { (promotion
                  (int64 (reviewed.CreatedAt - start).TotalSeconds
                   + 10L)
                  [
                      ReferenceLinkType.BasedOn reviewed.ReferenceId
                  ]) with
                Visibility = reviewed.Visibility
                Ownership = reviewed.Ownership
            }

        advancedContent <- Some(if matchesInput then "a" else "c")
        addedPromotion <- Some next
        references.Enqueue next
        next

    /// Start with only the parent Promotion and move the receiving Branch by Rebase.
    member val ParentOnly = false with get, set

    /// Begin with a clean step whose result differs from the initial receiving root.
    member val LaterConflict = false with get, set

    /// Supply a second parent Promotion with a conflicting binary.
    member _.ParentRoots() =
        references.Enqueue nextParent
        addedPromotion <- Some nextParent
        advancedContent <- Some "c"
        basedOn, nextParent

    /// Check the persisted conflict and its notification and automation projections independently.
    member _.CheckBlockedRoot(expected: DirectoryVersionId) =
        let stored = storedSetEvents () |> Seq.last

        match stored.Event with
        | PromotionSetEventType.Blocked _ ->
            Assert.That(stored.ReceivingDirectoryVersionId, Is.EqualTo(System.Text.Json.Serialization.Skippable.Include expected))
        | _ -> Assert.Fail("Expected a persisted Blocked event.")

        let notification = stored.ToEvent()

        let envelope =
            Grace.Server.EventingPublisher.tryCreateEnvelopeWithCurrentVisibility (Some true) (Grace.Types.Events.GraceEvent.PromotionSetEvent notification)
            |> Option.get

        let published = serialize notification
        Assert.That(published, Does.Not.Contain("ReceivingDirectoryVersionId"))
        Assert.That(envelope.DataJson, Is.EqualTo(published))
        let bytes (value: string) = System.Text.Encoding.UTF8.GetByteCount(value)
        TestContext.Out.WriteLine($"blocked bytes={bytes (serialize stored)} published={bytes published} queries={container.Received.Length}")

    /// Simulate a missing root during a single computation.
    member val MissingRoot = false with get, set

    /// Activate another grain from a serialized copy of the persisted history.
    member _.Replay() =
        let copy = silo.GrainFactory.GetGrain<IPromotionSetActor>(Guid.NewGuid())
        silo.Storage.Seed(copy.GetGrainId(), storedSetEvents ())
        copy.Get "replay"

    /// Artifact lookups made while validating or applying a manual override.
    member _.OverrideReads = overrideReads.ToArray()

    /// Reads the last persisted computation, including the receiving root used for the step.
    member _.LastComputation() =
        storedSetEvents ()
        |> Seq.choose (fun e ->
            match e.Event with
            | PromotionSetEventType.StepsUpdated ([ step ], baseId) -> Some(baseId, step.ComputedAgainstBaseDirectoryVersionId)
            | _ -> Option.None)
        |> Seq.last

    /// Rehydrate an already resolved step whose root differs from both receiving Promotions.
    member _.SeedResolution(next: ReferenceDto) =
        let events = storedSetEvents ()

        let step =
            events
            |> Seq.pick (fun e ->
                match e.Event with
                | PromotionSetEventType.StepsUpdated ([ step ], _) -> Some step
                | _ -> Option.None)

        let resolved =
            { step with
                ComputedAgainstBaseDirectoryVersionId = next.DirectoryId
                ConflictStatus = StepConflictStatus.AutoResolved
                ConflictSummaryArtifactId = Some(Guid.NewGuid())
            }

        let updated: Grace.Actors.PromotionSet.StoredPromotionSetEvent =
            {
                Event = PromotionSetEventType.StepsUpdated([ resolved ], next.ReferenceId)
                Metadata = EventMetadata.New "resolved" "reviewer"
                ReceivingDirectoryVersionId = System.Text.Json.Serialization.Skippable.Skip
            }

        events.Add updated

        silo.Storage.Seed(
            silo
                .GrainFactory
                .GetGrain<IPromotionSetActor>(appliedSetId)
                .GetGrainId(),
            events
        )

        resolved

    /// Send one command with a fresh correlation and read the grain projection.
    member _.Send label command =
        task {
            let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy appliedSetId repositoryId label
            let! result = actor.Handle command (EventMetadata.New label "reviewer")
            let! dto = actor.Get(label + "-read")

            TestContext.Out.WriteLine(
                $"{label} ok={Result.isOk result} status={dto.Status} attempt={dto.StepsComputationAttempt} base={dto.ComputedAgainstParentTerminalPromotionReferenceId} persisted={storedSetEvents().Count}"
            )

            return result, dto
        }

    /// Require a binary content override for conflicting versions of x.bin.
    member _.Conflict() = conflict <- true

    /// Require a validation and optionally supply its passing attempt.
    member _.RequireValidation attempt =
        validate <- true
        passedAttempt <- attempt

    /// Sends Apply as the HTTP route does.
    member _.Apply() =
        let appliedSet = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy appliedSetId repositoryId applyCorrelation
        appliedSet.Handle (PromotionSetCommand.Apply []) (EventMetadata.New applyCorrelation "apply-reviewer")

    /// Completes when the Branch grain asks the applied set for its outcome.
    member _.WhenBranchAsksAppliedSet() = branchAskedAppliedSet.Task

    /// Records Get completion and GetLatestCommit admission inside the Branch activation.
    member _.BranchReads = branchReads.ToArray()

    /// Holds the earlier set's GetEvents from now on; completes when one is held.
    member _.HoldEarlierSetEvents() =
        holdEarlierSetEvents <- true
        earlierSetAsked.Task

    /// Releases held GetEvents calls.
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
            if not this.ParentOnly then references.Enqueue earlierTerminal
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
                            [| ReferenceType.Promotion |],
                            this.BranchVisibility,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = createdMetadata
                }

            silo.Storage.Seed(branchGrainId, List<BranchEvent>([ created ]))

            let step =
                {
                    StepId = Guid.NewGuid()
                    Order = 0
                    OriginalPromotion = { BranchId = input.BranchId; ReferenceId = input.ReferenceId; DirectoryVersionId = appliedDirectoryId }
                    OriginalBasePromotionReferenceId = earlierTerminal.ReferenceId
                    OriginalBaseDirectoryVersionId = earlierTerminal.DirectoryId
                    ComputedAgainstBaseDirectoryVersionId = earlierTerminal.DirectoryId
                    AppliedDirectoryVersionId = appliedDirectoryId
                    ConflictSummaryArtifactId = Option.None
                    ConflictStatus = StepConflictStatus.NoConflicts
                }

            let steps =
                if threeSteps then
                    [
                        for i in 0..2 ->
                            { step with
                                StepId = Guid.NewGuid()
                                Order = i
                                OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
                                OriginalBaseDirectoryVersionId = roots[0]
                                ComputedAgainstBaseDirectoryVersionId = roots[i]
                                AppliedDirectoryVersionId = roots[i + 1]
                            }
                    ]
                elif this.LaterConflict then
                    let clean =
                        { step with
                            StepId = Guid.NewGuid()
                            OriginalPromotion =
                                { BranchId = nextParent.BranchId; ReferenceId = nextParent.ReferenceId; DirectoryVersionId = nextParent.DirectoryId }
                            OriginalBasePromotionReferenceId = basedOn.ReferenceId
                            OriginalBaseDirectoryVersionId = basedOn.DirectoryId
                            AppliedDirectoryVersionId = nextParent.DirectoryId
                        }

                    [ clean; { step with Order = 1 } ]
                else
                    [ step ]

            let setEvent eventType : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                {
                    Event = eventType
                    Metadata = EventMetadata.New "mark-interleave-set" Grace.Shared.Constants.GraceSystemUser
                    ReceivingDirectoryVersionId = System.Text.Json.Serialization.Skippable.Skip
                }

            silo.Storage.Seed(
                appliedSetGrainId,
                List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>(
                    [
                        setEvent (
                            PromotionSetEventType.Created(
                                appliedSetId,
                                ownerId,
                                organizationId,
                                repositoryId,
                                branchId,
                                ResourceVisibility.Public,
                                ResourceOwnership.RepositoryOwned,
                                Option.None
                            )
                        )
                        setEvent (PromotionSetEventType.StepsUpdated(steps, earlierTerminal.ReferenceId))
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

                        if threeSteps && not applied then
                            task {
                                do! context.Invoke()
                                do! this.OnMarked()
                            }
                            :> Task
                        else
                            context.Invoke()
                    else
                        context.Invoke())

            InProcessSilo.Incoming <-
                Func<_, _> (fun context ->
                    task {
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
                        Seq.append references [ basedOn; input ]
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
                                if threeSteps then do! this.OnStored(references.Count - 1)
                                if isTerminalOf appliedSetId stored then do! this.OnTerminalStored()
                                return (Ok(GraceReturnValue.Create stored metadata.CorrelationId): GraceResult<ReferenceDto>)
                            }
                            |> box
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            let directoryGrain (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Exists" when threeSteps -> box (Task.FromResult(Array.contains directoryVersionId roots))
                    | "Get" when threeSteps -> box (Task.FromResult(trees[Array.findIndex ((=) directoryVersionId) roots]))
                    | "Get" when this.MissingRoot -> box (Task.FromResult Grace.Types.DirectoryVersion.DirectoryVersionDto.Default)
                    | "Get"
                    | "GetRecursiveDirectoryVersions" when
                        addedPromotion.IsSome
                        && List.contains
                            directoryVersionId
                            [
                                earlierTerminal.DirectoryId
                                basedOn.DirectoryId
                                addedPromotion.Value.DirectoryId
                                appliedDirectoryId
                            ]
                        ->
                        // Empty roots with distinct identities let recompute reuse the receiving root.
                        let root = Grace.Shared.Constants.RootDirectoryPath

                        let directory =
                            DirectoryVersion(
                                DirectoryVersionId = directoryVersionId,
                                RelativePath = root,
                                Sha256Hash = Grace.Shared.Services.computeSha256ForDirectoryEntries root [],
                                Blake3Hash = Grace.Shared.Services.computeBlake3ForDirectory root []
                            )

                        if conflict
                           && directoryVersionId <> earlierTerminal.DirectoryId then
                            let hash =
                                String.replicate
                                    64
                                    (if directoryVersionId = appliedDirectoryId then "a"
                                     else if directoryVersionId = basedOn.DirectoryId then "b"
                                     else defaultArg advancedContent "b")

                            directory.Files.Add(FileVersion(RelativePath = "x.bin", IsBinary = true, Sha256Hash = hash, Blake3Hash = hash, Size = 1L))

                            let entries =
                                [
                                    Grace.Shared.Services.DirectoryVersionPreimageEntry.File "x.bin" 1L hash hash
                                ]

                            directory.Sha256Hash <- Grace.Shared.Services.computeSha256ForDirectoryEntries root entries
                            directory.Blake3Hash <- Grace.Shared.Services.computeBlake3ForDirectory root entries

                        let dto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory }

                        if methodInfo.Name = "Get" then
                            box (Task.FromResult dto)
                        else
                            box (Task.FromResult [| dto |])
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
                                if holdEarlierSetEvents then
                                    earlierSetAsked.TrySetResult() |> ignore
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
                let key =
                    if grainInterface = typeof<IRepositoryPermissionActor> then
                        Guid.Parse(string key)
                    else
                        unbox<Guid> key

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
                elif grainInterface = typeof<IRepositoryActor>
                     && key = repositoryId
                     && addedPromotion.IsSome then
                    let repository =
                        ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" -> box (Task.FromResult { Grace.Types.Repository.RepositoryDto.Default with RepositoryId = repositoryId })
                            | name -> failwith $"Unexpected Repository call {name}.")

                    box (
                        ActorTestHarness.turnGated<IGatedRepositoryActor>
                            (SimulatedGrainTurns($"repository/{key:N}", responseTimeout))
                            (grainId "repository" key)
                            repository
                    )
                elif grainInterface = typeof<IValidationSetActor> then
                    let dto =
                        { Grace.Types.Validation.ValidationSetDto.Default with
                            RepositoryId = repositoryId
                            ValidationSetId = validationId
                            TargetBranchId = branchId
                            Validations =
                                [
                                    {
                                        Name = "required"
                                        Version = "1"
                                        RequiredForApply = true
                                        ExecutionMode = Grace.Types.Validation.ValidationExecutionMode.Synchronous
                                    }
                                ]
                        }

                    let stub = ActorTestHarness.dispatchProxy<IValidationSetActor> (fun _ _ -> box (Task.FromResult(Some dto)))

                    box (
                        ActorTestHarness.turnGated<IGatedValidationSetActor>
                            (SimulatedGrainTurns("validation", responseTimeout))
                            (grainId "validation" key)
                            stub
                    )
                elif grainInterface = typeof<IValidationResultActor>
                     && key = resultId then
                    let dto =
                        { Grace.Types.Validation.ValidationResultDto.Default with
                            RepositoryId = repositoryId
                            ValidationResultId = resultId
                            PromotionSetId = Some appliedSetId
                            StepsComputationAttempt = passedAttempt
                            ValidationName = "required"
                            ValidationVersion = "1"
                            Output = { Status = Grace.Types.Validation.ValidationStatus.Pass; Summary = "pass"; ArtifactIds = [] }
                        }

                    let stub = ActorTestHarness.dispatchProxy<IValidationResultActor> (fun _ _ -> box (Task.FromResult(Some dto)))

                    box (
                        ActorTestHarness.turnGated<IGatedValidationResultActor>
                            (SimulatedGrainTurns("result", responseTimeout))
                            (grainId "validationresult" key)
                            stub
                    )
                elif grainInterface = typeof<IArtifactActor> then
                    let stub =
                        ActorTestHarness.dispatchProxy<IArtifactActor> (fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" ->
                                overrideReads.Enqueue key
                                box (Task.FromResult(Option.None: Grace.Types.Artifact.ArtifactMetadata option))
                            | "Handle" -> box (Task.FromResult(Error(GraceError.Create "offline" "trace"): GraceResult<string>))
                            | name -> failwith $"Unexpected Artifact call {name}.")

                    box (ActorTestHarness.turnGated<IGatedArtifactActor> (SimulatedGrainTurns("artifact", responseTimeout)) (grainId "artifact" key) stub)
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
                elif threeSteps
                     && grainInterface = typeof<IRepositoryPermissionActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryPermissionActor> (fun methodInfo _ ->
                            if methodInfo.Name <> "GetPathPermissions" then failwith methodInfo.Name
                            box (Task.FromResult([]: PathPermission list)))
                        |> ActorTestHarness.turnGated<IGatedRepositoryPermissionActor>
                            (SimulatedGrainTurns("permission", gateLimit))
                            (grainId "repositorypermission" key)
                    )
                elif threeSteps
                     && grainInterface = typeof<IRepositoryActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryActor> (fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then failwith methodInfo.Name

                            box (
                                Task.FromResult
                                    { Grace.Types.Repository.RepositoryDto.Default with
                                        RepositoryId = repositoryId
                                        OwnerId = ownerId
                                        OrganizationId = organizationId
                                        UpdatedAt = Some start
                                    }
                            ))
                        |> ActorTestHarness.turnGated<IGatedRepositoryActor> (SimulatedGrainTurns("repository", gateLimit)) (grainId "repository" key)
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
                    .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(resolver)
                    .BuildServiceProvider()

            container <-
                Grace.Server.Unit.Tests.RecordingReferenceContainer (fun query options ->
                    if
                        threeSteps
                        && query.QueryText.Contains("created.DirectoryId IN")
                    then
                        let ids =
                            query.GetQueryParameters()
                            |> Seq.choose (fun struct (name, value) -> if name.StartsWith("@directory") then Some(string value) else Option.None)
                            |> Set.ofSeq

                        [
                            references.ToArray()
                            |> Array.filter (fun r -> ids.Contains(string r.DirectoryId))
                            |> Array.map (RecordedReferenceStorage.storedRow >> box)
                        ]
                    elif validate
                         && (query.GetQueryParameters()
                             |> Seq.exists (fun struct (k, v) ->
                                 k = "@grainType"
                                 && string v = Grace.Actors.Constants.StateName.ValidationSet)) then
                        [
                            [|
                                box (Grace.Actors.Services.ActorIdValue(id = string validationId))
                            |]
                        ]
                    elif passedAttempt.IsSome
                         && (query.GetQueryParameters()
                             |> Seq.exists (fun struct (k, v) ->
                                 k = "@attempt"
                                 && unbox<int> v = passedAttempt.Value)) then
                        [
                            [|
                                box (Grace.Actors.Services.ActorIdValue(id = string resultId))
                            |]
                        ]
                    elif query.QueryText.Contains("@parentBranchId") then
                        [ Array.empty ]
                    else
                        let pages =
                            RecordedReferenceStorage.answer
                                (references.ToArray()
                                 |> Array.filter (fun r -> r.BranchId = branchId))
                                query
                                options
                        // Reference.Created inherits the Branch visibility through event metadata.
                        match addedPromotion with
                        | Some next ->
                            for page in pages do
                                for row in page do
                                    let created =
                                        (row :?> Grace.Actors.Services.ReferenceEventValue)
                                            .State[0]

                                    match created.Event with
                                    | ReferenceEventType.Created (id, _, _, _, _, _, _, _, _, _, _, _) when id = next.ReferenceId ->
                                        created.Metadata.Properties[ "InheritedVisibility" ] <- string next.Visibility
                                        created.Metadata.Properties[ "InheritedOwnership" ] <- string next.Ownership
                                    | _ -> ()
                        | _ -> ()

                        pages)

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

    /// Fail on an SDK error before inspecting the server's response.
    let value (result: GraceResult<'T>) =
        match result with
        | Ok response -> response.ReturnValue
        | Error error -> failwith (serialize error)

    /// Send real SDK requests over loopback. Only bearer validation and scope resolution are local substitutes.
    let serve (fixture: Fixture) (body: unit -> Task) =
        task {
            let builder = WebApplication.CreateBuilder(Array.empty<string>)

            let permissions =
                ActorTestHarness.dispatchProxy<Grace.Server.Security.IGracePermissionEvaluator> (fun methodInfo _ ->
                    if methodInfo.Name <> "CheckAsync" then failwith methodInfo.Name
                    box (Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "No repository administration"))))

            builder.Services.AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(permissions)
            |> ignore

            builder
                .Services
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
            |> ignore

            use app = builder.Build()
            let token = Guid.NewGuid().ToString("N")

            let ids =
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = fixture.RepositoryId
                    RepositoryIdString = string fixture.RepositoryId
                    BranchId = fixture.BranchId
                    BranchIdString = string fixture.BranchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            app.Run(
                RequestDelegate (fun context ->
                    task {
                        if context.Request.Headers.Authorization.ToString()
                           <> $"Bearer {token}" then
                            context.Response.StatusCode <- 401
                        else
                            context.User <-
                                ClaimsPrincipal(
                                    ClaimsIdentity(
                                        [
                                            Claim("grace_user_id", "apply-reviewer")
                                            Claim(ClaimTypes.Name, "apply-reviewer")
                                        ],
                                        "local"
                                    )
                                )

                            context.Items[ nameof GraceIds ] <- ids

                            context.Items[ Grace.Shared.Constants.CorrelationId ] <-
                                context
                                    .Request
                                    .Headers[
                                        Grace.Shared.Constants.CorrelationIdHeaderKey
                                    ]
                                    .ToString()

                            let handler =
                                match context.Request.Path.Value.ToLowerInvariant() with
                                | "/promotion-set/apply" -> Grace.Server.PromotionSet.Apply
                                | "/branch/get" -> Grace.Server.Branch.Get
                                | "/directory/get" -> Grace.Server.DirectoryVersion.Get
                                | other -> failwith other

                            let! _ = handler (fun _ -> Task.FromResult Option.None) context
                            ()
                    })
            )

            app.Urls.Add("http://127.0.0.1:0")
            do! app.StartAsync()
            let key = Grace.Shared.Constants.EnvironmentVariables.GraceServerUri
            let previous = Environment.GetEnvironmentVariable key
            let previousLogger = Grace.Server.ApplicationContext.loggerFactory

            try
                Grace.Server.ApplicationContext.loggerFactory <- app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                Environment.SetEnvironmentVariable(key, Seq.exactlyOne app.Urls)
                Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))
                do! body ()
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLogger
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.SetEnvironmentVariable(key, previous)
        }

    /// Advance a Private receiving Branch from P to direct RepositoryOwned Q before Apply.
    let privateAdvance (body: Fixture -> ReferenceDto -> Task) =
        task {
            let fixture = Fixture.Create(ownerId, organizationId, start)
            fixture.BranchVisibility <- ResourceVisibility.Private

            do!
                fixture.Run(
                    responseTimeout,
                    gateLimit,
                    applyCorrelation,
                    fun active ->
                        let next = active.AddPromotion(ResourceVisibility.Private, ResourceOwnership.RepositoryOwned, [])
                        body active next
                )
        }

    /// With no terminal Promotion the reviewed binary belongs to the initial receiving root.
    [<TestCase(true, false);
      TestCase(true, true);
      TestCase(false, true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ParentRootConflict(advance: bool, retry: bool) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.ParentOnly <- true
        fixture.LaterConflict <- not advance

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            fun active ->
                task {
                    active.Conflict()
                    let first, second = active.ParentRoots()
                    let branch = active.Branch "parent"
                    let! seeded = branch.Handle (BranchCommand.Rebase(Guid.NewGuid(), first.ReferenceId)) (EventMetadata.New "seed-parent" "writer")
                    Assert.That(Result.isOk seeded, Is.True, sprintf "%A" seeded)
                    let! initial = branch.Get "initial"
                    Assert.That(initial.BasedOn.DirectoryId, Is.EqualTo(first.DirectoryId))
                    let! _, prior = active.Send "review" (PromotionSetCommand.Apply [])
                    Assert.That(prior.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                    Assert.That(prior.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some Guid.Empty))
                    active.CheckBlockedRoot(first.DirectoryId)
                    let attempt = prior.StepsComputationAttempt
                    let precheck = Grace.Server.PromotionSet.tryGetConflictResolutionPrecheckError true
                    Assert.That(precheck prior attempt "review", Is.EqualTo(Option.None: GraceError option))

                    if advance then
                        let! moved = branch.Handle (BranchCommand.Rebase(Guid.NewGuid(), second.ReferenceId)) (EventMetadata.New "move" "writer")
                        Assert.That(Result.isOk moved, Is.True, sprintf "%A" moved)

                    let! current = branch.Get "current"
                    TestContext.Out.WriteLine($"roots={initial.BasedOn.DirectoryId},{current.BasedOn.DirectoryId}")

                    Assert.That(
                        current.BasedOn.DirectoryId
                        <> initial.BasedOn.DirectoryId,
                        Is.EqualTo(advance)
                    )

                    if retry then
                        let recompute = PromotionSetCommand.RecomputeStepsIfStale Option.None
                        active.MissingRoot <- true
                        let! _, failed = active.Send "fail" recompute
                        active.MissingRoot <- false
                        Assert.That(failed.Status, Is.EqualTo(PromotionSetStatus.Failed))
                        let! _, replaced = active.Send "retry" recompute
                        Assert.That(replaced.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                        active.CheckBlockedRoot(current.BasedOn.DirectoryId)

                    let artifact = Guid.NewGuid()
                    let choice = { FilePath = "x.bin"; Accepted = true; OverrideContentArtifactId = Some artifact }
                    let! result, after = active.Send "manual" (PromotionSetCommand.ResolveConflicts((List.last prior.Steps).StepId, attempt, [ choice ]))
                    Assert.That(after.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some Guid.Empty))
                    TestContext.Out.WriteLine($"override reads={active.OverrideReads.Length}")

                    if advance then
                        Assert.That(active.OverrideReads, Is.Empty, "Old choice reached override handling on a different parent root.")
                        Assert.That(after.StepsComputationAttempt, Is.EqualTo(attempt + 1))
                        Assert.That((precheck after attempt "late").IsSome, Is.True)
                    else
                        Assert.That(active.OverrideReads, Is.EqualTo([| artifact |]))
                        Assert.That(after.StepsComputationAttempt, Is.EqualTo(attempt))

                    Assert.That(Result.isError result, Is.True)
                    let! replay = active.Replay()
                    Assert.That(replay.StepsComputationAttempt, Is.EqualTo(after.StepsComputationAttempt))
                }
        )

    /// StepsUpdated retires the prior conflict even when the next computation blocks again.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SuccessfulRecomputeClearsReviewedBase() =
        privateAdvance (fun fixture reviewed ->
            task {
                fixture.Conflict()
                let! _, prior = fixture.Send "review" (PromotionSetCommand.Apply [])
                Assert.That(prior.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                let clean = fixture.AdvanceAfterReview(reviewed, true)
                let retry = PromotionSetCommand.RecomputeStepsIfStale Option.None
                let! _, ready = fixture.Send "clean" retry
                Assert.That(ready.Status, Is.EqualTo(PromotionSetStatus.Ready))
                Assert.That(ready.StepsComputationAttempt, Is.EqualTo(prior.StepsComputationAttempt + 1))
                let current = fixture.AdvanceAfterReview(clean, false)
                let! _, next = fixture.Send "conflict" retry
                Assert.That(next.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(next.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some current.ReferenceId))
                Assert.That(next.StepsComputationAttempt, Is.EqualTo(ready.StepsComputationAttempt))
                let! replay = fixture.Replay()
                Assert.That(replay.StepsComputationAttempt, Is.EqualTo(ready.StepsComputationAttempt))
            })

    /// A failed computation must preserve the last reviewed conflict until a replacement is published.
    [<TestCase(false, true);
      TestCase(true, true);
      TestCase(false, false);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedRecomputeBetweenConflicts(failOnNewBase: bool, advance: bool) =
        privateAdvance (fun fixture reviewed ->
            task {
                fixture.Conflict()
                let! _, prior = fixture.Send "review" (PromotionSetCommand.Apply [])
                Assert.That(prior.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                let failedBase = if failOnNewBase then fixture.AdvanceAfterReview(reviewed, false) else reviewed
                let retry = PromotionSetCommand.RecomputeStepsIfStale Option.None
                fixture.MissingRoot <- true
                let! _, failed = fixture.Send "missing" retry
                fixture.MissingRoot <- false
                Assert.That(failed.Status, Is.EqualTo(PromotionSetStatus.Failed))
                Assert.That(failed.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some failedBase.ReferenceId))
                Assert.That(failed.StepsComputationAttempt, Is.EqualTo(prior.StepsComputationAttempt))

                let current =
                    if advance && not failOnNewBase then
                        fixture.AdvanceAfterReview(reviewed, false)
                    else
                        failedBase

                let! _, next = fixture.Send "retry" retry
                Assert.That(next.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(next.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some current.ReferenceId))
                Assert.That(next.Steps.Head.StepId, Is.EqualTo(prior.Steps.Head.StepId))
                let! replay = fixture.Replay()
                Assert.That(replay.StepsComputationAttempt, Is.EqualTo(next.StepsComputationAttempt))
                Assert.That(replay.Status, Is.EqualTo(next.Status))
                let artifact = Guid.NewGuid()
                let choice = { FilePath = "x.bin"; Accepted = true; OverrideContentArtifactId = Some artifact }

                let! result, _ =
                    fixture.Send "original" (PromotionSetCommand.ResolveConflicts(prior.Steps.Head.StepId, prior.StepsComputationAttempt, [ choice ]))

                if advance then
                    Assert.That(fixture.OverrideReads, Is.Empty, "The pre-failure choice reached override handling on a replacement base.")
                    Assert.That(next.StepsComputationAttempt, Is.EqualTo(prior.StepsComputationAttempt + 1))

                    match result with
                    | Error e -> Assert.That(e.Error, Is.EqualTo("StepsComputationAttempt does not match current PromotionSet state."))
                    | Ok _ -> Assert.Fail("Stale choice accepted.")
                else
                    Assert.That(next.StepsComputationAttempt, Is.EqualTo(prior.StepsComputationAttempt))
                    Assert.That(fixture.OverrideReads, Is.EqualTo([| artifact |]))
            })

    /// A choice may pass the HTTP precheck just before a notification replaces its conflict.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InterveningBlockedRecomputeBeforeManualChoice() =
        privateAdvance (fun fixture reviewed ->
            task {
                fixture.Conflict()
                let! _, blocked = fixture.Send "review" (PromotionSetCommand.Apply [])
                Assert.That(blocked.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(blocked.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some reviewed.ReferenceId))
                let oldAttempt = blocked.StepsComputationAttempt
                let precheck = Grace.Server.PromotionSet.tryGetConflictResolutionPrecheckError true
                Assert.That(precheck blocked oldAttempt "review", Is.EqualTo(Option.None: GraceError option))
                let artifactId = Guid.NewGuid()
                let decision = { FilePath = "x.bin"; Accepted = true; OverrideContentArtifactId = Some artifactId }
                let pending = PromotionSetCommand.ResolveConflicts(blocked.Steps.Head.StepId, blocked.StepsComputationAttempt, [ decision ])
                let current = fixture.AdvanceAfterReview(reviewed, false)
                let! _, replaced = fixture.Send "notification" (PromotionSetCommand.RecomputeStepsIfStale(Some "Branch advanced"))
                Assert.That(replaced.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(replaced.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some current.ReferenceId))
                Assert.That(replaced.Steps.Head.StepId, Is.EqualTo(blocked.Steps.Head.StepId))
                let stale = "StepsComputationAttempt does not match current PromotionSet state."

                match precheck replaced oldAttempt "late" with
                | Some error -> Assert.That(error.Error, Is.EqualTo(stale))
                | Option.None -> Assert.Fail("The prior attempt passed the conflict resolution precheck after blocked recomputation.")

                let! result, after = fixture.Send "manual" pending
                Assert.That(fixture.OverrideReads, Is.Empty, "A stale choice from before a blocked recompute must not reach override handling.")

                match result with
                | Error error -> Assert.That(error.Error, Is.EqualTo(stale))
                | Ok _ -> Assert.Fail("An in-flight stale choice was accepted.")

                Assert.That(after.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(after.StepsComputationAttempt, Is.EqualTo(oldAttempt + 1))
                Assert.That(precheck after after.StepsComputationAttempt "fresh", Is.EqualTo(Option.None: GraceError option))

                let! fresh, _ =
                    fixture.Send "fresh" (PromotionSetCommand.ResolveConflicts(after.Steps.Head.StepId, after.StepsComputationAttempt, [ decision ]))

                Assert.That(fixture.OverrideReads, Is.EqualTo([| artifactId |]))

                match fresh with
                | Error error -> Assert.That(error.Error, Is.EqualTo("Manual override artifact was not found."))
                | Ok _ -> Assert.Fail("The submitted override does not exist.")
            })

    /// A missing override distinguishes a submitted decision from a fresh computation against the new base.
    [<TestCase(false, false);
      TestCase(true, false);
      TestCase(true, true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ResolveConflictsUsesManualOverrideOnlyOnReviewedBase(advance: bool, matchesInput: bool) =
        privateAdvance (fun fixture reviewed ->
            task {
                fixture.Conflict()
                let! _, blocked = fixture.Send "review" (PromotionSetCommand.Apply [])
                Assert.That(blocked.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(blocked.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some reviewed.ReferenceId))
                let current = if advance then fixture.AdvanceAfterReview(reviewed, matchesInput) else reviewed
                let artifactId = Guid.NewGuid()
                let decision = { FilePath = "x.bin"; Accepted = true; OverrideContentArtifactId = Some artifactId }

                let! result, after =
                    fixture.Send "manual" (PromotionSetCommand.ResolveConflicts(blocked.Steps.Head.StepId, blocked.StepsComputationAttempt, [ decision ]))

                Assert.That(after.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some current.ReferenceId))

                if advance then
                    Assert.That(fixture.OverrideReads, Is.Empty, "A stale manual decision must not load its override on the new receiving base.")

                    if matchesInput then
                        Assert.That(Result.isOk result, Is.True, $"{result}")
                        Assert.That(after.Status, Is.EqualTo(PromotionSetStatus.Ready))
                        Assert.That(after.Steps.Head.AppliedDirectoryVersionId, Is.EqualTo(current.DirectoryId))
                    else
                        Assert.That(Result.isError result, Is.True)
                        Assert.That(after.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                        Assert.That(after.StepsComputationError, Is.EqualTo(Some PromotionSetBlockedReason.BinaryConflictRequiresManualOverride.Message))
                else
                    Assert.That(fixture.OverrideReads, Is.EqualTo([| artifactId |]))

                    match result with
                    | Error e -> Assert.That(e.Error, Is.EqualTo("Manual override artifact was not found."))
                    | Ok _ -> Assert.Fail("The submitted override does not exist.")
            })

    /// A binary decision without override content cannot erase the conflict by returning to P.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ResolveConflictsKeepsPrivateReceivingBase() =
        privateAdvance (fun fixture next ->
            task {
                fixture.Conflict()
                let! _, first = fixture.Send "first" (PromotionSetCommand.Apply [])
                Assert.That(first.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(first.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some next.ReferenceId))
                let decision = { FilePath = "x.bin"; Accepted = true; OverrideContentArtifactId = Option.None }

                let! result, middle =
                    fixture.Send "resolve" (PromotionSetCommand.ResolveConflicts(first.Steps.Head.StepId, first.StepsComputationAttempt, [ decision ]))

                let! _, last = fixture.Send "again" (PromotionSetCommand.Apply [])
                Assert.That(middle.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some next.ReferenceId), "ResolveConflicts must stay on Q.")
                Assert.That(Result.isError result, Is.True)
                Assert.That(middle.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(last.Status, Is.EqualTo(PromotionSetStatus.Blocked))
                Assert.That(last.StepsComputationAttempt, Is.EqualTo(first.StepsComputationAttempt))
            })

    /// A passing validation on Q remains valid through an intervening stale check and Apply.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputePreservesValidatedAttemptOnPrivateBranch() =
        privateAdvance (fun fixture next ->
            task {
                fixture.RequireValidation Option.None
                let! result, first = fixture.Send "first" (PromotionSetCommand.Apply [])

                match result with
                | Error e -> Assert.That(e.Error, Does.Contain("Required validations have not passed"))
                | Ok _ -> Assert.Fail("Apply should wait for validation.")

                Assert.That(first.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some next.ReferenceId))
                fixture.RequireValidation(Some first.StepsComputationAttempt)
                let! checkedResult, middle = fixture.Send "check" (PromotionSetCommand.RecomputeStepsIfStale Option.None)
                let! applied, last = fixture.Send "again" (PromotionSetCommand.Apply [])

                Assert.That(
                    middle.ComputedAgainstParentTerminalPromotionReferenceId,
                    Is.EqualTo(Some next.ReferenceId),
                    "RecomputeStepsIfStale must stay on Q."
                )

                Assert.That(Result.isOk checkedResult, Is.True)
                Assert.That(Result.isOk applied, Is.True, $"{applied}")
                Assert.That(last.StepsComputationAttempt, Is.EqualTo(first.StepsComputationAttempt))
                Assert.That(fixture.AppliedTerminal().Links, Does.Contain(ReferenceLinkType.BasedOn next.ReferenceId))
            })

    /// A stored resolution survives a candidate retry and is the root Apply publishes.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryPreservesResolvedStepOnPrivateBranch() =
        privateAdvance (fun fixture next ->
            task {
                let resolved = fixture.SeedResolution next
                let! result, ready = fixture.Send "retry" (PromotionSetCommand.RecomputeStepsIfStale(Some "candidate retry"))
                let! applied, last = fixture.Send "again" (PromotionSetCommand.Apply [])
                Assert.That(Result.isOk result, Is.True)
                Assert.That(ready.Steps.Head, Is.EqualTo(resolved), "Retry must keep the stored resolution.")
                Assert.That(Result.isOk applied, Is.True, $"{applied}")
                Assert.That(last.Steps.Head, Is.EqualTo(resolved))
                Assert.That(fixture.AppliedTerminal().DirectoryId, Is.EqualTo(resolved.AppliedDirectoryVersionId))
            })

    /// Decision 47A. The receiving Branch advanced after computation. Apply must use its new direct Promotion.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyRecomputesAgainstDirectPromotion(isPrivate: bool) =
        runFixture (fun fixture ->
            task {
                let next =
                    fixture.AddPromotion((if isPrivate then ResourceVisibility.Private else ResourceVisibility.Public), ResourceOwnership.RepositoryOwned, [])

                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                let terminal = fixture.AppliedTerminal()

                Assert.That(
                    terminal.Links,
                    Does.Contain(ReferenceLinkType.BasedOn next.ReferenceId),
                    "Apply must base its terminal on the latest direct RepositoryOwned Promotion."
                )

                Assert.That(fixture.LastComputation(), Is.EqualTo((next.ReferenceId, next.DirectoryId)))
                Assert.That(terminal.DirectoryId, Is.EqualTo(next.DirectoryId))
            })

    /// The direct RepositoryOwned exception must not admit private contributor work or private set terminals.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyKeepsPreviousBaseForExcludedPrivatePromotion(isTerminal: bool) =
        runFixture (fun fixture ->
            task {
                let previous, _ = fixture.LastComputation()

                let ownership, links =
                    if isTerminal then
                        ResourceOwnership.RepositoryOwned,
                        [
                            ReferenceLinkType.IncludedInPromotionSet fixture.OtherSetId
                            ReferenceLinkType.PromotionSetTerminal fixture.OtherSetId
                        ]
                    else
                        ResourceOwnership.ContributorOwned, []

                fixture.AddPromotion(ResourceVisibility.Private, ownership, links)
                |> ignore

                let! result = fixture.Apply()
                Assert.That(Result.isOk result, Is.True, $"{result}")
                Assert.That(fixture.AppliedTerminal().Links, Does.Contain(ReferenceLinkType.BasedOn previous))
            })

    /// A completed Branch read must name exactly the old or committed tree, even while step References exist.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ThreeStepApplyExposesOnlyCompleteBranchTrees() =
        let fixture = Fixture.Create(ownerId, organizationId, start, threeSteps = true)
        let repository = string fixture.RepositoryId
        let branch = string fixture.BranchId

        let read label =
            task {
                let! result = Grace.SDK.Branch.Get(Branch.GetBranchParameters(RepositoryId = repository, BranchId = branch, CorrelationId = label))
                return (value result).LatestPromotion
            }

        let check label index (observed: ReferenceDto) =
            task {
                let expected = fixture.Stored[index]
                TestContext.Out.WriteLine($"{label} Reference={observed.ReferenceId} root={observed.DirectoryId}")
                Assert.That(observed.ReferenceId, Is.EqualTo(expected.ReferenceId), $"{label} complete Reference")
                Assert.That(observed.DirectoryId, Is.EqualTo(fixture.Roots[index]), $"{label} complete root")

                let! result =
                    Grace.SDK.DirectoryVersion.Get(
                        DirectoryVersion.GetParameters(
                            RepositoryId = repository,
                            DirectoryVersionId = string observed.DirectoryId,
                            CorrelationId = $"tree-{label}"
                        )
                    )

                let directory = (value result).DirectoryVersion
                Assert.That(directory.DirectoryVersionId, Is.EqualTo(observed.DirectoryId))
                Assert.That(directory.Sha256Hash, Is.EqualTo(observed.Sha256Hash))
                Assert.That(directory.Blake3Hash, Is.EqualTo(observed.Blake3Hash))
                Assert.That(directory.Directories, Is.Empty)

                let actual =
                    directory.Files
                    |> Seq.map (fun f -> string f.RelativePath, string f.Sha256Hash, string f.Blake3Hash)
                    |> Seq.sort
                    |> Seq.toArray

                let paths =
                    if index = 0 then
                        [| "keep.txt" |]
                    else
                        [|
                            "a.txt"
                            "b.txt"
                            "c.txt"
                            "keep.txt"
                        |]

                Assert.That(
                    actual,
                    Is.EqualTo(
                        paths
                        |> Array.map (fun p -> p, $"sha-{p}", $"blake-{p}")
                    ),
                    $"{label} exact files"
                )

                TestContext.Out.WriteLine(serialize actual)
            }

        fixture.Run(
            TimeSpan.FromSeconds 30.,
            gateLimit,
            applyCorrelation,
            fun _ ->
                serve fixture (fun () ->
                    task {
                        let! before = read "before"
                        do! check "before" 0 before
                        let signals () = Array.init 4 (fun _ -> TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                        let stored, release = signals (), signals ()

                        fixture.OnStored <-
                            fun i ->
                                stored[ i - 1 ].SetResult()
                                release[ i - 1 ].Task.WaitAsync(gateLimit)

                        fixture.OnMarked <-
                            fun () ->
                                stored[ 3 ].SetResult()
                                release[ 3 ].Task.WaitAsync(gateLimit)

                        let apply =
                            Grace.SDK.PromotionSet.Apply(
                                PromotionSet.ApplyPromotionSetParameters(
                                    RepositoryId = repository,
                                    PromotionSetId = string fixture.AppliedSetId,
                                    CorrelationId = applyCorrelation
                                )
                            )

                        let requests = ResizeArray<Task>()
                        requests.Add apply

                        /// Invalidate only through the real Branch grain. Count queries before any tree lookup.
                        let rebuild i =
                            task {
                                let label = $"rebuild-{i}"

                                do!
                                    (fixture.Branch(label).MarkForRecompute label)
                                        .WaitAsync(gateLimit)

                                let baseline = fixture.Queries
                                let reading = read label
                                requests.Add reading

                                if i = 3 then
                                    let! _ =
                                        Task
                                            .WhenAny(reading :> Task, fixture.WhenBranchAsksAppliedSet())
                                            .WaitAsync(gateLimit)

                                    Assert.That(
                                        fixture
                                            .WhenBranchAsksAppliedSet()
                                            .IsCompletedSuccessfully,
                                        Is.True,
                                        "terminal lookup reached PromotionSet"
                                    )
                                else
                                    let! _ = reading.WaitAsync(gateLimit)
                                    ()

                                let delta = fixture.Queries - baseline
                                TestContext.Out.WriteLine($"{label} query delta={delta}")
                                Assert.That(delta, Is.GreaterThan(0), $"{label} queried storage")
                                return reading
                            }

                        try

                            for i in 1..3 do
                                let! _ =
                                    Task
                                        .WhenAny(stored[i - 1].Task, apply :> Task)
                                        .WaitAsync(gateLimit)

                                if apply.IsCompleted then
                                    value apply.Result |> ignore
                                    failwith "Apply returned before checkpoint"

                                let prefix = fixture.Stored

                                TestContext.Out.WriteLine(
                                    $"stored {i}: {serialize (
                                                       prefix
                                                       |> Array.map (fun r -> r.ReferenceId, r.DirectoryId)
                                                   )}"
                                )

                                Assert.That(prefix |> Array.map (fun r -> r.DirectoryId), Is.EqualTo(fixture.Roots[0..i]))
                                Assert.That(fixture.AppliedEvents(), Is.Empty)
                                Assert.That(prefix[i].Links, Does.Contain(ReferenceLinkType.IncludedInPromotionSet fixture.AppliedSetId))
                                Assert.That(prefix[i].Links, Does.Contain(ReferenceLinkType.BasedOn prefix[i - 1].ReferenceId))

                                Assert.That(
                                    prefix[i].Links
                                    |> Seq.contains (ReferenceLinkType.PromotionSetTerminal fixture.AppliedSetId),
                                    Is.EqualTo((i = 3))
                                )

                                let warm = read $"warm-{i}"
                                requests.Add warm
                                let! observed = warm.WaitAsync(gateLimit)
                                do! check $"warm-{i}" 0 observed

                                if i < 3 then
                                    let! rebuilt = rebuild i
                                    do! check $"rebuild-{i}" 0 rebuilt.Result
                                    release[ i - 1 ].SetResult()

                            // Keep the terminal read outstanding. Waiting for its result here would block Apply.
                            let! pending = rebuild 3
                            Assert.That(fixture.AppliedEvents(), Is.Empty)
                            Assert.That(pending.IsCompleted, Is.False, "terminal read before Reference reply")
                            release[ 2 ].SetResult()

                            let! _ =
                                Task
                                    .WhenAny(stored[3].Task, apply :> Task)
                                    .WaitAsync(gateLimit)

                            Assert.That(stored[3].Task.IsCompletedSuccessfully, Is.True)
                            Assert.That(fixture.AppliedEvents(), Is.Empty)
                            TestContext.Out.WriteLine($"marked before Applied, terminal read completed={pending.IsCompleted}")
                            Assert.That(pending.IsCompleted, Is.False, "terminal read before Applied")
                            release[ 3 ].SetResult()
                            let! result = apply.WaitAsync(gateLimit)
                            value result |> ignore
                            Assert.That(fixture.Stored.Length, Is.EqualTo(4))
                            let terminal = fixture.Stored[3]

                            Assert.That(
                                (fixture.AppliedEvents() |> Array.exactlyOne)
                                    .Event,
                                Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId)
                            )

                            let! observed = pending.WaitAsync(gateLimit)
                            do! check "released" 3 observed
                            let! after = read "after"
                            do! check "after" 3 after
                        with
                        | error ->
                            // Let the outstanding requests finish while their server and silo are still alive.
                            for gate in release do
                                gate.TrySetResult() |> ignore

                            try
                                do!
                                    Task
                                        .WhenAll(requests)
                                        .WaitAsync(TimeSpan.FromSeconds 20.)
                            with
                            | cleanup -> TestContext.Out.WriteLine($"Drain reported {cleanup.Message}")

                            TestContext.Out.WriteLine(
                                $"Drained requests: {requests
                                                     |> Seq.filter (fun request -> request.IsCompleted)
                                                     |> Seq.length}/{requests.Count}"
                            )

                            System
                                .Runtime
                                .ExceptionServices
                                .ExceptionDispatchInfo
                                .Capture(error)
                                .Throw()
                    })
        )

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
                let! _ = fixture.Branch("warm").Get "warm"
                let held = fixture.HoldEarlierSetEvents()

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
                            return! fixture.Apply()
                        finally
                            fixture.ReleaseEarlierSetEvents()
                    }

                Assert.That(Result.isOk apply, Is.True, $"{apply}")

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
                let! _ = fixture.Branch("warm").Get "warm"
                let held = fixture.HoldReminder()

                let delete =
                    outside (fun () ->
                        task {
                            let metadata = EventMetadata.New "logical-delete" "writer"
                            metadata.Properties[ "RepositoryLogicalDeleteDays" ] <- "1"

                            return! fixture.Branch("logical-delete").Handle (BranchCommand.DeleteLogical(false, "owned fixture", false, Option.None)) metadata
                        })

                do! held.WaitAsync(gateLimit)

                let! apply =
                    task {
                        try
                            return! fixture.Apply()
                        finally
                            fixture.ReleaseReminder()
                    }

                Assert.That(Result.isOk apply, Is.True, $"{apply}")

                let! deleted = delete.WaitAsync(gateLimit)
                Assert.That(Result.isOk deleted, Is.True, $"{deleted}")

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
