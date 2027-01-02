namespace Grace.Actors

open Orleans
open Orleans.Runtime
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Types.Reminder
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Runtime.ExceptionServices
open System.Threading.Tasks

/// Groups Orleans actor helpers for reminder keys, proxies, state, or workflow transitions.
module Reminder =

    /// Exact ActorName values that Remind can dispatch.
    let internal supportedActorNames =
        [
            ActorName.Owner
            ActorName.Organization
            ActorName.Repository
            ActorName.Branch
            ActorName.DirectoryVersion
            ActorName.Reference
            ActorName.UploadSession
            ActorName.Artifact
            ActorName.Diff
        ]

    /// Applies Create or GetOrAdd selection and strictly awaits the selected Reminder state write.
    let private persistReminderWith overwrite recordExists (writeState: unit -> Task) (reminderState: ReminderWrapper) (requestedReminder: ReminderDto) =
        task {
            let reminder =
                if
                    overwrite
                    || (not recordExists && reminderState.Reminder.ReminderId = ReminderId.Empty)
                then
                    requestedReminder
                else
                    reminderState.Reminder

            reminderState.Reminder <- reminder

            if overwrite || not recordExists then
                do! writeState ()

            return reminder
        }

    /// Persists a replacement reminder and returns the exact state submitted to storage.
    let internal persistCreateWith (writeState: unit -> Task) (reminderState: ReminderWrapper) (reminder: ReminderDto) =
        persistReminderWith true false writeState reminderState reminder

    /// Persists a missing or pending reminder while preserving the first durable or unknown-outcome state.
    let internal persistGetOrAddWith recordExists (writeState: unit -> Task) (reminderState: ReminderWrapper) (requestedReminder: ReminderDto) =
        persistReminderWith false recordExists writeState reminderState requestedReminder

    /// The GraceError property a Reference's answer carries the new due time in, when its Save or Checkpoint expiry is
    /// held because its Repository was deleted (#1219).
    [<Literal>]
    let HeldUntilProperty = "HeldUntil"

    /// The error a held expiry answers, carrying the time its reminder is due again.
    let internal heldExpiryError (heldUntil: Instant) correlationId =
        (GraceError.Create "The Reference is kept because its Repository was deleted; its expiry is due later." correlationId)
            .enhance(HeldUntilProperty, NodaTime.Text.InstantPattern.ExtendedIso.Format heldUntil)
            .enhance("IsRetryable", "true")

    /// Reads the time a held expiry's answer says its reminder is due again.
    let private heldUntil (result: Result<unit, GraceError>) =
        match result with
        | Error error ->
            match error.Properties.TryGetValue HeldUntilProperty with
            | true, value -> Some(NodaTime.Text.InstantPattern.ExtendedIso.Parse(string value).GetValueOrThrow())
            | _ -> None
        | Ok _ -> None

    /// Reports whether a physical-deletion reminder should be saved with a later due time and kept. A DirectoryVersion or
    /// Branch asks for that with its typed retryable error, and waits `CounterCapacityRetryDelay`; a Branch does so while
    /// its References still need its delete (#1405). A Reference asks by naming the time its expiry is held until.
    let internal defersPhysicalDeletion (reminder: ReminderDto) (result: Result<unit, GraceError>) =
        match result with
        | Error _ when
            reminder.ActorName = ActorName.Reference
            && reminder.ReminderType = ReminderTypes.PhysicalDeletion
            ->
            (heldUntil result).IsSome
        | Error error when
            (reminder.ActorName = ActorName.DirectoryVersion
             || reminder.ActorName = ActorName.Branch)
            && reminder.ReminderType = ReminderTypes.PhysicalDeletion
            ->
            match error.Properties.TryGetValue "IsRetryable" with
            | true, value -> String.Equals(string value, "true", StringComparison.OrdinalIgnoreCase)
            | _ -> false
        | Ok _
        | Error _ -> false

    /// The GraceError property a DirectoryVersion's reclaim answer carries its next position in, which the deferral saves.
    [<Literal>]
    let ReclaimPositionProperty = "ReclaimPosition"

    /// The reminder a deferred physical deletion saves: due at the time a held expiry named, or else
    /// `CounterCapacityRetryDelay` from now and, when the DirectoryVersion's answer carries the position its reclaim
    /// continues from, holding that position. One write saves both, so a reclaim's progress costs no write of its own.
    let deferredReminder (reminder: ReminderDto) (result: Result<unit, GraceError>) =
        let state =
            match reminder.State, result with
            | ReminderState.DirectoryVersionPhysicalDeletion deletion, Error error ->
                match error.Properties.TryGetValue ReclaimPositionProperty with
                | true, value ->
                    match Int32.TryParse(string value, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
                    | true, position -> ReminderState.DirectoryVersionPhysicalDeletion { deletion with ReclaimPosition = position }
                    | _ -> reminder.State
                | _ -> reminder.State
            | state, _ -> state

        let reminderTime =
            heldUntil result
            |> Option.defaultWith (fun () -> getFutureInstant Grace.Types.RepositoryContentCounter.CounterCapacityRetryDelay)

        { reminder with ReminderTime = reminderTime; State = state }

    /// Orleans implementation of the ReminderActor.
    type ReminderActor([<PersistentState(StateName.Reminder, Constants.GraceActorStorage)>] reminderState: IPersistentState<ReminderWrapper>) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("Reminder.Actor")

        /// True after a deferral or expiry write of unknown outcome, until a reload succeeds. Storage
        /// may have committed that write without its reply, so this activation's ETag may be stale.
        let mutable persistedStateIsUncertain = false

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Reloads the persisted reminder and its ETag when a write's outcome is unknown, so no delivery, write or
        /// clear runs on stale metadata. A failed reload is logged, keeps the state uncertain, and propagates, so the
        /// caller reports failure and writes and clears nothing; the stored reminder stays as it is and the next delivery
        /// tries the reload again.
        member private this.EnsurePersistedStateIsCurrentAsync() =
            task {
                if persistedStateIsUncertain then
                    let! reloadFailure =
                        task {
                            try
                                do! reminderState.ReadStateAsync()
                                return None
                            with ex ->
                                return Some(ExceptionDispatchInfo.Capture ex)
                        }

                    match reloadFailure with
                    | None -> persistedStateIsUncertain <- false
                    | Some reloadFailure ->
                        let reminder = reminderState.State.Reminder

                        log.LogWarning(
                            reloadFailure.SourceException,
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Could not reload reminder {ReminderId} after its write's outcome was lost. It answers no delivery and writes and clears nothing until a reload succeeds. Actor {ActorName}||{ActorId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            this.correlationId,
                            reminder.ReminderId,
                            reminder.ActorName,
                            reminder.ActorId
                        )

                        reloadFailure.Throw()
            }

        /// Persists one ReminderActor operation, logging and propagating the original storage failure.
        member private _.PersistStrictly(persist: unit -> Task<ReminderDto>, requestedReminder: ReminderDto, correlationId: CorrelationId) =
            task {
                try
                    let! reminder = persist ()

                    log.LogTrace(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Persisted reminder {ReminderId}. Actor {ActorName}||{ActorId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        reminder.CorrelationId,
                        reminder.ReminderId,
                        reminder.ActorName,
                        reminder.ActorId
                    )

                    return reminder
                with ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Error persisting reminder {ReminderId}. Actor {ActorName}||{ActorId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        requestedReminder.ReminderId,
                        requestedReminder.ActorName,
                        requestedReminder.ActorId
                    )

                    ExceptionDispatchInfo.Capture(ex).Throw()
                    return Unchecked.defaultof<ReminderDto>
            }

        /// Moves this reminder's own due time forward (see `deferredReminder`) and saves it, so the same reminder
        /// retries later without staying at the head of the reminder service's due queue. A failed save restores the
        /// previous time and propagates; the reminder then stays stored, due at whichever time storage kept. Because a
        /// failed save may still have committed, this activation then reloads the persisted reminder and its ETag before
        /// any later write or clear.
        member private this.DeferAsync(reminder: ReminderDto, result: Result<unit, GraceError>, correlationId: CorrelationId) =
            task {
                let deferred = deferredReminder reminder result

                let! _ =
                    this.PersistStrictly(
                        (fun () ->
                            task {
                                do! this.EnsurePersistedStateIsCurrentAsync()
                                reminderState.State.Reminder <- deferred

                                let! writeFailure =
                                    task {
                                        try
                                            do! reminderState.WriteStateAsync()
                                            return None
                                        with ex ->
                                            return Some(ExceptionDispatchInfo.Capture ex)
                                    }

                                match writeFailure with
                                | None -> ()
                                | Some writeFailure ->
                                    persistedStateIsUncertain <- true
                                    reminderState.State.Reminder <- reminder

                                    // A failed reload is logged there and leaves the state uncertain; the write's own
                                    // failure is what this deferral reports.
                                    let! _ =
                                        task {
                                            try
                                                do! this.EnsurePersistedStateIsCurrentAsync()
                                                return true
                                            with _ ->
                                                return false
                                        }

                                    writeFailure.Throw()

                                return deferred
                            }),
                        deferred,
                        correlationId
                    )

                return ()
            }

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage reminderState.RecordExists)

            Task.CompletedTask

        interface IReminderActor with
            /// Builds the stable Orleans grain key used to address a Reminder actor.
            member this.Create (reminder: ReminderDto) (correlationId: CorrelationId) =
                task {
                    let! _ =
                        this.PersistStrictly(
                            (fun () ->
                                task {
                                    do! this.EnsurePersistedStateIsCurrentAsync()
                                    // Expiry retries overwrite the same id. A lost reply leaves its ETag stale.
                                    persistedStateIsUncertain <-
                                        reminder.ActorName = ActorName.UploadSession
                                        || reminder.ActorName = ActorName.Reference

                                    let! saved = persistCreateWith (fun () -> reminderState.WriteStateAsync()) reminderState.State reminder
                                    persistedStateIsUncertain <- false
                                    return saved
                                }),
                            reminder,
                            correlationId
                        )

                    return ()
                }
                :> Task

            /// Returns existing durable state or persists the caller's requested reminder when absent.
            member this.GetOrAdd (reminder: ReminderDto) (correlationId: CorrelationId) =
                this.PersistStrictly(
                    (fun () ->
                        task {
                            do! this.EnsurePersistedStateIsCurrentAsync()

                            // A rejected first write leaves the requested expiry in memory. Undelete must see
                            // the saved Reminder, including when storage committed but lost its reply.
                            let write () =
                                task {
                                    persistedStateIsUncertain <- reminder.ActorName = ActorName.Reference
                                    do! reminderState.WriteStateAsync()
                                    persistedStateIsUncertain <- false
                                }
                                :> Task

                            return! persistGetOrAddWith reminderState.RecordExists write reminderState.State reminder
                        }),
                    reminder,
                    correlationId
                )

            /// Reports a failed clear to the caller. A rejected clear leaves the Reminder stored.
            /// If storage lost the reply, the caller cannot tell whether the clear committed.
            member this.Delete(correlationId: CorrelationId) =
                task {
                    let reminderDto = reminderState.State.Reminder
                    this.correlationId <- correlationId
                    do! this.EnsurePersistedStateIsCurrentAsync()

                    try
                        do! reminderState.ClearStateAsync()

                        if not reminderState.RecordExists then
                            log.LogInformation(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Deleted reminder {ReminderId}. Actor {ActorName}||{ActorId}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                reminderDto.ReminderId,
                                reminderDto.ActorName,
                                reminderDto.ActorId
                            )
                        else
                            invalidOp $"Storage still reports Reminder {reminderDto.ReminderId} after deletion."

                        return ()
                    with ex ->
                        log.LogError(
                            "{CurrentInstant}:  Node: {HostName}; CorrelationId: {CorrelationId}; Error deleting reminder {ReminderId}. Actor {ActorName}||{ActorId}. {ExceptionDetails}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            reminderDto.ReminderId,
                            reminderDto.ActorName,
                            reminderDto.ActorId,
                            ExceptionResponse.Create ex
                        )

                        ExceptionDispatchInfo.Capture(ex).Throw()
                }
                :> Task

            /// Deletes this reminder only while its stored state is still exactly `delivered`; the comparison and the
            /// delete run in this one turn, so a replacement saved under the same id after delivery began is kept. A
            /// delete that storage does not confirm is logged and propagates, so it never reports a deletion; the
            /// reminder may still be stored, or storage may have cleared it without a reply.
            member this.DeleteIfUnchanged (delivered: ReminderDto) (correlationId: CorrelationId) : Task<bool> =
                task {
                    this.correlationId <- correlationId
                    do! this.EnsurePersistedStateIsCurrentAsync()

                    if reminderState.RecordExists && reminderState.State.Reminder = delivered then
                        let! clearFailure =
                            task {
                                try
                                    do! reminderState.ClearStateAsync()
                                    return None
                                with ex ->
                                    return Some(ExceptionDispatchInfo.Capture ex)
                            }

                        match clearFailure with
                        | None ->
                            log.LogInformation(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Deleted reminder {ReminderId} after its delivery. Actor {ActorName}||{ActorId}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                delivered.ReminderId,
                                delivered.ActorName,
                                delivered.ActorId
                            )

                            return true
                        | Some clearFailure ->
                            log.LogError(
                                clearFailure.SourceException,
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Could not confirm the delete of reminder {ReminderId} after its delivery. It may still be stored, or storage may have cleared it without a reply. Actor {ActorName}||{ActorId}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                correlationId,
                                delivered.ReminderId,
                                delivered.ActorName,
                                delivered.ActorId
                            )

                            clearFailure.Throw()
                            return false
                    else
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Kept reminder {ReminderId}: it changed after its delivery began. Actor {ActorName}||{ActorId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            delivered.ReminderId,
                            delivered.ActorName,
                            delivered.ActorId
                        )

                        return false
                }

            /// Reports whether this Reminder actor has persisted state.
            member this.Exists(correlationId: CorrelationId) : Task<bool> =
                this.correlationId <- correlationId

                if reminderState.State.Reminder.ReminderTime = Instant.MinValue then
                    false |> returnTask
                else
                    true |> returnTask

            /// Returns the current Reminder actor state snapshot.
            member this.Get(correlationId: CorrelationId) =
                task {
                    this.correlationId <- correlationId
                    do! this.EnsurePersistedStateIsCurrentAsync()
                    return reminderState.State.Reminder
                }

            /// Coordinates remind logic for the Reminder actor.
            member this.Remind(correlationId: CorrelationId) : Task<Result<unit, GraceError>> =
                task {
                    let reminderDto = reminderState.State.Reminder

                    try
                        this.correlationId <- correlationId

                        // While a lost deferral outcome is unresolved, the reminder answers no delivery: a failed reload
                        // returns the error below, so the reminder service neither deletes it nor takes it as done.
                        do! this.EnsurePersistedStateIsCurrentAsync()

                        // Parse the Guid from the ActorId. Example: "referenceactor/da3926330c394275813d95e390a5c374"
                        let actorId =
                            if
                                reminderDto.ActorName = ActorName.Diff
                                || not (List.contains reminderDto.ActorName supportedActorNames)
                            then
                                // Diff has its own key format. An unsupported name has no known ActorId format.
                                Guid.Empty
                            else
                                Guid.ParseExact(reminderDto.ActorId.Split("/")[1], "N")

                        match reminderDto.ActorName with
                        | ActorName.Owner ->
                            let ownerActorProxy = Owner.CreateActorProxy actorId correlationId
                            return! ownerActorProxy.ReceiveReminderAsync reminderDto
                        | ActorName.Organization ->
                            let organizationActorProxy = Organization.CreateActorProxy actorId correlationId
                            return! organizationActorProxy.ReceiveReminderAsync reminderDto
                        | ActorName.Repository ->
                            let repositoryActorProxy = Repository.CreateActorProxy reminderDto.RepositoryId correlationId
                            return! repositoryActorProxy.ReceiveReminderAsync reminderDto
                        | ActorName.Branch ->
                            let branchActorProxy = Branch.CreateActorProxy actorId reminderDto.RepositoryId correlationId
                            let! result = branchActorProxy.ReceiveReminderAsync reminderDto

                            // A Branch whose References still need its delete defers this reminder the same way, so
                            // other due reminders go first and the next attempt waits the usual delay (#1405).
                            if defersPhysicalDeletion reminderDto result then
                                do! this.DeferAsync(reminderDto, result, correlationId)

                            return result
                        | ActorName.DirectoryVersion ->
                            let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy actorId reminderDto.RepositoryId correlationId

                            let! result = directoryVersionActorProxy.ReceiveReminderAsync reminderDto

                            // A physical deletion that must wait defers this same reminder from its own turn, after the
                            // DirectoryVersion has answered. The error still goes back, so the reminder service keeps
                            // the reminder; it is due again only once the saved time passes.
                            if defersPhysicalDeletion reminderDto result then
                                do! this.DeferAsync(reminderDto, result, correlationId)

                            return result
                        | ActorName.Reference ->
                            let referenceActorProxy = Reference.CreateActorProxy actorId reminderDto.RepositoryId correlationId
                            let! result = referenceActorProxy.ReceiveReminderAsync reminderDto

                            // An expiry held because its Repository was deleted keeps this reminder and its ID, due later
                            // (#1219). The write follows the Reference's answer, so neither grain waits on the other.
                            if defersPhysicalDeletion reminderDto result then
                                do! this.DeferAsync(reminderDto, result, correlationId)

                            return result
                        | ActorName.UploadSession ->
                            let uploadSessionActorProxy = UploadSession.CreateActorProxyForPrimaryKey actorId reminderDto.RepositoryId correlationId
                            return! uploadSessionActorProxy.ReceiveReminderAsync reminderDto
                        | ActorName.Artifact ->
                            let artifactActorProxy = Artifact.CreateActorProxy actorId reminderDto.RepositoryId correlationId
                            return! artifactActorProxy.ReceiveReminderAsync reminderDto
                        | ActorName.Diff ->
                            // Example reminderDto.ActorId: "diffactor/15b50c9573064ecb9850a0a5dc7419cf1e7b6f83471542f8ba0b9b0262356f08"
                            // Legacy persisted reminders used "diffactor/15b50c95-7306-4ecb-9850-a0a5dc7419cf*1e7b6f83-4715-42f8-ba0b-9b0262356f08".
                            let directoryVersionKey = reminderDto.ActorId.Split("/")[1]
                            Diff.ParsePrimaryKey directoryVersionKey |> ignore

                            let diffActorProxy = Diff.CreateActorProxyForPrimaryKey directoryVersionKey correlationId

                            return! diffActorProxy.ReceiveReminderAsync reminderDto
                        | _ ->
                            // ReminderService logs the error and keeps the Reminder for a later pass.
                            return
                                Error(
                                    GraceError.Create
                                        $"Cannot deliver Reminder {reminderDto.ReminderId} to unsupported ActorName '{reminderDto.ActorName}'."
                                        correlationId
                                )
                    with ex ->
                        log.LogError(
                            "{CurrentInstant}:  Node: {HostName}; CorrelationId: {CorrelationId}; Error reminding actor {ActorName}||{ActorId}. {ExceptionDetails}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            reminderDto.ActorName,
                            reminderDto.ActorId,
                            ExceptionResponse.Create ex
                        )

                        return
                            Error(
                                (GraceError.Create "Failed to execute reminder." correlationId)
                                    .enhance("reminder", (serialize reminderDto))
                                    .enhance("exception", $"{ExceptionResponse.Create ex}")
                            )
                }
