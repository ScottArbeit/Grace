namespace Grace.Actors

open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Library
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.RepositoryContentCounter
open Grace.Types.UploadSession
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open System
open System.Threading
open System.Threading.Tasks

module LibraryValidation = Grace.Shared.Validation.Library

/// Chooses the content location a Library content change records for its validated upload.
module LibraryUploadContent =

    /// #1177: a content version names one file's bytes. Stored content with the same BLAKE3 hash, SHA-256 hash and size
    /// is those bytes, so the change reuses it whatever block layout either upload used, and only the stored manifest is
    /// ever activated. The upload's own blocks stay as any finalized upload that no accepted change uses. Stored content
    /// that differs in any of the three is different bytes under the same content version, and the upload is refused.
    /// With nothing stored, the upload's own manifest is recorded.
    let location (stored: LibraryContentLocationDocument option) (content: LibraryContentVersionDto) authorizedScope (manifest: FileManifest) =
        match stored with
        | Some existing when
            existing.Content.Blake3Hash = content.Blake3Hash
            && existing.Content.Sha256Hash = content.Sha256Hash
            && existing.Content.Size = content.Size
            ->
            existing
        | Some _ -> invalidOp "A Library content identity already refers to different immutable bytes."
        | None -> { SchemaVersion = 1; Content = content; AuthorizedScope = authorizedScope; Manifest = manifest }

