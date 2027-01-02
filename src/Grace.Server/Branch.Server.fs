namespace Grace.Server

open Giraffe
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.Security
open Grace.Server.Services
open Grace.Server.Validations
open Grace.Shared
open Grace.Shared.AnnotationLineCore
open Grace.Shared.Extensions
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Visibility
open Grace.Types
open Grace.Types.Annotation
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Diff
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.Visibility
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Library
open Grace.Shared.Validation.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Globalization
open System.Linq
open System.Text.Json
open System.Threading.Tasks

/// Contains Grace Server branch behavior and supporting helpers.
module Branch =

    let private branchHashLookupErrorItemKey = "BranchHashLookupError"

    /// GetVersion records the selected Reference separately from the caller's parameter:ReferenceId.
    let private versionReferenceIdItemKey = obj ()
    let private callerSuppliedBranchIdItemKey = "CallerSuppliedBranchId"
    let private visibleReferenceInitialScanLimit = 32
    let private visibleReferenceMaxScanLimit = 1024

    /// Identifies one live Watch subscription without treating process identity as repository identity.
    [<Struct>]
    type internal WatchSourceSubscriptionKey = { ProcessId: Guid; RepositoryId: RepositoryId; BranchId: BranchId }

    /// Identifies one transient live publication independently from the durable replay stream.
    [<Struct>]
    type internal WatchPublicationKey = { RepositoryId: RepositoryId; BranchId: BranchId; ReferenceId: ReferenceId }

    /// Retains the exact connection selected before Reference publication begins.
    type private PendingWatchPublication = { Subscription: WatchSourceSubscriptionKey; ConnectionId: string; ExpiresAtUtc: DateTimeOffset }

    let private watchSourceSuppressionLock = obj ()
    let private watchSubscriptionByConnection = Dictionary<string, WatchSourceSubscriptionKey>(StringComparer.Ordinal)
    let private watchConnectionBySubscription = Dictionary<WatchSourceSubscriptionKey, string>()
    let private pendingWatchPublications = Dictionary<WatchPublicationKey, PendingWatchPublication>()
    let private watchPublicationBindingLifetime = TimeSpan.FromMinutes(2.0)

    /// Removes one exact connection binding without disturbing a replacement registered for the same process identity.
    let private unregisterWatchSourceSubscriptionLocked connectionId =
        match watchSubscriptionByConnection.TryGetValue connectionId with
        | true, subscription ->
            watchSubscriptionByConnection.Remove connectionId |> ignore

            match watchConnectionBySubscription.TryGetValue subscription with
            | true, currentConnectionId when String.Equals(currentConnectionId, connectionId, StringComparison.Ordinal) ->
                watchConnectionBySubscription.Remove subscription |> ignore
            | _ -> ()
        | _ -> ()

    /// Binds a fresh Watch process identity to the exact authorized SignalR connection and branch subscription.
    let internal registerWatchSourceSubscription connectionId processId repositoryId branchId =
        lock watchSourceSuppressionLock (fun () ->
            unregisterWatchSourceSubscriptionLocked connectionId

            if processId <> Guid.Empty && not (String.IsNullOrWhiteSpace connectionId) then
                let subscription = { ProcessId = processId; RepositoryId = repositoryId; BranchId = branchId }

                match watchConnectionBySubscription.TryGetValue subscription with
                | true, replacedConnectionId -> watchSubscriptionByConnection.Remove replacedConnectionId |> ignore
                | _ -> ()

                watchConnectionBySubscription[subscription] <- connectionId
                watchSubscriptionByConnection[connectionId] <- subscription)

    /// Removes the disconnected connection from transient Watch source delivery state.
    let internal unregisterWatchSourceSubscription connectionId =
        lock watchSourceSuppressionLock (fun () -> unregisterWatchSourceSubscriptionLocked connectionId)

    /// Drops expired publication bindings while holding the shared transient lifecycle lock.
    let private pruneExpiredWatchPublicationsLocked now =
        pendingWatchPublications
        |> Seq.choose (fun entry -> if entry.Value.ExpiresAtUtc <= now then Some entry.Key else None)
        |> Seq.toArray
        |> Array.iter (fun key -> pendingWatchPublications.Remove key |> ignore)

    /// Captures the exact active connection before the authorized Reference change can publish its broker event.
    let internal prepareWatchPublicationSourceAt now processId repositoryId branchId referenceId =
        lock watchSourceSuppressionLock (fun () ->
            pruneExpiredWatchPublicationsLocked now
            let publication = { RepositoryId = repositoryId; BranchId = branchId; ReferenceId = referenceId }

            pendingWatchPublications.Remove publication |> ignore

            if processId = Guid.Empty then
                None
            else
                let subscription = { ProcessId = processId; RepositoryId = repositoryId; BranchId = branchId }

                match watchConnectionBySubscription.TryGetValue subscription with
                | true, connectionId ->
                    pendingWatchPublications[publication] <-
                        { Subscription = subscription; ConnectionId = connectionId; ExpiresAtUtc = now + watchPublicationBindingLifetime }

                    Some publication
                | _ -> None)

    /// Captures a source connection using the current server clock.
    let internal prepareWatchPublicationSource processId repositoryId branchId referenceId =
        prepareWatchPublicationSourceAt DateTimeOffset.UtcNow processId repositoryId branchId referenceId

    /// Removes a pending binding when the corresponding Reference change fails or is cancelled.
    let internal removeWatchPublicationSource publication = lock watchSourceSuppressionLock (fun () -> pendingWatchPublications.Remove publication |> ignore)

    /// One event delivery may exclude a publishing Watch. Keep its original binding available if the event must be retried.
    type internal WatchPublicationAttempt() =
        let mutable binding: (WatchPublicationKey * PendingWatchPublication) option = None

        /// Recheck the original subscription on every attempt without extending the binding's lifetime.
        member _.SourceConnectionAt now repositoryId branchId referenceId =
            lock watchSourceSuppressionLock (fun () ->
                pruneExpiredWatchPublicationsLocked now
                let publication = { RepositoryId = repositoryId; BranchId = branchId; ReferenceId = referenceId }

                match pendingWatchPublications.TryGetValue publication with
                | true, pending ->
                    match watchConnectionBySubscription.TryGetValue pending.Subscription, watchSubscriptionByConnection.TryGetValue pending.ConnectionId with
                    | (true, currentConnectionId), (true, currentSubscription) when
                        String.Equals(currentConnectionId, pending.ConnectionId, StringComparison.Ordinal)
                        && currentSubscription = pending.Subscription
                        ->
                        binding <- Some(publication, pending)
                        Some pending.ConnectionId
                    | _ ->
                        pendingWatchPublications.Remove publication |> ignore

                        None
                | _ -> None)

        /// An older delivery must leave a replacement binding alone, even if all its fields match.
        member _.Complete() =
            match binding with
            | Some(publication, pending) ->
                lock watchSourceSuppressionLock (fun () ->
                    match pendingWatchPublications.TryGetValue publication with
                    | true, current when obj.ReferenceEquals(current, pending) -> pendingWatchPublications.Remove publication |> ignore
                    | _ -> ())
            | None -> ()

        /// Consume the binding only after the broker confirms completion.
        member this.CompleteAfter (complete: Threading.CancellationToken -> Task) cancellationToken =
            task {
                do! complete cancellationToken
                this.Complete()
            }
            :> Task

    /// Reads one well-formed Watch process identity from delivery metadata without rejecting the HTTP request.
    let internal tryGetWatchProcessId (context: HttpContext) =
        match context.Request.Headers.TryGetValue Constants.WatchProcessIdHeaderKey with
        | true, values when values.Count = 1 ->
            let mutable processId = Guid.Empty

            if Guid.TryParseExact(values[0], "N", &processId) && processId <> Guid.Empty then
                Some processId
            else
                None
        | _ -> None

    /// Implements branch hash lookup description for the server request pipeline.
    let private branchHashLookupDescription (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) =
        let sha256HashText = string sha256Hash
        let blake3HashText = string blake3Hash

        if
            not (String.IsNullOrWhiteSpace sha256HashText)
            && not (String.IsNullOrWhiteSpace blake3HashText)
        then
            $"SHA-256 prefix '{sha256HashText}' and BLAKE3 prefix '{blake3HashText}'"
        elif not (String.IsNullOrWhiteSpace blake3HashText) then
            $"BLAKE3 prefix '{blake3HashText}'"
        else
            $"SHA-256 prefix '{sha256HashText}'"

    /// Writes ambiguous branch hash lookup error onto the current response or server state.
    let private setAmbiguousBranchHashLookupError (context: HttpContext) sha256Hash blake3Hash correlationId =
        let graceError = GraceError.Create $"The supplied {branchHashLookupDescription sha256Hash blake3Hash} is ambiguous in repository scope." correlationId

        graceError.Properties.Add("Path", context.Request.Path.Value)
        context.Items[branchHashLookupErrorItemKey] <- graceError

    /// Records a pre-change rejection when the selected root contains content owned by the current Library policy.
    let private setLibraryPolicyError (context: HttpContext) path correlationId =
        let graceError =
            GraceError.Create $"Path '{path}' belongs to the current Library policy and cannot be referenced as version-controlled content." correlationId

        graceError.Properties.Add("Path", context.Request.Path.Value)
        context.Items[branchHashLookupErrorItemKey] <- graceError

    /// Records a pre-change rejection when the selected root's recursive traversal is missing declared DirectoryVersions,
    /// naming them so a client can rebuild exactly what is gone.
    let private setMissingDirectoryVersionsError (context: HttpContext) (missingDirectoryVersionIds: DirectoryVersionId array) correlationId =
        let graceError =
            GraceError.Create "Reference root DirectoryVersion's tree is missing DirectoryVersions." correlationId
            |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo (List.ofArray missingDirectoryVersionIds)

        graceError.Properties["Path"] <- context.Request.Path.Value
        context.Items[branchHashLookupErrorItemKey] <- graceError

    /// Records a pre-change rejection when a delete's named new parent passed validation but no longer resolves, so the
    /// delete is never sent with the children's default destination in its place.
    let private setParentBranchDoesNotExistError (context: HttpContext) correlationId =
        let graceError = GraceError.Create (BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist) correlationId

        graceError.Properties.Add("Path", context.Request.Path.Value)
        context.Items[branchHashLookupErrorItemKey] <- graceError

    /// Gets try get branch hash lookup error data needed by the server flow.
    let private tryGetBranchHashLookupError (context: HttpContext) =
        let mutable item = null

        if context.Items.TryGetValue(branchHashLookupErrorItemKey, &item) then
            Some(item :?> GraceError)
        else
            None

    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> BranchParameters> = 'T -> ValueTask<Result<unit, BranchError>> array

    /// Implements branch logger for the server request pipeline.
    let private branchLogger () = ApplicationContext.loggerFactory.CreateLogger("Branch.Server")

    let log =
        { new ILogger with
            /// Delegates logging scope creation to the wrapped logger only when branch route logging is enabled.
            member _.BeginScope<'TState>(state: 'TState) = (branchLogger ()).BeginScope(state)
            /// Reports whether the wrapped logger will emit branch route diagnostics for the requested level.
            member _.IsEnabled(logLevel) = (branchLogger ()).IsEnabled(logLevel)

            /// Writes branch route diagnostics through the wrapped logger when the level is enabled.
            member _.Log(logLevel, eventId, state, ex, formatter) = (branchLogger ()).Log(logLevel, eventId, state, ex, formatter)
        }

    /// Formats a whole second the way Cosmos stores Reference timestamps, so a string comparison selects that second onward.
    let private referenceQuerySecondPattern = NodaTime.Text.InstantPattern.CreateWithInvariantCulture("uuuu'-'MM'-'dd'T'HH':'mm':'ss")

    /// Encodes a Reference's creation time as the opaque Watch cursor that names it.
    let internal referenceEventCursor = Grace.Shared.ReferenceCursor.encode

    /// Decode the same cursor used by the stopped Reference transaction.
    let internal tryParseReferenceEventCursor = Grace.Shared.ReferenceCursor.parse

    /// The inclusive lower bound for the replay query: the cursor's whole second. NodaTime trims trailing zeros from the
    /// stored fraction, so string order inside one second can differ from time order; replay sorts on the parsed time.
    let internal referenceReplayQueryLowerBound (cursor: NodaTime.Instant) = referenceQuerySecondPattern.Format cursor

    /// Validates a replay cursor's scope and parses it before any Reference is read.
    let internal tryParseReplayCursor repositoryId branchId cursorRepositoryId cursorBranchId eventCursor =
        if cursorRepositoryId <> repositoryId then
            Error Reference.ReferenceReplayCursorFailure.RepositoryMismatch
        elif cursorBranchId <> branchId then
            Error Reference.ReferenceReplayCursorFailure.BranchMismatch
        else
            tryParseReferenceEventCursor eventCursor

    /// Reports whether a Reference can wake same-branch Watch clients: a live Save, Commit or Checkpoint on this branch.
    let private isEligibleBranchReference repositoryId branchId (referenceDto: Reference.ReferenceDto) =
        referenceDto.ReferenceId <> ReferenceId.Empty
        && referenceDto.RepositoryId = repositoryId
        && referenceDto.BranchId = branchId
        && referenceDto.DeletedAt.IsNone
        && Reference.CurrentBranchReferenceNotification.IsEligibleReferenceType referenceDto.ReferenceType

    /// Merges the queried References with the Branch's latest slots. The query's copy of a Reference wins because it
    /// reflects a later deletion; a slot fills in a Reference the query hasn't caught up on yet.
    let private mergeQueriedAndSlotReferences (queried: Reference.ReferenceDto seq) (branchSlots: Reference.ReferenceDto seq) =
        Seq.append queried branchSlots
        |> Seq.filter (fun referenceDto -> referenceDto.ReferenceId <> ReferenceId.Empty)
        |> Seq.distinctBy (fun referenceDto -> referenceDto.ReferenceId)

    /// Projects one eligible Reference into the Watch replay contract, with the cursor that names its creation time and
    /// the CorrelationId of the request that created it.
    let private createReferenceReplayEvent (referenceDto: Reference.ReferenceDto) (createdCorrelationId: CorrelationId) =
        { Reference.ReferenceReplayEventDto.Default with
            EventCursor = referenceEventCursor referenceDto.CreatedAt
            Reference =
                { Reference.CurrentBranchReferenceNotification.Default with
                    ReferenceId = referenceDto.ReferenceId
                    OwnerId = referenceDto.OwnerId
                    OrganizationId = referenceDto.OrganizationId
                    RepositoryId = referenceDto.RepositoryId
                    BranchId = referenceDto.BranchId
                    DirectoryId = referenceDto.DirectoryId
                    Sha256Hash = referenceDto.Sha256Hash
                    Blake3Hash = referenceDto.Blake3Hash
                    ReferenceType = referenceDto.ReferenceType
                    ReferenceText = referenceDto.ReferenceText
                    CorrelationId = createdCorrelationId
                }
        }

    /// Returns the eligible References created after a branch-scoped cursor, oldest first, from a query that may lag and
    /// the Branch's current latest slots. Each queried Reference comes with the CorrelationId of the request that created
    /// it; a Reference only a slot supplies has none to offer. ScannedThroughCursor is the last returned cursor, or the
    /// input cursor when nothing is returned, so a client's cursor never moves back.
    let internal replayReferenceEventsAfterCursor
        repositoryId
        branchId
        cursorRepositoryId
        cursorBranchId
        eventCursor
        (queried: (Reference.ReferenceDto * CorrelationId) seq)
        (branchSlots: Reference.ReferenceDto seq)
        =
        match tryParseReplayCursor repositoryId branchId cursorRepositoryId cursorBranchId eventCursor with
        | Error failure -> Error failure
        | Ok cursor ->
            let queried = queried |> Seq.toArray
            let createdCorrelationIds = Dictionary<ReferenceId, CorrelationId>()

            for referenceDto, createdCorrelationId in queried do
                createdCorrelationIds[referenceDto.ReferenceId] <- createdCorrelationId

            let createdCorrelationIdOf (referenceDto: Reference.ReferenceDto) =
                match createdCorrelationIds.TryGetValue referenceDto.ReferenceId with
                | true, createdCorrelationId -> createdCorrelationId
                | false, _ -> String.Empty

            let events =
                mergeQueriedAndSlotReferences (queried |> Seq.map fst) branchSlots
                |> Seq.filter (fun referenceDto ->
                    isEligibleBranchReference repositoryId branchId referenceDto
                    && referenceDto.CreatedAt > cursor)
                |> Seq.sortBy (fun referenceDto -> referenceDto.CreatedAt)
                |> Seq.map (fun referenceDto -> createReferenceReplayEvent referenceDto (createdCorrelationIdOf referenceDto))
                |> Seq.toArray

            Ok
                { Reference.ReferenceReplayDto.Default with
                    RepositoryId = repositoryId
                    BranchId = branchId
                    Events = events
                    ScannedThroughCursor = if events.Length = 0 then eventCursor else events[events.Length - 1].EventCursor
                }

    /// Reports whether a Reference can supply a materialization boundary for this branch: it exists, belongs to this
    /// repository and branch, and isn't deleted.
    let private isLiveBranchReference repositoryId branchId (referenceDto: Reference.ReferenceDto) =
        referenceDto.ReferenceId <> ReferenceId.Empty
        && referenceDto.RepositoryId = repositoryId
        && referenceDto.BranchId = branchId
        && referenceDto.DeletedAt.IsNone

    /// Picks the newest of the given References.
    let private tryNewest (references: Reference.ReferenceDto seq) =
        if Seq.isEmpty references then
            None
        else
            Some(references |> Seq.maxBy (fun referenceDto -> referenceDto.CreatedAt))

    /// Builds a boundary from the Reference that supplies the root and the Reference whose creation time is the cursor.
    let private createReferenceMaterializationBoundary repositoryId branchId (rootReference: Reference.ReferenceDto) (cursorReference: Reference.ReferenceDto) =
        { Reference.ReferenceMaterializationBoundaryDto.Default with
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = rootReference.DirectoryId
            Sha256Hash = rootReference.Sha256Hash
            Blake3Hash = rootReference.Blake3Hash
            EventCursor = referenceEventCursor cursorReference.CreatedAt
        }

    /// Reports whether a Rebase Reference names the given Reference as the base it rebased onto.
    let private rebaseNamesBasedOn (rebaseReference: Reference.ReferenceDto) referenceId =
        rebaseReference.Links
        |> Seq.exists (fun link ->
            match link with
            | ReferenceLinkType.BasedOn basedOn -> basedOn = referenceId
            | _ -> false)

    /// Selects a root and cursor from References. `selected` is what the selector read: the Reference read by ID, the
    /// branch's References with the requested root, or its newest Reference of the requested type; it's empty for the
    /// default. A Reference on another branch is accepted only as the base this branch's newest Rebase names, and then
    /// the Rebase supplies the cursor. The default is the later of the branch's latest Promotion and its newest Rebase;
    /// on equal creation times the Promotion wins.
    let private selectMaterialization
        repositoryId
        branchId
        (parameters: GetReferenceMaterializationBoundaryParameters)
        (selected: Reference.ReferenceDto seq)
        (latestPromotion: Reference.ReferenceDto)
        (newestRebase: Reference.ReferenceDto option)
        =
        let live = isLiveBranchReference repositoryId branchId
        let liveRebase = newestRebase |> Option.filter live
        let choose (root: Reference.ReferenceDto) cursor = root.ReferenceId, createReferenceMaterializationBoundary repositoryId branchId root cursor
        let fromReference referenceDto = choose referenceDto referenceDto

        if parameters.DirectoryVersionId <> DirectoryVersionId.Empty then
            selected
            |> Seq.filter (fun referenceDto -> live referenceDto && referenceDto.DirectoryId = parameters.DirectoryVersionId)
            |> tryNewest
            |> Option.map fromReference
        elif not (String.IsNullOrWhiteSpace parameters.ReferenceId) then
            match Guid.TryParse parameters.ReferenceId with
            | true, referenceId ->
                selected
                |> Seq.tryFind (fun referenceDto ->
                    referenceDto.ReferenceId = referenceId
                    && referenceDto.RepositoryId = repositoryId
                    && referenceDto.DeletedAt.IsNone)
                |> Option.bind (fun referenceDto ->
                    if referenceDto.BranchId = branchId then
                        Some(fromReference referenceDto)
                    else
                        liveRebase
                        |> Option.filter (fun rebaseReference -> rebaseNamesBasedOn rebaseReference referenceId)
                        |> Option.map (choose referenceDto))
            | _ -> None
        elif not (String.IsNullOrWhiteSpace parameters.ReferenceType) then
            match discriminatedUnionFromString<ReferenceType> parameters.ReferenceType with
            | Some referenceType ->
                selected
                |> Seq.filter (fun referenceDto -> live referenceDto && referenceDto.ReferenceType = referenceType)
                |> tryNewest
                |> Option.map fromReference
            | None -> None
        else
            let promotion =
                Some latestPromotion
                |> Option.filter (fun referenceDto -> live referenceDto && referenceDto.ReferenceType = ReferenceType.Promotion)

            // The later of the two wins; on equal creation times the Promotion wins, as in the Branch's BasedOn projection.
            match promotion, liveRebase with
            | Some promotion, Some rebase when rebase.CreatedAt > promotion.CreatedAt -> Some rebase
            | Some promotion, _ -> Some promotion
            | None, rebase -> rebase
            |> Option.map fromReference

    /// Existing callers only need the root and event cursor.
    let internal trySelectReferenceMaterializationBoundary repositoryId branchId parameters selected latestPromotion newestRebase =
        selectMaterialization repositoryId branchId parameters selected latestPromotion newestRebase
        |> Option.map snd

    /// Rebuilds a selected Reference boundary from the current durable root DirectoryVersion while retaining its event cursor.
    let internal tryCreateCanonicalReferenceMaterializationBoundary
        (selectedBoundary: Reference.ReferenceMaterializationBoundaryDto)
        (directoryVersion: DirectoryVersion)
        =
        let hasCompleteHashes =
            not (String.IsNullOrWhiteSpace(string directoryVersion.Sha256Hash))
            && not (String.IsNullOrWhiteSpace(string directoryVersion.Blake3Hash))

        if
            directoryVersion.DirectoryVersionId = DirectoryVersionId.Empty
            || directoryVersion.DirectoryVersionId <> selectedBoundary.DirectoryId
            || directoryVersion.RepositoryId <> selectedBoundary.RepositoryId
            || (directoryVersion.RelativePath <> Constants.RootDirectoryPath
                && directoryVersion.RelativePath <> "/")
            || not hasCompleteHashes
        then
            None
        else
            Some
                { selectedBoundary with
                    DirectoryId = directoryVersion.DirectoryVersionId
                    Sha256Hash = directoryVersion.Sha256Hash
                    Blake3Hash = directoryVersion.Blake3Hash
                }

    /// Resolves a Watch boundary from an exact local root match or a supplied fallback.
    let private tryResolveReferenceEventBoundaryCore
        repositoryId
        branchId
        (parameters: ResolveReferenceEventBoundaryParameters)
        (rootMatches: Reference.ReferenceDto seq)
        (branchSlots: Reference.ReferenceDto seq)
        (fallback: Reference.ReferenceDto option)
        =
        let hasCompleteLocalRoot =
            parameters.DirectoryVersionId <> DirectoryVersionId.Empty
            && not (String.IsNullOrWhiteSpace(string parameters.Sha256Hash))
            && not (String.IsNullOrWhiteSpace(string parameters.Blake3Hash))

        if
            repositoryId = RepositoryId.Empty
            || branchId = BranchId.Empty
            || not hasCompleteLocalRoot
        then
            None
        else
            mergeQueriedAndSlotReferences rootMatches branchSlots
            |> Seq.filter (fun referenceDto ->
                isEligibleBranchReference repositoryId branchId referenceDto
                && referenceDto.DirectoryId = parameters.DirectoryVersionId
                && referenceDto.Sha256Hash = parameters.Sha256Hash
                && referenceDto.Blake3Hash = parameters.Blake3Hash)
            |> tryNewest
            |> Option.orElse fallback
            |> Option.map (fun cursorReference ->
                { Reference.ReferenceMaterializationBoundaryDto.Default with
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = parameters.DirectoryVersionId
                    Sha256Hash = parameters.Sha256Hash
                    Blake3Hash = parameters.Blake3Hash
                    EventCursor = referenceEventCursor cursorReference.CreatedAt
                })

    /// Resolves a missing Watch cursor when the Branch has a latest Reference.
    let internal tryResolveReferenceEventBoundary repositoryId branchId parameters rootMatches branchSlots (latestReference: Reference.ReferenceDto) =
        if latestReference.ReferenceId = ReferenceId.Empty then
            None
        else
            tryResolveReferenceEventBoundaryCore repositoryId branchId parameters rootMatches branchSlots (Some latestReference)

    /// Implements annotation error for the server request pipeline.
    let private annotationError correlationId message = GraceError.Create message correlationId

    /// Normalizes normalize annotation path data for stable server comparisons.
    let private normalizeAnnotationPath (path: string) = normalizeFilePath path

    /// Determines whether malformed annotation path.
    let private isMalformedAnnotationPath (path: string) =
        let normalized = normalizeAnnotationPath path

        String.IsNullOrWhiteSpace normalized
        || normalized.StartsWith("/", StringComparison.Ordinal)
        || System.IO.Path.IsPathRooted(path)
        || (normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.exists (fun segment -> segment = "." || segment = ".."))

    /// Converts server authentication data into annotation source reference.
    let private toAnnotationSourceReference (referenceDto: Reference.ReferenceDto) =
        { AnnotationSourceReference.Default with
            SourceReferenceId = $"{referenceDto.ReferenceId}"
            ReferenceId = referenceDto.ReferenceId
            ReferenceType = getDiscriminatedUnionCaseName referenceDto.ReferenceType
            ReferenceText = referenceDto.ReferenceText
            DirectoryVersionId = referenceDto.DirectoryId
            CreatedAt = Some referenceDto.CreatedAt
            CreatedBy = referenceDto.CreatedBy
        }

    /// Attempts to find file version and returns an option or result instead of throwing.
    let private tryFindFileVersion (path: RelativePath) (contents: DirectoryVersion.DirectoryVersionDto array) =
        let normalizedPath = normalizeAnnotationPath path

        contents
        |> Seq.collect (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.Files :> seq<FileVersion>)
        |> Seq.tryFind (fun fileVersion -> String.Equals(normalizeAnnotationPath fileVersion.RelativePath, normalizedPath, StringComparison.Ordinal))

    /// Reads reference metadata and directory contents needed to render branch history.
    let private getReferenceContents repositoryId correlationId (referenceDto: Reference.ReferenceDto) =
        task {
            let directoryActorProxy = DirectoryVersion.CreateActorProxy referenceDto.DirectoryId repositoryId correlationId
            let! contents = directoryActorProxy.GetRecursiveDirectoryVersions false correlationId
            return contents.Value
        }

    /// Why an annotation request failed: a request the caller must fix (400), or a branch-read check on a reference in
    /// its history that could not run (a retryable 503). A history never comes back shortened because a check failed.
    type internal AnnotationFailure =
        | InvalidAnnotationRequest of GraceError
        | AnnotationPermissionUnavailable of resource: Resource * error: exn

    /// Checks BranchRead on the branch that owns one reference in an annotation history. `Error` means the check could
    /// not run; the caller fails the request rather than treating the reference as unreadable.
    let private canReadReferenceBranch (context: HttpContext) (referenceDto: Reference.ReferenceDto) =
        task {
            let principals = PrincipalMapper.getPrincipals context.User
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

            let resource = Resource.Branch(referenceDto.OwnerId, referenceDto.OrganizationId, referenceDto.RepositoryId, referenceDto.BranchId)

            match! evaluator.CheckAsync(principals, claims, Operation.BranchRead, resource) with
            | Decided(Allowed _) -> return Ok true
            | Decided(Denied _) -> return Ok false
            | CouldNotEvaluate ex -> return Error(AnnotationPermissionUnavailable(resource, ex))
        }

    /// Checks private-reference audience without treating a Branch-scope role alone as terminal reveal authority.
    let private canObserveReferenceForReveal (context: HttpContext) (branchDto: BranchDto) (referenceDto: Reference.ReferenceDto) =
        task {
            let! caller = BranchAudience.getCallerAudience context branchDto
            let resource = BranchAudience.referenceResource referenceDto
            return VisibilityAuthorization.canObserveReference caller (fun _ -> VisibilityResourceAudience.None) resource
        }

    /// Checks whether PromotionSet review metadata is safe to disclose because the selected reference is terminal.
    let internal isRevealablePromotionSetMetadataLink (referenceDto: Reference.ReferenceDto) promotionSetId =
        referenceDto.Links
        |> Seq.exists (function
            | ReferenceLinkType.PromotionSetTerminal terminalPromotionSetId when terminalPromotionSetId = promotionSetId -> true
            | _ -> false)

    /// Selects terminal PromotionSet authority from a reference reveal when it is the first public publication point.
    let internal tryGetTerminalPromotionSetForReveal (referenceDto: Reference.ReferenceDto) =
        referenceDto.Links
        |> Seq.tryPick (function
            | ReferenceLinkType.PromotionSetTerminal promotionSetId -> Some promotionSetId
            | _ -> None)

    /// Orders non-deleted references newest-first, breaking exact recorded-time ties by ReferenceId as Services does, so
    /// public windows can refill past deleted rows before applying MaxCount.
    let internal activeReferencesLatestFirst (references: Reference.ReferenceDto seq) =
        references
            .Where(fun referenceDto -> referenceDto.DeletedAt.IsNone)
            .OrderByDescending(fun referenceDto -> referenceDto.CreatedAt)
            .ThenByDescending(fun referenceDto -> referenceDto.ReferenceId)
            .ToArray()

    /// Applies hidden-as-missing behavior to a reference that must be observable from the already-selected branch.
    let private getObservableReferenceInBranchOrDefault (context: HttpContext) (branchDto: BranchDto) (referenceDto: Reference.ReferenceDto) =
        task {
            if referenceDto.ReferenceId = ReferenceId.Empty then
                return Reference.ReferenceDto.Default
            else
                let! isObservable = BranchAudience.canObserveReferenceInBranch context branchDto referenceDto
                return if isObservable then referenceDto else Reference.ReferenceDto.Default
        }

    /// Filters references for one already-authorized branch without reloading branch authority for every returned row.
    let internal filterVisibleReferenceWindowForBranch (context: HttpContext) (branchDto: BranchDto) maxCount (references: Reference.ReferenceDto seq) =
        task {
            if maxCount = 0 then
                return Array.empty<Reference.ReferenceDto>
            else
                let visibleReferences = List<Reference.ReferenceDto>()
                let latestFirst = activeReferencesLatestFirst references

                let mutable index = 0

                let mutable keepScanning =
                    index < latestFirst.Length
                    && (maxCount < 0 || visibleReferences.Count < maxCount)

                while keepScanning do
                    let referenceDto = latestFirst[index]
                    let! isObservable = BranchAudience.canObserveReferenceInBranch context branchDto referenceDto

                    if isObservable then
                        visibleReferences.Add referenceDto

                    index <- index + 1

                    keepScanning <-
                        index < latestFirst.Length
                        && (maxCount < 0 || visibleReferences.Count < maxCount)

                return visibleReferences.OrderBy(fun referenceDto -> referenceDto.CreatedAt).ThenBy(fun referenceDto -> referenceDto.ReferenceId).ToArray()
        }

    /// Checks whether a Reveal may keep its BasedOn link. A Public base qualifies. So does a RepositoryOwned base on the same
    /// Branch, because everyone who can read the Branch already sees it. Private contributor work and a private base on
    /// another Branch don't.
    let private canRevealBasedOn (referenceDto: Reference.ReferenceDto) (basedOnReference: Reference.ReferenceDto) =
        basedOnReference.Visibility = ResourceVisibility.Public
        || (basedOnReference.Ownership = ResourceOwnership.RepositoryOwned
            && basedOnReference.BranchId = referenceDto.BranchId)

    /// Validates that a reveal will not disclose hidden reference or non-terminal promotion-review links.
    let private validateRevealLinks context branchDto repositoryId selectedReferenceId (referenceDto: Reference.ReferenceDto) correlationId =
        task {
            let linkArray = referenceDto.Links |> Seq.toArray
            let mutable index = 0
            let mutable error: GraceError option = None

            while index < linkArray.Length && error.IsNone do
                match linkArray[index] with
                | ReferenceLinkType.BasedOn basedOnReferenceId when basedOnReferenceId <> selectedReferenceId ->
                    let basedOnActorProxy = Reference.CreateActorProxy basedOnReferenceId repositoryId correlationId
                    let! basedOnReference = basedOnActorProxy.Get correlationId

                    if basedOnReference.ReferenceId = ReferenceId.Empty then
                        error <-
                            Some(
                                (GraceError.Create "Reference reveal cannot follow a missing BasedOn reference." correlationId)
                                    .enhance(nameof ReferenceId, selectedReferenceId)
                                    .enhance("BasedOnReferenceId", basedOnReferenceId)
                            )
                    elif not (canRevealBasedOn referenceDto basedOnReference) then
                        error <-
                            Some(
                                (GraceError.Create "Reference reveal cannot disclose a private BasedOn reference." correlationId)
                                    .enhance(nameof ReferenceId, selectedReferenceId)
                                    .enhance("BasedOnReferenceId", basedOnReferenceId)
                            )
                | ReferenceLinkType.IncludedInPromotionSet promotionSetId when not (isRevealablePromotionSetMetadataLink referenceDto promotionSetId) ->
                    error <-
                        Some(
                            (GraceError.Create "Reference reveal cannot disclose promotion review metadata in this slice." correlationId)
                                .enhance(nameof ReferenceId, selectedReferenceId)
                                .enhance(nameof PromotionSetId, promotionSetId)
                        )
                | ReferenceLinkType.PromotionSetTerminal promotionSetId ->
                    let! canObserveReferenceAudience = canObserveReferenceForReveal context branchDto referenceDto

                    if not canObserveReferenceAudience then
                        error <-
                            Some(
                                (GraceError.Create
                                    "Reference reveal requires private terminal audience before publishing PromotionSet terminal metadata."
                                    correlationId)
                                    .enhance(nameof ReferenceId, selectedReferenceId)
                                    .enhance(nameof PromotionSetId, promotionSetId)
                            )
                | _ -> ()

                index <- index + 1

            match error with
            | Some error -> return Error error
            | None -> return Ok()
        }

    /// Revalidates root graph completeness immediately before the durable reveal event is persisted.
    let private validateRevealGraph repositoryId (referenceDto: Reference.ReferenceDto) correlationId =
        task {
            let directoryActorProxy = DirectoryVersion.CreateActorProxy referenceDto.DirectoryId repositoryId correlationId
            let! directoryVersionDtos = directoryActorProxy.GetRecursiveDirectoryVersions true correlationId

            return
                Reference.validateRecursiveDirectoryVersionsComplete
                    referenceDto.DirectoryId
                    (directoryVersionDtos.Value
                     |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion))
                    correlationId
                |> Result.map (fun _ -> ())
        }

    /// Creates the hidden-as-missing response used when a private contributor branch exists but is not observable.
    let internal hiddenBranchError context branchId =
        let error = GraceError.Create (BranchError.getErrorMessage BranchError.BranchIdDoesNotExist) (getCorrelationId context)

        branchId
        |> Option.iter (fun callerSuppliedBranchId -> error.enhance (nameof BranchId, callerSuppliedBranchId) |> ignore)

        error.enhance ("Path", context.Request.Path.Value)

    /// Returns a caller-supplied branch id without exposing ids resolved from branch-name-only requests.
    let private callerSuppliedBranchId (context: HttpContext) (parameters: #BranchParameters) =
        let mutable callerSuppliedBranchIdItem = null

        let branchId =
            if context.Items.TryGetValue(callerSuppliedBranchIdItemKey, &callerSuppliedBranchIdItem) then
                callerSuppliedBranchIdItem :?> string
            else
                parameters.BranchId

        if String.IsNullOrWhiteSpace branchId then None else Some(Guid.Parse branchId)

    /// Loads the branch selected by middleware and enforces hidden-as-missing visibility before route data is returned.
    let private requireObservableBranch (context: HttpContext) (parameters: #BranchParameters) =
        task {
            let graceIds = getGraceIds context
            let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId (getCorrelationId context)
            let! branchDto = actorProxy.Get(getCorrelationId context)
            let! isObservable = BranchAudience.canObserveBranch context branchDto

            if isObservable then
                return Ok()
            else
                return Error(hiddenBranchError context (callerSuppliedBranchId context parameters))
        }

    /// Runs before the permission check on every command against an existing Branch (Issue #1251). A signed-in caller who
    /// can't observe the Branch gets the not-found answer ValidateIds gives a Branch that doesn't exist (#1117), and the
    /// command never runs, so nothing is written. The check comes first because a caller who can read the Repository would
    /// otherwise get 403 from a denied BranchAdmin check, and 403 says the Branch exists. A caller who isn't signed in
    /// goes on to the permission check's 401.
    let HiddenBranchCommandAsMissing: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None -> return! next context
                | Some _ ->
                    let graceIds = getGraceIds context
                    let correlationId = getCorrelationId context
                    let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId
                    let! branchDto = actorProxy.Get correlationId

                    if branchDto.BranchId = BranchId.Empty then
                        return! next context
                    else
                        match! BranchAudience.canObserveBranch context branchDto with
                        | true -> return! next context
                        | false -> return! EntityNotFound.respond context
            }


    /// Validates an optional visibility input without accepting deferred values.
    let private visibilityInputIsImplemented (visibility: string) =
        ValueTask<Result<unit, BranchError>>(
            if
                String.IsNullOrWhiteSpace visibility
                || (tryParseVisibilityInput visibility).IsSome
            then
                Ok()
            else
                Error BranchError.InvalidReferenceType
        )

    /// Validates an optional ownership input without accepting arbitrary contributor owner identifiers.
    let private ownershipInputIsImplemented (ownership: string) =
        ValueTask<Result<unit, BranchError>>(
            if String.IsNullOrWhiteSpace ownership || (tryParseOwnershipInput ownership).IsSome then
                Ok()
            else
                Error BranchError.InvalidReferenceType
        )

    /// Refuses a contributor-owned Branch while this server's contributor-owned work setting is off (Issue #1248).
    let internal contributorOwnedBranchRefusal (contributorOwnedWorkEnabled: bool) (ownership: string) =
        match tryParseOwnershipInput ownership with
        | Some ResourceOwnership.ContributorOwned when not contributorOwnedWorkEnabled -> Some BranchError.ContributorOwnedWorkIsNotEnabled
        | _ -> None

    /// Resolves validated inputs together so omitted ownership follows the same rule as explicit RepositoryOwned.
    let internal resolveBranchVisibility repositoryType ownershipInput visibilityInput =
        let ownership =
            tryParseOwnershipInput ownershipInput
            |> Option.defaultValue ResourceOwnership.RepositoryOwned

        match repositoryType, ownership, tryParseVisibilityInput visibilityInput with
        | RepositoryType.Public, ResourceOwnership.RepositoryOwned, Some ResourceVisibility.Private ->
            Error "A RepositoryOwned Branch in a Public Repository must be Public."
        | RepositoryType.Public, ResourceOwnership.RepositoryOwned, _ -> Ok(ResourceVisibility.Public, ownership)
        | _, _, visibility -> Ok(Option.defaultValue ResourceVisibility.Private visibility, ownership)

    /// Gets try get based on reference id data needed by the server flow.
    let tryGetBasedOnReferenceId (referenceDto: Reference.ReferenceDto) =
        referenceDto.Links
        |> Seq.tryPick (function
            | ReferenceLinkType.BasedOn referenceId when referenceId <> ReferenceId.Empty -> Some referenceId
            | _ -> None)

    /// Gets try get stored based on reference id data needed by the server flow.
    let private tryGetStoredBasedOnReferenceId (syntheticBasedOnByReferenceId: Dictionary<ReferenceId, ReferenceId>) (referenceDto: Reference.ReferenceDto) =
        match tryGetBasedOnReferenceId referenceDto with
        | Some basedOnReferenceId ->
            match syntheticBasedOnByReferenceId.TryGetValue referenceDto.ReferenceId with
            | true, syntheticBasedOnReferenceId when syntheticBasedOnReferenceId = basedOnReferenceId -> None
            | _ -> Some basedOnReferenceId
        | None -> None

    /// Only complete subtrees with at most one match can be combined without relying on listing order.
    type private AnnotationSubtree = { Header: DirectoryVersion; File: FileVersion option }

    /// Finds one normalized path in one Repository for a single Annotate request.
    type internal AnnotationPathReader
        (repositoryDto: RepositoryDto, path: RelativePath, correlationId: CorrelationId, cancellationToken: Threading.CancellationToken) =
        let maxDirectoryVersionReads = 8
        let maxExtraRequests = 16
        let maxEntries = 4096
        let normalizedPath = normalizeAnnotationPath path
        let known = Dictionary<DirectoryVersionId, AnnotationSubtree>()
        let hints = Dictionary<DirectoryVersionId, bool>()
        let hits = Dictionary<DirectoryVersionId, struct (Sha256Hash * Blake3Hash * FileVersion)>()

        /// A positive path need not describe the siblings. Never use these entries to establish absence.
        let saveHit (version: DirectoryVersion) file =
            if hits.Count >= maxEntries then
                hits.Clear()

            hits[version.DirectoryVersionId] <- struct (version.Sha256Hash, version.Blake3Hash, file)

        /// A path prefix selects a child to probe. It never establishes absence.
        let isOnPath (version: DirectoryVersion) = normalizedPath.StartsWith($"{normalizeAnnotationPath version.RelativePath}/", StringComparison.Ordinal)

        /// Keep path hints even when a listing is too large to validate for reuse.
        let updateHints (reference: Reference.ReferenceDto) (listing: DirectoryVersion.DirectoryVersionDto array) =
            hints.Clear()

            for dto in listing do
                let version = dto.DirectoryVersion

                if
                    version.RepositoryId = repositoryDto.RepositoryId
                    && (version.DirectoryVersionId = reference.DirectoryId || isOnPath version)
                then
                    for id in version.Directories do
                        if hints.Count < maxEntries then
                            hints[id] <- false

            for dto in listing do
                let version = dto.DirectoryVersion

                if hints.ContainsKey version.DirectoryVersionId && isOnPath version then
                    hints[version.DirectoryVersionId] <- true

        // A hit replenishes the speculative budget. Failed walks can spend at most sixteen reads in a row.
        let mutable extraReadsLeft = maxExtraRequests
        let mutable readsDirectoryVersions = true

        /// Whether a FileVersion is the file at the path.
        let isAtPath (fileVersion: FileVersion) = String.Equals(normalizeAnnotationPath fileVersion.RelativePath, normalizedPath, StringComparison.Ordinal)

        /// The bytes of each distinct content. Each array is also held by the history that is being built.
        let contents =
            Dictionary<struct (RelativePath * Sha256Hash * Blake3Hash * int64 * bool * FileContentReferenceType * StoragePoolId * ManifestAddress), byte array>()

        /// One repository and path per Annotate request, shared by its sequential history reads.
        let payloads = AnnotationMaterialization.RequestPayloads()

        /// Everything that decides how a FileVersion is checked and where its bytes are stored. A FileVersion without a
        /// ContentReference has no key, so its bytes are never reused.
        let contentKey (fileVersion: FileVersion) =
            let contentReference = fileVersion.ContentReference

            if isNull (box contentReference) then
                ValueNone
            else
                let struct (storagePoolId, manifestAddress) =
                    match contentReference.Manifest with
                    | Some manifest -> struct (manifest.StoragePoolId, manifest.ManifestAddress)
                    | None -> struct (String.Empty, String.Empty)

                ValueSome(
                    struct (fileVersion.RelativePath,
                            fileVersion.Sha256Hash,
                            fileVersion.Blake3Hash,
                            fileVersion.Size,
                            fileVersion.IsBinary,
                            contentReference.ReferenceType,
                            storagePoolId,
                            manifestAddress)
                )

        /// A physically deleted ID can be created again. Bind each answer to the hashes on the Reference.
        let matchesRoot (reference: Reference.ReferenceDto) (answer: AnnotationSubtree) =
            reference.RepositoryId = repositoryDto.RepositoryId
            && reference.DirectoryId = answer.Header.DirectoryVersionId
            && reference.Sha256Hash = answer.Header.Sha256Hash
            && reference.Blake3Hash = answer.Header.Blake3Hash

        /// Check every edge against the parent's saved hashes. Keep only the inputs its parent needs, never its child lists.
        let combine (version: DirectoryVersion) (children: ResizeArray<AnnotationSubtree>) =
            cancellationToken.ThrowIfCancellationRequested()

            let files =
                seq {
                    yield! version.Files |> Seq.filter isAtPath
                    yield! children |> Seq.choose (fun child -> child.File)
                }
                |> Seq.truncate 2
                |> Seq.toArray

            if
                files.Length > 1
                || version.RepositoryId <> repositoryDto.RepositoryId
                || version.DirectoryVersionId = DirectoryVersionId.Empty
            then
                None
            else
                let sha, blake =
                    Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren
                        version.RelativePath
                        (children |> Seq.map (fun child -> child.Header))
                        version.Files

                if sha <> version.Sha256Hash || blake <> version.Blake3Hash then
                    None
                else
                    let header =
                        DirectoryVersion(
                            DirectoryVersionId = version.DirectoryVersionId,
                            RelativePath = version.RelativePath,
                            Size = version.Size,
                            Sha256Hash = sha,
                            Blake3Hash = blake
                        )

                    Some { Header = header; File = Array.tryHead files }

        /// Publish a walk together only after checking its root. Clearing the cache loses an optimization, never an answer.
        let remember reference (pending: Dictionary<DirectoryVersionId, AnnotationSubtree>) root =
            match root with
            | Some answer when matchesRoot reference answer ->
                if known.Count + pending.Count > maxEntries then
                    known.Clear()

                for KeyValue(id, value) in pending do
                    known[id] <- value

                Some answer
            | _ -> None

        /// Reject cycles, disconnected entries and duplicate IDs. Deep or oversized listings still answer this lookup.
        let rememberListing (reference: Reference.ReferenceDto) (listing: DirectoryVersion.DirectoryVersionDto array) =
            if
                listing.Length <= 4 * maxEntries
                && reference.RepositoryId = repositoryDto.RepositoryId
            then
                let nodes = Dictionary<DirectoryVersionId, DirectoryVersion>()
                let visited = HashSet<DirectoryVersionId>()
                let pending = Dictionary<DirectoryVersionId, AnnotationSubtree>()

                /// Validate in child-first order independently of the order in which the listing was returned.
                let rec visit depth id =
                    match nodes.TryGetValue id with
                    | true, version when depth < 64 && visited.Add id ->
                        let children = ResizeArray<AnnotationSubtree>()
                        let mutable valid = true

                        while valid && children.Count < version.Directories.Count do
                            match visit (depth + 1) version.Directories[children.Count] with
                            | None -> valid <- false
                            | Some child -> children.Add child

                        if valid then
                            let answer = combine version children
                            // For large listings prioritize the root and its immediate children over leaves.
                            if
                                listing.Length <= maxEntries
                                || (depth <= 1 && pending.Count < maxEntries - 1)
                                || depth = 0
                            then
                                answer |> Option.iter (fun value -> pending[id] <- value)

                            answer
                        else
                            None
                    | _ -> None

                if
                    listing
                    |> Array.forall (fun dto -> nodes.TryAdd(dto.DirectoryVersion.DirectoryVersionId, dto.DirectoryVersion))
                then
                    let root = visit 0 reference.DirectoryId

                    if visited.Count = listing.Length then
                        remember reference pending root |> ignore

        /// Keep a deep path independently of the full-tree cache. Only follow unambiguous links to the selected file.
        let rememberPath (reference: Reference.ReferenceDto) (listing: DirectoryVersion.DirectoryVersionDto array) (file: FileVersion) =
            let pathNodes = Dictionary<DirectoryVersionId, DirectoryVersion>()
            let mutable valid = reference.RepositoryId = repositoryDto.RepositoryId

            for dto in listing do
                let version = dto.DirectoryVersion

                if version.DirectoryVersionId = reference.DirectoryId || isOnPath version then
                    valid <-
                        valid
                        && version.RepositoryId = repositoryDto.RepositoryId
                        && version.DirectoryVersionId <> DirectoryVersionId.Empty
                        && pathNodes.Count < maxEntries
                        && pathNodes.TryAdd(version.DirectoryVersionId, version)

            let chain = ResizeArray<DirectoryVersion>()
            let mutable id = reference.DirectoryId
            let mutable found = false

            while valid && not found do
                match pathNodes.TryGetValue id with
                | false, _ -> valid <- false
                | true, version ->
                    pathNodes.Remove id |> ignore
                    chain.Add version

                    if version.Files.Exists(fun entry -> obj.ReferenceEquals(entry, file)) then
                        found <- true
                    else
                        match
                            version.Directories
                            |> Seq.filter pathNodes.ContainsKey
                            |> Seq.truncate 2
                            |> Seq.toList
                        with
                        | [ child ] -> id <- child
                        | _ -> valid <- false

            if
                found
                && chain[0].Sha256Hash = reference.Sha256Hash
                && chain[0].Blake3Hash = reference.Blake3Hash
            then
                for version in chain do
                    saveHit version file

        /// The listing decides match order and reports missing links on a miss, even if speculation failed.
        let findInListing (referenceDto: Reference.ReferenceDto) =
            task {
                cancellationToken.ThrowIfCancellationRequested()
                let! listing = getReferenceContents repositoryDto.RepositoryId correlationId referenceDto
                cancellationToken.ThrowIfCancellationRequested()
                let file = tryFindFileVersion path listing

                if file.IsNone then
                    match Grace.Actors.DirectoryVersion.validateRecursiveDirectoryVersionsComplete referenceDto.DirectoryId listing correlationId with
                    | Ok _ -> ()
                    | Error error -> invalidOp error.Error

                // A malformed sibling cannot invalidate a match already selected by the listing.
                try
                    updateHints referenceDto listing
                    rememberListing referenceDto listing

                    match file with
                    | Some selected when
                        listing
                        |> Seq.collect (fun dto -> dto.DirectoryVersion.Files)
                        |> Seq.filter isAtPath
                        |> Seq.truncate 2
                        |> Seq.length
                            =
                            1
                        ->
                        match Grace.Actors.DirectoryVersion.validateRecursiveDirectoryVersionsComplete referenceDto.DirectoryId listing correlationId with
                        | Ok _ -> rememberPath referenceDto listing selected
                        | Error _ -> ()
                    | _ -> ()
                with _ ->
                    cancellationToken.ThrowIfCancellationRequested()
                    readsDirectoryVersions <- false

                return file
            }

        /// Try the path first so a large unrelated change cannot consume the reads needed to find a file.
        let probe (reference: Reference.ReferenceDto) =
            let pending = Dictionary<DirectoryVersionId, AnnotationSubtree>()
            let visited = HashSet<DirectoryVersionId>()
            let readLimit = min maxDirectoryVersionReads extraReadsLeft
            let fetched = Dictionary<DirectoryVersionId, DirectoryVersion>()
            let mutable attempts = 0
            let mutable uncertain = false

            /// Both searches share the same reads and limit. A bad response stops the probe.
            let read id =
                task {
                    cancellationToken.ThrowIfCancellationRequested()

                    match fetched.TryGetValue id with
                    | true, version -> return Some version
                    | _ when attempts >= readLimit -> return None
                    | _ when id = DirectoryVersionId.Empty ->
                        uncertain <- true
                        return None
                    | _ ->
                        attempts <- attempts + 1
                        let actor = DirectoryVersion.CreateActorProxy id repositoryDto.RepositoryId correlationId
                        let! dto = actor.Get correlationId
                        cancellationToken.ThrowIfCancellationRequested()
                        let version = dto.DirectoryVersion

                        if
                            version.DirectoryVersionId <> id
                            || version.RepositoryId <> repositoryDto.RepositoryId
                            || (id = reference.DirectoryId
                                && (version.Sha256Hash <> reference.Sha256Hash
                                    || version.Blake3Hash <> reference.Blake3Hash))
                        then
                            uncertain <- true
                            return None
                        else
                            fetched[id] <- version

                            if hints.Count < maxEntries then
                                hints[id] <- isOnPath version

                            return Some version
                }

            /// Hints only select an actor to read. A prefix miss never establishes absence.
            let rec findOnPath id : Task<FileVersion option> =
                task {
                    if not (visited.Add id) then
                        uncertain <- true
                        return None
                    else
                        match! read id with
                        | None -> return None
                        | Some version when id <> reference.DirectoryId && not (isOnPath version) -> return None
                        | Some version when
                            (match hits.TryGetValue id with
                             | true, struct (sha, blake, _) -> sha = version.Sha256Hash && blake = version.Blake3Hash
                             | _ -> false)
                            ->
                            let struct (_, _, file) = hits[id]
                            return Some file
                        | Some version ->
                            match version.Files |> Seq.filter isAtPath |> Seq.truncate 2 |> Seq.toList with
                            | [ file ] -> return Some file
                            | [] ->
                                let mutable next = None
                                let unseen = ResizeArray<DirectoryVersionId>()

                                for child in version.Directories do
                                    match hints.TryGetValue child with
                                    | true, true ->
                                        if next.IsSome then
                                            uncertain <- true

                                        next <- Some child
                                    | false, _ when unseen.Count < maxDirectoryVersionReads -> unseen.Add child
                                    | _ -> ()

                                if next.IsNone && unseen.Count <= readLimit - attempts then
                                    for child in unseen do
                                        if not uncertain then
                                            match! read child with
                                            | Some childVersion when isOnPath childVersion ->
                                                if next.IsSome then
                                                    uncertain <- true

                                                next <- Some child
                                            | _ -> ()

                                match next with
                                | Some child when not uncertain ->
                                    match known.TryGetValue child with
                                    | true, subtree when subtree.File.IsNone -> return None
                                    | _ -> return! findOnPath child
                                | _ -> return None
                            | _ ->
                                uncertain <- true
                                return None
                }

            /// Only a complete walk can establish absence. Check every declared child, even off the path.
            let rec visit id : Task<AnnotationSubtree option> =
                task {
                    cancellationToken.ThrowIfCancellationRequested()

                    if id = DirectoryVersionId.Empty || not (visited.Add id) then
                        return None
                    else
                        match known.TryGetValue id with
                        | true, answer -> return Some answer
                        | _ ->
                            match! read id with
                            | None -> return None
                            | Some version ->
                                let unseen =
                                    version.Directories
                                    |> Seq.filter (fun child -> not (known.ContainsKey child || fetched.ContainsKey child))
                                    |> Seq.truncate maxDirectoryVersionReads
                                    |> Seq.length

                                if version.Directories.Count > maxEntries || unseen > readLimit - attempts then
                                    return None
                                else
                                    let children = ResizeArray<AnnotationSubtree>()
                                    let mutable valid = true

                                    while valid && children.Count < version.Directories.Count do
                                        match! visit version.Directories[children.Count] with
                                        | Some child -> children.Add child
                                        | None -> valid <- false

                                    if not valid then
                                        return None
                                    else
                                        let answer = combine version children
                                        answer |> Option.iter (fun value -> pending[id] <- value)
                                        return answer
                }

            task {
                try
                    let! file = findOnPath reference.DirectoryId

                    match file with
                    | Some file ->
                        for id in visited do
                            saveHit fetched[id] file

                        extraReadsLeft <- maxExtraRequests
                        return Some(Some file)
                    | None ->
                        visited.Clear()
                        let! root = if uncertain then Task.FromResult None else visit reference.DirectoryId
                        let answer = remember reference pending root
                        extraReadsLeft <- if answer.IsSome then maxExtraRequests else extraReadsLeft - attempts
                        readsDirectoryVersions <- extraReadsLeft > 0
                        return answer |> Option.map (fun subtree -> subtree.File)
                with _ ->
                    cancellationToken.ThrowIfCancellationRequested()
                    readsDirectoryVersions <- false
                    return None
            }

        /// Read the selected Reference's listing before traversing history.
        member _.FindInAnnotatedReference(referenceDto: Reference.ReferenceDto) = findInListing referenceDto

        /// Called after checking access to this Reference, even when the same root appeared earlier.
        member _.Find(referenceDto: Reference.ReferenceDto) =
            task {
                cancellationToken.ThrowIfCancellationRequested()

                match known.TryGetValue referenceDto.DirectoryId with
                | true, answer when matchesRoot referenceDto answer -> return answer.File
                | true, _ -> return! findInListing referenceDto
                | _ when readsDirectoryVersions && referenceDto.RepositoryId = repositoryDto.RepositoryId ->
                    match! probe referenceDto with
                    | Some file -> return file
                    | None -> return! findInListing referenceDto
                | _ -> return! findInListing referenceDto
            }

        /// Reads the verified text bytes of a file at the path, once for each distinct content.
        member _.Read(fileVersion: FileVersion) =
            task {
                let key = contentKey fileVersion

                match (if key.IsSome then contents.TryGetValue key.Value else (false, null)) with
                | true, bytes -> return Ok bytes
                | false, _ ->
                    match! AnnotationMaterialization.materializeTargetText payloads repositoryDto path fileVersion correlationId cancellationToken with
                    | Ok materialized ->
                        if key.IsSome then
                            contents[key.Value] <- materialized.Bytes

                        return Ok materialized.Bytes
                    | Error error -> return Error error
            }

    /// Implements materialize annotation document for the server request pipeline.
    let private materializeAnnotationDocument (reader: AnnotationPathReader) (path: RelativePath) (referenceDto: Reference.ReferenceDto) =
        task {
            match! reader.Find referenceDto with
            | None -> return Ok None
            | Some fileVersion ->
                match! reader.Read fileVersion with
                | Ok bytes ->
                    let document = { SourceReference = toAnnotationSourceReference referenceDto; Path = normalizeAnnotationPath path; Content = bytes }

                    return Ok(Some document)
                | Error error -> return Error error
        }

    let internal unreadableAncestorBoundaryKind = "UnmaterializableAncestor"

    let internal annotationMaterializationBudgetBoundaryKind = "MaterializationBudgetExceeded"

    [<Literal>]
    let internal MaxRetainedAnnotationMaterializationBytes = 64L * 1024L * 1024L

    /// Attempts to reserve retained annotation bytes and returns an option or result instead of throwing.
    let internal tryReserveRetainedAnnotationBytes retainedBytes (document: AnnotationHistoryDocument) =
        let contentLength = if isNull document.Content then 0L else int64 document.Content.LongLength

        if
            contentLength > 0L
            && retainedBytes + contentLength > MaxRetainedAnnotationMaterializationBytes
        then
            Error annotationMaterializationBudgetBoundaryKind
        else
            Ok(retainedBytes + contentLength)

    /// Implements effective history document for the server request pipeline.
    let private effectiveHistoryDocument document basedOnReferenceId isAuthorized boundaryKind =
        { Document = document; BasedOnReferenceId = basedOnReferenceId; IsAuthorized = isAuthorized; BoundaryKind = boundaryKind }

    /// Implements empty annotation document for the server request pipeline.
    let private emptyAnnotationDocument path referenceDto =
        { SourceReference = toAnnotationSourceReference referenceDto; Path = normalizeAnnotationPath path; Content = Array.empty }

    /// Implements effective history from materialization result for the server request pipeline.
    let internal effectiveHistoryFromMaterializationResult path targetReferenceId referenceDto basedOnReferenceId materializationResult =
        match materializationResult with
        | Ok(Some document) -> Ok(effectiveHistoryDocument document basedOnReferenceId true None)
        | Ok None -> Ok(effectiveHistoryDocument (emptyAnnotationDocument path referenceDto) basedOnReferenceId true None)
        | Error materializationError when referenceDto.ReferenceId = targetReferenceId -> Error materializationError
        | Error _ -> Ok(effectiveHistoryDocument (emptyAnnotationDocument path referenceDto) basedOnReferenceId true (Some unreadableAncestorBoundaryKind))

    /// Materializes annotation history across references while preserving unreadable ancestor boundaries for the caller.
    let internal buildEffectiveHistory
        (context: HttpContext)
        (reader: AnnotationPathReader)
        (path: RelativePath)
        (targetReferenceId: ReferenceId)
        (references: Reference.ReferenceDto array)
        =
        task {
            let basedOnByReferenceId =
                let result = Dictionary<ReferenceId, ReferenceId option>()
                let previousByBranchId = Dictionary<BranchId, ReferenceId>()

                references
                |> Array.filter (fun referenceDto -> referenceDto.DeletedAt.IsNone)
                |> Array.sortBy (fun referenceDto -> referenceDto.CreatedAt)
                |> Array.iter (fun referenceDto ->
                    let basedOnReferenceId =
                        match tryGetBasedOnReferenceId referenceDto with
                        | Some referenceId -> Some referenceId
                        | None ->
                            match previousByBranchId.TryGetValue referenceDto.BranchId with
                            | true, previousReferenceId -> Some previousReferenceId
                            | false, _ -> None

                    result[referenceDto.ReferenceId] <- basedOnReferenceId
                    previousByBranchId[referenceDto.BranchId] <- referenceDto.ReferenceId)

                result

            let referenceById =
                references
                |> Array.map (fun referenceDto -> referenceDto.ReferenceId, referenceDto)
                |> dict

            let effectiveHistoryByReferenceId = Dictionary<ReferenceId, EffectiveHistoryDocument>()
            let mutable retainedBytes = 0L
            let mutable currentReferenceId = Some targetReferenceId
            let mutable error: AnnotationFailure option = None
            let mutable boundaryReached = false
            let visited = HashSet<ReferenceId>()

            while currentReferenceId.IsSome
                  && error.IsNone
                  && not boundaryReached
                  && visited.Add currentReferenceId.Value do
                let referenceId = currentReferenceId.Value

                match referenceById.TryGetValue referenceId with
                | false, _ -> boundaryReached <- true
                | true, referenceDto ->
                    let basedOnReferenceId =
                        match basedOnByReferenceId.TryGetValue referenceDto.ReferenceId with
                        | true, referenceId -> referenceId
                        | false, _ -> None

                    let! readCheck = canReadReferenceBranch context referenceDto

                    match readCheck with
                    | Error failure -> error <- Some failure
                    | Ok true ->
                        match! materializeAnnotationDocument reader path referenceDto with
                        | materializationResult ->
                            match effectiveHistoryFromMaterializationResult path targetReferenceId referenceDto basedOnReferenceId materializationResult with
                            | Ok document ->
                                match tryReserveRetainedAnnotationBytes retainedBytes document.Document with
                                | Ok nextRetainedBytes ->
                                    retainedBytes <- nextRetainedBytes
                                    effectiveHistoryByReferenceId[referenceDto.ReferenceId] <- document
                                    currentReferenceId <- basedOnReferenceId

                                    if document.BoundaryKind.IsSome then
                                        boundaryReached <- true
                                | Error boundaryKind ->
                                    effectiveHistoryByReferenceId[referenceDto.ReferenceId] <-
                                        effectiveHistoryDocument (emptyAnnotationDocument path referenceDto) basedOnReferenceId true (Some boundaryKind)

                                    boundaryReached <- true
                            | Error materializationError -> error <- Some(InvalidAnnotationRequest materializationError)
                    | Ok false ->
                        effectiveHistoryByReferenceId[referenceDto.ReferenceId] <-
                            effectiveHistoryDocument (emptyAnnotationDocument path referenceDto) basedOnReferenceId false None

                        boundaryReached <- true

            match error with
            | Some error -> return Error error
            | None -> return Ok(effectiveHistoryByReferenceId.Values |> Seq.toArray)
        }

    /// Adds based on link to the server request model.
    let private withBasedOnLink basedOnReferenceId (referenceDto: Reference.ReferenceDto) =
        match tryGetBasedOnReferenceId referenceDto with
        | Some _ -> referenceDto
        | None ->
            { referenceDto with
                Links =
                    referenceDto.Links
                    |> Seq.append [ ReferenceLinkType.BasedOn basedOnReferenceId ]
                    |> Array.ofSeq
            }

    /// Represents history window used by Grace Server APIs and background services.
    type internal HistoryWindow = { References: Reference.ReferenceDto array; SyntheticBasedOnByReferenceId: Dictionary<ReferenceId, ReferenceId> }

    /// Implements ordered history window with synthetic boundaries for the server request pipeline.
    let internal orderedHistoryWindowWithSyntheticBoundaries targetReferenceId maxReferences (references: Reference.ReferenceDto array) =
        let ordered =
            references
            |> Array.filter (fun referenceDto -> referenceDto.DeletedAt.IsNone)
            |> Array.sortBy (fun referenceDto -> referenceDto.CreatedAt)

        let syntheticBasedOnByReferenceId = Dictionary<ReferenceId, ReferenceId>()

        match
            ordered
            |> Array.tryFindIndex (fun referenceDto -> referenceDto.ReferenceId = targetReferenceId)
        with
        | None -> { References = ordered |> Array.truncate maxReferences; SyntheticBasedOnByReferenceId = syntheticBasedOnByReferenceId }
        | Some targetIndex ->
            let startIndex = max 0 (targetIndex - maxReferences + 1)
            let window = ordered[startIndex..targetIndex]

            if startIndex > 0 && window.Length > 0 then
                let basedOnReferenceId = ordered[startIndex - 1].ReferenceId

                window[0] <- window[0] |> withBasedOnLink basedOnReferenceId

                syntheticBasedOnByReferenceId[window[0].ReferenceId] <- basedOnReferenceId

            { References = window; SyntheticBasedOnByReferenceId = syntheticBasedOnByReferenceId }

    /// Implements include stored based on references for the server request pipeline.
    let private includeStoredBasedOnReferences
        (context: HttpContext)
        repositoryId
        correlationId
        maxReferences
        (syntheticBasedOnByReferenceId: Dictionary<ReferenceId, ReferenceId>)
        (references: Reference.ReferenceDto array)
        =
        task {
            let effectiveReferences = ResizeArray<Reference.ReferenceDto>(references)

            let knownReferenceIds = HashSet<ReferenceId>(references |> Array.map (fun referenceDto -> referenceDto.ReferenceId))

            let requestedBasedOnReferenceIds = HashSet<ReferenceId>()
            let mutable index = 0

            while index < effectiveReferences.Count do
                let referenceDto = effectiveReferences[index]

                match tryGetStoredBasedOnReferenceId syntheticBasedOnByReferenceId referenceDto with
                | Some basedOnReferenceId when
                    not (knownReferenceIds.Contains basedOnReferenceId)
                    && requestedBasedOnReferenceIds.Add basedOnReferenceId
                    ->
                    let basedOnReferenceActorProxy = Reference.CreateActorProxy basedOnReferenceId repositoryId correlationId
                    let! basedOnReference = basedOnReferenceActorProxy.Get correlationId

                    if
                        basedOnReference.ReferenceId <> ReferenceId.Empty
                        && basedOnReference.DeletedAt.IsNone
                        && basedOnReference.RepositoryId = repositoryId
                    then
                        let basedOnBranchActorProxy = Branch.CreateActorProxy basedOnReference.BranchId basedOnReference.RepositoryId correlationId
                        let! basedOnBranch = basedOnBranchActorProxy.Get correlationId
                        let! observableBasedOnReference = getObservableReferenceInBranchOrDefault context basedOnBranch basedOnReference

                        if observableBasedOnReference.ReferenceId <> ReferenceId.Empty then
                            let! branchReferences = getReferences basedOnReference.RepositoryId basedOnReference.BranchId Int32.MaxValue correlationId
                            let! visibleBranchReferences = filterVisibleReferenceWindowForBranch context basedOnBranch -1 branchReferences

                            let basedOnHistoryWindow =
                                if
                                    visibleBranchReferences
                                    |> Array.exists (fun branchReference -> branchReference.ReferenceId = basedOnReference.ReferenceId)
                                then
                                    visibleBranchReferences
                                else
                                    Array.append visibleBranchReferences [| basedOnReference |]
                                |> orderedHistoryWindowWithSyntheticBoundaries basedOnReference.ReferenceId maxReferences

                            for syntheticBasedOn in basedOnHistoryWindow.SyntheticBasedOnByReferenceId do
                                syntheticBasedOnByReferenceId[syntheticBasedOn.Key] <- syntheticBasedOn.Value

                            let mutable basedOnHistoryIndex = 0

                            while basedOnHistoryIndex < basedOnHistoryWindow.References.Length do
                                let basedOnHistoryReference = basedOnHistoryWindow.References[basedOnHistoryIndex]

                                if not (knownReferenceIds.Contains basedOnHistoryReference.ReferenceId) then
                                    knownReferenceIds.Add basedOnHistoryReference.ReferenceId |> ignore

                                    effectiveReferences.Add basedOnHistoryReference

                                basedOnHistoryIndex <- basedOnHistoryIndex + 1
                | _ -> ()

                index <- index + 1

            return effectiveReferences.ToArray()
        }

    /// Validates an annotation request and prepares the repository, branch, reference, and file-path inputs for storage.
    let private buildAnnotationForRequest (context: HttpContext) (parameters: AnnotateParameters) =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context

            match parameters.Validate() with
            | Error errors -> return Error(InvalidAnnotationRequest(annotationError correlationId (String.Join(" ", errors))))
            | Ok() when String.IsNullOrWhiteSpace parameters.Path ->
                return Error(InvalidAnnotationRequest(annotationError correlationId "Annotation Path must be a relative file path."))
            | Ok() when isMalformedAnnotationPath parameters.Path ->
                return Error(InvalidAnnotationRequest(annotationError correlationId "Annotation Path must be a relative file path."))
            | Ok() when parameters.TargetReferenceId = ReferenceId.Empty ->
                return Error(InvalidAnnotationRequest(annotationError correlationId (BranchError.getErrorMessage BranchError.InvalidReferenceId)))
            | Ok() ->
                let normalizedPath = normalizeAnnotationPath parameters.Path

                let repositoryActorProxy = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy graceIds.RepositoryId correlationId

                let! repositoryDto = repositoryActorProxy.Get correlationId

                let branchActorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId
                let! branchDto = branchActorProxy.Get correlationId
                let! isBranchObservable = BranchAudience.canObserveBranch context branchDto

                if not isBranchObservable then
                    return Error(InvalidAnnotationRequest(hiddenBranchError context (callerSuppliedBranchId context parameters)))
                else
                    let referenceActorProxy = Reference.CreateActorProxy parameters.TargetReferenceId graceIds.RepositoryId correlationId
                    let! targetReference = referenceActorProxy.Get correlationId

                    if
                        targetReference.ReferenceId <> ReferenceId.Empty
                        && (targetReference.RepositoryId <> graceIds.RepositoryId
                            || targetReference.BranchId <> graceIds.BranchId)
                    then
                        return Error(InvalidAnnotationRequest(annotationError correlationId (BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist)))
                    else
                        let! targetReference = getObservableReferenceInBranchOrDefault context branchDto targetReference

                        if targetReference.ReferenceId = ReferenceId.Empty then
                            return
                                Error(InvalidAnnotationRequest(annotationError correlationId (BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist)))
                        elif targetReference.DeletedAt.IsSome then
                            return Error(InvalidAnnotationRequest(annotationError correlationId "Annotation target Reference has been deleted."))
                        elif
                            targetReference.RepositoryId <> graceIds.RepositoryId
                            || targetReference.BranchId <> graceIds.BranchId
                        then
                            return
                                Error(InvalidAnnotationRequest(annotationError correlationId (BranchError.getErrorMessage BranchError.ReferenceIdDoesNotExist)))
                        else
                            let reader = AnnotationPathReader(repositoryDto, normalizedPath, correlationId, context.RequestAborted)

                            match! reader.FindInAnnotatedReference targetReference with
                            | None ->
                                return
                                    Error(
                                        InvalidAnnotationRequest(
                                            annotationError correlationId $"Annotation target path '{normalizedPath}' was not found in the target Reference."
                                        )
                                    )
                            | Some _ ->
                                let! branchReferences = getReferences targetReference.RepositoryId targetReference.BranchId Int32.MaxValue correlationId
                                let! visibleBranchReferences = filterVisibleReferenceWindowForBranch context branchDto -1 branchReferences

                                let localHistoryWindow =
                                    if
                                        visibleBranchReferences
                                        |> Array.exists (fun referenceDto -> referenceDto.ReferenceId = targetReference.ReferenceId)
                                    then
                                        visibleBranchReferences
                                    else
                                        Array.append visibleBranchReferences [| targetReference |]
                                    |> orderedHistoryWindowWithSyntheticBoundaries targetReference.ReferenceId parameters.MaxReferences

                                let! references =
                                    includeStoredBasedOnReferences
                                        context
                                        targetReference.RepositoryId
                                        correlationId
                                        parameters.MaxReferences
                                        localHistoryWindow.SyntheticBasedOnByReferenceId
                                        localHistoryWindow.References

                                match! buildEffectiveHistory context reader normalizedPath targetReference.ReferenceId references with
                                | Error error -> return Error error
                                | Ok history ->
                                    let traversal =
                                        AnnotationLineCore.traverseEffectiveBranchHistory targetReference.ReferenceId parameters.MaxReferences history

                                    match
                                        AnnotationLineCore.buildAnnotationFromEffectiveHistoryTraversal (
                                            parameters.LineRange,
                                            targetReference.ReferenceId,
                                            normalizedPath,
                                            parameters.ReferenceTypes,
                                            parameters.MaxReferences,
                                            parameters.IncludeLineText,
                                            traversal
                                        )
                                    with
                                    | Error errors -> return Error(InvalidAnnotationRequest(annotationError correlationId (String.Join(" ", errors))))
                                    | Ok annotation ->
                                        match Annotation.validate annotation with
                                        | Ok() -> return Ok annotation
                                        | Error errors -> return Error(InvalidAnnotationRequest(annotationError correlationId (String.Join(" ", errors))))
        }

    /// Coordinates process command with post success processing for Grace Server.
    let processCommandWithPostSuccess<'T when 'T :> BranchParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<BranchCommand>)
        (postSuccess: unit -> Task<Result<unit, CreatorScopeAdminGrant.CreatorAdminGrantFailure>>)
        (onFailure: unit -> unit)
        =
        task {
            let startTime = getCurrentInstant ()
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = Dictionary<string, obj>()

            try
                let commandName = context.Items["Command"] :?> string
                let! parameters = context |> parse<'T>
                parameterDictionary.AddRange(getParametersAsDictionary parameters)

                // We know these Id's from ValidateIds.Middleware, so let's set them so we never have to resolve them again.
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString
                parameters.BranchId <- graceIds.BranchIdString

                /// Coordinates handle command processing for Grace Server.
                let handleCommand cmd =
                    task {
                        let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId

                        //logToConsole
                        //    $"In Branch.Server.processCommand: command: {commandName}; OwnerId: {graceIds.OwnerIdString}; OrganizationId: {graceIds.OrganizationIdString}; RepositoryId: {graceIds.RepositoryIdString}; BranchId: {graceIds.BranchIdString}."

                        let dispatch =
                            task {
                                match cmd with
                                | BranchCommand.Assign _
                                | BranchCommand.Promote _
                                | BranchCommand.Commit _
                                | BranchCommand.Checkpoint _
                                | BranchCommand.Save _
                                | BranchCommand.Tag _
                                | BranchCommand.CreateExternal _
                                | BranchCommand.Rebase _ ->
                                    let! policy =
                                        task {
                                            try
                                                let! paths =
                                                    PermissionEvaluatorDefaults.directoryWritePolicy graceIds graceIds.BranchId context.User correlationId

                                                return Ok paths
                                            with _ ->
                                                return Error(GraceError.Create PermissionEvaluation.UnavailableMessage correlationId)
                                        }

                                    match policy with
                                    | Error error -> return Error error
                                    | Ok None -> return Error(GraceError.Create "Reference path permission denied." correlationId)
                                    | Ok(Some(grants, denials)) ->
                                        return!
                                            actorProxy.HandleWithDirectoryPermissions
                                                cmd
                                                (createMetadata context)
                                                (Some(graceIds.RepositoryId, graceIds.BranchId, grants, denials))
                                | _ -> return! actorProxy.Handle cmd (createMetadata context)
                            }

                        match! dispatch with
                        | Ok graceReturnValue ->
                            graceReturnValue
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance(nameof BranchId, graceIds.BranchId)
                                .enhance("Command", commandName)
                                .enhance("Path", context.Request.Path.Value)
                            |> ignore

                            match! postSuccess () with
                            | Ok() -> return! context |> result200Ok graceReturnValue
                            | Error failure ->
                                let graceError = failure.GraceError

                                graceError
                                    .enhance(parameterDictionary)
                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                    .enhance(nameof BranchId, graceIds.BranchId)
                                    .enhance("Command", commandName)
                                    .enhance("Path", context.Request.Path.Value)
                                |> ignore

                                return! context |> CreatorScopeAdminGrant.postSuccessFailureResult failure
                        | Error graceError ->
                            onFailure ()

                            graceError
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance(nameof BranchId, graceIds.BranchId)
                                .enhance("Command", commandName)
                                .enhance("Path", context.Request.Path.Value)
                            |> ignore

                            match graceError.Error with
                            | "Reference path permission denied." -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
                            | PermissionEvaluation.UnavailableMessage ->
                                return! (setStatusCode 503 >=> text PermissionEvaluation.UnavailableMessage) earlyReturn context
                            | _ -> return! context |> result400BadRequest graceError
                    }

                let validationResults = validations parameters

                let! validationsPassed = validationResults |> allPass

                log.LogDebug(
                    "{CurrentInstant}: In Branch.Server.processCommand: validationsPassed: {validationsPassed}.",
                    getCurrentInstantExtended (),
                    validationsPassed
                )

                if validationsPassed then
                    let! cmd = command parameters

                    match tryGetBranchHashLookupError context with
                    | Some graceError ->
                        onFailure ()
                        return! context |> result400BadRequest graceError
                    | None ->
                        let! result = handleCommand cmd
                        let duration = getDurationRightAligned_ms startTime

                        log.LogInformation(
                            "{CurrentInstant}: Node: {hostName}; Duration: {duration}; CorrelationId: {correlationId}; Finished {path}; Status code: {statusCode}; OwnerId: {ownerId}; OrganizationId: {organizationId}; RepositoryId: {repositoryId}; BranchId: {branchId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration,
                            correlationId,
                            context.Request.Path,
                            context.Response.StatusCode,
                            graceIds.OwnerIdString,
                            graceIds.OrganizationIdString,
                            graceIds.RepositoryIdString,
                            graceIds.BranchIdString
                        )

                        return result
                else
                    let! error = validationResults |> getFirstError
                    let errorMessage = BranchError.getErrorMessage error

                    log.LogDebug("{CurrentInstant}: error: {error}", getCurrentInstantExtended (), errorMessage)

                    let graceError =
                        (GraceError.Create errorMessage correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof BranchId, graceIds.BranchId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
            with
            | :? Grace.Actors.Services.QueryUnavailableException as ex ->
                onFailure ()
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message correlationId) context
            | ex ->
                onFailure ()

                log.LogError(
                    ex,
                    "{CurrentInstant}: Exception in Branch.Server.processCommand. CorrelationId: {correlationId}.",
                    getCurrentInstantExtended (),
                    (getCorrelationId context)
                )

                let graceError =
                    (GraceError.CreateWithException ex String.Empty correlationId)
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof BranchId, graceIds.BranchId)
                        .enhance("Path", context.Request.Path.Value)

                return!
                    context
                    |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex graceError
        }

    /// Coordinates process command processing for Grace Server.
    let processCommand<'T when 'T :> BranchParameters> (context: HttpContext) (validations: Validations<'T>) (command: 'T -> ValueTask<BranchCommand>) =
        processCommandWithPostSuccess context validations command (fun () -> Task.FromResult(Ok())) ignore

    /// Coordinates a branch command whose transient pre-publication state must be cleared after failure or cancellation.
    let processCommandWithFailure<'T when 'T :> BranchParameters>
        (context: HttpContext)
        (validations: Validations<'T>)
        (command: 'T -> ValueTask<BranchCommand>)
        onFailure
        =
        processCommandWithPostSuccess context validations command (fun () -> Task.FromResult(Ok())) onFailure

    /// Resolves resolve root directory version for reference command data from request or repository state.
    let private resolveRootDirectoryVersionForReferenceCommand repositoryId directoryVersionId sha256Hash blake3Hash correlationId =
        task {
            if directoryVersionId <> DirectoryVersionId.Empty then
                let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryVersionId repositoryId correlationId
                let! directoryVersionDto = directoryVersionActorProxy.Get correlationId
                let directoryVersion = directoryVersionDto.DirectoryVersion
                let requestedSha256Hash = string sha256Hash
                let requestedBlake3Hash = string blake3Hash

                if directoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
                    return Services.NoMatches
                elif
                    directoryVersion.RelativePath <> Constants.RootDirectoryPath
                    && directoryVersion.RelativePath <> "/"
                then
                    return Services.NoMatches
                elif
                    not (String.IsNullOrEmpty requestedSha256Hash)
                    && not ((string directoryVersion.Sha256Hash).StartsWith(requestedSha256Hash, StringComparison.OrdinalIgnoreCase))
                then
                    return Services.NoMatches
                elif
                    not (String.IsNullOrEmpty requestedBlake3Hash)
                    && not ((string directoryVersion.Blake3Hash).StartsWith(requestedBlake3Hash, StringComparison.OrdinalIgnoreCase))
                then
                    return Services.NoMatches
                else
                    return Services.UniqueMatch directoryVersion
            elif
                not (String.IsNullOrEmpty(string blake3Hash))
                && not (String.IsNullOrEmpty(string sha256Hash))
            then
                return! Services.getRootDirectoryVersionResolutionByHashQuery repositoryId sha256Hash blake3Hash correlationId
            elif not (String.IsNullOrEmpty(string blake3Hash)) then
                return! Services.getRootDirectoryVersionResolutionByBlake3Hash repositoryId blake3Hash correlationId
            elif not (String.IsNullOrEmpty(string sha256Hash)) then
                return! Services.getRootDirectoryVersionResolutionBySha256Hash repositoryId sha256Hash correlationId
            else
                return Services.NoMatches
        }

    /// Checks every path under one resolved root against the Library catalog in a single read. A path the catalog owns
    /// is recorded as this request's rejection, so the Branch command is never sent. Otherwise the command carries the
    /// Library anchor from that same read. A failed read throws, and the request fails before anything is sent.
    let internal libraryCheckedReferenceCommand
        (context: HttpContext)
        (readLibrary: string seq -> Task<string option * Grace.Types.Library.LibraryAnchor>)
        (createCommand: ReferenceId * DirectoryVersionId * Sha256Hash * Blake3Hash * ReferenceText * Grace.Types.Library.LibraryAnchor option -> BranchCommand)
        referenceId
        (directoryVersion: DirectoryVersion)
        candidatePaths
        referenceText
        correlationId
        =
        task {
            let! libraryPath, libraryAnchor = readLibrary candidatePaths

            libraryPath
            |> Option.iter (fun path -> setLibraryPolicyError context path correlationId)

            return
                createCommand (
                    referenceId,
                    directoryVersion.DirectoryVersionId,
                    directoryVersion.Sha256Hash,
                    directoryVersion.Blake3Hash,
                    referenceText,
                    Some libraryAnchor
                )
        }

    /// Implements reference command from root for the server request pipeline.
    let private referenceCommandFromRoot
        (context: HttpContext)
        (createCommand: ReferenceId * DirectoryVersionId * Sha256Hash * Blake3Hash * ReferenceText * Grace.Types.Library.LibraryAnchor option -> BranchCommand)
        repositoryId
        referenceId
        directoryVersionId
        sha256Hash
        blake3Hash
        referenceText
        correlationId
        =
        task {
            match! resolveRootDirectoryVersionForReferenceCommand repositoryId directoryVersionId sha256Hash blake3Hash correlationId with
            | Services.UniqueMatch directoryVersion ->
                let directoryVersionActor = DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId repositoryId correlationId
                let! descendants = directoryVersionActor.GetRecursiveDirectoryVersions false correlationId

                // The traversal is already read for the Library check; checking it in memory adds no reads.
                let missingDirectoryVersionIds = Grace.Actors.MissingDirectoryVersionChecks.inTraversal directoryVersion descendants.Value

                let candidatePaths =
                    seq {
                        yield string directoryVersion.RelativePath

                        yield! directoryVersion.Files |> Seq.map (fun file -> string file.RelativePath)

                        yield!
                            descendants.Value
                            |> Seq.collect (fun descendant ->
                                seq {
                                    yield string descendant.DirectoryVersion.RelativePath

                                    yield!
                                        descendant.DirectoryVersion.Files
                                        |> Seq.map (fun file -> string file.RelativePath)
                                })
                    }

                let! command =
                    libraryCheckedReferenceCommand
                        context
                        (Services.tryFindLibraryPathAndAnchor repositoryId correlationId)
                        createCommand
                        referenceId
                        directoryVersion
                        candidatePaths
                        referenceText
                        correlationId

                if missingDirectoryVersionIds.Length > 0 then
                    setMissingDirectoryVersionsError context missingDirectoryVersionIds correlationId

                return command
            // These paths never read the Library catalog, so the Reference is left unanchored rather than inferred.
            | Services.NoMatches -> return createCommand (referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
            | Services.AmbiguousMatches _ ->
                setAmbiguousBranchHashLookupError context sha256Hash blake3Hash correlationId
                return createCommand (referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, None)
        }

    /// Validates validate reference root locator inputs before server processing continues.
    let validateReferenceRootLocator (parameters: CreateReferenceParameters) =
        Input.oneOfTheseValuesMustBeProvided
            [|
                parameters.DirectoryVersionId
                parameters.Sha256Hash
                parameters.Blake3Hash
            |]
            BranchError.EitherDirectoryVersionIdOrSha256HashRequired

    /// Validates the caller-supplied stable identity required by every Reference producer.
    let validateReferenceId referenceId = Guid.isNotEmpty referenceId BranchError.InvalidReferenceId

    /// Assign permits an empty message and has no length limit. Use the optional Reference message null check.
    let internal validateAssignMessage (parameters: AssignParameters) = String.maxLength parameters.Message Int32.MaxValue BranchError.StringIsTooLong

    /// Preserves the focused Commit validation seam while using the Reference-wide identity rule.
    let validateCommitReferenceId (parameters: CommitReferenceParameters) = validateReferenceId parameters.ReferenceId

    /// Record the matched route only for a 500. An unavailable visibility check already has its own 503 log.
    let private answerQueryFailure (context: HttpContext) (ex: exn) (error: GraceError) = QueryFailure.answer "/branch" ex error context

    /// Validate and execute a Branch query, returning its result or a correlated error.
    let processQuery<'T, 'U when 'T :> BranchParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IBranchActor, 'U>)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let parameterDictionary = getParametersAsDictionary parameters

            try
                let validationResults = validations parameters

                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    // Get the actor proxy for the branch.
                    let branchGuid = Guid.Parse(graceIds.BranchIdString)
                    let repositoryId = Guid.Parse(graceIds.RepositoryIdString)
                    let actorProxy = Branch.CreateActorProxy branchGuid repositoryId correlationId

                    // Execute the query.
                    let! queryResult = query context maxCount actorProxy

                    match tryGetBranchHashLookupError context with
                    | Some graceError -> return! context |> result400BadRequest graceError
                    | None ->
                        // Wrap the query result in a GraceReturnValue.
                        let graceReturnValue =
                            (GraceReturnValue.Create queryResult correlationId)
                                .enhance(parameterDictionary)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance(nameof BranchId, graceIds.BranchId)
                                .enhance("Path", context.Request.Path.Value)

                        match context.Items.TryGetValue versionReferenceIdItemKey with
                        | true, referenceId -> graceReturnValue.enhance (nameof ReferenceId, referenceId) |> ignore
                        | _ -> ()

                        return! context |> result200Ok graceReturnValue
                else
                    let! error = validationResults |> getFirstError

                    let graceError =
                        (GraceError.Create (BranchError.getErrorMessage error) correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof BranchId, graceIds.BranchId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
            with ex ->
                let graceError =
                    (GraceError.CreateWithException ex String.Empty correlationId)
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof BranchId, graceIds.BranchId)
                        .enhance("Path", context.Request.Path.Value)

                return! answerQueryFailure context ex graceError
        }

    /// Runs the normal branch query pipeline only after the target branch is observable to the caller.
    let private processObservableQuery<'T, 'U when 'T :> BranchParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        maxCount
        (query: QueryResult<IBranchActor, 'U>)
        =
        task {
            match! requireObservableBranch context parameters with
            | Ok _ -> return! processQuery context parameters validations maxCount query
            | Error error -> return! context |> result400BadRequest error
        }

    /// Loads the branch that owns a reference so inherited visibility is evaluated from the durable branch state.
    let private loadReferenceBranch (referenceDto: Reference.ReferenceDto) correlationId =
        task {
            let branchActorProxy = Branch.CreateActorProxy referenceDto.BranchId referenceDto.RepositoryId correlationId
            return! branchActorProxy.Get correlationId
        }

    /// Chooses the maximum bounded reference-history scan size for a public reference window.
    let internal visibleReferenceScanLimitCap maxCount =
        if maxCount < 0 then
            Int32.MaxValue
        else
            Math.Max(visibleReferenceMaxScanLimit, maxCount)

    /// Chooses the first bounded reference-history scan size for a public reference window.
    let internal initialVisibleReferenceScanLimit maxCount =
        if maxCount <= 0 then
            0
        else
            Math.Min(visibleReferenceScanLimitCap maxCount, Math.Max(visibleReferenceInitialScanLimit, maxCount))

    /// Chooses the next bounded reference-history scan size for a public reference window refill.
    let internal nextVisibleReferenceScanLimit maxCount currentLimit =
        let scanLimitCap = visibleReferenceScanLimitCap maxCount

        if currentLimit >= scanLimitCap then
            currentLimit
        else
            let doubled = if currentLimit > Int32.MaxValue / 2 then Int32.MaxValue else currentLimit * 2

            Math.Min(scanLimitCap, doubled)

    /// Reads and refills a bounded branch reference-history window before public max-count projection.
    let private getVisibleReferencesWithLoader
        (context: HttpContext)
        (branchDto: BranchDto)
        maxCount
        (loadReferences: int -> Task<Reference.ReferenceDto array>)
        =
        task {
            if maxCount <= 0 then
                return Array.empty<Reference.ReferenceDto>
            else
                let mutable queryLimit = initialVisibleReferenceScanLimit maxCount
                let mutable visibleReferences = Array.empty<Reference.ReferenceDto>
                let mutable lastFetchedCount = 0
                let mutable keepScanning = true

                while keepScanning do
                    let! references = loadReferences queryLimit
                    lastFetchedCount <- references.Length
                    let! filteredReferences = filterVisibleReferenceWindowForBranch context branchDto maxCount references
                    visibleReferences <- filteredReferences

                    let nextQueryLimit = nextVisibleReferenceScanLimit maxCount queryLimit

                    keepScanning <-
                        filteredReferences.Length < maxCount
                        && lastFetchedCount >= queryLimit
                        && nextQueryLimit > queryLimit

                    queryLimit <- nextQueryLimit

                return visibleReferences
        }

    /// Reads a branch reference window with hidden rows removed before max-count projection.
    let private getVisibleReferences (context: HttpContext) (branchDto: BranchDto) maxCount =
        task {
            return!
                getVisibleReferencesWithLoader context branchDto maxCount (fun queryLimit ->
                    getReferences branchDto.RepositoryId branchDto.BranchId queryLimit (getCorrelationId context))
        }

    /// Reads a typed branch reference window with hidden rows removed before max-count projection.
    let private getVisibleReferencesByType (context: HttpContext) (branchDto: BranchDto) referenceType maxCount =
        task {
            return!
                getVisibleReferencesWithLoader context branchDto maxCount (fun queryLimit ->
                    getReferencesByType referenceType branchDto.RepositoryId branchDto.BranchId queryLimit (getCorrelationId context))
        }

    /// Selects the latest reference that remains observable after inherited branch visibility is applied.
    let private getLatestVisibleReference (context: HttpContext) (branchDto: BranchDto) =
        task {
            let! references = getVisibleReferences context branchDto 1
            return references |> Array.tryLast
        }

    /// Builds latest reference buckets from visible rows only so hidden rows cannot occupy a requested type bucket.
    let private getLatestVisibleReferencesByTypes (context: HttpContext) (branchDto: BranchDto) (referenceTypes: ReferenceType array) =
        task {
            let buckets = Dictionary<ReferenceType, Reference.ReferenceDto>()

            let mutable index = 0

            while index < referenceTypes.Length do
                let referenceType = referenceTypes[index]
                let! references = getVisibleReferencesByType context branchDto referenceType 1

                references.FirstOrDefault(Reference.ReferenceDto.Default)
                |> fun referenceDto ->
                    if referenceDto.ReferenceId <> ReferenceId.Empty then
                        buckets[referenceType] <- referenceDto

                index <- index + 1

            return buckets :> IReadOnlyDictionary<ReferenceType, Reference.ReferenceDto>
        }

    /// Applies hidden-as-missing behavior to direct reference lookups after loading the reference's owning branch. The
    /// route checked BranchRead only on the Branch the request names, so a Reference on another Branch needs it there too.
    let private getObservableReferenceOrDefault (context: HttpContext) (referenceDto: Reference.ReferenceDto) =
        task {
            if referenceDto.ReferenceId = ReferenceId.Empty then
                return Reference.ReferenceDto.Default
            else
                let! branchDto = loadReferenceBranch referenceDto (getCorrelationId context)

                let! canReadBranch =
                    if referenceDto.BranchId = (getGraceIds context).BranchId then
                        Task.FromResult true
                    else
                        BranchAudience.hasBranchRead context branchDto

                if not canReadBranch then
                    return Reference.ReferenceDto.Default
                else
                    let! isObservable = BranchAudience.canObserveReferenceInBranch context branchDto referenceDto
                    return if isObservable then referenceDto else Reference.ReferenceDto.Default
        }

    /// Checks whether a directory version satisfies the caller's optional SHA-256 and BLAKE3 prefix evidence.
    let private directoryVersionMatchesHashQuery (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) (directoryVersion: Grace.Types.Common.DirectoryVersion) =
        let requestedSha256Hash = string sha256Hash
        let requestedBlake3Hash = string blake3Hash

        let shaMatches =
            String.IsNullOrEmpty requestedSha256Hash
            || (string directoryVersion.Sha256Hash).StartsWith(requestedSha256Hash, StringComparison.OrdinalIgnoreCase)

        let blake3Matches =
            String.IsNullOrEmpty requestedBlake3Hash
            || (string directoryVersion.Blake3Hash).StartsWith(requestedBlake3Hash, StringComparison.OrdinalIgnoreCase)

        shaMatches && blake3Matches

    /// Checks whether a directory version is a root suitable for reference-root hash lookups.
    let private isReferenceRootDirectoryVersion (directoryVersion: Grace.Types.Common.DirectoryVersion) =
        directoryVersion.RelativePath = Constants.RootDirectoryPath
        || directoryVersion.RelativePath = "/"

    /// Find one confirmed owner per distinct matching ID. Prefixes must still consider later candidates.
    let internal nestedHashReferences
        (sha256Hash: Sha256Hash)
        (blake3Hash: Blake3Hash)
        (scan: string -> string -> (Grace.Types.Common.DirectoryVersion array -> Task<bool>) -> Task<unit>)
        (parents: DirectoryVersionId array -> Task<DirectoryVersionId array>)
        (references: DirectoryVersionId array -> (Reference.ReferenceDto array -> Task<bool>) -> Task<bool>)
        (accept: Grace.Types.Common.DirectoryVersion -> Reference.ReferenceDto -> Task<bool>)
        (work: DirectoryVersionReachabilityWork)
        (token: System.Threading.CancellationToken)
        =
        task {
            let candidates = HashSet<DirectoryVersionId>()
            let owners = List<Reference.ReferenceDto>()
            let exact = (string sha256Hash).Length = 64 || (string blake3Hash).Length = 64

            // Group direct root probes for prefixes, but never defer an exact candidate to a later page.
            let waiting = ResizeArray<Grace.Types.Common.DirectoryVersion>()

            /// Direct References name their candidate. A parent query returns only IDs, so confirm
            /// each unresolved candidate against the cached recursive listing of a visible ancestor.
            let probe (batch: DirectoryVersionId array) (unresolved: Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>) direct =
                task {
                    token.ThrowIfCancellationRequested()
                    work.DirectoryVersionsVisited <- work.DirectoryVersionsVisited + batch.Length

                    /// One root can establish visibility for several distinct matches.
                    let visitRows (rows: Reference.ReferenceDto array) =
                        task {
                            let mutable index = 0

                            while unresolved.Count > 0 && index < rows.Length do
                                token.ThrowIfCancellationRequested()
                                let row = rows[index]
                                let ids = if direct then [| row.DirectoryId |] else Array.ofSeq unresolved.Keys

                                for id in ids do
                                    match unresolved.TryGetValue id with
                                    | true, dv ->
                                        let! eligible = accept dv row

                                        if eligible then
                                            owners.Add row
                                            unresolved.Remove id |> ignore
                                    | _ -> ()

                                index <- index + 1

                            return unresolved.Count = 0
                        }

                    let! _ = references batch visitRows
                    token.ThrowIfCancellationRequested()
                }

            /// Only expand candidates for which the direct query found no eligible Reference.
            let flush () =
                task {
                    let unresolved = Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>()

                    for dv in waiting do
                        unresolved.Add(dv.DirectoryVersionId, dv)

                    waiting.Clear()
                    do! probe (Array.ofSeq unresolved.Keys) unresolved true

                    // The parent query returns IDs without child links. Only candidates with identical
                    // immediate parents can safely share every subsequent ancestor and Reference probe.
                    let paths = ResizeArray<DirectoryVersionId array * Grace.Types.Common.DirectoryVersion>()

                    for dv in unresolved.Values do
                        token.ThrowIfCancellationRequested()
                        let! ids = parents [| dv.DirectoryVersionId |]

                        if ids.Length > 0 then
                            paths.Add((ids, dv))

                    for _, pathsWithSameParents in paths |> Seq.groupBy (fst >> Set.ofArray) do
                        let group = Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>()

                        for _, dv in pathsWithSameParents do
                            group.Add(dv.DirectoryVersionId, dv)

                        let seen = HashSet<DirectoryVersionId>()
                        let pending = Queue<DirectoryVersionId>()

                        /// Visit each reachable ancestor once within this group.
                        let enqueue ids =
                            for id in ids do
                                if seen.Add id then
                                    pending.Enqueue id

                        enqueue (Seq.head pathsWithSameParents |> fst)

                        while group.Count > 0 && pending.Count > 0 do
                            token.ThrowIfCancellationRequested()
                            let batch = Array.init (min 32 pending.Count) (fun _ -> pending.Dequeue())
                            do! probe batch group false

                            if group.Count > 0 then
                                let! next = parents batch
                                enqueue next
                }

            /// A full hash can stop after the first confirmed owner. Prefixes still need every distinct candidate.
            let visit (page: Grace.Types.Common.DirectoryVersion array) =
                task {
                    let mutable index = 0
                    let mutable stop = false

                    while not stop && index < page.Length do
                        token.ThrowIfCancellationRequested()
                        let dv = page[index]

                        if
                            directoryVersionMatchesHashQuery sha256Hash blake3Hash dv
                            && candidates.Add dv.DirectoryVersionId
                        then
                            waiting.Add dv

                            if exact || waiting.Count = 32 then
                                do! flush ()
                                stop <- exact && owners.Count > 0

                        index <- index + 1

                    return stop
                }

            token.ThrowIfCancellationRequested()

            if (string sha256Hash).Length >= (string blake3Hash).Length then
                do! scan "Sha256Hash" sha256Hash visit
            else
                do! scan "Blake3Hash" blake3Hash visit

            token.ThrowIfCancellationRequested()

            if waiting.Count > 0 then
                do! flush ()

            token.ThrowIfCancellationRequested()
            return owners.ToArray()
        }


    /// Narrow the Branch's References before the usual visibility, recursive tree and owner checks.
    let private getNestedHashReferences (context: HttpContext) (branch: BranchDto) sha blake accept =
        task {
            let work = DirectoryVersionReachabilityWork()
            let correlationId = getCorrelationId context
            let token = context.RequestAborted

            /// Let the visitor end a full hash scan after confirming an owner.
            let scan field prefix visit = scanDirectoryVersionsByHashPrefix branch.RepositoryId field prefix visit work correlationId token
            /// Follow child IDs recorded in DirectoryVersion creation events.
            let parents ids = readParentDirectoryVersionIds branch.RepositoryId ids work correlationId token

            /// The caller applies the live Reference and audience checks before stopping the scan.
            let references ids visit =
                scanReferencesOnDirectoryVersions branch.RepositoryId ids (OnBranches [| branch.BranchId |]) visit work correlationId token

            let! rows = nestedHashReferences sha blake scan parents references accept work token

            log.LogInformation(
                "Recursive size candidates. CorrelationId: {CorrelationId}; Visited: {Visited}; HashPages: {HashPages}; HashRows: {HashRows}; ParentPages: {ParentPages}; ParentRows: {ParentRows}; ReferencePages: {ReferencePages}; ReferenceRows: {ReferenceRows}",
                correlationId,
                work.DirectoryVersionsVisited,
                work.HashPages,
                work.HashRows,
                work.ParentPages,
                work.ParentRows,
                work.ReferencePages,
                work.ReferenceRows
            )

            return rows
        }

    /// Resolve the audience before narrowing either lookup. If a check is unavailable, inspect all References
    /// so the visibility filter encounters the same failure whenever it needs that check.

    let private getReferencesForHashLookup (context: HttpContext) (branchDto: BranchDto) includeOnlyReferenceRoots sha256Hash blake3Hash accept =
        task {
            let correlationId = getCorrelationId context

            let! canReadMatchesOnly =
                task {
                    try
                        do! BranchAudience.resolveBranchAudience context branchDto
                        return true
                    with ex when
                        not context.RequestAborted.IsCancellationRequested
                        && AuthorizationMiddleware.isUnavailableVisibilityCheck context ex ->
                        return false
                }

            if not canReadMatchesOnly then
                return! getReferences branchDto.RepositoryId branchDto.BranchId Int32.MaxValue correlationId
            elif includeOnlyReferenceRoots then
                return! getReferencesByRootHashPrefix branchDto.RepositoryId branchDto.BranchId sha256Hash blake3Hash correlationId
            else
                let! _ = getNestedHashReferences context branchDto sha256Hash blake3Hash accept
                // Confirmed nested matches were recorded while visiting each Reference.
                return [||]
        }

    /// Resolves caller-supplied hash evidence only across directories owned by observable references in the requested branch.
    /// Also returns, for each match, the observable roots that contain it.
    let private resolveObservableDirectoryVersionByHash
        (expired: HashSet<DirectoryVersionId>)
        (context: HttpContext)
        (branchDto: BranchDto)
        includeOnlyReferenceRoots
        (sha256Hash: Sha256Hash)
        (blake3Hash: Blake3Hash)
        =
        task {
            let correlationId = getCorrelationId context

            let matchesByDirectoryVersionId = Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>()

            let owningRootIds = Dictionary<DirectoryVersionId, List<DirectoryVersionId>>()

            /// Multiple visible roots can contain the same DirectoryVersion.
            let addMatch rootDirectoryVersionId directoryVersion =
                if directoryVersionMatchesHashQuery sha256Hash blake3Hash directoryVersion then
                    let directoryVersionId = directoryVersion.DirectoryVersionId

                    if matchesByDirectoryVersionId.TryAdd(directoryVersionId, directoryVersion) then
                        owningRootIds[directoryVersionId] <- List()

                    owningRootIds[directoryVersionId].Add rootDirectoryVersionId

            // A prefix can find several candidates in the same tree.
            let listings = Dictionary<DirectoryVersionId, Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>>()

            /// Confirm the candidate in the actual recursive listing before relying on the parent index.
            let accept (candidate: Grace.Types.Common.DirectoryVersion) (row: Reference.ReferenceDto) =
                task {
                    let id = row.DirectoryId

                    if row.BranchId <> branchDto.BranchId || expired.Contains id then
                        return false
                    else
                        let! visible = filterVisibleReferenceWindowForBranch context branchDto 1 [| row |]

                        if visible.Length = 0 then
                            return false
                        else
                            if not (listings.ContainsKey id) then
                                let actor = DirectoryVersion.CreateActorProxy id branchDto.RepositoryId correlationId
                                let! listing = actor.GetRecursiveDirectoryVersions false correlationId
                                let matches = Dictionary<DirectoryVersionId, Grace.Types.Common.DirectoryVersion>()

                                for dto in listing.Value do
                                    if directoryVersionMatchesHashQuery sha256Hash blake3Hash dto.DirectoryVersion then
                                        matches.TryAdd(dto.DirectoryVersion.DirectoryVersionId, dto.DirectoryVersion)
                                        |> ignore

                                listings.Add(id, matches)

                            match listings[id].TryGetValue candidate.DirectoryVersionId with
                            | true, dv ->
                                addMatch id dv
                                return true
                            | _ -> return false
                }

            let! branchReferences = getReferencesForHashLookup context branchDto includeOnlyReferenceRoots sha256Hash blake3Hash accept
            let! visibleReferences = filterVisibleReferenceWindowForBranch context branchDto -1 branchReferences
            let rootDirectoryVersionIds = visibleReferences |> Array.map _.DirectoryId |> Array.distinct

            for rootDirectoryVersionId in rootDirectoryVersionIds do
                let directoryActorProxy = DirectoryVersion.CreateActorProxy rootDirectoryVersionId branchDto.RepositoryId correlationId

                if includeOnlyReferenceRoots then
                    // Only roots can match, so read each root alone. A failed recursive read must not fail this lookup.
                    let! root = directoryActorProxy.Get correlationId

                    if isReferenceRootDirectoryVersion root.DirectoryVersion then
                        addMatch rootDirectoryVersionId root.DirectoryVersion
                else
                    let! directoryVersionDtos = directoryActorProxy.GetRecursiveDirectoryVersions false correlationId

                    for dto in directoryVersionDtos.Value do
                        addMatch rootDirectoryVersionId dto.DirectoryVersion

            let matches = matchesByDirectoryVersionId.Values.ToArray()

            let resolution =
                match matches.Length with
                | 0 -> Services.NoMatches
                | 1 -> Services.UniqueMatch matches[0]
                | _ -> Services.AmbiguousMatches matches

            return resolution, owningRootIds
        }

    /// Recheck ownership after the tree read because References can expire. The one-row window selects the newest
    /// visible Reference, breaking CreatedAt ties by higher ReferenceId. Nested matches stop at the first live root.
    let private tryGetObservableOwner (context: HttpContext) (branchDto: BranchDto) (rootDirectoryVersionIds: List<DirectoryVersionId>) =
        task {
            let mutable index = 0
            let mutable owner = None

            while owner.IsNone && index < rootDirectoryVersionIds.Count do
                let! references =
                    getReferencesByDirectoryVersionId branchDto.RepositoryId branchDto.BranchId rootDirectoryVersionIds[index] (getCorrelationId context)

                let! visibleReferences = filterVisibleReferenceWindowForBranch context branchDto 1 references

                owner <-
                    visibleReferences
                    |> Array.tryHead
                    |> Option.map (fun reference -> reference.ReferenceId)

                index <- index + 1

            return owner
        }

    /// Resolves hash-addressed directory data only when the requested branch has an observable owning reference, and reads
    /// that Reference again before answering.
    let private tryResolveObservableDirectoryVersionByHash
        (context: HttpContext)
        (actorProxy: IBranchActor)
        (restrict:
            Services.VersionHashPrefixResolution<Grace.Types.Common.DirectoryVersion>
                -> Task<Services.VersionHashPrefixResolution<Grace.Types.Common.DirectoryVersion>>)
        (sha256Hash: Sha256Hash)
        (blake3Hash: Blake3Hash)
        includeOnlyReferenceRoots
        =
        task {
            let correlationId = getCorrelationId context
            let! branchDto = actorProxy.Get correlationId
            let expired = HashSet<DirectoryVersionId>()

            let mutable retry = true
            let mutable result = None

            while retry do
                retry <- false
                context.RequestAborted.ThrowIfCancellationRequested()

                let! resolution, owningRootIds =
                    resolveObservableDirectoryVersionByHash expired context branchDto includeOnlyReferenceRoots sha256Hash blake3Hash

                match! restrict resolution with
                | Services.UniqueMatch directoryVersion ->
                    let roots = owningRootIds[directoryVersion.DirectoryVersionId]
                    let! owner = tryGetObservableOwner context branchDto roots

                    match owner with
                    | Some id -> result <- Some(directoryVersion, id)
                    | None ->
                        // Only the first nested owner was selected. Retry without it if it expired during path checks.
                        retry <- not includeOnlyReferenceRoots && roots.Count = 1 && expired.Add roots[0]
                | Services.NoMatches -> ()
                | Services.AmbiguousMatches _ -> setAmbiguousBranchHashLookupError context sha256Hash blake3Hash correlationId

            return result
        }

    /// Checks that the parent Branch exists and that the caller can observe it. A parent outside the caller's audience
    /// fails with the error a missing parent gets, so creating from it, moving a Branch under it, or reassigning a deleted
    /// Branch's children to it stores nothing and doesn't reveal it (Issue #1251).
    let private observableParentBranchExists (context: HttpContext) (graceIds: GraceIds) parentBranchId parentBranchName correlationId =
        task {
            match!
                Branch.branchExists
                    graceIds.OwnerId
                    graceIds.OrganizationId
                    graceIds.RepositoryId
                    parentBranchId
                    parentBranchName
                    correlationId
                    BranchError.ParentBranchDoesNotExist
            with
            | Error error -> return Error error
            | Ok() ->
                match! resolveBranchId graceIds.OwnerId graceIds.OrganizationId graceIds.RepositoryId parentBranchId parentBranchName correlationId with
                | None -> return Error BranchError.ParentBranchDoesNotExist
                | Some resolvedParentBranchId ->
                    let parentActorProxy = Branch.CreateActorProxy resolvedParentBranchId graceIds.RepositoryId correlationId
                    let! parentBranchDto = parentActorProxy.Get correlationId

                    match! BranchAudience.canObserveBranch context parentBranchDto with
                    | true -> return Ok()
                    | false -> return Error BranchError.ParentBranchDoesNotExist
        }
        |> ValueTask<Result<unit, BranchError>>

    /// Creates a new branch.
    let Create: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// The ordinary create checks, which read the parent Branch and the Branch name.
                let createValidations (parameters: CreateBranchParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        Guid.isValidAndNotEmptyGuid parameters.ParentBranchId BranchError.InvalidBranchId
                        String.isValidGraceName parameters.ParentBranchName BranchError.InvalidBranchName
                        observableParentBranchExists context graceIds parameters.ParentBranchId parameters.ParentBranchName parameters.CorrelationId
                        Branch.parentBranchAllowsPromotions
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.ParentBranchId
                            parameters.ParentBranchName
                            parameters.CorrelationId
                            BranchError.ParentBranchDoesNotAllowPromotions
                        Branch.branchNameDoesNotExist
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchName
                            parameters.CorrelationId
                            BranchError.BranchNameAlreadyExists
                        visibilityInputIsImplemented parameters.Visibility
                        ownershipInputIsImplemented parameters.Ownership
                    |]

                /// Implements validations for the server request pipeline. A refused contributor-owned Branch is the only
                /// check, so the refusal comes before any read.
                let validations (parameters: CreateBranchParameters) =
                    match contributorOwnedBranchRefusal (ApplicationContext.ContributorOwnedWorkEnabled()) parameters.Ownership with
                    | Some refusal -> [| ValueTask<Result<unit, BranchError>>(Error refusal) |]
                    | None -> createValidations parameters

                /// Implements command for the server request pipeline.
                let command (parameters: CreateBranchParameters) =
                    task {
                        /// Retains the existing fallback command. A recorded error prevents its dispatch.
                        let fallback () =
                            BranchCommand.Create(
                                graceIds.BranchId,
                                (BranchName parameters.BranchName),
                                Constants.DefaultParentBranchId,
                                ReferenceId.Empty,
                                parameters.ReferenceId,
                                graceIds.OwnerId,
                                graceIds.OrganizationId,
                                graceIds.RepositoryId,
                                parameters.InitialPermissions,
                                ResourceVisibility.Private,
                                ResourceOwnership.RepositoryOwned,
                                UserId String.Empty
                            )

                        let! parentId =
                            resolveBranchId
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                graceIds.RepositoryId
                                parameters.ParentBranchId
                                parameters.ParentBranchName
                                parameters.CorrelationId

                        let repositoryActorProxy = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy graceIds.RepositoryId parameters.CorrelationId

                        let! repositoryDto = repositoryActorProxy.Get parameters.CorrelationId

                        // Check the request even if the parent stopped resolving after validation.
                        let policy = resolveBranchVisibility repositoryDto.RepositoryType parameters.Ownership parameters.Visibility

                        match parentId, policy with
                        | _, Error message ->
                            let error = GraceError.Create message parameters.CorrelationId
                            error.Properties["Path"] <- context.Request.Path.Value
                            context.Items[branchHashLookupErrorItemKey] <- error
                            return fallback ()
                        | None, Ok _ -> return fallback ()
                        | Some parentBranchId, Ok(visibility, ownership) ->
                            let repositoryId = Guid.Parse(parameters.RepositoryId)

                            let creatorUserId =
                                PrincipalMapper.tryGetUserId context.User
                                |> Option.map UserId
                                |> Option.defaultValue (UserId String.Empty)

                            let parentBranchActorProxy = Branch.CreateActorProxy parentBranchId repositoryId parameters.CorrelationId

                            let! parentBranch = parentBranchActorProxy.Get parameters.CorrelationId

                            return
                                BranchCommand.Create(
                                    graceIds.BranchId,
                                    (BranchName parameters.BranchName),
                                    parentBranchId,
                                    parentBranch.BasedOn.ReferenceId,
                                    parameters.ReferenceId,
                                    graceIds.OwnerId,
                                    graceIds.OrganizationId,
                                    graceIds.RepositoryId,
                                    parameters.InitialPermissions,
                                    visibility,
                                    ownership,
                                    creatorUserId
                                )
                    }
                    |> ValueTask<BranchCommand>

                /// Ensures creator admin before the handler returns success.
                let ensureCreatorAdmin () =
                    task {
                        let graceIds = getGraceIds context

                        match!
                            CreatorScopeAdminGrant.ensureCreatorAdminForCreatedScope
                                context
                                (Grace.Types.Authorization.Scope.Branch(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId, graceIds.BranchId))
                        with
                        | Ok _ -> return Ok()
                        | Error error -> return Error error
                    }

                context.Items.Add("Command", nameof Create)
                return! processCommandWithPostSuccess context validations command ensureCreatorAdmin ignore
            }

    /// A Rebase may name a Reference on a parent Branch within the request Repository.
    let internal validateRebaseReference
        (context: HttpContext)
        (repositoryId: RepositoryId)
        (loadBranch: Reference.ReferenceDto -> Task<BranchDto>)
        (referenceDto: Reference.ReferenceDto)
        =
        task {
            if
                referenceDto.ReferenceId = ReferenceId.Empty
                || referenceDto.RepositoryId <> repositoryId
            then
                return Error BranchError.ReferenceIdDoesNotExist
            else
                let! branchDto = loadBranch referenceDto
                let! visible = BranchAudience.canObserveReferenceInBranch context branchDto referenceDto
                return if visible then Ok() else Error BranchError.ReferenceIdDoesNotExist
        }

    /// Rebases a branch on its parent branch.
    let Rebase: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: RebaseParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        task {
                            if parameters.BasedOn = ReferenceId.Empty then
                                return Ok()
                            else
                                let referenceActor = Reference.CreateActorProxy parameters.BasedOn graceIds.RepositoryId parameters.CorrelationId
                                let! referenceDto = referenceActor.Get parameters.CorrelationId

                                return!
                                    validateRebaseReference
                                        context
                                        graceIds.RepositoryId
                                        (fun dto -> loadReferenceBranch dto parameters.CorrelationId)
                                        referenceDto
                        }
                        |> ValueTask<Result<unit, BranchError>>
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Commit
                            parameters.CorrelationId
                            BranchError.CommitIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: RebaseParameters) =
                    BranchCommand.Rebase(parameters.ReferenceId, parameters.BasedOn)
                    |> returnValueTask

                context.Items.Add("Command", nameof Rebase)
                return! processCommand context validations command
            }

    /// Assigns a specific directory version as the next promotion reference for a branch.
    let Assign: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                /// Implements validations for the server request pipeline.
                let validations (parameters: AssignParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        validateAssignMessage parameters
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        Input.oneOfTheseValuesMustBeProvided
                            [|
                                parameters.DirectoryVersionId
                                parameters.Sha256Hash
                                parameters.Blake3Hash
                            |]
                            BranchError.EitherDirectoryVersionIdOrSha256HashRequired
                        Branch.branchAllowsAssign
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            parameters.CorrelationId
                            BranchError.AssignIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: AssignParameters) =
                    task {
                        match!
                            resolveRootDirectoryVersionForReferenceCommand
                                repositoryId
                                parameters.DirectoryVersionId
                                parameters.Sha256Hash
                                parameters.Blake3Hash
                                parameters.CorrelationId
                        with
                        | Services.UniqueMatch directoryVersion ->
                            return
                                Some(
                                    Assign(
                                        parameters.ReferenceId,
                                        directoryVersion.DirectoryVersionId,
                                        directoryVersion.Sha256Hash,
                                        directoryVersion.Blake3Hash,
                                        ReferenceText parameters.Message
                                    )
                                )
                        | Services.NoMatches -> return None
                        | Services.AmbiguousMatches _ ->
                            setAmbiguousBranchHashLookupError context parameters.Sha256Hash parameters.Blake3Hash parameters.CorrelationId
                            return None
                    }

                let! parameters = context |> parse<AssignParameters>
                context.Items.Add("Command", nameof Assign)

                context.Request.Body.Seek(0L, IO.SeekOrigin.Begin) |> ignore

                match! String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (BranchError.getErrorMessage error) (getCorrelationId context))
                | Ok() ->
                    match! String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash with
                    | Error error ->
                        return!
                            context
                            |> result400BadRequest (GraceError.Create (BranchError.getErrorMessage error) (getCorrelationId context))
                    | Ok() ->
                        try
                            match! command parameters with
                            | Some command -> return! processCommand context validations (fun parameters -> ValueTask<BranchCommand>(command))
                            | None ->
                                match tryGetBranchHashLookupError context with
                                | Some graceError -> return! context |> result400BadRequest graceError
                                | None ->
                                    return!
                                        context
                                        |> result400BadRequest (
                                            GraceError.Create
                                                (getErrorMessage BranchError.EitherDirectoryVersionIdOrSha256HashRequired)
                                                (getCorrelationId context)
                                        )
                        with :? Grace.Actors.Services.QueryUnavailableException as ex ->
                            return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create ex.Message (getCorrelationId context)) context
            }

    /// Records a pre-change rejection when the source Branch a Promote names doesn't prove the base it supplies.
    let private setPromotionSourceError (context: HttpContext) (branchError: BranchError) correlationId =
        let graceError = GraceError.Create (getErrorMessage branchError) correlationId
        graceError.Properties["Path"] <- context.Request.Path.Value
        context.Items[branchHashLookupErrorItemKey] <- graceError

    /// Checks that the source Branch a Promote names proves `basedOn` is the base of the promoted root. The source must
    /// be a live child of the receiving Branch in this Repository and still be based on `basedOn`, and its latest Rebase
    /// must be onto `basedOn`. The root must be the source's latest Commit or Promotion made at or after that Rebase, so
    /// work prepared before the source last rebased is refused rather than given a base it didn't start from. A hidden
    /// or missing source gets the same answer as a non-child. The receiving Branch
    /// checks that `basedOn` is still its latest Promotion in the turn that writes the new one.
    let internal verifyPromotionSource
        (getSourceBranch: unit -> Task<BranchDto option>)
        (getLatestRebase: unit -> Task<Reference.ReferenceDto option>)
        (repositoryId: RepositoryId)
        (receivingBranchId: BranchId)
        (basedOn: ReferenceId)
        (directoryVersionId: DirectoryVersionId)
        =
        task {
            match! getSourceBranch () with
            | Some source when
                source.RepositoryId = repositoryId
                && source.ParentBranchId = receivingBranchId
                && source.DeletedAt.IsNone
                ->
                if source.BasedOn.ReferenceId <> basedOn then
                    return Error PromoteSourceIsNotBasedOnSuppliedPromotion
                else
                    match! getLatestRebase () with
                    | Some rebase when rebase.Links |> Seq.contains (ReferenceLinkType.BasedOn basedOn) ->
                        let promotedWorkFollowsRebase =
                            [ source.LatestCommit; source.LatestPromotion ]
                            |> List.exists (fun reference ->
                                reference.ReferenceId <> ReferenceId.Empty
                                && reference.DirectoryId = directoryVersionId
                                && reference.CreatedAt >= rebase.CreatedAt)

                        if promotedWorkFollowsRebase then
                            return Ok()
                        else
                            return Error PromotedWorkIsNotFromSuppliedBase
                    | _ -> return Error PromotedWorkIsNotFromSuppliedBase
            | _ -> return Error PromoteSourceIsNotAChild
        }

    /// Creates a Promotion on the receiving Branch from a source child's work, recording the Promotion that work
    /// started from as its BasedOn link after the source and the receiving Branch both prove it.
    let Promote: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: PromoteParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        (if
                             parameters.SourceBranchId = BranchId.Empty
                             || parameters.BasedOn = ReferenceId.Empty
                         then
                             Error PromoteSourceAndBaseAreRequired
                         else
                             Ok())
                        |> ValueTask<Result<unit, BranchError>>
                        String.isNotEmpty parameters.Message BranchError.MessageIsRequired
                        String.maxLength parameters.Message 2048 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Promotion
                            parameters.CorrelationId
                            BranchError.PromotionIsDisabled
                    |]

                /// Resolves the root, then checks the source's proof of the base unless the root was already refused.
                let command (parameters: PromoteParameters) =
                    task {
                        let! command =
                            referenceCommandFromRoot
                                context
                                (fun (referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor) ->
                                    Promote(referenceId, directoryVersionId, sha256Hash, blake3Hash, referenceText, libraryAnchor, parameters.BasedOn))
                                graceIds.RepositoryId
                                parameters.ReferenceId
                                parameters.DirectoryVersionId
                                parameters.Sha256Hash
                                parameters.Blake3Hash
                                (ReferenceText parameters.Message)
                                parameters.CorrelationId

                        match tryGetBranchHashLookupError context, command with
                        | None, Promote(_, directoryVersionId, _, _, _, _, basedOn) ->
                            let correlationId = parameters.CorrelationId

                            /// Hide the source before checking its base or reading its latest Rebase.
                            let getSourceBranch () =
                                task {
                                    let sourceActorProxy = Branch.CreateActorProxy parameters.SourceBranchId graceIds.RepositoryId correlationId

                                    match! sourceActorProxy.Exists correlationId with
                                    | true ->
                                        let! source = sourceActorProxy.Get correlationId
                                        let! visible = BranchAudience.canObserveBranch context source
                                        return if visible then Some source else None
                                    | false -> return None
                                }

                            let! verification =
                                verifyPromotionSource
                                    getSourceBranch
                                    (fun () -> getLatestRebase graceIds.RepositoryId parameters.SourceBranchId)
                                    graceIds.RepositoryId
                                    graceIds.BranchId
                                    basedOn
                                    directoryVersionId

                            match verification with
                            | Ok() -> ()
                            | Error branchError -> setPromotionSourceError context branchError correlationId
                        | _ -> ()

                        return command
                    }
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof Promote)
                return! processCommand context validations command
            }

    /// Creates a commit reference pointing to the current root directory version in the branch.
    let Commit: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: CommitReferenceParameters) =
                    [|
                        validateCommitReferenceId parameters
                        String.isNotEmpty parameters.Message BranchError.MessageIsRequired
                        String.maxLength parameters.Message 2048 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Commit
                            parameters.CorrelationId
                            BranchError.CommitIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CommitReferenceParameters) =
                    referenceCommandFromRoot
                        context
                        BranchCommand.Commit
                        graceIds.RepositoryId
                        parameters.ReferenceId
                        parameters.DirectoryVersionId
                        parameters.Sha256Hash
                        parameters.Blake3Hash
                        (ReferenceText parameters.Message)
                        parameters.CorrelationId
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof Commit)
                return! processCommand context validations command
            }

    /// Creates a checkpoint reference pointing to the current root directory version in the branch.
    let Checkpoint: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateReferenceParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        String.maxLength parameters.Message 2048 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Checkpoint
                            parameters.CorrelationId
                            BranchError.CheckpointIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateReferenceParameters) =
                    referenceCommandFromRoot
                        context
                        BranchCommand.Checkpoint
                        graceIds.RepositoryId
                        parameters.ReferenceId
                        parameters.DirectoryVersionId
                        parameters.Sha256Hash
                        parameters.Blake3Hash
                        (ReferenceText parameters.Message)
                        parameters.CorrelationId
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof Checkpoint)
                return! processCommand context validations command
            }

    /// Creates a save reference pointing to the current root directory version in the branch.
    /// Manifest-backed files are accepted only after repository-local manifest accounting is durably incremented;
    /// WholeFileContent save behavior continues to use the existing directory-version validation path.
    let Save: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let mutable pendingWatchPublication: WatchPublicationKey option = None

                /// Clears delivery-only source state when the durable Reference change does not succeed.
                let clearPendingWatchPublication () =
                    pendingWatchPublication |> Option.iter removeWatchPublicationSource

                    pendingWatchPublication <- None

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateReferenceParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        String.maxLength parameters.Message 4096 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Save
                            parameters.CorrelationId
                            BranchError.SaveIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateReferenceParameters) =
                    task {
                        let! branchCommand =
                            referenceCommandFromRoot
                                context
                                BranchCommand.Save
                                graceIds.RepositoryId
                                parameters.ReferenceId
                                parameters.DirectoryVersionId
                                parameters.Sha256Hash
                                parameters.Blake3Hash
                                (ReferenceText parameters.Message)
                                parameters.CorrelationId

                        pendingWatchPublication <-
                            prepareWatchPublicationSource
                                (tryGetWatchProcessId context |> Option.defaultValue Guid.Empty)
                                graceIds.RepositoryId
                                graceIds.BranchId
                                parameters.ReferenceId

                        return branchCommand
                    }
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof Save)
                return! processCommandWithFailure context validations command clearPendingWatchPublication
            }

    /// Creates a tag reference pointing to the specified root directory version in the branch.
    let Tag: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateReferenceParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        String.maxLength parameters.Message 2048 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.Tag
                            parameters.CorrelationId
                            BranchError.TagIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateReferenceParameters) =
                    referenceCommandFromRoot
                        context
                        BranchCommand.Tag
                        graceIds.RepositoryId
                        parameters.ReferenceId
                        parameters.DirectoryVersionId
                        parameters.Sha256Hash
                        parameters.Blake3Hash
                        (ReferenceText parameters.Message)
                        parameters.CorrelationId
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof Tag)
                return! processCommand context validations command
            }

    /// Creates an external reference pointing to the specified root directory version in the branch.
    let CreateExternal: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: CreateReferenceParameters) =
                    [|
                        validateReferenceId parameters.ReferenceId
                        String.maxLength parameters.Message 2048 BranchError.StringIsTooLong
                        String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                        String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                        validateReferenceRootLocator parameters
                        Branch.branchAllowsReferenceType
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.BranchId
                            parameters.BranchName
                            ReferenceType.External
                            parameters.CorrelationId
                            BranchError.ExternalIsDisabled
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: CreateReferenceParameters) =
                    referenceCommandFromRoot
                        context
                        BranchCommand.CreateExternal
                        graceIds.RepositoryId
                        parameters.ReferenceId
                        parameters.DirectoryVersionId
                        parameters.Sha256Hash
                        parameters.Blake3Hash
                        (ReferenceText parameters.Message)
                        parameters.CorrelationId
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof CreateExternal)
                return! processCommand context validations command
            }


    /// Enables and disables `grace assign` commands in the provided branch.
    let EnableAssign: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableAssign(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableAssign)
                return! processCommand context validations command
            }

    /// Enables and disables promotion references in the provided branch.
    let EnablePromotion: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnablePromotion(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnablePromotion)
                return! processCommand context validations command
            }

    /// Enables and disables commit references in the provided branch.
    let EnableCommit: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableCommit(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableCommit)
                return! processCommand context validations command
            }

    /// Enables and disables checkpoint references in the provided branch.
    let EnableCheckpoint: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableCheckpoint(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableCheckpoint)
                return! processCommand context validations command
            }

    /// Enables and disables save references in the provided branch.
    let EnableSave: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableSave(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableSave)
                return! processCommand context validations command
            }

    /// Enables and disables tag references in the provided branch.
    let EnableTag: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableTag(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableTag)
                return! processCommand context validations command
            }

    /// Enables and disables external references in the provided branch.
    let EnableExternal: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableExternal(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableExternal)
                return! processCommand context validations command
            }

    /// Enables and disables auto-rebase for the provided branch.
    let EnableAutoRebase: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: EnableFeatureParameters) = [||]

                /// Implements command for the server request pipeline.
                let command (parameters: EnableFeatureParameters) = EnableAutoRebase(parameters.Enabled) |> returnValueTask

                context.Items.Add("Command", nameof EnableAutoRebase)
                return! processCommand context validations command
            }

    /// Sets the promotion mode for the provided branch.
    let SetPromotionMode: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                /// Implements validations for the server request pipeline.
                let validations (parameters: SetPromotionModeParameters) =
                    [|
                        Grace.Shared.Validation.Branch.toPromotionMode parameters.PromotionMode
                        |> Result.map ignore
                        |> returnValueTask
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: SetPromotionModeParameters) =
                    match Grace.Shared.Validation.Branch.toPromotionMode parameters.PromotionMode with
                    | Ok promotionMode -> SetPromotionMode(promotionMode) |> returnValueTask
                    // The validation above already refused these, so this can't run. It must never fall back to a mode.
                    | Error error -> invalidOp (BranchError.getErrorMessage error)

                context.Items.Add("Command", nameof SetPromotionMode)
                return! processCommand context validations command
            }

    /// Deletes the provided branch.
    let Delete: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: DeleteBranchParameters) =
                    // With no new parent named, reassigned children go to the deleted Branch's parent. A named new
                    // parent must exist, so the children are never sent somewhere the caller did not ask for, and the
                    // caller must be able to observe it; a hidden one fails as missing (Issue #1251).
                    if
                        parameters.ReassignChildBranches
                        && not (
                            String.IsNullOrEmpty(parameters.NewParentBranchId)
                            && String.IsNullOrEmpty(parameters.NewParentBranchName)
                        )
                    then
                        [|
                            Guid.isValidAndNotEmptyGuid parameters.NewParentBranchId BranchError.InvalidBranchId
                            String.isValidGraceName parameters.NewParentBranchName BranchError.InvalidBranchName
                            observableParentBranchExists context graceIds parameters.NewParentBranchId parameters.NewParentBranchName parameters.CorrelationId
                        |]
                    else
                        [||]

                /// Implements command for the server request pipeline.
                let command (parameters: DeleteBranchParameters) =
                    task {
                        let! newParentBranchIdOption =
                            task {
                                if parameters.ReassignChildBranches then
                                    if
                                        not <| String.IsNullOrEmpty(parameters.NewParentBranchId)
                                        || not <| String.IsNullOrEmpty(parameters.NewParentBranchName)
                                    then
                                        // The validations resolved this new parent, which leaves it in the cache. If it
                                        // no longer resolves, the delete is rejected before it is sent: a None here
                                        // would send the children to the deleted Branch's parent instead.
                                        match!
                                            resolveBranchId
                                                graceIds.OwnerId
                                                graceIds.OrganizationId
                                                graceIds.RepositoryId
                                                parameters.NewParentBranchId
                                                parameters.NewParentBranchName
                                                parameters.CorrelationId
                                        with
                                        | Some newParentBranchId -> return Some newParentBranchId
                                        | None ->
                                            setParentBranchDoesNotExistError context (getCorrelationId context)
                                            return None
                                    else
                                        return None
                                else
                                    return None
                            }

                        return BranchCommand.DeleteLogical(parameters.Force, parameters.DeleteReason, parameters.ReassignChildBranches, newParentBranchIdOption)
                    }
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof DeleteLogical)
                return! processCommand context validations command
            }

    /// Updates the parent branch of the provided branch.
    let UpdateParentBranch: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context

                /// Implements validations for the server request pipeline.
                let validations (parameters: UpdateParentBranchParameters) =
                    [|
                        Input.eitherIdOrNameMustBeProvided
                            parameters.NewParentBranchId
                            parameters.NewParentBranchName
                            BranchError.EitherBranchIdOrBranchNameRequired
                        Guid.isValidAndNotEmptyGuid parameters.NewParentBranchId BranchError.InvalidBranchId
                        String.isValidGraceName parameters.NewParentBranchName BranchError.InvalidBranchName
                        observableParentBranchExists context graceIds parameters.NewParentBranchId parameters.NewParentBranchName parameters.CorrelationId
                        Branch.parentBranchAllowsPromotions
                            graceIds.OwnerId
                            graceIds.OrganizationId
                            graceIds.RepositoryId
                            parameters.NewParentBranchId
                            parameters.NewParentBranchName
                            parameters.CorrelationId
                            BranchError.ParentBranchDoesNotAllowPromotions
                    |]

                /// Implements command for the server request pipeline.
                let command (parameters: UpdateParentBranchParameters) =
                    task {
                        match!
                            resolveBranchId
                                graceIds.OwnerId
                                graceIds.OrganizationId
                                graceIds.RepositoryId
                                parameters.NewParentBranchId
                                parameters.NewParentBranchName
                                parameters.CorrelationId
                        with
                        | Some newParentBranchId -> return BranchCommand.UpdateParentBranch newParentBranchId
                        | None ->
                            // This should never happen due to validations, log error for debugging
                            log.LogError(
                                "{CurrentInstant}: Failed to resolve new parent branch ID after validations passed. NewParentBranchId: {NewParentBranchId}, NewParentBranchName: {NewParentBranchName}",
                                getCurrentInstantExtended (),
                                parameters.NewParentBranchId,
                                parameters.NewParentBranchName
                            )
                            // Return Guid.Empty which will be caught by the actor or cause a validation error
                            return BranchCommand.UpdateParentBranch Guid.Empty
                    }
                    |> ValueTask<BranchCommand>

                context.Items.Add("Command", nameof UpdateParentBranch)
                return! processCommand context validations command
            }

    /// Verify the stored automatic deletion deadline. Today's SaveDays only sets the protection a new Save would provide.
    let private protectsSwitchRoot (reference: Reference.ReferenceDto) (repository: RepositoryDto) (reminder: Grace.Types.Reminder.ReminderDto) now =
        let days = float repository.SaveDays

        repository.RepositoryId = reference.RepositoryId
        && repository.OrganizationId = reference.OrganizationId
        && repository.OwnerId = reference.OwnerId
        && repository.DeletedAt.IsNone
        && days >= 0.0
        && days < 65536.0
        && reminder.ReminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId reference.RepositoryId reference.ReferenceId
        && reminder.ActorName = ActorName.Reference
        && reminder.ActorId = $"referenceactor/{reference.ReferenceId:N}"
        && reminder.RepositoryId = reference.RepositoryId
        && reminder.OrganizationId = reference.OrganizationId
        && reminder.OwnerId = reference.OwnerId
        && reminder.ReminderType = ReminderTypes.PhysicalDeletion
        && reminder.ReminderTime > now
        && reminder.ReminderTime >= reference.CreatedAt + NodaTime.Duration.FromDays(days)
        && match reminder.State with
           | Grace.Types.Reminder.ReminderState.ReferencePhysicalDeletion root ->
               root.RepositoryId = reference.RepositoryId
               && root.BranchId = reference.BranchId
               && root.DirectoryVersionId = reference.DirectoryId
               && root.Sha256Hash = reference.Sha256Hash
               && root.Blake3Hash = reference.Blake3Hash
           | _ -> false

    /// Optional evidence must never turn an ordinary Branch read into a dependency on expiry storage.
    let internal addSwitchSaveProtection
        (parameters: GetBranchParameters)
        (response: GraceReturnValue<BranchDto>)
        (visible: Reference.ReferenceDto -> Task<bool>)
        (readRepository: RepositoryId -> Task<RepositoryDto>)
        (readReminder: ReminderId -> Task<Grace.Types.Reminder.ReminderDto>)
        =
        task {
            let branch = response.ReturnValue
            let latest = branch.LatestReference

            if
                parameters.IncludeSwitchSaveProtection
                && branch.SaveEnabled
                && branch.DeletedAt.IsNone
                && not branch.ShouldRecomputeLatestReferences
                && latest.DeletedAt.IsNone
                && latest.ReferenceId <> ReferenceId.Empty
                && latest.DirectoryId <> DirectoryVersionId.Empty
                && latest.OwnerId = branch.OwnerId
                && latest.OrganizationId = branch.OrganizationId
                && latest.RepositoryId = branch.RepositoryId
                && latest.BranchId = branch.BranchId
                && not (String.IsNullOrWhiteSpace latest.Sha256Hash)
                && not (String.IsNullOrWhiteSpace latest.Blake3Hash)
            then
                try
                    let! observable = visible latest

                    if observable then
                        let! confirmed =
                            task {
                                match latest.ReferenceType with
                                | ReferenceType.Commit -> return true
                                | ReferenceType.Save
                                | ReferenceType.Checkpoint when
                                    latest.CreatedAt <= response.EventTime
                                    && response.EventTime - latest.CreatedAt < NodaTime.Duration.FromDays(1)
                                    ->
                                    let! repository = readRepository branch.RepositoryId

                                    let! reminder =
                                        readReminder (Grace.Actors.Reference.automaticPhysicalDeletionReminderId branch.RepositoryId latest.ReferenceId)

                                    return protectsSwitchRoot latest repository reminder response.EventTime
                                | _ -> return false
                            }

                        if confirmed then
                            response.enhance ("SwitchSaveProtectedReferenceId", string latest.ReferenceId)
                            |> ignore
                with
                | :? OperationCanceledException as ex when ex.CancellationToken.IsCancellationRequested -> return raise ex
                | _ -> () // Absent evidence keeps the Save.
        }

    /// Gets details about the provided branch.
    let Get: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    let! parameters = context |> parse<GetBranchParameters>
                    let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId (getCorrelationId context)
                    let! branchDto = actorProxy.Get(getCorrelationId context)
                    let! isObservable = BranchAudience.canObserveBranch context branchDto

                    let! result =
                        match isObservable with
                        | true ->
                            let graceReturnValue =
                                (GraceReturnValue.Create branchDto (getCorrelationId context))
                                    .enhance(getParametersAsDictionary parameters)
                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                    .enhance(nameof BranchId, graceIds.BranchId)
                                    .enhance("Path", context.Request.Path.Value)

                            task {
                                let correlationId = getCorrelationId context

                                do!
                                    addSwitchSaveProtection
                                        parameters
                                        graceReturnValue
                                        (BranchAudience.canObserveReferenceInBranch context branchDto)
                                        (fun id -> (Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy id correlationId).Get correlationId)
                                        (fun id -> (Grace.Actors.Extensions.ActorProxy.Reminder.CreateActorProxy id correlationId).Get correlationId)

                                return! context |> result200Ok graceReturnValue
                            }
                        | false ->
                            context
                            |> result400BadRequest (hiddenBranchError context (callerSuppliedBranchId context parameters))

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Keeps the References a client may materialize. A Promotion qualifies only by the rule the Branch projection uses,
    /// so a PromotionSet step written before its set finished applying is never offered.
    let internal keepMaterializableSelection
        (readPromotionSetOutcome: PromotionSetId -> Task<Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option>)
        (selected: Reference.ReferenceDto array)
        =
        task {
            let kept = List<Reference.ReferenceDto>()

            for referenceDto in selected do
                if referenceDto.ReferenceType <> ReferenceType.Promotion then
                    kept.Add referenceDto
                else
                    let! projectable = Grace.Actors.Branch.isProjectablePromotion readPromotionSetOutcome referenceDto

                    if projectable then
                        kept.Add referenceDto

            return kept.ToArray()
        }

    /// Reads the References a materialization-boundary selector may materialize: one Reference read by ID, one
    /// single-partition branch query by root, or the branch's newest Reference of a type. The Promotion type takes the
    /// current Promotion from `branchDto`, the Branch read that authorized the caller. The default reads nothing here.
    let private readMaterializableSelection
        repositoryId
        branchId
        (branchDto: BranchDto)
        (parameters: GetReferenceMaterializationBoundaryParameters)
        correlationId
        =
        task {
            let readPromotionSetOutcome = Grace.Actors.Branch.readPromotionSetOutcome repositoryId correlationId

            if parameters.DirectoryVersionId <> DirectoryVersionId.Empty then
                let! matches = getReferencesByDirectoryVersionId repositoryId branchId parameters.DirectoryVersionId correlationId
                return! keepMaterializableSelection readPromotionSetOutcome matches
            elif not (String.IsNullOrWhiteSpace parameters.ReferenceId) then
                match Guid.TryParse parameters.ReferenceId with
                | true, referenceId ->
                    let referenceActor = Grace.Actors.Extensions.ActorProxy.Reference.CreateActorProxy referenceId repositoryId correlationId
                    let! referenceDto = referenceActor.Get correlationId
                    return! keepMaterializableSelection readPromotionSetOutcome [| referenceDto |]
                | _ -> return Array.empty
            elif not (String.IsNullOrWhiteSpace parameters.ReferenceType) then
                match discriminatedUnionFromString<ReferenceType> parameters.ReferenceType with
                | Some ReferenceType.Promotion ->
                    // The Branch's publication record decides its current Promotion (Decision 34R2A).
                    if branchDto.LatestPromotion.ReferenceId = ReferenceId.Empty then
                        return Array.empty
                    else
                        return [| branchDto.LatestPromotion |]
                | Some referenceType ->
                    let! latest = getLatestReferenceByType referenceType repositoryId branchId
                    return latest |> Option.toArray
                | None -> return Array.empty
            else
                return Array.empty
        }

    /// Walk immutable versions without writing recursive cache blobs. Only descend into readable children.
    let private visibleContent (context: HttpContext) (root: DirectoryVersion) canRead =
        task {
            let pending = Queue<DirectoryVersion>()
            let seen = HashSet<Guid>()
            let paths = ResizeArray<RelativePath>()
            let files = ResizeArray<FileVersion>()
            pending.Enqueue root

            while pending.Count > 0 do
                context.RequestAborted.ThrowIfCancellationRequested()
                let node = pending.Dequeue()

                if not (seen.Add node.DirectoryVersionId) then
                    invalidOp "Repeated DirectoryVersion."

                paths.Add node.RelativePath

                for file in node.Files do
                    if canRead file.RelativePath then
                        files.Add file

                for childId in node.Directories do
                    let correlationId = getCorrelationId context
                    let actor = DirectoryVersion.CreateActorProxy childId root.RepositoryId correlationId
                    let! child = actor.Get correlationId
                    let value = child.DirectoryVersion

                    if
                        value.RepositoryId <> root.RepositoryId
                        || value.DirectoryVersionId <> childId
                        || child.DeletedAt.IsSome
                    then
                        invalidOp "Incomplete DirectoryVersion."

                    if canRead value.RelativePath then
                        pending.Enqueue value

            return paths.ToArray(), files.ToArray()
        }

    /// Evaluate all paths against one set of role assignments and rules, then check again before sending metadata.
    let private connectRead (context: HttpContext) referenceId (boundary: Reference.ReferenceMaterializationBoundaryDto) root =
        task {
            let ids = getGraceIds context
            let correlationId = getCorrelationId context
            let branch = Resource.Branch(ids.OwnerId, ids.OrganizationId, ids.RepositoryId, ids.BranchId)
            let repo = Resource.Repository(ids.OwnerId, ids.OrganizationId, ids.RepositoryId)
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let principals = PrincipalMapper.getPrincipals context.User

            /// Read all relevant scopes once per check. Compare the values of the mutable permission lists.
            let loadPolicy () =
                task {
                    let! roles =
                        Authorization.scopesForResource branch
                        |> List.map (fun scope -> PermissionEvaluatorDefaults.getAssignmentsForScope (scope, correlationId))
                        |> Task.WhenAll

                    let operations = Authorization.effectiveOperations (Authorization.RoleCatalog.getAll ()) (List.concat roles) principals
                    let! rules = PermissionEvaluatorDefaults.getPathPermissionsForRepository (ids.RepositoryId, correlationId)

                    let values = rules |> List.map (fun rule -> rule.Path, List.ofSeq rule.Permissions)

                    return (operations repo, operations branch, values), rules
                }

            try
                let! policy, rules = loadPolicy ()
                let repositoryOps, branchOps, _ = policy

                if not (repositoryOps.Contains RepositoryRead && branchOps.Contains BranchRead) then
                    return! EntityNotFound.respond context
                else
                    let actor = Branch.CreateActorProxy ids.BranchId ids.RepositoryId correlationId
                    let! dto = actor.Get correlationId

                    let filtered = WholeRootRead.hasDenial claims rules || not (repositoryOps.Contains PathRead)

                    let canRead path =
                        match Authorization.checkPathPermission rules claims path PathRead with
                        | Some(Allowed _) -> true
                        | Some(Denied _) -> false
                        | None -> repositoryOps.Contains PathRead

                    let! paths, files =
                        if filtered then
                            visibleContent context root canRead
                        else
                            Task.FromResult([||], [||])

                    let! current, _ = if filtered then loadPolicy () else Task.FromResult(policy, rules)

                    if current <> policy then
                        return! RequestErrors.FORBIDDEN "Access changed during Connect." earlyReturn context
                    else
                        let response: Reference.ConnectReadDto =
                            {
                                BranchName = dto.BranchName
                                ReferenceId = referenceId
                                Boundary =
                                    if filtered then
                                        { Reference.ReferenceMaterializationBoundaryDto.Default with
                                            RepositoryId = ids.RepositoryId
                                            BranchId = ids.BranchId
                                            EventCursor = boundary.EventCursor
                                        }
                                    else
                                        boundary
                                Filtered = filtered
                                RelativeDirectories = paths
                                Files = files
                            }

                        return! context |> result200Ok (GraceReturnValue.Create response correlationId)
            with ex ->
                return! AuthorizationMiddleware.permissionUnavailable context Operation.BranchRead branch ex earlyReturn context
        }

    /// Both reads use the same Reference ordering and stored-root checks. For every selector the caller must observe the
    /// Branch, and a Reference on it is used only if the caller can observe it.
    let private readBoundary forConnect : HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<GetReferenceMaterializationBoundaryParameters>

                    let repositoryId = graceIds.RepositoryId
                    let branchId = graceIds.BranchId

                    let usesDefault =
                        parameters.DirectoryVersionId = DirectoryVersionId.Empty
                        && String.IsNullOrWhiteSpace parameters.ReferenceId
                        && String.IsNullOrWhiteSpace parameters.ReferenceType

                    let noOrderedBoundary () =
                        let error =
                            (GraceError.Create "The selected root has no ordered Reference event boundary in this branch." correlationId)
                                .enhance(getParametersAsDictionary parameters)
                                .enhance(nameof RepositoryId, repositoryId)
                                .enhance(nameof BranchId, branchId)
                                .enhance("Path", context.Request.Path.Value)

                        context |> result400BadRequest error

                    // Every selector reads the Branch once and authorizes the caller against its audience before selecting
                    // anything (decision 37A). A Branch whose projection can't be returned has no root to offer, the answer the
                    // default selector has always given; whether that is the right answer is a separate review question.
                    let! currentBranch =
                        task {
                            try
                                let actorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                                let! branchDto = actorProxy.Get correlationId
                                return Some branchDto
                            with :? InvalidOperationException ->
                                return None
                        }

                    if currentBranch.IsNone then
                        return! noOrderedBoundary ()
                    else
                        let branchDto = currentBranch.Value
                        let! isObservable = BranchAudience.canObserveBranch context branchDto

                        // A Branch the caller can't observe gets the answer ValidateIds gives a Branch that doesn't exist.
                        if not isObservable then
                            return! EntityNotFound.respond context
                        else
                            let! selected = readMaterializableSelection repositoryId branchId branchDto parameters correlationId

                            // A Promotion takes its PromotionSet's audience rather than the Branch's, so a Reference on this
                            // Branch that the caller can't observe is treated as absent. Deciding it reads no actor. A base on
                            // another Branch, which only a Rebase on this Branch can name, is used as before.
                            let! selected =
                                task {
                                    let kept = List<Reference.ReferenceDto>()

                                    for referenceDto in selected do
                                        if referenceDto.BranchId <> branchId then
                                            kept.Add referenceDto
                                        else
                                            let! observable = getObservableReferenceInBranchOrDefault context branchDto referenceDto

                                            if observable.ReferenceId <> ReferenceId.Empty then
                                                kept.Add observable

                                    return kept.ToArray()
                                }

                            // The default needs the Branch's latest Promotion and its newest Rebase, and takes the later; a cross-branch ID
                            // needs the newest Rebase too. The Branch's fields can't prove no Rebase is newer than its Promotion: a Rebase onto
                            // the Branch's own latest Promotion leaves BasedOn naming that Promotion. A Promotion or Rebase the caller
                            // can't observe is treated as absent.
                            let! latestPromotion =
                                if usesDefault then
                                    getObservableReferenceInBranchOrDefault context branchDto branchDto.LatestPromotion
                                else
                                    Task.FromResult Reference.ReferenceDto.Default

                            let needsRebase =
                                usesDefault
                                || (selected
                                    |> Array.exists (fun referenceDto ->
                                        referenceDto.ReferenceId <> ReferenceId.Empty
                                        && referenceDto.BranchId <> branchId)
                                    && not (String.IsNullOrWhiteSpace parameters.ReferenceId))

                            let! newestRebase =
                                if needsRebase then
                                    task {
                                        let! newestRebase = getLatestRebase repositoryId branchId

                                        match newestRebase with
                                        | Some rebaseReference ->
                                            let! observable = getObservableReferenceInBranchOrDefault context branchDto rebaseReference
                                            return if observable.ReferenceId = ReferenceId.Empty then None else Some observable
                                        | None -> return None
                                    }
                                else
                                    Task.FromResult None

                            match selectMaterialization repositoryId branchId parameters selected latestPromotion newestRebase with
                            | Some(referenceId, selectedBoundary) ->
                                let directoryVersionActor = DirectoryVersion.CreateActorProxy selectedBoundary.DirectoryId repositoryId correlationId

                                let! directoryVersionDto = directoryVersionActor.Get correlationId

                                match tryCreateCanonicalReferenceMaterializationBoundary selectedBoundary directoryVersionDto.DirectoryVersion with
                                | Some boundary when forConnect -> return! connectRead context referenceId boundary directoryVersionDto.DirectoryVersion
                                | Some boundary ->
                                    let returnValue =
                                        (GraceReturnValue.Create boundary correlationId)
                                            .enhance(getParametersAsDictionary parameters)
                                            .enhance(nameof RepositoryId, repositoryId)
                                            .enhance(nameof BranchId, branchId)
                                            .enhance("Path", context.Request.Path.Value)

                                    return! context |> result200Ok returnValue
                                | None ->
                                    let error =
                                        (GraceError.Create "The selected Reference does not resolve to a complete durable root DirectoryVersion." correlationId)
                                            .enhance(getParametersAsDictionary parameters)
                                            .enhance(nameof RepositoryId, repositoryId)
                                            .enhance(nameof BranchId, branchId)
                                            .enhance(nameof DirectoryVersionId, selectedBoundary.DirectoryId)
                                            .enhance("Path", context.Request.Path.Value)

                                    return! context |> result400BadRequest error
                            | None -> return! noOrderedBoundary ()
                with ex ->
                    return! answerQueryFailure context ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Returns the stored root and cursor for existing clients.
    let GetReferenceMaterializationBoundary: HttpHandler = readBoundary false

    /// Returns a selected Reference and the content available to this reader.
    let GetConnect: HttpHandler = readBoundary true

    /// Returns the Branch's latest Save, Commit and Checkpoint slots, which the Branch updates in the turn that creates them.
    let private latestEligibleSlots (branchDto: BranchDto) = [| branchDto.LatestSave; branchDto.LatestCommit; branchDto.LatestCheckpoint |]

    /// Resolves a missing Watch cursor from References without materializing anything.
    let ResolveReferenceEventBoundary: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<ResolveReferenceEventBoundaryParameters>

                    let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId
                    let! branchDto = actorProxy.Get correlationId

                    match! BranchAudience.canObserveBranch context branchDto with
                    // A Branch the caller can't observe gets the answer ValidateIds gives a Branch that doesn't exist.
                    | false -> return! EntityNotFound.respond context
                    | true ->
                        let! rootMatches =
                            if parameters.DirectoryVersionId = DirectoryVersionId.Empty then
                                Task.FromResult Array.empty
                            else
                                getReferencesByDirectoryVersionId graceIds.RepositoryId graceIds.BranchId parameters.DirectoryVersionId correlationId

                        let resolve matches slots latest =
                            tryResolveReferenceEventBoundary graceIds.RepositoryId graceIds.BranchId parameters matches slots latest

                        let! boundary =
                            task {
                                let exactBoundary =
                                    if branchDto.LatestReference.ReferenceId = ReferenceId.Empty then
                                        None
                                    else
                                        tryResolveReferenceEventBoundaryCore
                                            graceIds.RepositoryId
                                            graceIds.BranchId
                                            parameters
                                            rootMatches
                                            (latestEligibleSlots branchDto)
                                            None

                                match exactBoundary with
                                | Some boundary -> return Some boundary
                                | None ->
                                    // Save, Commit and Checkpoint take the Branch's audience. A latest Promotion can
                                    // require its own audience check and a fallback to the latest observable Reference.
                                    let! observable = getObservableReferenceInBranchOrDefault context branchDto branchDto.LatestReference

                                    if
                                        observable.ReferenceId <> ReferenceId.Empty
                                        || branchDto.LatestReference.ReferenceId = ReferenceId.Empty
                                    then
                                        return resolve Seq.empty Seq.empty observable
                                    else
                                        let! latestVisible = getLatestVisibleReference context branchDto

                                        let fallback = latestVisible |> Option.defaultValue Reference.ReferenceDto.Default

                                        return resolve Seq.empty Seq.empty fallback
                            }

                        match boundary with
                        | Some boundary ->
                            let returnValue =
                                (GraceReturnValue.Create boundary correlationId)
                                    .enhance(getParametersAsDictionary parameters)
                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                    .enhance(nameof BranchId, graceIds.BranchId)
                                    .enhance("Path", context.Request.Path.Value)

                            return! context |> result200Ok returnValue
                        | None ->
                            let error =
                                (GraceError.Create "The supplied local root cannot establish a Watch event boundary for this branch." correlationId)
                                    .enhance(getParametersAsDictionary parameters)
                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                    .enhance(nameof BranchId, graceIds.BranchId)
                                    .enhance("Path", context.Request.Path.Value)

                            return! context |> result400BadRequest error
                with ex ->
                    return! answerQueryFailure context ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Replays the branch's eligible References created after a branch-scoped opaque cursor: one Branch Get for its
    /// latest slots and one single-partition query from the cursor's second onward.
    let ReplayReferenceEvents: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<ReplayReferenceEventsParameters>

                    let cursorRepositoryId =
                        match Guid.TryParse parameters.CursorRepositoryId with
                        | true, value -> value
                        | _ -> RepositoryId.Empty

                    let cursorBranchId =
                        match Guid.TryParse parameters.CursorBranchId with
                        | true, value -> value
                        | _ -> BranchId.Empty

                    let invalidCursor () =
                        let error =
                            (GraceError.Create "The supplied Watch replay cursor does not identify a valid interval for this branch." correlationId)
                                .enhance(getParametersAsDictionary parameters)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance(nameof BranchId, graceIds.BranchId)
                                .enhance("Path", context.Request.Path.Value)

                        context |> result400BadRequest error

                    let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId
                    let! branchDto = actorProxy.Get correlationId

                    // The visibility check runs before the cursor is read, so a hidden Branch answers as a missing one whatever
                    // the cursor. Save, Commit and Checkpoint take the Branch's audience, so an observable Branch's replay
                    // needs no per-Reference check.
                    match! BranchAudience.canObserveBranch context branchDto with
                    | false -> return! EntityNotFound.respond context
                    | true ->
                        match tryParseReplayCursor graceIds.RepositoryId graceIds.BranchId cursorRepositoryId cursorBranchId parameters.EventCursor with
                        | Error _ -> return! invalidCursor ()
                        | Ok cursor ->
                            let! queried =
                                getReferencesCreatedAtOrAfter
                                    [| ReferenceType.Save; ReferenceType.Commit; ReferenceType.Checkpoint |]
                                    graceIds.RepositoryId
                                    graceIds.BranchId
                                    (referenceReplayQueryLowerBound cursor)
                                    correlationId

                            match
                                replayReferenceEventsAfterCursor
                                    graceIds.RepositoryId
                                    graceIds.BranchId
                                    cursorRepositoryId
                                    cursorBranchId
                                    parameters.EventCursor
                                    queried
                                    (latestEligibleSlots branchDto)
                            with
                            | Ok replay ->
                                let returnValue =
                                    (GraceReturnValue.Create replay correlationId)
                                        .enhance(getParametersAsDictionary parameters)
                                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                        .enhance(nameof BranchId, graceIds.BranchId)
                                        .enhance("Path", context.Request.Path.Value)

                                return! context |> result200Ok returnValue
                            | Error _ -> return! invalidCursor ()
                with ex ->
                    return! answerQueryFailure context ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Leaves out the Reference a Branch Reveal copied (#1521). It can be Private, and everyone who can see the Branch can
    /// read its events.
    let private withoutRevealSource (branchEvent: BranchEvent) =
        match branchEvent.Event with
        | BranchEventType.Revealed(operationId, revealAllReferences, Some _) ->
            { branchEvent with Event = BranchEventType.Revealed(operationId, revealAllReferences, None) }
        | _ -> branchEvent

    /// Gets the events handled by this branch.
    let GetEvents: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetBranchParameters) = [||]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchEvents = actorProxy.GetEvents(getCorrelationId context)
                            return branchEvents.Select(fun branchEvent -> serialize (withoutRevealSource branchEvent))
                        //return List<Events.Branch.BranchEvent>()
                        }

                    let! parameters = context |> parse<GetBranchParameters>
                    let! result = processObservableQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets details about the parent branch of the provided branch. The caller needs BranchRead on the parent too. The named
    /// Branch already gives its parent's BranchId, so a refusal says which permission is missing. It reads the same whether
    /// the parent is hidden or the grant is missing.
    let GetParentBranch: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    let! parameters = context |> parse<BranchParameters>
                    let correlationId = getCorrelationId context
                    let parameterDictionary = getParametersAsDictionary parameters

                    let! result =
                        task {
                            match! requireObservableBranch context parameters with
                            | Error error -> return! context |> result400BadRequest error
                            | Ok() ->
                                let branchActorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId
                                let! parentBranch = branchActorProxy.GetParentBranch correlationId

                                let! canReadParent =
                                    task {
                                        match parentBranch with
                                        | None -> return false
                                        | Some parentBranchDto ->
                                            match! BranchAudience.hasBranchRead context parentBranchDto with
                                            | false -> return false
                                            | true -> return! BranchAudience.canObserveBranch context parentBranchDto
                                    }

                                match parentBranch with
                                | Some _ when not canReadParent ->
                                    return!
                                        (setStatusCode StatusCodes.Status403Forbidden
                                         >=> text "You don't have permission to read this Branch's parent Branch.")
                                            earlyReturn
                                            context
                                | Some parentBranchDto ->
                                    return!
                                        context
                                        |> result200Ok (
                                            (GraceReturnValue.Create parentBranchDto correlationId)
                                                .enhance(parameterDictionary)
                                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                                .enhance(nameof BranchId, graceIds.BranchId)
                                                .enhance("Path", context.Request.Path.Value)
                                        )
                                | None ->
                                    return!
                                        context
                                        |> result400BadRequest (
                                            (GraceError.Create (BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist) correlationId)
                                                .enhance(parameterDictionary)
                                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                                .enhance(nameof BranchId, graceIds.BranchId)
                                                .enhance("Path", context.Request.Path.Value)
                                        )
                        }

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets details about the reference with the provided ReferenceId.
    let GetReference: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferenceParameters) =
                        [|
                            RequiredInputs.validateId parameters.ReferenceId BranchError.InvalidReferenceId
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let referenceGuid = Guid.Parse(context.Items["ReferenceId"] :?> string)

                            let referenceActorProxy = Reference.CreateActorProxy referenceGuid repositoryId (getCorrelationId context)

                            let! referenceDto = referenceActorProxy.Get(getCorrelationId context)
                            return! getObservableReferenceOrDefault context referenceDto
                        }

                    let! parameters = context |> parse<GetReferenceParameters>
                    context.Items["ReferenceId"] <- parameters.ReferenceId
                    let! result = processObservableQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets details about multiple references in one API call.
    let GetReferences: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferences context branchDto maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Reveals the Branch the request names (Issue #1521). Decision 1521G1 requires BranchAdmin on that Branch: a caller with
    /// only BranchWrite is refused before the Branch grain gets the command, so no event is saved and no notification is
    /// sent. That includes a repeat, which would send the saved event again. A Branch the caller can't observe answers as
    /// missing. The Repository must also be Public (Issue #638, decision 7). That is checked last, so only a BranchAdmin learns
    /// it, and it covers a repeat too: one refused because the Repository is now Private works once it's Public again. The
    /// subscriber doesn't check it, because a Reveal that Service Bus accepted finishes even if the Repository becomes
    /// Private.
    ///
    /// No route calls this yet. Before one does, the client must also explain a connection that drops without a response.
    /// Today the SDK returns only the transport error. The text must fit a Reveal that was saved, where a retry finishes the
    /// original one, and one that wasn't, where the retry is the first Reveal and uses the Branch as it is then.
    let internal revealBranch (operationId: string) (revealAllReferences: bool) : HttpHandler =
        let branchFromContext (context: HttpContext) =
            let graceIds = getGraceIds context
            Task.FromResult(Resource.Branch(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId, graceIds.BranchId))

        /// Refuses a Reveal in a Repository that isn't Public.
        let requirePublicRepository: HttpHandler =
            fun next context ->
                task {
                    let correlationId = getCorrelationId context

                    let! repositoryDto =
                        (Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy (getGraceIds context).RepositoryId correlationId).Get correlationId

                    if repositoryDto.RepositoryType = RepositoryType.Public then
                        return! next context
                    else
                        return!
                            context
                            |> result400BadRequest (GraceError.Create "Branch reveal requires a Public Repository." correlationId)
                }

        /// Sends the command once the checks have passed. When the Branch grain's answer never arrives, for example because
        /// its silo stopped or the call timed out, the Reveal may or may not be saved. The caller gets a 500 that says how
        /// to retry it. A cancellation because the caller aborted the request isn't a failure and passes through. If this
        /// server process stops instead, the caller gets no response, only a connection error.
        let sendReveal: HttpHandler =
            fun _ context ->
                task {
                    let graceIds = getGraceIds context
                    let correlationId = getCorrelationId context

                    /// Whether the caller aborted the request, rather than something else cancelling or losing the call.
                    let callerCancelled (ex: exn) =
                        ex :? OperationCanceledException
                        && context.RequestAborted.IsCancellationRequested

                    try
                        let actorProxy = Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId

                        match! actorProxy.Handle (BranchCommand.Reveal(operationId, revealAllReferences)) (createMetadata context) with
                        | Ok graceReturnValue -> return! context |> result200Ok graceReturnValue
                        | Error graceError -> return! context |> result400BadRequest graceError
                    with ex when not (callerCancelled ex) && not context.Response.HasStarted ->
                        log.LogError(
                            ex,
                            "{CurrentInstant}: CorrelationId: {CorrelationId}; The Reveal of branch {BranchId} got no answer from the Branch grain.",
                            getCurrentInstantExtended (),
                            correlationId,
                            graceIds.BranchId
                        )

                        return!
                            context
                            |> result500ServerError (
                                Grace.Actors.Branch.revealRetryError
                                    "Grace cannot tell whether the Reveal finished."
                                    revealAllReferences
                                    graceIds.RepositoryId
                                    graceIds.BranchId
                                    operationId
                                    correlationId
                            )
                }

        HiddenBranchCommandAsMissing
        >=> AuthorizationMiddleware.requiresPermission Operation.BranchAdmin branchFromContext
        >=> requirePublicRepository
        >=> sendReveal

    /// Reveals one private reference the caller can observe in a Public Repository, after revalidating graph completeness and
    /// hidden-link safety.
    let RevealReference: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let repositoryId = graceIds.RepositoryId
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<RevealReferenceParameters>
                    let parameterDictionary = getParametersAsDictionary parameters

                    let badRequest message =
                        (GraceError.Create message correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof BranchId, graceIds.BranchId)
                            .enhance("Path", context.Request.Path.Value)

                    if parameters.ReferenceId = ReferenceId.Empty then
                        return!
                            context
                            |> result400BadRequest (badRequest (ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId))
                    elif String.IsNullOrWhiteSpace parameters.OperationId then
                        return!
                            context
                            |> result400BadRequest (badRequest "Reference reveal operationId is required.")
                    else
                        let branchActorProxy = Branch.CreateActorProxy graceIds.BranchId repositoryId correlationId
                        let! branchDto = branchActorProxy.Get correlationId

                        // Reads check the Branch before the Reference, so a reveal on a Branch the public can't see
                        // would be recorded and disclose nothing. It's refused before the Reference is read.
                        if
                            branchDto.Visibility = ResourceVisibility.Private
                            && branchDto.Ownership = ResourceOwnership.ContributorOwned
                        then
                            return!
                                context
                                |> result400BadRequest (badRequest "Reference reveal requires a Branch the public can already see.")
                        else
                            let referenceActorProxy = Reference.CreateActorProxy parameters.ReferenceId repositoryId correlationId
                            let! referenceDto = referenceActorProxy.Get correlationId

                            let referenceIsOnBranch =
                                referenceDto.ReferenceId <> ReferenceId.Empty
                                && referenceDto.RepositoryId = repositoryId
                                && referenceDto.BranchId = graceIds.BranchId

                            // The caller must observe the named Reference itself, whatever its links (Issue #1251). Reads
                            // use the same Branch-reference rule, and a Reference the caller can't observe answers as
                            // missing. It runs only for a Reference on this Branch, after the existence checks.
                            let! referenceIsObservable =
                                if referenceIsOnBranch then
                                    BranchAudience.canObserveReferenceInBranch context branchDto referenceDto
                                else
                                    Task.FromResult false

                            if referenceDto.ReferenceId = ReferenceId.Empty then
                                return!
                                    context
                                    |> result400BadRequest (badRequest (ReferenceError.getErrorMessage ReferenceError.ReferenceIdDoesNotExist))
                            elif
                                referenceDto.RepositoryId <> repositoryId
                                || referenceDto.BranchId <> graceIds.BranchId
                            then
                                return!
                                    context
                                    |> result400BadRequest (badRequest (ReferenceError.getErrorMessage ReferenceError.ReferenceIdDoesNotExist))
                            elif not referenceIsObservable then
                                return!
                                    context
                                    |> result400BadRequest (badRequest (ReferenceError.getErrorMessage ReferenceError.ReferenceIdDoesNotExist))
                            else
                                let revealPrincipal = PrincipalMapper.tryGetUserId context.User |> Option.defaultValue String.Empty

                                let metadata = EventMetadata.New correlationId revealPrincipal
                                metadata.Properties[nameof RepositoryId] <- $"{repositoryId}"
                                metadata.Properties[nameof OwnerId] <- $"{graceIds.OwnerId}"
                                metadata.Properties[nameof OrganizationId] <- $"{graceIds.OrganizationId}"
                                metadata.Properties[nameof BranchId] <- $"{graceIds.BranchId}"
                                metadata.Properties[nameof ReferenceId] <- $"{parameters.ReferenceId}"
                                metadata.Properties["ReferenceRevealOperationId"] <- parameters.OperationId

                                referenceDto
                                |> tryGetTerminalPromotionSetForReveal
                                |> Option.iter (fun promotionSetId ->
                                    metadata.Properties[nameof PromotionSetId] <- $"{promotionSetId}"
                                    metadata.Properties["TerminalPromotionReferenceId"] <- $"{parameters.ReferenceId}")

                                /// Runs the durable actor transition after route-local reveal preconditions have passed or replay is detected.
                                /// A PromotionSet terminal's Reveal can publish it, so the Branch runs it in its own turn (Decision 34R2A).
                                /// The Branch refuses a stale terminal without storing anything. The same PromotionSet then recomputes
                                /// against the current Promotion (Decision 25A), outside the Branch turn that its recompute reads, and
                                /// the refusal carries the recompute's answer.
                                let executeReveal () =
                                    task {
                                        let promotionSetId = tryGetTerminalPromotionSetForReveal referenceDto

                                        let! revealed =
                                            match promotionSetId with
                                            | Some setId ->
                                                task {
                                                    match!
                                                        branchActorProxy.RevealPromotion(
                                                            parameters.ReferenceId,
                                                            parameters.OperationId,
                                                            parameters.Reason,
                                                            metadata
                                                        )
                                                    with
                                                    | Error error when error.Error = Grace.Actors.Branch.StaleTerminalReveal ->
                                                        let promotionSetActorProxy =
                                                            Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy setId repositoryId correlationId

                                                        // Only a Recompute naming the refused terminal reopens its applied set.
                                                        let recomputeMetadata = EventMetadata.New correlationId revealPrincipal

                                                        recomputeMetadata.Properties[Grace.Actors.PromotionSet.StaleRevealReferenceId] <-
                                                            $"{referenceDto.ReferenceId}"

                                                        // The refusal stands whatever the Recompute does, so a Recompute failure is reported with it.
                                                        let! answer =
                                                            task {
                                                                try
                                                                    match!
                                                                        promotionSetActorProxy.Recompute
                                                                            (Some "The revealed terminal is stale.")
                                                                            recomputeMetadata
                                                                    with
                                                                    | Ok returnValue -> return returnValue.ReturnValue
                                                                    | Error recomputeError -> return recomputeError.Error
                                                                with ex ->
                                                                    log.LogError(
                                                                        ex,
                                                                        "{CurrentInstant}: CorrelationId: {CorrelationId}; The stale Reveal's Recompute of PromotionSet {PromotionSetId} didn't finish.",
                                                                        getCurrentInstantExtended (),
                                                                        correlationId,
                                                                        setId
                                                                    )

                                                                    return
                                                                        "The Recompute didn't finish. Check the PromotionSet's status, then retry the Reveal or apply the PromotionSet."
                                                            }

                                                        return Error(error.enhance ("Recompute", answer))
                                                    | result -> return result
                                                }
                                            | None ->
                                                referenceActorProxy.Handle
                                                    (Grace.Types.Reference.ReferenceCommand.Reveal(parameters.OperationId, parameters.Reason))
                                                    metadata

                                        match revealed with
                                        | Ok revealReturnValue ->
                                            let graceReturnValue =
                                                (GraceReturnValue.Create revealReturnValue.ReturnValue correlationId)
                                                    .enhance(parameterDictionary)
                                                    .enhance(nameof OwnerId, graceIds.OwnerId)
                                                    .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                                    .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                                    .enhance(nameof BranchId, graceIds.BranchId)
                                                    .enhance(nameof ReferenceId, parameters.ReferenceId)
                                                    .enhance("Path", context.Request.Path.Value)

                                            return! context |> result200Ok graceReturnValue
                                        | Error error -> return! context |> result400BadRequest error
                                    }

                                /// Reveals only in a Public Repository (Issue #638, decision 7), including a repeat of a finished
                                /// Reveal. It runs after every other check, so those refusals keep their answers.
                                let revealInPublicRepository () =
                                    task {
                                        let repositoryActorProxy = Grace.Actors.Extensions.ActorProxy.Repository.CreateActorProxy repositoryId correlationId
                                        let! repositoryDto = repositoryActorProxy.Get correlationId

                                        if repositoryDto.RepositoryType = RepositoryType.Public then
                                            return! executeReveal ()
                                        else
                                            return!
                                                context
                                                |> result400BadRequest (badRequest "Reference reveal requires a Public Repository.")
                                    }

                                if
                                    referenceDto.Visibility = ResourceVisibility.Public
                                    && referenceDto.LastRevealOperationId = Some parameters.OperationId
                                then
                                    return! revealInPublicRepository ()
                                else
                                    match! validateRevealGraph repositoryId referenceDto correlationId with
                                    | Error error -> return! context |> result400BadRequest error
                                    | Ok() ->
                                        match! validateRevealLinks context branchDto repositoryId parameters.ReferenceId referenceDto correlationId with
                                        | Error error -> return! context |> result400BadRequest error
                                        | Ok() -> return! revealInPublicRepository ()
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Annotates a server-known file from an existing reference in a branch.
    let Annotate: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    let! parameters = context |> parse<AnnotateParameters>
                    parameters.OwnerId <- graceIds.OwnerIdString
                    parameters.OrganizationId <- graceIds.OrganizationIdString
                    parameters.RepositoryId <- graceIds.RepositoryIdString
                    parameters.BranchId <- graceIds.BranchIdString

                    match! buildAnnotationForRequest context parameters with
                    | Ok annotation ->
                        let graceReturnValue =
                            (GraceReturnValue.Create annotation correlationId)
                                .enhance(getParametersAsDictionary parameters)
                                .enhance(nameof OwnerId, graceIds.OwnerId)
                                .enhance(nameof OrganizationId, graceIds.OrganizationId)
                                .enhance(nameof RepositoryId, graceIds.RepositoryId)
                                .enhance(nameof BranchId, graceIds.BranchId)
                                .enhance("Path", context.Request.Path.Value)

                        let duration_ms = getDurationRightAligned_ms startTime

                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}; TargetReferenceId: {targetReferenceId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            duration_ms,
                            correlationId,
                            context.Request.Path,
                            graceIds.BranchIdString,
                            parameters.TargetReferenceId
                        )

                        return! context |> result200Ok graceReturnValue
                    | Error(InvalidAnnotationRequest graceError) ->
                        graceError
                            .enhance(getParametersAsDictionary parameters)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof BranchId, graceIds.BranchId)
                            .enhance("Path", context.Request.Path.Value)
                        |> ignore

                        return! context |> result400BadRequest graceError
                    | Error(AnnotationPermissionUnavailable(resource, ex)) ->
                        return! AuthorizationMiddleware.permissionUnavailable context Operation.BranchRead resource ex next context
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Gets a list of references, given a list of reference IDs.
    let GetLatestReferencesByReferenceTypes: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetLatestReferencesByReferenceTypeParameters) =
                        [|
                            Input.listIsNonEmpty parameters.ReferenceTypes BranchError.ReferenceTypeMustBeProvided
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IBranchActor) =
                        task {
                            let referenceTypes = context.Items["ReferenceTypes"] :?> ReferenceType array

                            log.LogDebug(
                                "In Repository.Server.GetLatestReferencesByReferenceTypes: ReferenceTypes: {referenceTypes}.",
                                serialize referenceTypes
                            )

                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            return! getLatestVisibleReferencesByTypes context branchDto referenceTypes
                        }

                    let! parameters = context |> parse<GetLatestReferencesByReferenceTypeParameters>

                    context.Items.Add("ReferenceTypes", parameters.ReferenceTypes)
                    let! result = processObservableQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; RepositoryId: {repositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.RepositoryIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Retrieves the diffs between references in a branch by ReferenceType.
    let GetDiffsForReferenceType: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetDiffsForReferenceTypeParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                            String.isNotEmpty parameters.ReferenceType BranchError.ReferenceTypeMustBeProvided
                            DiscriminatedUnion.isMemberOf<ReferenceType, BranchError> parameters.ReferenceType BranchError.InvalidReferenceType
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) (maxCount: int) (actorProxy: IBranchActor) =
                        task {
                            let diffDtos = ConcurrentBag<DiffDto>()
                            let! branchDto = actorProxy.Get correlationId

                            let referenceType =
                                (context.Items[nameof ReferenceType] :?> String)
                                |> discriminatedUnionFromString<ReferenceType>

                            let! references = getVisibleReferencesByType context branchDto referenceType.Value maxCount

                            let sortedRefs = references.OrderByDescending(fun referenceDto -> referenceDto.CreatedAt).ToList()

                            // Take pairs of references and get the diffs between them.
                            do!
                                Parallel.ForEachAsync(
                                    [ 0 .. sortedRefs.Count - 2 ],
                                    Constants.ParallelOptions,
                                    (fun i ct ->
                                        ValueTask(
                                            task {
                                                let diffActorProxy =
                                                    Diff.CreateActorProxy sortedRefs[i].DirectoryId sortedRefs[i + 1].DirectoryId correlationId

                                                match! diffActorProxy.GetDiff branchDto.RepositoryId correlationId with
                                                | Some(Ok diffDto) -> diffDtos.Add(diffDto)
                                                | Some(Error error) -> failwith error.Error
                                                | None -> failwith "Directory version unavailable in this Repository."
                                            }
                                        ))
                                )

                            return
                                (sortedRefs,
                                 diffDtos
                                     .OrderByDescending(fun diffDto ->
                                         Math.Max(diffDto.Directory1CreatedAt.ToUnixTimeMilliseconds(), diffDto.Directory2CreatedAt.ToUnixTimeMilliseconds()))
                                     .ToList())
                        }

                    let! parameters = context |> parse<GetDiffsForReferenceTypeParameters>

                    context.Items.Add(nameof ReferenceType, parameters.ReferenceType)
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the promotions in a branch.
    let GetPromotions: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferencesByType context branchDto ReferenceType.Promotion maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the commits in a branch.
    let GetCommits: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferencesByType context branchDto ReferenceType.Commit maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the checkpoints in a branch.
    let GetCheckpoints: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferencesByType context branchDto ReferenceType.Checkpoint maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the saves in a branch.
    let GetSaves: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]


                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferencesByType context branchDto ReferenceType.Save maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the tags in a branch.
    let GetTags: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    let! parameters = context |> parse<GetReferencesParameters>

                    /// Keep ordinary listing bounded. A named lookup must continue past hidden duplicates.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)

                            if isNull parameters.TagName then
                                return! getVisibleReferencesByType context branchDto ReferenceType.Tag maxCount
                            elif maxCount = 0 then
                                return Array.empty
                            else
                                let canObserve = BranchAudience.canObserveReferenceInBranch context branchDto
                                let! latest = getLatestNamedTag branchDto.RepositoryId branchDto.BranchId parameters.TagName canObserve

                                return latest |> Option.toArray
                        }

                    let! result = processObservableQuery context parameters validations parameters.MaxCount query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Gets the external references in a branch.
    let GetExternals: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: GetReferencesParameters) =
                        [|
                            Number.isPositiveOrZero parameters.MaxCount BranchError.ValueMustBePositive
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let! branchDto = actorProxy.Get(getCorrelationId context)
                            let! results = getVisibleReferencesByType context branchDto ReferenceType.External maxCount
                            return results
                        }

                    let! parameters = context |> parse<GetReferencesParameters>
                    let! result = processObservableQuery context parameters validations (parameters.MaxCount) query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        (getCorrelationId context),
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck
                            ex
                            (GraceError.CreateWithException ex String.Empty (getCorrelationId context))
            }

    /// Handles the Grace Server get recursive size request.
    let GetRecursiveSize: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let repositoryId = graceIds.RepositoryId

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: ListContentsParameters) =
                        [|
                            String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                            String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                            Guid.isValidAndNotEmptyGuid parameters.ReferenceId BranchError.InvalidReferenceId
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let listContentsParameters = context.Items["ListContentsParameters"] :?> ListContentsParameters

                            /// Keep the existing missing result when the requested tree is only partly readable.
                            let read directoryId =
                                task {
                                    let! allowed = canRead [ directoryId ]

                                    if allowed then
                                        let proxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId
                                        return! proxy.GetRecursiveSize correlationId
                                    else
                                        return Constants.InitialDirectorySize
                                }

                            if
                                String.IsNullOrEmpty(listContentsParameters.ReferenceId)
                                && String.IsNullOrEmpty(listContentsParameters.Sha256Hash)
                                && String.IsNullOrEmpty(listContentsParameters.Blake3Hash)
                            then
                                // If we don't have a referenceId or sha256Hash, we'll get the contents of the most recent reference in the branch.
                                let! branchDto = actorProxy.Get correlationId
                                let! latestReference = getLatestVisibleReference context branchDto

                                match latestReference with
                                | Some latestReference -> return! read latestReference.DirectoryId
                                | None -> return Constants.InitialDirectorySize
                            elif not <| String.IsNullOrEmpty(listContentsParameters.ReferenceId) then
                                // We have a ReferenceId, so we'll get the DirectoryVersion from that reference.
                                let referenceGuid = Guid.Parse(listContentsParameters.ReferenceId)
                                let referenceActorProxy = Reference.CreateActorProxy referenceGuid repositoryId correlationId

                                let! referenceDto = referenceActorProxy.Get correlationId
                                let! referenceDto = getObservableReferenceOrDefault context referenceDto

                                if referenceDto.ReferenceId = ReferenceId.Empty then
                                    return Constants.InitialDirectorySize
                                else
                                    return! read referenceDto.DirectoryId
                            else
                                match!
                                    tryResolveObservableDirectoryVersionByHash
                                        context
                                        actorProxy
                                        (CompleteTree.resolution canRead)
                                        listContentsParameters.Sha256Hash
                                        listContentsParameters.Blake3Hash
                                        false
                                with
                                | Some(directoryVersion, _) ->
                                    let directoryActorProxy = DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId repositoryId correlationId

                                    let! recursiveSize = directoryActorProxy.GetRecursiveSize correlationId
                                    return recursiveSize
                                | None -> return Constants.InitialDirectorySize
                        }

                    let! parameters = context |> parse<ListContentsParameters>
                    context.Items["ListContentsParameters"] <- parameters
                    let! result = processObservableQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Handles the Grace Server list contents request.
    let ListContents: HttpHandler =
        CompleteTree.guard
        <| fun canRead (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let repositoryId = Guid.Parse(graceIds.RepositoryIdString)

                try
                    /// Implements validations for the server request pipeline.
                    let validations (parameters: ListContentsParameters) =
                        [|
                            String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
                            String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
                            Guid.isValidAndNotEmptyGuid parameters.ReferenceId BranchError.InvalidReferenceId
                        |]

                    /// Implements query for the server request pipeline.
                    let query (context: HttpContext) maxCount (actorProxy: IBranchActor) =
                        task {
                            let listContentsParameters = context.Items["ListContentsParameters"] :?> ListContentsParameters

                            /// Keep the existing missing result when the requested tree is only partly readable.
                            let read directoryId =
                                task {
                                    let! allowed = canRead [ directoryId ]

                                    if allowed then
                                        let proxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId
                                        let! contents = proxy.GetRecursiveDirectoryVersions listContentsParameters.ForceRecompute correlationId
                                        return contents.Value
                                    else
                                        return Array.Empty<DirectoryVersion.DirectoryVersionDto>()
                                }

                            if
                                String.IsNullOrEmpty(listContentsParameters.ReferenceId)
                                && String.IsNullOrEmpty(listContentsParameters.Sha256Hash)
                                && String.IsNullOrEmpty(listContentsParameters.Blake3Hash)
                            then
                                // If we don't have a referenceId or sha256Hash, we'll get the contents of the most recent reference in the branch.
                                let! branchDto = actorProxy.Get correlationId
                                let! latestReference = getLatestVisibleReference context branchDto

                                match latestReference with
                                | Some latestReference -> return! read latestReference.DirectoryId
                                | None -> return Array.Empty<DirectoryVersion.DirectoryVersionDto>()
                            elif not <| String.IsNullOrEmpty(listContentsParameters.ReferenceId) then
                                // We have a ReferenceId, so we'll get the DirectoryVersion from that reference.
                                let referenceGuid = Guid.Parse(listContentsParameters.ReferenceId)

                                let referenceActorProxy = Reference.CreateActorProxy referenceGuid repositoryId correlationId

                                let! referenceDto = referenceActorProxy.Get correlationId
                                let! referenceDto = getObservableReferenceOrDefault context referenceDto

                                if referenceDto.ReferenceId = ReferenceId.Empty then
                                    return Array.Empty<DirectoryVersion.DirectoryVersionDto>()
                                else
                                    return! read referenceDto.DirectoryId
                            else
                                match!
                                    tryResolveObservableDirectoryVersionByHash
                                        context
                                        actorProxy
                                        (CompleteTree.resolution canRead)
                                        listContentsParameters.Sha256Hash
                                        listContentsParameters.Blake3Hash
                                        true
                                with
                                | Some(directoryVersion, _) ->
                                    let directoryActorProxy = DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId repositoryId correlationId

                                    let! contents = directoryActorProxy.GetRecursiveDirectoryVersions listContentsParameters.ForceRecompute correlationId

                                    return contents.Value
                                | None -> return Array.Empty<DirectoryVersion.DirectoryVersionDto>()
                        }

                    let! parameters = context |> parse<ListContentsParameters>
                    context.Items["ListContentsParameters"] <- parameters
                    let! result = processObservableQuery context parameters validations 1 query

                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Finished {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return result
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex (GraceError.CreateWithException ex String.Empty correlationId)
            }

    /// Builds the validation checks for a version query based on the requested target type.
    let private getVersionValidations (parameters: GetBranchVersionParameters) =
        [|
            String.isEmptyOrValidSha256HashPrefix parameters.Sha256Hash BranchError.InvalidSha256Hash
            String.isEmptyOrValidBlake3HashPrefix parameters.Blake3Hash BranchError.InvalidBlake3Hash
            Guid.isValidAndNotEmptyGuid parameters.ReferenceId BranchError.InvalidReferenceId
        |]

    /// Returns the selected root and the visible Reference that supplied it.
    let private tryResolveRootDirectoryVersion
        (context: HttpContext)
        (parameters: GetBranchVersionParameters)
        (actorProxy: IBranchActor)
        (repositoryId: Guid)
        (correlationId: CorrelationId)
        =
        /// Keep the ReferenceId only when its root can be read.
        let readRoot referenceId =
            task {
                let! root = getRootDirectoryVersionByReferenceId repositoryId referenceId correlationId

                return root |> Option.map (fun directoryVersion -> directoryVersion, referenceId)
            }

        task {
            if
                not (String.IsNullOrEmpty(parameters.Sha256Hash))
                || not (String.IsNullOrEmpty(parameters.Blake3Hash))
            then
                return! tryResolveObservableDirectoryVersionByHash context actorProxy Task.FromResult parameters.Sha256Hash parameters.Blake3Hash true
            elif not <| String.IsNullOrEmpty(parameters.ReferenceId) then
                let referenceActorProxy = Reference.CreateActorProxy (Guid.Parse(parameters.ReferenceId)) repositoryId correlationId
                let! referenceDto = referenceActorProxy.Get correlationId
                let! referenceDto = getObservableReferenceOrDefault context referenceDto

                if referenceDto.ReferenceId = ReferenceId.Empty then
                    return None
                else
                    return! readRoot referenceDto.ReferenceId
            else
                let! branchDto = actorProxy.Get(getCorrelationId context)
                let! latestReference = getLatestVisibleReference context branchDto

                match latestReference with
                | Some referenceDto -> return! readRoot referenceDto.ReferenceId
                | None -> return None
        }

    /// Converts version query parameters into the actor query and directory-version lookup inputs.
    let private getVersionQuery (context: HttpContext) _maxCount (actorProxy: IBranchActor) =
        task {
            let parameters = context.Items["GetVersionParameters"] :?> GetBranchVersionParameters
            let repositoryId = Guid.Parse(parameters.RepositoryId)
            let correlationId = getCorrelationId context

            let! rootDirectoryVersion = tryResolveRootDirectoryVersion context parameters actorProxy repositoryId correlationId

            match rootDirectoryVersion with
            | Some(rootDirectoryVersion, referenceId) ->
                let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy rootDirectoryVersion.DirectoryVersionId repositoryId correlationId

                let! directoryVersionDtos = directoryVersionActorProxy.GetRecursiveDirectoryVersions false correlationId

                let rootDirectoryId = rootDirectoryVersion.DirectoryVersionId
                let directoryIds = List<DirectoryVersionId>()
                directoryIds.Add(rootDirectoryId)

                directoryIds.AddRange(
                    directoryVersionDtos.Value
                        .Select(fun dv -> dv.DirectoryVersion.DirectoryVersionId)
                        .Where(fun directoryVersionId -> directoryVersionId <> rootDirectoryId)
                )

                context.Items[versionReferenceIdItemKey] <- string referenceId
                return directoryIds
            | None -> return List<DirectoryVersionId>()
        }

    /// Implements update parameters from branch for the server request pipeline.
    let private updateParametersFromBranch (parameters: GetBranchVersionParameters) (repositoryIdResolved: Guid) =
        task {
            logToConsole $"In Branch.GetVersion: parameters.BranchId: {parameters.BranchId}; parameters.BranchName: {parameters.BranchName}"

            let! resolvedBranchId =
                resolveBranchId
                    parameters.OwnerId
                    parameters.OrganizationId
                    repositoryIdResolved
                    parameters.BranchId
                    parameters.BranchName
                    parameters.CorrelationId

            match resolvedBranchId with
            | Some branchId -> parameters.BranchId <- $"{branchId}"
            | None -> () // This should never happen because it would get caught in validations.
        }

    /// Updates getVersion branch routing from ReferenceId only when that reference is observable to the caller.
    let private updateParametersFromObservableReference
        (context: HttpContext)
        (parameters: GetBranchVersionParameters)
        (repositoryIdResolved: Guid)
        (correlationId: CorrelationId)
        =
        task {
            let mutable referenceGuid = Guid.Empty

            if
                Guid.TryParse(parameters.ReferenceId, &referenceGuid)
                && referenceGuid <> Guid.Empty
            then
                let referenceActorProxy = Reference.CreateActorProxy referenceGuid repositoryIdResolved correlationId
                let! referenceDto = referenceActorProxy.Get correlationId
                let! referenceDto = getObservableReferenceOrDefault context referenceDto

                if referenceDto.ReferenceId <> ReferenceId.Empty then
                    parameters.BranchId <- $"{referenceDto.BranchId}"
        }

    /// Implements update parameters for repository id option for the server request pipeline.
    let private updateParametersForRepositoryIdOption
        (context: HttpContext)
        (correlationId: CorrelationId)
        (parameters: GetBranchVersionParameters)
        (repositoryIdOption: Guid option)
        =
        match repositoryIdOption with
        | None -> Task.FromResult(())
        | Some repositoryIdResolved ->
            let repositoryIdString = $"{repositoryIdResolved}"
            parameters.RepositoryId <- repositoryIdString

            if
                not <| String.IsNullOrEmpty(parameters.BranchId)
                || not <| String.IsNullOrEmpty(parameters.BranchName)
            then
                updateParametersFromBranch parameters repositoryIdResolved
            elif not <| String.IsNullOrEmpty(parameters.ReferenceId) then
                updateParametersFromObservableReference context parameters repositoryIdResolved correlationId
            else
                Task.FromResult(())

    /// Executes version lookup by validating inputs, querying the branch actor, and returning the materialized DTO.
    let private getVersionImpl (next: HttpFunc) (context: HttpContext) =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context

            let! parameters = context |> parse<GetBranchVersionParameters>
            context.Items[callerSuppliedBranchIdItemKey] <- parameters.BranchId

            let! repositoryIdOption =
                resolveRepositoryId graceIds.OwnerId graceIds.OrganizationId parameters.RepositoryId parameters.RepositoryName parameters.CorrelationId

            do! updateParametersForRepositoryIdOption context correlationId parameters repositoryIdOption

            // Now that we've populated BranchId for sure...
            context.Items.Add("GetVersionParameters", parameters)
            return! processObservableQuery context parameters getVersionValidations 1 getVersionQuery
        }

    /// Handles the Grace Server get version request.
    let GetVersion: HttpHandler =
        fun (next: HttpFunc) (context: HttpContext) ->
            task {
                let startTime = getCurrentInstant ()
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                try
                    return! getVersionImpl next context
                with ex ->
                    let duration_ms = getDurationRightAligned_ms startTime

                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; Duration: {duration_ms}ms; CorrelationId: {correlationId}; Error in {path}; BranchId: {branchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        duration_ms,
                        correlationId,
                        context.Request.Path,
                        graceIds.BranchIdString
                    )

                    return!
                        context
                        |> AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex (GraceError.CreateWithException ex String.Empty correlationId)
            }
