namespace Grace.Server.Tests

open Grace.Types.RepositoryContentCounter
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

module RepositoryContentCounterActor = Grace.Actors.RepositoryContentCounter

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
        |> List.fold (fun current event -> RepositoryContentCounterDto.UpdateDto event current) dto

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

    /// Verifies the actor rejects a non-positive rebuilt count without changing logical state.
    [<TestCase(0L, "positive")>]
    [<TestCase(-1L, "positive")>]
    member _.RepairRejectsNonPositiveCount(rebuiltCount, expectedMessage) =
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
            Assert.That(written.PendingMeterChanges |> List.last, Is.EqualTo(({ Revision = 2L; LogicalBytesDelta = -2765L }: RepositoryStorageMeterChange)))

            Assert.That(
                written.PendingRemovals,
                Is.EqualTo(
                    [
                        decision.Counter.LastCompletedChange.Value
                    ]
                )
            )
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
                        if failWrite then raise (TimeoutException "Cosmos write failed")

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
            | Ok (RepositoryContentCounterRemoval.AtCapacity pendingRemovalCount) -> Assert.That(pendingRemovalCount, Is.EqualTo(MaximumPendingRemovals))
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
            | Ok (RepositoryContentCounterRemoval.Removed decision) ->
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
            | Ok (RepositoryContentCounterRemoval.Removed decision) -> Assert.That(decision.WasIdempotentReplay, Is.True)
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
            | Ok (RepositoryContentCounterRemoval.Removed decision) -> Assert.That(decision.WasIdempotentReplay, Is.False)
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
