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
        | BranchesCouldNotBeRead
        | CannotDeleteBranchesWithChildrenWithoutReassigningChildren
        | CannotSpecifyBothForceAndReassignChildBranches
        | CheckpointIsDisabled
        | CommitIsDisabled
        | ContributorOwnedWorkIsNotEnabled
        | DuplicateCorrelationId
        | EitherBranchIdOrBranchNameRequired
        | EitherDirectoryVersionIdOrSha256HashRequired
        | EitherOrganizationIdOrOrganizationNameRequired
        | EitherOwnerIdOrOwnerNameRequired
        | EitherRepositoryIdOrRepositoryNameIsRequired
        | EitherToBranchIdOrToBranchNameIsRequired
        | ExternalIsDisabled
        | FailedToAddReference
        | FailedToRetrieveBranch
        | FailedWhileApplyingEvent
        | IndexFileNotFound
        | InvalidBranchId
        | InvalidBranchName
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidPromotionMode
        | InvalidReferenceId
        | InvalidReferenceType
        | InvalidRepositoryId
        | InvalidRepositoryName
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
        | NewParentIsBranchOrDescendant
        | ObjectCacheFileNotFound
        | OrganizationDoesNotExist
        | OwnerDoesNotExist
        | ParentBranchDoesNotExist
        | ParentBranchDoesNotAllowPromotions
        | ParentBranchesFormALoop
        | ReferenceIdDoesNotExist
        | ReferenceTypeMustBeProvided
        | RepositoryDoesNotExist
        | SaveIsDisabled
        | Sha256HashDoesNotExist
        | Sha256HashIsRequired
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
            | BranchesCouldNotBeRead -> "Grace couldn't read this Repository's Branches. Try again."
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
            | EitherOrganizationIdOrOrganizationNameRequired -> getLocalizedString StringResourceName.EitherOrganizationIdOrOrganizationNameIsRequired
            | EitherOwnerIdOrOwnerNameRequired -> getLocalizedString StringResourceName.EitherOwnerIdOrOwnerNameIsRequired
            | EitherRepositoryIdOrRepositoryNameIsRequired -> getLocalizedString StringResourceName.EitherRepositoryIdOrRepositoryNameIsRequired
            | EitherToBranchIdOrToBranchNameIsRequired -> getLocalizedString StringResourceName.EitherToBranchIdOrToBranchNameIsRequired
            | ExternalIsDisabled -> getLocalizedString StringResourceName.ExternalIsDisabled
            | FailedToAddReference -> getLocalizedString StringResourceName.FailedToAddReference
            | FailedToRetrieveBranch -> getLocalizedString StringResourceName.FailedToRetrieveBranch
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | IndexFileNotFound -> getLocalizedString StringResourceName.IndexFileNotFound
            | InvalidBranchId -> getLocalizedString StringResourceName.InvalidBranchId
            | InvalidBranchName -> getLocalizedString StringResourceName.InvalidBranchName
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidPromotionMode ->
                let allowedModes = String.Join(", ", Grace.Types.Common.BranchPromotionMode.Names)
                $"The promotion mode is not valid. Allowed values: {allowedModes}."
            | InvalidReferenceId -> getLocalizedString StringResourceName.InvalidReferenceId
            | InvalidReferenceType -> getLocalizedString StringResourceName.InvalidReferenceType
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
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
            | NewParentIsBranchOrDescendant -> "A Branch can't become a child of itself or of a Branch under it."
            | ParentBranchesFormALoop -> "This Branch's parents form a loop that leads back to it. Move it to another parent, then delete it."
            | ObjectCacheFileNotFound -> getLocalizedString StringResourceName.ObjectCacheFileNotFound
            | OrganizationDoesNotExist -> getLocalizedString StringResourceName.OrganizationDoesNotExist
            | OwnerDoesNotExist -> getLocalizedString StringResourceName.OwnerDoesNotExist
            | ParentBranchDoesNotExist -> getLocalizedString StringResourceName.ParentBranchDoesNotExist
            | ParentBranchDoesNotAllowPromotions -> getLocalizedString StringResourceName.ParentBranchDoesNotAllowPromotions
            | ReferenceIdDoesNotExist -> getLocalizedString StringResourceName.ReferenceIdDoesNotExist
            | ReferenceTypeMustBeProvided -> getLocalizedString StringResourceName.ReferenceTypeMustBeProvided
            | RepositoryDoesNotExist -> getLocalizedString StringResourceName.RepositoryDoesNotExist
            | SaveIsDisabled -> getLocalizedString StringResourceName.SaveIsDisabled
            | Sha256HashDoesNotExist -> getLocalizedString StringResourceName.Sha256HashDoesNotExist
            | Sha256HashIsRequired -> getLocalizedString StringResourceName.Sha256HashIsRequired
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
        | Sha256VersionHashIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(versionHashError: VersionHashError) : string =
            match versionHashError with
            | Blake3HashIsRequired -> getLocalizedString StringResourceName.Blake3HashIsRequired
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256VersionHash -> getLocalizedString StringResourceName.InvalidSha256VersionHash
            | Sha256VersionHashIsRequired -> getLocalizedString StringResourceName.Sha256VersionHashIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(versionHashError: VersionHashError option) : string =
            match versionHashError with
            | Some error -> VersionHashError.getErrorMessage error
            | None -> String.Empty

    /// Represents connect error.
    type ConnectError =
        | RepositoryDoesNotExist
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidOrganizationId
        | InvalidOrganizationName

    /// Represents diff error.
    type DiffError =
        | DirectoryDoesNotExist
        | InvalidDirectoryVersionId
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidRepositoryId
        | InvalidRepositoryName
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
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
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
        | DirectorySha256HashAlreadyExists
        | FailedWhileApplyingEvent
        | FileNotFoundInObjectStorage
        | FileSha256HashDoesNotMatch
        | IndexFileNotFound
        | InvalidDirectoryVersionId
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidBlake3Hash
        | InvalidSha256Hash
        | InvalidSize
        | ObjectCacheFileNotFound
        | RelativePathMustNotBeEmpty
        | RepositoryDoesNotExist
        | Blake3HashIsRequired
        | Sha256HashIsRequired
        | Sha256HashDoesNotMatch

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(directoryError: DirectoryVersionError) : string =
            match directoryError with
            | DirectoryAlreadyExists -> getLocalizedString StringResourceName.DirectoryAlreadyExists
            | DirectoryDoesNotExist -> getLocalizedString StringResourceName.DirectoryDoesNotExist
            | DirectorySha256HashAlreadyExists -> getLocalizedString StringResourceName.DirectorySha256HashAlreadyExists
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | FileNotFoundInObjectStorage -> getLocalizedString StringResourceName.FileNotFoundInObjectStorage
            | FileSha256HashDoesNotMatch -> getLocalizedString StringResourceName.FileSha256HashDoesNotMatch
            | IndexFileNotFound -> getLocalizedString StringResourceName.IndexFileNotFound
            | InvalidDirectoryVersionId -> getLocalizedString StringResourceName.InvalidDirectoryVersionId
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
            | InvalidBlake3Hash -> getLocalizedString StringResourceName.InvalidBlake3Hash
            | InvalidSha256Hash -> getLocalizedString StringResourceName.InvalidSha256Hash
            | InvalidSize -> getLocalizedString StringResourceName.InvalidSize
            | ObjectCacheFileNotFound -> getLocalizedString StringResourceName.ObjectCacheFileNotFound
            | RelativePathMustNotBeEmpty -> getLocalizedString StringResourceName.RelativePathMustNotBeEmpty
            | RepositoryDoesNotExist -> getLocalizedString StringResourceName.RepositoryDoesNotExist
            | Blake3HashIsRequired -> getLocalizedString StringResourceName.Blake3HashIsRequired
            | Sha256HashIsRequired -> getLocalizedString StringResourceName.Sha256HashIsRequired
            | Sha256HashDoesNotMatch -> getLocalizedString StringResourceName.Sha256HashDoesNotMatch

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
        | FailedWhileSavingEvent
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
            | FailedWhileSavingEvent -> getLocalizedString StringResourceName.FailedWhileSavingEvent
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
        | EitherOwnerIdOrOwnerNameRequired
        | ExceptionCaught
        | FailedWhileApplyingEvent
        | FailedWhileSavingEvent
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOrganizationType
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidSearchVisibility
        | OrganizationIdAlreadyExists
        | OrganizationNameAlreadyExists
        | OrganizationContainsRepositories
        | OrganizationDoesNotExist
        | OrganizationIdDoesNotExist
        | OrganizationIdIsRequired
        | OrganizationIsDeleted
        | OrganizationIsNotDeleted
        | OrganizationNameIsRequired
        | OrganizationTypeIsRequired
        | OwnerDoesNotExist
        | OwnerIdIsRequired
        | RepositoryNameIsRequired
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
            | EitherOwnerIdOrOwnerNameRequired -> getLocalizedString StringResourceName.EitherOwnerIdOrOwnerNameIsRequired
            | ExceptionCaught -> getLocalizedString StringResourceName.ExceptionCaught
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | FailedWhileSavingEvent -> getLocalizedString StringResourceName.FailedWhileSavingEvent
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOrganizationType -> getLocalizedString StringResourceName.InvalidOrganizationType
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
            | InvalidSearchVisibility -> getLocalizedString StringResourceName.InvalidSearchVisibility
            | OrganizationIdAlreadyExists -> getLocalizedString StringResourceName.OrganizationIdAlreadyExists
            | OrganizationNameAlreadyExists -> getLocalizedString StringResourceName.OrganizationNameAlreadyExists
            | OrganizationContainsRepositories -> getLocalizedString StringResourceName.OrganizationContainsRepositories
            | OrganizationDoesNotExist -> getLocalizedString StringResourceName.OrganizationDoesNotExist
            | OrganizationIdIsRequired -> getLocalizedString StringResourceName.OrganizationIdIsRequired
            | OrganizationIdDoesNotExist -> getLocalizedString StringResourceName.OrganizationIdDoesNotExist
            | OrganizationIsDeleted -> getLocalizedString StringResourceName.OrganizationIsDeleted
            | OrganizationIsNotDeleted -> getLocalizedString StringResourceName.OrganizationIsNotDeleted
            | OrganizationNameIsRequired -> getLocalizedString StringResourceName.OrganizationNameIsRequired
            | OrganizationTypeIsRequired -> getLocalizedString StringResourceName.OrganizationTypeIsRequired
            | OwnerDoesNotExist -> getLocalizedString StringResourceName.OwnerDoesNotExist
            | OwnerIdIsRequired -> getLocalizedString StringResourceName.OwnerIdIsRequired
            | RepositoryNameIsRequired -> getLocalizedString StringResourceName.RepositoryNameIsRequired
            | SearchVisibilityIsRequired -> getLocalizedString StringResourceName.SearchVisibilityIsRequired

        /// Maps an optional validation error to a user-facing message, returning an empty string when no error is present.
        static member getErrorMessage(organizationError: OrganizationError option) : string =
            match organizationError with
            | Some error -> OrganizationError.getErrorMessage error
            | None -> String.Empty

    /// Represents reference error.
    type ReferenceError =
        | AssignIsDisabled
        | BranchDoesNotExist
        | BranchIdDoesNotExist
        | CheckpointIsDisabled
        | CommitIsDisabled
        | DuplicateCorrelationId
        | EitherBranchIdOrBranchNameRequired
        | EitherDirectoryVersionIdOrSha256HashRequired
        | EitherOrganizationIdOrOrganizationNameRequired
        | EitherOwnerIdOrOwnerNameRequired
        | EitherRepositoryIdOrRepositoryNameIsRequired
        | EitherToBranchIdOrToBranchNameIsRequired
        | ExternalIsDisabled
        | FailedToRetrieveBranch
        | FailedWhileApplyingEvent
        | IndexFileNotFound
        | InvalidBranchId
        | InvalidBranchName
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidReferenceId
        | InvalidReferenceType
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidSha256Hash
        | PromotionIsDisabled
        | PromotionNotAvailableBecauseThereAreNoPromotableReferences
        | MessageIsRequired
        | ObjectCacheFileNotFound
        | OrganizationDoesNotExist
        | OwnerDoesNotExist
        | ParentBranchDoesNotExist
        | ReferenceAlreadyExists
        | ReferenceIdDoesNotExist
        | ReferenceTypeMustBeProvided
        | RepositoryDoesNotExist
        | SaveIsDisabled
        | Sha256HashDoesNotExist
        | Sha256HashIsRequired
        | StringIsTooLong
        | TagIsDisabled
        | ValueMustBePositive

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(referenceError: ReferenceError) : string =
            match referenceError with
            | AssignIsDisabled -> getLocalizedString StringResourceName.AssignIsDisabled
            | BranchDoesNotExist -> getLocalizedString StringResourceName.BranchDoesNotExist
            | BranchIdDoesNotExist -> getLocalizedString StringResourceName.BranchIdDoesNotExist
            | CheckpointIsDisabled -> getLocalizedString StringResourceName.CheckpointIsDisabled
            | CommitIsDisabled -> getLocalizedString StringResourceName.CommitIsDisabled
            | DuplicateCorrelationId -> getLocalizedString StringResourceName.DuplicateCorrelationId
            | EitherBranchIdOrBranchNameRequired -> getLocalizedString StringResourceName.EitherBranchIdOrBranchNameIsRequired
            | EitherDirectoryVersionIdOrSha256HashRequired -> getLocalizedString StringResourceName.EitherDirectoryVersionIdOrSha256HashRequired
            | EitherOrganizationIdOrOrganizationNameRequired -> getLocalizedString StringResourceName.EitherOrganizationIdOrOrganizationNameIsRequired
            | EitherOwnerIdOrOwnerNameRequired -> getLocalizedString StringResourceName.EitherOwnerIdOrOwnerNameIsRequired
            | EitherRepositoryIdOrRepositoryNameIsRequired -> getLocalizedString StringResourceName.EitherRepositoryIdOrRepositoryNameIsRequired
            | EitherToBranchIdOrToBranchNameIsRequired -> getLocalizedString StringResourceName.EitherToBranchIdOrToBranchNameIsRequired
            | ExternalIsDisabled -> getLocalizedString StringResourceName.ExternalIsDisabled
            | FailedToRetrieveBranch -> getLocalizedString StringResourceName.FailedToRetrieveBranch
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | IndexFileNotFound -> getLocalizedString StringResourceName.IndexFileNotFound
            | InvalidBranchId -> getLocalizedString StringResourceName.InvalidBranchId
            | InvalidBranchName -> getLocalizedString StringResourceName.InvalidBranchName
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidReferenceId -> getLocalizedString StringResourceName.InvalidReferenceId
            | InvalidReferenceType -> getLocalizedString StringResourceName.InvalidReferenceType
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
            | InvalidSha256Hash -> getLocalizedString StringResourceName.InvalidSha256Hash
            | PromotionIsDisabled -> getLocalizedString StringResourceName.PromotionIsDisabled
            | PromotionNotAvailableBecauseThereAreNoPromotableReferences ->
                getLocalizedString StringResourceName.PromotionNotAvailableBecauseThereAreNoPromotableReferences
            | MessageIsRequired -> getLocalizedString StringResourceName.MessageIsRequired
            | ObjectCacheFileNotFound -> getLocalizedString StringResourceName.ObjectCacheFileNotFound
            | OrganizationDoesNotExist -> getLocalizedString StringResourceName.OrganizationDoesNotExist
            | OwnerDoesNotExist -> getLocalizedString StringResourceName.OwnerDoesNotExist
            | ParentBranchDoesNotExist -> getLocalizedString StringResourceName.ParentBranchDoesNotExist
            | ReferenceAlreadyExists -> getLocalizedString StringResourceName.ReferenceAlreadyExists
            | ReferenceIdDoesNotExist -> getLocalizedString StringResourceName.ReferenceIdDoesNotExist
            | ReferenceTypeMustBeProvided -> getLocalizedString StringResourceName.ReferenceTypeMustBeProvided
            | RepositoryDoesNotExist -> getLocalizedString StringResourceName.RepositoryDoesNotExist
            | SaveIsDisabled -> getLocalizedString StringResourceName.SaveIsDisabled
            | Sha256HashDoesNotExist -> getLocalizedString StringResourceName.Sha256HashDoesNotExist
            | Sha256HashIsRequired -> getLocalizedString StringResourceName.Sha256HashIsRequired
            | StringIsTooLong -> getLocalizedString StringResourceName.StringIsTooLong
            | TagIsDisabled -> getLocalizedString StringResourceName.TagIsDisabled
            | ValueMustBePositive -> getLocalizedString StringResourceName.ValueMustBePositive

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
        | EitherOrganizationIdOrOrganizationNameRequired
        | EitherOwnerIdOrOwnerNameRequired
        | EitherRepositoryIdOrRepositoryNameRequired
        | FailedCreatingEmptyDirectoryVersion
        | FailedCreatingInitialBranch
        | FailedCreatingInitialPromotion
        | FailedRebasingInitialBranch
        | FailedWhileSavingEvent
        | FailedWhileApplyingEvent
        | InvalidCheckpointDaysValue
        | InvalidConflictResolutionPolicy
        | InvalidDiffCacheDaysValue
        | InvalidDirectory
        | InvalidDirectoryVersionCacheDaysValue
        | InvalidLogicalDeleteDaysValue
        | InvalidMaxCountValue
        | InvalidNewName
        | InvalidObjectStorageProvider
        | InvalidOrganizationId
        | InvalidOrganizationName
        | InvalidOwnerId
        | InvalidOwnerName
        | InvalidRepositoryId
        | InvalidRepositoryName
        | InvalidRepositoryStatus
        | InvalidSaveDaysValue
        | InvalidServerApiVersion
        | InvalidVisibilityValue
        | OrganizationIdIsRequired
        | OrganizationDoesNotExist
        | OwnerDoesNotExist
        | ReferenceIdsAreRequired
        | RepositoryContainsBranches
        | RepositoryDoesNotExist
        | RepositoryNameIsRequired
        | RepositoryIdDoesNotExist
        | RepositoryIdAlreadyExists
        | RepositoryIdIsRequired
        | RepositoryIsAlreadyInitialized
        | RepositoryIsDeleted
        | RepositoryIsNotDeleted
        | RepositoryIsNotEmpty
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
            | EitherOrganizationIdOrOrganizationNameRequired -> getLocalizedString StringResourceName.EitherOrganizationIdOrOrganizationNameIsRequired
            | EitherOwnerIdOrOwnerNameRequired -> getLocalizedString StringResourceName.EitherOwnerIdOrOwnerNameIsRequired
            | EitherRepositoryIdOrRepositoryNameRequired -> getLocalizedString StringResourceName.EitherRepositoryIdOrRepositoryNameIsRequired
            | FailedCreatingEmptyDirectoryVersion -> getLocalizedString StringResourceName.FailedCreatingEmptyDirectoryVersion
            | FailedCreatingInitialBranch -> getLocalizedString StringResourceName.FailedCreatingInitialBranch
            | FailedCreatingInitialPromotion -> getLocalizedString StringResourceName.FailedCreatingInitialPromotion
            | FailedRebasingInitialBranch -> getLocalizedString StringResourceName.FailedRebasingInitialBranch
            | FailedWhileSavingEvent -> getLocalizedString StringResourceName.FailedWhileSavingEvent
            | FailedWhileApplyingEvent -> getLocalizedString StringResourceName.FailedWhileApplyingEvent
            | InvalidCheckpointDaysValue -> getLocalizedString StringResourceName.InvalidCheckpointDaysValue
            | InvalidConflictResolutionPolicy -> getLocalizedString StringResourceName.InvalidConflictResolutionPolicy
            | InvalidDiffCacheDaysValue -> getLocalizedString StringResourceName.InvalidDiffCacheDaysValue
            | InvalidDirectory -> getLocalizedString StringResourceName.InvalidDirectoryPath
            | InvalidDirectoryVersionCacheDaysValue -> getLocalizedString StringResourceName.InvalidDirectoryVersionCacheDaysValue
            | InvalidLogicalDeleteDaysValue -> getLocalizedString StringResourceName.InvalidLogicalDeleteDaysValue
            | InvalidMaxCountValue -> getLocalizedString StringResourceName.InvalidMaxCountValue
            | InvalidNewName -> getLocalizedString StringResourceName.InvalidNewName
            | InvalidObjectStorageProvider -> getLocalizedString StringResourceName.InvalidObjectStorageProvider
            | InvalidOwnerId -> getLocalizedString StringResourceName.InvalidOwnerId
            | InvalidOrganizationId -> getLocalizedString StringResourceName.InvalidOrganizationId
            | InvalidOrganizationName -> getLocalizedString StringResourceName.InvalidOrganizationName
            | InvalidOwnerName -> getLocalizedString StringResourceName.InvalidOwnerName
            | InvalidRepositoryId -> getLocalizedString StringResourceName.InvalidRepositoryId
            | InvalidRepositoryName -> getLocalizedString StringResourceName.InvalidRepositoryName
            | InvalidRepositoryStatus -> getLocalizedString StringResourceName.InvalidRepositoryStatus
            | InvalidSaveDaysValue -> getLocalizedString StringResourceName.InvalidSaveDaysValue
            | InvalidServerApiVersion -> getLocalizedString StringResourceName.InvalidServerApiVersion
            | InvalidVisibilityValue -> getLocalizedString StringResourceName.InvalidVisibilityValue
            | OrganizationIdIsRequired -> getLocalizedString StringResourceName.OrganizationIdIsRequired
            | OrganizationDoesNotExist -> getLocalizedString StringResourceName.OrganizationDoesNotExist
            | OwnerDoesNotExist -> getLocalizedString StringResourceName.OwnerDoesNotExist
            | ReferenceIdsAreRequired -> getLocalizedString StringResourceName.ReferenceIdsAreRequired
            | RepositoryContainsBranches -> getLocalizedString StringResourceName.RepositoryContainsBranches
            | RepositoryDoesNotExist -> getLocalizedString StringResourceName.RepositoryDoesNotExist
            | RepositoryIdAlreadyExists -> getLocalizedString StringResourceName.RepositoryIdAlreadyExists
            | RepositoryIdDoesNotExist -> getLocalizedString StringResourceName.RepositoryIdDoesNotExist
            | RepositoryIdIsRequired -> getLocalizedString StringResourceName.RepositoryIdIsRequired
            | RepositoryIsAlreadyInitialized -> getLocalizedString StringResourceName.RepositoryIsAlreadyInitialized
            | RepositoryIsDeleted -> getLocalizedString StringResourceName.RepositoryIsDeleted
            | RepositoryIsNotDeleted -> getLocalizedString StringResourceName.RepositoryIsNotDeleted
            | RepositoryIsNotEmpty -> getLocalizedString StringResourceName.RepositoryIsNotEmpty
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
        | InvalidChapterId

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
            | InvalidChapterId -> "The chapter ID is invalid."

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
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | ValidationSetAlreadyExists
        | ValidationSetDoesNotExist
        | InvalidValidationSetId
        | InvalidTargetBranchId
        | ValidationSetRulesRequired
        | ValidationDefinitionsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(validationSetError: ValidationSetError) : string =
            match validationSetError with
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the validation set event."
            | ValidationSetAlreadyExists -> "A validation set with this ID already exists."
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
        | DuplicateCorrelationId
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
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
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
        | DuplicateCorrelationId
        | FailedWhileApplyingEvent
        | ArtifactAlreadyExists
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
            | DuplicateCorrelationId -> "A command with this correlation ID has already been processed."
            | FailedWhileApplyingEvent -> "An error occurred while processing the artifact event."
            | ArtifactAlreadyExists -> "The artifact already exists."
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
        | InvalidReminderDuration
        | InvalidReminderTime
        | InvalidReminderType
        | ReminderActorIdIsRequired
        | ReminderActorNameIsRequired
        | ReminderDoesNotExist
        | ReminderIdIsRequired

        interface IErrorDiscriminatedUnion

        /// Maps each validation error case to the localized or literal message shown to callers.
        static member getErrorMessage(reminderError: ReminderError) : string =
            match reminderError with
            | InvalidReminderDuration -> "Invalid reminder duration. Use formats like '+15m', '+1h', '+1d'."
            | InvalidReminderTime -> "Invalid reminder time. Use ISO8601 format."
            | InvalidReminderType -> "Invalid reminder type. Valid types: Maintenance, PhysicalDeletion, DeleteCachedState, DeleteZipFile."
            | ReminderActorIdIsRequired -> "Actor ID is required for creating a reminder."
            | ReminderActorNameIsRequired -> "Actor name is required for creating a reminder."
            | ReminderDoesNotExist -> "The specified reminder does not exist."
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
