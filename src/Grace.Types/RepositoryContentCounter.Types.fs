namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains repository content counter helpers.
module RepositoryContentCounter =

    /// Represents repository content counter lifecycle state.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterLifecycleState =
        | NotReferenced
        | Referenced

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterLifecycleState>()

    /// Identifies the bounded counter operation recorded by the latest completed change.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterChangeOperation =
        | Added
        | Removed

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterChangeOperation>()

    /// Records the latest completed count transition without retaining a lifetime operation history.
    [<GenerateSerializer>]
    type RepositoryContentCounterCompletedChange =
        {
            [<Id(0u)>]
            OperationId: RepositoryContentCounterOperationId
            [<Id(1u)>]
            Operation: RepositoryContentCounterChangeOperation
            [<Id(2u)>]
            PreviousCount: ReferenceCount
            [<Id(3u)>]
            CurrentCount: ReferenceCount
            [<Id(4u)>]
            Revision: int64
        }

    /// The most removals one manifest's counter keeps waiting for their callers' confirmation. A new removal past it is
    /// refused before any change, so the counter document never grows without limit.
    [<Literal>]
    let MaximumPendingRemovals = 128

    /// How long a physical deletion that found its manifest counter full waits before its reminder retries. The
    /// reminder service checks for due reminders once a minute, so a shorter wait would not run any sooner.
    let CounterCapacityRetryDelay = NodaTime.Duration.FromMinutes 1.0

    /// The first DirectoryVersion add and the workflow that must finish before another count change.
    [<GenerateSerializer>]
    type RepositoryContentCounterFirstFanOut =
        {
            [<Id(0u)>]
            Change: RepositoryContentCounterCompletedChange
            [<Id(1u)>]
            WorkflowOperationId: ManifestContributionWorkflowOperationId
        }

    /// One storage meter change committed with a zero crossing that the repository's storage meter has not released yet.
    /// The revision is the counter revision of the crossing, so (StoragePoolId, ManifestAddress, Revision) names it once.
    [<GenerateSerializer>]
    type RepositoryStorageMeterChange =
        {
            [<Id(0u)>]
            Revision: int64
            [<Id(1u)>]
            LogicalBytesDelta: int64
            /// When the counter's own clock recorded the crossing, written in the same snapshot as the count. It is never
            /// the caller's metadata time or the time the storage meter applies the change.
            [<Id(2u)>]
            RecordedAt: Instant
        }

    /// Represents repository content counter command.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterCommand =
        | AddReference of
            operationId: RepositoryContentCounterOperationId *
            repositoryId: RepositoryId *
            storagePoolId: StoragePoolId *
            manifestAddress: ManifestAddress *
            logicalSize: int64
        | RemoveReference of
            operationId: RepositoryContentCounterOperationId *
            repositoryId: RepositoryId *
            storagePoolId: StoragePoolId *
            manifestAddress: ManifestAddress

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterCommand>()

    /// Carries one repair-only logical count increase guarded by an exact actor revision.
    [<GenerateSerializer>]
    type RepositoryContentCounterRepairCommand =
        {
            [<Id(0u)>]
            OperationId: RepositoryContentCounterOperationId
            [<Id(1u)>]
            RepositoryId: RepositoryId
            [<Id(2u)>]
            StoragePoolId: StoragePoolId
            [<Id(3u)>]
            ManifestAddress: ManifestAddress
            [<Id(4u)>]
            ExpectedRevision: int64
            [<Id(5u)>]
            RebuiltCount: ReferenceCount
        }

    /// Represents repository content counter event type.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterEventType =
        | ReferenceAdded of
            operationId: RepositoryContentCounterOperationId *
            repositoryId: RepositoryId *
            storagePoolId: StoragePoolId *
            manifestAddress: ManifestAddress *
            logicalSize: int64
        | ReferenceRemoved of operationId: RepositoryContentCounterOperationId
        /// The caller confirmed that the removal's manifest edge is gone, so its pending entry is no longer needed.
        | ReferenceRemovalCompleted of operationId: RepositoryContentCounterOperationId

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterEventType>()

    /// Represents repository content counter intent.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterIntent =
        | IncrementManifestReferenceCount of
            repositoryId: RepositoryId *
            storagePoolId: StoragePoolId *
            manifestAddress: ManifestAddress *
            counterRevision: int64
        | DecrementManifestReferenceCount of
            repositoryId: RepositoryId *
            storagePoolId: StoragePoolId *
            manifestAddress: ManifestAddress *
            counterRevision: int64

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterIntent>()

    /// Represents the repository content counter event contract.
    [<GenerateSerializer>]
    type RepositoryContentCounterEvent =
        {
            [<Id(0u)>]
            Event: RepositoryContentCounterEventType
            [<Id(1u)>]
            Metadata: EventMetadata
        }

    /// Represents repository content counter dto.
    [<GenerateSerializer>]
    type RepositoryContentCounterDto =
        {
            [<Id(0u)>]
            Class: string
            [<Id(1u)>]
            RepositoryId: RepositoryId
            [<Id(2u)>]
            StoragePoolId: StoragePoolId
            [<Id(3u)>]
            ManifestAddress: ManifestAddress
            [<Id(4u)>]
            Count: ReferenceCount
            [<Id(5u)>]
            Revision: int64
            [<Id(6u)>]
            LastCompletedChange: RepositoryContentCounterCompletedChange option
            /// Retains one exact add until its dependent workflow and Library receipt are durable.
            [<Id(7u)>]
            PendingTrackedAdd: RepositoryContentCounterCompletedChange option
            /// The manifest's logical size, recorded by the first add so every release subtracts the same number.
            [<Id(8u)>]
            LogicalSize: int64
            /// Zero crossings committed with the count that the repository's storage meter has not released yet.
            [<Id(9u)>]
            PendingMeterChanges: RepositoryStorageMeterChange list
            /// The length of `PendingMeterChanges`, stored as a plain number so the meter's partition query can filter
            /// on it through the Cosmos index; `ARRAY_LENGTH` cannot use the index and would scan every counter.
            /// Change it only through `WithPendingMeterChanges`.
            [<Id(10u)>]
            PendingMeterChangeCount: int
            /// Removals applied but not yet confirmed by their caller, written in the same snapshot as the decrement, so
            /// a retry replays the original change instead of decrementing again. At most `MaximumPendingRemovals`.
            [<Id(11u)>]
            PendingRemovals: RepositoryContentCounterCompletedChange list
            /// How many of `Count`'s holders are Library content, which has no DirectoryVersion edge. It moves only in the
            /// snapshot write of a newly applied Library tracked add. `None` means unknown: a counter stored before this
            /// field existed. It is never defaulted to zero and never backfilled, and no count decision reads it yet.
            [<Id(12u)>]
            LibraryHolderCount: int64 option
            /// The manifest supplies the ordered blocks again on recovery.
            [<Id(13u)>]
            PendingFirstFanOut: RepositoryContentCounterFirstFanOut option
        }

        /// Preserves the established read name while the durable snapshot stores the contract's `Count` field.
        member this.ReferenceCount = this.Count

        /// Derives lifecycle from the bounded current count instead of persisting duplicate state.
        member this.LifecycleState =
            if this.Count = 0L then
                RepositoryContentCounterLifecycleState.NotReferenced
            else
                RepositoryContentCounterLifecycleState.Referenced

        /// Projects the latest operation identity for existing callers without persisting another field.
        member this.LastOperationId =
            this.LastCompletedChange
            |> Option.map (fun change -> change.OperationId)

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof RepositoryContentCounterDto
                RepositoryId = RepositoryId.Empty
                StoragePoolId = String.Empty
                ManifestAddress = String.Empty
                Count = 0L
                Revision = 0L
                LastCompletedChange = None
                PendingTrackedAdd = None
                PendingFirstFanOut = None
                LogicalSize = 0L
                PendingMeterChanges = []
                PendingMeterChangeCount = 0
                PendingRemovals = []
                // A counter with no stored document has no holders at all, so its Library subtotal is known exactly.
                LibraryHolderCount = Some 0L
            }

        /// Replaces the pending meter changes and their stored count together, so the count the query filters on
        /// always matches the list.
        static member WithPendingMeterChanges (changes: RepositoryStorageMeterChange list) (counter: RepositoryContentCounterDto) =
            { counter with PendingMeterChanges = changes; PendingMeterChangeCount = changes.Length }

        /// Appends the storage meter change for a count that crossed zero at `revision`, using the recorded size and the
        /// counter's `recordedAt` clock reading.
        static member WithMeterChangeForCrossing previousCount nextCount revision (recordedAt: Instant) (counter: RepositoryContentCounterDto) =
            let delta =
                if previousCount = 0L && nextCount > 0L then counter.LogicalSize
                elif previousCount > 0L && nextCount = 0L then -counter.LogicalSize
                else 0L

            if delta = 0L then
                counter
            else
                counter
                |> RepositoryContentCounterDto.WithPendingMeterChanges(
                    counter.PendingMeterChanges
                    @ [
                        { Revision = revision; LogicalBytesDelta = delta; RecordedAt = recordedAt }
                    ]
                )

        /// Creates the DTO shape used to carry partial updates without mutating the persisted aggregate directly. A zero
        /// crossing records its storage meter change at `recordedAt`, the counter's own clock reading.
        static member UpdateDto (recordedAt: Instant) counterEvent current =
            match counterEvent.Event with
            | RepositoryContentCounterEventType.ReferenceAdded (operationId, repositoryId, storagePoolId, manifestAddress, logicalSize) ->
                let nextCount = current.Count + 1L

                { current with
                    RepositoryId =
                        if current.RepositoryId = RepositoryId.Empty then
                            repositoryId
                        else
                            current.RepositoryId
                    StoragePoolId =
                        if String.IsNullOrWhiteSpace current.StoragePoolId then
                            storagePoolId
                        else
                            current.StoragePoolId
                    ManifestAddress =
                        if String.IsNullOrWhiteSpace current.ManifestAddress then
                            manifestAddress
                        else
                            current.ManifestAddress
                    Count = nextCount
                    Revision = current.Revision + 1L
                    LogicalSize = if current.LogicalSize = 0L then logicalSize else current.LogicalSize
                    LastCompletedChange =
                        Some
                            {
                                OperationId = operationId
                                Operation = RepositoryContentCounterChangeOperation.Added
                                PreviousCount = current.Count
                                CurrentCount = nextCount
                                Revision = current.Revision + 1L
                            }
                }
                |> RepositoryContentCounterDto.WithMeterChangeForCrossing current.Count nextCount (current.Revision + 1L) recordedAt
            | RepositoryContentCounterEventType.ReferenceRemoved operationId ->
                let nextReferenceCount = max 0L (current.Count - 1L)

                let removal =
                    {
                        OperationId = operationId
                        Operation = RepositoryContentCounterChangeOperation.Removed
                        PreviousCount = current.Count
                        CurrentCount = nextReferenceCount
                        Revision = current.Revision + 1L
                    }

                { current with
                    Count = nextReferenceCount
                    Revision = current.Revision + 1L
                    LastCompletedChange = Some removal
                    PendingRemovals = current.PendingRemovals @ [ removal ]
                }
                |> RepositoryContentCounterDto.WithMeterChangeForCrossing current.Count nextReferenceCount (current.Revision + 1L) recordedAt
            | RepositoryContentCounterEventType.ReferenceRemovalCompleted operationId ->
                // Confirmation only prunes the replay entry; the count, revision, and last change stay as they are.
                { current with
                    PendingRemovals =
                        current.PendingRemovals
                        |> List.filter (fun pending -> pending.OperationId <> operationId)
                }

    /// Reads and writes the counter's stored document. Grace's F# JSON options require every record field, so a
    /// document stored before `PendingRemovals` existed gets that one field as an empty list, and one without
    /// `LibraryHolderCount` reads it as unknown; every other field stays required, and the document written is exactly
    /// the `RepositoryContentCounterDto`.
    type RepositoryContentCounterStateJsonConverter() =
        inherit System.Text.Json.Serialization.JsonConverter<RepositoryContentCounterState>()

        override _.Read(reader, _, options) =
            match System.Text.Json.Nodes.JsonNode.Parse(&reader) with
            | :? System.Text.Json.Nodes.JsonObject as document ->
                let comparison =
                    if options.PropertyNameCaseInsensitive then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal

                let hasProperty name =
                    document
                    |> Seq.exists (fun property -> String.Equals(property.Key, name, comparison))

                if not (hasProperty "PendingRemovals") then
                    document["PendingRemovals"] <- System.Text.Json.Nodes.JsonArray()

                // A document stored before the field existed lacks it, and reads as unknown, never as zero. An unknown
                // subtotal is written as null and reads back the same way.
                if not (hasProperty "LibraryHolderCount") then
                    document["LibraryHolderCount"] <- null

                RepositoryContentCounterState(System.Text.Json.JsonSerializer.Deserialize<RepositoryContentCounterDto>(document, options))
            | _ -> raise (System.Text.Json.JsonException("A repository content counter document must be a JSON object."))

        override _.Write(writer, value, options) = System.Text.Json.JsonSerializer.Serialize(writer, value.Counter, options)

    /// The counter grain's persisted state: one `RepositoryContentCounterDto`, stored as that document.
    and [<System.Text.Json.Serialization.JsonConverter(typeof<RepositoryContentCounterStateJsonConverter>)>] RepositoryContentCounterState
        (
            counter: RepositoryContentCounterDto
        ) =

        /// Starts an activation with no stored document at the default counter.
        new() = RepositoryContentCounterState(RepositoryContentCounterDto.Default)

        /// The stored counter snapshot.
        member _.Counter = counter

    /// Represents repository content counter decision.
    [<GenerateSerializer>]
    type RepositoryContentCounterDecision =
        {
            [<Id(0u)>]
            Counter: RepositoryContentCounterDto
            [<Id(1u)>]
            OperationId: RepositoryContentCounterOperationId
            [<Id(2u)>]
            Events: RepositoryContentCounterEvent list
            [<Id(3u)>]
            Intents: RepositoryContentCounterIntent list
            [<Id(4u)>]
            WasIdempotentReplay: bool
            [<Id(5u)>]
            Message: string
        }

    /// The counter's answer to a removal it keeps until the caller confirms the manifest edge is gone.
    [<KnownType("GetKnownTypes")>]
    type RepositoryContentCounterRemoval =
        /// The removal was applied now, or replayed with its original crossing and revision.
        | Removed of decision: RepositoryContentCounterDecision
        /// The counter already holds `MaximumPendingRemovals` unconfirmed removals. Nothing changed; the caller retries
        /// later, after confirmations drain the list.
        | AtCapacity of pendingRemovalCount: int

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<RepositoryContentCounterRemoval>()
