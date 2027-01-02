namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Types.Authorization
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
open Microsoft.AspNetCore.Connections
open Microsoft.AspNetCore.Http
open System.Security.Claims
open Grace.Shared.Parameters
open Giraffe

/// A PromotionQueue grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedQueueActor =
    inherit IPromotionQueueActor
    inherit IGrainBase

/// Grain storage for the in-process silo: one JSON document per grain, written with Grace's JSON options.
/// `HoldWrite` can suspend a write before it commits.
/// `BeforeWrite` runs before each write commits; throwing there models a write that never reached storage.
/// `AfterWrite` runs after each write commits; throwing there models a write whose reply is lost.
/// `BeforeClear` and `AfterClear` do the same for a clear. Each write gives the document a new ETag. A write or clear with
/// any other ETag fails with InconsistentStateException, as it does in Cosmos storage.
type SiloGrainStorage() =
    let documents = ConcurrentDictionary<struct (string * GrainId), struct (string * string)>()

    /// The ETag of a committed document, or null when there is none.
    let storedETag document =
        match documents.TryGetValue document with
        | true, struct (etag, _) -> etag
        | _ -> null

    /// Commits a document under a new ETag.
    let commit document (json: string) = documents[document] <- struct ($"{Guid.NewGuid()}", json)

    /// Fails unless the activation holds the ETag of the committed document in this partition.
    let checkETag document (grainState: IGrainState<'T>) =
        if grainState.ETag <> storedETag document then
            raise (InconsistentStateException("The ETag is not the stored one.", storedETag document, grainState.ETag))

    /// Chooses the partition of each read and write from the state name and grain. Every grain shares one partition by default.
    member val PartitionOf: string -> GrainId -> string = (fun _ _ -> String.Empty) with get, set

    /// Every committed document with its partition and grain.
    member _.Documents =
        documents
        |> Seq.map (fun (KeyValue(struct (partition, grainId), struct (_, json))) -> partition, grainId, json)
        |> Seq.toList

    /// Runs before each read, which for Grace's grains is the start of an activation.
    member val BeforeRead: GrainId -> unit = ignore with get, set

    /// Suspends a write before it commits, until the returned Task completes.
    member val HoldWrite: GrainId -> Task = (fun _ -> Task.CompletedTask) with get, set

    /// Runs before each write commits.
    member val BeforeWrite: GrainId -> unit = ignore with get, set

    /// Runs after each write commits.
    member val AfterWrite: GrainId -> unit = ignore with get, set

    /// Runs before each clear commits.
    member val BeforeClear: GrainId -> unit = ignore with get, set

    /// Runs after each clear commits.
    member val AfterClear: GrainId -> unit = ignore with get, set

    /// Stores `state` as the grain's committed document.
    member _.Seed<'T>(grainId: GrainId, state: 'T) = commit (struct (String.Empty, grainId)) (serialize state)

    /// The grain's committed document, if any.
    member _.Stored<'T>(grainId: GrainId) =
        match documents.TryGetValue(struct (String.Empty, grainId)) with
        | true, struct (_, json) -> Some(deserialize<'T> json)
        | _ -> Option.None

    /// Pause after copying child IDs, while the coordinator still owns the Repository turn.
    member val AfterChildQuery: Guid -> Task = (fun _ -> Task.CompletedTask) with get, set

    interface Grace.Actors.BranchRelationships.IStore with
        member this.Read(repository, id) =
            let grain = Grace.Actors.Context.orleansClient.GetGrain<IBranchActor>(id).GetGrainId()

            let key = struct (this.PartitionOf Grace.Actors.Constants.StateName.Branch grain, grain)

            let version, events =
                match documents.TryGetValue key with
                | true, struct (version, json) -> version, deserialize<BranchEvent array> json
                | _ -> null, Array.empty

            let row = Grace.Actors.BranchRelationships.fold repository id version events

            let fence original =
                let next = string (Guid.NewGuid())
                let replacement = struct (next, serialize events)

                let changed =
                    if isNull original then
                        documents.TryAdd(key, replacement)
                    else
                        documents.TryUpdate(key, replacement, struct (original, serialize events))

                if not changed then
                    invalidOp "The Branch changed."

                Task.FromResult next

            Task.FromResult((row, events, fence))

        member this.Children(repository, id) =
            task {
                let grain = Grace.Actors.Context.orleansClient.GetGrain<IBranchActor>(id).GetGrainId()

                let partition = this.PartitionOf Grace.Actors.Constants.StateName.Branch grain

                let children =
                    this.Documents
                    |> List.choose (fun (scope, key, json) ->
                        if partition <> scope || key.Type <> grain.Type then
                            Option.None
                        else
                            let events = deserialize<BranchEvent array> json
                            let row = Grace.Actors.BranchRelationships.fold repository (key.GetGuidKey()) null events
                            if row.Parent = id && not row.Deleted then Some row.Id else Option.None)

                do! this.AfterChildQuery id
                return children
            }

    interface IGrainStorage with
        member this.ReadStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            this.BeforeRead grainId

            match documents.TryGetValue(struct (this.PartitionOf stateName grainId, grainId)) with
            | true, struct (etag, json) ->
                grainState.State <- deserialize<'T> json
                grainState.RecordExists <- true
                grainState.ETag <- etag
            | _ ->
                // An F# record has no parameterless constructor. Orleans then hands the actor an uninitialized instance.
                grainState.State <-
                    if isNull (typeof<'T>.GetConstructor Type.EmptyTypes) then
                        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject typeof<'T> :?> 'T
                    else
                        Activator.CreateInstance<'T>()

                grainState.RecordExists <- false
                grainState.ETag <- null

            Task.CompletedTask

        member this.WriteStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            task {
                do! this.HoldWrite grainId
                this.BeforeWrite grainId
                let document = struct (this.PartitionOf stateName grainId, grainId)
                checkETag document grainState
                commit document (serialize grainState.State)
                this.AfterWrite grainId
                grainState.RecordExists <- true
                grainState.ETag <- storedETag document
            }
            :> Task

        member this.ClearStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) =
            try
                this.BeforeClear grainId
                let document = struct (this.PartitionOf stateName grainId, grainId)
                checkETag document grainState
                documents.TryRemove document |> ignore
                this.AfterClear grainId
                grainState.RecordExists <- false
                grainState.ETag <- null
                Task.CompletedTask
            with ex ->
                Task.FromException ex

/// Hold both loopback ports until the host is ready to bind them.
module private SiloListeners =
    /// A failed disposal rules out another attempt. Preserve the original exception and its stack.
    let disposeFailedHost (host: IHost) (failure: exn) =
        try
            host.Dispose()
        with disposal ->
            TestContext.Error.WriteLine($"Disposing the silo host also failed: {disposal}")
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure

    /// Another listener can still claim a port between Stop and StartAsync. Rebuild once if that happens.
    let rec private attempt canRetry (build: int -> int -> IHost * 'T) : Task<'T> =
        task {
            use silo = new TcpListener(IPAddress.Loopback, 0)
            use gateway = new TcpListener(IPAddress.Loopback, 0)
            silo.Start()
            gateway.Start()
            let host, state = build (silo.LocalEndpoint :?> IPEndPoint).Port (gateway.LocalEndpoint :?> IPEndPoint).Port

            try
                silo.Stop()
                gateway.Stop()
                do! host.StartAsync()
                return state
            with failure ->
                disposeFailedHost host failure

                if canRetry && failure :? AddressInUseException then
                    TestContext.Error.WriteLine($"Orleans listener address in use. Retrying once with fresh ports. {failure.Message}")
                    return! attempt false build
                else
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure
                    return raise failure
        }

    /// Start the host and return the state belonging to the successful attempt.
    let start build = attempt true build

/// Exercise startup with loopback sockets and a stand-in host. No Orleans services are registered.
type SiloListenerTests() =
    /// A successful host keeps both sockets open until disposal.
    let buildHost (start: unit -> unit) (dispose: unit -> unit) siloPort gatewayPort =
        let silo = new TcpListener(IPAddress.Loopback, siloPort)
        let gateway = new TcpListener(IPAddress.Loopback, gatewayPort)

        let host =
            { new IHost with
                member _.Services = null

                member _.StartAsync(_) =
                    silo.Start()
                    start ()
                    gateway.Start()
                    Task.CompletedTask

                member _.StopAsync(_) = Task.CompletedTask

                member _.Dispose() =
                    silo.Dispose()
                    gateway.Dispose()
                    dispose ()
            }

        host, host

    /// Neither port may be claimed while the builder prepares the host.
    [<Test>]
    member _.ReservesBothPortsUntilStartup() =
        task {
            let build (siloPort: int) (gatewayPort: int) =
                Assert.That(siloPort, Is.Not.EqualTo(gatewayPort))

                for port in [ siloPort; gatewayPort ] do
                    use contender = new TcpListener(IPAddress.Loopback, port)

                    Assert.Throws<SocketException>(fun () -> contender.Start()) |> ignore

                buildHost ignore ignore siloPort gatewayPort

            use! host = SiloListeners.start build
            return ()
        }

    /// Force an address conflict after one socket binds. Keep the first host running throughout.
    [<Test>]
    member _.RebuildsOnlyTheFailedHostOnce() =
        task {
            use! first = SiloListeners.start (buildHost ignore ignore)
            let mutable attempts = 0
            let mutable disposed = 0

            let start () =
                attempts <- attempts + 1

                if attempts = 1 then
                    raise (AddressInUseException("occupied"))

                Assert.That(disposed, Is.EqualTo(1))

            use! second = SiloListeners.start (buildHost start (fun () -> disposed <- disposed + 1))
            Assert.That(attempts, Is.EqualTo(2))
        }

    /// If cleanup fails, keep the bind error and leave the replacement host unbuilt.
    [<Test>]
    member _.FailedDisposalStopsRetry() =
        task {
            let failure = AddressInUseException("occupied")
            let mutable attempts = 0

            let start () =
                attempts <- attempts + 1
                raise failure

            let! actual =
                Assert.CatchAsync(
                    Func<Task>(fun () ->
                        task {
                            use! host = SiloListeners.start (buildHost start (fun () -> failwith "cleanup"))
                            return ()
                        }
                        :> Task)
                )

            Assert.That(actual, Is.SameAs(failure))
            Assert.That(attempts, Is.EqualTo(1))
        }

    /// A second conflict or any unrelated error must escape unchanged.
    [<TestCase(true); TestCase(false)>]
    member _.PropagatesStartupFailure(conflict: bool) =
        task {
            let mutable disposed = 0

            let failure: exn =
                if conflict then
                    AddressInUseException("occupied")
                else
                    InvalidOperationException("startup")

            let! actual =
                Assert.CatchAsync(
                    Func<Task>(fun () ->
                        task {
                            use! host = SiloListeners.start (buildHost (fun () -> raise failure) (fun () -> disposed <- disposed + 1))
                            return ()
                        }
                        :> Task)
                )

            Assert.That(actual, Is.SameAs(failure))
            Assert.That(disposed, Is.EqualTo(if conflict then 2 else 1))
        }

/// One or two Orleans silos in the test process host the real Branch and PromotionSet grains, so the Orleans runtime,
/// not a simulation, decides which request may run while another is suspended. Its response timeout stands in for
/// production's 60 s. `Incoming` and `Outgoing` see every grain call the silo dispatches or sends.
type InProcessSilo private (host: IHost, storage: SiloGrainStorage, clusterId: string) =

    /// How many times this silo tries to save a permission change. Grace Server waits between its tries. The silo doesn't.
    static member val PermissionSaveTries = 3

    /// Runs around each call a hosted grain receives.
    static member val Incoming: Func<IIncomingGrainCallContext, Task> = Func<_, _>(fun context -> context.Invoke()) with get, set

    /// Runs around each call the silo sends.
    static member val Outgoing: Func<IOutgoingGrainCallContext, Task> = Func<_, _>(fun context -> context.Invoke()) with get, set

    /// How many silos this silo sees as active in its cluster.
    member private _.ActiveSilos =
        host.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.Members.Values
        |> Seq.filter (fun entry -> entry.Status = SiloStatus.Active)
        |> Seq.length

    /// Places the Branch and `otherSet` on this silo and `workflow` on `other` once both can place grains on either silo.
    member this.Place(other: InProcessSilo, branch: IBranchActor, workflow: IPromotionSetActor, otherSet: IPromotionSetActor) =
        task {
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 25.)

            // Membership can report both silos active before the placement manifest includes the hinted silo.
            let addresses = [| this.Address; other.Address |]

            while this.ActiveSilos <> 2
                  || other.ActiveSilos <> 2
                  || not (this.KnownSilos.SetEquals addresses)
                  || not (other.KnownSilos.SetEquals addresses) do
                do! Task.Delay(50, timeout.Token)

            let key = Orleans.Runtime.Placement.IPlacementDirector.PlacementHintKey

            try
                RequestContext.Set(key, this.Address)
                let! _ = branch.Exists "place-branch"
                let! _ = otherSet.Exists "place-other"
                RequestContext.Set(key, other.Address)
                let! _ = workflow.Exists "place-set"
                ()
            finally
                RequestContext.Remove key |> ignore
        }

    /// The hosted grains' storage.
    member _.Storage = storage

    /// The cluster this silo belongs to.
    member _.ClusterId = clusterId

    /// The silo's address, including its generation.
    member _.Address = host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress

    /// The silos this silo can place grains on.
    member _.KnownSilos: HashSet<SiloAddress> =
        host.Services.GetRequiredService<IClusterManifestProvider>().Current.Silos.Keys
        |> HashSet

    /// Round-trip queue replies that the local grain double would otherwise return by reference.
    member _.RoundTripQueue(queue: PromotionQueue) =
        let serializer = host.Services.GetRequiredService<Serializer>()
        serializer.Deserialize<PromotionQueue>(serializer.SerializeToArray(queue))

    /// The silo's grain factory.
    member _.GrainFactory = host.Services.GetRequiredService<IGrainFactory>()

    /// Starts a localhost silo whose calls time out after `responseTimeout`. With `primary`, it joins that silo's cluster
    /// and shares its grain storage. Otherwise it is a cluster of its own, over `savedStorage` when given, as a restart is.
    /// `configure` runs last on each attempt, so it can replace a registration.
    static member Start(responseTimeout: TimeSpan, ?primary: InProcessSilo, ?savedStorage: SiloGrainStorage, ?configure: ISiloBuilder -> unit) =
        let build siloPort gatewayPort =
            let clusterId, storage, primaryPort =
                match primary with
                | Some silo -> silo.ClusterId, silo.Storage, silo.Address.Endpoint.Port
                | Option.None -> $"mark-interleave-{Guid.NewGuid():N}", defaultArg savedStorage (SiloGrainStorage()), siloPort

            let builder = Host.CreateEmptyApplicationBuilder(HostApplicationBuilderSettings())

            builder.UseOrleans(fun silo ->
                silo
                    .UseLocalhostClustering(siloPort, gatewayPort, IPEndPoint(IPAddress.Loopback, primaryPort), clusterId, clusterId)
                    .Configure<EndpointOptions>(fun (options: EndpointOptions) ->
                        options.AdvertisedIPAddress <- IPAddress.Loopback
                        options.SiloListeningEndpoint <- IPEndPoint(IPAddress.Loopback, siloPort)
                        options.GatewayListeningEndpoint <- IPEndPoint(IPAddress.Loopback, gatewayPort))
                    .Configure<SiloMessagingOptions>(fun (options: SiloMessagingOptions) -> options.ResponseTimeout <- responseTimeout)
                    .AddIncomingGrainCallFilter(IncomingGrainCallFilterDelegate(fun context -> InProcessSilo.Incoming.Invoke context))
                    .AddOutgoingGrainCallFilter(OutgoingGrainCallFilterDelegate(fun context -> InProcessSilo.Outgoing.Invoke context))
                |> ignore

                Grace.Actors.RetireOnFailedSave.addStorage
                    silo.Services
                    Grace.Shared.Constants.GraceActorStorage
                    (List.replicate (InProcessSilo.PermissionSaveTries - 1) TimeSpan.Zero)
                    (fun _ -> storage)

                silo.Services.AddSingleton<Grace.Actors.BranchRelationships.IStore>(storage)
                |> ignore

                silo.Services.AddSingleton<Grace.Actors.IExactRelationshipStore>(
                    ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore>(fun methodInfo _ ->
                        failwith $"Unexpected relationship call {methodInfo.Name}.")
                )
                |> ignore

                silo.Services.AddSerializer(fun serializer ->
                    serializer.AddAssembly(typeof<BranchDto>.Assembly) |> ignore

                    serializer.AddAssembly(Assembly.Load("Grace.Orleans.CodeGen")) |> ignore

                    serializer.AddNodaTimeSerializers() |> ignore

                    serializer.AddJsonSerializer(
                        isSupported =
                            (fun candidateType ->
                                not (String.IsNullOrEmpty candidateType.Namespace)
                                && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                        jsonSerializerOptions = Grace.Shared.Constants.JsonSerializerOptions
                    )
                    |> ignore)
                |> ignore

                configure |> Option.iter (fun configure -> configure silo))
            |> ignore

            let host = builder.Build()
            host, new InProcessSilo(host, storage, clusterId)

        SiloListeners.start build

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            task {
                InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                InProcessSilo.Outgoing <- Func<_, _>(fun context -> context.Invoke())

                try
                    do! host.StopAsync()
                with failure ->
                    SiloListeners.disposeFailedHost host failure
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure

                host.Dispose()
            }
            |> ValueTask

/// Each modeled file contains its own path, so the four files have distinct, stable digests.
module private PublicationFiles =
    let digest (path: string) = Grace.Shared.ContentAddress.computeBlake3Hex (Text.Encoding.UTF8.GetBytes path)

/// The state and test doubles one test runs against, with the real Branch and applied PromotionSet in the silo.
type Fixture private (ownerId: OwnerId, organizationId: OrganizationId, start: Instant, threeSteps: bool) =
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()
    let earlierSetId = Guid.NewGuid()
    let appliedSetId = Guid.NewGuid()
    let otherSetId = Guid.NewGuid()
    let appliedDirectoryId = Guid.NewGuid()
    let referenceIds = ConcurrentDictionary<ReferenceId, GrainId>()

    let references = ConcurrentQueue<ReferenceDto>()
    let privatePromotions = ConcurrentQueue<ReferenceDto>()
    let marks = ConcurrentQueue<string * bool>()
    let branchCorrelations = ConcurrentQueue<string * string * string>()
    let branchReads = ConcurrentQueue<string>()
    let branchAskedAppliedSet = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let earlierSetAsked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let earlierSetRelease = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let reminderAsked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let reminderRelease = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let locations = ConcurrentDictionary<GrainId, SiloAddress>()
    let mutable holdEarlierSetEvents = false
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

    let earlierTerminal =
        promotion
            10L
            [
                ReferenceLinkType.IncludedInPromotionSet earlierSetId
                ReferenceLinkType.PromotionSetTerminal earlierSetId
            ]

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

            for path in [| "keep.txt"; "a.txt"; "b.txt"; "c.txt" |][0..index] do
                directory.Files.Add(FileVersion(RelativePath = path, Sha256Hash = $"sha-{path}", Blake3Hash = PublicationFiles.digest path))

            { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory })

    let versions = ConcurrentDictionary<Guid, Grace.Types.DirectoryVersion.DirectoryVersionDto>()
    let inputs = ConcurrentDictionary<Guid, ReferenceDto>()

    let queueDocument =
        StoredGrainDocument<List<PromotionQueueEvent>>(
            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>>(unbox<string> document)),
            (fun () -> List<PromotionQueueEvent>())
        )

    /// Reads the private correlation id the Branch activation will log and pass on.
    let actorCorrelation (grain: obj) =
        grain.GetType().GetProperty("correlationId", BindingFlags.Instance ||| BindingFlags.NonPublic).GetValue(grain) :?> string

    let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

    /// The storage identity of the Branch's publication record (Decision 34R2A).
    let publicationGrainId = GrainId.Create(Grace.Actors.Constants.StateName.BranchPublication, Grace.Actors.Branch.publicationKey repositoryId branchId)

    let isTerminalOf setId (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.exists (function
            | ReferenceLinkType.PromotionSetTerminal id -> id = setId
            | _ -> false)

    let storedSetEvents () =
        silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(silo.GrainFactory.GetGrain<IPromotionSetActor>(appliedSetId).GetGrainId())
        |> Option.defaultWith (fun () -> List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>())

    /// The storage identity of the Branch's publication record.
    member _.PublicationGrainId = publicationGrainId

    /// The Branch's stored publication record, if any.
    member _.Publication() = silo.Storage.Stored<Grace.Actors.Branch.PromotionPublication>(publicationGrainId)

    /// Names a Reference whose Create the Reference grain definitely refuses, storing nothing.
    member val RefuseReferenceCreate: ReferenceId -> bool = (fun _ -> false) with get, set

    /// Runs when Apply stores its terminal Reference, inside Apply's turn.
    member val OnTerminalStored: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    /// Start a separate Branch read while explicit Recompute holds the applied set's turn.
    member val OnRecompute: unit -> Task = (fun () -> Task.CompletedTask) with get, set

    /// The mark to fail, counting from 1, or 0 for none.
    member val FailMark = 0 with get, set

    /// Record the status and duration when the loopback server starts sending each response.
    member val Responses = ConcurrentQueue<string * int * TimeSpan>()

    /// Observe the modeled Reference store before the create call replies.
    member val OnStored: int -> Task = (fun _ -> Task.CompletedTask) with get, set
    /// Pause once the Branch has accepted its first recompute mark, before Applied.
    member val OnMarked: unit -> Task = (fun () -> Task.CompletedTask) with get, set
    member _.Stored = references.ToArray()
    member _.Roots = roots

    /// Recreate the queue actor from its serialized document between completed turns.
    member val ReactivateQueue: unit -> Task = (fun () -> failwith "Queue not attached.") with get, set

    /// Observe incoming Apply commands even when the grain rejects one or the caller loses the reply.
    member val ApplyCalls = ConcurrentQueue<string>()

    /// Only the test host supplies this binding. No request metadata participates.
    member val Processor: Principal option = Option.None with get, set

    /// Exercise the silo serializer for queue snapshots in server caller tests.
    member val SerializeQueueReplies = false with get, set

    /// Simulate a failed Repository assignment lookup before dispatch.
    member val FailGrantRead = false with get, set

    /// Observe publisher and inherited attribution at the Reference boundary.
    member val TerminalMetadata = ConcurrentQueue<EventMetadata>()

    /// Count every terminal creation, including duplicate writes with the same ReferenceId.
    member _.TerminalCount = references |> Seq.filter (isTerminalOf appliedSetId) |> Seq.length

    member _.RepositoryId = repositoryId
    member _.Earlier = earlierTerminal
    member val Overlap = false with get, set
    /// Give each input its own Promotion and file on the original Branch tree.
    member val InputCount = 1 with get, set
    member _.Versions = versions

    /// Sets queued behind the applied set, in order, instead of OtherSetId. Each stored set gets its own file and the
    /// extra events. A set with None was never stored. Set Overlap as well, so that Recompute can merge real trees.
    member val WaitingSets: (PromotionSetId * PromotionSetEventType list option) list = [] with get, set

    /// Add a private contributor-owned direct Promotion that the Branch and PromotionSet queries return with its creator.
    /// Its Promote recorded it as the Branch's current Promotion (Decision 34R2A).
    member _.AddPrivatePromotion(creator: UserId) =
        let reference =
            { (promotion 15L []) with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned; CreatorUserId = Some creator }

        privatePromotions.Enqueue reference
        references.Enqueue reference
        let prior = silo.Storage.Stored<Grace.Actors.Branch.PromotionPublication>(publicationGrainId)

        silo.Storage.Seed(
            publicationGrainId,
            ({ Current = reference.ReferenceId; Base = prior |> Option.map _.Current |> Option.defaultValue ReferenceId.Empty }
            : Grace.Actors.Branch.PromotionPublication)
        )

    member val BeforeTerminalReply: Guid -> Task = (fun _ -> Task.CompletedTask) with get, set
    member val Publishing = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    member _.Storage = silo.Storage

    /// Collects every idle activation in the cluster, so the next call loads each actor from storage.
    member _.CollectIdleActivations() = silo.GrainFactory.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero)

    member _.OtherGrainId = silo.GrainFactory.GetGrain<IPromotionSetActor>(otherSetId).GetGrainId()

    member _.AppliedGrainId = silo.GrainFactory.GetGrain<IPromotionSetActor>(appliedSetId).GetGrainId()

    member _.BranchGrainId = silo.GrainFactory.GetGrain<IBranchActor>(branchId).GetGrainId()

    member _.Locations = locations
    member _.BranchId = branchId
    member _.AppliedSetId = appliedSetId
    member _.AppliedDirectoryId = appliedDirectoryId

    /// Identify the terminal Promotion from the seeded step even when publication prevents Applied.
    member _.TerminalPromotionId =
        storedSetEvents ()
        |> Seq.pick (fun e ->
            match e.Event with
            | PromotionSetEventType.StepsUpdated(steps, basedOnReferenceId) ->
                Some(Grace.Actors.PromotionSet.buildPromotionReferenceId appliedSetId basedOnReferenceId (List.exactlyOne steps) true)
            | _ -> Option.None)

    /// Persist Private Reference creation in real grains before the offline publisher fails.
    member val PersistPrivateReferences = false with get, set

    /// Seed the Branch's history with a Promoted event for an older direct Promotion, as when the earlier terminal was
    /// applied after it. An Apply adds no Branch event, so only the publication record names the earlier terminal.
    member val SeedOlderPromotedEvent = false with get, set

    /// The approval policies Apply reads when it checks approval. None by default.
    member val ApprovalPolicies: PromotionSetApprovalPolicySnapshot list = [] with get, set

    /// Private contributor-owned sets are hidden from callers outside the creator's audience.
    member val SetOwnership = ResourceOwnership.RepositoryOwned with get, set

    /// Read back the serialized streams, excluding lookups that never wrote a Reference.
    member _.StoredReferenceEvents() =
        referenceIds.Values
        |> Seq.choose (fun id -> silo.Storage.Stored<List<ReferenceEvent>>(id))
        |> Seq.collect id
        |> Seq.toArray

    member _.OtherSetId = otherSetId

    /// How many Reference queries the container answered.
    member _.Queries = container.Received.Length

    /// How many marks the applied set sent.
    member _.MarkCount = marks.Count
    member val FailProjection = false with get, set
    member val ProjectionFailed = false with get, set
    member val Attempts = ConcurrentQueue<Guid>()
    member val Commits = ConcurrentQueue<Guid>()

    member _.StoredEvents = storedSetEvents () |> Seq.map (fun e -> e.Event) |> Seq.toArray

    /// Creates a fixture.
    static member Create(ownerId, organizationId, start, ?threeSteps) = Fixture(ownerId, organizationId, start, defaultArg threeSteps false)

    /// A Branch proxy as Grace code makes one.
    member _.Branch(correlationId: string) = Grace.Actors.Extensions.ActorProxy.Branch.CreateActorProxy branchId repositoryId correlationId

    /// Sends Apply as the HTTP route does.
    member _.Apply() =
        let appliedSet = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy appliedSetId repositoryId applyCorrelation
        appliedSet.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New applyCorrelation "apply-reviewer")

    /// Completes when the Branch grain asks the applied set for its outcome.
    member _.WhenBranchAsksAppliedSet() = branchAskedAppliedSet.Task

    /// Records Get completion and GetLatestCommit admission inside the Branch activation.
    member _.BranchReads = branchReads.ToArray()

    /// Suspend only the next outcome read, leaving the interleavable read available to other callers.
    member _.HoldEarlierSetEvents() =
        holdEarlierSetEvents <- true
        earlierSetAsked.Task

    /// Release the held outcome read.
    member _.ReleaseEarlierSetEvents() = earlierSetRelease.TrySetResult() |> ignore

    /// Holds reminder creation from now on; completes when one is held.
    member _.HoldReminder() =
        holdReminder <- true
        reminderAsked.Task

    /// Releases held reminder creation.
    member _.ReleaseReminder() = reminderRelease.TrySetResult() |> ignore

    /// The terminal Reference Apply stored.
    member _.AppliedTerminal() = references |> Seq.find (isTerminalOf appliedSetId)

    /// Reject only the first attempt to persist A's dequeue.
    member _.RefuseFirstDequeue() =
        let mutable refused = false

        queueDocument.BeforeCommit <-
            fun events ->
                if (Seq.last events).Event = PromotionSetDequeued appliedSetId then
                    refused <- true
                    queueDocument.BeforeCommit <- ignore
                    failwith "Dequeuing the applied set failed before commit."

        fun () -> refused

    /// Advance the Branch independently and prepare the next queued set against that promotion.
    member val AdvanceBranch: unit -> ReferenceDto = (fun () -> failwith "Silo not attached.") with get, set

    /// Observe each system recompute admitted by the silo.
    member val Notifications = ConcurrentQueue<GrainId>()

    /// Snapshot all committed events, including any recompute after Applied.
    member _.SetHistory() = serialize (storedSetEvents ())

    /// All committed events of one stored set.
    member _.History(setId: PromotionSetId) =
        silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(silo.GrainFactory.GetGrain<IPromotionSetActor>(setId).GetGrainId())
        |> Option.map (Seq.map (fun e -> e.Event) >> Seq.toList)
        |> Option.defaultValue []

    /// The grain of any PromotionSet in this silo.
    member _.SetGrainId(setId: PromotionSetId) = silo.GrainFactory.GetGrain<IPromotionSetActor>(setId).GetGrainId()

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
        let events = ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>>(unbox<string> queueDocument.Document.Value)

        (events
         |> Seq.fold (fun dto e -> PromotionQueueDto.UpdateDto e dto) PromotionQueue.Default)
            .PromotionSetIds

    /// Apply marked the Branch twice with its own correlation: once before Applied was stored and once after.
    member _.AssertMarksInOriginalOrder() = Assert.That(marks.ToArray(), Is.EqualTo([| applyCorrelation, false; applyCorrelation, true |]))

    /// Apply removed only the applied set from the queue, with the Applied event's metadata.
    member this.AssertDequeued() =
        Assert.That(this.Queued(), Is.EqualTo([ otherSetId ]))
        let queueEvents = ActorTestHarness.fromCosmosGrainDocument<List<PromotionQueueEvent>>(unbox<string> queueDocument.Document.Value)
        let dequeued = queueEvents[queueEvents.Count - 1]
        Assert.That(dequeued.Event, Is.EqualTo(PromotionSetDequeued appliedSetId))
        Assert.That(dequeued.Metadata.CorrelationId, Is.EqualTo(applyCorrelation))
        Assert.That(dequeued.Metadata.Properties["ActorId"], Is.EqualTo(string appliedSetId))

    /// Every Branch request ended with the activation holding its own correlation.
    member _.AssertBranchCorrelationsKept() =
        for (methodName, expected, actual) in branchCorrelations do
            Assert.That(actual, Is.EqualTo(expected), $"{methodName} ended with another request's correlation.")

    /// Starts the silo and process context, runs `body`, and restores the context.
    member this.Run(responseTimeout: TimeSpan, gateLimit: TimeSpan, correlation: string, body: Fixture -> Task, ?twoSilos: bool) =
        task {
            applyCorrelation <- correlation
            references.Enqueue earlierTerminal
            let! started = InProcessSilo.Start(responseTimeout)
            silo <- started

            // The second silo joins the first one's cluster and shares its storage.
            let! second =
                task {
                    if defaultArg twoSilos false then
                        try
                            let! joined = InProcessSilo.Start(responseTimeout, started)
                            return Some joined
                        with error ->
                            do! (started :> IAsyncDisposable).DisposeAsync()
                            return raise error
                    else
                        return Option.None
                }

            let siloFactory = silo.GrainFactory
            // The record has no parameterless constructor for the fixture's missing-document fallback.
            let scopeKey = Grace.Actors.AccessControl.getScopeKey (Scope.Repository(ownerId, organizationId, repositoryId))

            silo.Storage.Seed(siloFactory.GetGrain<IAccessControlActor>(scopeKey).GetGrainId(), Grace.Actors.AccessControl.AccessControlState.Empty)

            let branchGrainId = siloFactory.GetGrain<IBranchActor>(branchId).GetGrainId()

            let appliedSetGrainId = siloFactory.GetGrain<IPromotionSetActor>(appliedSetId).GetGrainId()

            let createdMetadata = EventMetadata.New "mark-interleave-branch-created" Grace.Shared.Constants.GraceSystemUser
            createdMetadata.Properties["basedOnReferenceDto"] <- serialize basedOn

            let visibility =
                if this.PersistPrivateReferences then
                    ResourceVisibility.Private
                else
                    ResourceVisibility.Public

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
                            (if this.PersistPrivateReferences then
                                 [| ReferenceType.Promotion; ReferenceType.Save |]
                             else
                                 [| ReferenceType.Promotion |]),
                            visibility,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = createdMetadata
                }

            let older = promotion 5L []

            if this.SeedOlderPromotedEvent then
                references.Enqueue older

                let promoted: BranchEvent =
                    {
                        Event = BranchEventType.Promoted(older, older.DirectoryId, older.Sha256Hash, older.Blake3Hash, older.ReferenceText)
                        Metadata = EventMetadata.New "mark-interleave-older-promotion" "promoter"
                    }

                silo.Storage.Seed(branchGrainId, List<BranchEvent>([ created; promoted ]))
            else
                silo.Storage.Seed(branchGrainId, List<BranchEvent>([ created ]))

            // The earlier terminal is the Branch's current public Promotion, as its publication record names.
            silo.Storage.Seed(
                publicationGrainId,
                ({ Current = earlierTerminal.ReferenceId; Base = (if this.SeedOlderPromotedEvent then older.ReferenceId else ReferenceId.Empty) }
                : Grace.Actors.Branch.PromotionPublication)
            )

            let step =
                {
                    StepId = Guid.NewGuid()
                    Order = 0
                    OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = appliedDirectoryId }
                    OriginalBasePromotionReferenceId = earlierTerminal.ReferenceId
                    OriginalBaseDirectoryVersionId = Guid.NewGuid()
                    ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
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
                else
                    [ step ]



            let setEvent eventType : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                {
                    Event = eventType
                    RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                    Metadata = EventMetadata.New "mark-interleave-set" Grace.Shared.Constants.GraceSystemUser
                }

            if this.Overlap then
                for i in 0..3 do
                    let dto = trees[i]
                    let root = dto.DirectoryVersion
                    root.RelativePath <- Grace.Shared.Constants.RootDirectoryPath

                    if i = 2 then
                        root.Files.RemoveAt(1)

                    if i = 3 then
                        root.Files.RemoveAt(3)

                    versions[roots[i]] <- dto

            /// Store a Ready PromotionSet computed against `terminalId`. Overlapping sets each get their own step.
            let seedReadySet grainId (setId: PromotionSetId) terminalId =
                /// Steps whose inputs each add their own file to the original Branch tree.
                let separateFiles (paths: string list) =
                    [
                        for index, path in List.indexed paths do
                            let source = { (promotion 12L [ ReferenceLinkType.BasedOn earlierTerminal.ReferenceId ]) with BranchId = Guid.NewGuid() }
                            inputs[source.ReferenceId] <- source

                            let root =
                                DirectoryVersion(
                                    DirectoryVersionId = source.DirectoryId,
                                    RepositoryId = repositoryId,
                                    RelativePath = Grace.Shared.Constants.RootDirectoryPath
                                )

                            root.Files.Add(trees[0].DirectoryVersion.Files[0])
                            root.Files.Add(FileVersion(RelativePath = path, Sha256Hash = $"sha-{path}", Blake3Hash = PublicationFiles.digest path))
                            versions[source.DirectoryId] <- { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }

                            yield
                                { step with
                                    Order = index
                                    StepId = Guid.NewGuid()
                                    OriginalPromotion =
                                        { BranchId = source.BranchId; ReferenceId = source.ReferenceId; DirectoryVersionId = source.DirectoryId }
                                    OriginalBaseDirectoryVersionId = roots[0]
                                    ComputedAgainstBaseDirectoryVersionId = roots[0]
                                    AppliedDirectoryVersionId = source.DirectoryId
                                }
                    ]

                let steps =
                    if not this.Overlap then
                        steps
                    elif this.InputCount > 1 && setId = appliedSetId then
                        separateFiles [ for index in 1 .. this.InputCount -> $"input-{index}.txt" ]
                    elif this.WaitingSets |> List.exists (fun (id, _) -> id = setId) then
                        separateFiles [ $"{setId}.txt" ]
                    else
                        let root = if setId = appliedSetId then roots[1] else roots[2]

                        let source =
                            { (promotion 12L [ ReferenceLinkType.BasedOn earlierTerminal.ReferenceId ]) with BranchId = Guid.NewGuid(); DirectoryId = root }

                        inputs[source.ReferenceId] <- source

                        [
                            { step with
                                OriginalPromotion = { BranchId = source.BranchId; ReferenceId = source.ReferenceId; DirectoryVersionId = root }
                                OriginalBaseDirectoryVersionId = roots[0]
                                ComputedAgainstBaseDirectoryVersionId = roots[0]
                                AppliedDirectoryVersionId = root
                            }
                        ]

                silo.Storage.Seed(
                    grainId,
                    List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>(
                        [
                            setEvent (
                                PromotionSetEventType.Created(
                                    setId,
                                    ownerId,
                                    organizationId,
                                    repositoryId,
                                    branchId,
                                    visibility,
                                    this.SetOwnership,
                                    Option.Some(UserId "original-creator")
                                )
                            )
                            setEvent (PromotionSetEventType.StepsUpdated(steps, terminalId))
                            for id, events in this.WaitingSets do
                                if id = setId then
                                    yield! events |> Option.defaultValue [] |> List.map setEvent
                        ]
                    )
                )

            seedReadySet appliedSetGrainId appliedSetId earlierTerminal.ReferenceId

            for id, events in this.WaitingSets do
                if events.IsSome then
                    seedReadySet (this.SetGrainId id) id earlierTerminal.ReferenceId

            if defaultArg twoSilos false then
                seedReadySet this.OtherGrainId otherSetId earlierTerminal.ReferenceId

            this.AdvanceBranch <-
                fun () ->
                    let later =
                        { (promotion 20L []) with
                            CreatedAt = this.AppliedTerminal().CreatedAt.Plus(Duration.FromSeconds 1L)
                            Visibility = ResourceVisibility.Public
                        }

                    references.Enqueue later

                    // Record the later Promotion as another public publication that succeeded.
                    let prior = silo.Storage.Stored<Grace.Actors.Branch.PromotionPublication>(publicationGrainId)

                    silo.Storage.Seed(
                        publicationGrainId,
                        ({ Current = later.ReferenceId; Base = prior |> Option.map _.Current |> Option.defaultValue ReferenceId.Empty }
                        : Grace.Actors.Branch.PromotionPublication)
                    )

                    seedReadySet this.OtherGrainId otherSetId later.ReferenceId

                    later

            let seed event : PromotionQueueEvent = { Event = event; Metadata = EventMetadata.New (string (Guid.NewGuid())) "seed" }

            queueDocument.Document <-
                Some(
                    box (
                        ActorTestHarness.toCosmosGrainDocument (
                            List<PromotionQueueEvent>(
                                [
                                    seed (Initialized branchId)
                                    seed (PromotionSetEnqueued appliedSetId)
                                    if this.WaitingSets.IsEmpty then
                                        seed (PromotionSetEnqueued otherSetId)
                                    for id, _ in this.WaitingSets do
                                        seed (PromotionSetEnqueued id)
                                ]
                            )
                        )
                    )
                )

            let isBranch (id: GrainId) = id = branchGrainId
            let isAppliedSet (id: GrainId) = id = appliedSetGrainId
            let waitingGrains = this.WaitingSets |> List.map (fst >> this.SetGrainId)

            InProcessSilo.Outgoing <-
                Func<_, _>(fun context ->
                    let source = context.SourceId

                    if context.MethodName = "PublishPromotionSet" then
                        this.Attempts.Enqueue(unbox<Guid>(context.Request.GetArgument(1)))
                        this.Publishing.TrySetResult() |> ignore

                    if context.MethodName = "CommitApplied" then
                        this.Commits.Enqueue(unbox<Guid>(context.Request.GetArgument(0)))

                    if source.HasValue && isBranch source.Value && isAppliedSet context.TargetId then
                        branchAskedAppliedSet.TrySetResult() |> ignore

                    if
                        source.HasValue
                        && isAppliedSet source.Value
                        && isBranch context.TargetId
                        && context.MethodName = "MarkForRecompute"
                    then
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
                Func<_, _>(fun context ->
                    task {
                        if
                            isBranch context.TargetId
                            || isAppliedSet context.TargetId
                            || context.TargetId = this.OtherGrainId
                        then
                            locations[context.TargetId] <- context.TargetContext.Address.SiloAddress

                        if isAppliedSet context.TargetId && context.MethodName = "Apply" then
                            this.ApplyCalls.Enqueue((context.Request.GetArgument(1) :?> EventMetadata).Principal)

                        if
                            (isAppliedSet context.TargetId
                             || context.TargetId = this.OtherGrainId
                             || List.contains context.TargetId waitingGrains)
                            && context.MethodName = "Recompute"
                        then
                            this.Notifications.Enqueue context.TargetId

                            if isAppliedSet context.TargetId then
                                do! this.OnRecompute()

                        if
                            (isAppliedSet context.TargetId || context.TargetId = this.OtherGrainId)
                            && context.MethodName = "Handle"
                        then
                            match context.Request.GetArgument(0) :?> PromotionSetCommand with
                            | PromotionSetCommand.RecomputeStepsIfStale _ ->
                                this.Notifications.Enqueue context.TargetId

                                if isAppliedSet context.TargetId then
                                    do! this.OnRecompute()
                            | PromotionSetCommand.Apply _ -> this.ApplyCalls.Enqueue((context.Request.GetArgument(1) :?> EventMetadata).Principal)
                            | _ -> ()

                        if
                            isBranch context.TargetId
                            && context.MethodName = "MarkForRecompute"
                            && this.FailMark > 0
                            && marks.Count = this.FailMark
                        then
                            raise (InvalidOperationException "mark failed")

                        if isBranch context.TargetId && context.MethodName = "GetLatestCommit" then
                            branchReads.Enqueue(context.Request.GetArgument(0) :?> string)

                        do! context.Invoke()

                        if isBranch context.TargetId then
                            let expected =
                                match context.MethodName with
                                | "Get" ->
                                    let correlationId = context.Request.GetArgument(0) :?> string
                                    branchReads.Enqueue correlationId
                                    Some correlationId
                                | "Handle" -> Some((context.Request.GetArgument(1) :?> EventMetadata).CorrelationId)
                                | "HandleWithDirectoryPermissions" -> Some((context.Request.GetArgument(1) :?> EventMetadata).CorrelationId)
                                | _ -> Option.None

                            match expected with
                            | Some correlationId -> branchCorrelations.Enqueue((context.MethodName, correlationId, actorCorrelation context.Grain))
                            | Option.None -> ()
                    }
                    :> Task)

            let queueTurns = SimulatedGrainTurns($"promotionqueue/{branchId:N}", responseTimeout)
            let mutable queueGrain = lazy (failwith "Queue not attached.": Grace.Actors.PromotionQueue.PromotionQueueActor)

            let referenceGrain (referenceId: ReferenceId) =
                ActorTestHarness.dispatchProxy<IReferenceActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Get" ->
                        Seq.append references (Seq.append inputs.Values [ basedOn ])
                        |> Seq.tryFind (fun r -> r.ReferenceId = referenceId)
                        |> Option.defaultValue ReferenceDto.Default
                        |> Task.FromResult
                        |> box
                    | "Exists" -> box (Task.FromResult false)
                    | "Handle" ->
                        match arguments[0] :?> ReferenceCommand with
                        | ReferenceCommand.Create(id, _, _, _, _, _, _, _, _, _, _, _) when this.RefuseReferenceCreate id ->
                            let metadata = arguments[1] :?> EventMetadata
                            box (Task.FromResult(Error(GraceError.Create "The Reference was refused." metadata.CorrelationId): GraceResult<ReferenceDto>))
                        | ReferenceCommand.Create(id, owner, organization, repository, branch, directory, sha, blake, referenceType, text, links, _) ->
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
                                if this.Overlap then
                                    if isTerminalOf appliedSetId stored then
                                        do! this.BeforeTerminalReply appliedSetId
                                    elif isTerminalOf otherSetId stored then
                                        do! this.BeforeTerminalReply otherSetId

                                if threeSteps then
                                    do! this.OnStored(references.Count - 1)

                                if isTerminalOf appliedSetId stored then
                                    this.TerminalMetadata.Enqueue metadata
                                    do! this.OnTerminalStored()

                                return (Ok(GraceReturnValue.Create stored metadata.CorrelationId): GraceResult<ReferenceDto>)
                            }
                            |> box
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            let directoryGrain (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Get" when this.Overlap -> box (Task.FromResult versions[directoryVersionId])
                    | "GetRecursiveDirectoryVersions" when this.Overlap ->
                        box (Task.FromResult(Orleans.Concurrency.Immutable [| versions[directoryVersionId] |]))
                    | "Handle" when this.Overlap ->
                        match arguments[0] :?> Grace.Types.DirectoryVersion.DirectoryVersionCommand with
                        | Grace.Types.DirectoryVersion.DirectoryVersionCommand.Create(root, _) ->
                            versions[directoryVersionId] <- { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }
                            box (Task.FromResult(Ok(GraceReturnValue.Create "created" "create"): GraceResult<string>))
                        | _ -> failwith "Expected Create"
                    | "Exists" when threeSteps -> box (Task.FromResult(Array.contains directoryVersionId roots))
                    | "Get" when threeSteps -> box (Task.FromResult(trees[Array.findIndex ((=) directoryVersionId) roots]))
                    | "Get" when directoryVersionId = appliedDirectoryId ->
                        let directory =
                            DirectoryVersion(
                                DirectoryVersionId = appliedDirectoryId,
                                RepositoryId = repositoryId,
                                RelativePath = Grace.Shared.Constants.RootDirectoryPath,
                                Sha256Hash = Sha256Hash "applied-sha256",
                                Blake3Hash = Blake3Hash "applied-blake3"
                            )

                        box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directory })
                    | "Get" -> box (Task.FromResult Grace.Types.DirectoryVersion.DirectoryVersionDto.Default)
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let earlierSetGrain =
                ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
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
                    | "GetOutcome" ->
                        box (
                            task {
                                if holdEarlierSetEvents && earlierSetAsked.TrySetResult() then
                                    do! earlierSetRelease.Task.WaitAsync(gateLimit)

                                return
                                    Some
                                        {
                                            CommittedStatus = PromotionSetStatus.Succeeded
                                            AppliedReferenceId = Some earlierTerminal.ReferenceId
                                            CommitPending = false
                                            EverApplied = true
                                        }
                            }
                        )
                    | name -> failwith $"Unexpected earlier PromotionSet call {name}.")

            let reminderGrain =
                ActorTestHarness.dispatchProxy<IReminderActor>(fun methodInfo _ ->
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

                if
                    grainInterface = typeof<Grace.Actors.BranchRelationships.ICoordinator>
                    && key = repositoryId
                then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif
                    grainInterface = typeof<Grace.Actors.BranchRelationships.IStep>
                    && key = branchId
                then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif grainInterface = typeof<IBranchActor> && key = branchId then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif
                    grainInterface = typeof<IPromotionSetActor>
                    && (key = appliedSetId
                        || key = otherSetId
                        || this.WaitingSets |> List.exists (fun (id, _) -> id = key))
                then
                    box (siloFactory.GetGrain(grainInterface, key))
                elif grainInterface = typeof<IPromotionSetActor> && key = earlierSetId then
                    box (
                        ActorTestHarness.turnGated<IGatedPromotionSetActor>
                            (SimulatedGrainTurns($"promotionset/{key:N}", responseTimeout))
                            (grainId "promotionset" key)
                            earlierSetGrain
                    )
                elif
                    grainInterface = typeof<IReferenceActor>
                    && this.PersistPrivateReferences
                    && key <> basedOn.ReferenceId
                    && key <> earlierTerminal.ReferenceId
                then
                    let actor = siloFactory.GetGrain<IReferenceActor>(key)
                    referenceIds[key] <- actor.GetGrainId()
                    box actor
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
                elif threeSteps && grainInterface = typeof<IRepositoryPermissionActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryPermissionActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "GetPathPermissions" then
                                failwith methodInfo.Name

                            box (Task.FromResult([]: PathPermission list)))
                        |> ActorTestHarness.turnGated<IGatedRepositoryPermissionActor>
                            (SimulatedGrainTurns("permission", gateLimit))
                            (grainId "repositorypermission" key)
                    )
                elif (threeSteps || this.Overlap) && grainInterface = typeof<IRepositoryActor> then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then
                                failwith methodInfo.Name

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
                elif grainInterface = typeof<IPromotionQueueActor> && key = branchId then
                    let queue = ActorTestHarness.turnGated<IGatedQueueActor> queueTurns (grainId "promotionqueue" key) queueGrain.Value

                    if this.SerializeQueueReplies then
                        box (
                            ActorTestHarness.dispatchProxy<IGatedQueueActor>(fun methodInfo arguments ->
                                let reply = methodInfo.Invoke(queue, arguments)

                                match reply with
                                | :? Task<PromotionQueue> as pending ->
                                    box (
                                        task {
                                            let! value = pending
                                            return silo.RoundTripQueue value
                                        }
                                    )
                                | _ -> reply)
                        )
                    else
                        box queue
                else
                    failwith $"Unexpected grain {grainInterface.Name} {key}."

            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    if grain = typeof<IApprovalPoliciesActor> then
                        box (siloFactory.GetGrain<IApprovalPoliciesActor>(unbox<Guid> key))
                    elif grain = typeof<IAccessControlActor> then
                        if this.FailGrantRead then
                            failwith "Repository assignments unavailable"

                        box (siloFactory.GetGrain<IAccessControlActor>(unbox<string> key))
                    else
                        resolve grain key)

            let resolver =
                { new Grace.Actors.IApprovalPolicySnapshotResolver with
                    member _.GetCurrentApprovalPoliciesForPromotionApply(_, _, _, _, _) = Task.FromResult this.ApprovalPolicies
                }

            use services =
                ServiceCollection()
                    .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(resolver)
                    .AddTransient<Grace.Server.PromotionSet.QueueProcessorIdentity>(fun _ ->
                        match this.Processor with
                        | Option.Some principal -> Grace.Server.PromotionSet.QueueProcessorIdentity principal
                        | Option.None -> Unchecked.defaultof<_>)
                    .BuildServiceProvider()

            container <-
                Grace.Server.Unit.Tests.RecordingReferenceContainer(fun query options ->
                    if this.FailProjection && this.Publishing.Task.IsCompleted then
                        this.ProjectionFailed <- true
                        invalidOp "Receiving Branch projection unavailable"

                    if threeSteps && query.QueryText.Contains("created.DirectoryId IN") then
                        let ids =
                            query.GetQueryParameters()
                            |> Seq.choose (fun struct (name, value) -> if name.StartsWith("@directory") then Some(string value) else Option.None)
                            |> Set.ofSeq

                        [
                            references.ToArray()
                            |> Array.filter (fun r -> ids.Contains(string r.DirectoryId))
                            |> Array.map (RecordedReferenceStorage.storedRow >> box)
                        ]
                    elif query.QueryText.Contains("@parentBranchId") then
                        [ Array.empty ]
                    else
                        let pages = RecordedReferenceStorage.answer (references.ToArray()) query options

                        // Stored rows leave out who may see a Reference. Add that for AddPromotion's private Promotions.
                        for row in Seq.concat pages do
                            match row with
                            | :? Grace.Actors.Services.ReferenceEventValue as value ->
                                let created = value.State[0]

                                for reference in privatePromotions do
                                    match created.Event with
                                    | ReferenceEventType.Created(id, _, _, _, _, _, _, _, _, _, _, _) when id = reference.ReferenceId ->
                                        created.Metadata.Properties["InheritedVisibility"] <- "Private"
                                        created.Metadata.Properties["InheritedOwnership"] <- "ContributorOwned"
                                        created.Metadata.Properties["InheritedCreatorUserId"] <- string reference.CreatorUserId.Value
                                    | _ -> ()
                            | _ -> ()

                        pages)

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let previousServices = Grace.Actors.Context.hostServiceProvider
            let previousServerServices = Grace.Server.ApplicationContext.serviceProvider

            /// Stops one silo and waits for it. Declared outside `finally`, whose body the F# compiler emits twice.
            let dispose (node: InProcessSilo) = (node :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                Grace.Actors.Context.setHostServiceProvider services
                Grace.Server.ApplicationContext.serviceProvider <- services

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            this.ReactivateQueue <-
                                fun () ->
                                    queueGrain <- lazy (Grace.Actors.PromotionQueue.PromotionQueueActor(queueDocument.Activate()))
                                    ActorTestHarness.attachGrain queueGrain.Value (grainId "promotionqueue" branchId) factory ignore
                                    queueGrain.Value.OnActivateAsync CancellationToken.None

                            do! this.ReactivateQueue()

                            match second with
                            | Some other ->
                                do!
                                    silo.Place(
                                        other,
                                        siloFactory.GetGrain<IBranchActor>(branchId),
                                        siloFactory.GetGrain<IPromotionSetActor>(appliedSetId),
                                        siloFactory.GetGrain<IPromotionSetActor>(otherSetId)
                                    )

                                // Check the receiving activations before starting the concurrent calls.
                                Assert.That(locations[branchGrainId], Is.EqualTo(silo.Address))
                                Assert.That(locations[this.OtherGrainId], Is.EqualTo(silo.Address))
                                Assert.That(locations[appliedSetGrainId], Is.EqualTo(other.Address))

                                TestContext.Out.WriteLine($"PID={Environment.ProcessId} active=2 Branch={silo.Address} PromotionSet={other.Address}")
                            | Option.None -> ()

                            do! body this
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                Grace.Actors.Context.setHostServiceProvider previousServices
                Grace.Server.ApplicationContext.serviceProvider <- previousServerServices
                earlierSetRelease.TrySetResult() |> ignore
                reminderRelease.TrySetResult() |> ignore

                try
                    second |> Option.iter dispose
                finally
                    dispose silo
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

    /// Promotes `referenceId` directly on the fixture's Branch, based on `basedOn`, with `basedOn`'s tree.
    let promote (fixture: Fixture) (referenceId: ReferenceId) (basedOn: ReferenceDto) (label: string) =
        fixture.Branch(label).Handle
            (BranchCommand.Promote(
                referenceId,
                basedOn.DirectoryId,
                basedOn.Sha256Hash,
                basedOn.Blake3Hash,
                ReferenceText label,
                Option.None,
                basedOn.ReferenceId
            ))
            (EventMetadata.New label "promoter")

    /// Counts the writes to the fixture Branch's publication record from now on.
    let countPublicationWrites (fixture: Fixture) =
        let writes = ref 0

        fixture.Storage.AfterWrite <-
            fun id ->
                if id = fixture.PublicationGrainId then
                    Interlocked.Increment(&writes.contents) |> ignore

        writes

    /// The publication record naming `current`, based on `based`.
    let recorded (current: ReferenceId) (based: ReferenceId) : Grace.Actors.Branch.PromotionPublication option = Some { Current = current; Base = based }

    /// Fail on an SDK error before inspecting the server's response.
    let value (result: GraceResult<'T>) =
        match result with
        | Ok response -> response.ReturnValue
        | Error error -> failwith (serialize error)

    /// Runs Apply and stops it after its first step Reference is stored, or after its terminal Reference is stored but before
    /// Applied. From that point the set's grain stores nothing more, as when its process stops. The caller never sees the
    /// reply. Every hook is reset afterwards.
    let stopApply (fixture: Fixture) (afterFirstReference: bool) =
        task {
            let mutable stopped = false

            fixture.Storage.BeforeWrite <-
                fun id ->
                    if stopped && id = fixture.AppliedGrainId then
                        invalidOp "The applying process stopped."

            if afterFirstReference then
                fixture.OnStored <-
                    fun index ->
                        if index = 1 then
                            stopped <- true
                            Task.FromException(InvalidOperationException "The applying process stopped.")
                        else
                            Task.CompletedTask
            else
                fixture.OnTerminalStored <-
                    fun () ->
                        stopped <- true
                        Task.CompletedTask

            try
                let! _ = fixture.Apply()
                ()
            with _ ->
                ()

            Assert.That(stopped, Is.True, "Apply must reach the stop point.")
            fixture.Storage.BeforeWrite <- ignore
            fixture.OnStored <- fun _ -> Task.CompletedTask
            fixture.OnTerminalStored <- fun () -> Task.CompletedTask
        }

    /// Send SDK requests over loopback with a test caller who can read this Repository and write its receiving Branch.
    let serve (fixture: Fixture) (body: unit -> Task) =
        task {
            let builder = WebApplication.CreateBuilder(Array.empty<string>)

            let repository = Resource.Repository(ownerId, organizationId, fixture.RepositoryId)
            let branch = Resource.Branch(ownerId, organizationId, fixture.RepositoryId, fixture.BranchId)

            let permissions =
                ActorTestHarness.dispatchProxy<Grace.Server.Security.IGracePermissionEvaluator>(fun methodInfo args ->
                    if methodInfo.Name <> "CheckAsync" then
                        failwith methodInfo.Name

                    let decision =
                        match unbox<Operation> args[2], unbox<Resource> args[3] with
                        | Operation.RepositoryRead, scope when scope = repository -> Grace.Types.Authorization.Allowed "Repository reader"
                        | Operation.BranchWrite, scope when scope = branch -> Grace.Types.Authorization.Allowed "Branch writer"
                        | _ -> Grace.Types.Authorization.Denied "No matching test permission"

                    box (Task.FromResult(Grace.Server.Security.Decided decision)))

            builder.Services.AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(permissions)
            |> ignore

            builder.Services.AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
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
                RequestDelegate(fun context ->
                    task {
                        if context.Request.Headers.Authorization.ToString() <> $"Bearer {token}" then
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

                            context.Items[nameof GraceIds] <- ids

                            context.Items[Grace.Shared.Constants.CorrelationId] <-
                                context.Request.Headers[Grace.Shared.Constants.CorrelationIdHeaderKey].ToString()

                            let handler =
                                match context.Request.Path.Value.ToLowerInvariant() with
                                | "/promotion-set/apply" -> Grace.Server.PromotionSet.Apply
                                | "/promotion-set/recompute" -> Grace.Server.PromotionSet.Recompute
                                | "/promotion-set/get" -> Grace.Server.PromotionSet.Get
                                | "/branch/get" -> Grace.Server.Branch.Get
                                | "/directory/get" -> Grace.Server.DirectoryVersion.Get
                                | other -> failwith other

                            let timer = Diagnostics.Stopwatch.StartNew()

                            context.Response.OnStarting(fun () ->
                                fixture.Responses.Enqueue(context.Request.Path.Value, context.Response.StatusCode, timer.Elapsed)
                                Task.CompletedTask)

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

    /// Queue `sets` behind the applied set and serve the PromotionSet routes. `twoSilos` stays off, so counts are exact.
    let runWaiting sets (body: Fixture -> Task) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.Overlap <- true
        fixture.WaitingSets <- sets
        fixture.Run(TimeSpan.FromSeconds 30., gateLimit, applyCorrelation, (fun fixture -> serve fixture (fun () -> body fixture)))

    /// Deliver the notification that the receiving Branch advanced. The same correlation models a redelivery.
    let notifyAdvance (fixture: Fixture) correlation =
        Grace.Server.Notification.Subscriber.triggerQueuedPromotionSetRecompute fixture.RepositoryId fixture.BranchId "Target branch advanced." correlation

    /// The sets recomputed or cleaned up since the last call, in order.
    let recomputed (fixture: Fixture) =
        let sets = fixture.Notifications.ToArray() |> Array.map (fun grain -> grain.GetGuidKey())

        fixture.Notifications.Clear()
        sets

    /// Read one PromotionSet through its route and return the optional StepsOutOfDate answer.
    let readStepsOutOfDate (fixture: Fixture) (setId: PromotionSetId) =
        task {
            let! result =
                Grace.SDK.PromotionSet.Get(
                    PromotionSet.GetPromotionSetParameters(
                        RepositoryId = string fixture.RepositoryId,
                        PromotionSetId = string setId,
                        CorrelationId = string (Guid.NewGuid())
                    )
                )

            match result with
            | Error error -> return failwith (serialize error)
            | Ok response ->
                Assert.That(response.ReturnValue.PromotionSetId, Is.EqualTo setId)

                return
                    match response.Properties.TryGetValue "StepsOutOfDate" with
                    | true, answer -> Some(serialize answer)
                    | _ -> Option.None
        }

    /// A private set must look missing even while its creator is applying it. The offline publisher then fails.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PrivateApplyHidesOverlapAndReturnsPublicationFailure() =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.PersistPrivateReferences <- true
        fixture.SetOwnership <- ResourceOwnership.ContributorOwned

        fixture.Run(
            TimeSpan.FromSeconds 30.,
            gateLimit,
            applyCorrelation,
            (fun _ ->
                serve fixture (fun () ->
                    task {
                        let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                        let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        fixture.Storage.HoldWrite <-
                            fun grain ->
                                if grain = fixture.AppliedGrainId && entered.TrySetResult() then
                                    release.Task.WaitAsync(gateLimit)
                                else
                                    Task.CompletedTask

                        let actor =
                            Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId applyCorrelation

                        let pending = actor.Apply Option.None (EventMetadata.New applyCorrelation "original-creator")

                        try
                            do! entered.Task.WaitAsync(gateLimit)

                            let! hidden =
                                Grace.SDK.PromotionSet.Recompute(
                                    PromotionSet.RecomputePromotionSetParameters(
                                        RepositoryId = string fixture.RepositoryId,
                                        PromotionSetId = string fixture.AppliedSetId,
                                        CorrelationId = "hidden"
                                    )
                                )

                            match hidden with
                            | Ok _ -> Assert.Fail "A private PromotionSet was visible."
                            | Error error ->
                                Assert.That(string error.Properties["StatusCode"], Is.EqualTo "BadRequest")
                                Assert.That(error.Error, Is.EqualTo "PromotionSet does not exist.")
                        finally
                            release.TrySetResult() |> ignore

                        let! result = pending

                        match result with
                        | Ok _ -> Assert.Fail "The offline publisher unexpectedly succeeded."
                        | Error error -> Assert.That(error.Exception.Message, Does.Contain "Reference Created publication requires Azure Service Bus")

                        Assert.That(fixture.AppliedEvents(), Is.Empty)
                    })),
            twoSilos = true
        )

    /// Hold the first write of each operation beyond the ordinary Orleans deadline. The Branch has
    /// moved since these 50 inputs were selected, so Recompute has to merge every file.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SlowPromotionSetOperationsReturnTheirCommittedResults() =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.Overlap <- true
        fixture.InputCount <- 50
        let repository = string fixture.RepositoryId
        let id = string fixture.AppliedSetId

        let apply label =
            Grace.SDK.PromotionSet.Apply(PromotionSet.ApplyPromotionSetParameters(RepositoryId = repository, PromotionSetId = id, CorrelationId = label))

        let recompute label =
            Grace.SDK.PromotionSet.Recompute(
                PromotionSet.RecomputePromotionSetParameters(RepositoryId = repository, PromotionSetId = id, CorrelationId = label)
            )

        fixture.Run(
            TimeSpan.FromSeconds 60.,
            TimeSpan.FromSeconds 95.,
            applyCorrelation,
            (fun _ ->
                serve fixture (fun () ->
                    task {
                        let branch = fixture.Branch "advance"
                        let! before = branch.Get "before"
                        let moved = fixture.Versions[fixture.Roots[2]].DirectoryVersion

                        let! advanced =
                            branch.Handle
                                (BranchCommand.Promote(
                                    Guid.NewGuid(),
                                    moved.DirectoryVersionId,
                                    moved.Sha256Hash,
                                    moved.Blake3Hash,
                                    ReferenceText "advance",
                                    Option.None,
                                    before.LatestPromotion.ReferenceId
                                ))
                                (EventMetadata.New "advance" "bob")

                        value advanced |> ignore

                        let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "read"

                        let! advancedBranch = branch.Get "advanced"
                        Assert.That(advancedBranch.LatestPromotion.ReferenceId, Is.Not.EqualTo before.LatestPromotion.ReferenceId)
                        Assert.That(advancedBranch.LatestPromotion.DirectoryId, Is.EqualTo moved.DirectoryVersionId)

                        for label, send, route, expected in
                            [
                                "recompute", recompute, "/promotion-set/recompute", PromotionSetStatus.Ready
                                applyCorrelation, apply, "/promotion-set/apply", PromotionSetStatus.Succeeded
                            ] do
                            fixture.Responses.Clear()
                            let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            fixture.Storage.HoldWrite <-
                                fun grain ->
                                    if grain = fixture.AppliedGrainId && entered.TrySetResult() then
                                        Task.Delay(TimeSpan.FromSeconds 65.)
                                    else
                                        Task.CompletedTask

                            let elapsed = Diagnostics.Stopwatch.StartNew()
                            let pending = send label
                            let! _ = Task.WhenAny(entered.Task, pending :> Task).WaitAsync(gateLimit)

                            if pending.IsCompleted then
                                let! early = pending
                                Assert.Fail($"Expected a write for {label}: {serialize early}")

                            let read = actor.Get "ordinary"

                            for operation in [ apply; recompute ] do
                                let watch = Diagnostics.Stopwatch.StartNew()
                                let! overlap = (operation label).WaitAsync(gateLimit)

                                match overlap with
                                | Ok _ -> Assert.Fail "An overlapping command succeeded."
                                | Error error ->
                                    TestContext.Out.WriteLine($"{label} overlap {watch.Elapsed}: {serialize error}")
                                    Assert.That(string error.Properties["StatusCode"], Is.EqualTo "Conflict")
                                    Assert.That(error.Error, Is.EqualTo Grace.Actors.PromotionSet.OperationInProgress)

                            Assert.That(read.IsCompleted, Is.False)

                            try
                                let! _ = read
                                Assert.Fail "Get bypassed the operation or used its longer timeout."
                            with :? TimeoutException as ex ->
                                TestContext.Out.WriteLine($"Get timed out after {elapsed.Elapsed}: {ex.Message}")

                            let! result = pending

                            let response =
                                match result with
                                | Ok success -> success
                                | Error error -> failwith (serialize error)

                            let path, status, duration =
                                fixture.Responses
                                |> Seq.filter (fun (_, code, _) -> code <> 409)
                                |> Seq.exactlyOne

                            TestContext.Out.WriteLine($"{path} HTTP {status} after {duration}: {serialize result}")
                            Assert.That(path, Is.EqualTo(route).IgnoreCase)
                            Assert.That(status, Is.EqualTo 200)
                            Assert.That(duration.TotalSeconds, Is.GreaterThan 60.)
                            Assert.That(response.ReturnValue, Is.Not.Empty)
                            Assert.That(string response.Properties["Status"], Is.EqualTo(string expected).IgnoreCase)
                            Assert.That(string response.Properties["PromotionSetId"], Is.EqualTo id)

                            let! dto = actor.Get "completed"
                            Assert.That(dto.Status, Is.EqualTo expected)
                            Assert.That(dto.Steps.Length, Is.EqualTo 50)
                            Assert.That(dto.Steps.Head.ComputedAgainstBaseDirectoryVersionId, Is.EqualTo moved.DirectoryVersionId)

                        let! retry = apply "retry"
                        Assert.That(value retry, Does.Contain "already applied")
                        Assert.That(fixture.AppliedEvents(), Has.Length.EqualTo 1)
                        let! after = branch.Get "after"
                        let finalTree = fixture.Versions[after.LatestPromotion.DirectoryId].DirectoryVersion
                        Assert.That(fixture.TerminalCount, Is.EqualTo 1)
                        Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))

                        let expectedPaths =
                            [
                                yield! moved.Files |> Seq.map (fun file -> string file.RelativePath)
                                for index in 1 .. fixture.InputCount -> $"input-{index}.txt"
                            ]

                        Assert.That(finalTree.Files |> Seq.map (fun file -> string file.RelativePath), Is.EquivalentTo expectedPaths)
                    })),
            twoSilos = true
        )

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
                        [| "a.txt"; "b.txt"; "c.txt"; "keep.txt" |]

                Assert.That(actual, Is.EqualTo(paths |> Array.map (fun p -> p, $"sha-{p}", PublicationFiles.digest p)), $"{label} exact files")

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
                                stored[i - 1].SetResult()
                                release[i - 1].Task.WaitAsync(gateLimit)

                        fixture.OnMarked <-
                            fun () ->
                                stored[3].SetResult()
                                release[3].Task.WaitAsync(gateLimit)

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

                        /// Invalidate only through the real Branch grain. Count queries before any tree lookup. The
                        /// publication record names the Branch's current Promotion (Decision 34R2A), so even with the
                        /// terminal stored, the rebuild never asks the applying PromotionSet.
                        let rebuild i =
                            task {
                                let label = $"rebuild-{i}"

                                do! (fixture.Branch(label).MarkForRecompute label).WaitAsync(gateLimit)

                                let baseline = fixture.Queries
                                let reading = read label
                                requests.Add reading
                                let! _ = reading.WaitAsync(gateLimit)

                                Assert.That(fixture.WhenBranchAsksAppliedSet().IsCompleted, Is.False, "The rebuild asked the applying PromotionSet.")

                                let delta = fixture.Queries - baseline
                                TestContext.Out.WriteLine($"{label} query delta={delta}")
                                Assert.That(delta, Is.GreaterThan(0), $"{label} queried storage")
                                return reading
                            }

                        try

                            for i in 1..3 do
                                let! _ = Task.WhenAny(stored[i - 1].Task, apply :> Task).WaitAsync(gateLimit)

                                if apply.IsCompleted then
                                    value apply.Result |> ignore
                                    failwith "Apply returned before checkpoint"

                                let prefix = fixture.Stored

                                TestContext.Out.WriteLine($"stored {i}: {serialize (prefix |> Array.map (fun r -> r.ReferenceId, r.DirectoryId))}")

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
                                    release[i - 1].SetResult()

                            // Rebuild while Apply still holds the turn and the terminal has no committed Applied event.
                            let! pending = rebuild 3
                            Assert.That(fixture.AppliedEvents(), Is.Empty)
                            let! prior = pending.WaitAsync(gateLimit)
                            do! check "unconfirmed" 0 prior
                            release[2].SetResult()

                            let! _ = Task.WhenAny(stored[3].Task, apply :> Task).WaitAsync(gateLimit)

                            Assert.That(stored[3].Task.IsCompletedSuccessfully, Is.True)
                            Assert.That(fixture.AppliedEvents(), Is.Empty)
                            TestContext.Out.WriteLine($"marked before Applied, terminal read completed={pending.IsCompleted}")
                            Assert.That(pending.IsCompletedSuccessfully, Is.True)
                            release[3].SetResult()
                            let! result = apply.WaitAsync(gateLimit)
                            value result |> ignore
                            Assert.That(fixture.Stored.Length, Is.EqualTo(4))
                            let terminal = fixture.Stored[3]

                            Assert.That((fixture.AppliedEvents() |> Array.exactlyOne).Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))

                            let! after = read "after"
                            do! check "after" 3 after
                        with error ->
                            // Let the outstanding requests finish while their server and silo are still alive.
                            for gate in release do
                                gate.TrySetResult() |> ignore

                            try
                                do! Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds 20.)
                            with cleanup ->
                                TestContext.Out.WriteLine($"Drain reported {cleanup.Message}")

                            TestContext.Out.WriteLine(
                                $"Drained requests: {requests |> Seq.filter (fun request -> request.IsCompleted) |> Seq.length}/{requests.Count}"
                            )

                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                    })
        )

    /// Both grains must answer from different hosts before the suspended command resumes.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeFinishesWhileBranchReadsTheSameSucceededSet() =
        let fixture = Fixture.Create(ownerId, organizationId, start)

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            (fun fixture ->
                task {
                    let! applied = fixture.Apply()
                    value applied |> ignore
                    let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "explicit"
                    let! before = actor.GetEvents "before"
                    let! dto = actor.Get "candidate"
                    let context = DefaultHttpContext()
                    context.Items[nameof GraceIds] <- { GraceIds.Default with RepositoryId = fixture.RepositoryId; BranchId = fixture.BranchId }
                    context.Items[Grace.Shared.Constants.CorrelationId] <- "candidate"
                    let stale = { dto with Status = PromotionSetStatus.Ready }
                    let! candidate = Grace.Server.Review.executeCandidateRetry context (Grace.Shared.Parameters.Review.CandidateIdentityProjection()) stale

                    match candidate with
                    | Error(_, e) -> failwith e.Error
                    | Ok result ->
                        Assert.That(result.Diagnostics, Does.Contain("PromotionSet was already applied."))
                        Assert.That(result.AppliedOperations, Is.Empty)

                    fixture.AssertDequeued()

                    fixture.OnRecompute <-
                        fun () ->
                            task {
                                let! projected = (outside (fun () -> fixture.Branch("projection").Get "projection")).WaitAsync(gateLimit)

                                Assert.That(projected.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))

                                Assert.That(fixture.WhenBranchAsksAppliedSet().IsCompletedSuccessfully, Is.True)
                            }

                    let! result = actor.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "explicit" "reviewer")
                    Assert.That(value result, Does.Contain("already applied"))
                    let! after = actor.GetEvents "after"
                    Assert.That(serialize after, Is.EqualTo(serialize before))
                    Assert.That(fixture.Locations[fixture.BranchGrainId], Is.Not.EqualTo(fixture.Locations[fixture.AppliedGrainId]))
                    fixture.AssertDequeued()
                }),
            twoSilos = true
        )

    /// Exercise the command paths without a Branch.Get that would reconcile the failed publication for us.
    [<TestCase("projection"); TestCase("rejected"); TestCase("lost"); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PublicationRetry(fault: string) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.Overlap <- true

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            (fun fixture ->
                task {
                    let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"
                    let! before = actor.Get "initial"

                    let fail id =
                        if id = fixture.AppliedGrainId && fixture.MarkCount = 1 then
                            invalidOp "Applied acknowledgement unavailable"

                    match fault with
                    | "projection" -> fixture.FailProjection <- true
                    | "lost" -> fixture.Storage.AfterWrite <- fail
                    | _ -> fixture.Storage.BeforeWrite <- fail

                    let! first = fixture.Apply()

                    Assert.That(fixture.Locations.Values |> Seq.distinct |> Seq.length, Is.EqualTo(2))

                    fixture.FailProjection <- false
                    fixture.Storage.BeforeWrite <- ignore
                    fixture.Storage.AfterWrite <- ignore
                    Assert.That(Result.isError first, Is.True)
                    Assert.That(fixture.Queued(), Does.Contain(fixture.AppliedSetId))
                    Assert.That(fixture.Attempts.Count, Is.EqualTo(1))
                    Assert.That(fixture.ProjectionFailed, Is.EqualTo((fault = "projection")))
                    Assert.That(fixture.Commits.Count, Is.EqualTo(if fault = "projection" then 0 else 1))

                    let failed =
                        fixture.StoredEvents
                        |> Array.filter (function
                            | ApplyFailed _ -> true
                            | _ -> false)

                    let! current = actor.Get "after-failure"
                    TestContext.Out.WriteLine($"fault={fault} status={current.Status} failed={failed.Length} callbacks={fixture.Commits.Count}")

                    if fault = "projection" then
                        let! late = actor.CommitApplied(Seq.exactlyOne fixture.Attempts, fixture.AppliedTerminal().ReferenceId)
                        Assert.That(late, Is.False)
                        Assert.That(failed.Length, Is.EqualTo(1), "A revoked callback must leave a retryable ApplyFailed")
                        Assert.That(current.Status, Is.EqualTo(PromotionSetStatus.Failed))
                    else
                        Assert.That(failed, Is.Empty)

                        match first with
                        | Error error -> Assert.That(error.Error, Does.Contain("unknown"))
                        | _ -> failwith "Expected ambiguous publication"

                        if fault = "rejected" then
                            Assert.That(current.Status, Is.EqualTo(PromotionSetStatus.Running))

                            let! updated =
                                actor.Handle
                                    (PromotionSetCommand.UpdateInputPromotions [ before.Steps.Head.OriginalPromotion ])
                                    (EventMetadata.New "update" "writer")

                            value updated |> ignore
                            let! ready = actor.Get "ready"
                            Assert.That(ready.Status, Is.EqualTo(PromotionSetStatus.Ready))

                    let! retry = actor.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "retry" "writer")
                    TestContext.Out.WriteLine($"retry={Result.isOk retry} attempts={fixture.Attempts.Count} callbacks={fixture.Commits.Count}")
                    let message = value retry
                    let! final = actor.Get "final"
                    Assert.That(final.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That(fixture.AppliedEvents().Length, Is.EqualTo(1))

                    if fault = "lost" then
                        Assert.That(message, Does.Contain("already applied"))

                        match retry with
                        | Ok result -> Assert.That(string result.Properties[nameof ReferenceId], Is.EqualTo(string (fixture.AppliedTerminal().ReferenceId)))
                        | Error error -> Assert.Fail(error.Error)

                        Assert.That(fixture.Attempts.Count, Is.EqualTo(1))
                        Assert.That(fixture.Queued(), Does.Contain(fixture.AppliedSetId))
                    else
                        Assert.That(fixture.Attempts.Count, Is.EqualTo(2))
                        Assert.That(fixture.Commits.ToArray() |> Array.last, Is.EqualTo(fixture.Attempts.ToArray() |> Array.last))
                        Assert.That(fixture.Queued(), Does.Not.Contain(fixture.AppliedSetId))

                    if fault = "projection" then
                        Assert.That(final.StepsComputationAttempt, Is.EqualTo(before.StepsComputationAttempt))
                        Assert.That(final.Steps, Is.EqualTo(before.Steps))

                }),
            twoSilos = true
        )

    /// A write exception must not install an unconfirmed terminal or dequeue the set.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UncertainAppliedWrite(lost: bool) =
        let fixture = Fixture.Create(ownerId, organizationId, start)

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            (fun fixture ->
                task {
                    let fail id =
                        if id = fixture.AppliedGrainId && fixture.MarkCount = 1 then
                            failwith "uncertain Applied"

                    if lost then
                        fixture.Storage.AfterWrite <- fail
                    else
                        fixture.Storage.BeforeWrite <- fail

                    let! result = fixture.Apply()
                    Assert.That(Result.isError result, Is.True)
                    Assert.That(fixture.AppliedEvents().Length, Is.EqualTo(if lost then 1 else 0))
                    Assert.That(fixture.Queued(), Does.Contain(fixture.AppliedSetId))
                    // Decision 34R2A: the latest Promotion comes from the publication record, so the terminal is current
                    // only once its stored Applied event confirms it.
                    let! installed = fixture.Branch("slot").GetLatestPromotion "slot"

                    Assert.That(
                        installed.ReferenceId,
                        Is.EqualTo(
                            if lost then
                                fixture.AppliedTerminal().ReferenceId
                            else
                                fixture.Earlier.ReferenceId
                        )
                    )

                    let! rebuilt = fixture.Branch("recover").Get "recover"

                    Assert.That(
                        rebuilt.LatestPromotion.ReferenceId,
                        Is.EqualTo(
                            if lost then
                                fixture.AppliedTerminal().ReferenceId
                            else
                                fixture.Earlier.ReferenceId
                        )
                    )
                }),
            twoSilos = true
        )

    /// Pause the losing set before publication. A direct loser starts while the successful Applied write is suspended.
    [<TestCase(false, false);
      TestCase(false, true);
      TestCase(true, false);
      TestCase(true, true);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConcurrentPublication(direct: bool, bobWins: bool) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.Overlap <- true

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            (fun fixture ->
                task {
                    let actor id = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy id fixture.RepositoryId "overlap"
                    let apply id label = (actor id).Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New label "writer")
                    let branch = fixture.Branch "overlap"

                    let promote index basedOn (label: string) =
                        let root = fixture.Versions[fixture.Roots[index]].DirectoryVersion

                        branch.Handle
                            (BranchCommand.Promote(
                                Guid.NewGuid(),
                                root.DirectoryVersionId,
                                root.Sha256Hash,
                                root.Blake3Hash,
                                ReferenceText label,
                                Option.None,
                                basedOn
                            ))
                            (EventMetadata.New label "bob")

                    let alice, bob = fixture.AppliedSetId, fixture.OtherSetId
                    let loser, winner = if bobWins then alice, bob else bob, alice
                    let held = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    let! initial = branch.Get "initial"
                    let first = initial.LatestPromotion.ReferenceId

                    if direct && not bobWins then
                        fixture.Storage.HoldWrite <-
                            fun id ->
                                task {
                                    if id = fixture.AppliedGrainId && fixture.MarkCount = 1 then
                                        held.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync(gateLimit)
                                }

                        let publishing = apply alice "alice"
                        do! held.Task.WaitAsync(gateLimit)
                        let stale = promote 2 first "bob"
                        release.SetResult()
                        let! won = publishing
                        value won |> ignore
                        let! refused = stale
                        Assert.That(Result.isError refused, Is.True, string refused)
                        let! current = branch.Get "winner"
                        // Model Bob's client rebase with the combined tree.
                        let! retry = promote 3 current.LatestPromotion.ReferenceId "bob-rebased"
                        value retry |> ignore
                    else
                        fixture.BeforeTerminalReply <-
                            fun id ->
                                task {
                                    if id = loser then
                                        held.TrySetResult() |> ignore
                                        do! release.Task.WaitAsync(gateLimit)
                                }

                        let publishing = apply loser "slow"
                        do! held.Task.WaitAsync(gateLimit)

                        try
                            if direct then
                                let! won = promote 2 first "bob"
                                value won |> ignore
                            else
                                let! won = apply winner "fast"
                                value won |> ignore
                        finally
                            release.SetResult()

                        let! refused = publishing
                        Assert.That(Result.isError refused, Is.True, string refused)
                        let! failed = (actor loser).Get "failed"
                        Assert.That(failed.Status, Is.EqualTo(PromotionSetStatus.Failed))
                        let! retry = apply loser "retry"
                        value retry |> ignore

                    let! final = branch.Get "final"

                    let files =
                        fixture.Versions[final.LatestPromotion.DirectoryId].DirectoryVersion.Files
                        |> Seq.map (fun file -> string file.RelativePath, string file.Sha256Hash, string file.Blake3Hash)
                        |> Seq.sort
                        |> Seq.toArray

                    Assert.That(
                        files,
                        Is.EqualTo(
                            [| "a.txt"; "b.txt"; "keep.txt" |]
                            |> Array.map (fun path -> path, "sha-" + path, PublicationFiles.digest path)
                        )
                    )

                    for id in [ alice; bob ] do
                        let! events = (actor id).GetEvents "events"

                        let count =
                            events
                            |> Seq.filter (fun item ->
                                match item.Event with
                                | Applied _ -> true
                                | _ -> false)
                            |> Seq.length

                        Assert.That(count, Is.EqualTo(if direct && id = bob then 0 else 1))

                    let applied = fixture.Locations[fixture.AppliedGrainId]
                    let other = fixture.Locations[fixture.OtherGrainId]
                    Assert.That(other, Is.Not.EqualTo(applied))

                    let identity (silo: SiloAddress) =
                        Assert.That(silo.Endpoint.Address.Equals(IPAddress.Loopback), Is.True)
                        $"127.0.0.1:{silo.Endpoint.Port}@{silo.Generation}"

                    TestContext.Out.WriteLine($"Grace placement {identity applied} {identity other}")
                    TestContext.Out.WriteLine($"direct={direct} bobWins={bobWins} final={final.LatestPromotion.ReferenceId} files={serialize files}")
                }),
            twoSilos = true
        )

    /// Suspend the Applied write. A rebuilding Branch must see the prior Promotion until storage confirms it. Another
    /// public set asks only the Branch, which answers from its publication record (Decision 34R2A), so its Recompute
    /// finds nothing stale and finishes while the write is held.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.BranchReadsCommittedOutcomeDuringAppliedWrite() =
        let fixture = Fixture.Create(ownerId, organizationId, start)

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            (fun fixture ->
                task {
                    let mutable checkedWrite = false

                    fixture.Storage.HoldWrite <-
                        fun id ->
                            task {
                                if id = fixture.AppliedGrainId && fixture.MarkCount = 1 then
                                    let! prior = Grace.Actors.Branch.readPromotionSetOutcome fixture.RepositoryId "pending" fixture.AppliedSetId
                                    Assert.That(prior, Is.EqualTo((PromotionSetStatus.Running, (Option.None: ReferenceId option))))

                                    Assert.That(fixture.AppliedEvents(), Is.Empty)

                                    let other =
                                        Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.OtherSetId fixture.RepositoryId "other"

                                    let! latest = fixture.Branch("pending-latest").GetLatestPromotion "pending-latest"
                                    Assert.That(latest.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId))

                                    let! recomputed =
                                        (outside (fun () ->
                                            other.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New "other" "reviewer")))
                                            .WaitAsync(gateLimit)

                                    Assert.That(value recomputed, Does.Contain("already computed"))
                                    let! unchanged = other.Get "unchanged"
                                    Assert.That(unchanged.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some fixture.Earlier.ReferenceId))
                                    checkedWrite <- true
                            }

                    let! applied = fixture.Apply()
                    value applied |> ignore
                    Assert.That(checkedWrite, Is.True)

                    Assert.That(fixture.Locations.Values |> Seq.distinct |> Seq.length, Is.EqualTo(2))

                    Assert.That(fixture.Locations[fixture.OtherGrainId], Is.Not.EqualTo(fixture.Locations[fixture.AppliedGrainId]))

                    TestContext.Out.WriteLine(
                        $"Apply={fixture.Locations[fixture.AppliedGrainId]} Recompute={fixture.Locations[fixture.OtherGrainId]} prior={fixture.Earlier.ReferenceId} terminal={fixture.AppliedTerminal().ReferenceId}"
                    )

                    let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "outcome"
                    let! outcome = actor.GetOutcome "outcome"

                    Assert.That(
                        outcome,
                        Is.EqualTo(
                            Some
                                {
                                    CommittedStatus = PromotionSetStatus.Succeeded
                                    AppliedReferenceId = Some(fixture.AppliedTerminal().ReferenceId)
                                    CommitPending = false
                                    EverApplied = true
                                }
                        ),
                        $"Committed outcome {outcome}"
                    )

                    let! after = fixture.Branch("confirmed").Get "confirmed"
                    Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
                    fixture.AssertDequeued()
                }),
            twoSilos = true
        )

    /// Publication waits while a notification-side Branch.Get is suspended reading the previous set; the queued set leaves
    /// the queue, the suspended Get keeps its correlation, an ordinary Branch call still waits its turn, and the next Get
    /// rebuilds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhileABranchGetWaitsOnThePreviousSet() =
        runFixture (fun fixture ->
            task {
                let mutable subscriber: Task<BranchDto> = null
                let mutable ordinary: Task<ReferenceDto> = null

                // When Apply stores its terminal Reference, the subscriber reads the Branch, which reads the applied set.
                fixture.OnTerminalStored <-
                    fun () ->
                        task {
                            let asked = fixture.HoldEarlierSetEvents()

                            // A marked Branch rebuilds and confirms its recorded Promotion with that Promotion's set again.
                            // Sent from outside the applied set, so it is not one of Apply's marks.
                            do! outside (fun () -> task { do! fixture.Branch("subscriber-mark").MarkForRecompute "subscriber-mark" })
                            subscriber <- outside (fun () -> fixture.Branch("subscriber-get").Get "subscriber-get")

                            do! asked.WaitAsync(gateLimit)

                            // Issue the ordinary call before letting Apply resume. The subscriber still holds the Branch, so waiting would
                            // keep Apply from releasing the subscriber Get.
                            let! pending = outside (fun () -> Task.FromResult(fixture.Branch("ordinary").GetLatestCommit "ordinary"))

                            ordinary <- pending
                        }

                let pending = fixture.Apply()

                try
                    do! fixture.Publishing.Task.WaitAsync(gateLimit)
                    Assert.That(pending.IsCompleted, Is.False)
                finally
                    fixture.ReleaseEarlierSetEvents()

                let! apply = pending.WaitAsync(gateLimit)

                Assert.That(Result.isOk apply, Is.True, $"{apply}")

                let! subscribed = subscriber.WaitAsync(gateLimit)
                let! _ = ordinary.WaitAsync(gateLimit)
                let terminal = fixture.AppliedTerminal()

                Assert.That(subscribed.LatestPromotion.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId))
                // Caller continuations may run in either order. Check the two boundaries in the silo. Apply's own read of
                // the cold Branch's current Promotion comes first.
                Assert.That(
                    fixture.BranchReads |> Array.filter (fun read -> read <> applyCorrelation),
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

    /// Apply finishes when its second mark reaches a Branch.Get that is rebuilding and waits on the applied set. Publication
    /// waits for any earlier Get, so this Get starts after Applied is stored. It began before the second mark, so that mark
    /// must stay pending for the next Get.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhenItsSecondMarkMeetsARebuildingBranchGet() =
        runFixture (fun fixture ->
            task {
                let! _ = fixture.Branch("warm").Get "warm"
                let asked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                let mutable subscriber: Task<BranchDto> = null
                let mutable waitingAtSecondMark = false
                let sendCall = InProcessSilo.Outgoing

                InProcessSilo.Outgoing <-
                    Func<_, _>(fun context ->
                        task {
                            if context.MethodName = "MarkForRecompute" && fixture.MarkCount = 1 then
                                subscriber <- outside (fun () -> fixture.Branch("subscriber-get").Get "subscriber-get")

                                try
                                    do! asked.Task.WaitAsync(gateLimit)
                                    do! sendCall.Invoke context
                                    waitingAtSecondMark <- not subscriber.IsCompleted
                                finally
                                    release.TrySetResult() |> ignore
                            else
                                if
                                    context.MethodName = "GetOutcome"
                                    && context.TargetId = fixture.AppliedGrainId
                                    && (context.Request.GetArgument(0) :?> string) = "subscriber-get"
                                then
                                    asked.TrySetResult() |> ignore
                                    do! release.Task.WaitAsync(gateLimit)

                                do! sendCall.Invoke context
                        }
                        :> Task)

                let! apply =
                    task {
                        try
                            return! fixture.Apply()
                        finally
                            TestContext.Out.WriteLine($"marks={fixture.MarkCount} waitingAtSecondMark={waitingAtSecondMark}")
                    }

                Assert.That(Result.isOk apply, Is.True, $"{apply}")
                Assert.That(waitingAtSecondMark, Is.True, "The Get must still be waiting on the applied set when the second mark returns.")

                let! subscribed = subscriber.WaitAsync(gateLimit)
                let terminal = fixture.AppliedTerminal()
                Assert.That(subscribed.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()

                let queriesBefore = fixture.Queries
                let! next = fixture.Branch("next-get").Get "next-get"
                Assert.That(fixture.Queries, Is.GreaterThan(queriesBefore), "The second mark must make the next Get rebuild.")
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
                        with ex ->
                            return Choice2Of2 ex
                    }

                match failure with
                | Choice2Of2 ex -> Assert.That(ex.Message, Does.Contain("mark failed"))
                | Choice1Of2 result -> Assert.Fail($"Apply should fail when mark {failedMark} fails, but returned {result}.")

                Assert.That(fixture.MarkCount, Is.EqualTo(failedMark))

                Assert.That(fixture.Queued(), Is.EqualTo([ fixture.AppliedSetId; fixture.OtherSetId ]))

                let applied = fixture.AppliedEvents()
                Assert.That(applied.Length, Is.EqualTo(failedMark - 1))

                let! read = fixture.Branch("after-failure").Get "after-failure"

                let terminal = fixture.AppliedTerminal()

                if failedMark = 2 then
                    Assert.That(read.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                else
                    Assert.That(read.LatestPromotion.ReferenceId, Is.Not.EqualTo(terminal.ReferenceId))
            })

    /// Apply waits while a Save is suspended in the Branch's rebuild; the Save then installs the projection it
    /// computed before the marks and fails its directory check, keeps its correlation, and the next Get rebuilds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyFinishesWhileASaveIsSuspended() =
        runFixture (fun fixture ->
            task {
                let! _ = fixture.Branch("warm").Get "warm"
                let held = fixture.HoldEarlierSetEvents()

                // A marked Branch rereads its publication record and confirms the recorded Promotion with that
                // Promotion's set (Decision 34R2A), so the Save's rebuild asks the held set.
                do! outside (fun () -> task { do! fixture.Branch("save-mark").MarkForRecompute "save-mark" })

                let save =
                    outside (fun () ->
                        task {
                            let command =
                                BranchCommand.Save(Guid.NewGuid(), Guid.NewGuid(), Sha256Hash "test", Blake3Hash "test", ReferenceText "save", Option.None)

                            return!
                                fixture.Branch("save-correlation").HandleWithDirectoryPermissions
                                    command
                                    (EventMetadata.New "save-correlation" "writer")
                                    (Some(fixture.RepositoryId, fixture.BranchId, [| "src" |], Array.empty))
                        })

                do! held.WaitAsync(gateLimit)

                let pending = fixture.Apply()

                try
                    do! fixture.Publishing.Task.WaitAsync(gateLimit)
                    Assert.That(pending.IsCompleted, Is.False)
                finally
                    fixture.ReleaseEarlierSetEvents()

                let! apply = pending.WaitAsync(gateLimit)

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

    /// Apply waits while a logical delete is suspended scheduling its reminder; the delete completes with its own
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
                            metadata.Properties["RepositoryLogicalDeleteDays"] <- "1"

                            return! fixture.Branch("logical-delete").Handle (BranchCommand.DeleteLogical(false, "owned fixture", false, Option.None)) metadata
                        })

                do! held.WaitAsync(gateLimit)

                let pending = fixture.Apply()

                try
                    do! fixture.Publishing.Task.WaitAsync(gateLimit)
                    Assert.That(pending.IsCompleted, Is.False)
                finally
                    fixture.ReleaseReminder()

                let! apply = pending.WaitAsync(gateLimit)

                Assert.That(Result.isOk apply, Is.True, $"{apply}")

                let! deleted = delete.WaitAsync(gateLimit)
                Assert.That(Result.isOk deleted, Is.True, $"{deleted}")

                let! isDeleted = fixture.Branch("check-deleted").IsDeleted "check-deleted"

                Assert.That(isDeleted, Is.True)

                fixture.AssertMarksInOriginalOrder()
                fixture.AssertDequeued()
                fixture.AssertBranchCorrelationsKept()

                let! restored = fixture.Branch("restore").Handle BranchCommand.Undelete (EventMetadata.New "restore" "writer")
                Assert.That(Result.isOk restored, Is.True, $"{restored}")

                let! next = fixture.Branch("next-get").Get "next-get"
                Assert.That(next.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
            })

    /// Review must retain the paused queue and its entries before caller visibility filtering.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReviewReadsPausedQueue() =
        runFixture (fun fixture ->
            task {
                fixture.SerializeQueueReplies <- true
                let queue = Grace.Actors.Extensions.ActorProxy.PromotionQueue.CreateActorProxy fixture.BranchId fixture.RepositoryId "pause"
                let! paused = queue.PauseForRoute(EventMetadata.New "pause" "queue-test-writer")
                Assert.That(Result.isOk paused, Is.True, string paused)
                let context = DefaultHttpContext()
                context.Items[nameof GraceIds] <- { GraceIds.Default with RepositoryId = fixture.RepositoryId; BranchId = fixture.BranchId }
                context.Items[Grace.Shared.Constants.CorrelationId] <- "review"
                let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "review"
                let! dto = actor.Get "review"
                let! snapshot = Grace.Server.Review.tryGetQueueForPromotionSet context dto
                let actual = Option.get snapshot
                Assert.That(actual.State, Is.EqualTo(QueueState.Paused))

                Assert.That(actual.PromotionSetIds, Is.EqualTo([ fixture.AppliedSetId; fixture.OtherSetId ]))
            })

    /// Exercise current Repository grants through the real AccessControl grain before the ordinary Apply path.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.QueueDispatchRequiresCurrentBoundService() =
        runFixture (fun fixture ->
            task {
                fixture.SerializeQueueReplies <- true
                let scope = Scope.Repository(ownerId, organizationId, fixture.RepositoryId)
                let processor = { PrincipalType = PrincipalType.Service; PrincipalId = "test-processor" }
                let actor = Grace.Actors.Extensions.ActorProxy.AccessControl.CreateActorProxy (Grace.Actors.AccessControl.getScopeKey scope) "access"

                let grant =
                    {
                        Principal = processor
                        Scope = scope
                        RoleId = "QueueProcessor"
                        Source = "test"
                        SourceDetail = Option.None
                        CreatedAt = getCurrentInstant ()
                    }

                /// Apply an administrative change between attempts.
                let change command =
                    task {
                        let! result = actor.Handle command (EventMetadata.New (generateCorrelationId ()) "admin")
                        Assert.That(Result.isOk result, Is.True, string result)
                    }

                /// Dispatch has no identity parameter.
                let dispatch repository = Grace.Server.PromotionSet.applyQueuedHead repository fixture.BranchId fixture.AppliedSetId

                /// A denied attempt must not reach the PromotionSet, even if Apply itself would reject it.
                let denied repository =
                    task {
                        let! result = dispatch repository
                        Assert.That(Result.isError result, Is.True)
                        Assert.That(fixture.ApplyCalls, Is.Empty)
                    }

                do! change (GrantRole grant)
                do! denied fixture.RepositoryId

                for wrong in
                    [
                        { processor with PrincipalType = PrincipalType.User }
                        { processor with PrincipalId = "other" }
                        { processor with PrincipalId = Grace.Shared.Constants.GraceSystemUser }
                    ] do
                    fixture.Processor <- Some wrong
                    do! denied fixture.RepositoryId

                fixture.Processor <- Some processor
                do! denied (Guid.NewGuid())
                fixture.FailGrantRead <- true
                do! denied fixture.RepositoryId
                fixture.FailGrantRead <- false
                do! change (RevokeRole(processor, grant.RoleId))
                do! change (GrantRole { grant with RoleId = "RepositoryAdmin" })
                do! denied fixture.RepositoryId
                do! change (GrantRole { grant with RoleId = "queueprocessor" })
                let! other = Grace.Server.PromotionSet.applyQueuedHead fixture.RepositoryId fixture.BranchId fixture.OtherSetId
                Assert.That(Result.isError other, Is.True)
                Assert.That(fixture.ApplyCalls, Is.Empty)
                let! result = dispatch fixture.RepositoryId
                Assert.That(Result.isOk result, Is.True, string result)
                let! repeat = dispatch fixture.RepositoryId
                Assert.That(Result.isError repeat, Is.True)
                Assert.That(fixture.ApplyCalls.ToArray(), Is.EqualTo([| processor.PrincipalId |]))
                Assert.That(fixture.AppliedEvents().Length, Is.EqualTo(1))

                Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Metadata.Principal, Is.EqualTo(processor.PrincipalId))

                let metadata = fixture.TerminalMetadata |> Seq.exactlyOne
                Assert.That(metadata.Principal, Is.EqualTo(processor.PrincipalId))
                Assert.That(metadata.Properties["InheritedCreatorUserId"], Is.EqualTo(string (UserId "original-creator")))
                let queue = Grace.Actors.Extensions.ActorProxy.PromotionQueue.CreateActorProxy fixture.BranchId fixture.RepositoryId "history"
                let! history = queue.GetEvents "history"

                let submitted =
                    history
                    |> Seq.find (fun e -> e.Event = PromotionSetEnqueued fixture.AppliedSetId)

                Assert.That(submitted.Metadata.Principal, Is.EqualTo("seed"))
            })

    /// A later Branch promotion must let notifications repair a missed dequeue without reopening the applied set.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.NotificationRetriesAfterFailedDequeuePreserveSuccessfulApply() =
        runFixture (fun fixture ->
            task {
                let a, b = fixture.AppliedSetId, fixture.OtherSetId
                let refused = fixture.RefuseFirstDequeue()
                let! applied = fixture.Apply()
                Assert.That(Result.isOk applied, Is.True, string applied)
                Assert.That(refused (), Is.True, "Apply must attempt the dequeue before returning.")
                Assert.That(fixture.Queued(), Is.EqualTo([ a; b ]))
                let terminal = fixture.AppliedTerminal()
                let history = fixture.SetHistory()
                do! fixture.ReactivateQueue()
                let later = fixture.AdvanceBranch()
                let branch = fixture.Branch "advance"
                do! branch.MarkForRecompute "advance"
                let! current = branch.Get "advance"
                Assert.That(current.LatestPromotion.ReferenceId, Is.EqualTo(later.ReferenceId))
                let actor id = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy id fixture.RepositoryId "verify"
                let first, next = actor a, actor b

                for _ in 1..2 do
                    do!
                        Grace.Server.Notification.Subscriber.triggerQueuedPromotionSetRecompute
                            fixture.RepositoryId
                            fixture.BranchId
                            $"Target branch advanced to terminal promotion {later.ReferenceId}."
                            "notify"

                    Assert.That(fixture.Queued(), Is.EqualTo([ b ]))

                Assert.That(fixture.Notifications.ToArray(), Is.EqualTo([| first.GetGrainId(); next.GetGrainId(); next.GetGrainId() |]))

                let! repeat = first.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "repeat" "apply-reviewer")

                match repeat with
                | Error error -> Assert.Fail(error.Error)
                | Ok result ->
                    Assert.That(result.ReturnValue, Does.Contain("already applied"))
                    Assert.That(string result.Properties["Status"], Is.EqualTo("Succeeded"))
                    Assert.That(string result.Properties[nameof ReferenceId], Is.EqualTo(string terminal.ReferenceId))

                let! succeeded = first.Get "after"
                let! ready = next.Get "after"
                Assert.That(succeeded.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                Assert.That(fixture.SetHistory(), Is.EqualTo(history))
                Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))
                Assert.That(fixture.TerminalCount, Is.EqualTo(1))
                Assert.That(ready.Status, Is.EqualTo(PromotionSetStatus.Ready))
                Assert.That(ready.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computed))
                Assert.That(ready.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some later.ReferenceId))
                do! fixture.ReactivateQueue()
                let queue = Grace.Actors.Extensions.ActorProxy.PromotionQueue.CreateActorProxy fixture.BranchId fixture.RepositoryId "after"
                let! snapshot = queue.Get "after"
                Assert.That(snapshot.State, Is.EqualTo(QueueState.Idle))
                Assert.That(snapshot.RunningPromotionSetId.IsNone, Is.True)
                let! events = queue.GetEvents "after"

                Assert.That(events |> Seq.filter (fun e -> e.Event = PromotionSetDequeued a) |> Seq.length, Is.EqualTo(1))

                Assert.That(fixture.Queued(), Is.EqualTo([ b ]))
            })

    /// A caller who lost the Apply reply applies again after both actors reactivate. The answer names the recorded
    /// terminal, and nothing is published twice (Decision 34R1A).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyAfterALostReplyNamesTheRecordedTerminalOnceActorsReactivate() =
        runFixture (fun fixture ->
            task {
                // The caller never sees this reply.
                let! _ = fixture.Apply()
                let terminal = fixture.AppliedTerminal()
                let history = fixture.SetHistory()
                let! published = fixture.Branch("before").Get "before"
                Assert.That(published.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))

                // Collect every idle activation so the next calls load the PromotionSet and Branch from storage.
                let loaded = ConcurrentQueue<GrainId>()
                fixture.Storage.BeforeRead <- loaded.Enqueue
                do! fixture.CollectIdleActivations()

                let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "reactivated"
                let! reloaded = set.Get "reactivated"
                let! branch = fixture.Branch("reactivated").Get "reactivated"
                let! latest = fixture.Branch("latest").GetLatestPromotion "latest"
                fixture.Storage.BeforeRead <- ignore
                Assert.That(loaded, Does.Contain(fixture.AppliedGrainId), "The PromotionSet must reload from storage.")
                Assert.That(loaded, Does.Contain(fixture.BranchGrainId), "The Branch must reload from storage.")
                Assert.That(reloaded.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                Assert.That(latest.ReferenceId, Is.EqualTo(terminal.ReferenceId))

                let! retry = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "retry" "apply-reviewer")

                match retry with
                | Error error -> Assert.Fail(error.Error)
                | Ok result ->
                    Assert.That(result.ReturnValue, Does.Contain("already applied"))
                    Assert.That(string result.Properties["Status"], Is.EqualTo("Succeeded"))
                    Assert.That(string result.Properties[nameof ReferenceId], Is.EqualTo(string terminal.ReferenceId))

                Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))
                Assert.That(fixture.TerminalCount, Is.EqualTo(1))
                Assert.That(fixture.SetHistory(), Is.EqualTo(history))
                let! after = fixture.Branch("after").Get "after"
                Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                TestContext.Out.WriteLine($"set={fixture.AppliedSetId} terminal={terminal.ReferenceId} reloaded={loaded.Count}")
            })

    /// Decision 34R2A: a public Apply and a direct Promote each write the Branch's publication record once, and a
    /// repeated Apply writes nothing more.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EachPublicPublicationWritesThePublicationRecordOnce() =
        runFixture (fun fixture ->
            task {
                let writes = countPublicationWrites fixture
                let! applied = fixture.Apply()
                Assert.That(Result.isOk applied, Is.True, string applied)
                let terminal = fixture.AppliedTerminal()
                Assert.That(writes.Value, Is.EqualTo(1))
                Assert.That(fixture.Publication(), Is.EqualTo(recorded terminal.ReferenceId fixture.Earlier.ReferenceId))

                let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "repeat"
                let! repeat = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "repeat" "apply-reviewer")
                Assert.That(Result.isOk repeat, Is.True, string repeat)
                Assert.That(writes.Value, Is.EqualTo(1), "A repeated Apply writes nothing.")

                let promoted = Guid.NewGuid()
                let! first = promote fixture promoted terminal "promote-1"
                Assert.That(Result.isOk first, Is.True, string first)
                Assert.That(writes.Value, Is.EqualTo(2))
                Assert.That(fixture.Publication(), Is.EqualTo(recorded promoted terminal.ReferenceId))

                let! branch = fixture.Branch("after").Get "after"
                Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(promoted))
                TestContext.Out.WriteLine($"terminal={terminal.ReferenceId} promoted={promoted} writes={writes.Value}")
            })

    /// Decision 34R2A: an Apply reserves its terminal, and its process stops before the PromotionSet stores Applied. Until
    /// that Apply is confirmed, readers see the earlier Promotion, also after reactivation. Another publisher is refused
    /// rather than taking the reservation over. The stopped Apply's own retry completes it without another record write.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UnconfirmedReservationKeepsThePriorPromotionAndRefusesAnotherPublisher() =
        runFixture (fun fixture ->
            task {
                let writes = countPublicationWrites fixture

                fixture.Storage.BeforeWrite <-
                    fun id ->
                        if writes.Value > 0 && id = fixture.AppliedGrainId then
                            invalidOp "The applying process stopped."

                try
                    let! _ = fixture.Apply()
                    ()
                with _ ->
                    ()

                fixture.Storage.BeforeWrite <- ignore
                let terminal = fixture.AppliedTerminal()
                Assert.That(fixture.AppliedEvents(), Is.Empty)
                Assert.That(fixture.Publication(), Is.EqualTo(recorded terminal.ReferenceId fixture.Earlier.ReferenceId))

                for reactivated in [ false; true ] do
                    if reactivated then
                        do! fixture.CollectIdleActivations()

                    let! branch = fixture.Branch($"pending-{reactivated}").Get "pending"
                    let! latest = fixture.Branch($"pending-latest-{reactivated}").GetLatestPromotion "pending-latest"
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId), $"reactivated={reactivated}")
                    Assert.That(latest.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId), $"reactivated={reactivated}")

                let! other = promote fixture (Guid.NewGuid()) fixture.Earlier "other"

                match other with
                | Ok _ -> Assert.Fail "Another publisher took over the reservation."
                | Error error -> Assert.That(error.Error, Is.EqualTo(Grace.Actors.Branch.PublicationPending))

                Assert.That(fixture.Publication(), Is.EqualTo(recorded terminal.ReferenceId fixture.Earlier.ReferenceId))
                Assert.That(writes.Value, Is.EqualTo(1))

                do! fixture.CollectIdleActivations()
                let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"
                let! retry = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "retry" "apply-reviewer")
                Assert.That(Result.isOk retry, Is.True, string retry)
                Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))

                // The resumed Apply reuses the saved terminal's ID.
                let terminals =
                    fixture.Stored
                    |> Array.filter (fun reference ->
                        reference.Links
                        |> Seq.contains (ReferenceLinkType.PromotionSetTerminal fixture.AppliedSetId))
                    |> Array.map (fun reference -> reference.ReferenceId)
                    |> Array.distinct

                Assert.That(terminals, Is.EqualTo([| terminal.ReferenceId |]))
                Assert.That(writes.Value, Is.EqualTo(1), "The retry reuses its own reservation.")
                let! after = fixture.Branch("after").Get "after"
                Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                TestContext.Out.WriteLine($"terminal={terminal.ReferenceId} writes={writes.Value}")
            })

    /// Decision 34R2A: a direct Promote whose Reference is definitely refused returns its reservation to the Base, so the
    /// next publication proceeds.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RefusedDirectPromotionReleasesItsReservation() =
        runFixture (fun fixture ->
            task {
                let refused = Guid.NewGuid()
                fixture.RefuseReferenceCreate <- fun id -> id = refused
                let! failed = promote fixture refused fixture.Earlier "refused"
                Assert.That(Result.isError failed, Is.True, string failed)
                Assert.That(fixture.Publication(), Is.EqualTo(recorded fixture.Earlier.ReferenceId fixture.Earlier.ReferenceId))

                let accepted = Guid.NewGuid()
                let! succeeded = promote fixture accepted fixture.Earlier "accepted"
                Assert.That(Result.isOk succeeded, Is.True, string succeeded)
                Assert.That(fixture.Publication(), Is.EqualTo(recorded accepted fixture.Earlier.ReferenceId))
                let! branch = fixture.Branch("after").Get "after"
                Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(accepted))
            })

    /// Decision 34R2A: a path-restricted Promote whose directory check fails creates no Promotion and never touches the
    /// publication record, so the caller's retry isn't refused by a reservation of its own.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PathRestrictedPromoteThatFailsItsCheckLeavesTheRecordAlone() =
        runFixture (fun fixture ->
            task {
                let writes = countPublicationWrites fixture
                let refused = Guid.NewGuid()

                let command =
                    BranchCommand.Promote(
                        refused,
                        Guid.NewGuid(),
                        Sha256Hash "missing",
                        Blake3Hash "missing",
                        ReferenceText "restricted",
                        Option.None,
                        fixture.Earlier.ReferenceId
                    )

                let! result =
                    fixture.Branch("restricted").HandleWithDirectoryPermissions
                        command
                        (EventMetadata.New "restricted" "writer")
                        (Some(fixture.RepositoryId, fixture.BranchId, [| "src" |], Array.empty))

                match result with
                | Ok returnValue -> Assert.Fail($"The Promote should fail its directory check, but returned {returnValue}.")
                | Error error -> Assert.That(error.Error, Does.Contain("DirectoryVersion does not exist"))

                Assert.That(writes.Value, Is.EqualTo(0))
                Assert.That(fixture.Publication(), Is.EqualTo(recorded fixture.Earlier.ReferenceId ReferenceId.Empty))

                Assert.That(
                    fixture.Stored
                    |> Array.exists (fun reference -> reference.ReferenceId = refused),
                    Is.False
                )

                let accepted = Guid.NewGuid()
                let! succeeded = promote fixture accepted fixture.Earlier "accepted"
                Assert.That(Result.isOk succeeded, Is.True, string succeeded)
                Assert.That(fixture.Publication(), Is.EqualTo(recorded accepted fixture.Earlier.ReferenceId))
            })

    /// Decision 34R2A: the Branch's stored history ends with an older direct Promotion, and its publication record names
    /// the later applied terminal, as after an Apply, which adds no Branch event. With the Branch cold and never rebuilt,
    /// repeated latest-Promotion reads name the recorded terminal, and the set computed against it applies without
    /// recomputing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyOnAColdBranchUsesTheRecordedPromotionNotAnOlderPromotedEvent() =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.SeedOlderPromotedEvent <- true

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    // Every read before the Branch rebuilds names the recorded terminal, not just the first.
                    for read in 1..2 do
                        let! latest = fixture.Branch($"cold-{read}").GetLatestPromotion $"cold-{read}"
                        Assert.That(latest.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId), $"read {read}")

                    let! applied = fixture.Apply()
                    Assert.That(Result.isOk applied, Is.True, string applied)

                    let recomputed =
                        fixture.StoredEvents
                        |> Array.exists (function
                            | RecomputeStarted _
                            | RecomputeFailed _ -> true
                            | _ -> false)

                    Assert.That(recomputed, Is.False, $"%A{fixture.StoredEvents}")
                    let terminal = fixture.AppliedTerminal()
                    Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))
                    Assert.That(fixture.Publication(), Is.EqualTo(recorded terminal.ReferenceId fixture.Earlier.ReferenceId))
                    let! branch = fixture.Branch("after").Get "after"
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                }
        )

    /// Decision 34R2A: the receiving Branch's turn outlasts the PromotionSet's call while it writes the reservation, so
    /// the set stores ApplyFailed and refuses the late commit. The reservation stays until the next publisher reads the
    /// set's outcome, sees the terminal definitely wasn't applied, and replaces it in its own single write. The set's own
    /// retry then recomputes against that publisher's Promotion.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DefinitelyFailedApplyReservationIsReplacedByTheNextPublisher() =
        let fixture = Fixture.Create(ownerId, organizationId, start)

        fixture.Run(
            TimeSpan.FromSeconds 2.0,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    let reserved = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    let writes = countPublicationWrites fixture

                    fixture.Storage.HoldWrite <-
                        fun id ->
                            if id = fixture.PublicationGrainId && writes.Value = 0 then
                                release.Task
                            else
                                Task.CompletedTask

                    let afterWrite = fixture.Storage.AfterWrite

                    fixture.Storage.AfterWrite <-
                        fun id ->
                            afterWrite id

                            if id = fixture.PublicationGrainId then
                                reserved.TrySetResult() |> ignore

                    // The caller's own call times out with the Branch's, so only the stored events say what happened.
                    try
                        let! _ = fixture.Apply()
                        ()
                    with _ ->
                        ()

                    let applyFailed () =
                        fixture.StoredEvents
                        |> Array.exists (function
                            | ApplyFailed _ -> true
                            | _ -> false)

                    let deadline = DateTime.UtcNow + gateLimit

                    while not (applyFailed ()) && DateTime.UtcNow < deadline do
                        do! Task.Delay 50

                    Assert.That(applyFailed (), Is.True, $"%A{fixture.StoredEvents}")

                    release.TrySetResult() |> ignore
                    do! reserved.Task.WaitAsync(gateLimit)
                    fixture.Storage.HoldWrite <- fun _ -> Task.CompletedTask
                    let terminal = fixture.AppliedTerminal()
                    Assert.That(fixture.Publication(), Is.EqualTo(recorded terminal.ReferenceId fixture.Earlier.ReferenceId))
                    Assert.That(writes.Value, Is.EqualTo(1))

                    let promoted = Guid.NewGuid()
                    let! next = promote fixture promoted fixture.Earlier "next"
                    Assert.That(Result.isOk next, Is.True, string next)
                    Assert.That(writes.Value, Is.EqualTo(2), "Replacing the failed reservation is the next publisher's one write.")
                    Assert.That(fixture.Publication(), Is.EqualTo(recorded promoted fixture.Earlier.ReferenceId))
                    Assert.That(fixture.AppliedEvents(), Is.Empty)
                    let! branch = fixture.Branch("after").Get "after"
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(promoted))
                }
        )

    /// Decision 34R2A: a caller lost a public Apply's reply, and a later Promote made another Promotion current. After
    /// the actors reactivate, the repeated Apply returns its recorded terminal, and the later Promotion stays current.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LostApplyReplyAfterALaterPromotionKeepsTheLaterPromotionCurrent() =
        runFixture (fun fixture ->
            task {
                // The caller never sees this reply.
                let! _ = fixture.Apply()
                let terminal = fixture.AppliedTerminal()
                let later = Guid.NewGuid()
                let! promoted = promote fixture later terminal "later"
                Assert.That(Result.isOk promoted, Is.True, string promoted)
                do! fixture.CollectIdleActivations()

                let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"
                let! retry = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "retry" "apply-reviewer")

                match retry with
                | Error error -> Assert.Fail(error.Error)
                | Ok result ->
                    Assert.That(result.ReturnValue, Does.Contain("already applied"))
                    Assert.That(string result.Properties[nameof ReferenceId], Is.EqualTo(string terminal.ReferenceId))

                Assert.That(fixture.TerminalCount, Is.EqualTo(1))
                Assert.That(fixture.Publication(), Is.EqualTo(recorded later terminal.ReferenceId))
                let! branch = fixture.Branch("after").Get "after"
                Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(later))
            })

    /// A three-step Apply stops after its first step Reference, or after its terminal Reference but before Applied is
    /// stored. From that point the set's grain stores nothing more, as when its process stops. After both actors
    /// reactivate, readers still see the earlier Promotion. A manual Apply, with a new correlation or the stopped Apply's
    /// own, resumes it (Decision 34R1A): it reuses every saved Reference ID and stores only Applied.
    [<TestCase("first Reference", "new");
      TestCase("terminal Reference", "new");
      TestCase("first Reference", "original");
      TestCase("terminal Reference", "original");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ApplyStoppedAfterAReferenceFinishesOnRetryOnceActorsReactivate(stop: string, correlation: string) =
        let fixture = Fixture.Create(ownerId, organizationId, start, threeSteps = true)

        fixture.Run(
            TimeSpan.FromSeconds 30.,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    do! stopApply fixture (stop = "first Reference")

                    let setReferences () =
                        fixture.Stored
                        |> Array.filter (fun reference ->
                            reference.Links
                            |> Seq.contains (ReferenceLinkType.IncludedInPromotionSet fixture.AppliedSetId))

                    let firstAttempt =
                        setReferences ()
                        |> Array.map (fun reference -> reference.ReferenceId)
                        |> Array.distinct

                    Assert.That(firstAttempt.Length, Is.EqualTo(if stop = "first Reference" then 1 else 3))
                    Assert.That(fixture.AppliedEvents(), Is.Empty)
                    let stoppedEvents = fixture.StoredEvents
                    Assert.That(Array.last stoppedEvents, Is.EqualTo(ApplyStarted))

                    // Collect every idle activation so the next calls load the PromotionSet and Branch from storage.
                    let loaded = ConcurrentQueue<GrainId>()
                    fixture.Storage.BeforeRead <- loaded.Enqueue
                    do! fixture.CollectIdleActivations()

                    let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "reactivated"
                    let! reloaded = set.Get "reactivated"
                    let! branch = fixture.Branch("reactivated").Get "reactivated"
                    let! latest = fixture.Branch("latest").GetLatestPromotion "latest"
                    fixture.Storage.BeforeRead <- ignore
                    Assert.That(loaded, Does.Contain(fixture.AppliedGrainId), "The PromotionSet must reload from storage.")
                    Assert.That(loaded, Does.Contain(fixture.BranchGrainId), "The Branch must reload from storage.")
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId))
                    Assert.That(latest.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId))
                    Assert.That(fixture.Queued(), Is.EqualTo([ fixture.AppliedSetId; fixture.OtherSetId ]))
                    Assert.That(reloaded.Status, Is.EqualTo(PromotionSetStatus.Running))
                    TestContext.Out.WriteLine($"stop={stop} reactivated status={reloaded.Status} references={firstAttempt.Length}")

                    let retryCorrelation = if correlation = "original" then applyCorrelation else "retry"

                    let! retry = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New retryCorrelation "apply-reviewer")
                    TestContext.Out.WriteLine($"stop={stop} retry={serialize retry}")

                    match retry with
                    | Error error -> Assert.Fail(error.Error)
                    | Ok _ -> ()

                    let! final = set.Get "final"
                    let terminal = fixture.AppliedTerminal()

                    let retried =
                        setReferences ()
                        |> Array.map (fun reference -> reference.ReferenceId)
                        |> Array.distinct

                    Assert.That(final.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That(fixture.StoredEvents, Is.EqualTo(Array.append stoppedEvents [| Applied terminal.ReferenceId |]))
                    Assert.That(retried.Length, Is.EqualTo(3), "A retry reuses each step's Reference ID.")
                    Assert.That(retried[.. firstAttempt.Length - 1], Is.EqualTo(firstAttempt))
                    let! after = fixture.Branch("after").Get "after"
                    let! afterLatest = fixture.Branch("after-latest").GetLatestPromotion "after-latest"
                    Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                    Assert.That(afterLatest.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                    Assert.That(fixture.Queued(), Is.EqualTo([ fixture.OtherSetId ]))

                    TestContext.Out.WriteLine(
                        $"stop={stop} correlation={correlation} set={fixture.AppliedSetId} terminal={terminal.ReferenceId} reloaded={loaded.Count}"
                    )
                }
        )

    /// An Apply stops after its terminal Reference, and the receiving Branch advances before the retry. The resumed Apply
    /// rechecks the receiving Promotion and recomputes against the newer one (Decision 34D). It then starts again and
    /// publishes a new terminal based on the newer Promotion; the old terminal stays only as history. First, optionally, a
    /// request older than the newer Promotion is refused and ends the stopped Apply with ApplyFailed. Or the recompute's
    /// first write has an unknown outcome, and that turn writes nothing more: a lost write leaves the stopped Apply to resume,
    /// and a lost reply leaves an interrupted Recompute, which RestartRecompute recovers rather than Apply.
    [<TestCase("none");
      TestCase("newer");
      TestCase("lost write");
      TestCase("lost reply");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.StoppedApplyRecomputesAgainstANewerReceivingPromotion(first: string) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.Overlap <- true

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    do! stopApply fixture false
                    let stale = fixture.AppliedTerminal()
                    let stoppedEvents = fixture.StoredEvents

                    let! before =
                        (Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "before").Get "before"

                    do! fixture.CollectIdleActivations()

                    // A newer Promotion with the earlier tree, so the set's steps can be computed against it.
                    let later = fixture.AdvanceBranch()
                    let earlierRoot = fixture.Versions[fixture.Earlier.DirectoryId].DirectoryVersion

                    let laterRoot =
                        DirectoryVersion(
                            DirectoryVersionId = later.DirectoryId,
                            RepositoryId = fixture.RepositoryId,
                            RelativePath = Grace.Shared.Constants.RootDirectoryPath,
                            Sha256Hash = later.Sha256Hash,
                            Blake3Hash = later.Blake3Hash
                        )

                    laterRoot.Files.AddRange earlierRoot.Files
                    fixture.Versions[later.DirectoryId] <- { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = laterRoot }
                    do! fixture.Branch("advance").MarkForRecompute "advance"
                    let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"
                    let! reloaded = set.Get "reloaded"
                    Assert.That(reloaded.Status, Is.EqualTo(PromotionSetStatus.Running))
                    let laterRequest label = { EventMetadata.New label "apply-reviewer" with Timestamp = later.CreatedAt.Plus(Duration.FromSeconds 1L) }

                    /// The final Apply, against the newer Promotion: it recomputes, starts once and publishes a new terminal.
                    let finishRetry () =
                        task {
                            let! retry = set.Handle (PromotionSetCommand.Apply([], Option.None)) (laterRequest "retry")

                            match retry with
                            | Error error -> Assert.Fail(error.Error)
                            | Ok _ -> ()

                            let! final = set.Get "final"
                            let applied = fixture.AppliedEvents() |> Seq.exactlyOne

                            let terminal =
                                match applied.Event with
                                | Applied id -> fixture.Stored |> Array.find (fun reference -> reference.ReferenceId = id)
                                | other -> failwith $"Expected Applied, not {other}"

                            let retried = fixture.StoredEvents |> Array.skip stoppedEvents.Length

                            Assert.That(final.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                            Assert.That(final.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some later.ReferenceId))
                            Assert.That(final.StepsComputationAttempt, Is.GreaterThan(before.StepsComputationAttempt))
                            Assert.That(terminal.ReferenceId, Is.Not.EqualTo(stale.ReferenceId))
                            Assert.That(terminal.Links, Does.Contain(ReferenceLinkType.BasedOn later.ReferenceId))

                            Assert.That(retried |> Array.filter (fun e -> e = ApplyStarted) |> Array.length, Is.EqualTo(1), "The recomputed Apply starts once.")

                            Assert.That(Array.last retried, Is.EqualTo(Applied terminal.ReferenceId))
                            let! branch = fixture.Branch("final").Get "final"
                            let! latest = fixture.Branch("final-latest").GetLatestPromotion "final-latest"
                            Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                            Assert.That(latest.ReferenceId, Is.EqualTo(terminal.ReferenceId))

                            TestContext.Out.WriteLine(
                                $"first={first} set={fixture.AppliedSetId} stale={stale.ReferenceId} later={later.ReferenceId} terminal={terminal.ReferenceId}"
                            )
                        }

                    match first with
                    | "newer" ->
                        let! refused = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "early" "apply-reviewer")

                        let message =
                            match refused with
                            | Error error -> error.Error
                            | Ok result -> failwith $"Expected a refusal, not {result.ReturnValue}"

                        Assert.That(message, Does.Contain("newer than this request"))
                        Assert.That(fixture.StoredEvents, Is.EqualTo(Array.append stoppedEvents [| ApplyFailed message |]))
                        let! failed = set.Get "failed"
                        Assert.That(failed.Status, Is.EqualTo(PromotionSetStatus.Failed))
                    | "lost write"
                    | "lost reply" ->
                        let attempts = ref 0

                        fixture.Storage.BeforeWrite <-
                            fun id ->
                                if id = fixture.AppliedGrainId then
                                    attempts.Value <- attempts.Value + 1

                                    if first = "lost write" && attempts.Value = 1 then
                                        invalidOp "The write never reached storage."

                        if first = "lost reply" then
                            fixture.Storage.AfterWrite <-
                                fun id ->
                                    if id = fixture.AppliedGrainId && attempts.Value = 1 then
                                        invalidOp "The stored write lost its reply."

                        let! result = set.Handle (PromotionSetCommand.Apply([], Option.None)) (laterRequest "uncertain")
                        fixture.Storage.BeforeWrite <- ignore
                        fixture.Storage.AfterWrite <- ignore

                        // The caller gets the storage failure itself, not a later write's failure.
                        match result with
                        | Ok _ -> Assert.Fail("A write with an unknown outcome must fail the Apply.")
                        | Error error ->
                            Assert.That(
                                serialize error,
                                Does.Contain(
                                    if first = "lost write" then
                                        "The write never reached storage."
                                    else
                                        "The stored write lost its reply."
                                )
                            )

                        Assert.That(attempts.Value, Is.EqualTo(1), "Nothing is written after a write with an unknown outcome.")
                        let! still = set.Get "still"
                        Assert.That(still.Status, Is.EqualTo(PromotionSetStatus.Running))

                        if first = "lost write" then
                            Assert.That(fixture.StoredEvents, Is.EqualTo(stoppedEvents))
                        else
                            let stored = fixture.StoredEvents
                            Assert.That(stored.Length, Is.EqualTo(stoppedEvents.Length + 1))

                            match Array.last stored with
                            | RecomputeStarted _ -> ()
                            | other -> Assert.Fail($"Expected RecomputeStarted, not {other}")

                            Assert.That(still.StepsComputationStatus, Is.EqualTo(StepsComputationStatus.Computing))
                    | _ -> ()

                    if first <> "lost reply" then
                        do! finishRetry ()
                }
        )

    /// Approval changes between the stop and the retry, so the resumed Apply is refused. It records ApplyFailed instead of
    /// leaving the set Running, publishes nothing, and a later Apply, once approval allows it, reuses the saved References.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ResumedApplyRefusedByApprovalFailsAndCanBeAppliedLater() =
        let fixture = Fixture.Create(ownerId, organizationId, start, threeSteps = true)

        fixture.Run(
            TimeSpan.FromSeconds 30.,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    do! stopApply fixture true
                    let stoppedEvents = fixture.StoredEvents
                    let saved = fixture.Stored |> Array.map (fun reference -> reference.ReferenceId)
                    do! fixture.CollectIdleActivations()

                    // Two enabled policies now match the receiving Branch, and Apply requires exactly one.
                    let policy id =
                        { PromotionSetApprovalPolicySnapshot.Default with
                            ApprovalPolicyId = id
                            Version = 1
                            Subject = "promotion"
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = fixture.RepositoryId
                            TargetBranchId = fixture.BranchId
                            RequiredResponder = "role:ApprovalResponder"
                        }

                    fixture.ApprovalPolicies <- [ policy (Guid.NewGuid()); policy (Guid.NewGuid()) ]
                    let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"
                    let! refused = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "refused" "apply-reviewer")

                    let message =
                        match refused with
                        | Error error -> error.Error
                        | Ok result -> failwith $"Expected the approval refusal, not {result.ReturnValue}"

                    Assert.That(message, Does.Contain("Multiple enabled approval policies"))
                    let! failed = set.Get "failed"
                    Assert.That(failed.Status, Is.EqualTo(PromotionSetStatus.Failed))
                    Assert.That(fixture.StoredEvents, Is.EqualTo(Array.append stoppedEvents [| ApplyFailed message |]))
                    Assert.That(fixture.Stored |> Array.map (fun reference -> reference.ReferenceId), Is.EqualTo(saved), "A refusal publishes nothing.")
                    let! branch = fixture.Branch("refused").Get "refused"
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(fixture.Earlier.ReferenceId))
                    Assert.That(fixture.Queued(), Is.EqualTo([ fixture.AppliedSetId; fixture.OtherSetId ]))

                    fixture.ApprovalPolicies <- []
                    let! applied = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New "approved" "apply-reviewer")

                    match applied with
                    | Error error -> Assert.Fail(error.Error)
                    | Ok _ -> ()

                    let terminal = fixture.AppliedTerminal()
                    let! final = set.Get "final"
                    Assert.That(final.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                    Assert.That((fixture.AppliedEvents() |> Seq.exactlyOne).Event, Is.EqualTo(Applied terminal.ReferenceId))

                    Assert.That(
                        fixture.Stored
                        |> Array.filter (fun reference ->
                            reference.Links
                            |> Seq.contains (ReferenceLinkType.IncludedInPromotionSet fixture.AppliedSetId))
                        |> Array.map (fun reference -> reference.ReferenceId)
                        |> Array.distinct
                        |> Array.head,
                        Is.EqualTo(saved |> Array.last),
                        "The saved first step Reference ID is reused."
                    )

                    let! after = fixture.Branch("after").Get "after"
                    Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
                    TestContext.Out.WriteLine($"set={fixture.AppliedSetId} refused={message} terminal={terminal.ReferenceId}")
                }
        )

    /// The real Reference actor stores a Promotion's Created event once when an interrupted Apply resumes, under the stopped
    /// Apply's own correlation or a new one. This silo has no Service Bus, so each publication fails after the Created event
    /// is stored; that failure ends each Apply, and only what the Reference grain stores is compared.
    [<TestCase("original"); TestCase("new"); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ResumedApplyReusesTheSavedReferenceInTheRealReferenceActor(correlation: string) =
        let fixture = Fixture.Create(ownerId, organizationId, start)
        fixture.PersistPrivateReferences <- true

        fixture.Run(
            responseTimeout,
            gateLimit,
            applyCorrelation,
            fun fixture ->
                task {
                    // Stop right after ApplyStarted is stored: the set's grain stores nothing more.
                    let mutable stopped = false

                    fixture.Storage.AfterWrite <-
                        fun id ->
                            if id = fixture.AppliedGrainId then
                                stopped <- true

                    fixture.Storage.BeforeWrite <-
                        fun id ->
                            if stopped && id = fixture.AppliedGrainId then
                                invalidOp "The applying process stopped."

                    try
                        let! _ = fixture.Apply()
                        ()
                    with _ ->
                        ()

                    fixture.Storage.AfterWrite <- ignore
                    fixture.Storage.BeforeWrite <- ignore
                    Assert.That(Array.last fixture.StoredEvents, Is.EqualTo(ApplyStarted))
                    do! fixture.CollectIdleActivations()

                    let set = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy fixture.AppliedSetId fixture.RepositoryId "retry"

                    let created () =
                        fixture.StoredReferenceEvents()
                        |> Array.filter (fun e ->
                            match e.Event with
                            | ReferenceEventType.Created(id, _, _, _, _, _, _, _, _, _, _, _) -> id = fixture.TerminalPromotionId
                            | _ -> false)
                        |> Array.length

                    Assert.That(created (), Is.EqualTo(1))

                    let correlationId = if correlation = "original" then applyCorrelation else "retry"
                    let! result = set.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New correlationId "apply-reviewer")

                    match result with
                    | Ok _ -> Assert.Fail("Publication cannot succeed without Service Bus.")
                    | Error error -> Assert.That(error.Exception.Message, Does.Contain("Reference Created publication requires Azure Service Bus"), error.Error)

                    Assert.That(created (), Is.EqualTo(1), "The resumed Apply reuses the saved Created event.")
                    Assert.That(fixture.AppliedEvents(), Is.Empty)
                    TestContext.Out.WriteLine($"correlation={correlation} terminal={fixture.TerminalPromotionId} created={created ()}")
                }
        )

    /// Each Branch advance recomputes one set. The others say they are out of date until Apply recomputes them.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.BranchAdvanceRecomputesOnlyTheFirstWaitingSet() =
        let b, c, d = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        runWaiting [ b, Some []; c, Some []; d, Some [] ] (fun fixture ->
            task {
                let! before = readStepsOutOfDate fixture d
                Assert.That(before, Is.EqualTo(Some "false"), "Computed against the current Promotion.")
                let! applied = fixture.Apply()
                value applied |> ignore
                let later = [ c; d ] |> List.map fixture.History
                do! notifyAdvance fixture "notify"
                Assert.That(recomputed fixture, Is.EqualTo([| b |]))
                let history = fixture.History b

                match List.last history with
                | StepsUpdated(_, computedAgainst) -> Assert.That(computedAgainst, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
                | other -> Assert.Fail($"B was not recomputed: {other}")

                do! notifyAdvance fixture "notify"
                do! notifyAdvance fixture "another"
                Assert.That(recomputed fixture, Is.EqualTo([| b; b |]))
                Assert.That(fixture.History b, Is.EqualTo history, "A repeated notification must save nothing.")

                // The warm read must not query or save.
                let! _ = readStepsOutOfDate fixture c
                let mutable writes = 0
                fixture.Storage.BeforeWrite <- fun _ -> writes <- writes + 1
                let queries = fixture.Queries

                for id, expected in
                    [
                        b, Some "false"
                        c, Some "true"
                        d, Some "true"
                        fixture.AppliedSetId, Option.None
                    ] do
                    let! answer = readStepsOutOfDate fixture id
                    Assert.That(answer, Is.EqualTo expected, $"Set {id}")

                Assert.That(writes, Is.Zero)
                Assert.That(fixture.Queries, Is.EqualTo queries)
                fixture.Storage.BeforeWrite <- ignore
                Assert.That([ c; d ] |> List.map fixture.History, Is.EqualTo later, "Later sets must not be saved.")

                // C is still computed against the original Promotion, and Apply must build on A's.
                let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy c fixture.RepositoryId "apply-c"
                let! result = actor.Apply Option.None (EventMetadata.New "apply-c" "apply-reviewer")
                value result |> ignore
                let! branch = fixture.Branch("after-c").Get "after-c"

                Assert.That(
                    fixture.Versions[branch.LatestPromotion.DirectoryId].DirectoryVersion.Files
                    |> Seq.map (fun file -> string file.RelativePath)
                    |> Seq.sort,
                    Is.EqualTo(Seq.sort [ "a.txt"; "keep.txt"; $"{c}.txt" ])
                )

                Assert.That(
                    branch.LatestPromotion.Links,
                    Does.Contain(ReferenceLinkType.BasedOn(fixture.AppliedTerminal().ReferenceId)),
                    "Apply must recompute against the actual Branch."
                )

                let! repeat = actor.Apply Option.None (EventMetadata.New "apply-c-again" "apply-reviewer")
                Assert.That(value repeat, Does.Contain "already applied")

                Assert.That(
                    fixture.History c
                    |> List.filter (function
                        | Applied _ -> true
                        | _ -> false)
                    |> List.length,
                    Is.EqualTo 1
                )

                Assert.That(fixture.Queued(), Is.EqualTo([ b; d ]))
                do! notifyAdvance fixture "after-c"
                Assert.That(recomputed fixture, Is.EqualTo([| b |]))
                let! again = readStepsOutOfDate fixture b
                Assert.That(again, Is.EqualTo(Some "false"))
            })

    /// What stands at the front decides which one set is recomputed.
    [<TestCase("Missing");
      TestCase("Deleted");
      TestCase("Unreadable");
      TestCase("Applied");
      TestCase("Blocked");
      TestCase("Computing");
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.BranchAdvanceFindsTheFirstWaitingSet(front: string) =
        let b, c, d = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let promotion = Guid.NewGuid()

        let events =
            match front with
            | "Missing" -> Option.None
            | "Deleted" -> Some [ PromotionSetEventType.LogicalDeleted(true, "test") ]
            // An old notification replaced Succeeded, so only the Applied event shows that the set was applied.
            | "Applied" ->
                Some
                    [
                        ApplyStarted
                        Applied promotion
                        RecomputeStarted promotion
                        StepsUpdated([], promotion)
                    ]
            | "Blocked" ->
                Some
                    [
                        RecomputeStarted promotion
                        Blocked(BinaryConflictRequiresManualOverride, Option.None)
                    ]
            | "Computing" -> Some [ RecomputeStarted promotion ]
            | _ -> Some []

        runWaiting [ b, events; c, Some []; d, Some [] ] (fun fixture ->
            task {
                let! applied = fixture.Apply()
                value applied |> ignore
                let untouched = fixture.History d
                let original = fixture.History b

                if front = "Unreadable" then
                    fixture.Storage.BeforeRead <-
                        fun grain ->
                            if grain = fixture.SetGrainId b then
                                failwith "PromotionSet storage is unavailable."

                do! notifyAdvance fixture "notify"

                let expected =
                    match front with
                    | "Applied" -> [| b; c |]
                    | "Blocked"
                    | "Computing" -> [| b |]
                    | _ -> [| c |]

                Assert.That(recomputed fixture, Is.EqualTo expected)
                Assert.That(fixture.History d, Is.EqualTo untouched)

                match front with
                | "Blocked" -> Assert.That((fixture.History b).Length, Is.GreaterThan original.Length, "A blocked first set is recomputed.")
                | _ -> Assert.That(fixture.History b, Is.EqualTo original)

                Assert.That(fixture.Queued(), Is.EqualTo(if front = "Applied" then [ c; d ] else [ b; c; d ]))
            })

    /// An applied set behind a waiting set keeps its queue entry until the walk reaches it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AppliedSetFartherBackIsRemovedLaterWithoutApplyingAgain() =
        let b, stuck, d = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

        runWaiting
            [
                b, Some []
                stuck, Some [ ApplyStarted; Applied(Guid.NewGuid()) ]
                d, Some []
            ]
            (fun fixture ->
                task {
                    let! applied = fixture.Apply()
                    value applied |> ignore
                    let history = fixture.History stuck
                    do! notifyAdvance fixture "first"
                    Assert.That(recomputed fixture, Is.EqualTo([| b |]))
                    Assert.That(fixture.Queued(), Is.EqualTo([ b; stuck; d ]))

                    // Someone applies the stuck set again while it is still queued.
                    let stuckActor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy stuck fixture.RepositoryId "apply-stuck"
                    let! repeat = stuckActor.Apply Option.None (EventMetadata.New "apply-stuck" "apply-reviewer")
                    Assert.That(value repeat, Does.Contain "already applied")
                    Assert.That(fixture.History stuck, Is.EqualTo history)
                    let! unmoved = fixture.Branch("unmoved").Get "unmoved"
                    Assert.That(unmoved.LatestPromotion.ReferenceId, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))

                    let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy b fixture.RepositoryId "apply-b"
                    let! result = actor.Apply Option.None (EventMetadata.New "apply-b" "apply-reviewer")
                    value result |> ignore

                    for correlation in [ "second"; "second"; "third" ] do
                        do! notifyAdvance fixture correlation
                        Assert.That(fixture.Queued(), Is.EqualTo([ d ]))

                    Assert.That(recomputed fixture, Is.EqualTo([| stuck; d; d; d |]))
                    Assert.That(fixture.History stuck, Is.EqualTo history)
                })

    /// A failed recompute saves the newer Promotion next to steps that were computed against an older one. Those steps, and
    /// the steps of a blocked set, must get no answer.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FailedOrBlockedRecomputeGetsNoAnswer() =
        let failed, blocked = Guid.NewGuid(), Guid.NewGuid()

        runWaiting
            [
                failed, Some []
                blocked,
                Some
                    [
                        RecomputeStarted(Guid.NewGuid())
                        Blocked(BinaryConflictRequiresManualOverride, Option.None)
                    ]
            ]
            (fun fixture ->
                task {
                    let! before = readStepsOutOfDate fixture failed
                    Assert.That(before, Is.EqualTo(Some "false"), "The first computation succeeded.")
                    let! applied = fixture.Apply()
                    value applied |> ignore
                    let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy failed fixture.RepositoryId "failed"
                    let! computed = actor.Get "failed"

                    // Without the submitted files, the recompute against the newer Promotion fails.
                    fixture.Versions.TryRemove(computed.Steps[0].OriginalPromotion.DirectoryVersionId)
                    |> ignore

                    do! notifyAdvance fixture "advance"

                    match List.last (fixture.History failed) with
                    | RecomputeFailed(_, computedAgainst) -> Assert.That(computedAgainst, Is.EqualTo(fixture.AppliedTerminal().ReferenceId))
                    | other -> Assert.Fail($"The recompute did not fail: {other}")

                    let! kept = actor.Get "failed"
                    Assert.That(kept.Steps, Is.EqualTo computed.Steps, "The old steps remain.")

                    let! afterFailure = readStepsOutOfDate fixture failed
                    let! afterBlock = readStepsOutOfDate fixture blocked
                    Assert.That((afterFailure, afterBlock) = (Option.None, Option.None), Is.True, $"Failed: %A{afterFailure}. Blocked: %A{afterBlock}.")
                })

    /// An old notification can replace the Succeeded status, but Apply never recomputes an applied set. A set whose last
    /// save has an unknown outcome may be applied too.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AppliedOrUnknownOutcomeGetsNoAnswer() =
        let b, stuck = Guid.NewGuid(), Guid.NewGuid()
        let promotion = Guid.NewGuid()

        runWaiting
            [
                b, Some []
                stuck,
                Some
                    [
                        ApplyStarted
                        Applied promotion
                        RecomputeStarted promotion
                        StepsUpdated([], promotion)
                    ]
            ]
            (fun fixture ->
                task {
                    let! applied = fixture.Apply()
                    value applied |> ignore
                    let! waiting = readStepsOutOfDate fixture b
                    Assert.That(waiting, Is.EqualTo(Some "true"))
                    let! afterApply = readStepsOutOfDate fixture stuck

                    let deliver = InProcessSilo.Incoming

                    InProcessSilo.Incoming <-
                        Func<_, _>(fun context ->
                            if context.TargetId = fixture.SetGrainId b && context.MethodName = "GetOutcome" then
                                context.Result <- box (Option.None: PromotionSetOutcome option)
                                Task.CompletedTask
                            else
                                deliver.Invoke context)

                    let! unknown = readStepsOutOfDate fixture b
                    InProcessSilo.Incoming <- deliver
                    Assert.That((afterApply, unknown) = (Option.None, Option.None), Is.True, $"Applied: %A{afterApply}. Unknown outcome: %A{unknown}.")
                })

    /// A Branch that can't be read must not fail the PromotionSet read, or let it claim that the steps are current.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PromotionSetReadGivesNoAnswerWhenTheBranchCannotBeRead() =
        let b = Guid.NewGuid()

        runWaiting [ b, Some [] ] (fun fixture ->
            task {
                let deliver = InProcessSilo.Incoming

                InProcessSilo.Incoming <-
                    Func<_, _>(fun context ->
                        if context.TargetId = fixture.BranchGrainId then
                            Task.FromException(InvalidOperationException "Branch storage is unavailable.")
                        else
                            deliver.Invoke context)

                let! unknown = readStepsOutOfDate fixture b
                Assert.That(unknown, Is.EqualTo Option.None)
                InProcessSilo.Incoming <- deliver
                let! known = readStepsOutOfDate fixture b
                Assert.That(known, Is.EqualTo(Some "false"))
            })

    /// A creator's private Promotion makes that creator's private sets out of date. Apply can't build any other set on it,
    /// so those sets get no answer.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PrivatePromotionMakesOnlyItsCreatorsPrivateSetsOutOfDate() =
        let b = Guid.NewGuid()

        runWaiting [ b, Some [] ] (fun fixture ->
            task {
                let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy b fixture.RepositoryId "private"
                let! stored = actor.Get "private"


                let privateSet (creator: string) =
                    { stored with
                        Visibility = ResourceVisibility.Private
                        Ownership = ResourceOwnership.ContributorOwned
                        CreatorUserId = Some(UserId creator)
                    }

                let! before = Grace.Actors.PromotionSet.readStepsOutOfDate (privateSet "alice") "private"
                Assert.That(before, Is.EqualTo(Some false), "No private Promotion yet.")

                fixture.AddPrivatePromotion(UserId "alice")
                do! fixture.Branch("mark").MarkForRecompute "mark"
                let! branch = fixture.Branch("mark").Get "mark"
                Assert.That(branch.LatestPromotion.Visibility, Is.EqualTo ResourceVisibility.Private)

                for dto, expected in
                    [
                        privateSet "alice", Some true
                        privateSet "bob", Option.None
                        stored, Option.None
                        { stored with DeletedAt = Some start }, Option.None
                        { stored with StepsComputationStatus = StepsComputationStatus.Computing }, Option.None
                        { stored with ComputedAgainstParentTerminalPromotionReferenceId = Option.None }, Option.None
                    ] do
                    let! answer = Grace.Actors.PromotionSet.readStepsOutOfDate dto "private"
                    Assert.That(answer, Is.EqualTo expected, $"{dto.CreatorUserId} {dto.Visibility} {dto.StepsComputationStatus}")
            })

    /// Drive one seeded head. Failure of the first mark leaves a terminal Reference without an Applied event.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.QueueHeadAfterReplay(failFirstMark: bool) =
        runFixture (fun fixture ->
            task {
                /// Always resolve a fresh proxy so the next call sees the reactivated queue.
                let queue id = Grace.Actors.Extensions.ActorProxy.PromotionQueue.CreateActorProxy fixture.BranchId fixture.RepositoryId id
                let identity = "queue-test-writer"
                let mutable headReads = 0

                /// Model a single wake-up for this fixture's already computed head, outside the queue turn.
                let tick id =
                    task {
                        let! snapshot = (queue id).Get id
                        Assert.That(snapshot.TargetBranchId, Is.EqualTo(fixture.BranchId))

                        match snapshot.State, snapshot.RunningPromotionSetId, snapshot.PromotionSetIds with
                        | QueueState.Idle, Option.None, head :: _ ->
                            let actor = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy head fixture.RepositoryId id
                            let! dto = actor.Get id
                            headReads <- headReads + 1
                            Assert.That(dto.PromotionSetId, Is.EqualTo(head))
                            Assert.That(dto.RepositoryId, Is.EqualTo(fixture.RepositoryId))
                            Assert.That(dto.TargetBranchId, Is.EqualTo(fixture.BranchId))

                            if
                                dto.Status = PromotionSetStatus.Ready
                                && dto.DeletedAt.IsNone
                                && dto.StepsComputationStatus = StepsComputationStatus.Computed
                            then
                                let! result = actor.Handle (PromotionSetCommand.Apply([], Option.None)) (EventMetadata.New id identity)
                                Assert.That(Result.isOk result, Is.True, string result)
                            else
                                Assert.That(dto.Status, Is.EqualTo(PromotionSetStatus.Running))
                        | _ -> ()
                    }

                let! trim = (queue "trim").DequeueForRoute fixture.OtherSetId (EventMetadata.New "trim" identity)
                Assert.That(Result.isOk trim, Is.True)

                let! pause = (queue "pause").PauseForRoute(EventMetadata.New "pause" identity)

                Assert.That(Result.isOk pause, Is.True)
                do! fixture.ReactivateQueue()
                let! paused = (queue "paused").Get "paused"
                Assert.That(paused.State, Is.EqualTo(QueueState.Paused))
                do! tick "paused-tick"
                Assert.That(fixture.ApplyCalls, Is.Empty)
                Assert.That(fixture.TerminalCount, Is.Zero)
                Assert.That(fixture.AppliedEvents(), Is.Empty)
                Assert.That(fixture.Queued(), Is.EqualTo([ fixture.AppliedSetId ]))

                let! resume = (queue "resume").ResumeForRoute(EventMetadata.New "resume" identity)

                Assert.That(Result.isOk resume, Is.True)
                do! fixture.ReactivateQueue()
                let! resumed = (queue "resumed").Get "resumed"
                Assert.That(resumed.State, Is.EqualTo(QueueState.Idle))
                Assert.That(resumed.PromotionSetIds, Is.EqualTo([ fixture.AppliedSetId ]))

                if failFirstMark then
                    fixture.FailMark <- 1

                    try
                        do! tick "first"
                        Assert.Fail("Expected the first Branch mark to fail.")
                    with ex when ex.Message.Contains("mark failed") ->
                        ()

                    fixture.FailMark <- 0
                else
                    do! tick "first"

                Assert.That(fixture.ApplyCalls.Count, Is.EqualTo(1))
                Assert.That(fixture.Queued().Length, Is.EqualTo(if failFirstMark then 1 else 0))
                do! fixture.ReactivateQueue()
                do! tick "repeat-1"
                do! tick "repeat-2"
                Assert.That(headReads, Is.EqualTo(if failFirstMark then 3 else 1))
                Assert.That(fixture.ApplyCalls.ToArray(), Is.EqualTo([| identity |]))
                Assert.That(fixture.TerminalCount, Is.EqualTo(1))
                let terminal = fixture.AppliedTerminal()
                let applied = fixture.AppliedEvents()

                if failFirstMark then
                    Assert.That(applied, Is.Empty)
                    Assert.That(fixture.Queued(), Is.EqualTo([ fixture.AppliedSetId ]))
                else
                    Assert.That(applied.Length, Is.EqualTo(1))
                    Assert.That(applied[0].Event, Is.EqualTo(PromotionSetEventType.Applied terminal.ReferenceId))
                    Assert.That(fixture.Queued(), Is.Empty)
                    let! branch = fixture.Branch("verify").Get "verify"
                    Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))

                TestContext.Out.WriteLine(
                    $"Branch={fixture.BranchId} head={fixture.AppliedSetId} ticks=4 headReads={headReads} Apply={fixture.ApplyCalls.Count} terminal={terminal.ReferenceId} Applied={applied.Length} queued={fixture.Queued().Length} marks={fixture.MarkCount} queries={fixture.Queries}"
                )
            })

    /// Save, Assign and Apply persist Private Created events before publication fails. Only Apply includes the set.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PrivateBranchAndPromotionSetPersistReferenceOriginsBeforePublicationFails() =
        task {
            let fixture = Fixture.Create(ownerId, organizationId, start)
            fixture.PersistPrivateReferences <- true

            do!
                fixture.Run(
                    responseTimeout,
                    gateLimit,
                    applyCorrelation,
                    fun f ->
                        task {
                            Assert.That(Grace.Actors.Context.pubSubSettings.System, Is.EqualTo(GracePubSubSystem.UnknownPubSubProvider))

                            /// Require the offline publisher failure, so an unrelated command error cannot pass.
                            let assertPublicationFailure command (result: Result<_, GraceError>) =
                                match result with
                                | Ok _ -> Assert.Fail($"{command} unexpectedly succeeded")
                                | Error error ->
                                    Assert.That(
                                        error.Exception.Message,
                                        Does.Contain("Reference Created publication requires Azure Service Bus"),
                                        $"{command}: {error.Error}"
                                    )

                            let saveId = Guid.NewGuid()
                            let save = BranchCommand.Save(saveId, f.AppliedDirectoryId, "applied-sha256", "applied-blake3", "save", Option.None)
                            let! saved = (f.Branch "save").Handle save (EventMetadata.New "save" "writer")
                            assertPublicationFailure "Save" saved

                            // Apply runs before Assign: the Assign's Reference is saved even though its publication fails,
                            // so the publication record would make it current and a later Apply would be stale.
                            let! applyResult = f.Apply()
                            assertPublicationFailure "Apply" applyResult
                            Assert.That(f.AppliedEvents(), Is.Empty)

                            let assignId = Guid.NewGuid()
                            let assign = BranchCommand.Assign(assignId, f.AppliedDirectoryId, "applied-sha256", "applied-blake3", "assign")
                            let! assigned = (f.Branch "assign").Handle assign (EventMetadata.New "assign" "writer")
                            assertPublicationFailure "Assign" assigned

                            let events = f.StoredReferenceEvents()
                            Assert.That(events.Length, Is.EqualTo(3))

                            /// Inspect only the original Created event for the producer's exact ReferenceId.
                            let origin referenceId (kind: ReferenceType) =
                                let created =
                                    events
                                    |> Array.filter (fun e ->
                                        match e.Event with
                                        | ReferenceEventType.Created(id, _, _, _, _, _, _, _, _, _, _, _) -> id = referenceId
                                        | _ -> false)
                                    |> Array.exactlyOne

                                let dto = ReferenceDto.UpdateDto created ReferenceDto.Default
                                Assert.That(dto.ReferenceType, Is.EqualTo(kind))
                                Assert.That(dto.BranchId, Is.EqualTo(f.BranchId))
                                Assert.That(created.Metadata.Properties["InheritedVisibility"], Is.EqualTo(string ResourceVisibility.Private))
                                Assert.That(dto.Visibility, Is.EqualTo(ResourceVisibility.Private))

                                dto.Links
                                |> Seq.choose (function
                                    | ReferenceLinkType.IncludedInPromotionSet id -> Some id
                                    | _ -> Option.None)
                                |> Seq.toArray

                            Assert.That(origin saveId ReferenceType.Save, Is.Empty)
                            Assert.That(origin assignId ReferenceType.Promotion, Is.Empty)
                            Assert.That(origin f.TerminalPromotionId ReferenceType.Promotion, Is.EqualTo([| f.AppliedSetId |]))
                        }
                )
        }

