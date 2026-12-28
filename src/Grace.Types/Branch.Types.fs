namespace Grace.Types

open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Types.Visibility
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains branch helpers.
module Branch =

    /// The state held in the database when creating a physical deletion reminder for a branch.
    type PhysicalDeletionReminderState =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            BranchName: BranchName
            ParentBranchId: ParentBranchId
            DeleteReason: DeleteReason
            CorrelationId: CorrelationId
        }

    /// Defines the commands for the Branch actor.
    [<KnownType("GetKnownTypes")>]
    type BranchCommand =
        | Create of
            branchId: BranchId *
            branchName: BranchName *
            parentBranchId: BranchId *
            basedOn: ReferenceId *
            referenceId: ReferenceId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            initialPermissions: ReferenceType seq *
            visibility: ResourceVisibility *
            ownership: ResourceOwnership *
            creatorUserId: UserId
        | Rebase of referenceId: ReferenceId * basedOn: ReferenceId
        | SetName of newName: BranchName
        | PublishDefault of ownerId: OwnerId * organizationId: OrganizationId * repositoryId: RepositoryId * branchId: BranchId * branchName: BranchName
        /// Makes a Private Branch Public, once (#1521). The operationId identifies the caller's operation. With
        /// revealAllReferences, the Branch's earlier Private References become Public in the background. Without it, they
        /// stay Private, and the command succeeds once a new Public Reference with the latest Reference's content is saved.
        | Reveal of operationId: string * revealAllReferences: bool
        | Assign of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        /// Creates a Promotion on this Branch. A non-empty basedOn is the verified Promotion on this Branch that the
        /// promoted work started from; the Promotion records it as its BasedOn link. Only Repository bootstrap passes Empty.
        | Promote of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option *
            basedOn: ReferenceId
        | Commit of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option
        | Checkpoint of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option
        | Save of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option
        | Tag of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option
        | CreateExternal of
            referenceId: ReferenceId *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText *
            libraryAnchor: Library.LibraryAnchor option
        | EnableAssign of enabled: bool
        | EnablePromotion of enabled: bool
        | EnableCommit of enabled: bool
        | EnableCheckpoint of enabled: bool
        | EnableSave of enabled: bool
        | EnableTag of enabled: bool
        | EnableExternal of enabled: bool
        | EnableAutoRebase of enabled: bool
        | SetPromotionMode of promotionMode: BranchPromotionMode
        | RemoveReference of referenceId: ReferenceId
        | UpdateParentBranch of newParentBranchId: BranchId
        | DeleteLogical of force: bool * DeleteReason: DeleteReason * reassignChildBranches: bool * newParentBranchId: BranchId option
        | DeletePhysical
        | Undelete

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<BranchCommand>()

    /// Defines the events for the Branch actor.
    [<KnownType("GetKnownTypes")>]
    type BranchEventType =
        | Created of
            branchId: BranchId *
            branchName: BranchName *
            parentBranchId: BranchId *
            basedOn: ReferenceId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            initialPermissions: ReferenceType seq *
            visibility: ResourceVisibility *
            ownership: ResourceOwnership *
            creatorUserId: UserId
        | Rebased of basedOn: ReferenceId
        | NameSet of newName: BranchName
        | VisibilitySet of visibility: ResourceVisibility
        /// A Branch Reveal made the Branch Public (#1521). The event's Timestamp is the cutoff for its existing References,
        /// and its metadata names the Repository and the Branch. Publishing the default Branch stores VisibilitySet instead,
        /// which leaves existing References as they are. Without revealAllReferences, sourceReferenceId names the Reference
        /// that was the Branch's latest when the Reveal was saved, so finishing the Public copy later still copies that
        /// one. It can name a Private Reference, so no public route returns it.
        | Revealed of operationId: string * revealAllReferences: bool * sourceReferenceId: ReferenceId option
        | Assigned of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | Promoted of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | Committed of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | Checkpointed of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | Saved of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | Tagged of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | ExternalCreated of
            referenceDto: ReferenceDto *
            directoryVersionId: DirectoryVersionId *
            sha256Hash: Sha256Hash *
            blake3Hash: Blake3Hash *
            referenceText: ReferenceText
        | EnabledAssign of enabled: bool
        | EnabledPromotion of enabled: bool
        | EnabledCommit of enabled: bool
        | EnabledCheckpoint of enabled: bool
        | EnabledSave of enabled: bool
        | EnabledTag of enabled: bool
        | EnabledExternal of enabled: bool
        | EnabledAutoRebase of enabled: bool
        | PromotionModeSet of promotionMode: BranchPromotionMode
        | ReferenceRemoved of referenceId: ReferenceId
        | ParentBranchUpdated of newParentBranchId: BranchId
        | LogicalDeleted of force: bool * DeleteReason: DeleteReason * reassignedChildBranches: bool * childrenReassignedTo: BranchId option
        | PhysicalDeleted
        | Undeleted

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<BranchEventType>()

    /// Record that holds the event type and metadata for a Branch event.
    type BranchEvent =
        {
            /// The BranchEventType case that describes the event.
            Event: BranchEventType
            /// The EventMetadata for the event. EventMetadata includes the Timestamp, CorrelationId, Principal, and a Properties dictionary.
            Metadata: EventMetadata
        }

    /// The BranchDto is a data transfer object that represents a branch in the system.
    type BranchDto =
        {
            Class: string
            BranchId: BranchId
            BranchName: BranchName
            ParentBranchId: BranchId
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
            BasedOn: ReferenceDto
            UserId: UserId
            Visibility: ResourceVisibility
            Ownership: ResourceOwnership
            AssignEnabled: bool
            PromotionEnabled: bool
            CommitEnabled: bool
            CheckpointEnabled: bool
            SaveEnabled: bool
            TagEnabled: bool
            ExternalEnabled: bool
            AutoRebaseEnabled: bool
            PromotionMode: BranchPromotionMode
            LatestReference: ReferenceDto
            LatestPromotion: ReferenceDto
            LatestCommit: ReferenceDto
            LatestCheckpoint: ReferenceDto
            LatestSave: ReferenceDto
            ShouldRecomputeLatestReferences: bool
            CreatedAt: Instant
            UpdatedAt: Instant option
            DeletedAt: Instant option
            DeleteReason: DeleteReason
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof BranchDto
                BranchId = BranchId.Empty
                BranchName = BranchName "root"
                ParentBranchId = Constants.DefaultParentBranchId
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                BasedOn = ReferenceDto.Default
                UserId = UserId String.Empty
                Visibility = ResourceVisibility.Private
                Ownership = ResourceOwnership.RepositoryOwned
                AssignEnabled = false
                PromotionEnabled = false
                CommitEnabled = false
                CheckpointEnabled = false
                SaveEnabled = false
                TagEnabled = false
                ExternalEnabled = false
                AutoRebaseEnabled = true
                PromotionMode = BranchPromotionMode.IndividualOnly
                LatestReference = ReferenceDto.Default
                LatestPromotion = ReferenceDto.Default
                LatestCommit = ReferenceDto.Default
                LatestCheckpoint = ReferenceDto.Default
                LatestSave = ReferenceDto.Default
                ShouldRecomputeLatestReferences = true
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = None
                DeletedAt = None
                DeleteReason = String.Empty
            }

        /// A new Branch can initially point at its parent's Reference. Only its own live Reference counts as activity.
        static member LastActivity(eventTime: Instant, branch: BranchDto) =
            let latest = branch.LatestReference

            if latest.BranchId = branch.BranchId
               && latest.ReferenceId <> ReferenceId.Empty
               && latest.DeletedAt.IsNone then
                max eventTime latest.CreatedAt
            else
                eventTime

        /// Reports whether a Reference is the canonical typed-slot absence sentinel independent of sequence object identity.
        static member IsCanonicalReferenceDefault(referenceDto: ReferenceDto) =
            referenceDto.Class = nameof ReferenceDto
            && referenceDto.ReferenceId = ReferenceId.Empty
            && referenceDto.OwnerId = OwnerId.Empty
            && referenceDto.OrganizationId = OrganizationId.Empty
            && referenceDto.RepositoryId = RepositoryId.Empty
            && referenceDto.BranchId = BranchId.Empty
            && referenceDto.DirectoryId = DirectoryVersionId.Empty
            && String.IsNullOrEmpty(string referenceDto.Sha256Hash)
            && String.IsNullOrEmpty(string referenceDto.Blake3Hash)
            && referenceDto.ReferenceType = ReferenceType.Save
            && String.IsNullOrEmpty(string referenceDto.ReferenceText)
            && Seq.isEmpty referenceDto.Links
            && referenceDto.CreatedBy.IsNone
            && referenceDto.CreatedAt = Constants.DefaultTimestamp
            && referenceDto.UpdatedAt.IsNone
            && referenceDto.DeletedAt.IsNone
            && String.IsNullOrEmpty referenceDto.DeleteReason

        /// Reports whether a Reference is real enough to stand in a public Branch projection: it exists and carries both root hashes.
        static member IsRealPublicReference(referenceDto: ReferenceDto) =
            referenceDto.ReferenceId <> ReferenceId.Empty
            && not (String.IsNullOrWhiteSpace(string referenceDto.Sha256Hash))
            && not (String.IsNullOrWhiteSpace(string referenceDto.Blake3Hash))

        /// Reports whether a BranchDto can cross the public boundary with strict real References and canonical typed sentinels.
        static member IsValidPublicProjection(branchDto: BranchDto) =
            let isRealReference = BranchDto.IsRealPublicReference

            let isTypedReferenceOrDefault expectedType (referenceDto: ReferenceDto) =
                BranchDto.IsCanonicalReferenceDefault referenceDto
                || (isRealReference referenceDto
                    && referenceDto.ReferenceType = expectedType)

            isRealReference branchDto.BasedOn
            && isRealReference branchDto.LatestReference
            && isTypedReferenceOrDefault ReferenceType.Promotion branchDto.LatestPromotion
            && isTypedReferenceOrDefault ReferenceType.Commit branchDto.LatestCommit
            && isTypedReferenceOrDefault ReferenceType.Checkpoint branchDto.LatestCheckpoint
            && isTypedReferenceOrDefault ReferenceType.Save branchDto.LatestSave

        /// Creates the DTO shape used to carry partial updates without mutating the persisted aggregate directly.
        static member UpdateDto branchEvent currentBranchDto =
            let branchEventType = branchEvent.Event

            let newBranchDto =
                match branchEventType with
                | Created (branchId,
                           branchName,
                           parentBranchId,
                           basedOn,
                           ownerId,
                           organizationId,
                           repositoryId,
                           initialPermissions,
                           visibility,
                           ownership,
                           creatorUserId) ->
                    let basedOnReferenceDto =
                        deserialize<ReferenceDto> (
                            branchEvent
                                .Metadata
                                .Properties[ "basedOnReferenceDto" ]
                                .ToString()
                        )

                    let mutable branchDto =
                        { BranchDto.Default with
                            BranchId = branchId
                            BranchName = branchName
                            ParentBranchId = parentBranchId
                            BasedOn = basedOnReferenceDto
                            LatestReference = basedOnReferenceDto
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = repositoryId
                            UserId = creatorUserId
                            Visibility = visibility
                            Ownership = ownership
                            CreatedAt = branchEvent.Metadata.Timestamp
                        }

                    for referenceType in initialPermissions do
                        branchDto <-
                            match referenceType with
                            | ReferenceType.Promotion -> { branchDto with PromotionEnabled = true }
                            | ReferenceType.Commit -> { branchDto with CommitEnabled = true }
                            | ReferenceType.Checkpoint -> { branchDto with CheckpointEnabled = true }
                            | ReferenceType.Save -> { branchDto with SaveEnabled = true }
                            | ReferenceType.Tag -> { branchDto with TagEnabled = true }
                            | ReferenceType.External -> { branchDto with ExternalEnabled = true }
                            | ReferenceType.Rebase -> branchDto // Rebase is always allowed. (Auto-rebase is optional, but rebase itself is always allowed.)

                    branchDto
                | Rebased referenceId ->
                    let basedOnReferenceDto =
                        deserialize<ReferenceDto> (
                            branchEvent
                                .Metadata
                                .Properties[ "basedOnReferenceDto" ]
                                .ToString()
                        )

                    { currentBranchDto with BasedOn = basedOnReferenceDto }
                | NameSet branchName -> { currentBranchDto with BranchName = branchName }
                | VisibilitySet visibility -> { currentBranchDto with Visibility = visibility }
                | Revealed _ -> { currentBranchDto with Visibility = ResourceVisibility.Public }
                | Assigned (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with
                        BasedOn = referenceDto
                        LatestReference = referenceDto
                        LatestPromotion = referenceDto
                        ShouldRecomputeLatestReferences = true
                    }

                | Promoted (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with
                        BasedOn = referenceDto
                        LatestReference = referenceDto
                        LatestPromotion = referenceDto
                        ShouldRecomputeLatestReferences = true
                    }

                | Committed (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with LatestReference = referenceDto; LatestCommit = referenceDto; ShouldRecomputeLatestReferences = true }

                | Checkpointed (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with LatestReference = referenceDto; LatestCheckpoint = referenceDto; ShouldRecomputeLatestReferences = true }

                | Saved (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with LatestReference = referenceDto; LatestSave = referenceDto; ShouldRecomputeLatestReferences = true }

                | Tagged (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with ShouldRecomputeLatestReferences = true }
                | ExternalCreated (referenceDto, directoryVersion, sha256Hash, blake3Hash, referenceText) ->
                    { currentBranchDto with ShouldRecomputeLatestReferences = true }
                | EnabledAssign enabled -> { currentBranchDto with AssignEnabled = enabled }
                | EnabledPromotion enabled -> { currentBranchDto with PromotionEnabled = enabled }
                | EnabledCommit enabled -> { currentBranchDto with CommitEnabled = enabled }
                | EnabledCheckpoint enabled -> { currentBranchDto with CheckpointEnabled = enabled }
                | EnabledSave enabled -> { currentBranchDto with SaveEnabled = enabled }
                | EnabledTag enabled -> { currentBranchDto with TagEnabled = enabled }
                | EnabledExternal enabled -> { currentBranchDto with ExternalEnabled = enabled }
                | EnabledAutoRebase enabled -> { currentBranchDto with AutoRebaseEnabled = enabled }
                | PromotionModeSet promotionMode -> { currentBranchDto with PromotionMode = promotionMode }
                | ReferenceRemoved _ -> currentBranchDto
                | ParentBranchUpdated newParentBranchId -> { currentBranchDto with ParentBranchId = newParentBranchId }
                | LogicalDeleted (force, deleteReason, reassignedChildBranches, childrenReassignedTo) ->
                    { currentBranchDto with DeletedAt = Some branchEvent.Metadata.Timestamp; DeleteReason = deleteReason }

                | PhysicalDeleted -> currentBranchDto // Do nothing because it's about to be deleted anyway.
                | Undeleted -> { currentBranchDto with DeletedAt = None; DeleteReason = String.Empty }


            { newBranchDto with UpdatedAt = Some branchEvent.Metadata.Timestamp }
