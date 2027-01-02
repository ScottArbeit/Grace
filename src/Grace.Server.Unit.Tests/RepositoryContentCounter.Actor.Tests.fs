namespace Grace.Server.Tests

open Grace.Types.ManifestContributionWorkflow
open Grace.Types.RepositoryContentCounter
open Grace.Actors.Interfaces
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

module RepositoryContentCounterActor = Grace.Actors.RepositoryContentCounter

/// Answers calls on an interface double built at run time, such as a grain's context, runtime, or grain factory.
type ActorTestDispatchProxy() =
    inherit DispatchProxy()

    /// Handles each call; the test that builds the double decides what every member returns.
    member val Handler: MethodInfo -> obj array -> obj = (fun _ _ -> null) with get, set

    override this.Invoke(methodInfo, arguments) = this.Handler methodInfo arguments

/// Holds one grain's stored document the way grain storage does, so every new activation reads exactly what the last
/// committed write left. `AfterCommit` runs after a write commits; throwing there models a write whose reply is lost.
type StoredGrainDocument<'T>(save: 'T -> obj, load: obj -> 'T, createEmpty: unit -> 'T) =

    /// The committed document, or `None` when nothing is stored.
    member val Document: obj option = None with get, set

    /// How many writes committed.
    member val Writes = 0 with get, set

    /// Runs after each committed write.
    member val AfterCommit: 'T -> unit = ignore with get, set

    /// Runs before each write commits; throwing there models a write that never reached storage.
    member val BeforeCommit: 'T -> unit = ignore with get, set

    /// Runs before each `ReadStateAsync` reload; throwing there models a reload that fails.
    member val BeforeRead: unit -> unit = ignore with get, set

    /// When true, each activation keeps the ETag it last read or wrote, and a write or clear succeeds only when that ETag
    /// matches the stored document's, as Cosmos grain storage's `If-Match` does. A write whose reply is lost leaves the
    /// activation's ETag stale. Off by default, where every write and clear succeeds.
    member val EnforceEtag = false with get, set

    /// The stored document's version, advanced by each committed write or clear.
    member val Version = 0L with get, set

    /// How many writes a stale ETag rejected.
    member val RejectedWrites = 0 with get, set

    /// How many clears a stale ETag rejected.
    member val RejectedClears = 0 with get, set

    /// How many clears were attempted, whether or not they succeeded.
    member val ClearAttempts = 0 with get, set

    /// How many of the next `ReadStateAsync` reloads return the document as it was before the last committed write,
    /// with that version's ETag, the way a read from a Cosmos replica that hasn't caught up does.
    member val StaleReads = 0 with get, set

    /// The document and version before the last committed write, which a stale read returns.
    member val PreviousDocument: obj option = None with get, set

    /// The version before the last committed write.
    member val PreviousVersion = 0L with get, set

    /// The stored document's ETag, or null when nothing is stored.
    member this.CurrentEtag = if this.Document.IsSome then $"v{this.Version}" else null

    /// Starts one activation's view of the stored document.
    member this.Activate() =
        let current = ref (this.Document |> Option.map load |> Option.defaultWith createEmpty)

        let etag = ref this.CurrentEtag
        let recordExists = ref this.Document.IsSome

        let staleEtag () = Orleans.Storage.InconsistentStateException("If-Match failed: the activation's ETag is stale.", this.CurrentEtag, etag.Value)

        { new IPersistentState<'T> with
            member _.State
                with get () = current.Value
                and set value = current.Value <- value

            member _.Etag =
                if this.EnforceEtag then etag.Value
                elif this.Document.IsSome then "stored"
                else null

            member _.RecordExists = if this.EnforceEtag then recordExists.Value else this.Document.IsSome

            member _.ReadStateAsync() =
                try
                    this.BeforeRead()

                    if this.StaleReads > 0 then
                        this.StaleReads <- this.StaleReads - 1

                        current.Value <- this.PreviousDocument |> Option.map load |> Option.defaultWith createEmpty

                        etag.Value <- if this.PreviousDocument.IsSome then $"v{this.PreviousVersion}" else null

                        recordExists.Value <- this.PreviousDocument.IsSome
                    else
                        current.Value <- this.Document |> Option.map load |> Option.defaultWith createEmpty

                        etag.Value <- this.CurrentEtag
                        recordExists.Value <- this.Document.IsSome

                    Task.CompletedTask
                with ex ->
                    Task.FromException ex

            member _.WriteStateAsync() =
                try
                    if this.EnforceEtag && etag.Value <> this.CurrentEtag then
                        this.RejectedWrites <- this.RejectedWrites + 1
                        raise (staleEtag ())

                    this.BeforeCommit current.Value
                    this.PreviousDocument <- this.Document
                    this.PreviousVersion <- this.Version
                    this.Document <- Some(save current.Value)
                    this.Version <- this.Version + 1L
                    this.Writes <- this.Writes + 1
                    this.AfterCommit current.Value
                    etag.Value <- this.CurrentEtag
                    recordExists.Value <- true
                    Task.CompletedTask
                with ex ->
                    Task.FromException ex

            member _.ClearStateAsync() =
                this.ClearAttempts <- this.ClearAttempts + 1

                if this.EnforceEtag && etag.Value <> this.CurrentEtag then
                    this.RejectedClears <- this.RejectedClears + 1
                    Task.FromException(staleEtag ())
                else
                    this.Document <- None
                    this.Version <- this.Version + 1L
                    current.Value <- createEmpty ()
                    etag.Value <- null
                    recordExists.Value <- false
                    Task.CompletedTask
        }

/// Simulates one Orleans grain's turns for in-process tests: calls run one at a time and never reenter, as Grace's
/// grains allow no interleaving, and a call that cannot get its turn within `timeout` fails the way an Orleans response
/// timeout does. This is simulated scheduling, not the Orleans runtime.
type SimulatedGrainTurns(name: string, timeout: TimeSpan) =
    static let currentTurn = AsyncLocal<string>()
    static let crossTurnCalls = System.Collections.Concurrent.ConcurrentQueue<string * string>()
    let gate = new SemaphoreSlim(1, 1)

    /// Every call made from inside another grain's turn, as (caller, callee).
    static member CrossTurnCalls = crossTurnCalls

    /// The grain these turns belong to.
    member _.Name = name

    /// Calls that could not get their turn in time.
    member val TimedOut = 0 with get, set

    /// Runs when a call arrives while another call holds the turn.
    member val OnContended: unit -> unit = ignore with get, set

    /// Runs `call` in its own turn, after every earlier call to this grain finished.
    member this.Run<'R>(call: Func<Task<'R>>) : Task<'R> =
        task {
            let caller = currentTurn.Value

            if not (String.IsNullOrEmpty caller) then
                crossTurnCalls.Enqueue((caller, name))

            if gate.CurrentCount = 0 then
                this.OnContended()

            let! entered = gate.WaitAsync(timeout)

            if not entered then
                this.TimedOut <- this.TimedOut + 1
                raise (TimeoutException $"{name} did not get its turn within {timeout}; the calls are waiting on each other.")

            try
                currentTurn.Value <- name
                return! call.Invoke()
            finally
                gate.Release() |> ignore
        }

    /// Runs one boxed grain call that returns `Task<'R>` in its own turn.
    static member RunBoxed<'R>(turns: SimulatedGrainTurns, invoke: Func<obj>) : Task<'R> = turns.Run<'R>(Func<Task<'R>>(fun () -> invoke.Invoke() :?> Task<'R>))

/// A reminder grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedReminderActor =
    inherit Grace.Actors.Interfaces.IReminderActor
    inherit IGrainBase

/// A DirectoryVersion grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedDirectoryVersionActor =
    inherit Grace.Actors.Interfaces.IDirectoryVersionActor
    inherit IGrainBase

/// Drives real Grace grains in process: grain identity, a grain factory, grain storage documents, and the Cosmos SDK
/// serializer that Grace's grain storage uses.
/// Keeps the records a directly constructed grain reads and writes by key, such as a Branch's publication record, in
/// memory. A write must present the stored ETag, as Cosmos storage requires. Each test sees only its own records, so
/// tests that reuse fixed IDs don't share them.
type ActorTestRecordStorage() =
    let records = Dictionary<string, obj * string>()

    /// The current test's ID, or empty outside a test, as in a child process.
    static let testScope () =
        try
            TestContext.CurrentContext.Test.ID
        with _ ->
            String.Empty

    interface Orleans.Storage.IGrainStorage with
        member _.ReadStateAsync<'T>(name: string, grainId: GrainId, state: IGrainState<'T>) =
            lock records (fun () ->
                match records.TryGetValue $"{testScope ()}/{name}/{grainId}" with
                | true, (value, etag) ->
                    state.State <- unbox<'T> value
                    state.ETag <- etag
                    state.RecordExists <- true
                | _ -> state.RecordExists <- false)

            Task.CompletedTask

        member _.WriteStateAsync<'T>(name: string, grainId: GrainId, state: IGrainState<'T>) =
            lock records (fun () ->
                let key = $"{testScope ()}/{name}/{grainId}"

                let stored =
                    match records.TryGetValue key with
                    | true, (_, etag) -> etag
                    | _ -> null

                if stored <> state.ETag then
                    raise (Orleans.Storage.InconsistentStateException("The record changed.", stored, state.ETag))

                let etag = string (Guid.NewGuid())
                records[key] <- (box state.State, etag)
                state.ETag <- etag
                state.RecordExists <- true)

            Task.CompletedTask

        member _.ClearStateAsync<'T>(name: string, grainId: GrainId, state: IGrainState<'T>) =
            lock records (fun () ->
                records.Remove $"{testScope ()}/{name}/{grainId}" |> ignore
                state.RecordExists <- false)

            Task.CompletedTask

module ActorTestHarness =

    let private instanceMembers = BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic

    /// The services every grain constructed in a test shares, with its keyed records kept in memory. Record keys carry
    /// each test's own IDs, so tests don't see each other's records.
    let recordServices: IServiceProvider =
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
        |> fun collection ->
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddKeyedSingleton<Orleans.Storage.IGrainStorage>(
                collection,
                Grace.Shared.Constants.GraceActorStorage,
                ActorTestRecordStorage() :> Orleans.Storage.IGrainStorage
            )
        |> Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider
        :> IServiceProvider

    /// Creates an interface double whose calls all go to `handler`.
    let dispatchProxy<'T> (handler: MethodInfo -> obj array -> obj) =
        let instance = DispatchProxy.Create<'T, ActorTestDispatchProxy>()
        (box instance :?> ActorTestDispatchProxy).Handler <- handler
        instance

    /// Wraps a grain reference so every call that returns a task runs in `turns`, one at a time. `'T` is the grain
    /// interface plus `IGrainBase`, so Orleans helpers can read the grain's identity from it.
    let turnGated<'T> (turns: SimulatedGrainTurns) (grainId: GrainId) (target: obj) =
        let context =
            dispatchProxy<IGrainContext>(fun methodInfo _ ->
                match methodInfo.Name with
                | "get_GrainId" -> box grainId
                | name -> failwith $"Unexpected grain context call {name}.")

        dispatchProxy<'T>(fun methodInfo arguments ->
            let invoke () =
                try
                    methodInfo.Invoke(target, arguments)
                with :? TargetInvocationException as ex when not (isNull ex.InnerException) ->
                    raise ex.InnerException

            let returnType = methodInfo.ReturnType

            if methodInfo.Name = "get_GrainContext" then
                box context
            elif
                returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() = typedefof<Task<_>>
            then
                typeof<SimulatedGrainTurns>
                    .GetMethod("RunBoxed")
                    .MakeGenericMethod(returnType.GetGenericArguments()[0])
                    .Invoke(null, [| box turns; box (Func<obj>(invoke)) |])
            elif returnType = typeof<Task> then
                turns.Run<unit>(
                    Func<Task<unit>>(fun () ->
                        task {
                            do! (invoke () :?> Task)
                            return ()
                        })
                )
                :> Task
                |> box
            else
                invoke ())

    /// Gives a grain constructed in a test the identity, grain factory, and idle-deactivation hook of an activation.
    let attachGrain (grain: Grain) (grainId: GrainId) (grainFactory: IGrainFactory) (onDeactivate: unit -> unit) =
        let context =
            dispatchProxy<IGrainContext>(fun methodInfo _ ->
                match methodInfo.Name with
                | "get_GrainId" -> box grainId
                | "get_ActivationServices" -> box recordServices
                | name -> failwith $"Unexpected grain context call {name}.")

        let runtime =
            dispatchProxy<IGrainRuntime>(fun methodInfo _ ->
                match methodInfo.Name with
                | "get_GrainFactory" -> box grainFactory
                | "DeactivateOnIdle" ->
                    onDeactivate ()
                    null
                | name -> failwith $"Unexpected grain runtime call {name}.")

        typeof<Grain>.GetProperty("GrainContext", instanceMembers).SetValue(grain, context)

        typeof<Grain>.GetField("<Runtime>k__BackingField", instanceMembers).SetValue(grain, runtime)

    /// Default serializer for tests of the shared domain encoding.
    let cosmosSerializer =
        Microsoft.Azure.Cosmos.CosmosClientOptions(UseSystemTextJsonSerializerWithOptions = Grace.Shared.Constants.JsonSerializerOptions).Serializer

    /// Orleans' Cosmos grain document, `GrainStateEntity<T>`: the envelope Cosmos grain storage writes and reads.
    let private grainStateEntityType (stateType: Type) =
        Type.GetType("Orleans.Persistence.Cosmos.GrainStateEntity`1, Orleans.Persistence.Cosmos", true).MakeGenericType(stateType)

    /// Writes `state` as Cosmos grain storage stores it: inside a `GrainStateEntity<'T>`, through the Cosmos serializer.
    let toCosmosGrainDocumentWith<'T> (serializer: Microsoft.Azure.Cosmos.CosmosSerializer) (state: 'T) =
        let entityType = grainStateEntityType typeof<'T>
        let entity = Activator.CreateInstance entityType

        entityType.GetProperty("Id").SetValue(entity, "repositorycontentcounter__fixture")

        entityType.GetProperty("GrainType").SetValue(entity, "repositorycontentcounter")

        entityType.GetProperty("PartitionKey").SetValue(entity, "fixture-partition")

        entityType.GetProperty("State").SetValue(entity, box state)

        use stream =
            typeof<Microsoft.Azure.Cosmos.CosmosSerializer>.GetMethod("ToStream").MakeGenericMethod(entityType).Invoke(serializer, [| entity |]) :?> Stream

        use reader = new StreamReader(stream)
        reader.ReadToEnd()

    /// Reads one stored grain document as Cosmos grain storage loads it, and returns its state. A rejected document
    /// raises the serializer's own exception.
    let fromCosmosGrainDocumentWith<'T> (serializer: Microsoft.Azure.Cosmos.CosmosSerializer) (document: string) : 'T =
        let entityType = grainStateEntityType typeof<'T>
        use stream = new MemoryStream(Encoding.UTF8.GetBytes document)

        let entity =
            try
                typeof<Microsoft.Azure.Cosmos.CosmosSerializer>.GetMethod("FromStream").MakeGenericMethod(entityType).Invoke(serializer, [| box stream |])
            with :? TargetInvocationException as ex when not (isNull ex.InnerException) ->
                raise ex.InnerException

        entityType.GetProperty("State").GetValue(entity) :?> 'T

    /// Write a document with the shared serializer.
    let toCosmosGrainDocument<'T> (state: 'T) = toCosmosGrainDocumentWith cosmosSerializer state

    /// Read a document with the shared serializer.
    let fromCosmosGrainDocument<'T> document = fromCosmosGrainDocumentWith<'T> cosmosSerializer document

    /// A stored counter document, kept as the Cosmos grain document JSON an activation would read.
    let counterDocument () =
        StoredGrainDocument<RepositoryContentCounterState>(
            (fun state -> box (toCosmosGrainDocument state)),
            (fun document -> fromCosmosGrainDocument<RepositoryContentCounterState>(unbox<string> document)),
            (fun () -> RepositoryContentCounterState())
        )

    /// The only test category that drives real grains; `InProcessGrainProcessTests` runs it in a child process.
    [<Literal>]
    let InProcessGrains = "InProcessGrains"

    /// Why the grain tests are explicit: they run only in the child process, never in the main test run.
    [<Literal>]
    let InProcessGrainsOnly = "Run only through InProcessGrainProcessTests, which gives these tests their own process."

    /// The environment the child process gets, and nothing else Grace reads. `Grace.Actors.Context` builds its blob
    /// client on first use and `Grace.Shared.AzureEnvironment` reads its settings once per process, so only a process
    /// started with these values may touch them. Local mode needs no Azure identity or credential loader, and the
    /// blob endpoint carries no key or signature: it names a loopback discard port that no test contacts.
    let inProcessGrainEnvironment =
        [
            Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment, "Local"
            Grace.Shared.Constants.EnvironmentVariables.AzureStorageConnectionString, "BlobEndpoint=http://127.0.0.1:9/grace-unit-tests;"
        ]

    /// Admits one test at a time to the process-wide actor context, whichever fixture or thread it runs on.
    let private actorContextGate = new SemaphoreSlim(1, 1)

    /// Runs `body` with the process-wide actor context pointed at this test's grains and logging to `loggerFactory`,
    /// then restores both. It refuses to run outside the child process that `InProcessGrainProcessTests` starts.
    let withActorContextLogging (grainFactory: IGrainFactory) (loggerFactory: Microsoft.Extensions.Logging.ILoggerFactory) (body: unit -> Task) =
        task {
            let inChildProcess =
                inProcessGrainEnvironment
                |> List.forall (fun (name, value) -> Environment.GetEnvironmentVariable name = value)

            if not inChildProcess then
                Assert.Fail(InProcessGrainsOnly)

            do! actorContextGate.WaitAsync()
            let previousClient = Grace.Actors.Context.orleansClient
            let previousLoggerFactory = Grace.Actors.Context.loggerFactory
            Grace.Actors.Context.setOrleansClient grainFactory
            Grace.Actors.Context.setLoggerFactory loggerFactory

            try
                do! body ()
            finally
                Grace.Actors.Context.setOrleansClient previousClient
                Grace.Actors.Context.setLoggerFactory previousLoggerFactory
                actorContextGate.Release() |> ignore
        }
        :> Task

    /// Runs `body` with the process-wide actor context pointed at this test's grains, logging nowhere.
    let withActorContext (grainFactory: IGrainFactory) (body: unit -> Task) =
        withActorContextLogging grainFactory Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance body

    /// Builds a grain factory whose `GetGrain` calls go to `resolve` with the requested interface and key.
    let grainFactory (resolve: Type -> obj -> obj) =
        dispatchProxy<IGrainFactory>(fun methodInfo arguments ->
            match methodInfo.Name, methodInfo.GetGenericArguments() with
            | "GetGrain", [| grainInterface |] -> resolve grainInterface arguments[0]
            | name, _ -> failwith $"Unexpected grain factory call {name}.")

    /// Record a name grain's string key only when the actor actually clears its mapping.
    let clearingNameGrain<'T> (key: obj) (clearMethod: string) (recordClear: string -> unit) =
        let nameKey = unbox<string> key

        dispatchProxy<'T>(fun methodInfo _ ->
            if methodInfo.Name <> clearMethod then
                failwith $"Unexpected {typeof<'T>.Name} call {methodInfo.Name}."

            recordClear nameKey
            box Task.CompletedTask)
        |> box

    /// Starts one activation of the real counter grain over a stored document.
    let activateCounter
        (document: StoredGrainDocument<RepositoryContentCounterState>)
        (recentResult: Grace.Actors.IRepositoryCounterRecentResult)
        (primaryKey: string)
        (factory: IGrainFactory)
        =
        let grain = RepositoryContentCounterActor.RepositoryContentCounterActor(document.Activate(), recentResult)
        attachGrain grain (GrainId.Create(GrainType.Create("repositorycontentcounter"), primaryKey)) factory ignore

        (grain.OnActivateAsync CancellationToken.None).GetAwaiter().GetResult()

        grain :> Grace.Actors.Interfaces.IRepositoryContentCounterActor

    /// A storage meter that accepts every pending-change hint.
    let acceptingStorageMeter () =
        dispatchProxy<Grace.Actors.Interfaces.IRepositoryStorageMeterActor>(fun methodInfo _ ->
            match methodInfo.Name with
            | "NotifyPendingChange" -> box Task.CompletedTask
            | name -> failwith $"Unexpected storage meter call {name}.")

