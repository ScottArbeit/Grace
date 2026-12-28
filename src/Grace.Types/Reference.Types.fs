namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Visibility
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains reference helpers.
module Reference =

    /// The state held in the database when creating a physical deletion reminder for a reference.
    [<GenerateSerializer>]
    type PhysicalDeletionReminderState =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            DirectoryVersionId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            DeleteReason: DeleteReason
            CorrelationId: CorrelationId
        }

    /// Represents reference command.
    [<KnownType("GetKnownTypes")>]
    type ReferenceCommand =
        | Create of
            ReferenceId: ReferenceId *
            OwnerId: OwnerId *
            OrganizationId: OrganizationId *
            RepositoryId: RepositoryId *
            BranchId: BranchId *
            DirectoryId: DirectoryVersionId *
            Sha256Hash: Sha256Hash *
            Blake3Hash: Blake3Hash *
            ReferenceType: ReferenceType *
            ReferenceText: ReferenceText *
            Links: ReferenceLinkType seq *
            LibraryAnchor: Library.LibraryAnchor option
        | AddLink of link: ReferenceLinkType
        | RemoveLink of link: ReferenceLinkType
        | DeleteLogical of force: bool * DeleteReason: DeleteReason
        | DeletePhysical
        | Reveal of operationId: string * reason: string
        /// Reveals this Reference because its Branch was revealed with its history (#1521). It stores the same Revealed
        /// event as Reveal. It publishes nothing, because the Branch Reveal's own event is the one notification.
        | RevealWithBranch of operationId: string * reason: string
        | Undelete

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ReferenceCommand>()

    /// Defines the events for the Reference actor.
    [<KnownType("GetKnownTypes")>]
    type ReferenceEventType =
        | Created of
            ReferenceId: ReferenceId *
            OwnerId: OwnerId *
            OrganizationId: OrganizationId *
            RepositoryId: RepositoryId *
            BranchId: BranchId *
            DirectoryId: DirectoryVersionId *
            Sha256Hash: Sha256Hash *
            Blake3Hash: Blake3Hash *
            ReferenceType: ReferenceType *
            ReferenceText: ReferenceText *
            Links: ReferenceLinkType seq *
            /// Internal metadata: the Library state the Reference was created against, when its creation path read the
            /// Library catalog. Skippable so Created events stored before anchors existed still load, as Skip.
            LibraryAnchor: System.Text.Json.Serialization.Skippable<Library.LibraryAnchor>
        | LinkAdded of link: ReferenceLinkType
        | LinkRemoved of link: ReferenceLinkType
        | LogicalDeleted of force: bool * DeleteReason: DeleteReason
        | PhysicalDeleted
        | Revealed of operationId: string * revealedBy: string * reason: string * fromVisibility: ResourceVisibility * toVisibility: ResourceVisibility
        | Undeleted

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ReferenceEventType>()

    /// Record that holds the event type and metadata for a Reference event.
    type ReferenceEvent =
        {
            /// The ReferenceEventType case that describes the event.
            Event: ReferenceEventType
            /// The EventMetadata for the event. EventMetadata includes the Timestamp, CorrelationId, Principal, and a Properties dictionary.
            Metadata: EventMetadata
        }

    /// The ReferenceDto is a data transfer object that represents a reference in the system.
    type ReferenceDto =
        {
            Class: string
            ReferenceId: ReferenceId
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
            BranchId: BranchId
            DirectoryId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            ReferenceType: ReferenceType
            ReferenceText: ReferenceText
            Links: ReferenceLinkType seq
            Visibility: ResourceVisibility
            Ownership: ResourceOwnership
            CreatorUserId: UserId option
            LastRevealOperationId: string option
            RevealedBy: string option
            RevealedAt: Instant option
            RevealReason: string option
            CreatedBy: string option
            CreatedAt: Instant
            UpdatedAt: Instant option
            DeletedAt: Instant option
            DeleteReason: DeleteReason
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof ReferenceDto
                ReferenceId = ReferenceId.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                BranchId = BranchId.Empty
                DirectoryId = DirectoryVersionId.Empty
                Sha256Hash = Sha256Hash String.Empty
                Blake3Hash = Blake3Hash String.Empty
                ReferenceType = Save
                ReferenceText = ReferenceText String.Empty
                Links = Seq.empty
                Visibility = ResourceVisibility.Private
                Ownership = ResourceOwnership.RepositoryOwned
                CreatorUserId = None
                LastRevealOperationId = None
                RevealedBy = None
                RevealedAt = None
                RevealReason = None
                CreatedBy = None
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = None
                DeletedAt = None
                DeleteReason = String.Empty
            }

        /// Updates the ReferenceDto based on the ReferenceEvent.
        static member UpdateDto referenceEvent currentReferenceDto =
            let newReferenceDto =
                match referenceEvent.Event with
                | Created (referenceId,
                           ownerId,
                           organizationId,
                           repositoryId,
                           branchId,
                           directoryId,
                           sha256Hash,
                           blake3Hash,
                           referenceType,
                           referenceText,
                           links,
                           _) ->
                    if String.IsNullOrWhiteSpace(string sha256Hash) then
                        invalidArg (nameof Sha256Hash) "Reference Created events must include the root DirectoryVersion Sha256Hash."

                    if String.IsNullOrWhiteSpace(string blake3Hash) then
                        invalidArg (nameof Blake3Hash) "Reference Created events must include the root DirectoryVersion Blake3Hash."

                    { currentReferenceDto with
                        ReferenceId = referenceId
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = branchId
                        DirectoryId = directoryId
                        Sha256Hash = sha256Hash
                        Blake3Hash = blake3Hash
                        ReferenceType = referenceType
                        ReferenceText = referenceText
                        Links = links
                        Visibility =
                            match referenceEvent.Metadata.Properties.TryGetValue("InheritedVisibility") with
                            | true, value ->
                                ResourceVisibility.TryParsePublicInput value
                                |> Option.defaultValue ResourceVisibility.Private
                            | _ -> ResourceVisibility.Public
                        Ownership =
                            match referenceEvent.Metadata.Properties.TryGetValue("InheritedOwnership") with
                            | true, value ->
                                ResourceOwnership.TryParsePublicInput value
                                |> Option.defaultValue ResourceOwnership.RepositoryOwned
                            | _ -> ResourceOwnership.RepositoryOwned
                        CreatorUserId =
                            match referenceEvent.Metadata.Properties.TryGetValue("InheritedCreatorUserId") with
                            | true, value when not (String.IsNullOrWhiteSpace value) -> Some(UserId value)
                            | _ -> None
                        CreatedBy =
                            if String.IsNullOrWhiteSpace referenceEvent.Metadata.Principal then
                                None
                            else
                                Some referenceEvent.Metadata.Principal
                        CreatedAt = referenceEvent.Metadata.Timestamp
                    }
                | LinkAdded link ->
                    { currentReferenceDto with
                        Links =
                            currentReferenceDto.Links
                            |> Seq.append (Seq.singleton link)
                            |> Seq.distinct
                    }
                | LinkRemoved link ->
                    { currentReferenceDto with
                        Links =
                            currentReferenceDto.Links
                            |> Seq.except (Seq.singleton link)
                    }
                | LogicalDeleted (force, deleteReason) ->
                    { currentReferenceDto with DeletedAt = Some referenceEvent.Metadata.Timestamp; DeleteReason = deleteReason }
                | PhysicalDeleted -> currentReferenceDto // Do nothing because it's about to be deleted anyway.
                | Revealed (operationId, revealedBy, reason, _, toVisibility) ->
                    { currentReferenceDto with
                        Visibility = toVisibility
                        LastRevealOperationId = Some operationId
                        RevealedBy = if String.IsNullOrWhiteSpace revealedBy then None else Some revealedBy
                        RevealedAt = Some referenceEvent.Metadata.Timestamp
                        RevealReason = if String.IsNullOrWhiteSpace reason then None else Some reason
                    }
                | Undeleted -> { currentReferenceDto with DeletedAt = None; DeleteReason = String.Empty }

            { newReferenceDto with UpdatedAt = Some referenceEvent.Metadata.Timestamp }

    /// Couples one materialized branch root to the opaque cursor of the Reference that supplies it.
    [<CLIMutable; GenerateSerializer>]
    type ReferenceMaterializationBoundaryDto =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            DirectoryId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            EventCursor: string
        }

        /// Represents an initialized boundary value for serializers and client-side validation.
        static member Default =
            {
                RepositoryId = RepositoryId.Empty
                BranchId = BranchId.Empty
                DirectoryId = DirectoryVersionId.Empty
                Sha256Hash = Sha256Hash String.Empty
                Blake3Hash = Blake3Hash String.Empty
                EventCursor = String.Empty
            }

    /// Connect returns either a complete root or just the visible paths and file descriptions.
    [<CLIMutable>]
    type ConnectReadDto =
        {
            BranchName: BranchName
            ReferenceId: ReferenceId
            Boundary: ReferenceMaterializationBoundaryDto
            Filtered: bool
            RelativeDirectories: RelativePath array
            Files: FileVersion array
        }

    /// Classifies why a Watch replay cursor cannot name a valid interval in the requested branch's References. A cursor
    /// newer than every Reference is valid: it replays nothing.
    type ReferenceReplayCursorFailure =
        | Malformed = 0
        | UnsupportedVersion = 1
        | RepositoryMismatch = 3
        | BranchMismatch = 4

    /// Describes a same-branch Reference that current-branch Watch clients may inspect after server-side recomputation.
    [<CLIMutable; GenerateSerializer>]
    type CurrentBranchReferenceNotification =
        {
            ReferenceId: ReferenceId
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
            BranchId: BranchId
            BranchName: BranchName
            DirectoryId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            ReferenceType: ReferenceType
            ReferenceText: ReferenceText
            CorrelationId: CorrelationId
        }

        /// Represents an initialized notification payload for serializers and tests.
        static member Default =
            {
                ReferenceId = ReferenceId.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                BranchId = BranchId.Empty
                BranchName = BranchName String.Empty
                DirectoryId = DirectoryVersionId.Empty
                Sha256Hash = Sha256Hash String.Empty
                Blake3Hash = Blake3Hash String.Empty
                ReferenceType = ReferenceType.Save
                ReferenceText = ReferenceText String.Empty
                CorrelationId = String.Empty
            }

        /// Reports whether the Reference can wake same-branch Watch clients for remote materialization.
        static member IsEligibleReferenceType referenceType =
            match referenceType with
            | ReferenceType.Commit
            | ReferenceType.Checkpoint
            | ReferenceType.Save -> true
            | ReferenceType.Promotion
            | ReferenceType.Tag
            | ReferenceType.External
            | ReferenceType.Rebase -> false

    /// Carries one eligible Reference together with its opaque cursor, which names the Reference's creation time.
    [<CLIMutable; GenerateSerializer>]
    type ReferenceReplayEventDto =
        {
            EventCursor: string
            Reference: CurrentBranchReferenceNotification
        }

        /// Represents an initialized replay event for serializers and generated clients.
        static member Default = { EventCursor = String.Empty; Reference = CurrentBranchReferenceNotification.Default }

    /// Closes one Watch replay interval: the eligible References created after the client's cursor, oldest first.
    [<CLIMutable; GenerateSerializer>]
    type ReferenceReplayDto =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            Events: ReferenceReplayEventDto array
            ScannedThroughCursor: string
        }

        /// Represents an initialized replay response for serializers and generated clients.
        static member Default = { RepositoryId = RepositoryId.Empty; BranchId = BranchId.Empty; Events = Array.empty; ScannedThroughCursor = String.Empty }
