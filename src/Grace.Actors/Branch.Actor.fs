namespace Grace.Actors

open Blake3
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.Branch
open Grace.Types.Events
open Grace.Types.Visibility
open Grace.Types.Common
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Globalization
open System.Linq
open System.Text
open System.Threading.Tasks
open System.Threading

/// Groups Orleans actor helpers for branch keys, proxies, state, or workflow transitions.
module Branch =

    /// Uploads need the recorded Branch identity and deletion state even when latest References cannot be read.
    let internal isLiveInScope (branch: BranchDto) ownerId organizationId repositoryId branchId =
        // Get throws for an uncreated Branch. Upload authorization distinguishes that failure from a mismatch.
        if branch.BranchId = BranchId.Empty then
            invalidOp "The Branch has no recorded identity."

        branch.BranchId = branchId
        && branch.RepositoryId = repositoryId
        && branch.OwnerId = ownerId
        && branch.OrganizationId = organizationId
        && branch.DeletedAt.IsNone

    /// Classifies whether a caller-owned Reference identity is new, an exact retry, or conflicting reuse.
    type internal ReferenceOperationDisposition =
        | NewReference
        | MatchingRetry
        | ConflictingReference

    /// Reports whether one Branch event write succeeded or restored the activation from durable state after failure.
    type internal BranchEventPersistenceOutcome =
        | Persisted
        | FailedRecovered of writeError: exn
        | FailedUnrecoverable of writeError: exn * reloadError: exn

    /// Compares a Reference Create command with durable state under its caller-owned identity.
    let internal classifyReferenceOperation command existingReference =
        match command, existingReference with
        | ReferenceCommand.Create _, Some referenceDto ->
            if Reference.createCommandMatchesReference referenceDto command then
                MatchingRetry
            else
                ConflictingReference
        | ReferenceCommand.Create _, None -> NewReference
        | _ -> invalidArg (nameof command) "Reference operation classification requires a Reference Create command."

    /// The links a Promote stores on its Promotion: BasedOn its verified base, or none for the Repository's initial
    /// Promotion, which has no base.
    let internal promotionLinks basedOn =
        if basedOn = ReferenceId.Empty then
            List.empty
        else
            [ ReferenceLinkType.BasedOn basedOn ]

    /// Preserves duplicate-correlation rejection except when a durable exact Reference retry proves idempotency.
    let internal shouldRejectDuplicateCorrelation hasDuplicateCorrelation disposition = hasDuplicateCorrelation && disposition <> MatchingRetry

    /// Emits a Branch Reference transition only when the caller-owned Reference does not already exist.
    let internal shouldApplyReferenceEvent disposition = disposition = NewReference

    /// Keeps caller-owned operation identity when a projection event carries a different Reference id.
    let internal applyReferenceIdMetadata (properties: IDictionary<string, string>) referenceId =
        if not (properties.ContainsKey(nameof ReferenceId)) then
            properties[nameof ReferenceId] <- $"{referenceId}"

    /// Reports whether the Branch's durable history ever enabled the given Reference type, at creation or by a later
    /// Enabled event. A Branch accepts a Commit, Checkpoint, or Save only while its type is enabled, so a type its history
    /// never enabled has no Reference of that type on the Branch.
    let internal wasEnabledInHistory (branchEvents: BranchEvent seq) (referenceType: ReferenceType) =
        branchEvents
        |> Seq.exists (fun branchEvent ->
            match branchEvent.Event, referenceType with
            | Created(_, _, _, _, _, _, _, permissions, _, _, _), _ -> permissions |> Seq.contains referenceType
            | EnabledCommit true, ReferenceType.Commit
            | EnabledCheckpoint true, ReferenceType.Checkpoint
            | EnabledSave true, ReferenceType.Save -> true
            | _ -> false)

    /// Selects the Commit, Checkpoint, and Save types the rebuild reads only because the Branch's durable history once
    /// enabled them: each is disabled now and its slot is empty. Nothing but a read can say whether a Reference made
    /// before the type was disabled is still live, so the rebuild reads all of them together in one query.
    let internal historyOnlyReconstructionReferenceTypes (branchEvents: BranchEvent seq) (branchDto: BranchDto) =
        [|
            ReferenceType.Commit, branchDto.CommitEnabled, branchDto.LatestCommit
            ReferenceType.Checkpoint, branchDto.CheckpointEnabled, branchDto.LatestCheckpoint
            ReferenceType.Save, branchDto.SaveEnabled, branchDto.LatestSave
        |]
        |> Array.filter (fun (referenceType, enabled, slot) ->
            not enabled
            && slot.ReferenceId = ReferenceId.Empty
            && wasEnabledInHistory branchEvents referenceType)
        |> Array.map (fun (referenceType, _, _) -> referenceType)

    /// Selects the Reference types whose newest Reference the latest-by-type read returns when the public Branch
    /// projection is rebuilt from `branchDto` and the Branch's durable events. A Commit, Checkpoint, or Save type is read
    /// while it's enabled, while its slot names a Reference, or when the durable history ever enabled it: its Reference
    /// events aren't on the Branch, so only the read can say whether a Reference made before the type was disabled is
    /// still live, and a cold rebuild then finds the Reference a warm activation keeps. A slot whose Reference expired
    /// can clear. A type the history never enabled is left out. Promotion is never one of them: the paged Promotion
    /// lookup finds the newest Promotion the projection may use, whatever the Branch's current permissions.
    let internal projectionReconstructionReferenceTypes (branchEvents: BranchEvent seq) (branchDto: BranchDto) =
        let referenceTypes = List<ReferenceType>()

        let shouldRead enabled (slot: ReferenceDto) referenceType =
            enabled
            || slot.ReferenceId <> ReferenceId.Empty
            || wasEnabledInHistory branchEvents referenceType

        if shouldRead branchDto.CommitEnabled branchDto.LatestCommit ReferenceType.Commit then
            referenceTypes.Add(ReferenceType.Commit)

        if shouldRead branchDto.CheckpointEnabled branchDto.LatestCheckpoint ReferenceType.Checkpoint then
            referenceTypes.Add(ReferenceType.Checkpoint)

        if shouldRead branchDto.SaveEnabled branchDto.LatestSave ReferenceType.Save then
            referenceTypes.Add(ReferenceType.Save)

        if branchDto.TagEnabled then
            referenceTypes.Add(ReferenceType.Tag)

        if branchDto.ExternalEnabled then
            referenceTypes.Add(ReferenceType.External)

        if branchDto.AutoRebaseEnabled then
            referenceTypes.Add(ReferenceType.Rebase)

        referenceTypes.ToArray()

    /// Compares a Branch Create command with the immutable facts in its durable Created event.
    let internal createCommandMatchesCreationEvent branchEventType command =
        match branchEventType, command with
        | Created(createdBranchId,
                  createdBranchName,
                  createdParentBranchId,
                  createdBasedOn,
                  createdOwnerId,
                  createdOrganizationId,
                  createdRepositoryId,
                  createdPermissions,
                  createdVisibility,
                  createdOwnership,
                  createdCreatorUserId),
          BranchCommand.Create(branchId,
                               branchName,
                               parentBranchId,
                               basedOn,
                               _,
                               ownerId,
                               organizationId,
                               repositoryId,
                               initialPermissions,
                               visibility,
                               ownership,
                               creatorUserId) ->
            let durablePermissions = HashSet<ReferenceType>(createdPermissions)

            createdBranchId = branchId
            && createdBranchName = branchName
            && createdParentBranchId = parentBranchId
            && createdBasedOn = basedOn
            && createdOwnerId = ownerId
            && createdOrganizationId = organizationId
            && createdRepositoryId = repositoryId
            && durablePermissions.SetEquals(initialPermissions)
            && createdVisibility = visibility
            && createdOwnership = ownership
            && createdCreatorUserId = creatorUserId
        | _ -> false

    /// Reports whether a Branch event owns durable Branch state and publication. Reference-creating transitions only
    /// update this activation's latest slots: the Reference actor writes and publishes the one durable event, and Watch
    /// replay, Connect and Doctor read References for their order.
    let internal shouldPersistAndPublishBranchEvent branchEventType =
        match branchEventType with
        | Assigned _
        | Promoted _
        | Committed _
        | Checkpointed _
        | Saved _
        | Tagged _
        | ExternalCreated _
        | Rebased _ -> false
        | _ -> true

    /// Appends one Branch event and reloads durable state when the write outcome is not acknowledged.
    let internal persistBranchEventWithDurableRecovery (state: IPersistentState<List<BranchEvent>>) branchEvent =
        task {
            state.State.Add branchEvent

            try
                do! state.WriteStateAsync()
                return Persisted
            with writeError ->
                try
                    do! state.ReadStateAsync()
                    return FailedRecovered writeError
                with reloadError ->
                    return FailedUnrecoverable(writeError, reloadError)
        }

    /// Requires deactivation when durable reload cannot replace an activation-only Branch mutation.
    let internal branchPersistenceRequiresDeactivation outcome =
        match outcome with
        | FailedUnrecoverable _ -> true
        | Persisted
        | FailedRecovered _ -> false

    /// Finds the Branch Reveal in a Branch's stored events (#1521). A Branch is revealed once, so there is at most one.
    let internal tryFindSavedReveal (branchEvents: BranchEvent seq) =
        branchEvents
        |> Seq.tryPick (fun branchEvent ->
            match branchEvent.Event with
            | BranchEventType.Revealed(operationId, revealAllReferences, _) -> Some(branchEvent, operationId, revealAllReferences)
            | _ -> None)

    /// Derives the ReferenceId of the Public copy a Branch Reveal creates (#1521) with BLAKE3, so the request, its retries
    /// and the subscriber all create the same Reference.
    let internal revealCopyReferenceId (repositoryId: RepositoryId) (branchId: BranchId) (sourceReferenceId: ReferenceId) (operationId: string) =
        let seed = $"grace.branch-reveal-copy.v1|{repositoryId:N}|{branchId:N}|{sourceReferenceId:N}|{operationId}"
        let mutable hash = Hasher.Hash(Encoding.UTF8.GetBytes seed)
        let guidBytes = hash.AsSpan().Slice(0, 16).ToArray()
        guidBytes[7] <- (guidBytes[7] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        ReferenceId(guidBytes)

    /// Returns the Reference a Rebase, or a Promotion, is based on.
    let private tryGetBasedOnReferenceId (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.tryPick (fun link ->
            match link with
            | ReferenceLinkType.BasedOn referenceId -> Some referenceId
            | _ -> None)

    /// Makes sure the Public copy that a saved Branch Reveal promised exists, and that its Created event was sent (#1521).
    /// The request and the subscriber both call it, in any order and any number of times.
    ///
    /// - It copies only the ReferenceType and content of the Reference the Reveal names. The copy has no message and no
    ///   PromotionSet link, and it keeps a BasedOn link only to a Public Reference.
    /// - It has the Reveal's own time, principal and CorrelationId. However late it's created, it sorts before work saved
    ///   after the Reveal.
    /// - A copy that exists isn't changed. Its Created event is sent again, because an earlier attempt may have saved it
    ///   without Service Bus accepting that event.
    ///
    /// Returns None when there is no copy and the source Reference has since been deleted or has expired, so no retry can
    /// create one.
    let ensureRevealCopy repositoryId branchId operationId sourceReferenceId (reveal: BranchEvent) =
        task {
            let correlationId = reveal.Metadata.CorrelationId

            try
                let copyId = revealCopyReferenceId repositoryId branchId sourceReferenceId operationId
                let copyActor = Reference.CreateActorProxy copyId repositoryId correlationId
                let! copyExists = copyActor.Exists correlationId

                if copyExists then
                    let! republished = copyActor.RepublishCreated correlationId

                    return republished |> Result.map (fun returnValue -> Some returnValue.ReturnValue)
                else
                    let sourceActor = Reference.CreateActorProxy sourceReferenceId repositoryId correlationId
                    let! source = sourceActor.Get correlationId

                    if source.ReferenceId = ReferenceId.Empty || source.DeletedAt.IsSome then
                        return Ok None
                    else
                        let! links =
                            task {
                                match tryGetBasedOnReferenceId source with
                                | None -> return []
                                | Some basedOnReferenceId ->
                                    let basedOnActor = Reference.CreateActorProxy basedOnReferenceId repositoryId correlationId
                                    let! basedOn = basedOnActor.Get correlationId

                                    if
                                        basedOn.ReferenceId <> ReferenceId.Empty
                                        && basedOn.DeletedAt.IsNone
                                        && basedOn.Visibility = ResourceVisibility.Public
                                    then
                                        return [ ReferenceLinkType.BasedOn basedOnReferenceId ]
                                    else
                                        return []
                            }

                        let metadata = { EventMetadata.New correlationId reveal.Metadata.Principal with Timestamp = reveal.Metadata.Timestamp }
                        metadata.Properties[nameof RepositoryId] <- $"{repositoryId}"
                        metadata.Properties[nameof ReferenceId] <- $"{copyId}"
                        metadata.Properties["InheritedVisibility"] <- $"{ResourceVisibility.Public}"
                        metadata.Properties["InheritedOwnership"] <- $"{source.Ownership}"

                        source.CreatorUserId
                        |> Option.iter (fun creatorUserId -> metadata.Properties["InheritedCreatorUserId"] <- $"{creatorUserId}")

                        metadata.Properties[Reference.ReferenceCreatedRequiresBrokerAcceptanceProperty] <- string true

                        let! created =
                            copyActor.Handle
                                (ReferenceCommand.Create(
                                    copyId,
                                    source.OwnerId,
                                    source.OrganizationId,
                                    repositoryId,
                                    branchId,
                                    source.DirectoryId,
                                    source.Sha256Hash,
                                    source.Blake3Hash,
                                    source.ReferenceType,
                                    ReferenceText String.Empty,
                                    links,
                                    None
                                ))
                                metadata

                        return created |> Result.map (fun returnValue -> Some returnValue.ReturnValue)
            with ex ->
                return Error(GraceError.CreateWithException ex "The Branch Reveal's Public Reference couldn't be created." correlationId)
        }

    /// Builds the retryable error for a Branch Reveal that stopped before Grace could answer success (#1521).
    /// `whatHappened` says what the caller knows so far, and the rest says what to do next. The text says the Branch may be
    /// Public, because a failed write or a lost reply can hide a saved Reveal. What a retry of a saved Reveal keeps depends
    /// on its mode: the Reference it copies, or the time that decides which existing References it reveals. It has no quotes
    /// or apostrophes: a client shows a 400's JSON body as is, and JSON escapes them.
    let revealRetryError (whatHappened: string) revealAllReferences (repositoryId: RepositoryId) (branchId: BranchId) (operationId: string) correlationId =
        let whatRetryKeeps =
            if revealAllReferences then
                "the retry still covers only the existing References created before the original Reveal and leaves out newer work."
            else
                "the retry keeps the original Reference and leaves out newer work."

        (GraceError.Create
            $"{whatHappened} The Branch may already be Public. While the Repository is Public, a BranchAdmin should retry the same Reveal in the same mode, with the same choice for existing References. If the Branch is already Public, {whatRetryKeeps}"
            correlationId)
            .enhance(nameof RepositoryId, repositoryId)
            .enhance(nameof BranchId, branchId)
            .enhance("OperationId", operationId)
            .enhance("IsRetryable", "true")

    /// Extracts the durable Reference projection carried by one Branch Reference transition.
    let internal tryGetReferenceFromBranchEvent branchEventType =
        match branchEventType with
        | Assigned(referenceDto, _, _, _, _)
        | Promoted(referenceDto, _, _, _, _)
        | Committed(referenceDto, _, _, _, _)
        | Checkpointed(referenceDto, _, _, _, _)
        | Saved(referenceDto, _, _, _, _)
        | Tagged(referenceDto, _, _, _, _)
        | ExternalCreated(referenceDto, _, _, _, _) -> Some referenceDto
        | _ -> None

    /// Reconciles one successfully republished durable Reference into missing or older Branch projection slots. The slot of
    /// its own type takes the Reference updated last. LatestReference takes the Reference created last, as a rebuild does,
    /// so revealing an old Reference doesn't make it the latest (#1521).
    let internal reconcileReferenceProjection (branchDto: BranchDto) (referenceDto: ReferenceDto) =
        let shouldAdvance (currentReference: ReferenceDto) =
            if currentReference.ReferenceId = ReferenceId.Empty then
                true
            else
                match currentReference.UpdatedAt, referenceDto.UpdatedAt with
                | None, Some _ -> true
                | Some currentTimestamp, Some referenceTimestamp -> referenceTimestamp > currentTimestamp
                | _ -> false

        let advanceLatestReference =
            if branchDto.LatestReference.ReferenceId = referenceDto.ReferenceId then
                // The same Reference: only its stored state can be newer than the Branch's copy.
                shouldAdvance branchDto.LatestReference
            else
                branchDto.LatestReference.ReferenceId = ReferenceId.Empty
                || isNewerReference referenceDto branchDto.LatestReference

        let mutable recovered = branchDto
        let mutable typedProjectionChanged = false

        let updateTypedProjection currentReference update =
            if shouldAdvance currentReference then
                recovered <- update recovered referenceDto
                typedProjectionChanged <- true

        match referenceDto.ReferenceType with
        | ReferenceType.Promotion ->
            updateTypedProjection recovered.LatestPromotion (fun branch reference -> { branch with LatestPromotion = reference; BasedOn = reference })
        | ReferenceType.Commit -> updateTypedProjection recovered.LatestCommit (fun branch reference -> { branch with LatestCommit = reference })
        | ReferenceType.Checkpoint -> updateTypedProjection recovered.LatestCheckpoint (fun branch reference -> { branch with LatestCheckpoint = reference })
        | ReferenceType.Save -> updateTypedProjection recovered.LatestSave (fun branch reference -> { branch with LatestSave = reference })
        | ReferenceType.Tag
        | ReferenceType.External
        | ReferenceType.Rebase -> ()

        let projectionChanged = typedProjectionChanged || advanceLatestReference

        recovered <-
            { recovered with
                LatestReference = if advanceLatestReference then referenceDto else recovered.LatestReference
                ShouldRecomputeLatestReferences = recovered.ShouldRecomputeLatestReferences || projectionChanged
            }

        recovered, projectionChanged

    /// Returns the PromotionSet that owns a generated promotion Reference, if one is linked.
    let internal tryGetPromotionSetId (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.tryPick (fun link ->
            match link with
            | ReferenceLinkType.IncludedInPromotionSet promotionSetId -> Some promotionSetId
            | _ -> None)

    /// Reports whether a PromotionSet Reference carries the matching terminal link required for public projection.
    let internal isPromotionSetTerminalReference promotionSetId (referenceDto: ReferenceDto) =
        referenceDto.Links
        |> Seq.exists (fun link ->
            match link with
            | ReferenceLinkType.PromotionSetTerminal terminalPromotionSetId -> terminalPromotionSetId = promotionSetId
            | _ -> false)

    /// Allows ordinary promotions or the current terminal output from a durably successful PromotionSet into Branch projections.
    let internal canProjectPromotionReference promotionSetStatus expectedTerminalReferenceId (referenceDto: ReferenceDto) =
        match tryGetPromotionSetId referenceDto with
        | None -> true
        | Some promotionSetId ->
            isPromotionSetTerminalReference promotionSetId referenceDto
            && promotionSetStatus = Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded
            && expectedTerminalReferenceId = Some referenceDto.ReferenceId

    /// Reads one PromotionSet's status and the terminal ReferenceId its newest Applied event names.
    let readPromotionSetOutcome repositoryId correlationId (promotionSetId: PromotionSetId) =
        task {
            let promotionSetActorProxy = Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy promotionSetId repositoryId correlationId

            match! promotionSetActorProxy.GetOutcome correlationId with
            | Some outcome -> return outcome.CommittedStatus, outcome.AppliedReferenceId
            | None -> return invalidOp "The PromotionSet write outcome is unknown."
        }

    /// Returns the first of the newest-first Promotions that may advance the public Branch projection: a live ordinary
    /// Promotion, or the current terminal output of a durably successful PromotionSet. A PromotionSet step written before
    /// its set finished applying never qualifies.
    let tryFindProjectablePromotion
        (readPromotionSetOutcome: PromotionSetId -> Task<Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option>)
        (orderedPromotions: ReferenceDto array)
        =
        task {
            let mutable projectablePromotion: ReferenceDto option = None
            let mutable index = 0

            while index < orderedPromotions.Length && projectablePromotion.IsNone do
                let referenceDto = orderedPromotions[index]

                if referenceDto.DeletedAt.IsNone then
                    match tryGetPromotionSetId referenceDto with
                    | None -> projectablePromotion <- Some referenceDto
                    | Some promotionSetId when isPromotionSetTerminalReference promotionSetId referenceDto ->
                        let! promotionSetStatus, expectedTerminalReferenceId = readPromotionSetOutcome promotionSetId

                        if canProjectPromotionReference (Some promotionSetStatus) expectedTerminalReferenceId referenceDto then
                            projectablePromotion <- Some referenceDto
                    | Some _ -> ()

                index <- index + 1

            return projectablePromotion
        }

    /// Reports whether one Promotion passes the Branch projection rule in tryFindProjectablePromotion.
    let isProjectablePromotion readPromotionSetOutcome (referenceDto: ReferenceDto) =
        task {
            let! projectable = tryFindProjectablePromotion readPromotionSetOutcome [| referenceDto |]
            return projectable.IsSome
        }

    /// Reports whether a Promotion may advance the public Branch projection's branch/base authority. A PromotionSet's
    /// terminal Promotion must be able to publish branch authority; a direct Promotion is not restricted here.
    let internal publishesBranchAuthority (referenceDto: ReferenceDto) =
        match tryGetPromotionSetId referenceDto with
        | Some _ -> terminalPromotionCanPublishBranchAuthority referenceDto
        | None -> true

    /// Decision 34R2A: one replaceable record per receiving Branch. `Current` is the public Promotion the last
    /// publication reserved, and `Base` is the Promotion that was current when it did. A publication writes this record
    /// once, conditionally on its ETag, before its own write. The Branch shows `Current` only once that write is
    /// confirmed, and `Base` until then.
    [<GenerateSerializer>]
    type PromotionPublication = { Current: ReferenceId; Base: ReferenceId }

    /// The record's storage key. The Repository comes first, so the record shares its Branch's partition.
    let internal publicationKey (repositoryId: RepositoryId) (branchId: BranchId) = $"{repositoryId}|{branchId}"

    /// Reports whether the operation that reserved `reference` finished its own write: a direct Promotion exists, the
    /// PromotionSet's latest Applied event names its terminal, and a terminal from a private set has been revealed.
    /// `appliedTerminal` reads the terminal a set's latest Applied event names, or None when there is none or the set's
    /// last write has an unknown outcome. A later deletion doesn't undo the write, so a deleted Promotion still counts.
    let internal publicationFinished (branchDto: BranchDto) (appliedTerminal: PromotionSetId -> Task<ReferenceId option>) (reference: ReferenceDto) =
        task {
            if
                reference.ReferenceId = ReferenceId.Empty
                || reference.RepositoryId <> branchDto.RepositoryId
                || reference.BranchId <> branchDto.BranchId
                || reference.ReferenceType <> ReferenceType.Promotion
                || not (publishesBranchAuthority reference)
            then
                return false
            else
                match tryGetPromotionSetId reference with
                | None -> return true
                | Some setId when isPromotionSetTerminalReference setId reference ->
                    let! applied = appliedTerminal setId
                    return applied = Some reference.ReferenceId
                | Some _ -> return false
        }

    /// The refusal for a publication while another one's reservation still waits for its own write. Decision 34R2A
    /// doesn't let a later publication take that reservation over.
    [<Literal>]
    let PublicationPending = "Another publication to this Branch hasn't finished. Retry that publication, or try again later."

    /// The refusal for revealing a private PromotionSet's terminal that wasn't computed against the Branch's current
    /// Promotion. Publishing it would replace that Promotion with work that never saw it. The Reveal route then recomputes
    /// the same set against the current Promotion (Decision 25A).
    [<Literal>]
    let StaleTerminalReveal =
        "This PromotionSet's terminal wasn't computed against the receiving Branch's current Promotion, so it can't be revealed. The Reveal asks the PromotionSet to recompute against the current Promotion, and the Recompute property reports the answer. Once it's recomputed, apply it again, then reveal its new terminal."

    /// The refusal for revealing a private PromotionSet's terminal that the set's latest Applied event doesn't name: its
    /// Apply hasn't finished, or a stale Reveal's recompute replaced it (Decision 25A). Revealed, it would be Public
    /// without ever becoming the Branch's current Promotion.
    [<Literal>]
    let UnappliedTerminalReveal =
        "This PromotionSet hasn't applied this terminal, or a later recompute replaced it, so it can't be revealed. Apply the PromotionSet, then reveal the terminal its Apply returns."

    /// Reports whether a Commit, Checkpoint, Save, or Rebase slot names a Reference the latest-Reference query didn't return.
    /// Only then must recomputation read that Reference's durable state: the query may not see a Reference created
    /// moments ago yet, or the slot's Reference may have been deleted since.
    let internal shouldReadDurableTypedSlot (currentSlot: ReferenceDto) (queriedReference: ReferenceDto option) =
        currentSlot.ReferenceId <> ReferenceId.Empty
        && queriedReference
           |> Option.forall (fun referenceDto -> referenceDto.ReferenceId <> currentSlot.ReferenceId)

    /// Chooses a Commit, Checkpoint, Save, or Rebase slot during recomputation. The durable Reference the slot already names wins
    /// when it still exists, isn't deleted, belongs to this Branch's repository and Branch with the slot's type, and is
    /// newer than the query's pick, so a query that hasn't caught up never moves the slot back to an older Reference.
    /// On a CreatedAt tie between different References, the query's pick stays.
    let internal selectTypedSlotReference
        (branchDto: BranchDto)
        (referenceType: ReferenceType)
        (queriedReference: ReferenceDto option)
        (durableSlotReference: ReferenceDto)
        =
        let usableDurableReference =
            if
                durableSlotReference.ReferenceId <> ReferenceId.Empty
                && durableSlotReference.DeletedAt.IsNone
                && durableSlotReference.RepositoryId = branchDto.RepositoryId
                && durableSlotReference.BranchId = branchDto.BranchId
                && durableSlotReference.ReferenceType = referenceType
            then
                Some durableSlotReference
            else
                None

        match queriedReference, usableDurableReference with
        | Some queried, Some durable when durable.CreatedAt > queried.CreatedAt -> Some durable
        | None, Some durable -> Some durable
        | queried, _ -> queried

    /// Chooses the Reference one queried type contributes to recomputation. The query reads through a different Cosmos
    /// client than grain storage, so it can miss a Reference persisted moments ago. For the Commit, Checkpoint, and Save
    /// slots, and for `currentRebaseId`, this activation's latest known Rebase, when the query disagrees with
    /// the slot, the slot's durable Reference is read and kept if it's newer.
    let internal selectLatestOfType
        (branchDto: BranchDto)
        (currentRebaseId: ReferenceId)
        (referenceType: ReferenceType)
        (queriedReference: ReferenceDto option)
        (readReference: ReferenceId -> Task<ReferenceDto>)
        =
        task {
            let typedSlot =
                match referenceType with
                | ReferenceType.Commit -> Some branchDto.LatestCommit
                | ReferenceType.Checkpoint -> Some branchDto.LatestCheckpoint
                | ReferenceType.Save -> Some branchDto.LatestSave
                | ReferenceType.Rebase -> Some { ReferenceDto.Default with ReferenceId = currentRebaseId }
                | _ -> None

            match typedSlot with
            | Some currentSlot when shouldReadDurableTypedSlot currentSlot queriedReference ->
                let! durableSlotReference = readReference currentSlot.ReferenceId
                return selectTypedSlotReference branchDto referenceType queriedReference durableSlotReference
            | _ -> return queriedReference
        }

    /// Returns this activation's latest known Rebase after a Rebase command writes its Reference. Only a new Rebase
    /// Reference becomes it; an exact retry of an existing one leaves it to `reconcileRebaseRetry`, so a retry of an older
    /// Rebase can't replace a newer one.
    let internal currentRebaseAfterRebaseWrite (currentRebase: ReferenceDto) (writtenRebase: ReferenceDto) referenceDisposition =
        if referenceDisposition = Some NewReference then
            writtenRebase
        else
            currentRebase

    /// Reports whether an exact Rebase retry is this activation's latest known Rebase: the activation knows none, already
    /// knows this one, or knows an older one. It compares the two records the activation already holds and reads nothing.
    let internal isRetriedRebaseCurrent (currentRebase: ReferenceDto) (retriedRebase: ReferenceDto) =
        currentRebase.ReferenceId = ReferenceId.Empty
        || currentRebase.ReferenceId = retriedRebase.ReferenceId
        || retriedRebase.CreatedAt > currentRebase.CreatedAt

    /// Selects BasedOn from the newest projectable Promotion or Rebase transition while leaving typed slots independent.
    let internal selectBasedOnProjection
        (durableBase: ReferenceDto)
        (latestRebase: (ReferenceDto * ReferenceDto) option)
        (latestProjectablePromotion: ReferenceDto option)
        =
        match latestRebase, latestProjectablePromotion with
        | Some(rebaseTransition, rebaseTarget), Some promotion when rebaseTransition.CreatedAt > promotion.CreatedAt -> rebaseTarget
        | _, Some promotion -> promotion
        | Some(_, rebaseTarget), None -> rebaseTarget
        | None, None -> durableBase

    /// Reconciles an exact retry of a durable Rebase (Decision 33A on #1189). A retry older than this activation's latest
    /// known Rebase changes nothing. Otherwise it becomes that Rebase and competes for BasedOn with the Branch's latest
    /// Promotion by transition time, as recomputation does, so a later Promotion keeps the base. A newer Save, Commit or
    /// Checkpoint doesn't decide the base; it only keeps LatestReference from moving back to the Rebase. Returns the
    /// reconciled projection and the activation's latest known Rebase.
    let internal reconcileRebaseRetry (branchDto: BranchDto) (currentRebase: ReferenceDto) (retriedRebase: ReferenceDto) (rebaseTarget: ReferenceDto) =
        if isRetriedRebaseCurrent currentRebase retriedRebase then
            let recovered, _ = reconcileReferenceProjection branchDto retriedRebase

            let latestPromotion =
                if branchDto.LatestPromotion.ReferenceId = ReferenceId.Empty then
                    None
                else
                    Some branchDto.LatestPromotion

            { recovered with BasedOn = selectBasedOnProjection branchDto.BasedOn (Some(retriedRebase, rebaseTarget)) latestPromotion }, retriedRebase
        else
            branchDto, currentRebase

    /// Reads the latest Reference this activation already returned when the rebuild didn't pick it and it's newer than what
    /// the rebuild picked, as when the query hasn't caught up and no slot names it (#1521). Returns its stored state when it
    /// can still be the latest: it's live, on this Branch, and of a type the rebuild reads, or a Promotion that passes the
    /// Branch projection rule. Reads nothing when it can't win, so a rebuild whose query is current costs no extra read. A
    /// Promotion the LatestPromotion slot names was already judged by the Promotion lookup.
    let internal tryKeepKnownLatestReference
        (branchDto: BranchDto)
        (referenceTypes: ReferenceType array)
        (picked: ReferenceDto option)
        (readPromotionSetOutcome: PromotionSetId -> Task<Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option>)
        (readReference: ReferenceId -> Task<ReferenceDto>)
        =
        task {
            let known = branchDto.LatestReference

            let isTypeEligible =
                if known.ReferenceType = ReferenceType.Promotion then
                    known.ReferenceId <> branchDto.LatestPromotion.ReferenceId
                else
                    referenceTypes |> Array.contains known.ReferenceType

            // A new Branch's latest Reference is its base, which belongs to the parent Branch and stays the fallback.
            let couldBeLatest =
                known.ReferenceId <> ReferenceId.Empty
                && known.RepositoryId = branchDto.RepositoryId
                && known.BranchId = branchDto.BranchId
                && isTypeEligible
                && picked |> Option.forall (isNewerReference known)

            if couldBeLatest then
                let! stored = readReference known.ReferenceId

                match selectTypedSlotReference branchDto known.ReferenceType None stored with
                | Some live when live.ReferenceId <> known.ReferenceId -> return None
                | Some live when live.ReferenceType = ReferenceType.Promotion ->
                    if publishesBranchAuthority live then
                        return! tryFindProjectablePromotion readPromotionSetOutcome [| live |]
                    else
                        return None
                | usable -> return usable
            else
                return None
        }

    /// Rebuilds a Branch's latest-Reference projection from the latest-Reference query result, the newest projectable
    /// Promotion, and durable Reference reads. `branchDto` is the current projection, `durableBranchDto` the one folded
    /// from durable Branch events, `currentRebaseId` this activation's latest known Rebase (Empty when it knows none),
    /// `readPromotionSetOutcome` reads one PromotionSet's status and terminal ReferenceId, and `readReference` reads one
    /// Reference's durable state, at most once per ReferenceId. Returns the projection and the Rebase it selected, if it read
    /// Rebases and selected one.
    let internal projectLatestReferences
        (branchDto: BranchDto)
        (durableBranchDto: BranchDto)
        (currentRebaseId: ReferenceId)
        (referenceTypes: ReferenceType array)
        (queriedReferences: IReadOnlyDictionary<ReferenceType, ReferenceDto>)
        (latestProjectablePromotion: ReferenceDto option)
        (readPromotionSetOutcome: PromotionSetId -> Task<Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option>)
        (readReference: ReferenceId -> Task<ReferenceDto>)
        =
        task {
            let referencesRead = Dictionary<ReferenceId, Task<ReferenceDto>>()

            /// Reads a Reference once, so a slot and the known latest Reference that name the same one share the read.
            let readReference referenceId =
                match referencesRead.TryGetValue referenceId with
                | true, read -> read
                | false, _ ->
                    let read = readReference referenceId
                    referencesRead[referenceId] <- read
                    read

            let mutable newBranchDto = { branchDto with BasedOn = durableBranchDto.BasedOn; LatestPromotion = ReferenceDto.Default }
            let mutable latestRebaseProjection: (ReferenceDto * ReferenceDto) option = None
            let mutable selectedRebase: ReferenceDto option = None
            let selectedReferences = List<ReferenceDto>()
            let mutable typeIndex = 0

            while typeIndex < referenceTypes.Length do
                let referenceType = referenceTypes[typeIndex]

                let queriedReference =
                    match queriedReferences.TryGetValue referenceType with
                    | true, referenceDto -> Some referenceDto
                    | false, _ -> None

                let! selected = selectLatestOfType branchDto currentRebaseId referenceType queriedReference readReference

                match selected with
                | Some referenceDto ->
                    selectedReferences.Add(referenceDto)

                    match referenceType with
                    | ReferenceType.Save -> newBranchDto <- { newBranchDto with LatestSave = referenceDto }
                    | ReferenceType.Checkpoint -> newBranchDto <- { newBranchDto with LatestCheckpoint = referenceDto }
                    | ReferenceType.Commit -> newBranchDto <- { newBranchDto with LatestCommit = referenceDto }
                    | ReferenceType.Rebase ->
                        selectedRebase <- Some referenceDto

                        match tryGetBasedOnReferenceId referenceDto with
                        | Some referenceId ->
                            let! basedOnReferenceDto = readReference referenceId
                            latestRebaseProjection <- Some(referenceDto, basedOnReferenceDto)
                        | None -> ()
                    | ReferenceType.Promotion
                    | ReferenceType.External
                    | ReferenceType.Tag -> ()
                | None ->
                    // Nothing selected means the query has no Reference of this type and the slot's own Reference is
                    // gone (expired, deleted, or unusable), so a recomputed typed slot clears instead of naming it.
                    match referenceType with
                    | ReferenceType.Save -> newBranchDto <- { newBranchDto with LatestSave = ReferenceDto.Default }
                    | ReferenceType.Checkpoint -> newBranchDto <- { newBranchDto with LatestCheckpoint = ReferenceDto.Default }
                    | ReferenceType.Commit -> newBranchDto <- { newBranchDto with LatestCommit = ReferenceDto.Default }
                    | ReferenceType.Rebase
                    | ReferenceType.Promotion
                    | ReferenceType.External
                    | ReferenceType.Tag -> ()

                typeIndex <- typeIndex + 1

            // The latest Reference of any type is the one created last, as the latest-Reference query orders them. Revealing
            // an old Reference updates it and doesn't make it the latest (#1521).
            let picked =
                selectedReferences
                    .Where(fun referenceDto -> referenceDto.ReferenceType <> ReferenceType.Promotion)
                    .Concat(
                        match latestProjectablePromotion with
                        | Some referenceDto -> [| referenceDto |]
                        | None -> Array.Empty<ReferenceDto>()
                    )
                    .OrderByDescending(fun referenceDto -> referenceDto.CreatedAt)
                    .ThenByDescending(fun referenceDto -> referenceDto.ReferenceId)
                |> Seq.tryHead

            let! kept = tryKeepKnownLatestReference branchDto referenceTypes picked readPromotionSetOutcome readReference

            let latestReference = kept |> Option.orElse picked |> Option.defaultValue durableBranchDto.BasedOn

            newBranchDto <- { newBranchDto with LatestReference = latestReference }

            match latestProjectablePromotion with
            | Some referenceDto -> newBranchDto <- { newBranchDto with LatestPromotion = referenceDto }
            | None -> ()

            return
                { newBranchDto with
                    BasedOn = selectBasedOnProjection durableBranchDto.BasedOn latestRebaseProjection latestProjectablePromotion
                    ShouldRecomputeLatestReferences = false
                },
                selectedRebase
        }

    /// The most References a Branch rebuild reads in its first query, across every type it needs.
    [<Literal>]
    let private NewestReferencesRead = 20

    /// Reads the newest live Reference of each type a Branch rebuild needs. `historyOnlyTypes` are the ones among
    /// `referenceTypes` that only the Branch's history admits; see historyOnlyReconstructionReferenceTypes.
    ///
    /// The first query reads the Branch's newest References of all the types together, and only the types those don't
    /// settle are read again, one query each. A Tag or External has no slot of its own and matters only as the latest
    /// Reference, so once any type is settled an unsettled one is older than that and isn't read. The result then leaves
    /// it out.
    let internal readLatestReferencesByType
        (referenceTypes: ReferenceType array)
        (historyOnlyTypes: ReferenceType array)
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        =
        task {
            let isHistoryOnly referenceType = historyOnlyTypes |> Array.contains referenceType

            // The types only the history admits share one query, so this is how many a read by type opens. A rebuild that
            // needs only one gains nothing from reading the newest References first.
            let queriesByType = referenceTypes.Length - historyOnlyTypes.Length + min 1 historyOnlyTypes.Length

            let! newest, unsettled =
                if queriesByType > 1 then
                    getLatestReferenceOfEachTypeInOneQuery (Some NewestReferencesRead) referenceTypes repositoryId branchId
                else
                    Task.FromResult((Dictionary<ReferenceType, ReferenceDto>() :> IReadOnlyDictionary<ReferenceType, ReferenceDto>), referenceTypes)

            let remaining =
                unsettled
                |> Array.filter (fun referenceType ->
                    newest.Count = 0
                    || (referenceType <> ReferenceType.Tag && referenceType <> ReferenceType.External))

            let! provenReferences = getLatestReferenceByReferenceTypes (remaining |> Array.filter (isHistoryOnly >> not)) repositoryId branchId
            let! historyOnlyReferences, _ = getLatestReferenceOfEachTypeInOneQuery None (remaining |> Array.filter isHistoryOnly) repositoryId branchId

            return
                Seq.concat
                    [
                        newest :> seq<KeyValuePair<ReferenceType, ReferenceDto>>
                        provenReferences
                        historyOnlyReferences
                    ]
                |> Dictionary<ReferenceType, ReferenceDto>
                :> IReadOnlyDictionary<ReferenceType, ReferenceDto>
        }

    /// Builds the public Branch command result without mutating the aggregate a second time for exact Commit retries.
    let internal createBranchCommandReturnValue (branchDto: BranchDto) (branchEvent: BranchEvent) =
        let returnValue = GraceReturnValue.Create "Branch command succeeded." branchEvent.Metadata.CorrelationId

        returnValue
            .enhance(nameof RepositoryId, branchDto.RepositoryId)
            .enhance(nameof BranchId, branchDto.BranchId)
            .enhance(nameof BranchName, branchDto.BranchName)
            .enhance(nameof ParentBranchId, branchDto.ParentBranchId)
        |> ignore

        // A command that creates a Reference reports that Reference, not a Branch event type.
        match branchEvent.Event with
        | BranchEventType.Committed(reference, _, _, _, _)
        | BranchEventType.Checkpointed(reference, _, _, _, _)
        | BranchEventType.Saved(reference, _, _, _, _) ->
            returnValue.Properties.Add("ReferenceEventCursor", Grace.Shared.ReferenceCursor.encode reference.CreatedAt)
        | BranchEventType.Assigned _
        | BranchEventType.Promoted _
        | BranchEventType.Tagged _
        | BranchEventType.ExternalCreated _
        | BranchEventType.Rebased _ -> ()
        | _ -> returnValue.Properties.Add(nameof BranchEventType, getDiscriminatedUnionFullName branchEvent.Event)

        if branchEvent.Metadata.Properties.ContainsKey(nameof ReferenceId) then
            returnValue.Properties.Add(nameof ReferenceId, Guid.Parse(branchEvent.Metadata.Properties[nameof ReferenceId]))

        returnValue

    /// A rebuild may wait on a PromotionSet that reads or marks this Branch. Structural requests only forward
    /// to the Repository coordinator. Its versioned steps still require exclusive Branch turns.
    [<Orleans.Concurrency.MayInterleave("MayInterleaveWhileBusy")>]
    type BranchActor([<PersistentState(StateName.Branch, Constants.GraceActorStorage)>] state: IPersistentState<List<BranchEvent>>) =
        inherit Grain()

        static let actorName = ActorName.Branch

        let log = loggerFactory.CreateLogger("Branch.Actor")

        let mutable branchDto: BranchDto = BranchDto.Default

        let mutable uncertainWrite = false
        let forwarding = Dictionary<Guid, CancellationTokenSource>()
        let forwardingKey = "BranchForwardingId"

        /// Retirement holds queued steps until running requests return. Release unrelated forwarders so the
        /// coordinator can reach the next activation. The RPC itself keeps its original condition and runs to completion.
        let releaseForwarders () =
            let current = RequestContext.Get forwardingKey

            for KeyValue(id, waiter) in forwarding |> Seq.toArray do
                if not (Object.Equals(current, id)) then
                    waiter.Cancel()

        /// Tag this call chain so a step retiring its own activation can still return its actual result.
        let forward correlation (send: unit -> Task<Result<'T, GraceError>>) =
            task {
                let id = Guid.NewGuid()
                use waiter = new CancellationTokenSource()
                let previous = RequestContext.Get forwardingKey
                forwarding.Add(id, waiter)

                try
                    RequestContext.Set(forwardingKey, id)

                    try
                        return! (send ()).WaitAsync(waiter.Token)
                    with :? OperationCanceledException when waiter.IsCancellationRequested ->
                        return Error(BranchRelationships.retry correlation)
                finally
                    forwarding.Remove id |> ignore

                    if isNull previous then
                        RequestContext.Remove forwardingKey |> ignore
                    else
                        RequestContext.Set(forwardingKey, previous)
            }

        /// Set by MarkForRecompute, which may run while another request is suspended. Refresh consumes it, so a mark
        /// never changes the DTO, command or correlation of a request in flight, and survives any rebuild that started
        /// before it.
        let mutable recomputeRequested = false

        /// This activation's latest known Rebase: the newest one it wrote, reconciled from an exact retry, or selected while
        /// recomputing. Rebased isn't a durable Branch event, so recomputation keeps it over an older Rebase the
        /// latest-Reference query returns before it catches up, and an exact retry of an older Rebase can't replace it
        /// (#1189). A new activation starts with none and learns it from its first recomputation.
        let mutable currentRebase = ReferenceDto.Default

        /// The activation's services, for the publication record's storage.
        let mutable services: IServiceProvider = null

        /// Decision 34R2A: this Branch's publication record, read once per activation. None until the first read, then
        /// the record (None when it doesn't exist) and its ETag.
        let mutable publication: (PromotionPublication option * string) option = None

        /// Set once this activation has confirmed that Current's own write finished, so later rebuilds don't check again.
        let mutable publicationConfirmed = false

        /// Reads one Reference's stored state.
        let readReference referenceId correlationId = (Reference.CreateActorProxy referenceId branchDto.RepositoryId correlationId).Get correlationId

        /// Reads the terminal a PromotionSet's latest Applied event names. None when it has none, or when the set's last
        /// write has an unknown outcome. The call interleaves with a running Apply, so it never waits for the set.
        let appliedTerminal correlationId (setId: PromotionSetId) =
            task {
                match! (PromotionSet.CreateActorProxy setId branchDto.RepositoryId correlationId).GetOutcome correlationId with
                | Some outcome -> return outcome.AppliedReferenceId
                | None -> return None
            }

        /// Reads the publication record on first use in this activation.
        let readPublication () =
            task {
                match publication with
                | Some(record, _) -> return record
                | None ->
                    let! stored =
                        LibraryRecords.read<PromotionPublication>
                            services
                            GraceActorStorage
                            StateName.BranchPublication
                            (publicationKey branchDto.RepositoryId branchDto.BranchId)

                    // An interleaved read can finish after this activation wrote the record, so the written value wins.
                    match publication, stored with
                    | Some(record, _), _ -> return record
                    | None, Some(record, etag) ->
                        publication <- Some(Some record, etag)
                        return Some record
                    | None, None ->
                        publication <- Some(None, null)
                        return None
            }

        /// Returns the Branch's current public Promotion from the record, and the reservation still waiting for its own
        /// write. The current Promotion is Current once its write is confirmed, and Base until then. A deleted Promotion
        /// isn't current, so a deleted Current leaves Base, and a deleted Base leaves none.
        let resolvePublication correlationId =
            task {
                match! readPublication () with
                | None -> return None, None
                | Some record when record.Current = ReferenceId.Empty -> return None, None
                | Some record ->
                    let! current = readReference record.Current correlationId

                    let! finished =
                        if publicationConfirmed then
                            Task.FromResult true
                        else
                            publicationFinished branchDto (appliedTerminal correlationId) current

                    let live (reference: ReferenceDto) =
                        if reference.ReferenceId <> ReferenceId.Empty && isNotDeletedReference reference then
                            Some reference
                        else
                            None

                    // Confirm only the record this check read; an interleaved write may have replaced it meanwhile.
                    match publication with
                    | Some(Some saved, _) when finished && saved = record -> publicationConfirmed <- true
                    | _ -> ()

                    if finished && (live current).IsSome then
                        return Some current, None
                    else
                        let! based =
                            if record.Base = ReferenceId.Empty || record.Base = record.Current then
                                Task.FromResult ReferenceDto.Default
                            else
                                readReference record.Base correlationId

                        return live based, (if finished then None else Some current)
            }

        /// Writes the publication record conditionally on the ETag this activation read. A write whose outcome is unknown
        /// forgets the record, so the next use reads it again.
        let writePublication (value: PromotionPublication) =
            task {
                let etag =
                    match publication with
                    | Some(_, etag) -> etag
                    | None -> null

                try
                    let! written =
                        LibraryRecords.write
                            services
                            GraceActorStorage
                            StateName.BranchPublication
                            (publicationKey branchDto.RepositoryId branchDto.BranchId)
                            etag
                            value

                    publication <- Some(Some value, written)
                    publicationConfirmed <- false
                with ex ->
                    publication <- None
                    publicationConfirmed <- false
                    branchDto <- { branchDto with ShouldRecomputeLatestReferences = true }
                    Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
            }

        /// Reports whether an unfinished reservation of a PromotionSet terminal definitely failed: the set is no longer
        /// Running (it stored ApplyFailed, or was reset or blocked since), its committed outcome names no Applied event
        /// for the terminal, and no commit is pending. The set's Applied event is written only in the Branch turn that
        /// reserved the terminal, and that turn has ended, so the terminal can't become current under this reservation.
        /// A Running set's stopped Apply may resume (Decision 34R1A), so its reservation stays. An unknown outcome, or
        /// any other reservation, hasn't failed.
        let reservationFailed (reservation: ReferenceDto) correlationId =
            task {
                match tryGetPromotionSetId reservation with
                | Some setId when isPromotionSetTerminalReference setId reservation ->
                    match! (PromotionSet.CreateActorProxy setId branchDto.RepositoryId correlationId).GetOutcome correlationId with
                    | Some outcome ->
                        return
                            outcome.CommittedStatus <> Grace.Types.PromotionSet.PromotionSetStatus.Running
                            && not outcome.CommitPending
                            && outcome.AppliedReferenceId <> Some reservation.ReferenceId
                    | None -> return false
                | _ -> return false
            }

        /// Decision 34R2A: reserves `winner` with one conditional write before the operation's own write. The caller has
        /// already compared its base with the Branch's current Promotion. A repeat of the reserving operation writes
        /// nothing. `mayReplace` names an unfinished reservation the caller owns and may replace, as a PromotionSet replaces
        /// its own. A PromotionSet reservation that definitely failed is replaced the same way, in the same write. Any other
        /// unfinished reservation refuses the publication.
        let reservePublication (winner: ReferenceId) (mayReplace: ReferenceDto -> bool) correlationId =
            task {
                match! readPublication () with
                | Some record when record.Current = winner -> return Ok()
                | _ ->
                    let! current, pending = resolvePublication correlationId

                    let! replaceable =
                        match pending with
                        | Some reservation when not (mayReplace reservation) -> reservationFailed reservation correlationId
                        | _ -> Task.FromResult true

                    match pending with
                    | Some _ when not replaceable -> return Error PublicationPending
                    | _ ->
                        let currentId =
                            current
                            |> Option.map (fun reference -> reference.ReferenceId)
                            |> Option.defaultValue ReferenceId.Empty

                        do! writePublication { Current = winner; Base = currentId }
                        return Ok()
            }

        /// Returns the record to its Base after the reserving operation definitely failed, so the reservation doesn't
        /// refuse every later publication. Only that operation's own turn knows this.
        let releasePublication (winner: ReferenceId) =
            task {
                match! readPublication () with
                | Some record when record.Current = winner && not publicationConfirmed ->
                    do! writePublication { Current = record.Base; Base = record.Base }
                    publicationConfirmed <- true
                | _ -> ()
            }

        /// Reads the Branch's current public Promotion from the publication record.
        let getLatestProjectablePromotion (_branchDto: BranchDto) correlationId =
            task {
                let! current, _ = resolvePublication correlationId
                return current
            }

        /// Updates the branchDto with the latest reference of each type from the branch, and records the Rebase it selected
        /// as this activation's latest known Rebase.
        let updateLatestReferences (branchDto: BranchDto) correlationId =
            task {
                let durableBranchDto =
                    state.State
                    |> Seq.fold (fun current branchEvent -> current |> BranchDto.UpdateDto branchEvent) BranchDto.Default

                let referenceTypes = projectionReconstructionReferenceTypes state.State branchDto
                let historyOnlyTypes = historyOnlyReconstructionReferenceTypes state.State branchDto

                // Neither read depends on the other, so they run together. If either fails, the rebuild fails.
                let referencesRead = readLatestReferencesByType referenceTypes historyOnlyTypes branchDto.RepositoryId branchDto.BranchId
                let promotionRead = getLatestProjectablePromotion branchDto correlationId
                do! Task.WhenAll(referencesRead :> Task, promotionRead :> Task)
                let! queriedReferences = referencesRead
                let! latestProjectablePromotion = promotionRead

                let! projected, selectedRebase =
                    projectLatestReferences
                        branchDto
                        durableBranchDto
                        currentRebase.ReferenceId
                        referenceTypes
                        queriedReferences
                        latestProjectablePromotion
                        (readPromotionSetOutcome branchDto.RepositoryId correlationId)
                        (fun referenceId ->
                            let referenceActorProxy = Reference.CreateActorProxy referenceId branchDto.RepositoryId correlationId
                            referenceActorProxy.Get correlationId)

                selectedRebase |> Option.iter (fun rebase -> currentRebase <- rebase)

                let readReference referenceId = (Reference.CreateActorProxy referenceId branchDto.RepositoryId correlationId).Get correlationId

                /// The Rebase a Branch Reveal copied without its link, because its base is Private (#1521). The copy
                /// doesn't move the Branch's base.
                let copiedRebaseId =
                    match selectedRebase, tryFindSavedReveal state.State with
                    | Some rebase, Some({ Event = BranchEventType.Revealed(operationId, _, Some sourceReferenceId) }, _, _) when
                        (tryGetBasedOnReferenceId rebase).IsNone
                        && rebase.ReferenceId = revealCopyReferenceId branchDto.RepositoryId branchDto.BranchId sourceReferenceId operationId
                        ->
                        Some(rebase, sourceReferenceId)
                    | _ -> None

                match copiedRebaseId with
                | None -> return projected
                | Some(copy, sourceReferenceId) ->
                    let! source = readReference sourceReferenceId

                    match tryGetBasedOnReferenceId source with
                    | None -> return projected
                    | Some basedOnReferenceId ->
                        let! basedOn = readReference basedOnReferenceId

                        return { projected with BasedOn = selectBasedOnProjection durableBranchDto.BasedOn (Some(copy, basedOn)) latestProjectablePromotion }
            }

        /// Installs a Promotion whose own write this turn confirmed, and records that the record's Current finished.
        let installPromotion (promotion: ReferenceDto) =
            publicationConfirmed <- true
            branchDto <- { branchDto with LatestPromotion = promotion; ShouldRecomputeLatestReferences = true }

        /// Rebuilds the projection when it's marked. The record decides the current Promotion, so a publication whose
        /// reply was lost leaves its Base current until its own write is confirmed. Consume marks before awaiting the
        /// rebuild so a new mark during that rebuild remains pending.
        let refreshLatestReferences correlationId =
            task {
                if recomputeRequested then
                    recomputeRequested <- false
                    // A requested rebuild rereads every input, the publication record included.
                    publication <- None
                    publicationConfirmed <- false
                    branchDto <- { branchDto with ShouldRecomputeLatestReferences = true }

                if branchDto.ShouldRecomputeLatestReferences then
                    let! branchDtoWithLatestReferences = updateLatestReferences branchDto correlationId
                    branchDto <- branchDtoWithLatestReferences
            }

        /// Preserve the PromotionSet callbacks and admit only forwarding calls alongside them.
        static member MayInterleaveWhileBusy(request: Orleans.Serialization.Invocation.IInvokable) =
            match request.GetMethod().Name with
            | "GetLatestPromotion"
            | "MarkForRecompute" -> request.GetInterfaceType() = typeof<IBranchActor>
            | "ReceiveReminderAsync" -> true
            | "Handle"
            | "HandleWithDirectoryPermissions" when request.GetInterfaceType() = typeof<IBranchActor> ->
                BranchRelationships.structural (request.GetArgument(0) :?> BranchCommand)
            | _ -> false

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() =
            releaseForwarders ()
            this.DeactivateOnIdle()

        /// Release the stored and current names before erasing the history needed to retry a failed clear.
        member private this.EraseBranch correlationId =
            let repositoryId, branchId = branchDto.RepositoryId, branchDto.BranchId

            let createdName =
                state.State
                |> Seq.tryPick (fun e ->
                    match e.Event with
                    | Created(_, name, _, _, _, _, _, _, _, _, _) -> Some name
                    | _ -> None)

            releaseNamesThenErase
                nameLookupGate
                (namesReleasedByPhysicalDeletion createdName branchDto.BranchName)
                (branchNameKey (string repositoryId))
                (fun name ->
                    task {
                        if memoryCache.GetBranchNameEntry(repositoryId, name) = Some branchId then
                            memoryCache.RemoveBranchNameEntry(repositoryId, name)

                        let actor = BranchName.CreateActorProxy repositoryId name correlationId
                        do! actor.ClearBranchId branchId correlationId
                    })
                (fun () ->
                    task {
                        // A lost clear reply must not leave a cached ID after storage is gone.
                        memoryCache.RemoveBranchIdEntry branchId
                        memoryCache.RemoveDeletedBranchIdEntry branchId

                        // The publication record goes first, so a failed clear leaves the Branch to erase it again.
                        let key = publicationKey repositoryId branchId
                        publication <- None

                        match! LibraryRecords.read<PromotionPublication> services GraceActorStorage StateName.BranchPublication key with
                        | Some(record, etag) -> do! LibraryRecords.clear services GraceActorStorage StateName.BranchPublication key etag record
                        | None -> ()

                        // Storage may have committed even if the reply failed. Reload before answering another lookup.
                        try
                            uncertainWrite <- true
                            do! state.ClearStateAsync()
                            uncertainWrite <- false
                        finally
                            this.DeactivateActorOnIdle()
                    })

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()
            services <- this.ServiceProvider

            branchDto <-
                state.State
                |> Seq.fold (fun branchDto branchEvent -> branchDto |> BranchDto.UpdateDto branchEvent) BranchDto.Default

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            Task.CompletedTask

        /// Finishes the Branch Reveal this Branch saved, and answers the request with the given CorrelationId (#1521).
        ///
        /// It first sends the saved event, exactly as saved. The subscriber then does the work that follows even if this
        /// request stops, so if Service Bus doesn't accept the event, the caller gets a retryable error. A Reveal that
        /// didn't ask for the existing References also answers success only once its Public Reference exists. Repeating
        /// the Reveal does all of this again with the same saved event.
        member private this.FinishSavedReveal(savedReveal: BranchEvent, operationId: string, revealAllReferences: bool, correlationId: CorrelationId) =
            task {
                let answer () =
                    (createBranchCommandReturnValue branchDto { savedReveal with Metadata = { savedReveal.Metadata with CorrelationId = correlationId } })
                        .enhance("OperationId", operationId)

                let unfinished message isRetryable =
                    (GraceError.Create message correlationId)
                        .enhance(nameof RepositoryId, branchDto.RepositoryId)
                        .enhance(nameof BranchId, branchDto.BranchId)
                        .enhance("OperationId", operationId)
                        .enhance("IsRetryable", (if isRetryable then "true" else "false"))
                    |> Error

                match! tryPublishGraceEvent (GraceEvent.BranchEvent savedReveal) savedReveal.Metadata with
                | false ->
                    return
                        Error(
                            revealRetryError
                                "The Reveal has not finished."
                                revealAllReferences
                                branchDto.RepositoryId
                                branchDto.BranchId
                                operationId
                                correlationId
                        )
                | true ->
                    match savedReveal.Event with
                    | BranchEventType.Revealed(_, _, Some sourceReferenceId) ->
                        match! ensureRevealCopy branchDto.RepositoryId branchDto.BranchId operationId sourceReferenceId savedReveal with
                        | Ok(Some copy) ->
                            let withCopy, _ = reconcileReferenceProjection branchDto copy
                            branchDto <- withCopy

                            return Ok((answer ()).enhance(nameof ReferenceId, copy.ReferenceId))
                        | Ok None ->
                            return
                                unfinished
                                    "The Branch is Public, but the Reference it was to publish a copy of has been deleted or has expired, so there is no Public Reference."
                                    false
                        | Error error ->
                            log.LogError(
                                "{CurrentInstant}: CorrelationId: {CorrelationId}; Branch {BranchId} was revealed without its Public Reference: {Error}",
                                getCurrentInstantExtended (),
                                correlationId,
                                branchDto.BranchId,
                                error
                            )

                            // Service Bus has the event, so the subscriber also tries to finish the copy.
                            return
                                unfinished
                                    "The Branch is Public, but its new Public Reference is not finished. Grace is also trying to finish it in the background. While the Repository is Public, a BranchAdmin can retry the same Reveal in the same mode to finish it now. The retry keeps the original Reference."
                                    true
                    | _ -> return Ok(answer ())
            }

        /// Applies one persisted Branch event to this activation's in-memory state.
        member private this.ApplyEvent branchEvent =
            task {
                try
                    // Created already carries the snapshot checked before the initial Rebase.
                    match branchEvent.Event with
                    | Rebased basedOn ->
                        let referenceActorProxy = Reference.CreateActorProxy basedOn branchDto.RepositoryId branchEvent.Metadata.CorrelationId
                        let! basedOnReferenceDto = referenceActorProxy.Get branchEvent.Metadata.CorrelationId
                        branchEvent.Metadata.Properties["basedOnReferenceDto"] <- serialize basedOnReferenceDto
                    | _ -> ()

                    // Keep the current projection until storage accepts the complete event and metadata.
                    let nextBranch = branchDto |> BranchDto.UpdateDto branchEvent
                    branchEvent.Metadata.Properties[nameof RepositoryId] <- $"{nextBranch.RepositoryId}"

                    // Record the identity the subscriber needs for this event. Reference actors publish their own events.
                    match branchEvent.Event with
                    | Assigned(referenceDto, _, _, _, _)
                    | Promoted(referenceDto, _, _, _, _)
                    | Committed(referenceDto, _, _, _, _)
                    | Checkpointed(referenceDto, _, _, _, _)
                    | Saved(referenceDto, _, _, _, _)
                    | Tagged(referenceDto, _, _, _, _)
                    | ExternalCreated(referenceDto, _, _, _, _) -> branchEvent.Metadata.Properties[nameof ReferenceId] <- $"{referenceDto.ReferenceId}"
                    | Rebased referenceId -> applyReferenceIdMetadata branchEvent.Metadata.Properties referenceId
                    // Watch subscribes to the child. The event case itself names only the new parent.
                    | ParentBranchUpdated _ -> branchEvent.Metadata.Properties[nameof BranchId] <- $"{nextBranch.BranchId}"
                    | _ -> ()

                    if shouldPersistAndPublishBranchEvent branchEvent.Event then
                        BranchStorage.prepare branchEvent

                    branchDto <- nextBranch

                    // Physical deletion already cleared storage. Publish the event without recreating the record.
                    if
                        branchEvent.Event <> PhysicalDeleted
                        && shouldPersistAndPublishBranchEvent branchEvent.Event
                    then
                        let! outcome =
                            task {
                                match branchEvent.Event with
                                | Created _
                                | ParentBranchUpdated _
                                | LogicalDeleted _
                                | Undeleted ->
                                    state.State.Add branchEvent
                                    uncertainWrite <- true

                                    try
                                        do! state.WriteStateAsync()
                                        uncertainWrite <- false
                                        return Persisted
                                    with ex ->
                                        this.DeactivateActorOnIdle()
                                        return raise ex
                                | _ -> return! persistBranchEventWithDurableRecovery state branchEvent
                            }

                        match outcome with
                        | Persisted -> ()
                        | FailedRecovered writeError ->
                            // RetireOnFailedSave has already requested deactivation even when the reload succeeded.
                            releaseForwarders ()

                            branchDto <-
                                state.State
                                |> Seq.fold (fun durableBranch branchEvent -> durableBranch |> BranchDto.UpdateDto branchEvent) BranchDto.Default

                            raise writeError
                        | FailedUnrecoverable(writeError, reloadError) as outcome ->
                            if branchPersistenceRequiresDeactivation outcome then
                                this.DeactivateActorOnIdle()

                            raise (AggregateException("Branch persistence failed and durable state could not be reloaded.", writeError, reloadError))

                    match branchEvent.Event with
                    | BranchEventType.Revealed(operationId, revealAllReferences, _) ->
                        return! this.FinishSavedReveal(branchEvent, operationId, revealAllReferences, branchEvent.Metadata.CorrelationId)
                    | _ ->
                        if shouldPersistAndPublishBranchEvent branchEvent.Event then
                            let graceEvent = GraceEvent.BranchEvent branchEvent
                            do! publishGraceEvent graceEvent branchEvent.Metadata

                        return Ok(createBranchCommandReturnValue branchDto branchEvent)
                with
                | ex when branchEvent.Event.IsRevealed ->
                    // The write failed, or it was saved and the reply was lost. Nothing was sent yet.
                    log.LogError(
                        ex,
                        "{CurrentInstant}: CorrelationId: {CorrelationId}; The Reveal of branch {BranchId} stopped before its event was sent.",
                        getCurrentInstantExtended (),
                        branchEvent.Metadata.CorrelationId,
                        branchDto.BranchId
                    )

                    let operationId, revealAllReferences =
                        match branchEvent.Event with
                        | BranchEventType.Revealed(operationId, revealAllReferences, _) -> operationId, revealAllReferences
                        | _ -> String.Empty, false

                    return
                        Error(
                            revealRetryError
                                "The Reveal has not finished."
                                revealAllReferences
                                branchDto.RepositoryId
                                branchDto.BranchId
                                operationId
                                branchEvent.Metadata.CorrelationId
                        )
                | ex ->
                    let graceError = GraceError.CreateWithException ex (getErrorMessage BranchError.FailedWhileApplyingEvent) branchEvent.Metadata.CorrelationId

                    graceError
                        .enhance(nameof RepositoryId, branchDto.RepositoryId)
                        .enhance(nameof BranchId, branchDto.BranchId)
                        .enhance(nameof BranchName, branchDto.BranchName)
                        .enhance(nameof ParentBranchId, branchDto.ParentBranchId)
                        .enhance(nameof BranchEventType, getDiscriminatedUnionFullName branchEvent.Event)
                    |> ignore

                    // If the event has a referenceId, add it to the return properties.
                    if branchEvent.Metadata.Properties.ContainsKey(nameof ReferenceId) then
                        graceError.enhance (nameof ReferenceId, branchEvent.Metadata.Properties[nameof ReferenceId])
                        |> ignore

                    return Error graceError
            }

        interface IGraceReminderWithGuidKey with
            /// Schedules a Grace reminder.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminder =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            branchDto.OwnerId
                            branchDto.OrganizationId
                            branchDto.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminder
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                let coordinator = orleansClient.GetGrain<BranchRelationships.ICoordinator>(getRepositoryId ())
                forward reminder.CorrelationId (fun () -> coordinator.Remind(this.GetPrimaryKey(), reminder))

        /// Recheck deletion and outstanding References before clearing the validated version.
        member private this.ProcessReminder(reminder: ReminderDto) =
            this.correlationId <- reminder.CorrelationId

            task {
                match reminder.ReminderType, reminder.State with
                | ReminderTypes.PhysicalDeletion, ReminderState.BranchPhysicalDeletion physicalDeletionReminderState when
                    not (
                        PhysicalDeletionGuard.isCurrentDeletion
                            PhysicalDeletionGuard.branchDeletionEvent
                            state.State
                            physicalDeletionReminderState.CorrelationId
                    )
                    ->
                    // The delete that stored this reminder failed to store its event, or an undelete or a later
                    // delete followed it (#1405). Answer Ok so the reminder is cleared, and keep the branch; a later
                    // delete's own reminder erases it when that delete's retention ends.
                    log.LogInformation(
                        "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Kept a branch whose logical delete isn't current; RepositoryId: {repositoryId}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        physicalDeletionReminderState.CorrelationId,
                        physicalDeletionReminderState.RepositoryId,
                        physicalDeletionReminderState.BranchId
                    )

                    return Ok()
                | ReminderTypes.PhysicalDeletion, ReminderState.BranchPhysicalDeletion physicalDeletionReminderState ->
                    this.correlationId <- physicalDeletionReminderState.CorrelationId

                    // The References follow the current delete through its LogicalDeleted event (#1405). If that
                    // event never reached Service Bus, or its cascade hasn't finished, some References still need
                    // it: try to send the stored event again and keep the Branch. The retryable error makes the
                    // Reminder actor defer this same reminder by the usual delay, so other due reminders go first,
                    // and a later delivery erases once the cascade is done.
                    let undoneBy, currentDeletes = ReferenceCascade.deletionHistory state.State

                    let deletion =
                        currentDeletes
                        |> List.find (fun deletion -> deletion.Metadata.CorrelationId = physicalDeletionReminderState.CorrelationId)

                    let! histories = getReferenceHistories branchDto.RepositoryId branchDto.BranchId this.correlationId
                    let pending = ReferenceCascade.plan (Some deletion) undoneBy histories

                    if pending.Length > 0 then
                        // The resend carries the original delete's time, so the References' retention counts from
                        // it (decision 13A). Only this recovery path adds the property; the stored event is unchanged.
                        let resendMetadata = { deletion.Metadata with Properties = Dictionary<string, string>(deletion.Metadata.Properties) }

                        resendMetadata.Properties[ReferenceCascade.RetentionStartsAt] <-
                            NodaTime.Text.InstantPattern.ExtendedIso.Format deletion.Metadata.Timestamp

                        let! accepted = tryPublishGraceEvent (GraceEvent.BranchEvent { deletion with Metadata = resendMetadata }) resendMetadata
                        let outcome = if accepted then "Service Bus accepted it" else "Service Bus did not accept it"

                        log.LogInformation(
                            "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Kept a deleted branch whose References still need its delete; tried to send its LogicalDeleted event again and {Outcome}; RepositoryId: {repositoryId}; BranchId: {branchId}; References pending: {pendingCount}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            physicalDeletionReminderState.CorrelationId,
                            outcome,
                            physicalDeletionReminderState.RepositoryId,
                            physicalDeletionReminderState.BranchId,
                            pending.Length
                        )

                        return
                            Error(
                                (GraceError.Create
                                    $"Branch {branchDto.BranchId} is kept: {pending.Length} of its References still need its delete. Tried to send its LogicalDeleted event again, and {outcome}."
                                    this.correlationId)
                                    .enhance("IsRetryable", "true")
                            )
                    else
                        do! this.EraseBranch this.correlationId

                        log.LogInformation(
                            "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Deleted physical state for branch; RepositoryId: {repositoryId}; BranchId: {branchId}; BranchName: {branchName}; ParentBranchId: {parentBranchId}; deleteReason: {deleteReason}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            physicalDeletionReminderState.CorrelationId,
                            physicalDeletionReminderState.RepositoryId,
                            physicalDeletionReminderState.BranchId,
                            physicalDeletionReminderState.BranchName,
                            physicalDeletionReminderState.ParentBranchId,
                            physicalDeletionReminderState.DeleteReason
                        )

                        return Ok()
                | reminderType, state ->
                    return
                        Error(
                            GraceError.Create
                                $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                this.correlationId
                        )
            }

        /// A scoped name lookup may still point to a deleted or replaced Branch.
        member private this.MatchesDefault(ownerId, organizationId, repositoryId, name) =
            branchDto.UpdatedAt.IsSome
            && branchDto.DeletedAt.IsNone
            && branchDto.OwnerId = ownerId
            && branchDto.OrganizationId = organizationId
            && branchDto.RepositoryId = repositoryId
            && branchDto.BranchId = this.GetGrainId().GetGuidKey()
            && String.Equals(branchDto.BranchName, name, StringComparison.OrdinalIgnoreCase)
            && branchDto.Ownership = ResourceOwnership.RepositoryOwned

        /// Validate and apply one command in an exclusive Branch turn.
        member private this.RunCommand (command: BranchCommand) (metadata: EventMetadata) permissions =
            /// Checks whether command validation succeeded before emitting the domain event.
            let isValid (command: BranchCommand) (metadata: EventMetadata) referenceDisposition =
                task {
                    let hasDuplicateCorrelation =
                        state.State.Exists(fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId)
                        && (state.State.Count > 3)

                    let rejectDuplicateCorrelation =
                        match referenceDisposition with
                        | Some disposition -> shouldRejectDuplicateCorrelation hasDuplicateCorrelation disposition
                        | None -> hasDuplicateCorrelation

                    // These repeats store no event, so they may reuse a stored CorrelationId.
                    let repeatsStoredChange =
                        match command with
                        | BranchCommand.PublishDefault _ -> branchDto.Visibility = ResourceVisibility.Public
                        | BranchCommand.Reveal _ -> (tryFindSavedReveal state.State).IsSome
                        | _ -> false

                    if rejectDuplicateCorrelation && not repeatsStoredChange then
                        return Error(GraceError.Create (getErrorMessage BranchError.DuplicateCorrelationId) metadata.CorrelationId)
                    else
                        match command with
                        | BranchCommand.Create(_, branchName, _, _, _, _, _, _, _, _, _, _) ->
                            let matchesDurableCreation =
                                state.State
                                |> Seq.tryPick (fun branchEvent ->
                                    match branchEvent.Event with
                                    | Created _ -> Some(createCommandMatchesCreationEvent branchEvent.Event command)
                                    | _ -> None)
                                |> Option.defaultValue false

                            match branchDto.UpdatedAt with
                            | Some _ when
                                matchesDurableCreation
                                && (referenceDisposition = Some MatchingRetry
                                    || (branchName = InitialBranchName && referenceDisposition.IsNone))
                                ->
                                return Ok command
                            | Some _ -> return Error(GraceError.Create (BranchError.getErrorMessage BranchAlreadyExists) metadata.CorrelationId)
                            | None -> return Ok command
                        | BranchCommand.Promote(_, _, _, _, _, _, basedOn) when basedOn <> ReferenceId.Empty && branchDto.UpdatedAt.IsSome ->
                            match referenceDisposition with
                            | Some ConflictingReference ->
                                return Error(GraceError.Create (getErrorMessage BranchError.PromotionAlreadyExistsWithDifferentContent) metadata.CorrelationId)
                            | Some MatchingRetry -> return Ok command
                            | _ ->
                                // The base must still be this Branch's latest Promotion when the new one is written.
                                // The check runs in this Branch's turn, so no other Promote publishes in between.
                                do! refreshLatestReferences metadata.CorrelationId

                                if branchDto.LatestPromotion.ReferenceId = basedOn then
                                    return Ok command
                                else
                                    return Error(GraceError.Create (getErrorMessage BranchError.BranchIsNotBasedOnLatestPromotion) metadata.CorrelationId)
                        | _ ->
                            match branchDto.UpdatedAt with
                            | Some _ -> return Ok command
                            | None -> return Error(GraceError.Create (getErrorMessage BranchError.BranchDoesNotExist) metadata.CorrelationId)
                }

            /// Creates a reference DTO for branch promotion, commit, or save-boundary updates. When `reserve` is set, the new
            /// Promotion is reserved in the publication record (Decision 34R2A) just before it is created, after any
            /// permission check, so a refused or failed check leaves the record unchanged.
            let addReferenceWithId
                (reserve: bool)
                referenceId
                requiresBrokerAcceptance
                ownerId
                organizationId
                repositoryId
                branchId
                directoryId
                sha256Hash
                blake3Hash
                referenceText
                referenceType
                links
                libraryAnchor
                =
                task {
                    let referenceActor = Reference.CreateActorProxy referenceId repositoryId this.correlationId

                    let referenceCommand =
                        ReferenceCommand.Create(
                            referenceId,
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
                            libraryAnchor
                        )

                    /// Adds inherited branch visibility metadata without overwriting create-time command facts.
                    let addInheritedMetadataIfMissing key value =
                        if not (metadata.Properties.ContainsKey key) then
                            metadata.Properties[key] <- value

                    metadata.Properties[nameof (RepositoryId)] <- $"{repositoryId}"
                    addInheritedMetadataIfMissing "InheritedVisibility" $"{branchDto.Visibility}"
                    addInheritedMetadataIfMissing "InheritedOwnership" $"{branchDto.Ownership}"
                    addInheritedMetadataIfMissing "InheritedCreatorUserId" $"{branchDto.UserId}"
                    metadata.Properties[nameof ReferenceId] <- $"{referenceId}"

                    metadata.Properties[Reference.ReferenceCreatedRequiresBrokerAcceptanceProperty] <- string requiresBrokerAcceptance

                    /// Creates the Reference. A Promotion's publication record reservation decides when it becomes current.
                    let create () =
                        task {
                            if reserve then
                                match! reservePublication referenceId (fun _ -> false) metadata.CorrelationId with
                                | Error message -> return Error(GraceError.Create message metadata.CorrelationId)
                                | Ok() ->
                                    branchDto <- { branchDto with ShouldRecomputeLatestReferences = true }
                                    return! referenceActor.Handle referenceCommand metadata
                            else
                                return! referenceActor.Handle referenceCommand metadata
                        }

                    match permissions with
                    | None -> return! create ()
                    | Some(expectedRepository, expectedBranch, grants, denials) ->
                        let forbidden = Error(GraceError.Create "Reference path permission denied." metadata.CorrelationId)

                        if
                            expectedRepository <> repositoryId
                            || expectedBranch <> branchId
                            || branchDto.DeletedAt.IsSome
                            || Array.isEmpty grants
                        then
                            return forbidden
                        elif Array.isEmpty denials && Array.contains RootDirectoryPath grants then
                            return! create ()
                        else
                            // A pending mark means another publisher may have changed the publication record, so this
                            // rebuild rereads it. The mark stays set for the next Get.
                            if recomputeRequested then
                                publication <- None
                                publicationConfirmed <- false

                            // A previous Reference can be durable even when its publication failed.
                            let! destination = updateLatestReferences branchDto metadata.CorrelationId

                            if
                                not (BranchDto.IsValidPublicProjection destination)
                                || destination.LatestReference.DirectoryId = Guid.Empty
                            then
                                raise (InvalidOperationException "Cannot determine the destination Branch tree.")

                            branchDto <- destination
                            let mutable missing = None

                            let load id =
                                task {
                                    let actor = DirectoryVersion.CreateActorProxy id repositoryId metadata.CorrelationId
                                    let! dto = actor.Get metadata.CorrelationId

                                    if dto.DirectoryVersion.DirectoryVersionId = Guid.Empty || dto.DeletedAt.IsSome then
                                        missing <- Some id

                                    return dto.DirectoryVersion
                                }

                            let! allowed =
                                Authorization.checkDirectoryChanges (grants, denials) repositoryId load destination.LatestReference.DirectoryId directoryId

                            match missing with
                            | Some id ->
                                return
                                    Error(
                                        GraceError.Create "DirectoryVersion does not exist." metadata.CorrelationId
                                        |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo [ id ]
                                    )
                            | None when allowed -> return! create ()
                            | None -> return forbidden
                }

            /// Creates a strict Reference with the identity owned by its producer contract.
            let addReferenceToCurrentBranchWith reserve referenceId directoryId sha256Hash blake3Hash referenceText referenceType links libraryAnchor =
                addReferenceWithId
                    reserve
                    referenceId
                    true
                    branchDto.OwnerId
                    branchDto.OrganizationId
                    branchDto.RepositoryId
                    branchDto.BranchId
                    directoryId
                    sha256Hash
                    blake3Hash
                    referenceText
                    referenceType
                    links
                    libraryAnchor

            /// Creates a strict Reference that doesn't publish through the publication record.
            let addReferenceToCurrentBranch = addReferenceToCurrentBranchWith false

            /// Decision 34R2A: an Assign or Promote reserves its Promotion in the publication record just before it creates
            /// it. An exact retry of a Promotion that already exists changes nothing, because its Reference proves it
            /// finished. When creation returns an error and the Promotion doesn't exist, it never will from this request, so
            /// a reservation it made returns to its Base. An exception leaves the reservation for that operation to retry.
            let publishDirectPromotion (referenceId: ReferenceId) referenceDisposition (create: bool -> Task<GraceResult<ReferenceDto>>) =
                task {
                    if referenceDisposition = Some MatchingRetry then
                        return! create false
                    else
                        let! result = create true

                        match result with
                        | Ok returnValue -> installPromotion returnValue.ReturnValue
                        | Error _ ->
                            let! stored = readReference referenceId metadata.CorrelationId

                            if stored.ReferenceId = ReferenceId.Empty then
                                do! releasePublication referenceId

                        return result
                }

            /// Maps every Branch Reference producer to the uniform durable Reference Create contract.
            let callerOwnedReferenceCommand command (basedOnReference: ReferenceDto) =
                task {
                    let createFromCurrentBranch referenceId directoryVersionId sha256Hash blake3Hash referenceType referenceText links libraryAnchor =
                        referenceId,
                        branchDto.RepositoryId,
                        ReferenceCommand.Create(
                            referenceId,
                            branchDto.OwnerId,
                            branchDto.OrganizationId,
                            branchDto.RepositoryId,
                            branchDto.BranchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            referenceType,
                            referenceText,
                            links,
                            libraryAnchor
                        )

                    match command with
                    | BranchCommand.Create(branchId, _, _, basedOn, referenceId, ownerId, organizationId, repositoryId, _, _, _, _) when
                        basedOn <> ReferenceId.Empty
                        ->
                        return
                            Some(
                                referenceId,
                                repositoryId,
                                ReferenceCommand.Create(
                                    referenceId,
                                    ownerId,
                                    organizationId,
                                    repositoryId,
                                    branchId,
                                    basedOnReference.DirectoryId,
                                    basedOnReference.Sha256Hash,
                                    basedOnReference.Blake3Hash,
                                    ReferenceType.Rebase,
                                    basedOnReference.ReferenceText,
                                    [ ReferenceLinkType.BasedOn basedOn ],
                                    None
                                )
                            )
                    | BranchCommand.Rebase(referenceId, basedOn) ->
                        let basedOnActor = Reference.CreateActorProxy basedOn branchDto.RepositoryId metadata.CorrelationId
                        let! basedOnReference = basedOnActor.Get metadata.CorrelationId

                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    basedOnReference.DirectoryId
                                    basedOnReference.Sha256Hash
                                    basedOnReference.Blake3Hash
                                    ReferenceType.Rebase
                                    basedOnReference.ReferenceText
                                    [ ReferenceLinkType.BasedOn basedOn ]
                                    None
                            )
                    | BranchCommand.Assign(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Promotion
                                    referenceText
                                    List.empty
                                    None
                            )
                    | BranchCommand.Promote(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor, basedOn) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Promotion
                                    referenceText
                                    (promotionLinks basedOn)
                                    libraryAnchor
                            )
                    | BranchCommand.Commit(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Commit
                                    referenceText
                                    List.empty
                                    libraryAnchor
                            )
                    | BranchCommand.Checkpoint(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Checkpoint
                                    referenceText
                                    List.empty
                                    libraryAnchor
                            )
                    | BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Save
                                    referenceText
                                    List.empty
                                    libraryAnchor
                            )
                    | BranchCommand.Tag(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.Tag
                                    referenceText
                                    List.empty
                                    libraryAnchor
                            )
                    | BranchCommand.CreateExternal(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                        return
                            Some(
                                createFromCurrentBranch
                                    referenceId
                                    directoryVersionId
                                    sha256Hash
                                    blake3Hash
                                    ReferenceType.External
                                    referenceText
                                    List.empty
                                    libraryAnchor
                            )
                    | _ -> return None
                }

            /// Reads durable Reference state before dispatch so an exact retry avoids a second Branch transition.
            let getReferenceOperationDisposition command creationBase =
                task {
                    match! callerOwnedReferenceCommand command creationBase with
                    | None -> return None
                    | Some(referenceId, repositoryId, referenceCommand) ->
                        let referenceActor = Reference.CreateActorProxy referenceId repositoryId metadata.CorrelationId
                        let! exists = referenceActor.Exists metadata.CorrelationId

                        if exists then
                            let! referenceDto = referenceActor.Get metadata.CorrelationId

                            return Some(classifyReferenceOperation referenceCommand (Some referenceDto))
                        else
                            return Some(classifyReferenceOperation referenceCommand None)
                }

            /// Runs Branch command decisions, applies emitted events, and persists the result.
            let processCommand (command: BranchCommand) (metadata: EventMetadata) referenceDisposition (promotionDto: ReferenceDto) initialJson =
                task {
                    try
                        BranchStorage.validateInputs command metadata

                        //logToConsole
                        //    $"In BranchActor.Handle.processCommand: command: {getDiscriminatedUnionFullName command}; metadata: {serialize metadata}."

                        let! event =
                            task {
                                match command with
                                | Create(branchId,
                                         branchName,
                                         parentBranchId,
                                         basedOn,
                                         referenceId,
                                         ownerId,
                                         organizationId,
                                         repositoryId,
                                         branchPermissions,
                                         visibility,
                                         ownership,
                                         creatorUserId) ->
                                    let createdEvent =
                                        Created(
                                            branchId,
                                            branchName,
                                            parentBranchId,
                                            basedOn,
                                            ownerId,
                                            organizationId,
                                            repositoryId,
                                            branchPermissions,
                                            visibility,
                                            ownership,
                                            creatorUserId
                                        )

                                    // Add an initial Rebase reference to this branch that points to the BasedOn reference, unless we're creating `main`.
                                    if branchName = InitialBranchName then
                                        metadata.Properties["basedOnReferenceDto"] <- initialJson
                                        memoryCache.CreateBranchNameEntry(repositoryId, branchName, branchId)
                                        return Ok createdEvent
                                    else
                                        metadata.Properties["InheritedVisibility"] <- $"{visibility}"
                                        metadata.Properties["InheritedOwnership"] <- $"{ownership}"
                                        metadata.Properties["InheritedCreatorUserId"] <- $"{creatorUserId}"

                                        match!
                                            addReferenceWithId
                                                false
                                                referenceId
                                                true
                                                ownerId
                                                organizationId
                                                repositoryId
                                                branchId
                                                promotionDto.DirectoryId
                                                promotionDto.Sha256Hash
                                                promotionDto.Blake3Hash
                                                promotionDto.ReferenceText
                                                ReferenceType.Rebase
                                                [ ReferenceLinkType.BasedOn promotionDto.ReferenceId ]
                                                None
                                        with
                                        | Ok _ ->
                                            metadata.Properties["basedOnReferenceDto"] <- initialJson
                                            memoryCache.CreateBranchNameEntry(repositoryId, branchName, branchId)
                                            return Ok createdEvent
                                        | Error error -> return Error error
                                | BranchCommand.Rebase(referenceId, basedOn) ->
                                    metadata.Properties["BasedOn"] <- $"{basedOn}"
                                    metadata.Properties[nameof ReferenceId] <- $"{referenceId}"
                                    metadata.Properties[nameof RepositoryId] <- $"{branchDto.RepositoryId}"
                                    metadata.Properties[nameof BranchId] <- $"{this.GetGrainId().GetGuidKey()}"
                                    metadata.Properties[nameof BranchName] <- $"{branchDto.BranchName}"

                                    // We need to get the reference that we're rebasing on, so we can get the directoryId and root hashes.
                                    let referenceActorProxy = Reference.CreateActorProxy basedOn branchDto.RepositoryId this.correlationId
                                    let! promotionDto = referenceActorProxy.Get metadata.CorrelationId

                                    // Add the Rebase reference to this branch.
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            promotionDto.DirectoryId
                                            promotionDto.Sha256Hash
                                            promotionDto.Blake3Hash
                                            promotionDto.ReferenceText
                                            ReferenceType.Rebase
                                            [ ReferenceLinkType.BasedOn promotionDto.ReferenceId ]
                                            None
                                    with
                                    | Ok returnValue ->
                                        currentRebase <- currentRebaseAfterRebaseWrite currentRebase returnValue.ReturnValue referenceDisposition
                                        return Ok(Rebased basedOn)
                                    | Error error ->
                                        log.LogError(
                                            "{CurrentInstant}: Error rebasing on referenceId: {referenceId}; promotionDto: {promotionDto}.\n{Error}",
                                            getCurrentInstantExtended (),
                                            basedOn,
                                            serialize promotionDto,
                                            error
                                        )

                                        return Error error
                                | BranchCommand.PublishDefault(ownerId, organizationId, repositoryId, branchId, name) ->
                                    // Check the live state in the turn that writes it, including on an explicit retry.
                                    if
                                        branchDto.BranchId <> branchId
                                        || not (this.MatchesDefault(ownerId, organizationId, repositoryId, name))
                                    then
                                        return Error(GraceError.Create "Cannot publish the default Branch." metadata.CorrelationId)
                                    else
                                        return Ok(VisibilitySet ResourceVisibility.Public)
                                | BranchCommand.Reveal(operationId, revealAllReferences) ->
                                    /// Refuses this Reveal without storing or sending anything.
                                    let refuse message = Error(GraceError.Create message metadata.CorrelationId)

                                    if String.IsNullOrWhiteSpace operationId then
                                        return refuse "Branch reveal operationId is required."
                                    elif branchDto.DeletedAt.IsSome then
                                        return refuse "Deleted branches cannot be revealed."
                                    else
                                        match tryFindSavedReveal state.State with
                                        | Some(savedReveal, _, savedChoice) when savedChoice = revealAllReferences -> return Ok savedReveal.Event
                                        | Some _ -> return refuse "The branch was already revealed with a different choice for its existing references."
                                        | None when branchDto.Visibility = ResourceVisibility.Public -> return refuse "The branch is already Public."
                                        | None ->
                                            // The subscriber reveals this Branch's References, so the event names it.
                                            metadata.Properties[nameof BranchId] <- $"{branchDto.BranchId}"

                                            if revealAllReferences then
                                                return Ok(BranchEventType.Revealed(operationId, true, None))
                                            else
                                                // The event names the Reference to copy, so a retry never picks a later one.
                                                do! refreshLatestReferences metadata.CorrelationId

                                                // A retry whose earlier attempt reserved the copy of the current Promotion
                                                // copies that Promotion again, even when a later Reference has arrived since.
                                                let! record = readPublication ()

                                                let reservedPromotion =
                                                    branchDto.LatestPromotion.ReferenceId <> ReferenceId.Empty
                                                    && record
                                                       |> Option.exists (fun saved ->
                                                           saved.Current =
                                                               revealCopyReferenceId
                                                                   branchDto.RepositoryId
                                                                   branchDto.BranchId
                                                                   branchDto.LatestPromotion.ReferenceId
                                                                   operationId)

                                                let latest =
                                                    if reservedPromotion then
                                                        branchDto.LatestPromotion
                                                    else
                                                        branchDto.LatestReference

                                                if
                                                    latest.ReferenceId = ReferenceId.Empty
                                                    || latest.RepositoryId <> branchDto.RepositoryId
                                                    || latest.BranchId <> branchDto.BranchId
                                                then
                                                    return refuse "The branch has no Reference of its own to publish a copy of."
                                                elif latest.ReferenceType = ReferenceType.Promotion then
                                                    // The Public copy of a Promotion publishes it, so this turn reserves the copy before the
                                                    // Reveal is stored (Decision 34R2A). A retry reserves the same copy and writes nothing.
                                                    let copyId = revealCopyReferenceId branchDto.RepositoryId branchDto.BranchId latest.ReferenceId operationId

                                                    match! reservePublication copyId (fun _ -> false) metadata.CorrelationId with
                                                    | Error message -> return refuse message
                                                    | Ok() -> return Ok(BranchEventType.Revealed(operationId, false, Some latest.ReferenceId))
                                                else
                                                    return Ok(BranchEventType.Revealed(operationId, false, Some latest.ReferenceId))
                                | SetName branchName -> return Ok(NameSet branchName)
                                | EnableAssign enabled -> return Ok(EnabledAssign enabled)
                                | EnablePromotion enabled -> return Ok(EnabledPromotion enabled)
                                | EnableCommit enabled -> return Ok(EnabledCommit enabled)
                                | EnableCheckpoint enabled -> return Ok(EnabledCheckpoint enabled)
                                | EnableSave enabled -> return Ok(EnabledSave enabled)
                                | EnableTag enabled -> return Ok(EnabledTag enabled)
                                | EnableExternal enabled -> return Ok(EnabledExternal enabled)
                                | EnableAutoRebase enabled -> return Ok(EnabledAutoRebase enabled)
                                | SetPromotionMode promotionMode -> return Ok(PromotionModeSet promotionMode)
                                | UpdateParentBranch newParentBranchId -> return Ok(ParentBranchUpdated newParentBranchId)
                                | BranchCommand.Assign(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText) ->
                                    match!
                                        publishDirectPromotion referenceId referenceDisposition (fun reserve ->
                                            addReferenceToCurrentBranchWith
                                                reserve
                                                referenceId
                                                directoryVersionId
                                                sha256Hash
                                                blake3Hash
                                                referenceText
                                                ReferenceType.Promotion
                                                List.empty
                                                None)
                                    with
                                    | Ok returnValue -> return Ok(Assigned(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.Promote(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor, basedOn) ->
                                    match!
                                        publishDirectPromotion referenceId referenceDisposition (fun reserve ->
                                            addReferenceToCurrentBranchWith
                                                reserve
                                                referenceId
                                                directoryVersionId
                                                sha256Hash
                                                blake3Hash
                                                referenceText
                                                ReferenceType.Promotion
                                                (promotionLinks basedOn)
                                                libraryAnchor)
                                    with
                                    | Ok returnValue -> return Ok(Promoted(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.Commit(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            directoryVersionId
                                            sha256Hash
                                            blake3Hash
                                            referenceText
                                            ReferenceType.Commit
                                            List.empty
                                            libraryAnchor
                                    with
                                    | Ok returnValue -> return Ok(Committed(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.Checkpoint(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            directoryVersionId
                                            sha256Hash
                                            blake3Hash
                                            referenceText
                                            ReferenceType.Checkpoint
                                            List.empty
                                            libraryAnchor
                                    with
                                    | Ok returnValue ->
                                        return Ok(Checkpointed(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            directoryVersionId
                                            sha256Hash
                                            blake3Hash
                                            referenceText
                                            ReferenceType.Save
                                            List.empty
                                            libraryAnchor
                                    with
                                    | Ok returnValue -> return Ok(Saved(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.Tag(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            directoryVersionId
                                            sha256Hash
                                            blake3Hash
                                            referenceText
                                            ReferenceType.Tag
                                            List.empty
                                            libraryAnchor
                                    with
                                    | Ok returnValue -> return Ok(Tagged(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | BranchCommand.CreateExternal(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    match!
                                        addReferenceToCurrentBranch
                                            referenceId
                                            directoryVersionId
                                            sha256Hash
                                            blake3Hash
                                            referenceText
                                            ReferenceType.External
                                            List.empty
                                            libraryAnchor
                                    with
                                    | Ok returnValue ->
                                        return Ok(ExternalCreated(returnValue.ReturnValue, directoryVersionId, sha256Hash, blake3Hash, referenceText))
                                    | Error error -> return Error error
                                | RemoveReference referenceId -> return Ok(ReferenceRemoved referenceId)
                                | DeleteLogical(force, deleteReason, reassignChildBranches, newParentBranchId) ->
                                    /// Reads branch logical-delete retention days from event metadata when the caller supplied it.
                                    let tryGetLogicalDeleteDaysFromMetadata () =
                                        match metadata.Properties.TryGetValue("RepositoryLogicalDeleteDays") with
                                        | true, value ->
                                            let mutable parsed = 0.0f

                                            if Single.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, &parsed) then
                                                Some parsed
                                            else
                                                None
                                        | _ -> None

                                    let! logicalDeleteDays =
                                        match tryGetLogicalDeleteDaysFromMetadata () with
                                        | Some days -> Task.FromResult days
                                        | None ->
                                            task {
                                                let repositoryActorProxy = Repository.CreateActorProxy branchDto.RepositoryId metadata.CorrelationId

                                                let! repositoryDto = repositoryActorProxy.Get(metadata.CorrelationId)
                                                return repositoryDto.LogicalDeleteDays
                                            }

                                    // The References react to the stored and published LogicalDeleted event
                                    // (#1405): the subscriber deletes them. The event names this branch and
                                    // carries the retention each Reference delete uses, so a redelivery after
                                    // this branch is erased still deletes them with the same retention.
                                    metadata.Properties[nameof BranchId] <- $"{branchDto.BranchId}"
                                    metadata.Properties[nameof BranchName] <- $"{branchDto.BranchName}"

                                    metadata.Properties["RepositoryLogicalDeleteDays"] <- logicalDeleteDays.ToString("R", CultureInfo.InvariantCulture)

                                    // Stored before the event, so a reminder exists for every stored deletion.
                                    // One whose event was never stored, or was undone, erases nothing.
                                    let (physicalDeletionReminderState: PhysicalDeletionReminderState) =
                                        {
                                            RepositoryId = branchDto.RepositoryId
                                            BranchId = branchDto.BranchId
                                            BranchName = branchDto.BranchName
                                            ParentBranchId = branchDto.ParentBranchId
                                            DeleteReason = deleteReason
                                            CorrelationId = metadata.CorrelationId
                                        }

                                    do!
                                        (this :> IGraceReminderWithGuidKey).ScheduleReminderAsync
                                            ReminderTypes.PhysicalDeletion
                                            (Duration.FromDays(float logicalDeleteDays))
                                            (ReminderState.BranchPhysicalDeletion physicalDeletionReminderState)
                                            metadata.CorrelationId

                                    return Ok(LogicalDeleted(force, deleteReason, reassignChildBranches, newParentBranchId))
                                | DeletePhysical ->
                                    do! this.EraseBranch metadata.CorrelationId
                                    return Ok PhysicalDeleted
                                | Undelete ->
                                    // The subscriber restores the References this branch's undone delete deleted
                                    // (#1405), so the event names this branch.
                                    metadata.Properties[nameof BranchId] <- $"{branchDto.BranchId}"
                                    return Ok Undeleted
                            }

                        match event, referenceDisposition with
                        | Ok(BranchEventType.Revealed _ as event), _ ->
                            // A repeat, with the same operationId or a new one, finishes the saved Reveal.
                            match tryFindSavedReveal state.State with
                            | Some(savedReveal, operationId, savedChoice) ->
                                return! this.FinishSavedReveal(savedReveal, operationId, savedChoice, metadata.CorrelationId)
                            | None -> return! this.ApplyEvent { Event = event; Metadata = metadata }
                        | Ok(VisibilitySet visibility as event), _ when branchDto.Visibility = visibility ->
                            return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                        | Ok(Created _ as event), _ when branchDto.UpdatedAt.IsSome ->
                            return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                        | Ok event, Some MatchingRetry when branchDto.UpdatedAt.IsNone -> return! this.ApplyEvent { Event = event; Metadata = metadata }
                        | Ok(Rebased basedOn as event), Some MatchingRetry ->
                            match command with
                            | BranchCommand.Rebase(referenceId, _) ->
                                let referenceActor = Reference.CreateActorProxy referenceId branchDto.RepositoryId metadata.CorrelationId
                                let basedOnActor = Reference.CreateActorProxy basedOn branchDto.RepositoryId metadata.CorrelationId
                                let! referenceDto = referenceActor.Get metadata.CorrelationId
                                let! basedOnReferenceDto = basedOnActor.Get metadata.CorrelationId

                                // Decision 33A: compare the retry with the latest known Rebase; a later Promotion wins.
                                let recoveredBranchDto, latestRebase = reconcileRebaseRetry branchDto currentRebase referenceDto basedOnReferenceDto
                                branchDto <- recoveredBranchDto
                                currentRebase <- latestRebase

                                return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                            | _ -> return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                        | Ok event, Some MatchingRetry ->
                            match tryGetReferenceFromBranchEvent event with
                            | Some referenceDto ->
                                let recoveredBranchDto, _ = reconcileReferenceProjection branchDto referenceDto
                                branchDto <- recoveredBranchDto
                                return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                            | None -> return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                        | Ok event, Some disposition when not (shouldApplyReferenceEvent disposition) ->
                            return Ok(createBranchCommandReturnValue branchDto { Event = event; Metadata = metadata })
                        | Ok event, _ -> return! this.ApplyEvent { Event = event; Metadata = metadata }
                        | Error error, _ -> return Error error
                    with ex ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: In Branch.Actor.Handle.processCommand: Error processing command {Command}.",
                            getCurrentInstantExtended (),
                            getDiscriminatedUnionFullName command
                        )

                        return Error(GraceError.CreateWithException ex String.Empty metadata.CorrelationId)
                }

            task {
                this.correlationId <- metadata.CorrelationId

                // Use one snapshot for retry matching, the initial Rebase and the stored Branch history.
                let! creationBase =
                    match command with
                    | BranchCommand.Create(_, _, _, basedOn, _, _, _, repositoryId, _, _, _, _) when basedOn <> ReferenceId.Empty ->
                        let parent = Reference.CreateActorProxy basedOn repositoryId metadata.CorrelationId
                        parent.Get metadata.CorrelationId
                    | _ -> returnTask ReferenceDto.Default

                let initialJson =
                    match command with
                    | BranchCommand.Create _ -> BranchStorage.tryPrepareInitialReference creationBase
                    | _ -> Some String.Empty

                match initialJson with
                | None -> return Error(GraceError.Create "Invalid initial Branch Reference." metadata.CorrelationId)
                | Some json ->
                    let! referenceDisposition = getReferenceOperationDisposition command creationBase

                    match! isValid command metadata referenceDisposition with
                    | Ok command -> return! processCommand command metadata referenceDisposition creationBase json
                    | Error error -> return Error error
            }

        /// An earlier plan may never adopt a newer activation version, even after a timeout.
        member private this.MatchesVersion(repository, version) =
            uncertainWrite <- false

            let matches =
                repository = getRepositoryId ()
                && state.Etag = version
                && (not state.RecordExists
                    || (branchDto.RepositoryId = repository && branchDto.BranchId = this.GetPrimaryKey()))

            if not matches then
                this.DeactivateActorOnIdle()

            matches

        interface BranchRelationships.IStep with
            /// Apply just this step. Descendant work stays in the Repository coordinator.
            member this.Apply(repository, version, command, metadata, permissions) =
                task {
                    BranchRelationships.require (BranchRelationships.structural command)

                    if this.MatchesVersion(repository, version) then
                        let! result = this.RunCommand command metadata permissions
                        return result, uncertainWrite
                    else
                        return Error(BranchRelationships.retry metadata.CorrelationId), false
                }

            /// A stale reminder must pass both the version check and the original deletion checks.
            member this.ClearDeleted(repository, version, reminder) =
                task {
                    if this.MatchesVersion(repository, version) then
                        let! result = this.ProcessReminder reminder
                        return result, uncertainWrite
                    else
                        return Error(BranchRelationships.retry reminder.CorrelationId), false
                }

        interface IBranchActor with
            /// Leave any pending Reference refresh for the next caller that needs it.
            member this.IsLiveInScope ownerId organizationId repositoryId branchId =
                Task.FromResult(isLiveInScope branchDto ownerId organizationId repositoryId branchId)

            /// Recheck after the Repository resolves the name a second time.
            member this.IsPublicDefault ownerId organizationId repositoryId name =
                Task.FromResult(
                    branchDto.Visibility = ResourceVisibility.Public
                    && this.MatchesDefault(ownerId, organizationId, repositoryId, name)
                )

            /// Returns the persisted Branch event stream for replay or audit.
            member this.GetEvents correlationId =
                task {
                    this.correlationId <- correlationId
                    return state.State :> IReadOnlyList<BranchEvent>
                }

            /// Reports whether this Branch actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId
                branchDto.UpdatedAt.IsSome |> returnTask

            /// Reports whether this Branch actor state is marked logically deleted.
            member this.IsDeleted correlationId =
                this.correlationId <- correlationId
                branchDto.DeletedAt.IsSome |> returnTask

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata = (this :> IBranchActor).HandleWithDirectoryPermissions command metadata None

            /// The server supplies the caller's current paths separately from persisted event metadata.
            member this.HandleWithDirectoryPermissions command metadata permissions =
                if BranchRelationships.structural command then
                    let coordinator = orleansClient.GetGrain<BranchRelationships.ICoordinator>(getRepositoryId ())
                    forward metadata.CorrelationId (fun () -> coordinator.Change(this.GetPrimaryKey(), command, metadata, permissions))
                else
                    this.RunCommand command metadata permissions

            /// Returns the current Branch actor state snapshot.
            member this.Get correlationId =
                task {
                    this.correlationId <- correlationId
                    do! refreshLatestReferences correlationId

                    if not (BranchDto.IsValidPublicProjection branchDto) then
                        raise (InvalidOperationException $"Branch '{branchDto.BranchId}' cannot be returned with incomplete or mismatched References.")

                    return branchDto
                }

            /// Returns the parent branch when this branch records one without querying the root-parent sentinel.
            member this.GetParentBranch correlationId =
                task {
                    this.correlationId <- correlationId

                    if branchDto.ParentBranchId = Constants.DefaultParentBranchId then
                        return None
                    else
                        let branchActorProxy = Branch.CreateActorProxy branchDto.ParentBranchId branchDto.RepositoryId correlationId
                        let! parentBranch = branchActorProxy.Get correlationId
                        return Some parentBranch
                }

            /// Returns the latest commit reference tracked by this branch.
            member this.GetLatestCommit correlationId =
                this.correlationId <- correlationId
                branchDto.LatestCommit |> returnTask

            /// Assign, Promote and committed public sets install their References. A suspended rebuild keeps the previous
            /// projection until it finishes. Read it without changing the suspended request's correlation. While a rebuild
            /// is pending, as on a new activation, the projection may predate an Apply, which adds no Branch event, so the
            /// publication record decides (Decision 34R2A). The read interleaves and never waits for a PromotionSet.
            member _.GetLatestPromotion correlationId =
                task {
                    if recomputeRequested || branchDto.ShouldRecomputeLatestReferences then
                        let! current = getLatestProjectablePromotion branchDto correlationId
                        return current |> Option.defaultValue ReferenceDto.Default
                    else
                        return branchDto.LatestPromotion
                }

            /// The Branch owns this turn until the set confirms the Applied append. Decision 34R2A: the terminal is reserved
            /// in the publication record first, and becomes current once the set's Applied event is confirmed. The set may
            /// replace its own unfinished reservation, as a resumed or recomputed Apply does. Any other unfinished one
            /// refuses this publication.
            member _.PublishPromotionSet(setId, attempt, expected, root, terminal, correlationId) =
                task {
                    do! refreshLatestReferences correlationId
                    let current = branchDto.LatestPromotion

                    let inherited =
                        if branchDto.BasedOn.ReferenceId <> ReferenceId.Empty then
                            branchDto.BasedOn.DirectoryId
                        else
                            branchDto.LatestReference.DirectoryId

                    if
                        current.ReferenceId <> expected
                        || (expected = ReferenceId.Empty && inherited <> root)
                        || (expected <> ReferenceId.Empty && not (isNewerReference terminal current))
                        || terminal.BranchId <> branchDto.BranchId
                        || terminal.RepositoryId <> branchDto.RepositoryId
                        || tryGetPromotionSetId terminal <> Some setId
                        || not (isPromotionSetTerminalReference setId terminal)
                        || not (terminalPromotionCanPublishBranchAuthority terminal)
                        || not (isNotDeletedReference terminal)
                    then
                        return false
                    else
                        let ownReservation (reservation: ReferenceDto) = tryGetPromotionSetId reservation = Some setId

                        match! reservePublication terminal.ReferenceId ownReservation correlationId with
                        | Error _ -> return false
                        | Ok() ->
                            let actor = PromotionSet.CreateActorProxy setId branchDto.RepositoryId correlationId
                            recomputeRequested <- true
                            let! committed = actor.CommitApplied(attempt, terminal.ReferenceId)

                            if not committed then
                                // The set may be retiring its activation after an unknown write, so this turn doesn't ask
                                // it again. The next publisher checks the set's outcome before it refuses.
                                return invalidOp "The PromotionSet commit could not be confirmed."
                            else
                                installPromotion terminal
                                return true
                }

            /// Decision 34R2A: revealing a private PromotionSet's applied terminal publishes it, so this Branch turn reserves
            /// it in the publication record, reveals it, and installs it once it's Public. The set must have been computed
            /// against the Branch's current Promotion. A stale terminal is refused, and nothing is stored or revealed,
            /// because a Reveal can't be undone. A terminal the set's Applied event doesn't name is refused too. Any other
            /// Reveal is passed to the Reference unchanged.
            member _.RevealPromotion(referenceId, operationId, reason, metadata) =
                task {
                    let correlationId = metadata.CorrelationId
                    let reference = Reference.CreateActorProxy referenceId branchDto.RepositoryId correlationId
                    let reveal () = reference.Handle (ReferenceCommand.Reveal(operationId, reason)) metadata
                    let! target = reference.Get correlationId

                    match tryGetPromotionSetId target with
                    | Some setId when
                        target.BranchId = branchDto.BranchId
                        && target.RepositoryId = branchDto.RepositoryId
                        && isPromotionSetTerminalReference setId target
                        && isNotDeletedReference target
                        && not (terminalPromotionCanPublishBranchAuthority target)
                        ->
                        let! applied = appliedTerminal correlationId setId

                        if applied <> Some target.ReferenceId then
                            return Error(GraceError.Create UnappliedTerminalReveal correlationId)
                        else
                            do! refreshLatestReferences correlationId
                            let! record = readPublication ()
                            let reserved = record |> Option.exists (fun saved -> saved.Current = target.ReferenceId)
                            // The committed projection interleaves, so this Branch turn never waits for the set.
                            let! set = (PromotionSet.CreateActorProxy setId branchDto.RepositoryId correlationId).GetForOperation()
                            // A stale Reveal's recompute can reopen the set while this turn waits (Decision 25A). It clears
                            // the applied terminal in the same write that moves the computed base, so a terminal still
                            // applied after the set read means that read belongs to this terminal's Apply.
                            let! stillApplied = appliedTerminal correlationId setId
                            let current = branchDto.LatestPromotion.ReferenceId

                            let inherited =
                                if branchDto.BasedOn.ReferenceId <> ReferenceId.Empty then
                                    branchDto.BasedOn.DirectoryId
                                else
                                    branchDto.LatestReference.DirectoryId

                            let computedAgainstCurrent =
                                set.ComputedAgainstParentTerminalPromotionReferenceId = Some current
                                && (current <> ReferenceId.Empty
                                    || (set.Steps
                                        |> List.sortBy (fun step -> step.Order)
                                        |> List.tryHead
                                        |> Option.forall (fun step -> step.ComputedAgainstBaseDirectoryVersionId = inherited)))

                            if stillApplied <> Some target.ReferenceId then
                                return Error(GraceError.Create StaleTerminalReveal correlationId)
                            elif not reserved && not computedAgainstCurrent then
                                return Error(GraceError.Create StaleTerminalReveal correlationId)
                            else
                                match! reservePublication target.ReferenceId (fun _ -> false) correlationId with
                                | Error message -> return Error(GraceError.Create message correlationId)
                                | Ok() ->
                                    branchDto <- { branchDto with ShouldRecomputeLatestReferences = true }
                                    let! result = reveal ()
                                    let! revealed = reference.Get correlationId

                                    if revealed.Visibility = ResourceVisibility.Public then
                                        installPromotion revealed
                                    else
                                        match result with
                                        | Error _ -> do! releasePublication target.ReferenceId
                                        | Ok _ -> ()

                                    return result
                    | _ -> return! reveal ()
                }

            /// Records that the next Get must rebuild the latest-Reference projection. It may run while another request
            /// is suspended, so it sets only recomputeRequested and leaves the DTO and correlation to that request.
            member this.MarkForRecompute(_correlationId: CorrelationId) : Task =
                recomputeRequested <- true
                Task.CompletedTask
