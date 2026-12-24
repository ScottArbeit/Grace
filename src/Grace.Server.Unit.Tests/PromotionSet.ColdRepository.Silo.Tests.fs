namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Shared
open Grace.Shared.Services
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
    /// its address behind, and Orleans sends the next call there without looking at the hint. To move a grain that will
    /// retire first, use this for the call that first activates it.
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

/// Issue #35, 35C and 35D: Recompute saves RecomputeStarted and then reads its Repository. These tests put that Repository's
/// new activation on the other silo while the same Recompute turn is still running.
///
/// The PromotionSet and Repository grains are real and run in two Orleans silos over loopback, sharing JSON grain storage.
/// Branch, Reference, DirectoryVersion and Artifact are test doubles.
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
    /// Repository's only new activation to be on `destination`. With `retired`, the Repository was active on `destination`
    /// before, and Recompute is sent without a hint, as an HTTP request would send it. Otherwise it has only been saved, and
    /// the hint on Recompute chooses the silo.
    let recomputeWithColdRepository retired (silos: InProcessSilo array) (home: InProcessSilo) (destination: InProcessSilo) =
        task {
            let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let promotionSetId, targetBranchId = Guid.NewGuid(), Guid.NewGuid()
            let storage = home.Storage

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
                ActorTestHarness.grainFactory (fun kind key ->
                    let key = unbox<Guid> key
                    let grainId = GrainId.Create(kind.Name, string key)
                    let turns = SimulatedGrainTurns(string grainId, TimeSpan.FromSeconds 5.0)

                    if kind = typeof<IRepositoryActor> then
                        box (home.GrainFactory.GetGrain<IRepositoryActor> key)
                    elif kind = typeof<IBranchActor> then
                        ActorTestHarness.dispatchProxy<IBranchActor> (fun _ _ ->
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
                        ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" -> box (Task.FromResult(directoryVersion key))
                            | "GetRecursiveDirectoryVersions" -> box (Task.FromResult [| directoryVersion key |])
                            | name -> failwith $"Unexpected DirectoryVersion call {name}.")
                        |> ActorTestHarness.turnGated<IGatedDirectoryVersionActor> turns grainId
                        |> box
                    elif kind = typeof<IArtifactActor> then
                        // Blocked is saved without a report, so nothing is uploaded.
                        ActorTestHarness.dispatchProxy<IArtifactActor> (fun _ _ -> failwith "Report unavailable")
                        |> ActorTestHarness.turnGated<IFirstBlockedArtifactActor> turns grainId
                        |> box
                    else
                        failwith $"Unexpected grain {kind.Name}.")

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                        Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.Unknown

                        try
                            let promotionSet = home.GrainFactory.GetGrain<IPromotionSetActor> promotionSetId
                            let repository = home.GrainFactory.GetGrain<IRepositoryActor> repositoryId
                            let management = home.GrainFactory.GetGrain<IManagementGrain> 0L
                            let promotionSetGrain, repositoryGrain = promotionSet.GetGrainId(), repository.GetGrainId()
                            let addresses = silos |> Array.map (fun silo -> silo.Address)

                            let promotionSetEvent eventType : StoredPromotionSetEvent =
                                { Event = eventType; Metadata = EventMetadata.New "seed" "contributor"; BlockedDetails = Skippable.Skip }

                            storage.Seed(
                                repositoryGrain,
                                List<RepositoryEvent>(
                                    [
                                        {
                                            Event =
                                                RepositoryEventType.Created(
                                                    "cold-repository",
                                                    repositoryId,
                                                    ownerId,
                                                    organizationId,
                                                    ObjectStorageProvider.Unknown
                                                )
                                            Metadata = EventMetadata.New "seed" "contributor"
                                        }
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

                            if retired then
                                let! warm = ColdGrainPlacement.onSilo destination.Address (fun () -> repository.Get "warm")
                                Assert.That(warm.RepositoryId, Is.EqualTo repositoryId)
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

                            let! repositoryBefore = activeOn repositoryGrain
                            Assert.That(repositoryBefore, Is.Empty)
                            let handles, gets = ConcurrentQueue<ReceivedGrainCall>(), ConcurrentQueue<ReceivedGrainCall>()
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
                                    if grain = repositoryGrain then
                                        lastSavedAtActivation.Enqueue(Seq.last (savedEvents ()))

                            let received (context: IIncomingGrainCallContext) =
                                {
                                    Silo = context.TargetContext.Address.SiloAddress
                                    Activation = context.TargetContext.Address.ActivationId
                                    Source = if context.SourceId.HasValue then Some context.SourceId.Value else Option.None
                                    DuringHandle = handling.IsSet
                                }

                            InProcessSilo.Incoming <-
                                Func<_, _> (fun context ->
                                    task {
                                        if context.TargetId = promotionSetGrain
                                           && context.MethodName = "Handle" then
                                            handles.Enqueue(received context)
                                            handling.Set()

                                            try
                                                do! context.Invoke()
                                            finally
                                                handling.Reset()
                                        else
                                            if context.TargetId = repositoryGrain
                                               && context.MethodName = "Get" then
                                                gets.Enqueue(received context)

                                            do! context.Invoke()
                                    }
                                    :> Task)

                            let correlationId = $"recompute-{promotionSetId:N}"

                            let recompute () =
                                promotionSet.Handle
                                    (PromotionSetCommand.RecomputeStepsIfStale(Some "cold Repository"))
                                    (EventMetadata.New correlationId "contributor")

                            let! result =
                                if retired then
                                    recompute ()
                                else
                                    ColdGrainPlacement.onSilo destination.Address recompute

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

                            let! setAfter = activeOn promotionSetGrain
                            let! repositoryAfter = activeOn repositoryGrain
                            Assert.That(setAfter, Is.EqualTo [| home.Address |])
                            Assert.That(repositoryAfter, Is.EqualTo [| destination.Address |])

                            TestContext.Out.WriteLine(
                                $"PromotionSet {promotionSetId} on {home.Address}, cold Repository {repositoryId} activated on {(Seq.head gets).Silo} as {(Seq.head gets).Activation} for {gets.Count} Gets."
                            )
                        finally
                            storage.BeforeRead <- ignore
                            InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                            Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    }
                    :> Task)
        }

    /// The test chooses where the cold Repository activates. Each silo takes both parts, and half of the rounds keep the
    /// Repository with its PromotionSet, so load or a fixed preference for one silo cannot pass every round.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeActivatesItsColdRepositoryOnTheChosenSilo(retired: bool) =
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
                do! recomputeWithColdRepository retired silos first second
                do! recomputeWithColdRepository retired silos second first
                do! recomputeWithColdRepository retired silos first first
                do! recomputeWithColdRepository retired silos second second
        }
