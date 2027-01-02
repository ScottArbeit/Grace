namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Actors.PromotionSet
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.DirectoryVersion
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Text.Json.Serialization
open System.Threading.Tasks

/// Issue #1679 on the Orleans runtime: one DirectoryVersion's stored state can't be read when Orleans activates it.
/// The placement hint names another silo, and the test confirms that silo once the read works. Recompute must fail and be
/// retryable, and must save no merged tree. These tests never send Apply.
///
/// Two in-process silos host the real PromotionSet grain and the real grains of the submitted, receiving and base trees.
/// Simulated: grain storage and its read failure, Blob responses, and every other grain, which `IncompleteTreeFixture`
/// supplies. That includes the merged DirectoryVersions, which are stored without the checks that need uploaded files.
[<NonParallelizable>]
type FailedDirectoryVersionReadSiloTests() =

    /// Waits until both silos can place grains on each other. Orleans ignores a hint for a silo the caller doesn't know.
    let waitForBothSilos (silos: InProcessSilo list) =
        task {
            let addresses = silos |> List.map (fun silo -> silo.Address)
            let deadline = DateTime.UtcNow.AddSeconds 25.0

            let ready () = silos |> List.forall (fun silo -> silo.KnownSilos.SetEquals addresses)

            while not (ready ()) && DateTime.UtcNow < deadline do
                do! Task.Delay 50

            Assert.That(ready (), Is.True, "The silos did not see each other.")
        }

    /// A root and every DirectoryVersion stored below it.
    let rec treeUnder (fixture: IncompleteTreeFixture) directoryVersionId =
        [
            for event in fixture.StoredEvents directoryVersionId do
                match event with
                | DirectoryVersionEventType.Created directoryVersion ->
                    directoryVersion

                    for child in directoryVersion.Directories do
                        yield! treeUnder fixture child
                | _ -> ()
        ]

    let directoryVersionGrain (silo: InProcessSilo) (id: DirectoryVersionId) = silo.GrainFactory.GetGrain<IDirectoryVersionActor> id

    /// Stores each DirectoryVersion in the silos' shared storage as its Created event.
    let seed (home: InProcessSilo) (directoryVersions: DirectoryVersion list) =
        for directoryVersion in directoryVersions do
            home.Storage.Seed(
                (directoryVersionGrain home directoryVersion.DirectoryVersionId).GetGrainId(),
                List<DirectoryVersionEvent>(
                    [
                        ({ Event = DirectoryVersionEventType.Created directoryVersion; Metadata = EventMetadata.New "create" "alice" }: DirectoryVersionEvent)
                    ]
                )
            )

    /// Resolves the `hosted` DirectoryVersions and every PromotionSet to grains in the silos, and the rest to the fixture's.
    let hostedFactory (home: InProcessSilo) (simulated: IGrainFactory) (hosted: HashSet<DirectoryVersionId>) =
        ActorTestHarness.grainFactory (fun grainInterface key ->
            if grainInterface = typeof<IDirectoryVersionActor> then
                let id = unbox<Guid> key

                if hosted.Contains id then
                    box (directoryVersionGrain home id)
                else
                    box (simulated.GetGrain<IDirectoryVersionActor> id)
            elif grainInterface = typeof<IPromotionSetActor> then
                box (home.GrainFactory.GetGrain<IPromotionSetActor>(unbox<Guid> key))
            else
                // The simulated factory resolves every grain from its interface type and key.
                typeof<IGrainFactory>.GetMethods()
                |> Array.find (fun candidate ->
                    candidate.Name = "GetGrain"
                    && candidate.IsGenericMethodDefinition
                    && (candidate.GetParameters()
                        |> Array.map (fun parameter -> parameter.ParameterType))
                        =
                        [| key.GetType(); typeof<string> |])
                |> fun getGrain -> getGrain.MakeGenericMethod(grainInterface).Invoke(simulated, [| key; null |]))

    /// Makes one leaf directory of one side's tree unreadable, and then readable again.
    [<TestCase("submitted", "src/deep")>]
    [<TestCase("receiving", "docs")>]
    [<TestCase("base", "docs")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecomputeFailsWhileADirectoryCannotBeReadAndThenKeepsEveryFile(side: string, unreadablePath: string) =
        task {
            let fixture = IncompleteTreeFixture()
            use! home = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
            use! other = InProcessSilo.Start(TimeSpan.FromSeconds 30.0, home)
            do! waitForBothSilos [ home; other ]

            do!
                fixture.Run(fun () ->
                    task {
                        let simulated = Grace.Actors.Context.orleansClient
                        let storage = home.Storage
                        let promotionSetId = Guid.NewGuid()

                        let! input = simulated.GetGrain<IReferenceActor>(fixture.InputReferenceId).Get "setup"
                        let! branch = simulated.GetGrain<IBranchActor>(fixture.BranchId).Get "setup"

                        let basedOn =
                            input.Links
                            |> Seq.pick (fun link ->
                                match link with
                                | ReferenceLinkType.BasedOn referenceId -> Some referenceId
                                | _ -> Option.None)

                        let! baseReference = simulated.GetGrain<IReferenceActor>(basedOn).Get "setup"

                        let root =
                            match side with
                            | "submitted" -> input.DirectoryId
                            | "receiving" -> branch.BasedOn.DirectoryId
                            | _ -> baseReference.DirectoryId

                        let stored =
                            [ input.DirectoryId; branch.BasedOn.DirectoryId; baseReference.DirectoryId ]
                            |> List.collect (treeUnder fixture)
                            |> List.distinctBy (fun directoryVersion -> directoryVersion.DirectoryVersionId)

                        let unreadable =
                            treeUnder fixture root
                            |> List.find (fun directoryVersion -> string directoryVersion.RelativePath = unreadablePath)

                        Assert.That(unreadable.Directories, Is.Empty)
                        let hosted = HashSet(stored |> List.map (fun directoryVersion -> directoryVersion.DirectoryVersionId))
                        let unreadableGrain = (directoryVersionGrain home unreadable.DirectoryVersionId).GetGrainId()
                        let promotionSet = home.GrainFactory.GetGrain<IPromotionSetActor> promotionSetId

                        seed home stored

                        storage.Seed(
                            promotionSet.GetGrainId(),
                            List<StoredPromotionSetEvent>(
                                [
                                    PromotionSetEventType.Created(
                                        promotionSetId,
                                        unreadable.OwnerId,
                                        unreadable.OrganizationId,
                                        fixture.RepositoryId,
                                        fixture.BranchId,
                                        ResourceVisibility.Public,
                                        ResourceOwnership.RepositoryOwned,
                                        Option.None
                                    )
                                    PromotionSetEventType.InputPromotionsUpdated
                                        [
                                            { BranchId = input.BranchId; ReferenceId = input.ReferenceId; DirectoryVersionId = input.DirectoryId }
                                        ]
                                ]
                                |> List.map (fun event ->
                                    ({
                                        Event = event
                                        Metadata = EventMetadata.New "setup" "alice"
                                        RecomputeIdentity = Skippable.Skip
                                        BlockedDetails = Skippable.Skip
                                    }
                                    : StoredPromotionSetEvent))
                            )
                        )

                        /// The PromotionSet events that one command saved.
                        let savedBy correlationId =
                            storage.Stored<List<StoredPromotionSetEvent>>(promotionSet.GetGrainId()).Value
                            |> Seq.filter (fun saved -> saved.Metadata.CorrelationId = correlationId)
                            |> Seq.map (fun saved -> saved.Event)
                            |> Seq.toList

                        let recompute correlationId =
                            ColdGrainPlacement.onSilo other.Address (fun () ->
                                promotionSet.Handle (PromotionSetCommand.RecomputeStepsIfStale Option.None) (EventMetadata.New correlationId "alice"))

                        let failedReads = ConcurrentQueue<GrainId>()
                        let unreadableRanOn = ConcurrentQueue<SiloAddress>()
                        let callersRanOn = ConcurrentQueue<SiloAddress>()

                        /// The PromotionSet and every readable DirectoryVersion.
                        let callers =
                            promotionSet.GetGrainId()
                            :: [
                                for id in hosted do
                                    if id <> unreadable.DirectoryVersionId then
                                        (directoryVersionGrain home id).GetGrainId()
                            ]

                        try
                            // Trees that existed before the test, and the PromotionSet, are Orleans grains. The rest stay simulated.
                            Grace.Actors.Context.setOrleansClient (hostedFactory home simulated hosted)

                            InProcessSilo.Incoming <-
                                Func<_, _>(fun context ->
                                    if context.TargetId = unreadableGrain then
                                        unreadableRanOn.Enqueue context.TargetContext.Address.SiloAddress
                                    elif List.contains context.TargetId callers then
                                        callersRanOn.Enqueue context.TargetContext.Address.SiloAddress

                                    context.Invoke())

                            // Everything except the unreadable directory is already active on the PromotionSet's silo.
                            let! before = ColdGrainPlacement.onSilo home.Address (fun () -> promotionSet.Get "warm")
                            Assert.That(before.PromotionSetId, Is.EqualTo promotionSetId)

                            for id in hosted do
                                if id <> unreadable.DirectoryVersionId then
                                    let! warm = ColdGrainPlacement.onSilo home.Address (fun () -> (directoryVersionGrain home id).Get "warm")
                                    Assert.That(warm.DirectoryVersion.DirectoryVersionId, Is.EqualTo id)

                            storage.BeforeRead <-
                                fun grainId ->
                                    if grainId = unreadableGrain then
                                        failedReads.Enqueue grainId
                                        raise (TimeoutException "Simulated: this DirectoryVersion's storage read timed out.")

                            // The root runs on `home`, so its error reaches this caller on `other` through Orleans' serializer.
                            let! readError =
                                task {
                                    try
                                        let! listing =
                                            ColdGrainPlacement.onSilo other.Address (fun () ->
                                                (directoryVersionGrain other root).GetRecursiveDirectoryVersions false "read-while-failing")

                                        return failwith $"The listing answered {listing.Value.Length} DirectoryVersions."
                                    with :? InvalidOperationException as ex ->
                                        return ex.Message
                                }

                            Assert.That(readError, Is.EqualTo $"DirectoryVersion {root} could not be read completely.")
                            let readsBeforeRecompute = failedReads.Count
                            Assert.That(readsBeforeRecompute, Is.GreaterThan 0)

                            let! failed = recompute "while-failing"
                            let! afterFailure = promotionSet.Get "after-failure"
                            Assert.That(failedReads.Count, Is.GreaterThan readsBeforeRecompute)
                            Assert.That(unreadableRanOn, Is.Empty, "A grain whose state can't be read must not answer.")

                            let message = $"DirectoryVersion {root} could not be read completely. Try again."

                            match failed with
                            | Error error -> Assert.That(error.Error, Is.EqualTo message)
                            | Ok _ -> Assert.Fail "Recompute reported success without a complete tree."

                            match savedBy "while-failing" with
                            | [ PromotionSetEventType.RecomputeStarted _; PromotionSetEventType.RecomputeFailed(reason, _) ] ->
                                Assert.That(reason, Is.EqualTo message)
                            | events -> Assert.Fail $"Expected RecomputeStarted then RecomputeFailed, but found %A{events}."

                            Assert.That(afterFailure.StepsComputationStatus, Is.EqualTo StepsComputationStatus.ComputeFailed)
                            Assert.That(fixture.CreatedDirectoryVersions, Is.Empty, "No merged DirectoryVersion is saved.")

                            // The unreadable directory is below each of these, so a saved listing of one would be short.
                            for directoryVersion in treeUnder fixture root do
                                if
                                    directoryVersion.Directories.Contains unreadable.DirectoryVersionId
                                    || directoryVersion.DirectoryVersionId = root
                                then
                                    let listing = fixture.ListingPath directoryVersion.DirectoryVersionId

                                    Assert.That(
                                        fixture.Blobs.StoredLength listing,
                                        Is.EqualTo Option.None,
                                        $"A short listing of {directoryVersion.RelativePath} is saved."
                                    )

                            storage.BeforeRead <- ignore
                            let! retried = recompute "after-recovery"
                            let! afterRecovery = promotionSet.Get "after-recovery"
                            Assert.That(Result.isOk retried, Is.True, $"%A{retried}")
                            Assert.That(afterRecovery.StepsComputationStatus, Is.EqualTo StepsComputationStatus.Computed)
                            Assert.That(unreadableRanOn, Is.Not.Empty)
                            Assert.That(unreadableRanOn, Is.All.EqualTo other.Address)
                            Assert.That(callersRanOn, Is.All.EqualTo home.Address)

                            // The receiving Branch's own files are kept, and docs/old.txt, which the submitter really deleted, is gone.
                            Assert.That(
                                fixture.Files (List.exactlyOne afterRecovery.Steps).AppliedDirectoryVersionId,
                                Is.EqualTo
                                    [
                                        "docs/new.txt", "7"
                                        "input.txt", "9"
                                        "main.txt", "8"
                                        "shared.txt", "6"
                                        "src/a.txt", "a"
                                        "src/b.txt", "2"
                                        "src/deep/c.txt", "3"
                                        "src/deep/d.txt", "b"
                                    ]
                            )

                            Assert.That(fixture.CreatedReferences, Is.Empty, "Recompute creates no Promotion.")

                            TestContext.Out.WriteLine
                                $"{side} {unreadablePath}: {failedReads.Count} failed activations, then it ran on {other.Address} while the root and PromotionSet ran on {home.Address}."
                        finally
                            storage.BeforeRead <- ignore
                            InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())
                            Grace.Actors.Context.setOrleansClient simulated
                    })
        }

    /// A recursive size is stored for good, so one taken from a short tree would stay wrong. While a grandchild can't be
    /// read, the size must be an error and nothing may be stored. Afterwards the whole size is answered and stored.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecursiveSizeIsStoredOnlyOnceTheWholeTreeCanBeRead() =
        task {
            let fixture = IncompleteTreeFixture()
            use! home = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)
            use! other = InProcessSilo.Start(TimeSpan.FromSeconds 30.0, home)
            do! waitForBothSilos [ home; other ]

            do!
                fixture.Run(fun () ->
                    task {
                        let simulated = Grace.Actors.Context.orleansClient
                        let storage = home.Storage
                        let stored = treeUnder fixture fixture.InputRoot

                        let unreadable =
                            stored
                            |> List.find (fun directoryVersion -> string directoryVersion.RelativePath = "src/deep")

                        let unreadableGrain = (directoryVersionGrain home unreadable.DirectoryVersionId).GetGrainId()
                        let failedReads = ConcurrentQueue<GrainId>()
                        seed home stored

                        /// The sizes saved for any DirectoryVersion in the tree.
                        let savedSizes () =
                            [
                                for directoryVersion in stored do
                                    let grainId = (directoryVersionGrain home directoryVersion.DirectoryVersionId).GetGrainId()

                                    for saved in storage.Stored<List<DirectoryVersionEvent>>(grainId).Value do
                                        match saved.Event with
                                        | DirectoryVersionEventType.RecursiveSizeSet size -> directoryVersion.DirectoryVersionId, size
                                        | _ -> ()
                            ]

                        /// Asks the root on `home` from a caller on `other`.
                        let recursiveSize correlationId =
                            ColdGrainPlacement.onSilo other.Address (fun () -> (directoryVersionGrain other fixture.InputRoot).GetRecursiveSize correlationId)

                        try
                            Grace.Actors.Context.setOrleansClient (
                                hostedFactory home simulated (HashSet(stored |> List.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)))
                            )

                            let! _ = ColdGrainPlacement.onSilo home.Address (fun () -> (directoryVersionGrain home fixture.InputRoot).Get "warm")

                            storage.BeforeRead <-
                                fun grainId ->
                                    if grainId = unreadableGrain then
                                        failedReads.Enqueue grainId
                                        raise (TimeoutException "Simulated: this DirectoryVersion's storage read timed out.")

                            let! failure =
                                task {
                                    try
                                        let! size = recursiveSize "size-while-failing"
                                        return $"Answered {size}."
                                    with :? InvalidOperationException as ex ->
                                        return ex.Message
                                }

                            Assert.That(failure, Is.EqualTo $"DirectoryVersion {fixture.InputRoot} could not be read completely.")
                            Assert.That(failedReads, Is.Not.Empty)
                            Assert.That(savedSizes (), Is.Empty, "No size is saved.")

                            storage.BeforeRead <- ignore
                            let! size = recursiveSize "size-after-recovery"
                            Assert.That(size, Is.EqualTo(int64 fixture.InputFileCount))
                            Assert.That(savedSizes (), Is.EqualTo [ fixture.InputRoot, int64 fixture.InputFileCount ])
                        finally
                            storage.BeforeRead <- ignore
                            Grace.Actors.Context.setOrleansClient simulated
                    })
        }
