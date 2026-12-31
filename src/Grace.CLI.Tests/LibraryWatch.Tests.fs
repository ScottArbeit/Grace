namespace Grace.CLI.Tests

open Grace.CLI.Command
open Grace.CLI.LibraryLocalState
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Library
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks

/// Exercise the Watch timer with an in-memory queue and clock. No working copy or server is needed.
module LibraryLockRetryTests =

    /// Release the file without another observation, or keep it locked through a reconnect at the maximum delay.
    let private simulate observed editDuration incompletePull reconnect parentEvents =
        task {
            let start = DateTime.UnixEpoch
            let catalog = LibraryCatalogDto.CreateInitial(Guid.Empty, NodaTime.Instant.FromUnixTimeTicks(0L), "watch")
            let pending = Collections.Concurrent.ConcurrentDictionary<string, WatcherChangeTypes>(StringComparer.OrdinalIgnoreCase)
            let calls = List<int>()
            let classifiedEdits = List<int>()
            let registrations = List<int>()
            let mutable second = 0
            let mutable wake = 0
            let mutable locked = true
            let mutable catchingUp = true

            if observed then
                pending["Library/HELD.txt"] <- WatcherChangeTypes.Changed

            let registration =
                LibraryWatch.Registration(
                    (fun () -> true),
                    (fun () ->
                        registrations.Add second
                        Task.CompletedTask),
                    (fun () -> Interlocked.Exchange(&wake, 1) |> ignore)
                )

            let ports: LibraryWatch.Ports =
                {
                    Now = fun () -> start.AddSeconds(float second)
                    ReadStatus =
                        fun () ->
                            Task.FromResult<LibrarySynchronization.LibrarySynchronizationStatus>(
                                {
                                    Enabled = true
                                    Paused = false
                                    State = if catchingUp then "catchingUp" else "current"
                                    LibraryCatalogVersion = None
                                    AppliedCursor = None
                                    PendingOperationCount = 0
                                    LastError = None
                                    LastErrorAt = None
                                    LastErrorPath = None
                                    LastErrorOperationId = None
                                    NextStep = None
                                    LastSuccessfulSyncAt = None
                                }
                            )
                    EnsureRegistered = registration.EnsureRegistered
                    Classify =
                        fun () ->
                            pending.TryRemove("Library") |> ignore

                            if not locked then
                                pending.TryRemove("Library/held.txt") |> ignore

                            if pending.TryRemove("Library/other.txt") |> fst then
                                classifiedEdits.Add second

                            Task.CompletedTask
                    Run =
                        fun () ->
                            calls.Add second
                            catchingUp <- locked
                            let captured = classifiedEdits.Contains second

                            let capture: LibrarySynchronization.CaptureOutcome =
                                { Captured = captured; DeferredName = false; LockedPaths = if locked then [ "Library/held.txt" ] else [] }

                            if captured then
                                second <- second + Option.defaultValue 0 editDuration

                            LibrarySynchronization.watchRetryPaths (not incompletePull || second > 0) 0 capture
                            |> Task.FromResult
                    ReadCatalog = fun () -> Task.FromResult catalog
                    ReadHealth = fun () -> { LastFailure = None; LastSuccessAtUnixTicks = None }
                    ClearFailure = ignore
                    RecordFailure = ignore
                    Log = ignore
                }

            let mutable state = LibraryWatch.initialState start catalog

            while second <= (if reconnect then 617 else 40) do
                if second = 18 && not reconnect then
                    locked <- false

                if second = 1 then
                    for change in parentEvents do
                        LibraryWatch.observe pending change "LIBRARY"

                if second = 7 && Option.isSome editDuration then
                    pending["Library/other.txt"] <- WatcherChangeTypes.Changed

                if reconnect && second = 316 then
                    registration.Reconnected()
                    registration.Reconnected()

                let woke = Interlocked.Exchange(&wake, 0) = 1
                let! next = LibraryWatch.tick ports CancellationToken.None (LibraryWatch.hasNewObservation pending state) woke state
                state <- next
                second <- second + 1

            if Option.isSome editDuration then
                Assert.That(classifiedEdits, Is.EqualTo([ 7 ]))

            if not reconnect then
                Assert.That(pending, Is.Empty)

            return calls, registrations
        }

    /// A Changed callback for the immediate parent at second one must not shorten the first retry delay.
    [<TestCase(false); TestCase(true)>]
    let ``a persistent lock spaces syncs until the file becomes readable`` observed =
        task {
            let! calls, _ = simulate observed None false false [ WatcherChangeTypes.Changed ]
            Assert.That(calls, Is.EqualTo([ 0; 5; 15; 35 ]))
        }

    /// A parent rename, creation or deletion still wakes Watch even if a Changed callback arrives last.
    [<TestCase(WatcherChangeTypes.Created); TestCase(WatcherChangeTypes.Deleted); TestCase(WatcherChangeTypes.Renamed)>]
    let ``a parent entry change interrupts the retry delay`` change =
        task {
            let! calls, _ = simulate true None false false [ WatcherChangeTypes.Changed; change; WatcherChangeTypes.Changed ]
            Assert.That(calls, Is.EqualTo([ 0; 1; 11; 31 ]))
        }

    /// A deferred name needs another capture even if a different file is still locked.
    [<Test>]
    let ``a deferred name prevents lock backoff`` () =
        let capture: LibrarySynchronization.CaptureOutcome = { Captured = false; DeferredName = true; LockedPaths = [ "Library/held.txt" ] }

        Assert.That(LibrarySynchronization.watchRetryPaths true 0 capture, Is.Empty)

    /// A second edit and a pull with more pages both need an immediate pass even with a locked path.
    [<Test>]
    let ``a lock never delays a different edit or the next page`` () =
        task {
            let! calls, _ = simulate true (Some 0) true false [ WatcherChangeTypes.Changed ]
            Assert.That(calls |> Seq.take 4, Is.EqualTo([ 0; 1; 6; 7 ]))
        }

    /// The edit finishes at 17, past the old deadline of 15. Release at 18 without a hint and wait until 37.
    [<Test>]
    let ``a slow unrelated edit gets one run before the locked file retries`` () =
        task {
            let! calls, _ = simulate true (Some 10) false false [ WatcherChangeTypes.Changed ]
            Assert.That(calls, Is.EqualTo([ 0; 5; 7; 37 ]))
        }

    /// Reconnect must restore hints on the next tick, then the same persistent lock still waits five minutes.
    [<Test>]
    let ``reconnect wakes registration once during a five minute lock delay`` () =
        task {
            let! calls, registrations = simulate true None false true []
            Assert.That(registrations, Is.EqualTo([ 0; 316 ]))
            Assert.That(calls, Is.EqualTo([ 0; 5; 15; 35; 75; 155; 315; 316; 616 ]))
        }

    /// A late reply from the previous connection cannot register the replacement connection.
    [<Test>]
    let ``reconnect during registration still registers the new connection`` () =
        task {
            let reply = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable calls = 0

            let register () =
                calls <- calls + 1
                reply.Task :> Task

            let registration = LibraryWatch.Registration((fun () -> true), register, ignore)
            let first = registration.EnsureRegistered()
            registration.Reconnected()
            reply.SetResult()
            do! first
            do! registration.EnsureRegistered()
            do! registration.EnsureRegistered()
            Assert.That(calls, Is.EqualTo(2))
        }

