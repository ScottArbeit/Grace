namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Unit.Tests
open Grace.Types.Common
open Grace.Types.RepositoryContentCounter
open Grace.Types.Usage
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module Meter = Grace.Actors.RepositoryStorageMeter

/// Covers the pass that recovers storage meter changes whose notifications were lost (Issue #1360). Every clock, page,
/// counter and SQL answer is made up, so these tests don't show that Cosmos DB evaluates the query as written.
///
/// The ways the pass could fail, listed before it was written:
///   1. The query reads only one page, or only one Repository's partition.
///   2. A page that fails hides the Repositories already found, or the pass still looks complete.
///   3. A Repository with many pending counters is recovered once per counter.
///   4. One Repository that can't be recovered stops the others, or is reported as recovered.
///   5. A server that is stopping reports its unfinished Repositories as failures and keeps calling grains.
///   6. The daily pass runs twice for one due time, runs early, or is skipped because the previous pass ran past it.
///   7. Recovery changes the time a counter recorded, which would move bytes to a different UTC day.
///   8. A missing Cosmos container looks like an idle system.
[<Parallelizable(ParallelScope.All)>]
type StorageUsageRecoveryTests() =
    let repositoryA = Guid.Parse("13600000-0000-4000-8000-00000000000a")
    let repositoryB = Guid.Parse("13600000-0000-4000-8000-00000000000b")
    let repositoryC = Guid.Parse("13600000-0000-4000-8000-00000000000c")

    /// Builds one page of Repositories with a made-up request charge.
    let page repositoryIds : Meter.PendingRepositoryPage = { RepositoryIds = repositoryIds; RequestCharge = 2.5 }

    /// Hands the given pages to the pass, then fails when `failure` holds an exception.
    let pages (found: Meter.PendingRepositoryPage list) (failure: exn option) (onPage: Meter.PendingRepositoryPage -> unit) (_: CancellationToken) : Task =
        found |> List.iter onPage

        match failure with
        | Some ex -> Task.FromException ex
        | None -> Task.CompletedTask

    /// Builds one query row holding the partition key of a counter, as Cosmos DB returns it.
    let row (repositoryId: RepositoryId) =
        use document = JsonDocument.Parse($"{{\"PartitionKey\":\"{repositoryId:N}\"}}")
        box (document.RootElement.Clone())

    /// Runs the schedule on a made-up clock until it has started one pass for each length given, and returns when each
    /// pass started. `slept` decides how long a requested delay really lasts.
    let passStarts (startAt: Instant) (slept: TimeSpan -> TimeSpan) (passLengths: Duration list) =
        task {
            use stopping = new CancellationTokenSource()
            let now = ref startAt
            let starts = List<Instant>()

            let delay (requested: TimeSpan) (token: CancellationToken) : Task =
                token.ThrowIfCancellationRequested()
                now.Value <- now.Value + Duration.FromTimeSpan(slept requested)
                Task.CompletedTask

            let pass (_: CancellationToken) : Task =
                let length = passLengths[starts.Count]
                starts.Add now.Value
                now.Value <- now.Value + length
                if starts.Count = passLengths.Length then stopping.Cancel()
                Task.CompletedTask

            try
                do! StorageUsageRecovery.runSchedule (TimeSpan.FromSeconds 30.0) delay (fun () -> now.Value) pass stopping.Token
            with
            | :? OperationCanceledException -> ()

            return List.ofSeq starts
        }

    /// Failure 1. The query covers the whole container, reads its last page, and keeps going past an empty page.
    [<Test>]
    member _.``the query reads every page for every Repository``() =
        task {
            let container =
                RecordingCosmosContainer (fun _ ->
                    [
                        Ok [| row repositoryA
                              row repositoryA |]
                        Ok [||]
                        Ok [| row repositoryB |]
                    ])

            let found = List<Meter.PendingRepositoryPage>()
            do! Meter.queryPendingRepositories container found.Add CancellationToken.None

            Assert.That(
                found
                |> Seq.map (fun page -> page.RepositoryIds)
                |> List.ofSeq,
                Is.EqualTo [ [ repositoryA; repositoryA ]
                             []
                             [ repositoryB ] ]
            )

            Assert.That(container.PagesRead, Is.EqualTo 3)
            Assert.That(container.Received.Count, Is.EqualTo 1, "One query must cover every Repository.")

            // A Repository parameter would limit the query to one partition.
            let parameterNames =
                container.Received[ 0 ].GetQueryParameters()
                |> Seq.map (fun struct (name, _) -> name)
                |> List.ofSeq

            Assert.That(parameterNames, Is.EqualTo [ "@grainType" ])
        }

    /// Failure 8. "Could not query" must not read as "nothing pending".
    [<Test>]
    member _.``a missing container fails the query``() =
        task {
            let! _ = Assert.ThrowsAsync<InvalidOperationException>(fun () -> Meter.queryPendingRepositories null ignore CancellationToken.None)
            ()
        }

    /// Failure 3. The query returns one row per counter, and each Repository needs one recovery.
    [<Test>]
    member _.``each Repository is recovered once however many rows and pages name it``() =
        task {
            let recovered = List<RepositoryId>()

            let recover repositoryId (_: CancellationToken) : Task =
                recovered.Add repositoryId
                Task.CompletedTask

            let found =
                [
                    page [ repositoryA; repositoryA ]
                    page [ repositoryB; repositoryA ]
                ]

            let! result = StorageUsageRecovery.runPass (pages found None) recover CancellationToken.None

            Assert.That(recovered, Is.EqualTo [ repositoryA; repositoryB ])
            Assert.That(result.Recovered, Is.EqualTo 2)
            Assert.That(result.Failures, Is.Empty)
            Assert.That(result.QueryFailure.IsNone, Is.True)
            Assert.That(result.Pages, Is.EqualTo 2)
            Assert.That(result.RequestCharge, Is.EqualTo 5.0)
        }

    /// Failure 4. A Repository whose counters or SQL can't be reached is named, and the rest are still recovered.
    [<Test>]
    member _.``a Repository that fails does not stop the others or count as recovered``() =
        task {
            let attempted = List<RepositoryId>()

            let recover repositoryId (_: CancellationToken) : Task =
                attempted.Add repositoryId

                if repositoryId = repositoryA then
                    Task.FromException(InvalidOperationException "Operations SQL is unavailable.")
                elif repositoryId = repositoryB then
                    raise (TimeoutException "The grain did not answer.")
                else
                    Task.CompletedTask

            let found =
                [
                    page [ repositoryA
                           repositoryB
                           repositoryC ]
                ]

            let! result = StorageUsageRecovery.runPass (pages found None) recover CancellationToken.None

            Assert.That(
                attempted,
                Is.EqualTo [ repositoryA
                             repositoryB
                             repositoryC ]
            )

            Assert.That(result.Failures |> List.map fst, Is.EqualTo [ repositoryA; repositoryB ])
            Assert.That(result.Recovered, Is.EqualTo 1)
        }

    /// Failure 2. Repositories found before the query failed are recovered, and the result says the query didn't finish.
    [<Test>]
    member _.``a failed page keeps what was found and marks the query unfinished``() =
        task {
            let recovered = List<RepositoryId>()

            let recover repositoryId (_: CancellationToken) : Task =
                recovered.Add repositoryId
                Task.CompletedTask

            let failure = InvalidOperationException "The second page failed." :> exn
            let! result = StorageUsageRecovery.runPass (pages [ page [ repositoryA ] ] (Some failure)) recover CancellationToken.None

            Assert.That(recovered, Is.EqualTo [ repositoryA ])
            Assert.That(result.QueryFailure.IsSome, Is.True)
            Assert.That(result.QueryFailure.Value, Is.SameAs failure)
        }

    /// Failure 5. Shutdown ends the pass at once and isn't a Repository's failure.
    [<Test>]
    member _.``a stopping server ends the pass without trying another Repository``() =
        task {
            use stopping = new CancellationTokenSource()
            let attempted = List<RepositoryId>()

            let recover repositoryId (token: CancellationToken) : Task =
                attempted.Add repositoryId
                stopping.Cancel()
                Task.FromCanceled token

            let found = [ page [ repositoryA; repositoryB ] ]

            let! canceled =
                task {
                    try
                        let! _ = StorageUsageRecovery.runPass (pages found None) recover stopping.Token
                        return false
                    with
                    | :? OperationCanceledException -> return true
                }

            Assert.That(canceled, Is.True)
            Assert.That(attempted, Is.EqualTo [ repositoryA ])
        }

    /// Failure 6. A server runs one pass after it starts, then one at 00:05 UTC each day.
    [<Test>]
    member _.``a pass runs after startup and then once per UTC day``() =
        task {
            let! starts =
                passStarts
                    (Instant.FromUtc(2026, 12, 30, 10, 0))
                    id
                    [
                        Duration.Zero
                        Duration.Zero
                        Duration.Zero
                    ]

            Assert.That(
                starts,
                Is.EqualTo [ Instant.FromUtc(2026, 12, 30, 10, 0, 30)
                             Instant.FromUtc(2026, 12, 31, 0, 5)
                             Instant.FromUtc(2027, 1, 1, 0, 5) ]
            )
        }

    /// Failure 6. A server that starts between midnight and 00:05 still runs that day's pass.
    [<Test>]
    member _.``a start just after midnight keeps that day's pass``() =
        task {
            let! starts = passStarts (Instant.FromUtc(2026, 12, 30, 0, 1)) id [ Duration.Zero; Duration.Zero ]

            Assert.That(
                starts,
                Is.EqualTo [ Instant.FromUtc(2026, 12, 30, 0, 1, 30)
                             Instant.FromUtc(2026, 12, 30, 0, 5) ]
            )
        }

    /// Failure 6. A timer that wakes early waits again, so one due time never runs two passes.
    [<Test>]
    member _.``a delay that ends early does not start the daily pass early``() =
        task {
            /// Wakes halfway through any delay longer than a minute.
            let slept (requested: TimeSpan) =
                if requested > TimeSpan.FromMinutes 1.0 then
                    TimeSpan.FromTicks(requested.Ticks / 2L)
                else
                    requested

            let! starts =
                passStarts
                    (Instant.FromUtc(2026, 12, 30, 10, 0))
                    slept
                    [
                        Duration.Zero
                        Duration.Zero
                        Duration.Zero
                    ]

            Assert.That(
                starts,
                Is.EqualTo [ Instant.FromUtc(2026, 12, 30, 10, 0, 30)
                             Instant.FromUtc(2026, 12, 31, 0, 5)
                             Instant.FromUtc(2027, 1, 1, 0, 5) ]
            )
        }

    /// Failure 6. A pass that began before midnight can't check the day it began in, so the next one starts at once.
    [<Test>]
    member _.``a pass that runs past the daily time is followed by that day's pass``() =
        task {
            let! starts =
                passStarts
                    (Instant.FromUtc(2026, 12, 30, 23, 0))
                    id
                    [
                        Duration.FromHours 2.0
                        Duration.Zero
                        Duration.Zero
                    ]

            Assert.That(
                starts,
                Is.EqualTo [ Instant.FromUtc(2026, 12, 30, 23, 0, 30)
                             Instant.FromUtc(2026, 12, 31, 1, 0, 30)
                             Instant.FromUtc(2027, 1, 1, 0, 5) ]
            )
        }

    /// Failures 4 and 7. Runs the real counter decisions, drain and sweep over made-up storage. Nothing ever notifies
    /// the meter. SQL is down for the first pass, so that pass reports the Repository as failed and changes nothing. The
    /// next pass records an add and a removal that cancel out, each with the time its counter recorded.
    [<Test>]
    member _.``changes whose notifications were lost reach SQL with their original times``() =
        task {
            let counters = MeterTestCounters(repositoryA)
            let kept: Meter.CounterTarget = "pool-main", "manifest:blake3:kept"
            let removed: Meter.CounterTarget = "pool-main", "manifest:blake3:removed"
            counters.Add kept "add-kept" 100L |> ignore
            counters.Add removed "add-removed" 40L |> ignore
            counters.Remove removed "remove-removed" |> ignore

            let original =
                counters.Targets
                |> List.collect (fun target ->
                    (counters.Get target).PendingMeterChanges
                    |> List.map (fun change -> Meter.changeId target change, change))

            let persisted = ref { RepositoryStorageMeterDto.Default with RepositoryId = repositoryA }
            let sqlAvailable = ref false
            let recorded = List<RepositoryStorageMeterChangeId * RepositoryStorageMeterChange>()

            let dependencies: Meter.SweepDependencies =
                {
                    Collect = fun target -> Task.FromResult (counters.Get target).PendingMeterChanges
                    Record =
                        fun _ batch ->
                            if sqlAvailable.Value then
                                recorded.AddRange batch
                                Task.CompletedTask
                            else
                                Task.FromException(InvalidOperationException "Operations SQL is unavailable.")
                    Release =
                        fun target revisions ->
                            counters.Release target revisions
                            Task.CompletedTask
                    Persist =
                        fun next ->
                            persisted.Value <- next
                            Task.CompletedTask
                    ReportUnreached = fun _ _ -> ()
                }

            /// Names the counters that a query on the stored pending count would find.
            let pendingTargets () =
                counters.Targets
                |> List.filter (fun target -> (counters.Get target).PendingMeterChangeCount > 0)

            /// Finds the Repository only while one of its counters holds a pending change.
            let readPages (onPage: Meter.PendingRepositoryPage -> unit) (_: CancellationToken) : Task =
                onPage (
                    page (
                        pendingTargets ()
                        |> List.map (fun _ -> repositoryA)
                    )
                )

                Task.CompletedTask

            /// Drains the Repository from its stored meter, as the grain does after a restart, with no hints.
            let recover (_: RepositoryId) (token: CancellationToken) : Task =
                task {
                    let! outcome =
                        Meter.drainForRead
                            (fun _ -> Task.FromResult(pendingTargets ()))
                            (fun _ targets -> Meter.sweepWith dependencies persisted.Value targets)
                            (fun () -> [])
                            token

                    if outcome <> Meter.Drained then invalidOp "The drain did not finish."
                }

            let pass () = StorageUsageRecovery.runPass readPages recover CancellationToken.None

            let! outage = pass ()
            Assert.That(outage.Failures |> List.map fst, Is.EqualTo [ repositoryA ])
            Assert.That(outage.Recovered, Is.Zero, "A Repository whose changes are still pending must not count as recovered.")
            Assert.That(counters.PendingCount, Is.EqualTo original.Length)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.Zero)

            sqlAvailable.Value <- true
            let! recovery = pass ()
            Assert.That(recovery.Recovered, Is.EqualTo 1)
            Assert.That(original.Length, Is.EqualTo 3)
            Assert.That(recorded, Is.EquivalentTo original)
            Assert.That(persisted.Value.RetainedManifestBytes, Is.EqualTo 100L)
            Assert.That(counters.PendingCount, Is.Zero)

            let! idle = pass ()
            Assert.That(idle.Recovered, Is.Zero)
            Assert.That(idle.Failures, Is.Empty)
            Assert.That(recorded.Count, Is.EqualTo original.Length)
        }
