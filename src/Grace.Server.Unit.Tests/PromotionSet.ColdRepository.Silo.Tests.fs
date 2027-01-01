namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open Orleans.Runtime.Placement
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Text.Json.Serialization
open System.Threading.Tasks

/// Chooses the silo for grains that a test call activates.
module ColdGrainPlacement =

    /// Runs `call` with Orleans' placement hint naming `silo`, then restores the previous hint. The hint travels in
    /// RequestContext, so it also applies to every other inactive grain that the called grain reaches in the same turn.
    /// Active grains stay where they are.
    ///
    /// The hint only decides where a grain goes when the calling silo has no address for it. Retiring an activation leaves
    /// its address behind on the silos that called it, and Orleans sends their next call there without looking at the hint.
    /// By default, an unused address does not expire before the configured 240 seconds, but Orleans can evict or invalidate
    /// it sooner for other reasons. A sweep every 240 seconds removes expired addresses, so when sweeps run on time, one is
    /// gone after roughly 480 seconds. To move a grain that will retire first, use this for the call that first activates it.
    let onSilo (silo: SiloAddress) (call: unit -> Task<'T>) =
        task {
            let key = IPlacementDirector.PlacementHintKey
            let previous = RequestContext.Get key
            RequestContext.Set(key, silo)

            try
                return! call ()
            finally
                if isNull previous then
                    RequestContext.Remove key |> ignore
                else
                    RequestContext.Set(key, previous)
        }

/// A grain call as the activation that received it saw it.
type ReceivedGrainCall =
    {
        Silo: SiloAddress
        Activation: ActivationId
        Source: GrainId option
        /// Whether a PromotionSet Handle call was still running.
        DuringHandle: bool
    }

/// How a Repository came to be saved without having an activation.
type RepositoryHistory =
    /// It was saved, and nothing has activated it.
    | OnlySaved
    /// It was saved, activated on the chosen silo, and then retired.
    | SavedThenRetired
    /// It was activated on the chosen silo while nothing was saved, then created there, and then retired.
    | ActivatedThenCreated

/// Issue #35, 35C and 35D: Recompute saves RecomputeStarted and then reads its Repository. These tests put that Repository's
/// new activation on the other silo while the same Recompute turn is still running.
///
/// The PromotionSet and Repository grains are real and run in two Orleans silos over loopback, sharing JSON grain storage.
/// RepositoryName, Branch, Reference, DirectoryVersion and Artifact are test doubles.
[<NonParallelizable>]
type PromotionSetColdRepositoryTests() =

    /// Poll until `condition` holds, and fail with `failure` after 30 seconds.
    let waitFor (failure: string) (condition: unit -> Task<bool>) =
        task {
            let elapsed = Diagnostics.Stopwatch.StartNew()
            let mutable met = false

            while not met do
                let! result = condition ()
                met <- result

                if not met then
                    if elapsed.Elapsed > TimeSpan.FromSeconds 30.0 then Assert.Fail failure
                    do! Task.Delay 50
        }

    /// Recompute a PromotionSet that is active on `home` while its Repository has no activation, and require the
    /// Repository's only new activation to be on `destination`. An `OnlySaved` Repository needs the hint on Recompute to
    /// choose the silo. Otherwise it was active on `destination` before, and Recompute is sent without a hint, as an HTTP
    /// request would send it.
    let recomputeWithColdRepository history (silos: InProcessSilo array) (home: InProcessSilo) (destination: InProcessSilo) =
        task {
            let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let promotionSetId, targetBranchId = Guid.NewGuid(), Guid.NewGuid()
            let storage = home.Storage
            let creationCommands = ConcurrentQueue<string>()
            let clearedNames = ConcurrentQueue<string>()

            /// Accept a command that Repository creation sends to a test double.
            let accept command (metadata: EventMetadata) (properties: (string * obj) list) =
                creationCommands.Enqueue command
                let accepted = GraceReturnValue.Create "Accepted." metadata.CorrelationId

                for name, value in properties do
                    accepted.Properties[ name ] <- value

                box (Task.FromResult(Ok accepted: GraceResult<string>))

            let promotion links =
                { ReferenceDto.Default with
                    ReferenceId = Guid.NewGuid()
                    RepositoryId = repositoryId
                    BranchId = Guid.NewGuid()
                    DirectoryId = Guid.NewGuid()
                    ReferenceType = ReferenceType.Promotion
                    Links = links
                }

            // The input and the receiving Branch each replace the same binary file, so every Recompute is Blocked.
            let original, receiving = promotion [], promotion []
            let input = promotion [ ReferenceLinkType.BasedOn original.ReferenceId ]

            let contentHash directoryVersionId =
                String.replicate
                    64
                    (if directoryVersionId = original.DirectoryId then "a"
                     elif directoryVersionId = receiving.DirectoryId then "b"
                     else "c")

            let directoryVersion directoryVersionId =
                let hash = contentHash directoryVersionId

                let root = DirectoryVersion(RepositoryId = repositoryId, DirectoryVersionId = directoryVersionId, RelativePath = Constants.RootDirectoryPath)

                root.Files.Add(FileVersion(RelativePath = "conflict.bin", IsBinary = true, Sha256Hash = hash, Blake3Hash = hash, Size = 1L))

                let entries =
                    root.Files
                    |> Seq.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

                root.Sha256Hash <- computeSha256ForDirectoryEntries root.RelativePath entries
                root.Blake3Hash <- computeBlake3ForDirectory root.RelativePath entries
                { DirectoryVersionDto.Default with DirectoryVersion = root }

            // The PromotionSet's silo sends its Repository calls, as Grace.Server's own client does.
            let factory =
                /// Only the grains below use GUID keys. RepositoryName uses a scoped string key.
                let resolveById (kind: Type) (key: Guid) =
                    let grainId = GrainId.Create(kind.Name, string key)
                    let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.0)

                    if kind = typeof<IRepositoryActor> then
                        box (home.GrainFactory.GetGrain<IRepositoryActor> key)
                    elif kind = typeof<IBranchActor> then
                        ActorTestHarness.dispatchProxy<IBranchActor> (fun methodInfo arguments ->
                            if methodInfo.Name = "Handle" then
                                let metadata = arguments[1] :?> EventMetadata

                                match arguments[0] :?> BranchCommand with
                                | BranchCommand.Create (branchId, _, _, _, _, _, _, branchRepositoryId, _, _, _, _) ->
                                    accept $"Create Branch {branchId} in {branchRepositoryId}" metadata []
                                | BranchCommand.Promote (referenceId, directoryVersionId, _, _, _, _, _) ->
                                    accept $"Promote {directoryVersionId} on Branch {key}" metadata [ nameof ReferenceId, box referenceId ]
                                | command -> failwith $"Unexpected Branch command {command}."
                            elif methodInfo.Name = "GetLatestPromotion" then
                                box (Task.FromResult ReferenceDto.Default)
                            else
                                box (Task.FromResult { BranchDto.Default with BranchId = targetBranchId; RepositoryId = repositoryId; BasedOn = receiving }))
                        |> ActorTestHarness.turnGated<IFirstBlockedBranchActor> turns grainId
                        |> box
                    elif kind = typeof<IReferenceActor> then
                        ActorTestHarness.dispatchProxy<IReferenceActor> (fun _ _ ->
                            [ original; receiving; input ]
                            |> List.find (fun reference -> reference.ReferenceId = key)
                            |> Task.FromResult
                            |> box)
                        |> ActorTestHarness.turnGated<IFirstBlockedReferenceActor> turns grainId
                        |> box
                    elif kind = typeof<IDirectoryVersionActor> then
                        ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo arguments ->
                            match methodInfo.Name with
                            | "Exists" -> box (Task.FromResult false)
                            | "Handle" ->
                                match arguments[0] :?> DirectoryVersionCommand with
                                | DirectoryVersionCommand.Create (created, _) ->
                                    accept $"Create DirectoryVersion {created.DirectoryVersionId} in {created.RepositoryId}" (arguments[1] :?> EventMetadata) []
                                | command -> failwith $"Unexpected DirectoryVersion command {command}."
                            | "Get" -> box (Task.FromResult(directoryVersion key))
                            | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable [| directoryVersion key |]))
                            | name -> failwith $"Unexpected DirectoryVersion call {name}.")
                        |> ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId
                        |> box
                    elif kind = typeof<IArtifactActor> then
                        // Blocked is saved without a report, so nothing is uploaded.
                        ActorTestHarness.dispatchProxy<IArtifactActor> (fun _ _ -> failwith "Report unavailable")
                        |> ActorTestHarness.turnGated<IFirstBlockedArtifactActor> turns grainId
                        |> box
                    else
                        failwith $"Unexpected grain {kind.Name}."

                ActorTestHarness.grainFactory (fun kind key ->
                    if kind = typeof<IRepositoryNameActor> then
                        ActorTestHarness.clearingNameGrain<IRepositoryNameActor> key "ClearRepositoryId" clearedNames.Enqueue
                    else
                        resolveById kind (unbox<Guid> key))

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                        let previousServerLogging = Grace.Server.ApplicationContext.loggerFactory
                        Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown
                        Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                        try
                            let promotionSet = home.GrainFactory.GetGrain<IPromotionSetActor> promotionSetId
                            let repository = home.GrainFactory.GetGrain<IRepositoryActor> repositoryId
                            let management = home.GrainFactory.GetGrain<IManagementGrain> 0L
                            let promotionSetGrain, repositoryGrain = promotionSet.GetGrainId(), repository.GetGrainId()
                            let addresses = silos |> Array.map (fun silo -> silo.Address)

                            let promotionSetEvent eventType : StoredPromotionSetEvent =
                                {
                                    Event = eventType
                                    Metadata = EventMetadata.New "seed" "contributor"
                                    RecomputeIdentity = Skippable.Skip
                                    BlockedDetails = Skippable.Skip
                                }

                            let repositoryCreated =
                                RepositoryEventType.Created("cold-repository", repositoryId, ownerId, organizationId, ObjectStorageProvider.Unknown)

                            if history <> ActivatedThenCreated then
                                storage.Seed(
                                    repositoryGrain,
                                    List<RepositoryEvent>(
                                        [
                                            { Event = repositoryCreated; Metadata = EventMetadata.New "seed" "contributor" }
                                        ]
                                    )
                                )

                            storage.Seed(
                                promotionSetGrain,
                                List<StoredPromotionSetEvent>(
                                    [
                                        promotionSetEvent (
                                            PromotionSetEventType.Created(
                                                promotionSetId,
                                                ownerId,
                                                organizationId,
                                                repositoryId,
                                                targetBranchId,
                                                ResourceVisibility.Public,
                                                ResourceOwnership.RepositoryOwned,
                                                Option.None
                                            )
                                        )
                                        promotionSetEvent (
                                            PromotionSetEventType.InputPromotionsUpdated [ {
                                                                                               BranchId = input.BranchId
                                                                                               ReferenceId = input.ReferenceId
                                                                                               DirectoryVersionId = input.DirectoryId
                                                                                           } ]
                                        )
                                    ]
                                )
                            )

                            /// Which silos hold an activation of `grain` now, from every silo's activation list.
                            let activeOn grain =
                                task {
                                    let! statistics = management.GetDetailedGrainStatistics(null, addresses)

                                    return
                                        statistics
                                        |> Array.filter (fun row -> row.GrainId = grain)
                                        |> Array.map (fun row -> row.SiloAddress)
                                }

                            let! warmSet = ColdGrainPlacement.onSilo home.Address (fun () -> promotionSet.Get "warm")
                            Assert.That(warmSet.PromotionSetId, Is.EqualTo promotionSetId)
                            let! setBefore = activeOn promotionSetGrain
                            Assert.That(setBefore, Is.EqualTo [| home.Address |])

                            let received (context: IIncomingGrainCallContext) duringHandle =
                                {
                                    Silo = context.TargetContext.Address.SiloAddress
                                    Activation = context.TargetContext.Address.ActivationId
                                    Source = if context.SourceId.HasValue then Some context.SourceId.Value else Option.None
                                    DuringHandle = duringHandle
                                }

                            // Each storage operation on the Repository, with the Cosmos partition and document ID that Grace.Server's own
                            // provider gives it for the request that is running then.
                            let documents = ConcurrentQueue<string * string * string>()

                            let documentIds =
                                Grace.Server.Orleans.GraceDocumentIdProvider(
                                    Microsoft.Extensions.Options.Options.Create(Orleans.Configuration.ClusterOptions(ServiceId = home.ClusterId)),
                                    Grace.Server.Orleans.GracePartitionKeyProvider()
                                )
                                :> Orleans.Persistence.Cosmos.IDocumentIdProvider

                            let recordDocument operation grain =
                                if grain = repositoryGrain then
                                    let struct (documentId, partition) =
                                        documentIds
                                            .GetDocumentIdentifiers(StateName.Repository, grain)
                                            .AsTask()
                                            .GetAwaiter()
                                            .GetResult()

                                    documents.Enqueue(operation, partition, documentId)

                            /// Activate the Repository on `destination` while nothing is saved, then create it without a hint, as
                            /// an HTTP request to `home` would. Returns the activation that did both.
                            let activateThenCreate () =
                                task {
                                    let saves, sent = ConcurrentQueue<GrainId>(), ConcurrentQueue<string>()
                                    let calls = ConcurrentQueue<string * ReceivedGrainCall>()
                                    storage.BeforeRead <- recordDocument "read"

                                    storage.BeforeWrite <-
                                        fun grain ->
                                            saves.Enqueue grain
                                            recordDocument "write" grain

                                    InProcessSilo.Incoming <-
                                        Func<_, _> (fun context ->
                                            if context.TargetId = repositoryGrain then
                                                calls.Enqueue(context.MethodName, received context false)

                                            context.Invoke())

                                    // Orleans registers each activation in its in-memory directory, so count only calls to Grace's grains.
                                    // The Library catalog needs services this silo does not have, so its call stops here.
                                    InProcessSilo.Outgoing <-
                                        Func<_, _> (fun context ->
                                            if context.SourceId = Nullable repositoryGrain
                                               && context.InterfaceMethod.DeclaringType.Assembly = typeof<IRepositoryActor>.Assembly then
                                                sent.Enqueue context.MethodName

                                            if context.MethodName = "InitializeCatalog" then
                                                context.Result <- null
                                                Task.CompletedTask
                                            else
                                                context.Invoke())

                                    let! missing = ColdGrainPlacement.onSilo destination.Address (fun () -> repository.Get "before-create")
                                    Assert.That(missing, Is.EqualTo RepositoryDto.Default)
                                    let! active = activeOn repositoryGrain
                                    Assert.That(active, Is.EqualTo [| destination.Address |])

                                    // That activation saved nothing and called no other Grace grain.
                                    Assert.That(saves, Is.Empty)
                                    Assert.That(sent, Is.Empty)
                                    Assert.That(clearedNames, Is.Empty)
                                    Assert.That(creationCommands, Is.Empty)
                                    Assert.That(storage.Stored<List<RepositoryEvent>> repositoryGrain, Is.EqualTo Option.None)

                                    Assert.That(RequestContext.Get IPlacementDirector.PlacementHintKey, Is.Null)

                                    let! creation =
                                        repository.Handle
                                            (RepositoryCommand.Create("cold-repository", repositoryId, ownerId, organizationId, ObjectStorageProvider.Unknown))
                                            (EventMetadata.New "create" "contributor")

                                    Assert.That(Result.isOk creation, Is.True, $"%A{creation}")

                                    // The same activation received both calls, and Create saved the Repository once.
                                    let activation = (snd (Seq.head calls)).Activation

                                    Assert.That(
                                        calls
                                        |> Seq.map (fun (name, call) -> name, call.Silo, call.Activation),
                                        Is.EqualTo [ "Get", destination.Address, activation
                                                     "Handle", destination.Address, activation ]
                                    )

                                    Assert.That(saves, Is.EqualTo [ repositoryGrain ])

                                    Assert.That(
                                        storage
                                            .Stored<List<RepositoryEvent>>(
                                                repositoryGrain
                                            )
                                            .Value
                                        |> Seq.map (fun saved -> saved.Event),
                                        Is.EqualTo [ repositoryCreated ]
                                    )

                                    // The name clear goes through the test client, while the catalog call goes through the silo.
                                    Assert.That(clearedNames, Is.EqualTo [ $"{ownerId}|{organizationId}|cold-repository" ])
                                    Assert.That(sent, Is.EqualTo [ "InitializeCatalog" ])

                                    let branchId = Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId
                                    let directoryVersionId = Grace.Actors.Repository.buildInitialWorkflowId "directory-version" repositoryId

                                    Assert.That(
                                        creationCommands,
                                        Is.EqualTo [ $"Create Branch {branchId} in {repositoryId}"
                                                     $"Create DirectoryVersion {directoryVersionId} in {repositoryId}"
                                                     $"Promote {directoryVersionId} on Branch {branchId}" ]
                                    )

                                    return activation
                                }

                            /// Retire the Repository's activation on `destination`, and wait until no silo has one.
                            let retire () =
                                task {
                                    let! active = activeOn repositoryGrain
                                    Assert.That(active, Is.EqualTo [| destination.Address |])

                                    do!
                                        repository
                                            .AsReference<IGrainManagementExtension>()
                                            .DeactivateOnIdle()

                                    do!
                                        waitFor "The Repository did not retire." (fun () ->
                                            task {
                                                let! active = activeOn repositoryGrain
                                                return Array.isEmpty active
                                            })
                                }

                            let! retiredActivation =
                                task {
                                    match history with
                                    | OnlySaved -> return Option.None
                                    | SavedThenRetired ->
                                        let! warm = ColdGrainPlacement.onSilo destination.Address (fun () -> repository.Get "warm")
                                        Assert.That(warm.RepositoryId, Is.EqualTo repositoryId)
                                        do! retire ()
                                        return Option.None
                                    | ActivatedThenCreated ->
                                        let! activation = activateThenCreate ()
                                        do! retire ()
                                        return Some activation
                                }

                            let! repositoryBefore = activeOn repositoryGrain
                            Assert.That(repositoryBefore, Is.Empty)
                            let handles, gets = ConcurrentQueue<ReceivedGrainCall>(), ConcurrentQueue<ReceivedGrainCall>()
                            let loaded = ConcurrentQueue<RepositoryDto>()
                            let lastSavedAtActivation = ConcurrentQueue<StoredPromotionSetEvent>()
                            use handling = new Threading.ManualResetEventSlim(false)

                            let savedEvents () =
                                storage
                                    .Stored<List<StoredPromotionSetEvent>>(
                                        promotionSetGrain
                                    )
                                    .Value

                            storage.BeforeRead <-
                                fun grain ->
                                    recordDocument "read" grain

                                    if grain = repositoryGrain then
                                        lastSavedAtActivation.Enqueue(Seq.last (savedEvents ()))

                            InProcessSilo.Incoming <-
                                Func<_, _> (fun context ->
                                    task {
                                        if context.TargetId = promotionSetGrain
                                           && context.MethodName = "Handle" then
                                            handles.Enqueue(received context handling.IsSet)
                                            handling.Set()

                                            try
                                                do! context.Invoke()
                                            finally
                                                handling.Reset()
                                        elif context.TargetId = repositoryGrain
                                             && context.MethodName = "Get" then
                                            gets.Enqueue(received context handling.IsSet)
                                            do! context.Invoke()
                                            loaded.Enqueue(context.Result :?> RepositoryDto)
                                        else
                                            do! context.Invoke()
                                    }
                                    :> Task)

                            let correlationId = $"recompute-{promotionSetId:N}"

                            let recompute () =
                                promotionSet.Handle
                                    (PromotionSetCommand.RecomputeStepsIfStale(Some "cold Repository"))
                                    (EventMetadata.New correlationId "contributor")

                            let! result =
                                if history = OnlySaved then
                                    ColdGrainPlacement.onSilo destination.Address recompute
                                else
                                    recompute ()

                            Assert.That(Result.isError result, Is.True, "The conflict must block this Recompute.")
                            Assert.That(RequestContext.Get IPlacementDirector.PlacementHintKey, Is.Null)

                            // One Handle call, on the silo where the PromotionSet was already active, saved both events.
                            let handle = Seq.exactlyOne handles
                            Assert.That(handle.Silo, Is.EqualTo home.Address)

                            match savedEvents ()
                                  |> Seq.filter (fun saved -> saved.Metadata.CorrelationId = correlationId)
                                  |> Seq.map (fun saved -> saved.Event)
                                  |> Seq.toList
                                with
                            | [ PromotionSetEventType.RecomputeStarted _; PromotionSetEventType.Blocked _ ] -> ()
                            | events -> Assert.Fail $"Expected RecomputeStarted then Blocked, but found {events}."

                            // The Repository loaded once, and by then RecomputeStarted was the last saved event.
                            let lastSaved = Seq.exactlyOne lastSavedAtActivation
                            Assert.That(lastSaved.Metadata.CorrelationId, Is.EqualTo correlationId)

                            Assert.That(
                                (match lastSaved.Event with
                                 | PromotionSetEventType.RecomputeStarted _ -> true
                                 | _ -> false),
                                Is.True,
                                $"{lastSaved.Event}"
                            )

                            // Every Repository read came from that Handle call and reached the one new activation.
                            Assert.That(gets, Is.Not.Empty)

                            for get in gets do
                                Assert.That(get.Silo, Is.EqualTo destination.Address)
                                Assert.That(get.Activation, Is.EqualTo (Seq.head gets).Activation)
                                Assert.That(get.Source, Is.EqualTo(Some promotionSetGrain))
                                Assert.That(get.DuringHandle, Is.True)

                            for repositoryDto in loaded do
                                Assert.That(
                                    (repositoryDto.OwnerId, repositoryDto.OrganizationId, repositoryDto.RepositoryId),
                                    Is.EqualTo((ownerId, organizationId, repositoryId))
                                )

                            // The read before Create, the write in Create, and the cold read all named one document in the
                            // Repository's own partition.
                            match retiredActivation with
                            | Some activation ->
                                Assert.That((Seq.head gets).Activation, Is.Not.EqualTo activation)
                                let _, _, documentId = Seq.head documents

                                Assert.That(
                                    documents,
                                    Is.EqualTo [ for operation in [ "read"; "write"; "read" ] -> operation, string repositoryId, documentId ]
                                )
                            | Option.None -> ()

                            let! setAfter = activeOn promotionSetGrain
                            let! repositoryAfter = activeOn repositoryGrain
                            Assert.That(setAfter, Is.EqualTo [| home.Address |])
                            Assert.That(repositoryAfter, Is.EqualTo [| destination.Address |])

                            TestContext.Out.WriteLine(
                                $"PromotionSet {promotionSetId} on {home.Address}, cold Repository {repositoryId} activated on {(Seq.head gets).Silo} as {(Seq.head gets).Activation} for {gets.Count} Gets."
                            )
                        finally
                            storage.BeforeRead <- ignore
                            storage.BeforeWrite <- ignore
                            InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                            InProcessSilo.Outgoing <- Func<_, _>(fun context -> context.Invoke())
                            Grace.Server.ApplicationContext.loggerFactory <- previousServerLogging
                            Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    }
                    :> Task)
        }

    /// Run 20 rounds on two silos. Each silo takes both parts, and half of the rounds keep the Repository with its
    /// PromotionSet, so load or a fixed preference for one silo cannot pass every round.
    let recomputeOnBothSilos history =
        task {
            use! first = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
            use! second = InProcessSilo.Start(TimeSpan.FromSeconds 30.0, first)
            let silos = [| first; second |]
            let addresses = silos |> Array.map (fun silo -> silo.Address)

            // Orleans ignores a hint that names a silo the caller does not know yet.
            for silo in silos do
                let management = silo.GrainFactory.GetGrain<IManagementGrain> 0L

                do!
                    waitFor $"{silo.Address} did not see both silos." (fun () ->
                        task {
                            let! active = management.GetHosts true

                            return
                                HashSet(active.Keys).SetEquals addresses
                                && silo.KnownSilos.SetEquals addresses
                        })

            TestContext.Out.WriteLine($"Active silos {addresses[0]} and {addresses[1]}")

            for _ in 1..5 do
                do! recomputeWithColdRepository history silos first second
                do! recomputeWithColdRepository history silos second first
                do! recomputeWithColdRepository history silos first first
                do! recomputeWithColdRepository history silos second second
        }

    /// The test chooses where the cold Repository activates.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeActivatesItsColdRepositoryOnTheChosenSilo(retired: bool) = recomputeOnBothSilos (if retired then SavedThenRetired else OnlySaved)

    /// A read before Create chooses the Repository's silo and saves nothing. Create then runs in that activation, and after
    /// it retires, Recompute without a hint loads the Repository on the same silo.
    ///
    /// This holds because the PromotionSet's silo also sent the read and Create, and Recompute follows before that silo drops
    /// the Repository's address.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeReloadsARepositoryOnTheSiloChosenBeforeItsCreate() = recomputeOnBothSilos ActivatedThenCreated
