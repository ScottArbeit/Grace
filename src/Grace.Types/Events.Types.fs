namespace Grace.Types

open Grace.Types
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open Orleans
open System.Runtime.Serialization
open Grace.Types.WorkItem
open Grace.Types.Policy
open Grace.Types.Review
open Grace.Types.Queue
open Grace.Types.PromotionSet
open Grace.Types.Validation
open Grace.Types.Artifact
open Grace.Types.Webhooks
open Grace.Types.Library

/// Contains events helpers.
module Events =

    /// Identifies a new DirectoryVersion in its Service Bus message. The complete DirectoryVersion can exceed the message
    /// size limit, so it stays in actor storage.
    [<RequireQualifiedAccess>]
    type DirectoryVersionCreatedNotification =
        {
            DirectoryVersionId: DirectoryVersionId
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
        }

    /// The DirectoryVersion event types as Service Bus messages carry them. Only Created differs from
    /// DirectoryVersion.DirectoryVersionEventType, which is what actor storage holds.
    [<KnownType("GetKnownTypes"); RequireQualifiedAccess>]
    type DirectoryVersionNotificationType =
        | Created of directoryVersion: DirectoryVersionCreatedNotification
        | RecursiveSizeSet of recursiveSize: int64
        | LogicalDeleted of DeleteReason: DeleteReason
        | PhysicalDeleted
        | Undeleted

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<DirectoryVersionNotificationType>()

    /// A DirectoryVersion event as a Service Bus message carries it.
    [<RequireQualifiedAccess>]
    type DirectoryVersionNotification =
        {
            /// The DirectoryVersionNotificationType case that describes the event.
            Event: DirectoryVersionNotificationType
            /// The metadata of the stored event, unchanged.
            Metadata: EventMetadata
        }

        /// Builds the message content for a DirectoryVersion event.
        static member FromEvent(directoryVersionEvent: DirectoryVersion.DirectoryVersionEvent) =
            let notificationType =
                match directoryVersionEvent.Event with
                | DirectoryVersion.DirectoryVersionEventType.Created directoryVersion ->
                    DirectoryVersionNotificationType.Created
                        {
                            DirectoryVersionId = directoryVersion.DirectoryVersionId
                            OwnerId = directoryVersion.OwnerId
                            OrganizationId = directoryVersion.OrganizationId
                            RepositoryId = directoryVersion.RepositoryId
                        }
                | DirectoryVersion.DirectoryVersionEventType.RecursiveSizeSet recursiveSize -> DirectoryVersionNotificationType.RecursiveSizeSet recursiveSize
                | DirectoryVersion.DirectoryVersionEventType.LogicalDeleted deleteReason -> DirectoryVersionNotificationType.LogicalDeleted deleteReason
                | DirectoryVersion.DirectoryVersionEventType.PhysicalDeleted -> DirectoryVersionNotificationType.PhysicalDeleted
                | DirectoryVersion.DirectoryVersionEventType.Undeleted -> DirectoryVersionNotificationType.Undeleted

            { DirectoryVersionNotification.Event = notificationType; Metadata = directoryVersionEvent.Metadata }

    /// A discriminated union that holds all of the possible events for Grace. Used for publishing events to graceEventStream.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type GraceEvent =
        | OwnerEvent of Owner.OwnerEvent
        | BranchEvent of Branch.BranchEvent
        | DirectoryVersionEvent of DirectoryVersionNotification
        | OrganizationEvent of Organization.OrganizationEvent
        | ReferenceEvent of Reference.ReferenceEvent
        | RepositoryEvent of Repository.RepositoryEvent
        | WorkItemEvent of WorkItem.WorkItemEvent
        | PolicyEvent of Policy.PolicyEvent
        | ReviewEvent of Review.ReviewEvent
        | QueueEvent of Queue.PromotionQueueEvent
        | PromotionSetEvent of PromotionSet.PromotionSetEvent
        | ValidationSetEvent of Validation.ValidationSetEvent
        | ValidationResultEvent of Validation.ValidationResultEvent
        | ArtifactEvent of Artifact.ArtifactEvent
        | ApprovalRequestEvent of Webhooks.ApprovalRequestEvent
        | LibraryContentAvailableEvent of LibraryContentAvailable

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<GraceEvent>()

        /// Returns the display representation for this value.
        override this.ToString() =
            match this with
            | OwnerEvent e -> serialize e
            | BranchEvent e -> serialize e
            | DirectoryVersionEvent e -> serialize e
            | OrganizationEvent e -> serialize e
            | ReferenceEvent e -> serialize e
            | RepositoryEvent e -> serialize e
            | WorkItemEvent e -> serialize e
            | PolicyEvent e -> serialize e
            | ReviewEvent e -> serialize e
            | QueueEvent e -> serialize e
            | PromotionSetEvent e -> serialize e
            | ValidationSetEvent e -> serialize e
            | ValidationResultEvent e -> serialize e
            | ArtifactEvent e -> serialize e
            | ApprovalRequestEvent e -> serialize e
            | LibraryContentAvailableEvent e -> serialize e
