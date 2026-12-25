namespace Grace.Actors

open Azure.Identity
open Azure.Messaging.ServiceBus
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Timing
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Events
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.RepositoryContentCounter
open Grace.Types.Common
open Grace.Types.Visibility
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Globalization
open System.Runtime.ExceptionServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups Orleans actor helpers for reference keys, proxies, state, or workflow transitions.
module Reference =

    /// Sequences durable Reference Created persistence before broker publication.
    let persistReferenceCreatedThenPublish (persist: unit -> Task) (publish: unit -> Task) =
        task {
            do! persist ()
            do! publish ()
        }

    /// Names producer capability metadata that permits a failed broker send to cross the public operation boundary.
    [<Literal>]
    let internal ReferenceCreatedRequiresBrokerAcceptanceProperty = "ReferenceCreatedRequiresBrokerAcceptance"

    /// Defers Reference publication logging until a broker-bound operation actually needs runtime configuration.
    let private referencePublicationLog = lazy (loggerFactory.CreateLogger("ReferencePublication.Actor"))

    /// Defers managed-identity construction until Azure Service Bus publication is selected.
    let private referencePublicationCredential = lazy (DefaultAzureCredential())

    /// Creates the shared Reference publication client only after broker-bound runtime configuration is available.
    let private referencePublicationClient =
        lazy
            let settings = pubSubSettings.AzureServiceBus.Value

            if settings.UseManagedIdentity then
                let fullyQualifiedNamespace =
                    if not (String.IsNullOrWhiteSpace settings.FullyQualifiedNamespace) then
                        settings.FullyQualifiedNamespace
                    else
                        Grace.Shared.AzureEnvironment.tryGetServiceBusFullyQualifiedNamespace ()
                        |> Option.defaultWith (fun () -> invalidOp "Azure Service Bus namespace is required for managed identity.")

                ServiceBusClient(fullyQualifiedNamespace, referencePublicationCredential.Value)
            else
                ServiceBusClient(settings.ConnectionString)

    /// Reuses one sender for deterministic Reference Created publication on the existing GraceEvent topic.
    let private referencePublicationSender = lazy (referencePublicationClient.Value.CreateSender(pubSubSettings.AzureServiceBus.Value.TopicName))

    /// Reports whether the producer can retry the persisted Reference with its caller-owned identity.
    let internal referenceCreatedRequiresBrokerAcceptance (metadata: EventMetadata) =
        match metadata.Properties.TryGetValue ReferenceCreatedRequiresBrokerAcceptanceProperty with
        | true, value ->
            match Boolean.TryParse value with
            | true, parsed -> parsed
            | _ -> false
        | _ -> false

    /// Creates the deterministic Service Bus envelope for one persisted Reference Created event.
    let internal createReferenceCreatedServiceBusMessage (referenceEvent: ReferenceEvent) =
        let referenceId =
            match referenceEvent.Event with
            | ReferenceEventType.Created (referenceId, _, _, _, _, _, _, _, _, _, _, _) -> referenceId
            | eventType -> invalidArg (nameof referenceEvent) $"Reference Created publication does not accept {getDiscriminatedUnionCaseName eventType} events."

        let graceEvent = GraceEvent.ReferenceEvent referenceEvent
        let payload = JsonSerializer.SerializeToUtf8Bytes(graceEvent, Constants.JsonSerializerOptions)
        let message = ServiceBusMessage(payload)
        message.ContentType <- "application/json"
        message.Subject <- "GraceEvent"
        message.CorrelationId <- referenceEvent.Metadata.CorrelationId
        message.MessageId <- $"Reference/{referenceId}/Created"
        message.ApplicationProperties[ "graceEventType" ] <- getDiscriminatedUnionFullName graceEvent

        for kvp in referenceEvent.Metadata.Properties do
            message.ApplicationProperties[ kvp.Key ] <- kvp.Value

        message

    /// Publishes one persisted Reference Created event with a deterministic identity.
    let internal publishReferenceCreatedGraceEvent (referenceEvent: ReferenceEvent) =
        task {
            let requiresAcceptance = referenceCreatedRequiresBrokerAcceptance referenceEvent.Metadata

            try
                match pubSubSettings.System, pubSubSettings.AzureServiceBus with
                | GracePubSubSystem.AzureServiceBus, Some _ ->
                    let message = createReferenceCreatedServiceBusMessage referenceEvent
                    do! referencePublicationSender.Value.SendMessageAsync(message)

                    referencePublicationLog.Value.LogInformation(
                        "{CurrentInstant}: Published Reference Created event via Azure Service Bus. CorrelationId: {CorrelationId}; MessageId: {MessageId}.",
                        getCurrentInstantExtended (),
                        referenceEvent.Metadata.CorrelationId,
                        message.MessageId
                    )
                | GracePubSubSystem.AzureServiceBus, None ->
                    invalidOp "Azure Service Bus is selected for Reference Created publication, but its settings are missing."
                | otherSystem, _ ->
                    invalidOp $"Reference Created publication requires Azure Service Bus, but Grace pub-sub is {getDiscriminatedUnionCaseName otherSystem}."
            with
            | ex when not requiresAcceptance ->
                referencePublicationLog.Value.LogError(
                    ex,
                    "{CurrentInstant}: Best-effort Reference Created publication failed before stable identity propagation. CorrelationId: {CorrelationId}.",
                    getCurrentInstantExtended (),
                    referenceEvent.Metadata.CorrelationId
                )
        }
        :> Task

    /// Wraps manifest save contribution plan records exchanged by actor queries or projections.
    type ManifestSaveContributionPlan =
        {
            RepositoryId: RepositoryId
            ReferenceId: ReferenceId
            Manifest: FileManifest
            CounterCommand: RepositoryContentCounterCommand
            WorkflowRanges: ManifestContributionWorkflowRange array
        }

    /// Coordinates manifest contribution operation id logic for the Reference actor.
    let private manifestContributionOperationId (referenceId: ReferenceId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) =
        RepositoryContentCounterOperationId $"reference:{referenceId:N}:{storagePoolId}:{manifestAddress}"

    /// Coordinates repository content counter primary key logic for the Reference actor.
    let private repositoryContentCounterPrimaryKey (repositoryId: RepositoryId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) =
        $"{repositoryId:N}|{storagePoolId}|{manifestAddress}"

    /// Coordinates manifest contribution workflow primary key logic for the Reference actor.
    let private manifestContributionWorkflowPrimaryKey (repositoryId: RepositoryId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) =
        $"{repositoryId:N}|{storagePoolId}|{manifestAddress}"

    /// Coordinates counter command direction logic for the Reference actor.
    let private counterCommandDirection command =
        match command with
        | RepositoryContentCounterCommand.AddReference _ -> ManifestContributionDirection.Increment
        | RepositoryContentCounterCommand.RemoveReference _ -> ManifestContributionDirection.Decrement

    /// Coordinates workflow operation id logic for the Reference actor.
    let private workflowOperationId (referenceId: ReferenceId) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) direction =
        match direction with
        | ManifestContributionDirection.Increment ->
            ManifestContributionWorkflowOperationId $"reference:{referenceId:N}:{storagePoolId}:{manifestAddress}:fanout"
        | ManifestContributionDirection.Decrement ->
            ManifestContributionWorkflowOperationId $"reference-expiry:{referenceId:N}:{storagePoolId}:{manifestAddress}:fanout"

    /// Coordinates workflow ranges for manifest logic for the Reference actor.
    let private workflowRangesForManifest (manifest: FileManifest) =
        let storagePoolId = manifest.StoragePoolId
        let seenContentBlocks = HashSet<ContentBlockAddress>()
        let ranges = ResizeArray<ManifestContributionWorkflowRange>()
        let mutable index = 0

        while index < manifest.Blocks.Count do
            let block = manifest.Blocks[index]

            if seenContentBlocks.Add block.Address then
                ranges.Add({ StoragePoolId = storagePoolId; ContentBlockAddress = block.Address })

            index <- index + 1

        ranges.ToArray()

    /// Coordinates workflow start command for plan logic for the Reference actor.
    let private workflowStartCommandForPlan plan counterRevision =
        let direction = counterCommandDirection plan.CounterCommand

        ManifestContributionWorkflowCommand.Start(
            workflowOperationId plan.ReferenceId plan.Manifest.StoragePoolId plan.Manifest.ManifestAddress direction,
            plan.RepositoryId,
            plan.Manifest.StoragePoolId,
            plan.Manifest.ManifestAddress,
            direction,
            plan.WorkflowRanges,
            counterRevision
        )

    let private planManifestReferences
        repositoryId
        referenceId
        (manifestReferences: DirectoryVersion.ManifestReferenceForSaveBoundary seq)
        : ManifestSaveContributionPlan list
        =
        manifestReferences
        |> Seq.distinctBy (fun manifestReference -> manifestReference.Manifest.StoragePoolId, manifestReference.Manifest.ManifestAddress)
        |> Seq.map (fun manifestReference -> manifestReference.Manifest)
        |> Seq.toList
        |> List.map (fun manifest ->
            let operationId = manifestContributionOperationId referenceId manifest.StoragePoolId manifest.ManifestAddress

            {
                RepositoryId = repositoryId
                ReferenceId = referenceId
                Manifest = manifest
                CounterCommand =
                    RepositoryContentCounterCommand.AddReference(operationId, repositoryId, manifest.StoragePoolId, manifest.ManifestAddress, manifest.Size)
                WorkflowRanges = workflowRangesForManifest manifest
            })

    /// Plans plan manifest save boundary for directory versions work for the Reference actor workflow.
    let planManifestSaveBoundaryForDirectoryVersions repositoryId referenceId (directoryVersions: DirectoryVersion seq) correlationId =
        let directoryVersionArray = directoryVersions |> Seq.toArray
        let manifestReferences = ResizeArray<DirectoryVersion.ManifestReferenceForSaveBoundary>()
        let mutable index = 0
        let mutable error: GraceError option = None

        while index < directoryVersionArray.Length
              && error.IsNone do
            match DirectoryVersion.getManifestReferencesForSaveBoundary directoryVersionArray[index] correlationId with
            | Error graceError -> error <- Some graceError
            | Ok directoryManifestReferences -> manifestReferences.AddRange directoryManifestReferences

            index <- index + 1

        match error with
        | Some graceError -> Error graceError
        | None -> Ok(planManifestReferences repositoryId referenceId manifestReferences)

    /// Validates recursive directory versions complete before the operation continues.
    let validateRecursiveDirectoryVersionsComplete rootDirectoryVersionId (directoryVersions: DirectoryVersion seq) correlationId =
        let directoryVersionArray = directoryVersions |> Seq.toArray

        let directoryVersionIds =
            HashSet<DirectoryVersionId>(
                directoryVersionArray
                |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
            )

        if not (directoryVersionIds.Contains rootDirectoryVersionId) then
            Error(
                (GraceError.Create "Recursive directory traversal did not include the root DirectoryVersion." correlationId)
                    .enhance (nameof DirectoryVersionId, rootDirectoryVersionId)
            )
        else
            let missingChild =
                directoryVersionArray
                |> Seq.collect (fun directoryVersion ->
                    directoryVersion.Directories
                    |> Seq.map (fun childDirectoryVersionId -> directoryVersion, childDirectoryVersionId))
                |> Seq.tryFind (fun (_, childDirectoryVersionId) -> not (directoryVersionIds.Contains childDirectoryVersionId))

            match missingChild with
            | Some (parentDirectoryVersion, childDirectoryVersionId) ->
                Error(
                    (GraceError.Create "Recursive directory traversal did not include a declared child DirectoryVersion." correlationId)
                        .enhance(nameof DirectoryVersionId, rootDirectoryVersionId)
                        .enhance("ParentDirectoryVersionId", parentDirectoryVersion.DirectoryVersionId)
                        .enhance ("ChildDirectoryVersionId", childDirectoryVersionId)
                )
            | None -> Ok directoryVersionArray

    /// Plans plan manifest save boundary for recursive directory versions work for the Reference actor workflow.
    let planManifestSaveBoundaryForRecursiveDirectoryVersions repositoryId referenceId rootDirectoryVersionId directoryVersions correlationId =
        match validateRecursiveDirectoryVersionsComplete rootDirectoryVersionId directoryVersions correlationId with
        | Error graceError -> Error graceError
        | Ok completeDirectoryVersions -> planManifestSaveBoundaryForDirectoryVersions repositoryId referenceId completeDirectoryVersions correlationId

    /// Plans plan manifest save boundary work for the Reference actor workflow.
    let planManifestSaveBoundary repositoryId referenceId (directoryVersion: DirectoryVersion) correlationId =
        planManifestSaveBoundaryForDirectoryVersions repositoryId referenceId [ directoryVersion ] correlationId

    /// Completes Reference physical deletion in order: remove its `ReferenceRoot` edge, run `afterRootRemoval` (which
    /// hands a logically deleted Reference's root, or an expired Save's or Checkpoint's, to reclaim), then clear its
    /// state. Because the clear is last, a retry after a crash anywhere before it repeats the hand-off. The
    /// DirectoryVersion's own reclaim releases manifests.
    let internal completeReferencePhysicalDeletion (removeReferenceRoot: unit -> Task) (afterRootRemoval: unit -> Task) (clearReferenceState: unit -> Task) =
        task {
            do! removeReferenceRoot ()
            do! afterRootRemoval ()
            do! clearReferenceState ()
        }

    /// Validates reference root directory version hashes before the operation continues.
    let validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryId sha256Hash blake3Hash (directoryVersion: DirectoryVersion) =
        let rootRelativePath = directoryVersion.RelativePath

        let isRootDirectoryRelativePath =
            rootRelativePath = Constants.RootDirectoryPath
            || rootRelativePath = "/"

        let directoryVersionBlake3IsEmpty = String.IsNullOrWhiteSpace(string directoryVersion.Blake3Hash)
        let commandBlake3IsEmpty = String.IsNullOrWhiteSpace(string blake3Hash)

        if directoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
            Error(
                (GraceError.Create "Reference root DirectoryVersion does not exist." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance (nameof DirectoryVersionId, directoryId)
            )
        elif not isRootDirectoryRelativePath then
            Error(
                (GraceError.Create "Reference root DirectoryVersion must use the repository root path." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance(nameof DirectoryVersionId, directoryId)
                    .enhance (nameof RelativePath, directoryVersion.RelativePath)
            )
        elif directoryVersionBlake3IsEmpty then
            Error(
                (GraceError.Create "Reference root DirectoryVersion must include Blake3Hash before reference creation." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance (nameof DirectoryVersionId, directoryId)
            )
        elif commandBlake3IsEmpty then
            Error(
                (GraceError.Create "Reference command must include the root DirectoryVersion Blake3Hash." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance (nameof DirectoryVersionId, directoryId)
            )
        elif directoryVersion.Sha256Hash <> sha256Hash then
            Error(
                (GraceError.Create "Reference command Sha256Hash does not match the root DirectoryVersion Sha256Hash." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance(nameof DirectoryVersionId, directoryId)
                    .enhance (nameof Sha256Hash, sha256Hash)
            )
        elif directoryVersion.Blake3Hash <> blake3Hash then
            Error(
                (GraceError.Create "Reference command Blake3Hash does not match the root DirectoryVersion Blake3Hash." correlationId)
                    .enhance(nameof RepositoryId, repositoryId)
                    .enhance(nameof DirectoryVersionId, directoryId)
                    .enhance (nameof Blake3Hash, blake3Hash)
            )
        else
            Ok()

    /// Validates the root DirectoryVersion state a new Reference names before the operation continues.
    ///
    /// Missing, condemned, and other-repository roots get the typed missing answer naming the root so
    /// a Save can rebuild its tree with fresh ids.
    let validateReferenceRootDirectoryVersion
        correlationId
        repositoryId
        directoryId
        sha256Hash
        blake3Hash
        (directoryVersionDto: Grace.Types.DirectoryVersion.DirectoryVersionDto)
        =
        if MissingDirectoryVersionChecks.isMissingOrCondemned directoryVersionDto
           || directoryVersionDto.DirectoryVersion.RepositoryId
              <> repositoryId then
            let missingIds = if directoryId = DirectoryVersionId.Empty then [] else [ directoryId ]

            (GraceError.Create "Reference root DirectoryVersion does not exist." correlationId)
                .enhance(nameof RepositoryId, repositoryId)
                .enhance (nameof DirectoryVersionId, directoryId)
            |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo missingIds
            |> Error
        else
            validateReferenceRootDirectoryVersionHashes correlationId repositoryId directoryId sha256Hash blake3Hash directoryVersionDto.DirectoryVersion

    /// Reports whether a Create command is an exact retry of the durable Reference under the same identity. The Library
    /// anchor is left out: a retry re-reads the Library catalog and may carry a later anchor, and the Reference keeps
    /// the anchor from the write that created it.
    let internal createCommandMatchesReference (referenceDto: ReferenceDto) command =
        match command with
        | Create (referenceId, ownerId, organizationId, repositoryId, branchId, directoryId, sha256Hash, blake3Hash, referenceType, referenceText, links, _) ->
            referenceDto.UpdatedAt.IsSome
            && referenceDto.ReferenceId = referenceId
            && referenceDto.OwnerId = ownerId
            && referenceDto.OrganizationId = organizationId
            && referenceDto.RepositoryId = repositoryId
            && referenceDto.BranchId = branchId
            && referenceDto.DirectoryId = directoryId
            && referenceDto.Sha256Hash = sha256Hash
            && referenceDto.Blake3Hash = blake3Hash
            && referenceDto.ReferenceType = referenceType
            && referenceDto.ReferenceText = referenceText
            && (referenceDto.Links |> Seq.toArray) = (links |> Seq.toArray)
        | _ -> false

    /// Finds the durable reveal event for the supplied operation id so reveal retries do not depend on correlation ids.
    let internal tryFindRevealEventByOperationId operationId (events: seq<ReferenceEvent>) =
        events
        |> Seq.tryPick (fun referenceEvent ->
            match referenceEvent.Event with
            | Revealed (eventOperationId, revealedBy, reason, fromVisibility, toVisibility) when eventOperationId = operationId ->
                Some(referenceEvent.Metadata, revealedBy, reason, fromVisibility, toVisibility)
            | _ -> None)

    /// Checks whether an already-persisted reveal event represents the same semantic reveal command.
    let internal revealEventMatchesCommand operationId reason revealedBy toVisibility (events: seq<ReferenceEvent>) =
        match tryFindRevealEventByOperationId operationId events with
        | Some (_, eventRevealedBy, eventReason, _, eventToVisibility) ->
            String.Equals(eventReason, reason, StringComparison.Ordinal)
            && String.Equals(eventRevealedBy, revealedBy, StringComparison.Ordinal)
            && eventToVisibility = toVisibility
        | None -> false

    /// Builds the Created event that a validated Create command stores. The command's Library anchor, present when its
    /// creation path read the Library catalog, is stored on the event as internal metadata; no public route returns it.
    let internal createdEventFor command =
        match command with
        | Create (referenceId,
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
                  libraryAnchor) ->
            Created(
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
                System.Text.Json.Serialization.Skippable.ofOption libraryAnchor
            )
        | other -> invalidArg (nameof command) $"Only a Create command builds a Created event, not {getDiscriminatedUnionCaseName other}."

    /// Derives the versioned stable reminder identity for one Reference's automatic physical deletion.
    let internal automaticPhysicalDeletionReminderId (repositoryId: RepositoryId) (referenceId: ReferenceId) =
        let seed = $"grace.reference-automatic-physical-deletion.v1|{repositoryId:N}|{referenceId:N}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed))
        let guidBytes = hash[0..15]
        guidBytes[7] <- (guidBytes[7] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        ReminderId(guidBytes)

    /// Compares only stable Reference target facts while allowing the first durable reminder metadata to remain unchanged.
    let internal automaticPhysicalDeletionReminderMatches (requested: ReminderDto) (existing: ReminderDto) =
        requested.ReminderId = existing.ReminderId
        && requested.ActorName = existing.ActorName
        && requested.ActorId = existing.ActorId
        && requested.OwnerId = existing.OwnerId
        && requested.OrganizationId = existing.OrganizationId
        && requested.RepositoryId = existing.RepositoryId
        && requested.ReminderType = existing.ReminderType
        && match requested.State, existing.State with
           | ReminderState.ReferencePhysicalDeletion requestedState, ReminderState.ReferencePhysicalDeletion existingState ->
               requestedState.RepositoryId = existingState.RepositoryId
               && requestedState.BranchId = existingState.BranchId
               && requestedState.DirectoryVersionId = existingState.DirectoryVersionId
               && requestedState.Sha256Hash = existingState.Sha256Hash
               && requestedState.Blake3Hash = existingState.Blake3Hash
           | _ -> false

    /// Attempts to create manifest contribution start and returns no value when the required invariant is not met.
    let tryCreateManifestContributionStart plan intent =
        match intent with
        | RepositoryContentCounterIntent.IncrementManifestReferenceCount (repositoryId, storagePoolId, manifestAddress, counterRevision) when
            repositoryId = plan.RepositoryId
            && storagePoolId = plan.Manifest.StoragePoolId
            && manifestAddress = plan.Manifest.ManifestAddress
            && counterCommandDirection plan.CounterCommand = ManifestContributionDirection.Increment
            ->
            Some(workflowStartCommandForPlan plan counterRevision)
        | RepositoryContentCounterIntent.DecrementManifestReferenceCount (repositoryId, storagePoolId, manifestAddress, counterRevision) when
            repositoryId = plan.RepositoryId
            && storagePoolId = plan.Manifest.StoragePoolId
            && manifestAddress = plan.Manifest.ManifestAddress
            && counterCommandDirection plan.CounterCommand = ManifestContributionDirection.Decrement
            ->
            Some(workflowStartCommandForPlan plan counterRevision)
        | _ -> None

    /// Creates workflow work only from the counter decision's revision-bearing zero-crossing intent.
    let tryCreateManifestContributionStartForCounterDecision plan (decision: RepositoryContentCounterDecision) _events =
        decision.Intents
        |> List.tryPick (tryCreateManifestContributionStart plan)

    /// Builds repository content counter actor data needed by the Reference actor.
    let private createRepositoryContentCounterActor repositoryId storagePoolId manifestAddress correlationId =
        orleansClient.CreateActorProxyWithCorrelationId<IRepositoryContentCounterActor>(
            repositoryContentCounterPrimaryKey repositoryId storagePoolId manifestAddress,
            correlationId
        )

    /// Builds manifest contribution workflow actor data needed by the Reference actor.
    let private createManifestContributionWorkflowActor repositoryId storagePoolId manifestAddress correlationId =
        orleansClient.CreateActorProxyWithCorrelationId<IManifestContributionWorkflowActor>(
            manifestContributionWorkflowPrimaryKey repositoryId storagePoolId manifestAddress,
            correlationId
        )

    /// Applies manifest contribution boundary changes to the Reference actor state.
    let private applyManifestContributionBoundary (plans: ManifestSaveContributionPlan list) (metadata: EventMetadata) =
        task {
            let planArray = plans |> List.toArray
            let mutable planIndex = 0
            let mutable error: GraceError option = None

            while planIndex < planArray.Length && error.IsNone do
                let plan = planArray[planIndex]

                let counterActor =
                    createRepositoryContentCounterActor plan.RepositoryId plan.Manifest.StoragePoolId plan.Manifest.ManifestAddress metadata.CorrelationId

                match! counterActor.Handle plan.CounterCommand metadata with
                | Error graceError -> error <- Some graceError
                | Ok counterReturnValue ->
                    let! counterEvents = counterActor.GetEvents metadata.CorrelationId

                    match tryCreateManifestContributionStartForCounterDecision plan counterReturnValue.ReturnValue counterEvents with
                    | None -> ()
                    | Some startCommand ->
                        let workflowActor =
                            createManifestContributionWorkflowActor
                                plan.RepositoryId
                                plan.Manifest.StoragePoolId
                                plan.Manifest.ManifestAddress
                                metadata.CorrelationId

                        match startCommand with
                        | ManifestContributionWorkflowCommand.Start (operationId,
                                                                     repositoryId,
                                                                     storagePoolId,
                                                                     manifestAddress,
                                                                     direction,
                                                                     ranges,
                                                                     counterRevision) ->
                            match! workflowActor.Start operationId repositoryId storagePoolId manifestAddress direction ranges counterRevision metadata with
                            | Ok _ -> ()
                            | Error graceError -> error <- Some graceError
                        | _ -> error <- Some(GraceError.Create "Manifest contribution save boundary expected a workflow start command." metadata.CorrelationId)

                planIndex <- planIndex + 1

            match error with
            | Some graceError -> return Error graceError
            | None -> return Ok()
        }

    /// Implements the Orleans grain for reference actor.
    type ReferenceActor
        (
            [<PersistentState(StateName.Reference, Constants.GraceActorStorage)>] state: IPersistentState<List<ReferenceEvent>>,
            exactRelationships: IExactRelationshipStore
        ) =
        inherit Grain()

        static let actorName = ActorName.Reference

        let log = loggerFactory.CreateLogger("Reference.Actor")

        let mutable currentCommand = String.Empty

        let mutable referenceDto = ReferenceDto.Default

        /// What this activation knows about storage after its last state write. A failed write leaves it `Unknown`
        /// until a later turn resolves it.
        let mutable stateWrite = StateWriteOutcome.Known

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Requests deactivation without exposing the inherited protected call to a task state machine.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        override this.OnActivateAsync(ct) =
            task {
                let activateStartTime = getCurrentInstant ()

                logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

                referenceDto <-
                    state.State
                    |> Seq.fold (fun referenceDto event -> ReferenceDto.UpdateDto event referenceDto) referenceDto
            }
            :> Task

        interface IGraceReminderWithGuidKey with
            /// Schedules a Grace reminder.
            member this.ScheduleReminderAsync reminderType delay state correlationId =
                task {
                    let reminderDto =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            referenceDto.OwnerId
                            referenceDto.OrganizationId
                            referenceDto.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            state
                            correlationId

                    do! createReminder reminderDto
                }
                :> Task

            /// Receives a Grace reminder.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    this.correlationId <- reminder.CorrelationId
                    do! this.EnsureStateResolvedAsync()

                    match reminder.ReminderType, reminder.State with
                    | ReminderTypes.PhysicalDeletion, ReminderState.ReferencePhysicalDeletion physicalDeletionReminderState when
                        stateWrite <> StateWriteOutcome.Known
                        ->
                        // Wait before trusting the logical delete, testing the deletion identity or handing the root to
                        // reclaim. An unconfirmed delete may have lost (#1401, Decision 45A), and an Ok here would delete the
                        // only Reminder that expires the Reference.
                        return
                            Error(
                                (GraceError.Create
                                    "Reference state is still being confirmed after a failed write; retry."
                                    physicalDeletionReminderState.CorrelationId)
                                    .enhance ("IsRetryable", "true")
                            )
                    | ReminderTypes.PhysicalDeletion, ReminderState.ReferencePhysicalDeletion physicalDeletionReminderState when
                        referenceDto.DeletedAt.IsSome
                        && reminder.ReminderId = automaticPhysicalDeletionReminderId referenceDto.RepositoryId referenceDto.ReferenceId
                        ->
                        // A Save or Checkpoint expiry that fires after the Reference was logically deleted does nothing.
                        // The deletion scheduled its own reminder, due when the logical-delete period ends, and that one
                        // deletes the Reference and hands its root to reclaim.
                        log.LogInformation(
                            "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Skipped automatic expiry for a logically deleted reference; its deletion reminder deletes it; RepositoryId: {RepositoryId}; ReferenceId: {ReferenceId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            physicalDeletionReminderState.CorrelationId,
                            referenceDto.RepositoryId,
                            referenceDto.ReferenceId
                        )

                        return Ok()
                    | ReminderTypes.PhysicalDeletion, ReminderState.ReferencePhysicalDeletion physicalDeletionReminderState when
                        reminder.ReminderId
                        <> automaticPhysicalDeletionReminderId physicalDeletionReminderState.RepositoryId (this.GetPrimaryKey())
                        && not (
                            PhysicalDeletionGuard.isCurrentDeletion
                                PhysicalDeletionGuard.referenceDeletionEvent
                                state.State
                                physicalDeletionReminderState.CorrelationId
                        )
                        ->
                        // Only a logical delete schedules a deletion reminder under another id, and it does so before it
                        // writes the delete. Unless that delete is the Reference's current one, this reminder outlived a
                        // delete that never committed, one that was undone, or one a later delete replaced (#1405), so
                        // the Reference is retained; a later delete's own reminder deletes it when its retention ends.
                        // The rewrite comes first, because an Ok here deletes the only reminder that could finish a delete
                        // whose write lands late (#1401, 1401R1).
                        do! this.RewriteStoredEventsAsync()

                        log.LogInformation(
                            "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Kept a reference whose logical delete isn't current; RepositoryId: {RepositoryId}; ReferenceId: {ReferenceId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            physicalDeletionReminderState.CorrelationId,
                            physicalDeletionReminderState.RepositoryId,
                            this.GetPrimaryKey()
                        )

                        return Ok()
                    | ReminderTypes.PhysicalDeletion, ReminderState.ReferencePhysicalDeletion physicalDeletionReminderState ->

                        this.correlationId <- physicalDeletionReminderState.CorrelationId

                        let referenceId =
                            if referenceDto.ReferenceId = ReferenceId.Empty then
                                this.GetPrimaryKey()
                            else
                                referenceDto.ReferenceId

                        // Nothing is removed until storage has accepted this activation's events under a new ETag, so a delete
                        // or undelete still on its way from an earlier activation can no longer be saved (#1401, 1401R1).
                        do! this.RewriteStoredEventsAsync()

                        // Every delivery checks here, immediately before it removes the ReferenceRoot, and the answer is the
                        // cutoff for this delivery (#1219, 1219R7). Do no other work between the check and the removal.
                        match! this.ExpiryHeldUntilAsync reminder with
                        | Some heldUntil ->
                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Held automatic expiry until {heldUntil} because the repository was deleted; RepositoryId: {RepositoryId}; ReferenceId: {ReferenceId}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                heldUntil,
                                referenceDto.RepositoryId,
                                referenceDto.ReferenceId
                            )

                            return Error(Reminder.heldExpiryError heldUntil physicalDeletionReminderState.CorrelationId)
                        | None ->
                            do!
                                completeReferencePhysicalDeletion
                                    (fun () ->
                                        task {
                                            let relationship =
                                                ExactRelationship.ReferenceRoot
                                                    {
                                                        RepositoryId = physicalDeletionReminderState.RepositoryId
                                                        RootDirectoryVersionId = physicalDeletionReminderState.DirectoryVersionId
                                                        ReferenceId = referenceId
                                                    }

                                            let! _ = exactRelationships.EnsureAbsentAsync(relationship, CancellationToken.None)

                                            match! exactRelationships.VerifyAsync(relationship, CancellationToken.None) with
                                            | ExactRelationshipPresence.Absent -> ()
                                            | ExactRelationshipPresence.Present ->
                                                invalidOp $"Reference-root relationship remained present for Reference {referenceId}."
                                        })
                                    (fun () ->
                                        task {
                                            // A logically deleted Reference (the branch cascade) and an expired Save or
                                            // Checkpoint hand their root to reclaim. A redelivery that finds no stored
                                            // Reference hands off nothing: the delivery that cleared it already did.
                                            let handsRootToReclaim =
                                                referenceDto.DeletedAt.IsSome
                                                || (referenceDto.ReferenceId <> ReferenceId.Empty
                                                    && (referenceDto.ReferenceType = ReferenceType.Save
                                                        || referenceDto.ReferenceType = ReferenceType.Checkpoint))

                                            if handsRootToReclaim then
                                                do!
                                                    DirectoryVersion.scheduleReclaimAsync
                                                        (DirectoryVersion.rootReclaimReminderId
                                                            physicalDeletionReminderState.RepositoryId
                                                            referenceId
                                                            physicalDeletionReminderState.DirectoryVersionId)
                                                        physicalDeletionReminderState.DirectoryVersionId
                                                        referenceDto.OwnerId
                                                        referenceDto.OrganizationId
                                                        physicalDeletionReminderState.RepositoryId
                                                        $"Reference {referenceId} was physically deleted."
                                                        physicalDeletionReminderState.CorrelationId

                                            // Mark the branch as needing to update its latest references.
                                            let branchActorProxy =
                                                Branch.CreateActorProxy
                                                    physicalDeletionReminderState.BranchId
                                                    physicalDeletionReminderState.RepositoryId
                                                    this.correlationId

                                            do! branchActorProxy.MarkForRecompute physicalDeletionReminderState.CorrelationId
                                        }
                                        :> Task)
                                    (fun () -> this.ClearStateWhenKnownAsync())

                            log.LogInformation(
                                "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Deleted physical state for reference; RepositoryId: {RepositoryId}; BranchId: {BranchId}; ReferenceId: {ReferenceId}; DirectoryVersionId: {DirectoryVersionId}; deleteReason: {deleteReason}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                physicalDeletionReminderState.CorrelationId,
                                physicalDeletionReminderState.RepositoryId,
                                physicalDeletionReminderState.BranchId,
                                referenceId,
                                physicalDeletionReminderState.DirectoryVersionId,
                                physicalDeletionReminderState.DeleteReason
                            )

                            this.DeactivateActorOnIdle()
                            return Ok()
                    | reminderType, state ->
                        return
                            Error(
                                (GraceError.Create
                                    $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminderType} with state {getDiscriminatedUnionCaseName state}."
                                    this.correlationId)
                                    .enhance ("IsRetryable", "false")
                            )
                }

        /// Returns the later time this Save's or Checkpoint's automatic expiry is due, when its repository's deletion holds
        /// it and it is still readable (#1219, 1219O1 and 1219R4). An expiry interrupted after it removed the ReferenceRoot
        /// finishes, unless the root was restored and its DirectoryVersion is neither erased nor marked for deletion.
        ///
        /// The root is read before the DirectoryVersion. Reclaim checks for a root and marks the DirectoryVersion in one
        /// turn, so a turn that found no root has marked it by the time this read is answered, and a later turn finds the
        /// root. Read the other way round, reclaim could mark it after both reads passed.
        ///
        /// `GetExpiryHold`'s answer is the cutoff for this delivery (1219R7): a repository deletion that commits after it doesn't
        /// stop this delivery. A redelivery asks again. `ReceiveReminderAsync` has already answered for an unconfirmed state write
        /// and for a logically deleted Reference.
        member private this.ExpiryHeldUntilAsync(reminder: ReminderDto) : Task<Instant option> =
            task {
                let expires =
                    (referenceDto.ReferenceType = ReferenceType.Save
                     || referenceDto.ReferenceType = ReferenceType.Checkpoint)
                    && reminder.ReminderId = automaticPhysicalDeletionReminderId referenceDto.RepositoryId referenceDto.ReferenceId

                if not expires then
                    return None
                else
                    let repositoryActor = Repository.CreateActorProxy referenceDto.RepositoryId reminder.CorrelationId
                    let isCheckpoint = (referenceDto.ReferenceType = ReferenceType.Checkpoint)

                    match! repositoryActor.GetExpiryHold isCheckpoint reminder.ReminderTime reminder.CorrelationId with
                    | None -> return None
                    | Some heldUntil when heldUntil <= getCurrentInstant () -> return None
                    | Some heldUntil ->
                        let root =
                            ExactRelationship.ReferenceRoot
                                {
                                    RepositoryId = referenceDto.RepositoryId
                                    RootDirectoryVersionId = referenceDto.DirectoryId
                                    ReferenceId = referenceDto.ReferenceId
                                }

                        match! exactRelationships.VerifyAsync(root, CancellationToken.None) with
                        | ExactRelationshipPresence.Absent -> return None
                        | ExactRelationshipPresence.Present ->
                            let directoryVersionActor =
                                DirectoryVersion.CreateActorProxy referenceDto.DirectoryId referenceDto.RepositoryId reminder.CorrelationId

                            let! directoryVersionDto = directoryVersionActor.Get reminder.CorrelationId

                            return
                                if directoryVersionDto.DirectoryVersion.DirectoryVersionId = referenceDto.DirectoryId
                                   && directoryVersionDto.DeletedAt.IsNone then
                                    Some heldUntil
                                else
                                    None
            }

        /// Rebuilds the snapshot from the winning events so the reminder checks the saved logical delete.
        /// A lagging read leaves the tentative snapshot in place and blocks physical deletion.
        ///
        /// When this activation's event lost to another activation's `RewriteStoredEventsAsync`, storage has a new ETag and no
        /// new event, and the longer history that `resolveAsync` waits for may never come. This activation is then dropped, so
        /// the next call starts from storage.
        member private this.EnsureStateResolvedAsync() : Task =
            task {
                if stateWrite <> StateWriteOutcome.Known then
                    let! knowledge = StateWriteOutcome.resolveAsync state stateWrite

                    stateWrite <- knowledge

                    referenceDto <-
                        state.State
                        |> Seq.fold (fun referenceDto event -> ReferenceDto.UpdateDto event referenceDto) ReferenceDto.Default

                    match knowledge with
                    | StateWriteOutcome.AwaitingRead originalEtag when state.RecordExists && state.Etag <> originalEtag -> this.DeactivateActorOnIdle()
                    | _ -> ()
            }

        /// Saves this Reference's events unchanged under the ETag this activation holds, before a Reminder acts on them (#1401,
        /// 1401R1). An earlier activation's write can time out and still reach storage after this one read the Reference. If
        /// it arrived first, this write is refused. If it arrives later, it is refused, because the ETag has changed.
        ///
        /// A refused or unanswered write raises and drops this activation, so the Reminder is kept and its next delivery reads
        /// the Reference again. A cleared Reference is never written: it can still have an ETag, and a write would bring it
        /// back.
        member private this.RewriteStoredEventsAsync() : Task =
            task {
                if state.RecordExists then
                    stateWrite <- StateWriteOutcome.Unknown

                    try
                        do! state.WriteStateAsync()
                        stateWrite <- StateWriteOutcome.Known
                    with
                    | ex ->
                        this.DeactivateActorOnIdle()

                        ExceptionDispatchInfo.Capture(ex).Throw()
            }

        /// Clears this Reference's state once storage is known to hold it under a current ETag.
        member private this.ClearStateWhenKnownAsync() : Task =
            if stateWrite <> StateWriteOutcome.Known then
                Task.FromException(InvalidOperationException "Reference state is still being confirmed after a failed write; retry.")
            else
                state.ClearStateAsync()

        /// Applies one persisted Reference event to this activation's in-memory state. The event is published unless
        /// `publish` is false.
        member private this.ApplyEvent(referenceEvent: ReferenceEvent, publish: bool) =
            task {
                let correlationId = referenceEvent.Metadata.CorrelationId

                try
                    /// Persists the event and refreshes this activation before any publication attempt.
                    let persistEvent () =
                        task {
                            // A write waits until storage is known to hold this activation's state and its ETag is
                            // current.
                            if stateWrite <> StateWriteOutcome.Known then
                                invalidOp "Reference state is still being confirmed after a failed write; retry."

                            state.State.Add(referenceEvent)
                            stateWrite <- StateWriteOutcome.Unknown
                            do! state.WriteStateAsync()
                            stateWrite <- StateWriteOutcome.Known

                            referenceDto <-
                                referenceDto
                                |> ReferenceDto.UpdateDto referenceEvent
                        }
                        :> Task

                    match referenceEvent.Event with
                    | ReferenceEventType.Revealed (_, _, _, _, ResourceVisibility.Public) when referenceDto.ReferenceType = ReferenceType.Promotion ->
                        let branchActorProxy = Branch.CreateActorProxy referenceDto.BranchId referenceDto.RepositoryId correlationId
                        do! branchActorProxy.MarkForRecompute correlationId
                    | _ -> ()

                    match referenceEvent.Event with
                    | ReferenceEventType.Created _ ->
                        do! persistReferenceCreatedThenPublish persistEvent (fun () -> publishReferenceCreatedGraceEvent referenceEvent)
                    | _ ->
                        do! persistEvent ()

                        if publish then
                            do! publishGraceEvent (GraceEvent.ReferenceEvent referenceEvent) referenceEvent.Metadata

                    let graceReturnValue =
                        (GraceReturnValue.Create referenceDto correlationId)
                            .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                            .enhance(nameof BranchId, referenceDto.BranchId)
                            .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                            .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                            .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                            .enhance (nameof ReferenceEventType, getDiscriminatedUnionFullName referenceEvent.Event)

                    return Ok graceReturnValue
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Failed to apply event {eventType} for reference {referenceId} in repository {repositoryId} on branch {branchId} with directory version {directoryVersionId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        getDiscriminatedUnionCaseName referenceEvent.Event,
                        referenceDto.ReferenceId,
                        referenceDto.RepositoryId,
                        referenceDto.BranchId,
                        referenceDto.DirectoryId
                    )

                    let graceError =
                        (GraceError.CreateWithException ex (getErrorMessage ReferenceError.FailedWhileApplyingEvent) correlationId)
                            .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                            .enhance(nameof BranchId, referenceDto.BranchId)
                            .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                            .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                            .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                            .enhance (nameof ReferenceEventType, getDiscriminatedUnionFullName referenceEvent.Event)

                    return
                        match referenceEvent.Event with
                        | ReferenceEventType.Created _ -> Error(graceError.enhance ("IsRetryable", "true"))
                        | _ -> Error graceError
            }

        interface IHasRepositoryId with
            /// Returns the repository id recorded in this Reference actor state.
            member this.GetRepositoryId correlationId = referenceDto.RepositoryId |> returnTask

        interface IReferenceActor with
            /// Reports whether this Reference actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId

                task {
                    do! this.EnsureStateResolvedAsync()

                    return
                        not
                        <| referenceDto.ReferenceId.Equals(ReferenceDto.Default.ReferenceId)
                }

            /// Returns the current Reference actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId

                task {
                    do! this.EnsureStateResolvedAsync()
                    return referenceDto
                }

            /// Returns reference type data from the Reference actor state or related storage.
            member this.GetReferenceType correlationId =
                this.correlationId <- correlationId
                referenceDto.ReferenceType |> returnTask

            /// Converges the existing Save or Checkpoint automatic-expiry reminder through its stable Reminder actor.
            member this.EnsureAutomaticPhysicalDeletionReminderAsync correlationId =
                task {
                    this.correlationId <- correlationId

                    match referenceDto.ReferenceType with
                    | ReferenceType.Save
                    | ReferenceType.Checkpoint ->
                        let repositoryActor = Repository.CreateActorProxy referenceDto.RepositoryId correlationId

                        let! repositoryDto = repositoryActor.Get correlationId

                        let days, label =
                            match referenceDto.ReferenceType with
                            | ReferenceType.Save -> repositoryDto.SaveDays, "Save"
                            | _ -> repositoryDto.CheckpointDays, "Checkpoint"

                        let reminderState: PhysicalDeletionReminderState =
                            {
                                RepositoryId = referenceDto.RepositoryId
                                BranchId = referenceDto.BranchId
                                DirectoryVersionId = referenceDto.DirectoryId
                                Sha256Hash = referenceDto.Sha256Hash
                                Blake3Hash = referenceDto.Blake3Hash
                                DeleteReason = $"{label}: automatic deletion after {days} days"
                                CorrelationId = correlationId
                            }

                        let reminderId = automaticPhysicalDeletionReminderId referenceDto.RepositoryId referenceDto.ReferenceId

                        let requestedReminder =
                            ReminderDto.CreateWithId
                                reminderId
                                actorName
                                $"{this.IdentityString}"
                                referenceDto.OwnerId
                                referenceDto.OrganizationId
                                referenceDto.RepositoryId
                                ReminderTypes.PhysicalDeletion
                                (getFutureInstant (Duration.FromDays(float days)))
                                (ReminderState.ReferencePhysicalDeletion reminderState)
                                correlationId

                        let reminderActor = Reminder.CreateActorProxy reminderId correlationId
                        let! existingReminder = reminderActor.GetOrAdd requestedReminder correlationId

                        if not (automaticPhysicalDeletionReminderMatches requestedReminder existingReminder) then
                            invalidOp
                                $"Automatic physical-deletion reminder {reminderId} targets different stable Reference data for Reference {referenceDto.ReferenceId}."
                    | _ -> ()
                }
                :> Task

            /// Republishes the original persisted Created event without rewriting Reference state.
            member this.RepublishCreated correlationId =
                task {
                    this.correlationId <- correlationId

                    match state.State
                          |> Seq.tryFind (fun referenceEvent ->
                              match referenceEvent.Event with
                              | ReferenceEventType.Created _ -> true
                              | _ -> false)
                        with
                    | None ->
                        return
                            Error(
                                (GraceError.Create (getErrorMessage ReferenceError.FailedWhileApplyingEvent) correlationId)
                                    .enhance ("IsRetryable", "true")
                            )
                    | Some createdEvent ->
                        try
                            do! publishReferenceCreatedGraceEvent createdEvent

                            return
                                Ok(
                                    (GraceReturnValue.Create referenceDto correlationId)
                                        .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                                        .enhance(nameof BranchId, referenceDto.BranchId)
                                        .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                                        .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                                        .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                                        .enhance (nameof ReferenceEventType, getDiscriminatedUnionFullName createdEvent.Event)
                                )
                        with
                        | ex ->
                            return
                                Error(
                                    (GraceError.CreateWithException ex (getErrorMessage ReferenceError.FailedWhileApplyingEvent) correlationId)
                                        .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                                        .enhance(nameof BranchId, referenceDto.BranchId)
                                        .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                                        .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                                        .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                                        .enhance ("IsRetryable", "true")
                                )
                }

            /// Reports whether this Reference actor state is marked logically deleted.
            member this.IsDeleted correlationId =
                this.correlationId <- correlationId

                task {
                    do! this.EnsureStateResolvedAsync()
                    return referenceDto.DeletedAt.IsSome
                }

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid (command: ReferenceCommand) (metadata: EventMetadata) =
                    task {
                        if state.State.Exists(fun ev -> ev.Metadata.CorrelationId = metadata.CorrelationId) then
                            if createCommandMatchesReference referenceDto command then
                                return Ok command
                            else
                                match command with
                                | Reveal (operationId, reason) when
                                    revealEventMatchesCommand operationId reason metadata.Principal ResourceVisibility.Public state.State
                                    ->
                                    return Ok command
                                // It carries the Branch Reveal's CorrelationId, which the caller may also have used for a
                                // command on this Reference. Its operationId keeps a redelivery from storing it twice.
                                | RevealWithBranch _ -> return Ok command
                                | _ -> return Error(GraceError.Create (getErrorMessage ReferenceError.DuplicateCorrelationId) metadata.CorrelationId)
                        else
                            match command with
                            | Create _ ->
                                match referenceDto.UpdatedAt with
                                | Some _ when createCommandMatchesReference referenceDto command -> return Ok command
                                | Some _ -> return Error(GraceError.Create (getErrorMessage ReferenceError.ReferenceAlreadyExists) metadata.CorrelationId)
                                | None -> return Ok command
                            | _ ->
                                match referenceDto.UpdatedAt with
                                | Some _ -> return Ok command
                                | None -> return Error(GraceError.Create (getErrorMessage ReferenceError.ReferenceIdDoesNotExist) metadata.CorrelationId)
                    }

                /// Runs Reference command decisions, applies emitted events, and persists the result.
                let processCommand (command: ReferenceCommand) (metadata: EventMetadata) =
                    /// Builds the stable Reference response metadata for one persisted or completed event.
                    let referenceReturnValue referenceEventType =
                        (GraceReturnValue.Create referenceDto metadata.CorrelationId)
                            .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                            .enhance(nameof BranchId, referenceDto.BranchId)
                            .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                            .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                            .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                            .enhance (nameof ReferenceEventType, getDiscriminatedUnionFullName referenceEventType)

                    /// Coordinates existing reference return value logic for the Reference actor.
                    let existingReferenceReturnValue () =
                        referenceReturnValue (
                            Created(
                                referenceDto.ReferenceId,
                                referenceDto.OwnerId,
                                referenceDto.OrganizationId,
                                referenceDto.RepositoryId,
                                referenceDto.BranchId,
                                referenceDto.DirectoryId,
                                referenceDto.Sha256Hash,
                                referenceDto.Blake3Hash,
                                referenceDto.ReferenceType,
                                referenceDto.ReferenceText,
                                referenceDto.Links,
                                System.Text.Json.Serialization.Skippable.Skip
                            )
                        )

                    /// Reconstructs and republishes the persisted Created event for an exact matching identity retry.
                    let republishSavedCreatedEvent () =
                        task {
                            match state.State
                                  |> Seq.tryFind (fun referenceEvent ->
                                      match referenceEvent.Event with
                                      | ReferenceEventType.Created _ -> true
                                      | _ -> false)
                                with
                            | None ->
                                return
                                    Error(
                                        (GraceError.Create (getErrorMessage ReferenceError.FailedWhileApplyingEvent) metadata.CorrelationId)
                                            .enhance ("IsRetryable", "true")
                                    )
                            | Some createdEvent ->
                                try
                                    do! publishReferenceCreatedGraceEvent createdEvent
                                    return Ok(existingReferenceReturnValue ())
                                with
                                | ex ->
                                    return
                                        Error(
                                            (GraceError.CreateWithException ex (getErrorMessage ReferenceError.FailedWhileApplyingEvent) metadata.CorrelationId)
                                                .enhance(nameof RepositoryId, referenceDto.RepositoryId)
                                                .enhance(nameof BranchId, referenceDto.BranchId)
                                                .enhance(nameof ReferenceId, referenceDto.ReferenceId)
                                                .enhance(nameof DirectoryVersionId, referenceDto.DirectoryId)
                                                .enhance(nameof ReferenceType, getDiscriminatedUnionCaseName referenceDto.ReferenceType)
                                                .enhance ("IsRetryable", "true")
                                        )
                        }

                    /// Background accounting records the relationship. Reclaim can run between this read and that write.
                    let validateRoot repositoryId directoryId sha256Hash blake3Hash =
                        task {
                            let root = DirectoryVersion.CreateActorProxy directoryId repositoryId metadata.CorrelationId
                            let! snapshot = root.Get metadata.CorrelationId
                            return validateReferenceRootDirectoryVersion metadata.CorrelationId repositoryId directoryId sha256Hash blake3Hash snapshot
                        }

                    task {
                        match command with
                        | Create _ when createCommandMatchesReference referenceDto command -> return! republishSavedCreatedEvent ()
                        | Reveal (operationId, reason)
                        | RevealWithBranch (operationId, reason) when
                            referenceDto.Visibility = ResourceVisibility.Public
                            && revealEventMatchesCommand operationId reason metadata.Principal ResourceVisibility.Public state.State
                            ->
                            return Ok(existingReferenceReturnValue ())
                        | _ ->
                            let! (referenceEventTypeResult: Result<ReferenceEventType, GraceError>) =
                                task {
                                    match command with
                                    | Create (_, _, _, repositoryId, _, directoryId, sha256Hash, blake3Hash, _, _, _, _) ->
                                        match! validateRoot repositoryId directoryId sha256Hash blake3Hash with
                                        | Ok () -> return Ok(createdEventFor command)
                                        | Error graceError -> return Error graceError
                                    | AddLink link -> return Ok(LinkAdded link)
                                    | RemoveLink link -> return Ok(LinkRemoved link)
                                    | DeleteLogical (force, deleteReason) ->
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
                                                    let repositoryActorProxy = Repository.CreateActorProxy referenceDto.RepositoryId this.correlationId

                                                    let! repositoryDto = repositoryActorProxy.Get this.correlationId
                                                    return repositoryDto.LogicalDeleteDays
                                                }

                                        let reminderState: PhysicalDeletionReminderState =
                                            {
                                                RepositoryId = referenceDto.RepositoryId
                                                BranchId = referenceDto.BranchId
                                                DirectoryVersionId = referenceDto.DirectoryId
                                                Sha256Hash = referenceDto.Sha256Hash
                                                Blake3Hash = referenceDto.Blake3Hash
                                                DeleteReason = deleteReason
                                                CorrelationId = metadata.CorrelationId
                                            }

                                        do!
                                            (this :> IGraceReminderWithGuidKey)
                                                .ScheduleReminderAsync
                                                ReminderTypes.PhysicalDeletion
                                                // A Branch delete recovered after its event was missed counts the
                                                // retention from the delete's own time, and is due at once when that has
                                                // passed (#1405, decision 13A); every other delete counts it from now.
                                                (ReferenceCascade.remainingRetention
                                                    metadata.Properties
                                                    (Duration.FromDays(float logicalDeleteDays))
                                                    (getCurrentInstant ()))
                                                (ReminderState.ReferencePhysicalDeletion reminderState)
                                                metadata.CorrelationId

                                        return Ok(LogicalDeleted(force, deleteReason))
                                    | DeletePhysical ->
                                        let relationship =
                                            ExactRelationship.ReferenceRoot
                                                {
                                                    RepositoryId = referenceDto.RepositoryId
                                                    RootDirectoryVersionId = referenceDto.DirectoryId
                                                    ReferenceId = referenceDto.ReferenceId
                                                }

                                        do!
                                            completeReferencePhysicalDeletion
                                                (fun () ->
                                                    task {
                                                        let! _ = exactRelationships.EnsureAbsentAsync(relationship, CancellationToken.None)

                                                        match! exactRelationships.VerifyAsync(relationship, CancellationToken.None) with
                                                        | ExactRelationshipPresence.Absent -> ()
                                                        | ExactRelationshipPresence.Present ->
                                                            invalidOp $"Reference-root relationship remained present for Reference {referenceDto.ReferenceId}."
                                                    })
                                                (fun () ->
                                                    publishGraceEvent (GraceEvent.ReferenceEvent { Event = PhysicalDeleted; Metadata = metadata }) metadata)
                                                (fun () -> this.ClearStateWhenKnownAsync())

                                        this.DeactivateActorOnIdle()
                                        return Ok PhysicalDeleted
                                    | Reveal (operationId, reason)
                                    | RevealWithBranch (operationId, reason) ->
                                        if String.IsNullOrWhiteSpace operationId then
                                            return Error(GraceError.Create "Reference reveal operationId is required." metadata.CorrelationId)
                                        elif referenceDto.DeletedAt.IsSome then
                                            return Error(GraceError.Create "Deleted references cannot be revealed." metadata.CorrelationId)
                                        elif referenceDto.Visibility = ResourceVisibility.Public then
                                            if revealEventMatchesCommand operationId reason metadata.Principal ResourceVisibility.Public state.State then
                                                return Error(GraceError.Create "Reference reveal operation was already applied." metadata.CorrelationId)
                                            else
                                                return Error(GraceError.Create "Reference is already public." metadata.CorrelationId)
                                        else
                                            match tryFindRevealEventByOperationId operationId state.State with
                                            | Some _ ->
                                                return
                                                    Error(
                                                        GraceError.Create
                                                            "Reference reveal operationId was already used for a different reveal."
                                                            metadata.CorrelationId
                                                    )
                                            | None ->
                                                return Ok(Revealed(operationId, metadata.Principal, reason, referenceDto.Visibility, ResourceVisibility.Public))
                                    | Undelete -> return Ok Undeleted
                                }

                            match referenceEventTypeResult with
                            | Ok ReferenceEventType.PhysicalDeleted -> return Ok(referenceReturnValue PhysicalDeleted)
                            | Ok referenceEventType ->
                                let referenceEvent: ReferenceEvent = { Event = referenceEventType; Metadata = metadata }

                                // The Branch Reveal's own event is the one notification for every Reference it reveals.
                                let publish =
                                    match command with
                                    | RevealWithBranch _ -> false
                                    | _ -> true

                                return! this.ApplyEvent(referenceEvent, publish)
                            | Error graceError -> return Error graceError
                    }

                task {
                    do! this.EnsureStateResolvedAsync()
                    currentCommand <- $"{getDiscriminatedUnionCaseName command} {getDiscriminatedUnionCaseName referenceDto.ReferenceType}"
                    this.correlationId <- metadata.CorrelationId

                    match! isValid command metadata with
                    | Ok command -> return! processCommand command metadata
                    | Error error -> return Error error
                }
