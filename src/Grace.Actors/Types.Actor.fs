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
        /// An undelete, or a physical deletion that started or finished: no logical deletion is current after it.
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
            | global.Grace.Types.Repository.RepositoryEventType.PhysicalDeletionStarted
            | global.Grace.Types.Repository.RepositoryEventType.PhysicalDeleted -> Some DeletionEnded
            | _ -> None

    /// Chooses which existing References a Branch Reveal makes Public (#1521).
    module BranchRevealHistory =

        /// Returns the ReferenceId when the Branch Reveal saved at `revealedAt` makes this Reference Public, given the
        /// Reference's stored events in order.
        ///
        /// The Reference's original Created event decides both rules, whatever happened to the Reference since:
        /// - It was stored strictly before the Branch Reveal. An equal timestamp is outside the cutoff.
        /// - A PromotionSet didn't create it. Every Reference a PromotionSet creates names that set in the event's links.
        ///
        /// A Reference that is already Public or is logically deleted needs no Reveal.
        let tryGetEligibleReferenceId (revealedAt: NodaTime.Instant) (referenceEvents: global.Grace.Types.Reference.ReferenceEvent array) =
            match Array.tryHead referenceEvents with
            | Some { Event = global.Grace.Types.Reference.ReferenceEventType.Created (referenceId, _, _, _, _, _, _, _, _, _, links, _); Metadata = metadata } when
                metadata.Timestamp < revealedAt
                && not
                   <| Seq.exists
                       (function
                       | ReferenceLinkType.IncludedInPromotionSet _ -> true
                       | _ -> false)
                       links
                ->
                let referenceDto =
                    referenceEvents
                    |> Array.fold
                        (fun current referenceEvent ->
                            current
                            |> global.Grace.Types.Reference.ReferenceDto.UpdateDto referenceEvent)
                        global.Grace.Types.Reference.ReferenceDto.Default

                if referenceDto.Visibility = global.Grace.Types.Visibility.ResourceVisibility.Private
                   && referenceDto.DeletedAt.IsNone then
                    Some referenceId
                else
                    None
            | _ -> None

    /// Plans the Reference cascade of a Branch's delete-related history (#1405). The subscriber carries the plan out when
    /// Service Bus delivers a Branch LogicalDeleted or Undeleted event, and the Branch's physical-deletion reminder reads
    /// it to tell whether the References still need the current delete's cascade.
    module ReferenceCascade =

        /// The metadata property a Branch LogicalDeleted event carries only when the Branch's physical-deletion reminder
        /// sends it again because the References never followed it (#1405, decision 13A): the original delete's time, in
        /// extended ISO form. The cascade passes it to each Reference's delete, whose physical-deletion reminder then
        /// counts the retention from that time. A normally delivered event never carries it.
        [<Literal>]
        let RetentionStartsAt = "RetentionStartsAt"

        /// The time left of `retention` counted from the `RetentionStartsAt` value in `properties`, or none left once it
        /// has passed. Without that value, or with one that doesn't parse, the whole retention counts from `now`.
        let remainingRetention (properties: System.Collections.Generic.IDictionary<string, string>) (retention: NodaTime.Duration) (now: NodaTime.Instant) =
            match properties.TryGetValue RetentionStartsAt with
            | true, value ->
                let parsed = NodaTime.Text.InstantPattern.ExtendedIso.Parse value

                if parsed.Success then
                    let remaining = retention - (now - parsed.Value)
                    if remaining > NodaTime.Duration.Zero then remaining else NodaTime.Duration.Zero
                else
                    retention
            | _ -> retention

        /// What the cascade does to one Reference of a deleted or undeleted Branch.
        type Step =
            /// Logically deletes the Reference with the given Branch LogicalDeleted event's CorrelationId and retention.
            | DeleteWith of global.Grace.Types.Branch.BranchEvent
            /// Undeletes the Reference with the given Branch Undeleted event's CorrelationId.
            | RestoreWith of CorrelationId
            /// Undeletes a Reference an undone delete deleted, with the undelete that undid it, then deletes it with the
            /// current delete. Storing that undelete first makes the Reference refuse a stale restore that carries it.
            | RedeleteWith of CorrelationId * global.Grace.Types.Branch.BranchEvent

        /// Reads a Branch's LogicalDeleted and Undeleted events, in order, and returns each undone delete's CorrelationId
        /// mapped to the undelete that undid it, and the deletes after the last undelete, which are current.
        let deletionHistory (branchEvents: seq<global.Grace.Types.Branch.BranchEvent>) =
            let undoneBy = Collections.Generic.Dictionary<CorrelationId, CorrelationId>()
            let currentDeletes = Collections.Generic.List<global.Grace.Types.Branch.BranchEvent>()

            for stored in branchEvents do
                match stored.Event with
                | global.Grace.Types.Branch.BranchEventType.LogicalDeleted _ -> currentDeletes.Add stored
                | global.Grace.Types.Branch.BranchEventType.Undeleted ->
                    for undone in currentDeletes do
                        undoneBy[undone.Metadata.CorrelationId] <- stored.Metadata.CorrelationId

                    currentDeletes.Clear()
                | _ -> ()

            undoneBy, List.ofSeq currentDeletes

        /// Plans one step for each Reference of the Branch that isn't in line with `deletion`, the delete the References
        /// follow, or with the Branch being live when `deletion` is None.
        ///
        /// - With a delete, every live Reference it hasn't already deleted is deleted, and every Reference an undone
        ///   delete deleted is deleted again after storing the undelete that undid it.
        /// - Without one, every Reference whose latest delete is an undone delete is restored with the undelete that
        ///   undid it. A Reference deleted on its own keeps its own delete.
        let plan
            (deletion: global.Grace.Types.Branch.BranchEvent option)
            (undoneBy: Collections.Generic.Dictionary<CorrelationId, CorrelationId>)
            (histories: global.Grace.Types.Reference.ReferenceEvent array array)
            =
            histories
            |> Array.choose (fun referenceEvents ->
                let referenceDto =
                    referenceEvents
                    |> Array.fold
                        (fun current referenceEvent ->
                            current
                            |> global.Grace.Types.Reference.ReferenceDto.UpdateDto referenceEvent)
                        global.Grace.Types.Reference.ReferenceDto.Default

                let deletedBy =
                    match referenceEvents
                          |> Seq.choose PhysicalDeletionGuard.referenceDeletionEvent
                          |> Seq.tryLast
                        with
                    | Some (LogicalDeletion deletedBy) -> Some deletedBy
                    | _ -> None

                /// Reports whether the Reference already stored an event with the CorrelationId.
                let stored (eventCorrelationId: CorrelationId) =
                    referenceEvents
                    |> Array.exists (fun referenceEvent -> referenceEvent.Metadata.CorrelationId = eventCorrelationId)

                let step =
                    match deletion, deletedBy with
                    | Some deletion, None when not (stored deletion.Metadata.CorrelationId) -> Some(DeleteWith deletion)
                    | Some deletion, Some deletedBy when
                        undoneBy.ContainsKey deletedBy
                        && not (stored deletion.Metadata.CorrelationId)
                        ->
                        Some(RedeleteWith(undoneBy[deletedBy], deletion))
                    | None, Some deletedBy when undoneBy.ContainsKey deletedBy -> Some(RestoreWith undoneBy[deletedBy])
                    | _ -> None

                step
                |> Option.map (fun step -> referenceDto.ReferenceId, step))
