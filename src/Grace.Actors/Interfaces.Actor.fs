namespace Grace.Actors

open Grace.Actors.Types
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.ContentBlockMetadata
open Grace.Types.Diff
open Grace.Types.DirectoryVersion
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.RepositoryContentCounter
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Organization
open Grace.Types.Owner
open Grace.Types.PersonalAccessToken
open Grace.Types.PromotionSet
open Grace.Types.Review
open Grace.Types.Queue
open Grace.Types.Validation
open Grace.Types.Visibility
open Grace.Types.Artifact
open Grace.Types.UploadSession
open Grace.Types.Webhooks
open Grace.Types.WorkItem
open Grace.Types.Common
open Grace.Types.Library
open Grace.Shared.Utilities
open NodaTime
open Orleans
open System
open System.Collections.Generic
open System.Threading.Tasks
open System.Reflection.Metadata
open Orleans.Concurrency
open Orleans.Runtime

/// Groups Orleans actor helpers for interfaces keys, proxies, state, or workflow transitions.
module Interfaces =

    /// Wraps action records exchanged by actor queries or projections.
    type PersistAction =
        | Save
        | DoNotSave

    /// Wraps export error records exchanged by actor queries or projections.
    type ExportError =
        | EventListIsEmpty
        | Exception of ExceptionResponse

    /// Defines the contract for import error.
    type ImportError =
        | EventListIsEmpty
        | Exception of ExceptionResponse

    /// Wraps revert error records exchanged by actor queries or projections.
    type RevertError =
        | EmptyEventList
        | OutOfRange
        | Exception of ExceptionResponse

    /// This is an experimental interface to explore how to back up and rehydrate actor instances.
    [<Interface>]
    type IExportable<'T> =
        /// Coordinates export logic for the Interfaces actor.
        abstract member Export: unit -> Task<Result<List<'T>, ExportError>>
        /// Coordinates import logic for the Interfaces actor.
        abstract member Import: IReadOnlyList<'T> -> Task<Result<int, ImportError>>

    /// This is an experimental interface to explore how to implement important management functions for actors that we'll need in production.
    [<Interface>]
    type IRevertable<'T> =
        /// Coordinates event count logic for the Interfaces actor.
        abstract member EventCount: unit -> Task<int>
        /// Coordinates revert to instant logic for the Interfaces actor.
        abstract member RevertToInstant: Instant -> PersistAction -> Task<Result<'T, RevertError>>
        /// Coordinates revert back logic for the Interfaces actor.
        abstract member RevertBack: int -> PersistAction -> Task<Result<'T, RevertError>>

    /// Defines the operations that an actor must implement to handle Grace reminders.
    [<Interface>]
    type IGraceReminderWithGuidKey =
        inherit IGrainWithGuidKey
        /// Receives a reminder and processes it asynchronously.
        abstract member ReceiveReminderAsync: reminder: ReminderDto -> Task<Result<unit, GraceError>>
        /// Schedules a reminder to be sent to the actor after a specified delay.
        abstract member ScheduleReminderAsync: reminderType: ReminderTypes -> delay: Duration -> state: ReminderState -> correlationId: CorrelationId -> Task

    /// Defines the operations that an actor must implement to handle Grace reminders.
    [<Interface>]
    type IGraceReminderWithStringKey =
        inherit IGrainWithStringKey
        /// Receives a reminder and processes it asynchronously.
        abstract member ReceiveReminderAsync: reminder: ReminderDto -> Task<Result<unit, GraceError>>
        /// Schedules a reminder to be sent to the actor after a specified delay.
        abstract member ScheduleReminderAsync: reminderType: ReminderTypes -> delay: Duration -> state: ReminderState -> correlationId: CorrelationId -> Task

    /// Defines the operations for the Branch actor.
    [<Interface>]
    type IBranchActor =
        inherit IGraceReminderWithGuidKey

        /// Validates that a branch with this BranchId exists.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Retrieves the current state of the branch.
        abstract member Get: correlationId: CorrelationId -> Task<BranchDto>

        /// Checks the recorded IDs and deletion state without reading References.
        abstract member IsLiveInScope: ownerId: OwnerId -> organizationId: OrganizationId -> repositoryId: RepositoryId -> branchId: BranchId -> Task<bool>

        /// Confirms the live default without rebuilding any Reference projections.
        abstract member IsPublicDefault:
            ownerId: OwnerId -> organizationId: OrganizationId -> repositoryId: RepositoryId -> branchName: BranchName -> Task<bool>

        /// Retrieves the list of events handled by this branch.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<BranchEvent>>

        /// Retrieves the most recent commit from this branch.
        abstract member GetLatestCommit: correlationId: CorrelationId -> Task<ReferenceDto>

        /// Retrieves the most recent promotion from this branch.
        abstract member GetLatestPromotion: correlationId: CorrelationId -> Task<ReferenceDto>

        /// Compare and commit a prepared terminal in one ordinary receiving Branch turn.
        abstract member PublishPromotionSet:
            setId: PromotionSetId * attempt: Guid * expected: ReferenceId * root: DirectoryVersionId * terminal: ReferenceDto * correlationId: CorrelationId ->
                Task<bool>

        /// Reveals a Promotion on this Branch in one Branch turn. Revealing a private PromotionSet's applied terminal
        /// publishes it, so that Reveal first reserves the terminal in the Branch's publication record (Decision 34R2A).
        abstract member RevealPromotion:
            referenceId: ReferenceId * operationId: string * reason: string * metadata: EventMetadata -> Task<GraceResult<ReferenceDto>>

        /// Retrieves the parent branch when this branch records one, without resolving the root-parent sentinel as an actor.
        abstract member GetParentBranch: correlationId: CorrelationId -> Task<BranchDto option>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: BranchCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Checks the destination and changed paths in the same Branch turn as Reference creation.
        abstract member HandleWithDirectoryPermissions:
            command: BranchCommand ->
            eventMetadata: EventMetadata ->
            permissions: (RepositoryId * BranchId * string array * string array) option ->
                Task<GraceResult<string>>

        /// Returns true if this branch has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

        /// Marks the branch as needing to recompute its latest references.
        abstract member MarkForRecompute: correlationId: CorrelationId -> Task

    /// Defines the operations for the BranchName actor.
    [<Interface>]
    type IBranchNameActor =
        inherit IGrainWithStringKey

        /// Returns the BranchId for the given BranchName.
        abstract member GetBranchId: correlationId: CorrelationId -> Task<BranchId option>

        /// Sets the BranchId that matches the BranchName.
        abstract member SetBranchId: branchId: BranchId -> correlationId: CorrelationId -> Task

        /// Drops only the mapping owned by the Branch being physically erased.
        abstract member ClearBranchId: branchId: BranchId -> correlationId: CorrelationId -> Task

    /// Defines the operations for the Diff actor.
    [<Interface>]
    type IDiffActor =
        inherit IGraceReminderWithStringKey

        /// Populate only for the Repository owning both inputs. None means the pair is unavailable in this Repository.
        abstract member Compute: repositoryId: RepositoryId -> correlationId: CorrelationId -> Task<Result<string, GraceError> option>

        /// Return the same refusal or failure as Compute, or the Repository's Diff.
        abstract member GetDiff: repositoryId: RepositoryId -> correlationId: CorrelationId -> Task<Result<DiffDto, GraceError> option>

    /// Defines the operations for the DirectoryAppearance actor.
    [<Interface>]
    type IDirectoryAppearanceActor =
        inherit IGrainWithGuidKey

        /// Adds an appearance to the directory appearance list.
        abstract member Add: appearance: Appearance -> correlationId: CorrelationId -> Task

        /// Removes an appearance from the directory appearance list.
        abstract member Remove: appearance: Appearance -> correlationId: CorrelationId -> Task

        /// Checks if the directory appearance list contains the given appearance.
        abstract member Contains: appearance: Appearance -> correlationId: CorrelationId -> Task<bool>

        /// Returns the sorted set of appearances for this directory.
        abstract member Appearances: correlationId: CorrelationId -> Task<SortedSet<Appearance>>

    ///Defines the operations for the DirectoryVersion actor.
    [<Interface>]
    type IDirectoryVersionActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if the actor instance already exists.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the DirectoryVersion instance for this directory.
        abstract member Get: correlationId: CorrelationId -> Task<DirectoryVersionDto>

        /// Returns true while this DirectoryVersion exists in the Repository and its physical deletion hasn't set its
        /// DeletedAt. Get answers the same question, but copies every file and manifest to do it.
        abstract member AcceptsOutgoingEdges: repositoryId: RepositoryId -> correlationId: CorrelationId -> Task<bool>

        /// Returns the group id and number of keys saved, or None if deletion has started.
        abstract member BeginAccountingGroup:
            repositoryId: RepositoryId ->
            keys: Grace.Types.ManifestContributionAccounting.ExactRelationshipKey array ->
            correlationId: CorrelationId ->
                Task<(Guid * int) option>

        /// Removes only the named group after all its writes have returned successfully.
        abstract member CompleteAccountingGroup: groupId: Guid -> Task

        /// Returns this DirectoryVersion and all of its descendants, and raises when any of them can't be read. A child
        /// that doesn't exist is left out, while its parent still names it.
        ///
        /// Orleans doesn't copy an Immutable result, so the array can hold the objects other DirectoryVersion actors use
        /// as their state. Callers must not change the array, the DTOs, or any list inside them.
        abstract member GetRecursiveDirectoryVersions: forceRegenerate: bool -> correlationId: CorrelationId -> Task<Immutable<DirectoryVersionDto array>>

        /// Returns the total size of files contained in this directory and all subdirectories.
        abstract member GetRecursiveSize: correlationId: CorrelationId -> Task<int64>

        /// Returns the Uri, with a shared access signature, to download the .zip file containing the contents of this directory and all subdirectories. If the .zip file doesn't exist, it will be created.
        abstract member GetZipFileUri: correlationId: CorrelationId -> Task<UriWithSharedAccessSignature>

        /// Delete the DirectoryVersion and all subdirectories and files.
        abstract member Delete: correlationId: CorrelationId -> Task<GraceResult<string>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: DirectoryVersionCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the FileAppearance actor.
    [<Interface>]
    type IFileAppearanceActor =
        inherit IGrainWithStringKey

        /// Adds an appearance to the directory appearance list.
        abstract member Add: appearance: Appearance -> correlationId: CorrelationId -> Task

        /// Removes an appearance from the directory appearance list.
        abstract member Remove: appearance: Appearance -> correlationId: CorrelationId -> Task

        /// Checks if the directory appearance list contains the given appearance.
        abstract member Contains: appearance: Appearance -> correlationId: CorrelationId -> Task<bool>

        /// Returns the sorted set of appearances for this directory.
        abstract member Appearances: correlationId: CorrelationId -> Task<SortedSet<Appearance>>

    /// Defines the operations for the ReminderServiceLock actor.
    [<Interface>]
    type IGlobalLockActor =
        inherit IGrainWithStringKey

        /// Attempts to acquire a global lock for the Reminder Service. Returns true if the lock was acquired, otherwise false.
        abstract member AcquireLock: lockedBy: string -> Task<bool>

        /// Releases the global lock for the Reminder Service.
        abstract member ReleaseLock: releasedBy: string -> Task<Result<unit, string>>

        /// Returns true if the lock is currently held by any instance.
        abstract member IsLocked: unit -> Task<bool>

    ///Defines the operations for the Organization actor.
    [<Interface>]
    type IOrganizationActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if an organization with this ActorId already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns true if an organization with this ActorId has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

        /// Returns the current state of the organization.
        abstract member Get: correlationId: CorrelationId -> Task<OrganizationDto>

        /// Returns a list of the repositories under this organization.
        abstract member ListRepositories: correlationId: CorrelationId -> Task<IReadOnlyDictionary<RepositoryId, RepositoryName>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: OrganizationCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the OrganizationName actor.
    [<Interface>]
    type IOrganizationNameActor =
        inherit IGrainWithStringKey

        /// Returns true if an organization with this organization name already exists in the database.
        abstract member SetOrganizationId: organizationId: OrganizationId -> correlationId: CorrelationId -> Task

        /// Returns the OrganizationId for the given OrganizationName.
        abstract member GetOrganizationId: correlationId: CorrelationId -> Task<OrganizationId option>

        /// Forgets the OrganizationId for the given OrganizationName.
        abstract member ClearOrganizationId: correlationId: CorrelationId -> Task

    /// Defines the operations for the Owner actor.
    [<Interface>]
    type IOwnerActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if an owner with this ActorId already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns true if an owner with this ActorId has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

        /// Returns true if an organization with this name exists for this owner.
        abstract member OrganizationExists: organizationName: string -> correlationId: CorrelationId -> Task<bool>

        /// Returns the current state of the owner.
        abstract member Get: correlationId: CorrelationId -> Task<OwnerDto>

        /// Returns a list of the organizations under this owner.
        abstract member ListOrganizations: correlationId: CorrelationId -> Task<IReadOnlyDictionary<OrganizationId, OrganizationName>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: OwnerCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations fpr the OwnerName actor.
    [<Interface>]
    type IOwnerNameActor =
        inherit IGrainWithStringKey
        /// Clears the OwnerId for the given OwnerName.
        abstract member ClearOwnerId: correlationId: CorrelationId -> Task

        /// Returns the OwnerId for the given OwnerName.
        abstract member GetOwnerId: correlationId: CorrelationId -> Task<OwnerId option>

        /// Sets the OwnerId for a given OwnerName.
        abstract member SetOwnerId: ownerId: OwnerId -> correlationId: CorrelationId -> Task

    /// Defines the operations for the Reference actor.
    [<Interface>]
    type IReferenceActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if the reference already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the dto for this reference.
        abstract member Get: correlationId: CorrelationId -> Task<ReferenceDto>

        /// Converges the existing automatic physical-deletion reminder for this Reference when its type is eligible.
        abstract member EnsureAutomaticPhysicalDeletionReminderAsync: correlationId: CorrelationId -> Task

        /// Republishes this actor's persisted Created event through its original deterministic broker envelope.
        abstract member RepublishCreated: correlationId: CorrelationId -> Task<GraceResult<ReferenceDto>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: ReferenceCommand -> eventMetadata: EventMetadata -> Task<GraceResult<ReferenceDto>>

        /// Returns true if the reference has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

    /// Defines the Orleans grain contract for reminder actor.
    [<Interface>]
    type IReminderActor =
        inherit IGrainWithGuidKey

        /// Creates a new reminder in the database.
        abstract member Create: reminder: ReminderDto -> correlationId: CorrelationId -> Task

        /// Persists the requested reminder only when this stable Reminder actor has no durable record.
        abstract member GetOrAdd: reminder: ReminderDto -> correlationId: CorrelationId -> Task<ReminderDto>

        /// Deletes the reminder from the database.
        abstract member Delete: correlationId: CorrelationId -> Task

        /// Deletes the reminder only while it is still exactly `delivered`, checked and deleted in one turn, and reports
        /// whether it deleted it. A reminder replaced under the same id after its delivery began stays stored.
        abstract member DeleteIfUnchanged: delivered: ReminderDto -> correlationId: CorrelationId -> Task<bool>

        /// Returns true if the reminder exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the reminder from the database.
        abstract member Get: correlationId: CorrelationId -> Task<ReminderDto>

        /// Sends the reminder to the source actor.
        abstract member Remind: correlationId: CorrelationId -> Task<Result<unit, GraceError>>

    /// Keep these fields together so Orleans uses Grace's JSON serializer for the F# status union. `EverApplied` reports
    /// whether any Apply of the set finished, even one a stale Reveal later reopened (Decision 25A). Such a set builds only
    /// on the Branch's current public Promotion.
    type PromotionSetOutcome = { CommittedStatus: PromotionSetStatus; AppliedReferenceId: ReferenceId option; CommitPending: bool; EverApplied: bool }

    /// Defines the operations for the PromotionSet actor.
    [<Interface>]
    type IPromotionSetActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if this promotion set already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current state of the promotion set.
        abstract member Get: correlationId: CorrelationId -> Task<PromotionSetDto>

        /// Read the committed projection for command visibility without queuing behind the operation.
        [<Orleans.Concurrency.AlwaysInterleave>]
        abstract member GetForOperation: unit -> Task<PromotionSetDto>

        /// Inspect committed recovery evidence while a coordinator is running.
        [<Orleans.Concurrency.AlwaysInterleave>]
        abstract member RecomputeStatus: unit -> Task<RecomputeStatusDto>

        /// Serialize explicit recovery with Apply and ordinary Recompute.
        [<Orleans.Concurrency.AlwaysInterleave; Orleans.ResponseTimeout("00:06:00")>]
        abstract member RestartRecompute: Guid -> EventMetadata -> Task<GraceResult<string>>

        /// Admit one Recompute, allowing another caller to receive a conflict while it runs.
        [<Orleans.Concurrency.AlwaysInterleave; Orleans.ResponseTimeout("00:06:00")>]
        abstract member Recompute: reason: string option -> metadata: EventMetadata -> Task<GraceResult<string>>

        /// Admit one Apply, including time for a stale PromotionSet to recompute.
        [<Orleans.Concurrency.AlwaysInterleave; Orleans.ResponseTimeout("00:07:00")>]
        abstract member Apply: callerUserId: UserId option -> metadata: EventMetadata -> Task<GraceResult<string>>

        /// Run only the admitted operation under ordinary exclusive grain scheduling.
        [<Orleans.ResponseTimeout("00:07:00")>]
        abstract member RunAdmitted: attempt: Guid -> Task<GraceResult<string>>

        /// Only the live Apply waiting for this Branch turn may supply the matching callback.
        [<Orleans.Concurrency.AlwaysInterleave>]
        abstract member CommitApplied: attempt: Guid * terminal: ReferenceId -> Task<bool>

        /// Read the last committed projection without waiting for a command. None means a write's outcome is unknown.
        [<Orleans.Concurrency.AlwaysInterleave>]
        abstract member GetOutcome: correlationId: CorrelationId -> Task<PromotionSetOutcome option>

        /// Returns None only when the actor loaded no record and has no events.
        abstract member GetStored: correlationId: CorrelationId -> Task<PromotionSetDto option>

        /// Reads one page of the current block. A changed or missing block has no page.
        abstract member InspectConflicts: request: ConflictInspectionRequest -> correlationId: CorrelationId -> Task<ConflictInspection option>

        /// Returns the list of events handled by this promotion set.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<PromotionSetEvent>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: PromotionSetCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Creates a PromotionSet with explicit scope and visibility fields across the Orleans boundary.
        abstract member CreatePromotionSet:
            promotionSetId: PromotionSetId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            targetBranchId: BranchId *
            visibility: ResourceVisibility *
            ownership: ResourceOwnership *
            creatorUserId: UserId option *
            eventMetadata: EventMetadata ->
                Task<GraceResult<string>>

    /// Defines the operations for the Review actor.
    [<Interface>]
    type IReviewActor =
        inherit IGrainWithGuidKey

        /// Returns the current review notes.
        abstract member GetNotes: correlationId: CorrelationId -> Task<ReviewNotes option>

        /// Returns checkpoints for this review target.
        abstract member GetCheckpoints: correlationId: CorrelationId -> Task<IReadOnlyList<ReviewCheckpoint>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: ReviewCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the PromotionQueue actor.
    [<Interface>]
    type IPromotionQueueActor =
        inherit IGrainWithGuidKey

        /// Returns true if this promotion queue already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current state of the promotion queue.
        abstract member Get: correlationId: CorrelationId -> Task<PromotionQueue>

        /// Returns the current state of the promotion queue as JSON for route callers.
        abstract member GetForRoute: correlationId: CorrelationId -> Task<string>

        /// Returns the list of events handled by this promotion queue.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<PromotionQueueEvent>>

        /// Initializes the queue from route-supplied primitive parameters.
        abstract member InitializeForRoute: targetBranchId: BranchId -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Enqueues a promotion set from route-supplied primitive parameters.
        abstract member EnqueueForRoute: promotionSetId: PromotionSetId -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Dequeues a promotion set from route-supplied primitive parameters.
        abstract member DequeueForRoute: promotionSetId: PromotionSetId -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Pauses the queue through the actor-backed route path.
        abstract member PauseForRoute: eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Resumes the queue through the actor-backed route path.
        abstract member ResumeForRoute: eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: PromotionQueueCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the ValidationSet actor.
    [<Interface>]
    type IValidationSetActor =
        inherit IGrainWithGuidKey

        /// Returns true if this validation set already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns true if this validation set has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

        /// Returns the current validation set.
        abstract member Get: correlationId: CorrelationId -> Task<ValidationSetDto option>

        /// Returns the list of events handled by this validation set.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<ValidationSetEvent>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: ValidationSetCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the ValidationResult actor.
    [<Interface>]
    type IValidationResultActor =
        inherit IGrainWithGuidKey

        /// Returns true if this validation result already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current validation result.
        abstract member Get: correlationId: CorrelationId -> Task<ValidationResultDto option>

        /// Returns the list of events handled by this validation result.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<ValidationResultEvent>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: ValidationResultCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the Artifact actor.
    [<Interface>]
    type IArtifactActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if this artifact already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current artifact metadata.
        abstract member Get: correlationId: CorrelationId -> Task<ArtifactMetadata option>

        /// Returns the list of events handled by this artifact.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<ArtifactEvent>>

        /// Serializes a retained generic WorkItem unlink with attachment lifecycle decisions.
        abstract member UnlinkFromWorkItem: workItemId: WorkItemId -> repositoryId: RepositoryId -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: ArtifactCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the approval request actor.
    [<Interface>]
    type IApprovalRequestActor =
        inherit IGrainWithGuidKey

        /// Returns true if this approval request has been created.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current approval request state.
        abstract member Get: correlationId: CorrelationId -> Task<ApprovalRequest option>

        /// Returns the current approval request state as JSON.
        abstract member GetJson: correlationId: CorrelationId -> Task<string option>

        /// Returns the events handled by this approval request.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<ApprovalRequestEvent>>

        /// Returns the request history reconstructed inside the actor as JSON.
        abstract member GetHistoryJson: correlationId: CorrelationId -> Task<string>

        /// Creates a workflow-generated approval request.
        abstract member Create: request: ApprovalRequest -> eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestDecisionResult>>

        /// Creates a workflow-generated approval request from primitive fields across the Orleans boundary.
        abstract member CreateGenerated:
            approvalRequestId: ApprovalRequestId *
            approvalPolicyId: ApprovalPolicyId *
            approvalPolicyVersion: ApprovalPolicyVersion *
            subject: ApprovalSubject *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            targetBranchId: BranchId *
            promotionSetId: PromotionSetId option *
            stepsComputationAttempt: int option *
            requiredResponder: ApprovalResponderSelector *
            createdBy: string *
            eventMetadata: EventMetadata ->
                Task<GraceResult<ApprovalRequestDecisionResult>>

        /// Records an approval request decision.
        abstract member RecordDecision: decision: ApprovalRequestDecision -> eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestDecisionResult>>

        /// Records an approval request decision from primitive fields across the Orleans boundary.
        abstract member RecordDecisionGenerated:
            decision: string * decidedBy: string * reason: string option * clientDecisionId: ApprovalClientDecisionId * eventMetadata: EventMetadata ->
                Task<GraceResult<ApprovalRequestDecisionResult>>

        /// Validates incoming commands and converts them to persisted events.
        abstract member Handle: command: ApprovalRequestCommand -> eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestDecisionResult>>

    /// Holds every approval policy of one Repository. The grain key is the RepositoryId.
    [<Interface>]
    type IApprovalPoliciesActor =
        inherit IGrainWithGuidKey

        /// Returns every policy, including disabled and deleted policies. Raises when the saved policies can't be read, so a
        /// caller can't mistake a failed read for a Repository with no policies.
        abstract member GetAll: correlationId: CorrelationId -> Task<ApprovalPolicy array>

        /// Saves one change and returns the policy as saved, or None when the Repository has no policy with that ID. Raises
        /// when the change may not have been saved. The last write wins: an Update or SetStatus that a caller sends again
        /// is applied again, even over a later change.
        abstract member Handle: command: ApprovalPolicyCommand -> correlationId: CorrelationId -> Task<ApprovalPolicy option>

    /// Holds every webhook rule of one Repository. The grain key is the RepositoryId.
    [<Interface>]
    type IWebhookRulesActor =
        inherit IGrainWithGuidKey

        /// Returns every rule, including disabled and deleted rules. Raises when the saved rules can't be read, so a
        /// caller can't mistake a failed read for a Repository with no rules.
        abstract member GetAll: correlationId: CorrelationId -> Task<WebhookRule array>

        /// Saves one change and returns the rule as saved, or None when the Repository has no rule with that ID. Raises
        /// when the change may not have been saved. The last write wins: an Update or SetStatus that a caller sends again
        /// is applied again, even over a later change.
        abstract member Handle: command: WebhookRuleCommand -> correlationId: CorrelationId -> Task<WebhookRule option>

    /// Defines the operations for the approval request scope index actor.
    [<Interface>]
    type IApprovalRequestIndexActor =
        inherit IGrainWithStringKey

        /// Adds an approval request id to this scope index.
        abstract member Handle: command: ApprovalRequestIndexCommand -> eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestId array>>

        /// Adds an approval request id to this scope index across the Orleans boundary.
        abstract member AddRequest: approvalRequestId: ApprovalRequestId * eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestId array>>

        /// Adds or replays a durable approval request record in this index.
        abstract member RegisterRequest: request: ApprovalRequest * eventMetadata: EventMetadata -> Task<GraceResult<ApprovalRequestId array>>

        /// Adds or replays a durable generated approval request record from primitive fields across the Orleans boundary.
        abstract member RegisterGeneratedRequest:
            approvalRequestId: ApprovalRequestId *
            approvalPolicyId: ApprovalPolicyId *
            approvalPolicyVersion: ApprovalPolicyVersion *
            subject: ApprovalSubject *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            targetBranchId: BranchId *
            promotionSetId: PromotionSetId option *
            stepsComputationAttempt: int option *
            requiredResponder: ApprovalResponderSelector *
            createdBy: string *
            eventMetadata: EventMetadata ->
                Task<GraceResult<ApprovalRequestId array>>

        /// Returns an indexed approval request record when this index has one.
        abstract member GetRequest: approvalRequestId: ApprovalRequestId -> correlationId: CorrelationId -> Task<ApprovalRequest option>

        /// Returns an indexed approval request record as JSON when this index has one.
        abstract member GetRequestJson: approvalRequestId: ApprovalRequestId -> correlationId: CorrelationId -> Task<string option>

        /// Returns the request ids currently indexed for the scope.
        abstract member List: correlationId: CorrelationId -> Task<ApprovalRequestId array>

    /// Defines the operations for the StoragePool-scoped ContentBlock metadata actor.
    [<Interface>]
    type IContentBlockMetadataActor =
        inherit IGrainWithStringKey

        /// Returns true if metadata exists for this ContentBlock.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current ContentBlock metadata, if it exists.
        abstract member Get: correlationId: CorrelationId -> Task<ContentBlockMetadata option>

        /// Returns the events handled by this ContentBlock metadata actor.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<ContentBlockMetadataEvent>>

        /// Returns the authoritative physical presence for an exact logical range.
        abstract member GetRangePresence: query: ContentBlockRangeQuery -> correlationId: CorrelationId -> Task<ContentBlockRangePresence>

        /// Validates whole-record metadata updates and converts them to persisted events.
        abstract member Handle: command: ContentBlockMetadataCommand -> eventMetadata: EventMetadata -> Task<GraceResult<ContentBlockMetadataDecision>>

        /// Validates merged physical ranges and converts them to persisted events.
        abstract member MergePhysicalRanges:
            merge: MergeContentBlockPhysicalRanges -> eventMetadata: EventMetadata -> Task<GraceResult<ContentBlockMetadataDecision>>

        /// Commit a finalized block's ranges and retire the matching upload intent in the same state write.
        abstract member MergeAndReleaseUploadHold:
            merge: MergeContentBlockPhysicalRanges ->
            repositoryId: RepositoryId ->
            uploadSessionId: UploadSessionId ->
            finalizeOperationId: UploadSessionOperationId ->
            eventMetadata: EventMetadata ->
                Task<GraceResult<ContentBlockMetadataDecision>>

        /// Applies one deterministic manifest-retention delta without serializing a new command union case across Orleans.
        abstract member AdjustActiveManifestCount:
            adjust: AdjustContentBlockActiveManifestCount -> eventMetadata: EventMetadata -> Task<GraceResult<ContentBlockMetadataDecision>>

        /// Records that an upload session holds this block's bytes for its unfinished upload. Holding again is a no-op; a
        /// session that released its hold cannot hold again. Publishes nothing to DedupeIndex.
        abstract member AcquireUploadHold:
            repositoryId: RepositoryId -> uploadSessionId: UploadSessionId -> eventMetadata: EventMetadata -> Task<Result<unit, GraceError>>

        /// Releases an unfinished session's hold or a block omitted from the completed manifest. Retires the session
        /// even when no hold arrived first. Releasing again is a no-op. Publishes nothing to DedupeIndex.
        abstract member ReleaseUploadHold:
            repositoryId: RepositoryId -> uploadSessionId: UploadSessionId -> eventMetadata: EventMetadata -> Task<Result<unit, GraceError>>

        /// Releases an included block only after this session's finalize merge has committed on this block.
        abstract member ReleaseCompletedUploadHold:
            repositoryId: RepositoryId ->
            uploadSessionId: UploadSessionId ->
            finalizeOperationId: UploadSessionOperationId ->
            eventMetadata: EventMetadata ->
                Task<Result<unit, GraceError>>

    /// Defines the operations for one manifest record, keyed by `DedupeIndex.manifestRecordKey`: the authoritative fact
    /// that a repository finalized a manifest under each listed scope, and the manifest's blocks.
    [<Interface>]
    type IDedupeManifestActor =
        inherit IGrainWithStringKey

        /// Adds the record's scope to the stored record. Registering a scope the record already lists changes nothing.
        abstract member Register: record: DedupeIndex.DedupeManifestRecord -> correlationId: CorrelationId -> Task

        /// Returns the record, or None when no Finalize wrote it.
        abstract member Get: correlationId: CorrelationId -> Task<DedupeIndex.DedupeManifestRecord option>

    /// Defines the operations for one block's block-window record, keyed by `DedupeIndex.blockWindowsKey`. Its upkeep is
    /// driven by one-way hints and is safe to repeat.
    [<Interface>]
    type IDedupeBlockWindowsActor =
        inherit IGrainWithStringKey

        /// Hints that a Finalize accepted this block, with its chunk addresses and a manifest that contains it. One-way, so
        /// Finalize never waits for index upkeep.
        [<Orleans.Concurrency.OneWay>]
        abstract member IndexBlock: manifestAddress: ManifestAddress -> chunkAddresses: ChunkAddress array -> correlationId: CorrelationId -> Task

        /// Hints that the block's authoritative metadata changed. One-way, so a metadata write never waits for index upkeep.
        [<Orleans.Concurrency.OneWay>]
        abstract member MetadataChanged: metadata: ContentBlockMetadata -> correlationId: CorrelationId -> Task

        /// Returns the block's chunk addresses and current windows, for discovery.
        abstract member Get: correlationId: CorrelationId -> Task<DedupeIndex.DedupeBlockWindowsState>

    /// Defines the operations for one protected chunk token's posting, keyed by `DedupeIndex.tokenPostingKey`.
    [<Interface>]
    type IDedupeTokenPostingActor =
        inherit IGrainWithStringKey

        /// Adds a window reference. Adding one the posting already holds changes nothing.
        abstract member AddReference: reference: DedupeIndex.DedupePostingReference -> correlationId: CorrelationId -> Task

        /// Drops references discovery found stale. One-way, so discovery never waits for the write.
        [<Orleans.Concurrency.OneWay>]
        abstract member RemoveReferences: references: DedupeIndex.DedupePostingReference array -> correlationId: CorrelationId -> Task

        /// Returns the posting's window references.
        abstract member Get: correlationId: CorrelationId -> Task<DedupeIndex.DedupePostingReference array>

    /// Defines the operations for the UploadSession actor.
    [<Interface>]
    type IUploadSessionActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if this upload session already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current upload session state.
        abstract member Get: correlationId: CorrelationId -> Task<UploadSessionDto>

        /// Returns the events handled by this upload session.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<UploadSessionEvent>>

        /// Validates incoming commands and converts them to persisted events.
        abstract member Handle: command: UploadSessionCommand -> eventMetadata: EventMetadata -> Task<GraceResult<UploadSessionDecision>>

    /// Defines the operations for the WorkItemNumber actor.
    [<Interface>]
    type IWorkItemNumberActor =
        inherit IGrainWithStringKey

        /// Returns the WorkItemId for a repository-scoped WorkItemNumber.
        abstract member GetWorkItemId: workItemNumber: WorkItemNumber -> correlationId: CorrelationId -> Task<WorkItemId option>

        /// Caches a WorkItemNumber -> WorkItemId mapping while the actor is active.
        abstract member SetWorkItemId: workItemNumber: WorkItemNumber -> workItemId: WorkItemId -> correlationId: CorrelationId -> Task

    /// Defines the operations for the WorkItemNumberCounter actor.
    [<Interface>]
    type IWorkItemNumberCounterActor =
        inherit IGrainWithStringKey

        /// Allocates and persists the next WorkItemNumber for a repository.
        abstract member AllocateNext: correlationId: CorrelationId -> Task<WorkItemNumber>

    /// Defines the operations for the WorkItem actor. Its key is the WorkItemId plus the RepositoryId that owns the record.
    [<Interface>]
    type IWorkItemActor =
        inherit IGrainWithGuidCompoundKey

        /// Returns true if this work item already exists in the database.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current state of the work item.
        abstract member Get: correlationId: CorrelationId -> Task<WorkItemDto>

        /// Returns the actor-only state required to hydrate immutable description text at the server boundary.
        abstract member GetState: correlationId: CorrelationId -> Task<WorkItemState>

        /// Returns the list of events handled by this work item.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<WorkItemEvent>>

        /// Returns the current actor-only state and the first persisted event with this correlation ID from one serialized actor turn.
        abstract member GetDescriptionReplayEvidence: correlationId: CorrelationId -> Task<WorkItemState * WorkItemEvent option>

        /// Validates incoming commands and converts them to events that are stored in the database.
        abstract member Handle: command: WorkItemCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the operations for the Repository actor.
    [<Interface>]
    type IRepositoryActor =
        inherit IGraceReminderWithGuidKey

        /// Returns true if this actor already exists in the database, otherwise false.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Checks that this caller can resume precisely the same unfinished Repository.
        abstract member CanCreate: command: RepositoryCommand -> creator: string -> Task<bool>

        /// Records successful completion after the server confirms the original creator's access.
        abstract member CompleteCreation: command: RepositoryCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

        /// Returns true if the repository has been created but is empty; otherwise false.
        abstract member IsEmpty: correlationId: CorrelationId -> Task<bool>

        /// Returns true if this repository has been deleted.
        abstract member IsDeleted: correlationId: CorrelationId -> Task<bool>

        /// Returns a record with the current state of the repository.
        abstract member Get: correlationId: CorrelationId -> Task<RepositoryDto>

        /// Returns the selected record only if its current or created name matches, ignoring case.
        /// A cached name for an erased repository must still match the record now using its ID (#1155).
        abstract member GetIfNamed: repositoryName: string -> correlationId: CorrelationId -> Task<RepositoryDto>

        /// Returns the time this repository's committed deletions hold a Save's or Checkpoint's expiry until, when it came
        /// due at `due`, or None when no deletion holds it (#1219). It takes a bool because a ReferenceType loses its value
        /// between servers.
        abstract member GetExpiryHold: isCheckpoint: bool -> due: Instant -> correlationId: CorrelationId -> Task<Instant option>

        /// Processes commands by checking that they're valid, and then converting them into events.
        abstract member Handle: command: RepositoryCommand -> eventMetadata: EventMetadata -> Task<GraceResult<string>>

    /// Defines the bounded repository owner for the Library catalog and serialized Library changes.
    [<Interface>]
    type IRepositoryLibraryActor =
        inherit IGrainWithGuidKey

        /// Starts or replays the repository-bound upload session used by one Library content operation. A replay whose
        /// session can no longer be consumed, because its window passed or cleanup deleted it, is
        /// Error preparedContentExpired: the operation's content must be prepared again under a new operation (#1145).
        abstract member PrepareContent: start: StartUploadSession -> correlationId: CorrelationId -> Task<Result<UploadSessionDto, string>>

        /// Creates the initial empty catalog from immutable repository creation facts when control state is absent.
        abstract member InitializeCatalog: libraryCatalog: LibraryCatalogDto -> correlationId: CorrelationId -> Task

        /// Reads the current authoritative Library catalog.
        abstract member GetCatalog: correlationId: CorrelationId -> Task<LibraryCatalogDto>

        /// Reads the current authoritative Library catalog with the committed cursor from the same control read, so a
        /// Reference can record the Library state it was created against without a second Library read.
        abstract member GetAnchoredCatalog: correlationId: CorrelationId -> Task<LibraryAnchoredCatalogDto>

        /// Decides and persists one idempotent catalog add or remove after the caller supplies version-control emptiness evidence.
        abstract member ChangeCatalog:
            addLibrary: bool ->
            expectedVersion: LibraryCatalogVersion ->
            libraryPath: string ->
            operationId: LibraryOperationId ->
            requestHash: string ->
            principalId: PrincipalId ->
            authorization: LibraryWriteAuthorization ->
            outgoingSystemEmpty: bool ->
            correlationId: CorrelationId ->
                Task<Result<LibraryCatalogChangeResultDto, string>>

        /// Repairs prior accepted work, then submits one deterministic command against the actor-owned catalog policy.
        abstract member Submit:
            command: LibraryChangeCommand ->
            principalId: PrincipalId ->
            authorization: LibraryWriteAuthorization ->
            correlationId: CorrelationId ->
                Task<Result<LibraryOperationReceiptDto, string>>

        /// Returns the immutable accepted change at one repository-bound public revision.
        abstract member GetAcceptedChange: contentRevision: LibraryCursor -> correlationId: CorrelationId -> Task<LibraryChangeDto option>

        /// Builds or reuses a manifest-last baseline and returns its first bounded page.
        abstract member StartBootstrap: pageSize: int -> correlationId: CorrelationId -> Task<LibraryBootstrapPageDto>

        /// Returns one later bounded page from an immutable published baseline.
        abstract member ContinueBootstrap:
            bootstrapId: LibraryBootstrapId ->
            pageToken: LibraryPageToken ->
            pageSize: int ->
            correlationId: CorrelationId ->
                Task<LibraryBootstrapPageDto option>

        /// Returns committed accepted changes after one repository-bound cursor, or an error when the cursor isn't one
        /// this repository issued or is ahead of the committed cursor.
        abstract member GetChanges: afterCursor: LibraryCursor -> pageSize: int -> correlationId: CorrelationId -> Task<Result<LibraryChangePageDto, string>>

        /// Returns the retained immutable-content location for a current content identity.
        abstract member GetContentLocation:
            contentVersionId: LibraryContentVersionId -> correlationId: CorrelationId -> Task<LibraryContentLocationDocument option>

        /// Repairs any pending accepted operation without admitting another command.
        abstract member Repair: correlationId: CorrelationId -> Task


    /// Defines the operations for the AccessControl actor.
    [<Interface>]
    type IAccessControlActor =
        inherit IGrainWithStringKey

        /// Handles role assignment commands.
        abstract member Handle: command: AccessControlCommand -> eventMetadata: EventMetadata -> Task<GraceResult<RoleAssignment list>>

        /// Returns role assignments for this scope.
        abstract member GetAssignments: principal: Principal option -> correlationId: CorrelationId -> Task<RoleAssignment list>

    /// Defines the operations for the RepositoryPermission actor.
    [<Interface>]
    type IRepositoryPermissionActor =
        inherit IGrainWithStringKey

        /// Handles repository path permission commands.
        abstract member Handle: command: RepositoryPermissionCommand -> eventMetadata: EventMetadata -> Task<GraceResult<PathPermission list>>

        /// Returns path permissions for this repository.
        abstract member GetPathPermissions: pathFilter: RelativePath option -> correlationId: CorrelationId -> Task<PathPermission list>

    /// Defines the operations for the RepositoryContentCounter actor.
    [<Interface>]
    type IRepositoryContentCounterActor =
        inherit IGrainWithStringKey

        /// Returns true if this repository content counter has been initialized.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current repository-local count for this manifest.
        abstract member Get: correlationId: CorrelationId -> Task<RepositoryContentCounterDto>

        /// Returns the events handled by this repository content counter.
        abstract member GetEvents: correlationId: CorrelationId -> Task<IReadOnlyList<RepositoryContentCounterEvent>>

        /// Validates incoming commands and converts them to persisted events and zero-crossing intents.
        abstract member Handle: command: RepositoryContentCounterCommand -> eventMetadata: EventMetadata -> Task<GraceResult<RepositoryContentCounterDecision>>

        /// Finishes an earlier increment before applying this DirectoryVersion add and its first fan-out.
        abstract member AddDirectoryVersionReference:
            command: RepositoryContentCounterCommand ->
            workflowOperationId: ManifestContributionWorkflowOperationId ->
            ranges: ManifestContributionWorkflowRange array ->
            eventMetadata: EventMetadata ->
                Task<GraceResult<unit>>

        /// Lets another holder finish the saved increment using the same manifest.
        abstract member ResumeFirstFanOut: ranges: ManifestContributionWorkflowRange array -> eventMetadata: EventMetadata -> Task<GraceResult<unit>>

        /// Adds one reference whose exact transition remains replayable until its dependent workflow and receipt complete.
        abstract member AddTrackedReference:
            operationId: RepositoryContentCounterOperationId ->
            repositoryId: RepositoryId ->
            storagePoolId: StoragePoolId ->
            manifestAddress: ManifestAddress ->
            logicalSize: int64 ->
            eventMetadata: EventMetadata ->
                Task<GraceResult<RepositoryContentCounterDecision>>

        /// Returns the storage meter changes this counter committed that the repository's meter has not released.
        abstract member GetPendingMeterChanges: correlationId: CorrelationId -> Task<RepositoryStorageMeterChange list>

        /// Durably removes meter changes the repository's storage meter has applied. Unknown revisions are ignored.
        abstract member ReleaseMeterChanges: revisions: int64 list -> correlationId: CorrelationId -> Task

        /// Releases the tracked add identity after its dependent workflow and receipt are durable.
        abstract member CompleteTrackedReference:
            operationId: RepositoryContentCounterOperationId -> eventMetadata: EventMetadata -> Task<GraceResult<RepositoryContentCounterDecision>>

        /// Removes one reference and keeps the change pending until `CompleteRelationshipChange`, so a retry replays it.
        /// Answers `AtCapacity`, changing nothing, when the counter already holds its maximum unconfirmed removals.
        abstract member RemoveTrackedReference:
            operationId: RepositoryContentCounterOperationId ->
            repositoryId: RepositoryId ->
            storagePoolId: StoragePoolId ->
            manifestAddress: ManifestAddress ->
            eventMetadata: EventMetadata ->
                Task<GraceResult<RepositoryContentCounterRemoval>>

        /// Drops a removal's pending entry once its caller has removed the manifest edge. Unknown or already confirmed
        /// ids succeed and change nothing.
        abstract member CompleteRelationshipChange:
            operationId: RepositoryContentCounterOperationId -> eventMetadata: EventMetadata -> Task<GraceResult<RepositoryContentCounterDecision>>

        /// Atomically raises a logical count to its rebuilt value without emitting physical contribution intents. Refuses to lower it.
        abstract member ReconcilePositiveCount:
            command: RepositoryContentCounterRepairCommand -> eventMetadata: EventMetadata -> Task<GraceResult<RepositoryContentCounterDecision>>

    /// A caller with the manifest can finish the saved increment and retry its own change.
    [<Literal>]
    let FirstFanOutRequired = "FirstFanOutRequired"

    /// Supply blocks only when the previous add was interrupted. A second interruption leaves the caller free to retry.
    let withFirstFanOutRecovery (counter: IRepositoryContentCounterActor) ranges metadata (change: unit -> Task<GraceResult<'T>>) =
        task {
            match! change () with
            | Error error when error.Properties.ContainsKey FirstFanOutRequired ->
                match! counter.ResumeFirstFanOut (ranges ()) metadata with
                | Error failure -> return Error failure
                | Ok _ -> return! change ()
            | result -> return result
        }

    /// Defines the operations for a repository's storage meter, keyed by the repository ID in "N" format.
    /// The meter reads zero crossings from RepositoryContentCounter actors; it never decides what Grace keeps.
    [<Interface>]
    type IRepositoryStorageMeterActor =
        inherit IGrainWithStringKey

        /// Hints that a counter committed a meter change. One-way, so a counter never waits on the meter.
        [<Orleans.Concurrency.OneWay>]
        abstract member NotifyPendingChange: storagePoolId: StoragePoolId -> manifestAddress: ManifestAddress -> Task

        /// Applies every committed change it can reach, then returns the retained logical bytes of manifest-backed files.
        /// Fails when a counter with pending changes could not be read, so a read never undercounts silently.
        abstract member ReadRetainedManifestBytes: correlationId: CorrelationId -> Task<int64>

    /// Defines the operations for the ManifestContributionWorkflow actor.
    [<Interface>]
    type IManifestContributionWorkflowActor =
        inherit IGrainWithStringKey

        /// Returns true if this manifest contribution workflow has been initialized.
        abstract member Exists: correlationId: CorrelationId -> Task<bool>

        /// Returns the current workflow state.
        abstract member Get: correlationId: CorrelationId -> Task<ManifestContributionWorkflowDto>

        /// Starts a manifest contribution workflow from actor-to-actor save-boundary orchestration.
        abstract member Start:
            operationId: ManifestContributionWorkflowOperationId ->
            repositoryId: RepositoryId ->
            storagePoolId: StoragePoolId ->
            manifestAddress: ManifestAddress ->
            direction: ManifestContributionDirection ->
            ranges: ManifestContributionWorkflowRange array ->
            counterRevision: int64 ->
            eventMetadata: EventMetadata ->
                Task<GraceResult<ManifestContributionWorkflowDecision>>

        /// Validates incoming commands and converts them to persisted workflow progress and fan-out intents.
        abstract member Handle:
            command: ManifestContributionWorkflowCommand -> eventMetadata: EventMetadata -> Task<GraceResult<ManifestContributionWorkflowDecision>>

    /// Defines the operations for the RepositoryName actor.
    [<Interface>]
    type IGrainRepositoryActor =
        inherit IGrainWithStringKey

        /// Sets the RepositoryId that matches the RepositoryName.
        abstract member SetRepositoryId: repositoryId: RepositoryId -> correlationId: CorrelationId -> Task

        /// Returns the RepositoryId for the given RepositoryName.
        abstract member GetRepositoryId: correlationId: CorrelationId -> Task<RepositoryId option>

    /// Defines the operations for the RepositoryName actor.
    [<Interface>]
    type IRepositoryNameActor =
        inherit IGrainWithStringKey

        /// Sets the RepositoryId that matches the RepositoryName.
        abstract member SetRepositoryId: repositoryId: RepositoryId -> correlationId: CorrelationId -> Task

        /// Returns the RepositoryId for the given RepositoryName.
        abstract member GetRepositoryId: correlationId: CorrelationId -> Task<RepositoryId option>

        /// Forgets the RepositoryId for the given RepositoryName.
        abstract member ClearRepositoryId: correlationId: CorrelationId -> Task

    /// Defines the operations for the PersonalAccessToken actor.
    [<Interface>]
    type IPersonalAccessTokenActor =
        inherit IGrainWithStringKey

        /// Builds token data needed by the Interfaces actor.
        abstract member CreateToken:
            name: string ->
            claims: string list ->
            groupIds: string list ->
            expiresAt: Instant option ->
            now: Instant ->
            correlationId: CorrelationId ->
                Task<Result<PersonalAccessTokenCreated, GraceError>>

        /// Returns list tokens data from the Interfaces actor state or related storage.
        abstract member ListTokens:
            includeRevoked: bool -> includeExpired: bool -> now: Instant -> correlationId: CorrelationId -> Task<PersonalAccessTokenSummary list>

        /// Removes or invalidates revoke token data from the Interfaces actor state.
        abstract member RevokeToken:
            tokenId: PersonalAccessTokenId -> now: Instant -> correlationId: CorrelationId -> Task<Result<PersonalAccessTokenSummary, GraceError>>

        /// Validates token before the operation continues.
        abstract member ValidateToken:
            tokenId: PersonalAccessTokenId -> secret: byte[] -> now: Instant -> correlationId: CorrelationId -> Task<PersonalAccessTokenValidationResult option>
