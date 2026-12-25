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
open Grace.Shared.Validation.Errors
open Grace.Types.Events
open Grace.Types.Common
open Grace.Types.WorkItem
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json.Serialization
open System.Threading.Tasks

/// Groups Orleans actor helpers for work item keys, proxies, state, or workflow transitions.
module WorkItem =

    /// Checks whether the request correlation id already appears in persisted events.
    let internal hasDuplicateCorrelationId (events: seq<WorkItemEvent>) (metadata: EventMetadata) =
        events
        |> Seq.exists (fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId)

    /// Finds the first persisted event recorded under a correlation ID, the evidence a description retry is classified against.
    let internal tryFindWorkItemEventByCorrelationId (events: seq<WorkItemEvent>) (correlationId: CorrelationId) =
        events
        |> Seq.tryFind (fun workItemEvent -> workItemEvent.Metadata.CorrelationId = correlationId)

    /// Finds the saved comment with this ID. Its place among the WorkItem's events is its position.
    let internal tryFindSavedComment (events: seq<WorkItemEvent>) (commentId: CommentId) =
        events
        |> Seq.tryPick (fun workItemEvent ->
            match workItemEvent.Event with
            | CommentAdded comment when comment.CommentId = commentId -> Some comment
            | _ -> None)

    /// Reports whether a comment names the Grace user who created it. A missing or blank ID proves nothing.
    let internal hasCommentCreator (comment: WorkItemComment) =
        comment.CreatorUserId
        |> Skippable.toOption
        |> Option.exists (fun userId -> not (String.IsNullOrWhiteSpace userId))

    /// Checks whether this request repeats a saved comment: same ID, content, correction, and provable creator. A
    /// CorrelationId that belongs to a different event is not a retry.
    let internal isCommentRetry (events: seq<WorkItemEvent>) (comment: WorkItemComment) (correlationId: CorrelationId) =
        hasCommentCreator comment
        && tryFindSavedComment events comment.CommentId = Some comment
        && (tryFindWorkItemEventByCorrelationId events correlationId
            |> Option.forall (fun workItemEvent -> workItemEvent.Event = CommentAdded comment))

    /// Finds the event a field command saves, or None for a command that UpdateFields can't carry.
    let internal tryGetFieldEvent (command: WorkItemCommand) =
        match command with
        | SetTitle title -> Some(TitleSet title)
        | SetStatus status -> Some(StatusSet status)
        | SetConstraints constraints -> Some(ConstraintsSet constraints)
        | SetNotes notes -> Some(NotesSet notes)
        | SetArchitecturalNotes notes -> Some(ArchitecturalNotesSet notes)
        | SetMigrationNotes notes -> Some(MigrationNotesSet notes)
        | _ -> None

    /// Checks whether the events saved under a CorrelationId are exactly this batch, in the same order. A batch that only
    /// overlaps the saved events belongs to a different request.
    let internal isSavedBatch (events: seq<WorkItemEvent>) (batch: WorkItemEventType list) (correlationId: CorrelationId) =
        let saved =
            events
            |> Seq.filter (fun workItemEvent -> workItemEvent.Metadata.CorrelationId = correlationId)
            |> Seq.map (fun workItemEvent -> workItemEvent.Event)
            |> Seq.toList

        not batch.IsEmpty && saved = batch

    /// Checks whether this request repeats a saved update. A batch with a command that doesn't change a field is never one.
    let internal isUpdateRetry (events: seq<WorkItemEvent>) (commands: WorkItemCommand list) (correlationId: CorrelationId) =
        let batch = commands |> List.choose tryGetFieldEvent

        batch.Length = commands.Length
        && isSavedBatch events batch correlationId

    /// Describes whether a command's WorkItem events became durable before the actor can update its projection or publish them.
    type internal WorkItemEventPersistenceOutcome =
        | Persisted
        | FailedRecovered of batchIsDurable: bool * writeError: exn
        | FailedUnrecoverable of writeError: exn * reloadError: exn

    /// Rebuilds the actor projection from the full durable WorkItem event stream after activation or uncertain persistence.
    let internal rebuildWorkItemState (events: seq<WorkItemEvent>) =
        events
        |> Seq.fold (fun currentState workItemEvent -> WorkItemState.UpdateState workItemEvent currentState) WorkItemState.Default

    /// Persists one command's events, which share its CorrelationId, in one write. It writes a copied event stream so failed
    /// writes cannot leave an activation-only WorkItem event for later commands to publish. After a failed write, only the
    /// exact batch in the reloaded stream counts as saved.
    let internal persistWorkItemEventsWithDurableRecovery (state: IPersistentState<List<WorkItemEvent>>) (workItemEvents: WorkItemEvent list) =
        task {
            let originalEvents = state.State
            let candidateEvents = List<WorkItemEvent>(originalEvents)
            candidateEvents.AddRange(workItemEvents)
            state.State <- candidateEvents

            try
                do! state.WriteStateAsync()
                return Persisted
            with
            | writeError ->
                try
                    do! state.ReadStateAsync()

                    let batch =
                        workItemEvents
                        |> List.map (fun workItemEvent -> workItemEvent.Event)

                    return FailedRecovered(isSavedBatch state.State batch workItemEvents.Head.Metadata.CorrelationId, writeError)
                with
                | reloadError ->
                    state.State <- originalEvents
                    return FailedUnrecoverable(writeError, reloadError)
        }

    /// Indicates that a WorkItem actor must deactivate rather than continue from state that could not be reloaded after a write failure.
    let internal workItemPersistenceRequiresDeactivation outcome =
        match outcome with
        | FailedUnrecoverable _ -> true
        | Persisted
        | FailedRecovered _ -> false

    /// Owns the WorkItem projection installed by an activation after ordinary persistence or a recovered uncertain write.
    type internal WorkItemProjection() =
        let mutable currentState = WorkItemState.Default

        /// Returns the projection currently installed for this actor activation.
        member _.Current = currentState

        /// Rebuilds the installed projection from the full durable stream after activation or recovered persistence.
        member _.Rebuild(events: seq<WorkItemEvent>) = currentState <- rebuildWorkItemState events

        /// Applies events in order after a confirmed ordinary persistence write.
        member _.ApplyPersisted(workItemEvents: WorkItemEvent list) =
            for workItemEvent in workItemEvents do
                currentState <-
                    currentState
                    |> WorkItemState.UpdateState workItemEvent

        /// Drives the actor's persistence transition and installs the reloaded durable projection before returning a recovered result.
        member this.PersistAndApply(state: IPersistentState<List<WorkItemEvent>>, workItemEvents: WorkItemEvent list) =
            task {
                match! persistWorkItemEventsWithDurableRecovery state workItemEvents with
                | Persisted as outcome ->
                    this.ApplyPersisted workItemEvents
                    return outcome
                | FailedRecovered _ as outcome ->
                    this.Rebuild state.State
                    return outcome
                | FailedUnrecoverable _ as outcome -> return outcome
            }

    /// Implements the Orleans grain for work item actor.
    type WorkItemActor([<PersistentState(StateName.WorkItem, Constants.GraceActorStorage)>] state: IPersistentState<List<WorkItemEvent>>) =
        inherit Grain()

        static let actorName = ActorName.WorkItem

        let log = loggerFactory.CreateLogger("WorkItem.Actor")

        let mutable currentCommand = String.Empty

        let workItemProjection = WorkItemProjection()

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            workItemProjection.Rebuild state.State

            Task.CompletedTask

        /// Builds the success result for an event that is already saved.
        member private this.CreateSuccess (eventType: WorkItemEventType) correlationId =
            (GraceReturnValue.Create "Work item command succeeded." correlationId)
                .enhance(nameof RepositoryId, workItemProjection.Current.WorkItem.RepositoryId)
                .enhance(nameof WorkItemId, workItemProjection.Current.WorkItem.WorkItemId)
                .enhance (nameof WorkItemEventType, getDiscriminatedUnionFullName eventType)

        /// Completes the success path only after this activation has a projection derived from the durable event stream.
        /// Each event is published separately, in saved order. The result names the last one.
        member private this.CompletePersistedEvents(workItemEvents: WorkItemEvent list) =
            task {
                for workItemEvent in workItemEvents do
                    do! publishGraceEvent (GraceEvent.WorkItemEvent workItemEvent) workItemEvent.Metadata

                let lastEvent = List.last workItemEvents
                return this.CreateSuccess lastEvent.Event lastEvent.Metadata.CorrelationId
            }

        /// Saves one command's events in a single write and applies them to this activation's in-memory state.
        member private this.ApplyEvents(workItemEvents: WorkItemEvent list) =
            task {
                let correlationId = workItemEvents.Head.Metadata.CorrelationId

                try
                    match! workItemProjection.PersistAndApply(state, workItemEvents) with
                    | Persisted ->
                        let! returnValue = this.CompletePersistedEvents workItemEvents
                        return Ok returnValue
                    | FailedRecovered (batchIsDurable, writeError) ->
                        if batchIsDurable then
                            let! returnValue = this.CompletePersistedEvents workItemEvents
                            return Ok returnValue
                        else
                            return raise writeError
                    | FailedUnrecoverable (writeError, reloadError) as outcome ->
                        if workItemPersistenceRequiresDeactivation outcome then
                            this.DeactivateActorOnIdle()

                        return raise (AggregateException("WorkItem event persistence failed and durable state could not be reloaded.", writeError, reloadError))
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Failed to apply event {eventType} for work item {workItemId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        String.Join(
                            ", ",
                            workItemEvents
                            |> List.map (fun workItemEvent -> getDiscriminatedUnionCaseName workItemEvent.Event)
                        ),
                        workItemProjection.Current.WorkItem.WorkItemId
                    )

                    let graceError =
                        (GraceError.CreateWithException ex (WorkItemError.getErrorMessage WorkItemError.FailedWhileApplyingEvent) correlationId)
                            .enhance (nameof WorkItemId, workItemProjection.Current.WorkItem.WorkItemId)

                    return Error graceError
            }

        interface IHasRepositoryId with
            /// Returns the repository id recorded in this WorkItem actor state.
            member this.GetRepositoryId correlationId =
                workItemProjection.Current.WorkItem.RepositoryId
                |> returnTask

        interface IWorkItemActor with
            /// Reports whether this WorkItem actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId

                not
                <| workItemProjection.Current.WorkItem.WorkItemId.Equals(WorkItemDto.Default.WorkItemId)
                |> returnTask

            /// Returns the current WorkItem actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId
                workItemProjection.Current.WorkItem |> returnTask

            /// Returns the actor-only description reference for server hydration without exposing storage facts publicly.
            member this.GetState correlationId =
                this.correlationId <- correlationId
                workItemProjection.Current |> returnTask

            /// Returns the persisted WorkItem event stream for replay or audit.
            member this.GetEvents correlationId =
                this.correlationId <- correlationId

                state.State :> IReadOnlyList<WorkItemEvent>
                |> returnTask

            /// Returns description replay evidence from this turn's projection and event stream so no append can land between them.
            member this.GetDescriptionReplayEvidence correlationId =
                this.correlationId <- correlationId

                (workItemProjection.Current, tryFindWorkItemEventByCorrelationId state.State correlationId)
                |> returnTask

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid (command: WorkItemCommand) (metadata: EventMetadata) =
                    task {
                        if hasDuplicateCorrelationId state.State metadata then
                            return Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.DuplicateCorrelationId) metadata.CorrelationId)
                        else
                            match command with
                            | Create _ ->
                                if workItemProjection.Current.WorkItem.WorkItemId
                                   <> WorkItemId.Empty then
                                    return Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.WorkItemAlreadyExists) metadata.CorrelationId)
                                else
                                    return Ok command
                            | _ ->
                                if workItemProjection.Current.WorkItem.WorkItemId = WorkItemId.Empty then
                                    return Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist) metadata.CorrelationId)
                                else
                                    match command with
                                    | AddComment comment when comment.CommentId = CommentId.Empty ->
                                        return Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.InvalidCommentId) metadata.CorrelationId)
                                    | AddComment comment when not (hasCommentCreator comment) ->
                                        return
                                            Error(
                                                GraceError.Create
                                                    (WorkItemError.getErrorMessage WorkItemError.CommentCreatorUserIdRequired)
                                                    metadata.CorrelationId
                                            )
                                    | AddComment comment when
                                        (tryFindSavedComment state.State comment.CommentId)
                                            .IsSome
                                        ->
                                        return
                                            Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.CommentIdAlreadyUsed) metadata.CorrelationId)
                                    | AddComment { CorrectsCommentId = Some correctedId } when
                                        (tryFindSavedComment state.State correctedId)
                                            .IsNone
                                        ->
                                        return
                                            Error(
                                                GraceError.Create
                                                    (WorkItemError.getErrorMessage WorkItemError.CorrectedCommentDoesNotExist)
                                                    metadata.CorrelationId
                                            )
                                    | UpdateFields commands when
                                        commands.IsEmpty
                                        || commands
                                           |> List.exists (fun command -> (tryGetFieldEvent command).IsNone)
                                        ->
                                        return Error(GraceError.Create "UpdateFields accepts only commands that change a field." metadata.CorrelationId)
                                    | _ -> return Ok command
                    }

                /// Runs WorkItem command decisions, applies emitted events, and persists the result.
                let processCommand (command: WorkItemCommand) (metadata: EventMetadata) =
                    task {
                        let workItemEventTypes =
                            [
                                match command with
                                | Create (workItemId, workItemNumber, ownerId, organizationId, repositoryId, title, description) ->
                                    Created(workItemId, workItemNumber, ownerId, organizationId, repositoryId, title, description)
                                | SetTitle title -> TitleSet title
                                | SetDescription description -> DescriptionSet description
                                | ClearDescription description -> DescriptionCleared description
                                | SetStatus status -> StatusSet status
                                | AddParticipant userId -> ParticipantAdded userId
                                | RemoveParticipant userId -> ParticipantRemoved userId
                                | AddTag tag -> TagAdded tag
                                | RemoveTag tag -> TagRemoved tag
                                | SetConstraints constraints -> ConstraintsSet constraints
                                | SetNotes notes -> NotesSet notes
                                | SetArchitecturalNotes notes -> ArchitecturalNotesSet notes
                                | SetMigrationNotes notes -> MigrationNotesSet notes
                                | AddExternalRef reference -> ExternalRefAdded reference
                                | RemoveExternalRef reference -> ExternalRefRemoved reference
                                | LinkBranch branchId -> BranchLinked branchId
                                | UnlinkBranch branchId -> BranchUnlinked branchId
                                | LinkReference referenceId -> ReferenceLinked referenceId
                                | UnlinkReference referenceId -> ReferenceUnlinked referenceId
                                | LinkArtifact artifactId -> ArtifactLinked artifactId
                                | UnlinkArtifact artifactId -> ArtifactUnlinked artifactId
                                | LinkPromotionSet promotionSetId -> PromotionSetLinked promotionSetId
                                | UnlinkPromotionSet promotionSetId -> PromotionSetUnlinked promotionSetId
                                | LinkReviewNotes reviewNotesId -> ReviewNotesLinked reviewNotesId
                                | UnlinkReviewNotes reviewNotesId -> ReviewNotesUnlinked reviewNotesId
                                | LinkReviewCheckpoint reviewCheckpointId -> ReviewCheckpointLinked reviewCheckpointId
                                | UnlinkReviewCheckpoint reviewCheckpointId -> ReviewCheckpointUnlinked reviewCheckpointId
                                | LinkValidationResult validationResultId -> ValidationResultLinked validationResultId
                                | UnlinkValidationResult validationResultId -> ValidationResultUnlinked validationResultId
                                | AddComment comment -> CommentAdded comment
                                | UpdateFields commands -> yield! commands |> List.choose tryGetFieldEvent
                            ]

                        return!
                            workItemEventTypes
                            |> List.map (fun workItemEventType -> { Event = workItemEventType; Metadata = metadata })
                            |> this.ApplyEvents
                    }

                task {
                    currentCommand <- getDiscriminatedUnionCaseName command
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Constants.CurrentCommandProperty, getDiscriminatedUnionCaseName command)

                    match command with
                    | AddComment comment when isCommentRetry state.State comment metadata.CorrelationId ->
                        // This is a retry. The saved comment keeps its ID, position, creator, and time.
                        return Ok(this.CreateSuccess (CommentAdded comment) metadata.CorrelationId)
                    | UpdateFields commands when isUpdateRetry state.State commands metadata.CorrelationId ->
                        // This is a retry. The saved update stands, and a later edit isn't undone.
                        return
                            Ok(
                                this.CreateSuccess
                                    (commands
                                     |> List.choose tryGetFieldEvent
                                     |> List.last)
                                    metadata.CorrelationId
                            )
                    | _ ->
                        match! isValid command metadata with
                        | Ok command -> return! processCommand command metadata
                        | Error error -> return Error error
                }
