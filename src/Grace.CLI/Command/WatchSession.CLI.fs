namespace Grace.CLI

open System
open System.IO
open System.Threading
open System.Threading.Tasks

/// Decides which `grace watch` process owns a working directory, and when a command may use its status.
/// The rules take their effects as arguments, so tests can run every order in memory.
module internal WatchSession =

    /// The isolated CLI test startup hook can request normal cancellation in its own foreground Watch child.
    let mutable internal cancellationForTests = CancellationToken.None

    /// Observes a Reference created directly from Watch without a scan or a recovery retry in this test child.
    let mutable internal referenceFromWatchForTests: Guid -> Guid -> unit = fun _ _ -> ()

    /// Describes what one look at the Watch lock file showed.
    type LockObservation =
        /// A running Watch holds the lock open.
        | Held
        /// No process holds the lock.
        | Free
        /// The lock could not be checked. A command must scan, and a starting Watch must not take over.
        | Unknown

    /// Holds the two operations on the Watch lock file.
    type LockOperations = { Observe: string -> LockObservation; TryTake: string -> IDisposable option }

    /// Reports whether an open failed because another handle excludes it.
    let private isSharingViolation (ex: IOException) =
        if OperatingSystem.IsWindows() then
            // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
            let code = ex.HResult &&& 0xFFFF
            code = 32 || code = 33
        else
            // EWOULDBLOCK on Linux and macOS.
            ex.HResult = 11 || ex.HResult = 35

    /// Uses a real lock file. The operating system closes the handle when Watch is killed, so a dead Watch never holds it.
    let fileLockOperations =
        {
            Observe =
                fun path ->
                    try
                        use _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                        Free
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> Free
                    | :? IOException as ex when isSharingViolation ex -> Held
                    | _ -> Unknown
            TryTake =
                fun path ->
                    try
                        Some(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) :> IDisposable)
                    with :? IOException as ex when isSharingViolation ex ->
                        None
        }

    /// Holds the effects of starting Watch. TryOpenStatus opens the status file so that no other process can open it.
    type StartupOperations<'Status, 'Previous when 'Status :> IDisposable> =
        {
            TryOpenStatus: unit -> 'Status option
            ObserveLock: unit -> LockObservation
            WriteClaim: 'Status -> Task<'Previous>
            TryTakeLock: unit -> IDisposable option
            Pause: unit -> Task<unit>
        }

    /// Tries again after a pause while another process briefly has the file open.
    let private retry attempts (pause: unit -> Task<unit>) (attempt: unit -> 'T option) =
        task {
            let mutable result = attempt ()
            let mutable remaining = attempts - 1

            while result.IsNone && remaining > 0 do
                do! pause ()
                result <- attempt ()
                remaining <- remaining - 1

            return result
        }

    /// Starts one Watch session, or returns None when another Watch owns the working directory.
    /// The order matters: open the status, see a free lock, write the startup claim, take the lock, then close the status.
    /// A command that sees the lock held can then never read the status that an earlier Watch left behind.
    let start attempts (operations: StartupOperations<'Status, 'Previous>) =
        task {
            match! retry attempts operations.Pause operations.TryOpenStatus with
            | None -> return None
            | Some status ->
                use _ = status :> IDisposable

                if operations.ObserveLock() <> Free then
                    return None
                else
                    let! previous = operations.WriteClaim status
                    // A command that is checking the lock can block this for a moment.
                    let! watchLock = retry attempts operations.Pause operations.TryTakeLock

                    return watchLock |> Option.map (fun watchLock -> watchLock, previous)
        }

    /// Looks at the lock before reading the status. In the other order, a command could read the status of a Watch that has
    /// stopped and then see the lock of the Watch that replaced it.
    let readStatusAfterLock (observeLock: unit -> LockObservation) (readStatus: unit -> Task<'Status>) =
        task {
            let watchIsRunning = observeLock () = Held
            let! status = readStatus ()
            return watchIsRunning, status
        }

    /// Reports whether a command may use a status instead of scanning. The caller reads its configuration before the lock.
    /// An empty ConfigurationVersionId never matches.
    let mayUseStatus watchIsRunning (selected: Guid) (published: Guid) = watchIsRunning && selected <> Guid.Empty && selected = published

    /// Reports whether a running Watch may count a status it just wrote as published. An empty ConfigurationVersionId matches
    /// here, because a configuration saved before versions existed has none. Commands must call mayUseStatus instead.
    let mayConfirmOwnStatus watchIsRunning (selected: Guid) (published: Guid) = watchIsRunning && selected = published

    /// Reports whether a command that changes local state must refuse because of the Watch that wrote a status.
    /// The caller reads the status first, which is the opposite order from readStatusAfterLock. A starting Watch closes its
    /// claim only after it takes the lock, so a lock that is free after the status was read means that its writer stopped.
    /// When the lock can't be checked, the status alone decides.
    let mustRefuse statusReportsLiveWatch (observeLock: unit -> LockObservation) = statusReportsLiveWatch && observeLock () <> Free

    /// Remembers the ConfigurationVersionId that was current before a flow began to read Grace Status.
    /// A configuration saved after that read then can't be paired with the older root.
    type ConfigurationVersionHold() =
        // The cell is emptied when the hold ends, because a file watcher can keep the flow that enabled it.
        let cell = AsyncLocal<Guid option ref option>()

        /// Gets the held value for this flow, or None when nothing is held.
        member _.Held = cell.Value |> Option.bind (fun held -> held.Value)

        /// Holds one value for this flow and the work it awaits, until the result is disposed.
        member _.Start(version: Guid) =
            let previous = cell.Value
            let held = ref (Some version)
            cell.Value <- Some held

            { new IDisposable with
                member _.Dispose() =
                    held.Value <- None
                    cell.Value <- previous
            }

        /// Moves an existing hold to a newer value. Does nothing when nothing is held.
        member _.Renew(version: Guid) =
            cell.Value
            |> Option.iter (fun held ->
                if held.Value.IsSome then
                    held.Value <- Some version)

    /// Moves Watch to the new Branch after its old status was retired, or returns the reason to move on the next timer tick.
    /// Waiting for that tick is safe even if the old file stays open, because its ConfigurationVersionId no longer matches.
    let activateBranchAfterRetireFailure retired (activate: unit -> unit) =
        if retired then
            try
                activate ()
                None
            with ex ->
                Some $"The new Branch configuration could not be loaded: {ex.Message}"
        else
            Some "Grace Watch is waiting to move to the new Branch because another program has the Watch status file open."
