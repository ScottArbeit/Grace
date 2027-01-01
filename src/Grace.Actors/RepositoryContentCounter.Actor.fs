namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.RepositoryContentCounter
open Grace.Types.Common
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Provides short-lived replay results without making Redis part of repository manifest membership.
type IRepositoryCounterRecentResult =

    /// Returns a cached result or `None` when the operation is unknown, expired, malformed, or unavailable.
    abstract member TryGetAsync:
        repositoryId: RepositoryId *
        storagePoolId: StoragePoolId *
        manifestAddress: ManifestAddress *
        operationId: RepositoryContentCounterOperationId *
        cancellationToken: CancellationToken ->
            Task<RepositoryContentCounterCompletedChange option>

    /// Attempts to cache one completed result for ten minutes and reports whether Redis accepted the write.
    abstract member TrySetAsync:
        repositoryId: RepositoryId *
        storagePoolId: StoragePoolId *
        manifestAddress: ManifestAddress *
        change: RepositoryContentCounterCompletedChange *
        cancellationToken: CancellationToken ->
            Task<bool>

/// Groups Orleans actor helpers for repository content counter keys, proxies, state, or workflow transitions.
module RepositoryContentCounter =

    /// Coordinates primary key logic for the RepositoryContentCounter actor.
    let primaryKey (repositoryId: RepositoryId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) =
        $"{repositoryId:N}|{storagePoolId}|{manifestAddress}"

    /// Keys a repository's storage meter by the first segment of every counter key, so the meter shares their partition.
    let storageMeterPrimaryKey (repositoryId: RepositoryId) = Extensions.ActorProxy.RepositoryStorageMeter.GetPrimaryKey repositoryId

    /// Builds the stable identity for one exact positive logical count replacement.
    let repairOperationId (repositoryId: RepositoryId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) expectedRevision rebuiltCount =
        RepositoryContentCounterOperationId
            $"manifest-logical-repair:{repositoryId:N}:{storagePoolId}:{manifestAddress}:revision:{expectedRevision}:count:{rebuiltCount}"

    /// Maps a RepositoryContentCounter command case to the operation name used in idempotency and diagnostics.
    let commandName command =
        match command with
        | RepositoryContentCounterCommand.AddReference _ -> "AddReference"
        | RepositoryContentCounterCommand.RemoveReference _ -> "RemoveReference"

    /// Extracts the client operation id that lets command retries match previously emitted events.
    let operationId command =
        match command with
        | RepositoryContentCounterCommand.AddReference (operationId, _, _, _, _) -> operationId
        | RepositoryContentCounterCommand.RemoveReference (operationId, _, _, _) -> operationId

    /// Coordinates command target logic for the RepositoryContentCounter actor.
    let private commandTarget command =
        match command with
        | RepositoryContentCounterCommand.AddReference (_, repositoryId, storagePoolId, manifestAddress, _)
        | RepositoryContentCounterCommand.RemoveReference (_, repositoryId, storagePoolId, manifestAddress) -> repositoryId, storagePoolId, manifestAddress

    /// Attempts to find the completed change for one operation: the latest change, or a removal still awaiting its
    /// caller's confirmation, so a retry replays even after another operation on the manifest.
    let private tryFindCompletedChange (counter: RepositoryContentCounterDto) operationId =
        counter.LastCompletedChange
        |> Option.filter (fun change -> change.OperationId = operationId)
        |> Option.orElseWith (fun () ->
            counter.PendingFirstFanOut
            |> Option.map (fun pending -> pending.Change)
            |> Option.filter (fun change -> change.OperationId = operationId))
        |> Option.orElse (
            counter.PendingRemovals
            |> List.tryFind (fun change -> change.OperationId = operationId)
        )

    /// Reports whether this operation would be a new removal that the full pending list cannot hold. Replays of an
    /// operation the counter already knows are never at capacity.
    let private removalAtCapacity (counter: RepositoryContentCounterDto) command =
        match command with
        | RepositoryContentCounterCommand.RemoveReference (operationId, _, _, _) ->
            counter.PendingRemovals.Length
            >= MaximumPendingRemovals
            && (tryFindCompletedChange counter operationId)
                .IsNone
        | RepositoryContentCounterCommand.AddReference _ -> false

    /// Returns whether the completed change matches the requested counter direction.
    let private changeMatchesCommand change command =
        match change.Operation, command with
        | RepositoryContentCounterChangeOperation.Added, RepositoryContentCounterCommand.AddReference _
        | RepositoryContentCounterChangeOperation.Removed, RepositoryContentCounterCommand.RemoveReference _ -> true
        | _ -> false

    /// Recreates only the zero-transition intent carried by an original completed result.
    let private intentsForCompletedChange repositoryId storagePoolId manifestAddress change =
        match change.Operation, change.PreviousCount, change.CurrentCount with
        | RepositoryContentCounterChangeOperation.Added, 0L, 1L ->
            [
                RepositoryContentCounterIntent.IncrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, change.Revision)
            ]
        | RepositoryContentCounterChangeOperation.Removed, 1L, 0L ->
            [
                RepositoryContentCounterIntent.DecrementManifestReferenceCount(repositoryId, storagePoolId, manifestAddress, change.Revision)
            ]
        | _ -> []

    /// Applies events changes to the RepositoryContentCounter actor state. A zero crossing records its storage meter
    /// change at `recordedAt`.
    let private applyEvents (recordedAt: NodaTime.Instant) (events: RepositoryContentCounterEvent list) (counter: RepositoryContentCounterDto) =
        events
        |> List.fold (fun current event -> RepositoryContentCounterDto.UpdateDto recordedAt event current) counter

    /// Coordinates ok decision logic for the RepositoryContentCounter actor. The counter's own clock, read as it
    /// decides, is the time any storage meter change it records here starts; the caller's metadata time never is.
    let private okDecision counter operationId events intents wasReplay message =
        Ok
            {
                Counter = applyEvents (getCurrentInstant ()) events counter
                OperationId = operationId
                Events = events
                Intents = intents
                WasIdempotentReplay = wasReplay
                Message = message
            }

    /// Coordinates grace error logic for the RepositoryContentCounter actor.
    let private graceError correlationId message = GraceError.Create message correlationId

    /// Tell a manifest holder to supply the ranges before retrying its count change.
    let private requiresFirstFanOut correlationId =
        (graceError correlationId "The manifest's first fan-out must complete before the count changes.").enhance(FirstFanOutRequired, true)

    /// Coordinates target mismatch logic for the RepositoryContentCounter actor.
    let private targetMismatch (counter: RepositoryContentCounterDto) repositoryId storagePoolId manifestAddress =
        (counter.RepositoryId <> RepositoryId.Empty
         && counter.RepositoryId <> repositoryId)
        || (not (String.IsNullOrWhiteSpace counter.StoragePoolId)
            && counter.StoragePoolId <> storagePoolId)
        || (not (String.IsNullOrWhiteSpace counter.ManifestAddress)
            && counter.ManifestAddress <> manifestAddress)

    /// Coordinates expected primary key mismatch logic for the RepositoryContentCounter actor.
    let private expectedPrimaryKeyMismatch expectedPrimaryKey repositoryId storagePoolId manifestAddress =
        match expectedPrimaryKey with
        | Some expectedPrimaryKey -> not (String.Equals(expectedPrimaryKey, primaryKey repositoryId storagePoolId manifestAddress, StringComparison.Ordinal))
        | None -> false

    /// Validates a counter command before either Redis replay or durable mutation.
    let private validateCommandTarget
        (expectedPrimaryKey: string option)
        (counter: RepositoryContentCounterDto)
        (command: RepositoryContentCounterCommand)
        (metadata: EventMetadata)
        =
        let operationId = operationId command
        let repositoryId, storagePoolId, manifestAddress = commandTarget command

        if String.IsNullOrWhiteSpace operationId then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command requires a non-empty operation id.")
        elif repositoryId = RepositoryId.Empty then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command requires a non-empty RepositoryId.")
        elif String.IsNullOrWhiteSpace storagePoolId then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command requires a non-empty StoragePoolId.")
        elif String.IsNullOrWhiteSpace manifestAddress then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command requires a non-empty ManifestAddress.")
        elif (match command with
              | RepositoryContentCounterCommand.AddReference (_, _, _, _, logicalSize) -> logicalSize < 0L
              | RepositoryContentCounterCommand.RemoveReference _ -> false) then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter AddReference requires a logical size of zero or more.")
        elif expectedPrimaryKeyMismatch expectedPrimaryKey repositoryId storagePoolId manifestAddress then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command target does not match the grain key.")
        elif targetMismatch counter repositoryId storagePoolId manifestAddress then
            Some(graceError metadata.CorrelationId "RepositoryContentCounter command target does not match the initialized counter.")
        else
            None

    let decideCommandForKey
        (expectedPrimaryKey: string option)
        (_events: seq<RepositoryContentCounterEvent>)
        (counter: RepositoryContentCounterDto)
        (command: RepositoryContentCounterCommand)
        (metadata: EventMetadata)
        : Result<RepositoryContentCounterDecision, GraceError>
        =
        let operationId = operationId command
        /// Coordinates repository id logic for the RepositoryContentCounter actor.
        let repositoryId, storagePoolId, manifestAddress = commandTarget command

        match validateCommandTarget expectedPrimaryKey counter command metadata with
        | Some error -> Error error
        | None ->
            match tryFindCompletedChange counter operationId with
            | Some change when not (changeMatchesCommand change command) ->
                Error(graceError metadata.CorrelationId "RepositoryContentCounter operation id was already used for a different command.")
            | Some change ->
                okDecision
                    counter
                    operationId
                    []
                    (intentsForCompletedChange repositoryId storagePoolId manifestAddress change)
                    true
                    "Repository content counter command replayed."
            | None ->
                match command with
                | _ when counter.PendingFirstFanOut.IsSome -> Error(requiresFirstFanOut metadata.CorrelationId)
                | RepositoryContentCounterCommand.AddReference(_, _, _, _, logicalSize) ->
                    let counterEvent =
                        {
                            Event = RepositoryContentCounterEventType.ReferenceAdded(operationId, repositoryId, storagePoolId, manifestAddress, logicalSize)
                            Metadata = metadata
                        }

                    let intents =
                        if counter.ReferenceCount = 0L then
                            [
                                RepositoryContentCounterIntent.IncrementManifestReferenceCount(
                                    repositoryId,
                                    storagePoolId,
                                    manifestAddress,
                                    counter.Revision + 1L
                                )
                            ]
                        else
                            []

                    okDecision counter operationId [ counterEvent ] intents false "Repository content reference added."
                | RepositoryContentCounterCommand.RemoveReference _ ->
                    if removalAtCapacity counter command then
                        Error(
                            (graceError
                                metadata.CorrelationId
                                $"RepositoryContentCounter already holds {counter.PendingRemovals.Length} unconfirmed removals; retry after they are confirmed.")
                                .enhance ("IsRetryable", "true")
                        )
                    elif counter.ReferenceCount = 0L then
                        Error(graceError metadata.CorrelationId "RepositoryContentCounter cannot remove a reference when the local count is already zero.")
                    else
                        let counterEvent = { Event = RepositoryContentCounterEventType.ReferenceRemoved operationId; Metadata = metadata }

                        let intents =
                            if counter.ReferenceCount = 1L then
                                [
                                    RepositoryContentCounterIntent.DecrementManifestReferenceCount(
                                        repositoryId,
                                        storagePoolId,
                                        manifestAddress,
                                        counter.Revision + 1L
                                    )
                                ]
                            else
                                []

                        okDecision counter operationId [ counterEvent ] intents false "Repository content reference removed."

    /// Validates a RepositoryContentCounter command and derives the events needed for a state transition.
    let decideCommand events counter command metadata = decideCommandForKey None events counter command metadata

    /// Retains one exact add until its caller confirms the dependent manifest workflow and receipt are durable.
    let decideTrackedAddForKey
        (expectedPrimaryKey: string option)
        (counter: RepositoryContentCounterDto)
        (command: RepositoryContentCounterCommand)
        (metadata: EventMetadata)
        =
        let operationId = operationId command

        match validateCommandTarget expectedPrimaryKey counter command metadata with
        | Some error -> Error error
        | None when counter.PendingFirstFanOut.IsSome -> Error(requiresFirstFanOut metadata.CorrelationId)
        | None ->
            match command with
            | RepositoryContentCounterCommand.RemoveReference _ ->
                Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked add requires an AddReference command.")
            | RepositoryContentCounterCommand.AddReference _ ->
                match counter.PendingTrackedAdd with
                | Some pending when
                    pending.OperationId = operationId
                    && pending.Operation = RepositoryContentCounterChangeOperation.Added
                    ->
                    okDecision
                        counter
                        operationId
                        []
                        (intentsForCompletedChange counter.RepositoryId counter.StoragePoolId counter.ManifestAddress pending)
                        true
                        "Repository content counter tracked add replayed."
                | Some _ -> Error(graceError metadata.CorrelationId "RepositoryContentCounter already has a different tracked add awaiting completion.")
                | None ->
                    match decideCommandForKey expectedPrimaryKey Seq.empty counter command metadata with
                    | Error error -> Error error
                    | Ok decision ->
                        match decision.Counter.LastCompletedChange with
                        | Some completed when
                            completed.OperationId = operationId
                            && completed.Operation = RepositoryContentCounterChangeOperation.Added
                            ->
                            // A tracked add is a Library holder. A newly applied add counts it in the same snapshot as
                            // the count; a replay applies no event and counts nothing. An unknown subtotal stays unknown.
                            let libraryHolderCount =
                                if decision.Events.IsEmpty then
                                    decision.Counter.LibraryHolderCount
                                else
                                    decision.Counter.LibraryHolderCount
                                    |> Option.map (fun holders -> holders + 1L)

                            let trackedCounter = { decision.Counter with PendingTrackedAdd = Some completed; LibraryHolderCount = libraryHolderCount }

                            Ok
                                { decision with
                                    Counter = trackedCounter
                                    Intents =
                                        intentsForCompletedChange
                                            trackedCounter.RepositoryId
                                            trackedCounter.StoragePoolId
                                            trackedCounter.ManifestAddress
                                            completed
                                    Message = "Repository content counter tracked add retained."
                                }
                        | _ -> Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked add completed without its exact change.")

    /// Completes one exact tracked add after its dependent workflow and Library receipt are durable.
    let completeTrackedAddForKey expectedPrimaryKey (counter: RepositoryContentCounterDto) operationId (metadata: EventMetadata) =
        if String.IsNullOrWhiteSpace operationId then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked add completion requires an operation id.")
        elif expectedPrimaryKeyMismatch expectedPrimaryKey counter.RepositoryId counter.StoragePoolId counter.ManifestAddress then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked add completion does not match the grain key.")
        else
            match counter.PendingTrackedAdd with
            | Some pending when pending.OperationId <> operationId ->
                Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked add completion does not match the pending operation.")
            | Some _ -> okDecision { counter with PendingTrackedAdd = None } operationId [] [] false "Repository content counter tracked add completed."
            | None -> okDecision counter operationId [] [] true "Repository content counter tracked add was already completed."

    /// Validates and decides one atomic logical count increase without normal accounting events or intents. A repair never
    /// lowers the count (#1159). The counter keeps no record of a Save that has counted its manifest and not yet written the
    /// DirectoryVersionManifest relationship, so a lower rebuilt count could release content that Save still needs.
    let decideRepairForKey
        (expectedPrimaryKey: string option)
        (counter: RepositoryContentCounterDto)
        (command: RepositoryContentCounterRepairCommand)
        (metadata: EventMetadata)
        =
        let expectedOperationId =
            repairOperationId command.RepositoryId command.StoragePoolId command.ManifestAddress command.ExpectedRevision command.RebuiltCount

        let completedReplay =
            counter.LastCompletedChange
            |> Option.filter (fun change ->
                change.OperationId = command.OperationId
                && change.CurrentCount = command.RebuiltCount
                && change.Revision = command.ExpectedRevision + 1L
                && counter.Count = command.RebuiltCount
                && counter.Revision = change.Revision)

        if counter.PendingFirstFanOut.IsSome then
            Error(requiresFirstFanOut metadata.CorrelationId)
        elif String.IsNullOrWhiteSpace command.OperationId then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair requires a non-empty operation id.")
        elif command.OperationId <> expectedOperationId then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair operation id is not deterministic for the requested transition.")
        elif command.RepositoryId = RepositoryId.Empty
             || String.IsNullOrWhiteSpace command.StoragePoolId
             || String.IsNullOrWhiteSpace command.ManifestAddress then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair requires an exact repository, StoragePool, and manifest target.")
        elif command.ExpectedRevision < 0L then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair expected revision must not be negative.")
        elif command.RebuiltCount <= 0L then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair rebuilt count must be positive.")
        elif expectedPrimaryKeyMismatch expectedPrimaryKey command.RepositoryId command.StoragePoolId command.ManifestAddress then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair target does not match the grain key.")
        elif counter.RepositoryId = RepositoryId.Empty
             || targetMismatch counter command.RepositoryId command.StoragePoolId command.ManifestAddress then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter repair target does not match the initialized counter.")
        else
            match completedReplay with
            | Some _ ->
                Ok
                    {
                        Counter = counter
                        OperationId = command.OperationId
                        Events = []
                        Intents = []
                        WasIdempotentReplay = true
                        Message = "Repository content logical count repair replayed."
                    }
            | None when counter.Revision <> command.ExpectedRevision ->
                Error(
                    graceError
                        metadata.CorrelationId
                        $"RepositoryContentCounter repair expected revision {command.ExpectedRevision}, but current revision is {counter.Revision}."
                )
            | None when counter.Count = command.RebuiltCount ->
                Error(graceError metadata.CorrelationId "RepositoryContentCounter logical count already matches the rebuilt count.")
            | None when command.RebuiltCount < counter.Count ->
                Error(
                    graceError
                        metadata.CorrelationId
                        $"RepositoryContentCounter repair must not lower the logical count from {counter.Count} to {command.RebuiltCount}, because a Save may have counted this manifest and not yet written its relationship."
                )
            | None ->
                // A repair from zero keeps the manifest again, so the meter adds the size the counter recorded.
                let repaired =
                    { counter with
                        Count = command.RebuiltCount
                        Revision = counter.Revision + 1L
                        LastCompletedChange =
                            Some
                                {
                                    OperationId = command.OperationId
                                    Operation = RepositoryContentCounterChangeOperation.Added
                                    PreviousCount = counter.Count
                                    CurrentCount = command.RebuiltCount
                                    Revision = counter.Revision + 1L
                                }
                    }
                    |> RepositoryContentCounterDto.WithMeterChangeForCrossing counter.Count command.RebuiltCount (counter.Revision + 1L) (getCurrentInstant ())

                Ok
                    {
                        Counter = repaired
                        OperationId = command.OperationId
                        Events = []
                        Intents = []
                        WasIdempotentReplay = false
                        Message = "Repository content logical count repaired."
                    }

    /// Persists at most one snapshot for an accepted repair-only logical count increase.
    let handlePositiveCountRepair (persistSnapshot: RepositoryContentCounterDto -> Task) expectedPrimaryKey counter command metadata =
        task {
            match decideRepairForKey expectedPrimaryKey counter command metadata with
            | Error error -> return Error error
            | Ok decision when decision.WasIdempotentReplay -> return Ok decision
            | Ok decision ->
                do! persistSnapshot decision.Counter
                return Ok decision
        }

    /// Persists one Library add together with the bounded identity needed to replay its workflow handoff.
    let handleTrackedAdd (persistSnapshot: RepositoryContentCounterDto -> Task) expectedPrimaryKey counter command metadata =
        task {
            match decideTrackedAddForKey expectedPrimaryKey counter command metadata with
            | Error error -> return Error error
            | Ok decision when decision.Counter = counter -> return Ok decision
            | Ok decision ->
                do! persistSnapshot decision.Counter
                return Ok decision
        }

    /// Clears one tracked add only after its caller has made the dependent workflow and receipt durable.
    let completeTrackedAdd (persistSnapshot: RepositoryContentCounterDto -> Task) expectedPrimaryKey counter operationId metadata =
        task {
            match completeTrackedAddForKey expectedPrimaryKey counter operationId metadata with
            | Error error -> return Error error
            | Ok decision when decision.WasIdempotentReplay -> return Ok decision
            | Ok decision ->
                do! persistSnapshot decision.Counter
                return Ok decision
        }

    /// Decides one removal confirmation. A pending removal is pruned by a completed event; an id that is unknown or
    /// already confirmed changes nothing and still succeeds, so a retried confirmation is always safe.
    let decideCompleteRelationshipChangeForKey expectedPrimaryKey (counter: RepositoryContentCounterDto) operationId (metadata: EventMetadata) =
        if String.IsNullOrWhiteSpace operationId then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter removal confirmation requires an operation id.")
        // A counter that was never initialized holds nothing to confirm, so only an initialized one can mismatch its key.
        elif counter.RepositoryId <> RepositoryId.Empty
             && expectedPrimaryKeyMismatch expectedPrimaryKey counter.RepositoryId counter.StoragePoolId counter.ManifestAddress then
            Error(graceError metadata.CorrelationId "RepositoryContentCounter removal confirmation does not match the grain key.")
        elif counter.PendingRemovals
             |> List.exists (fun pending -> pending.OperationId = operationId) then
            okDecision
                counter
                operationId
                [
                    { Event = RepositoryContentCounterEventType.ReferenceRemovalCompleted operationId; Metadata = metadata }
                ]
                []
                false
                "Repository content counter removal confirmed."
        else
            okDecision counter operationId [] [] true "Repository content counter removal was already confirmed or is unknown."

    /// Persists one removal confirmation only when it prunes a pending removal.
    let completeRelationshipChange (persistSnapshot: RepositoryContentCounterDto -> Task) expectedPrimaryKey counter operationId metadata =
        task {
            match decideCompleteRelationshipChangeForKey expectedPrimaryKey counter operationId metadata with
            | Error error -> return Error error
            | Ok decision when decision.Events.IsEmpty -> return Ok decision
            | Ok decision ->
                do! persistSnapshot decision.Counter
                return Ok decision
        }

    /// Reports a failed advisory recent-result write. A logger that is missing or throws falls back to the console, so
    /// the failure is always reported and never escapes as an unobserved task exception.
    let private reportAdvisoryCacheFailure (operationId: string) (failure: exn) =
        try
            match loggerFactory with
            | null -> logToConsole $"Advisory recent-result write for operation {operationId} failed; replay stays durable in the counter: {failure}"
            | factory ->
                factory
                    .CreateLogger("RepositoryContentCounter.Actor")
                    .LogWarning(
                        failure,
                        "{CurrentInstant}: Node: {HostName}; Advisory recent-result write for operation {OperationId} failed; replay stays durable in the counter.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        operationId
                    )
        with
        | loggingFailure ->
            try
                logToConsole
                    $"Advisory recent-result write for operation {operationId} failed ({failure.Message}), and logging that failure also failed: {loggingFailure.Message}"
            with
            | _ -> ()

    /// The most advisory recent-result writes this process keeps in flight. It is an internal resource budget, not a
    /// delivery promise: a write that finds no free slot is skipped, never queued, and nothing waits for a slot.
    [<Literal>]
    let internal MaximumAdvisoryCacheWritesInFlight = 64

    /// Owns this process's advisory recent-result writes: at most `MaximumAdvisoryCacheWritesInFlight` run at once,
    /// each is tracked until it finishes, and all of them can be cancelled and drained. Retained state is bounded: the
    /// in-flight writes, a count of skipped writes, and one flag that limits saturation warnings to one per episode.
    type internal AdvisoryCacheWrites() =
        let slots = new SemaphoreSlim(MaximumAdvisoryCacheWritesInFlight, MaximumAdvisoryCacheWritesInFlight)
        let inFlight = System.Collections.Concurrent.ConcurrentDictionary<int64, Task>()
        let mutable cancellation = new CancellationTokenSource()
        let mutable nextWrite = 0L
        let mutable skipped = 0L
        let mutable saturationReported = 0

        /// Reports the start of a saturation episode once; the episode ends when a write finishes.
        let reportSaturation () =
            if Interlocked.Exchange(&saturationReported, 1) = 0 then
                try
                    let message =
                        $"Advisory recent-result writes are at their limit of {MaximumAdvisoryCacheWritesInFlight} in flight; further writes are skipped until one finishes. Counter state stays durable."

                    match loggerFactory with
                    | null -> logToConsole message
                    | factory ->
                        factory
                            .CreateLogger("RepositoryContentCounter.Actor")
                            .LogWarning("{CurrentInstant}: Node: {HostName}; {Message}", getCurrentInstantExtended (), getMachineName, message)
                with
                | _ -> ()

        /// How many writes are running now.
        member _.InFlight = inFlight.Count

        /// How many writes were skipped because every slot was taken.
        member _.Skipped = Interlocked.Read(&skipped)

        /// Starts `write` away from the caller when a slot is free and returns immediately either way. The write gets
        /// this owner's cancellation token, and every failure goes to `report`, so its task always completes cleanly.
        member _.TryStart(write: CancellationToken -> Task, report: exn -> unit) =
            if slots.Wait 0 then
                let id = Interlocked.Increment(&nextWrite)
                let token = cancellation.Token
                let registered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let work =
                    Task.Run(
                        Func<Task> (fun () ->
                            task {
                                // Starts only once the write is registered, so it is never removed before it is added.
                                do! registered.Task

                                try
                                    try
                                        do! write token
                                    with
                                    | ex -> report ex
                                finally
                                    inFlight.TryRemove id |> ignore
                                    Volatile.Write(&saturationReported, 0)
                                    slots.Release() |> ignore
                            }
                            :> Task)
                    )

                inFlight[id] <- work
                registered.SetResult()
                true
            else
                Interlocked.Increment(&skipped) |> ignore
                reportSaturation ()
                false

        /// Cancels every write in flight; writes started afterward get a fresh token.
        member _.Cancel() =
            let previous = Interlocked.Exchange(&cancellation, new CancellationTokenSource())
            previous.Cancel()

        /// Waits up to `timeout` for every write in flight to finish, and reports whether they all did.
        member _.DrainAsync(timeout: TimeSpan) =
            task {
                let pending = inFlight.Values |> Seq.toArray

                try
                    do! Task.WhenAll(pending).WaitAsync(timeout)
                    return true
                with
                | :? TimeoutException -> return false
            }

    /// This process's advisory recent-result writes. A silo hosts counter grains for its whole life, so the process owns
    /// them; tests and the host can cancel and drain them through it.
    let internal advisoryCacheWrites = AdvisoryCacheWrites()

    /// Starts one advisory recent-result write away from the grain's turn, when the process has a free slot for it.
    /// Redis only accelerates replay, so neither a slow nor a failed write may hold back a durable answer. The adapter
    /// logs its own Redis failures and timeouts; anything else, thrown or faulted, is reported here.
    let private cacheRecentResultInBackground (recentResult: IRepositoryCounterRecentResult) repositoryId storagePoolId manifestAddress change =
        advisoryCacheWrites.TryStart(
            (fun cancellationToken ->
                task {
                    let! _ = recentResult.TrySetAsync(repositoryId, storagePoolId, manifestAddress, change, cancellationToken)
                    ()
                }
                :> Task),
            reportAdvisoryCacheFailure change.OperationId
        )
        |> ignore

    /// Applies or replays one removal from the counter's own durable state. Every applied removal stays in the pending
    /// list until its caller confirms the manifest edge is gone, so the durable answer always comes first: Redis is
    /// never read here, and its writes run in the background.
    let private handleDurableRemoval
        (recentResult: IRepositoryCounterRecentResult)
        (persistSnapshot: RepositoryContentCounterDto -> Task)
        expectedPrimaryKey
        (counter: RepositoryContentCounterDto)
        command
        (metadata: EventMetadata)
        =
        task {
            let repositoryId, storagePoolId, manifestAddress = commandTarget command
            let operationId = operationId command

            match decideCommandForKey expectedPrimaryKey Seq.empty counter command metadata with
            | Error error -> return Error error
            | Ok decision when decision.Events.IsEmpty -> return Ok decision
            | Ok decision ->
                // Best effort: the previous change is about to leave the counter's one-slot memory, and Redis is the
                // only replay an untracked add has once it does.
                match counter.LastCompletedChange with
                | Some previousChange when previousChange.OperationId <> operationId ->
                    cacheRecentResultInBackground recentResult repositoryId storagePoolId manifestAddress previousChange
                | Some _
                | None -> ()

                do! persistSnapshot decision.Counter

                match decision.Counter.LastCompletedChange with
                | Some completedChange -> cacheRecentResultInBackground recentResult repositoryId storagePoolId manifestAddress completedChange
                | None -> ()

                return Ok decision
        }

    /// Resolves replay and bounded persistence for one normal counter command. A removal answers from the counter's
    /// durable state alone. An untracked add still consults Redis, its only replay once its change leaves the
    /// one-slot memory; Redis failures never pause or fail either command.
    let handleWithRecentResult
        (recentResult: IRepositoryCounterRecentResult)
        (persistSnapshot: RepositoryContentCounterDto -> Task)
        expectedPrimaryKey
        counter
        command
        metadata
        cancellationToken
        =
        task {
            match validateCommandTarget expectedPrimaryKey counter command metadata with
            | Some error -> return Error error
            | None when
                (match command with
                 | RepositoryContentCounterCommand.RemoveReference _ -> true
                 | RepositoryContentCounterCommand.AddReference _ -> false)
                ->
                return! handleDurableRemoval recentResult persistSnapshot expectedPrimaryKey counter command metadata
            | None ->
                let repositoryId, storagePoolId, manifestAddress = commandTarget command
                let operationId = operationId command

                match! recentResult.TryGetAsync(repositoryId, storagePoolId, manifestAddress, operationId, cancellationToken) with
                | Some cachedChange when cachedChange.OperationId <> operationId ->
                    return
                        Error(graceError metadata.CorrelationId "RepositoryContentCounter recent result operation id does not match the requested operation.")
                | Some cachedChange when not (changeMatchesCommand cachedChange command) ->
                    return Error(graceError metadata.CorrelationId "RepositoryContentCounter operation id was already used for a different command.")
                | Some cachedChange ->
                    return
                        okDecision
                            counter
                            operationId
                            []
                            (intentsForCompletedChange repositoryId storagePoolId manifestAddress cachedChange)
                            true
                            "Repository content counter command replayed from recent result."
                | None ->
                    match decideCommandForKey expectedPrimaryKey Seq.empty counter command metadata with
                    | Error error -> return Error error
                    | Ok localDecision ->
                        // Best effort: the previous change leaves the counter's one-slot memory here, and Redis is the
                        // only replay an untracked add has once it does.
                        let! _ =
                            match counter.LastCompletedChange with
                            | Some previousChange when previousChange.OperationId <> operationId ->
                                recentResult.TrySetAsync(repositoryId, storagePoolId, manifestAddress, previousChange, cancellationToken)
                            | Some _
                            | None -> Task.FromResult true

                        if not localDecision.Events.IsEmpty then
                            do! persistSnapshot localDecision.Counter

                        match localDecision.Counter.LastCompletedChange with
                        | None -> return Error(graceError metadata.CorrelationId "RepositoryContentCounter completed without a bounded result.")
                        | Some completedChange ->
                            let! _ = recentResult.TrySetAsync(repositoryId, storagePoolId, manifestAddress, completedChange, cancellationToken)
                            return Ok localDecision
        }

    /// Applies or replays one removal the counter keeps until its caller confirms the manifest edge is gone. A new
    /// removal against a full pending list answers `AtCapacity` before any change; replays continue at capacity.
    let handleTrackedRemoval
        (recentResult: IRepositoryCounterRecentResult)
        (persistSnapshot: RepositoryContentCounterDto -> Task)
        expectedPrimaryKey
        (counter: RepositoryContentCounterDto)
        command
        (metadata: EventMetadata)
        cancellationToken
        =
        task {
            match command with
            | RepositoryContentCounterCommand.AddReference _ ->
                return Error(graceError metadata.CorrelationId "RepositoryContentCounter tracked removal requires a RemoveReference command.")
            | RepositoryContentCounterCommand.RemoveReference _ ->
                match validateCommandTarget expectedPrimaryKey counter command metadata with
                | Some error -> return Error error
                // A saved decrement may have to finish before the pending increment can start.
                // decideCommandForKey replays that removal but still refuses new count changes.
                | None when removalAtCapacity counter command -> return Ok(RepositoryContentCounterRemoval.AtCapacity counter.PendingRemovals.Length)
                | None ->
                    match! handleWithRecentResult recentResult persistSnapshot expectedPrimaryKey counter command metadata cancellationToken with
                    | Ok decision -> return Ok(RepositoryContentCounterRemoval.Removed decision)
                    | Error error -> return Error error
        }

    /// Removes the meter changes the repository's storage meter has applied; unknown revisions are already gone.
    let releaseMeterChanges (revisions: int64 list) (counter: RepositoryContentCounterDto) =
        counter
        |> RepositoryContentCounterDto.WithPendingMeterChanges(
            counter.PendingMeterChanges
            |> List.filter (fun change -> not (List.contains change.Revision revisions))
        )

    /// Reports whether a snapshot committed a meter change that the previous snapshot did not have.
    let hasNewMeterChange (previous: RepositoryContentCounterDto) (next: RepositoryContentCounterDto) =
        next.PendingMeterChanges
        |> List.exists (fun change -> not (List.contains change previous.PendingMeterChanges))

    /// Sends the storage meter a one-way hint after a commit. The save never awaits the meter and never fails because
    /// of it; a lost hint leaves the change pending, and the meter's partition query finds it.
    let notifyMeterSafely (log: ILogger) (notify: unit -> Task) =
        task {
            try
                do! notify ()
            with
            | ex ->
                log.LogWarning(
                    "{CurrentInstant}: Node: {HostName}; Storage meter hint was not sent; the change stays pending. Error: {Error}",
                    getCurrentInstantExtended (),
                    getMachineName,
                    ex.Message
                )
        }
        :> Task

    /// Writes one counter snapshot, then hints the storage meter when the snapshot committed a zero crossing.
    /// A failed or ambiguous write retires the activation, so the next command reloads the stored snapshot and its
    /// ETag instead of failing on a stale one. A hint failure never fails the commit.
    let commitSnapshot
        (log: ILogger)
        (write: RepositoryContentCounterDto -> Task)
        (retire: unit -> unit)
        (notify: RepositoryContentCounterDto -> Task)
        (previous: RepositoryContentCounterDto)
        (snapshot: RepositoryContentCounterDto)
        =
        task {
            try
                do! write snapshot
            with
            | ex ->
                retire ()
                raise ex

            if hasNewMeterChange previous snapshot then
                do! notifyMeterSafely log (fun () -> notify snapshot)
        }
        :> Task

    /// Implements the Orleans grain for repository content counter actor.
    type RepositoryContentCounterActor
        (
            [<PersistentState(StateName.RepositoryContentCounter, Grace.Shared.Constants.GraceActorStorage)>] state: IPersistentState<RepositoryContentCounterState>,
            recentResult: IRepositoryCounterRecentResult
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("RepositoryContentCounter.Actor")
        let mutable counter = RepositoryContentCounterDto.Default
        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()
            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            counter <-
                if state.RecordExists then
                    state.State.Counter
                else
                    RepositoryContentCounterDto.Default

            Task.CompletedTask

        /// Requests deactivation without exposing the inherited protected call to a closure.
        member private this.RetireActivation() = this.DeactivateOnIdle()

        /// Overwrites the bounded RepositoryContentCounter snapshot after one completed transition, then hints the
        /// repository's storage meter when the snapshot committed a zero crossing.
        member private this.ApplySnapshot(snapshot: RepositoryContentCounterDto) : Task =
            let grainFactory = this.GrainFactory
            let previous = counter

            commitSnapshot
                log
                (fun next ->
                    task {
                        let previousState = state.State
                        state.State <- RepositoryContentCounterState(next)

                        try
                            do! state.WriteStateAsync()
                        with
                        | ex ->
                            state.State <- previousState
                            raise ex

                        counter <- next
                    }
                    :> Task)
                (fun () -> this.RetireActivation())
                (fun next ->
                    grainFactory
                        .GetGrain<IRepositoryStorageMeterActor>(
                            storageMeterPrimaryKey next.RepositoryId
                        )
                        .NotifyPendingChange
                        next.StoragePoolId
                        next.ManifestAddress)
                previous
                snapshot

        /// A removal can commit before its caller starts the decrement. A newer workflow would supersede it.
        member private this.CanStartIncrement(metadata: EventMetadata) =
            let grainFactory = this.GrainFactory

            task {
                match
                    counter.PendingRemovals
                    |> List.tryFindBack (fun change -> change.PreviousCount = 1L && change.CurrentCount = 0L)
                with
                | None -> return true
                | Some removal ->
                    let workflow = grainFactory.GetGrain<IManifestContributionWorkflowActor>(this.GetPrimaryKeyString())
                    let! saved = workflow.Get metadata.CorrelationId

                    return
                        saved.CounterRevision > removal.Revision
                        || (saved.CounterRevision = removal.Revision
                            && saved.Direction = ManifestContributionDirection.Decrement
                            && saved.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed)
            }

        /// Start returns the decision from before range processing. Read the saved result before clearing the increment.
        member private this.FinishFirstFanOut(ranges: ManifestContributionWorkflowRange array, metadata: EventMetadata) : Task<GraceResult<unit>> =
            let grainFactory = this.GrainFactory

            task {
                let completed () = Ok(GraceReturnValue.Create () metadata.CorrelationId)

                let! ready =
                    if counter.PendingFirstFanOut.IsSome then
                        this.CanStartIncrement metadata
                    else
                        Task.FromResult true

                match counter.PendingFirstFanOut with
                | None -> return completed ()
                | Some _ when not ready ->
                    return Error(graceError metadata.CorrelationId "The previous manifest decrement must finish before the next increment.")
                | Some pending ->
                    let workflow = grainFactory.GetGrain<IManifestContributionWorkflowActor>(this.GetPrimaryKeyString())

                    match!
                        workflow.Start
                            pending.WorkflowOperationId
                            counter.RepositoryId
                            counter.StoragePoolId
                            counter.ManifestAddress
                            ManifestContributionDirection.Increment
                            ranges
                            pending.Change.Revision
                            metadata
                    with
                    | Error error -> return Error error
                    | Ok _ ->
                        let! saved = workflow.Get metadata.CorrelationId

                        if
                            saved.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                            && saved.CounterRevision = pending.Change.Revision
                            && saved.StartOperationId = Some pending.WorkflowOperationId
                            && saved.Direction = ManifestContributionDirection.Increment
                            && saved.RepositoryId = counter.RepositoryId
                            && saved.StoragePoolId = counter.StoragePoolId
                            && saved.ManifestAddress = counter.ManifestAddress
                            && saved.Ranges = ranges
                            && counter.PendingFirstFanOut = Some pending
                        then
                            do! this.ApplySnapshot { counter with PendingFirstFanOut = None }
                            return completed ()
                        else
                            return Error(graceError metadata.CorrelationId "The saved first fan-out has not completed at the expected revision.")
            }

        /// A helper can finish the first add and replace LastCompletedChange before the originator writes its link.
        /// The current increment still identifies that add even after Redis loses its result.
        member private this.IsCompletedFirstAdd(workflowId, metadata: EventMetadata) =
            let grainFactory = this.GrainFactory

            task {
                match counter.LastCompletedChange with
                | Some last when counter.Count > 0L && last.PreviousCount > 0L ->
                    let workflow = grainFactory.GetGrain<IManifestContributionWorkflowActor>(this.GetPrimaryKeyString())
                    let! saved = workflow.Get metadata.CorrelationId

                    return
                        saved.StartOperationId = Some workflowId
                        && saved.Direction = ManifestContributionDirection.Increment
                        && saved.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
                        && saved.CounterRevision > 0L
                        && saved.CounterRevision < counter.Revision
                | _ -> return false
            }

        interface IRepositoryContentCounterActor with
            /// Reuse the originating workflow identity even when a different holder supplies the manifest.
            member this.ResumeFirstFanOut ranges metadata = this.FinishFirstFanOut(ranges, metadata)

            /// Only a new zero-to-one add records work. A replay or further reference writes no recovery record.
            member this.AddDirectoryVersionReference command workflowOperationId ranges metadata =
                task {
                    let key = Some(this.GetPrimaryKeyString())

                    match validateCommandTarget key counter command metadata, command with
                    | Some error, _ -> return Error error
                    | _, RepositoryContentCounterCommand.RemoveReference _ ->
                        return Error(graceError metadata.CorrelationId "A DirectoryVersion contribution requires an add.")
                    | _ when String.IsNullOrWhiteSpace workflowOperationId || Array.isEmpty ranges ->
                        return Error(graceError metadata.CorrelationId "A DirectoryVersion contribution requires a workflow and blocks.")
                    | _ ->
                        let! replay =
                            match tryFindCompletedChange counter (operationId command) with
                            | Some change -> Task.FromResult(changeMatchesCommand change command)
                            | None -> this.IsCompletedFirstAdd(workflowOperationId, metadata)

                        match! this.FinishFirstFanOut(ranges, metadata) with
                        | Error error -> return Error error
                        | Ok _ when replay -> return Ok(GraceReturnValue.Create () metadata.CorrelationId)
                        | Ok _ ->
                            let persist (next: RepositoryContentCounterDto) =
                                match next.LastCompletedChange with
                                | Some change when change.PreviousCount = 0L && change.CurrentCount = 1L ->
                                    this.ApplySnapshot { next with PendingFirstFanOut = Some { Change = change; WorkflowOperationId = workflowOperationId } }
                                | _ -> this.ApplySnapshot next

                            match! handleWithRecentResult recentResult persist key counter command metadata CancellationToken.None with
                            | Error error -> return Error error
                            | Ok _ -> return! this.FinishFirstFanOut(ranges, metadata)
                }

            /// Reports whether this RepositoryContentCounter actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId

                (counter.RepositoryId <> RepositoryId.Empty
                 && not (String.IsNullOrWhiteSpace counter.StoragePoolId)
                 && not (String.IsNullOrWhiteSpace counter.ManifestAddress))
                |> returnTask

            /// Returns the current RepositoryContentCounter actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId
                counter |> returnTask

            /// Returns no lifetime events because the actor persists only its bounded current snapshot.
            member this.GetEvents correlationId =
                this.correlationId <- correlationId

                (Array.empty<RepositoryContentCounterEvent> :> IReadOnlyList<RepositoryContentCounterEvent>)
                |> returnTask

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, commandName command)

                    match!
                        handleWithRecentResult
                            recentResult
                            this.ApplySnapshot
                            (Some(this.GetPrimaryKeyString()))
                            counter
                            command
                            metadata
                            CancellationToken.None
                        with
                    | Ok decision ->
                        let returnValue =
                            (GraceReturnValue.Create decision metadata.CorrelationId)
                                .enhance(nameof RepositoryId, decision.Counter.RepositoryId)
                                .enhance(nameof StoragePoolId, decision.Counter.StoragePoolId)
                                .enhance(nameof ManifestAddress, decision.Counter.ManifestAddress)
                                .enhance(nameof ReferenceCount, decision.Counter.ReferenceCount)
                                .enhance (nameof RepositoryContentCounterLifecycleState, decision.Counter.LifecycleState)

                        return Ok returnValue
                    | Error error ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Rejected RepositoryContentCounter command {Command}. Error: {Error}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            metadata.CorrelationId,
                            commandName command,
                            error.Error
                        )

                        return Error error
                }

            /// Returns the meter changes this counter committed that the storage meter has not released yet.
            member this.GetPendingMeterChanges correlationId =
                this.correlationId <- correlationId
                counter.PendingMeterChanges |> returnTask

            /// Durably removes meter changes the storage meter has applied, before the meter forgets their ids.
            member this.ReleaseMeterChanges revisions correlationId =
                task {
                    this.correlationId <- correlationId
                    let released = releaseMeterChanges revisions counter

                    if released.PendingMeterChanges
                       <> counter.PendingMeterChanges then
                        do! this.ApplySnapshot released
                }
                :> Task

            /// Persists and replays one add until its dependent manifest workflow and receipt are durable.
            member this.AddTrackedReference operationId repositoryId storagePoolId manifestAddress logicalSize metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, "AddTrackedReference")

                    let command = RepositoryContentCounterCommand.AddReference(operationId, repositoryId, storagePoolId, manifestAddress, logicalSize)

                    let! ready =
                        if counter.Count = 0L then
                            this.CanStartIncrement metadata
                        else
                            Task.FromResult true

                    if not ready then
                        return Error(graceError metadata.CorrelationId "The previous manifest decrement must finish before the next increment.")
                    else
                        match! handleTrackedAdd this.ApplySnapshot (Some(this.GetPrimaryKeyString())) counter command metadata with
                        | Ok decision -> return Ok(GraceReturnValue.Create decision metadata.CorrelationId)
                        | Error error -> return Error error
                }

            /// Clears one tracked add after its dependent manifest workflow and receipt have completed.
            member this.CompleteTrackedReference operationId metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, "CompleteTrackedReference")

                    match! completeTrackedAdd this.ApplySnapshot (Some(this.GetPrimaryKeyString())) counter operationId metadata with
                    | Ok decision -> return Ok(GraceReturnValue.Create decision metadata.CorrelationId)
                    | Error error -> return Error error
                }

            /// Applies or replays one removal that stays pending until `CompleteRelationshipChange`, or reports that the
            /// pending list is full without changing anything.
            member this.RemoveTrackedReference operationId repositoryId storagePoolId manifestAddress metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, "RemoveTrackedReference")

                    let command = RepositoryContentCounterCommand.RemoveReference(operationId, repositoryId, storagePoolId, manifestAddress)

                    match!
                        handleTrackedRemoval recentResult this.ApplySnapshot (Some(this.GetPrimaryKeyString())) counter command metadata CancellationToken.None
                        with
                    | Ok removal -> return Ok(GraceReturnValue.Create removal metadata.CorrelationId)
                    | Error error -> return Error error
                }

            /// Drops one confirmed removal's pending entry; an unknown or already confirmed id succeeds unchanged.
            member this.CompleteRelationshipChange operationId metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, "CompleteRelationshipChange")

                    match! completeRelationshipChange this.ApplySnapshot (Some(this.GetPrimaryKeyString())) counter operationId metadata with
                    | Ok decision -> return Ok(GraceReturnValue.Create decision metadata.CorrelationId)
                    | Error error -> return Error error
                }

            /// Applies one repair-only logical count increase without normal contribution intents.
            member this.ReconcilePositiveCount command metadata =
                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Grace.Shared.Constants.CurrentCommandProperty, "ReconcilePositiveCount")

                    match! handlePositiveCountRepair this.ApplySnapshot (Some(this.GetPrimaryKeyString())) counter command metadata with
                    | Ok decision ->
                        let returnValue =
                            (GraceReturnValue.Create decision metadata.CorrelationId)
                                .enhance(nameof RepositoryId, decision.Counter.RepositoryId)
                                .enhance(nameof StoragePoolId, decision.Counter.StoragePoolId)
                                .enhance(nameof ManifestAddress, decision.Counter.ManifestAddress)
                                .enhance (nameof ReferenceCount, decision.Counter.ReferenceCount)

                        return Ok returnValue
                    | Error error -> return Error error
                }
