namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types.ContentBlockMetadata
open Grace.Types.Reminder
open Grace.Types.Common
open Grace.Types.UploadSession
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Groups Orleans actor helpers for upload session keys, proxies, state, or workflow transitions.
module UploadSession =

    let private actorName = ActorName.UploadSession

    /// Maps a UploadSession command case to the operation name used in idempotency and diagnostics.
    let commandName command =
        match command with
        | UploadSessionCommand.Start _ -> "Start"
        | UploadSessionCommand.IssueDedupeDiscovery _ -> "IssueDedupeDiscovery"
        | UploadSessionCommand.RegisterBlockUploadIntent _ -> "RegisterBlockUploadIntent"
        | UploadSessionCommand.ConfirmBlockUploaded _ -> "ConfirmBlockUploaded"
        | UploadSessionCommand.ClaimReuseRanges _ -> "ClaimReuseRanges"
        | UploadSessionCommand.FinalizeManifest _ -> "FinalizeManifest"
        | UploadSessionCommand.Abandon _ -> "Abandon"
        | UploadSessionCommand.Expire _ -> "Expire"
        | UploadSessionCommand.DeletePhysicalState _ -> "DeletePhysicalState"

    /// Extracts the client operation id that lets command retries match previously emitted events.
    let operationId command =
        match command with
        | UploadSessionCommand.Start start -> start.OperationId
        | UploadSessionCommand.IssueDedupeDiscovery discovery when isNull (box discovery) -> String.Empty
        | UploadSessionCommand.IssueDedupeDiscovery discovery -> discovery.OperationId
        | UploadSessionCommand.RegisterBlockUploadIntent intent -> intent.OperationId
        | UploadSessionCommand.ConfirmBlockUploaded confirmation -> confirmation.OperationId
        | UploadSessionCommand.ClaimReuseRanges claim when isNull (box claim) -> String.Empty
        | UploadSessionCommand.ClaimReuseRanges claim -> claim.OperationId
        | UploadSessionCommand.FinalizeManifest finalize when isNull (box finalize) -> String.Empty
        | UploadSessionCommand.FinalizeManifest finalize -> finalize.OperationId
        | UploadSessionCommand.Abandon operationId -> operationId
        | UploadSessionCommand.Expire operationId -> operationId
        | UploadSessionCommand.DeletePhysicalState operationId -> operationId

    /// Builds cleanup operation id data needed by the UploadSession actor.
    let createCleanupOperationId operationId = $"{operationId}:cleanup"

    /// Builds cleanup reminder state data needed by the UploadSession actor.
    let createCleanupReminderState uploadSessionId repositoryId operationId correlationId =
        {
            UploadSessionId = uploadSessionId
            RepositoryId = repositoryId
            OperationId = createCleanupOperationId operationId
            DeleteReason = "UploadSession coordination state retention window elapsed."
            CorrelationId = correlationId
        }

    /// The id of an upload session's one cleanup Reminder (#1276), derived and never stored: the same session always
    /// names the same Reminder, across activations and retries, so moving its deadline rewrites that Reminder in place.
    /// A client chooses the UploadSessionId, so the id is scoped by repository as the session's own grain key is. It is
    /// a custom SHA-256 name-based mapping, so it carries the RFC 9562 version 8 bits, which also keep it apart from every
    /// version 4 `ReminderId.NewGuid()`. It reads no clock and does no I/O.
    let internal cleanupReminderId (repositoryId: RepositoryId) (uploadSessionId: UploadSessionId) : ReminderId =
        let preimage = $"grace.upload-session.cleanup-reminder.v1\n{repositoryId:D}\n{uploadSessionId:N}"
        let value = (Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes preimage))[0..15]
        value[6] <- (value[6] &&& 0x0Fuy) ||| 0x80uy
        value[8] <- (value[8] &&& 0x3Fuy) ||| 0x80uy
        // Read in RFC 9562 byte order, so the version and variant bits land where `Guid.Version` reads them.
        Guid(ReadOnlySpan<byte>(value), true)

    /// Coordinates event operation id logic for the UploadSession actor.
    let private eventOperationId uploadSessionEvent =
        match uploadSessionEvent.Event with
        | UploadSessionEventType.Started start -> start.OperationId
        | UploadSessionEventType.Abandoned operationId -> operationId
        | UploadSessionEventType.Expired operationId -> operationId
        | UploadSessionEventType.Finalized (operationId, _) -> operationId
        | UploadSessionEventType.CleanupReminderScheduled _ -> String.Empty
        | UploadSessionEventType.PhysicalStateDeleted operationId -> operationId
        | UploadSessionEventType.BlockUploadIntentRegistered (operationId, _) -> operationId
        | UploadSessionEventType.BlockUploadConfirmed (operationId, _) -> operationId
        | UploadSessionEventType.DedupeDiscoveryIssued (operationId, _) -> operationId
        | UploadSessionEventType.ReuseRangesClaimed (operationId, _) -> operationId

    /// Checks whether the operation id has already produced a persisted event.
    let private hasAppliedOperationId (events: seq<UploadSessionEvent>) operationId =
        events
        |> Seq.exists (fun uploadSessionEvent -> eventOperationId uploadSessionEvent = operationId)

    /// Checks whether the block-upload confirmation operation id was already persisted.
    let private hasAppliedBlockUploadConfirmedOperationId (events: seq<UploadSessionEvent>) operationId =
        events
        |> Seq.exists (fun uploadSessionEvent ->
            match uploadSessionEvent.Event with
            | UploadSessionEventType.BlockUploadConfirmed (eventOperationId, _) -> eventOperationId = operationId
            | _ -> false)

    /// Applies events changes to the UploadSession actor state.
    let private applyEvents (events: UploadSessionEvent list) (session: UploadSessionDto) =
        events
        |> List.fold (fun current event -> UploadSessionDto.UpdateDto event current) session

    /// Coordinates compact events for physical state cleanup logic for the UploadSession actor.
    let compactEventsForPhysicalStateCleanup (events: seq<UploadSessionEvent>) =
        events
        |> Seq.filter (fun uploadSessionEvent ->
            match uploadSessionEvent.Event with
            | UploadSessionEventType.Started _
            | UploadSessionEventType.Abandoned _
            | UploadSessionEventType.Expired _
            | UploadSessionEventType.Finalized _
            | UploadSessionEventType.CleanupReminderScheduled _
            | UploadSessionEventType.PhysicalStateDeleted _ -> true
            | UploadSessionEventType.BlockUploadIntentRegistered _
            | UploadSessionEventType.BlockUploadConfirmed _
            | UploadSessionEventType.DedupeDiscoveryIssued _
            | UploadSessionEventType.ReuseRangesClaimed _ -> false)
        |> Seq.toList

    /// Coordinates ok decision logic for the UploadSession actor.
    let private okDecision (session: UploadSessionDto) operationId (events: UploadSessionEvent list) wasReplay message =
        Ok { Session = applyEvents events session; OperationId = operationId; Events = events; WasIdempotentReplay = wasReplay; Message = message }

    /// Coordinates grace error logic for the UploadSession actor.
    let private graceError correlationId message = GraceError.Create message correlationId

    /// Records a cleanup reminder for `operationId`, due at `reminderTime`.
    let private cleanupEventsDueAt operationId reminderTime (metadata: EventMetadata) =
        let cleanupOperationId = createCleanupOperationId operationId

        [
            { Event = UploadSessionEventType.CleanupReminderScheduled(cleanupOperationId, reminderTime); Metadata = metadata }
        ]

    /// Coordinates cleanup events logic for the UploadSession actor.
    let private cleanupEvents (session: UploadSessionDto) operationId (metadata: EventMetadata) =
        cleanupEventsDueAt operationId (metadata.Timestamp.Plus(DefaultPhysicalDeletionReminderDuration)) metadata

    /// When a finalized upload session's cleanup is due: a fixed retention after its first durable completion, so a
    /// retry or a restart never moves it, and no request's clock stands in for it (#1145). The Finalized event sets
    /// CompletedAt, so every finalized session has one.
    let private finalizeCleanupDueAt (session: UploadSessionDto) =
        match session.CompletedAt with
        | Some completedAt -> completedAt.Plus(DefaultPhysicalDeletionReminderDuration)
        | None -> invalidOp "A finalized upload session has no CompletedAt."

    /// Coordinates should schedule finalize cleanup reminder logic for the UploadSession actor.
    let internal shouldScheduleFinalizeCleanupReminder (session: UploadSessionDto) (finalize: FinalizeManifest) =
        if
            isNull (box finalize)
            || session.LifecycleState = UploadSessionLifecycleState.StateDeleted
        then
            false
        else
            let expectedCleanupOperationId = createCleanupOperationId finalize.OperationId

            match session.CleanupReminderOperationId with
            | None -> true
            | Some cleanupOperationId when
                session.LifecycleState = UploadSessionLifecycleState.RetentionPending
                && session.CleanupReminderScheduledAt.IsNone
                && cleanupOperationId = expectedCleanupOperationId
                ->
                true
            | Some _ -> false

    /// Coordinates split finalize events logic for the UploadSession actor.
    let private splitFinalizeEvents (events: UploadSessionEvent list) =
        let finalizedEvents = ResizeArray<UploadSessionEvent>()
        let retentionEvents = ResizeArray<UploadSessionEvent>()

        for uploadSessionEvent in events do
            match uploadSessionEvent.Event with
            | UploadSessionEventType.Finalized _ -> finalizedEvents.Add(uploadSessionEvent)
            | _ -> retentionEvents.Add(uploadSessionEvent)

        finalizedEvents |> Seq.toList, retentionEvents |> Seq.toList

    /// Coordinates terminal mutation error logic for the UploadSession actor.
    let private terminalMutationError (session: UploadSessionDto) command correlationId =
        match session.LifecycleState with
        | UploadSessionLifecycleState.Finalized -> Some(graceError correlationId $"UploadSession is finalized and cannot be changed by {commandName command}.")
        | UploadSessionLifecycleState.RetentionPending ->
            Some(graceError correlationId $"UploadSession is waiting for cleanup and cannot be changed by {commandName command}.")
        | UploadSessionLifecycleState.StateDeleted ->
            Some(graceError correlationId $"UploadSession physical state has been deleted and cannot be changed by {commandName command}.")
        | _ -> None

    /// Coordinates require started session logic for the UploadSession actor.
    let private requireStartedSession (session: UploadSessionDto) command correlationId =
        match terminalMutationError session command correlationId with
        | Some error -> Some error
        | None ->
            match session.LifecycleState with
            | UploadSessionLifecycleState.Started
            | UploadSessionLifecycleState.Discovering
            | UploadSessionLifecycleState.UploadingBlocks
            | UploadSessionLifecycleState.ClaimingRanges -> None
            | UploadSessionLifecycleState.NotStarted -> Some(graceError correlationId $"UploadSession must be started before {commandName command}.")
            | _ -> Some(graceError correlationId $"UploadSession cannot {commandName command} from {session.LifecycleState}.")

    /// Validates intent before the operation continues.
    let private validateIntent correlationId (intent: RegisterBlockUploadIntent) =
        if String.IsNullOrWhiteSpace intent.ContentBlockAddress then
            Some(graceError correlationId "ContentBlockAddress is required.")
        elif intent.LogicalOffset < 0L then
            Some(graceError correlationId "LogicalOffset must be zero or greater.")
        elif intent.LogicalLength <= 0L then
            Some(graceError correlationId "LogicalLength must be greater than zero.")
        elif intent.ExpectedPayloadLength <= 0L then
            Some(graceError correlationId "ExpectedPayloadLength must be greater than zero.")
        else
            None

    /// Validates storage placement before the operation continues.
    let private validateStoragePlacement correlationId (placement: ContentBlockStoragePlacement) =
        if isNull (box placement) then
            Some(graceError correlationId "StoragePlacement is required.")
        elif String.IsNullOrWhiteSpace placement.StorageAccountName then
            Some(graceError correlationId "StoragePlacement.StorageAccountName is required.")
        elif String.IsNullOrWhiteSpace placement.StorageContainerName then
            Some(graceError correlationId "StoragePlacement.StorageContainerName is required.")
        elif String.IsNullOrWhiteSpace placement.ObjectKey then
            Some(graceError correlationId "StoragePlacement.ObjectKey is required.")
        else
            None

    /// Coordinates normalize hints logic for the UploadSession actor.
    let private normalizeHints (hints: ContentBlockReuseRangeHint array) = if isNull hints then Array.empty else hints

    /// Validates reuse hint before the operation continues.
    let private validateReuseHint correlationId (hint: ContentBlockReuseRangeHint) =
        if isNull (box hint) then
            Some(graceError correlationId "Reuse range hint is required.")
        elif String.IsNullOrWhiteSpace hint.StoragePoolId then
            Some(graceError correlationId "Reuse range hint StoragePoolId is required.")
        elif String.IsNullOrWhiteSpace hint.ContentBlockAddress then
            Some(graceError correlationId "Reuse range hint ContentBlockAddress is required.")
        elif hint.OrdinalStart < 0 then
            Some(graceError correlationId "Reuse range hint OrdinalStart must be zero or greater.")
        elif hint.OrdinalCount <= 0 then
            Some(graceError correlationId "Reuse range hint OrdinalCount must be greater than zero.")
        elif hint.MetadataVersion <= 0L then
            Some(graceError correlationId "Reuse range hint MetadataVersion must be greater than zero.")
        else
            None

    /// Coordinates same hint logic for the UploadSession actor.
    let private sameHint (left: ContentBlockReuseRangeHint) (right: ContentBlockReuseRangeHint) =
        left.StoragePoolId = right.StoragePoolId
        && left.ContentBlockAddress = right.ContentBlockAddress
        && left.OrdinalStart = right.OrdinalStart
        && left.OrdinalCount = right.OrdinalCount
        && left.MetadataVersion = right.MetadataVersion

    /// Coordinates claimed range key logic for the UploadSession actor.
    let private claimedRangeKey (range: ClaimedReuseRange) =
        $"{range.StoragePoolId}|{range.ContentBlockAddress}|{range.OrdinalStart}|{range.OrdinalCount}|{range.MetadataVersion}"

    /// Checks whether issue dedupe discovery is true for the UploadSession actor state.
    let private issueDedupeDiscovery (session: UploadSessionDto) (discovery: IssueDedupeDiscovery) (metadata: EventMetadata) =
        if discovery.MinimumReuseRunLength <= 0 then
            Error(graceError metadata.CorrelationId "MinimumReuseRunLength must be greater than zero.")
        elif discovery.ExpiresAt <= metadata.Timestamp then
            Error(graceError metadata.CorrelationId "Dedupe discovery ExpiresAt must be later than the issue timestamp.")
        else
            let hints = normalizeHints discovery.Hints

            match
                hints
                |> Array.tryPick (validateReuseHint metadata.CorrelationId)
                with
            | Some error -> Error error
            | None ->
                let snapshot: DedupeDiscoverySnapshot =
                    {
                        OperationId = discovery.OperationId
                        ExpiresAt = discovery.ExpiresAt
                        MinimumReuseRunLength = discovery.MinimumReuseRunLength
                        Hints = hints
                    }

                let events =
                    [
                        { Event = UploadSessionEventType.DedupeDiscoveryIssued(discovery.OperationId, snapshot); Metadata = metadata }
                    ]

                okDecision session discovery.OperationId events false "Dedupe discovery issued."

    /// Coordinates claim reuse range logic for the UploadSession actor.
    let private claimReuseRange correlationId timestamp (discovery: DedupeDiscoverySnapshot) (claimRange: ClaimReuseRange) =
        if isNull (box claimRange) then
            Error(graceError correlationId "Reuse range claim is required.")
        else
            match validateReuseHint correlationId claimRange.Hint with
            | Some error -> Error error
            | None ->
                let hint = claimRange.Hint

                if hint.OrdinalCount < discovery.MinimumReuseRunLength then
                    Error(graceError correlationId $"Reuse range is shorter than the minimum reuse run length {discovery.MinimumReuseRunLength}.")
                elif discovery.Hints
                     |> Array.exists (sameHint hint)
                     |> not then
                    Error(graceError correlationId "Reuse range hint was not issued by the active discovery.")
                elif isNull (box claimRange.Metadata) then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata is required.")
                elif claimRange.Metadata.StoragePoolId
                     <> hint.StoragePoolId then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata StoragePoolId does not match the reuse range hint.")
                elif claimRange.Metadata.ContentBlockAddress
                     <> hint.ContentBlockAddress then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata ContentBlockAddress does not match the reuse range hint.")
                elif claimRange.Metadata.MetadataVersion
                     <> hint.MetadataVersion then
                    Error(
                        graceError
                            correlationId
                            $"stale reuse range hint rejected. Hinted MetadataVersion {hint.MetadataVersion}, authoritative MetadataVersion {claimRange.Metadata.MetadataVersion}."
                    )
                elif isNull claimRange.Metadata.Ranges then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata range is absent; reuse range cannot be claimed.")
                else
                    match
                        Grace.Types.ContentBlockMetadata.tryFindRange claimRange.Metadata { OrdinalStart = hint.OrdinalStart; OrdinalCount = hint.OrdinalCount }
                        with
                    | None -> Error(graceError correlationId "Authoritative ContentBlockMetadata range is absent; reuse range cannot be claimed.")
                    | Some physicalRange ->
                        Ok
                            {
                                StoragePoolId = hint.StoragePoolId
                                ContentBlockAddress = hint.ContentBlockAddress
                                OrdinalStart = hint.OrdinalStart
                                OrdinalCount = hint.OrdinalCount
                                PhysicalOffset = physicalRange.PhysicalOffset
                                PhysicalLength = physicalRange.PhysicalLength
                                MetadataVersion = claimRange.Metadata.MetadataVersion
                                ClaimedAt = timestamp
                            }

    /// Coordinates claim reuse ranges logic for the UploadSession actor.
    let private claimReuseRanges (session: UploadSessionDto) (claim: ClaimReuseRanges) (metadata: EventMetadata) =
        match session.DedupeDiscovery with
        | None -> Error(graceError metadata.CorrelationId "Dedupe discovery must be issued before reuse ranges can be claimed.")
        | Some discovery when
            discovery.OperationId
            <> claim.DiscoveryOperationId
            ->
            Error(graceError metadata.CorrelationId "ClaimReuseRanges DiscoveryOperationId does not match the active discovery.")
        | Some discovery when metadata.Timestamp >= discovery.ExpiresAt ->
            Error(graceError metadata.CorrelationId "Dedupe discovery has expired; reuse ranges cannot be claimed.")
        | Some discovery ->
            if isNull claim.Ranges || claim.Ranges.Length = 0 then
                Error(graceError metadata.CorrelationId "At least one reuse range claim is required.")
            else
                let claimedRanges = ResizeArray<ClaimedReuseRange>()

                let claimedRangeKeys =
                    session.ClaimedReuseRanges
                    |> Array.map claimedRangeKey
                    |> HashSet<string>

                let mutable error = None
                let mutable index = 0

                while error.IsNone && index < claim.Ranges.Length do
                    match claimReuseRange metadata.CorrelationId metadata.Timestamp discovery claim.Ranges[index] with
                    | Ok claimedRange when claimedRangeKeys.Add(claimedRangeKey claimedRange) ->
                        claimedRanges.Add(claimedRange)
                        index <- index + 1
                    | Ok _ -> error <- Some(graceError metadata.CorrelationId "Reuse range hint has already been claimed.")
                    | Error claimError -> error <- Some claimError

                match error with
                | Some claimError -> Error claimError
                | None ->
                    let events =
                        [
                            { Event = UploadSessionEventType.ReuseRangesClaimed(claim.OperationId, claimedRanges.ToArray()); Metadata = metadata }
                        ]

                    okDecision session claim.OperationId events false "Reuse ranges claimed."

    /// Coordinates find block intents logic for the UploadSession actor.
    let private findBlockIntents (session: UploadSessionDto) contentBlockAddress =
        session.BlockUploadIntents
        |> Array.filter (fun intent -> intent.ContentBlockAddress = contentBlockAddress)

    /// Index intents by address, including an unconfirmed intent later satisfied by a reuse claim.
    let private uploadIntentAddresses (session: UploadSessionDto) =
        session.BlockUploadIntents
        |> Seq.map (fun intent -> intent.ContentBlockAddress)
        |> HashSet<ContentBlockAddress>

    /// Coordinates content block error logic for the UploadSession actor.
    let private contentBlockError error = $"ContentBlock payload is invalid: {error}."

    /// Coordinates physical ranges from decoded block logic for the UploadSession actor.
    let private physicalRangesFromDecodedBlock (decodedBlock: ContentBlockFormat.DecodedContentBlock) =
        decodedBlock.Chunks
        |> Array.mapi (fun index chunk ->
            { OrdinalStart = index; OrdinalCount = 1; ActiveManifestCount = 0; PhysicalOffset = chunk.PhysicalOffset; PhysicalLength = int64 chunk.Length })

    /// Coordinates decoded logical length logic for the UploadSession actor.
    let private decodedLogicalLength (decodedBlock: ContentBlockFormat.DecodedContentBlock) =
        decodedBlock.Chunks
        |> Array.sumBy (fun chunk -> int64 chunk.Length)

    /// Coordinates finalized manifest content block addresses logic for the UploadSession actor.
    let private finalizedManifestContentBlockAddresses (manifest: FileManifest) =
        let addresses = HashSet<ContentBlockAddress>()
        let orderedAddresses = ResizeArray<ContentBlockAddress>()

        if
            not (isNull (box manifest))
            && not (isNull manifest.Blocks)
        then
            for block in manifest.Blocks do
                if
                    not (isNull (box block))
                    && addresses.Add(block.Address)
                then
                    orderedAddresses.Add(block.Address)

        orderedAddresses.ToArray()

    /// Coordinates manifest block addresses logic for the UploadSession actor.
    let private manifestBlockAddresses (manifest: FileManifest) =
        finalizedManifestContentBlockAddresses manifest
        |> HashSet<ContentBlockAddress>

    /// Keeps finalized physical ranges reclaimable until repository contribution accounting activates them.
    let finalizedManifestPhysicalRanges (ranges: ContentBlockMetadataRange array) =
        ranges
        |> Array.map (fun range -> { range with ActiveManifestCount = 0 })

    /// Coordinates block was uploaded logic for the UploadSession actor.
    let private blockWasUploaded (session: UploadSessionDto) (block: ContentBlock) =
        session.ConfirmedBlockUploads
        |> Array.exists (fun confirmedBlock -> confirmedBlock.ContentBlockAddress = block.Address)
        && session.BlockUploadIntents
           |> Array.exists (fun intent ->
               intent.ContentBlockAddress = block.Address
               && intent.LogicalOffset = block.Offset
               && intent.LogicalLength = block.Size)

    /// Coordinates manifest blocks requiring claimed metadata logic for the UploadSession actor.
    let private manifestBlocksRequiringClaimedMetadata (session: UploadSessionDto) (manifest: FileManifest) =
        if isNull (box manifest) || isNull manifest.Blocks then
            Array.empty
        else
            manifest.Blocks
            |> Seq.filter (fun block ->
                not (isNull (box block))
                && not (blockWasUploaded session block))
            |> Seq.toArray

    /// Validates authoritative storage placement before the operation continues.
    let private validateAuthoritativeStoragePlacement correlationId (placement: ContentBlockStoragePlacement) =
        match validateStoragePlacement correlationId placement with
        | Some error -> Error error
        | None -> Ok()

    /// Coordinates claimed metadata content block key logic for the UploadSession actor.
    let private claimedMetadataContentBlockKey storagePoolId contentBlockAddress = $"{storagePoolId}|{contentBlockAddress}"

    /// Coordinates claimed metadata by content block address logic for the UploadSession actor.
    let private claimedMetadataByContentBlockAddress (claimedMetadata: ContentBlockMetadata array) =
        let metadata = Dictionary<string, ResizeArray<ContentBlockMetadata>>()

        if not (isNull claimedMetadata) then
            for item in claimedMetadata do
                if not (isNull (box item))
                   && not (String.IsNullOrWhiteSpace item.StoragePoolId)
                   && not (String.IsNullOrWhiteSpace item.ContentBlockAddress)
                   && item.MetadataVersion > 0L then
                    let key = claimedMetadataContentBlockKey item.StoragePoolId item.ContentBlockAddress

                    match metadata.TryGetValue key with
                    | true, candidates -> candidates.Add item
                    | false, _ ->
                        let candidates = ResizeArray<ContentBlockMetadata>()
                        candidates.Add item
                        metadata[key] <- candidates

        metadata

    /// Coordinates matching claimed metadata range logic for the UploadSession actor.
    let private matchingClaimedMetadataRange (metadata: ContentBlockMetadata) (claimedRange: ClaimedReuseRange) =
        let query = { OrdinalStart = claimedRange.OrdinalStart; OrdinalCount = claimedRange.OrdinalCount }

        Grace.Types.ContentBlockMetadata.findRanges metadata query
        |> Array.tryFind (fun range ->
            range.PhysicalOffset = claimedRange.PhysicalOffset
            && range.PhysicalLength = claimedRange.PhysicalLength)
        |> Option.orElseWith (fun () ->
            Grace.Types.ContentBlockMetadata.findRanges metadata query
            |> Array.tryFind (fun range ->
                range.PhysicalLength = claimedRange.PhysicalLength
                && range.ActiveManifestCount > 0))

    /// Attempts to select active contiguous range chain and returns no value when the required invariant is not met.
    let private trySelectActiveContiguousRangeChain ordinalStart ordinalCount physicalOffset physicalLength (ranges: ContentBlockMetadataRange array) =
        if ordinalCount <= 0
           || physicalLength <= 0L
           || isNull ranges then
            None
        else
            let finalOrdinal = ordinalStart + ordinalCount

            /// Calculates the exclusive logical ordinal end for a metadata range.
            let rangeEnd (range: ContentBlockMetadataRange) = range.OrdinalStart + range.OrdinalCount

            /// Attempts to project covering range and returns no value when the required invariant is not met.
            let tryProjectCoveringRange () =
                ranges
                |> Array.filter (fun range ->
                    range.ActiveManifestCount > 0
                    && range.OrdinalStart >= 0
                    && range.OrdinalStart <= ordinalStart
                    && range.OrdinalCount > 0
                    && range.OrdinalCount
                       <= Int32.MaxValue - range.OrdinalStart
                    && rangeEnd range >= finalOrdinal
                    && range.PhysicalOffset >= 0L
                    && range.PhysicalLength > 0L
                    && range.PhysicalLength % int64 range.OrdinalCount = 0L)
                |> Array.sortBy (fun range -> range.OrdinalStart, range.OrdinalCount, range.PhysicalOffset, range.PhysicalLength)
                |> Array.tryPick (fun range ->
                    let bytesPerOrdinal = range.PhysicalLength / int64 range.OrdinalCount
                    let projectedPhysicalLength = int64 ordinalCount * bytesPerOrdinal

                    if projectedPhysicalLength <> physicalLength then
                        None
                    else
                        let projectedPhysicalOffset =
                            range.PhysicalOffset
                            + (int64 (ordinalStart - range.OrdinalStart)
                               * bytesPerOrdinal)

                        match physicalOffset with
                        | Some expectedPhysicalOffset when projectedPhysicalOffset <> expectedPhysicalOffset -> None
                        | _ ->
                            Some [| { range with
                                        OrdinalStart = ordinalStart
                                        OrdinalCount = ordinalCount
                                        PhysicalOffset = projectedPhysicalOffset
                                        PhysicalLength = projectedPhysicalLength
                                    } |])

            let candidates =
                ranges
                |> Array.filter (fun range ->
                    range.OrdinalStart >= ordinalStart
                    && range.OrdinalStart < finalOrdinal
                    && range.OrdinalCount > 0
                    && range.PhysicalLength > 0L
                    && range.PhysicalLength <= physicalLength)
                |> Array.sortBy (fun range -> range.OrdinalStart, range.PhysicalOffset, range.PhysicalLength)

            /// Selects select chain data for the UploadSession actor workflow.
            let rec selectChain nextOrdinal selectedLength expectedPhysicalOffset selected =
                if nextOrdinal = finalOrdinal
                   && selectedLength = physicalLength then
                    selected |> List.rev |> List.toArray |> Some
                elif nextOrdinal >= finalOrdinal
                     || selectedLength >= physicalLength then
                    None
                else
                    candidates
                    |> Array.filter (fun range ->
                        range.OrdinalStart = nextOrdinal
                        && selectedLength + range.PhysicalLength
                           <= physicalLength
                        && match expectedPhysicalOffset with
                           | Some physicalOffset -> range.PhysicalOffset = physicalOffset
                           | None -> true)
                    |> Array.tryPick (fun range ->
                        selectChain
                            (range.OrdinalStart + range.OrdinalCount)
                            (selectedLength + range.PhysicalLength)
                            (Some(range.PhysicalOffset + range.PhysicalLength))
                            (range :: selected))

            selectChain ordinalStart 0L physicalOffset []
            |> Option.orElseWith tryProjectCoveringRange

    type private ClaimedMetadataRangeEvidence = { ExpectedRanges: ContentBlockMetadataRange array; PhysicalRanges: ContentBlockMetadataRange array }

    /// Coordinates claimed metadata range evidence logic for the UploadSession actor.
    let private claimedMetadataRangeEvidence (metadata: ContentBlockMetadata) (claimedRange: ClaimedReuseRange) =
        let query = { OrdinalStart = claimedRange.OrdinalStart; OrdinalCount = claimedRange.OrdinalCount }

        let expectedRanges =
            Grace.Types.ContentBlockMetadata.findRangeEvidence metadata query
            |> Array.sortBy (fun range -> range.OrdinalStart, range.PhysicalOffset, range.PhysicalLength)

        if expectedRanges.Length = 0 then
            None
        else
            match
                trySelectActiveContiguousRangeChain
                    claimedRange.OrdinalStart
                    claimedRange.OrdinalCount
                    (Some claimedRange.PhysicalOffset)
                    claimedRange.PhysicalLength
                    expectedRanges
                with
            | Some activeRanges -> Some { ExpectedRanges = expectedRanges; PhysicalRanges = activeRanges }
            | None ->
                let activeExpectedRanges =
                    expectedRanges
                    |> Array.filter (fun range -> range.ActiveManifestCount > 0)

                match
                    trySelectActiveContiguousRangeChain
                        claimedRange.OrdinalStart
                        claimedRange.OrdinalCount
                        None
                        claimedRange.PhysicalLength
                        activeExpectedRanges
                    with
                | Some activeRanges -> Some { ExpectedRanges = expectedRanges; PhysicalRanges = activeRanges }
                | None -> None

    let private validateClaimedRangeMetadata
        correlationId
        storagePoolId
        (claimedMetadata: Dictionary<string, ResizeArray<ContentBlockMetadata>>)
        (claimedRange: ClaimedReuseRange)
        =
        if claimedRange.StoragePoolId <> storagePoolId then
            Error(graceError correlationId "Claimed reuse range StoragePoolId must match the upload session StoragePoolId before finalization.")
        else
            let key = claimedMetadataContentBlockKey claimedRange.StoragePoolId claimedRange.ContentBlockAddress

            match claimedMetadata.TryGetValue key with
            | false, _ ->
                Error(
                    graceError
                        correlationId
                        $"Authoritative ContentBlockMetadata is required before finalizing claimed reuse range {claimedRange.ContentBlockAddress}."
                )
            | true, metadata ->
                metadata
                |> Seq.sortByDescending (fun candidate -> candidate.MetadataVersion)
                |> Seq.tryPick (fun candidate ->
                    if candidate.StoragePoolId
                       <> claimedRange.StoragePoolId then
                        Some(Error(graceError correlationId "Authoritative ContentBlockMetadata StoragePoolId does not match the claimed reuse range."))
                    elif candidate.ContentBlockAddress
                         <> claimedRange.ContentBlockAddress then
                        Some(Error(graceError correlationId "Authoritative ContentBlockMetadata ContentBlockAddress does not match the claimed reuse range."))
                    elif candidate.MetadataVersion < claimedRange.MetadataVersion then
                        None
                    elif candidate.BlockFormatVersion <= 0s then
                        Some(
                            Error(graceError correlationId "Authoritative ContentBlockMetadata BlockFormatVersion is required before finalizing claimed reuse.")
                        )
                    else
                        match validateAuthoritativeStoragePlacement correlationId candidate.StoragePlacement with
                        | Error error -> Some(Error error)
                        | Ok () ->
                            match matchingClaimedMetadataRange candidate claimedRange with
                            | Some _ -> Some(Ok())
                            | None -> None)
                |> Option.defaultWith (fun () ->
                    Error(
                        graceError
                            correlationId
                            $"Authoritative ContentBlockMetadata range is absent or changed for claimed reuse range {claimedRange.ContentBlockAddress}."
                    ))

    /// Coordinates compare claimed range newest first logic for the UploadSession actor.
    let private compareClaimedRangeNewestFirst (left: ClaimedReuseRange) (right: ClaimedReuseRange) =
        let versionComparison = compare right.MetadataVersion left.MetadataVersion

        if versionComparison <> 0 then
            versionComparison
        else
            compare right.ClaimedAt left.ClaimedAt

    /// Attempts to select claimed range cover and returns no value when the required invariant is not met.
    let private trySelectClaimedRangeCover blockLength (claimedRanges: ClaimedReuseRange array) =
        if blockLength <= 0L || isNull claimedRanges then
            None
        else
            let candidates =
                claimedRanges
                |> Array.filter (fun claimedRange ->
                    not (isNull (box claimedRange))
                    && claimedRange.OrdinalStart >= 0
                    && claimedRange.OrdinalCount > 0
                    && claimedRange.PhysicalOffset >= 0L
                    && claimedRange.PhysicalLength > 0L
                    && claimedRange.PhysicalLength <= blockLength)

            /// Selects select cover data for the UploadSession actor workflow.
            let rec selectCover nextOrdinal selectedLength selected =
                if selectedLength = blockLength then
                    selected |> List.rev |> List.toArray |> Some
                elif selectedLength > blockLength then
                    None
                else
                    candidates
                    |> Array.filter (fun claimedRange -> claimedRange.OrdinalStart = nextOrdinal)
                    |> Array.sortWith compareClaimedRangeNewestFirst
                    |> Array.tryPick (fun claimedRange ->
                        selectCover
                            (claimedRange.OrdinalStart
                             + claimedRange.OrdinalCount)
                            (selectedLength + claimedRange.PhysicalLength)
                            (claimedRange :: selected))

            selectCover 0 0L []

    let private trySelectClaimedRangeMetadataCover
        correlationId
        storagePoolId
        (claimedMetadata: Dictionary<string, ResizeArray<ContentBlockMetadata>>)
        (claimedRanges: ClaimedReuseRange array)
        contentBlockAddress
        physicalLength
        =
        let candidates =
            claimedRanges
            |> Array.filter (fun claimedRange ->
                not (isNull (box claimedRange))
                && claimedRange.ContentBlockAddress = contentBlockAddress)
            |> Array.sortWith compareClaimedRangeNewestFirst

        let validatedClaims = ResizeArray<ClaimedReuseRange>()
        let mutable firstError = None
        let mutable index = 0

        while index < candidates.Length do
            let claimedRange = candidates[index]

            match validateClaimedRangeMetadata correlationId storagePoolId claimedMetadata claimedRange with
            | Ok () -> validatedClaims.Add claimedRange
            | Error validationError -> if firstError.IsNone then firstError <- Some validationError

            index <- index + 1

        match trySelectClaimedRangeCover physicalLength (validatedClaims.ToArray()) with
        | Some claimedRanges ->
            let distinctVersions =
                claimedRanges
                |> Array.map (fun claimedRange -> claimedRange.MetadataVersion)
                |> Array.distinct

            if distinctVersions.Length = 1 then
                Ok claimedRanges
            else
                Error(
                    graceError
                        correlationId
                        $"Claimed reuse range cover for manifest block {contentBlockAddress} must come from one authoritative metadata version."
                )
        | None ->
            match firstError with
            | Some validationError -> Error validationError
            | None ->
                Error(
                    graceError
                        correlationId
                        $"A claimed reuse range set covering manifest block {contentBlockAddress} length {physicalLength} is required before finalization."
                )

    /// Validates claimed metadata for finalize before the operation continues.
    let private validateClaimedMetadataForFinalize correlationId storagePoolId (session: UploadSessionDto) (manifest: FileManifest) claimedMetadata =
        let manifestBlocks = manifestBlocksRequiringClaimedMetadata session manifest
        let metadata = claimedMetadataByContentBlockAddress claimedMetadata

        let claimedRanges =
            if isNull session.ClaimedReuseRanges then
                Array.empty
            else
                session.ClaimedReuseRanges

        let mutable error = None

        for block in manifestBlocks do
            if error.IsNone then
                match trySelectClaimedRangeMetadataCover correlationId storagePoolId metadata claimedRanges block.Address block.Size with
                | Ok _ -> ()
                | Error validationError -> error <- Some validationError

        match error with
        | Some validationError -> Error validationError
        | None -> Ok()

    let private tryFindClaimedMetadataCoverEvidence
        (claimedMetadata: Dictionary<string, ResizeArray<ContentBlockMetadata>>)
        (claimedRanges: ClaimedReuseRange array)
        =
        if isNull claimedRanges || claimedRanges.Length = 0 then
            None
        else
            let firstClaimedRange = claimedRanges[0]
            let key = claimedMetadataContentBlockKey firstClaimedRange.StoragePoolId firstClaimedRange.ContentBlockAddress

            match claimedMetadata.TryGetValue key with
            | false, _ -> None
            | true, candidates ->
                candidates
                |> Seq.sortByDescending (fun candidate -> candidate.MetadataVersion)
                |> Seq.tryFind (fun candidate ->
                    candidate.StoragePoolId = firstClaimedRange.StoragePoolId
                    && candidate.ContentBlockAddress = firstClaimedRange.ContentBlockAddress
                    && claimedRanges
                       |> Array.forall (fun claimedRange ->
                           candidate.MetadataVersion
                           >= claimedRange.MetadataVersion
                           && matchingClaimedMetadataRange candidate claimedRange
                              |> Option.isSome))

    /// Keep the first claimed position for each address for this operation only.
    let internal createClaimedBlockLookup (session: UploadSessionDto) (manifest: FileManifest) =
        let claimed = manifestBlocksRequiringClaimedMetadata session manifest

        if claimed.Length = 0 then
            fun _ -> None
        else
            // A struct key preserves the old equality check even for a null address in malformed metadata.
            let blocks = Dictionary<ContentBlockAddress voption, ContentBlock>()

            for block in claimed do
                blocks.TryAdd(ValueSome block.Address, block) |> ignore

            fun address ->
                match blocks.TryGetValue(ValueSome address) with
                | true, block -> Some block
                | _ -> None

    /// Recheck the block selected by the current metadata record before constructing its merge.
    let internal createRevalidatedClaimedMetadataMergeCommand
        correlationId
        storagePoolId
        finalizeOperationId
        (session: UploadSessionDto)
        (findClaimedBlock: ContentBlockAddress -> ContentBlock option)
        claimedMetadata
        (authoritativeMetadata: ContentBlockMetadata)
        =
        match findClaimedBlock authoritativeMetadata.ContentBlockAddress with
        | None -> Ok None
        | Some block ->
            let metadata = claimedMetadataByContentBlockAddress claimedMetadata

            let claimedRanges =
                if isNull session.ClaimedReuseRanges then
                    Array.empty
                else
                    session.ClaimedReuseRanges

            match trySelectClaimedRangeMetadataCover correlationId storagePoolId metadata claimedRanges block.Address block.Size with
            | Error validationError -> Error validationError
            | Ok claimedRanges ->
                let firstClaimedRange = claimedRanges[0]

                if authoritativeMetadata.StoragePoolId
                   <> firstClaimedRange.StoragePoolId then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata StoragePoolId does not match the claimed reuse range.")
                elif authoritativeMetadata.ContentBlockAddress
                     <> firstClaimedRange.ContentBlockAddress then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata ContentBlockAddress does not match the claimed reuse range.")
                elif authoritativeMetadata.BlockFormatVersion <= 0s then
                    Error(graceError correlationId "Authoritative ContentBlockMetadata BlockFormatVersion is required before finalizing claimed reuse.")
                else
                    validateAuthoritativeStoragePlacement correlationId authoritativeMetadata.StoragePlacement
                    |> Result.bind (fun () ->
                        let physicalRanges = ResizeArray<ContentBlockMetadataRange>()
                        let expectedRanges = ResizeArray<ContentBlockMetadataRange>()
                        let mutable rangeError = None
                        let mutable rangeIndex = 0

                        while rangeError.IsNone
                              && rangeIndex < claimedRanges.Length do
                            let claimedRange = claimedRanges[rangeIndex]

                            match claimedMetadataRangeEvidence authoritativeMetadata claimedRange with
                            | Some evidence ->
                                for physicalRange in evidence.PhysicalRanges do
                                    physicalRanges.Add physicalRange

                                for expectedRange in evidence.ExpectedRanges do
                                    expectedRanges.Add expectedRange
                            | None ->
                                rangeError <-
                                    Some(
                                        graceError
                                            correlationId
                                            $"Authoritative ContentBlockMetadata range is absent or changed for claimed reuse range {claimedRange.ContentBlockAddress}."
                                    )

                            rangeIndex <- rangeIndex + 1

                        match rangeError with
                        | Some error -> Error error
                        | None ->
                            Ok(
                                Some(
                                    ContentBlockMetadataCommand.MergePhysicalRanges
                                        {
                                            OperationId =
                                                ContentBlockMetadata.completionMergeOperationId
                                                    finalizeOperationId
                                                    session.RepositoryId
                                                    session.UploadSessionId
                                                    firstClaimedRange.ContentBlockAddress
                                            StoragePoolId = storagePoolId
                                            ContentBlockAddress = firstClaimedRange.ContentBlockAddress
                                            BlockFormatVersion = authoritativeMetadata.BlockFormatVersion
                                            StoragePlacement = authoritativeMetadata.StoragePlacement
                                            Ranges = finalizedManifestPhysicalRanges (physicalRanges.ToArray())
                                            ExpectedMetadataVersion = None
                                            RequireMissingMetadata = false
                                            ExpectedRanges = expectedRanges.ToArray()
                                            IsFinalizeContribution = true
                                        }
                                )
                            ))

    /// Builds content block metadata merge commands for finalized uploads data needed by the UploadSession actor.
    let createContentBlockMetadataMergeCommandsForFinalizedUploads storagePoolId finalizeOperationId (session: UploadSessionDto) (manifest: FileManifest) =
        let manifestAddresses = manifestBlockAddresses manifest
        let commands = ResizeArray<ContentBlockMetadataCommand>()
        let seen = HashSet<ContentBlockAddress>()

        for confirmedBlock in session.ConfirmedBlockUploads do
            if manifestAddresses.Contains confirmedBlock.ContentBlockAddress
               && seen.Add confirmedBlock.ContentBlockAddress then
                commands.Add(
                    ContentBlockMetadataCommand.MergePhysicalRanges
                        {
                            OperationId =
                                ContentBlockMetadata.completionMergeOperationId
                                    finalizeOperationId
                                    session.RepositoryId
                                    session.UploadSessionId
                                    confirmedBlock.ContentBlockAddress
                            StoragePoolId = storagePoolId
                            ContentBlockAddress = confirmedBlock.ContentBlockAddress
                            BlockFormatVersion = 1s
                            StoragePlacement = confirmedBlock.StoragePlacement
                            Ranges = finalizedManifestPhysicalRanges confirmedBlock.Ranges
                            ExpectedMetadataVersion = None
                            RequireMissingMetadata = false
                            ExpectedRanges = Array.empty
                            IsFinalizeContribution = true
                        }
                )

        commands.ToArray()

    /// Coordinates with finalize merge precondition logic for the UploadSession actor.
    let withFinalizeMergePrecondition (merge: MergeContentBlockPhysicalRanges) =
        { merge with
            ExpectedMetadataVersion = None
            RequireMissingMetadata = false
            ExpectedRanges = if isNull merge.ExpectedRanges then Array.empty else merge.ExpectedRanges
        }

    /// Attempts to select active current ranges for uploaded merge and returns no value when the required invariant is not met.
    let private trySelectActiveCurrentRangesForUploadedMerge (authoritativeMetadata: ContentBlockMetadata) (uploadedRanges: ContentBlockMetadataRange array) =
        if isNull uploadedRanges || uploadedRanges.Length = 0 then
            None
        else
            let sortedUploadedRanges =
                uploadedRanges
                |> Array.sortBy (fun range -> range.OrdinalStart, range.PhysicalOffset, range.PhysicalLength)

            /// Selects select ranges data for the UploadSession actor workflow.
            let rec selectRanges index expectedPhysicalOffset selected =
                if index = sortedUploadedRanges.Length then
                    selected |> List.rev |> List.toArray |> Some
                else
                    let uploadedRange = sortedUploadedRanges[index]
                    let query = { OrdinalStart = uploadedRange.OrdinalStart; OrdinalCount = uploadedRange.OrdinalCount }

                    Grace.Types.ContentBlockMetadata.findRanges authoritativeMetadata query
                    |> Array.filter (fun range ->
                        range.ActiveManifestCount > 0
                        && range.PhysicalLength = uploadedRange.PhysicalLength
                        && match expectedPhysicalOffset with
                           | Some physicalOffset -> range.PhysicalOffset = physicalOffset
                           | None -> true)
                    |> Array.sortBy (fun range -> range.PhysicalOffset, range.PhysicalLength)
                    |> Array.tryPick (fun activeRange ->
                        selectRanges
                            (index + 1)
                            (Some(
                                activeRange.PhysicalOffset
                                + activeRange.PhysicalLength
                            ))
                            (activeRange :: selected))

            selectRanges 0 None []

    /// Coordinates rebase uploaded merge on current metadata logic for the UploadSession actor.
    let internal rebaseUploadedMergeOnCurrentMetadata (currentMetadata: ContentBlockMetadata option) (merge: MergeContentBlockPhysicalRanges) =
        match currentMetadata with
        | None -> merge
        | Some authoritativeMetadata ->
            match trySelectActiveCurrentRangesForUploadedMerge authoritativeMetadata merge.Ranges with
            | None -> merge
            | Some activeCurrentRanges ->
                { merge with
                    BlockFormatVersion = authoritativeMetadata.BlockFormatVersion
                    StoragePlacement = authoritativeMetadata.StoragePlacement
                    Ranges = finalizedManifestPhysicalRanges activeCurrentRanges
                    ExpectedRanges = Array.empty
                }

    let tryCreateContentBlockMetadataMergeCommandsForFinalizedBlocks
        correlationId
        storagePoolId
        finalizeOperationId
        (session: UploadSessionDto)
        (manifest: FileManifest)
        claimedMetadata
        =
        let commands = ResizeArray<ContentBlockMetadataCommand>()
        let seen = HashSet<ContentBlockAddress>()

        for uploadCommand in createContentBlockMetadataMergeCommandsForFinalizedUploads storagePoolId finalizeOperationId session manifest do
            match uploadCommand with
            | ContentBlockMetadataCommand.MergePhysicalRanges merge -> if seen.Add merge.ContentBlockAddress then commands.Add uploadCommand
            | _ -> commands.Add uploadCommand

        let metadata = claimedMetadataByContentBlockAddress claimedMetadata

        let claimedRanges =
            if isNull session.ClaimedReuseRanges then
                Array.empty
            else
                session.ClaimedReuseRanges

        let manifestBlocks =
            if isNull (box manifest) || isNull manifest.Blocks then
                Array.empty
            else
                manifest.Blocks
                |> Seq.filter (fun block -> not (isNull (box block)))
                |> Seq.toArray

        let mutable error = None

        for block in manifestBlocks do
            if seen.Add block.Address && error.IsNone then
                match trySelectClaimedRangeMetadataCover correlationId storagePoolId metadata claimedRanges block.Address block.Size with
                | Error validationError -> error <- Some validationError
                | Ok claimedRanges ->
                    let firstClaimedRange = claimedRanges[0]

                    match tryFindClaimedMetadataCoverEvidence metadata claimedRanges with
                    | None ->
                        error <-
                            Some(
                                graceError
                                    correlationId
                                    $"Authoritative ContentBlockMetadata range cover is split or changed for claimed reuse range {firstClaimedRange.ContentBlockAddress}."
                            )
                    | Some authoritativeMetadata ->
                        let physicalRanges = ResizeArray<ContentBlockMetadataRange>()
                        let expectedRanges = ResizeArray<ContentBlockMetadataRange>()
                        let mutable rangeError = None
                        let mutable rangeIndex = 0

                        while rangeError.IsNone
                              && rangeIndex < claimedRanges.Length do
                            let claimedRange = claimedRanges[rangeIndex]

                            match claimedMetadataRangeEvidence authoritativeMetadata claimedRange with
                            | Some evidence ->
                                for physicalRange in evidence.PhysicalRanges do
                                    physicalRanges.Add physicalRange

                                for expectedRange in evidence.ExpectedRanges do
                                    expectedRanges.Add expectedRange
                            | None ->
                                rangeError <-
                                    Some(
                                        graceError
                                            correlationId
                                            $"Authoritative ContentBlockMetadata range is absent or changed for claimed reuse range {claimedRange.ContentBlockAddress}."
                                    )

                            rangeIndex <- rangeIndex + 1

                        match rangeError with
                        | Some validationError -> error <- Some validationError
                        | None ->
                            commands.Add(
                                ContentBlockMetadataCommand.MergePhysicalRanges
                                    {
                                        OperationId =
                                            ContentBlockMetadata.completionMergeOperationId
                                                finalizeOperationId
                                                session.RepositoryId
                                                session.UploadSessionId
                                                firstClaimedRange.ContentBlockAddress
                                        StoragePoolId = storagePoolId
                                        ContentBlockAddress = firstClaimedRange.ContentBlockAddress
                                        BlockFormatVersion = authoritativeMetadata.BlockFormatVersion
                                        StoragePlacement = authoritativeMetadata.StoragePlacement
                                        Ranges = finalizedManifestPhysicalRanges (physicalRanges.ToArray())
                                        ExpectedMetadataVersion = None
                                        RequireMissingMetadata = false
                                        ExpectedRanges = expectedRanges.ToArray()
                                        IsFinalizeContribution = true
                                    }
                            )

        match error with
        | Some validationError -> Error validationError
        | None -> Ok(commands.ToArray())

    /// Builds content block metadata merge commands for finalized blocks data needed by the UploadSession actor.
    let createContentBlockMetadataMergeCommandsForFinalizedBlocks storagePoolId finalizeOperationId session manifest claimedMetadata =
        match tryCreateContentBlockMetadataMergeCommandsForFinalizedBlocks String.Empty storagePoolId finalizeOperationId session manifest claimedMetadata with
        | Ok commands -> commands
        | Error _ -> Array.empty

    /// Coordinates manifest validation error message logic for the UploadSession actor.
    let private manifestValidationErrorMessage error =
        match error with
        | ManifestValidation.NullManifest -> "FileManifest is required."
        | ManifestValidation.NullBlockPayloadSequence -> "FinalizeManifest BlockPayloads are required."
        | ManifestValidation.NullBlockPayload index -> $"FinalizeManifest BlockPayloads[{index}] is required."
        | ManifestValidation.NullBlockPayloadBytes address -> $"FinalizeManifest BlockPayloads for ContentBlockAddress {address} must include payload bytes."
        | ManifestValidation.EmptyManifest -> "FileManifest must include at least one ContentBlock."
        | ManifestValidation.InvalidManifestSize -> "FileManifest Size must be greater than zero."
        | ManifestValidation.InvalidChunkingSuiteId chunkingSuiteId -> $"FileManifest ChunkingSuiteId is invalid: {chunkingSuiteId}."
        | ManifestValidation.InvalidFileContentHash fileContentHash -> $"FileManifest FileContentHash is invalid: {fileContentHash}."
        | ManifestValidation.InvalidManifestAddress manifestAddress -> $"FileManifest ManifestAddress is invalid: {manifestAddress}."
        | ManifestValidation.NullContentBlock index -> $"FileManifest Blocks[{index}] is required."
        | ManifestValidation.InvalidContentBlockAddress (index, address) -> $"FileManifest Blocks[{index}] ContentBlockAddress is invalid: {address}."
        | ManifestValidation.ChunkingSuiteMismatch (expected, actual) -> $"FileManifest ChunkingSuiteId mismatch. Expected {expected}, actual {actual}."
        | ManifestValidation.ManifestAddressMismatch (expected, actual) -> $"FileManifest ManifestAddress mismatch. Expected {expected}, actual {actual}."
        | ManifestValidation.BlockRangeOutOfOrder index -> $"FileManifest Blocks[{index}] must be contiguous and ordered by logical offset."
        | ManifestValidation.BlockRangeNotPositive index -> $"FileManifest Blocks[{index}] Size must be greater than zero."
        | ManifestValidation.MissingContentBlockPayload (index, address) -> $"FileManifest Blocks[{index}] ContentBlockAddress {address} is missing a payload."
        | ManifestValidation.ContentBlockPayloadInvalid (address, payloadError) -> $"ContentBlock payload for {address} is invalid: {payloadError}."
        | ManifestValidation.ContentBlockPayloadSizeMismatch (index, expected, actual) ->
            $"FileManifest Blocks[{index}] payload size mismatch. Expected {expected}, actual {actual}."
        | ManifestValidation.FileContentHashMismatch (expected, actual) -> $"FileManifest FileContentHash mismatch. Expected {expected}, actual {actual}."
        | ManifestValidation.ManifestSizeMismatch (expected, actual) -> $"FileManifest Size mismatch. Expected {expected}, actual {actual}."

    /// Coordinates block was claimed logic for the UploadSession actor.
    let private blockWasClaimed (session: UploadSessionDto) (block: ContentBlock) =
        let claimedRanges =
            if isNull session.ClaimedReuseRanges then
                Array.empty
            else
                session.ClaimedReuseRanges

        claimedRanges
        |> Array.filter (fun claimedRange ->
            not (isNull (box claimedRange))
            && claimedRange.ContentBlockAddress = block.Address)
        |> trySelectClaimedRangeCover block.Size
        |> Option.isSome

    /// Validates manifest block presence before the operation continues.
    let private validateManifestBlockPresence correlationId (session: UploadSessionDto) (manifest: FileManifest) =
        if isNull (box manifest) then
            Error(graceError correlationId "FileManifest is required.")
        elif isNull manifest.Blocks then
            Error(graceError correlationId "FileManifest must include at least one ContentBlock.")
        else
            let mutable error = None
            let mutable index = 0

            while index < manifest.Blocks.Count
                  && Option.isNone error do
                let block = manifest.Blocks[index]

                if isNull (box block) then
                    error <- Some(graceError correlationId $"FileManifest Blocks[{index}] is required.")
                elif blockWasUploaded session block
                     || blockWasClaimed session block then
                    index <- index + 1
                else
                    error <-
                        Some(
                            graceError
                                correlationId
                                $"FileManifest Blocks[{index}] ContentBlockAddress {block.Address} was not uploaded or claimed by this UploadSession."
                        )

            match error with
            | Some error -> Error error
            | None -> Ok()

    /// Validates finalize session fields before the operation continues.
    let private validateFinalizeSessionFields correlationId (session: UploadSessionDto) (manifest: FileManifest) =
        if isNull (box manifest) then
            Error(graceError correlationId "FileManifest is required.")
        elif manifest.Size <> session.ExpectedSize then
            Error(graceError correlationId $"FileManifest Size must match UploadSession ExpectedSize. Expected {session.ExpectedSize}, actual {manifest.Size}.")
        elif manifest.FileContentHash
             <> session.FileContentHash then
            Error(
                graceError
                    correlationId
                    $"FileManifest FileContentHash must match UploadSession FileContentHash. Expected {session.FileContentHash}, actual {manifest.FileContentHash}."
            )
        elif manifest.ChunkingSuiteId
             <> session.ChunkingSuiteId then
            Error(
                graceError
                    correlationId
                    $"FileManifest ChunkingSuiteId must match UploadSession ChunkingSuiteId. Expected {session.ChunkingSuiteId}, actual {manifest.ChunkingSuiteId}."
            )
        elif String.IsNullOrWhiteSpace manifest.StoragePoolId then
            Error(graceError correlationId "FileManifest StoragePoolId must be recorded before finalization.")
        elif manifest.StoragePoolId <> session.StoragePoolId then
            Error(
                graceError
                    correlationId
                    $"FileManifest StoragePoolId must match UploadSession StoragePoolId. Expected {session.StoragePoolId}, actual {manifest.StoragePoolId}."
            )
        else
            Ok()

    /// Validates finalize replay manifest identity before the operation continues.
    let private validateFinalizeReplayManifestIdentity correlationId (session: UploadSessionDto) (manifest: FileManifest) finalizedManifestAddress =
        validateFinalizeSessionFields correlationId session manifest
        |> Result.bind (fun () ->
            if isNull manifest.Blocks
               || manifest.Blocks.Count = 0 then
                Error(graceError correlationId "FinalizeManifest replay manifest must include accepted ContentBlocks.")
            else
                let missingBlockIndex =
                    manifest.Blocks
                    |> Seq.mapi (fun index block -> index, block)
                    |> Seq.tryFind (fun (_, block) -> isNull (box block))

                match missingBlockIndex with
                | Some (index, _) -> Error(graceError correlationId $"FinalizeManifest replay manifest Blocks[{index}] is required.")
                | None ->
                    let expectedManifestAddress = ContentAddress.computeManifestAddressForManifest manifest

                    if manifest.ManifestAddress
                       <> expectedManifestAddress then
                        Error(
                            graceError
                                correlationId
                                $"FinalizeManifest replay ManifestAddress must match manifest content. Expected {expectedManifestAddress}, actual {manifest.ManifestAddress}."
                        )
                    elif manifest.ManifestAddress
                         <> finalizedManifestAddress then
                        Error(
                            graceError
                                correlationId
                                $"FinalizeManifest replay ManifestAddress must match durable finalized manifest address. Expected {finalizedManifestAddress}, actual {manifest.ManifestAddress}."
                        )
                    else
                        Ok())

    /// Coordinates finalize block payload logic for the UploadSession actor.
    let private finalizeBlockPayload (payload: FinalizeManifestBlockPayload) =
        if isNull (box payload) then
            Unchecked.defaultof<ManifestValidation.ManifestBlockPayload>
        else
            ManifestValidation.createBlockPayload payload.Address payload.Payload

    /// Coordinates finalize manifest logic for the UploadSession actor.
    let private finalizeManifest (session: UploadSessionDto) (finalize: FinalizeManifest) (metadata: EventMetadata) =
        if isNull (box finalize) then
            Error(graceError metadata.CorrelationId "FinalizeManifest payload is required.")
        else
            validateFinalizeSessionFields metadata.CorrelationId session finalize.Manifest
            |> Result.bind (fun () -> validateManifestBlockPresence metadata.CorrelationId session finalize.Manifest)
            |> Result.bind (fun () ->
                validateClaimedMetadataForFinalize metadata.CorrelationId session.StoragePoolId session finalize.Manifest finalize.ClaimedMetadata)
            |> Result.bind (fun () ->
                let blockPayloads =
                    if isNull finalize.BlockPayloads then
                        Unchecked.defaultof<ManifestValidation.ManifestBlockPayload array>
                    else
                        finalize.BlockPayloads
                        |> Array.map finalizeBlockPayload

                match ManifestValidation.validate session.ChunkingSuiteId finalize.Manifest blockPayloads with
                | Ok _ ->
                    let events =
                        [
                            { Event = UploadSessionEventType.Finalized(finalize.OperationId, finalize.Manifest); Metadata = metadata }
                        ]
                        @ cleanupEvents session finalize.OperationId metadata

                    okDecision session finalize.OperationId events false "Upload session manifest finalized."
                | Error error -> Error(graceError metadata.CorrelationId (manifestValidationErrorMessage error)))

    /// Validates finalize replay manifest against durable state before the operation continues.
    let private validateFinalizeReplayManifestAgainstDurableState (session: UploadSessionDto) (finalize: FinalizeManifest) (metadata: EventMetadata) =
        if isNull (box finalize) then
            Error(graceError metadata.CorrelationId "FinalizeManifest payload is required for replay.")
        else
            match session.FinalizedManifestAddress with
            | None -> Error(graceError metadata.CorrelationId "Durable finalized manifest address is required for FinalizeManifest replay.")
            | Some finalizedManifestAddress -> validateFinalizeReplayManifestIdentity metadata.CorrelationId session finalize.Manifest finalizedManifestAddress

    /// Coordinates confirm block upload logic for the UploadSession actor.
    let private confirmBlockUpload (session: UploadSessionDto) (confirmation: ConfirmBlockUploaded) (metadata: EventMetadata) =
        if String.IsNullOrWhiteSpace confirmation.ContentBlockAddress then
            Error(graceError metadata.CorrelationId "ContentBlockAddress is required.")
        elif isNull confirmation.Payload then
            Error(graceError metadata.CorrelationId "ContentBlock payload is required.")
        elif confirmation.Payload.LongLength = 0L then
            Error(graceError metadata.CorrelationId "ContentBlock payload must not be empty.")
        else
            match validateStoragePlacement metadata.CorrelationId confirmation.StoragePlacement with
            | Some error -> Error error
            | None ->
                match findBlockIntents session confirmation.ContentBlockAddress with
                | intents when intents.Length = 0 ->
                    Error(graceError metadata.CorrelationId $"Block upload intent does not exist for ContentBlockAddress {confirmation.ContentBlockAddress}.")
                | intents when
                    intents
                    |> Array.exists (fun intent -> intent.ExpectedPayloadLength = confirmation.Payload.LongLength)
                    |> not
                    ->
                    let expectedLengths =
                        intents
                        |> Array.map (fun intent -> intent.ExpectedPayloadLength.ToString())
                        |> String.concat ", "

                    Error(
                        graceError
                            metadata.CorrelationId
                            $"ContentBlock payload length mismatch. Expected one of [{expectedLengths}], actual {confirmation.Payload.LongLength}."
                    )
                | _ ->
                    match ContentBlockFormat.decode confirmation.Payload with
                    | Error error -> Error(graceError metadata.CorrelationId (contentBlockError error))
                    | Ok decodedBlock ->
                        match ContentBlockFormat.validateAddress confirmation.ContentBlockAddress decodedBlock with
                        | Error error -> Error(graceError metadata.CorrelationId (contentBlockError error))
                        | Ok () ->
                            let logicalLength = decodedLogicalLength decodedBlock

                            let matchingLogicalLength =
                                findBlockIntents session confirmation.ContentBlockAddress
                                |> Array.filter (fun intent -> intent.ExpectedPayloadLength = confirmation.Payload.LongLength)

                            if matchingLogicalLength
                               |> Array.exists (fun intent -> intent.LogicalLength = logicalLength)
                               |> not then
                                let expectedLengths =
                                    matchingLogicalLength
                                    |> Array.map (fun intent -> intent.LogicalLength.ToString())
                                    |> String.concat ", "

                                Error(
                                    graceError
                                        metadata.CorrelationId
                                        $"ContentBlock logical length mismatch. Expected one of [{expectedLengths}], actual {logicalLength}."
                                )
                            else
                                let confirmedBlock =
                                    {
                                        ContentBlockAddress = confirmation.ContentBlockAddress
                                        PayloadLength = confirmation.Payload.LongLength
                                        StoragePlacement = confirmation.StoragePlacement
                                        Ranges = physicalRangesFromDecodedBlock decodedBlock
                                        ConfirmedAt = metadata.Timestamp
                                    }

                                let events =
                                    [
                                        { Event = UploadSessionEventType.BlockUploadConfirmed(confirmation.OperationId, confirmedBlock); Metadata = metadata }
                                    ]

                                okDecision session confirmation.OperationId events false "ContentBlock upload confirmed."

    /// Validates a UploadSession command and derives the events needed for a state transition.
    let decideCommand (events: seq<UploadSessionEvent>) (session: UploadSessionDto) (command: UploadSessionCommand) (metadata: EventMetadata) =
        let operationId = operationId command

        if String.IsNullOrWhiteSpace operationId then
            Error(graceError metadata.CorrelationId "UploadSession command requires a non-empty operation id.")
        elif
            match command with
            | UploadSessionCommand.Start start when session.UploadSessionId <> UploadSessionId.Empty ->
                start.BranchId <> session.BranchId
                || start.AuthorizedScope <> session.AuthorizedScope
            | _ -> false
        then
            Error(graceError metadata.CorrelationId "UploadSession BranchId and AuthorizedScope must match the original request.")
        elif
            match command with
            | UploadSessionCommand.ConfirmBlockUploaded _ -> hasAppliedBlockUploadConfirmedOperationId events operationId
            | UploadSessionCommand.DeletePhysicalState _ ->
                // An earlier upload intent can have the ID derived for cleanup. Only a recorded deletion permits replay.
                events
                |> Seq.exists (fun recorded ->
                    match recorded.Event with
                    | UploadSessionEventType.PhysicalStateDeleted id -> id = operationId
                    | _ -> false)
            | _ -> hasAppliedOperationId events operationId
        then
            okDecision session operationId [] true "Upload session command replayed."
        elif
            match command with
            | UploadSessionCommand.ConfirmBlockUploaded _ -> hasAppliedOperationId events operationId
            | _ -> false
        then
            Error(
                graceError
                    metadata.CorrelationId
                    $"UploadSession OperationId {operationId} was already applied to a non-confirm event and cannot confirm a ContentBlock upload."
            )
        else
            match command with
            | UploadSessionCommand.Start start ->
                if session.LifecycleState
                   <> UploadSessionLifecycleState.NotStarted then
                    Error(graceError metadata.CorrelationId "UploadSession has already been started.")
                elif start.UploadSessionId = UploadSessionId.Empty then
                    Error(graceError metadata.CorrelationId "UploadSessionId must be a non-empty Guid.")
                elif start.RepositoryId = RepositoryId.Empty then
                    Error(graceError metadata.CorrelationId "RepositoryId must be a non-empty Guid.")
                elif String.IsNullOrWhiteSpace start.StoragePoolId then
                    Error(graceError metadata.CorrelationId "StoragePoolId must be recorded when the upload session starts.")
                elif start.ExpectedSize <= 0L then
                    Error(graceError metadata.CorrelationId "ExpectedSize must be greater than zero.")
                else
                    let events =
                        [
                            { Event = UploadSessionEventType.Started start; Metadata = metadata }
                        ]

                    okDecision session operationId events false "Upload session started."
            | UploadSessionCommand.Abandon operationId ->
                match terminalMutationError session command metadata.CorrelationId with
                | Some error -> Error error
                | None ->
                    match session.LifecycleState with
                    | UploadSessionLifecycleState.Started
                    | UploadSessionLifecycleState.Discovering
                    | UploadSessionLifecycleState.UploadingBlocks
                    | UploadSessionLifecycleState.ClaimingRanges ->
                        let events =
                            [
                                { Event = UploadSessionEventType.Abandoned operationId; Metadata = metadata }
                            ]
                            @ cleanupEvents session operationId metadata

                        okDecision session operationId events false "Upload session abandoned."
                    | UploadSessionLifecycleState.NotStarted -> Error(graceError metadata.CorrelationId "UploadSession must be started before Abandon.")
                    | _ -> Error(graceError metadata.CorrelationId $"UploadSession cannot Abandon from {session.LifecycleState}.")
            | UploadSessionCommand.Expire operationId ->
                match terminalMutationError session command metadata.CorrelationId with
                | Some error -> Error error
                | None ->
                    match session.LifecycleState with
                    | UploadSessionLifecycleState.Started
                    | UploadSessionLifecycleState.Discovering
                    | UploadSessionLifecycleState.UploadingBlocks
                    | UploadSessionLifecycleState.ClaimingRanges ->
                        let events =
                            [
                                { Event = UploadSessionEventType.Expired operationId; Metadata = metadata }
                            ]
                            @ cleanupEvents session operationId metadata

                        okDecision session operationId events false "Upload session expired."
                    | UploadSessionLifecycleState.NotStarted -> Error(graceError metadata.CorrelationId "UploadSession must be started before Expire.")
                    | _ -> Error(graceError metadata.CorrelationId $"UploadSession cannot Expire from {session.LifecycleState}.")
            | UploadSessionCommand.DeletePhysicalState operationId ->
                match session.LifecycleState with
                | UploadSessionLifecycleState.NotStarted
                | UploadSessionLifecycleState.StateDeleted -> okDecision session operationId [] true "Upload session physical state was already deleted."
                | UploadSessionLifecycleState.RetentionPending ->
                    let events =
                        [
                            { Event = UploadSessionEventType.PhysicalStateDeleted operationId; Metadata = metadata }
                        ]

                    okDecision session operationId events false "Upload session physical state deleted."
                | _ -> Error(graceError metadata.CorrelationId $"UploadSession cannot DeletePhysicalState from {session.LifecycleState}.")
            | UploadSessionCommand.RegisterBlockUploadIntent intent ->
                match requireStartedSession session command metadata.CorrelationId with
                | Some error -> Error error
                | None ->
                    match validateIntent metadata.CorrelationId intent with
                    | Some error -> Error error
                    | None ->
                        let blockUploadIntent =
                            {
                                ContentBlockAddress = intent.ContentBlockAddress
                                LogicalOffset = intent.LogicalOffset
                                LogicalLength = intent.LogicalLength
                                ExpectedPayloadLength = intent.ExpectedPayloadLength
                                RegisteredAt = metadata.Timestamp
                            }

                        let events =
                            [
                                { Event = UploadSessionEventType.BlockUploadIntentRegistered(intent.OperationId, blockUploadIntent); Metadata = metadata }
                            ]

                        okDecision session intent.OperationId events false "Block upload intent registered."
            | UploadSessionCommand.ConfirmBlockUploaded confirmation ->
                match requireStartedSession session command metadata.CorrelationId with
                | Some error -> Error error
                | None -> confirmBlockUpload session confirmation metadata
            | UploadSessionCommand.IssueDedupeDiscovery discovery ->
                match requireStartedSession session command metadata.CorrelationId with
                | Some error -> Error error
                | None -> issueDedupeDiscovery session discovery metadata
            | UploadSessionCommand.ClaimReuseRanges claim ->
                match requireStartedSession session command metadata.CorrelationId with
                | Some error -> Error error
                | None -> claimReuseRanges session claim metadata
            | UploadSessionCommand.FinalizeManifest finalize ->
                match terminalMutationError session command metadata.CorrelationId with
                | Some error -> Error error
                | None ->
                    match session.LifecycleState with
                    | UploadSessionLifecycleState.Started
                    | UploadSessionLifecycleState.Discovering
                    | UploadSessionLifecycleState.UploadingBlocks
                    | UploadSessionLifecycleState.ClaimingRanges -> finalizeManifest session finalize metadata
                    | UploadSessionLifecycleState.NotStarted ->
                        Error(graceError metadata.CorrelationId "UploadSession must be started before FinalizeManifest.")
                    | _ -> Error(graceError metadata.CorrelationId $"UploadSession cannot FinalizeManifest from {session.LifecycleState}.")

    /// Stamps a first FinalizeManifest decision at the instant this grain verified its evidence. The Finalized event,
    /// and so UploadSessionDto.CompletedAt and the cleanup schedule, mark when the upload finished, not when its
    /// finalize request arrived: hydrating and checking a large manifest can take many minutes, and the request's
    /// instant comes from another server's clock, which may run ahead of this one (#1145). Only the instants change,
    /// so the manifest and its bytes are validated once, by the decision itself. A replay decides no new events, so
    /// the first stamp stays.
    let stampFinalizeAtVerification (session: UploadSessionDto) (decision: UploadSessionDecision) (verifiedAt: Instant) =
        let stamp (uploadSessionEvent: UploadSessionEvent) =
            let metadata = { uploadSessionEvent.Metadata with Timestamp = verifiedAt }

            match uploadSessionEvent.Event with
            | UploadSessionEventType.CleanupReminderScheduled (cleanupOperationId, _) ->
                {
                    Event =
                        UploadSessionEventType.CleanupReminderScheduled(cleanupOperationId, metadata.Timestamp.Plus(DefaultPhysicalDeletionReminderDuration))
                    Metadata = metadata
                }
            | _ -> { uploadSessionEvent with Metadata = metadata }

        let events = decision.Events |> List.map stamp
        { decision with Events = events; Session = applyEvents events session }

    /// How long an open upload session may go without genuine progress before it may expire (#1276).
    let internal inactivityWindow = UploadSessionInactivityWindow

    /// When an upload session's inactivity window closes: one hour after the latest genuine progress its recorded
    /// events show. Genuine progress is the Start, the first confirmation of each ContentBlock address, a claim that
    /// adds a reuse range not claimed before, and the first Finalized. Confirming an already-confirmed address again,
    /// under any operation ID, is not progress. None when no Start is recorded. It reads no clock and does no I/O.
    type private InactivityProgress() =
        let confirmedAddresses = HashSet<ContentBlockAddress>(StringComparer.Ordinal)
        let claimedRangeKeys = HashSet<string>(StringComparer.Ordinal)
        let mutable started = false
        let mutable finalized = false
        let mutable latestProgress: Instant option = None

        /// Apply a committed event once, including when rebuilding after a restart.
        member _.Record(uploadSessionEvent: UploadSessionEvent) =
            let isProgress =
                match uploadSessionEvent.Event with
                | UploadSessionEventType.Started _ when not started ->
                    started <- true
                    true
                | UploadSessionEventType.BlockUploadConfirmed (_, confirmedBlock) -> confirmedAddresses.Add(confirmedBlock.ContentBlockAddress)
                | UploadSessionEventType.ReuseRangesClaimed (_, claimedRanges) ->
                    claimedRanges
                    |> Array.fold
                        (fun addedRange claimedRange ->
                            claimedRangeKeys.Add(claimedRangeKey claimedRange)
                            || addedRange)
                        false
                | UploadSessionEventType.Finalized _ when not finalized ->
                    finalized <- true
                    true
                | _ -> false

            if isProgress then
                let progressAt = uploadSessionEvent.Metadata.Timestamp

                match latestProgress with
                | Some latest when latest >= progressAt -> ()
                | _ -> latestProgress <- Some progressAt

        /// Activation time, retries and outage duration never enter this calculation.
        member _.Deadline =
            if started then
                latestProgress
                |> Option.map (fun latest -> latest.Plus(inactivityWindow))
            else
                None

    /// Reconstruct the same deadline from the event document without an actor or a clock.
    let internal inactivityDeadline (events: seq<UploadSessionEvent>) =
        let progress = InactivityProgress()
        Seq.iter progress.Record events
        progress.Deadline

    /// Whether an upload session may expire for inactivity at `now`: only a started session that is still open, at or
    /// after `effectiveDeadline`. A session that never started, or that already finalized, expired, was abandoned, or
    /// had its state deleted, is never due, so a check after Expire is recorded changes nothing. The caller reads its
    /// clock once and passes `now`; this reads no clock and does no I/O.
    let internal isDueForInactivityExpiry (session: UploadSessionDto) (effectiveDeadline: Instant option) (now: Instant) =
        match session.LifecycleState, effectiveDeadline with
        | (UploadSessionLifecycleState.Started
          | UploadSessionLifecycleState.Discovering
          | UploadSessionLifecycleState.UploadingBlocks
          | UploadSessionLifecycleState.ClaimingRanges),
          Some deadline -> now >= deadline
        | _ -> false

    /// Implements the Orleans grain for session actor.
    type UploadSessionActor internal (state: IPersistentState<List<UploadSessionEvent>>, clock: IClock) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("UploadSession.Actor")
        let mutable uploadSessionDto = UploadSessionDto.Default
        let mutable needsReload = false
        let mutable progress = InactivityProgress()

        /// Rebuild the snapshot from the events loaded with the current storage version.
        let rebuildSnapshot () =
            progress <- InactivityProgress()

            uploadSessionDto <-
                state.State
                |> Seq.fold
                    (fun dto event ->
                        progress.Record event
                        UploadSessionDto.UpdateDto event dto)
                    UploadSessionDto.Default

            needsReload <- false

        /// A failed write may have committed. Leave the flag set until both the read and the fold succeed.
        let ensureLoaded () =
            task {
                if needsReload then
                    do! state.ReadStateAsync()
                    rebuildSnapshot ()
            }

        /// Orleans activates the session with the silo clock. Request timestamps do not determine expiry.
        new([<PersistentState(StateName.UploadSession, Constants.GraceActorStorage)>] state: IPersistentState<List<UploadSessionEvent>>) =
            UploadSessionActor(state, SystemClock.Instance)

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            rebuildSnapshot ()
            Task.CompletedTask

        /// Until storage acknowledges the append and the snapshot advances, neither view is safe for another turn.
        member private this.ApplyEvents(events: UploadSessionEvent list) =
            task {
                needsReload <- true

                for uploadSessionEvent in events do
                    state.State.Add(uploadSessionEvent)

                do! state.WriteStateAsync()

                List.iter progress.Record events
                uploadSessionDto <- applyEvents events uploadSessionDto
                needsReload <- false
            }

        /// Replace the one session-scoped wakeup, including the transition to terminal retention.
        member private this.ScheduleCleanup(session: UploadSessionDto, operationId, due, correlationId) =
            let cleanup = createCleanupReminderState session.UploadSessionId session.RepositoryId operationId correlationId

            ReminderDto.CreateWithId
                (cleanupReminderId session.RepositoryId session.UploadSessionId)
                actorName
                this.IdentityString
                session.OwnerId
                session.OrganizationId
                session.RepositoryId
                ReminderTypes.PhysicalDeletion
                due
                (ReminderState.UploadSessionPhysicalDeletion cleanup)
                correlationId
            |> createReminder

        /// Keep the inactivity wakeup until abandonment or expiry and all hold releases have committed.
        /// A lost reply resumes at the original terminal timestamp, even if retention was already scheduled.
        member private this.CloseSession(terminal: UploadSessionEvent, recorded: bool) =
            task {
                let session = uploadSessionDto
                let metadata = terminal.Metadata
                let operationId = eventOperationId terminal
                let due = metadata.Timestamp.Plus(DefaultPhysicalDeletionReminderDuration)

                let id = cleanupReminderId session.RepositoryId session.UploadSessionId

                let! pending =
                    (Reminder.CreateActorProxy id metadata.CorrelationId)
                        .Get metadata.CorrelationId

                let retentionScheduled = recorded && pending.ReminderTime = due

                // Abandon can arrive before the last hour of inactivity has elapsed. Repair a missing
                // or late wakeup from stored progress without moving an earlier delivery forward.
                let wakeup =
                    match terminal.Event with
                    | UploadSessionEventType.Abandoned _ -> defaultArg progress.Deadline metadata.Timestamp
                    | _ -> metadata.Timestamp

                if not retentionScheduled
                   && (pending.ReminderId = ReminderId.Empty
                       || pending.ReminderTime > wakeup) then
                    do! this.ScheduleCleanup(session, operationId, wakeup, metadata.CorrelationId)

                if not recorded then do! this.ApplyEvents [ terminal ]

                for intent in
                    session.BlockUploadIntents
                    |> Array.distinctBy (fun intent -> intent.ContentBlockAddress) do
                    let key = ContentBlockMetadataActorKey.Create session.StoragePoolId intent.ContentBlockAddress
                    let block = orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(key, metadata.CorrelationId)

                    match! block.ReleaseUploadHold session.RepositoryId session.UploadSessionId metadata with
                    | Error error -> invalidOp error.Error
                    | Ok () -> ()

                if not retentionScheduled then
                    do! this.ScheduleCleanup(session, operationId, due, metadata.CorrelationId)

                do! this.ApplyEvents(cleanupEvents session operationId metadata)
            }

        /// Resume the terminal event before accepting another command or delivery.
        member private this.FinishClosure() =
            if uploadSessionDto.LifecycleState = UploadSessionLifecycleState.Expired
               || uploadSessionDto.LifecycleState = UploadSessionLifecycleState.Abandoned then
                this.CloseSession(state.State[state.State.Count - 1], true)
            else
                Task.FromResult()

        /// The persisted progress alone sets the deadline. Return true only when this turn replaced the
        /// inactivity Reminder. The expiry operation has its own id, so a refused command cannot replay as a success.
        member private this.CheckExpiry(now, correlationId) =
            task {
                let due = isDueForInactivityExpiry uploadSessionDto progress.Deadline now

                if due then
                    let metadata =
                        { Timestamp = now; CorrelationId = correlationId; Principal = "system"; ClientType = None; Properties = Dictionary<string, string>() }

                    let expire = UploadSessionCommand.Expire(Guid.NewGuid().ToString("N"))

                    match decideCommand state.State uploadSessionDto expire metadata with
                    | Ok decision -> do! this.CloseSession(decision.Events.Head, false)
                    | Error error -> invalidOp error.Error

                else
                    do! this.FinishClosure()

                return due
            }

        /// Validate before acquiring a hold. A caller with no final placement needs conditional creation
        /// under that hold. A caller that has already materialized the block supplies its existing placement.
        member private this.ConfirmUpload(confirmation: ConfirmBlockUploaded, metadata: EventMetadata) =
            task {
                let session = uploadSessionDto
                let address = confirmation.ContentBlockAddress
                let create = confirmation.StoragePlacement = ContentBlockStoragePlacement.Empty

                let prepared =
                    if create then
                        resolveUploadSessionStoragePoolRoute session.RepositoryId session.StoragePoolId metadata.CorrelationId
                        |> Result.map (fun route ->
                            let placement = StoragePoolRouting.storagePlacementForObjectKey route.Shard (StorageKeys.contentBlockObjectKey address) None
                            { confirmation with StoragePlacement = placement })
                    else
                        Ok confirmation

                match prepared with
                | Error error -> return Error error
                | Ok upload ->
                    match decideCommand state.State session (UploadSessionCommand.ConfirmBlockUploaded upload) metadata with
                    | Ok decision when not decision.WasIdempotentReplay ->
                        let key = ContentBlockMetadataActorKey.Create session.StoragePoolId address
                        let block = orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(key, metadata.CorrelationId)

                        match! block.AcquireUploadHold session.RepositoryId session.UploadSessionId metadata with
                        | Error error -> return Error error
                        | Ok () ->
                            let checkExpiry () = this.CheckExpiry(clock.GetCurrentInstant(), metadata.CorrelationId)

                            let! result =
                                if create then
                                    materializeValidatedContentBlock upload checkExpiry metadata.CorrelationId
                                else
                                    Task.FromResult(Ok upload.StoragePlacement)

                            let verifiedAt = clock.GetCurrentInstant()
                            let! closed = this.CheckExpiry(verifiedAt, metadata.CorrelationId)

                            if closed then
                                return Error(graceError metadata.CorrelationId "UploadSession expired before block confirmation completed.")
                            else
                                match result, decision.Events with
                                | Error error, _ -> return Error error
                                | Ok placement, [ { Event = UploadSessionEventType.BlockUploadConfirmed (id, confirmed) } ] ->
                                    let verified = { confirmed with StoragePlacement = placement; ConfirmedAt = verifiedAt }

                                    let recorded =
                                        {
                                            Event = UploadSessionEventType.BlockUploadConfirmed(id, verified)
                                            Metadata = { metadata with Timestamp = verifiedAt }
                                        }

                                    return okDecision session id [ recorded ] false decision.Message
                                | _ -> return invalidOp "Confirmation requires one BlockUploadConfirmed event."
                    | result -> return result
            }

        /// A previously due delivery can reach this turn after expiry replaced its Reminder. Honor retention
        /// and keep the same staging-delete prerequisite for direct and delivered expiry cleanup.
        member private this.PrepareDeletion(now, metadata: EventMetadata, delivered) =
            let correlationId = metadata.CorrelationId

            task {
                let expired =
                    uploadSessionDto.LifecycleState = UploadSessionLifecycleState.RetentionPending
                    && state.State.Exists (fun recorded ->
                        match recorded.Event with
                        | UploadSessionEventType.Expired _ -> true
                        | _ -> false)

                do! this.RetireFinalizedHolds metadata

                if expired
                   && (uploadSessionDto.CleanupReminderScheduledAt
                       |> Option.exists (fun due -> now < due)) then
                    return Error(graceError correlationId "UploadSession expiry cleanup is not due yet.")
                elif delivered || expired then
                    match! deleteUploadSessionStagingPayloads uploadSessionDto correlationId with
                    | Error error -> return Error error
                    | Ok _ -> return Ok()
                else
                    return Ok()
            }

        /// Coordinates compact physical state events logic for the UploadSession actor.
        member private this.CompactPhysicalStateEvents() =
            task {
                let retainedEvents =
                    state.State
                    |> compactEventsForPhysicalStateCleanup
                    |> List.toArray

                needsReload <- true
                state.State.Clear()

                let mutable index = 0

                while index < retainedEvents.Length do
                    state.State.Add(retainedEvents[index])
                    index <- index + 1

                do! state.WriteStateAsync()

                rebuildSnapshot ()
            }

        /// Coordinates prevalidate finalized content block metadata logic for the UploadSession actor.
        member private this.PrevalidateFinalizedContentBlockMetadata decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            task {
                let storagePoolId = decision.Session.StoragePoolId

                let metadataCommandsResult =
                    tryCreateContentBlockMetadataMergeCommandsForFinalizedBlocks
                        metadata.CorrelationId
                        storagePoolId
                        finalize.OperationId
                        decision.Session
                        finalize.Manifest
                        finalize.ClaimedMetadata

                let mutable metadataIndex = 0
                let mutable metadataError = None
                let prevalidatedMerges = ResizeArray<IContentBlockMetadataActor * MergeContentBlockPhysicalRanges>()

                match metadataCommandsResult with
                | Error error -> return Error error
                | Ok metadataCommands ->
                    let findClaimedBlock = createClaimedBlockLookup decision.Session finalize.Manifest

                    while metadataIndex < metadataCommands.Length
                          && metadataError.IsNone do
                        match metadataCommands[metadataIndex] with
                        | ContentBlockMetadataCommand.MergePhysicalRanges merge ->
                            let actorKey = ContentBlockMetadataActorKey.Create merge.StoragePoolId merge.ContentBlockAddress

                            let metadataActor = orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(actorKey, metadata.CorrelationId)

                            let claimedBlock = findClaimedBlock merge.ContentBlockAddress

                            let! currentMetadata = metadataActor.Get metadata.CorrelationId

                            let prevalidationResult =
                                match claimedBlock with
                                | Some _ ->
                                    match currentMetadata with
                                    | None ->
                                        Error(
                                            graceError
                                                metadata.CorrelationId
                                                $"Authoritative ContentBlockMetadata is absent for claimed reuse range {merge.ContentBlockAddress}; claimed reuse cannot be finalized."
                                        )
                                    | Some authoritativeMetadata ->
                                        match
                                            createRevalidatedClaimedMetadataMergeCommand
                                                metadata.CorrelationId
                                                storagePoolId
                                                finalize.OperationId
                                                decision.Session
                                                findClaimedBlock
                                                finalize.ClaimedMetadata
                                                authoritativeMetadata
                                            with
                                        | Error error -> Error error
                                        | Ok None ->
                                            Error(
                                                graceError
                                                    metadata.CorrelationId
                                                    $"Authoritative ContentBlockMetadata could not be revalidated for claimed reuse range {merge.ContentBlockAddress}."
                                            )
                                        | Ok (Some revalidatedCommand) ->
                                            match revalidatedCommand with
                                            | ContentBlockMetadataCommand.MergePhysicalRanges revalidatedMerge ->
                                                let preconditionedMerge = withFinalizeMergePrecondition revalidatedMerge

                                                match
                                                    ContentBlockMetadata.createMergedMetadata
                                                        metadata.CorrelationId
                                                        currentMetadata
                                                        preconditionedMerge
                                                        metadata.Timestamp
                                                    with
                                                | Ok _ ->
                                                    prevalidatedMerges.Add(metadataActor, preconditionedMerge)
                                                    Ok()
                                                | Error error -> Error error
                                            | _ ->
                                                Error(
                                                    graceError
                                                        metadata.CorrelationId
                                                        $"Authoritative ContentBlockMetadata revalidation produced an unsupported command for claimed reuse range {merge.ContentBlockAddress}."
                                                )
                                | None ->
                                    let preconditionedMerge =
                                        merge
                                        |> rebaseUploadedMergeOnCurrentMetadata currentMetadata
                                        |> withFinalizeMergePrecondition

                                    match
                                        ContentBlockMetadata.createMergedMetadata metadata.CorrelationId currentMetadata preconditionedMerge metadata.Timestamp
                                        with
                                    | Ok _ ->
                                        prevalidatedMerges.Add(metadataActor, preconditionedMerge)
                                        Ok()
                                    | Error error -> Error error

                            match prevalidationResult with
                            | Ok () -> ()
                            | Error error -> metadataError <- Some error
                        | _ -> ()

                        metadataIndex <- metadataIndex + 1

                    match metadataError with
                    | Some error -> return Error error
                    | None -> return Ok(prevalidatedMerges.ToArray())
            }

        /// Coordinates revalidate prevalidated content block metadata logic for the UploadSession actor.
        member private this.RevalidatePrevalidatedContentBlockMetadata
            (prevalidatedMerges: (IContentBlockMetadataActor * MergeContentBlockPhysicalRanges) array)
            (metadata: EventMetadata)
            =
            task {
                let mutable metadataIndex = 0
                let mutable metadataError = None

                while metadataIndex < prevalidatedMerges.Length
                      && metadataError.IsNone do
                    /// Coordinates metadata actor logic for the UploadSession actor.
                    let metadataActor, merge = prevalidatedMerges[metadataIndex]
                    let! currentMetadata = metadataActor.Get metadata.CorrelationId

                    match ContentBlockMetadata.createMergedMetadata metadata.CorrelationId currentMetadata merge metadata.Timestamp with
                    | Ok _ -> ()
                    | Error error -> metadataError <- Some error

                    metadataIndex <- metadataIndex + 1

                match metadataError with
                | Some error -> return Error error
                | None -> return Ok()
            }

        /// Retire only this session's upload intents with the corresponding merge. A reuse-only address
        /// has no hold to retire. A retry after a concurrent metadata change must use the same operation.
        member private this.MergePrevalidatedContentBlockMetadata
            (finalizeOperationId: UploadSessionOperationId)
            (intents: HashSet<ContentBlockAddress>)
            (prevalidatedMerges: (IContentBlockMetadataActor * MergeContentBlockPhysicalRanges) array)
            (metadata: EventMetadata)
            =
            task {
                let mutable metadataIndex = 0
                let mutable metadataError = None
                let mergedMetadata = ResizeArray<ContentBlockMetadata>()

                while metadataIndex < prevalidatedMerges.Length
                      && metadataError.IsNone do
                    let metadataActor, merge = prevalidatedMerges[metadataIndex]

                    /// Keep the range contribution and hold retirement in one block state write.
                    let applyMerge (merge: MergeContentBlockPhysicalRanges) =
                        if intents.Contains merge.ContentBlockAddress then
                            metadataActor.MergeAndReleaseUploadHold
                                merge
                                uploadSessionDto.RepositoryId
                                uploadSessionDto.UploadSessionId
                                finalizeOperationId
                                metadata
                        else
                            metadataActor.MergePhysicalRanges merge metadata

                    let! metadataResult = applyMerge merge

                    match metadataResult with
                    | Ok returnValue -> mergedMetadata.Add(returnValue.ReturnValue.Metadata)
                    | Error error ->
                        let expectedRanges = if isNull merge.ExpectedRanges then Array.empty else merge.ExpectedRanges

                        if merge.IsFinalizeContribution
                           && expectedRanges.Length = 0 then
                            let! currentMetadata = metadataActor.Get metadata.CorrelationId

                            match currentMetadata with
                            | Some _ ->
                                let rebasedMerge =
                                    merge
                                    |> rebaseUploadedMergeOnCurrentMetadata currentMetadata
                                    |> withFinalizeMergePrecondition

                                let! retryResult = applyMerge rebasedMerge

                                match retryResult with
                                | Ok returnValue -> mergedMetadata.Add(returnValue.ReturnValue.Metadata)
                                | Error retryError -> metadataError <- Some retryError
                            | None -> metadataError <- Some error
                        else
                            metadataError <- Some error

                    metadataIndex <- metadataIndex + 1

                match metadataError with
                | Some error -> return Error error
                | None -> return Ok(mergedMetadata.ToArray())
            }

        /// Recover upload holds from a reactivated session before its intents and confirmations are compacted.
        /// A replay can prove a merge or repair one interrupted after the session committed.
        member internal this.RecoverFinalizedUploadHolds(metadata: EventMetadata, ?merged: ContentBlockMetadata array) =
            task {
                let session = uploadSessionDto
                // LastOperationId can already name the cleanup reminder. Only Finalized identifies the original merge.
                let completion =
                    state.State
                    |> Seq.tryPick (fun recorded ->
                        match recorded.Event with
                        | UploadSessionEventType.Finalized (operationId, manifest) -> Some(operationId, manifest)
                        | _ -> None)

                match completion, session.FinalizedManifest with
                | Some (operationId, manifest), Some retained when retained.ManifestAddress = manifest.ManifestAddress ->
                    let addresses = manifestBlockAddresses manifest

                    let intents = uploadIntentAddresses session

                    // Only results acknowledged in this turn prove retirement without another grain call.
                    // On reactivation every intent must be checked against durable block state.
                    for block in defaultArg merged Array.empty do
                        intents.Remove block.ContentBlockAddress |> ignore

                    let included, excluded =
                        intents
                        |> Seq.toArray
                        |> Array.partition addresses.Contains

                    /// Route each release back to the block in the session's recorded storage pool.
                    let block address =
                        let key = ContentBlockMetadataActorKey.Create session.StoragePoolId address
                        orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(key, metadata.CorrelationId)

                    // A failed manifest merge must not strand an unrelated upload.
                    let mutable result = Ok()

                    for address in excluded do
                        if Result.isOk result then
                            let! released = (block address).ReleaseUploadHold session.RepositoryId session.UploadSessionId metadata
                            result <- released

                    let uploads =
                        lazy
                            (createContentBlockMetadataMergeCommandsForFinalizedUploads session.StoragePoolId operationId session manifest
                             |> Array.choose (function
                                 | ContentBlockMetadataCommand.MergePhysicalRanges merge -> Some(merge.ContentBlockAddress, merge)
                                 | _ -> None)
                             |> dict)

                    let claimedBlocks = lazy (createClaimedBlockLookup session manifest)

                    for address in included do
                        if Result.isOk result then
                            let actor = block address
                            // A lost reply can leave both events committed. Check before reconstructing a merge.
                            let! released = actor.ReleaseCompletedUploadHold session.RepositoryId session.UploadSessionId operationId metadata

                            match released with
                            | Ok () -> ()
                            | Error missing ->
                                let! current = actor.Get metadata.CorrelationId

                                // An intent need not have been confirmed. Rebuild a claimed contribution only
                                // from the retained claim and current authoritative evidence, as on finalize.
                                let repair =
                                    match uploads.Value.TryGetValue address, current with
                                    | (true, merge), _ -> Ok(rebaseUploadedMergeOnCurrentMetadata current merge)
                                    | (false, _), Some evidence when evidence.ContentBlockAddress = address ->
                                        match
                                            createRevalidatedClaimedMetadataMergeCommand
                                                metadata.CorrelationId
                                                session.StoragePoolId
                                                operationId
                                                session
                                                claimedBlocks.Value
                                                [| evidence |]
                                                evidence
                                            with
                                        | Ok (Some (ContentBlockMetadataCommand.MergePhysicalRanges merge)) -> Ok merge
                                        | Error error -> Error error
                                        | _ -> Error missing
                                    | _ -> Error missing

                                match repair with
                                | Error error -> result <- Error error
                                | Ok merge ->
                                    let! merged =
                                        this.MergePrevalidatedContentBlockMetadata
                                            operationId
                                            intents
                                            [|
                                                actor, withFinalizeMergePrecondition merge
                                            |]
                                            metadata

                                    result <- merged |> Result.map ignore

                    return result
                | _ -> return Error(graceError metadata.CorrelationId "Upload hold recovery requires the retained finalized manifest.")
            }

        /// Keep the retained evidence available until every guarded release has succeeded.
        member private this.RetireFinalizedHolds(metadata: EventMetadata, ?merged: ContentBlockMetadata array) =
            task {
                if uploadSessionDto.FinalizedManifest.IsSome
                   && uploadSessionDto.LifecycleState
                      <> UploadSessionLifecycleState.StateDeleted then
                    match! this.RecoverFinalizedUploadHolds(metadata, ?merged = merged) with
                    | Ok () -> ()
                    | Error error -> invalidOp error.Error
            }

        /// Coordinates merge finalized content block metadata logic for the UploadSession actor.
        member private this.MergeFinalizedContentBlockMetadata decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            task {
                let! prevalidationResult = this.PrevalidateFinalizedContentBlockMetadata decision finalize metadata

                match prevalidationResult with
                | Error error -> return Error error
                | Ok prevalidatedMerges ->
                    let! revalidationResult = this.RevalidatePrevalidatedContentBlockMetadata prevalidatedMerges metadata

                    match revalidationResult with
                    | Error error -> return Error error
                    | Ok () ->
                        return!
                            this.MergePrevalidatedContentBlockMetadata finalize.OperationId (uploadIntentAddresses decision.Session) prevalidatedMerges metadata
            }

        /// Loads load authoritative finalized manifest metadata data required by the UploadSession actor workflow.
        member private this.LoadAuthoritativeFinalizedManifestMetadata decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            task {
                let authoritativeMetadata = ResizeArray<ContentBlockMetadata>()

                if not (isNull (box finalize)) then
                    let manifestAddresses = finalizedManifestContentBlockAddresses finalize.Manifest
                    let mutable addressIndex = 0
                    let mutable metadataError = None

                    while addressIndex < manifestAddresses.Length
                          && metadataError.IsNone do
                        let contentBlockAddress = manifestAddresses[addressIndex]
                        let actorKey = ContentBlockMetadataActorKey.Create decision.Session.StoragePoolId contentBlockAddress

                        let metadataActor = orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(actorKey, metadata.CorrelationId)

                        let! currentMetadata = metadataActor.Get metadata.CorrelationId

                        match currentMetadata with
                        | Some current when
                            current.StoragePoolId = decision.Session.StoragePoolId
                            && current.ContentBlockAddress = contentBlockAddress
                            ->
                            authoritativeMetadata.Add current
                        | Some _ ->
                            metadataError <-
                                Some(
                                    graceError
                                        metadata.CorrelationId
                                        $"Authoritative ContentBlockMetadata actor returned mismatched metadata for finalize replay repair {contentBlockAddress}."
                                )
                        | None ->
                            metadataError <-
                                Some(
                                    graceError
                                        metadata.CorrelationId
                                        $"Authoritative ContentBlockMetadata is required before repairing finalize replay Dedupe metadata for ContentBlockAddress {contentBlockAddress}."
                                )

                        addressIndex <- addressIndex + 1

                    match metadataError with
                    | Some error -> return Error error
                    | None -> return Ok(authoritativeMetadata.ToArray())
                else
                    return Ok(Array.empty)
            }

        /// Writes the manifest record that Save and downloads read, then hints each finalized block to the dedupe index.
        /// The record write is awaited; the hints are one-way, so block-window and posting upkeep runs after Finalize
        /// returns. Both repeat safely, so a replay repeats them.
        member private this.RegisterFinalizedManifestInDedupe decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            task {
                if not (isNull (box finalize)) then
                    do! DedupeIndexActor.registerFinalizedManifest metadata.CorrelationId decision.Session.StoragePoolId decision.Session finalize.Manifest

                    do!
                        DedupeIndexActor.hintFinalizedBlocks
                            metadata.CorrelationId
                            decision.Session.StoragePoolId
                            finalize.Manifest.ManifestAddress
                            finalize.BlockPayloads
            }

        /// Completion switches directly to retention, with no intermediate inactivity write.
        member private this.ScheduleFinalizeCleanupReminder decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            this.ScheduleCleanup(decision.Session, finalize.OperationId, finalizeCleanupDueAt decision.Session, metadata.CorrelationId)

        /// Progress leaves the original wakeup in place. On early delivery move only that still-current
        /// Reminder to the persisted deadline. A stale delivery must leave its successor alone.
        member private this.ResumeScheduling(reminder: ReminderDto, now: Instant) =
            task {
                let session = uploadSessionDto

                match session.LifecycleState, progress.Deadline with
                | UploadSessionLifecycleState.NotStarted, _ ->
                    // Start scheduled a wakeup but its session write never committed.
                    return true
                | UploadSessionLifecycleState.Finalized, _ ->
                    // Finalized committed but scheduling or recording retention was interrupted.
                    let completion = state.State[state.State.Count - 1]
                    let operationId = eventOperationId completion
                    let due = finalizeCleanupDueAt session
                    let replace = reminder.ReminderTime <> due

                    if replace then
                        do! this.ScheduleCleanup(session, operationId, due, completion.Metadata.CorrelationId)

                    do! this.ApplyEvents(cleanupEventsDueAt operationId due completion.Metadata)
                    return replace
                | UploadSessionLifecycleState.RetentionPending, _ ->
                    // A queued inactivity delivery cannot consume its replacement during retention.
                    return
                        session.CleanupReminderScheduledAt
                        |> Option.exists (fun due -> now < due && reminder.ReminderTime <> due)
                | UploadSessionLifecycleState.StateDeleted, _ -> return false
                | _, Some deadline when
                    reminder.ReminderTime <= now
                    && now < deadline
                    && reminder.ReminderId = cleanupReminderId session.RepositoryId session.UploadSessionId
                    ->
                    let! current = getReminderById reminder.ReminderId reminder.CorrelationId

                    if current = Some reminder then
                        do! createReminder { reminder with ReminderTime = deadline }

                    return true
                | _ -> return false
            }

        /// Validates finalize cleanup reminder before the operation continues.
        member private this.EnsureFinalizeCleanupReminder decision (finalize: FinalizeManifest) (metadata: EventMetadata) =
            task {
                if shouldScheduleFinalizeCleanupReminder decision.Session finalize then
                    do! this.ScheduleFinalizeCleanupReminder decision finalize metadata

                    if decision.Session.CleanupReminderOperationId.IsNone then
                        let retentionEvents = cleanupEventsDueAt finalize.OperationId (finalizeCleanupDueAt decision.Session) metadata

                        if not retentionEvents.IsEmpty then do! this.ApplyEvents retentionEvents
            }

        /// Creates a reminder for this upload session, due at `reminderTime`.
        member private this.CreateReminderAt reminderType reminderTime reminderState correlationId =
            task {
                let reminder =
                    ReminderDto.Create
                        actorName
                        $"{this.IdentityString}"
                        uploadSessionDto.OwnerId
                        uploadSessionDto.OrganizationId
                        uploadSessionDto.RepositoryId
                        reminderType
                        reminderTime
                        reminderState
                        correlationId

                do! createReminder reminder
            }

        interface IGraceReminderWithGuidKey with
            /// Schedules schedule reminder async work for the UploadSession actor.
            member this.ScheduleReminderAsync reminderType delay reminderState correlationId =
                task {
                    do! ensureLoaded ()
                    do! this.CreateReminderAt reminderType (getFutureInstant delay) reminderState correlationId
                }
                :> Task

            /// Handles receive reminder async callbacks for the UploadSession actor.
            /// Cleanup reminders delete only temporary upload coordination state after finalization, abandon or expiration.
            /// They must not delete accepted manifests, content blocks, block metadata or contribution accounting.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    do! ensureLoaded ()

                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.PhysicalDeletion, ReminderState.UploadSessionPhysicalDeletion reminderState ->
                        let now = clock.GetCurrentInstant()
                        let! replaced = this.CheckExpiry(now, reminderState.CorrelationId)

                        let! handled = if replaced then Task.FromResult true else this.ResumeScheduling(reminder, now)

                        if handled then
                            // DeleteIfUnchanged keeps an updated inactivity or retention deadline.
                            return Ok()
                        elif now < reminder.ReminderTime then
                            // The service can select a due id and then fetch its future replacement.
                            // An error leaves that exact document pending for delivery at its own time.
                            return Error(graceError reminderState.CorrelationId "UploadSession cleanup is not due yet.")
                        else
                            let metadata =
                                {
                                    Timestamp = now
                                    CorrelationId = reminderState.CorrelationId
                                    Principal = "system"
                                    ClientType = None
                                    Properties = Dictionary<string, string>()
                                }

                            // A captured inactivity delivery may run after the retention deadline.
                            let operationId = defaultArg uploadSessionDto.CleanupReminderOperationId reminderState.OperationId
                            let command = UploadSessionCommand.DeletePhysicalState operationId

                            match decideCommand state.State uploadSessionDto command metadata with
                            | Ok decision ->
                                match! this.PrepareDeletion(now, metadata, true) with
                                | Error error -> return Error error
                                | Ok _ ->
                                    if not decision.Events.IsEmpty then do! this.ApplyEvents decision.Events

                                    do! this.CompactPhysicalStateEvents()
                                    this.DeactivateActorOnIdle()
                                    return Ok()
                            | Error error -> return Error error
                    | reminderType, reminderState ->
                        return
                            Error(
                                GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName reminderState}."
                                    reminder.CorrelationId
                            )
                }

        interface IUploadSessionActor with
            /// Reports whether this UploadSession actor has persisted state.
            member this.Exists correlationId =
                task {
                    do! ensureLoaded ()

                    return
                        uploadSessionDto.UploadSessionId
                        <> UploadSessionId.Empty
                }

            /// Resolve overdue or interrupted expiry before callers use this snapshot to authorize an upload.
            member this.Get correlationId =
                task {
                    do! ensureLoaded ()
                    let! _ = this.CheckExpiry(clock.GetCurrentInstant(), correlationId)
                    return uploadSessionDto
                }

            /// Returns the persisted UploadSession event stream for replay or audit.
            member this.GetEvents correlationId =
                task {
                    do! ensureLoaded ()
                    return state.State :> IReadOnlyList<UploadSessionEvent>
                }

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                task {
                    do! ensureLoaded ()
                    RequestContext.Set(Constants.CurrentCommandProperty, commandName command)

                    let now = clock.GetCurrentInstant()

                    match command with
                    | UploadSessionCommand.Expire _ -> do! this.FinishClosure()
                    | _ -> do! this.CheckExpiry(now, metadata.CorrelationId) :> Task

                    // The silo stamps progress when it admits the command, even if a queued request has an old clock.
                    let metadata =
                        match command with
                        | UploadSessionCommand.Start _
                        | UploadSessionCommand.ConfirmBlockUploaded _
                        | UploadSessionCommand.ClaimReuseRanges _ -> { metadata with Timestamp = now }
                        | _ -> metadata

                    let! result =
                        task {
                            match command with
                            | UploadSessionCommand.ConfirmBlockUploaded upload -> return! this.ConfirmUpload(upload, metadata)
                            | _ ->
                                match decideCommand state.State uploadSessionDto command metadata, command with
                                | Ok decision, UploadSessionCommand.DeletePhysicalState _ ->
                                    let! prepared = this.PrepareDeletion(now, metadata, false)
                                    return prepared |> Result.map (fun () -> decision)
                                | result, _ -> return result
                        }

                    match result with
                    | Ok decision ->
                        match command with
                        | UploadSessionCommand.FinalizeManifest finalize ->
                            if decision.WasIdempotentReplay then
                                match validateFinalizeReplayManifestAgainstDurableState decision.Session finalize metadata with
                                | Error error -> return Error error
                                | Ok () ->
                                    let! replayMetadataResult =
                                        if decision.Session.LifecycleState = UploadSessionLifecycleState.StateDeleted then
                                            this.LoadAuthoritativeFinalizedManifestMetadata decision finalize metadata
                                        else
                                            this.MergeFinalizedContentBlockMetadata decision finalize metadata

                                    match replayMetadataResult with
                                    | Error error -> return Error error
                                    | Ok merged ->
                                        do! this.EnsureFinalizeCleanupReminder decision finalize metadata
                                        do! this.RetireFinalizedHolds(metadata, merged)
                                        do! this.RegisterFinalizedManifestInDedupe decision finalize metadata

                                        let returnValue =
                                            (GraceReturnValue.Create decision metadata.CorrelationId)
                                                .enhance(nameof RepositoryId, decision.Session.RepositoryId)
                                                .enhance(nameof UploadSessionId, decision.Session.UploadSessionId)
                                                .enhance(nameof UploadSessionOperationId, decision.OperationId)
                                                .enhance (nameof UploadSessionLifecycleState, decision.Session.LifecycleState)

                                        return Ok returnValue
                            else
                                let! prevalidationResult = this.PrevalidateFinalizedContentBlockMetadata decision finalize metadata

                                match prevalidationResult with
                                | Error error -> return Error error
                                | Ok prevalidatedMerges ->
                                    let! revalidationResult = this.RevalidatePrevalidatedContentBlockMetadata prevalidatedMerges metadata
                                    // Evidence reads can span the rest of the hour. Use the same instant for
                                    // the final deadline check and the progress event that would advance it.
                                    let verifiedAt = clock.GetCurrentInstant()

                                    match revalidationResult with
                                    | Error error -> return Error error
                                    | Ok () when isDueForInactivityExpiry uploadSessionDto progress.Deadline verifiedAt ->
                                        let! _ = this.CheckExpiry(verifiedAt, metadata.CorrelationId)
                                        return Error(graceError metadata.CorrelationId "UploadSession expired before manifest verification completed.")
                                    | Ok () ->
                                        let decision = stampFinalizeAtVerification uploadSessionDto decision verifiedAt

                                        /// Coordinates finalization events logic for the UploadSession actor.
                                        let finalizationEvents, retentionEvents = splitFinalizeEvents decision.Events

                                        if not finalizationEvents.IsEmpty then do! this.ApplyEvents finalizationEvents

                                        do! this.ScheduleFinalizeCleanupReminder decision finalize metadata

                                        if not retentionEvents.IsEmpty then do! this.ApplyEvents retentionEvents

                                        let! metadataMergeResult =
                                            this.MergePrevalidatedContentBlockMetadata
                                                finalize.OperationId
                                                (uploadIntentAddresses decision.Session)
                                                prevalidatedMerges
                                                metadata

                                        match metadataMergeResult with
                                        | Error error -> return Error error
                                        | Ok merged ->
                                            do! this.RetireFinalizedHolds(metadata, merged)
                                            do! this.RegisterFinalizedManifestInDedupe decision finalize metadata

                                            let returnValue =
                                                (GraceReturnValue.Create decision metadata.CorrelationId)
                                                    .enhance(nameof RepositoryId, decision.Session.RepositoryId)
                                                    .enhance(nameof UploadSessionId, decision.Session.UploadSessionId)
                                                    .enhance(nameof UploadSessionOperationId, decision.OperationId)
                                                    .enhance (nameof UploadSessionLifecycleState, decision.Session.LifecycleState)

                                            return Ok returnValue
                        | _ ->
                            if not decision.Events.IsEmpty then
                                match command with
                                | UploadSessionCommand.Abandon _
                                | UploadSessionCommand.Expire _ ->
                                    // The decision also describes retention. Record that only after the effects succeed.
                                    do! this.CloseSession(decision.Events.Head, false)
                                | UploadSessionCommand.Start _ ->
                                    // Schedule before committing Start. Later progress only advances the session's
                                    // deadline. An early delivery reads that deadline and reschedules itself.
                                    do!
                                        this.ScheduleCleanup(
                                            decision.Session,
                                            decision.OperationId,
                                            metadata.Timestamp.Plus(inactivityWindow),
                                            metadata.CorrelationId
                                        )

                                    do! this.ApplyEvents decision.Events
                                | _ -> do! this.ApplyEvents decision.Events

                            match command with
                            | UploadSessionCommand.DeletePhysicalState _ ->
                                do! this.CompactPhysicalStateEvents()
                                this.DeactivateActorOnIdle()
                            | _ -> ()

                            let returnValue =
                                (GraceReturnValue.Create decision metadata.CorrelationId)
                                    .enhance(nameof RepositoryId, decision.Session.RepositoryId)
                                    .enhance(nameof UploadSessionId, decision.Session.UploadSessionId)
                                    .enhance(nameof UploadSessionOperationId, decision.OperationId)
                                    .enhance (nameof UploadSessionLifecycleState, decision.Session.LifecycleState)

                            return Ok returnValue
                    | Error error ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Rejected UploadSession command {Command}. Error: {Error}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            metadata.CorrelationId,
                            commandName command,
                            error.Error
                        )

                        return Error error
                }
