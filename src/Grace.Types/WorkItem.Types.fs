namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.TextContent
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains work item helpers.
module WorkItem =
    /// Defines the status of a work item.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type WorkItemStatus =
        | Backlog
        | Active
        | Blocked
        | InReview
        | Done
        | Canceled

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<WorkItemStatus>()

        /// Every case name, in declaration order, so CLI option validation doesn't reflect over the union at startup.
        static member Names =
            [|
                nameof WorkItemStatus.Backlog
                nameof WorkItemStatus.Active
                nameof WorkItemStatus.Blocked
                nameof WorkItemStatus.InReview
                nameof WorkItemStatus.Done
                nameof WorkItemStatus.Canceled
            |]

    /// One immutable work-item comment. The event that saves it records its time, and its place in the WorkItem's events
    /// is its position. A correction is a later comment that names the comment it corrects.
    type WorkItemComment =
        {
            CommentId: CommentId
            TextContent: TextContent
            CorrectsCommentId: CommentId option
            /// The creator's authenticated `grace_user_id`, which decides who may retry the comment. The metadata's
            /// Principal can't, because it is a display name or `http`. Skippable so an event stored without it still
            /// loads, as Skip. Skip means the creator is unknown, so nobody may retry the comment.
            CreatorUserId: System.Text.Json.Serialization.Skippable<UserId>
        }

    /// Defines the commands for the WorkItem actor.
    [<KnownType("GetKnownTypes")>]
    type WorkItemCommand =
        | Create of
            workItemId: WorkItemId *
            workItemNumber: WorkItemNumber *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            title: string *
            description: Description option
        | SetTitle of title: string
        | SetDescription of description: Description
        | ClearDescription of description: Description
        | SetStatus of status: WorkItemStatus
        | AddParticipant of userId: UserId
        | RemoveParticipant of userId: UserId
        | AddTag of tag: string
        | RemoveTag of tag: string
        | SetConstraints of constraints: string
        | SetNotes of notes: string
        | SetArchitecturalNotes of notes: string
        | SetMigrationNotes of notes: string
        | AddExternalRef of reference: string
        | RemoveExternalRef of reference: string
        | LinkBranch of branchId: BranchId
        | UnlinkBranch of branchId: BranchId
        | LinkReference of referenceId: ReferenceId
        | UnlinkReference of referenceId: ReferenceId
        | LinkArtifact of artifactId: ArtifactId
        | UnlinkArtifact of artifactId: ArtifactId
        | LinkPromotionSet of promotionSetId: PromotionSetId
        | UnlinkPromotionSet of promotionSetId: PromotionSetId
        | LinkReviewNotes of reviewNotesId: ReviewNotesId
        | UnlinkReviewNotes of reviewNotesId: ReviewNotesId
        | LinkReviewCheckpoint of reviewCheckpointId: ReviewCheckpointId
        | UnlinkReviewCheckpoint of reviewCheckpointId: ReviewCheckpointId
        | LinkValidationResult of validationResultId: ValidationResultId
        | UnlinkValidationResult of validationResultId: ValidationResultId
        | AddComment of comment: WorkItemComment
        /// Changes several fields together: every change is saved or none is. It accepts only commands that set the
        /// title, status, constraints or one of the notes fields.
        | UpdateFields of commands: WorkItemCommand list

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<WorkItemCommand>()

    /// Defines the events for the WorkItem actor.
    [<KnownType("GetKnownTypes")>]
    type WorkItemEventType =
        | Created of
            workItemId: WorkItemId *
            workItemNumber: WorkItemNumber *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            title: string *
            description: Description option
        | TitleSet of title: string
        | DescriptionSet of description: Description
        | DescriptionCleared of description: Description
        | StatusSet of status: WorkItemStatus
        | ParticipantAdded of userId: UserId
        | ParticipantRemoved of userId: UserId
        | TagAdded of tag: string
        | TagRemoved of tag: string
        | ConstraintsSet of constraints: string
        | NotesSet of notes: string
        | ArchitecturalNotesSet of notes: string
        | MigrationNotesSet of notes: string
        | ExternalRefAdded of reference: string
        | ExternalRefRemoved of reference: string
        | BranchLinked of branchId: BranchId
        | BranchUnlinked of branchId: BranchId
        | ReferenceLinked of referenceId: ReferenceId
        | ReferenceUnlinked of referenceId: ReferenceId
        | ArtifactLinked of artifactId: ArtifactId
        | ArtifactUnlinked of artifactId: ArtifactId
        | PromotionSetLinked of promotionSetId: PromotionSetId
        | PromotionSetUnlinked of promotionSetId: PromotionSetId
        | ReviewNotesLinked of reviewNotesId: ReviewNotesId
        | ReviewNotesUnlinked of reviewNotesId: ReviewNotesId
        | ReviewCheckpointLinked of reviewCheckpointId: ReviewCheckpointId
        | ReviewCheckpointUnlinked of reviewCheckpointId: ReviewCheckpointId
        | ValidationResultLinked of validationResultId: ValidationResultId
        | ValidationResultUnlinked of validationResultId: ValidationResultId
        | CommentAdded of comment: WorkItemComment

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<WorkItemEventType>()

    /// Record that holds the event type and metadata for a WorkItem event.
    type WorkItemEvent =
        {
            /// The WorkItemEventType case that describes the event.
            Event: WorkItemEventType
            /// The EventMetadata for the event. EventMetadata includes the Timestamp, CorrelationId, Principal, and a Properties dictionary.
            Metadata: EventMetadata
        }

    /// The WorkItemDto is a data transfer object that represents a work item in the system.
    type WorkItemDto =
        {
            Class: string
            WorkItemId: WorkItemId
            WorkItemNumber: WorkItemNumber
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
            Title: string
            Description: string
            Status: WorkItemStatus
            Participants: UserId list
            Tags: string list
            Constraints: string
            Notes: string
            ArchitecturalNotes: string
            MigrationNotes: string
            ExternalRefs: string list
            BranchIds: BranchId list
            ReferenceIds: ReferenceId list
            ArtifactIds: ArtifactId list
            PromotionSetIds: PromotionSetId list
            ReviewNotesIds: ReviewNotesId list
            ReviewCheckpointIds: ReviewCheckpointId list
            ValidationResultIds: ValidationResultId list
            OnBehalfOf: UserId list
            CreatedBy: UserId
            CreatedAt: Instant
            UpdatedAt: Instant option
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof WorkItemDto
                WorkItemId = WorkItemId.Empty
                WorkItemNumber = 0L
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                Title = String.Empty
                Description = String.Empty
                Status = WorkItemStatus.Backlog
                Participants = []
                Tags = []
                Constraints = String.Empty
                Notes = String.Empty
                ArchitecturalNotes = String.Empty
                MigrationNotes = String.Empty
                ExternalRefs = []
                BranchIds = []
                ReferenceIds = []
                ArtifactIds = []
                PromotionSetIds = []
                ReviewNotesIds = []
                ReviewCheckpointIds = []
                ValidationResultIds = []
                OnBehalfOf = []
                CreatedBy = UserId String.Empty
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = None
            }

        /// Updates the WorkItemDto based on the WorkItemEvent.
        static member UpdateDto workItemEvent currentWorkItemDto =
            let newWorkItemDto =
                match workItemEvent.Event with
                | Created (workItemId, workItemNumber, ownerId, organizationId, repositoryId, title, _description) ->
                    { WorkItemDto.Default with
                        WorkItemId = workItemId
                        WorkItemNumber = workItemNumber
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        Title = title
                        Description = String.Empty
                        Status = WorkItemStatus.Backlog
                        CreatedBy = UserId workItemEvent.Metadata.Principal
                        CreatedAt = workItemEvent.Metadata.Timestamp
                    }
                | TitleSet title -> { currentWorkItemDto with Title = title }
                | DescriptionSet _description
                | DescriptionCleared _description -> { currentWorkItemDto with Description = String.Empty }
                | StatusSet status -> { currentWorkItemDto with Status = status }
                | ParticipantAdded userId ->
                    { currentWorkItemDto with
                        Participants =
                            currentWorkItemDto.Participants
                            |> List.append [ userId ]
                            |> List.distinct
                    }
                | ParticipantRemoved userId ->
                    { currentWorkItemDto with
                        Participants =
                            currentWorkItemDto.Participants
                            |> List.filter (fun existing -> existing <> userId)
                    }
                | TagAdded tag ->
                    // Replay keeps the first spelling until removal. A repeated add still moves the tag to the front.
                    let sameTag existing = String.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)

                    match currentWorkItemDto.Tags |> List.tryFind sameTag with
                    | Some original ->
                        { currentWorkItemDto with
                            Tags =
                                original
                                :: List.filter (sameTag >> not) currentWorkItemDto.Tags
                        }
                    | None -> { currentWorkItemDto with Tags = tag :: currentWorkItemDto.Tags }
                | TagRemoved tag ->
                    { currentWorkItemDto with
                        Tags =
                            currentWorkItemDto.Tags
                            |> List.filter (fun existing -> not (String.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)))
                    }
                | ConstraintsSet constraints -> { currentWorkItemDto with Constraints = constraints }
                | NotesSet notes -> { currentWorkItemDto with Notes = notes }
                | ArchitecturalNotesSet notes -> { currentWorkItemDto with ArchitecturalNotes = notes }
                | MigrationNotesSet notes -> { currentWorkItemDto with MigrationNotes = notes }
                | ExternalRefAdded reference ->
                    { currentWorkItemDto with
                        ExternalRefs =
                            currentWorkItemDto.ExternalRefs
                            |> List.append [ reference ]
                            |> List.distinct
                    }
                | ExternalRefRemoved reference ->
                    { currentWorkItemDto with
                        ExternalRefs =
                            currentWorkItemDto.ExternalRefs
                            |> List.filter (fun existing -> existing <> reference)
                    }
                | BranchLinked branchId ->
                    { currentWorkItemDto with
                        BranchIds =
                            currentWorkItemDto.BranchIds
                            |> List.append [ branchId ]
                            |> List.distinct
                    }
                | BranchUnlinked branchId ->
                    { currentWorkItemDto with
                        BranchIds =
                            currentWorkItemDto.BranchIds
                            |> List.filter (fun existing -> existing <> branchId)
                    }
                | ReferenceLinked referenceId ->
                    { currentWorkItemDto with
                        ReferenceIds =
                            currentWorkItemDto.ReferenceIds
                            |> List.append [ referenceId ]
                            |> List.distinct
                    }
                | ReferenceUnlinked referenceId ->
                    { currentWorkItemDto with
                        ReferenceIds =
                            currentWorkItemDto.ReferenceIds
                            |> List.filter (fun existing -> existing <> referenceId)
                    }
                | ArtifactLinked artifactId ->
                    { currentWorkItemDto with
                        ArtifactIds =
                            currentWorkItemDto.ArtifactIds
                            |> List.append [ artifactId ]
                            |> List.distinct
                    }
                | ArtifactUnlinked artifactId ->
                    { currentWorkItemDto with
                        ArtifactIds =
                            currentWorkItemDto.ArtifactIds
                            |> List.filter (fun existing -> existing <> artifactId)
                    }
                | PromotionSetLinked promotionSetId ->
                    { currentWorkItemDto with
                        PromotionSetIds =
                            currentWorkItemDto.PromotionSetIds
                            |> List.append [ promotionSetId ]
                            |> List.distinct
                    }
                | PromotionSetUnlinked promotionSetId ->
                    { currentWorkItemDto with
                        PromotionSetIds =
                            currentWorkItemDto.PromotionSetIds
                            |> List.filter (fun existing -> existing <> promotionSetId)
                    }
                | ReviewNotesLinked reviewNotesId ->
                    { currentWorkItemDto with
                        ReviewNotesIds =
                            currentWorkItemDto.ReviewNotesIds
                            |> List.append [ reviewNotesId ]
                            |> List.distinct
                    }
                | ReviewNotesUnlinked reviewNotesId ->
                    { currentWorkItemDto with
                        ReviewNotesIds =
                            currentWorkItemDto.ReviewNotesIds
                            |> List.filter (fun existing -> existing <> reviewNotesId)
                    }
                | ReviewCheckpointLinked reviewCheckpointId ->
                    { currentWorkItemDto with
                        ReviewCheckpointIds =
                            currentWorkItemDto.ReviewCheckpointIds
                            |> List.append [ reviewCheckpointId ]
                            |> List.distinct
                    }
                | ReviewCheckpointUnlinked reviewCheckpointId ->
                    { currentWorkItemDto with
                        ReviewCheckpointIds =
                            currentWorkItemDto.ReviewCheckpointIds
                            |> List.filter (fun existing -> existing <> reviewCheckpointId)
                    }
                | ValidationResultLinked validationResultId ->
                    { currentWorkItemDto with
                        ValidationResultIds =
                            currentWorkItemDto.ValidationResultIds
                            |> List.append [ validationResultId ]
                            |> List.distinct
                    }
                | ValidationResultUnlinked validationResultId ->
                    { currentWorkItemDto with
                        ValidationResultIds =
                            currentWorkItemDto.ValidationResultIds
                            |> List.filter (fun existing -> existing <> validationResultId)
                    }
                | CommentAdded _ -> currentWorkItemDto

            let onBehalfOf =
                newWorkItemDto.OnBehalfOf
                |> List.append [ UserId workItemEvent.Metadata.Principal ]
                |> List.distinct

            { newWorkItemDto with OnBehalfOf = onBehalfOf; UpdatedAt = Some workItemEvent.Metadata.Timestamp }

    /// Holds the actor-only description reference beside the public work-item projection that is hydrated by the server.
    type WorkItemState =
        {
            WorkItem: WorkItemDto
            Description: Description option
        }

        /// Provides the deterministic empty actor projection before the create event exists.
        static member Default = { WorkItem = WorkItemDto.Default; Description = None }

        /// Applies a durable event while keeping free text out of the actor projection.
        static member UpdateState workItemEvent currentState =
            let description =
                match workItemEvent.Event with
                | Created (_, _, _, _, _, _, description) -> description
                | DescriptionSet nextDescription -> Some nextDescription
                | DescriptionCleared nextDescription -> Some nextDescription
                | _ -> currentState.Description

            { WorkItem = WorkItemDto.UpdateDto workItemEvent currentState.WorkItem; Description = description }

    /// Represents work item links dto.
    type WorkItemLinksDto =
        {
            WorkItemId: WorkItemId
            WorkItemNumber: WorkItemNumber
            ReferenceIds: ReferenceId list
            PromotionSetIds: PromotionSetId list
            ArtifactIds: ArtifactId list
            AgentSummaryArtifactIds: ArtifactId list
            PromptArtifactIds: ArtifactId list
            ReviewNotesArtifactIds: ArtifactId list
            OtherArtifactIds: ArtifactId list
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                WorkItemId = WorkItemId.Empty
                WorkItemNumber = 0L
                ReferenceIds = []
                PromotionSetIds = []
                ArtifactIds = []
                AgentSummaryArtifactIds = []
                PromptArtifactIds = []
                ReviewNotesArtifactIds = []
                OtherArtifactIds = []
            }
