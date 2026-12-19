namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Runtime.Serialization
open System.Runtime.CompilerServices
open System.Runtime.ExceptionServices
open System.Threading.Tasks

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

    /// Writes an event-sourced actor's state after it appended an event (#1162). If the write fails, the activation
    /// retires before the failure propagates, so the next message reloads durable history instead of deciding from an
    /// event that may never have been stored. Same approach as RepositoryStorageMeter's RetireActivation.
    let writeStateOrRetireActivation (state: IPersistentState<'TState>) (retireActivation: unit -> unit) : Task =
        task {
            let! writeError =
                task {
                    try
                        do! state.WriteStateAsync()
                        return None
                    with
                    | ex -> return Some ex
                }

            match writeError with
            | Some ex ->
                retireActivation ()
                ExceptionDispatchInfo.Throw ex
            | None -> ()
        }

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

        /// Classifies a Branch event for the physical-deletion guard and the Reference cascade (#1405).
        let branchDeletionEvent (branchEvent: global.Grace.Types.Branch.BranchEvent) =
            match branchEvent.Event with
            | global.Grace.Types.Branch.BranchEventType.LogicalDeleted _ -> Some(LogicalDeletion branchEvent.Metadata.CorrelationId)
            | global.Grace.Types.Branch.BranchEventType.Undeleted
            | global.Grace.Types.Branch.BranchEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None

        /// Classifies a Reference event for the physical-deletion guard and the Reference cascade (#1405).
        let referenceDeletionEvent (referenceEvent: global.Grace.Types.Reference.ReferenceEvent) =
            match referenceEvent.Event with
            | global.Grace.Types.Reference.ReferenceEventType.LogicalDeleted _ -> Some(LogicalDeletion referenceEvent.Metadata.CorrelationId)
            | global.Grace.Types.Reference.ReferenceEventType.Undeleted
            | global.Grace.Types.Reference.ReferenceEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None

        /// Classifies a Repository event for the physical-deletion guard.
        let repositoryDeletionEvent (repositoryEvent: global.Grace.Types.Repository.RepositoryEvent) =
            match repositoryEvent.Event with
            | global.Grace.Types.Repository.RepositoryEventType.LogicalDeleted _ -> Some(LogicalDeletion repositoryEvent.Metadata.CorrelationId)
            | global.Grace.Types.Repository.RepositoryEventType.Undeleted
            | global.Grace.Types.Repository.RepositoryEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None