/// Round-trips counter values through the Orleans serializer registration Grace.Server uses: generated record codecs,
/// NodaTime codecs, and the production Grace JSON fallback.
module CounterOrleansSerialization =
    open Microsoft.Extensions.DependencyInjection
    open Orleans.Serialization
    open Orleans.Serialization.NodaTime

    /// Builds the serializer services Grace.Server registers for its silo.
    let productionServices () =
        let services = ServiceCollection()

        services.AddSerializer(fun builder ->
            builder.AddAssembly(typeof<RepositoryContentCounterDto>.Assembly) |> ignore

            builder.AddAssembly(Reflection.Assembly.Load("Grace.Orleans.CodeGen")) |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidateType ->
                        not (String.IsNullOrEmpty(candidateType.Namespace))
                        && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Grace.Shared.Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        services.BuildServiceProvider()

    /// Serializes `value` and reads it back.
    let roundTrip (serviceProvider: ServiceProvider) (value: 'T) : 'T =
        let serializer = serviceProvider.GetRequiredService<Serializer<'T>>()
        serializer.Deserialize(serializer.SerializeToArray(value))

/// Covers repository Content Counter Actor behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type RepositoryContentCounterActorTests() =

    let timestamp = Instant.FromUtc(2026, 5, 24, 13, 0)
    let repositoryId = Guid.Parse("75ce5e36-25f6-4da0-afdd-ad4ad56540d5")
    let otherRepositoryId = Guid.Parse("41ff01d0-8f4c-41e7-875d-1c4f7b519c11")
    let storagePoolId = StoragePoolId "pool-main"
    let otherStoragePoolId = StoragePoolId "pool-archive"
    let manifestAddress = "manifest:blake3:alpha"
    let otherManifestAddress = "manifest:blake3:beta"

    /// Constructs metadata fixtures used by the server unit repository Content Counter Actor assertions.
    let metadata correlationId =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    let add operationId = RepositoryContentCounterCommand.AddReference(operationId, repositoryId, storagePoolId, manifestAddress, 2765L)

    let remove operationId = RepositoryContentCounterCommand.RemoveReference(operationId, repositoryId, storagePoolId, manifestAddress)

    /// Builds the repair-only command whose operation identity is bound to the full logical counter transition.
    let repairCommand currentRevision rebuiltCount =
        {
            OperationId = RepositoryContentCounterActor.repairOperationId repositoryId storagePoolId manifestAddress currentRevision rebuiltCount
            RepositoryId = repositoryId
            StoragePoolId = storagePoolId
            ManifestAddress = manifestAddress
            ExpectedRevision = currentRevision
            RebuiltCount = rebuiltCount
        }

    /// Unwraps a counter decision while preserving a useful assertion failure.
    let expectDecision result =
        match result with
        | Ok decision -> decision
        | Error error ->
            Assert.Fail($"Expected counter decision, got {error.Error}.")
            Unchecked.defaultof<RepositoryContentCounterDecision>

    /// Applies all inputs to drive the server unit repository Content Counter Actor state transition under test.
    let applyAll events dto =
        events
        |> List.fold (fun current event -> RepositoryContentCounterDto.UpdateDto timestamp event current) dto

    /// Stands in for Redis after it lost every recent result and refuses new ones.
    let unavailableRedis =
        { new Grace.Actors.IRepositoryCounterRecentResult with
            member _.TryGetAsync(_, _, _, _, _) = Task.FromResult(None)
            member _.TrySetAsync(_, _, _, _, _) = Task.FromResult false
        }

    /// Applies one command to a stored counter and returns the next stored state, failing the test on a rejection.
    let decideOn counter command =
        (RepositoryContentCounterActor.decideCommand [] counter command (metadata "corr-fixture")
         |> expectDecision)
            .Counter

    /// A saved removal can be interrupted before its workflow starts or before its last block succeeds.
    [<TestCase("unstarted")>]
    [<TestCase("in-progress")>]
    [<TestCase("library")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ResumeDecrementBeforePendingIncrement(case: string) =
        task {
            let document = ActorTestHarness.counterDocument ()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let ranges: ManifestContributionWorkflowRange array = [| { StoragePoolId = storagePoolId; ContentBlockAddress = "a" } |]
            let mutable saved = ManifestContributionWorkflowDto.Default

            let decide command =
                match Grace.Actors.ManifestContributionWorkflow.decideCommand [] saved command (metadata "workflow") with
                | Error error -> failwith error.Error
                | Ok decision -> saved <- decision.Workflow

            let start id direction revision =
                decide (ManifestContributionWorkflowCommand.Start(id, repositoryId, storagePoolId, manifestAddress, direction, ranges, revision))

            let finish id = decide (ManifestContributionWorkflowCommand.RecordRangeSucceeded(id, repositoryId, storagePoolId, manifestAddress, ranges[0]))

            let workflow =
                ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor>(fun methodInfo args ->
                    match methodInfo.Name with
                    | "Start" ->
                        start (unbox args[0]) (unbox args[4]) (unbox args[6])
                        finish "finish-A"
                        let result: GraceResult<ManifestContributionWorkflowDecision> = Ok Unchecked.defaultof<_>
                        box (Task.FromResult result)
                    | "Get" -> box (Task.FromResult saved)
                    | name -> failwith name)

            let factory =
                ActorTestHarness.grainFactory (fun kind _ ->
                    if kind = typeof<IManifestContributionWorkflowActor> then
                        box workflow
                    else
                        box (ActorTestHarness.acceptingStorageMeter ()))

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let activate () = ActorTestHarness.activateCounter document unavailableRedis key factory
                        let release () = (activate ()).RemoveTrackedReference "release-X" repositoryId storagePoolId manifestAddress (metadata "remove")
                        let save () = (activate ()).AddDirectoryVersionReference (add "A") "reference:A:fanout" ranges (metadata "save")
                        let! initial = (activate ()).Handle (add "X") (metadata "initial")
                        Assert.That(Result.isOk initial, Is.True)
                        let! first = release ()
                        Assert.That(Result.isOk first, Is.True)
                        start "first" ManifestContributionDirection.Increment 1L
                        finish "finish-X"

                        if case = "in-progress" then
                            start "remove" ManifestContributionDirection.Decrement 2L

                        if case = "library" then
                            let! library = (activate ()).AddTrackedReference "library" repositoryId storagePoolId manifestAddress 2765L (metadata "library")
                            Assert.That(Result.isError library, Is.True)

                        let! blocked = save ()
                        Assert.That(Result.isError blocked, Is.True)
                        let! retry = release ()

                        match retry with
                        | Ok { ReturnValue = RepositoryContentCounterRemoval.Removed decision } ->
                            Assert.That(decision.WasIdempotentReplay, Is.True)

                            Assert.That(
                                decision.Intents,
                                Is.EqualTo
                                    [
                                        RepositoryContentCounterIntent.DecrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, 2L)
                                    ]
                            )
                        | _ -> Assert.Fail("The earlier decrement must remain replayable.")

                        if case <> "in-progress" then
                            start "remove" ManifestContributionDirection.Decrement 2L

                        finish "finish-remove"
                        let! resumed = save ()
                        Assert.That(Result.isOk resumed, Is.True)
                        let! current = (activate ()).Get "after"
                        Assert.That(current.Count, Is.EqualTo 1L)
                        Assert.That(current.PendingFirstFanOut.IsNone, Is.True)
                    })
        }

    /// Lose the first counter reply, then retry through another activation without Redis. A failed or stale
    /// workflow must leave the original increment recoverable and prevent the next count change.
    [<TestCase("original")>]
    [<TestCase("other")>]
    [<TestCase("stale")>]
    [<TestCase("lost-clear")>]
    [<TestCase("library")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FirstFanOutSurvivesLostReply(case: string) =
        task {
            let document = ActorTestHarness.counterDocument ()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress

            let ranges: ManifestContributionWorkflowRange array =
                [|
                    for address in [ "b"; "a" ] -> { StoragePoolId = storagePoolId; ContentBlockAddress = address }
                |]

            let starts = ResizeArray<string * int64 * ManifestContributionWorkflowRange array>()
            let mutable stale = case = "stale"

            let workflow =
                ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor>(fun methodInfo args ->
                    match methodInfo.Name with
                    | "Start" ->
                        starts.Add((unbox args[0], unbox args[6], unbox args[5]))
                        box (Task.FromResult<GraceResult<ManifestContributionWorkflowDecision>>(Ok Unchecked.defaultof<_>))
                    | "Get" ->
                        let saved =
                            { ManifestContributionWorkflowDto.Default with
                                RepositoryId = repositoryId
                                StoragePoolId = storagePoolId
                                ManifestAddress = manifestAddress
                                Ranges = ranges
                                CompletedRanges =
                                    ranges
                                    |> Array.map (fun range ->
                                        {
                                            OperationId = "completed"
                                            RepositoryId = repositoryId
                                            StoragePoolId = storagePoolId
                                            ManifestAddress = manifestAddress
                                            Range = range
                                        })
                                StartOperationId = starts |> Seq.tryLast |> Option.map (fun (id, _, _) -> id)
                                CounterRevision = (if stale then 2L else 1L)
                                LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                            }

                        box (Task.FromResult saved)
                    | name -> failwith name)

            let factory =
                ActorTestHarness.grainFactory (fun kind _ ->
                    if kind = typeof<IManifestContributionWorkflowActor> then
                        box workflow
                    else
                        box (ActorTestHarness.acceptingStorageMeter ()))

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let activate () = ActorTestHarness.activateCounter document unavailableRedis key factory
                        let save id = (activate ()).AddDirectoryVersionReference (add id) $"reference:{id}:fanout" ranges (metadata "save")

                        let loseReply id =
                            task {
                                document.AfterCommit <- fun _ -> raise (TimeoutException())

                                try
                                    let! _ = save id
                                    Assert.Fail("Expected the reply to be lost after the write.")
                                with :? TimeoutException ->
                                    ()

                                document.AfterCommit <- ignore
                            }

                        do! loseReply "A"
                        let! pending = (activate ()).Get "pending"
                        Assert.That(pending.PendingFirstFanOut.Value.Change.OperationId, Is.EqualTo "A")
                        Assert.That(pending.PendingTrackedAdd.IsNone, Is.True)
                        let next = if case = "original" then "A" else "B"

                        if stale then
                            let! rejected = save next
                            Assert.That(Result.isError rejected, Is.True)
                            Assert.That(document.Writes, Is.EqualTo 1)
                            stale <- false

                        if case = "lost-clear" then
                            do! loseReply next

                        if case = "library" then
                            do!
                                Grace.Actors.LibraryUploadContent.retainManifest
                                    (activate ())
                                    workflow
                                    "library:B"
                                    repositoryId
                                    storagePoolId
                                    manifestAddress
                                    2765L
                                    ranges
                                    (metadata "library")

                            let! tracked = (activate ()).Get "library"
                            Assert.That(tracked.PendingTrackedAdd.Value.OperationId, Is.EqualTo "library:B")
                        else
                            let! saved = save next
                            Assert.That(Result.isOk saved, Is.True)
                        // A still has no link when B finished A's workflow and replaced the last counter operation.
                        let! retried = save "A"
                        Assert.That(Result.isOk retried, Is.True)
                        let! current = (activate ()).Get "after"
                        Assert.That(current.PendingFirstFanOut.IsNone, Is.True)
                        Assert.That(current.Count, Is.EqualTo(if next = "A" then 1L else 2L))
                        Assert.That(document.Writes, Is.EqualTo(if next = "A" then 2 else 3))
                        Assert.That(starts.Count, Is.EqualTo(if case = "stale" then 2 else 1))

                        for start in starts do
                            Assert.That(start, Is.EqualTo(("reference:A:fanout", 1L, ranges)))
                    })
        }

    /// Verifies repeated counter changes retain only the latest bounded completion snapshot.
    [<Test>]
    member _.RepeatedChangesRetainOnlyLatestCompletedSnapshot() =
        let addDecision =
            match RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-bounded") (metadata "corr-add-bounded") with
            | Ok decision -> decision
            | Error error ->
                Assert.Fail($"Expected bounded add to succeed, got {error.Error}.")
                Unchecked.defaultof<RepositoryContentCounterDecision>

        let removeDecision =
            match
                RepositoryContentCounterActor.decideCommand addDecision.Events addDecision.Counter (remove "op-remove-bounded") (metadata "corr-remove-bounded")
            with
            | Ok decision -> decision
            | Error error ->
                Assert.Fail($"Expected bounded remove to succeed, got {error.Error}.")
                Unchecked.defaultof<RepositoryContentCounterDecision>

        Assert.That(removeDecision.Counter.Count, Is.EqualTo(0L))
        Assert.That(removeDecision.Counter.Revision, Is.EqualTo(2L))
        Assert.That(removeDecision.Counter.LastCompletedChange.Value.OperationId, Is.EqualTo("op-remove-bounded"))
        Assert.That(removeDecision.Counter.LastCompletedChange.Value.PreviousCount, Is.EqualTo(1L))
        Assert.That(removeDecision.Counter.LastCompletedChange.Value.CurrentCount, Is.EqualTo(0L))

    /// Verifies that zero To One Emits Increment Intent And Retry Is Idempotent.
    [<Test>]
    member _.ZeroToOneEmitsIncrementIntentAndRetryIsIdempotent() =
        let first = RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-1") (metadata "corr-add-1")

        match first with
        | Ok decision ->
            Assert.That(decision.WasIdempotentReplay, Is.False)
            Assert.That(decision.Counter.ReferenceCount, Is.EqualTo(1L))
            Assert.That(decision.Counter.LifecycleState, Is.EqualTo(RepositoryContentCounterLifecycleState.Referenced))
            Assert.That(decision.Events.Length, Is.EqualTo(1))
            Assert.That(decision.Intents.Length, Is.EqualTo(1))

            Assert.That(
                decision.Intents[0],
                Is.EqualTo(RepositoryContentCounterIntent.IncrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, 1L))
            )

            let dto = applyAll decision.Events RepositoryContentCounterDto.Default
            let replay = RepositoryContentCounterActor.decideCommand decision.Events dto (add "op-add-1") (metadata "corr-add-retry")

            match replay with
            | Ok replayDecision ->
                Assert.That(replayDecision.WasIdempotentReplay, Is.True)
                Assert.That(replayDecision.Events, Is.Empty)
                Assert.That(replayDecision.Intents.Length, Is.EqualTo(1))
                Assert.That(replayDecision.Counter.ReferenceCount, Is.EqualTo(1L))
            | Error error -> Assert.Fail($"Expected add replay to be idempotent, got {error.Error}.")
        | Error error -> Assert.Fail($"Expected add to succeed, got {error.Error}.")

    /// Verifies that n To N Transitions Do Not Emit Intent And One To Zero Emits Decrement Intent.
    [<Test>]
    member _.NToNTransitionsDoNotEmitIntentAndOneToZeroEmitsDecrementIntent() =
        let first = RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-1") (metadata "corr-add-1")

        let afterFirst, firstEvents =
            match first with
            | Ok decision -> decision.Counter, decision.Events
            | Error error ->
                Assert.Fail($"Expected first add to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let second = RepositoryContentCounterActor.decideCommand firstEvents afterFirst (add "op-add-2") (metadata "corr-add-2")

        let afterSecond, secondEvents =
            match second with
            | Ok decision ->
                Assert.That(decision.Counter.ReferenceCount, Is.EqualTo(2L))
                Assert.That(decision.Intents, Is.Empty)
                decision.Counter, firstEvents @ decision.Events
            | Error error ->
                Assert.Fail($"Expected second add to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let firstRemove = RepositoryContentCounterActor.decideCommand secondEvents afterSecond (remove "op-remove-1") (metadata "corr-remove-1")

        let afterFirstRemove, removeEvents =
            match firstRemove with
            | Ok decision ->
                Assert.That(decision.Counter.ReferenceCount, Is.EqualTo(1L))
                Assert.That(decision.Counter.LifecycleState, Is.EqualTo(RepositoryContentCounterLifecycleState.Referenced))
                Assert.That(decision.Intents, Is.Empty)
                decision.Counter, secondEvents @ decision.Events
            | Error error ->
                Assert.Fail($"Expected first remove to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let finalRemove = RepositoryContentCounterActor.decideCommand removeEvents afterFirstRemove (remove "op-remove-2") (metadata "corr-remove-2")

        match finalRemove with
        | Ok decision ->
            Assert.That(decision.Counter.ReferenceCount, Is.EqualTo(0L))
            Assert.That(decision.Counter.LifecycleState, Is.EqualTo(RepositoryContentCounterLifecycleState.NotReferenced))
            Assert.That(decision.Intents.Length, Is.EqualTo(1))

            Assert.That(
                decision.Intents[0],
                Is.EqualTo(RepositoryContentCounterIntent.DecrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, 4L))
            )
        | Error error -> Assert.Fail($"Expected final remove to succeed, got {error.Error}.")

    /// Verifies that one To Zero Retry Is Idempotent Without Second Decrement Intent.
    [<Test>]
    member _.OneToZeroRetryIsIdempotentWithoutSecondDecrementIntent() =
        let addDecision = RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-1") (metadata "corr-add-1")

        let addedDto, addEvents =
            match addDecision with
            | Ok decision -> decision.Counter, decision.Events
            | Error error ->
                Assert.Fail($"Expected add to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let removeDecision = RepositoryContentCounterActor.decideCommand addEvents addedDto (remove "op-remove-1") (metadata "corr-remove-1")

        let removedDto, allEvents =
            match removeDecision with
            | Ok decision -> decision.Counter, addEvents @ decision.Events
            | Error error ->
                Assert.Fail($"Expected remove to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let replay = RepositoryContentCounterActor.decideCommand allEvents removedDto (remove "op-remove-1") (metadata "corr-remove-retry")

        match replay with
        | Ok decision ->
            Assert.That(decision.WasIdempotentReplay, Is.True)
            Assert.That(decision.Events, Is.Empty)
            Assert.That(decision.Intents.Length, Is.EqualTo(1))
            Assert.That(decision.Counter.ReferenceCount, Is.EqualTo(0L))
            Assert.That(decision.Counter.LifecycleState, Is.EqualTo(RepositoryContentCounterLifecycleState.NotReferenced))
        | Error error -> Assert.Fail($"Expected remove replay to be idempotent, got {error.Error}.")

    /// Verifies that first Write Rejects Command Target That Does Not Match Grain Key.
    [<Test>]
    member _.FirstWriteRejectsCommandTargetThatDoesNotMatchGrainKey() =
        let wrongKey = RepositoryContentCounterActor.primaryKey otherRepositoryId storagePoolId manifestAddress

        let result =
            RepositoryContentCounterActor.decideCommandForKey (Some wrongKey) [] RepositoryContentCounterDto.Default (add "op-add-1") (metadata "corr-key")

        match result with
        | Ok _ -> Assert.Fail("Expected target mismatch to reject the first write.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("RepositoryContentCounter command target does not match the grain key."))

    /// Verifies that reused Operation Id With Different Target Rejects Instead Of Replaying.
    [<Test>]
    member _.ReusedOperationIdWithDifferentTargetRejectsInsteadOfReplaying() =
        let first = RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-1") (metadata "corr-add-1")

        let afterFirst, firstEvents =
            match first with
            | Ok decision -> decision.Counter, decision.Events
            | Error error ->
                Assert.Fail($"Expected add to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let mismatchedCommand = RepositoryContentCounterCommand.AddReference("op-add-1", repositoryId, storagePoolId, otherManifestAddress, 2765L)
        let replay = RepositoryContentCounterActor.decideCommand firstEvents afterFirst mismatchedCommand (metadata "corr-add-reused")

        match replay with
        | Ok _ -> Assert.Fail("Expected reused operation id with a different target to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("RepositoryContentCounter command target does not match the initialized counter."))

    /// Verifies that reused Operation Id With Different Command Rejects Instead Of Replaying.
    [<Test>]
    member _.ReusedOperationIdWithDifferentCommandRejectsInsteadOfReplaying() =
        let first = RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-shared") (metadata "corr-add")

        let afterFirst, firstEvents =
            match first with
            | Ok decision -> decision.Counter, decision.Events
            | Error error ->
                Assert.Fail($"Expected add to succeed, got {error.Error}.")
                RepositoryContentCounterDto.Default, []

        let reused = RepositoryContentCounterActor.decideCommand firstEvents afterFirst (remove "op-shared") (metadata "corr-remove")

        match reused with
        | Ok _ -> Assert.Fail("Expected reused operation id with a different command to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("RepositoryContentCounter operation id was already used for a different command."))

    /// Verifies that primary Key And Targets Distinguish Same Manifest Address Across Storage Pools.
    [<Test>]
    member _.PrimaryKeyAndTargetsDistinguishSameManifestAddressAcrossStoragePools() =
        let defaultKey = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
        let archiveKey = RepositoryContentCounterActor.primaryKey repositoryId otherStoragePoolId manifestAddress

        Assert.That(archiveKey, Is.Not.EqualTo(defaultKey))

        let archiveAdd = RepositoryContentCounterCommand.AddReference("op-add-archive", repositoryId, otherStoragePoolId, manifestAddress, 2765L)

        let result =
            RepositoryContentCounterActor.decideCommandForKey (Some defaultKey) [] RepositoryContentCounterDto.Default archiveAdd (metadata "corr-cross-pool")

        match result with
        | Ok _ -> Assert.Fail("Expected cross-pool command on same manifest address to reject against the wrong grain key.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("RepositoryContentCounter command target does not match the grain key."))

    /// Verifies a superseded operation can replay its original zero transition from Redis without another count write.
    [<Test>]
    member _.SupersededOperationReplaysFromRecentResult() =
        task {
            let first =
                RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-first") (metadata "corr-add-first")
                |> expectDecision

            let second =
                RepositoryContentCounterActor.decideCommand [] first.Counter (add "op-add-second") (metadata "corr-add-second")
                |> expectDecision

            let recent =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, operationId, _) =
                        Task.FromResult(if operationId = "op-add-first" then first.Counter.LastCompletedChange else None)

                    member _.TrySetAsync(_, _, _, _, _) = Task.FromResult true
                }

            let mutable persisted = false

            let! result =
                RepositoryContentCounterActor.handleWithRecentResult
                    recent
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    second.Counter
                    (add "op-add-first")
                    (metadata "corr-replay-first")
                    CancellationToken.None

            match result with
            | Error error -> Assert.Fail($"Expected recent-result replay, got {error.Error}.")
            | Ok decision ->
                Assert.That(decision.WasIdempotentReplay, Is.True)
                Assert.That(decision.Intents.Length, Is.EqualTo(1))
                Assert.That(decision.Counter.Count, Is.EqualTo(2L))
                Assert.That(persisted, Is.False)
        }

    /// Verifies a cached removal replay is resolved before the current zero count can reject it as a new removal.
    [<Test>]
    member _.SupersededRemovalReplaysFromRecentResultAtCurrentZero() =
        task {
            let addedFirst =
                RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-first") (metadata "corr-add-first")
                |> expectDecision

            let removedFirst =
                RepositoryContentCounterActor.decideCommand [] addedFirst.Counter (remove "op-remove-first") (metadata "corr-remove-first")
                |> expectDecision

            let addedSecond =
                RepositoryContentCounterActor.decideCommand [] removedFirst.Counter (add "op-add-second") (metadata "corr-add-second")
                |> expectDecision

            let removedSecond =
                RepositoryContentCounterActor.decideCommand [] addedSecond.Counter (remove "op-remove-second") (metadata "corr-remove-second")
                |> expectDecision

            let recent =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, operationId, _) =
                        Task.FromResult(
                            if operationId = "op-remove-first" then
                                removedFirst.Counter.LastCompletedChange
                            else
                                None
                        )

                    member _.TrySetAsync(_, _, _, _, _) = Task.FromResult true
                }

            let mutable persisted = false

            let! result =
                RepositoryContentCounterActor.handleWithRecentResult
                    recent
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    removedSecond.Counter
                    (remove "op-remove-first")
                    (metadata "corr-replay-remove-first")
                    CancellationToken.None

            match result with
            | Error error -> Assert.Fail($"Expected recent removal replay, got {error.Error}.")
            | Ok decision ->
                Assert.That(decision.WasIdempotentReplay, Is.True)
                Assert.That(decision.Intents.Length, Is.EqualTo(1))
                Assert.That(decision.Counter.Count, Is.EqualTo(0L))
                Assert.That(persisted, Is.False)
        }

    /// #1157: Redis that has lost every result and refuses new ones never pauses or fails a removal; the counter's own
    /// pending entry carries the replay instead.
    [<Test>]
    member _.RedisFailureNeverPausesOrFailsRemoval() =
        task {
            let added =
                RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add") (metadata "corr-add")
                |> expectDecision

            let mutable persisted = Array.empty<RepositoryContentCounterDto>

            let! result =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    (fun snapshot ->
                        persisted <- Array.append persisted [| snapshot |]
                        Task.CompletedTask)
                    None
                    added.Counter
                    (remove "op-remove")
                    (metadata "corr-remove")
                    CancellationToken.None

            let decision = expectDecision result
            Assert.That(decision.WasIdempotentReplay, Is.False)
            Assert.That(decision.Counter.Count, Is.EqualTo(0L))
            Assert.That(decision.Intents, Has.Length.EqualTo(1))
            Assert.That(persisted, Is.EqualTo<RepositoryContentCounterDto array>([| decision.Counter |]))

            Assert.That(
                decision.Counter.PendingRemovals
                |> List.map (fun pending -> pending.OperationId),
                Is.EqualTo([ "op-remove" ])
            )
        }

    /// Verifies a normal add still advances when Redis misses the operation and rejects both bounded-result writes.
    [<Test>]
    member _.RedisMissAndWriteFailureDoNotDiscardNormalAdd() =
        task {
            let first =
                RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add-first") (metadata "corr-add-first")
                |> expectDecision

            let recent =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) = Task.FromResult(None)
                    member _.TrySetAsync(_, _, _, _, _) = Task.FromResult false
                }

            let mutable persisted = RepositoryContentCounterDto.Default

            let! result =
                RepositoryContentCounterActor.handleWithRecentResult
                    recent
                    (fun snapshot ->
                        persisted <- snapshot
                        Task.CompletedTask)
                    None
                    first.Counter
                    (add "op-add-second")
                    (metadata "corr-add-second")
                    CancellationToken.None

            let decision = expectDecision result
            Assert.That(decision.WasIdempotentReplay, Is.False)
            Assert.That(decision.Counter.Count, Is.EqualTo(2L))
            Assert.That(decision.Counter.Revision, Is.EqualTo(first.Counter.Revision + 1L))
            Assert.That(decision.Counter.LastCompletedChange.Value.OperationId, Is.EqualTo("op-add-second"))
            Assert.That(persisted, Is.EqualTo(decision.Counter))
        }

    /// #1157: a removal whose Redis write was lost replays from the counter's pending entry, even after another
    /// operation on the manifest has moved the counter's latest change on.
    [<Test>]
    member _.RemovalReplaysFromItsPendingEntryAfterRedisLostItsResult() =
        task {
            let added =
                RepositoryContentCounterActor.decideCommand [] RepositoryContentCounterDto.Default (add "op-add") (metadata "corr-add")
                |> expectDecision

            let mutable stored = added.Counter

            let persist snapshot =
                stored <- snapshot
                Task.CompletedTask

            let! first =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove")
                    (metadata "corr-remove")
                    CancellationToken.None

            let firstDecision = expectDecision first

            let! _ =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (add "op-add-later")
                    (metadata "corr-add-later")
                    CancellationToken.None

            let! retried =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove")
                    (metadata "corr-remove-retry")
                    CancellationToken.None

            let replay = expectDecision retried
            Assert.That(replay.WasIdempotentReplay, Is.True)
            Assert.That(replay.Events, Is.Empty)
            Assert.That(replay.Intents, Is.EqualTo(firstDecision.Intents), "The retry carries the original 1 to 0 crossing and revision.")
            Assert.That(stored.Count, Is.EqualTo(1L), "The later add counts; the removal applied once.")
        }

    /// Verifies one repair-only command replaces the positive logical count in one snapshot without physical intents.
    [<Test>]
    member _.RepairReconcilesPositiveCountInOneRevisionWithoutIntent() =
        task {
            let current =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    Count = 1L
                    Revision = 7L
                }

            let mutable persisted = Array.empty<RepositoryContentCounterDto>

            let! result =
                RepositoryContentCounterActor.handlePositiveCountRepair
                    (fun snapshot ->
                        persisted <- Array.append persisted [| snapshot |]
                        Task.CompletedTask)
                    None
                    current
                    (repairCommand 7L 4L)
                    (metadata "corr-repair")

            let decision = expectDecision result
            Assert.That(persisted, Has.Length.EqualTo(1))
            Assert.That(decision.Counter.Count, Is.EqualTo(4L))
            Assert.That(decision.Counter.Revision, Is.EqualTo(8L))
            Assert.That(decision.Events, Is.Empty)
            Assert.That(decision.Intents, Is.Empty)
            Assert.That(decision.WasIdempotentReplay, Is.False)
            Assert.That(decision.Counter.LastCompletedChange.Value.PreviousCount, Is.EqualTo(1L))
            Assert.That(decision.Counter.LastCompletedChange.Value.CurrentCount, Is.EqualTo(4L))
            Assert.That(decision.Counter.LastCompletedChange.Value.Revision, Is.EqualTo(8L))
        }

    /// Verifies a stale expected revision rejects before the repair-only snapshot write.
    [<Test>]
    member _.RepairRevisionMismatchRejectsBeforePersistence() =
        task {
            let current =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    Count = 2L
                    Revision = 8L
                }

            let mutable persisted = false

            let! result =
                RepositoryContentCounterActor.handlePositiveCountRepair
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    current
                    (repairCommand 7L 3L)
                    (metadata "corr-repair-stale")

            match result with
            | Ok _ -> Assert.Fail("Expected the stale repair revision to reject.")
            | Error error -> Assert.That(error.Error, Does.Contain("expected revision"))

            Assert.That(persisted, Is.False)
        }

    /// Verifies the actor rejects a non-positive or lower rebuilt count without changing logical state.
    [<TestCase(0L, "positive")>]
    [<TestCase(-1L, "positive")>]
    [<TestCase(1L, "must not lower")>]
    member _.RepairRejectsNonPositiveOrLowerCount(rebuiltCount, expectedMessage) =
        task {
            let current =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    Count = 2L
                    Revision = 8L
                }

            let mutable persisted = false

            let! result =
                RepositoryContentCounterActor.handlePositiveCountRepair
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    current
                    (repairCommand 8L rebuiltCount)
                    (metadata "corr-repair-invalid")

            match result with
            | Ok _ -> Assert.Fail("Expected the invalid repair command to reject.")
            | Error error -> Assert.That(error.Error, Does.Contain(expectedMessage))

            Assert.That(persisted, Is.False)
        }

    /// Verifies the actor rejects an operation identity that is not derived from the exact repair tuple and transition.
    [<Test>]
    member _.RepairRejectsNonDeterministicOperationIdentity() =
        let current =
            { RepositoryContentCounterDto.Default with
                RepositoryId = repositoryId
                StoragePoolId = storagePoolId
                ManifestAddress = manifestAddress
                Count = 2L
                Revision = 8L
            }

        let command = { repairCommand 8L 3L with OperationId = RepositoryContentCounterOperationId "not-deterministic" }

        match RepositoryContentCounterActor.decideRepairForKey None current command (metadata "corr-repair-identity") with
        | Ok _ -> Assert.Fail("Expected the non-deterministic repair operation to reject.")
        | Error error -> Assert.That(error.Error, Does.Contain("not deterministic"))

    /// Verifies the exact completed repair operation replays without a second snapshot write.
    [<Test>]
    member _.CompletedRepairReplayDoesNotPersistAgain() =
        task {
            let before =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    Count = 1L
                    Revision = 7L
                }

            let command = repairCommand 7L 4L

            let first =
                RepositoryContentCounterActor.decideRepairForKey None before command (metadata "corr-repair-first")
                |> expectDecision

            let mutable persisted = false

            let! replay =
                RepositoryContentCounterActor.handlePositiveCountRepair
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    first.Counter
                    command
                    (metadata "corr-repair-replay")

            let decision = expectDecision replay
            Assert.That(decision.WasIdempotentReplay, Is.True)
            Assert.That(decision.Counter, Is.EqualTo(first.Counter))
            Assert.That(decision.Intents, Is.Empty)
            Assert.That(persisted, Is.False)
        }

    /// Builds a counter whose pending list is full: `MaximumPendingRemovals` holders released without confirmation, and
    /// one holder still counted.
    member private _.FullCounter() =
        let mutable counter = decideOn RepositoryContentCounterDto.Default (add "op-add-kept")

        for holder in 1..MaximumPendingRemovals do
            counter <- decideOn counter (add $"op-add-{holder}")

        for holder in 1..MaximumPendingRemovals do
            counter <- decideOn counter (remove $"op-remove-{holder}")

        counter

    /// #1157: a remove retried after another operation on the same manifest, with no Redis result, replays from its
    /// pending entry and the count drops only once.
    [<Test>]
    member _.RetriedRemovalAfterAnotherOperationReplaysWithoutSecondDecrement() =
        let twoHolders = decideOn (decideOn RepositoryContentCounterDto.Default (add "op-add-a")) (add "op-add-b")
        let removed = decideOn twoHolders (remove "op-remove-a")
        let afterSave = decideOn removed (add "op-add-c")

        Assert.That(afterSave.LastCompletedChange.Value.OperationId, Is.EqualTo("op-add-c"), "Another operation took the latest-change slot.")

        let retry =
            RepositoryContentCounterActor.decideCommand [] afterSave (remove "op-remove-a") (metadata "corr-remove-retry")
            |> expectDecision

        Assert.That(retry.WasIdempotentReplay, Is.True)
        Assert.That(retry.Events, Is.Empty)
        Assert.That(retry.Intents, Is.Empty, "A 2 to 1 removal crossed nothing, and its replay says so.")
        Assert.That(retry.Counter, Is.EqualTo(afterSave), "The replay changes nothing.")
        Assert.That(retry.Counter.Count, Is.EqualTo(2L))

    /// #1157: the last remove, retried after a new save brought the manifest back, replays its original 1 to 0 crossing
    /// at its original revision, so the release workflow is re-driven, and the count is not lowered again.
    [<Test>]
    member _.RetriedLastRemovalReplaysItsOriginalCrossingAfterAnotherOperation() =
        let oneHolder = decideOn RepositoryContentCounterDto.Default (add "op-add-a")

        let removed =
            RepositoryContentCounterActor.decideCommand [] oneHolder (remove "op-remove-a") (metadata "corr-remove")
            |> expectDecision

        let afterSave = decideOn removed.Counter (add "op-add-new-save")

        let retry =
            RepositoryContentCounterActor.decideCommand [] afterSave (remove "op-remove-a") (metadata "corr-remove-retry")
            |> expectDecision

        Assert.That(
            removed.Intents,
            Is.EqualTo(
                [
                    RepositoryContentCounterIntent.DecrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, 2L)
                ]
            )
        )

        Assert.That(retry.WasIdempotentReplay, Is.True)
        Assert.That(retry.Events, Is.Empty)
        Assert.That(retry.Intents, Is.EqualTo(removed.Intents), "The replay carries the original crossing and revision.")
        Assert.That(retry.Counter.Count, Is.EqualTo(1L), "The new save still counts.")

    /// #1157: the pending entry rides in the same snapshot write as the decrement and its meter change.
    [<Test>]
    member _.RemovalWritesItsPendingEntryInTheSameSnapshotAsTheDecrement() =
        task {
            let oneHolder = decideOn RepositoryContentCounterDto.Default (add "op-add")
            let mutable writes = Array.empty<RepositoryContentCounterDto>

            let! result =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    (fun snapshot ->
                        writes <- Array.append writes [| snapshot |]
                        Task.CompletedTask)
                    None
                    oneHolder
                    (remove "op-remove")
                    (metadata "corr-remove")
                    CancellationToken.None

            let decision = expectDecision result
            Assert.That(writes, Has.Length.EqualTo(1))
            let written = writes[0]
            Assert.That(written.Count, Is.EqualTo(0L))
            let change = written.PendingMeterChanges |> List.last
            Assert.That((change.Revision, change.LogicalBytesDelta), Is.EqualTo((2L, -2765L)))

            Assert.That(written.PendingRemovals, Is.EqualTo([ decision.Counter.LastCompletedChange.Value ]))
        }

    /// #1129: a repair that brings a counter back from zero records its storage meter change with the counter's own
    /// clock in the repair's one snapshot write, never the caller's metadata time.
    [<Test>]
    member _.RepairFromZeroRecordsItsChangeWithTheCounterClock() =
        task {
            let atZero = decideOn (decideOn RepositoryContentCounterDto.Default (add "op-add")) (remove "op-remove")
            Assert.That((atZero.Count, atZero.Revision), Is.EqualTo((0L, 2L)))
            let mutable writes = Array.empty<RepositoryContentCounterDto>
            let callerMetadata = { metadata "corr-repair" with Timestamp = Instant.FromUtc(2001, 1, 1, 0, 0) }
            let before = SystemClock.Instance.GetCurrentInstant()

            let! result =
                RepositoryContentCounterActor.handlePositiveCountRepair
                    (fun snapshot ->
                        writes <- Array.append writes [| snapshot |]
                        Task.CompletedTask)
                    None
                    atZero
                    (repairCommand 2L 1L)
                    callerMetadata

            let after = SystemClock.Instance.GetCurrentInstant()
            Assert.That((expectDecision result).WasIdempotentReplay, Is.False)
            Assert.That(writes, Has.Length.EqualTo(1))
            let change = writes[0].PendingMeterChanges |> List.last
            Assert.That((change.Revision, change.LogicalBytesDelta), Is.EqualTo((3L, 2765L)))
            Assert.That(change.RecordedAt, Is.GreaterThanOrEqualTo(before))
            Assert.That(change.RecordedAt, Is.LessThanOrEqualTo(after))
        }

    /// #1157: a remove whose counter write fails leaves neither the decrement nor a pending entry, and its retry
    /// lowers the count exactly once.
    [<Test>]
    member _.RemovalThatFailsBeforeItsWriteLeavesNothingBehind() =
        task {
            let mutable stored = decideOn RepositoryContentCounterDto.Default (add "op-add")
            let before = stored
            let mutable failWrite = true
            let mutable retired = 0

            // Writes through the counter's real commit path, the way its activation does.
            let persist snapshot =
                RepositoryContentCounterActor.commitSnapshot
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
                    (fun next ->
                        if failWrite then
                            raise (TimeoutException "Cosmos write failed")

                        stored <- next
                        Task.CompletedTask)
                    (fun () -> retired <- retired + 1)
                    (fun _ -> Task.CompletedTask)
                    stored
                    snapshot

            let failed =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove")
                    (metadata "corr-remove")
                    CancellationToken.None

            let! _ = Assert.ThrowsAsync<TimeoutException>(Func<Task>(fun () -> failed :> Task))
            Assert.That(stored, Is.EqualTo(before), "No decrement, meter change, or pending entry was stored.")
            Assert.That(retired, Is.EqualTo(1))

            failWrite <- false

            let! retried =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove")
                    (metadata "corr-remove-retry")
                    CancellationToken.None

            Assert.That((expectDecision retried).WasIdempotentReplay, Is.False)
            Assert.That(stored.Count, Is.EqualTo(0L))
            Assert.That(stored.PendingRemovals, Has.Length.EqualTo(1))
        }

    /// #1157: confirming drops only that removal's pending entry and leaves the count, revision, and latest change alone.
    /// Confirming it again, confirming an unknown id, or confirming on a counter that was never initialized succeeds
    /// without a write.
    [<Test>]
    member _.ConfirmingARemovalDropsOnlyItsPendingEntryAndRepeatsChangeNothing() =
        task {
            let twoHolders = decideOn (decideOn RepositoryContentCounterDto.Default (add "op-add-a")) (add "op-add-b")
            let removed = decideOn (decideOn twoHolders (remove "op-remove-a")) (remove "op-remove-b")
            let key = Some(RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress)
            let mutable writes = Array.empty<RepositoryContentCounterDto>

            let persist snapshot =
                writes <- Array.append writes [| snapshot |]
                Task.CompletedTask

            let! confirmed = RepositoryContentCounterActor.completeRelationshipChange persist key removed "op-remove-a" (metadata "corr-confirm")
            let confirmedCounter = (expectDecision confirmed).Counter

            Assert.That(writes, Is.EqualTo<RepositoryContentCounterDto array>([| confirmedCounter |]))

            Assert.That(
                confirmedCounter.PendingRemovals
                |> List.map (fun pending -> pending.OperationId),
                Is.EqualTo([ "op-remove-b" ])
            )

            Assert.That(confirmedCounter.Count, Is.EqualTo(removed.Count))
            Assert.That(confirmedCounter.Revision, Is.EqualTo(removed.Revision))
            Assert.That(confirmedCounter.LastCompletedChange, Is.EqualTo(removed.LastCompletedChange))

            let confirmAgain counter operationId =
                task {
                    let! repeated = RepositoryContentCounterActor.completeRelationshipChange persist key counter operationId (metadata "corr-confirm-again")
                    let decision = expectDecision repeated
                    Assert.That(decision.WasIdempotentReplay, Is.True)
                    Assert.That(decision.Counter, Is.EqualTo(counter))
                }

            do! confirmAgain confirmedCounter "op-remove-a"
            do! confirmAgain confirmedCounter "op-never-seen"
            do! confirmAgain RepositoryContentCounterDto.Default "op-never-seen"

            Assert.That(writes, Has.Length.EqualTo(1), "Repeated and unknown confirmations write nothing.")
        }

    /// #1157: a new removal against a full pending list is refused before any change: the tracked path answers a typed
    /// `AtCapacity`, and a plain command is rejected as retryable.
    [<Test>]
    member this.NewRemovalAtCapacityIsRefusedBeforeAnyChange() =
        task {
            let full = this.FullCounter()
            let mutable persisted = false

            let! tracked =
                RepositoryContentCounterActor.handleTrackedRemoval
                    unavailableRedis
                    (fun _ ->
                        persisted <- true
                        Task.CompletedTask)
                    None
                    full
                    (remove "op-remove-kept")
                    (metadata "corr-remove-full")
                    CancellationToken.None

            match tracked with
            | Ok(RepositoryContentCounterRemoval.AtCapacity pendingRemovalCount) -> Assert.That(pendingRemovalCount, Is.EqualTo(MaximumPendingRemovals))
            | other -> Assert.Fail($"Expected AtCapacity, got {other}.")

            Assert.That(persisted, Is.False)

            match RepositoryContentCounterActor.decideCommand [] full (remove "op-remove-kept") (metadata "corr-remove-full-command") with
            | Ok _ -> Assert.Fail("Expected a full counter to refuse a new removal.")
            | Error error ->
                Assert.That(error.Error, Does.Contain("unconfirmed removals"))
                Assert.That(error.Properties["IsRetryable"], Is.EqualTo("true"))
        }

    /// #1157: one slot below the limit, a new removal proceeds and fills the list.
    [<Test>]
    member this.RemovalOneBelowCapacityProceeds() =
        task {
            let full = this.FullCounter()

            let oneFree =
                match RepositoryContentCounterActor.decideCompleteRelationshipChangeForKey None full "op-remove-1" (metadata "corr-confirm-one") with
                | Ok decision -> decision.Counter
                | Error error -> failwith error.Error

            let! tracked =
                RepositoryContentCounterActor.handleTrackedRemoval
                    unavailableRedis
                    (fun _ -> Task.CompletedTask)
                    None
                    oneFree
                    (remove "op-remove-kept")
                    (metadata "corr-remove-last-slot")
                    CancellationToken.None

            match tracked with
            | Ok(RepositoryContentCounterRemoval.Removed decision) ->
                Assert.That(decision.WasIdempotentReplay, Is.False)
                Assert.That(decision.Counter.Count, Is.EqualTo(0L))
                Assert.That(decision.Counter.PendingRemovals, Has.Length.EqualTo(MaximumPendingRemovals))
            | other -> Assert.Fail($"Expected the removal to proceed, got {other}.")
        }

    /// #1157: at capacity, a pending removal still replays, a confirmation still drains the list, adds still count, and a
    /// new removal proceeds once a slot is free.
    [<Test>]
    member this.ReplaysConfirmationsAndAddsContinueAtCapacity() =
        task {
            let full = this.FullCounter()
            let mutable stored = full

            let persist snapshot =
                stored <- snapshot
                Task.CompletedTask

            let! replay =
                RepositoryContentCounterActor.handleTrackedRemoval
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove-7")
                    (metadata "corr-replay-full")
                    CancellationToken.None

            match replay with
            | Ok(RepositoryContentCounterRemoval.Removed decision) -> Assert.That(decision.WasIdempotentReplay, Is.True)
            | other -> Assert.Fail($"Expected a pending removal to replay at capacity, got {other}.")

            Assert.That(stored, Is.EqualTo(full))

            let! added =
                RepositoryContentCounterActor.handleWithRecentResult
                    unavailableRedis
                    persist
                    None
                    stored
                    (add "op-add-at-capacity")
                    (metadata "corr-add-full")
                    CancellationToken.None

            Assert.That((expectDecision added).Counter.Count, Is.EqualTo(full.Count + 1L))
            Assert.That(stored.PendingRemovals, Is.EqualTo(full.PendingRemovals), "An add neither needs nor takes a slot.")

            let! confirmed = RepositoryContentCounterActor.completeRelationshipChange persist None stored "op-remove-7" (metadata "corr-confirm-full")
            expectDecision confirmed |> ignore
            Assert.That(stored.PendingRemovals, Has.Length.EqualTo(MaximumPendingRemovals - 1))

            let! drained =
                RepositoryContentCounterActor.handleTrackedRemoval
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove-kept")
                    (metadata "corr-remove-after-drain")
                    CancellationToken.None

            match drained with
            | Ok(RepositoryContentCounterRemoval.Removed decision) -> Assert.That(decision.WasIdempotentReplay, Is.False)
            | other -> Assert.Fail($"Expected a new removal after the list drained, got {other}.")

            Assert.That(stored.PendingRemovals, Has.Length.EqualTo(MaximumPendingRemovals))
        }

    /// #1157: adds are untracked as before, and the Library path's tracked add keeps, replays, and completes its own
    /// `PendingTrackedAdd` while a removal is pending.
    [<Test>]
    member _.AddsAndTrackedAddsLeavePendingRemovalsUnchanged() =
        task {
            let withPendingRemoval = decideOn (decideOn (decideOn RepositoryContentCounterDto.Default (add "op-add-a")) (add "op-add-b")) (remove "op-remove-a")
            let pendingBefore = withPendingRemoval.PendingRemovals
            let mutable stored = withPendingRemoval

            let persist snapshot =
                stored <- snapshot
                Task.CompletedTask

            let afterAdd = decideOn stored (add "op-add-c")
            Assert.That(afterAdd.PendingRemovals, Is.EqualTo(pendingBefore))
            Assert.That(afterAdd.PendingTrackedAdd, Is.EqualTo(None))

            let! tracked = RepositoryContentCounterActor.handleTrackedAdd persist None stored (add "op-library-add") (metadata "corr-library")
            let trackedDecision = expectDecision tracked
            Assert.That(stored.PendingTrackedAdd.Value.OperationId, Is.EqualTo("op-library-add"))
            Assert.That(stored.PendingRemovals, Is.EqualTo(pendingBefore))

            let! replayed = RepositoryContentCounterActor.handleTrackedAdd persist None stored (add "op-library-add") (metadata "corr-library-retry")
            Assert.That((expectDecision replayed).WasIdempotentReplay, Is.True)
            Assert.That(stored.Count, Is.EqualTo(trackedDecision.Counter.Count))

            let! completed = RepositoryContentCounterActor.completeTrackedAdd persist None stored "op-library-add" (metadata "corr-library-complete")
            expectDecision completed |> ignore
            Assert.That(stored.PendingTrackedAdd, Is.EqualTo(None))
            Assert.That(stored.PendingRemovals, Is.EqualTo(pendingBefore))
        }

    /// Applies one Library tracked add through the counter's own handler and returns its decision.
    member private _.TrackedAdd (persist: RepositoryContentCounterDto -> Task) (counter: RepositoryContentCounterDto) operationId =
        task {
            let! result = RepositoryContentCounterActor.handleTrackedAdd persist None counter (add operationId) (metadata $"corr-{operationId}")
            return expectDecision result
        }

    /// Confirms one Library tracked add through the counter's own handler.
    member private _.CompleteTracked (persist: RepositoryContentCounterDto -> Task) (counter: RepositoryContentCounterDto) operationId =
        task {
            let! result = RepositoryContentCounterActor.completeTrackedAdd persist None counter operationId (metadata $"corr-complete-{operationId}")
            expectDecision result |> ignore
        }

    /// #1159: a Library tracked add counts one Library holder, together with the count, in the one snapshot write the
    /// tracked add already makes.
    [<Test>]
    member this.LibraryTrackedAddCountsOneLibraryHolderInItsOwnSnapshotWrite() =
        task {
            let saved = decideOn RepositoryContentCounterDto.Default (add "op-save-a")
            Assert.That(saved.LibraryHolderCount, Is.EqualTo(Some 0L), "A Save add is not a Library holder.")
            let mutable writes = Array.empty<RepositoryContentCounterDto>

            let persist snapshot =
                writes <- Array.append writes [| snapshot |]
                Task.CompletedTask

            let! decision = this.TrackedAdd persist saved "op-library-a"

            Assert.That(decision.WasIdempotentReplay, Is.False)
            Assert.That(writes, Has.Length.EqualTo(1), "The Library add writes one snapshot, as before.")
            Assert.That(writes[0], Is.EqualTo(decision.Counter))
            Assert.That(writes[0].Count, Is.EqualTo(2L))
            Assert.That(writes[0].LibraryHolderCount, Is.EqualTo(Some 1L), "The subtotal rides in the count's own write.")
            Assert.That(writes[0].PendingTrackedAdd.Value.OperationId, Is.EqualTo("op-library-a"))
        }

    /// #1159: a retried Library tracked add replays and is not counted again, whether it is retried while it is still
    /// pending or after its caller confirmed it. The snapshot writes across add, retry, confirmation, and a direct retry
    /// after confirmation are exactly main's: 1, 0, 1, and 1.
    [<Test>]
    member this.RetriedLibraryTrackedAddIsNotCountedTwice() =
        task {
            let mutable stored = decideOn RepositoryContentCounterDto.Default (add "op-save-a")
            let mutable writes = 0

            let persist snapshot =
                stored <- snapshot
                writes <- writes + 1
                Task.CompletedTask

            let! _ = this.TrackedAdd persist stored "op-library-a"
            let afterAdd = stored
            Assert.That(writes, Is.EqualTo(1), "The add writes once.")

            let! pendingRetry = this.TrackedAdd persist stored "op-library-a"
            Assert.That(pendingRetry.WasIdempotentReplay, Is.True)
            Assert.That(stored, Is.EqualTo(afterAdd), "A retry while the add is pending changes nothing.")
            Assert.That(writes, Is.EqualTo(1), "A retry while the add is pending writes nothing.")

            do! this.CompleteTracked persist stored "op-library-a"
            Assert.That(writes, Is.EqualTo(2), "The confirmation writes once.")
            let afterConfirmation = stored

            let! confirmedRetry = this.TrackedAdd persist stored "op-library-a"
            Assert.That(confirmedRetry.WasIdempotentReplay, Is.True)
            // Predates #1159 and is out of its scope: a direct retry after confirmation reinstates `PendingTrackedAdd` and
            // writes it. Production never does this; the Library writes its receipt first and skips the add on retry.
            Assert.That(writes, Is.EqualTo(3), "A direct retry after confirmation writes once, as on main.")
            Assert.That(stored.Count, Is.EqualTo(afterConfirmation.Count), "The retry adds nothing to the count.")
            Assert.That(stored.Count, Is.EqualTo(2L))

            Assert.That(stored.LibraryHolderCount, Is.EqualTo(afterConfirmation.LibraryHolderCount), "The retry adds nothing to the Library holders.")

            Assert.That(stored.LibraryHolderCount, Is.EqualTo(Some 1L))
        }

    /// #1159: Save adds, Library tracked adds, their replays, and a removal interleaved on one counter keep the count and
    /// the Library subtotal exact, and only a newly applied Library add moves the subtotal.
    [<Test>]
    member this.InterleavedSaveAndLibraryAddsKeepTheCountAndTheLibrarySubtotal() =
        task {
            let mutable stored = RepositoryContentCounterDto.Default

            let persist snapshot =
                stored <- snapshot
                Task.CompletedTask

            let save operationId =
                task {
                    let! result =
                        RepositoryContentCounterActor.handleWithRecentResult
                            unavailableRedis
                            persist
                            None
                            stored
                            (add operationId)
                            (metadata $"corr-{operationId}")
                            CancellationToken.None

                    expectDecision result |> ignore
                }

            let library operationId =
                task {
                    let! _ = this.TrackedAdd persist stored operationId
                    ()
                }

            let expect (count: int64) (libraryHolders: int64) (step: string) =
                Assert.That(stored.Count, Is.EqualTo(count), $"Count after {step}.")
                Assert.That(stored.LibraryHolderCount, Is.EqualTo(Some libraryHolders), $"Library holders after {step}.")

            do! save "op-save-a"
            expect 1L 0L "the first Save add"
            do! library "op-library-a"
            expect 2L 1L "a Library add"
            do! save "op-save-b"
            expect 3L 1L "a Save add while the Library add is pending"
            do! library "op-library-a"
            expect 3L 1L "a Library retry after a Save add"
            do! this.CompleteTracked persist stored "op-library-a"
            expect 3L 1L "the Library confirmation"
            do! save "op-save-b"
            expect 3L 1L "a Save retry"
            do! library "op-library-b"
            expect 4L 2L "a second Library add"
            do! save "op-save-c"
            expect 5L 2L "a Save add after it"

            let! removal =
                RepositoryContentCounterActor.handleTrackedRemoval
                    unavailableRedis
                    persist
                    None
                    stored
                    (remove "op-remove-save-a")
                    (metadata "corr-remove")
                    CancellationToken.None

            match removal with
            | Ok(RepositoryContentCounterRemoval.Removed decision) -> Assert.That(decision.WasIdempotentReplay, Is.False)
            | other -> Assert.Fail($"Expected the removal to apply, got {other}.")

            expect 4L 2L "a DirectoryVersion removal"
        }

    /// The stored `LibraryHolderCount` of one counter, as its Cosmos grain document writes it.
    static member StoredLibraryHolderCount(counter: RepositoryContentCounterDto) =
        let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState counter))
        let state = document["State"].AsObject()

        let mutable value: JsonNode = null

        if not (state.TryGetPropertyValue("LibraryHolderCount", &value)) then "<absent>"
        elif isNull value then "null"
        else value.ToJsonString()

    /// #1159: the subtotal is written as a plain number, and an unknown one as JSON null.
    [<Test>]
    member this.LibraryHolderCountIsWrittenAsANumberAndUnknownAsNull() =
        task {
            let! decision = this.TrackedAdd (fun _ -> Task.CompletedTask) (this.StoredCounter()) "op-library-a"
            Assert.That(RepositoryContentCounterActorTests.StoredLibraryHolderCount decision.Counter, Is.EqualTo("1"))
            Assert.That(RepositoryContentCounterActorTests.StoredLibraryHolderCount RepositoryContentCounterDto.Default, Is.EqualTo("0"))

            Assert.That(RepositoryContentCounterActorTests.StoredLibraryHolderCount { decision.Counter with LibraryHolderCount = None }, Is.EqualTo("null"))
        }

    /// #1159: a counter document stored before `LibraryHolderCount` existed reads it as unknown, never as zero. A later
    /// Library add still counts in `Count` but leaves the subtotal unknown, and the document it writes keeps it unknown.
    [<Test>]
    member this.CounterStoredBeforeLibraryHolderCountReadsUnknownAndStaysUnknown() =
        task {
            let stored = this.StoredCounter()

            let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)).AsObject()

            Assert.That(document["State"].AsObject().Remove "LibraryHolderCount", Is.True)

            let loaded = (ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(document.ToJsonString())).Counter

            Assert.That(loaded.LibraryHolderCount, Is.EqualTo(None))
            Assert.That(loaded, Is.EqualTo({ stored with LibraryHolderCount = None }), "Only the missing field reads as unknown.")

            let! decision = this.TrackedAdd (fun _ -> Task.CompletedTask) loaded "op-library-a"
            Assert.That(decision.Counter.Count, Is.EqualTo(stored.Count + 1L))
            Assert.That(decision.Counter.LibraryHolderCount, Is.EqualTo(None), "An unknown subtotal never becomes a partial count.")

            Assert.That(RepositoryContentCounterActorTests.StoredLibraryHolderCount decision.Counter, Is.EqualTo("null"))

            let reloaded =
                (ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(
                    ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState decision.Counter)
                ))
                    .Counter

            Assert.That(reloaded, Is.EqualTo(decision.Counter))
        }

    /// Builds a grain factory for counter tests whose only other grain is an accepting storage meter.
    member private _.CounterGrainFactory() =
        ActorTestHarness.grainFactory (fun grainInterface _ ->
            if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryStorageMeterActor> then
                box (ActorTestHarness.acceptingStorageMeter ())
            else
                failwith $"Unexpected grain {grainInterface.Name}.")

    /// A counter with every field away from its default except `PendingRemovals`: two adds, a last change, a pending
    /// meter change, and a logical size.
    member private _.StoredCounter() = decideOn (decideOn RepositoryContentCounterDto.Default (add "op-old-add-a")) (add "op-old-add-b")

    /// The Cosmos grain document the build before `PendingRemovals` stored for `counter`: Orleans' envelope around the
    /// bare counter, without that one field.
    member private _.DocumentStoredBeforePendingRemovals(counter: RepositoryContentCounterDto) =
        let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument counter).AsObject()

        document["State"].AsObject().Remove "PendingRemovals" |> ignore

        document

    /// The counter record's fields other than `PendingRemovals` and `LibraryHolderCount`, each of which a stored
    /// document must still carry. A missing `LibraryHolderCount` reads as unknown; its own tests cover that.
    static member OtherRequiredCounterFields =
        Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(typeof<RepositoryContentCounterDto>)
        |> Array.map (fun field -> field.Name)
        |> Array.filter (fun name -> name <> "PendingRemovals" && name <> "LibraryHolderCount")

    /// Review P1: through Orleans' Cosmos grain document, `GrainStateEntity<T>`, and the Cosmos serializer with Grace's
    /// production JSON options, the counter's stored document is byte for byte what a grain holding the bare counter
    /// writes: same envelope, same `State` key, same field names and casing. A document stored before `PendingRemovals`
    /// existed loads as the same counter, and writing it back changes nothing but that field, now an empty list. An
    /// explicit empty list loads the same way.
    [<Test>]
    member this.CounterGrainDocumentChangesNothingButTheDefaultedPendingRemovals() =
        let stored = this.StoredCounter()

        Assert.That(stored.LastCompletedChange.IsSome && not stored.PendingMeterChanges.IsEmpty, Is.True)

        let written = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)
        let bareCounterDocument = ActorTestHarness.toCosmosGrainDocument stored
        Assert.That(written, Is.EqualTo(bareCounterDocument), "The stored document must be exactly the bare counter's document.")

        let writtenDocument = JsonNode.Parse written

        let stateFields =
            writtenDocument["State"].AsObject()
            |> Seq.map (fun property -> property.Key)
            |> Seq.toList

        let recordFields =
            Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(typeof<RepositoryContentCounterDto>)
            |> Array.map (fun field -> field.Name)
            |> Array.toList

        Assert.That(stateFields, Is.EqualTo(recordFields), "The state carries every record field, named and cased as declared.")

        let oldDocument = this.DocumentStoredBeforePendingRemovals stored
        let loaded = ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(oldDocument.ToJsonString())
        Assert.That(loaded.Counter, Is.EqualTo(stored), "Only the missing field may be defaulted.")

        let rewritten = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument loaded).AsObject()

        let expected = oldDocument.DeepClone().AsObject()
        expected["State"].AsObject()["PendingRemovals"] <- JsonArray()

        Assert.That(
            JsonNode.DeepEquals(rewritten, expected),
            Is.True,
            $"Writing the old document back may only add an empty PendingRemovals.{Environment.NewLine}Old: {oldDocument.ToJsonString()}{Environment.NewLine}Rewritten: {rewritten.ToJsonString()}"
        )

        let explicitEmpty = this.DocumentStoredBeforePendingRemovals stored
        explicitEmpty["State"].AsObject()["PendingRemovals"] <- JsonArray()

        Assert.That((ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(explicitEmpty.ToJsonString())).Counter, Is.EqualTo(stored))

    /// Review P1: pending removals survive a write and a read of the Cosmos grain document unchanged.
    [<Test>]
    member this.PopulatedPendingRemovalsRoundTripThroughTheCosmosGrainDocument() =
        let stored = decideOn (decideOn (this.StoredCounter()) (remove "op-pending-a")) (remove "op-pending-b")

        Assert.That(stored.PendingRemovals |> List.map (fun pending -> pending.OperationId), Is.EqualTo([ "op-pending-a"; "op-pending-b" ]))

        let written = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)
        let loaded = ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState> written
        Assert.That(loaded.Counter, Is.EqualTo(stored))
        Assert.That(ActorTestHarness.toCosmosGrainDocument loaded, Is.EqualTo(written))

    /// Review P1: only `PendingRemovals` may be missing. A stored document missing any other counter field is still
    /// rejected, exactly as before.
    [<TestCaseSource("OtherRequiredCounterFields")>]
    member this.CounterGrainDocumentMissingAnyOtherFieldIsStillRejected(field: string) =
        let document = this.DocumentStoredBeforePendingRemovals(this.StoredCounter())
        document["State"].AsObject()["PendingRemovals"] <- JsonArray()
        Assert.That(document["State"].AsObject().Remove field, Is.True)

        Assert.Throws<System.Text.Json.JsonException>(fun () ->
            ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(document.ToJsonString())
            |> ignore)
        |> ignore

    /// #1159: through the real grain and its Cosmos grain document, each new Library add makes exactly one storage
    /// write, the same one that carries its count, and a retry makes none. A new counter counts its Library holders; a
    /// counter stored before `LibraryHolderCount` existed keeps it unknown across the add and a fresh activation.
    [<TestCase("new")>]
    [<TestCase("stored-before-field")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.LibraryAddThroughTheGrainWritesOneSnapshotCarryingItsHolder(counterShape: string) =
        task {
            let storedDocument = ActorTestHarness.counterDocument ()
            let stored = this.StoredCounter()

            if counterShape = "stored-before-field" then
                let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)).AsObject()

                document["State"].AsObject().Remove "LibraryHolderCount" |> ignore

                storedDocument.Document <- Some(box (document.ToJsonString()))

            let expectedHolders count = if counterShape = "new" then Some count else None
            let countBefore = if counterShape = "new" then 0L else stored.Count
            let factory = this.CounterGrainFactory()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let activate () = ActorTestHarness.activateCounter storedDocument unavailableRedis key factory

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let libraryAdd operationId =
                            task {
                                match!
                                    (activate ()).AddTrackedReference
                                        operationId
                                        repositoryId
                                        storagePoolId
                                        manifestAddress
                                        2765L
                                        (metadata $"corr-{operationId}")
                                with
                                | Ok returnValue -> return returnValue.ReturnValue
                                | Error error -> return failwith $"The Library add failed: {error.Error}"
                            }

                        let! first = libraryAdd "op-library-a"
                        Assert.That(first.WasIdempotentReplay, Is.False)
                        Assert.That(storedDocument.Writes, Is.EqualTo(1), "One Library add, one storage write.")

                        let! afterFirst = (activate ()).Get "corr-after-first"
                        Assert.That(afterFirst.Count, Is.EqualTo(countBefore + 1L))
                        Assert.That(afterFirst.LibraryHolderCount, Is.EqualTo(expectedHolders 1L))

                        let! retry = libraryAdd "op-library-a"
                        Assert.That(retry.WasIdempotentReplay, Is.True)
                        Assert.That(storedDocument.Writes, Is.EqualTo(1), "A retry writes nothing.")

                        let! _ = (activate ()).CompleteTrackedReference "op-library-a" (metadata "corr-complete-a")
                        let writesBeforeSecond = storedDocument.Writes
                        let! _ = libraryAdd "op-library-b"
                        Assert.That(storedDocument.Writes, Is.EqualTo(writesBeforeSecond + 1), "The second Library add also writes once.")

                        let! final = (activate ()).Get "corr-final"
                        Assert.That(final.Count, Is.EqualTo(countBefore + 2L))
                        Assert.That(final.LibraryHolderCount, Is.EqualTo(expectedHolders 2L))
                    }
                    :> Task)
        }

    /// #1159: pins the counter grain's own I/O for each step of a Library add, through the real grain on one activation:
    /// storage writes, storage reloads, storage meter calls, and Redis calls. It names no #1159 field, so the same test
    /// runs unchanged on main. The direct retry after confirmation writes once; that predates #1159 and is out of scope.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LibraryAddStepsKeepTheCounterGrainIO() =
        task {
            let storedDocument = ActorTestHarness.counterDocument ()
            let mutable reloads = 0
            storedDocument.BeforeRead <- fun () -> reloads <- reloads + 1
            let mutable meterCalls = 0
            let mutable redisCalls = 0

            let meter =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryStorageMeterActor>(fun methodInfo _ ->
                    meterCalls <- meterCalls + 1

                    match methodInfo.Name with
                    | "NotifyPendingChange" -> box Task.CompletedTask
                    | name -> failwith $"Unexpected storage meter call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryStorageMeterActor> then
                        box meter
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let countingRedis =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) =
                        redisCalls <- redisCalls + 1
                        Task.FromResult(None)

                    member _.TrySetAsync(_, _, _, _, _) =
                        redisCalls <- redisCalls + 1
                        Task.FromResult false
                }

            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let counter = ActorTestHarness.activateCounter storedDocument countingRedis key factory
                        let measured = ResizeArray<string * int * int * int * int>()

                        let step name (call: unit -> Task<bool>) =
                            task {
                                let writes, reads, meter, redis = storedDocument.Writes, reloads, meterCalls, redisCalls
                                let! succeeded = call ()
                                Assert.That(succeeded, Is.True, $"{name} failed.")

                                measured.Add(name, storedDocument.Writes - writes, reloads - reads, meterCalls - meter, redisCalls - redis)
                            }

                        let libraryAdd () =
                            task {
                                let! result =
                                    counter.AddTrackedReference "op-library-a" repositoryId storagePoolId manifestAddress 2765L (metadata "corr-library-add")

                                return Result.isOk result
                            }

                        let confirm () =
                            task {
                                let! result = counter.CompleteTrackedReference "op-library-a" (metadata "corr-library-confirm")
                                return Result.isOk result
                            }

                        do! step "new Library add" libraryAdd
                        do! step "retry while pending" libraryAdd
                        do! step "confirmation" confirm
                        do! step "receipt path acknowledgement" confirm
                        do! step "direct retry after confirmation" libraryAdd

                        // (step, writes, reloads, meter calls, Redis calls). The new add crosses 0 to 1, so it hints the meter.
                        Assert.That(
                            measured |> Seq.toList,
                            Is.EqualTo(
                                [
                                    "new Library add", 1, 0, 1, 0
                                    "retry while pending", 0, 0, 0, 0
                                    "confirmation", 1, 0, 0, 0
                                    "receipt path acknowledgement", 0, 0, 0, 0
                                    "direct retry after confirmation", 1, 0, 0, 0
                                ]
                            )
                        )
                    }
                    :> Task)
        }

    /// #1129: through the real grain and its Cosmos grain document, each pending storage meter change carries the time
    /// the counter's own clock read when it recorded the byte change, never the caller's metadata time. A Reference
    /// add from zero and a DirectoryVersion release to zero each stamp their change in the one snapshot write that
    /// records it; a replay keeps the original change and time without a duplicate or a write; a fresh activation reads
    /// the same times back; and a release drops only the released change, keeping the other's time.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PendingMeterChangeRecordsTheCounterClockInItsOwnSnapshotWrite() =
        task {
            let storedDocument = ActorTestHarness.counterDocument ()
            let mutable reloads = 0
            storedDocument.BeforeRead <- fun () -> reloads <- reloads + 1
            let mutable meterCalls = 0

            let meter =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryStorageMeterActor>(fun methodInfo _ ->
                    meterCalls <- meterCalls + 1

                    match methodInfo.Name with
                    | "NotifyPendingChange" -> box Task.CompletedTask
                    | name -> failwith $"Unexpected storage meter call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryStorageMeterActor> then
                        box meter
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let activate () = ActorTestHarness.activateCounter storedDocument unavailableRedis key factory
            let now () = SystemClock.Instance.GetCurrentInstant()

            // Callers stamp their metadata long before, or long after, the counter records anything.
            let callerMetadata correlationId (callerTime: Instant) = { metadata correlationId with Timestamp = callerTime }
            let earlyCaller = Instant.FromUtc(2001, 1, 1, 0, 0)
            let lateCaller = Instant.FromUtc(2099, 1, 1, 0, 0)

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let counter = activate ()

                        /// Runs one step and returns its (writes, reloads, meter calls).
                        let measure (call: unit -> Task) =
                            task {
                                let writes, reads, meterBefore = storedDocument.Writes, reloads, meterCalls
                                do! call ()
                                return storedDocument.Writes - writes, reloads - reads, meterCalls - meterBefore
                            }

                        let referenceAdd correlationId callerTime () =
                            task {
                                match! counter.Handle (add "op-add") (callerMetadata correlationId callerTime) with
                                | Ok _ -> ()
                                | Error error -> Assert.Fail($"The add failed: {error.Error}")
                            }
                            :> Task

                        let release correlationId callerTime () =
                            task {
                                match!
                                    counter.RemoveTrackedReference
                                        "op-remove"
                                        repositoryId
                                        storagePoolId
                                        manifestAddress
                                        (callerMetadata correlationId callerTime)
                                with
                                | Ok returnValue ->
                                    match returnValue.ReturnValue with
                                    | RepositoryContentCounterRemoval.Removed _ -> ()
                                    | other -> Assert.Fail($"Expected the removal to apply, got {other}.")
                                | Error error -> Assert.Fail($"The removal failed: {error.Error}")
                            }
                            :> Task

                        let assertRecordedBetween (change: RepositoryStorageMeterChange) (before: Instant) (after: Instant) =
                            Assert.That(change.RecordedAt, Is.GreaterThanOrEqualTo(before), "Recorded no earlier than the counter's call began.")
                            Assert.That(change.RecordedAt, Is.LessThanOrEqualTo(after), "Recorded no later than the counter's call ended.")

                        // Add from zero: one write carries the count, the change, and its recorded time.
                        let beforeAdd = now ()
                        let! addIo = measure (referenceAdd "corr-add" earlyCaller)
                        let afterAdd = now ()
                        Assert.That(addIo, Is.EqualTo((1, 0, 1)), "The add writes once and hints the meter once.")
                        let! afterAddChanges = counter.GetPendingMeterChanges "corr-read-add"
                        Assert.That(afterAddChanges, Has.Length.EqualTo(1))
                        let added = afterAddChanges.Head
                        Assert.That((added.Revision, added.LogicalBytesDelta), Is.EqualTo((1L, 2765L)))
                        assertRecordedBetween added beforeAdd afterAdd

                        // A replay, stamped by its caller much later, keeps the original change and writes nothing.
                        let! replayIo = measure (referenceAdd "corr-add-replay" lateCaller)
                        Assert.That(replayIo, Is.EqualTo((0, 0, 0)), "A replay neither writes nor hints.")
                        let! afterReplay = counter.GetPendingMeterChanges "corr-read-replay"
                        Assert.That(afterReplay, Is.EqualTo([ added ]), "No duplicate, and the original time.")

                        // Release to zero: one write carries the decrement, the change, and its own recorded time.
                        let beforeRemove = now ()
                        let! removeIo = measure (release "corr-remove" earlyCaller)
                        let afterRemove = now ()
                        Assert.That(removeIo, Is.EqualTo((1, 0, 1)), "The removal writes once and hints the meter once.")
                        let! afterRemoveChanges = counter.GetPendingMeterChanges "corr-read-remove"
                        Assert.That(afterRemoveChanges, Has.Length.EqualTo(2))
                        Assert.That(afterRemoveChanges.Head, Is.EqualTo(added), "The earlier change keeps its time.")
                        let removed = afterRemoveChanges[1]
                        Assert.That((removed.Revision, removed.LogicalBytesDelta), Is.EqualTo((2L, -2765L)))
                        assertRecordedBetween removed beforeRemove afterRemove

                        let! removeReplayIo = measure (release "corr-remove-replay" lateCaller)
                        Assert.That(removeReplayIo, Is.EqualTo((0, 0, 0)), "A replayed removal neither writes nor hints.")
                        let! afterRemoveReplay = counter.GetPendingMeterChanges "corr-read-remove-replay"
                        Assert.That(afterRemoveReplay, Is.EqualTo([ added; removed ]))

                        // A fresh activation reads both times back from the stored document.
                        let! reloaded = (activate ()).GetPendingMeterChanges "corr-reload"
                        Assert.That(reloaded, Is.EqualTo([ added; removed ]))

                        // Releasing the first change drops only it; the second keeps its recorded time.
                        let! releaseIo = measure (fun () -> counter.ReleaseMeterChanges [ added.Revision ] "corr-release")
                        Assert.That(releaseIo, Is.EqualTo((1, 0, 0)), "A release writes once and never hints.")

                        let! afterRelease = (activate ()).GetPendingMeterChanges "corr-after-release"

                        Assert.That(afterRelease, Is.EqualTo([ removed ]))

                        let! releaseAgainIo = measure (fun () -> counter.ReleaseMeterChanges [ added.Revision ] "corr-release-again")
                        Assert.That(releaseAgainIo, Is.EqualTo((0, 0, 0)), "Releasing a released change changes nothing.")
                    }
                    :> Task)
        }

    /// #1129: the recorded time is a required part of each stored pending change. It is written into the counter's
    /// Cosmos grain document, and a stored change without it is rejected rather than given an invented time.
    [<Test>]
    member this.PendingMeterChangeRecordedTimeIsRequiredInTheStoredDocument() =
        let stored = this.StoredCounter()
        Assert.That(stored.PendingMeterChanges, Is.Not.Empty)

        let document = JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)).AsObject()

        let state = document["State"].AsObject()
        let pendingChanges = state["PendingMeterChanges"].AsArray()
        let pendingChange = pendingChanges[0].AsObject()

        Assert.That(pendingChange.ContainsKey "RecordedAt", Is.True, "The stored change carries its recorded time.")

        let loaded = ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(document.ToJsonString())
        Assert.That(loaded.Counter, Is.EqualTo(stored), "The recorded time reads back unchanged.")

        Assert.That(pendingChange.Remove "RecordedAt", Is.True)

        Assert.Throws<System.Text.Json.JsonException>(fun () ->
            ActorTestHarness.fromCosmosGrainDocument<RepositoryContentCounterState>(document.ToJsonString())
            |> ignore)
        |> ignore

    /// #1129: through the Orleans serializer registration Grace.Server uses, a counter snapshot and its pending storage
    /// meter changes, as `Get` and `GetPendingMeterChanges` return them, keep each recorded time to the tick.
    [<Test>]
    member this.PendingMeterChangeRecordedTimeRoundTripsThroughProductionOrleansSerialization() =
        use serviceProvider = CounterOrleansSerialization.productionServices ()
        let roundTrip value = CounterOrleansSerialization.roundTrip serviceProvider value

        // A time with sub-millisecond ticks, the precision the counter's clock reads.
        let recordedAt = Instant.FromUtc(2026, 12, 11, 23, 0, 0).PlusTicks(1_234_567L)

        let counter =
            this.StoredCounter()
            |> RepositoryContentCounterDto.WithPendingMeterChanges
                [
                    { Revision = 1L; LogicalBytesDelta = 2765L; RecordedAt = recordedAt }
                    { Revision = 2L; LogicalBytesDelta = -2765L; RecordedAt = recordedAt.PlusTicks(1L) }
                ]

        Assert.That(roundTrip counter.PendingMeterChanges, Is.EqualTo(counter.PendingMeterChanges))
        Assert.That(roundTrip counter, Is.EqualTo(counter))

    /// Review P1: a counter document stored before `PendingRemovals` existed, read through the Cosmos grain document,
    /// replays its last change in the real grain, then keeps a new pending removal across fresh activations until the
    /// removal is confirmed; the retried removal replays from the reloaded entry. An explicit empty list behaves the
    /// same.
    [<TestCase("missing")>]
    [<TestCase("empty")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.CounterDocumentStoredBeforePendingRemovalsLoadsReplaysAndKeepsNewEntries(pendingRemovalsShape: string) =
        task {
            let stored = this.StoredCounter()
            let document = this.DocumentStoredBeforePendingRemovals stored

            if pendingRemovalsShape = "empty" then
                document["State"].AsObject()["PendingRemovals"] <- JsonArray()

            let storedDocument = ActorTestHarness.counterDocument ()
            storedDocument.Document <- Some(box (document.ToJsonString()))
            let factory = this.CounterGrainFactory()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
            let activate () = ActorTestHarness.activateCounter storedDocument unavailableRedis key factory

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let counter = activate ()
                        let! loaded = counter.Get "corr-loaded"
                        Assert.That(loaded, Is.EqualTo(stored))

                        let! replay = counter.Handle (add "op-old-add-b") (metadata "corr-old-replay")

                        match replay with
                        | Ok returnValue -> Assert.That(returnValue.ReturnValue.WasIdempotentReplay, Is.True)
                        | Error error -> Assert.Fail($"The old document's last add did not replay: {error.Error}")

                        Assert.That(storedDocument.Writes, Is.Zero, "A replay must not write.")

                        let! removal = counter.RemoveTrackedReference "op-new-remove" repositoryId storagePoolId manifestAddress (metadata "corr-remove")

                        match removal with
                        | Ok returnValue ->
                            match returnValue.ReturnValue with
                            | RepositoryContentCounterRemoval.Removed decision -> Assert.That(decision.WasIdempotentReplay, Is.False)
                            | other -> Assert.Fail($"Expected the removal to apply, got {other}.")
                        | Error error -> Assert.Fail($"The removal failed: {error.Error}")

                        Assert.That(storedDocument.Writes, Is.EqualTo(1))

                        let written = JsonNode.Parse(unbox<string> storedDocument.Document.Value).AsObject()

                        Assert.That(written["State"].AsObject().ContainsKey "Count", Is.True, "The written state must be the bare counter.")

                        let! afterReload = (activate ()).Get "corr-reload"
                        Assert.That(afterReload.Count, Is.EqualTo(1L))

                        Assert.That(afterReload.PendingRemovals |> List.map (fun pending -> pending.OperationId), Is.EqualTo([ "op-new-remove" ]))

                        let! _ = (activate ()).Handle (add "op-intervening-add") (metadata "corr-intervening")
                        let! retried = (activate ()).RemoveTrackedReference "op-new-remove" repositoryId storagePoolId manifestAddress (metadata "corr-retry")

                        match retried with
                        | Ok returnValue ->
                            match returnValue.ReturnValue with
                            | RepositoryContentCounterRemoval.Removed decision ->
                                Assert.That(decision.WasIdempotentReplay, Is.True, "The reloaded pending entry must replay the removal.")
                                Assert.That(decision.Counter.Count, Is.EqualTo(2L))
                            | other -> Assert.Fail($"Expected a replay, got {other}.")
                        | Error error -> Assert.Fail($"The retried removal failed: {error.Error}")

                        let! confirmed = (activate ()).CompleteRelationshipChange "op-new-remove" (metadata "corr-confirm")
                        Assert.That(Result.isOk confirmed, Is.True)
                        let! final = (activate ()).Get "corr-final"
                        Assert.That(final.Count, Is.EqualTo(2L))
                        Assert.That(final.PendingRemovals, Is.Empty)
                    }
                    :> Task)
        }

    /// A stored counter holding two adds, as a Cosmos grain document.
    member private this.CounterDocumentWithTwoAdds() =
        let storedDocument = ActorTestHarness.counterDocument ()
        storedDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState(this.StoredCounter()))))
        storedDocument

    /// Review P3: a cache whose reads and writes never answer holds back neither a new removal's durable write, nor
    /// its replay through either grain entrypoint, nor its confirmation. The removal never reads the cache, and the
    /// best-effort cache write is still started.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.StalledCacheNeverHoldsARemovalItsReplayOrItsConfirmation() =
        task {
            let stall = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let writeStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let reads = ref 0

            let stalledCache =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) =
                        Interlocked.Increment(&reads.contents) |> ignore

                        task {
                            do! stall.Task
                            return None
                        }

                    member _.TrySetAsync(_, _, _, _, _) =
                        writeStarted.TrySetResult() |> ignore

                        task {
                            do! stall.Task
                            return false
                        }
                }

            // Fails when the work is still waiting after ten seconds, which only the stalled cache could cause.
            let completesPromptly (step: string) (work: Task<'T>) =
                task {
                    let! finished = Task.WhenAny(work :> Task, Task.Delay(TimeSpan.FromSeconds 10.0))

                    if not (obj.ReferenceEquals(finished, work)) then
                        Assert.Fail($"{step} waited on the stalled cache.")

                    return! work
                }

            let storedDocument = this.CounterDocumentWithTwoAdds()
            let factory = this.CounterGrainFactory()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let counter = ActorTestHarness.activateCounter storedDocument stalledCache key factory

                            let! removed =
                                completesPromptly
                                    "The new removal"
                                    (counter.RemoveTrackedReference "op-stalled-remove" repositoryId storagePoolId manifestAddress (metadata "corr-remove"))

                            match removed with
                            | Ok returnValue ->
                                match returnValue.ReturnValue with
                                | RepositoryContentCounterRemoval.Removed decision ->
                                    Assert.That(decision.WasIdempotentReplay, Is.False)
                                    Assert.That(decision.Counter.Count, Is.EqualTo(1L))
                                | other -> Assert.Fail($"Expected the removal to apply, got {other}.")
                            | Error error -> Assert.Fail($"The removal failed: {error.Error}")

                            Assert.That(storedDocument.Writes, Is.EqualTo(1), "The decrement must be durable before the reply.")

                            let! retried =
                                completesPromptly
                                    "The tracked replay"
                                    (counter.RemoveTrackedReference "op-stalled-remove" repositoryId storagePoolId manifestAddress (metadata "corr-retry"))

                            match retried with
                            | Ok returnValue ->
                                match returnValue.ReturnValue with
                                | RepositoryContentCounterRemoval.Removed decision -> Assert.That(decision.WasIdempotentReplay, Is.True)
                                | other -> Assert.Fail($"Expected a replay, got {other}.")
                            | Error error -> Assert.Fail($"The replay failed: {error.Error}")

                            let! handled = completesPromptly "The command replay" (counter.Handle (remove "op-stalled-remove") (metadata "corr-handle"))

                            match handled with
                            | Ok returnValue -> Assert.That(returnValue.ReturnValue.WasIdempotentReplay, Is.True)
                            | Error error -> Assert.Fail($"The command replay failed: {error.Error}")

                            let! confirmed =
                                completesPromptly "The confirmation" (counter.CompleteRelationshipChange "op-stalled-remove" (metadata "corr-confirm"))

                            Assert.That(Result.isOk confirmed, Is.True)

                            let! state = counter.Get "corr-state"
                            Assert.That(state.Count, Is.EqualTo(1L))
                            Assert.That(state.PendingRemovals, Is.Empty)
                            Assert.That(storedDocument.Writes, Is.EqualTo(2), "Only the decrement and the confirmation write.")
                            Assert.That(reads.Value, Is.Zero, "A removal must answer from durable state, not the cache.")

                            let! cacheWrite = Task.WhenAny(writeStarted.Task :> Task, Task.Delay(TimeSpan.FromSeconds 10.0))
                            Assert.That(obj.ReferenceEquals(cacheWrite, writeStarted.Task), Is.True, "The best-effort cache write must still be started.")
                        }
                        :> Task)
            finally
                stall.TrySetResult() |> ignore
        }

    /// Review P3: a background cache write that fails, by faulting its task or by throwing before it returns one, is
    /// reported as a warning and never escapes as an unobserved task exception, even when the logger itself throws.
    /// The removal it follows is durable and answered either way.
    [<TestCase("faulted")>]
    [<TestCase("thrown")>]
    [<TestCase("logger-throws")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.FailedBackgroundCacheWriteIsReportedAndNeverUnobserved(failure: string) =
        task {
            let marker = $"advisory-cache-failure-{Guid.NewGuid():N}"
            let failedCache = InvalidOperationException(marker)

            let failingCache =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None

                    member _.TrySetAsync(_, _, _, _, _) =
                        if failure = "thrown" then
                            raise failedCache
                        else
                            Task.FromException<bool>(failedCache)
                }

            let reported = ResizeArray<Microsoft.Extensions.Logging.LogLevel * exn>()
            let bothReported = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

            let logger =
                { new Microsoft.Extensions.Logging.ILogger with
                    member _.BeginScope<'TState>(_: 'TState) = null

                    member _.IsEnabled _ = true

                    member _.Log<'TState>(level, _, _: 'TState, ex: exn, _: Func<'TState, exn, string>) =
                        if not (isNull ex) && ex.Message = marker then
                            let count =
                                lock reported (fun () ->
                                    reported.Add((level, ex))
                                    reported.Count)

                            // The removal starts two writes: the change leaving the one-slot memory, and its own.
                            if count = 2 then
                                bothReported.TrySetResult() |> ignore

                            if failure = "logger-throws" then
                                raise (InvalidOperationException($"{marker}: the logger failed too"))
                }

            let loggerFactory =
                { new Microsoft.Extensions.Logging.ILoggerFactory with
                    member _.CreateLogger _ = logger
                    member _.AddProvider _ = ()
                    member _.Dispose() = ()
                }

            let unobserved = ResizeArray<exn>()

            let onUnobserved =
                EventHandler<UnobservedTaskExceptionEventArgs>(fun _ args ->
                    if
                        args.Exception.Flatten().InnerExceptions
                        |> Seq.exists (fun ex -> ex.Message.StartsWith marker)
                    then
                        lock unobserved (fun () -> unobserved.Add args.Exception))

            let storedDocument = this.CounterDocumentWithTwoAdds()
            let factory = this.CounterGrainFactory()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress
            TaskScheduler.UnobservedTaskException.AddHandler onUnobserved

            try
                do!
                    ActorTestHarness.withActorContextLogging factory loggerFactory (fun () ->
                        task {
                            let counter = ActorTestHarness.activateCounter storedDocument failingCache key factory
                            let! removed = counter.RemoveTrackedReference "op-cache-fails" repositoryId storagePoolId manifestAddress (metadata "corr-remove")

                            match removed with
                            | Ok returnValue ->
                                match returnValue.ReturnValue with
                                | RepositoryContentCounterRemoval.Removed decision -> Assert.That(decision.Counter.Count, Is.EqualTo(1L))
                                | other -> Assert.Fail($"Expected the removal to apply, got {other}.")
                            | Error error -> Assert.Fail($"The removal failed: {error.Error}")

                            Assert.That(storedDocument.Writes, Is.EqualTo(1), "The decrement is durable whatever the cache does.")

                            let! settled = Task.WhenAny(bothReported.Task :> Task, Task.Delay(TimeSpan.FromSeconds 10.0))
                            Assert.That(obj.ReferenceEquals(settled, bothReported.Task), Is.True, "Both failed cache writes must be reported.")

                            Assert.That(
                                lock reported (fun () ->
                                    reported
                                    |> Seq.forall (fun (level, ex) ->
                                        level = Microsoft.Extensions.Logging.LogLevel.Warning
                                        && obj.ReferenceEquals(ex, failedCache))),
                                Is.True,
                                "Each failure is a warning carrying the cache's own exception."
                            )

                            // Gives each background task time to finish, then collects it, which raises any exception it
                            // left unobserved.
                            do! Task.Delay(TimeSpan.FromMilliseconds 250.0)
                            GC.Collect()
                            GC.WaitForPendingFinalizers()
                            GC.Collect()
                            GC.WaitForPendingFinalizers()
                        }
                        :> Task)
            finally
                TaskScheduler.UnobservedTaskException.RemoveHandler onUnobserved

            Assert.That(unobserved, Is.Empty, "A failed cache write must never become an unobserved task exception.")
        }

    /// Review P3: under a cache stall that lasts through 256 removals and their confirmations, this process keeps at
    /// most `MaximumAdvisoryCacheWritesInFlight` advisory writes in flight and skips the rest without queueing them.
    /// Every removal and confirmation is durable and answered promptly, saturation is reported once, and retained state
    /// stays bounded. Releasing the stall, or cancelling through the owner, drains every write; afterwards nothing is in
    /// flight, nothing faulted unobserved, and new writes start again.
    [<TestCase("released")>]
    [<TestCase("cancelled")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member this.SustainedCacheStallKeepsAdvisoryWritesBoundedAndDrains(cleanup: string) =
        task {
            let removals = 256
            let writes = RepositoryContentCounterActor.advisoryCacheWrites
            let limit = RepositoryContentCounterActor.MaximumAdvisoryCacheWritesInFlight
            let stall = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let started = ref 0
            let limitStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let completed = ref 0
            let cancelled = ref 0
            let reads = ref 0

            let stalledCache =
                { new Grace.Actors.IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) =
                        Interlocked.Increment(&reads.contents) |> ignore
                        Task.FromResult None

                    member _.TrySetAsync(_, _, _, _, cancellationToken) =
                        if Interlocked.Increment(&started.contents) = limit then
                            limitStarted.TrySetResult() |> ignore

                        task {
                            try
                                do! stall.Task.WaitAsync(cancellationToken)

                                Interlocked.Increment(&completed.contents) |> ignore

                                return true
                            with :? OperationCanceledException ->
                                Interlocked.Increment(&cancelled.contents) |> ignore

                                return raise (OperationCanceledException(cancellationToken))
                        }
                }

            let saturationWarnings = ref 0
            let failureReports = ref 0

            let logger =
                { new Microsoft.Extensions.Logging.ILogger with
                    member _.BeginScope<'TState>(_: 'TState) = null
                    member _.IsEnabled _ = true

                    member _.Log<'TState>(_, _, state: 'TState, _, _: Func<'TState, exn, string>) =
                        let text = $"{state}"

                        if text.Contains "at their limit" then
                            Interlocked.Increment(&saturationWarnings.contents) |> ignore
                        elif text.Contains "Advisory recent-result write for operation" then
                            Interlocked.Increment(&failureReports.contents) |> ignore
                }

            let loggerFactory =
                { new Microsoft.Extensions.Logging.ILoggerFactory with
                    member _.CreateLogger _ = logger
                    member _.AddProvider _ = ()
                    member _.Dispose() = ()
                }

            let unobserved = ref 0

            /// Recognizes a faulted task whose result type is nested in Orleans' `AsyncEnumerable<T>` and whose exceptions are
            /// all `ObjectDisposedException`. Stopping an in-process silo can leave such tasks behind. Every other task counts,
            /// even one that faulted on a disposed object.
            let isStoppedSiloRead (faulted: obj) (failure: AggregateException) =
                faulted.GetType().GetGenericArguments()
                |> Array.exists (fun result ->
                    not (isNull result.DeclaringType)
                    && result.DeclaringType.FullName = "Orleans.Runtime.Utilities.AsyncEnumerable`1")
                && failure.InnerExceptions |> Seq.forall (fun ex -> ex :? ObjectDisposedException)

            let onUnobserved =
                EventHandler<UnobservedTaskExceptionEventArgs>(fun faulted args ->
                    if not (isStoppedSiloRead faulted args.Exception) then
                        Interlocked.Increment(&unobserved.contents) |> ignore)

            // One more add than removals, so a last removal after the stall still has a reference to release.
            let stored =
                [ 1 .. removals + 1 ]
                |> List.fold (fun counter index -> decideOn counter (add $"op-seed-{index}")) RepositoryContentCounterDto.Default

            let storedDocument = ActorTestHarness.counterDocument ()
            storedDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState stored)))
            let factory = this.CounterGrainFactory()
            let key = RepositoryContentCounterActor.primaryKey repositoryId storagePoolId manifestAddress

            let completesPromptly (step: string) (work: Task<'T>) =
                task {
                    let! finished = Task.WhenAny(work :> Task, Task.Delay(TimeSpan.FromSeconds 10.0))

                    if not (obj.ReferenceEquals(finished, work)) then
                        Assert.Fail($"{step} waited on the stalled cache.")

                    return! work
                }

            TaskScheduler.UnobservedTaskException.AddHandler onUnobserved

            try
                do!
                    ActorTestHarness.withActorContextLogging factory loggerFactory (fun () ->
                        task {
                            let! settledBefore = writes.DrainAsync(TimeSpan.FromSeconds 10.0)
                            Assert.That(settledBefore && writes.InFlight = 0, Is.True, "Earlier tests left no write in flight.")
                            let skippedBefore = writes.Skipped
                            let counter = ActorTestHarness.activateCounter storedDocument stalledCache key factory
                            let mutable index = 1

                            while index <= removals do
                                let operationId = $"op-stall-remove-{index}"

                                let! removed =
                                    completesPromptly
                                        $"Removal {index}"
                                        (counter.RemoveTrackedReference
                                            operationId
                                            repositoryId
                                            storagePoolId
                                            manifestAddress
                                            (metadata $"corr-remove-{index}"))

                                match removed with
                                | Ok returnValue ->
                                    match returnValue.ReturnValue with
                                    | RepositoryContentCounterRemoval.Removed decision -> Assert.That(decision.WasIdempotentReplay, Is.False)
                                    | other -> Assert.Fail($"Expected removal {index} to apply, got {other}.")
                                | Error error -> Assert.Fail($"Removal {index} failed: {error.Error}")

                                let! confirmed =
                                    completesPromptly
                                        $"Confirmation {index}"
                                        (counter.CompleteRelationshipChange operationId (metadata $"corr-confirm-{index}"))

                                Assert.That(Result.isOk confirmed, Is.True)
                                Assert.That(writes.InFlight, Is.LessThanOrEqualTo(limit), "The in-flight limit holds at every step.")
                                index <- index + 1

                            let! state = counter.Get "corr-stalled-state"
                            Assert.That(state.Count, Is.EqualTo(1L))
                            Assert.That(state.PendingRemovals, Is.Empty)
                            Assert.That(storedDocument.Writes, Is.EqualTo(2 * removals), "Every removal and confirmation is durable.")
                            Assert.That(reads.Value, Is.Zero, "Removals never read the cache.")

                            let skipped = writes.Skipped - skippedBefore
                            Assert.That(writes.InFlight, Is.EqualTo(limit))

                            // A write counts as in flight before the thread pool runs it, so the last ones may not have reached the
                            // cache yet. The exact check follows whether or not they all arrive in time.
                            let! _ = Task.WhenAny(limitStarted.Task :> Task, Task.Delay(TimeSpan.FromSeconds 10.0))
                            Assert.That(started.Value, Is.EqualTo(limit), "Only admitted writes ever reach the cache.")

                            Assert.That(
                                int64 started.Value + skipped,
                                Is.EqualTo(int64 (2 * removals)),
                                "Each removal offers two writes; the rest are skipped."
                            )

                            Assert.That(saturationWarnings.Value, Is.EqualTo(1), "Saturation is reported once per episode.")

                            match cleanup with
                            | "cancelled" -> writes.Cancel()
                            | _ -> stall.TrySetResult() |> ignore

                            let! drained = writes.DrainAsync(TimeSpan.FromSeconds 10.0)
                            Assert.That(drained, Is.True, "The owner drains every write within its bound.")
                            Assert.That(writes.InFlight, Is.Zero)

                            match cleanup with
                            | "cancelled" ->
                                Assert.That(cancelled.Value, Is.EqualTo(limit))
                                Assert.That(failureReports.Value, Is.EqualTo(limit), "Each cancelled write is reported.")
                            | _ -> Assert.That(completed.Value, Is.EqualTo(limit))

                            // Writes start again once slots are free, without a new saturation warning.
                            stall.TrySetResult() |> ignore

                            let! afterStall =
                                counter.RemoveTrackedReference "op-after-stall" repositoryId storagePoolId manifestAddress (metadata "corr-after")

                            Assert.That(Result.isOk afterStall, Is.True)
                            let! drainedAfter = writes.DrainAsync(TimeSpan.FromSeconds 10.0)
                            Assert.That(drainedAfter && writes.InFlight = 0, Is.True)
                            Assert.That(started.Value, Is.EqualTo(limit + 2))
                            Assert.That(saturationWarnings.Value, Is.EqualTo(1))

                            do! Task.Delay(TimeSpan.FromMilliseconds 250.0)
                            GC.Collect()
                            GC.WaitForPendingFinalizers()
                            GC.Collect()
                            GC.WaitForPendingFinalizers()
                        }
                        :> Task)
            finally
                stall.TrySetResult() |> ignore
                TaskScheduler.UnobservedTaskException.RemoveHandler onUnobserved

            Assert.That(unobserved.Value, Is.Zero, "No advisory write faulted unobserved.")
        }

