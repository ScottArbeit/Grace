namespace Grace.Server

open Grace.Actors
open Grace.Shared.Utilities
open Grace.Types.Common
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Recovers storage meter changes whose notifications were lost, after each server start and once per UTC day (Issue #1360).
///
/// A counter saves each change until Operations SQL has it, but it notifies the storage meter only once and only in memory.
/// Without this pass, a change whose notification was lost waits until someone reads that Repository's usage. The pass
/// finds those Repositories and makes the same meter read that `GET /usage/storage` makes. Every server runs its own pass.
/// That is safe because the meter handles one read at a time and never applies a change twice.
///
/// The pass saves nothing about itself. A Repository it couldn't recover is logged, its changes keep the times their
/// counters recorded, and no day is marked as checked or as zero.
module StorageUsageRecovery =

    /// How long after midnight UTC the daily pass starts, so writes that finish just after midnight are already stored.
    let DailyPassOffset = Duration.FromMinutes 5L

    /// What one pass did. `QueryFailure` means the query didn't read every page, so other Repositories may still have
    /// pending changes. `Failures` names each Repository whose changes may still be pending.
    type internal PassResult = { Pages: int; RequestCharge: float; Recovered: int; Failures: (RepositoryId * exn) list; QueryFailure: exn option }

    /// Runs one pass. It reads the whole query, then recovers each Repository it found once, one at a time. One failure
    /// doesn't stop the rest, and a failed query still recovers what it had found. Cancellation ends the pass.
    let internal runPass
        (readPages: (RepositoryStorageMeter.PendingRepositoryPage -> unit) -> CancellationToken -> Task)
        (recover: RepositoryId -> CancellationToken -> Task)
        (cancellationToken: CancellationToken)
        =
        task {
            let pages = List<RepositoryStorageMeter.PendingRepositoryPage>()

            let! queryFailure =
                task {
                    try
                        do! readPages pages.Add cancellationToken
                        return None
                    with
                    | ex when not cancellationToken.IsCancellationRequested -> return Some ex
                }

            let repositoryIds =
                pages
                |> Seq.collect (fun page -> page.RepositoryIds)
                |> Seq.distinct
                |> Seq.toArray

            let failures = List<RepositoryId * exn>()

            for repositoryId in repositoryIds do
                cancellationToken.ThrowIfCancellationRequested()

                try
                    do! recover repositoryId cancellationToken
                with
                | ex when not cancellationToken.IsCancellationRequested -> failures.Add((repositoryId, ex))

            return
                {
                    Pages = pages.Count
                    RequestCharge =
                        pages
                        |> Seq.sumBy (fun page -> page.RequestCharge)
                    Recovered = repositoryIds.Length - failures.Count
                    Failures = List.ofSeq failures
                    QueryFailure = queryFailure
                }
        }

    /// Finds the first daily pass time after a pass that started at `startedAt`. It uses the start because a pass that began
    /// before midnight may have read a counter before that counter's last change of the day.
    let internal nextPassAt (startedAt: Instant) =
        let midnight =
            startedAt
                .InUtc()
                .Date.AtMidnight()
                .InUtc()
                .ToInstant()

        let today = midnight + DailyPassOffset
        if startedAt < today then today else today + Duration.FromDays 1.0

    /// Waits for the server to start, runs a pass, then runs one at each daily time until canceled. A delay that ends early
    /// waits again. A pass that runs past the next daily time is followed by that day's pass at once.
    let internal runSchedule
        (startupDelay: TimeSpan)
        (delay: TimeSpan -> CancellationToken -> Task)
        (now: unit -> Instant)
        (pass: CancellationToken -> Task)
        (cancellationToken: CancellationToken)
        : Task
        =
        task {
            do! delay startupDelay cancellationToken

            while not cancellationToken.IsCancellationRequested do
                let startedAt = now ()
                do! pass cancellationToken
                let next = nextPassAt startedAt
                // Each check reads the clock once, so the delay is never negative.
                let mutable remaining = next - now ()

                while remaining > Duration.Zero do
                    do! delay (remaining.ToTimeSpan()) cancellationToken
                    remaining <- next - now ()
        }

    /// Applies one Repository's pending changes through its storage meter, whose own 20-second budget limits the work.
    let private recoverRepository correlationId repositoryId (cancellationToken: CancellationToken) : Task =
        task {
            let meter = Extensions.ActorProxy.RepositoryStorageMeter.CreateActorProxy repositoryId correlationId

            let! _ =
                (meter.ReadRetainedManifestBytes correlationId)
                    .WaitAsync(cancellationToken)

            return ()
        }

    /// Runs the recovery schedule for the life of the server and logs what each pass did.
    type StorageUsageRecoveryService(log: ILogger<StorageUsageRecoveryService>) =
        inherit BackgroundService()

        /// Runs one pass against Cosmos DB and the storage meters, then logs its result.
        let pass (cancellationToken: CancellationToken) : Task =
            task {
                let correlationId = generateCorrelationId ()

                let! result =
                    runPass
                        (RepositoryStorageMeter.queryPendingRepositories ApplicationContext.cosmosContainer)
                        (recoverRepository correlationId)
                        cancellationToken

                for repositoryId, ex in result.Failures do
                    log.LogWarning(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; RepositoryId: {RepositoryId}; Storage usage recovery could not apply every pending change. The next pass tries again. Error: {Error}",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        repositoryId,
                        ex.Message
                    )

                match result.QueryFailure with
                | Some ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Storage usage recovery did not finish finding Repositories with pending changes. The next pass tries again.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | None -> ()

                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Storage usage recovery read {Pages} page(s) for {RequestCharge} RU, recovered {Recovered} Repositories, and failed for {Failed}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    correlationId,
                    result.Pages,
                    result.RequestCharge,
                    result.Recovered,
                    result.Failures.Length
                )
            }

        /// Runs passes until the host stops. The first waits as long as the first reminder pass does. While the host is
        /// stopping, a call that fails for any reason only ends the service.
        override _.ExecuteAsync(stoppingToken: CancellationToken) =
            task {
                try
                    do!
                        runSchedule
                            (TimeSpan.FromSeconds ApplicationContext.secondsToDelayReminderProcessing)
                            (fun duration token -> Task.Delay(duration, token))
                            getCurrentInstant
                            pass
                            stoppingToken
                with
                | _ when stoppingToken.IsCancellationRequested -> ()
            }
            :> Task
