namespace Grace.CLI.Command

open Grace.CLI.LibraryLocalState
open Grace.Types.Library
open System
open System.Collections.Concurrent
open System.Collections.Immutable
open System.IO
open System.Threading
open System.Threading.Tasks

/// Runs Grace Watch's Library work for one timer tick, so a Library failure never stops Watch.
/// Watch reads the catalog on every copy, because it needs the Library roots to keep Library files out of
/// version control. A failed step is recorded for `grace library sync status`, logged, and retried on a backoff.
/// Version-control work runs on the same tick whatever happens here. Only cancellation of Watch itself propagates.
module internal LibraryWatch =

    /// Recover missed content hints and local edits when the last sync caught up.
    let private idleSyncInterval = TimeSpan.FromSeconds 60.0

    /// Recover missed Repository notifications even when Library sync is disabled or paused.
    let private catalogInterval = TimeSpan.FromSeconds 60.0

    /// Spaces retries after consecutive failures: 5 seconds, doubling each time, capped at 5 minutes.
    let retryDelay consecutiveFailures =
        if consecutiveFailures <= 0 then
            TimeSpan.Zero
        else
            let seconds = 5.0 * Math.Pow(2.0, float (min (consecutiveFailures - 1) 10))

            TimeSpan.FromSeconds(min seconds 300.0)

    /// The timer registers for Library hints. A replacement SignalR connection needs its own registration.
    type Registration(connected: unit -> bool, register: unit -> Task, wake: unit -> unit) =
        let mutable registered = 0

        /// Wake the existing timer even if the next retry of a locked file is minutes away.
        member _.Reconnected() =
            Interlocked.Exchange(&registered, 0) |> ignore
            wake ()

        /// Only the timer calls this. Mark the attempt before awaiting it so a late reply cannot undo a reconnect.
        member _.EnsureRegistered() : Task =
            task {
                if Volatile.Read(&registered) = 0 && connected () then
                    Interlocked.Exchange(&registered, 1) |> ignore

                    try
                        do! register ()
                    with ex ->
                        Interlocked.Exchange(&registered, 0) |> ignore
                        return raise ex
            }

    /// The effects one tick needs, supplied by Watch and replaced by tests.
    type Ports =
        {
            /// Reads the current time.
            Now: unit -> DateTime
            /// Reads this copy's local Library participation.
            ReadStatus: unit -> Task<LibrarySynchronization.LibrarySynchronizationStatus>
            /// Registers this Watch for Library wake hints, if it isn't registered yet.
            EnsureRegistered: unit -> Task
            /// Classifies the paths Watch observed in Library roots since the last tick.
            Classify: unit -> Task
            /// Returns the locked paths when they are the only work left. A racing pause returns an empty list.
            Run: unit -> Task<string list>
            /// Reads the repository's Library catalog from the server.
            ReadCatalog: unit -> Task<LibraryCatalogDto>
            /// Reads the latest recorded failure and success.
            ReadHealth: unit -> SyncHealth
            /// Records a failure for status.
            RecordFailure: SyncFailure -> unit
            /// Clears the recorded failure of one source, after a success of the same kind disproves it.
            ClearFailure: SyncFailureSource -> unit
            /// Logs a message to Watch's output.
            Log: string -> unit
        }

    /// What the tick remembers between timer ticks.
    type State =
        {
            /// The last catalog Watch read successfully.
            Catalog: LibraryCatalogDto
            /// When Library sync may next run without a new observation or wake hint.
            NextSync: DateTime
            /// How many Library steps failed in a row; while nonzero, sync waits for NextSync.
            SyncFailures: int
            /// Full paths that can stay queued without triggering an early retry.
            LockedPaths: ImmutableHashSet<string>
            /// Consecutive runs waiting on this same set of files.
            LockAttempts: int
            /// When Watch next reads the catalog.
            NextCatalogRefresh: DateTime
            /// How many catalog reads failed in a row.
            CatalogFailures: int
            /// Failure sources that might still be recorded and should be cleared by their next success.
            MayHaveFailures: Set<SyncFailureSource>
        }

    /// Coalesce hints for this Watch connection. Only the timer reads the catalog and updates exclusions.
    type CatalogRefresh(repositoryId: Guid, wakeSync: unit -> unit) =
        let mutable pending = 0

        /// Refresh exclusions on every copy and let participating copies adopt added roots promptly.
        member _.Changed(id: Guid) =
            if id = repositoryId then
                Interlocked.Exchange(&pending, 1) |> ignore
                wakeSync ()

        /// A catalog change may have occurred while the connection was down.
        member _.Reconnected() = Interlocked.Exchange(&pending, 1) |> ignore

        /// Consume the request before the read so a change during the read schedules another refresh.
        member _.BeforeTick(state: State) =
            if Interlocked.Exchange(&pending, 0) = 1 then
                { state with NextCatalogRefresh = DateTime.MinValue }
            else
                state

    /// Match the Windows observation queue even when the spellings differ in case.
    let private noLocks = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase)

    /// Starts tick state from the catalog Watch read at startup. Earlier runs may have left failures recorded.
    let initialState (now: DateTime) (catalog: LibraryCatalogDto) =
        {
            Catalog = catalog
            NextSync = DateTime.MinValue
            SyncFailures = 0
            LockedPaths = noLocks
            LockAttempts = 0
            NextCatalogRefresh = now + catalogInterval
            CatalogFailures = 0
            MayHaveFailures = Set.ofList [ SyncFailureSource.Watch; SyncFailureSource.Catalog ]
        }

    /// A Changed callback or a retry must not overwrite a queued create, delete or rename.
    let observe (pending: ConcurrentDictionary<string, WatcherChangeTypes>) change path =
        if change = WatcherChangeTypes.Changed then
            pending.TryAdd(path, change) |> ignore
        else
            pending[path] <- change

    /// Creating a locked file can also change its immediate parent. Leave both queued until the retry.
    /// A different edit or a change to an entry's name or existence still needs a scan now.
    let hasNewObservation (pending: ConcurrentDictionary<string, WatcherChangeTypes>) (state: State) =
        let waiting (path: string) =
            state.LockedPaths.Contains path
            || state.LockedPaths
               |> Seq.exists (fun locked -> StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(locked), path))

        not pending.IsEmpty
        && (state.LockedPaths.IsEmpty
            || pending
               |> Seq.exists (fun entry -> entry.Value <> WatcherChangeTypes.Changed || not (waiting entry.Key)))

    /// Start the delay at completion. New locks start at five seconds and ordinary progress resets the delay.
    let private afterRun (now: DateTime) (locked: string list) (state: State) =
        let paths = noLocks.Union locked

        let attempts =
            if paths.IsEmpty then 0
            elif paths.SetEquals state.LockedPaths then state.LockAttempts + 1
            else 1

        let delay = if attempts = 0 then idleSyncInterval else retryDelay attempts
        { state with SyncFailures = 0; LockedPaths = paths; LockAttempts = attempts; NextSync = now + delay }

    /// Reports whether an exception means Watch itself is stopping, which is the only thing allowed to propagate.
    let private isStopping (cancellationToken: CancellationToken) (ex: exn) = ex :? OperationCanceledException && cancellationToken.IsCancellationRequested

    /// Records a failure that the failing step didn't record itself, then logs it. Never throws.
    let private reportFailure (ports: Ports) source (tickStartTicks: int64) (ex: exn) =
        try
            // A sync run records its own failure with the affected path; keep that richer record.
            let failure =
                match ports.ReadHealth().LastFailure with
                | Some recorded when recorded.AtUnixTicks >= tickStartTicks -> recorded
                | _ ->
                    let described = LibrarySynchronization.describeFailure source None None ex
                    ports.RecordFailure described
                    described

            let path =
                failure.Path
                |> Option.map (fun value -> $" Path: {value}.")
                |> Option.defaultValue ""

            ports.Log $"Library sync failed: {failure.Message}{path} Next step: {failure.NextStep}"
        with recordingFailure ->
            ports.Log $"Library sync failed: {ex.Message} (Grace couldn't record this for status: {recordingFailure.Message})"

    /// Clears a recorded failure after a success of the same kind, if one might be recorded. Never throws.
    let private clearIfNeeded (ports: Ports) source (state: State) =
        if state.MayHaveFailures.Contains source then
            try
                ports.ClearFailure source
                { state with MayHaveFailures = state.MayHaveFailures.Remove source }
            with ex ->
                ports.Log $"Grace couldn't clear a resolved Library failure from status: {ex.Message}"
                state
        else
            state

    /// Runs Library sync and the catalog refresh for one tick and returns the next state. Throws only when Watch is stopping.
    let tick (ports: Ports) (cancellationToken: CancellationToken) (observed: bool) (woke: bool) (state: State) =
        task {
            let now = ports.Now()

            let tickStartTicks = NodaTime.Instant.FromDateTimeUtc(now.ToUniversalTime()).ToUnixTimeTicks()

            let mutable state = state

            // Library sync: local status, wake registration, observation classification, then the run itself.
            // A thrown failure delays all sync work. A lock delays only a retry of the same files.
            let waitingForLocks = state.LockAttempts > 0 && not (observed || woke)

            let inBackoff = (state.SyncFailures > 0 || waitingForLocks) && now < state.NextSync

            if not inBackoff then
                // Watch's own steps. Their failures are recorded as Watch failures and cleared when the steps next succeed.
                let mutable runDue = false

                try
                    let! status = ports.ReadStatus()

                    if status.Enabled && not status.Paused then
                        do! ports.EnsureRegistered()

                        let needsSync =
                            state.SyncFailures > 0
                            || woke
                            || observed
                            || status.State <> "current"
                            || status.PendingOperationCount > 0
                            || now >= state.NextSync

                        // An edit can arrive after the timer sampled the queue. Leave it queued on idle ticks.
                        if needsSync then
                            do! ports.Classify()
                            runDue <- true

                        state <- clearIfNeeded ports SyncFailureSource.Watch state
                    else
                        // A paused or disabled copy has nothing to retry.
                        state <- clearIfNeeded ports SyncFailureSource.Watch { state with SyncFailures = 0; LockedPaths = noLocks; LockAttempts = 0 }
                with ex when not (isStopping cancellationToken ex) ->
                    reportFailure ports SyncFailureSource.Watch tickStartTicks ex
                    let failures = state.SyncFailures + 1

                    state <-
                        { state with
                            SyncFailures = failures
                            NextSync = ports.Now() + retryDelay failures
                            MayHaveFailures = state.MayHaveFailures.Add SyncFailureSource.Watch
                        }

                // The sync run. It records its own failures and successes; only a later successful run clears them.
                if runDue then
                    try
                        let! locked = ports.Run()
                        state <- afterRun (ports.Now()) locked state
                    with ex when not (isStopping cancellationToken ex) ->
                        reportFailure ports SyncFailureSource.Sync tickStartTicks ex
                        let failures = state.SyncFailures + 1
                        // The backoff starts when the failed attempt ends, so a slow failure still gets its full rest.
                        state <- { state with SyncFailures = failures; NextSync = ports.Now() + retryDelay failures }

            // Catalog refresh: keep the last catalog that was read. Watch widens its exclusion when State.Catalog changes.
            if now >= state.NextCatalogRefresh then
                try
                    let! catalog = ports.ReadCatalog()

                    if catalog <> state.Catalog then
                        ports.Log "The repository's Library catalog changed. Grace Watch now keeps the old and new Library roots out of version control."

                    state <-
                        clearIfNeeded
                            ports
                            SyncFailureSource.Catalog
                            { state with Catalog = catalog; CatalogFailures = 0; NextCatalogRefresh = ports.Now() + catalogInterval }
                with ex when not (isStopping cancellationToken ex) ->
                    let failure =
                        { LibrarySynchronization.describeFailure SyncFailureSource.Catalog None None ex with
                            NextStep = "Grace Watch keeps using the last Library catalog it read and retries automatically."
                        }

                    try
                        ports.RecordFailure failure
                        ports.Log $"Library catalog read failed: {failure.Message} Next step: {failure.NextStep}"
                    with recordingFailure ->
                        ports.Log $"Library catalog read failed: {ex.Message} (Grace couldn't record this for status: {recordingFailure.Message})"

                    let failures = state.CatalogFailures + 1

                    state <-
                        { state with
                            CatalogFailures = failures
                            NextCatalogRefresh = ports.Now() + retryDelay failures
                            MayHaveFailures = state.MayHaveFailures.Add SyncFailureSource.Catalog
                        }

            return state
        }
