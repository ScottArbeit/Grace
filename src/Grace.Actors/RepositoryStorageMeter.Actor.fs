namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.RepositoryContentCounter
open Grace.Types.Usage
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups the storage meter's keys and its sweep: the per-repository running total of retained manifest bytes.
///
/// The counter is the outbox: it commits a meter change in the same snapshot write as a zero crossing. A sweep collects
/// pending changes from the live counters, retains the new batch in Operations SQL, and saves the total with their ids in one
/// write (the meter's commit point). It then asks each counter to release them durably and forgets the released ids.
/// A crash or lost response at any step leaves a state the next sweep finishes without losing or repeating a change.
module RepositoryStorageMeter =

    /// Keys the meter by repository in the same "N" format as RepositoryContentCounter, so both share a partition.
    let primaryKey (repositoryId: RepositoryId) = RepositoryContentCounter.storageMeterPrimaryKey repositoryId

    /// The most counters one sweep collects from.
    [<Literal>]
    let SweepBatchLimit = 256

    /// The most applied-but-unreleased change ids the meter holds. Each id is about 150 bytes of the meter's document,
    /// so the cap keeps that document far below Cosmos's 2 MB item limit even while counters cannot release.
    [<Literal>]
    let MaxAppliedChanges = 4096

    /// How long one read may spend draining pending changes, inside the route's 30-second deadline.
    let ReadBudget = TimeSpan.FromSeconds 20.0

    /// How long a hint waits so hints that arrive together share one sweep.
    let SweepDebounce = TimeSpan.FromMilliseconds 500.0

    /// How long the timer waits after a failed sweep before it tries again.
    let SweepRetryDelay = TimeSpan.FromSeconds 5.0

    /// One counter that may hold pending meter changes.
    type CounterTarget = StoragePoolId * ManifestAddress

    /// The changes selected for one repository in a sweep.
    type ChangeBatch = (RepositoryStorageMeterChangeId * RepositoryStorageMeterChange) list

    /// Grace Server supplies the Operations SQL writer and the sweep supplies its deadline.
    type RecordChanges = CancellationToken -> RepositoryId -> ChangeBatch -> Task

    /// The effects a sweep needs. Tests inject failures here; the actor wires them to counters, SQL and its own state.
    type SweepDependencies =
        {
            /// Reads the live counter's pending changes; the counter is the authority.
            Collect: CounterTarget -> Task<RepositoryStorageMeterChange list>
            /// Retains one batch in Operations SQL before the meter applies it.
            Record: RepositoryId -> ChangeBatch -> Task
            /// Asks the counter to durably remove the given revisions.
            Release: CounterTarget -> int64 list -> Task
            /// Saves the meter's whole state in one write.
            Persist: RepositoryStorageMeterDto -> Task
            /// Reports why a counter could not be read, so a counter that keeps failing reads can be found in the logs.
            ReportUnreached: CounterTarget -> exn -> unit
        }

    /// What one sweep did: the meter after the sweep, and the counters whose changes it could not read or had no room
    /// to apply.
    type SweepResult = { Meter: RepositoryStorageMeterDto; Unreached: CounterTarget list }

    /// Saves the meter's whole state in one write. A write that throws may still have committed, so the meter reloads
    /// the stored state and its ETag before it writes again; if the reload fails too, the activation retires and the
    /// next message loads them fresh. Either way the next write never goes out against a stale ETag.
    let persistWith (write: RepositoryStorageMeterDto -> Task) (reload: unit -> Task) (retire: unit -> unit) (next: RepositoryStorageMeterDto) : Task =
        task {
            try
                do! write next
            with
            | ex ->
                try
                    do! reload ()
                with
                | _ -> retire ()

                return raise ex
        }

    /// Runs a sweep over hinted counters. Counters it could not read, and every target of a sweep that threw before
    /// saving, stay hinted so the timer tries them again instead of forgetting work the counters still hold.
    let sweepHinted (hints: HashSet<CounterTarget>) (sweep: CounterTarget list -> Task<SweepResult>) (targets: CounterTarget list) =
        task {
            targets |> List.iter (hints.Remove >> ignore)

            try
                let! result = sweep targets

                result.Unreached
                |> List.iter (hints.Add >> ignore)

                return result
            with
            | ex ->
                targets |> List.iter (hints.Add >> ignore)
                return raise ex
        }

    /// Names one change inside this repository's meter.
    let changeId ((storagePoolId, manifestAddress): CounterTarget) (change: RepositoryStorageMeterChange) =
        { StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; Revision = change.Revision }

    /// Collects one counter's pending changes, reporting a failure instead of throwing.
    let private tryCollect (dependencies: SweepDependencies) target =
        task {
            try
                let! changes = dependencies.Collect target
                return Ok(target, changes)
            with
            | ex ->
                dependencies.ReportUnreached target ex
                return Error target
        }

    /// Releases one counter's applied revisions, reporting whether the counter confirmed it.
    let private tryRelease (release: CounterTarget -> int64 list -> Task) (target: CounterTarget, ids: RepositoryStorageMeterChangeId list) =
        task {
            try
                do! release target (ids |> List.map (fun id -> id.Revision))
                return ids
            with
            | _ -> return []
        }

    /// Releases every applied id the counters confirm and saves the shorter list. A failed save keeps the ids applied;
    /// releasing them again is harmless.
    let private releaseApplied (dependencies: SweepDependencies) (meter: RepositoryStorageMeterDto) =
        task {
            let! released =
                meter.AppliedChanges
                |> List.groupBy (fun id -> id.StoragePoolId, id.ManifestAddress)
                |> List.map (tryRelease dependencies.Release)
                |> Task.WhenAll

            let releasedIds = HashSet<RepositoryStorageMeterChangeId>(Seq.concat released)

            if releasedIds.Count = 0 then
                return meter
            else
                let next =
                    { meter with
                        AppliedChanges =
                            meter.AppliedChanges
                            |> List.filter (releasedIds.Contains >> not)
                    }

                try
                    do! dependencies.Persist next
                    return next
                with
                | _ -> return meter
        }

    /// Runs one sweep over the given counters and returns the new meter state, holding at most `maxApplied` applied ids.
    ///
    /// It first releases what earlier sweeps applied, so a backlog left while counters could not release never blocks
    /// the next write. Only then does it collect: a collection taken before the release would still hold the released
    /// ids after the meter forgot them, and would apply them twice. It applies only as many new changes as fit under
    /// the cap; the rest stay pending in their counters, which are reported unreached so a read does not answer without
    /// them. SQL must acknowledge the batch before the meter saves it. If either write loses its response, the next
    /// sweep retries from the stored meter and the counters, using the same change ids.
    let sweepWithLimit (maxApplied: int) (dependencies: SweepDependencies) (meter: RepositoryStorageMeterDto) (targets: CounterTarget list) =
        task {
            let! cleaned = releaseApplied dependencies meter

            let! collected =
                targets
                |> List.distinct
                |> List.map (tryCollect dependencies)
                |> Task.WhenAll

            let unreached =
                collected
                |> Array.choose (function
                    | Error target -> Some target
                    | Ok _ -> None)
                |> Array.toList

            let applied = HashSet<RepositoryStorageMeterChangeId>(cleaned.AppliedChanges)

            let fresh =
                collected
                |> Array.choose (function
                    | Ok (target, changes) ->
                        Some(
                            changes
                            |> List.map (fun change -> changeId target change, change)
                        )
                    | Error _ -> None)
                |> List.concat
                |> List.distinctBy fst
                |> List.filter (fun (id, _) -> not (applied.Contains id))

            let applying =
                fresh
                |> List.truncate (max 0 (maxApplied - cleaned.AppliedChanges.Length))

            let deferred =
                fresh
                |> List.skip applying.Length
                |> List.map (fun (id, _) -> id.StoragePoolId, id.ManifestAddress)

            if applying.IsEmpty then
                return { Meter = cleaned; Unreached = List.distinct (unreached @ deferred) }
            else
                let afterApply =
                    { cleaned with
                        RetainedManifestBytes =
                            cleaned.RetainedManifestBytes
                            + (applying
                               |> List.sumBy (fun (_, change) -> change.LogicalBytesDelta))
                        AppliedChanges =
                            cleaned.AppliedChanges
                            @ (applying |> List.map fst)
                    }

                do! dependencies.Record cleaned.RepositoryId applying
                do! dependencies.Persist afterApply

                let! afterRelease = releaseApplied dependencies afterApply
                return { Meter = afterRelease; Unreached = List.distinct (unreached @ deferred) }
        }

    /// Runs one sweep with the production cap on applied ids.
    let sweepWith (dependencies: SweepDependencies) (meter: RepositoryStorageMeterDto) (targets: CounterTarget list) =
        sweepWithLimit MaxAppliedChanges dependencies meter targets

    /// Reads the counters in this repository's partition that still hold pending meter changes. Staleness only delays a
    /// change: the sweep reads each live counter, so a stale row can never apply a change twice. A container that was
    /// never initialized throws, because "could not query" must not read as "nothing pending".
    let queryPendingCounters (container: Container) (repositoryId: RepositoryId) (cancellationToken: CancellationToken) =
        task {
            if isNull container then
                return invalidOp "The storage meter cannot query pending counter changes: the Cosmos container is not initialized."
            else
                let partitionKey = primaryKey repositoryId

                let query =
                    QueryDefinition(
                        "SELECT c.State.StoragePoolId, c.State.ManifestAddress FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND c.State.PendingMeterChangeCount > 0"
                    )
                        .WithParameter("@grainType", StateName.RepositoryContentCounter)
                        .WithParameter("@partitionKey", partitionKey)

                let options = QueryRequestOptions(MaxItemCount = Nullable SweepBatchLimit)
                use iterator = container.GetItemQueryIterator<JsonElement>(query, requestOptions = options)
                let targets = List<CounterTarget>()

                while iterator.HasMoreResults do
                    let! page = iterator.ReadNextAsync cancellationToken

                    page.Resource
                    |> Seq.iter (fun row -> targets.Add(row.GetProperty("StoragePoolId").GetString(), row.GetProperty("ManifestAddress").GetString()))

                return targets |> Seq.toList
        }

    /// The most rows one page of the pending Repository query returns.
    [<Literal>]
    let PendingRepositoryPageSize = 256

    /// One page of the pending Repository query: the Repository of each counter that holds pending changes, repeated once
    /// per counter, and the request units Cosmos DB charged for the page.
    type PendingRepositoryPage = { RepositoryIds: RepositoryId list; RequestCharge: float }

    /// Finds every Repository with a counter that still holds pending meter changes, and hands each page to `onPage` as it
    /// arrives, so a later page that fails doesn't lose earlier ones. It reads the whole container, so its idle cost follows
    /// the number of physical partitions and not the number of Repositories. The pages aren't one snapshot: a counter that
    /// changes during the query may be missed. A container that was never initialized throws, as in `queryPendingCounters`.
    let queryPendingRepositories (container: Container) (onPage: PendingRepositoryPage -> unit) (cancellationToken: CancellationToken) : Task =
        task {
            if isNull container then
                invalidOp "The storage meter cannot query pending Repositories: the Cosmos container is not initialized."

            let query =
                QueryDefinition("SELECT c.PartitionKey FROM c WHERE c.PartitionKey2 = @grainType AND c.State.PendingMeterChangeCount > 0")
                    .WithParameter("@grainType", StateName.RepositoryContentCounter)

            let options = QueryRequestOptions(MaxItemCount = Nullable PendingRepositoryPageSize)
            use iterator = container.GetItemQueryIterator<JsonElement>(query, requestOptions = options)

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync cancellationToken

                onPage
                    {
                        RepositoryIds =
                            page.Resource
                            |> Seq.map (fun row -> Guid.ParseExact(row.GetProperty("PartitionKey").GetString(), "N"))
                            |> Seq.toList
                        RequestCharge = page.RequestCharge
                    }
        }

    /// How a read's drain ended.
    type ReadDrain =
        | Drained
        | CountersUnreached of count: int
        | BudgetExhausted

    /// Drains pending changes before a read answers. Each counter is tried at most once per read, so one that stays
    /// unavailable fails the read promptly instead of holding the meter. Every counter one query finds is swept, in
    /// batches, before the next query looks for counters that appeared meanwhile. The deadline reaches the query and the
    /// sweep's SQL and counter calls, and a drain the deadline interrupted never reports success.
    let drainForRead
        (query: CancellationToken -> Task<CounterTarget list>)
        (sweep: CancellationToken -> CounterTarget list -> Task<SweepResult>)
        (hinted: unit -> CounterTarget list)
        (deadline: CancellationToken)
        =
        task {
            let attempted = HashSet<CounterTarget>()
            let unreached = HashSet<CounterTarget>()
            let mutable outcome = None

            while outcome.IsNone do
                if deadline.IsCancellationRequested then
                    outcome <- Some BudgetExhausted
                else
                    let! pending =
                        task {
                            try
                                let! found = query deadline
                                return Some found
                            with
                            | :? OperationCanceledException -> return None
                        }

                    match pending with
                    | None -> outcome <- Some BudgetExhausted
                    | Some _ when deadline.IsCancellationRequested -> outcome <- Some BudgetExhausted
                    | Some found ->
                        let batches =
                            Seq.append (hinted ()) found
                            |> Seq.distinct
                            |> Seq.filter (attempted.Contains >> not)
                            |> Seq.chunkBySize SweepBatchLimit
                            |> Seq.toArray

                        if batches.Length = 0 then
                            outcome <- Some(if unreached.Count > 0 then CountersUnreached unreached.Count else Drained)
                        else
                            let mutable index = 0

                            while index < batches.Length
                                  && not deadline.IsCancellationRequested do
                                let targets = batches[index] |> Array.toList
                                targets |> List.iter (attempted.Add >> ignore)
                                let! result = sweep deadline targets

                                result.Unreached
                                |> List.iter (unreached.Add >> ignore)

                                index <- index + 1

            return outcome.Value
        }

    /// Implements the Orleans grain for one repository's storage meter.
    type RepositoryStorageMeterActor
        (
            [<PersistentState(StateName.RepositoryStorageMeter, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<RepositoryStorageMeterDto>,
            services: IServiceProvider,
            recordChanges: RecordChanges
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("RepositoryStorageMeter.Actor")
        let mutable meter = RepositoryStorageMeterDto.Default
        let hints = HashSet<CounterTarget>()
        let mutable sweepTimer: IGrainTimer = null

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// The repository this meter counts for, taken from its key.
        member private this.RepositoryId = Guid.ParseExact(this.GetPrimaryKeyString(), "N")

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()
            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            meter <-
                if state.RecordExists then
                    state.State
                else
                    { RepositoryStorageMeterDto.Default with RepositoryId = this.RepositoryId }

            // Finish releasing changes a previous activation applied.
            if not meter.AppliedChanges.IsEmpty then this.ScheduleSweep SweepDebounce

            Task.CompletedTask

        /// Saves the whole meter state; the in-memory copy changes only after the write succeeds, and a failed write
        /// reloads what storage holds, because the write may have committed even though it threw.
        member private this.Persist(next: RepositoryStorageMeterDto) : Task =
            let repositoryId = this.RepositoryId
            let grainId = this.GetGrainId()

            let write next =
                task {
                    let previous = state.State
                    state.State <- next

                    try
                        // The test-only lost acknowledgement targets a write that replaces the stored document and
                        // applies a change.
                        if not (String.IsNullOrEmpty state.Etag)
                           && next.RetainedManifestBytes
                              <> previous.RetainedManifestBytes
                           && LostStorageAcknowledgement.shouldLose repositoryId then
                            do!
                                LostStorageAcknowledgement.commitAndLose
                                    services
                                    Grace.Shared.Constants.GraceActorStorage
                                    StateName.RepositoryStorageMeter
                                    grainId
                                    state
                                    (fun () ->
                                        log.LogWarning(
                                            "{CurrentInstant}: Node: {HostName}; RepositoryId: {RepositoryId}; {Marker}.",
                                            getCurrentInstantExtended (),
                                            getMachineName,
                                            repositoryId,
                                            LostStorageAcknowledgement.CommittedMarker
                                        ))
                        else
                            do! state.WriteStateAsync()

                        meter <- next
                    with
                    | ex ->
                        state.State <- previous
                        return raise ex
                }

            let reload () =
                task {
                    do! state.ReadStateAsync()

                    meter <-
                        if state.RecordExists then
                            state.State
                        else
                            { RepositoryStorageMeterDto.Default with RepositoryId = this.RepositoryId }
                }

            persistWith (fun next -> write next :> Task) (fun () -> reload () :> Task) (fun () -> this.RetireActivation()) next

        /// Deactivates once the current call finishes, so the next message loads the stored state and ETag.
        member private this.RetireActivation() = this.DeactivateOnIdle()

        /// Wires the sweep to this repository's counters and this meter's state. Counter calls stop waiting at the
        /// deadline; an abandoned collect is retried later, and an abandoned release leaves its id applied, so neither
        /// loses or repeats a change. The meter's own write is not abandoned; Cosmos's request timeout bounds it.
        member private this.Dependencies(deadline: CancellationToken) =
            let grainFactory = this.GrainFactory
            let repositoryId = this.RepositoryId

            let counter (storagePoolId, manifestAddress) =
                grainFactory.GetGrain<IRepositoryContentCounterActor>(RepositoryContentCounter.primaryKey repositoryId storagePoolId manifestAddress)

            {
                Collect =
                    fun target ->
                        ((counter target)
                            .GetPendingMeterChanges this.correlationId)
                            .WaitAsync(deadline)
                Release =
                    fun target revisions ->
                        ((counter target).ReleaseMeterChanges revisions this.correlationId)
                            .WaitAsync(deadline)
                Record = recordChanges deadline
                Persist = fun next -> this.Persist next
                ReportUnreached =
                    fun (storagePoolId, manifestAddress) ex ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; RepositoryId: {RepositoryId}; StoragePoolId: {StoragePoolId}; ManifestAddress: {ManifestAddress}; Storage meter could not read pending changes from a counter. Error: {Error}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            this.correlationId,
                            repositoryId,
                            storagePoolId,
                            manifestAddress,
                            ex.Message
                        )
            }

        /// Runs one sweep over up to a batch of hinted counters.
        member private this.SweepOnce() =
            this.SweepTargets(
                CancellationToken.None,
                hints
                |> Seq.truncate SweepBatchLimit
                |> Seq.toList
            )

        /// Runs one sweep over the given counters; counters it could not read, or a whole sweep that failed, stay hinted
        /// for the timer.
        member private this.SweepTargets(deadline: CancellationToken, targets: CounterTarget list) =
            sweepHinted hints (fun targets -> sweepWith (this.Dependencies deadline) meter targets) targets

        /// Starts a one-shot timer, unless one is already set. A hint waits briefly so hints that arrive together share
        /// one sweep and one meter write; a retry after a failed sweep waits longer.
        member private this.ScheduleSweep(delay: TimeSpan) =
            if isNull sweepTimer then
                sweepTimer <-
                    (this :> IGrainBase)
                        .RegisterGrainTimer((fun (_: CancellationToken) -> this.OnSweepTimer()), delay, Timeout.InfiniteTimeSpan)

        /// Sweeps the hinted counters, then schedules another sweep while work remains.
        member private this.OnSweepTimer() : Task =
            task {
                if not (isNull sweepTimer) then
                    sweepTimer.Dispose()
                    sweepTimer <- null

                // Work left after a sweep that ran cleanly is a backlog past one batch; work left by a failure, a counter
                // that could not be read, or a release that did not go through waits longer before the next try.
                let! failed =
                    task {
                        try
                            let! result = this.SweepOnce()

                            return
                                not result.Unreached.IsEmpty
                                || not meter.AppliedChanges.IsEmpty
                        with
                        | ex ->
                            log.LogWarning(
                                "{CurrentInstant}: Node: {HostName}; RepositoryId: {RepositoryId}; Storage meter sweep failed and will retry. Error: {Error}",
                                getCurrentInstantExtended (),
                                getMachineName,
                                this.RepositoryId,
                                ex.Message
                            )

                            return true
                    }

                this.ScheduleSweepIfPending(if failed then SweepRetryDelay else SweepDebounce)
            }

        /// Schedules a sweep while hinted counters or unreleased applied ids remain, so no path leaves work behind
        /// without a timer to finish it.
        member private this.ScheduleSweepIfPending(delay: TimeSpan) =
            if hints.Count > 0
               || not meter.AppliedChanges.IsEmpty then
                this.ScheduleSweep delay

        interface IRepositoryStorageMeterActor with
            /// Records the hint and schedules a sweep; the counter that sent it never waits.
            member this.NotifyPendingChange storagePoolId manifestAddress =
                hints.Add((storagePoolId, manifestAddress))
                |> ignore

                this.ScheduleSweep SweepDebounce
                Task.CompletedTask

            /// Drains every pending change the partition query finds, then answers from the total. Work the read found
            /// but could not finish gets a timer, so it is applied even if no other request or hint arrives.
            member this.ReadRetainedManifestBytes correlationId =
                task {
                    this.correlationId <- correlationId
                    use deadline = new CancellationTokenSource(ReadBudget)

                    let! drained =
                        task {
                            try
                                return!
                                    drainForRead
                                        (fun token -> queryPendingCounters cosmosContainer this.RepositoryId token)
                                        (fun token targets -> this.SweepTargets(token, targets))
                                        (fun () -> hints |> Seq.toList)
                                        deadline.Token
                            finally
                                this.ScheduleSweepIfPending SweepRetryDelay
                        }

                    match drained with
                    | Drained -> return meter.RetainedManifestBytes
                    | CountersUnreached count ->
                        return
                            invalidOp
                                $"The storage meter could not apply pending changes from {count} counter(s) for repository {this.RepositoryId}. Retry the read."
                    | BudgetExhausted ->
                        return
                            invalidOp $"The storage meter did not finish applying pending changes for repository {this.RepositoryId} in time. Retry the read."
                }
