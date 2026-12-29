namespace Grace.Shared.Validation

open Grace.Shared.Resources.Text
open Grace.Shared.Resources.Utilities
open System

/// Contains errors helpers.
module Errors =

    // Marker interface + compile-time constraint
    /// Represents i error discriminated union.
    type IErrorDiscriminatedUnion =
        interface
        end

    /// Represents branch error.
    type BranchError =
        | AssignIsDisabled
        | BranchAlreadyExists
        | BranchDoesNotExist
        | BranchIdDoesNotExist
        | BranchIdIsRequired
        | BranchIsNotBasedOnLatestPromotion
        | BranchNameAlreadyExists
        | BranchNameIsRequired
        | CannotDeleteBranchesWithChildrenWithoutReassigningChildren
        | CannotSpecifyBothForceAndReassignChildBranches
        | CheckpointIsDisabled
        | CommitIsDisabled
        | ContributorOwnedWorkIsNotEnabled
        | DuplicateCorrelationId
        | EitherBranchIdOrBranchNameRequired
        | EitherDirectoryVersionIdOrSha256HashRequired
        | EitherToBranchIdOrToBranchNameIsRequired
        | ExternalIsDisabled
        | FailedWhileApplyingEvent
        | InvalidBranchId
        | InvalidBranchName
        | InvalidPromotionMode
        | InvalidReferenceId
        | InvalidReferenceType
        | InvalidRepositoryId
        | InvalidBlake3Hash
        | InvalidSha256Hash
        | PromoteSourceAndBaseAreRequired
        | PromoteSourceIsNotAChild
        | PromoteSourceIsNotBasedOnSuppliedPromotion
        | PromotedWorkIsNotFromSuppliedBase
        | PromotionAlreadyExistsWithDifferentContent
        | PromotionIsDisabled
        | PromotionNotAvailableBecauseThereAreNoPromotableReferences
        | MessageIsRequired
        | ParentBranchDoesNotExist
        | ParentBranchDoesNotAllowPromotions
        | ReferenceIdDoesNotExist
        | ReferenceTypeMustBeProvided
        | SaveIsDisabled
        | StringIsTooLong
        | TagIsDisabled
        | ValueMustBePositive

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(branchError: BranchError) : string =
            match branchError with
            | AssignIsDisabled -> getLocalizedString StringResourceName.AssignIsDisabled
            | BranchAlreadyExists -> getLocalizedString StringResourceName.BranchAlreadyExists
            | BranchDoesNotExist -> getLocalizedString StringResourceName.BranchDoesNotExist
            | BranchIdDoesNotExist -> getLocalizedString StringResourceName.BranchIdDoesNotExist
            | BranchIdIsRequired -> getLocalizedString StringResourceName.BranchIdIsRequired
            | BranchIsNotBasedOnLatestPromotion -> getLocalizedString StringResourceName.BranchIsNotBasedOnLatestPromotion
            | BranchNameAlreadyExists -> getLocalizedString StringResourceName.BranchNameAlreadyExists
            | BranchNameIsRequired -> getLocalizedString StringResourceName.BranchNameIsRequired
            | CannotDeleteBranchesWithChildrenWithoutReassigningChildren ->
                "You cannot delete a branch with children. Use --reassign-child-branches to reassign them to another parent, or --force to delete all child branches."
            | CannotSpecifyBothForceAndReassignChildBranches ->
                "You cannot specify both --force and --reassign-child-branches. Use --force to delete child branches, or --reassign-child-branches to move them to a new parent."
            | CheckpointIsDisabled -> getLocalizedString StringResourceName.CheckpointIsDisabled
            | CommitIsDisabled -> getLocalizedString StringResourceName.CommitIsDisabled
            | ContributorOwnedWorkIsNotEnabled -> getLocalizedString StringResourceName.ContributorOwnedWorkIsNotEnabled
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherBranchIdOrBranchNameRequired -> getLocalizedString StringResourceName.EitherBranchIdOrBranchNameIsRequired
            | EitherDirectoryVersionIdOrSha256HashRequired -> getLocalizedString StringResourceName.EitherDirectoryVersionIdOrSha256HashRequired
            | EitherToBranchIdOrToBranchNameIsRequired -> getLocalizedString StringResourceName.EitherToBranchIdOrToBranchNameIsRequired
            | ExternalIsDisabled -> getLocalizedString StringResourceName.ExternalIsDisabled
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidBranchId -> getLocalizedString StringResourceName.InvalidBranchId
            | InvalidBranchName -> getLocalizedString StringResourceName.InvalidBranchName
            | InvalidPromotionMode ->
                let allowedModes = String.Join(", ", Grace.Types.Common.BranchPromotionMode.Names)
                $"The promotion mode is not valid. Allowed values: {allowedModes}."
            | InvalidReferenceId -> getLocalizedString StringResourceName.InvalidReferenceId
            | InvalidReferenceType -> getLocalizedString StringResourceName.InvalidReferenceType
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256Hash -> getLocalizedString StringResourceName.InvalidSha256Hash
            | PromoteSourceAndBaseAreRequired ->
                "Promote requires SourceBranchId, the child Branch whose work is promoted, and BasedOn, the receiving Branch's Promotion that work started from."
            | PromoteSourceIsNotAChild -> "The source Branch is not a child of the receiving Branch."
            | PromoteSourceIsNotBasedOnSuppliedPromotion -> "The source Branch is not based on the supplied BasedOn Promotion."
            | PromotedWorkIsNotFromSuppliedBase ->
                "The promoted root is not a Commit or Promotion the source Branch made since it was based on the supplied BasedOn Promotion."
            | PromotionAlreadyExistsWithDifferentContent -> "A Promotion with this ReferenceId already exists with a different root, message, or base."
            | PromotionIsDisabled -> getLocalizedString StringResourceName.PromotionIsDisabled
            | PromotionNotAvailableBecauseThereAreNoPromotableReferences ->
                getLocalizedString StringResourceName.PromotionNotAvailableBecauseThereAreNoPromotableReferences
            | MessageIsRequired -> getLocalizedString StringResourceName.MessageIsRequired
            | ParentBranchDoesNotExist -> getLocalizedString StringResourceName.ParentBranchDoesNotExist
            | ParentBranchDoesNotAllowPromotions -> getLocalizedString StringResourceName.ParentBranchDoesNotAllowPromotions
            | ReferenceIdDoesNotExist -> getLocalizedString StringResourceName.ReferenceIdDoesNotExist
            | ReferenceTypeMustBeProvided -> getLocalizedString StringResourceName.ReferenceTypeMustBeProvided
            | SaveIsDisabled -> getLocalizedString StringResourceName.SaveIsDisabled
            | StringIsTooLong -> getLocalizedString StringResourceName.StringIsTooLong
            | TagIsDisabled -> getLocalizedString StringResourceName.TagIsDisabled
            | ValueMustBePositive -> getLocalizedString StringResourceName.ValueMustBePositive

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(branchError: BranchError option) : string =
            match branchError with
            | Some error -> BranchError.getErrorMessage error
            | None -> String.Empty

    /// Represents config error.
    type ConfigError =
        | InvalidDirectoryPath

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(configError: ConfigError) : string =
            match configError with
            | InvalidDirectoryPath -> getLocalizedString StringResourceName.InvalidDirectoryPath

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(configError: ConfigError option) : string =
            match configError with
            | Some error -> ConfigError.getErrorMessage error
            | None -> String.Empty

    /// Represents version hash error.
    type VersionHashError =
        | Blake3HashIsRequired
        | InvalidBlake3Hash
        | InvalidSha256VersionHash

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(versionHashError: VersionHashError) : string =
            match versionHashError with
            | Blake3HashIsRequired -> getLocalizedString StringResourceName.Blake3HashIsRequired
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256VersionHash -> getLocalizedString StringResourceName.InvalidSha256VersionHash

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(versionHashError: VersionHashError option) : string =
            match versionHashError with
            | Some error -> VersionHashError.getErrorMessage error
            | None -> String.Empty

    /// Represents diff error.
    type DiffError =
        | DirectoryDoesNotExist
        | InvalidDirectoryVersionId
        | Blake3HashIsRequired
        | InvalidBlake3Hash
        | InvalidSha256Hash
        | Sha256HashIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(diffError: DiffError) : string =
            match diffError with
            | DirectoryDoesNotExist -> getLocalizedString StringResourceName.DirectoryDoesNotExist
            | InvalidDirectoryVersionId -> getLocalizedString StringResourceName.InvalidDirectoryVersionId
            | Blake3HashIsRequired -> getLocalizedString StringResourceName.Blake3HashIsRequired
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256Hash -> getLocalizedString StringResourceName.InvalidSha256Hash
            | Sha256HashIsRequired -> getLocalizedString StringResourceName.Sha256HashIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(diffError: DiffError option) : string =
            match diffError with
            | Some error -> DiffError.getErrorMessage error
            | None -> String.Empty

    /// Represents directory version error.
    type DirectoryVersionError =
        | DirectoryAlreadyExists
        | DirectoryDoesNotExist
        | FailedWhileApplyingEvent
        | FileNotFoundInObjectStorage
        | FileSha256HashDoesNotMatch
        | InvalidDirectoryVersionId
        | InvalidRepositoryId
        | InvalidBlake3Hash
        | InvalidSha256Hash
        | RelativePathMustNotBeEmpty
        | RepositoryDoesNotExist
        | Blake3HashIsRequired
        | Sha256HashIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(directoryError: DirectoryVersionError) : string =
            match directoryError with
            | DirectoryAlreadyExists -> getLocalizedString StringResourceName.DirectoryAlreadyExists
            | DirectoryDoesNotExist -> getLocalizedString StringResourceName.DirectoryDoesNotExist
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | FileNotFoundInObjectStorage -> getLocalizedString StringResourceName.FileNotFoundInObjectStorage
            | FileSha256HashDoesNotMatch -> getLocalizedString StringResourceName.FileSha256HashDoesNotMatch
            | InvalidDirectoryVersionId -> getLocalizedString StringResourceName.InvalidDirectoryVersionId
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256Hash -> getLocalizedString StringResourceName.InvalidSha256Hash
            | RelativePathMustNotBeEmpty -> getLocalizedString StringResourceName.RelativePathMustNotBeEmpty
            | RepositoryDoesNotExist -> getLocalizedString StringResourceName.RepositoryDoesNotExist
            | Blake3HashIsRequired -> getLocalizedString StringResourceName.Blake3HashIsRequired
            | Sha256HashIsRequired -> getLocalizedString StringResourceName.Sha256HashIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(directoryError: DirectoryVersionError option) : string =
            match directoryError with
            | Some error -> DirectoryVersionError.getErrorMessage error
            | None -> String.Empty

    /// Represents owner error.
    type OwnerError =
        | DeleteReasonIsRequired
        | DescriptionIsRequired
        | DescriptionIsTooLong
        | DuplicateCorrelationId
        | EitherOwnerIdOrOwnerNameRequired
        | FailedWhileApplyingEvent
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidOwnerType
        | InvalidSearchVisibility
        | OwnerContainsOrganizations
        | OwnerDoesNotExist
        | OwnerIdAlreadyExists
        | OwnerIdDoesNotExist
        | OwnerIdIsRequired
        | OwnerIsDeleted
        | OwnerIsNotDeleted
        | OwnerNameIsRequired
        | OwnerNameAlreadyExists
        | OwnerTypeIsRequired
        | SearchVisibilityIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(ownerError: OwnerError) : string =
            match ownerError with
            | DeleteReasonIsRequired -> getLocalizedString StringResourceName.DeleteReasonIsRequired
            | DescriptionIsRequired -> getLocalizedString StringResourceName.DescriptionIsRequired
            | DescriptionIsTooLong -> getLocalizedString StringResourceName.DescriptionIsTooLong
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherOwnerIdOrOwnerNameRequired -> getLocalizedString StringResourceName.EitherOwnerIdOrOwnerNameIsRequired
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidOwnerType -> getLocalizedString StringResourceName.InvalidOwnerType
            | InvalidSearchVisibility -> getLocalizedString StringResourceName.InvalidSearchVisibility
            | OwnerContainsOrganizations -> getLocalizedString StringResourceName.OwnerContainsOrganizations
            | OwnerDoesNotExist -> getLocalizedString StringResourceName.OwnerDoesNotExist
            | OwnerIdAlreadyExists -> getLocalizedString StringResourceName.OwnerIdAlreadyExists
            | OwnerIdDoesNotExist -> getLocalizedString StringResourceName.OwnerIdDoesNotExist
            | OwnerIdIsRequired -> getLocalizedString StringResourceName.OwnerIdIsRequired
            | OwnerIsDeleted -> getLocalizedString StringResourceName.OwnerIsDeleted
            | OwnerIsNotDeleted -> getLocalizedString StringResourceName.OwnerIsNotDeleted
            | OwnerNameAlreadyExists -> getLocalizedString StringResourceName.OwnerNameAlreadyExists
            | OwnerNameIsRequired -> getLocalizedString StringResourceName.OwnerNameIsRequired
            | OwnerTypeIsRequired -> getLocalizedString StringResourceName.OwnerTypeIsRequired
            | SearchVisibilityIsRequired -> getLocalizedString StringResourceName.SearchVisibilityIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(ownerError: OwnerError option) : string =
            match ownerError with
            | Some error -> OwnerError.getErrorMessage error
            | None -> String.Empty

    /// Represents organization error.
    type OrganizationError =
        | DeleteReasonIsRequired
        | DescriptionIsRequired
        | DescriptionIsTooLong
        | DuplicateCorrelationId
        | EitherOrganizationIdOrOrganizationNameRequired
        | FailedWhileApplyingEvent
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOrganizationType
        | InvalidSearchVisibility
        | OrganizationIdAlreadyExists
        | OrganizationNameAlreadyExists
        | OrganizationContainsRepositories
        | OrganizationIdDoesNotExist
        | OrganizationIdIsRequired
        | OrganizationIsDeleted
        | OrganizationIsNotDeleted
        | OrganizationNameIsRequired
        | SearchVisibilityIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(organizationError: OrganizationError) : string =
            match organizationError with
            | DeleteReasonIsRequired -> getLocalizedString StringResourceName.DeleteReasonIsRequired
            | DescriptionIsRequired -> getLocalizedString StringResourceName.DescriptionIsRequired
            | DescriptionIsTooLong -> getLocalizedString StringResourceName.DescriptionIsTooLong
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherOrganizationIdOrOrganizationNameRequired -> getLocalizedString StringResourceName.EitherOrganizationIdOrOrganizationNameIsRequired
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOrganizationType -> getLocalizedString StringResourceName.InvalidOrganizationType
            | InvalidSearchVisibility -> getLocalizedString StringResourceName.InvalidSearchVisibility
            | OrganizationIdAlreadyExists -> getLocalizedString StringResourceName.OrganizationIdAlreadyExists
            | OrganizationNameAlreadyExists -> getLocalizedString StringResourceName.OrganizationNameAlreadyExists
            | OrganizationContainsRepositories -> getLocalizedString StringResourceName.OrganizationContainsRepositories
            | OrganizationIdIsRequired -> getLocalizedString StringResourceName.OrganizationIdIsRequired
            | OrganizationIdDoesNotExist -> getLocalizedString StringResourceName.OrganizationIdDoesNotExist
            | OrganizationIsDeleted -> getLocalizedString StringResourceName.OrganizationIsDeleted
            | OrganizationIsNotDeleted -> getLocalizedString StringResourceName.OrganizationIsNotDeleted
            | OrganizationNameIsRequired -> getLocalizedString StringResourceName.OrganizationNameIsRequired
            | SearchVisibilityIsRequired -> getLocalizedString StringResourceName.SearchVisibilityIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(organizationError: OrganizationError option) : string =
            match organizationError with
            | Some error -> OrganizationError.getErrorMessage error
            | None -> String.Empty

    /// Represents reference error.
    type ReferenceError =
        | DuplicateCorrelationId
        | EitherDirectoryVersionIdOrSha256HashRequired
        | FailedWhileApplyingEvent
        | InvalidReferenceId
        | PromotionNotAvailableBecauseThereAreNoPromotableReferences
        | ReferenceAlreadyExists
        | ReferenceIdDoesNotExist

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(referenceError: ReferenceError) : string =
            match referenceError with
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherDirectoryVersionIdOrSha256HashRequired -> getLocalizedString StringResourceName.EitherDirectoryVersionIdOrSha256HashRequired
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidReferenceId -> getLocalizedString StringResourceName.InvalidReferenceId
            | PromotionNotAvailableBecauseThereAreNoPromotableReferences ->
                getLocalizedString StringResourceName.PromotionNotAvailableBecauseThereAreNoPromotableReferences
            | ReferenceAlreadyExists -> getLocalizedString StringResourceName.ReferenceAlreadyExists
            | ReferenceIdDoesNotExist -> getLocalizedString StringResourceName.ReferenceIdDoesNotExist

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(branchError: ReferenceError option) : string =
            match branchError with
            | Some error -> ReferenceError.getErrorMessage error
            | None -> String.Empty

    /// Represents repository error.
    type RepositoryError =
        | BranchIdsAreRequired
        | DeleteReasonIsRequired
        | DescriptionIsRequired
        | DescriptionIsTooLong
        | DuplicateCorrelationId
        | EitherRepositoryIdOrRepositoryNameRequired
        | FailedCreatingEmptyDirectoryVersion
        | FailedCreatingInitialBranch
        | FailedCreatingInitialPromotion
        | FailedWhileApplyingEvent
        | InvalidCheckpointDaysValue
        | InvalidConflictResolutionPolicy
        | InvalidDiffCacheDaysValue
        | InvalidDirectory
        | InvalidDirectoryVersionCacheDaysValue
        | InvalidLogicalDeleteDaysValue
        | InvalidMaxCountValue
        | InvalidNewName
        | InvalidOrganizationId
        | InvalidOwnerId
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidRepositoryStatus
        | InvalidSaveDaysValue
        | InvalidServerApiVersion
        | InvalidVisibilityValue
        | ReferenceIdsAreRequired
        | RepositoryContainsBranches
        | RepositoryNameIsRequired
        | RepositoryIdDoesNotExist
        | RepositoryIdAlreadyExists
        | RepositoryIdIsRequired
        | RepositoryIsAlreadyInitialized
        | RepositoryIsDeleted
        | RepositoryIsNotDeleted
        | RepositoryNameAlreadyExists

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(repositoryError: RepositoryError) : string =
            match repositoryError with
            | BranchIdsAreRequired -> getLocalizedString StringResourceName.BranchIdsAreRequired
            | DescriptionIsRequired -> getLocalizedString StringResourceName.DescriptionIsRequired
            | DescriptionIsTooLong -> getLocalizedString StringResourceName.DescriptionIsTooLong
            | DeleteReasonIsRequired -> getLocalizedString StringResourceName.DeleteReasonIsRequired
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherRepositoryIdOrRepositoryNameRequired -> getLocalizedString StringResourceName.EitherRepositoryIdOrRepositoryNameIsRequired
            | FailedCreatingEmptyDirectoryVersion -> getLocalizedString StringResourceName.FailedCreatingEmptyDirectoryVersion
            | FailedCreatingInitialBranch -> getLocalizedString StringResourceName.FailedCreatingInitialBranch
            | FailedCreatingInitialPromotion -> getLocalizedString StringResourceName.FailedCreatingInitialPromotion
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidCheckpointDaysValue -> getLocalizedString StringResourceName.InvalidCheckpointDaysValue
            | InvalidConflictResolutionPolicy -> getLocalizedString StringResourceName.InvalidConflictResolutionPolicy
            | InvalidDiffCacheDaysValue -> getLocalizedString StringResourceName.InvalidDiffCacheDaysValue
            | InvalidDirectory -> getLocalizedString StringResourceName.InvalidDirectoryPath
            | InvalidDirectoryVersionCacheDaysValue -> getLocalizedString StringResourceName.InvalidDirectoryVersionCacheDaysValue
            | InvalidLogicalDeleteDaysValue -> getLocalizedString StringResourceName.InvalidLogicalDeleteDaysValue
            | InvalidMaxCountValue -> getLocalizedString StringResourceName.InvalidMaxCountValue
            | InvalidNewName -> getLocalizedString StringResourceName.InvalidNewName
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
            | InvalidRepositoryStatus -> getLocalizedString StringResourceName.InvalidRepositoryStatus
            | InvalidSaveDaysValue -> getLocalizedString StringResourceName.InvalidSaveDaysValue
            | InvalidServerApiVersion -> getLocalizedString StringResourceName.InvalidServerApiVersion
            | InvalidVisibilityValue -> getLocalizedString StringResourceName.InvalidVisibilityValue
            | ReferenceIdsAreRequired -> getLocalizedString StringResourceName.ReferenceIdsAreRequired
            | RepositoryContainsBranches -> getLocalizedString StringResourceName.RepositoryContainsBranches
            | RepositoryIdAlreadyExists -> getLocalizedString StringResourceName.RepositoryIdAlreadyExists
            | RepositoryIdDoesNotExist -> getLocalizedString StringResourceName.RepositoryIdDoesNotExist
            | RepositoryIdIsRequired -> getLocalizedString StringResourceName.RepositoryIdIsRequired
            | RepositoryIsAlreadyInitialized -> getLocalizedString StringResourceName.RepositoryIsAlreadyInitialized
            | RepositoryIsDeleted -> getLocalizedString StringResourceName.RepositoryIsDeleted
            | RepositoryIsNotDeleted -> getLocalizedString StringResourceName.RepositoryIsNotDeleted
            | RepositoryNameIsRequired -> getLocalizedString StringResourceName.RepositoryNameIsRequired
            | RepositoryNameAlreadyExists -> getLocalizedString StringResourceName.RepositoryNameAlreadyExists


        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(repositoryError: RepositoryError option) : string =
            match repositoryError with
            | Some error -> RepositoryError.getErrorMessage error
            | None -> String.Empty

    /// Represents storage error.
    type StorageError =
        | FailedCommunicatingWithObjectStorage
        | FailedToGetUploadUrls
        | FailedUploadingFilesToObjectStorage
        | FilesMustNotBeEmpty
        | NotImplemented
        | ObjectStorageException
        | UnknownObjectStorageProvider

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(storageError: StorageError) : string =
            match storageError with
            | FailedCommunicatingWithObjectStorage -> getLocalizedString StringResourceName.FailedCommunicatingWithObjectStorage
            | FailedToGetUploadUrls -> getLocalizedString StringResourceName.FailedToGetUploadUrls
            | FailedUploadingFilesToObjectStorage -> getLocalizedString StringResourceName.FailedUploadingFilesToObjectStorage
            | FilesMustNotBeEmpty -> getLocalizedString StringResourceName.FilesMustNotBeEmpty
            | NotImplemented -> getLocalizedString StringResourceName.NotImplemented
            | ObjectStorageException -> getLocalizedString StringResourceName.ObjectStorageException
            | UnknownObjectStorageProvider -> getLocalizedString StringResourceName.UnknownObjectStorageProvider

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(storageError: StorageError option) : string =
            match storageError with
            | Some error -> StorageError.getErrorMessage error
            | None -> String.Empty

    /// Represents work item error.
    type WorkItemError =
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | WorkItemAlreadyExists
        | WorkItemDoesNotExist
        | InvalidCommentId
        | CommentCreatorUserIdRequired
        | CommentIdAlreadyUsed
        | CorrectedCommentDoesNotExist
        | InvalidWorkItemId
        | InvalidWorkItemNumber
        | InvalidReferenceId
        | InvalidArtifactId
        | InvalidArtifactType
        | InvalidPromotionSetId
        | InvalidStatus

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(workItemError: WorkItemError) : string =
            match workItemError with
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the work item event."
            | WorkItemAlreadyExists -> "A work item with this ID already exists."
            | WorkItemDoesNotExist -> "The specified work item does not exist."
            | InvalidCommentId -> "The comment ID is invalid."
            | CommentCreatorUserIdRequired -> "Adding a comment requires an authenticated Grace user ID."
            | CommentIdAlreadyUsed -> "This comment ID is already used on the work item. Only its creator can retry it, with the same content."
            | CorrectedCommentDoesNotExist -> "The comment to correct does not exist on this work item."
            | InvalidWorkItemId -> "The work item ID is invalid."
            | InvalidWorkItemNumber -> "The work item number is invalid. Use a positive integer."
            | InvalidReferenceId -> "The reference ID is invalid."
            | InvalidArtifactId -> "The artifact ID is invalid."
            | InvalidArtifactType -> "The artifact type is invalid."
            | InvalidPromotionSetId -> "The promotion set ID is invalid."
            | InvalidStatus -> "The work item status is invalid."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(workItemError: WorkItemError option) : string =
            match workItemError with
            | Some error -> WorkItemError.getErrorMessage error
            | None -> String.Empty

    /// Represents policy error.
    type PolicyError =
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | PolicySnapshotAlreadyExists
        | PolicySnapshotDoesNotExist
        | InvalidTargetBranchId
        | InvalidPolicySnapshotId

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(policyError: PolicyError) : string =
            match policyError with
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the policy event."
            | PolicySnapshotAlreadyExists -> "The policy snapshot already exists."
            | PolicySnapshotDoesNotExist -> "The policy snapshot does not exist."
            | InvalidTargetBranchId -> "The target branch ID is invalid."
            | InvalidPolicySnapshotId -> "The policy snapshot ID is invalid."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(policyError: PolicyError option) : string =
            match policyError with
            | Some error -> PolicyError.getErrorMessage error
            | None -> String.Empty

    /// Represents review error.
    type ReviewError =
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | ReviewNotesDoesNotExist
        | FindingDoesNotExist
        | InvalidPromotionSetId
        | InvalidFindingId
        | InvalidReferenceId
        | InvalidPolicySnapshotId
        | InvalidResolutionState

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(reviewError: ReviewError) : string =
            match reviewError with
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the review event."
            | ReviewNotesDoesNotExist -> "The review notes do not exist."
            | FindingDoesNotExist -> "The specified finding does not exist."
            | InvalidPromotionSetId -> "The promotion set ID is invalid."
            | InvalidFindingId -> "The finding ID is invalid."
            | InvalidReferenceId -> "The reference ID is invalid."
            | InvalidPolicySnapshotId -> "The policy snapshot ID is invalid."
            | InvalidResolutionState -> "The resolution state is invalid."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(reviewError: ReviewError option) : string =
            match reviewError with
            | Some error -> ReviewError.getErrorMessage error
            | None -> String.Empty

    /// Represents queue error.
    type QueueError =
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | QueueAlreadyInitialized
        | QueueNotInitialized
        | PromotionSetNotInQueue
        | InvalidTargetBranchId
        | InvalidPromotionSetId
        | InvalidPolicySnapshotId

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(queueError: QueueError) : string =
            match queueError with
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the queue event."
            | QueueAlreadyInitialized -> "The promotion queue is already initialized."
            | QueueNotInitialized -> "The promotion queue has not been initialized."
            | PromotionSetNotInQueue -> "The specified promotion set is not in the queue."
            | InvalidTargetBranchId -> "The target branch ID is invalid."
            | InvalidPromotionSetId -> "The promotion set ID is invalid."
            | InvalidPolicySnapshotId -> "The policy snapshot ID is invalid."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(queueError: QueueError option) : string =
            match queueError with
            | Some error -> QueueError.getErrorMessage error
            | None -> String.Empty

    /// Represents validation set error.
    type ValidationSetError =
        | ValidationSetDoesNotExist
        | InvalidValidationSetId
        | InvalidTargetBranchId
        | ValidationSetRulesRequired
        | ValidationDefinitionsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(validationSetError: ValidationSetError) : string =
            match validationSetError with
            | ValidationSetDoesNotExist -> "The validation set does not exist."
            | InvalidValidationSetId -> "The validation set ID is invalid."
            | InvalidTargetBranchId -> "The target branch ID is invalid."
            | ValidationSetRulesRequired -> "A validation set must include at least one rule."
            | ValidationDefinitionsRequired -> "A validation set must include at least one validation definition."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(validationSetError: ValidationSetError option) : string =
            match validationSetError with
            | Some error -> ValidationSetError.getErrorMessage error
            | None -> String.Empty

    /// Represents validation result error.
    type ValidationResultError =
        | FailedWhileApplyingEvent
        | InvalidValidationResultId
        | InvalidValidationSetId
        | InvalidPromotionSetId
        | InvalidPromotionSetStepId
        | InvalidValidationStatus
        | ValidationNameRequired
        | ValidationVersionRequired
        | InvalidArtifactId
        | StepsComputationAttemptRequired
        | InvalidStepsComputationAttempt

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(validationResultError: ValidationResultError) : string =
            match validationResultError with
            | FailedWhileApplyingEvent -> "An error occurred while processing the validation result event."
            | InvalidValidationResultId -> "The validation result ID is invalid."
            | InvalidValidationSetId -> "The validation set ID is invalid."
            | InvalidPromotionSetId -> "The promotion set ID is invalid."
            | InvalidPromotionSetStepId -> "The promotion set step ID is invalid."
            | InvalidValidationStatus -> "The validation status is invalid."
            | ValidationNameRequired -> "ValidationName is required."
            | ValidationVersionRequired -> "ValidationVersion is required."
            | InvalidArtifactId -> "One or more artifact IDs are invalid."
            | StepsComputationAttemptRequired -> "StepsComputationAttempt is required when PromotionSetId is provided."
            | InvalidStepsComputationAttempt -> "StepsComputationAttempt must be greater than zero."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(validationResultError: ValidationResultError option) : string =
            match validationResultError with
            | Some error -> ValidationResultError.getErrorMessage error
            | None -> String.Empty

    /// Represents artifact error.
    type ArtifactError =
        | ArtifactDoesNotExist
        | InvalidArtifactId
        | InvalidArtifactType
        | InvalidMimeType
        | InvalidSize
        | InvalidWorkItemId
        | InvalidOwnerId
        | InvalidOrganizationId
        | InvalidRepositoryId

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(artifactError: ArtifactError) : string =
            match artifactError with
            | ArtifactDoesNotExist -> "The artifact does not exist."
            | InvalidArtifactId -> "The artifact ID is invalid."
            | InvalidArtifactType -> "The artifact type is invalid."
            | InvalidMimeType -> "The mime type is invalid."
            | InvalidSize -> "Artifact size must be zero or greater."
            | InvalidWorkItemId -> "The work item ID is invalid."
            | InvalidOwnerId -> "The owner ID is invalid."
            | InvalidOrganizationId -> "The organization ID is invalid."
            | InvalidRepositoryId -> "The repository ID is invalid."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(artifactError: ArtifactError option) : string =
            match artifactError with
            | Some error -> ArtifactError.getErrorMessage error
            | None -> String.Empty

    /// Represents test error.
    type TestError =
        | TestFailed

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(testError: TestError) : string =
            match testError with
            | TestFailed -> getLocalizedString StringResourceName.TestFailed

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(testError: TestError option) : string =
            match testError with
            | Some error -> TestError.getErrorMessage error
            | None -> String.Empty

    /// Represents reminder error.
    type ReminderError =
        | InvalidReminderDueFilter of filterName: string * value: string
        | InvalidReminderDuration
        | InvalidReminderTime
        | InvalidReminderType
        | ReminderActorIdIsRequired
        | ReminderActorNameIsRequired
        | ReminderIdIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(reminderError: ReminderError) : string =
            match reminderError with
            | InvalidReminderDueFilter (filterName, value) -> $"Invalid {filterName} time: '{value}'. Use ISO8601 format, like 2026-12-26T10:15:05Z."
            | InvalidReminderDuration -> "Invalid reminder duration. Use formats like '+15m', '+1h', '+1d'."
            | InvalidReminderTime -> "Invalid reminder time. Use ISO8601 format."
            | InvalidReminderType -> "Invalid reminder type. Valid types: Maintenance, PhysicalDeletion, DeleteCachedState, DeleteZipFile."
            | ReminderActorIdIsRequired -> "Actor ID is required for creating a reminder."
            | ReminderActorNameIsRequired -> "Actor name is required for creating a reminder."
            | ReminderIdIsRequired -> "Reminder ID is required."

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(reminderError: ReminderError option) : string =
            match reminderError with
            | Some error -> ReminderError.getErrorMessage error
            | None -> String.Empty

    /// Given an error object, returns the corresponding error message string.
    let getErrorMessage<'T when 'T :> IErrorDiscriminatedUnion> (error: 'T) : string =
        match box error with
        | :? BranchError as branchError -> BranchError.getErrorMessage branchError
        | :? ConfigError as configError -> ConfigError.getErrorMessage configError
        | :? DiffError as diffError -> DiffError.getErrorMessage diffError
        | :? DirectoryVersionError as directoryVersionError -> DirectoryVersionError.getErrorMessage directoryVersionError
        | :? OwnerError as ownerError -> OwnerError.getErrorMessage ownerError
        | :? OrganizationError as organizationError -> OrganizationError.getErrorMessage organizationError
        | :? ReferenceError as referenceError -> ReferenceError.getErrorMessage referenceError
        | :? ReminderError as reminderError -> ReminderError.getErrorMessage reminderError
        | :? RepositoryError as repositoryError -> RepositoryError.getErrorMessage repositoryError
        | :? StorageError as storageError -> StorageError.getErrorMessage storageError
        | :? TestError as testError -> TestError.getErrorMessage testError
        | :? WorkItemError as workItemError -> WorkItemError.getErrorMessage workItemError
        | :? PolicyError as policyError -> PolicyError.getErrorMessage policyError
        | :? ReviewError as reviewError -> ReviewError.getErrorMessage reviewError
        | :? QueueError as queueError -> QueueError.getErrorMessage queueError
        | :? VersionHashError as versionHashError -> VersionHashError.getErrorMessage versionHashError
        | :? ValidationSetError as validationSetError -> ValidationSetError.getErrorMessage validationSetError
        | :? ValidationResultError as validationResultError -> ValidationResultError.getErrorMessage validationResultError
        | :? ArtifactError as artifactError -> ArtifactError.getErrorMessage artifactError
        | _ -> String.Empty

    /// Given an optional error object, returns the corresponding error message string, or an empty string if None.
    let getErrorOptionMessage<'T when 'T :> IErrorDiscriminatedUnion> (error: 'T option) : string =
        match error with
        | Some err -> getErrorMessage err
        | None -> String.Empty