/// Restricts child reporting to declared NUnit cases, known outcomes and observed loopback addresses.
module private GrainReport =
    open System.Xml.Linq

    /// Use NUnit's own formatting for quoted arguments, booleans and named cases.
    let declaredCases (testMethod: MethodInfo) =
        let cases = testMethod.GetCustomAttributes<TestCaseAttribute>() |> Seq.toArray

        if cases.Length = 0 then
            [| testMethod.Name |]
        else
            let method = NUnit.Framework.Internal.MethodWrapper(testMethod.DeclaringType, testMethod)

            cases
            |> Array.map (fun attr ->
                let test =
                    (attr :> NUnit.Framework.Interfaces.ITestBuilder).BuildFrom(method, null)
                    |> Seq.exactlyOne

                test.Name)

    /// Accept one complete observation from this result's stdout. Never reproduce surrounding text.
    let private placement (stdout: string) =
        let address = @"127\.0\.0\.1:([1-9][0-9]{0,4})@([1-9][0-9]{0,9})"
        let pattern = $"(?m)^Grace placement {address} {address}\r?$"
        let observations = Text.RegularExpressions.Regex.Matches(stdout, pattern)
        Assert.That(observations.Count, Is.EqualTo(1), "Expected one loopback placement observation.")
        let groups = observations[0].Groups

        /// Reconstruct the address from validated numeric fields.
        let identity index =
            // The port and Orleans generation must fit in their respective ranges.
            let number (i: int) =
                match Int32.TryParse(groups[i].Value) with
                | true, n -> n
                | _ -> failwith "Invalid silo identity."

            let port = number index
            let generation = number (index + 1)
            Assert.That(port, Is.LessThanOrEqualTo(65535))
            $"127.0.0.1:{port}@{generation}"

        let applied = identity 1
        let other = identity 3
        Assert.That(applied, Is.Not.EqualTo(other))
        $" applied={applied} other={other}"

    /// Emit safe rows before checking the process exit and aggregate counts.
    let check (names: string array) (exitCode: int) emit (document: XDocument) =
        let root = document.Root
        let tag name = root.Name.Namespace + name
        let attribute name (element: XElement) = element.Attribute(XName.Get name).Value
        let remaining = ResizeArray<string>(names)
        let mutable passed = 0

        for result in root.Element(tag "Results").Elements(tag "UnitTestResult") do
            let name = attribute "testName" result
            Assert.That(remaining.Remove(name), Is.True, "Unexpected or repeated grain case.")
            let outcome = attribute "outcome" result

            let details =
                match outcome with
                | "Passed" ->
                    passed <- passed + 1

                    if name.StartsWith("ConcurrentPublication(", StringComparison.Ordinal) then
                        let stdout =
                            result.Elements(tag "Output")
                            |> Seq.collect (fun output -> output.Elements(tag "StdOut"))

                        placement (stdout |> Seq.map (fun text -> text.Value) |> String.concat "\n")
                    else
                        ""
                | "Failed"
                | "NotExecuted"
                | "Inconclusive"
                | "Error"
                | "Timeout"
                | "Aborted" -> ""
                | _ ->
                    Assert.Fail("Unknown grain test outcome.")
                    ""

            emit $"{outcome} {name}{details}"

        Assert.That(exitCode, Is.Zero, "The grain test process failed.")

        let counters = root.Element(tag "ResultSummary").Element(tag "Counters")

        let counter name =
            match Int32.TryParse(attribute name counters) with
            | true, n -> n
            | _ -> failwith "Invalid grain test count."

        let expected = names.Length
        Assert.That(expected, Is.GreaterThan(0))
        Assert.That(counter "total", Is.EqualTo(expected), "Every grain test case must be found.")
        Assert.That(counter "passed", Is.EqualTo(expected), "Every grain test case must run and pass.")
        Assert.That(counter "failed", Is.Zero)
        Assert.That(remaining.Count, Is.Zero, "Missing grain test results.")
        Assert.That(passed, Is.EqualTo(expected), "Every reported grain case must pass.")

    /// Default console verbosity hides passing NUnit output. Also publish the safe rows in the CI step summary.
    let report names (exitCode: int) (path: string) =
        let lines = ResizeArray<string>()

        try
            let document =
                try
                    XDocument.Load(path)
                with _ ->
                    Assert.That(exitCode, Is.Zero, "The grain test process failed without a readable TRX.")
                    failwith "Could not read the grain test results."

            check names exitCode lines.Add document
        finally
            let report = String.concat "\n" lines
            TestContext.Out.WriteLine(report)
            let summary = Environment.GetEnvironmentVariable "GITHUB_STEP_SUMMARY"

            if not (String.IsNullOrWhiteSpace summary) then
                try
                    File.AppendAllText(summary, $"\n### Grain test results\n\n<pre>{Net.WebUtility.HtmlEncode(report)}</pre>\n\n")
                with _ ->
                    TestContext.Error.WriteLine("Could not append the grain results to the step summary.")

