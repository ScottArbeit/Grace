namespace Grace.Types

open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.Common
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains repository helpers.
module Repository =

    /// The assigned identity and original success message returned by repository/create.
    type CreateRepositoryResult =
        {
            RepositoryId: RepositoryId
            RepositoryName: RepositoryName
            Message: string
        }

        /// Expose the accepted command values without reloading the Repository or replacing the actor metadata.
        static member FromSuccess repositoryId repositoryName (reply: GraceReturnValue<string>) : GraceReturnValue<CreateRepositoryResult> =
            {
                ReturnValue = { RepositoryId = repositoryId; RepositoryName = repositoryName; Message = reply.ReturnValue }
                EventTime = reply.EventTime
                CorrelationId = reply.CorrelationId
                Properties = reply.Properties
            }

    /// The state held in the database when creating a physical deletion reminder for a repository.
    type PhysicalDeletionReminderState = { DeleteReason: DeleteReason; CorrelationId: CorrelationId }

    /// Represents repository command.
    [<KnownType("GetKnownTypes")>]
    type RepositoryCommand =
        | Create of
            repositoryName: RepositoryName *
            repositoryId: RepositoryId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            objectStorageProvider: ObjectStorageProvider
        | SetObjectStorageProvider of objectStorageProvider: ObjectStorageProvider
        | SetStoragePoolId of storagePoolId: StoragePoolId
        | SetStorageAccountName of storageAccountName: StorageAccountName
        | SetStorageContainerName of storageContainerName: StorageContainerName
        | SetRepositoryType of repositoryVisibility: RepositoryType
        | SetRepositoryStatus of repositoryStatus: RepositoryStatus
        | SetRecordSaves of recordSaves: bool
        | SetAllowsLargeFiles of allowsLargeFiles: bool
        | SetAnonymousAccess of anonymousAccess: bool
        | SetDefaultServerApiVersion of defaultServerApiVersion: string
        | SetDefaultBranchName of defaultBranchName: BranchName
        | SetLogicalDeleteDays of duration: single
        | SetSaveDays of duration: single
        | SetCheckpointDays of duration: single
        | SetDirectoryVersionCacheDays of duration: single
        | SetDiffCacheDays of duration: single
        | SetName of repositoryName: RepositoryName
        | SetDescription of description: string
        | SetConflictResolutionPolicy of conflictResolutionPolicy: ConflictResolutionPolicy
        | DeleteLogical of force: bool * DeleteReason: DeleteReason
        | DeletePhysical
        | Undelete

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryCommand>()

    /// Defines the events for the Repository actor.
    [<KnownType("GetKnownTypes")>]
    type RepositoryEventType =
        | Created of
            repositoryName: RepositoryName *
            repositoryId: RepositoryId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            objectStorageProvider: ObjectStorageProvider
        | Initialized of
            repositoryName: RepositoryName *
            repositoryId: RepositoryId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            objectStorageProvider: ObjectStorageProvider
        | AccessStarted
        | ObjectStorageProviderSet of objectStorageProvider: ObjectStorageProvider
        | StoragePoolIdSet of storagePoolId: StoragePoolId
        | StorageAccountNameSet of storageAccountName: StorageAccountName
        | StorageContainerNameSet of storageContainerName: StorageContainerName
        | RepositoryTypeSet of repositoryVisibility: RepositoryType
        | RepositoryStatusSet of repositoryStatus: RepositoryStatus
        | AllowsLargeFilesSet of allowsLargeFiles: bool
        | AnonymousAccessSet of anonymousAccess: bool
        | RecordSavesSet of recordSaves: bool
        | DefaultServerApiVersionSet of defaultServerApiVersion: string
        | DefaultBranchNameSet of defaultBranchName: BranchName
        | LogicalDeleteDaysSet of duration: single
        | SaveDaysSet of duration: single
        | CheckpointDaysSet of duration: single
        | DirectoryVersionCacheDaysSet of duration: single
        | DiffCacheDaysSet of duration: single
        | NameSet of repositoryName: RepositoryName
        | DescriptionSet of description: string
        | ConflictResolutionPolicySet of conflictResolutionPolicy: ConflictResolutionPolicy
        | LogicalDeleted of force: bool * DeleteReason: DeleteReason
        /// Permanent deletion started, which can't be undone. The event's Timestamp is when customer usage ended.
        | PhysicalDeletionStarted
        | PhysicalDeleted
        | Undeleted

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryEventType>()

    /// Record that holds the event type and metadata for a Repository event.
    type RepositoryEvent =
        {
            /// The RepositoryEventType case that describes the event.
            Event: RepositoryEventType
            /// The EventMetadata for the event. EventMetadata includes the Timestamp, CorrelationId, Principal, and a Properties dictionary.
            Metadata: EventMetadata
        }

    /// The RepositoryDto is a data transfer object that represents a repository in the system.
    type RepositoryDto =
        {
            Class: string
            RepositoryId: RepositoryId
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryName: RepositoryName
            ObjectStorageProvider: ObjectStorageProvider
            StoragePoolId: StoragePoolId
            StorageAccountName: StorageAccountName
            StorageContainerName: StorageContainerName
            RepositoryType: RepositoryType
            RepositoryStatus: RepositoryStatus
            AnonymousAccess: bool
            AllowsLargeFiles: bool
            DefaultServerApiVersion: string
            DefaultBranchName: BranchName
            LogicalDeleteDays: single
            SaveDays: single
            CheckpointDays: single
            DirectoryVersionCacheDays: single
            DiffCacheDays: single
            Description: string
            RecordSaves: bool
            ConflictResolutionPolicy: ConflictResolutionPolicy
            ManifestEligibilityPolicy: ManifestEligibilityPolicy
            CreatedAt: Instant
            InitializedAt: Instant option
            UpdatedAt: Instant option
            DeletedAt: Instant option
            DeleteReason: DeleteReason
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof RepositoryDto
                RepositoryId = Guid.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryName = RepositoryName String.Empty
                ObjectStorageProvider = ObjectStorageProvider.Unknown
                StoragePoolId = StoragePoolId Constants.DefaultStoragePoolId
                StorageAccountName = String.Empty
                StorageContainerName = "grace-objects"
                RepositoryType = RepositoryType.Private
                RepositoryStatus = RepositoryStatus.Active
                AnonymousAccess = false
                AllowsLargeFiles = false
                DefaultServerApiVersion = "latest"
                DefaultBranchName = BranchName Constants.InitialBranchName
                LogicalDeleteDays = 30.0f
                SaveDays = 7.0f
                CheckpointDays = 365.0f
                DirectoryVersionCacheDays = 1.0f
                DiffCacheDays = 1.0f
                Description = String.Empty
                RecordSaves = true
                ConflictResolutionPolicy = ConflictResolutionPolicy.ConflictsAllowed 0.8f
                ManifestEligibilityPolicy = ManifestEligibilityPolicy.Default
                CreatedAt = Constants.DefaultTimestamp
                InitializedAt = None
                UpdatedAt = None
                DeletedAt = None
                DeleteReason = String.Empty
            }

        /// Updates a RepositoryDto based on the provided RepositoryEvent.
        static member UpdateDto repositoryEvent currentRepositoryDto =
            let newRepositoryDto =
                match repositoryEvent.Event with
                | Initialized(name, repositoryId, ownerId, organizationId, objectStorageProvider) ->
                    { RepositoryDto.Default with
                        RepositoryName = name
                        RepositoryId = repositoryId
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        ObjectStorageProvider = objectStorageProvider
                        StoragePoolId = StoragePoolId Constants.DefaultStoragePoolId
                        StorageAccountName = DefaultObjectStorageAccount
                        StorageContainerName = $"{repositoryId}"
                        InitializedAt = Some repositoryEvent.Metadata.Timestamp
                    }
                | AccessStarted -> currentRepositoryDto
                | Created _ -> { currentRepositoryDto with CreatedAt = repositoryEvent.Metadata.Timestamp }
                | ObjectStorageProviderSet objectStorageProvider -> { currentRepositoryDto with ObjectStorageProvider = objectStorageProvider }
                | StoragePoolIdSet storagePoolId -> { currentRepositoryDto with StoragePoolId = storagePoolId }
                | StorageAccountNameSet storageAccountName -> { currentRepositoryDto with StorageAccountName = storageAccountName }
                | StorageContainerNameSet containerName -> { currentRepositoryDto with StorageContainerName = containerName }
                | RepositoryStatusSet repositoryStatus -> { currentRepositoryDto with RepositoryStatus = repositoryStatus }
                | RepositoryTypeSet repositoryType -> { currentRepositoryDto with RepositoryType = repositoryType }
                | RecordSavesSet recordSaves -> { currentRepositoryDto with RecordSaves = recordSaves }
                | DefaultServerApiVersionSet version -> { currentRepositoryDto with DefaultServerApiVersion = version }
                | DefaultBranchNameSet defaultBranchName -> { currentRepositoryDto with DefaultBranchName = defaultBranchName }
                | LogicalDeleteDaysSet days -> { currentRepositoryDto with LogicalDeleteDays = days }
                | SaveDaysSet days -> { currentRepositoryDto with SaveDays = days }
                | CheckpointDaysSet days -> { currentRepositoryDto with CheckpointDays = days }
                | DirectoryVersionCacheDaysSet days -> { currentRepositoryDto with DirectoryVersionCacheDays = days }
                | DiffCacheDaysSet days -> { currentRepositoryDto with DiffCacheDays = days }
                | NameSet repositoryName -> { currentRepositoryDto with RepositoryName = repositoryName }
                | DescriptionSet description -> { currentRepositoryDto with Description = description }
                | ConflictResolutionPolicySet policy -> { currentRepositoryDto with ConflictResolutionPolicy = policy }
                | LogicalDeleted(_, deleteReason) ->
                    { currentRepositoryDto with DeletedAt = Some repositoryEvent.Metadata.Timestamp; DeleteReason = deleteReason }
                | PhysicalDeletionStarted -> currentRepositoryDto
                | PhysicalDeleted -> currentRepositoryDto // Do nothing because it's about to be deleted anyway.
                | Undeleted -> { currentRepositoryDto with DeletedAt = None; DeleteReason = String.Empty }
                | AllowsLargeFilesSet allowsLargeFiles -> { currentRepositoryDto with AllowsLargeFiles = allowsLargeFiles }
                | AnonymousAccessSet anonymousAccess -> { currentRepositoryDto with AnonymousAccess = anonymousAccess }

            { newRepositoryDto with UpdatedAt = Some repositoryEvent.Metadata.Timestamp }
