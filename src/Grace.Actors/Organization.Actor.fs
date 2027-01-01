namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.Events
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.Organization
open Grace.Types.Common
open Grace.Shared.Validation.Errors
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Linq
open System.Threading.Tasks

/// Groups Orleans actor helpers for organization keys, proxies, state, or workflow transitions.
module Organization =

    /// Implements the Orleans grain for organization actor.
    type OrganizationActor([<PersistentState(StateName.Organization, Constants.GraceActorStorage)>] state: IPersistentState<List<OrganizationEvent>>) =
        inherit Grain()

        static let actorName = ActorName.Organization

        let log = loggerFactory.CreateLogger("Organization.Actor")

        let mutable organizationDto = OrganizationDto.Default

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Drops this process's cached deleted state for this organization, so the next delete or undelete check asks the actor
        /// instead of a cached answer from before this organization was deleted, undeleted or erased (#1162).
        member private this.ForgetCachedDeletedState() = memoryCache.RemoveDeletedOrganizationIdEntry(this.GetPrimaryKey())

        /// Erases this organization's stored record, after dropping this process's cached names for it and clearing the
        /// OrganizationName actors that hold its ID, so neither can hand the erased ID back. Its created name (which the
        /// storage lookup matches) and its current name are both released, under their name gates, so no by-name lookup
        /// can publish the ID between the clears and the erase. If a clear fails, the record stays for a retry.
        member private this.ReleaseNamesThenErase correlationId =
            let ownerId = organizationDto.OwnerId
            let names = namesReleasedByPhysicalDeletion (createdOrganizationName state.State) organizationDto.OrganizationName

            releaseNamesThenErase
                nameLookupGate
                names
                (organizationNameKey ownerId)
                (fun organizationName ->
                    task {
                        memoryCache.RemoveOrganizationNameEntry ownerId organizationName
                        let organizationNameActor = OrganizationName.CreateActorProxy ownerId organizationName correlationId
                        do! organizationNameActor.ClearOrganizationId correlationId
                    })
                (fun () -> state.ClearStateAsync())

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            organizationDto <-
                state.State
                |> Seq.fold (fun organizationDto event -> OrganizationDto.UpdateDto event organizationDto) organizationDto

            Task.CompletedTask

        /// Applies one persisted Organization event to this activation's in-memory state.
        member private this.ApplyEvent(organizationEvent: OrganizationEvent) =
            task {
                try
                    /// Leave the event list untouched until both name caches have been cleared.
                    let write () =
                        state.State.Add(organizationEvent)
                        state.WriteStateAsync()

                    match organizationEvent.Event with
                    | OrganizationEventType.Created _
                    | OrganizationEventType.NameSet _ ->
                        let entries = staleOrganizationNameEntries organizationDto.OwnerId organizationDto.OrganizationName organizationEvent.Event
                        let correlationId = organizationEvent.Metadata.CorrelationId

                        do!
                            clearNamesThenWrite
                                nameLookupGate
                                entries
                                (fun (owner, name) -> organizationNameKey owner name)
                                (fun (owner, name) ->
                                    memoryCache.RemoveOrganizationNameEntry owner name
                                    let actor = OrganizationName.CreateActorProxy owner name correlationId
                                    actor.ClearOrganizationId correlationId)
                                write
                    | _ -> do! write ()

                    if Option.isSome (PhysicalDeletionGuard.organizationDeletionEvent organizationEvent) then
                        this.ForgetCachedDeletedState()
                        forgetStaleOrganizationNames memoryCache organizationDto.OwnerId organizationDto.OrganizationName organizationEvent.Event

                    // Update the Dto based on the current event.
                    organizationDto <- organizationDto |> OrganizationDto.UpdateDto organizationEvent

                    // Publish the event to the rest of the world.
                    let graceEvent = OrganizationEvent organizationEvent
                    do! publishGraceEvent graceEvent organizationEvent.Metadata

                    let returnValue =
                        (GraceReturnValue.Create "Organization command succeeded." organizationEvent.Metadata.CorrelationId)
                            .enhance(nameof OwnerId, organizationDto.OwnerId)
                            .enhance(nameof OrganizationId, organizationDto.OrganizationId)
                            .enhance(nameof OrganizationName, organizationDto.OrganizationName)
                            .enhance(nameof OrganizationEventType, getDiscriminatedUnionFullName organizationEvent.Event)

                    return Ok returnValue
                with ex ->
                    let exceptionResponse = ExceptionResponse.Create ex

                    let graceError =
                        GraceError.Create
                            (OrganizationError.getErrorMessage OrganizationError.FailedWhileApplyingEvent)
                            organizationEvent.Metadata.CorrelationId

                    graceError
                        .enhance("Exception details", exceptionResponse.``exception`` + exceptionResponse.innerException)
                        .enhance(nameof OrganizationId, organizationDto.OrganizationId)
                        .enhance(nameof OrganizationName, organizationDto.OrganizationName)
                        .enhance(nameof OrganizationEventType, getDiscriminatedUnionFullName organizationEvent.Event)
                    |> ignore

                    return Error graceError
            }

        /// Deletes all of the repositories provided, by sending a DeleteLogical command to each one.
        member private this.LogicalDeleteRepositories(repositories: RepositoryDto array, metadata: EventMetadata, deleteReason: DeleteReason) =
            task {
                let results = ConcurrentQueue<GraceResult<string>>()

                // Loop through each repository and send a DeleteLogical command to it.
                do!
                    Parallel.ForEachAsync(
                        repositories,
                        Constants.ParallelOptions,
                        (fun repository ct ->
                            ValueTask(
                                task {
                                    if repository.DeletedAt |> Option.isNone then
                                        let repositoryActor = Repository.CreateActorProxy repository.RepositoryId metadata.CorrelationId

                                        let! result =
                                            repositoryActor.Handle
                                                (RepositoryCommand.DeleteLogical(
                                                    true,
                                                    $"Cascaded from deleting organization. ownerId: {organizationDto.OwnerId}; organizationId: {organizationDto.OrganizationId}; organizationName: {organizationDto.OrganizationName}; deleteReason: {deleteReason}"
                                                ))
                                                metadata

                                        results.Enqueue(result)
                                }
                            ))
                    )

                // Check if any of the commands failed, and if so, return the first error.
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
                            organizationDto.OwnerId
                            organizationDto.OrganizationId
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
                    | ReminderTypes.PhysicalDeletion, ReminderState.OrganizationPhysicalDeletion physicalDeletionReminderState ->
                        this.correlationId <- physicalDeletionReminderState.CorrelationId

                        let deletionIsCurrent =
                            PhysicalDeletionGuard.isCurrentDeletion
                                PhysicalDeletionGuard.organizationDeletionEvent
                                state.State
                                physicalDeletionReminderState.CorrelationId

                        if not deletionIsCurrent then
                            // The deletion that scheduled this reminder is no longer current: the organization was undeleted, or deleted again
                            // with its own reminder. Answer Ok so the reminder is not retried, and keep the state.
                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Ignored physical-deletion reminder for organization; its deletion is no longer current; OrganizationId: {organizationId}; DeletedAt: {deletedAt}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                organizationDto.OrganizationId,
                                organizationDto.DeletedAt
                            )

                            return Ok()
                        else
                            do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId
                            this.ForgetCachedDeletedState()

                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Deleted physical state for organization; OrganizationId: {organizationId}; OrganizationName: {organizationName}; OwnerId: {ownerId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                organizationDto.OrganizationId,
                                organizationDto.OrganizationName,
                                organizationDto.OwnerId,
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

        interface IOrganizationActor with
            /// Reports whether this Organization actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId
                Task.FromResult(if organizationDto.UpdatedAt.IsSome then true else false)

            /// Reports whether this Organization actor state is marked logically deleted.
            member this.IsDeleted correlationId =
                this.correlationId <- correlationId
                Task.FromResult(if organizationDto.DeletedAt.IsSome then true else false)

            /// Returns the current Organization actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId
                Task.FromResult(organizationDto)

            /// Returns list repositories data from the Organization actor state or related storage.
            member this.ListRepositories correlationId =
                task {
                    this.correlationId <- correlationId
                    // Only send the plain framework exception across Orleans. The query logged the provider error.
                    try
                        let! repositoryDtos = Services.getRepositories organizationDto.OwnerId organizationDto.OrganizationId Int32.MaxValue false
                        let dict = repositoryDtos.ToDictionary((fun repo -> repo.RepositoryId), (fun repo -> repo.RepositoryName))

                        return dict :> IReadOnlyDictionary<RepositoryId, RepositoryName>
                    with :? QueryUnavailableException ->
                        return invalidOp QueryUnavailableMessage
                }
            //Task.FromResult(organizationDto.Repositories :> IReadOnlyDictionary<RepositoryId, RepositoryName>)

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle (command: OrganizationCommand) metadata =
                /// Whether the command names the owner it was authorized under, and this organization is recorded under
                /// a different owner (#1254). A command that names no owner is not checked.
                let recordedUnderAnotherOwner (metadata: EventMetadata) =
                    match metadata.Properties.TryGetValue(nameof OwnerId) with
                    | true, expectedOwnerId ->
                        match Guid.TryParse(expectedOwnerId) with
                        | true, ownerId -> ownerId <> organizationDto.OwnerId
                        | _ -> true
                    | _ -> false

                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid (command: OrganizationCommand) (metadata: EventMetadata) =
                    task {
                        if state.State.Exists(fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId) then
                            return Error(GraceError.Create (getErrorMessage OrganizationError.DuplicateCorrelationId) metadata.CorrelationId)
                        else
                            match command with
                            | OrganizationCommand.Create(organizationId, organizationName, ownerId) ->
                                match organizationDto.UpdatedAt with
                                | Some _ ->
                                    return Error(GraceError.Create (OrganizationError.getErrorMessage OrganizationIdAlreadyExists) metadata.CorrelationId)
                                | None -> return Ok command
                            | _ ->
                                // An organization recorded under another owner answers as if it does not exist.
                                match organizationDto.UpdatedAt with
                                | Some _ when not (recordedUnderAnotherOwner metadata) -> return Ok command
                                | _ -> return Error(GraceError.Create (OrganizationError.getErrorMessage OrganizationIdDoesNotExist) metadata.CorrelationId)
                    }

                /// Runs Organization command decisions, applies emitted events, and persists the result.
                let processCommand (command: OrganizationCommand) (metadata: EventMetadata) =
                    task {
                        try
                            let! eventResult =
                                task {
                                    match command with
                                    | OrganizationCommand.Create(organizationId, organizationName, ownerId) ->
                                        return Ok(OrganizationEventType.Created(organizationId, organizationName, ownerId))
                                    | OrganizationCommand.SetName(organizationName) -> return Ok(OrganizationEventType.NameSet(organizationName))
                                    | OrganizationCommand.SetType(organizationType) -> return Ok(OrganizationEventType.TypeSet(organizationType))
                                    | OrganizationCommand.SetSearchVisibility(searchVisibility) ->
                                        return Ok(OrganizationEventType.SearchVisibilitySet(searchVisibility))
                                    | OrganizationCommand.SetDescription(description) -> return Ok(OrganizationEventType.DescriptionSet(description))
                                    | OrganizationCommand.DeleteLogical(force, deleteReason) ->
                                        // Get the list of branches that aren't already deleted.
                                        let! repositories = getRepositories organizationDto.OwnerId organizationDto.OrganizationId Int32.MaxValue false

                                        // If the organization contains repositories, and any of them isn't already deleted, and the force flag is not set, return an error.
                                        if
                                            not <| force
                                            && repositories.Length > 0
                                            && repositories.Any(fun repository -> repository.DeletedAt |> Option.isNone)
                                        then
                                            let metadataObj =
                                                Dictionary<string, obj>(metadata.Properties.Select(fun kvp -> KeyValuePair<string, obj>(kvp.Key, kvp.Value)))

                                            return
                                                Error(
                                                    GraceError.CreateWithMetadata
                                                        null
                                                        (OrganizationError.getErrorMessage OrganizationContainsRepositories)
                                                        metadata.CorrelationId
                                                        metadataObj
                                                )
                                        else
                                            // Delete the repositories.
                                            match! this.LogicalDeleteRepositories(repositories, metadata, deleteReason) with
                                            | Ok _ ->
                                                let (physicalDeletionReminderState: PhysicalDeletionReminderState) =
                                                    { DeleteReason = deleteReason; CorrelationId = metadata.CorrelationId }

                                                do!
                                                    (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                                        ReminderTypes.PhysicalDeletion
                                                        DefaultPhysicalDeletionReminderDuration
                                                        (ReminderState.OrganizationPhysicalDeletion physicalDeletionReminderState)
                                                        metadata.CorrelationId

                                                return Ok(LogicalDeleted(force, deleteReason))
                                            | Error error -> return Error error
                                    | OrganizationCommand.DeletePhysical ->
                                        // Delete saved state for this actor.
                                        do! this.ReleaseNamesThenErase metadata.CorrelationId
                                        this.ForgetCachedDeletedState()

                                        // Deactivate the actor after the PhysicalDeletion is processed.
                                        this.DeactivateActorOnIdle()

                                        return Ok OrganizationEventType.PhysicalDeleted
                                    | OrganizationCommand.Undelete -> return Ok OrganizationEventType.Undeleted
                                }

                            match eventResult with
                            | Ok event -> return! this.ApplyEvent { Event = event; Metadata = metadata }
                            | Error error -> return Error error
                        with
                        | :? QueryUnavailableException -> return Error(GraceError.Create QueryUnavailableMessage metadata.CorrelationId)
                        | ex ->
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
