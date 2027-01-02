namespace Grace.Actors

open FSharp.Control
open FSharpPlus
open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Resources.Text
open Grace.Shared.Resources.Utilities
open Grace.Types.Branch
open Grace.Types.DirectoryVersion
open Grace.Types.Reminder
open Grace.Types.Repository
open Grace.Types.Visibility
open Grace.Types.Events
open Grace.Types.Common
open Grace.Types.Library
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Linq
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks
open Grace.Shared.Services

/// Groups Orleans actor helpers for repository keys, proxies, state, or workflow transitions.
module Repository =

    /// Derives a versioned deterministic actor identity from existing durable Repository workflow identity.
    let internal buildInitialWorkflowId role (repositoryId: RepositoryId) =
        let seed = $"grace.repository.initial-{role}.v1|{repositoryId:N}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed))
        let guidBytes = hash[0..15]
        guidBytes[6] <- (guidBytes[6] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        Guid(guidBytes)

    /// The ReferenceId of the Promotion that Repository creation records on the new repository's first branch.
    let initialPromotionReferenceId (repositoryId: RepositoryId) : ReferenceId = buildInitialWorkflowId "promotion-reference" repositoryId

    /// Compares a Repository Create command with the immutable facts in its stored Initialized event.
    let internal createCommandMatchesCreationEvent repositoryEventType command =
        match repositoryEventType, command with
        | Initialized(createdRepositoryName, createdRepositoryId, createdOwnerId, createdOrganizationId, createdObjectStorageProvider),
          RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, objectStorageProvider) ->
            createdRepositoryName = repositoryName
            && createdRepositoryId = repositoryId
            && createdOwnerId = ownerId
            && createdOrganizationId = organizationId
            && createdObjectStorageProvider = objectStorageProvider
        | _ -> false

    /// Classifies Repository Create replay from the first immutable Initialized event despite later mutable events.
    let internal createCommandMatchesCreationHistory repositoryEventTypes command =
        repositoryEventTypes
        |> Seq.tryPick (fun repositoryEventType ->
            match repositoryEventType with
            | Initialized _ -> Some repositoryEventType
            | _ -> None)
        |> Option.exists (fun createdEvent -> createCommandMatchesCreationEvent createdEvent command)

    /// A blank created name marks permanent deletion. The activation can still hold the former current name until it deactivates.
    let internal matchesName (repositoryEventTypes: RepositoryEventType seq) (currentName: string) (repositoryName: string) =
        match Seq.tryHead repositoryEventTypes with
        | Some(Initialized(createdRepositoryName, _, _, _, _)) when not (String.IsNullOrEmpty createdRepositoryName) ->
            String.Equals(currentName, repositoryName, StringComparison.OrdinalIgnoreCase)
            || String.Equals(createdRepositoryName, repositoryName, StringComparison.OrdinalIgnoreCase)
        | _ -> false

    /// Reports whether a persisted deterministic bootstrap directory matches the Repository workflow's immutable empty-root contract.
    let internal initialDirectoryMatches (expected: DirectoryVersion) (persisted: DirectoryVersion) =
        persisted.DirectoryVersionId = expected.DirectoryVersionId
        && persisted.OwnerId = expected.OwnerId
        && persisted.OrganizationId = expected.OrganizationId
        && persisted.RepositoryId = expected.RepositoryId
        && persisted.RelativePath = expected.RelativePath
        && persisted.Sha256Hash = expected.Sha256Hash
        && persisted.Blake3Hash = expected.Blake3Hash
        && persisted.Directories.SequenceEqual(expected.Directories)
        && persisted.Files.SequenceEqual(expected.Files)
        && persisted.Size = expected.Size

    /// The LogicalDeleted metadata property that names the one physical-deletion reminder that may erase the repository.
    [<Literal>]
    let PhysicalDeletionReminderIdProperty = "PhysicalDeletionReminderId"

    /// The LogicalDeleted metadata property that holds the deletion's recovery deadline, before which nothing erases it.
    [<Literal>]
    let PhysicalDeletionDeadlineProperty = "PhysicalDeletionDeadline"

    /// What a committed LogicalDeleted recorded about its physical deletion (#1220).
    type internal RecordedPhysicalDeletion =
        /// The reminder that may erase the repository, and the deadline before which it may not.
        | Recorded of reminderId: ReminderId * deadline: Instant
        /// A deletion written before reminders were recorded: the #1162 correlation check alone decides, as it did then.
        | NotRecorded
        /// A record that names a reminder or deadline it can't be read back from. Nothing erases on it.
        | Unreadable

    /// Records the physical-deletion reminder and deadline on the LogicalDeleted event's metadata.
    let internal recordPhysicalDeletion (metadata: EventMetadata) (reminderId: ReminderId) (deadline: Instant) =
        metadata.Properties[PhysicalDeletionReminderIdProperty] <- $"{reminderId}"
        metadata.Properties[PhysicalDeletionDeadlineProperty] <- NodaTime.Text.InstantPattern.ExtendedIso.Format(deadline)

    /// Reads back what a committed LogicalDeleted's metadata recorded about its physical deletion.
    let internal recordedPhysicalDeletion (metadata: EventMetadata) =
        let reminderId =
            match metadata.Properties.TryGetValue PhysicalDeletionReminderIdProperty with
            | true, value -> Some value
            | false, _ -> None

        let deadline =
            match metadata.Properties.TryGetValue PhysicalDeletionDeadlineProperty with
            | true, value -> Some value
            | false, _ -> None

        match reminderId, deadline with
        | None, None -> NotRecorded
        | Some reminderId, Some deadline ->
            let parsedDeadline = NodaTime.Text.InstantPattern.ExtendedIso.Parse(deadline)

            match Guid.TryParse reminderId with
            | true, reminderId when parsedDeadline.Success -> Recorded(reminderId, parsedDeadline.Value)
            | _ -> Unreadable
        | _ -> Unreadable

    /// Reads what the last committed LogicalDeleted recorded about its physical deletion. The #1162 check has already
    /// found that deletion current, so the last LogicalDeleted is the one the delivered reminder must answer to.
    let internal committedPhysicalDeletion (events: RepositoryEvent seq) =
        events
        |> Seq.tryFindBack (fun repositoryEvent ->
            match repositoryEvent.Event with
            | LogicalDeleted _ -> true
            | _ -> false)
        |> Option.map (fun repositoryEvent -> recordedPhysicalDeletion repositoryEvent.Metadata)
        |> Option.defaultValue NotRecorded

    /// Works out how long this repository's deletions hold a Save or Checkpoint expiry that came due at `due` (#1219,
    /// 1219O1). A deletion holds an expiry that came due before the repository was undeleted until that deletion's recovery
    /// deadline plus the full retention. An undelete keeps that time, however late the reminder is delivered. A deletion
    /// that recorded no readable deadline counts `logicalDeleteDays` from its own time.
    let internal expiryHeldUntil (events: RepositoryEvent seq) (logicalDeleteDays: single) (retention: Duration) (due: Instant) =
        let extend heldUntil (deadline: Instant) = Some(Instant.Max(Option.defaultValue due heldUntil, deadline.Plus retention))

        let heldUntil, openDeadline =
            events
            |> Seq.fold
                (fun (heldUntil, openDeadline) repositoryEvent ->
                    match repositoryEvent.Event, openDeadline with
                    | LogicalDeleted _, _ ->
                        let deadline =
                            match recordedPhysicalDeletion repositoryEvent.Metadata with
                            | Recorded(_, deadline) -> deadline
                            | NotRecorded
                            | Unreadable -> repositoryEvent.Metadata.Timestamp.Plus(Duration.FromDays(float logicalDeleteDays))

                        heldUntil, Some deadline
                    | Undeleted, Some deadline when Option.defaultValue due heldUntil <= repositoryEvent.Metadata.Timestamp -> extend heldUntil deadline, None
                    | Undeleted, _ -> heldUntil, None
                    | _ -> heldUntil, openDeadline)
                (None, None)

        match openDeadline with
        | Some deadline -> extend heldUntil deadline
        | None -> heldUntil

    /// Builds the small record that permanent deletion keeps, so the RepositoryId is never used again (#1219, decision 8).
    /// It holds only the repository's ID, OwnerId and OrganizationId, and PhysicalDeletionStarted at `cutoff`, when customer
    /// usage ended, not when cleanup finished. Every other field the events require has a neutral value, so nothing a caller
    /// supplied, such as a CorrelationId, outlives the repository. The name is blank so name lookups can't match the record
    /// and the uniqueness query leaves it out, and LogicalDeleted keeps the record out of the queries that skip deleted
    /// repositories.
    let internal permanentlyDeletedRecord (repositoryId: RepositoryId) (ownerId: OwnerId) (organizationId: OrganizationId) (cutoff: Instant) =
        let keep event timestamp = { Event = event; Metadata = { EventMetadata.New String.Empty String.Empty with Timestamp = timestamp } }

        [
            keep (Initialized(RepositoryName String.Empty, repositoryId, ownerId, organizationId, ObjectStorageProvider.Unknown)) Constants.DefaultTimestamp
            keep (LogicalDeleted(false, String.Empty)) Constants.DefaultTimestamp
            keep PhysicalDeletionStarted cutoff
        ]

    /// Reports whether stored events are the small record of a permanently deleted repository. Only that record has a blank
    /// created name.
    let internal isPermanentlyDeleted (events: RepositoryEvent seq) =
        match Seq.tryHead events, Seq.tryLast events with
        | Some { Event = Initialized(repositoryName, _, _, _, _) }, Some { Event = PhysicalDeletionStarted } -> String.IsNullOrEmpty repositoryName
        | _ -> false

    /// Decides a delete without Force from the live-Branch query (#1220). It proceeds only when the query completes and
    /// finds no live Branch. A live Branch refuses with RepositoryContainsBranches. A query that fails, times out or is
    /// cancelled refuses with its error, so it never counts as an empty result.
    let internal decideDeleteWithoutForce (hasLiveBranch: unit -> Task<bool>) (command: RepositoryCommand) (correlationId: CorrelationId) =
        task {
            let! hasLiveBranch =
                task {
                    try
                        let! hasLiveBranch = hasLiveBranch ()
                        return Ok hasLiveBranch
                    with ex ->
                        return Error(GraceError.Create $"{ExceptionResponse.Create ex}" correlationId)
                }

            match hasLiveBranch with
            | Ok true -> return Error(GraceError.Create (getErrorMessage RepositoryError.RepositoryContainsBranches) correlationId)
            | Ok false -> return Ok command
            | Error error -> return Error error
        }

    /// Implements the Orleans grain for repository actor.
    [<Orleans.Concurrency.MayInterleave("MayInterleaveWhileBusy")>]
    type RepositoryActor
        ([<PersistentState(StateName.Repository, Constants.GraceActorStorage)>] state: IPersistentState<List<RepositoryEvent>>, grainFactory: IGrainFactory) =
        inherit Grain()

        static let actorName = ActorName.Repository

        let log = loggerFactory.CreateLogger("Repository.Actor")

        let mutable repositoryDto = RepositoryDto.Default

        /// True from the moment an event joins `state.State` until its write commits. A call that interleaves with the
        /// write leaves that event out. A failed write retires this activation, so it stays true until then.
        let mutable lastEventIsUncommitted = false

        /// The committed events, while the write that replaces them with the permanently deleted record runs. A failed write
        /// retires this activation, so they stay set until then.
        let mutable eventsBeforeErase: List<RepositoryEvent> option = None

        /// Reports whether a command exactly replays the immutable persisted Repository creation facts.
        let createCommandMatchesPersistedCreation command =
            state.State
            |> Seq.map (fun repositoryEvent -> repositoryEvent.Event)
            |> fun repositoryEventTypes -> createCommandMatchesCreationHistory repositoryEventTypes command

        /// Only the original creator may resume an unchanged, incomplete request.
        let canCreate actorId command creator =
            match command with
            | RepositoryCommand.Create(_, id, _, _, _) when id = actorId && not (String.IsNullOrWhiteSpace creator) ->
                match state.State |> Seq.tryHead with
                | None -> true
                | Some first ->
                    first.Metadata.Principal = creator
                    && createCommandMatchesCreationEvent first.Event command
                    && repositoryDto.DeletedAt.IsNone
                    && not (
                        state.State.Exists(fun e ->
                            match e.Event with
                            | Created _
                            | PhysicalDeletionStarted
                            | PhysicalDeleted -> true
                            | _ -> false)
                    )
            | _ -> false

        /// Branch deletion and Reference work can wait for Get while publication waits for the Branch.
        /// Only Get and GetExpiryHold may interleave. They read committed state and never touch the command in progress.
        static member MayInterleaveWhileBusy(request: Orleans.Serialization.Invocation.IInvokable) =
            let actor = Unchecked.defaultof<IRepositoryActor>

            request.GetInterfaceType() = typeof<IRepositoryActor>
            && List.contains (request.GetMethod().Name) [ nameof actor.Get; nameof actor.GetExpiryHold ]

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        /// Drops this process's cached deleted state for this repository, so the next delete or undelete check asks the actor
        /// instead of a cached answer from before this repository was deleted, undeleted or erased (#1162).
        member private this.ForgetCachedDeletedState() = deletedRepositoryGeneration.Forget(memoryCache, this.GetPrimaryKey())

        /// Replaces the stored events with the small record that keeps this RepositoryId from being used again. One write.
        /// Permanent deletion starts and finishes in this write today, so callers pass the current time as the cutoff. Once an
        /// earlier turn saves PhysicalDeletionStarted and cleanup continues after it (#1319), they must pass that saved
        /// event's Timestamp instead, or the record would hold the time cleanup finished.
        member private this.KeepPermanentlyDeletedRecord(cutoff: Instant) =
            task {
                eventsBeforeErase <- Some state.State

                state.State <- List<RepositoryEvent>(permanentlyDeletedRecord (this.GetPrimaryKey()) repositoryDto.OwnerId repositoryDto.OrganizationId cutoff)

                do! writeStateOrRetireActivation state (fun () -> this.DeactivateActorOnIdle())
                eventsBeforeErase <- None
            }

        /// Erases all but a small stored record, after dropping this process's cached names for the repository and clearing the
        /// RepositoryName actors that hold its ID, so neither can hand the erased ID back. Its created name (which the
        /// storage lookup matches) and its current name are both released, under their name gates, so no by-name lookup
        /// can publish the ID between the clears and the erase. If a clear fails, the record stays for a retry.
        member private this.ReleaseNamesThenErase correlationId =
            let ownerId = repositoryDto.OwnerId
            let organizationId = repositoryDto.OrganizationId
            let names = namesReleasedByPhysicalDeletion (createdRepositoryName state.State) repositoryDto.RepositoryName

            releaseNamesThenErase
                nameLookupGate
                names
                (repositoryNameKey ownerId organizationId)
                (fun repositoryName ->
                    task {
                        memoryCache.RemoveRepositoryNameEntry ownerId organizationId repositoryName
                        let repositoryNameActor = RepositoryName.CreateActorProxy ownerId organizationId repositoryName correlationId
                        do! repositoryNameActor.ClearRepositoryId correlationId
                    })
                (fun () -> this.KeepPermanentlyDeletedRecord(getCurrentInstant ()))

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            // A permanently deleted repository reads as one that doesn't exist. Only Create looks at what its record says.
            repositoryDto <-
                if isPermanentlyDeleted state.State then
                    RepositoryDto.Default
                else
                    state.State
                    |> Seq.fold (fun repositoryDto repositoryEvent -> repositoryDto |> RepositoryDto.UpdateDto repositoryEvent) RepositoryDto.Default

            Task.CompletedTask

        /// Applies one persisted Repository event to this activation's in-memory state.
        member private this.ApplyEvent(repositoryEvent: RepositoryEvent) =
            task {
                try
                    let matchingCreatedRetry =
                        match repositoryEvent.Event with
                        | Initialized(repositoryName, repositoryId, ownerId, organizationId, objectStorageProvider) ->
                            createCommandMatchesPersistedCreation (
                                RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, objectStorageProvider)
                            )
                        | _ -> false

                    // PhysicalDeleted follows the write of the permanently deleted record, so it's published but not stored.
                    if
                        not matchingCreatedRetry
                        && repositoryEvent.Event <> RepositoryEventType.PhysicalDeleted
                    then
                        /// Only append after name clears succeed. Interleaved reads still see the last committed event.
                        let write () =
                            state.State.Add repositoryEvent
                            lastEventIsUncommitted <- true
                            state.WriteStateAsync()

                        match repositoryEvent.Event with
                        | Initialized _
                        | NameSet _ ->
                            let entries =
                                staleRepositoryNameEntries repositoryDto.OwnerId repositoryDto.OrganizationId repositoryDto.RepositoryName repositoryEvent.Event

                            let correlationId = repositoryEvent.Metadata.CorrelationId

                            do!
                                clearNamesThenWrite
                                    nameLookupGate
                                    entries
                                    (fun (owner, organization, name) -> repositoryNameKey owner organization name)
                                    (fun (owner, organization, name) ->
                                        memoryCache.RemoveRepositoryNameEntry owner organization name
                                        let actor = RepositoryName.CreateActorProxy owner organization name correlationId
                                        actor.ClearRepositoryId correlationId)
                                    write
                        | _ -> do! write ()

                        lastEventIsUncommitted <- false

                        if Option.isSome (PhysicalDeletionGuard.repositoryDeletionEvent repositoryEvent) then
                            this.ForgetCachedDeletedState()

                            forgetStaleRepositoryNames
                                memoryCache
                                repositoryDto.OwnerId
                                repositoryDto.OrganizationId
                                repositoryDto.RepositoryName
                                repositoryEvent.Event

                        // Update the repositoryDto with the new event.
                        repositoryDto <- repositoryDto |> RepositoryDto.UpdateDto repositoryEvent

                    /// Adds the Repository creation step that failed to the original error message. The exception goes only to the
                    /// server's log, because callers receive this error as JSON and an exception can carry private values.
                    let processGraceError (repositoryError: RepositoryError) repositoryEvent previousGraceError =
                        log.LogError(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Creation of repository {RepositoryId} stopped: {RepositoryError}. {Error} Exception details: {Exception}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            repositoryEvent.Metadata.CorrelationId,
                            repositoryDto.RepositoryId,
                            getDiscriminatedUnionCaseName repositoryError,
                            previousGraceError.Error,
                            serialize previousGraceError.Exception
                        )

                        Error(
                            GraceError.Create
                                $"{getErrorMessage repositoryError}{Environment.NewLine}{previousGraceError.Error}"
                                repositoryEvent.Metadata.CorrelationId
                        )

                    // If we're creating a repository, we need to create the default branch, the initial promotion, and the initial directory.
                    //   Otherwise, just pass the event through.
                    let handleEvent =
                        task {
                            match repositoryEvent.Event with
                            | Initialized(_, repositoryId, _, _, _) when state.State.Exists(fun e -> e.Event = AccessStarted) ->
                                return Ok(buildInitialWorkflowId "branch" repositoryId, initialPromotionReferenceId repositoryId)
                            | Initialized(name, repositoryId, ownerId, organizationId, objectStorageProvider) ->
                                let actorRepositoryId = this.GetPrimaryKey()
                                let libraryActor = grainFactory.GetGrain<IRepositoryLibraryActor>(actorRepositoryId)

                                do!
                                    libraryActor.InitializeCatalog
                                        (LibraryCatalogDto.CreateInitial(
                                            actorRepositoryId,
                                            repositoryEvent.Metadata.Timestamp,
                                            repositoryEvent.Metadata.Principal
                                        ))
                                        repositoryEvent.Metadata.CorrelationId

                                // Create the default branch.
                                let branchId = buildInitialWorkflowId "branch" repositoryId
                                let initialPromotionReferenceId = initialPromotionReferenceId repositoryId
                                let branchActor = Branch.CreateActorProxy branchId repositoryDto.RepositoryId this.correlationId

                                // Only allow promotions and tags on the initial branch.
                                let initialBranchPermissions = [| ReferenceType.Promotion; ReferenceType.Tag; ReferenceType.External |]

                                let createInitialBranchCommand =
                                    BranchCommand.Create(
                                        branchId,
                                        InitialBranchName,
                                        DefaultParentBranchId,
                                        ReferenceId.Empty,
                                        buildInitialWorkflowId "rebase-reference" repositoryId,
                                        ownerId,
                                        organizationId,
                                        repositoryId,
                                        initialBranchPermissions,
                                        ResourceVisibility.Private,
                                        ResourceOwnership.RepositoryOwned,
                                        UserId String.Empty
                                    )

                                match! branchActor.Handle createInitialBranchCommand repositoryEvent.Metadata with
                                | Ok branchGraceReturn ->
                                    logToConsole $"In Repository.Actor.handleEvent: Successfully created the new branch."
                                    // Create an empty directory version, and use that for the initial promotion
                                    let emptyDirectoryId = buildInitialWorkflowId "directory-version" repositoryId

                                    let emptyDirectoryEntries = Array.Empty<DirectoryVersionPreimageEntry>()
                                    let emptySha256Hash = computeSha256ForDirectoryEntries RootDirectoryPath emptyDirectoryEntries
                                    let emptyBlake3Hash = computeBlake3ForDirectory RootDirectoryPath emptyDirectoryEntries

                                    let directoryVersionActorProxy =
                                        DirectoryVersion.CreateActorProxy emptyDirectoryId repositoryDto.RepositoryId this.correlationId

                                    let emptyDirectoryVersion =
                                        DirectoryVersion.CreateWithHashes
                                            emptyDirectoryId
                                            repositoryDto.OwnerId
                                            repositoryDto.OrganizationId
                                            repositoryDto.RepositoryId
                                            RootDirectoryPath
                                            emptySha256Hash
                                            emptyBlake3Hash
                                            (List<DirectoryVersionId>())
                                            (List<FileVersion>())
                                            0L

                                    let! directoryResult =
                                        task {
                                            let! directoryExists = directoryVersionActorProxy.Exists repositoryEvent.Metadata.CorrelationId

                                            if directoryExists then
                                                let! persistedDirectory = directoryVersionActorProxy.Get repositoryEvent.Metadata.CorrelationId

                                                if initialDirectoryMatches emptyDirectoryVersion persistedDirectory.DirectoryVersion then
                                                    return Ok()
                                                else
                                                    return
                                                        Error(
                                                            GraceError.Create
                                                                "The deterministic initial DirectoryVersion identity already contains conflicting data."
                                                                repositoryEvent.Metadata.CorrelationId
                                                        )
                                            else
                                                match!
                                                    directoryVersionActorProxy.Handle
                                                        (DirectoryVersionCommand.Create(emptyDirectoryVersion, repositoryDto))
                                                        repositoryEvent.Metadata
                                                with
                                                | Ok _ -> return Ok()
                                                | Error graceError -> return Error graceError
                                        }

                                    match directoryResult with
                                    | Error graceError ->
                                        // The initial Promotion needs this DirectoryVersion. The same create, sent again, resumes here.
                                        logToConsole $"In Repository.Actor.handleEvent: Failed to create the empty directory version."
                                        return processGraceError FailedCreatingEmptyDirectoryVersion repositoryEvent graceError
                                    | Ok() ->
                                        logToConsole $"In Repository.Actor.handleEvent: Successfully created the empty directory version."

                                        let! promotionResult =
                                            branchActor.Handle
                                                (BranchCommand.Promote(
                                                    initialPromotionReferenceId,
                                                    emptyDirectoryId,
                                                    emptySha256Hash,
                                                    emptyBlake3Hash,
                                                    (getLocalizedString StringResourceName.InitialPromotionMessage),
                                                    None,
                                                    // The initial Promotion is the Repository's root, so it has no base.
                                                    ReferenceId.Empty
                                                ))
                                                repositoryEvent.Metadata

                                        logToConsole $"In Repository.Actor.handleEvent: After trying to create the first promotion."

                                        match promotionResult with
                                        | Ok promotionGraceReturnValue ->
                                            logToConsole $"In Repository.Actor.handleEvent: Successfully created the initial promotion."

                                            //logToConsole $"promotionGraceReturnValue.Properties:"

                                            //promotionGraceReturnValue.Properties
                                            //|> Seq.iter (fun kv -> logToConsole $"  {kv.Key}: {kv.Value}")
                                            // Set current, empty directory as the based-on reference.
                                            let referenceId = Guid.Parse($"{promotionGraceReturnValue.Properties[nameof ReferenceId]}")

                                            //logToConsole $"In Repository.Actor.handleEvent: Before trying to rebase the initial branch."
                                            //let! rebaseResult = branchActor.Handle (Commands.Branch.BranchCommand.Rebase(referenceId)) repositoryEvent.Metadata
                                            //logToConsole $"In Repository.Actor.handleEvent: After trying to rebase the initial branch."


                                            //match rebaseResult with
                                            //| Ok rebaseGraceReturn -> return Ok(branchId, referenceId)
                                            //| Error graceError -> return processGraceError FailedRebasingInitialBranch repositoryEvent graceError
                                            return Ok(branchId, referenceId)
                                        | Error graceError -> return processGraceError FailedCreatingInitialPromotion repositoryEvent graceError
                                | Error graceError ->
                                    logToConsole $"In Repository.Actor.handleEvent: Failed to create the new branch."
                                    return processGraceError FailedCreatingInitialBranch repositoryEvent graceError
                            | _ -> return Ok(BranchId.Empty, ReferenceId.Empty)
                        }

                    match! handleEvent with
                    | Ok(branchId, referenceId) ->
                        // Subscribers see only completed creation, never the two internal steps.
                        match repositoryEvent.Event with
                        | Initialized _
                        | AccessStarted -> ()
                        | _ -> do! publishGraceEvent (GraceEvent.RepositoryEvent repositoryEvent) repositoryEvent.Metadata

                        let returnValue = GraceReturnValue.Create $"Repository command succeeded." repositoryEvent.Metadata.CorrelationId

                        returnValue
                            .enhance(nameof OwnerId, repositoryDto.OwnerId)
                            .enhance(nameof OrganizationId, repositoryDto.OrganizationId)
                            .enhance(nameof RepositoryId, repositoryDto.RepositoryId)
                            .enhance(nameof RepositoryName, repositoryDto.RepositoryName)
                            .enhance(nameof RepositoryEventType, getDiscriminatedUnionFullName repositoryEvent.Event)
                        |> ignore

                        if branchId <> BranchId.Empty then
                            returnValue
                                .enhance(nameof BranchId, branchId)
                                .enhance(nameof BranchName, Constants.InitialBranchName)
                                .enhance(nameof ReferenceId, referenceId)
                            |> ignore

                        returnValue.Properties.Add("EventType", getDiscriminatedUnionFullName repositoryEvent.Event)

                        return Ok returnValue
                    | Error graceError -> return Error graceError
                with ex ->
                    let exceptionResponse = ExceptionResponse.Create ex

                    let graceError = GraceError.Create (getErrorMessage RepositoryError.FailedWhileApplyingEvent) repositoryEvent.Metadata.CorrelationId

                    (withExceptionDetails exceptionResponse graceError)
                        .enhance(nameof OwnerId, repositoryDto.OwnerId)
                        .enhance(nameof OrganizationId, repositoryDto.OrganizationId)
                        .enhance(nameof RepositoryId, repositoryDto.RepositoryId)
                        .enhance(nameof RepositoryName, repositoryDto.RepositoryName)
                        .enhance(nameof RepositoryEventType, getDiscriminatedUnionFullName repositoryEvent.Event)
                    |> ignore

                    return Error graceError
            }

        /// Reports whether the repository has a branch that isn't deleted. Deleting a repository with one needs Force
        /// (#1219 decision 5). Reads at most one document from the repository's partition, and raises when the read fails.
        member private this.HasLiveBranch(correlationId: CorrelationId) =
            repositoryHasLiveBranch repositoryDto.OwnerId repositoryDto.OrganizationId repositoryDto.RepositoryId correlationId

        interface IGraceReminderWithGuidKey with
            /// Schedules a Grace reminder.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminder =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            repositoryDto.OwnerId
                            repositoryDto.OrganizationId
                            repositoryDto.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminder
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.PhysicalDeletion, ReminderState.RepositoryPhysicalDeletion physicalDeletionReminderState ->
                        this.correlationId <- physicalDeletionReminderState.CorrelationId

                        let deletionIsCurrent =
                            PhysicalDeletionGuard.isCurrentDeletion
                                PhysicalDeletionGuard.repositoryDeletionEvent
                                state.State
                                physicalDeletionReminderState.CorrelationId

                        if not deletionIsCurrent then
                            // The deletion that scheduled this reminder is no longer current: the repository was undeleted, or deleted again
                            // with its own reminder. Answer Ok so the reminder is not retried, and keep the state.
                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Ignored physical-deletion reminder for repository; its deletion is no longer current; RepositoryId: {repositoryId}; DeletedAt: {deletedAt}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                repositoryDto.RepositoryId,
                                repositoryDto.DeletedAt
                            )

                            return Ok()
                        else
                            match committedPhysicalDeletion state.State with
                            | Recorded(recordedReminderId, _) when recordedReminderId <> reminder.ReminderId ->
                                // A failed delete attempt's reminder: the committed deletion recorded another one. Answer
                                // Ok so the reminder is cleared, and write nothing (#1220).
                                log.LogInformation(
                                    "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Ignored physical-deletion reminder for repository; the deletion recorded another reminder; RepositoryId: {repositoryId}; ReminderId: {reminderId}.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    physicalDeletionReminderState.CorrelationId,
                                    repositoryDto.RepositoryId,
                                    reminder.ReminderId
                                )

                                return Ok()
                            | Recorded(_, deadline) when getCurrentInstant () < deadline ->
                                // The recorded reminder, delivered before the deadline its deletion recorded. Answer an
                                // error so the reminder is kept and delivered again, and write nothing (#1220).
                                return
                                    Error(
                                        GraceError.Create
                                            $"Repository {repositoryDto.RepositoryId} can't be erased before its deletion's recorded deadline {deadline}."
                                            physicalDeletionReminderState.CorrelationId
                                    )
                            | Unreadable ->
                                return
                                    Error(
                                        GraceError.Create
                                            $"Repository {repositoryDto.RepositoryId}'s deletion records a reminder or deadline that can't be read; nothing is erased."
                                            physicalDeletionReminderState.CorrelationId
                                    )
                            | Recorded _
                            | NotRecorded ->
                                do! this.ReleaseNamesThenErase physicalDeletionReminderState.CorrelationId
                                this.ForgetCachedDeletedState()

                                log.LogInformation(
                                    "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Deleted physical state for repository; RepositoryId: {}; RepositoryName: {}; OrganizationId: {organizationId}; OwnerId: {ownerId}; deleteReason: {deleteReason}.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    physicalDeletionReminderState.CorrelationId,
                                    repositoryDto.RepositoryId,
                                    repositoryDto.RepositoryName,
                                    repositoryDto.OrganizationId,
                                    repositoryDto.OwnerId,
                                    physicalDeletionReminderState.DeleteReason
                                )

                                this.DeactivateActorOnIdle()
                                return Ok()
                    | reminderType, state ->
                        return
                            Error(
                                GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                    this.correlationId
                            )
                }

        interface IExportable<RepositoryEvent> with
            /// Coordinates export logic for the Repository actor.
            member this.Export() =
                task {
                    try
                        if state.State.Count > 0 then
                            return Ok state.State
                        else
                            return Error ExportError.EventListIsEmpty
                    with ex ->
                        return Error(ExportError.Exception(ExceptionResponse.Create ex))
                }

            /// Coordinates import logic for the Repository actor.
            member this.Import(events: IReadOnlyList<RepositoryEvent>) =
                task {
                    try
                        state.State.Clear()
                        state.State.AddRange(events)
                        do! state.WriteStateAsync()
                        this.ForgetCachedDeletedState()
                        return Ok events.Count
                    with ex ->
                        return Error(ImportError.Exception(ExceptionResponse.Create ex))
                }

        interface IRevertable<RepositoryDto> with
            /// Coordinates revert back logic for the Repository actor.
            member this.RevertBack (eventsToRevert: int) (persist: PersistAction) =
                task {
                    try
                        let repositoryEvents = state.State

                        if repositoryEvents.Count > 0 then
                            let eventsToKeep = repositoryEvents.Count - eventsToRevert

                            if eventsToKeep <= 0 then
                                return Error RevertError.OutOfRange
                            else
                                let revertedEvents = repositoryEvents.Take eventsToKeep

                                let newRepositoryDto = revertedEvents.Aggregate(RepositoryDto.Default, (fun state evnt -> (RepositoryDto.UpdateDto evnt state)))

                                match persist with
                                | PersistAction.Save ->
                                    state.State.Clear()
                                    state.State.AddRange revertedEvents
                                    do! state.WriteStateAsync()
                                    this.ForgetCachedDeletedState()
                                | DoNotSave -> ()

                                return Ok newRepositoryDto
                        else
                            return Error RevertError.EmptyEventList
                    with ex ->
                        return Error(RevertError.Exception(ExceptionResponse.Create ex))
                }

            /// Coordinates revert to instant logic for the Repository actor.
            member this.RevertToInstant (whenToRevertTo: Instant) (persist: PersistAction) =
                task {
                    try
                        let repositoryEvents = state.State

                        if repositoryEvents.Count > 0 then
                            let revertedEvents = repositoryEvents.Where(fun evnt -> evnt.Metadata.Timestamp < whenToRevertTo)

                            if revertedEvents.Count() = 0 then
                                return Error RevertError.OutOfRange
                            else
                                let newRepositoryDto =
                                    revertedEvents
                                    |> Seq.fold (fun state evnt -> (RepositoryDto.UpdateDto evnt state)) RepositoryDto.Default

                                match persist with
                                | PersistAction.Save ->
                                    task {
                                        state.State.Clear()
                                        state.State.AddRange revertedEvents
                                        do! state.WriteStateAsync()
                                        this.ForgetCachedDeletedState()
                                    }
                                    |> ignore
                                | DoNotSave -> ()

                                return Ok newRepositoryDto
                        else
                            return Error RevertError.EmptyEventList
                    with ex ->
                        return Error(RevertError.Exception(ExceptionResponse.Create ex))
                }

            /// Coordinates event count logic for the Repository actor.
            member this.EventCount() = task { return state.State.Count }

        /// Keep the Repository turn through both writes. Resolve again in case the name changed hands.
        member private this.PublishDefaultBranch(metadata: EventMetadata) =
            task {
                let repo = repositoryDto
                let resolve () = resolveBranchId repo.OwnerId repo.OrganizationId repo.RepositoryId String.Empty repo.DefaultBranchName metadata.CorrelationId
                let refused () = Error(GraceError.Create "Cannot publish the default Branch." metadata.CorrelationId)

                try
                    if
                        repo.DeletedAt.IsSome
                        || repo.RepositoryId <> this.GetGrainId().GetGuidKey()
                        || String.IsNullOrWhiteSpace repo.DefaultBranchName
                    then
                        return refused ()
                    else
                        match! resolve () with
                        | Some id when id <> BranchId.Empty ->
                            let branch = Branch.CreateActorProxy id repo.RepositoryId metadata.CorrelationId
                            let command = BranchCommand.PublishDefault(repo.OwnerId, repo.OrganizationId, repo.RepositoryId, id, repo.DefaultBranchName)

                            match! branch.Handle command metadata with
                            | Error error -> return Error error
                            | Ok _ ->
                                match! resolve () with
                                | Some current when current = id ->
                                    let! valid = branch.IsPublicDefault repo.OwnerId repo.OrganizationId repo.RepositoryId repo.DefaultBranchName

                                    if valid then
                                        return! this.ApplyEvent { Event = RepositoryTypeSet RepositoryType.Public; Metadata = metadata }
                                    else
                                        return refused ()
                                | _ -> return refused ()
                        | _ -> return refused ()
                with ex ->
                    return Error(GraceError.CreateWithException ex "Cannot publish the default Branch." metadata.CorrelationId)
            }

        interface IRepositoryActor with
            /// Recheck the actor record when handling the command because validation can race another request.
            member this.CanCreate command creator = Task.FromResult(canCreate (this.GetPrimaryKey()) command creator)

            /// Append the public event only after the access step was recorded and confirmed.
            member this.CompleteCreation command metadata =
                match command with
                | RepositoryCommand.Create(name, id, owner, org, provider) when
                    canCreate (this.GetPrimaryKey()) command metadata.Principal
                    && state.State.Exists(fun e -> e.Event = AccessStarted)
                    ->
                    this.ApplyEvent { Event = Created(name, id, owner, org, provider); Metadata = metadata }
                | _ -> Task.FromResult(Error(GraceError.Create (getErrorMessage RepositoryError.RepositoryIdAlreadyExists) metadata.CorrelationId))

            /// Return the last stored snapshot without changing the active command correlation.
            member _.Get _ = repositoryDto |> returnTask

            /// Reads committed deletion history without changing the active command correlation.
            member _.GetExpiryHold isCheckpoint due _ =
                let committedEvents: RepositoryEvent seq =
                    match eventsBeforeErase with
                    | Some events -> events
                    | None when lastEventIsUncommitted -> state.State |> Seq.take (state.State.Count - 1)
                    | None -> state.State

                let retentionDays = if isCheckpoint then repositoryDto.CheckpointDays else repositoryDto.SaveDays

                // A permanently deleted repository can't be undeleted, so it holds no expiry.
                if isPermanentlyDeleted committedEvents then
                    returnTask None
                else
                    expiryHeldUntil committedEvents repositoryDto.LogicalDeleteDays (Duration.FromDays(float retentionDays)) due
                    |> returnTask

            /// Verify the requested name using the loaded record and its committed current name.
            member this.GetIfNamed repositoryName correlationId =
                this.correlationId <- correlationId

                let repositoryEventTypes = state.State |> Seq.map (fun repositoryEvent -> repositoryEvent.Event)

                if matchesName repositoryEventTypes repositoryDto.RepositoryName repositoryName then
                    repositoryDto |> returnTask
                else
                    RepositoryDto.Default |> returnTask

            /// Reports whether this Repository actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId
                repositoryDto.UpdatedAt.IsSome |> returnTask

            /// A new Repository and its child Branches remain eligible for init until another Reference is stored.
            member this.IsEmpty correlationId =
                task {
                    this.correlationId <- correlationId
                    let repositoryId = repositoryDto.RepositoryId
                    let! hasContent = repositoryHasContent repositoryId (initialPromotionReferenceId repositoryId)
                    return not hasContent
                }

            /// Reports whether this Repository actor state is marked logically deleted.
            member this.IsDeleted correlationId =
                this.correlationId <- correlationId
                repositoryDto.DeletedAt.IsSome |> returnTask

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid command (metadata: EventMetadata) =
                    task {
                        let matchingCreateRetry = createCommandMatchesPersistedCreation command

                        if isPermanentlyDeleted state.State then
                            // The RepositoryId is never used again. Every other command answers as for a missing repository.
                            let error =
                                match command with
                                | RepositoryCommand.Create _ -> RepositoryError.RepositoryIdAlreadyExists
                                | _ -> RepositoryError.RepositoryIdDoesNotExist

                            return Error(GraceError.Create (getErrorMessage error) metadata.CorrelationId)
                        elif
                            state.State.Exists(fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId)
                            && not matchingCreateRetry
                        then
                            return Error(GraceError.Create (getErrorMessage RepositoryError.DuplicateCorrelationId) metadata.CorrelationId)
                        else
                            match command with
                            | RepositoryCommand.Create(_, _, _, _, _) ->
                                if canCreate (this.GetPrimaryKey()) command metadata.Principal then
                                    return Ok command
                                else
                                    return Error(GraceError.Create (getErrorMessage RepositoryError.RepositoryIdAlreadyExists) metadata.CorrelationId)
                            | RepositoryCommand.DeleteLogical(false, _) when repositoryDto.UpdatedAt.IsSome ->
                                // Without Force, only a repository the read shows has no live branch can be deleted. A failed
                                // read refuses the delete.
                                return! decideDeleteWithoutForce (fun () -> this.HasLiveBranch metadata.CorrelationId) command metadata.CorrelationId
                            | _ ->
                                match repositoryDto.UpdatedAt with
                                | Some _ -> return Ok command
                                | None -> return Error(GraceError.Create (getErrorMessage RepositoryError.RepositoryIdDoesNotExist) metadata.CorrelationId)
                    }

                /// Runs Repository command decisions, applies emitted events, and persists the result.
                let processCommand command (metadata: EventMetadata) =
                    task {
                        try
                            let! event =
                                task {
                                    match command with
                                    | Create(repositoryName, repositoryId, ownerId, organizationId, objectStorageProvider) ->
                                        return Initialized(repositoryName, repositoryId, ownerId, organizationId, objectStorageProvider)
                                    | SetStoragePoolId storagePoolId when String.IsNullOrWhiteSpace storagePoolId ->
                                        return raise (ApplicationException("Repository StoragePoolId cannot be blank."))
                                    | SetStoragePoolId storagePoolId when storagePoolId <> StoragePoolId Constants.DefaultStoragePoolId ->
                                        return
                                            raise (
                                                ApplicationException(
                                                    $"StoragePoolId '{storagePoolId}' is not configured. Non-default StoragePool routing fails closed until configured pool loading exists."
                                                )
                                            )
                                    | SetStoragePoolId storagePoolId -> return StoragePoolIdSet storagePoolId
                                    | SetObjectStorageProvider objectStorageProvider -> return ObjectStorageProviderSet objectStorageProvider
                                    | SetStorageAccountName storageAccountName -> return StorageAccountNameSet storageAccountName
                                    | SetStorageContainerName containerName -> return StorageContainerNameSet containerName
                                    | SetRepositoryStatus repositoryStatus -> return RepositoryStatusSet repositoryStatus
                                    | SetRepositoryType repositoryType -> return RepositoryTypeSet repositoryType
                                    | SetAllowsLargeFiles allowsLargeFiles -> return AllowsLargeFilesSet allowsLargeFiles
                                    | SetAnonymousAccess anonymousAccess -> return AnonymousAccessSet anonymousAccess
                                    | SetRecordSaves recordSaves -> return RecordSavesSet recordSaves
                                    | SetDefaultServerApiVersion version -> return DefaultServerApiVersionSet version
                                    | SetDefaultBranchName defaultBranchName -> return DefaultBranchNameSet defaultBranchName
                                    | SetLogicalDeleteDays days -> return LogicalDeleteDaysSet days
                                    | SetSaveDays days -> return SaveDaysSet days
                                    | SetCheckpointDays days -> return CheckpointDaysSet days
                                    | SetDirectoryVersionCacheDays days -> return DirectoryVersionCacheDaysSet days
                                    | SetDiffCacheDays days -> return DiffCacheDaysSet days
                                    | SetName repositoryName -> return NameSet repositoryName
                                    | SetDescription description -> return DescriptionSet description
                                    | SetConflictResolutionPolicy policy -> return ConflictResolutionPolicySet policy
                                    | DeleteLogical(force, deleteReason) ->
                                        // isValid refused a delete without Force while a branch is live. The repository's
                                        // branches and References get no event: the request gate hides them while the
                                        // repository is deleted, and undelete brings them back as they were (#1220).
                                        // Each attempt stores its own reminder, with a fresh ID, before the event, due at
                                        // this attempt's event time plus the retention. The event records that reminder's ID
                                        // and deadline, so only the reminder of the deletion that commits may erase, and only
                                        // after its deadline. A failed attempt's reminder stays inert until it's cleared.
                                        let physicalDeletionReminderState = { DeleteReason = deleteReason; CorrelationId = metadata.CorrelationId }
                                        let reminderId = ReminderId.NewGuid()
                                        let deadline = metadata.Timestamp.Plus(Duration.FromDays(float repositoryDto.LogicalDeleteDays))
                                        recordPhysicalDeletion metadata reminderId deadline

                                        let reminder =
                                            ReminderDto.CreateWithId
                                                reminderId
                                                actorName
                                                $"{this.IdentityString}"
                                                repositoryDto.OwnerId
                                                repositoryDto.OrganizationId
                                                repositoryDto.RepositoryId
                                                ReminderTypes.PhysicalDeletion
                                                deadline
                                                (ReminderState.RepositoryPhysicalDeletion physicalDeletionReminderState)
                                                metadata.CorrelationId

                                        let reminderActor = Reminder.CreateActorProxy reminderId metadata.CorrelationId
                                        do! reminderActor.Create reminder metadata.CorrelationId

                                        return LogicalDeleted(force, deleteReason)
                                    | DeletePhysical ->
                                        // Keep only the permanently deleted record in storage, and deactivate the actor.
                                        do! this.ReleaseNamesThenErase metadata.CorrelationId
                                        this.ForgetCachedDeletedState()
                                        this.DeactivateActorOnIdle()
                                        return PhysicalDeleted
                                    | RepositoryCommand.Undelete -> return Undeleted
                                }

                            let! applied = this.ApplyEvent { Event = event; Metadata = metadata }

                            match event, applied with
                            | Initialized _, Ok prepared ->
                                let firstAttempt = not (state.State.Exists(fun e -> e.Event = AccessStarted))

                                let! marked =
                                    if firstAttempt then
                                        this.ApplyEvent { Event = AccessStarted; Metadata = metadata }
                                    else
                                        Task.FromResult applied

                                match marked with
                                | Error error -> return Error error
                                | Ok _ ->
                                    prepared.Properties["FirstAccessAttempt"] <- string firstAttempt
                                    return Ok prepared
                            | _ -> return applied
                        with ex ->
                            return Error(GraceError.Create $"{ExceptionResponse.Create ex}{Environment.NewLine}{metadata}" metadata.CorrelationId)
                    }

                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Constants.CurrentCommandProperty, getDiscriminatedUnionCaseName command)

                    match! isValid command metadata with
                    | Ok(SetRepositoryType RepositoryType.Public) when repositoryDto.RepositoryType = RepositoryType.Private ->
                        return! this.PublishDefaultBranch metadata
                    | Ok command -> return! processCommand command metadata
                    | Error error -> return Error error
                }