/// Exercises only the parent report, without starting the child or any silos.
type GrainReportTests() =
    let names =
        [|
            "ConcurrentPublication(False,True)"
            "PublicationRetry(\"lost\")"
            "ConfirmationAcrossDeadline(\"hold\")"
        |]

    let sample =
        """<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testName="PublicationRetry(&quot;lost&quot;)" outcome="Passed" />
            <UnitTestResult testName="ConcurrentPublication(False,True)" outcome="Passed">
              <Output><StdOut>Authorization: private
Grace placement 127.0.0.1:1234@56 127.0.0.1:5678@90
private</StdOut><StdErr>private</StdErr></Output>
            </UnitTestResult>
            <UnitTestResult testName="ConfirmationAcrossDeadline(&quot;hold&quot;)" outcome="Passed" />
          </Results>
          <ResultSummary><Counters total="3" passed="3" failed="0"/></ResultSummary>
        </TestRun>"""

    /// Only the case with the placement observation gets the two addresses.
    [<Test>]
    member _.ReportsDeclaredCasesAndTheirOwnPlacement() =
        let lines = ResizeArray<string>()
        GrainReport.check names 0 lines.Add (Xml.Linq.XDocument.Parse sample)

        Assert.That(
            lines.ToArray(),
            Is.EqualTo(
                [|
                    "Passed PublicationRetry(\"lost\")"
                    "Passed ConcurrentPublication(False,True) applied=127.0.0.1:1234@56 other=127.0.0.1:5678@90"
                    "Passed ConfirmationAcrossDeadline(\"hold\")"
                |]
                :> obj
            )
        )

    /// A failed child still reports safe outcomes. A successful exit cannot hide inconsistent results.
    [<Test>]
    member _.RejectsInvalidResults() =
        let reject code (xml: string) =
            let lines = ResizeArray<string>()

            Assert.Throws<AssertionException>(fun () -> GrainReport.check names code lines.Add (Xml.Linq.XDocument.Parse xml))
            |> ignore

            Assert.That(String.concat "\n" lines, Does.Not.Contain("private"))
            lines

        reject 1 sample |> ignore
        let failed = reject 0 (sample.Replace("Passed", "Failed"))
        Assert.That(failed, Does.Contain("Failed PublicationRetry(\"lost\")"))

        for original, replacement in
            [
                "total=\"3\"", "total=\"2\""
                "passed=\"3\"", "passed=\"2\""
                "failed=\"0\"", "failed=\"1\""
                "PublicationRetry", "private"
                "Grace placement", "private"
                "5678@90", "65536@90"
                "Passed", "private"
                "127.0.0.1:5678@90", "127.0.0.1:1234@56"
                "127.0.0.1:5678@90", "192.0.2.1:5678@90"
                "5678@90", "5678@90 private"
            ] do
            reject 0 (sample.Replace(original, replacement)) |> ignore