/// Reveals one contributor's accepted private work through the real HTTP handlers and reads the result back as other
/// callers. Issue #1252, decision 7: an eligible private terminal Reference on a Public Branch of a Public Repository
/// becomes public, and nothing else does.
///
/// Real: the PromotionSet Apply, Branch.RevealReference and read handlers, the permission checks, and the Branch,
/// Reference, PromotionSet, PromotionQueue and AccessControl grains in one Orleans silo with serialized storage.
/// Substituted: the Repository and DirectoryVersion grains, and Cosmos queries, which are answered from the silo's stored
/// Reference documents. There is no broker, so this proves nothing about publication.
[<NonParallelizable>]
type ReferenceRevealSiloTests() =
    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let branchId = Guid.NewGuid()

    /// Calls one handler as `caller` and returns the status and body.
    let post (services: IServiceProvider) (caller: string) (handler: HttpHandler) parameters =
        task {
            let context = DefaultHttpContext(RequestServices = services)

            context.User <- ClaimsPrincipal(ClaimsIdentity([ Claim("grace_user_id", caller); Claim(ClaimTypes.Name, caller) ], "test"))

            context.Items[Grace.Shared.Constants.CorrelationId] <- generateCorrelationId ()

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new IO.MemoryStream(Text.Encoding.UTF8.GetBytes(serialize parameters))
            context.Response.Body <- new IO.MemoryStream()
            let! answer = Grace.Server.Unit.Tests.EntityNotFoundAnswers.run handler context
            return answer.Status, answer.Body
        }

    /// Calls one handler that must succeed and returns only its value, without the echoed request parameters.
    let read services caller handler parameters : Task<'T> =
        task {
            let! status, body = post services caller handler parameters
            Assert.That(status, Is.EqualTo(200), $"{caller}: {body}")

            return (deserialize<GraceReturnValue<'T>> body).ReturnValue
        }

    /// The Reveal route's guard and handler, composed as Startup composes them.
    let revealRoute: HttpHandler =
        Grace.Server.Branch.HiddenBranchCommandAsMissing
        >=> Grace.Server.Security.AuthorizationMiddleware.requiresAnyPermission [ Operation.BranchAdmin; Operation.BranchWrite ] (fun _ ->
            Task.FromResult(Resource.Branch(ownerId, organizationId, repositoryId, branchId)))
        >=> Grace.Server.Branch.RevealReference

    /// The author reveals their accepted terminal while another contributor's newer accepted terminal stays private. That
    /// contributor's Reveal is then stale, so their set recomputes in place against the revealed terminal; applied and
    /// revealed again, its new terminal becomes current (Decision 25A).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AuthorRevealsAcceptedTerminalWithoutDisclosingOtherPrivateWork() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
            let grains = silo.GrainFactory
            let referenceGrainId (id: ReferenceId) = grains.GetGrain<IReferenceActor>(id).GetGrainId()

            let promotionSetGrainId (id: PromotionSetId) = grains.GetGrain<IPromotionSetActor>(id).GetGrainId()

            // The Branch's current public Promotion, which both PromotionSets were computed against.
            let earlierEvents =
                (RecordedReferenceStorage.storedRow
                    { ReferenceDto.Default with
                        ReferenceId = Guid.NewGuid()
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = branchId
                        DirectoryId = Guid.NewGuid()
                        Sha256Hash = Sha256Hash "earlier-sha256"
                        Blake3Hash = Blake3Hash "earlier-blake3"
                        ReferenceType = ReferenceType.Promotion
                        ReferenceText = ReferenceText "earlier"
                        CreatedAt = getCurrentInstant().Minus(Duration.FromHours 1)
                    })
                    .State

            let earlier =
                earlierEvents
                |> Array.fold (fun dto event -> ReferenceDto.UpdateDto event dto) ReferenceDto.Default

            Assert.That(earlier.Visibility, Is.EqualTo(ResourceVisibility.Public))
            silo.Storage.Seed(referenceGrainId earlier.ReferenceId, List<ReferenceEvent>(earlierEvents))

            let branchCreated: BranchEvent =
                let metadata = EventMetadata.New "branch-created" Grace.Shared.Constants.GraceSystemUser
                metadata.Properties["basedOnReferenceDto"] <- serialize earlier

                {
                    Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "main",
                            Grace.Shared.Constants.DefaultParentBranchId,
                            earlier.ReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            [| ReferenceType.Promotion |],
                            ResourceVisibility.Public,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = metadata
                }

            silo.Storage.Seed(grains.GetGrain<IBranchActor>(branchId).GetGrainId(), List<BranchEvent>([ branchCreated ]))

            // The publication record names the earlier Promotion as current, and counts every later write to it.
            let publicationGrainId =
                GrainId.Create(Grace.Actors.Constants.StateName.BranchPublication, Grace.Actors.Branch.publicationKey repositoryId branchId)

            silo.Storage.Seed(publicationGrainId, ({ Current = earlier.ReferenceId; Base = ReferenceId.Empty }: Grace.Actors.Branch.PromotionPublication))
            let publicationWrites = ref 0

            silo.Storage.AfterWrite <-
                fun id ->
                    if id = publicationGrainId then
                        System.Threading.Interlocked.Increment(&publicationWrites.contents) |> ignore

            let publication () = silo.Storage.Stored<Grace.Actors.Branch.PromotionPublication>(publicationGrainId)

            /// Seeds one contributor's private, computed PromotionSet and names the terminal its Apply will create.
            let seedPrivateWork (creator: string) =
                let promotionSetId = Guid.NewGuid()
                let root = Guid.NewGuid()

                // The input Promotion a recompute reads, on the contributor's own Branch.
                let input =
                    (RecordedReferenceStorage.storedRow
                        { ReferenceDto.Default with
                            ReferenceId = Guid.NewGuid()
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = repositoryId
                            BranchId = Guid.NewGuid()
                            DirectoryId = root
                            Sha256Hash = Sha256Hash $"input-sha256-{creator}"
                            Blake3Hash = Blake3Hash $"input-blake3-{creator}"
                            ReferenceType = ReferenceType.Promotion
                            ReferenceText = ReferenceText $"input {creator}"
                            CreatedAt = getCurrentInstant().Minus(Duration.FromMinutes 30L)
                        })
                        .State

                let inputReference =
                    input
                    |> Array.fold (fun dto event -> ReferenceDto.UpdateDto event dto) ReferenceDto.Default

                silo.Storage.Seed(referenceGrainId inputReference.ReferenceId, List<ReferenceEvent>(input))

                let step =
                    {
                        StepId = Guid.NewGuid()
                        Order = 0
                        OriginalPromotion = { BranchId = inputReference.BranchId; ReferenceId = inputReference.ReferenceId; DirectoryVersionId = root }
                        OriginalBasePromotionReferenceId = earlier.ReferenceId
                        OriginalBaseDirectoryVersionId = earlier.DirectoryId
                        ComputedAgainstBaseDirectoryVersionId = earlier.DirectoryId
                        AppliedDirectoryVersionId = root
                        ConflictSummaryArtifactId = Option.None
                        ConflictStatus = StepConflictStatus.NoConflicts
                    }

                let stored event : Grace.Actors.PromotionSet.StoredPromotionSetEvent =
                    {
                        Event = event
                        RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                        BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                        Metadata = EventMetadata.New (generateCorrelationId ()) creator
                    }

                silo.Storage.Seed(
                    promotionSetGrainId promotionSetId,
                    List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>(
                        [
                            stored (
                                PromotionSetEventType.Created(
                                    promotionSetId,
                                    ownerId,
                                    organizationId,
                                    repositoryId,
                                    branchId,
                                    ResourceVisibility.Private,
                                    ResourceOwnership.ContributorOwned,
                                    Some(UserId creator)
                                )
                            )
                            stored (PromotionSetEventType.StepsUpdated([ step ], earlier.ReferenceId))
                        ]
                    )
                )

                {|
                    PromotionSetId = promotionSetId
                    Root = root
                    TerminalId = Grace.Actors.PromotionSet.buildPromotionReferenceId promotionSetId earlier.ReferenceId step true
                |}

            let named = seedPrivateWork "author"
            let unrelated = seedPrivateWork "other"

            /// One user's role on the Repository.
            let grant user role : RoleAssignment =
                {
                    Principal = { PrincipalType = PrincipalType.User; PrincipalId = user }
                    Scope = Scope.Repository(ownerId, organizationId, repositoryId)
                    RoleId = role
                    Source = "test"
                    SourceDetail = Option.None
                    CreatedAt = getCurrentInstant ()
                }

            // An access list needs a stored document at every scope: its state has no parameterless constructor.
            for scope, assignments in
                [
                    Scope.System, []
                    Scope.Owner ownerId, []
                    Scope.Organization(ownerId, organizationId), []
                    Scope.Repository(ownerId, organizationId, repositoryId),
                    [
                        grant "author" "RepositoryContributor"
                        grant "other" "RepositoryContributor"
                        grant "reviewer" "RepositoryAdmin"
                        grant "reader" "RepositoryReader"
                    ]
                    Scope.Branch(ownerId, organizationId, repositoryId, branchId), []
                ] do
                let state: Grace.Actors.AccessControl.AccessControlState = { Assignments = assignments }

                silo.Storage.Seed(grains.GetGrain<IAccessControlActor>(Grace.Actors.AccessControl.getScopeKey scope).GetGrainId(), state)

            // Apply asks for broker acceptance of each Created event. Without a broker, take the actor's best-effort path.
            InProcessSilo.Incoming <-
                Func<_, _>(fun context ->
                    if context.Grain :? IReferenceActor && context.MethodName = "Handle" then
                        (context.Request.GetArgument(1) :?> EventMetadata)
                            .Properties.Remove(Grace.Actors.Reference.ReferenceCreatedRequiresBrokerAcceptanceProperty)
                        |> ignore

                    context.Invoke())

            let turns name = SimulatedGrainTurns(name, TimeSpan.FromSeconds 30.0)

            /// Identifies one substituted grain to the Orleans helpers that log it.
            let grainId (grainType: string) (key: Guid) = GrainId.Create(GrainType.Create grainType, GrainIdKeyExtensions.CreateGuidKey key)

            /// A complete one-directory root.
            let directoryGrain (id: DirectoryVersionId) =
                let root =
                    { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with
                        DirectoryVersion =
                            DirectoryVersion(
                                DirectoryVersionId = id,
                                RepositoryId = repositoryId,
                                RelativePath = Grace.Shared.Constants.RootDirectoryPath,
                                Sha256Hash = Sha256Hash $"sha256-{id}",
                                Blake3Hash = Blake3Hash $"blake3-{id}"
                            )
                    }

                ActorTestHarness.dispatchProxy<IDirectoryVersionActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult root)
                    | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| root |]))
                    // A recompute saves the merged root it computed.
                    | "Handle" -> box (Task.FromResult(Ok(GraceReturnValue.Create "created" "directory-created"): GraceResult<string>))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let repositoryGrain =
                ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        box (
                            Task.FromResult
                                { Grace.Types.Repository.RepositoryDto.Default with
                                    RepositoryId = repositoryId
                                    OwnerId = ownerId
                                    OrganizationId = organizationId
                                    RepositoryType = RepositoryType.Public
                                }
                        )
                    | name -> failwith $"Unexpected Repository call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grain key ->
                    if grain = typeof<IAccessControlActor> then
                        box (grains.GetGrain<IAccessControlActor>(unbox<string> key))
                    elif grain = typeof<IDirectoryVersionActor> then
                        let id = unbox<Guid> key
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> (turns "directory") (grainId "directoryversion" id) (directoryGrain id))
                    elif grain = typeof<IRepositoryActor> then
                        box (ActorTestHarness.turnGated<IGatedRepositoryActor> (turns "repository") (grainId "repository" repositoryId) repositoryGrain)
                    elif
                        [
                            typeof<IBranchActor>
                            typeof<IReferenceActor>
                            typeof<IApprovalPoliciesActor>
                            typeof<IPromotionSetActor>
                            typeof<IPromotionQueueActor>
                        ]
                        |> List.contains grain
                    then
                        box (grains.GetGrain(grain, unbox<Guid> key))
                    else
                        failwith $"Unexpected grain {grain.Name} {key}.")

            /// Reads one Reference's committed events.
            let storedEvents id =
                silo.Storage.Stored<List<ReferenceEvent>>(referenceGrainId id)
                |> Option.map Seq.toArray
                |> Option.defaultValue Array.empty

            /// Answers the Reference queries from committed documents, newest first. Every stored Reference is a Promotion.
            let container =
                Grace.Server.Unit.Tests.RecordingReferenceContainer(fun query _ ->
                    let types = RecordedReferenceStorage.queriedTypes query

                    if
                        query.QueryText.Contains("created.BranchId")
                        && (types.Length = 0
                            || Array.contains (getDiscriminatedUnionCaseName ReferenceType.Promotion) types)
                    then
                        [
                            [| earlier.ReferenceId; named.TerminalId; unrelated.TerminalId |]
                            |> Array.map storedEvents
                            |> Array.filter (fun events -> events.Length > 0)
                            |> Array.sortByDescending (fun events -> events[0].Metadata.Timestamp)
                            |> Array.map (fun events -> box (Grace.Actors.Services.ReferenceEventValue(State = events)))
                        ]
                    else
                        [ Array.empty ])

            let approvalPolicies =
                { new Grace.Actors.IApprovalPolicySnapshotResolver with
                    member _.GetCurrentApprovalPoliciesForPromotionApply(_, _, _, _, _) = Task.FromResult([]: PromotionSetApprovalPolicySnapshot list)
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(Grace.Server.Security.GracePermissionEvaluator())
                    .AddSingleton<Grace.Server.Security.IBranchScopeRoleReader>(Grace.Server.Security.BranchScopeRoleReader())
                    .AddSingleton<Grace.Actors.IApprovalPolicySnapshotResolver>(approvalPolicies)
                    .BuildServiceProvider()

            let lookup caller (id: ReferenceId) : Task<ReferenceDto> =
                read services caller Grace.Server.Branch.GetReference (Branch.GetReferenceParameters(BranchId = string branchId, ReferenceId = string id))

            /// Everything `caller` can read about both accepted PromotionSets and the Branch.
            let observe caller =
                task {
                    let promotionSet (id: PromotionSetId) : Task<PromotionSetDto> =
                        read services caller Grace.Server.PromotionSet.Get (PromotionSet.GetPromotionSetParameters(PromotionSetId = string id))

                    let! namedReference = lookup caller named.TerminalId
                    let! unrelatedReference = lookup caller unrelated.TerminalId

                    let! (listed: ReferenceDto array) =
                        read services caller Grace.Server.Branch.GetReferences (Branch.GetReferencesParameters(BranchId = string branchId))

                    let! (branch: BranchDto) = read services caller Grace.Server.Branch.Get (Branch.GetBranchParameters(BranchId = string branchId))
                    let! namedSet = promotionSet named.PromotionSetId
                    let! unrelatedSet = promotionSet unrelated.PromotionSetId

                    return
                        {|
                            Named = namedReference
                            Unrelated = unrelatedReference
                            Listed = listed
                            Branch = branch
                            NamedSet = namedSet
                            UnrelatedSet = unrelatedSet
                        |}
                }

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let previousServices = Grace.Actors.Context.hostServiceProvider
            let previousLogger = Grace.Server.ApplicationContext.loggerFactory

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                Grace.Actors.Context.setHostServiceProvider services
                Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            // Accept the unrelated work last, so its private terminal is the Branch's newest Reference.
                            for work in [ named; unrelated ] do
                                let! status, body =
                                    post
                                        services
                                        "reviewer"
                                        Grace.Server.PromotionSet.Apply
                                        (PromotionSet.ApplyPromotionSetParameters(PromotionSetId = string work.PromotionSetId))

                                Assert.That(status, Is.EqualTo(200), body)

                            let! accepted = observe "reviewer"

                            for set, terminal in [ accepted.NamedSet, accepted.Named; accepted.UnrelatedSet, accepted.Unrelated ] do
                                Assert.That(set.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                                Assert.That(terminal.Visibility, Is.EqualTo(ResourceVisibility.Private))
                                Assert.That(terminal.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
                                Assert.That(Seq.contains (ReferenceLinkType.PromotionSetTerminal set.PromotionSetId) terminal.Links, Is.True)

                            Assert.That(accepted.Unrelated.CreatedAt, Is.GreaterThan(accepted.Named.CreatedAt))
                            Assert.That(publicationWrites.Value, Is.EqualTo(0), "A private Apply writes no publication record (Decision 34R2A).")

                            let! missing = lookup "reader" (Guid.NewGuid())
                            let! readerBefore = observe "reader"
                            let! otherBefore = observe "other"
                            Assert.That(serialize readerBefore.Named, Is.EqualTo(serialize missing))
                            Assert.That(serialize readerBefore.Unrelated, Is.EqualTo(serialize missing))
                            Assert.That(readerBefore.Branch.LatestPromotion.ReferenceId, Is.EqualTo(earlier.ReferenceId))
                            Assert.That(otherBefore.Unrelated.ReferenceId, Is.EqualTo(unrelated.TerminalId))

                            /// Every private document that Reveal must leave alone.
                            let untouched () =
                                serialize
                                    {|
                                        Unrelated = storedEvents unrelated.TerminalId
                                        Sets =
                                            [
                                                for id in [ named.PromotionSetId; unrelated.PromotionSetId ] ->
                                                    silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(promotionSetGrainId id)
                                            ]
                                    |}

                            let before = untouched ()
                            let namedBefore = storedEvents named.TerminalId

                            let! (revealed: ReferenceDto) =
                                read
                                    services
                                    "author"
                                    revealRoute
                                    (Branch.RevealReferenceParameters(
                                        BranchId = string branchId,
                                        ReferenceId = named.TerminalId,
                                        OperationId = "reveal-1252",
                                        Reason = "accepted"
                                    ))

                            Assert.That(revealed.ReferenceId, Is.EqualTo(named.TerminalId))
                            Assert.That(revealed.Visibility, Is.EqualTo(ResourceVisibility.Public))

                            let namedAfter = storedEvents named.TerminalId
                            Assert.That(namedAfter.Length, Is.EqualTo(namedBefore.Length + 1))

                            Assert.That(
                                (Array.last namedAfter).Event,
                                Is.EqualTo(
                                    ReferenceEventType.Revealed("reveal-1252", "author", "accepted", ResourceVisibility.Private, ResourceVisibility.Public)
                                )
                            )

                            Assert.That(untouched (), Is.EqualTo(before), "Reveal changed an unrelated Reference or a PromotionSet.")

                            // The reader now has the named Reference by ID, in the list and as the Branch's latest Promotion.
                            let! readerAfter = observe "reader"
                            Assert.That(readerAfter.Named.ReferenceId, Is.EqualTo(named.TerminalId))
                            Assert.That(readerAfter.Named.Visibility, Is.EqualTo(ResourceVisibility.Public))
                            Assert.That(readerAfter.Named.DirectoryId, Is.EqualTo(named.Root))

                            Assert.That(
                                readerAfter.Listed |> Array.map (fun reference -> reference.ReferenceId),
                                Is.EqualTo([| earlier.ReferenceId; named.TerminalId |])
                            )

                            Assert.That(readerAfter.Branch.LatestPromotion.ReferenceId, Is.EqualTo(named.TerminalId))

                            // Both PromotionSets stay hidden, and the unrelated terminal still reads as missing.
                            Assert.That(readerAfter.NamedSet.PromotionSetId, Is.EqualTo(PromotionSetId.Empty))
                            Assert.That(serialize readerAfter.UnrelatedSet, Is.EqualTo(serialize readerAfter.NamedSet))
                            Assert.That(serialize readerAfter.Unrelated, Is.EqualTo(serialize missing))
                            let everything = serialize readerAfter

                            for id in [ unrelated.TerminalId; unrelated.PromotionSetId; unrelated.Root ] do
                                Assert.That(everything, Does.Not.Contain(string id), "The reader learned about unrelated private work.")

                            // The unrelated contributor keeps the same private view of their own work.
                            let! otherAfter = observe "other"
                            Assert.That(serialize otherAfter.Unrelated, Is.EqualTo(serialize otherBefore.Unrelated))
                            Assert.That(serialize otherAfter.UnrelatedSet, Is.EqualTo(serialize otherBefore.UnrelatedSet))
                            Assert.That(otherAfter.NamedSet.PromotionSetId, Is.EqualTo(PromotionSetId.Empty))

                            // The Reveal published with one conditional write, based on the earlier Promotion.
                            Assert.That(publicationWrites.Value, Is.EqualTo(1))

                            Assert.That(
                                publication (),
                                Is.EqualTo(Some({ Current = named.TerminalId; Base = earlier.ReferenceId }: Grace.Actors.Branch.PromotionPublication))
                            )

                            // The unrelated terminal was computed against the earlier Promotion, which is no longer current.
                            // Its own author's Reveal is refused, and nothing is stored (Decision 34R2A).
                            let staleBefore = storedEvents unrelated.TerminalId

                            // Only a stale Reveal reopens an applied set (Decision 25A). An explicit Recompute still answers
                            // that the set was already applied, and stores nothing.
                            let storedSet () =
                                silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(promotionSetGrainId unrelated.PromotionSetId)
                                |> Option.map (fun events -> events.Count)

                            let setBefore = storedSet ()

                            let! explicitStatus, explicitBody =
                                post
                                    services
                                    "other"
                                    Grace.Server.PromotionSet.Recompute
                                    (PromotionSet.RecomputePromotionSetParameters(PromotionSetId = string unrelated.PromotionSetId))

                            Assert.That(explicitStatus, Is.EqualTo(200), explicitBody)
                            Assert.That(explicitBody, Does.Contain("already applied"))
                            Assert.That(storedSet (), Is.EqualTo(setBefore))

                            let! staleStatus, staleBody =
                                post
                                    services
                                    "other"
                                    revealRoute
                                    (Branch.RevealReferenceParameters(
                                        BranchId = string branchId,
                                        ReferenceId = unrelated.TerminalId,
                                        OperationId = "reveal-stale",
                                        Reason = "accepted"
                                    ))

                            Assert.That(staleStatus, Is.Not.EqualTo(200), staleBody)
                            Assert.That((deserialize<GraceError> staleBody).Error, Is.EqualTo(Grace.Actors.Branch.StaleTerminalReveal))
                            Assert.That(storedEvents unrelated.TerminalId, Is.EqualTo(staleBefore))
                            Assert.That(publicationWrites.Value, Is.EqualTo(1))
                            let! readerStale = observe "reader"
                            Assert.That(readerStale.Branch.LatestPromotion.ReferenceId, Is.EqualTo(named.TerminalId))

                            // Decision 25A: "Stale Reveal recomputes in the same PromotionSet against current public Promotion,
                            // no new Set." The refusal carries the recompute's answer. The same set's history keeps its first
                            // Apply, then recomputes against the revealed terminal, the Branch's current public Promotion.
                            let staleError = deserialize<GraceError> staleBody
                            Assert.That(staleError.Properties.ContainsKey "Recompute", Is.True, staleBody)

                            let setEvents (id: PromotionSetId) =
                                silo.Storage.Stored<List<Grace.Actors.PromotionSet.StoredPromotionSetEvent>>(promotionSetGrainId id)
                                |> Option.map (fun events -> events |> Seq.map (fun item -> item.Event) |> Seq.toList)
                                |> Option.defaultValue []

                            let reopenedEvents = setEvents unrelated.PromotionSetId

                            let firstApply =
                                reopenedEvents
                                |> List.findIndex (function
                                    | PromotionSetEventType.Applied id -> id = unrelated.TerminalId
                                    | _ -> false)

                            let sinceFirstApply = reopenedEvents |> List.skip (firstApply + 1)

                            Assert.That(
                                sinceFirstApply
                                |> List.exists (function
                                    | PromotionSetEventType.RecomputeStarted id -> id = named.TerminalId
                                    | _ -> false),
                                Is.True,
                                $"%A{sinceFirstApply}"
                            )

                            Assert.That(
                                sinceFirstApply
                                |> List.exists (function
                                    | PromotionSetEventType.StepsUpdated(_, id) -> id = named.TerminalId
                                    | _ -> false),
                                Is.True,
                                $"%A{sinceFirstApply}"
                            )

                            let! (reopened: PromotionSetDto) =
                                read
                                    services
                                    "other"
                                    Grace.Server.PromotionSet.Get
                                    (PromotionSet.GetPromotionSetParameters(PromotionSetId = string unrelated.PromotionSetId))

                            Assert.That(reopened.Status, Is.EqualTo(PromotionSetStatus.Ready))
                            Assert.That(reopened.ComputedAgainstParentTerminalPromotionReferenceId, Is.EqualTo(Some named.TerminalId))
                            // Validations and approvals are kept per computation, so the recomputed steps need their own.
                            Assert.That(reopened.StepsComputationAttempt, Is.GreaterThan(accepted.UnrelatedSet.StepsComputationAttempt))

                            // An interrupted private Apply saved its terminal Reference but never stored Applied. Its author's
                            // Reveal is refused until that Apply finishes, so the terminal can't become Public without also
                            // becoming the Branch's current Promotion.
                            let pending = seedPrivateWork "author"

                            let pendingEvents =
                                (RecordedReferenceStorage.storedRow
                                    { ReferenceDto.Default with
                                        ReferenceId = pending.TerminalId
                                        OwnerId = ownerId
                                        OrganizationId = organizationId
                                        RepositoryId = repositoryId
                                        BranchId = branchId
                                        DirectoryId = pending.Root
                                        Sha256Hash = Sha256Hash "pending-sha256"
                                        Blake3Hash = Blake3Hash "pending-blake3"
                                        ReferenceType = ReferenceType.Promotion
                                        ReferenceText = ReferenceText "pending"
                                        Links =
                                            [
                                                ReferenceLinkType.IncludedInPromotionSet pending.PromotionSetId
                                                ReferenceLinkType.PromotionSetTerminal pending.PromotionSetId
                                            ]
                                        CreatedAt = getCurrentInstant ()
                                    })
                                    .State

                            for key, value in
                                [
                                    "InheritedVisibility", "Private"
                                    "InheritedOwnership", "ContributorOwned"
                                    "InheritedCreatorUserId", "author"
                                ] do
                                pendingEvents[0].Metadata.Properties[ key ] <- value

                            let pendingTerminal =
                                pendingEvents
                                |> Array.fold (fun dto event -> ReferenceDto.UpdateDto event dto) ReferenceDto.Default

                            Assert.That(pendingTerminal.Visibility, Is.EqualTo(ResourceVisibility.Private))
                            silo.Storage.Seed(referenceGrainId pending.TerminalId, List<ReferenceEvent>(pendingEvents))

                            let! pendingStatus, pendingBody =
                                post
                                    services
                                    "author"
                                    revealRoute
                                    (Branch.RevealReferenceParameters(
                                        BranchId = string branchId,
                                        ReferenceId = pending.TerminalId,
                                        OperationId = "reveal-unapplied",
                                        Reason = "early"
                                    ))

                            Assert.That(pendingStatus, Is.Not.EqualTo(200), pendingBody)
                            Assert.That((deserialize<GraceError> pendingBody).Error, Is.EqualTo(Grace.Actors.Branch.UnappliedTerminalReveal))
                            Assert.That(storedEvents pending.TerminalId, Is.EqualTo(pendingEvents))
                            Assert.That(publicationWrites.Value, Is.EqualTo(1))

                            // The reopened set is applied again, privately and with no publication write, to a new terminal
                            // computed against the revealed one. Its author reveals that terminal, which becomes current in one
                            // write. The first terminal stays private and unchanged.
                            let! reapplyStatus, reapplyBody =
                                post
                                    services
                                    "reviewer"
                                    Grace.Server.PromotionSet.Apply
                                    (PromotionSet.ApplyPromotionSetParameters(PromotionSetId = string unrelated.PromotionSetId))

                            Assert.That(reapplyStatus, Is.EqualTo(200), reapplyBody)
                            Assert.That(publicationWrites.Value, Is.EqualTo(1), "A private Apply writes no publication record.")

                            let recomputedTerminal =
                                Grace.Actors.PromotionSet.buildPromotionReferenceId unrelated.PromotionSetId named.TerminalId reopened.Steps.Head true

                            Assert.That(recomputedTerminal, Is.Not.EqualTo(unrelated.TerminalId))

                            Assert.That(setEvents unrelated.PromotionSetId |> List.last, Is.EqualTo(PromotionSetEventType.Applied recomputedTerminal))

                            let! (recomputedReveal: ReferenceDto) =
                                read
                                    services
                                    "other"
                                    revealRoute
                                    (Branch.RevealReferenceParameters(
                                        BranchId = string branchId,
                                        ReferenceId = recomputedTerminal,
                                        OperationId = "reveal-recomputed",
                                        Reason = "accepted again"
                                    ))

                            Assert.That(recomputedReveal.Visibility, Is.EqualTo(ResourceVisibility.Public))
                            Assert.That(publicationWrites.Value, Is.EqualTo(2))

                            Assert.That(
                                publication (),
                                Is.EqualTo(Some({ Current = recomputedTerminal; Base = named.TerminalId }: Grace.Actors.Branch.PromotionPublication))
                            )

                            Assert.That(storedEvents unrelated.TerminalId, Is.EqualTo(staleBefore), "The first terminal stays private and unchanged.")
                            let! readerRecomputed = observe "reader"
                            Assert.That(readerRecomputed.Branch.LatestPromotion.ReferenceId, Is.EqualTo(recomputedTerminal))

                            TestContext.Out.WriteLine(
                                $"earlier={earlier.ReferenceId} revealed={named.TerminalId} events={namedBefore.Length}->{namedAfter.Length}; reader listed {readerBefore.Listed.Length}->{readerAfter.Listed.Length}, latest {readerBefore.Branch.LatestPromotion.ReferenceId}->{readerAfter.Branch.LatestPromotion.ReferenceId}; unrelated={unrelated.TerminalId} still private"
                            )
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
                Grace.Actors.Context.setHostServiceProvider previousServices
                Grace.Server.ApplicationContext.loggerFactory <- previousLogger
        }
