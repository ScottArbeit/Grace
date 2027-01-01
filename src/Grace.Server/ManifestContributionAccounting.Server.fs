namespace Grace.Server

open Grace.Actors
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.RepositoryContentCounter
open Microsoft.Azure.Cosmos
open NodaTime
open System
open System.Collections.Generic
open System.Net
open System.Threading
open System.Threading.Tasks

/// Coordinates durable background manifest contribution accounting from persisted Reference events.
module ManifestContributionAccounting =

    /// Stores the provider-neutral exact relationship key in the existing Cosmos container. The Cosmos serializer
    /// fills only public properties, and F# makes an internal type's members internal, so this type stays public.
    type ExactRelationshipDocument() =
        member val public id = String.Empty with get, set
        member val public PartitionKey = String.Empty with get, set

    /// Addresses one edge within its canonical relationship partition.
    let private relationshipKey (scope: string) (id: string) =
        PartitionKeyBuilder()
            .Add(scope)
            .Add("ExactRelationship")
            .Add(id)
            .Build()

    /// Creates the exact JSON property names required by the shared Cosmos container.
    let internal createExactRelationshipWriteDocument itemId partitionKey =
        let document = Dictionary<string, obj>()
        document["id"] <- itemId
        document["PartitionKey"] <- partitionKey
        document["PartitionKey2"] <- "ExactRelationship"
        document["PartitionKey3"] <- itemId
        document

    /// Implements conflict-safe exact relationship operations in the existing Grace Cosmos container.
    type CosmosExactRelationshipStore(container: Container) =

        /// Resolves the canonical provider-neutral key or rejects the invalid relationship.
        let key relationship =
            match ExactRelationshipKey.create relationship with
            | Ok key -> key
            | Error error -> invalidArg (nameof relationship) error

        interface IExactRelationshipStore with
            member _.EnsurePresentAsync(relationship, cancellationToken) =
                task {
                    let key = key relationship
                    let document = createExactRelationshipWriteDocument key.ItemId key.PartitionKey

                    try
                        let! _ = container.CreateItemAsync(document, relationshipKey key.PartitionKey key.ItemId, cancellationToken = cancellationToken)

                        ManifestContributionTelemetry.recordRelationship ManifestContributionRelationshipOperation.EnsurePresent relationship "changed"

                        return ExactRelationshipWriteOutcome.Changed
                    with
                    | :? CosmosException as ex when ex.StatusCode = HttpStatusCode.Conflict ->
                        ManifestContributionTelemetry.recordRelationship
                            ManifestContributionRelationshipOperation.EnsurePresent
                            relationship
                            "already_converged"

                        return ExactRelationshipWriteOutcome.AlreadyConverged
                }

            member _.EnsureAbsentAsync(relationship, cancellationToken) =
                task {
                    let key = key relationship

                    try
                        let! _ =
                            container.DeleteItemAsync<ExactRelationshipDocument>(
                                key.ItemId,
                                relationshipKey key.PartitionKey key.ItemId,
                                cancellationToken = cancellationToken
                            )

                        ManifestContributionTelemetry.recordRelationship ManifestContributionRelationshipOperation.EnsureAbsent relationship "changed"

                        return ExactRelationshipWriteOutcome.Changed
                    with
                    | :? CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound ->
                        ManifestContributionTelemetry.recordRelationship ManifestContributionRelationshipOperation.EnsureAbsent relationship "already_converged"

                        return ExactRelationshipWriteOutcome.AlreadyConverged
                }

            member _.EnumerateAsync(partition, bound, continuationToken, cancellationToken) =
                task {
                    let partitionKey =
                        match ExactRelationshipKey.createPartitionKey partition with
                        | Ok partitionKey -> partitionKey
                        | Error error -> invalidArg (nameof partition) error

                    let maximumCount = ExactRelationshipReadBound.value bound

                    let requestOptions = QueryRequestOptions(MaxItemCount = Nullable maximumCount)

                    use iterator =
                        container.GetItemQueryIterator<ExactRelationshipDocument>(
                            QueryDefinition("SELECT c.id, c.PartitionKey FROM c WHERE c.PartitionKey = @scope AND c.PartitionKey2 = @type")
                                .WithParameter("@scope", partitionKey)
                                .WithParameter("@type", "ExactRelationship"),
                            continuationToken |> Option.toObj,
                            requestOptions
                        )

                    if not iterator.HasMoreResults then
                        return { Relationships = Array.empty; ContinuationToken = None }
                    else
                        let! response = iterator.ReadNextAsync(cancellationToken)

                        // Every row must parse. A dropped row would read as "nothing points here", and reclaim
                        // would proceed, so an unreadable row fails the whole page instead.
                        let relationships =
                            response
                            |> Seq.map (fun document ->
                                match ExactRelationshipKey.tryParse { PartitionKey = document.PartitionKey; ItemId = document.id } with
                                | Ok relationship -> relationship
                                | Error error -> invalidOp $"Exact relationship enumeration returned an unreadable row: {error}")
                            |> Seq.toArray
                            |> Array.truncate maximumCount

                        return
                            {
                                Relationships = relationships
                                ContinuationToken =
                                    if String.IsNullOrWhiteSpace response.ContinuationToken then
                                        None
                                    else
                                        Some response.ContinuationToken
                            }
                }

            member _.VerifyAsync(relationship, cancellationToken) =
                task {
                    let key = key relationship

                    try
                        let! _ =
                            container.ReadItemAsync<ExactRelationshipDocument>(
                                key.ItemId,
                                relationshipKey key.PartitionKey key.ItemId,
                                cancellationToken = cancellationToken
                            )

                        ManifestContributionTelemetry.recordRelationship ManifestContributionRelationshipOperation.Verify relationship "present"

                        return ExactRelationshipPresence.Present
                    with
                    | :? CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound ->
                        ManifestContributionTelemetry.recordRelationship ManifestContributionRelationshipOperation.Verify relationship "absent"

                        return ExactRelationshipPresence.Absent
                }

    /// Provides current actor reads and exact mutation effects to the provider-neutral convergence loop.
    type ManifestContributionAccountingDependencies =
        {
            GetReference: RepositoryId -> ReferenceId -> CorrelationId -> Task<ReferenceDto>
            GetDirectoryVersion: RepositoryId -> DirectoryVersionId -> CorrelationId -> Task<DirectoryVersionDto>
            /// None means the parent no longer accepts writes. Invoke the callback only after every write succeeds.
            BeginGroup: RepositoryId -> DirectoryVersionId -> ExactRelationshipKey array -> CorrelationId -> Task<(int * (unit -> Task)) option>
            /// Reads whether a DirectoryVersion still exists in the Repository without DeletedAt, without copying its contents.
            AcceptsOutgoingEdges: RepositoryId -> DirectoryVersionId -> CorrelationId -> Task<bool>
            ExactRelationships: IExactRelationshipStore
            EnsureAutomaticPhysicalDeletionReminder: RepositoryId -> ReferenceId -> CorrelationId -> CancellationToken -> Task
            EnsureDirectoryVersionManifest: DirectoryVersionManifestRelationship -> FileManifest -> EventMetadata -> CancellationToken -> Task
            /// Requests the existing root reclaim, under its stable reminder id, for a Reference that is gone.
            ScheduleRootReclaim: RepositoryId -> ReferenceId -> DirectoryVersionId -> OwnerId -> OrganizationId -> CorrelationId -> Task
        }

    /// A failed presence read has no pending write and must not hold the group open.
    let private whenManifestAbsent (presence: Task<ExactRelationshipPresence>) alreadyPresent (write: unit -> Task<'T>) =
        task {
            match! presence with
            | ExactRelationshipPresence.Present -> return alreadyPresent
            | ExactRelationshipPresence.Absent -> return! write ()
        }

    /// Runs contribution effects before recording the exact relationship so an unknown counter outcome remains repairable.
    let ensureDirectoryVersionManifestWith
        (verify: ExactRelationship -> CancellationToken -> Task<ExactRelationshipPresence>)
        (applyContribution: unit -> Task)
        (ensurePresent: ExactRelationship -> CancellationToken -> Task<ExactRelationshipWriteOutcome>)
        relationship
        cancellationToken
        =
        whenManifestAbsent (verify relationship cancellationToken) ExactRelationshipWriteOutcome.AlreadyConverged (fun () ->
            task {
                do! applyContribution ()
                return! ensurePresent relationship cancellationToken
            })

    /// Returns the direct finalized manifests currently recorded by one DirectoryVersion actor snapshot.
    let private directManifests correlationId (directoryVersionDto: DirectoryVersionDto) =
        match DirectoryVersion.getManifestReferencesForSaveBoundary directoryVersionDto.DirectoryVersion correlationId with
        | Ok manifests ->
            manifests
            |> Seq.map (fun reference -> reference.Manifest)
            |> Seq.distinctBy (fun manifest -> manifest.StoragePoolId, manifest.ManifestAddress)
            |> Seq.toArray
        | Error graceError -> invalidOp graceError.Error

    /// Limits how many children of one folder a delivery links at once. Up to four deliveries run at a time, and these are
    /// small network calls, so the limit doesn't follow the processor count.
    [<Literal>]
    let private MaximumConcurrentChildLinks = 8

    /// Child writes run concurrently. A failed read elsewhere in the traversal cannot make this group's
    /// already acknowledged writes uncertain.
    type private AccountingWrites(finish: unit -> Task) =
        let mutable outstanding = 0

        /// Keep the admission if the caller lost the answer to this mutation.
        member _.Run(write: unit -> Task) =
            task {
                Interlocked.Increment(&outstanding) |> ignore
                do! write ()
                Interlocked.Decrement(&outstanding) |> ignore
            }

        /// All concurrent child tasks have joined, including on the error path.
        member _.Finish() = if outstanding = 0 then finish () else Task.CompletedTask

    /// Represents one bounded iterative step while converging a retained DirectoryVersion DAG.
    type private DirectoryTraversalStep =
        | VisitDirectory of directoryVersionId: DirectoryVersionId
        | AccountGroup of DirectoryVersionId * FileManifest array * DirectoryVersionId array
        | FinishGroup of AccountingWrites
        | ConvergeParentChild of parentDirectoryVersionId: DirectoryVersionId * childDirectoryVersionId: DirectoryVersionId * writes: AccountingWrites

    /// On a failed traversal, release the unaffected ancestors. Keep groups with unanswered writes.
    let private finishOpenGroups (pending: Stack<DirectoryTraversalStep>) =
        { new IAsyncDisposable with
            member _.DisposeAsync() =
                let completions =
                    pending
                    |> Seq.choose (function
                        | FinishGroup writes -> Some(writes.Finish())
                        | _ -> None)

                ValueTask(Task.WhenAll completions)
        }

    /// Use the same order as physical deletion, including the group that straddles files and children.
    let private groupKeys repositoryId parentId (manifests: FileManifest array) children =
        [|
            for manifest in manifests do
                yield
                    ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = repositoryId
                            DirectoryVersionId = parentId
                            StoragePoolId = manifest.StoragePoolId
                            ManifestAddress = manifest.ManifestAddress
                        }
            for childId in children do
                yield ExactRelationship.ParentChild { RepositoryId = repositoryId; ParentDirectoryVersionId = parentId; ChildDirectoryVersionId = childId }
        |]
        |> Array.map (fun relationship ->
            match ExactRelationshipKey.create relationship with
            | Ok key -> key
            | Error error -> invalidOp error)

    /// Only an acknowledged registration permits a write. A failed completion must leave its outcome to storage.
    let beginAccountingGroup (actor: IDirectoryVersionActor) repositoryId keys correlationId =
        task {
            let! id = actor.BeginAccountingGroup repositoryId keys correlationId

            return
                id
                |> Option.map (fun (groupId, count) -> count, fun () -> actor.CompleteAccountingGroup groupId)
        }

    /// Confirms a Reference actor read is the same Reference with the same root named by this delivery.
    let private isSameReference repositoryId referenceId rootDirectoryVersionId (currentReference: ReferenceDto) =
        currentReference.ReferenceId = referenceId
        && currentReference.RepositoryId = repositoryId
        && currentReference.DirectoryId = rootDirectoryVersionId

    /// Confirms the Reference actor still retains the same root named by this delivery. A logically deleted Reference
    /// is still retained until its physical deletion, which releases what this accounting adds, so it counts too.
    let private isCurrentRetainedReference
        (dependencies: ManifestContributionAccountingDependencies)
        repositoryId
        referenceId
        rootDirectoryVersionId
        correlationId
        =
        task {
            let! currentReference = dependencies.GetReference repositoryId referenceId correlationId
            return isSameReference repositoryId referenceId rootDirectoryVersionId currentReference
        }

    /// Confirms a DirectoryVersion actor read belongs to the requested immutable repository node.
    let private isCurrentDirectoryVersion repositoryId directoryVersionId (directoryVersionDto: DirectoryVersionDto) =
        directoryVersionDto.DirectoryVersion.RepositoryId = repositoryId
        && directoryVersionDto.DirectoryVersion.DirectoryVersionId = directoryVersionId

    /// Confirms a DirectoryVersion read may gain edges out of it: physical deletion hasn't set its DeletedAt. Deletion
    /// sets it before removing those edges over several deliveries, and an edge written after deletion checked it would
    /// outlast the deletion and keep its storage counted.
    let private acceptsOutgoingEdges repositoryId directoryVersionId (directoryVersionDto: DirectoryVersionDto) =
        isCurrentDirectoryVersion repositoryId directoryVersionId directoryVersionDto
        && directoryVersionDto.DeletedAt.IsNone

    /// Confirms the current immutable parent still directly names the candidate child and may gain the link to it.
    let private isCurrentDirectChild repositoryId parentDirectoryVersionId childDirectoryVersionId (parentDto: DirectoryVersionDto) =
        acceptsOutgoingEdges repositoryId parentDirectoryVersionId parentDto
        && parentDto.DirectoryVersion.Directories.Contains childDirectoryVersionId

    /// Brings one Reference-root edge into line with a Reference read taken after the edge last changed, and returns
    /// whether that Reference is still retained. Accounting's earlier read can see a Reference that physical deletion
    /// removes before the edge write lands, which would leave the edge counting a deleted Reference's tree (#1401), so
    /// the edge of a Reference that is gone is removed. A Reference re-created under the same id and root between a read
    /// and that removal gets its edge back. Every change is followed by a fresh read, so this repeats only while the
    /// Reference itself keeps changing. A failed read or write throws, which leaves the delivery unacknowledged.
    let private settleReferenceRootAsync
        (dependencies: ManifestContributionAccountingDependencies)
        relationship
        (isRetained: unit -> Task<bool>)
        edgePresent
        (cancellationToken: CancellationToken)
        =
        task {
            let! firstRetained = isRetained ()
            let mutable retained = firstRetained
            let mutable present = edgePresent

            while retained <> present do
                cancellationToken.ThrowIfCancellationRequested()

                if retained then
                    let! _ = dependencies.ExactRelationships.EnsurePresentAsync(relationship, cancellationToken)
                    ()
                else
                    // The store answers only once the edge is absent, whether this call or an earlier one removed it.
                    let! _ = dependencies.ExactRelationships.EnsureAbsentAsync(relationship, cancellationToken)
                    ()

                present <- retained
                let! nextRetained = isRetained ()
                retained <- nextRetained

            return retained
        }

    /// Reconciles one Reference Created event from fresh actor state before converging its independent lifecycle effect.
    let handleReferenceCreatedWith (dependencies: ManifestContributionAccountingDependencies) cancellationToken (referenceEvent: ReferenceEvent) =
        task {
            match referenceEvent.Event with
            | ReferenceEventType.Created (eventReferenceId, eventOwnerId, eventOrganizationId, eventRepositoryId, _, eventDirectoryVersionId, _, _, _, _, _, _) ->
                let correlationId = referenceEvent.Metadata.CorrelationId
                let! currentReference = dependencies.GetReference eventRepositoryId eventReferenceId correlationId

                if currentReference.ReferenceId = eventReferenceId
                   && currentReference.RepositoryId = eventRepositoryId
                   && currentReference.DirectoryId
                      <> DirectoryVersionId.Empty then
                    let referenceRoot =
                        ExactRelationship.ReferenceRoot
                            {
                                RepositoryId = currentReference.RepositoryId
                                RootDirectoryVersionId = currentReference.DirectoryId
                                ReferenceId = currentReference.ReferenceId
                            }

                    let isRetained () =
                        isCurrentRetainedReference
                            dependencies
                            currentReference.RepositoryId
                            currentReference.ReferenceId
                            currentReference.DirectoryId
                            correlationId

                    let! edgePresent =
                        task {
                            match! dependencies.ExactRelationships.VerifyAsync(referenceRoot, cancellationToken) with
                            | ExactRelationshipPresence.Present -> return true
                            | ExactRelationshipPresence.Absent ->
                                let! stillRetained = isRetained ()

                                if stillRetained then
                                    let! _ = dependencies.ExactRelationships.EnsurePresentAsync(referenceRoot, cancellationToken)
                                    return true
                                else
                                    return false
                        }

                    // Physical deletion removes the edge only after this read, so a Reference seen here after the edge
                    // landed releases its own edge when it is deleted.
                    let! retained = settleReferenceRootAsync dependencies referenceRoot isRetained edgePresent cancellationToken

                    if not retained then
                        // The deletion's reclaim may already have found this edge and kept the root, so ask again.
                        do!
                            dependencies.ScheduleRootReclaim
                                currentReference.RepositoryId
                                currentReference.ReferenceId
                                currentReference.DirectoryId
                                currentReference.OwnerId
                                currentReference.OrganizationId
                                correlationId
                    else
                        /// Links a parent to a child whose contents an incoming edge shows are already recorded. Returns true for a
                        /// child with no incoming edge, which must be visited before it is linked.
                        let linkConvergedChild (writes: AccountingWrites) parentDirectoryVersionId childDirectoryVersionId =
                            task {
                                let! referenceStillRetained = isRetained ()
                                let! currentParent = dependencies.GetDirectoryVersion currentReference.RepositoryId parentDirectoryVersionId correlationId

                                if
                                    not referenceStillRetained
                                    || not (isCurrentDirectChild currentReference.RepositoryId parentDirectoryVersionId childDirectoryVersionId currentParent)
                                then
                                    return false
                                else
                                    let relationship =
                                        ExactRelationship.ParentChild
                                            {
                                                RepositoryId = currentReference.RepositoryId
                                                ParentDirectoryVersionId = parentDirectoryVersionId
                                                ChildDirectoryVersionId = childDirectoryVersionId
                                            }

                                    match! dependencies.ExactRelationships.VerifyAsync(relationship, cancellationToken) with
                                    | ExactRelationshipPresence.Present -> return false
                                    | ExactRelationshipPresence.Absent ->
                                        let! incoming =
                                            Grace.Actors.DirectoryVersion.readIncomingRelationship
                                                dependencies.ExactRelationships
                                                currentReference.RepositoryId
                                                childDirectoryVersionId
                                                cancellationToken

                                        if incoming.Length = 0 then
                                            return true
                                        else
                                            let! latestReferenceStillRetained = isRetained ()

                                            let! latestParent =
                                                dependencies.GetDirectoryVersion currentReference.RepositoryId parentDirectoryVersionId correlationId

                                            let! latestChild =
                                                dependencies.GetDirectoryVersion currentReference.RepositoryId childDirectoryVersionId correlationId

                                            if
                                                latestReferenceStillRetained
                                                && isCurrentDirectChild
                                                    currentReference.RepositoryId
                                                    parentDirectoryVersionId
                                                    childDirectoryVersionId
                                                    latestParent
                                                && isCurrentDirectoryVersion currentReference.RepositoryId childDirectoryVersionId latestChild
                                            then
                                                do!
                                                    writes.Run(fun () ->
                                                        dependencies.ExactRelationships.EnsurePresentAsync(relationship, cancellationToken) :> Task)

                                            return false
                            }

                        let pending = Stack<DirectoryTraversalStep>()
                        use cleanup = finishOpenGroups pending
                        pending.Push(VisitDirectory currentReference.DirectoryId)

                        while pending.Count > 0 do
                            cancellationToken.ThrowIfCancellationRequested()

                            match pending.Pop() with
                            | VisitDirectory directoryVersionId ->
                                let! candidateState = dependencies.GetDirectoryVersion currentReference.RepositoryId directoryVersionId correlationId

                                if isCurrentDirectoryVersion currentReference.RepositoryId directoryVersionId candidateState then
                                    let manifests = directManifests correlationId candidateState
                                    let children = candidateState.DirectoryVersion.Directories |> Seq.distinct |> Seq.toArray
                                    let total = manifests.Length + children.Length

                                    for index in (total + 99) / 100 - 1 .. -1 .. 0 do
                                        let first = index * 100
                                        let last = min total (first + 100)
                                        let files = manifests[min first manifests.Length .. min last manifests.Length - 1]
                                        let links = children[max 0 (first - manifests.Length) .. last - manifests.Length - 1]
                                        pending.Push(AccountGroup(directoryVersionId, files, links))
                            | FinishGroup writes -> do! writes.Finish()
                            | AccountGroup(directoryVersionId, manifestCandidates, childCandidates) ->
                                let keys = groupKeys currentReference.RepositoryId directoryVersionId manifestCandidates childCandidates

                                match! dependencies.BeginGroup currentReference.RepositoryId directoryVersionId keys correlationId with
                                | None -> ()
                                | Some(count, finish) ->
                                    let files = min count manifestCandidates.Length
                                    let links = count - files

                                    if count < keys.Length then
                                        pending.Push(AccountGroup(directoryVersionId, manifestCandidates[files..], childCandidates[links..]))

                                    let childCandidates = childCandidates[.. links - 1]
                                    let writes = AccountingWrites finish
                                    pending.Push(FinishGroup writes)
                                    let mutable manifestIndex = 0

                                    while manifestIndex < files do
                                        cancellationToken.ThrowIfCancellationRequested()
                                        let manifest = manifestCandidates[manifestIndex]

                                        let! referenceStillRetained =
                                            isCurrentRetainedReference
                                                dependencies
                                                currentReference.RepositoryId
                                                currentReference.ReferenceId
                                                currentReference.DirectoryId
                                                correlationId

                                        let! acceptsEdges = dependencies.AcceptsOutgoingEdges currentReference.RepositoryId directoryVersionId correlationId

                                        if referenceStillRetained && acceptsEdges then
                                            let relationship =
                                                {
                                                    RepositoryId = currentReference.RepositoryId
                                                    StoragePoolId = manifest.StoragePoolId
                                                    ManifestAddress = manifest.ManifestAddress
                                                    DirectoryVersionId = directoryVersionId
                                                }

                                            let presence =
                                                dependencies.ExactRelationships.VerifyAsync(
                                                    ExactRelationship.DirectoryVersionManifest relationship,
                                                    cancellationToken
                                                )

                                            do!
                                                whenManifestAbsent presence () (fun () ->
                                                    task {
                                                        do!
                                                            writes.Run(fun () ->
                                                                dependencies.EnsureDirectoryVersionManifest
                                                                    relationship
                                                                    manifest
                                                                    referenceEvent.Metadata
                                                                    cancellationToken)
                                                    })

                                        manifestIndex <- manifestIndex + 1

                                    // Unchanged children are linked a few at a time. New ones are then visited one at a time,
                                    // in order, because a link may only follow everything below the child it points to.
                                    let isNewChild = Array.zeroCreate<bool> childCandidates.Length
                                    let options = ParallelOptions(MaxDegreeOfParallelism = MaximumConcurrentChildLinks, CancellationToken = cancellationToken)

                                    do!
                                        Parallel.ForEachAsync(
                                            Seq.indexed childCandidates,
                                            options,
                                            (fun (childIndex, childDirectoryVersionId) _ ->
                                                ValueTask(
                                                    task {
                                                        let! isNew = linkConvergedChild writes directoryVersionId childDirectoryVersionId
                                                        isNewChild[childIndex] <- isNew
                                                    }
                                                ))
                                        )

                                    for childIndex in childCandidates.Length - 1 .. -1 .. 0 do
                                        if isNewChild[childIndex] then
                                            pending.Push(ConvergeParentChild(directoryVersionId, childCandidates[childIndex], writes))
                                            pending.Push(VisitDirectory childCandidates[childIndex])
                            | ConvergeParentChild(parentDirectoryVersionId, childDirectoryVersionId, writes) ->
                                let! referenceStillRetained =
                                    isCurrentRetainedReference
                                        dependencies
                                        currentReference.RepositoryId
                                        currentReference.ReferenceId
                                        currentReference.DirectoryId
                                        correlationId

                                let! currentParent = dependencies.GetDirectoryVersion currentReference.RepositoryId parentDirectoryVersionId correlationId

                                let! currentChild = dependencies.GetDirectoryVersion currentReference.RepositoryId childDirectoryVersionId correlationId

                                if referenceStillRetained
                                   && isCurrentDirectChild currentReference.RepositoryId parentDirectoryVersionId childDirectoryVersionId currentParent
                                   && isCurrentDirectoryVersion currentReference.RepositoryId childDirectoryVersionId currentChild then
                                    let relationship =
                                        ExactRelationship.ParentChild
                                            {
                                                RepositoryId = currentReference.RepositoryId
                                                ParentDirectoryVersionId = parentDirectoryVersionId
                                                ChildDirectoryVersionId = childDirectoryVersionId
                                            }

                                    do! writes.Run(fun () -> dependencies.ExactRelationships.EnsurePresentAsync(relationship, cancellationToken) :> Task)

                        // Automatic expiry applies only to a Reference that isn't logically deleted; a deleted one already
                        // has its physical-deletion reminder.
                        let! latestReference = dependencies.GetReference currentReference.RepositoryId currentReference.ReferenceId correlationId

                        if isSameReference currentReference.RepositoryId currentReference.ReferenceId currentReference.DirectoryId latestReference
                           && latestReference.DeletedAt.IsNone then
                            do!
                                dependencies.EnsureAutomaticPhysicalDeletionReminder
                                    currentReference.RepositoryId
                                    currentReference.ReferenceId
                                    correlationId
                                    cancellationToken
                else
                // A delivery that finds its Reference gone may follow one that wrote this edge and was interrupted
                // before it could remove the edge or ask for reclaim. The event names that Reference's root, which
                // never changes, so remove that exact edge and ask for reclaim again. The stable reminder id makes a
                // repeat harmless, and a reclaim that finds the root still held or already cleared changes nothing.
                if eventDirectoryVersionId
                   <> DirectoryVersionId.Empty then
                    let referenceRoot =
                        ExactRelationship.ReferenceRoot
                            { RepositoryId = eventRepositoryId; RootDirectoryVersionId = eventDirectoryVersionId; ReferenceId = eventReferenceId }

                    let! edgePresent =
                        task {
                            match! dependencies.ExactRelationships.VerifyAsync(referenceRoot, cancellationToken) with
                            | ExactRelationshipPresence.Present -> return true
                            | ExactRelationshipPresence.Absent -> return false
                        }

                    let isRetained () = isCurrentRetainedReference dependencies eventRepositoryId eventReferenceId eventDirectoryVersionId correlationId

                    let! retained = settleReferenceRootAsync dependencies referenceRoot isRetained edgePresent cancellationToken

                    if not retained then
                        do!
                            dependencies.ScheduleRootReclaim
                                eventRepositoryId
                                eventReferenceId
                                eventDirectoryVersionId
                                eventOwnerId
                                eventOrganizationId
                                correlationId
            | _ -> ()
        }
        :> Task

    /// Builds the deterministic counter operation for one exact DirectoryVersion-manifest relationship.
    let internal directoryVersionManifestOperationId (relationship: DirectoryVersionManifestRelationship) =
        RepositoryContentCounterOperationId
            $"directory-version:{relationship.DirectoryVersionId:N}:{relationship.StoragePoolId}:{relationship.ManifestAddress}:add"

    /// Applies the durable repository counter and zero-to-one ContentBlock retention transition.
    let private applyManifestContribution (relationship: DirectoryVersionManifestRelationship) (manifest: FileManifest) (metadata: EventMetadata) =
        task {
            let counterActor =
                grainFactory.CreateActorProxyWithCorrelationId<IRepositoryContentCounterActor>(
                    RepositoryContentCounter.primaryKey relationship.RepositoryId relationship.StoragePoolId relationship.ManifestAddress,
                    metadata.CorrelationId
                )

            let counterCommand =
                RepositoryContentCounterCommand.AddReference(
                    directoryVersionManifestOperationId relationship,
                    relationship.RepositoryId,
                    relationship.StoragePoolId,
                    relationship.ManifestAddress,
                    manifest.Size
                )

            let ranges: ManifestContributionWorkflowRange array =
                manifest.Blocks
                |> Seq.distinctBy (fun block -> block.Address)
                |> Seq.map (fun block -> { StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = block.Address })
                |> Seq.toArray

            let workflowId =
                Reference.workflowOperationId
                    relationship.DirectoryVersionId
                    relationship.StoragePoolId
                    relationship.ManifestAddress
                    ManifestContributionDirection.Increment

            match! counterActor.AddDirectoryVersionReference counterCommand workflowId ranges metadata with
            | Error graceError -> invalidOp graceError.Error
            | Ok _ -> ()
        }
        :> Task

    /// Apply the counter before writing a relationship already verified absent by the caller.
    let internal ensureDirectoryVersionManifest
        (store: IExactRelationshipStore)
        (relationship: DirectoryVersionManifestRelationship)
        (manifest: FileManifest)
        metadata
        cancellationToken
        =
        let exactRelationship = ExactRelationship.DirectoryVersionManifest relationship

        task {
            do! applyManifestContribution relationship manifest metadata
            let! _ = store.EnsurePresentAsync(exactRelationship, cancellationToken)
            return ()
        }
        :> Task

    /// Handles Reference events on the existing subscriber without adding a second queue or dispatcher.
    let handleReferenceEvent referenceEvent =
        let store = CosmosExactRelationshipStore(cosmosContainer) :> IExactRelationshipStore

        let dependencies =
            {
                GetReference =
                    fun repositoryId referenceId correlationId ->
                        let actor = Reference.CreateActorProxy referenceId repositoryId correlationId
                        actor.Get correlationId
                GetDirectoryVersion =
                    fun repositoryId directoryVersionId correlationId ->
                        let actor = DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId
                        actor.Get correlationId
                BeginGroup =
                    fun repositoryId directoryVersionId keys correlationId ->
                        beginAccountingGroup (DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId) repositoryId keys correlationId
                AcceptsOutgoingEdges =
                    fun repositoryId directoryVersionId correlationId ->
                        let actor = DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId
                        actor.AcceptsOutgoingEdges repositoryId correlationId
                ExactRelationships = store
                EnsureAutomaticPhysicalDeletionReminder =
                    fun repositoryId referenceId correlationId cancellationToken ->
                        cancellationToken.ThrowIfCancellationRequested()
                        let actor = Reference.CreateActorProxy referenceId repositoryId correlationId
                        actor.EnsureAutomaticPhysicalDeletionReminderAsync correlationId
                EnsureDirectoryVersionManifest =
                    fun relationship manifest metadata cancellationToken ->
                        ensureDirectoryVersionManifest store relationship manifest metadata cancellationToken
                ScheduleRootReclaim =
                    fun repositoryId referenceId rootDirectoryVersionId ownerId organizationId correlationId ->
                        Grace.Actors.DirectoryVersion.replaceReclaimAsync
                            (Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryId referenceId rootDirectoryVersionId)
                            rootDirectoryVersionId
                            ownerId
                            organizationId
                            repositoryId
                            $"Reference {referenceId} was physically deleted while its accounting was running."
                            correlationId
            }

        handleReferenceCreatedWith dependencies CancellationToken.None referenceEvent