/// Runs the tests that drive real Grace grains in a child test process. `Grace.Actors.Context` and
/// `Grace.Shared.AzureEnvironment` fix their settings for the life of a process, so those tests get a process of their
/// own whose environment is set only on its start info: this process's environment is never changed, no other fixture
/// sees those settings, and the child carries none of the caller's other Grace settings.
[<Parallelizable(ParallelScope.Self)>]
type InProcessGrainProcessTests() =

    /// Collect the declared cases, retaining one entry per TestCase attribute.
    let expectedGrainTests () =
        typeof<InProcessGrainProcessTests>.Assembly.GetTypes()
        |> Seq.collect (fun fixture -> fixture.GetMethods(BindingFlags.Instance ||| BindingFlags.Public))
        |> Seq.filter (fun testMethod ->
            testMethod.GetCustomAttributes<CategoryAttribute>()
            |> Seq.exists (fun category -> category.Name = ActorTestHarness.InProcessGrains))
        |> Seq.collect GrainReport.declaredCases
        |> Seq.toArray

    /// Every grain test passes in its own process.
    [<Test>]
    member _.GrainTestsPassInTheirOwnProcess() =
        task {
            let assemblyPath = typeof<InProcessGrainProcessTests>.Assembly.Location

            let resultsDirectory = Path.Combine(Path.GetTempPath(), $"grace-unit-grain-tests-{Guid.NewGuid():N}")

            Directory.CreateDirectory resultsDirectory |> ignore

            try
                let dotnet =
                    match Environment.GetEnvironmentVariable "DOTNET_HOST_PATH" with
                    | path when not (String.IsNullOrEmpty path) && File.Exists path -> path
                    | _ -> "dotnet"

                let startInfo =
                    Diagnostics.ProcessStartInfo(
                        dotnet,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName assemblyPath
                    )

                [
                    "test"
                    assemblyPath
                    "--filter"
                    $"TestCategory={ActorTestHarness.InProcessGrains}"
                    "--results-directory"
                    resultsDirectory
                    "--logger"
                    "trx;LogFileName=grains.trx"
                    "--logger"
                    "console;verbosity=normal"
                ]
                |> List.iter startInfo.ArgumentList.Add

                // The child gets none of the caller's Grace settings, only the grain test environment.
                startInfo.Environment.Keys
                |> Seq.filter (fun name -> name.StartsWith("grace__", StringComparison.OrdinalIgnoreCase))
                |> Seq.toList
                |> List.iter (fun name -> startInfo.Environment.Remove name |> ignore)

                ActorTestHarness.inProcessGrainEnvironment
                |> List.iter (fun (name, value) -> startInfo.Environment[name] <- value)

                use child = new Diagnostics.Process(StartInfo = startInfo)
                child.Start() |> ignore
                let output = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null)
                let errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null)
                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 10.0)

                try
                    do! child.WaitForExitAsync(timeout.Token)
                with :? OperationCanceledException ->
                    child.Kill(true)
                    Assert.Fail("The grain test process did not finish within ten minutes.")

                do! output
                do! errors
                GrainReport.report (expectedGrainTests ()) child.ExitCode (Path.Combine(resultsDirectory, "grains.trx"))
            finally
                try
                    Directory.Delete(resultsDirectory, true)
                with _ ->
                    ()
        }
