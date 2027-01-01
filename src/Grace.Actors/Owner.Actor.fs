namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Organization
open Grace.Types.Owner
open Grace.Types.Reminder
open Grace.Types.Common
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Linq
open System.Threading.Tasks

/// Groups Orleans actor helpers for owner keys, proxies, state, or workflow transitions.
module Owner =

    /// Clear the affected names before saving so local lookups can only repopulate them from saved events.
    let internal saveOwnerEvent currentName eventType (clearOwnerId: string -> Task) (write: unit -> Task) : Task =
        let names =
            match eventType with
            | OwnerEventType.Created(_, name) -> [ name ]
            | OwnerEventType.NameSet name -> [ currentName; name ]
            | _ -> []

        if names.IsEmpty then
            write ()
        else
            clearNamesThenWrite
                nameLookupGate
                names
                ownerNameKey
                (fun name ->
                    memoryCache.RemoveOwnerNameEntry name
                    clearOwnerId name)
                write

    /// Implements the Orleans grain for owner actor.
    type OwnerActor([<PersistentState(StateName.Owner, Constants.GraceActorStorage)>] state: IPersistentState<List<OwnerEvent>>) =
        inherit Grain()

        static let actorName = ActorName.Owner

        let log = loggerFactory.CreateLogger("Owner.Actor")

        let mutable ownerDto = OwnerDto.Default

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Drops this process's cached deleted state for this owner, so the next delete or undelete check asks the actor
        /// instead of a cached answer from before this owner was deleted, undeleted or erased (#1162).
        member private this.ForgetCachedDeletedState() = memoryCache.RemoveDeletedOwnerIdEntry(this.GetPrimaryKey())

        /// Only the current name belongs to this Owner. Keep its history for retry if the name grain cannot be cleared.
        member private this.ReleaseNameThenErase correlationId =
            releaseNamesThenErase
                nameLookupGate
                (namesReleasedByPhysicalDeletion None ownerDto.OwnerName)
                ownerNameKey
                (fun name ->
                    memoryCache.RemoveOwnerNameEntry name
                    let actor = OwnerName.CreateActorProxy name correlationId
                    actor.ClearOwnerId correlationId)
                (fun () -> state.ClearStateAsync())

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            ownerDto <-
                state.State
                |> Seq.fold (fun ownerDto ownerEvent -> OwnerDto.UpdateDto ownerEvent ownerDto) OwnerDto.Default

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            Task.CompletedTask

        /// Applies one persisted Owner event to this activation's in-memory state.
        member private this.ApplyEvent(ownerEvent: OwnerEvent) =
            task {
                try
                    /// Append only after the name grains have been cleared, so a failed clear cannot leave an unsaved event.
                    let write () =
                        log.LogInformation(
                            "{CurrentInstant}: Owner.Actor writing state. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                            getCurrentInstantExtended (),
                            ownerEvent.Metadata.CorrelationId,
                            ownerDto.OwnerId
                        )

                        state.State.Add(ownerEvent)
                        state.WriteStateAsync()

                    /// Clear the grain for the spelling being released or claimed.
                    let clearOwnerId name =
                        let correlationId = ownerEvent.Metadata.CorrelationId
                        let actor = OwnerName.CreateActorProxy name correlationId
                        actor.ClearOwnerId correlationId

                    do! saveOwnerEvent ownerDto.OwnerName ownerEvent.Event clearOwnerId write

                    if Option.isSome (PhysicalDeletionGuard.ownerDeletionEvent ownerEvent) then
                        this.ForgetCachedDeletedState()

                    log.LogInformation(
                        "{CurrentInstant}: Owner.Actor state write completed. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                        getCurrentInstantExtended (),
                        ownerEvent.Metadata.CorrelationId,
                        ownerDto.OwnerId
                    )

                    // Update the Dto based on the current event.
                    ownerDto <- ownerDto |> OwnerDto.UpdateDto ownerEvent

                    // Publish the event to the rest of the world.
                    let graceEvent = Events.GraceEvent.OwnerEvent ownerEvent

                    log.LogInformation(
                        "{CurrentInstant}: Owner.Actor publishing GraceEvent. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                        getCurrentInstantExtended (),
                        ownerEvent.Metadata.CorrelationId,
                        ownerDto.OwnerId
                    )

                    do! publishGraceEvent graceEvent ownerEvent.Metadata

                    log.LogInformation(
                        "{CurrentInstant}: Owner.Actor published GraceEvent. CorrelationId: {CorrelationId}; OwnerId: {OwnerId}.",
                        getCurrentInstantExtended (),
                        ownerEvent.Metadata.CorrelationId,
                        ownerDto.OwnerId
                    )

                    let returnValue = GraceReturnValue.Create "Owner command succeeded." ownerEvent.Metadata.CorrelationId

                    returnValue
                        .enhance(nameof OwnerId, ownerDto.OwnerId)
                        .enhance(nameof OwnerName, ownerDto.OwnerName)
                        .enhance(nameof OwnerEventType, getDiscriminatedUnionFullName ownerEvent.Event)
                    |> ignore

                    return Ok returnValue
                with ex ->
                    let exceptionResponse = ExceptionResponse.Create ex
                    log.LogError(ex, "Exception in Owner.Actor: event: {event}", (serialize ownerEvent))
                    log.LogError("Exception details: {exception}", serialize exceptionResponse)
                    let graceError = GraceError.Create (getErrorMessage OwnerError.FailedWhileApplyingEvent) ownerEvent.Metadata.CorrelationId

                    graceError
                        .enhance("Exception details", exceptionResponse.``exception`` + exceptionResponse.innerException)
                        .enhance(nameof OwnerId, ownerDto.OwnerId)
                        .enhance(nameof OwnerName, ownerDto.OwnerName)
                        .enhance(nameof OwnerEventType, getDiscriminatedUnionFullName ownerEvent.Event)
                    |> ignore

                    return Error graceError
            }

        /// Sends a DeleteLogical command to each organization provided.
        member private this.LogicalDeleteOrganizations(organizations: OrganizationDto array, metadata: EventMetadata, deleteReason: DeleteReason) =
            // Loop through the orgs, sending a DeleteLogical command to each. If any of them fail, return the first error.
            task {
                let results = ConcurrentQueue<GraceResult<string>>()

                // Loop through each organization and send a DeleteLogical command to it.
                do!
                    Parallel.ForEachAsync(
                        organizations,
                        Constants.ParallelOptions,
                        (fun organization ct ->
                            ValueTask(
                                task {
                                    if organization.DeletedAt |> Option.isNone then
                                        let organizationActor = Organization.CreateActorProxy organization.OrganizationId metadata.CorrelationId

                                        let! result =
                                            organizationActor.Handle
                                                (Organization.DeleteLogical(
                                                    true,
                                                    $"Cascaded from deleting owner. ownerId: {ownerDto.OwnerId}; ownerName: {ownerDto.OwnerName}; deleteReason: {deleteReason}"
                                                ))
                                                metadata

                                        results.Enqueue(result)
                                }
                            ))
                    )

                // Check if any of the results were errors. If so, return the first one.
                let overallResult =
                    results
                    |> Seq.tryPick (fun result ->
                        match result with
                        | Ok _ -> None
                        | Error error -> Some(error))

                match overallResult with
                | None -> return Ok()
                | Some error -> return Error error
            }

        interface IGraceReminderWithGuidKey with
            /// Schedules a Grace reminder.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminder =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            ownerDto.OwnerId
                            Guid.Empty
                            Guid.Empty
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminder
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    this.correlationId <- reminder.CorrelationId

                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.PhysicalDeletion, ReminderState.OwnerPhysicalDeletion physicalDeletionReminderState ->
                        this.correlationId <- physicalDeletionReminderState.CorrelationId

                        let deletionIsCurrent =
                            PhysicalDeletionGuard.isCurrentDeletion
                                PhysicalDeletionGuard.ownerDeletionEvent
                                state.State
                                physicalDeletionReminderState.CorrelationId

                        if not deletionIsCurrent then
                            // The deletion that scheduled this reminder is no longer current: the owner was undeleted, or deleted again
                            // with its own reminder. Answer Ok so the reminder is not retried, and keep the state.
                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Ignored physical-deletion reminder for owner; its deletion is no longer current; OwnerId: {ownerId}; DeletedAt: {deletedAt}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                ownerDto.OwnerId,
                                ownerDto.DeletedAt
                            )

                            return Ok()
                        else
                            do! this.ReleaseNameThenErase physicalDeletionReminderState.CorrelationId
                            this.ForgetCachedDeletedState()

                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Deleted physical state for owner; OwnerId: {ownerId}; OwnerName: {ownerName}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                ownerDto.OwnerId,
                                ownerDto.OwnerName,
                                physicalDeletionReminderState.DeleteReason
                            )

                            // Deactivate the actor after the PhysicalDeletion reminder is processed.
                            this.DeactivateActorOnIdle()
                            return Ok()
                    | reminderType, state ->
                        return
                            Error(
                                GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                    this.correlationId
                            )
                }

        interface IOwnerActor with
            /// Reports whether this Owner actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId
                ownerDto.UpdatedAt.IsSome |> returnTask

            /// Reports whether this Owner actor state is marked logically deleted.
            member this.IsDeleted correlationId =
                this.correlationId <- correlationId
                ownerDto.DeletedAt.IsSome |> returnTask

            /// Returns the current Owner actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId
                ownerDto |> returnTask

            /// Coordinates organization exists logic for the Owner actor.
            member this.OrganizationExists organizationName correlationId =
                task {
                    this.correlationId <- correlationId
                    let actorProxy = OrganizationName.CreateActorProxy ownerDto.OwnerId organizationName correlationId

                    match! actorProxy.GetOrganizationId(correlationId) with
                    | Some organizationId -> return true
                    | None -> return false
                }

            /// Returns list organizations data from the Owner actor state or related storage.
            member this.ListOrganizations correlationId =
                task {
                    this.correlationId <- correlationId
                    let! organizationDtos = Services.getOrganizations ownerDto.OwnerId Int32.MaxValue false
                    let dict = organizationDtos.ToDictionary((fun org -> org.OrganizationId), (fun org -> org.OrganizationName))

                    return dict :> IReadOnlyDictionary<OrganizationId, OrganizationName>
                }

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid command (metadata: EventMetadata) =
                    task {
                        if state.State.Exists(fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId) then
                            return Error(GraceError.Create (getErrorMessage OwnerError.DuplicateCorrelationId) metadata.CorrelationId)
                        else
                            match command with
                            | OwnerCommand.Create(_, _) ->
                                match ownerDto.UpdatedAt with
                                | Some _ -> return Error(GraceError.Create (getErrorMessage OwnerError.OwnerIdAlreadyExists) metadata.CorrelationId)
                                | None -> return Ok command
                            | _ ->
                                match ownerDto.UpdatedAt with
                                | Some _ -> return Ok command
                                | None -> return Error(GraceError.Create (getErrorMessage OwnerError.OwnerIdDoesNotExist) metadata.CorrelationId)
                    }

                /// Runs Owner command decisions, applies emitted events, and persists the result.
                let processCommand (command: OwnerCommand) (metadata: EventMetadata) =
                    task {
                        try
                            let! eventResult =
                                task {
                                    match command with
                                    | OwnerCommand.Create(ownerId, ownerName) -> return Ok(OwnerEventType.Created(ownerId, ownerName))
                                    | OwnerCommand.SetName newName -> return Ok(OwnerEventType.NameSet newName)
                                    | OwnerCommand.SetType ownerType -> return Ok(OwnerEventType.TypeSet ownerType)
                                    | OwnerCommand.SetSearchVisibility searchVisibility -> return Ok(OwnerEventType.SearchVisibilitySet searchVisibility)
                                    | OwnerCommand.SetDescription description -> return Ok(OwnerEventType.DescriptionSet description)
                                    | OwnerCommand.DeleteLogical(force, deleteReason) ->
                                        // Get the list of organizations that aren't already deleted.
                                        let! organizations = getOrganizations ownerDto.OwnerId Int32.MaxValue false

                                        // If the owner contains active organizations, and the force flag is not set, return an error.
                                        if
                                            not <| force
                                            && organizations.Length > 0
                                            && organizations.Any(fun organization -> organization.DeletedAt |> Option.isNone)
                                        then
                                            let metadataObj =
                                                Dictionary<string, obj>(metadata.Properties.Select(fun kvp -> KeyValuePair<string, obj>(kvp.Key, kvp.Value)))

                                            return
                                                Error(
                                                    GraceError.CreateWithMetadata
                                                        null
                                                        (OwnerError.getErrorMessage OwnerContainsOrganizations)
                                                        metadata.CorrelationId
                                                        metadataObj
                                                )
                                        else
                                            // Delete the organizations.
                                            match! this.LogicalDeleteOrganizations(organizations, metadata, deleteReason) with
                                            | Ok _ ->
                                                let (physicalDeletionReminderState: PhysicalDeletionReminderState) =
                                                    { DeleteReason = deleteReason; CorrelationId = metadata.CorrelationId }

                                                do!
                                                    (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                                        ReminderTypes.PhysicalDeletion
                                                        DefaultPhysicalDeletionReminderDuration
                                                        (ReminderState.OwnerPhysicalDeletion physicalDeletionReminderState)
                                                        metadata.CorrelationId

                                                return Ok(LogicalDeleted(force, deleteReason))
                                            | Error error -> return Error error
                                    | OwnerCommand.DeletePhysical ->
                                        do! this.ReleaseNameThenErase metadata.CorrelationId
                                        this.ForgetCachedDeletedState()

                                        // Deactivate the actor after the PhysicalDeletion is processed.
                                        this.DeactivateActorOnIdle()
                                        return Ok(OwnerEventType.PhysicalDeleted)
                                    | OwnerCommand.Undelete -> return Ok(OwnerEventType.Undeleted)
                                }

                            match eventResult with
                            | Ok event ->
                                //logToConsole $"In Owner.Actor.Handle(): GraceEvent: {serialize event}; Metadata: {serialize metadata}"
                                return! this.ApplyEvent { Event = event; Metadata = metadata }
                            | Error error -> return Error error
                        with ex ->
                            let metadataObj = Dictionary<string, obj>(metadata.Properties.Select(fun kvp -> KeyValuePair<string, obj>(kvp.Key, kvp.Value)))
                            return Error(GraceError.CreateWithMetadata ex String.Empty metadata.CorrelationId metadataObj)
                    }

                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Constants.CurrentCommandProperty, getDiscriminatedUnionCaseName command)

                    match! isValid command metadata with
                    | Ok command -> return! processCommand command metadata
                    | Error error -> return Error error
                }