/// Proves a Library failure never stops Grace Watch: each tick records the failure for status, retries on a backoff
/// and keeps using the last catalog it read. Status is read back through the real local database.
[<NonParallelizable; OwnTempDirectory>]
module LibraryWatchTests =

    /// Builds one catalog version for a repository.
    let private catalog repositoryId libraries =
        {
            RepositoryId = repositoryId
            Version = Guid.NewGuid()
            Libraries = libraries
            CreatedAt = getCurrentInstant ()
            CreatedBy = "library-watch-test"
            PreviousVersion = None
        }

    /// Creates a working copy whose Library sync is enabled, paused or disabled. OwnTempDirectory deletes it.
    let private workingCopy participation =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-library-watch-{Guid.NewGuid():N}")
            Directory.CreateDirectory(root) |> ignore
            let configuration = GraceConfiguration()
            configuration.RootDirectory <- root
            configuration.RepositoryId <- Guid.NewGuid()
            configuration.GraceStatusFile <- Path.Combine(root, "grace-local.db")
            do! initialize configuration.GraceStatusFile
            let startup = catalog configuration.RepositoryId [| "Library" |]

            if participation <> "disabled" then
                enable
                    configuration.GraceStatusFile
                    {
                        RepositoryId = configuration.RepositoryId
                        Catalog = startup
                        AppliedCursor = "opaque-applied"
                        BaselinePageToken = None
                        State = "current"
                        Paused = (participation = "paused")
                        Baseline = None
                    }

            return configuration, startup
        }

    /// Counts what the tick asked Watch to do.
    type private Calls() =
        member val Runs = 0 with get, set
        member val CatalogReads = 0 with get, set
        member val Logs = List<string>()

    /// Builds tick ports over the real local database, with a controllable clock, catalog read and sync run.
    let private ports
        (configuration: GraceConfiguration)
        (clock: unit -> DateTime)
        (calls: Calls)
        (readCatalog: unit -> Task<LibraryCatalogDto>)
        (run: unit -> Task)
        : LibraryWatch.Ports
        =
        {
            Now = clock
            ReadStatus = fun () -> LibrarySynchronization.status configuration
            EnsureRegistered = fun () -> Task.CompletedTask
            Classify = fun () -> Task.CompletedTask
            Run =
                fun () ->
                    task {
                        calls.Runs <- calls.Runs + 1
                        do! run ()
                        return []
                    }
            ReadCatalog =
                fun () ->
                    calls.CatalogReads <- calls.CatalogReads + 1
                    readCatalog ()
            ReadHealth = fun () -> readHealth configuration.GraceStatusFile configuration.RepositoryId
            RecordFailure = recordFailure configuration.GraceStatusFile configuration.RepositoryId
            ClearFailure = clearFailure configuration.GraceStatusFile configuration.RepositoryId
            Log = calls.Logs.Add
        }

    /// Miss both Add and Remove notifications and a remote edit. Neither idle fallback depends on a hint.
    [<Test>]
    let ``Watch checks idle content and both empty and populated catalogs every minute`` () =
        task {
            let! configuration, populated = workingCopy "enabled"
            let empty = catalog configuration.RepositoryId [||]
            let calls = Calls()
            let mutable now = DateTime.UnixEpoch
            let mutable remote = populated
            let timer = ports configuration (fun () -> now) calls (fun () -> Task.FromResult remote) (fun () -> Task.CompletedTask)
            let mutable state = LibraryWatch.initialState now empty

            for second in 0..125 do
                now <- DateTime.UnixEpoch.AddSeconds(float second)

                if second = 61 then
                    remote <- empty

                let! next = LibraryWatch.tick timer CancellationToken.None false false state
                state <- next
                Assert.That(calls.CatalogReads, Is.EqualTo(second / 60), $"second {second}")
                Assert.That(calls.Runs, Is.EqualTo(1 + second / 60), $"second {second}")
                Assert.That(state.Catalog, Is.EqualTo(if second >= 60 && second < 120 then populated else empty))
        }

    /// A Repository hint during a failed read must survive that read. Reconnect also bypasses the polling deadline.
    [<TestCase("disabled"); TestCase("paused"); TestCase("enabled")>]
    let ``catalog hints and reconnect refresh exclusions independently of sync`` participation =
        task {
            let! configuration, populated = workingCopy participation
            let empty = catalog configuration.RepositoryId [||]
            let mutable woke = false
            let refresh = LibraryWatch.CatalogRefresh(configuration.RepositoryId, (fun () -> woke <- true))
            let calls = Calls()
            let mutable registrations = 0
            let mutable now = DateTime.UnixEpoch

            let read () =
                if calls.CatalogReads = 2 then
                    refresh.Changed(configuration.RepositoryId)
                    Task.FromException<LibraryCatalogDto>(HttpRequestException("offline"))
                else
                    Task.FromResult(if calls.CatalogReads = 1 then populated else empty)

            let timer =
                { ports configuration (fun () -> now) calls read (fun () -> Task.CompletedTask) with
                    EnsureRegistered =
                        fun () ->
                            registrations <- registrations + 1
                            Task.CompletedTask
                }

            let tick state =
                now <- now.AddSeconds(1.0)
                let wake = woke
                woke <- false
                LibraryWatch.tick timer CancellationToken.None false wake (refresh.BeforeTick state)

            refresh.Changed(Guid.NewGuid())
            let! unchanged = tick (LibraryWatch.initialState now empty)
            Assert.That(calls.CatalogReads, Is.Zero)
            refresh.Changed(configuration.RepositoryId)
            refresh.Changed(configuration.RepositoryId)
            let! added = tick unchanged
            Assert.That(added.Catalog, Is.EqualTo(populated))
            Assert.That(calls.Runs, Is.EqualTo(if participation = "enabled" then 2 else 0))
            let! quiet = tick added
            Assert.That(calls.CatalogReads, Is.EqualTo(1))
            refresh.Reconnected()
            let! failed = tick quiet
            Assert.That(failed.CatalogFailures, Is.EqualTo(1))
            Assert.That(failed.Catalog, Is.EqualTo(populated))
            let! removed = tick failed
            Assert.That(removed.Catalog, Is.EqualTo(empty))
            Assert.That(removed.CatalogFailures, Is.Zero)
            Assert.That(calls.CatalogReads, Is.EqualTo(3))

            if participation <> "enabled" then
                Assert.That(registrations, Is.Zero)
                Assert.That(calls.Runs, Is.Zero)
        }

    /// An edit arrives while status is being read, after Watch sampled the queue. It must still reach capture.
    [<Test>]
    let ``an idle tick cannot consume an edit without running sync`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let mutable now = DateTime.UnixEpoch
            let pending = Collections.Concurrent.ConcurrentDictionary<string, WatcherChangeTypes>()
            let timer = ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) (fun () -> Task.CompletedTask)
            let! idle = LibraryWatch.tick timer CancellationToken.None false false (LibraryWatch.initialState now startup)

            let racing =
                { timer with
                    ReadStatus =
                        fun () ->
                            pending["Library/edit.txt"] <- WatcherChangeTypes.Changed
                            timer.ReadStatus()
                    Classify =
                        fun () ->
                            pending.Clear()
                            Task.CompletedTask
                }

            now <- now.AddSeconds(1.0)
            let! sampled = LibraryWatch.tick racing CancellationToken.None (LibraryWatch.hasNewObservation pending idle) false idle
            now <- now.AddSeconds(1.0)
            let next = { racing with ReadStatus = timer.ReadStatus }
            let! _ = LibraryWatch.tick next CancellationToken.None (LibraryWatch.hasNewObservation pending sampled) false sampled
            Assert.That(calls.Runs, Is.EqualTo(2))
            Assert.That(pending, Is.Empty)
        }

    /// A pending operation can appear after the last successful sync even when the saved state still says current.
    [<Test>]
    let ``pending operations unfinished pages and hints interrupt the idle wait`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let mutable now = DateTime.UnixEpoch
            let timer = ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) (fun () -> Task.CompletedTask)
            let! current = timer.ReadStatus()
            let mutable state = LibraryWatch.initialState now startup
            let runs = List<int>()

            for second in 0..72 do
                now <- DateTime.UnixEpoch.AddSeconds(float second)

                let status =
                    match second with
                    | 2 -> { current with PendingOperationCount = 1 }
                    | 3
                    | 4 -> { current with State = "catchingUp" }
                    | _ -> current

                let active = { timer with ReadStatus = fun () -> Task.FromResult status }
                let before = calls.Runs
                let! next = LibraryWatch.tick active CancellationToken.None false (second = 10) state

                if calls.Runs > before then
                    runs.Add second

                state <- next

            Assert.That(runs, Is.EqualTo([ 0; 2; 3; 4; 10; 70 ]))
        }

    /// A due sync must wait for classification to succeed, including when a hint arrives during backoff.
    [<Test>]
    let ``classification failure delays capture for five seconds`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let mutable now = DateTime.UnixEpoch
            let timer = ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) (fun () -> Task.CompletedTask)
            let broken = { timer with Classify = fun () -> Task.FromException(IOException("classification failed")) }
            let! failed = LibraryWatch.tick broken CancellationToken.None true false (LibraryWatch.initialState now startup)
            Assert.That(calls.Runs, Is.Zero)
            now <- now.AddSeconds(4.0)
            let! waiting = LibraryWatch.tick timer CancellationToken.None true true failed
            Assert.That(calls.Runs, Is.Zero)
            now <- now.AddSeconds(1.0)
            let! _ = LibraryWatch.tick timer CancellationToken.None false false waiting
            Assert.That(calls.Runs, Is.EqualTo(1))
        }

    /// Watch must reach capture on the same tick even when one observed file can't be read.
    [<Test>]
    let ``a locked observation lets Watch capture other edits on the same tick`` () =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("Windows filesystem contract.")

            let! configuration, startup = workingCopy "enabled"
            configuration.ObjectDirectory <- Path.Combine(configuration.RootDirectory, ".grace", "objects")
            let library = Directory.CreateDirectory(Path.Combine(configuration.RootDirectory, "Library"))
            let path = Path.Combine(library.FullName, "a.txt")
            let other = Path.Combine(library.FullName, "b.txt")
            File.WriteAllText(path, "locked edit")
            File.WriteAllText(other, "readable edit")
            let calls = Calls()
            let now = DateTime.UtcNow
            let observations = Collections.Concurrent.ConcurrentDictionary<string, WatcherChangeTypes>(StringComparer.OrdinalIgnoreCase)
            observations[path] <- WatcherChangeTypes.Changed
            observations[other] <- WatcherChangeTypes.Changed

            /// Drain the actual Watch queue before each sync.
            let classify () = Watch.classifyLibraryObservations configuration observations CancellationToken.None :> Task

            /// Use the normal scan and SQLite insert without submitting to a server.
            let capture () =
                LibrarySynchronization.captureSaved configuration |> ignore

                Task.CompletedTask

            let tickPorts = { ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) capture with Classify = classify }

            /// Hold the clock still so only a queued observation can trigger the second run.
            let tick state = LibraryWatch.tick tickPorts CancellationToken.None (observations.Count > 0) false state

            /// Read the actual saved paths from the copy's database.
            let saves () =
                readOperations configuration.GraceStatusFile configuration.RepositoryId
                |> Array.map (fun op -> op.SourcePath)

            use held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            let failure = Assert.Throws<IOException>(Action(fun () -> File.ReadAllBytes(path) |> ignore))
            Assert.That(failure.HResult, Is.EqualTo(0x80070020))
            let! first = tick (LibraryWatch.initialState now startup)
            Assert.That(saves (), Is.EqualTo<string array>([| "Library/b.txt" |]), String.concat " " calls.Logs)
            Assert.That(first.SyncFailures, Is.Zero)
            Assert.That(observations.Keys, Is.EquivalentTo([| path |]))
            held.Dispose()
            let! second = tick first
            Assert.That(second.SyncFailures, Is.Zero)
            Assert.That(observations, Is.Empty)
            Assert.That(saves (), Is.EquivalentTo([| "Library/a.txt"; "Library/b.txt" |]))
        }

    /// Retries start at five seconds, double after each failure, and stop growing at five minutes.
    [<Test>]
    let ``retry delay doubles from five seconds and caps at five minutes`` () =
        let seconds =
            [ 0; 1; 2; 3; 6; 7; 50 ]
            |> List.map (fun failures -> (LibraryWatch.retryDelay failures).TotalSeconds)

        Assert.That(seconds, Is.EqualTo([ 0.0; 5.0; 10.0; 20.0; 160.0; 300.0; 300.0 ]))

    /// A failed catalog read never stops Watch, keeps the last catalog and is shown in status, whatever the copy's participation.
    [<TestCase("enabled"); TestCase("paused"); TestCase("disabled")>]
    let ``failed catalog read keeps the last catalog and is shown in status`` participation =
        task {
            let! configuration, startup = workingCopy participation
            let calls = Calls()
            let now = ref DateTime.UtcNow
            let catalogAvailable = ref false

            let readCatalog () =
                if catalogAvailable.Value then
                    Task.FromResult startup
                else
                    Task.FromException<LibraryCatalogDto>(HttpRequestException("The Library catalog route is unavailable."))

            let tickPorts = ports configuration (fun () -> now.Value) calls readCatalog (fun () -> Task.CompletedTask)

            let initial = LibraryWatch.initialState now.Value startup
            now.Value <- now.Value.AddSeconds(60.0)
            let! failed = LibraryWatch.tick tickPorts CancellationToken.None false false initial

            Assert.That(calls.CatalogReads, Is.EqualTo(1))
            Assert.That(failed.Catalog, Is.EqualTo(startup), "Watch must keep excluding the last catalog's roots.")
            Assert.That(failed.CatalogFailures, Is.EqualTo(1))
            Assert.That(failed.NextCatalogRefresh, Is.EqualTo(now.Value + LibraryWatch.retryDelay 1))
            Assert.That(calls.Runs, Is.EqualTo(if participation = "enabled" then 1 else 0))

            let! status = LibrarySynchronization.status configuration
            Assert.That(status.Enabled, Is.EqualTo(participation <> "disabled"))
            Assert.That(status.LastError, Is.EqualTo(Some "The Library catalog route is unavailable."))
            Assert.That(status.NextStep.Value, Does.Contain("last Library catalog"))
            Assert.That(status.LastErrorAt.IsSome, Is.True)

            Assert.That(
                calls.Logs
                |> Seq.exists (fun line -> line.Contains("Library catalog read failed")),
                Is.True
            )

            // Before the backoff ends, Watch doesn't read the catalog again.
            now.Value <- now.Value + TimeSpan.FromSeconds 1.0
            let! waiting = LibraryWatch.tick tickPorts CancellationToken.None false false failed
            Assert.That(calls.CatalogReads, Is.EqualTo(1))

            // Once the catalog can be read again, the failure stops showing in status.
            catalogAvailable.Value <- true
            now.Value <- waiting.NextCatalogRefresh
            let! recovered = LibraryWatch.tick tickPorts CancellationToken.None false false waiting
            Assert.That(calls.CatalogReads, Is.EqualTo(2))
            Assert.That(recovered.CatalogFailures, Is.Zero)
            let! clean = LibrarySynchronization.status configuration
            Assert.That(clean.LastError, Is.EqualTo(None))
            Assert.That(clean.NextStep, Is.EqualTo(None))
        }

    /// A sync that keeps failing is retried on a backoff, not on every one-second tick, and status shows the failure.
    [<Test>]
    let ``failing sync is retried on a backoff`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let start = DateTime.UtcNow
            let now = ref start
            let succeed = ref false

            let run () =
                if succeed.Value then
                    recordSyncSuccess configuration.GraceStatusFile configuration.RepositoryId (getCurrentInstant().ToUnixTimeTicks())
                    Task.CompletedTask
                else
                    Task.FromException(InvalidOperationException("Simulated Library sync failure."))

            let tickPorts = ports configuration (fun () -> now.Value) calls (fun () -> Task.FromResult startup) run

            let mutable state = LibraryWatch.initialState start startup
            let runsAt = List<int>()

            // Tick once a second for 40 seconds and note which seconds ran a sync.
            let mutable second = 0

            while second <= 40 do
                now.Value <- start + TimeSpan.FromSeconds(float second)
                let before = calls.Runs
                let! next = LibraryWatch.tick tickPorts CancellationToken.None false false state
                state <- next

                if calls.Runs > before then
                    runsAt.Add second

                second <- second + 1

            Assert.That(runsAt, Is.EqualTo([ 0; 5; 15; 35 ]))
            Assert.That(state.SyncFailures, Is.EqualTo(4))

            let! failed = LibrarySynchronization.status configuration
            Assert.That(failed.LastError, Is.EqualTo(Some "Simulated Library sync failure."))
            Assert.That(failed.NextStep, Is.EqualTo(Some LibrarySynchronization.retryNextStep))

            // A successful retry clears the error and starts a fresh minute of idle time.
            succeed.Value <- true
            now.Value <- state.NextSync
            let! recovered = LibraryWatch.tick tickPorts CancellationToken.None false false state
            Assert.That(recovered.SyncFailures, Is.Zero)
            Assert.That(recovered.NextSync, Is.EqualTo(now.Value.AddSeconds(60.0)))
            let! clean = LibrarySynchronization.status configuration
            Assert.That(clean.LastError, Is.EqualTo(None))
            Assert.That(clean.LastSuccessfulSyncAt.IsSome, Is.True)
        }

    /// A failure the sync run recorded itself, with its affected path, isn't replaced by the tick's less specific record.
    [<Test>]
    let ``tick keeps the failure a sync run recorded with its path`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let now = DateTime.UtcNow
            let operationId = Guid.NewGuid()

            let run () =
                LibrarySynchronization.LibrarySyncFailureException(
                    "Library submission returned rejected: itemTombstoned. Saved input remains pending.",
                    Some "Library/same.txt",
                    Some operationId,
                    "The server rejected this change. Your saved file is kept."
                )
                :> exn
                |> LibrarySynchronization.describeFailure SyncFailureSource.Sync None None
                |> recordFailure configuration.GraceStatusFile configuration.RepositoryId

                Task.FromException(InvalidOperationException("Library submission returned rejected: itemTombstoned. Saved input remains pending."))

            let tickPorts = ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) run

            let! _ = LibraryWatch.tick tickPorts CancellationToken.None false false (LibraryWatch.initialState now startup)
            let! status = LibrarySynchronization.status configuration
            Assert.That(status.LastErrorPath, Is.EqualTo(Some "Library/same.txt"))
            Assert.That(status.LastErrorOperationId, Is.EqualTo(Some operationId))
            Assert.That(status.NextStep, Is.EqualTo(Some "The server rejected this change. Your saved file is kept."))
        }

    /// A catalog failure, and its recovery, never erase the reason a sync is still blocked.
    [<Test>]
    let ``catalog failure and recovery keep the blocked sync reason`` () =
        task {
            let! configuration, _ = workingCopy "enabled"
            let db, repositoryId = configuration.GraceStatusFile, configuration.RepositoryId
            let now = getCurrentInstant().ToUnixTimeTicks()

            recordFailure
                db
                repositoryId
                {
                    Source = SyncFailureSource.Sync
                    Message = "Library submission returned rejected: itemTombstoned. Saved input remains pending."
                    Path = Some "Library/same.txt"
                    OperationId = None
                    NextStep = "The server rejected this change. Your saved file is kept."
                    AtUnixTicks = now
                }

            recordFailure
                db
                repositoryId
                {
                    Source = SyncFailureSource.Catalog
                    Message = "The Library catalog route is unavailable."
                    Path = None
                    OperationId = None
                    NextStep = "Grace Watch keeps using the last Library catalog it read and retries automatically."
                    AtUnixTicks = now + 1L
                }

            let! duringOutage = LibrarySynchronization.status configuration
            Assert.That(duringOutage.LastError, Is.EqualTo(Some "The Library catalog route is unavailable."))

            clearFailure db repositoryId SyncFailureSource.Catalog
            let! afterRecovery = LibrarySynchronization.status configuration
            Assert.That(afterRecovery.LastError, Is.EqualTo(Some "Library submission returned rejected: itemTombstoned. Saved input remains pending."))
            Assert.That(afterRecovery.LastErrorPath, Is.EqualTo(Some "Library/same.txt"))

            recordSyncSuccess db repositoryId (now + 2L)
            let! afterSync = LibrarySynchronization.status configuration
            Assert.That(afterSync.LastError, Is.EqualTo(None))
            Assert.That(afterSync.LastSuccessfulSyncAt.IsSome, Is.True)
        }

    /// A failure that takes longer than its backoff still gets the full rest before the next attempt.
    [<Test>]
    let ``backoff starts when a slow failure ends`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let start = DateTime.UtcNow
            let now = ref start

            // Each failed attempt takes 15 seconds, longer than the first 5-second backoff.
            let run () =
                now.Value <- now.Value + TimeSpan.FromSeconds 15.0
                Task.FromException(TimeoutException("The Library request timed out."))

            let tickPorts = ports configuration (fun () -> now.Value) calls (fun () -> Task.FromResult startup) run

            let! first = LibraryWatch.tick tickPorts CancellationToken.None false false (LibraryWatch.initialState start startup)
            Assert.That(calls.Runs, Is.EqualTo(1))
            Assert.That(first.NextSync, Is.EqualTo(start + TimeSpan.FromSeconds 20.0))

            now.Value <- now.Value + TimeSpan.FromSeconds 1.0
            let! _ = LibraryWatch.tick tickPorts CancellationToken.None false false first
            Assert.That(calls.Runs, Is.EqualTo(1), "The next timer tick retried before the backoff after the failure ended.")
        }

    /// A requested stop isn't a failure: the run records nothing and doesn't mark the copy blocked.
    [<Test>]
    let ``requested stop leaves status unchanged while other failures block`` () =
        task {
            let! configuration, _ = workingCopy "enabled"
            use cancellation = new CancellationTokenSource()
            cancellation.Cancel()

            LibrarySynchronization.finishFailedRun configuration None cancellation.Token (OperationCanceledException(cancellation.Token))
            let! stopped = LibrarySynchronization.status configuration
            Assert.That(stopped.State, Is.EqualTo("current"))
            Assert.That(stopped.LastError, Is.EqualTo(None))

            LibrarySynchronization.finishFailedRun configuration None CancellationToken.None (InvalidOperationException("Simulated Library sync failure."))
            let! failed = LibrarySynchronization.status configuration
            Assert.That(failed.State, Is.EqualTo("blocked"))
            Assert.That(failed.LastError, Is.EqualTo(Some "Simulated Library sync failure."))
        }

    /// Stopping Watch is the one thing allowed to propagate out of a tick, and it isn't recorded as a failure.
    [<Test>]
    let ``cancellation propagates and is not recorded`` () =
        task {
            let! configuration, startup = workingCopy "enabled"
            let calls = Calls()
            let now = DateTime.UtcNow
            use cancellation = new CancellationTokenSource()
            cancellation.Cancel()

            let tickPorts = ports configuration (fun () -> now) calls (fun () -> Task.FromResult startup) (fun () -> Task.FromCanceled(cancellation.Token))

            try
                let! _ = LibraryWatch.tick tickPorts cancellation.Token false false (LibraryWatch.initialState now startup)
                Assert.Fail("Cancellation of Watch must propagate.")
            with :? OperationCanceledException ->
                ()

            let! status = LibrarySynchronization.status configuration
            Assert.That(status.LastError, Is.EqualTo(None))
        }

    /// A changed catalog replaces the last catalog Watch read, so Watch can widen its Library exclusion.
    [<Test>]
    let ``changed catalog is returned for Watch to widen exclusion`` () =
        task {
            let! configuration, startup = workingCopy "disabled"
            let calls = Calls()
            let now = DateTime.UtcNow
            let changed = catalog configuration.RepositoryId [| "Library"; "Added" |]

            let tickPorts = ports configuration (fun () -> now.AddSeconds(60.0)) calls (fun () -> Task.FromResult changed) (fun () -> Task.CompletedTask)

            let! next = LibraryWatch.tick tickPorts CancellationToken.None false false (LibraryWatch.initialState now startup)
            Assert.That(next.Catalog, Is.EqualTo(changed))

            Assert.That(calls.Logs |> Seq.exists (fun line -> line.Contains("Library catalog changed")), Is.True)
        }

    /// Status text names the failure, the affected path and the next step, after the unchanged participation line.
    [<Test>]
    let ``status text shows the failure and next step`` () =
        let status: LibrarySynchronization.LibrarySynchronizationStatus =
            {
                Enabled = true
                Paused = false
                State = "blocked"
                LibraryCatalogVersion = None
                AppliedCursor = None
                PendingOperationCount = 1
                LastError = Some "Library submission returned rejected: itemTombstoned. Saved input remains pending."
                LastErrorAt = Some(NodaTime.Instant.FromUtc(2026, 11, 25, 10, 0))
                LastErrorPath = Some "Library/same.txt"
                LastErrorOperationId = None
                NextStep = Some "The server rejected this change. Your saved file is kept."
                LastSuccessfulSyncAt = None
            }

        let text = LibraryCommand.synchronizationStatusText status
        Assert.That(text, Does.StartWith("Library synchronization: Enabled=True, Paused=False, State=blocked, Pending=1."))
        Assert.That(text, Does.Contain("Last error at 2026-11-25T10:00:00Z: Library submission returned rejected: itemTombstoned"))
        Assert.That(text, Does.Contain("Affected path: Library/same.txt"))
        Assert.That(text, Does.Contain("Next step: The server rejected this change. Your saved file is kept."))