/// Owns one repository's Library catalog, ordered change admission, and bounded derived records.
type RepositoryLibraryActor
    (
        services: IServiceProvider,
        grainFactory: IGrainFactory,
        authorize: Func<RepositoryId, LibraryWriteAuthorization, CancellationToken, Task<PermissionCheckResult>>,
        libraryTokenKey: byte array
    ) =
    inherit Grain()

    let controlType = LibraryRecords.controlType
    let changeType = LibraryRecords.changeType
    let itemType = "Grace.Library.Item.v2"
    let slotType = "Grace.Library.Slot.v2"
    let receiptType = "Grace.Library.Receipt.v2"
    let contentType = "Grace.Library.Content.v2"
    let baselineShardType = "Grace.Library.BaselineShard.v2"
    let baselineManifestType = "Grace.Library.BaselineManifest.v2"

    /// #1144, #1687: the upload an edit or a new file was admitted with, by its operation, while that one Submit call brings
    /// its deleted folders back and then decides it again. Set and cleared within that call only; a separate resubmit reads and
    /// validates its upload again. The grain isn't reentrant, so no other call can see it.
    let mutable admittedUpload: (Guid * LibraryContentLocationDocument) option = None

    /// Builds a repository-scoped provider key.
    let key (repositoryId: RepositoryId) tail = LibraryRecords.key (repositoryId.ToString("D") :: tail)

    /// Reads the control record and current provider ETag.
    let readControl repositoryId =
        LibraryRecords.read<LibraryControlDocument> services LibraryRecords.ControlStorageName controlType (LibraryRecords.controlKey repositoryId)

    /// Writes the control record through optimistic concurrency.
    let writeControl repositoryId etag value =
        LibraryRecords.write services LibraryRecords.ControlStorageName controlType (LibraryRecords.controlKey repositoryId) etag value

    /// Reads one accepted journal record by repository cursor.
    let readChange repositoryId cursor =
        LibraryRecords.read<LibraryAcceptedChangeRecord> services LibraryRecords.ChangesStorageName changeType (LibraryRecords.changeKey repositoryId cursor)

    /// Writes one immutable accepted journal record.
    let createChange repositoryId (record: LibraryAcceptedChangeRecord) =
        LibraryRecords.createExact services LibraryRecords.ChangesStorageName changeType (LibraryRecords.changeKey repositoryId record.Cursor) record

    /// Reads one permanent operation receipt.
    let readReceipt repositoryId (operationId: LibraryOperationId) =
        LibraryRecords.read<LibraryReceiptDocument>
            services
            LibraryRecords.ReceiptsStorageName
            receiptType
            (key
                repositoryId
                [
                    "operation"
                    operationId.ToString("D")
                ])

    /// Writes one immutable operation receipt.
    let createReceipt repositoryId (receipt: LibraryReceiptDocument) =
        LibraryRecords.createExact
            services
            LibraryRecords.ReceiptsStorageName
            receiptType
            (key
                repositoryId
                [
                    "operation"
                    receipt.OperationId.ToString("D")
                ])
            receipt

    /// Returns the stable broker identity for one cursor's wake, so the broker can drop a duplicate sent by repair.
    let stableMessageId (repositoryId: RepositoryId) cursor = $"LibraryContentAvailable/{repositoryId:D}/{cursor:D20}"

    /// Reads one current item projection.
    let readItem repositoryId (itemId: LibraryItemId) =
        LibraryRecords.read<LibraryCurrentItemDocument> services LibraryRecords.CurrentStorageName itemType (key repositoryId [ "item"; itemId.ToString("D") ])

    /// Reads one current namespace slot and verifies its full collision-resistant identity.
    let readSlot repositoryId parent name =
        task {
            let slotKey = LibraryDecision.slotKey parent name

            match! LibraryRecords.read<LibraryCurrentSlotDocument> services LibraryRecords.CurrentStorageName slotType (key repositoryId [ "slot"; slotKey ])
                with
            | Some (record, etag) when
                LibraryDecision.parentsEqual record.Slot.Parent parent
                && LibraryDecision.sameName record.Slot.Name (LibraryDecision.normalizeName name)
                ->
                return Some(record, etag)
            | Some _ -> return invalidOp "A Library slot hash collision was detected."
            | None -> return None
        }

    /// Reads one retained content descriptor.
    let readContent repositoryId (contentVersionId: LibraryContentVersionId) =
        LibraryRecords.read<LibraryContentLocationDocument>
            services
            LibraryRecords.CurrentStorageName
            contentType
            (key
                repositoryId
                [
                    "content"
                    contentVersionId.ToString("D")
                ])

    /// Writes an item projection idempotently at one accepted cursor.
    let writeItem repositoryId cursor (item: LibraryItemDto) =
        task {
            let value = { SchemaVersion = 1; Item = item; LastCursor = cursor }

            match! readItem repositoryId item.ItemId with
            | None ->
                let! _ =
                    LibraryRecords.write services LibraryRecords.CurrentStorageName itemType (key repositoryId [ "item"; item.ItemId.ToString("D") ]) null value

                return ()
            | Some (current, _) when current.LastCursor = cursor -> return ()
            | Some (current, _) when current.LastCursor > cursor -> return invalidOp "A newer Library item projection already exists."
            | Some (_, etag) ->
                let! _ =
                    LibraryRecords.write services LibraryRecords.CurrentStorageName itemType (key repositoryId [ "item"; item.ItemId.ToString("D") ]) etag value

                return ()
        }

    /// Writes a slot projection idempotently at one accepted cursor.
    let writeSlot repositoryId cursor (slot: LibraryNamespaceSlotDto) =
        task {
            let slotKey = LibraryDecision.slotKey slot.Parent slot.Name
            let value = { SchemaVersion = 1; Slot = slot; LastCursor = cursor }

            match! readSlot repositoryId slot.Parent slot.Name with
            | None ->
                let! _ = LibraryRecords.write services LibraryRecords.CurrentStorageName slotType (key repositoryId [ "slot"; slotKey ]) null value

                return ()
            | Some (current, _) when current.LastCursor = cursor -> return ()
            | Some (current, _) when current.LastCursor > cursor -> return invalidOp "A newer Library slot projection already exists."
            | Some (_, etag) ->
                let! _ = LibraryRecords.write services LibraryRecords.CurrentStorageName slotType (key repositoryId [ "slot"; slotKey ]) etag value

                return ()
        }

    /// Reconstructs the compact public receipt referenced by a durable operation outcome.
    let resolveOutcome repositoryId operationId requestHash outcome =
        task {
            match outcome with
            | LibraryOperationOutcome.AcceptedChange cursor ->
                match! readChange repositoryId cursor with
                | Some (record, _) ->
                    return
                        {
                            OperationId = operationId
                            RequestHash = requestHash
                            Outcome =
                                if record.Change.Conflict.IsSome then
                                    OutcomeKind.ConflictCopy
                                else
                                    OutcomeKind.Accepted
                            Change = Some record.Change
                            ReasonCode = None
                            CurrentLibraryCatalog = None
                        }
                | None -> return invalidOp "An accepted Library receipt references a missing journal record."
            | LibraryOperationOutcome.RejectedChange receipt -> return receipt
            | LibraryOperationOutcome.CatalogResult _ -> return invalidOp "A catalog operation cannot be returned as an item-change receipt."
        }

    /// Rewrites a root parent to the catalog's stored spelling of that root, so items and slots placed under a root
    /// always record the same spelling whatever spelling of the same name a caller used. Roots match under Grace's name
    /// identity rule, the rule slot keys use. Item parents are returned unchanged.
    let canonicalParent (catalog: LibraryCatalogDto) (parent: LibraryParentDto) =
        match parent.Kind, parent.LibraryPath with
        | "root", Some path ->
            match
                catalog.Libraries
                |> Array.tryFind (LibraryValidation.sameNameIdentity path)
                with
            | Some stored -> { parent with LibraryPath = Some stored }
            | None -> parent
        | _ -> parent

    /// Resolves a parent to its current complete repository-relative path while rejecting broken or cyclic graphs.
    let resolveParentPath repositoryId (catalog: LibraryCatalogDto) parent =
        let rec loop visited current =
            task {
                match current.Kind, current.LibraryPath, current.ItemId with
                | "root", Some root, None when
                    catalog.Libraries
                    |> Array.exists (LibraryValidation.sameNameIdentity root)
                    ->
                    // Paths use the catalog's own spelling of the root, which can differ from the caller's in case and
                    // therefore in UTF-8 length. Roots match under the name identity rule, as in canonicalParent.
                    return
                        catalog.Libraries
                        |> Array.find (LibraryValidation.sameNameIdentity root)
                | "item", None, Some itemId when Set.contains itemId visited -> return invalidOp "The Library parent graph contains a cycle."
                | "item", None, Some itemId ->
                    match! readItem repositoryId itemId with
                    | Some (record, _) when
                        record.Item.ItemKind = ItemKind.Directory
                        && record.Item.Tombstone.IsNone
                        && record.Item.Namespace.IsSome
                        ->
                        let ns = record.Item.Namespace.Value
                        let! parentPath = loop (Set.add itemId visited) ns.Parent
                        return parentPath + "/" + ns.Name
                    | _ -> return invalidOp "The Library parent does not identify a live directory."
                | _ -> return invalidOp "The Library parent does not identify one configured root or directory."
            }

        loop Set.empty parent

    /// Reads the remembered slot at one parent/name: whether a slot record exists, which the record counts need, and the
    /// live item that occupies it, if any.
    let readOccupant repositoryId parent name =
        task {
            match! readSlot repositoryId parent name with
            | Some (record, _) -> return true, record.Slot.OccupantItemId
            | None -> return false, None
        }

    /// Get enforces inactivity expiry. Retention hides whether an unfinished upload expired or was
    /// abandoned, so recover that distinction for Library validation without changing the stored session.
    let readLibraryUpload (actor: IUploadSessionActor) correlationId =
        task {
            let! upload = actor.Get correlationId

            if upload.LifecycleState = UploadSessionLifecycleState.RetentionPending
               && upload.FinalizedManifest.IsNone then
                let! events = actor.GetEvents correlationId

                let expired =
                    events
                    |> Seq.exists (fun event ->
                        match event.Event with
                        | UploadSessionEventType.Expired _ -> true
                        | _ -> false)

                if expired then
                    return { upload with LifecycleState = UploadSessionLifecycleState.Expired }
                else
                    return upload
            else
                return upload
        }

    /// Reads and validates the existing upload session used by an accepted content change.
    let resolveUpload repositoryId operationId principalId uploadSessionId correlationId =
        task {
            let actor = Grace.Actors.Extensions.ActorProxy.UploadSession.CreateActorProxy uploadSessionId repositoryId correlationId

            let! now, upload, validation =
                LibraryTransfer.readAndValidatePreparedUpload
                    (fun () -> readLibraryUpload actor correlationId)
                    (fun () -> LibraryTransfer.uploadCheckInstant repositoryId uploadSessionId)
                    repositoryId
                    operationId
                    principalId

            match validation with
            | Error reason -> return Error reason
            | Ok (binding, manifest) ->
                let proposedContent =
                    {
                        ContentVersionId = LibraryDecision.contentVersionId upload.FileContentHash
                        Blake3Hash = upload.FileContentHash
                        Sha256Hash = binding.ExpectedSha256
                        Size = upload.ExpectedSize
                        CreatedAt = now
                    }

                let! stored = readContent repositoryId proposedContent.ContentVersionId
                let location = LibraryUploadContent.location (stored |> Option.map fst) proposedContent upload.AuthorizedScope manifest

                match stored with
                | Some _ -> return Ok location
                | None ->
                    let! created =
                        LibraryRecords.createExact
                            services
                            LibraryRecords.CurrentStorageName
                            contentType
                            (key
                                repositoryId
                                [
                                    "content"
                                    proposedContent.ContentVersionId.ToString("D")
                                ])
                            location

                    return Ok created
        }

    /// Completes the permanent tracked-manifest contribution and verifies its persisted workflow result.
    let activateManifest repositoryId operationId correlationId (location: LibraryContentLocationDocument) =
        task {
            let manifest = location.Manifest
            let counterOperationId = LibraryTransfer.counterOperationId operationId location.Content.ContentVersionId
            let metadata = EventMetadata.New correlationId "RepositoryLibraryActor"
            let ranges = LibraryTransfer.workflowRanges manifest

            if Array.isEmpty ranges then
                invalidOp "A retained Library manifest must contain at least one block."

            let workflow =
                grainFactory.GetGrain<IManifestContributionWorkflowActor>(
                    ManifestContributionWorkflow.primaryKey repositoryId manifest.StoragePoolId manifest.ManifestAddress
                )

            let! existingWorkflow = workflow.Get correlationId

            if LibraryTransfer.workflowCompletedForTrackedManifest repositoryId counterOperationId manifest ranges existingWorkflow then
                return ()
            else
                let counter =
                    grainFactory.GetGrain<IRepositoryContentCounterActor>(
                        RepositoryContentCounter.primaryKey repositoryId manifest.StoragePoolId manifest.ManifestAddress
                    )

                match! counter.AddTrackedReference counterOperationId repositoryId manifest.StoragePoolId manifest.ManifestAddress manifest.Size metadata with
                | Error error -> return invalidOp $"Library manifest counter failed: {error.Error}"
                | Ok result ->
                    let transition =
                        result.ReturnValue.Intents
                        |> List.tryPick (function
                            | IncrementManifestReferenceCount (_, pool, address, revision) -> Some(pool, address, revision)
                            | _ -> None)

                    let! counterState = counter.Get correlationId

                    let pool, address, revision =
                        match transition, counterState.PendingTrackedAdd with
                        | Some value, _ -> value
                        | None, Some pending when pending.OperationId = counterOperationId -> manifest.StoragePoolId, manifest.ManifestAddress, pending.Revision
                        | None, _ -> manifest.StoragePoolId, manifest.ManifestAddress, counterState.Revision

                    match!
                        workflow.Start $"{counterOperationId}:fanout" repositoryId pool address ManifestContributionDirection.Increment ranges revision metadata
                        with
                    | Error error -> return invalidOp $"Library manifest workflow failed: {error.Error}"
                    | Ok _ ->
                        let! persisted = workflow.Get correlationId

                        if
                            persisted.LifecycleState
                            <> ManifestContributionWorkflowLifecycleState.Completed
                            || persisted.CompletedRanges.Length <> ranges.Length
                            || not
                                (
                                    ranges
                                    |> Array.forall (fun expected ->
                                        persisted.CompletedRanges
                                        |> Array.exists (fun actual -> actual.Range = expected))
                                )
                        then
                            return invalidOp "The Library manifest contribution workflow did not complete every retained range."
        }

    /// Releases the counter's tracked-add marker after receipt durability.
    let acknowledgeManifest repositoryId operationId correlationId (location: LibraryContentLocationDocument) =
        task {
            let manifest = location.Manifest

            let counter =
                grainFactory.GetGrain<IRepositoryContentCounterActor>(
                    RepositoryContentCounter.primaryKey repositoryId manifest.StoragePoolId manifest.ManifestAddress
                )

            match!
                counter.CompleteTrackedReference
                    (LibraryTransfer.counterOperationId operationId location.Content.ContentVersionId)
                    (EventMetadata.New correlationId "RepositoryLibraryActor")
                with
            | Error error -> return invalidOp $"Library manifest acknowledgement failed: {error.Error}"
            | Ok _ -> return ()
        }

    /// Writes the resulting current projections for one accepted decision.
    let writeProjections repositoryId (record: LibraryAcceptedChangeRecord) =
        task {
            let item = record.Change.Item
            do! writeItem repositoryId record.Cursor item

            match record.PriorNamespace with
            | Some prior when
                item.Namespace.IsNone
                || not (
                    LibraryDecision.parentsEqual prior.Parent item.Namespace.Value.Parent
                    && LibraryDecision.sameName prior.Name item.Namespace.Value.Name
                )
                ->
                do! writeSlot repositoryId record.Cursor { Parent = prior.Parent; Name = prior.Name; OccupantItemId = None }
            | _ -> ()

            match item.Namespace with
            | Some ns when
                record.PriorNamespace.IsNone
                || not (
                    LibraryDecision.parentsEqual record.PriorNamespace.Value.Parent ns.Parent
                    && LibraryDecision.sameName record.PriorNamespace.Value.Name ns.Name
                )
                ->
                do! writeSlot repositoryId record.Cursor { Parent = ns.Parent; Name = ns.Name; OccupantItemId = Some item.ItemId }
            | _ -> ()
        }

    /// Starts one advisory wake for a committed change and returns without waiting for it. A wake that fails or never
    /// finishes is logged and never reaches the caller, because clients poll anyway.
    let sendWake repositoryId (record: LibraryAcceptedChangeRecord) =
        LibraryWake.start
            (fun () ->
                // Built here, on the thread pool, so even signing the cursor stays out of the grain's turn.
                let payload =
                    LibraryContentAvailable.Create(
                        repositoryId,
                        LibraryTokens.cursor libraryTokenKey repositoryId record.Cursor,
                        record.Change.LibraryCatalogVersion,
                        record.Change.AcceptedAt,
                        record.CorrelationId
                    )

                if LibraryWake.shouldStall repositoryId then
                    LibraryWake.stalled ()
                else
                    sendLibraryWake
                        (stableMessageId repositoryId record.Cursor)
                        (GraceEvent.LibraryContentAvailableEvent payload)
                        (EventMetadata.New record.CorrelationId "RepositoryLibraryActor")
                        CancellationToken.None)
            (fun ex ->
                // Created only on failure, so building the actor never needs a configured host.
                loggerFactory
                    .CreateLogger("RepositoryLibrary.Actor")
                    .LogWarning(
                        ex,
                        "The Library wake for repository {RepositoryId} at cursor {Cursor} wasn't sent. Clients still find the change when they next poll. CorrelationId: {CorrelationId}.",
                        repositoryId,
                        record.Cursor,
                        record.CorrelationId
                    ))

    /// Completes a saved item decision in the required journal, retention, projection, receipt, acknowledgement, control
    /// order, then sends its wake. Whoever completes the decision sends the wake: the original Submit or a later repair.
    let completeItemPending repositoryId etag (control: LibraryControlDocument) (record: LibraryAcceptedChangeRecord) =
        task {
            let! _ = createChange repositoryId record

            let! location =
                task {
                    match record.Change.ChangeKind, record.Change.Item.Content with
                    | changeKind, Some content when
                        changeKind = ChangeKind.CreateFile
                        || changeKind = ChangeKind.UpdateContent
                        ->
                        match! readContent repositoryId content.ContentVersionId with
                        | Some (value, _) -> return Some value
                        | None -> return invalidOp "Accepted Library content has no retained manifest."
                    | _ -> return None
                }

            let receipt =
                {
                    SchemaVersion = 1
                    OperationId = record.Change.OperationId
                    RequestHash = record.RequestHash
                    Outcome = LibraryOperationOutcome.AcceptedChange record.Cursor
                }

            let! completedBeforeAcknowledgement =
                task {
                    match! readReceipt repositoryId receipt.OperationId with
                    | Some (existing, _) when existing = receipt -> return true
                    | Some _ -> return invalidOp "The pending Library decision conflicts with its permanent receipt."
                    | None -> return false
                }

            if not completedBeforeAcknowledgement then
                match location with
                | Some value -> do! activateManifest repositoryId record.Change.OperationId record.CorrelationId value
                | None -> ()

                do! writeProjections repositoryId record
                let! _ = createReceipt repositoryId receipt
                ()

            match location with
            | Some value -> do! acknowledgeManifest repositoryId record.Change.OperationId record.CorrelationId value
            | None -> ()

            let committed =
                { control with
                    Pending = None
                    CommittedCursor = record.Cursor
                    ItemRecordCount =
                        control.ItemRecordCount
                        + if record.AddedItemRecord then 1 else 0
                    SlotRecordCount =
                        control.SlotRecordCount
                        + if record.AddedSlotRecord then 1 else 0
                }

            let! _ = writeControl repositoryId etag committed
            sendWake repositoryId record
            return! resolveOutcome repositoryId receipt.OperationId receipt.RequestHash receipt.Outcome
        }

    /// Decides one catalog add or remove of a requested path through the shared rules in Library.Validation.
    let catalogAfter add expectedVersion chosenVersion path acceptedAt principalId catalog =
        if add then
            LibraryValidation.addLibrary expectedVersion chosenVersion path acceptedAt principalId catalog
        else
            LibraryValidation.removeLibrary expectedVersion chosenVersion path acceptedAt principalId catalog

    /// Applies a saved catalog decision. An add applies its normalized path through the same rules that decided it. A
    /// removal saved the exact stored entry its turn checked for live items, and removes exactly that entry, so the
    /// host that finishes it can't select a different entry for the same spelling.
    let catalogCompleting add expectedVersion chosenVersion path acceptedAt principalId catalog =
        if add then
            LibraryValidation.addLibrary expectedVersion chosenVersion path acceptedAt principalId catalog
        else
            LibraryValidation.removeLibraryEntry expectedVersion chosenVersion path acceptedAt principalId catalog

    /// Completes a saved catalog decision and records its exact public result.
    let completeCatalogPending
        repositoryId
        etag
        (control: LibraryControlDocument)
        operationId
        requestHash
        expectedVersion
        chosenVersion
        add
        path
        acceptedAt
        principalId
        =
        task {
            match catalogCompleting add expectedVersion chosenVersion path acceptedAt principalId control.Catalog with
            | Error _ -> return invalidOp "The saved Library catalog decision no longer matches control."
            | Ok catalog ->
                let result = { OperationId = operationId; Outcome = OutcomeKind.Accepted; LibraryCatalog = catalog; ReasonCode = None; RecordedAt = acceptedAt }

                let receipt =
                    { SchemaVersion = 1; OperationId = operationId; RequestHash = requestHash; Outcome = LibraryOperationOutcome.CatalogResult result }

                let! _ = createReceipt repositoryId receipt
                let! _ = writeControl repositoryId etag { control with Catalog = catalog; Pending = None }
                return result
        }

    /// Finishes the saved synchronous decision in control that was just read, if it holds one.
    let repairLoaded repositoryId (control: LibraryControlDocument) etag =
        task {
            match control.Pending with
            | None -> return ()
            | Some (LibraryPendingDecision.ItemChange record) ->
                let! _ = completeItemPending repositoryId etag control record
                return ()
            | Some (LibraryPendingDecision.CatalogChange (operationId, requestHash, expectedVersion, chosenVersion, add, path, at, principal)) ->
                let! _ = completeCatalogPending repositoryId etag control operationId requestHash expectedVersion chosenVersion add path at principal

                return ()
        }

    /// Repairs the one saved synchronous decision before another result can become visible.
    let repairPending repositoryId =
        task {
            match! readControl repositoryId with
            | None -> return ()
            | Some (control, etag) -> do! repairLoaded repositoryId control etag
        }

    /// Persists one deterministic rejection as the permanent operation result.
    let reject repositoryId operationId requestHash reason catalog =
        task {
            let publicResult =
                {
                    OperationId = operationId
                    RequestHash = requestHash
                    Outcome = OutcomeKind.Rejected
                    Change = None
                    ReasonCode = Some reason
                    CurrentLibraryCatalog = Some catalog
                }

            let receipt =
                { SchemaVersion = 1; OperationId = operationId; RequestHash = requestHash; Outcome = LibraryOperationOutcome.RejectedChange publicResult }

            let! _ = createReceipt repositoryId receipt
            return publicResult
        }

    /// Waits until this silo's Cosmos queries can see the last committed change, so a query's answer covers every
    /// committed item. After a restart, a fresh client can otherwise miss a recent item under session consistency.
    /// Seeing the newest item in the partition means the earlier ones are visible too.
    let ensureCommittedVisible repositoryId (control: LibraryControlDocument) =
        task {
            if control.CommittedCursor > 0L then
                match! readChange repositoryId control.CommittedCursor with
                | Some (record, _) ->
                    do! LibraryQueries.waitForItemCursor services repositoryId record.Change.Item.ItemId control.CommittedCursor CancellationToken.None
                | None -> invalidOp "The committed Library boundary has no journal record."
        }

    /// Returns the current control state after synchronous repair. Control with no saved decision is already current,
    /// so the common case reads it once; a saved decision is finished from that same read, then control is read again.
    let currentControl repositoryId : Task<LibraryControlDocument * string> =
        task {
            match! readControl repositoryId with
            | Some (control, etag) when control.Pending.IsNone -> return control, etag
            | Some (control, etag) ->
                do! repairLoaded repositoryId control etag

                match! readControl repositoryId with
                | Some value -> return value
                | None -> return invalidOp "Library catalog is not initialized."
            | None -> return invalidOp "Library catalog is not initialized."
        }

    /// Compares an item's current namespace generation with a submitted precondition.
    let namespaceMatches (item: LibraryItemDto) (precondition: LibraryNamespacePreconditionDto) =
        precondition.ItemId = item.ItemId
        && item.Namespace
           |> Option.exists (fun ns -> ns.NamespaceVersion = precondition.ExpectedNamespaceVersion)

    /// Compares an item's current byte identity and causal content revision with a submitted precondition.
    let contentMatches (item: LibraryItemDto) (precondition: LibraryContentPreconditionDto) =
        precondition.ItemId = item.ItemId
        && item.Content
           |> Option.exists (fun content -> content.ContentVersionId = precondition.ExpectedContentVersionId)
        && item.ContentRevision = Some precondition.ExpectedContentRevision

    /// Reserves and completes one fully chosen item decision.
    let reserveItem repositoryId etag control record =
        task {
            let pendingControl = { control with Pending = Some(LibraryPendingDecision.ItemChange record) }
            let! pendingEtag = writeControl repositoryId etag pendingControl
            let! result = completeItemPending repositoryId pendingEtag pendingControl record
            return result
        }

    /// Chooses the first deterministic vacant sibling for a conflict copy, and reports whether that name already has a
    /// slot record. `parentPath` is the parent's repository-relative path, so the name fits the Library path limit
    /// whenever any stem does (#1126).
    let chooseConflictSlot repositoryId parent parentPath originalName operationId =
        let rec loop attempt =
            task {
                if attempt >= 100000 then
                    return invalidOp "No bounded conflict-copy destination was available."
                else
                    let candidate = Grace.Shared.Validation.Library.conflictName parentPath originalName operationId attempt

                    match! readOccupant repositoryId parent candidate with
                    | recorded, None -> return candidate, recorded
                    | _, Some _ -> return! loop (attempt + 1)
            }

        loop 0

    /// #1144, #1687: where an edit of a deleted file, or a new item, goes when `parent` may be deleted. A live parent is used
    /// as it is. A deleted folder comes back by the same rules as the file: to its name when that's free, beside a file there at
    /// its conflict-copy name, named by the submitted operation, and into the live folder there when another copy made one,
    /// as same-name folders merge (#1127), so that folder stays deleted. Returns the parent and its path once every folder
    /// on the way is back, and the folders to bring back first, top down, each with where it goes and whether that slot
    /// is recorded. Returns None when the way up doesn't reach a configured root through folders.
    let planRestore repositoryId (catalog: LibraryCatalogDto) operationId (parent: LibraryParentDto) =
        let rec loop (current: LibraryParentDto) =
            task {
                match current.Kind, current.LibraryPath, current.ItemId with
                | "root", Some root, None ->
                    // #1134: a root is found under the name identity rule, the way create finds it, and folders and the
                    // file come back under the catalog's spelling of it, which is also its path.
                    match
                        catalog.Libraries
                        |> Array.tryFind (LibraryValidation.sameNameIdentity root)
                        with
                    | Some configured -> return Some({ current with LibraryPath = Some configured }, configured, [])
                    | None -> return None
                | "item", None, Some folderId ->
                    match! readItem repositoryId folderId with
                    | Some (record, _) when
                        record.Item.ItemKind = ItemKind.Directory
                        && record.Item.Tombstone.IsNone
                        && record.Item.Namespace.IsSome
                        ->
                        let live = record.Item.Namespace.Value
                        let! parentPath = resolveParentPath repositoryId catalog live.Parent
                        return Some(current, parentPath + "/" + live.Name, [])
                    | Some (record, _) when
                        record.Item.ItemKind = ItemKind.Directory
                        && record.Item.Tombstone.IsSome
                        ->
                        let last = record.Item.Tombstone.Value.LastNamespace

                        match! loop last.Parent with
                        | None -> return None
                        | Some (above, abovePath, steps) ->
                            // A folder still to come back is empty: deleting it needed every child deleted first.
                            let! recorded, occupantId = readOccupant repositoryId above last.Name

                            let! occupant =
                                match occupantId with
                                | Some occupantId -> readItem repositoryId occupantId
                                | None -> Task.FromResult None

                            let restored name nameRecorded conflict =
                                let step =
                                    {|
                                        Folder = record.Item
                                        Parent = above
                                        Path = abovePath + "/" + name
                                        Name = name
                                        Recorded = nameRecorded
                                        Conflict = conflict
                                    |}

                                Some(current, step.Path, steps @ [ step ])

                            match occupant with
                            | None -> return restored last.Name recorded None
                            | Some (occupant, _) when occupant.Item.ItemKind = ItemKind.Directory ->
                                // #1134: the file goes into that live folder, so its path uses the folder's own name, as
                                // copies will write it. The name identity rule can call a spelling of another length the
                                // same name.
                                match occupant.Item.Namespace with
                                | Some live ->
                                    return Some({ Kind = "item"; LibraryPath = None; ItemId = Some occupant.Item.ItemId }, abovePath + "/" + live.Name, steps)
                                | None -> return invalidOp "The Library parent does not identify a live directory."
                            | Some (occupant, _) ->
                                let! conflictName, conflictRecorded = chooseConflictSlot repositoryId above abovePath last.Name operationId

                                return
                                    restored
                                        conflictName
                                        conflictRecorded
                                        (Some { OriginalItemId = occupant.Item.ItemId; BaseContentVersionId = None; BaseContentRevision = None })
                    | _ -> return None
                | _ -> return None
            }

        loop parent

    /// #1687: whether `parent` names a folder that was deleted. A parent that never existed, or that is a file, doesn't, so
    /// it keeps resolveParentPath's error.
    let isDeletedFolder repositoryId (parent: LibraryParentDto) =
        task {
            match parent.Kind, parent.LibraryPath, parent.ItemId with
            | "item", None, Some folderId ->
                match! readItem repositoryId folderId with
                | Some (record, _) ->
                    return
                        record.Item.ItemKind = ItemKind.Directory
                        && record.Item.Tombstone.IsSome
                | None -> return false
            | _ -> return false
        }

    /// #1144: whether any of these operations already has a receipt.
    let anyReceipt repositoryId (operationIds: Guid list) =
        let rec loop remaining =
            task {
                match remaining with
                | [] -> return false
                | operationId :: rest ->
                    match! readReceipt repositoryId operationId with
                    | Some _ -> return true
                    | None -> return! loop rest
            }

        loop operationIds

    /// Reports whether moving a directory beneath the selected parent would create a parent cycle.
    let wouldCreateCycle repositoryId itemId parent =
        let rec loop visited current =
            task {
                match current.Kind, current.ItemId with
                | "root", None -> return false
                | "item", Some currentId when currentId = itemId -> return true
                | "item", Some currentId when Set.contains currentId visited -> return true
                | "item", Some currentId ->
                    match! readItem repositoryId currentId with
                    | Some (record, _) when record.Item.Namespace.IsSome -> return! loop (Set.add currentId visited) record.Item.Namespace.Value.Parent
                    | _ -> return false
                | _ -> return false
            }

        loop Set.empty parent

    /// Builds one immutable accepted-change record: the change, the placement it vacated (which repair needs to write
    /// the vacated slot), and whether it added an item or slot record (which the record counts need).
    let acceptedRecord cursor requestHash correlationId change priorNamespace addedItem addedSlot =
        {
            SchemaVersion = 1
            Cursor = cursor
            RequestHash = requestHash
            CorrelationId = correlationId
            Change = change
            PriorNamespace = priorNamespace
            AddedItemRecord = addedItem
            AddedSlotRecord = addedSlot
        }

    /// Builds one accepted public change around its resulting item.
    let acceptedChange operationId changeKind acceptedAt acceptedBy catalogVersion item conflict =
        {
            OperationId = operationId
            ChangeKind = changeKind
            AcceptedAt = acceptedAt
            AcceptedBy = acceptedBy
            LibraryCatalogVersion = catalogVersion
            Item = item
            Conflict = conflict
        }

    /// Returns a page-size value constrained to the public Product V1 bound.
    let boundedPageSize (pageSize: int) = Math.Clamp(pageSize, LibraryValidation.MinimumPageSize, LibraryValidation.MaximumPageSize)

    /// Derives a stable immutable baseline identity from its publication boundary.
    let baselineId repositoryId boundary (catalogVersion: LibraryCatalogVersion) =
        LibraryDecision.deterministicGuid repositoryId catalogVersion $"baseline:{boundary}"

    /// Reads a published baseline manifest.
    let readBaselineManifest repositoryId (bootstrapId: LibraryBootstrapId) =
        LibraryRecords.read<LibraryBaselineManifestDocument>
            services
            LibraryRecords.BaselinesStorageName
            baselineManifestType
            (key
                repositoryId
                [
                    bootstrapId.ToString("D")
                    "manifest"
                ])

    /// Reads one immutable baseline shard.
    let readBaselineShard repositoryId (bootstrapId: LibraryBootstrapId) (ordinal: int) =
        LibraryRecords.read<LibraryBaselineShardDocument>
            services
            LibraryRecords.BaselinesStorageName
            baselineShardType
            (key
                repositoryId
                [
                    bootstrapId.ToString("D")
                    ordinal.ToString("D8")
                ])

    /// Loads only the immutable baseline shards intersecting one requested item range.
    let readBaselinePage repositoryId bootstrapId (manifest: LibraryBaselineManifestDocument) offset count =
        task {
            let result = ResizeArray<LibraryItemDto>()
            let mutable start = 0

            for reference in manifest.Shards do
                let finish = start + reference.ItemCount

                if finish > offset && start < offset + count then
                    match! readBaselineShard repositoryId bootstrapId reference.Ordinal with
                    | None -> invalidOp "A published Library baseline references a missing shard."
                    | Some (shard, _) ->
                        let bytes = LibraryQueries.serializeBaselineShard shard
                        let hash = ContentAddress.computeBlake3Hex bytes

                        if not (String.Equals(hash, reference.Blake3Hash, StringComparison.OrdinalIgnoreCase)) then
                            invalidOp "A published Library baseline shard failed its content check."

                        let localStart = Math.Max(0, offset - start)
                        let localEnd = Math.Min(shard.Items.Length, offset + count - start)

                        for index in localStart .. localEnd - 1 do
                            result.Add shard.Items[index]

                start <- finish

            return result.ToArray()
        }

    /// Creates immutable byte-bounded baseline shards and publishes their manifest last.
    let buildBaseline repositoryId (control: LibraryControlDocument) =
        task {
            let bootstrapId = baselineId repositoryId control.CommittedCursor control.Catalog.Version

            match! readBaselineManifest repositoryId bootstrapId with
            | Some (manifest, _) -> return bootstrapId, manifest
            | None ->
                let references = ResizeArray<LibraryBaselineShardReference>()
                let mutable current = ResizeArray<LibraryItemDto>()
                let mutable currentBytes = LibraryQueries.emptyBaselineShardBytes
                let mutable ordinal = 0
                let mutable itemCount = 0
                let mutable continuationToken = None
                let mutable more = true

                let persistShard shard =
                    task {
                        let bytes = LibraryQueries.serializeBaselineShard shard

                        if bytes.Length > LibraryQueries.BaselineShardMaximumBytes then
                            invalidOp "A Library baseline shard exceeded the one-megabyte byte bound."

                        let hash = ContentAddress.computeBlake3Hex bytes

                        let! _ =
                            LibraryRecords.createExact
                                services
                                LibraryRecords.BaselinesStorageName
                                baselineShardType
                                (key
                                    repositoryId
                                    [
                                        bootstrapId.ToString("D")
                                        ordinal.ToString("D8")
                                    ])
                                shard

                        references.Add { Ordinal = ordinal; Blake3Hash = hash; ItemCount = shard.Items.Length }
                        ordinal <- ordinal + 1
                    }

                while more do
                    let! documents, next = LibraryQueries.readCurrentItemPage services repositoryId continuationToken CancellationToken.None

                    for document in documents do
                        itemCount <- itemCount + 1

                        let nextBytes, completed = LibraryQueries.appendBaselineItem current currentBytes document.Item
                        currentBytes <- nextBytes

                        match completed with
                        | Some shard -> do! persistShard shard
                        | None -> ()

                    continuationToken <- next
                    more <- next.IsSome
                    do! Task.Yield()

                match LibraryQueries.finishBaselineShard current currentBytes with
                | Some shard -> do! persistShard shard
                | None -> ()

                if itemCount <> control.ItemRecordCount then
                    invalidOp "The current Library item count does not match authoritative control."

                let manifest =
                    {
                        SchemaVersion = 1
                        BoundaryCursor = control.CommittedCursor
                        Catalog = control.Catalog
                        CreatedAt = SystemClock.Instance.GetCurrentInstant()
                        Shards = references.ToArray()
                    }

                let! durable =
                    LibraryRecords.createExact
                        services
                        LibraryRecords.BaselinesStorageName
                        baselineManifestType
                        (key
                            repositoryId
                            [
                                bootstrapId.ToString("D")
                                "manifest"
                            ])
                        manifest

                return bootstrapId, durable
        }

    override this.OnActivateAsync _ =
        task {
            let repositoryId = this.GetPrimaryKey()
            do! repairPending repositoryId
        }
        :> Task

    interface IRepositoryLibraryActor with
        member _.PrepareContent start correlationId =
            task {
                let actor = Grace.Actors.Extensions.ActorProxy.UploadSession.CreateActorProxy start.UploadSessionId start.RepositoryId correlationId
                let! existing = readLibraryUpload actor correlationId

                if existing.LifecycleState = UploadSessionLifecycleState.NotStarted then
                    match! actor.Handle (UploadSessionCommand.Start start) (EventMetadata.New correlationId "RepositoryLibraryActor") with
                    | Error error -> return invalidOp $"Library upload preparation failed: {error.Error}"
                    | Ok _ ->
                        let! started = actor.Get correlationId
                        return Ok started
                elif existing.LifecycleState = UploadSessionLifecycleState.StateDeleted then
                    // #1145: cleanup deleted the session's state, binding included. The session id is derived from this
                    // operation, so it's this operation's upload, and it can't be used again.
                    if existing.RepositoryId <> start.RepositoryId then
                        invalidOp "The Library operation is already bound to another upload descriptor."

                    return Error RejectionReason.PreparedContentExpired
                else
                    let actual =
                        existing.LibraryPreparation
                        |> Option.defaultWith (fun () -> invalidOp "The upload session is not Library-bound.")

                    let expected =
                        start.LibraryPreparation
                        |> Option.defaultWith (fun () -> invalidArg (nameof start) "A Library upload requires a binding.")

                    if existing.RepositoryId <> start.RepositoryId
                       || existing.FileContentHash <> start.FileContentHash
                       || existing.ExpectedSize <> start.ExpectedSize
                       || actual.OperationId <> expected.OperationId
                       || actual.PrincipalId <> expected.PrincipalId
                       || actual.ExpectedSha256 <> expected.ExpectedSha256 then
                        invalidOp "The Library operation is already bound to another upload descriptor."

                    // Inactivity expiry starts no new submission window. Only finished uploads get that window.
                    match existing.LifecycleState with
                    | UploadSessionLifecycleState.Expired ->
                        if existing.UploadSessionId
                           <> LibraryTransfer.preparedUploadSessionId start.RepositoryId expected.OperationId then
                            invalidOp "The Library operation is already bound to another upload descriptor."

                        return Error RejectionReason.PreparedContentExpired
                    | UploadSessionLifecycleState.Finalized
                    | UploadSessionLifecycleState.RetentionPending when
                        LibraryTransfer.windowPassed (LibraryTransfer.uploadCheckInstant start.RepositoryId existing.UploadSessionId) existing
                        ->
                        return Error RejectionReason.PreparedContentExpired
                    | _ -> return Ok existing
            }

        member this.InitializeCatalog catalog _ =
            task {
                let repositoryId = this.GetPrimaryKey()

                if catalog.RepositoryId <> repositoryId then
                    invalidArg (nameof catalog) "The Library catalog does not belong to this repository actor."

                match! readControl repositoryId with
                | Some _ -> return ()
                | None ->
                    let control = { SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }

                    let! _ = writeControl repositoryId null control
                    return ()
            }

        member this.GetCatalog _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                let! control, _ = currentControl repositoryId
                return control.Catalog
            }

        member this.GetAnchoredCatalog _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                let! control, _ = currentControl repositoryId

                return { Catalog = control.Catalog; Anchor = { CommittedCursor = control.CommittedCursor; CatalogVersion = control.Catalog.Version } }
            }

        member this.ChangeCatalog add expectedVersion path operationId requestHash principalId authorization outgoingSystemEmpty correlationId =
            task {
                let repositoryId = this.GetPrimaryKey()

                match! authorize.Invoke(repositoryId, authorization, CancellationToken.None) with
                | Denied reason -> return Error reason
                | Allowed _ ->
                    do! repairPending repositoryId

                    match! readReceipt repositoryId operationId with
                    | Some (existing, _) when existing.RequestHash <> requestHash -> return Error RejectionReason.OperationIdentityMismatch
                    | Some (existing, _) ->
                        match existing.Outcome with
                        | LibraryOperationOutcome.CatalogResult result -> return Ok result
                        | _ -> return Error RejectionReason.OperationIdentityMismatch
                    | None ->
                        match! readControl repositoryId with
                        | None -> return Error "Library catalog is not initialized."
                        | Some (control, etag) ->
                            let normalizedResult = LibraryValidation.normalizeRepositoryRelativePath path

                            match normalizedResult with
                            | Error _ -> return Error CatalogRejectionReason.UnsupportedPath
                            | Ok normalized ->
                                let rejectCatalog reason : Task<Result<LibraryCatalogChangeResultDto, string>> =
                                    task {
                                        let result =
                                            {
                                                OperationId = operationId
                                                Outcome = OutcomeKind.Rejected
                                                LibraryCatalog = control.Catalog
                                                ReasonCode = Some reason
                                                RecordedAt = SystemClock.Instance.GetCurrentInstant()
                                            }

                                        let receipt =
                                            {
                                                SchemaVersion = 1
                                                OperationId = operationId
                                                RequestHash = requestHash
                                                Outcome = LibraryOperationOutcome.CatalogResult result
                                            }

                                        let! _ = createReceipt repositoryId receipt
                                        return Ok result
                                    }

                                let chosenVersion = LibraryDecision.deterministicGuid repositoryId operationId "catalog"
                                let acceptedAt = SystemClock.Instance.GetCurrentInstant()

                                let ruleRejection =
                                    match catalogAfter add expectedVersion chosenVersion normalized acceptedAt principalId control.Catalog with
                                    | Error reason -> Some reason
                                    | Ok _ -> None

                                if control.Catalog.Version <> expectedVersion then
                                    return! rejectCatalog OutcomeKind.StalePolicy
                                elif add && not outgoingSystemEmpty then
                                    return! rejectCatalog CatalogRejectionReason.OutgoingSystemNotEmpty
                                elif ruleRejection.IsSome then
                                    return! rejectCatalog ruleRejection.Value
                                else
                                    // Removing a root needs no live item under it. A live item's parent is always live, so
                                    // the root's direct children decide it; tombstones don't count. Adding loads nothing.
                                    // The check looks under the same stored entry the removal takes out of the catalog, and
                                    // the saved decision carries that exact entry, so finishing it never selects again.
                                    let savedPath =
                                        if add then
                                            normalized
                                        else
                                            match LibraryValidation.libraryToRemove control.Catalog normalized with
                                            | Some removed -> removed
                                            | None -> invalidOp "A Library removal passed validation without a configured entry to remove."

                                    let! occupied =
                                        if add then
                                            Task.FromResult false
                                        else
                                            task {
                                                do! ensureCommittedVisible repositoryId control

                                                return!
                                                    LibraryQueries.hasLiveChildren
                                                        services
                                                        repositoryId
                                                        { Kind = "root"; LibraryPath = Some savedPath; ItemId = None }
                                                        CancellationToken.None
                                            }

                                    if occupied then
                                        return! rejectCatalog CatalogRejectionReason.SlotOccupied
                                    else
                                        let pending =
                                            LibraryPendingDecision.CatalogChange(
                                                operationId,
                                                requestHash,
                                                expectedVersion,
                                                chosenVersion,
                                                add,
                                                savedPath,
                                                acceptedAt,
                                                principalId
                                            )

                                        let pendingControl = { control with Pending = Some pending }
                                        let! pendingEtag = writeControl repositoryId etag pendingControl

                                        let! result =
                                            completeCatalogPending
                                                repositoryId
                                                pendingEtag
                                                pendingControl
                                                operationId
                                                requestHash
                                                expectedVersion
                                                chosenVersion
                                                add
                                                savedPath
                                                acceptedAt
                                                principalId

                                        return Ok result
            }

        member this.Submit command principalId authorization correlationId =
            task {
                let repositoryId = this.GetPrimaryKey()
                let operationId = LibraryDecision.operationId command
                let requestHash = LibraryDecision.requestHash command

                match! authorize.Invoke(repositoryId, authorization, CancellationToken.None) with
                | Denied reason -> return Error reason
                | Allowed _ ->
                    do! repairPending repositoryId

                    match! readReceipt repositoryId operationId with
                    | Some (existing, _) when existing.RequestHash <> requestHash -> return Error RejectionReason.OperationIdentityMismatch
                    | Some (existing, _) ->
                        match existing.Outcome with
                        | LibraryOperationOutcome.CatalogResult _ -> return Error RejectionReason.OperationIdentityMismatch
                        | outcome ->
                            let! receipt = resolveOutcome repositoryId operationId requestHash outcome
                            return Ok receipt
                    | None ->
                        match! readControl repositoryId with
                        | None -> return Error "Library catalog is not initialized."
                        | Some (control, etag) ->
                            if LibraryDecision.namesRootOutside control.Catalog command then
                                let! receipt = reject repositoryId operationId requestHash OutcomeKind.StalePolicy control.Catalog
                                return Ok receipt
                            else
                                let cursor = control.CommittedCursor + 1L
                                let publicCursor = LibraryTokens.cursor libraryTokenKey repositoryId cursor
                                let now = SystemClock.Instance.GetCurrentInstant()

                                let submit record =
                                    task {
                                        let! receipt = reserveItem repositoryId etag control record
                                        return Ok receipt
                                    }

                                // #1144, #1687: the operations that bring back `folders`, in the same order.
                                let restoreOperationIdsOf (folders: LibraryItemDto list) =
                                    folders
                                    |> List.map (fun folder ->
                                        LibraryDecision.restoreFolderOperationId repositoryId operationId folder.ItemId folder.Tombstone.Value.DeleteCursor)

                                // Within the call that admitted the upload, it stays admitted: the content location it wrote
                                // keeps the bytes readable, and upload cleanup never removes accepted manifests or blocks.
                                let admitUpload uploadSessionId =
                                    match admittedUpload with
                                    | Some (admittedOperationId, location) when admittedOperationId = operationId -> Task.FromResult(Ok location)
                                    | _ -> resolveUpload repositoryId operationId principalId uploadSessionId correlationId

                                // #1144, #1687: commits one deleted folder's return as its own change under
                                // `restoreOperationId`, then decides this command again from the new state. Every check for the
                                // whole restore has already passed, and `upload` stays admitted for the rest of this call.
                                let restoreFolderThenDecideAgain (deleted: LibraryItemDto) parent name recorded conflict restoreOperationId upload =
                                    task {
                                        let item =
                                            { deleted with
                                                LastChangeCursor = publicCursor
                                                Namespace =
                                                    Some
                                                        {
                                                            Parent = parent
                                                            Name = name
                                                            NamespaceVersion = LibraryDecision.deterministicGuid repositoryId restoreOperationId "namespace"
                                                        }
                                                Tombstone = None
                                            }

                                        let change =
                                            acceptedChange restoreOperationId ChangeKind.CreateDirectory now principalId control.Catalog.Version item conflict

                                        let! _ =
                                            acceptedRecord cursor requestHash correlationId change None false (not recorded)
                                            |> reserveItem repositoryId etag control

                                        admittedUpload <-
                                            upload
                                            |> Option.map (fun location -> operationId, location)

                                        try
                                            return! (this :> IRepositoryLibraryActor).Submit command principalId authorization correlationId
                                        finally
                                            admittedUpload <- None
                                    }

                                // A create is decided against the slot as it is now, so two copies that create the same
                                // name both keep their version (#1127). A free name takes the new item. The same bytes, or
                                // a folder on a folder, merge into the item already there: the create is journaled as a
                                // change of that item, and only its last-change cursor moves, so no other copy's
                                // preconditions break. Anything else becomes a conflict copy beside it, named by this
                                // create's own operation, as a stale edit's is. #1687: when its folder was deleted, the
                                // folders come back first by the rules an edit follows (see restore), after every check for
                                // them and the new item has passed, so a refused create brings nothing back.
                                let create itemKind changeKind submittedParent submittedName uploadSessionId =
                                    task {
                                        let name = LibraryDecision.normalizeName submittedName

                                        let requestedParent = canonicalParent control.Catalog submittedParent

                                        match! planRestore repositoryId control.Catalog operationId requestedParent with
                                        | None ->
                                            // Only a deleted folder that can't come back gets a receipt. Any other parent
                                            // without a plan isn't a live folder, and resolving it throws.
                                            let! folderWasDeleted = isDeletedFolder repositoryId requestedParent

                                            if not folderWasDeleted then
                                                let! _ = resolveParentPath repositoryId control.Catalog requestedParent
                                                ()

                                            let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                            return Ok receipt
                                        | Some (parent, parentPath, folders) ->
                                            let restoreOperationIds =
                                                folders
                                                |> List.map (fun folder -> folder.Folder)
                                                |> restoreOperationIdsOf

                                            let! restoreTaken = anyReceipt repositoryId restoreOperationIds

                                            let placement =
                                                (folders |> List.map (fun folder -> folder.Path))
                                                @ [ parentPath + "/" + name ]
                                                |> List.tryPick (LibraryDecision.placementRejection control.Catalog)

                                            match placement with
                                            | _ when restoreTaken -> return Error RejectionReason.OperationIdentityMismatch
                                            | Some reason ->
                                                let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                                return Ok receipt
                                            | None ->
                                                let! recorded, occupantId = readOccupant repositoryId parent name

                                                let! occupant =
                                                    match occupantId with
                                                    | None -> Task.FromResult None
                                                    | Some occupantId ->
                                                        task {
                                                            match! readItem repositoryId occupantId with
                                                            | Some (record, _) when
                                                                record.Item.Tombstone.IsNone
                                                                && record.Item.Namespace.IsSome
                                                                ->
                                                                return Some record.Item
                                                            | _ -> return invalidOp "A Library slot names an item that isn't live."
                                                        }

                                                // A free name over the record limit is refused before the upload is resolved,
                                                // as it was before #1127. An occupied name can't be: whether the create merges
                                                // depends on its content, so a conflict copy refused after this can leave a
                                                // content location no change names, as a refused stale edit can. A later change
                                                // with the same bytes reuses it, and every other read starts from an accepted item.
                                                // The slots the folders add are counted with it, so the restore can't stop part way
                                                // for capacity. Only a free name needs them: a folder still to come back is empty.
                                                let addedSlots =
                                                    (folders
                                                     |> List.filter (fun folder -> not folder.Recorded)
                                                     |> List.length)
                                                    + (if recorded then 0 else 1)

                                                let freeNameAtCapacity =
                                                    occupant.IsNone
                                                    && LibraryDecision.exceedsRecordCapacity
                                                        control.ItemRecordCount
                                                        (control.SlotRecordCount + max 0 (addedSlots - 1))
                                                        true
                                                        (addedSlots > 0)

                                                let! upload =
                                                    match uploadSessionId with
                                                    | Some uploadSessionId when not freeNameAtCapacity ->
                                                        task {
                                                            match! admitUpload uploadSessionId with
                                                            | Ok location -> return Ok(Some location)
                                                            | Error reason -> return Error reason
                                                        }
                                                    | _ -> Task.FromResult(Ok None)

                                                match freeNameAtCapacity, upload with
                                                | true, _ -> return Error "The Library current-record capacity has been reached."
                                                | false, Error reason ->
                                                    let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                                    return Ok receipt
                                                | false, Ok upload ->
                                                    let content =
                                                        upload
                                                        |> Option.map (fun location -> location.Content)

                                                    let newItem itemName =
                                                        {
                                                            ItemId = LibraryDecision.deterministicGuid repositoryId operationId "item"
                                                            ItemKind = itemKind
                                                            LastChangeCursor = publicCursor
                                                            Namespace =
                                                                Some
                                                                    {
                                                                        Parent = parent
                                                                        Name = itemName
                                                                        NamespaceVersion =
                                                                            LibraryDecision.deterministicGuid repositoryId operationId "namespace"
                                                                    }
                                                            Content = content
                                                            ContentRevision = content |> Option.map (fun _ -> publicCursor)
                                                            Tombstone = None
                                                        }

                                                    let contentVersion (value: LibraryContentVersionDto option) =
                                                        value
                                                        |> Option.map (fun content -> content.ContentVersionId)

                                                    match occupant with
                                                    | None when not folders.IsEmpty ->
                                                        let folder = folders.Head

                                                        return!
                                                            restoreFolderThenDecideAgain
                                                                folder.Folder
                                                                folder.Parent
                                                                folder.Name
                                                                folder.Recorded
                                                                folder.Conflict
                                                                restoreOperationIds.Head
                                                                upload
                                                    | None ->
                                                        let change =
                                                            acceptedChange operationId changeKind now principalId control.Catalog.Version (newItem name) None

                                                        return!
                                                            acceptedRecord cursor requestHash correlationId change None true (not recorded)
                                                            |> submit
                                                    | Some existing when
                                                        existing.ItemKind = itemKind
                                                        && (itemKind = ItemKind.Directory
                                                            || contentVersion existing.Content = contentVersion content)
                                                        ->
                                                        let item = { existing with LastChangeCursor = publicCursor }
                                                        let change = acceptedChange operationId changeKind now principalId control.Catalog.Version item None

                                                        return!
                                                            acceptedRecord cursor requestHash correlationId change existing.Namespace false false
                                                            |> submit
                                                    | Some existing ->
                                                        let! conflictName, conflictRecorded = chooseConflictSlot repositoryId parent parentPath name operationId

                                                        match LibraryDecision.placementRejection control.Catalog (parentPath + "/" + conflictName) with
                                                        | Some reason ->
                                                            let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                                            return Ok receipt
                                                        | None when
                                                            LibraryDecision.exceedsRecordCapacity
                                                                control.ItemRecordCount
                                                                control.SlotRecordCount
                                                                true
                                                                (not conflictRecorded)
                                                            ->
                                                            return Error "The Library current-record capacity has been reached."
                                                        | None ->
                                                            let conflict =
                                                                { OriginalItemId = existing.ItemId; BaseContentVersionId = None; BaseContentRevision = None }

                                                            let change =
                                                                acceptedChange
                                                                    operationId
                                                                    changeKind
                                                                    now
                                                                    principalId
                                                                    control.Catalog.Version
                                                                    (newItem conflictName)
                                                                    (Some conflict)

                                                            return!
                                                                acceptedRecord cursor requestHash correlationId change None true (not conflictRecorded)
                                                                |> submit
                                    }

                                // #1143: an edit of a deleted file wins over the delete. The deleted item itself comes back
                                // with the edit's bytes, whatever its base, because the delete already discarded the version
                                // before it. It returns to the name it was deleted from when that name is free, and to the
                                // conflict-copy name, beside the item there, when it isn't. Its deleted folders come back first
                                // by the same rules (#1144, see planRestore), each as its own committed change under an
                                // operation derived from this edit and the delete it undoes; the edit is then decided again
                                // from the new state. Every check, for the folders and the file together, runs before the
                                // first write and before the upload is read, so a refused restore brings nothing back and
                                // writes no content location.
                                let restore (deleted: LibraryItemDto) namespacePrecondition uploadSessionId =
                                    task {
                                        let last = deleted.Tombstone.Value.LastNamespace

                                        if Option.isSome namespacePrecondition then
                                            // The precondition names a placement the deleted item no longer has.
                                            let! receipt = reject repositoryId operationId requestHash RejectionReason.NamespaceChanged control.Catalog
                                            return Ok receipt
                                        else
                                            match! planRestore repositoryId control.Catalog operationId last.Parent with
                                            | None ->
                                                let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                                return Ok receipt
                                            | Some (parent, parentPath, folders) ->
                                                let! recorded, occupant = readOccupant repositoryId parent last.Name

                                                let! name, nameRecorded, conflict =
                                                    task {
                                                        match occupant with
                                                        | None -> return last.Name, recorded, None
                                                        | Some occupantId ->
                                                            let! conflictName, conflictRecorded =
                                                                chooseConflictSlot repositoryId parent parentPath last.Name operationId

                                                            return
                                                                conflictName,
                                                                conflictRecorded,
                                                                Some { OriginalItemId = occupantId; BaseContentVersionId = None; BaseContentRevision = None }
                                                    }

                                                let placement =
                                                    (folders |> List.map (fun folder -> folder.Path))
                                                    @ [ parentPath + "/" + name ]
                                                    |> List.tryPick (LibraryDecision.placementRejection control.Catalog)

                                                // The slots the whole restore adds, counted together so it can't stop part way
                                                // for capacity.
                                                let addedSlots =
                                                    (folders
                                                     |> List.filter (fun folder -> not folder.Recorded)
                                                     |> List.length)
                                                    + (if nameRecorded then 0 else 1)

                                                // Every folder's restore operation is checked, not only the next one's, and
                                                // before any other refusal, so a taken one refuses the edit before anything
                                                // is written, a rejection receipt included.
                                                let restoreOperationIds =
                                                    folders
                                                    |> List.map (fun folder -> folder.Folder)
                                                    |> restoreOperationIdsOf

                                                let! restoreTaken = anyReceipt repositoryId restoreOperationIds

                                                match placement with
                                                | _ when restoreTaken -> return Error RejectionReason.OperationIdentityMismatch
                                                | Some reason ->
                                                    let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                                    return Ok receipt
                                                | None when
                                                    LibraryDecision.exceedsRecordCapacity
                                                        control.ItemRecordCount
                                                        (control.SlotRecordCount + max 0 (addedSlots - 1))
                                                        false
                                                        (addedSlots > 0)
                                                    ->
                                                    return Error "The Library current-slot capacity has been reached."
                                                | None ->
                                                    let! upload = admitUpload uploadSessionId

                                                    match upload with
                                                    | Error reason ->
                                                        let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                                        return Ok receipt
                                                    | Ok location when not folders.IsEmpty ->
                                                        let folder = folders.Head

                                                        return!
                                                            restoreFolderThenDecideAgain
                                                                folder.Folder
                                                                folder.Parent
                                                                folder.Name
                                                                folder.Recorded
                                                                folder.Conflict
                                                                restoreOperationIds.Head
                                                                (Some location)
                                                    | Ok location ->
                                                        let item =
                                                            { deleted with
                                                                LastChangeCursor = publicCursor
                                                                Namespace =
                                                                    Some
                                                                        {
                                                                            Parent = parent
                                                                            Name = name
                                                                            NamespaceVersion =
                                                                                LibraryDecision.deterministicGuid repositoryId operationId "namespace"
                                                                        }
                                                                Content = Some location.Content
                                                                ContentRevision = Some publicCursor
                                                                Tombstone = None
                                                            }

                                                        let change =
                                                            acceptedChange
                                                                operationId
                                                                ChangeKind.UpdateContent
                                                                now
                                                                principalId
                                                                control.Catalog.Version
                                                                item
                                                                conflict

                                                        return!
                                                            acceptedRecord cursor requestHash correlationId change None false (not nameRecorded)
                                                            |> submit
                                    }

                                match command with
                                | LibraryChangeCommand.CreateFile (_, _, parent, name, uploadSessionId) ->
                                    return! create ItemKind.File ChangeKind.CreateFile parent name (Some uploadSessionId)

                                | LibraryChangeCommand.CreateDirectory (_, _, parent, name) ->
                                    return! create ItemKind.Directory ChangeKind.CreateDirectory parent name None

                                | LibraryChangeCommand.UpdateContent (_, _, itemId, namespacePrecondition, contentPrecondition, uploadSessionId) ->
                                    match! readItem repositoryId itemId with
                                    | None ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemMissing control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when
                                        current.Item.Tombstone.IsSome
                                        && current.Item.ItemKind = ItemKind.File
                                        ->
                                        return! restore current.Item namespacePrecondition uploadSessionId
                                    | Some (current, _) when current.Item.Tombstone.IsSome ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when current.Item.ItemKind <> ItemKind.File ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.KindMismatch control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when
                                        namespacePrecondition
                                        |> Option.exists (fun expected -> not (namespaceMatches current.Item expected))
                                        ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.NamespaceChanged control.Catalog
                                        return Ok receipt
                                    | Some (current, _) ->
                                        match! resolveUpload repositoryId operationId principalId uploadSessionId correlationId with
                                        | Error reason ->
                                            let! receipt = reject repositoryId operationId requestHash reason control.Catalog
                                            return Ok receipt
                                        | Ok location when contentMatches current.Item contentPrecondition ->
                                            let item =
                                                { current.Item with
                                                    LastChangeCursor = publicCursor
                                                    Content = Some location.Content
                                                    ContentRevision = Some publicCursor
                                                }

                                            let change = acceptedChange operationId ChangeKind.UpdateContent now principalId control.Catalog.Version item None

                                            return!
                                                acceptedRecord cursor requestHash correlationId change current.Item.Namespace false false
                                                |> submit
                                        | Ok location ->
                                            let ns = current.Item.Namespace.Value
                                            let! parentPath = resolveParentPath repositoryId control.Catalog ns.Parent
                                            let! conflictName, conflictRecorded = chooseConflictSlot repositoryId ns.Parent parentPath ns.Name operationId
                                            let placement = LibraryDecision.placementRejection control.Catalog (parentPath + "/" + conflictName)
                                            let conflictItemId = LibraryDecision.deterministicGuid repositoryId operationId "conflict-item"

                                            let conflictNamespace =
                                                {
                                                    Parent = ns.Parent
                                                    Name = conflictName
                                                    NamespaceVersion = LibraryDecision.deterministicGuid repositoryId operationId "conflict-namespace"
                                                }

                                            let conflict =
                                                {
                                                    OriginalItemId = itemId
                                                    BaseContentVersionId = Some contentPrecondition.ExpectedContentVersionId
                                                    BaseContentRevision = Some contentPrecondition.ExpectedContentRevision
                                                }

                                            let item =
                                                {
                                                    ItemId = conflictItemId
                                                    ItemKind = ItemKind.File
                                                    LastChangeCursor = publicCursor
                                                    Namespace = Some conflictNamespace
                                                    Content = Some location.Content
                                                    ContentRevision = Some publicCursor
                                                    Tombstone = None
                                                }

                                            if placement.IsSome then
                                                let! receipt = reject repositoryId operationId requestHash placement.Value control.Catalog
                                                return Ok receipt
                                            elif
                                                LibraryDecision.exceedsRecordCapacity
                                                    control.ItemRecordCount
                                                    control.SlotRecordCount
                                                    true
                                                    (not conflictRecorded) then
                                                return Error "The Library current-record capacity has been reached."
                                            else
                                                let change =
                                                    acceptedChange
                                                        operationId
                                                        ChangeKind.UpdateContent
                                                        now
                                                        principalId
                                                        control.Catalog.Version
                                                        item
                                                        (Some conflict)

                                                return!
                                                    acceptedRecord cursor requestHash correlationId change None true (not conflictRecorded)
                                                    |> submit

                                | LibraryChangeCommand.Rename (_, _, itemId, namespacePrecondition, newName) ->
                                    match! readItem repositoryId itemId with
                                    | None ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemMissing control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when current.Item.Tombstone.IsSome ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when not (namespaceMatches current.Item namespacePrecondition) ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.NamespaceChanged control.Catalog
                                        return Ok receipt
                                    | Some (current, _) ->
                                        let prior = current.Item.Namespace.Value
                                        let normalizedName = LibraryDecision.normalizeName newName
                                        let! destinationRecorded, destinationOccupant = readOccupant repositoryId prior.Parent normalizedName
                                        let! parentPath = resolveParentPath repositoryId control.Catalog prior.Parent

                                        // A renamed directory changes the path of every live item under it.
                                        let! placement =
                                            task {
                                                if current.Item.ItemKind = ItemKind.Directory then
                                                    do! ensureCommittedVisible repositoryId control
                                                    let! items = LibraryQueries.readCurrentItems services repositoryId CancellationToken.None

                                                    return LibraryDecision.subtreeRejection control.Catalog parentPath itemId normalizedName items
                                                else
                                                    return LibraryDecision.placementRejection control.Catalog (parentPath + "/" + normalizedName)
                                            }

                                        if destinationOccupant.IsSome then
                                            let! receipt = reject repositoryId operationId requestHash RejectionReason.SlotOccupied control.Catalog
                                            return Ok receipt
                                        elif placement.IsSome then
                                            let! receipt = reject repositoryId operationId requestHash placement.Value control.Catalog
                                            return Ok receipt
                                        elif
                                            LibraryDecision.exceedsRecordCapacity
                                                control.ItemRecordCount
                                                control.SlotRecordCount
                                                false
                                                (not destinationRecorded) then
                                            return Error "The Library current-slot capacity has been reached."
                                        else
                                            let ns =
                                                {
                                                    Parent = prior.Parent
                                                    Name = normalizedName
                                                    NamespaceVersion = LibraryDecision.deterministicGuid repositoryId operationId "namespace"
                                                }

                                            let item = { current.Item with LastChangeCursor = publicCursor; Namespace = Some ns }
                                            let change = acceptedChange operationId ChangeKind.Rename now principalId control.Catalog.Version item None

                                            return!
                                                acceptedRecord cursor requestHash correlationId change (Some prior) false (not destinationRecorded)
                                                |> submit

                                | LibraryChangeCommand.Move (_, _, itemId, namespacePrecondition, submittedParent) ->
                                    let destinationParent = canonicalParent control.Catalog submittedParent

                                    // #1687: a move doesn't bring a deleted destination back.
                                    let! destinationWasDeleted = isDeletedFolder repositoryId destinationParent

                                    match! readItem repositoryId itemId with
                                    | None ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemMissing control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when current.Item.Tombstone.IsSome ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when not (namespaceMatches current.Item namespacePrecondition) ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.NamespaceChanged control.Catalog
                                        return Ok receipt
                                    | Some _ when destinationWasDeleted ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                        return Ok receipt
                                    | Some (current, _) ->
                                        let prior = current.Item.Namespace.Value

                                        let! cycle =
                                            if current.Item.ItemKind = ItemKind.Directory then
                                                wouldCreateCycle repositoryId itemId destinationParent
                                            else
                                                Task.FromResult false

                                        let! parentPath = resolveParentPath repositoryId control.Catalog destinationParent
                                        let! destinationRecorded, destinationOccupant = readOccupant repositoryId destinationParent prior.Name

                                        // A moved directory changes the path of every live item under it.
                                        let! placement =
                                            task {
                                                if current.Item.ItemKind = ItemKind.Directory then
                                                    do! ensureCommittedVisible repositoryId control
                                                    let! items = LibraryQueries.readCurrentItems services repositoryId CancellationToken.None

                                                    return LibraryDecision.subtreeRejection control.Catalog parentPath itemId prior.Name items
                                                else
                                                    return LibraryDecision.placementRejection control.Catalog (parentPath + "/" + prior.Name)
                                            }

                                        if cycle then
                                            return Error "A Library directory cannot move below itself."
                                        elif destinationOccupant.IsSome then
                                            let! receipt = reject repositoryId operationId requestHash RejectionReason.SlotOccupied control.Catalog
                                            return Ok receipt
                                        elif placement.IsSome then
                                            let! receipt = reject repositoryId operationId requestHash placement.Value control.Catalog
                                            return Ok receipt
                                        elif
                                            LibraryDecision.exceedsRecordCapacity
                                                control.ItemRecordCount
                                                control.SlotRecordCount
                                                false
                                                (not destinationRecorded) then
                                            return Error "The Library current-slot capacity has been reached."
                                        else
                                            let ns =
                                                {
                                                    Parent = destinationParent
                                                    Name = prior.Name
                                                    NamespaceVersion = LibraryDecision.deterministicGuid repositoryId operationId "namespace"
                                                }

                                            let item = { current.Item with LastChangeCursor = publicCursor; Namespace = Some ns }
                                            let change = acceptedChange operationId ChangeKind.Move now principalId control.Catalog.Version item None

                                            return!
                                                acceptedRecord cursor requestHash correlationId change (Some prior) false (not destinationRecorded)
                                                |> submit

                                | LibraryChangeCommand.Delete (_, _, itemId, namespacePrecondition, contentPrecondition) ->
                                    match! readItem repositoryId itemId with
                                    | None ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemMissing control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when current.Item.Tombstone.IsSome ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ItemTombstoned control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when not (namespaceMatches current.Item namespacePrecondition) ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.NamespaceChanged control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when
                                        current.Item.ItemKind = ItemKind.File
                                        && (contentPrecondition.IsNone
                                            || not (contentMatches current.Item contentPrecondition.Value))
                                        ->
                                        let! receipt = reject repositoryId operationId requestHash RejectionReason.ContentChanged control.Catalog
                                        return Ok receipt
                                    | Some (current, _) when current.Item.ItemKind = ItemKind.Directory ->
                                        let parent = { Kind = "item"; LibraryPath = None; ItemId = Some itemId }
                                        do! ensureCommittedVisible repositoryId control
                                        let! hasChildren = LibraryQueries.hasLiveChildren services repositoryId parent CancellationToken.None

                                        if hasChildren then
                                            let! receipt = reject repositoryId operationId requestHash RejectionReason.DirectoryNotEmpty control.Catalog
                                            return Ok receipt
                                        else
                                            let prior = current.Item.Namespace.Value

                                            let tombstone =
                                                {
                                                    DeletedAt = now
                                                    DeletedBy = principalId
                                                    DeleteCursor = publicCursor
                                                    LastNamespace = prior
                                                    LastContentVersionId = None
                                                }

                                            let item =
                                                { current.Item with
                                                    LastChangeCursor = publicCursor
                                                    Namespace = None
                                                    Content = None
                                                    ContentRevision = None
                                                    Tombstone = Some tombstone
                                                }

                                            let change = acceptedChange operationId ChangeKind.Delete now principalId control.Catalog.Version item None

                                            return!
                                                acceptedRecord cursor requestHash correlationId change (Some prior) false false
                                                |> submit
                                    | Some (current, _) ->
                                        let prior = current.Item.Namespace.Value

                                        let priorContent =
                                            current.Item.Content
                                            |> Option.map (fun content -> content.ContentVersionId)

                                        let tombstone =
                                            {
                                                DeletedAt = now
                                                DeletedBy = principalId
                                                DeleteCursor = publicCursor
                                                LastNamespace = prior
                                                LastContentVersionId = priorContent
                                            }

                                        let item =
                                            { current.Item with
                                                LastChangeCursor = publicCursor
                                                Namespace = None
                                                Content = None
                                                ContentRevision = None
                                                Tombstone = Some tombstone
                                            }

                                        let change = acceptedChange operationId ChangeKind.Delete now principalId control.Catalog.Version item None

                                        return!
                                            acceptedRecord cursor requestHash correlationId change (Some prior) false false
                                            |> submit
            }

        member this.GetAcceptedChange contentRevision _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                let! control, _ = currentControl repositoryId

                match LibraryTokens.tryCursor libraryTokenKey repositoryId contentRevision with
                | Some cursor when cursor <= control.CommittedCursor ->
                    match! readChange repositoryId cursor with
                    | Some (record, _) -> return Some record.Change
                    | None -> return None
                | _ -> return None
            }

        member this.StartBootstrap pageSize _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                let! control, _ = currentControl repositoryId

                do! ensureCommittedVisible repositoryId control

                let! bootstrapId, manifest = buildBaseline repositoryId control
                let size = boundedPageSize pageSize

                let total =
                    manifest.Shards
                    |> Array.sumBy (fun shard -> shard.ItemCount)

                let! items = readBaselinePage repositoryId bootstrapId manifest 0 size
                let nextOffset = items.Length

                let expires =
                    SystemClock
                        .Instance
                        .GetCurrentInstant()
                        .Plus(Duration.FromMinutes 15L)
                        .ToUnixTimeSeconds()

                return
                    {
                        BootstrapId = bootstrapId
                        BoundaryCursor = LibraryTokens.cursor libraryTokenKey repositoryId manifest.BoundaryCursor
                        LibraryCatalog = manifest.Catalog
                        Items = items
                        NextPageToken =
                            if nextOffset < total then
                                Some(LibraryTokens.page libraryTokenKey "baseline" repositoryId (bootstrapId.ToString("D")) nextOffset expires)
                            else
                                None
                    }
            }

        member this.ContinueBootstrap bootstrapId pageToken pageSize _ =
            task {
                let repositoryId = this.GetPrimaryKey()

                let now =
                    SystemClock
                        .Instance
                        .GetCurrentInstant()
                        .ToUnixTimeSeconds()

                match LibraryTokens.tryPage libraryTokenKey "baseline" repositoryId now pageToken with
                | Some (tokenBaseline, offset) when tokenBaseline = bootstrapId.ToString("D") ->
                    match! readBaselineManifest repositoryId bootstrapId with
                    | None -> return None
                    | Some (manifest, _) ->
                        let size = boundedPageSize pageSize

                        let total =
                            manifest.Shards
                            |> Array.sumBy (fun shard -> shard.ItemCount)

                        let! items = readBaselinePage repositoryId bootstrapId manifest offset size
                        let nextOffset = offset + items.Length

                        let expires =
                            SystemClock
                                .Instance
                                .GetCurrentInstant()
                                .Plus(Duration.FromMinutes 15L)
                                .ToUnixTimeSeconds()

                        return
                            Some
                                {
                                    BootstrapId = bootstrapId
                                    BoundaryCursor = LibraryTokens.cursor libraryTokenKey repositoryId manifest.BoundaryCursor
                                    LibraryCatalog = manifest.Catalog
                                    Items = items
                                    NextPageToken =
                                        if nextOffset < total then
                                            Some(LibraryTokens.page libraryTokenKey "baseline" repositoryId (bootstrapId.ToString("D")) nextOffset expires)
                                        else
                                            None
                                }
                | _ -> return None
            }

        member this.GetChanges afterCursor pageSize _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                let! control, _ = currentControl repositoryId

                // The journal is permanent, so every page starts at the caller's cursor and runs toward the committed
                // cursor. There's no continuation to expire and no window to fall out of.
                match LibraryTokens.tryCursor libraryTokenKey repositoryId afterCursor with
                | None -> return Error LibraryCursorError.NotIssuedHere
                | Some position when position > control.CommittedCursor -> return Error LibraryCursorError.AheadOfServer
                | Some position ->
                    let boundary = control.CommittedCursor
                    let size = boundedPageSize pageSize
                    let! records = LibraryQueries.readChanges services repositoryId position boundary (size + 1) CancellationToken.None
                    let selected, lastPosition, hasMore = LibraryQueries.changePageWindow position boundary size records

                    return
                        Ok
                            {
                                Changes =
                                    selected
                                    |> Array.map (fun record -> record.Change)
                                LastCursor = LibraryTokens.cursor libraryTokenKey repositoryId lastPosition
                                HasMore = hasMore
                            }
            }

        member this.GetContentLocation contentVersionId _ =
            task {
                match! readContent (this.GetPrimaryKey()) contentVersionId with
                | Some (value, _) -> return Some value
                | None -> return None
            }

        member this.Repair _ =
            task {
                let repositoryId = this.GetPrimaryKey()
                do! repairPending repositoryId
            }
            :> Task
