namespace Grace.Actors

open Grace.Shared
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open System
open System.Collections.Concurrent

/// Groups Orleans actor helpers for constants keys, proxies, state, or workflow transitions.
module Constants =

    /// Constants for the names of the actors.
    ///
    /// These names should exactly match the actors' typenames.
    module ActorName =
        [<Literal>]
        let AccessControl = "AccessControlActor"

        [<Literal>]
        let Branch = "BranchActor"

        [<Literal>]
        let BranchName = "BranchNameActor"

        [<Literal>]
        let Checkpoint = "CheckpointActor"

        [<Literal>]
        let Diff = "DiffActor"

        [<Literal>]
        let DirectoryVersion = "DirectoryVersionActor"

        [<Literal>]
        let DirectoryAppearance = "DirectoryAppearanceActor"

        [<Literal>]
        let FileAppearance = "FileAppearanceActor"

        [<Literal>]
        let GlobalLock = "GlobalLockActor"

        [<Literal>]
        let GrainRepository = "GrainRepository"

        [<Literal>]
        let Notification = "NotificationActor"

        [<Literal>]
        let Organization = "OrganizationActor"

        [<Literal>]
        let OrganizationName = "OrganizationNameActor"

        [<Literal>]
        let Owner = "OwnerActor"

        [<Literal>]
        let OwnerName = "OwnerNameActor"

        [<Literal>]
        let PersonalAccessToken = "PersonalAccessTokenActor"

        [<Literal>]
        let PromotionSet = "PromotionSetActor"

        [<Literal>]
        let PromotionQueue = "PromotionQueueActor"

        [<Literal>]
        let Review = "ReviewActor"

        [<Literal>]
        let ValidationSet = "ValidationSetActor"

        [<Literal>]
        let ValidationResult = "ValidationResultActor"

        [<Literal>]
        let Artifact = "ArtifactActor"

        [<Literal>]
        let ApprovalRequest = "ApprovalRequestActor"

        [<Literal>]
        let ApprovalRequestIndex = "ApprovalRequestIndexActor"

        [<Literal>]
        let ContentBlockMetadata = "ContentBlockMetadataActor"

        [<Literal>]
        let UploadSession = "UploadSessionActor"

        [<Literal>]
        let Reference = "ReferenceActor"

        [<Literal>]
        let Reminder = "ReminderActor"

        [<Literal>]
        let Repository = "RepositoryActor"

        [<Literal>]
        let RepositoryName = "RepositoryNameActor"

        [<Literal>]
        let RepositoryPermission = "RepositoryPermissionActor"

        [<Literal>]
        let RepositoryContentCounter = "RepositoryContentCounterActor"

        [<Literal>]
        let ManifestContributionWorkflow = "ManifestContributionWorkflowActor"

        [<Literal>]
        let User = "UserActor"

        [<Literal>]
        let WorkItem = "WorkItemActor"

        [<Literal>]
        let WorkItemNumber = "WorkItemNumberActor"

        [<Literal>]
        let WorkItemNumberCounter = "WorkItemNumberCounterActor"

    /// Groups Orleans actor helpers for state name keys, proxies, state, or workflow transitions.
    module StateName =
        [<Literal>]
        let AccessControl = "AccessControl"

        [<Literal>]
        let Branch = "Branch"

        /// The record of a receiving Branch's current public Promotion and the one it replaced (Decision 34R2A).
        [<Literal>]
        let BranchPublication = "BranchPublication"

        [<Literal>]
        let Diff = "Diff"

        [<Literal>]
        let DirectoryAppearance = "DirApp"

        [<Literal>]
        let DirectoryVersion = "Dir"

        [<Literal>]
        let FileAppearance = "FileApp"

        [<Literal>]
        let Organization = "Organization"

        [<Literal>]
        let Owner = "Owner"

        [<Literal>]
        let PersonalAccessToken = "PersonalAccessToken"

        [<Literal>]
        let PromotionSet = "PromotionSet"

        [<Literal>]
        let PromotionQueue = "PromotionQueue"

        [<Literal>]
        let Review = "Review"

        [<Literal>]
        let ValidationSet = "ValidationSet"

        [<Literal>]
        let ValidationResult = "ValidationResult"

        [<Literal>]
        let Artifact = "Artifact"

        [<Literal>]
        let ApprovalRequest = "ApprovalRequest"

        [<Literal>]
        let ApprovalRequestIndex = "ApprovalRequestIndex"

        [<Literal>]
        let ContentBlockMetadata = "ContentBlockMetadata"

        [<Literal>]
        let DedupeManifest = "DedupeManifest"

        [<Literal>]
        let DedupeBlockWindows = "DedupeBlockWindows"

        [<Literal>]
        let DedupeTokenPosting = "DedupeTokenPosting"

        [<Literal>]
        let UploadSession = "UploadSession"

        [<Literal>]
        let Reference = "Ref"

        [<Literal>]
        let Reminder = "Rmd"

        [<Literal>]
        let Repository = "Repo"

        [<Literal>]
        let RepositoryPermission = "RepoPermission"

        [<Literal>]
        let RepositoryContentCounter = "RepoContentCounter"

        [<Literal>]
        let RepositoryStorageMeter = "RepoStorageMeter"

        [<Literal>]
        let ManifestContributionWorkflow = "ManifestContributionWorkflow"

        [<Literal>]
        let User = "User"

        [<Literal>]
        let ApprovalPolicies = "ApprovalPolicies"

        [<Literal>]
        let WebhookRules = "WebhookRules"

        [<Literal>]
        let WorkItem = "WorkItem"

        [<Literal>]
        let WorkItemNumberCounter = "WorkItemNumberCounter"

    /// Constants for the different types of reminders.
    module ReminderType =
        [<Literal>]
        let Maintenance = "Maintenance"

        [<Literal>]
        let PhysicalDeletion = "PhysicalDeletion"

        [<Literal>]
        let DeleteCachedState = "DeleteCachedState"

    /// Groups Orleans actor helpers for lock name keys, proxies, state, or workflow transitions.
    module LockName =
        [<Literal>]
        let ReminderLock = "ReminderLock"

    let DefaultObjectStorageContainerName = "grace-objects"

    /// Start and each genuine upload progress event, including first finalization, open the same one-hour window.
    let internal UploadSessionInactivityWindow = Duration.FromHours 1.0

    /// The time to wait between logical and physical deletion of an actor's state.
    ///
    /// In Release builds, this is TimeSpan.FromDays(7.0). In Debug builds, it's TimeSpan.FromSeconds(300.0).
#if DEBUG
    let DefaultPhysicalDeletionReminderDuration = Duration.FromSeconds(300.0)
#else
    let DefaultPhysicalDeletionReminderDuration = Duration.FromDays(7.0)
#endif

    /// The time to wait between logical and physical deletion of an actor's state, as a TimeSpan.
    let DefaultPhysicalDeletionReminderTimeSpan = DefaultPhysicalDeletionReminderDuration.ToTimeSpan()
