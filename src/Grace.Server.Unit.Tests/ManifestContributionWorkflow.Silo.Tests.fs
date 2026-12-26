namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.ContentBlockMetadata
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Counts a manifest's blocks through the real workflow and block grains in an Orleans silo, with storage in memory.
/// Every check reads the saved documents, because those are all that a restarted server has.
[<NonParallelizable>]
type ManifestContributionWorkflowSiloTests() =

    /// Other manifests already use each block this often, so a count taken away twice shows up instead of being refused.
    let othersCount = 3
    let storagePoolId = StoragePoolId "pool-main"

    let metadata correlationId : EventMetadata =
        {
            Timestamp = Instant.FromUtc(2026, 12, 25, 12, 0)
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Option.None
            Properties = Dictionary<string, string>()
        }

    /// Names `count` blocks that no other case uses.
    let newBlocks count =
        let prefix = Guid.NewGuid().ToString("N")
        Array.init count (fun index -> ContentBlockAddress $"{prefix}-{index:D4}")

    let rangeOf address : ManifestContributionWorkflowRange = { StoragePoolId = storagePoolId; ContentBlockAddress = address }

    let blockGrainId (silo: InProcessSilo) address =
        silo.GrainFactory.GetGrain<IContentBlockMetadataActor>(Grace.Actors.ContentBlockMetadataActorKey.Create storagePoolId address)
        |> GrainExtensions.GetGrainId

    /// Saves a block that has two physical ranges, each already in use by other manifests.
    let seedBlock (silo: InProcessSilo) address =
        let range start =
            { OrdinalStart = start; OrdinalCount = 4; ActiveManifestCount = othersCount; PhysicalOffset = int64 start * 100L; PhysicalLength = 400L }

        let block =
            { ContentBlockMetadata.Empty with
                StoragePoolId = storagePoolId
                ContentBlockAddress = address
                BlockFormatVersion = 1s
                Ranges = [| range 0; range 4 |]
                TotalPhysicalBytes = 800L
                ActivePhysicalBytes = 800L
                MetadataVersion = 1L
            }

        silo.Storage.Seed(
            blockGrainId silo address,
            List<ContentBlockMetadataEvent>(
                [
                    { Event = ContentBlockMetadataEventType.WholeRecordReplaced("seed", block); Metadata = metadata "seed" }
                ]
            )
        )

    /// Each range's saved count for one block.
    let savedCounts (silo: InProcessSilo) address =
        silo
            .Storage
            .Stored<List<ContentBlockMetadataEvent>>(
                blockGrainId silo address
            )
            .Value
        |> Seq.fold (fun dto event -> ContentBlockMetadataDto.UpdateDto event dto) ContentBlockMetadataDto.Empty
        |> fun dto ->
            dto.Metadata.Value.Ranges
            |> Array.map (fun range -> range.ActiveManifestCount)

    /// Ends the activations of a workflow and its blocks, so the next call reads saved documents as a restarted server does.
    /// Collecting idle activations instead would skip one that has replied but not yet finished its call.
    let restart (silo: InProcessSilo) workflowId (blocks: ContentBlockAddress array) : Task =
        Task.WhenAll(
            [|
                for grainId in Array.append [| workflowId |] (blocks |> Array.map (blockGrainId silo)) do
                    silo
                        .GrainFactory
                        .GetGrain<IGrainManagementExtension>(grainId)
                        .DeactivateOnIdle()
                        .AsTask()
            |]
        )

    /// One manifest's workflow in one repository, and the add and release its callers send and resend.
    let manifestOf (silo: InProcessSilo) (blocks: ContentBlockAddress array) =
        let repositoryId = Guid.NewGuid()
        let manifestAddress = ManifestAddress $"manifest-{repositoryId:N}"

        let actor =
            silo.GrainFactory.GetGrain<IManifestContributionWorkflowActor>(
                Grace.Actors.ManifestContributionWorkflow.primaryKey repositoryId storagePoolId manifestAddress
            )

        /// Sends one start and reports the error it returned or threw, if any.
        let send direction (revision: int64) =
            task {
                try
                    match!
                        actor.Start
                            $"{repositoryId:N}-operation-{revision}"
                            repositoryId
                            storagePoolId
                            manifestAddress
                            direction
                            (blocks |> Array.map rangeOf)
                            revision
                            (metadata $"revision-{revision}")
                        with
                    | Ok _ -> return Option.None
                    | Error error -> return Some error.Error
                with
                | ex -> return Some $"threw: {ex.Message}"
            }

        // The in-memory storage can't create an empty record, so save the one that a new workflow starts from.
        let workflowId = GrainExtensions.GetGrainId actor
        silo.Storage.Seed(workflowId, ManifestContributionWorkflowDto.Default)
        workflowId, send

    let savedWorkflow (silo: InProcessSilo) workflowId = silo.Storage.Stored<ManifestContributionWorkflowDto>(workflowId)

    /// Every block saved as finished must have its own saved count changed, or a later release or delete would trust a count that never happened.
    let assertFinishedBlocksAreCounted (silo: InProcessSilo) workflowId revision (expected: int) (because: string) =
        match savedWorkflow silo workflowId with
        | Some workflow when workflow.CounterRevision = revision ->
            for completed in workflow.CompletedRanges do
                Assert.That(savedCounts silo completed.Range.ContentBlockAddress, Is.All.EqualTo expected, $"{because}: {completed.Range.ContentBlockAddress}")
        | _ -> ()

    let assertCompleted (silo: InProcessSilo) workflowId (blocks: ContentBlockAddress array) (expected: int) (because: string) =
        let workflow = (savedWorkflow silo workflowId).Value
        Assert.That((workflow.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed), Is.True, because)
        Assert.That(workflow.FailedRanges, Is.Empty, because)

        Assert.That(
            workflow.CompletedRanges
            |> Array.map (fun completed -> completed.Range),
            Is.EquivalentTo(blocks |> Array.map rangeOf),
            because
        )

        for address in blocks do
            Assert.That(savedCounts silo address, Is.All.EqualTo expected, $"{because}: {address}")

    /// Resends a refused request, as each caller's redelivery does, and counts the refusals. A thrown error, such as a
    /// call that timed out waiting for another, fails the test.
    let rec untilAccepted (refusals: int ref) attempts (send: unit -> Task<string option>) : Task =
        task {
            match! send () with
            | Option.None -> ()
            | Some error when
                attempts > 0
                && not (error.StartsWith("threw:", StringComparison.Ordinal))
                ->
                Interlocked.Increment refusals |> ignore
                do! untilAccepted refusals (attempts - 1) send
            | Some error -> Assert.Fail error
        }

    /// Runs `body` against one silo and always disposes it.
    let withSilo (body: InProcessSilo -> Task) =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromSeconds 10.0)
            do! ActorTestHarness.withActorContext silo.GrainFactory (fun () -> body silo)
        }

    /// The server stops at every save of an add and of the release after it, both before the save lands and after it lands with the
    /// reply lost. The caller resends the same request to a restarted server. Each block must then be counted exactly once.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AServerThatStopsAtAnySaveCountsEachBlockOnce(theLastSaveLands: bool) =
        withSilo (fun silo ->
            task {
                let mutable stopAt = 1
                let mutable stopped = true

                while stopped do
                    let blocks = newBlocks 20
                    blocks |> Array.iter (seedBlock silo)
                    let workflowId, send = manifestOf silo blocks
                    let watched = HashSet<GrainId>(blocks |> Array.map (blockGrainId silo))
                    watched.Add workflowId |> ignore
                    stopped <- false

                    for direction, revision, expected in
                        [
                            ManifestContributionDirection.Increment, 1L, othersCount + 1
                            ManifestContributionDirection.Decrement, 2L, othersCount
                        ] do
                        let saves = ref 0
                        let because = $"{direction}, stopped at save {stopAt}"
                        let stop () = failwith "The server stopped."

                        silo.Storage.BeforeWrite <-
                            fun grainId ->
                                if watched.Contains grainId then
                                    let save = Interlocked.Increment saves

                                    if save > stopAt
                                       || save = stopAt && not theLastSaveLands then
                                        stop ()

                        silo.Storage.AfterWrite <- fun grainId -> if watched.Contains grainId && saves.Value >= stopAt then stop ()

                        let! interrupted = send direction revision
                        silo.Storage.BeforeWrite <- ignore
                        silo.Storage.AfterWrite <- ignore

                        if saves.Value >= stopAt then
                            stopped <- true
                            Assert.That(interrupted.IsSome, Is.True, because)

                        assertFinishedBlocksAreCounted silo workflowId revision expected because
                        do! restart silo workflowId blocks

                        let reads = ref 0
                        silo.Storage.BeforeRead <- fun grainId -> if grainId = workflowId then reads.Value <- reads.Value + 1
                        let! retried = send direction revision
                        silo.Storage.BeforeRead <- ignore
                        Assert.That(reads.Value, Is.EqualTo 1, $"{because}: the retry must start from saved state")
                        Assert.That(retried, Is.EqualTo(Option<string>.None), because)
                        assertCompleted silo workflowId blocks expected because

                        // A second copy of a finished request changes nothing.
                        let! repeated = send direction revision
                        Assert.That(repeated, Is.EqualTo(Option<string>.None), because)
                        assertCompleted silo workflowId blocks expected because

                    stopAt <- stopAt + 1

                TestContext.Out.WriteLine($"Stopped at each of {stopAt - 2} saves.")
                Assert.That(stopAt, Is.GreaterThan 20, "Every block's save must have been interrupted.")
            }
            :> Task)

    /// Two blocks in the middle can't be counted while their neighbors can. The caller gets the first one's error, the finished
    /// neighbors stay finished, and a retry after the cause is gone counts every block exactly once.
    [<TestCase("Refused")>]
    [<TestCase("Unavailable")>]
    [<TestCase("UnavailableThenProgressToo")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OneFailedBlockIsRetriedWithoutCountingItsNeighborsAgain(failure: string) =
        withSilo (fun silo ->
            task {
                let blocks = newBlocks 20
                let first, second = blocks[5], blocks[9]
                let failing = [ first; second ]
                let refused = (failure = "Refused")
                let progressFailsToo = (failure = "UnavailableThenProgressToo")
                let blockFailed = ref false

                for address in blocks do
                    if not (refused && List.contains address failing) then seedBlock silo address

                let workflowId, send = manifestOf silo blocks
                let failingIds = failing |> List.map (blockGrainId silo)

                silo.Storage.BeforeWrite <-
                    fun grainId ->
                        match failingIds |> List.tryFindIndex ((=) grainId) with
                        | Some index ->
                            blockFailed.Value <- true
                            failwith $"Block write {index} is unavailable."
                        | Option.None when
                            progressFailsToo
                            && blockFailed.Value
                            && grainId = workflowId
                            ->
                            failwith "The progress write is unavailable."
                        | Option.None -> ()

                let expectedError =
                    if refused then
                        $"ContentBlockMetadata does not exist for workflow range {storagePoolId}/{first}."
                    else
                        "Block write 0 is unavailable."

                for attempt in 1..2 do
                    let because = $"{failure}, attempt {attempt}"
                    blockFailed.Value <- false
                    let! error = send ManifestContributionDirection.Increment 1L
                    let error = Option.defaultValue "accepted" error

                    // A refusal is returned. An exception reaches the caller as an exception, even when saving progress then fails.
                    if refused then
                        Assert.That(error, Is.EqualTo expectedError, because)
                    else
                        Assert.That(error, Does.StartWith("threw:").And.Contain expectedError, because)

                    let workflow = (savedWorkflow silo workflowId).Value
                    Assert.That((workflow.LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress), Is.True, because)

                    let finished =
                        workflow.CompletedRanges
                        |> Array.map (fun completed -> completed.Range.ContentBlockAddress)

                    // Blocks whose progress could not be saved are counted again on the retry.
                    if progressFailsToo then
                        Assert.That(finished, Is.Empty, because)
                    else
                        Assert.That(finished, Is.EquivalentTo blocks[0..4], because)

                    Assert.That(finished, Has.No.Member first, because)
                    Assert.That(finished, Has.No.Member second, because)
                    assertFinishedBlocksAreCounted silo workflowId 1L (othersCount + 1) because

                    // A refusal is recorded, and only the first one. An exception is not.
                    let recorded =
                        workflow.FailedRanges
                        |> Array.map (fun failed -> failed.Range, failed.Message)

                    Assert.That(recorded, Is.EqualTo(if refused then [| rangeOf first, expectedError |] else [||]), because)

                // The release can't overtake the unfinished add.
                let! release = send ManifestContributionDirection.Decrement 2L
                Assert.That(release, Is.EqualTo(Some "ManifestContributionWorkflow has already been started."))

                silo.Storage.BeforeWrite <- ignore
                if refused then failing |> List.iter (seedBlock silo)
                do! restart silo workflowId blocks

                let! retried = send ManifestContributionDirection.Increment 1L
                Assert.That(retried, Is.EqualTo(Option<string>.None))
                assertCompleted silo workflowId blocks (othersCount + 1) failure
            }
            :> Task)

    /// Two repositories add the same blocks, in opposite order, while a third releases them. No call may wait on another
    /// until it times out, and once each caller has retried its refusals the counts must add up.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.WorkflowsThatShareBlocksDoNotBlockEachOtherOrLoseCounts() =
        withSilo (fun silo ->
            task {
                let refusals = ref 0

                for round in 1..5 do
                    let blocks = newBlocks 40
                    blocks |> Array.iter (seedBlock silo)
                    let third, sendThird = manifestOf silo blocks
                    let! counted = sendThird ManifestContributionDirection.Increment 1L
                    Assert.That(counted, Is.EqualTo(Option<string>.None))

                    let first, sendFirst = manifestOf silo blocks
                    let second, sendSecond = manifestOf silo (Array.rev blocks)

                    // Block calls take a little time, as they do against a database, so the workflows overlap.
                    InProcessSilo.Incoming <-
                        Func<_, _> (fun context ->
                            task {
                                if context.InterfaceMethod.DeclaringType = typeof<IContentBlockMetadataActor> then
                                    do! Task.Delay(Random.Shared.Next 3)

                                do! context.Invoke()
                            }
                            :> Task)

                    do!
                        Task.WhenAll(
                            [|
                                untilAccepted refusals 200 (fun () -> sendFirst ManifestContributionDirection.Increment 1L)
                                untilAccepted refusals 200 (fun () -> sendSecond ManifestContributionDirection.Increment 1L)
                                untilAccepted refusals 200 (fun () -> sendThird ManifestContributionDirection.Decrement 2L)
                            |]
                        )

                    InProcessSilo.Incoming <- Func<_, _>(fun context -> context.Invoke())

                    for workflowId in [ first; second; third ] do
                        assertCompleted silo workflowId blocks (othersCount + 2) $"round {round}"

                TestContext.Out.WriteLine($"Refused and resent: {refusals.Value} in 5 rounds of 3 requests.")
            }
            :> Task)
