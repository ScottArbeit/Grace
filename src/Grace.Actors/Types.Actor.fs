namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open Orleans
open System
open System.Runtime.Serialization
open System.Runtime.CompilerServices

/// Groups Orleans actor helpers for types keys, proxies, state, or workflow transitions.
module Types =

    /// Wraps timing flag records exchanged by actor queries or projections.
    type TimingFlag =
        | Initial
        | BeforeRetrieveState
        | AfterRetrieveState
        | BeforeSaveState
        | AfterSaveState
        | BeforeStorageQuery
        | AfterStorageQuery
        | BeforeGettingCorrelationIdFromMemoryCache
        | AfterGettingCorrelationIdFromMemoryCache
        | BeforeSettingCorrelationIdInMemoryCache
        | AfterSettingCorrelationIdInMemoryCache
        | Final

    /// Wraps timing records exchanged by actor queries or projections.
    type Timing =
        {
            Time: Instant
            ActorStateName: string
            Flag: TimingFlag
        }

        /// Captures the timing flag, actor state name, and timestamp for a timing entry.
        static member Create (flag: TimingFlag) actorStateName = { Time = getCurrentInstant (); ActorStateName = actorStateName; Flag = flag }

    /// A delete-related event, as the physical-deletion guard sees it (#1162).
    type DeletionEvent =
        /// A logical deletion, with the correlation ID its physical-deletion reminder carries.
        | LogicalDeletion of CorrelationId
        /// An undelete or a physical deletion: no logical deletion is current after it.
        | DeletionEnded

    /// Decides whether a physical-deletion reminder may erase an owner, organization, or repository (#1162). A reminder
    /// may erase only while the most recent delete-related event is the logical deletion that scheduled it, so an
    /// undelete, or a later deletion with its own reminder, makes an earlier reminder a no-op.
    module PhysicalDeletionGuard =

        /// True when the most recent delete-related event is a logical deletion with `reminderCorrelationId`.
        let isCurrentDeletion (classify: 'TEvent -> DeletionEvent option) (events: seq<'TEvent>) (reminderCorrelationId: CorrelationId) =
            match events |> Seq.choose classify |> Seq.tryLast with
            | Some (LogicalDeletion correlationId) -> correlationId = reminderCorrelationId
            | Some DeletionEnded
            | None -> false

        /// Classifies an Owner event for the physical-deletion guard.
        let ownerDeletionEvent (ownerEvent: global.Grace.Types.Owner.OwnerEvent) =
            match ownerEvent.Event with
            | global.Grace.Types.Owner.OwnerEventType.LogicalDeleted _ -> Some(LogicalDeletion ownerEvent.Metadata.CorrelationId)
            | global.Grace.Types.Owner.OwnerEventType.Undeleted
            | global.Grace.Types.Owner.OwnerEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None

        /// Classifies an Organization event for the physical-deletion guard.
        let organizationDeletionEvent (organizationEvent: global.Grace.Types.Organization.OrganizationEvent) =
            match organizationEvent.Event with
            | global.Grace.Types.Organization.OrganizationEventType.LogicalDeleted _ -> Some(LogicalDeletion organizationEvent.Metadata.CorrelationId)
            | global.Grace.Types.Organization.OrganizationEventType.Undeleted
            | global.Grace.Types.Organization.OrganizationEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None

        /// Classifies a Repository event for the physical-deletion guard.
        let repositoryDeletionEvent (repositoryEvent: global.Grace.Types.Repository.RepositoryEvent) =
            match repositoryEvent.Event with
            | global.Grace.Types.Repository.RepositoryEventType.LogicalDeleted _ -> Some(LogicalDeletion repositoryEvent.Metadata.CorrelationId)
            | global.Grace.Types.Repository.RepositoryEventType.Undeleted
            | global.Grace.Types.Repository.RepositoryEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None
