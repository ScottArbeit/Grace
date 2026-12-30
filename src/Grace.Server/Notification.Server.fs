namespace Grace.Server

open Azure.Core
open Azure.Identity
open Azure.Messaging.ServiceBus
open FSharp.Control
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Services
open Grace.Server.ApplicationContext
open Grace.Server.DerivedComputation
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Authorization
open Grace.Shared.AzureEnvironment
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Automation
open Grace.Types.Events
open Grace.Types.Queue
open Grace.Types.Reference
open Grace.Types.Review
open Grace.Types.Library
open Grace.Types.Common
open Grace.Types.Authorization
open Grace.Types.Validation
open Grace.Types.Visibility
open Grace.Types.WorkItem
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.SignalR
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open System
open System.Collections.Generic
open System.Diagnostics
open System.Linq
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// Contains Grace Server notification behavior and supporting helpers.
module Notification =

    let private nullNotificationLogger = NullLoggerFactory.Instance.CreateLogger("Notification.Server")

    /// Resolves notification logging lazily so unit-shaped helpers do not require full server configuration at import time.
    let private notificationLogger () =
        try
            if isNull loggerFactory then
                nullNotificationLogger
            else
                loggerFactory.CreateLogger("Notification.Server")
        with
        | _ -> nullNotificationLogger

    let log =
        { new ILogger with
            /// Delegates logging scope creation to the configured application logger when one is available.
            member _.BeginScope<'TState>(state: 'TState) = (notificationLogger ()).BeginScope(state)
            /// Reports whether notification diagnostics are enabled for the configured application logger.
            member _.IsEnabled(logLevel) = (notificationLogger ()).IsEnabled(logLevel)

            /// Writes notification diagnostics through the configured application logger when possible.
            member _.Log(logLevel, eventId, state, ex, formatter) =
                (notificationLogger ())
                    .Log(logLevel, eventId, state, ex, formatter)
        }

    let private defaultAzureCredential = lazy (DefaultAzureCredential())

    /// A confirmed absent source used to leave Commit processing running. Keep that behavior without publishing a partial ZIP.
    let internal warmCommitZip (directoryId: DirectoryVersionId) (request: Task<Uri>) =
        task {
            try
                let! _ = request
                ()
            with
            | :? System.IO.FileNotFoundException as ex when Grace.Actors.NormalFileMaterialization.isMissingZipSource ex ->
                log.LogWarning("Skipped Commit ZIP for {DirectoryVersionId} because source content is missing.", directoryId)
        }

    /// Builds the SignalR group key for same-branch Reference notifications without colliding with raw GUID groups.
    let internal currentBranchGroupKey (repositoryId: RepositoryId) (branchId: BranchId) = $"current-branch:{repositoryId:N}:{branchId:N}"

    /// Builds the SignalR group key reserved for authorized library wake subscribers.
    let internal libraryGroupKey (repositoryId: RepositoryId) = $"library:{repositoryId:N}"

    // Every notification group name starts with the kind of resource it is for, so a repository and a branch that
    // share an ID never share a group.

    /// Builds the SignalR group key for repository-wide notifications.
    let internal repositoryGroupKey (repositoryId: RepositoryId) = $"repository:{repositoryId:N}"

    /// Builds the SignalR group key for notifications about the children of a parent branch.
    let internal parentBranchGroupKey (parentBranchId: BranchId) = $"parent-branch:{parentBranchId:N}"

    [<Literal>]
    let private CurrentBranchGroupItemKey = "Grace.Notification.CurrentBranchGroup"

    /// Replaces the current-branch SignalR group for a connection so branch changes cannot retain stale memberships.
    let internal replaceCurrentBranchGroupMembership
        (groups: IGroupManager)
        connectionId
        (items: IDictionary<obj, obj>)
        repositoryId
        branchId
        cancellationToken
        =
        task {
            let nextGroupKey = currentBranchGroupKey repositoryId branchId

            let previousGroupKey =
                match items.TryGetValue CurrentBranchGroupItemKey with
                | true, (:? string as groupKey) when not (String.IsNullOrWhiteSpace(groupKey)) -> Some groupKey
                | _ -> None

            match previousGroupKey with
            | Some groupKey when groupKey <> nextGroupKey -> do! groups.RemoveFromGroupAsync(connectionId, groupKey, cancellationToken)
            | _ -> ()

            do! groups.AddToGroupAsync(connectionId, nextGroupKey, cancellationToken)
            items[CurrentBranchGroupItemKey] <- nextGroupKey
        }

    // Current-branch recipients on this node: each connection's current registration and the identity the server
    // authenticated for it. Entries live only as long as the connection's registration on this node, and hold no
    // permission decision; every delivery decides again. Each registration gets a new generation, so a delivery can tell
    // that the registration it decided is still the connection's current one.
    type private CurrentBranchRecipient = { Principal: Security.Claims.ClaimsPrincipal; Generation: int64 }

    let private currentBranchRecipientsLock = obj ()
    let mutable private nextCurrentBranchGeneration = 0L
    let private currentBranchKeyByConnection = Dictionary<string, string>(StringComparer.Ordinal)

    let private currentBranchRecipientsByKey = Dictionary<string, Dictionary<string, CurrentBranchRecipient>>(StringComparer.Ordinal)

    /// Removes a connection's recipient entry while holding the recipients lock.
    let private unregisterCurrentBranchRecipientLocked connectionId =
        match currentBranchKeyByConnection.TryGetValue connectionId with
        | true, groupKey ->
            currentBranchKeyByConnection.Remove connectionId
            |> ignore

            match currentBranchRecipientsByKey.TryGetValue groupKey with
            | true, recipients ->
                recipients.Remove connectionId |> ignore

                if recipients.Count = 0 then
                    currentBranchRecipientsByKey.Remove groupKey
                    |> ignore
            | _ -> ()
        | _ -> ()

    /// Records an authorized current-branch registration, replacing the connection's previous one.
    let internal registerCurrentBranchRecipient connectionId (principal: Security.Claims.ClaimsPrincipal) repositoryId branchId =
        lock currentBranchRecipientsLock (fun () ->
            unregisterCurrentBranchRecipientLocked connectionId

            if
                not (String.IsNullOrWhiteSpace connectionId)
                && not (isNull principal)
            then
                let groupKey = currentBranchGroupKey repositoryId branchId

                let recipients =
                    match currentBranchRecipientsByKey.TryGetValue groupKey with
                    | true, recipients -> recipients
                    | _ ->
                        let recipients = Dictionary<string, CurrentBranchRecipient>(StringComparer.Ordinal)
                        currentBranchRecipientsByKey[groupKey] <- recipients
                        recipients

                nextCurrentBranchGeneration <- nextCurrentBranchGeneration + 1L
                recipients[connectionId] <- { Principal = principal; Generation = nextCurrentBranchGeneration }
                currentBranchKeyByConnection[connectionId] <- groupKey)

    /// Removes a disconnected connection from current-branch delivery.
    let internal unregisterCurrentBranchRecipient connectionId =
        lock currentBranchRecipientsLock (fun () -> unregisterCurrentBranchRecipientLocked connectionId)

    /// Returns a snapshot of the registrations on this node for one Branch: connection, identity and generation.
    let internal currentBranchRecipients repositoryId branchId =
        lock currentBranchRecipientsLock (fun () ->
            match currentBranchRecipientsByKey.TryGetValue(currentBranchGroupKey repositoryId branchId) with
            | true, recipients ->
                recipients
                |> Seq.map (fun entry -> entry.Key, entry.Value.Principal, entry.Value.Generation)
                |> Seq.toArray
            | _ -> Array.empty)

    /// Keeps only the connections whose decided registration for this Branch is still their current one: a connection
    /// that switched Branches, registered again or disconnected since the snapshot is dropped. Reads memory only.
    let internal currentBranchRecipientsStillRegistered repositoryId branchId (decided: (string * int64) array) =
        lock currentBranchRecipientsLock (fun () ->
            match currentBranchRecipientsByKey.TryGetValue(currentBranchGroupKey repositoryId branchId) with
            | true, recipients ->
                decided
                |> Array.choose (fun (connectionId, generation) ->
                    match recipients.TryGetValue connectionId with
                    | true, current when current.Generation = generation -> Some connectionId
                    | _ -> None)
            | _ -> Array.empty)

    /// Clears per-connection current-branch bookkeeping while leaving SignalR to clean up group membership on disconnect.
    let internal clearCurrentBranchGroupMembershipState (items: IDictionary<obj, obj>) =
        match isNull items with
        | true -> false
        | false -> items.Remove CurrentBranchGroupItemKey

    /// The answer to a SignalR subscription permission check. `PermissionUnavailable` means the check could not run;
    /// the hub refuses with a retryable message instead of a permission error.
    type internal SubscriptionPermission =
        | Permitted
        | Refused
        | PermissionUnavailable of exn

    /// Converts one evaluator answer into a subscription answer.
    let private subscriptionPermission evaluation =
        match evaluation with
        | Decided (Allowed _) -> Permitted
        | Decided (Denied _) -> Refused
        | CouldNotEvaluate ex -> PermissionUnavailable ex

    /// The message a client sees when a subscription's permission could not be checked; it says to retry.
    let internal subscriptionPermissionUnavailableMessage = $"SignalR registration failed: {PermissionEvaluation.UnavailableMessage}"

    /// Checks whether the caller can subscribe to same-branch notifications for the stored branch identity.
    let internal canRegisterCurrentBranchSubscription
        (evaluator: IGracePermissionEvaluator)
        principal
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        (branchDto: Branch.BranchDto)
        =
        task {
            if obj.ReferenceEquals(evaluator, null)
               || branchDto.RepositoryId <> repositoryId
               || branchDto.BranchId <> branchId then
                return Refused
            else
                let principals = PrincipalMapper.getPrincipals principal
                let claims = PrincipalMapper.getEffectiveClaims principal
                let resource = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)

                let! evaluation = evaluator.CheckAsync(principals, claims, Operation.BranchRead, resource)
                return subscriptionPermission evaluation
        }

    /// Runs one Branch-audience decision for `principal` as if it were one request, so nothing it reads is cached for a
    /// later decision. A decision that cannot run is `PermissionUnavailable`, never a refusal.
    let private decideAsOneRequest (services: IServiceProvider) principal (correlationId: CorrelationId) decide =
        task {
            let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
            context.RequestServices <- services
            context.User <- principal
            context.Items[ Constants.CorrelationId ] <- correlationId

            try
                let! observable = decide context
                return if observable then Permitted else Refused
            with
            | ex -> return PermissionUnavailable ex
        }

    /// Checks that the caller is in the Branch's audience, by the same Branch-audience rule the Branch routes use, before a
    /// current-branch subscription. Commit, Checkpoint and Save References take their Branch's visibility, ownership and
    /// creator, so the Branch audience is also the audience of every Reference this subscription delivers. Each
    /// registration is decided like one request, so nothing is cached across registrations on a long-lived connection.
    let internal canObserveCurrentBranchForSubscription (services: IServiceProvider) principal (correlationId: CorrelationId) (branchDto: Branch.BranchDto) =
        decideAsOneRequest services principal correlationId (fun context -> BranchAudience.canObserveBranch context branchDto)

    /// Apply the same BranchRead and audience checks at registration and when notifying Watch of a parent change.
    let private checkCurrentBranchSubscription services evaluator principal correlationId repositoryId branchId branchDto =
        task {
            match! canRegisterCurrentBranchSubscription evaluator principal repositoryId branchId branchDto with
            | Permitted -> return! canObserveCurrentBranchForSubscription services principal correlationId branchDto
            | answer -> return answer
        }

    /// Decides, from one delivery's assignments, whether one registered connection may receive a same-branch Reference:
    /// the connection's own identity must hold BranchRead and observe the Reference through its Branch, by the Branch
    /// routes' rule. Reads nothing; a decision that cannot run is `PermissionUnavailable`.
    let internal canReceiveCurrentBranchReference
        (assignments: ScopeAssignments)
        (principal: Security.Claims.ClaimsPrincipal)
        (branchDto: Branch.BranchDto)
        (referenceDto: ReferenceDto)
        =
        try
            let principals = PrincipalMapper.getPrincipals principal
            let claims = PrincipalMapper.getEffectiveClaims principal
            let branch = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)

            match ScopeAssignments.check principals claims Operation.BranchRead branch assignments with
            | Denied _ -> Refused
            | Allowed _ ->
                if BranchAudience.canObserveReferenceInBranchFrom assignments principal branchDto referenceDto then
                    Permitted
                else
                    Refused
        with
        | ex -> PermissionUnavailable ex

    /// Decides every candidate connection of one same-branch delivery. The Branch's five scopes are read once, only
    /// when there is a candidate, and each connection is then decided from its own identity against those reads. A
    /// read that fails leaves every candidate `PermissionUnavailable`, so nothing is sent on a guess. A Reference that
    /// names another Branch than `branchDto` refuses every candidate without a read.
    let private decideCurrentBranchCandidates
        (services: IServiceProvider)
        (correlationId: CorrelationId)
        (branchDto: Branch.BranchDto)
        (referenceDto: ReferenceDto)
        (candidates: (string * Security.Claims.ClaimsPrincipal * int64) array)
        =
        task {
            let decideEach decide =
                candidates
                |> Array.map (fun (connectionId, principal, generation) -> connectionId, generation, decide principal)

            let evaluator = services.GetService<IGracePermissionEvaluator>()

            if candidates.Length = 0 then
                return Array.empty
            elif obj.ReferenceEquals(evaluator, null)
                 || branchDto.RepositoryId
                    <> referenceDto.RepositoryId
                 || branchDto.BranchId <> referenceDto.BranchId then
                return decideEach (fun _ -> Refused)
            else
                let branch = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)

                try
                    let! assignments = evaluator.ReadScopeAssignmentsAsync(branch, correlationId)
                    return decideEach (fun principal -> canReceiveCurrentBranchReference assignments principal branchDto referenceDto)
                with
                | ex -> return decideEach (fun _ -> PermissionUnavailable ex)
        }

    /// Checks whether the caller can subscribe to library wakes for the stored repository identity.
    let internal canRegisterLibraryContentSubscription
        (evaluator: IGracePermissionEvaluator)
        principal
        (repositoryId: RepositoryId)
        (repositoryDto: Repository.RepositoryDto)
        =
        task {
            if
                obj.ReferenceEquals(evaluator, null)
                || repositoryDto.RepositoryId <> repositoryId
            then
                return Refused
            else
                let principals = PrincipalMapper.getPrincipals principal
                let claims = PrincipalMapper.getEffectiveClaims principal
                let resource = Resource.Repository(repositoryDto.OwnerId, repositoryDto.OrganizationId, repositoryDto.RepositoryId)

                let! evaluation = evaluator.CheckAsync(principals, claims, Operation.LibraryRead, resource)
                return subscriptionPermission evaluation
        }

    /// Checks whether the caller can subscribe to repository-wide notifications for the stored repository identity.
    let internal canRegisterRepositorySubscription
        (evaluator: IGracePermissionEvaluator)
        principal
        (repositoryId: RepositoryId)
        (repositoryDto: Repository.RepositoryDto)
        =
        task {
            if
                obj.ReferenceEquals(evaluator, null)
                || repositoryDto.RepositoryId <> repositoryId
            then
                return Refused
            else
                let principals = PrincipalMapper.getPrincipals principal
                let claims = PrincipalMapper.getEffectiveClaims principal
                let resource = Resource.Repository(repositoryDto.OwnerId, repositoryDto.OrganizationId, repositoryDto.RepositoryId)

                let! evaluation = evaluator.CheckAsync(principals, claims, Operation.RepositoryRead, resource)
                return subscriptionPermission evaluation
        }

    /// Checks whether the caller can subscribe to a parent branch's notifications. `repositoryId` is the repository of
    /// the connection's authorized current branch; the stored parent branch must belong to it, and read permission is
    /// checked on the repository named by the stored parent branch.
    let internal canRegisterParentBranchSubscription
        (evaluator: IGracePermissionEvaluator)
        principal
        (repositoryId: RepositoryId)
        (parentBranchId: BranchId)
        (parentBranchDto: Branch.BranchDto)
        =
        task {
            if obj.ReferenceEquals(evaluator, null)
               || parentBranchDto.RepositoryId <> repositoryId
               || parentBranchDto.BranchId <> parentBranchId then
                return Refused
            else
                let principals = PrincipalMapper.getPrincipals principal
                let claims = PrincipalMapper.getEffectiveClaims principal
                let resource = Resource.Repository(parentBranchDto.OwnerId, parentBranchDto.OrganizationId, parentBranchDto.RepositoryId)

                let! evaluation = evaluator.CheckAsync(principals, claims, Operation.RepositoryRead, resource)
                return subscriptionPermission evaluation
        }

    /// The message a client sees when it may not join a repository's notification group.
    let internal repositorySubscriptionRefusedMessage = "Repository SignalR registration requires repository read permission."

    /// The message a client sees when it may not join a parent branch's notification group.
    let internal parentBranchSubscriptionRefusedMessage = "Parent-branch SignalR registration requires repository read permission."

    /// Reads the repository and branch of the connection's authorized current-branch registration, if it has one.
    let internal tryGetCurrentBranchRegistration (items: IDictionary<obj, obj>) =
        let tryParseId (text: string) =
            match Guid.TryParseExact(text, "N") with
            | true, id -> Some id
            | false, _ -> None

        match items with
        | null -> None
        | items ->
            match items.TryGetValue CurrentBranchGroupItemKey with
            | true, (:? string as groupKey) ->
                match groupKey.Split(':') with
                | [| "current-branch"; repositoryText; branchText |] ->
                    match tryParseId repositoryText, tryParseId branchText with
                    | Some repositoryId, Some branchId -> Some(repositoryId, branchId)
                    | _ -> None
                | _ -> None
            | _ -> None

    /// Joins a notification group when the subscription is permitted; otherwise raises the hub refusal. A check that
    /// could not run raises the same refusal, so a caller cannot tell a stored resource it may not see from a missing one
    /// by when the evaluator is down; the server log keeps the cause.
    let private joinPermittedGroup (groups: IGroupManager) connectionId groupName refusedMessage subscription permission =
        task {
            match permission with
            | Permitted -> do! groups.AddToGroupAsync(connectionId, groupName)
            | Refused ->
                log.LogWarning(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} denied SignalR registration for {Subscription}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    connectionId,
                    subscription
                )

                raise (HubException(refusedMessage))
            | PermissionUnavailable ex ->
                log.LogWarning(
                    ex,
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} could not check SignalR registration for {Subscription}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    connectionId,
                    subscription
                )

                raise (HubException(refusedMessage))
        }

    /// Adds a connection to a repository's notification group after checking repository read on the stored repository.
    let internal registerRepositorySubscription
        evaluator
        principal
        (groups: IGroupManager)
        connectionId
        (repositoryId: RepositoryId)
        (repositoryDto: Repository.RepositoryDto)
        =
        task {
            let! permission = canRegisterRepositorySubscription evaluator principal repositoryId repositoryDto

            do!
                joinPermittedGroup
                    groups
                    connectionId
                    (repositoryGroupKey repositoryId)
                    repositorySubscriptionRefusedMessage
                    $"RepositoryId {repositoryId}"
                    permission
        }

    [<Literal>]
    let private ParentBranchGroupItemKey = "Grace.Notification.ParentBranchGroup"

    /// Replaces a connection's parent group after permission succeeds. `branchId` must be the connection's authorized current
    /// branch, which gives the repository to load the parent branch from; repository read is then checked on the
    /// repository the stored parent branch names.
    let internal registerParentBranchSubscription
        evaluator
        principal
        (groups: IGroupManager)
        connectionId
        (items: IDictionary<obj, obj>)
        (branchId: BranchId)
        (parentBranchId: BranchId)
        (loadParentBranch: RepositoryId -> Task<Branch.BranchDto>)
        =
        task {
            let! permission =
                task {
                    match tryGetCurrentBranchRegistration items with
                    | Some (repositoryId, currentBranchId) when currentBranchId = branchId ->
                        let! parentBranchDto = loadParentBranch repositoryId
                        return! canRegisterParentBranchSubscription evaluator principal repositoryId parentBranchId parentBranchDto
                    | _ -> return Refused
                }

            let group = parentBranchGroupKey parentBranchId

            if permission = Permitted then
                match items.TryGetValue ParentBranchGroupItemKey with
                | true, (:? string as previous) when previous <> group -> do! groups.RemoveFromGroupAsync(connectionId, previous)
                | _ -> ()

            do!
                joinPermittedGroup
                    groups
                    connectionId
                    group
                    parentBranchSubscriptionRefusedMessage
                    $"ParentBranchId {parentBranchId} of BranchId {branchId}"
                    permission

            items[ParentBranchGroupItemKey] <- group
        }

    /// Defines the contract for igrace client connection.
    type IGraceClientConnection =
        /// Defines the register repository operation for implementers.
        abstract member RegisterRepository: RepositoryId -> Task
        /// Defines the register parent branch operation for implementers.
        abstract member RegisterParentBranch: BranchId -> BranchId -> Task
        /// Defines the register current branch operation for implementers.
        abstract member RegisterCurrentBranch: RepositoryId -> BranchId -> Task
        /// Defines the authorized library wake registration operation for implementers.
        abstract member RegisterLibraryContent: RepositoryId -> Task
        /// Defines the notify repository operation for implementers.
        abstract member NotifyRepository: RepositoryId * ReferenceId -> Task
        /// Defines the coarse library wake hint for implementers.
        abstract member NotifyLibraryContentAvailable: LibraryContentAvailable -> Task
        /// Ask Repository readers to refresh Library roots even when Library sync is paused or disabled.
        abstract member NotifyLibraryCatalogChanged: RepositoryId -> Task
        /// Defines the notify current branch reference operation for implementers.
        abstract member NotifyCurrentBranchReference: Reference.CurrentBranchReferenceNotification -> Task
        /// Tells Watch to look up the current parent of its registered Branch.
        abstract member NotifyParentBranchUpdated: RepositoryId * BranchId -> Task
        /// Defines the notify on commit operation for implementers.
        abstract member NotifyOnCommit: BranchName * BranchName * BranchId * ReferenceId -> Task
        /// Defines the notify on checkpoint operation for implementers.
        abstract member NotifyOnCheckpoint: BranchName * BranchName * BranchId * ReferenceId -> Task
        /// Defines the notify on save operation for implementers.
        abstract member NotifyOnSave: BranchName * BranchName * BranchId * ReferenceId -> Task
        /// Defines the notify automation event operation for implementers.
        abstract member NotifyAutomationEvent: AutomationEventEnvelope -> Task
        /// Defines the server to client message operation for implementers.
        abstract member ServerToClientMessage: string -> Task

    /// Represents notification hub used by Grace Server APIs and background services.
    type NotificationHub() =
        inherit Hub<IGraceClientConnection>()

        /// Registers a connected SignalR client with the repository and branch groups supplied in the query string.
        override this.OnConnectedAsync() =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} established.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    this.Context.ConnectionId
                )
            }

        /// Clears per-connection current-branch bookkeeping during normal SignalR disconnect.
        override this.OnDisconnectedAsync(ex: Exception) =
            let items = this.Context.Items
            let connectionId = this.Context.ConnectionId
            let cleared = clearCurrentBranchGroupMembershipState items
            unregisterCurrentBranchRecipient connectionId
            Branch.unregisterWatchSourceSubscription connectionId

            if cleared then
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} cleared current-branch SignalR subscription state on disconnect.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    connectionId
                )

            ``base``.OnDisconnectedAsync(ex)

        /// Adds the current SignalR connection to the repository group used for repository-wide notifications after
        /// repository read authorization on the stored repository.
        member this.RegisterRepository(repositoryId: RepositoryId) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} registering for RepositoryId: {RepositoryId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    this.Context.ConnectionId,
                    repositoryId
                )

                let correlationId = generateCorrelationId ()

                try
                    let repositoryActor = Repository.CreateActorProxy repositoryId correlationId
                    let! repositoryDto = repositoryActor.Get correlationId

                    let evaluator =
                        this
                            .Context
                            .GetHttpContext()
                            .RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                    do! registerRepositorySubscription evaluator this.Context.User this.Groups this.Context.ConnectionId repositoryId repositoryDto
                with
                | :? HubException as hubException -> return raise hubException
                | ex ->
                    log.LogWarning(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} denied repository SignalR registration for RepositoryId: {RepositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        this.Context.ConnectionId,
                        repositoryId
                    )

                    return raise (HubException(repositorySubscriptionRefusedMessage))
            }

        /// Adds the current SignalR connection to the library wake group after repository-scoped read authorization.
        member this.RegisterLibraryContent(repositoryId: RepositoryId) =
            task {
                let correlationId = generateCorrelationId ()

                try
                    let repositoryActor = Repository.CreateActorProxy repositoryId correlationId
                    let! repositoryDto = repositoryActor.Get correlationId

                    let evaluator =
                        this
                            .Context
                            .GetHttpContext()
                            .RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                    match! canRegisterLibraryContentSubscription evaluator this.Context.User repositoryId repositoryDto with
                    | Permitted -> do! this.Groups.AddToGroupAsync(this.Context.ConnectionId, libraryGroupKey repositoryId)
                    | Refused -> raise (HubException("Library-content SignalR registration requires library read permission."))
                    | PermissionUnavailable ex ->
                        log.LogWarning(
                            ex,
                            "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} could not check library SignalR registration for RepositoryId: {RepositoryId}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            this.Context.ConnectionId,
                            repositoryId
                        )

                        raise (HubException(subscriptionPermissionUnavailableMessage))
                with
                | :? HubException as hubException -> return raise hubException
                | ex ->
                    log.LogWarning(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} denied library SignalR registration for RepositoryId: {RepositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        this.Context.ConnectionId,
                        repositoryId
                    )

                    return raise (HubException("Library-content SignalR registration requires library read permission."))
            }

        /// Adds the current SignalR connection to the parent-branch group used for branch notifications. The connection
        /// must have registered `branchId` as its current branch; repository read is checked on the stored parent branch's
        /// repository.
        member this.RegisterParentBranch(branchId: BranchId, parentBranchId: BranchId) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} registering for ParentBranchId: {ParentBranchId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    this.Context.ConnectionId,
                    parentBranchId
                )

                let correlationId = generateCorrelationId ()

                try
                    let evaluator =
                        this
                            .Context
                            .GetHttpContext()
                            .RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                    let loadParentBranch repositoryId =
                        let parentBranchActor = Branch.CreateActorProxy parentBranchId repositoryId correlationId
                        parentBranchActor.Get correlationId

                    do!
                        registerParentBranchSubscription
                            evaluator
                            this.Context.User
                            this.Groups
                            this.Context.ConnectionId
                            this.Context.Items
                            branchId
                            parentBranchId
                            loadParentBranch
                with
                | :? HubException as hubException -> return raise hubException
                | ex ->
                    log.LogWarning(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} denied parent-branch SignalR registration for ParentBranchId: {ParentBranchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        this.Context.ConnectionId,
                        parentBranchId
                    )

                    return raise (HubException(parentBranchSubscriptionRefusedMessage))
            }

        /// Authorizes and replaces the current-branch subscription before optionally binding its delivery-only process identity.
        member private this.RegisterCurrentBranchCore(repositoryId: RepositoryId, branchId: BranchId, sourceProcessId: Guid option) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} registering for current BranchId: {BranchId} in RepositoryId: {RepositoryId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    this.Context.ConnectionId,
                    branchId,
                    repositoryId
                )

                let correlationId = generateCorrelationId ()
                let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                let services = this.Context.GetHttpContext().RequestServices
                let evaluator = services.GetRequiredService<IGracePermissionEvaluator>()

                // A Branch with no history is refused like a hidden one before its projection is read, since reading
                // a missing Branch's projection fails with an error a hidden Branch never gives.
                let! permission =
                    task {
                        match! branchActorProxy.Exists correlationId with
                        | false -> return Refused
                        | true ->
                            let! branchDto = branchActorProxy.Get correlationId

                            return! checkCurrentBranchSubscription services evaluator this.Context.User correlationId repositoryId branchId branchDto
                    }

                match permission with
                | Permitted -> ()
                | PermissionUnavailable ex ->
                    log.LogWarning(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} could not check current-branch SignalR registration for BranchId: {BranchId} in RepositoryId: {RepositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        this.Context.ConnectionId,
                        branchId,
                        repositoryId
                    )

                    raise (HubException(subscriptionPermissionUnavailableMessage))
                | Refused ->
                    log.LogWarning(
                        "{CurrentInstant}: Node: {HostName}; ConnectionId: {ConnectionId} denied current-branch SignalR registration for BranchId: {BranchId} in RepositoryId: {RepositoryId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        this.Context.ConnectionId,
                        branchId,
                        repositoryId
                    )

                    raise (HubException("Current-branch SignalR registration requires branch read permission."))

                do! replaceCurrentBranchGroupMembership this.Groups this.Context.ConnectionId this.Context.Items repositoryId branchId CancellationToken.None
                registerCurrentBranchRecipient this.Context.ConnectionId this.Context.User repositoryId branchId

                match sourceProcessId with
                | Some processId -> Branch.registerWatchSourceSubscription this.Context.ConnectionId processId repositoryId branchId
                | None -> Branch.unregisterWatchSourceSubscription this.Context.ConnectionId
            }

        /// Adds a source-unaware SignalR client to the current-branch group while preserving legacy delivery behavior.
        member this.RegisterCurrentBranch(repositoryId: RepositoryId, branchId: BranchId) = this.RegisterCurrentBranchCore(repositoryId, branchId, None)

        /// Adds a Watch connection to the current-branch group and binds a well-formed opaque process identity for live delivery optimization.
        member this.RegisterCurrentBranchSource(repositoryId: RepositoryId, branchId: BranchId, sourceProcessId: string) =
            let mutable processId = Guid.Empty

            let parsedProcessId =
                if
                    Guid.TryParseExact(sourceProcessId, "N", &processId)
                    && processId <> Guid.Empty
                then
                    Some processId
                else
                    None

            this.RegisterCurrentBranchCore(repositoryId, branchId, parsedProcessId)

        /// Broadcasts repository-scoped notifications to clients registered for the repository group.
        member this.NotifyRepository((repositoryId: RepositoryId), (referenceId: ReferenceId)) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; Notifying clients in RepositoryId group: {RepositoryId} of ReferenceId: {ReferenceId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    repositoryId,
                    referenceId
                )

                do!
                    this
                        .Clients
                        .Group(repositoryGroupKey repositoryId)
                        .NotifyRepository(repositoryId, referenceId)
            }
            :> Task

        /// Broadcasts a save notification to clients watching the affected repository or branch.
        member this.NotifyOnSave((branchName: BranchName), (parentBranchName: BranchName), (parentBranchId: BranchId), (referenceId: ReferenceId)) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; Notifying clients with ParentBranch '{ParentBranchName}' ({ParentBranchId}) of save ReferenceId: {ReferenceId} in branch '{BranchName}'.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    parentBranchName,
                    parentBranchId,
                    referenceId,
                    branchName
                )

                do!
                    this
                        .Clients
                        .Group(parentBranchGroupKey parentBranchId)
                        .NotifyOnSave(branchName, parentBranchName, parentBranchId, referenceId)

                ()
            }
            :> Task

        /// Broadcasts a checkpoint notification to clients watching the affected repository or branch.
        member this.NotifyOnCheckpoint((branchName: BranchName), (parentBranchName: BranchName), (parentBranchId: BranchId), (referenceId: ReferenceId)) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; Notifying clients with ParentBranch '{ParentBranchName}' ({ParentBranchId}) of checkpoint ReferenceId: {ReferenceId} in branch '{branchName}'.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    parentBranchName,
                    parentBranchId,
                    referenceId,
                    branchName
                )

                do!
                    this
                        .Clients
                        .Group(parentBranchGroupKey parentBranchId)
                        .NotifyOnCheckpoint(branchName, parentBranchName, parentBranchId, referenceId)
            }
            :> Task

        /// Broadcasts a commit notification to clients watching the affected repository or branch.
        member this.NotifyOnCommit((branchName: BranchName), (parentBranchName: BranchName), (parentBranchId: BranchId), (referenceId: ReferenceId)) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; Notifying clients with ParentBranch '{ParentBranchName}' ({ParentBranchId}) of commit ReferenceId: {ReferenceId} in branch '{branchName}'.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    parentBranchName,
                    parentBranchId,
                    referenceId,
                    branchName
                )

                do!
                    this
                        .Clients
                        .Group(parentBranchGroupKey parentBranchId)
                        .NotifyOnCommit(branchName, parentBranchName, parentBranchId, referenceId)
            }
            :> Task

        /// Sends a typed notification payload to connected SignalR clients.
        member this.ServerToClientMessage(message: string) =
            task {
                if not <| isNull (this.Clients) then
                    do! this.Clients.All.ServerToClientMessage(message)
                else
                    logToConsole $"No SignalR clients connected."
            }
            :> Task

        /// Broadcasts an automation event notification to registered SignalR clients.
        member this.NotifyAutomationEvent(envelope: AutomationEventEnvelope) =
            task {
                if not <| isNull (this.Clients) then
                    let groupKey =
                        if envelope.RepositoryId = RepositoryId.Empty then
                            String.Empty
                        else
                            repositoryGroupKey envelope.RepositoryId

                    if String.IsNullOrWhiteSpace groupKey then
                        do! this.Clients.All.NotifyAutomationEvent(envelope)
                    else
                        do!
                            this
                                .Clients
                                .Group(groupKey)
                                .NotifyAutomationEvent(envelope)
                else
                    logToConsole $"No SignalR clients connected."
            }
            :> Task

    /// An accepted Add or Remove has committed. A lost hint is covered by polling and a replay can safely repeat it.
    let internal notifyLibraryCatalogChanged (clients: unit -> IHubClients<IGraceClientConnection>) repositoryId outcome =
        task {
            if outcome = OutcomeKind.Accepted then
                try
                    do!
                        clients()
                            .Group(repositoryGroupKey repositoryId)
                            .NotifyLibraryCatalogChanged(repositoryId)
                with
                | ex -> log.LogWarning(ex, "Library catalog notification failed for RepositoryId {RepositoryId}.", repositoryId)
        }

    /// Attempts one repository-scoped library wake without making live delivery part of durable success.
    let internal notifyLibraryContentAvailableClients (hubContext: IHubContext<NotificationHub, IGraceClientConnection>) (payload: LibraryContentAvailable) =
        task {
            try
                if isNull hubContext then
                    return false
                else
                    do!
                        hubContext
                            .Clients
                            .Group(libraryGroupKey payload.RepositoryId)
                            .NotifyLibraryContentAvailable(payload)

                    return true
            with
            | ex ->
                log.LogWarning(
                    ex,
                    "{CurrentInstant}: Node: {HostName}; Best-effort library wake failed for RepositoryId: {RepositoryId}; cursor: {Cursor}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    payload.RepositoryId,
                    payload.AvailableAfterCursor
                )

                return false
        }

    /// How one same-branch delivery went on this node: registered connections, those that received it, those withheld
    /// because the connection's identity no longer holds BranchRead or no longer observes the Reference, those whose
    /// decision could not run, those permitted but whose registration changed before the send, and whether the
    /// publishing Watch connection was excluded.
    type internal CurrentBranchDeliveryResult = { Registered: int; Delivered: int; Withheld: int; Unavailable: int; Superseded: int; SourceExcluded: bool }

    /// Sends a same-branch Reference payload from trusted server-side event processing only. Each connection registered
    /// on this node for the Branch is decided at delivery from its server-authenticated identity, by BranchRead and the
    /// Branch-audience rule, against one read of the Branch's assignments made for this delivery alone; the exact
    /// publishing Watch connection is excluded. A read that fails withholds every candidate, and a decision that cannot
    /// run withholds its connection.
    let internal deliverCurrentBranchReference
        (hubContext: IHubContext<NotificationHub, IGraceClientConnection>)
        (services: IServiceProvider)
        (correlationId: CorrelationId)
        (branchDto: Branch.BranchDto)
        (referenceDto: ReferenceDto)
        (payload: Reference.CurrentBranchReferenceNotification)
        =
        task {
            let sourceConnectionId = Branch.tryTakeWatchPublicationSourceConnection payload.RepositoryId payload.BranchId payload.ReferenceId
            let registered = currentBranchRecipients payload.RepositoryId payload.BranchId

            let candidates =
                registered
                |> Array.filter (fun (connectionId, _, _) -> Some connectionId <> sourceConnectionId)

            let! decisions = decideCurrentBranchCandidates services correlationId branchDto referenceDto candidates

            let permitted =
                decisions
                |> Array.choose (fun (connectionId, generation, permission) ->
                    match permission with
                    | Permitted -> Some(connectionId, generation)
                    | _ -> None)

            let unavailable =
                decisions
                |> Array.choose (fun (_, _, permission) ->
                    match permission with
                    | PermissionUnavailable ex -> Some ex
                    | _ -> None)

            // A failed shared read leaves every candidate with the same exception; log it once.
            for ex in Seq.distinct unavailable do
                log.LogWarning(
                    ex,
                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Could not decide current-branch recipients for ReferenceId: {ReferenceId}; they were withheld.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    correlationId,
                    payload.ReferenceId
                )

            // Decisions await reads, so a connection may have switched Branches or disconnected meanwhile. Send only to
            // the registrations that were decided and are still current.
            let delivered = currentBranchRecipientsStillRegistered payload.RepositoryId payload.BranchId permitted

            if delivered.Length > 0 && not (isNull hubContext) then
                do!
                    hubContext
                        .Clients
                        .Clients(delivered)
                        .NotifyCurrentBranchReference(payload)

            return
                {
                    Registered = registered.Length
                    Delivered = delivered.Length
                    Withheld =
                        candidates.Length
                        - permitted.Length
                        - unavailable.Length
                    Unavailable = unavailable.Length
                    Superseded = permitted.Length - delivered.Length
                    SourceExcluded = candidates.Length < registered.Length
                }
        }

    /// Implements route automation event for the server request pipeline.
    let routeAutomationEvent (serviceProvider: IServiceProvider) (envelope: AutomationEventEnvelope) =
        task {
            try
                if isNull serviceProvider then
                    log.LogWarning(
                        "{CurrentInstant}: Node: {HostName}; No service provider available while routing automation event {EventType}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        envelope.EventType
                    )
                else
                    let hubContext = serviceProvider.GetService<IHubContext<NotificationHub, IGraceClientConnection>>()

                    if isNull hubContext then
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; No SignalR hub context available while routing automation event {EventType}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            envelope.EventType
                        )
                    else
                        let groupKey =
                            if envelope.RepositoryId = RepositoryId.Empty then
                                String.Empty
                            else
                                repositoryGroupKey envelope.RepositoryId

                        if String.IsNullOrWhiteSpace groupKey then
                            do! hubContext.Clients.All.NotifyAutomationEvent(envelope)
                        else
                            do!
                                hubContext
                                    .Clients
                                    .Group(groupKey)
                                    .NotifyAutomationEvent(envelope)
            with
            | ex ->
                log.LogError(
                    ex,
                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed routing automation event {EventType}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    envelope.CorrelationId,
                    envelope.EventType
                )
        }

    /// Contains Grace Server subscriber behavior and supporting helpers.
    module Subscriber =

        /// Carries only delivery metadata needed for structured diagnostics and activity correlation.
        type GraceEventMessageMetadata = { MessageId: string; CorrelationId: string; DeliveryCount: int }

        /// Supplies the parse, handler, and broker settlement effects for one testable delivery.
        type GraceEventSettlementDependencies =
            {
                Parse: BinaryData -> Result<GraceEvent, string>
                Handle: GraceEvent -> CancellationToken -> Task
                Complete: CancellationToken -> Task
                Abandon: CancellationToken -> Task
                DeadLetter: string -> string -> CancellationToken -> Task
            }

        /// Distinguishes an unknown explicit settlement outcome from failures that occurred before settlement began.
        type internal GraceEventSettlementFailureException(operation: string, innerException: Exception) =
            inherit Exception($"GraceEvent {operation} settlement outcome is unknown.", innerException)

            /// Names the one bounded settlement operation whose result is unknown.
            member _.Operation = operation

        /// Provides fixed bounded dead-letter evidence without retaining message payload or parser details.
        [<Literal>]
        let internal MalformedGraceEventDescription = "The Service Bus message body is not a supported GraceEvent."

        /// Records one processor SDK callback with structured broker context and no custom delay or retry.
        let internal handleProcessorErrorWith (logger: ILogger) (error: Exception) errorSource entityPath fullyQualifiedNamespace identifier =
            logger.LogError(
                error,
                "Grace pub-sub processor fault. ErrorSource: {ErrorSource}; EntityPath: {EntityPath}; FullyQualifiedNamespace: {FullyQualifiedNamespace}; Identifier: {Identifier}.",
                errorSource,
                entityPath,
                fullyQualifiedNamespace,
                identifier
            )

            Task.CompletedTask

        /// Completes the production processor callback after an unknown explicit settlement so the SDK cannot auto-abandon it.
        let internal runProcessorMessageCallbackWith (logger: ILogger) (metadata: GraceEventMessageMetadata) (processDelivery: unit -> Task) =
            task {
                try
                    do! processDelivery ()
                with
                | :? GraceEventSettlementFailureException as ex ->
                    logger.LogError(
                        ex,
                        "GraceEvent {SettlementOperation} settlement failed for message {MessageId} (CorrelationId: {CorrelationId}); the processor callback completed without throwing so the SDK cannot attempt automatic abandonment.",
                        ex.Operation,
                        metadata.MessageId,
                        metadata.CorrelationId
                    )
            }

        /// Identifies deliveries whose valid Reference-created event enters manifest contribution accounting.
        let internal isManifestContributionAccountingDelivery =
            function
            | GraceEvent.ReferenceEvent { Event = ReferenceEventType.Created _ } -> true
            | _ -> false

        /// Adds parsed Reference-created identity to the current manifest-accounting activity before handling begins.
        let private enrichManifestContributionActivity graceEvent =
            match graceEvent with
            | GraceEvent.ReferenceEvent referenceEvent ->
                match referenceEvent.Event with
                | ReferenceEventType.Created (referenceId, _, _, repositoryId, _, directoryVersionId, _, _, referenceType, _, _, _) ->
                    ManifestContributionTelemetry.enrichReferenceActivity $"{referenceId:D}" $"{repositoryId:D}" $"{directoryVersionId:D}" $"{referenceType}"
                | _ -> ()
            | _ -> ()

        /// Processes one Service Bus delivery through exactly one truthful settlement intent.
        let internal processGraceEventWith
            (dependencies: GraceEventSettlementDependencies)
            (metadata: GraceEventMessageMetadata)
            (body: BinaryData)
            (cancellationToken: CancellationToken)
            =
            task {
                cancellationToken.ThrowIfCancellationRequested()
                let stopwatch = Stopwatch.StartNew()

                match dependencies.Parse body with
                | Error _ ->
                    cancellationToken.ThrowIfCancellationRequested()

                    try
                        do! dependencies.DeadLetter "MalformedGraceEvent" MalformedGraceEventDescription cancellationToken
                    with
                    | ex -> return raise (GraceEventSettlementFailureException("dead-letter", ex))
                | Ok graceEvent ->
                    let isManifestAccountingDelivery = isManifestContributionAccountingDelivery graceEvent

                    use activity =
                        if isManifestAccountingDelivery then
                            ManifestContributionTelemetry.startMessageActivity metadata.MessageId metadata.CorrelationId metadata.DeliveryCount
                        else
                            null

                    enrichManifestContributionActivity graceEvent

                    let recordMessage stage outcome =
                        if isManifestAccountingDelivery then
                            stopwatch.Stop()
                            ManifestContributionTelemetry.recordMessage stage outcome stopwatch.Elapsed.TotalMilliseconds

                    let! handlerError =
                        task {
                            try
                                do! dependencies.Handle graceEvent cancellationToken
                                cancellationToken.ThrowIfCancellationRequested()
                                return None
                            with
                            | :? OperationCanceledException as ex -> return raise ex
                            | ex -> return Some ex
                        }

                    match handlerError with
                    | None ->
                        cancellationToken.ThrowIfCancellationRequested()

                        try
                            do! dependencies.Complete cancellationToken
                        with
                        | ex ->
                            recordMessage ManifestContributionProcessingStage.Settle ManifestContributionMessageOutcome.SettlementFailed
                            return raise (GraceEventSettlementFailureException("complete", ex))

                        recordMessage ManifestContributionProcessingStage.Settle ManifestContributionMessageOutcome.Completed
                    | Some _ ->
                        cancellationToken.ThrowIfCancellationRequested()

                        try
                            do! dependencies.Abandon cancellationToken
                        with
                        | ex ->
                            recordMessage ManifestContributionProcessingStage.Settle ManifestContributionMessageOutcome.SettlementFailed
                            return raise (GraceEventSettlementFailureException("abandon", ex))

                        recordMessage ManifestContributionProcessingStage.Handle ManifestContributionMessageOutcome.Abandoned
            }

        /// Gets the ReferenceDto for the given ReferenceId.
        let getReferenceDto referenceId repositoryId correlationId =
            task {
                let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId

                return! referenceActorProxy.Get correlationId
            }

        /// Gets the BranchDto for the given BranchId.
        let getBranchDto branchId repositoryId correlationId =
            task {
                let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId

                return! branchActorProxy.Get correlationId
            }

        /// Implements diff two directory versions for the server request pipeline.
        let diffTwoDirectoryVersions directoryVersionId1 directoryVersionId2 repositoryId correlationId =
            task {
                let diffActorProxy = Diff.CreateActorProxy directoryVersionId1 directoryVersionId2 correlationId

                match! diffActorProxy.Compute repositoryId correlationId with
                | Some (Ok _) -> return ()
                | None -> log.LogWarning("Diff inputs unavailable in Repository {RepositoryId}.", repositoryId)
                | Some (Error graceError) ->
                    log.LogError(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; In Notification.Server.diffTwoDirectoryVersions: Error computing diff between DirectoryVersionId {DirectoryVersionId1} and {DirectoryVersionId2}:\n{GraceError}",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        directoryVersionId1,
                        directoryVersionId2,
                        graceError
                    )

                    return ()
            }

        /// An Apply can give every step the same timestamp. Only this Promotion's BasedOn link identifies its predecessor.
        /// The initial Promotion and Assign have no BasedOn link, even when Assign follows another Promotion.
        /// Skip preparation for both. GetDiff computes the requested comparison on first access.
        let internal preparePromotionDiff
            (readReference: ReferenceId -> Task<ReferenceDto>)
            (compareVersions: DirectoryVersionId -> DirectoryVersionId -> Task<unit>)
            directoryId
            links
            =
            task {
                let basedOn =
                    links
                    |> Seq.tryPick (function
                        | ReferenceLinkType.BasedOn id when id <> ReferenceId.Empty -> Some id
                        | _ -> None)

                match basedOn with
                | None -> ()
                | Some id ->
                    let! previous = readReference id

                    if previous.ReferenceId = id
                       && previous.ReferenceType = ReferenceType.Promotion
                       && previous.DirectoryId <> DirectoryVersionId.Empty then
                        do! compareVersions previous.DirectoryId directoryId
            }

        /// Gets try get repository id from metadata data needed by the server flow.
        let tryGetRepositoryIdFromMetadata (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue(nameof RepositoryId) with
            | true, value ->
                match Guid.TryParse(value) with
                | true, repositoryId -> Some repositoryId
                | _ -> None
            | _ -> None

        /// Implements trigger promotion set recompute for the server request pipeline.
        let triggerPromotionSetRecompute (repositoryId: RepositoryId) (promotionSetId: PromotionSetId) (reason: string) (correlationId: CorrelationId) =
            task {
                try
                    let promotionSetActorProxy = PromotionSet.CreateActorProxy promotionSetId repositoryId correlationId
                    let! exists = promotionSetActorProxy.Exists correlationId

                    if exists then
                        let recomputeCorrelationId = $"{correlationId}-recompute-{promotionSetId:N}"
                        let metadata = EventMetadata.New recomputeCorrelationId GraceSystemUser
                        metadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"
                        metadata.Properties[ "ActorId" ] <- $"{promotionSetId}"

                        match! promotionSetActorProxy.Handle (Grace.Types.PromotionSet.PromotionSetCommand.RecomputeStepsIfStale(Some reason)) metadata with
                        | Ok _ -> ()
                        | Error graceError ->
                            log.LogWarning(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed to recompute PromotionSetId {PromotionSetId}: {GraceError}",
                                getCurrentInstantExtended (),
                                getMachineName,
                                recomputeCorrelationId,
                                promotionSetId,
                                graceError
                            )
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Exception while triggering recompute for PromotionSetId {PromotionSetId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        promotionSetId
                    )
            }

        /// Implements trigger queued promotion set recompute for the server request pipeline.
        let triggerQueuedPromotionSetRecompute (repositoryId: RepositoryId) (targetBranchId: BranchId) (reason: string) (correlationId: CorrelationId) =
            task {
                try
                    let queueActorProxy = PromotionQueue.CreateActorProxy targetBranchId repositoryId correlationId
                    let! queueExists = queueActorProxy.Exists correlationId

                    if queueExists then
                        let! queueJson = queueActorProxy.GetForRoute correlationId
                        let queue = deserialize<PromotionQueue> queueJson

                        let queuedPromotionSetIds =
                            queue.PromotionSetIds
                            |> Seq.distinct
                            |> Seq.toArray

                        let mutable index = 0

                        while index < queuedPromotionSetIds.Length do
                            do! triggerPromotionSetRecompute repositoryId queuedPromotionSetIds[index] reason correlationId
                            index <- index + 1
                with
                | ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Exception while scheduling queue recompute for target branch {BranchId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        targetBranchId
                    )
            }

        /// Reads a SignalR query value as a GUID and rejects missing or malformed identifiers.
        let private parseGuid (value: string) =
            let mutable parsed = Guid.Empty

            if String.IsNullOrWhiteSpace value |> not
               && Guid.TryParse(value, &parsed)
               && parsed <> Guid.Empty then
                Some parsed
            else
                None

        /// Implements matches branch glob for the server request pipeline.
        let internal matchesBranchGlob (branchName: BranchName) (branchNameGlob: string) =
            let normalizedPattern = if String.IsNullOrWhiteSpace branchNameGlob then "*" else branchNameGlob.Trim()

            let regexPattern =
                "^"
                + Regex
                    .Escape(normalizedPattern)
                    .Replace("\\*", ".*")
                + "$"

            Regex.IsMatch(
                $"{branchName}",
                regexPattern,
                RegexOptions.IgnoreCase
                ||| RegexOptions.CultureInvariant
            )

        /// Reports whether a Reference creation should wake clients watching that same branch.
        let internal shouldNotifyCurrentBranchReference referenceType = Reference.CurrentBranchReferenceNotification.IsEligibleReferenceType referenceType

        /// Builds the same-branch Reference notification payload after branch state has been recomputed.
        let internal createCurrentBranchReferenceNotification
            referenceId
            ownerId
            organizationId
            repositoryId
            branchId
            branchName
            directoryId
            sha256Hash
            blake3Hash
            referenceType
            referenceText
            correlationId
            =
            { Reference.CurrentBranchReferenceNotification.Default with
                ReferenceId = referenceId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = branchId
                BranchName = branchName
                DirectoryId = directoryId
                Sha256Hash = sha256Hash
                Blake3Hash = blake3Hash
                ReferenceType = referenceType
                ReferenceText = referenceText
                CorrelationId = correlationId
            }

        /// Reads the owning PromotionSet id stamped on event metadata when the event was created. It never falls back to
        /// ActorId, because an ActorId alone does not say which resource family the actor belongs to.
        let private tryGetPromotionSetIdFromMetadata (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue(nameof PromotionSetId) with
            | true, promotionSetId -> parseGuid promotionSetId
            | _ -> None

        /// Reads the PromotionSet id of an event raised by the PromotionSet actor itself, where the event type establishes
        /// that ActorId is the PromotionSet.
        let private tryGetPromotionSetEventSourceId (metadata: EventMetadata) =
            tryGetPromotionSetIdFromMetadata metadata
            |> Option.orElseWith (fun () ->
                match metadata.Properties.TryGetValue("ActorId") with
                | true, actorId -> parseGuid actorId
                | _ -> None)

        /// Gets try get terminal promotion set id data needed by the server flow.
        let private tryGetTerminalPromotionSetId (links: ReferenceLinkType seq) =
            links
            |> Seq.tryPick (fun link ->
                match link with
                | ReferenceLinkType.PromotionSetTerminal promotionSetId -> Some promotionSetId
                | _ -> None)

        /// Implements emit automation event for the server request pipeline.
        let private emitAutomationEvent (hubContext: IHubContext<NotificationHub, IGraceClientConnection>) (envelope: AutomationEventEnvelope) =
            task {
                if not <| isNull hubContext then
                    let groupKey =
                        if envelope.RepositoryId = RepositoryId.Empty then
                            String.Empty
                        else
                            repositoryGroupKey envelope.RepositoryId

                    if String.IsNullOrWhiteSpace groupKey then
                        do! hubContext.Clients.All.NotifyAutomationEvent(envelope)
                    else
                        do!
                            hubContext
                                .Clients
                                .Group(groupKey)
                                .NotifyAutomationEvent(envelope)
            }

        /// Loads a promotion set and its target branch before broadcasting promotion-set notifications.
        let private getPromotionSetContext (repositoryId: RepositoryId) (promotionSetId: PromotionSetId) (correlationId: CorrelationId) =
            task {
                // One read: a missing PromotionSet comes back with another id.
                let! promotionSet = WebhookDispatch.actorSourceReads.ReadPromotionSet repositoryId promotionSetId correlationId

                if promotionSet.PromotionSetId = promotionSetId then
                    let! branch = getBranchDto promotionSet.TargetBranchId repositoryId correlationId
                    return Some(promotionSet, branch)
                else
                    return None
            }

        /// Determines whether a current source visibility snapshot can be published to public projection surfaces.
        let private allowsPublicProjection visibility ownership =
            visibility = ResourceVisibility.Public
            || ownership = ResourceOwnership.RepositoryOwned

        /// Determines whether event metadata was public when the event was recorded for replay-sensitive public fanout.
        let private metadataAllowsPublicProjection (metadata: EventMetadata) =
            let visibility =
                match metadata.Properties.TryGetValue("Visibility") with
                | true, value ->
                    ResourceVisibility.TryParsePublicInput value
                    |> Option.defaultValue ResourceVisibility.Private
                | _ ->
                    match metadata.Properties.TryGetValue("InheritedVisibility") with
                    | true, value ->
                        ResourceVisibility.TryParsePublicInput value
                        |> Option.defaultValue ResourceVisibility.Private
                    | _ -> ResourceVisibility.Public

            let ownership =
                match metadata.Properties.TryGetValue("Ownership") with
                | true, value ->
                    ResourceOwnership.TryParsePublicInput value
                    |> Option.defaultValue ResourceOwnership.ContributorOwned
                | _ ->
                    match metadata.Properties.TryGetValue("InheritedOwnership") with
                    | true, value ->
                        ResourceOwnership.TryParsePublicInput value
                        |> Option.defaultValue ResourceOwnership.ContributorOwned
                    | _ -> ResourceOwnership.RepositoryOwned

            allowsPublicProjection visibility ownership

        /// Determines whether a persisted reference snapshot is still eligible for public projection fanout.
        let internal referenceDtoAllowsPublicProjection (referenceDto: ReferenceDto) =
            referenceDto.DeletedAt.IsNone
            && allowsPublicProjection referenceDto.Visibility referenceDto.Ownership

        /// Determines whether a persisted PromotionSet snapshot is still eligible for public projection fanout. A logically
        /// deleted PromotionSet counts as hidden (Issue #638, decision 4).
        let internal promotionSetDtoAllowsPublicProjection (promotionSet: PromotionSet.PromotionSetDto) =
            WebhookDispatch.promotionSetAllowsPublicProjection promotionSet

        /// Re-reads a PromotionSet before public projection so stale event metadata cannot publish hidden work.
        let private currentPromotionSetAllowsPublicProjection (reads: WebhookDispatch.CurrentSourceReads) repositoryId promotionSetId correlationId =
            task {
                // Only the PromotionSet decides, from one read; its target Branch is not read. A missing PromotionSet comes
                // back with another id.
                let! promotionSet = reads.ReadPromotionSet repositoryId promotionSetId correlationId

                if promotionSet.PromotionSetId = promotionSetId then
                    return Some(promotionSetDtoAllowsPublicProjection promotionSet)
                else
                    return None
            }

        /// Converts a current Reference read into a public projection decision: `None` when the Reference does not exist.
        let internal referenceProjectionOf (referenceDto: ReferenceDto) =
            if referenceDto.ReferenceId = ReferenceId.Empty then
                None
            else
                Some(referenceDtoAllowsPublicProjection referenceDto)

        /// Re-reads a Reference before public projection so SignalR, automation, and webhook fanout use current visibility.
        let private currentReferenceAllowsPublicProjection (reads: WebhookDispatch.CurrentSourceReads) repositoryId referenceId correlationId =
            task {
                let! referenceDto = reads.ReadReference repositoryId referenceId correlationId
                return referenceProjectionOf referenceDto
            }

        /// Decides whether same-branch Watch may deliver a Reference from its current read. A deleted or missing Reference
        /// stays silent. A live Reference keeps delivery to the Branch's registered watchers, private or not: narrowing a
        /// private Reference to its visible audience is an open product choice for Issue #649.
        let internal currentBranchReferenceIsLive (referenceDto: ReferenceDto) =
            referenceDto.ReferenceId <> ReferenceId.Empty
            && referenceDto.DeletedAt.IsNone

        /// Applies the current reference visibility decision before SignalR clients receive reference ids.
        let internal shouldNotifyReferenceProjection currentReferenceProjection =
            EventingPublisher.currentSourceAllowsPublicProjection currentReferenceProjection

        /// Applies creation-time and current reference visibility before replay-sensitive public reference side effects.
        let internal shouldNotifyReferenceCreatedProjection metadata currentReferenceProjection =
            metadataAllowsPublicProjection metadata
            && shouldNotifyReferenceProjection currentReferenceProjection

        /// Determines whether reference-derived validation side effects may run for the current source snapshot.
        let internal shouldRecordDerivedReferenceProjection currentReferenceProjection =
            EventingPublisher.currentSourceAllowsPublicProjection currentReferenceProjection

        /// Determines whether reference-derived validation side effects may run for creation replay.
        let internal shouldRecordDerivedReferenceCreatedProjection metadata currentReferenceProjection =
            metadataAllowsPublicProjection metadata
            && shouldRecordDerivedReferenceProjection currentReferenceProjection

        /// Reads a GUID metadata property used by projection source revalidation.
        let private tryGetMetadataGuid propertyName (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue propertyName with
            | true, rawValue -> parseGuid rawValue
            | _ -> None

        /// Extracts the PromotionSet id that owns review, queue, validation, artifact, or work-item projection side effects.
        let internal tryGetPromotionSetProjectionId graceEvent =
            match graceEvent with
            | QueueEvent queueEvent ->
                match queueEvent.Event with
                | PromotionQueueEventType.PromotionSetEnqueued promotionSetId
                | PromotionQueueEventType.PromotionSetDequeued promotionSetId -> Some promotionSetId
                | _ -> None
            | PromotionSetEvent promotionSetEvent ->
                match promotionSetEvent.Event with
                | PromotionSet.PromotionSetEventType.Created (promotionSetId, _, _, _, _, _, _, _) -> Some promotionSetId
                | _ -> tryGetPromotionSetEventSourceId promotionSetEvent.Metadata
            | ReviewEvent reviewEvent ->
                match reviewEvent.Event with
                | ReviewEventType.NotesUpserted notes ->
                    notes.PromotionSetId
                    |> Option.orElseWith (fun () -> tryGetPromotionSetIdFromMetadata reviewEvent.Metadata)
                | ReviewEventType.CheckpointAdded checkpoint ->
                    checkpoint.PromotionSetId
                    |> Option.orElseWith (fun () -> tryGetPromotionSetIdFromMetadata reviewEvent.Metadata)
                | ReviewEventType.FindingResolved _ -> tryGetPromotionSetIdFromMetadata reviewEvent.Metadata
            | ValidationResultEvent validationResultEvent ->
                match validationResultEvent.Event with
                | ValidationResultEventType.Recorded result -> result.PromotionSetId
            | ArtifactEvent artifactEvent -> tryGetPromotionSetIdFromMetadata artifactEvent.Metadata
            | WorkItemEvent workItemEvent ->
                match workItemEvent.Event with
                | WorkItemEventType.PromotionSetLinked promotionSetId
                | WorkItemEventType.PromotionSetUnlinked promotionSetId -> Some promotionSetId
                | _ -> tryGetPromotionSetIdFromMetadata workItemEvent.Metadata
            | _ -> None

        /// Names the producer behind an event's public projection, so each producer family has its own current-source
        /// rule instead of one fallback that publishes anything without a PromotionSet.
        type internal PublicProjectionSource =
            /// The event belongs to this PromotionSet, from its payload or its creation stamp; fanout rechecks it.
            | OwningPromotionSet of PromotionSetId
            /// The event can only come from a PromotionSet but names none, so its source cannot be established.
            | UnestablishedPromotionSet
            /// An artifact created on its own through the artifact routes, with no PromotionSet creation stamp.
            | IndependentArtifact
            /// Repository validation configuration, or a validation result that names no PromotionSet.
            | RepositoryValidation
            /// A WorkItem event with no PromotionSet link or stamp.
            | StandaloneWorkItem
            /// An event family that has no automation or webhook projection.
            | NotPubliclyProjected

        /// Classifies a non-Reference event by its producer. PromotionSet, review and queue membership events need a
        /// PromotionSet; artifacts, validation and WorkItems publish on their own unless they carry a PromotionSet.
        let internal classifyPublicProjectionSource graceEvent =
            match tryGetPromotionSetProjectionId graceEvent with
            | Some promotionSetId -> OwningPromotionSet promotionSetId
            | None ->
                match graceEvent with
                | PromotionSetEvent _
                | ReviewEvent _ -> UnestablishedPromotionSet
                | QueueEvent queueEvent ->
                    match queueEvent.Event with
                    | PromotionQueueEventType.PromotionSetEnqueued _
                    | PromotionQueueEventType.PromotionSetDequeued _ -> UnestablishedPromotionSet
                    | _ -> NotPubliclyProjected
                | ArtifactEvent _ -> IndependentArtifact
                | ValidationSetEvent _
                | ValidationResultEvent _ -> RepositoryValidation
                | WorkItemEvent _ -> StandaloneWorkItem
                | BranchEvent _
                | DirectoryVersionEvent _
                | OrganizationEvent _
                | OwnerEvent _
                | ReferenceEvent _
                | RepositoryEvent _
                | PolicyEvent _
                | ApprovalRequestEvent _
                | LibraryContentAvailableEvent _ -> NotPubliclyProjected

        /// Returns event metadata for domain events that can participate in public projection fanout.
        let private tryGetProjectionMetadata graceEvent =
            match graceEvent with
            | BranchEvent event -> Some event.Metadata
            | DirectoryVersionEvent event -> Some event.Metadata
            | OrganizationEvent event -> Some event.Metadata
            | OwnerEvent event -> Some event.Metadata
            | ReferenceEvent event -> Some event.Metadata
            | RepositoryEvent event -> Some event.Metadata
            | PolicyEvent event -> Some event.Metadata
            | QueueEvent event -> Some event.Metadata
            | PromotionSetEvent event -> Some event.Metadata
            | ReviewEvent event -> Some event.Metadata
            | ValidationSetEvent event -> Some event.Metadata
            | ValidationResultEvent event -> Some event.Metadata
            | ArtifactEvent event -> Some event.Metadata
            | WorkItemEvent event -> Some event.Metadata
            | ApprovalRequestEvent event -> Some event.Metadata
            | LibraryContentAvailableEvent _ -> None

        /// Reads the event correlation id without depending on each event arm's local logging binding.
        let private getProjectionCorrelationId graceEvent =
            tryGetProjectionMetadata graceEvent
            |> Option.map (fun metadata -> metadata.CorrelationId)
            |> Option.defaultValue String.Empty

        /// Re-reads the current source for public projection fanout. Returns `Some true` only for a source that is public
        /// now, or for an independent artifact, repository validation or standalone WorkItem, whose producer has no
        /// hidden-capable source. Returns `Some false` for a hidden or deleted source, and `None` when the source cannot be
        /// established or the event has no public projection; both suppress ordinary public fanout. Reads with `reads`; a
        /// created Reference other than a Promotion has no automation projection, so it reads nothing.
        let internal currentSourceAllowsPublicProjectionWith (reads: WebhookDispatch.CurrentSourceReads) graceEvent correlationId =
            task {
                match graceEvent with
                | ReferenceEvent referenceEvent ->
                    match referenceEvent.Event with
                    | ReferenceEventType.Created (referenceId, _, _, repositoryId, _, _, _, _, referenceType, _, _links, _) ->
                        if not (metadataAllowsPublicProjection referenceEvent.Metadata) then
                            return Some false
                        elif referenceType <> ReferenceType.Promotion then
                            // Only a Promotion's creation can produce an automation envelope, so this read would decide
                            // nothing for a Save, Checkpoint, Commit or other type. Watch, derived work and public
                            // notifications make their own reads of the Reference.
                            return None
                        else
                            return! currentReferenceAllowsPublicProjection reads repositoryId referenceId correlationId
                    | ReferenceEventType.Revealed _ ->
                        match tryGetRepositoryIdFromMetadata referenceEvent.Metadata, tryGetMetadataGuid "TerminalPromotionReferenceId" referenceEvent.Metadata
                            with
                        | Some repositoryId, Some terminalReferenceId ->
                            return! currentReferenceAllowsPublicProjection reads repositoryId terminalReferenceId correlationId
                        | _ -> return Some false
                    | _ -> return None
                | _ ->
                    match classifyPublicProjectionSource graceEvent with
                    | OwningPromotionSet promotionSetId ->
                        match tryGetProjectionMetadata graceEvent
                              |> Option.bind tryGetRepositoryIdFromMetadata
                            with
                        | Some repositoryId -> return! currentPromotionSetAllowsPublicProjection reads repositoryId promotionSetId correlationId
                        | None -> return None
                    | IndependentArtifact
                    | RepositoryValidation
                    | StandaloneWorkItem -> return Some true
                    | UnestablishedPromotionSet
                    | NotPubliclyProjected -> return None
            }

        /// Resolves try resolve automation branch context data from request or repository state.
        let private tryResolveAutomationBranchContext (graceEvent: GraceEvent) (correlationId: CorrelationId) =
            task {
                match graceEvent with
                | QueueEvent queueEvent ->
                    match queueEvent.Event with
                    | PromotionQueueEventType.PromotionSetEnqueued promotionSetId
                    | PromotionQueueEventType.PromotionSetDequeued promotionSetId ->
                        match tryGetRepositoryIdFromMetadata queueEvent.Metadata with
                        | Some repositoryId ->
                            let! promotionSetContext = getPromotionSetContext repositoryId promotionSetId correlationId

                            match promotionSetContext with
                            | Some (promotionSet, branch) ->
                                return
                                    Some(
                                        repositoryId,
                                        branch.BranchId,
                                        branch.BranchName,
                                        Some promotionSet.PromotionSetId,
                                        Some promotionSet.StepsComputationAttempt
                                    )
                            | None -> return None
                        | None -> return None
                    | _ -> return None
                | PromotionSetEvent promotionSetEvent ->
                    match tryGetPromotionSetEventSourceId promotionSetEvent.Metadata, tryGetRepositoryIdFromMetadata promotionSetEvent.Metadata with
                    | Some promotionSetId, Some repositoryId ->
                        let! promotionSetContext = getPromotionSetContext repositoryId promotionSetId correlationId

                        match promotionSetContext with
                        | Some (promotionSet, branch) ->
                            return
                                Some(
                                    repositoryId,
                                    branch.BranchId,
                                    branch.BranchName,
                                    Some promotionSet.PromotionSetId,
                                    Some promotionSet.StepsComputationAttempt
                                )
                        | None -> return None
                    | _ -> return None
                | ReferenceEvent referenceEvent ->
                    match referenceEvent.Event with
                    | ReferenceEventType.Created (_, _, _, repositoryId, branchId, _, _, _, referenceType, _, links, _) when
                        referenceType = ReferenceType.Promotion
                        ->
                        match tryGetTerminalPromotionSetId links with
                        | Some promotionSetId ->
                            let! branchDto = getBranchDto branchId repositoryId correlationId
                            let! promotionSetContext = getPromotionSetContext repositoryId promotionSetId correlationId

                            let stepsComputationAttempt =
                                promotionSetContext
                                |> Option.map (fun (promotionSet, _) -> promotionSet.StepsComputationAttempt)

                            return Some(repositoryId, branchId, branchDto.BranchName, Some promotionSetId, stepsComputationAttempt)
                        | None -> return None
                    | _ -> return None
                | _ -> return None
            }

        /// Requests the validations of every ValidationSet that matches an event. SignalR clients hear about each
        /// AsyncCallback validation and Synchronous validations are recorded first, so a slow webhook receiver delays
        /// neither. If a webhook's retry can't be queued, the event is delivered again and repeats both; a repeated
        /// Synchronous Pass is saved as another result, which doesn't change whether the requirement is met. `sendWebhook`
        /// then gets each AsyncCallback validation once the PromotionSet's steps have been computed, because
        /// /validation-result/record refuses a result for attempt 0.
        let internal emitValidationRequestedEventsWith
            resolveContext
            readValidationSets
            (sendWebhook: WebhookDispatch.ValidationRequest -> Task<WebhookDispatch.DispatchResult>)
            (hubContext: IHubContext<NotificationHub, IGraceClientConnection>)
            (sourceEnvelope: AutomationEventEnvelope)
            (graceEvent: GraceEvent)
            =
            task {
                let correlationId = sourceEnvelope.CorrelationId
                let webhookRequests = List<WebhookDispatch.ValidationRequest>()

                let! context = resolveContext graceEvent correlationId

                match context with
                | None -> ()
                | Some (repositoryId, branchId, branchName, promotionSetId, stepsComputationAttempt) ->
                    /// Select rules matching both the event and the Branch before retaining a set.
                    let eligible (validationSet: ValidationSetDto) =
                        validationSet.Rules
                        |> List.exists (fun rule ->
                            rule.EventTypes
                            |> List.contains sourceEnvelope.EventType
                            && matchesBranchGlob branchName rule.BranchNameGlob)

                    let! (matchingValidationSets: ValidationSetDto list) = readValidationSets repositoryId eligible correlationId

                    for validationSet in matchingValidationSets do
                        for validation in validationSet.Validations do
                            match validation.ExecutionMode with
                            | ValidationExecutionMode.AsyncCallback ->
                                let payload =
                                    {|
                                        validationSetId = validationSet.ValidationSetId
                                        promotionSetId = promotionSetId
                                        stepsComputationAttempt = stepsComputationAttempt
                                        targetBranchId = branchId
                                        targetBranchName = branchName
                                        validationName = validation.Name
                                        validationVersion = validation.Version
                                        sourceEventType = sourceEnvelope.EventType
                                    |}

                                let validationRequestedEnvelope =
                                    AutomationEventEnvelope.Create
                                        AutomationEventType.ValidationRequested
                                        (getCurrentInstant ())
                                        correlationId
                                        validationSet.OwnerId
                                        validationSet.OrganizationId
                                        validationSet.RepositoryId
                                        $"{validationSet.ValidationSetId}"
                                        (serialize payload)

                                do! emitAutomationEvent hubContext validationRequestedEnvelope

                                match promotionSetId, stepsComputationAttempt with
                                | Some promotionSetId, Some attempt when attempt > 0 ->
                                    let request: WebhookDispatch.ValidationRequest =
                                        {
                                            Scope =
                                                {
                                                    OwnerId = validationSet.OwnerId
                                                    OrganizationId = validationSet.OrganizationId
                                                    RepositoryId = repositoryId
                                                    TargetBranchId = Some branchId
                                                }
                                            TargetBranchName = branchName
                                            PromotionSetId = promotionSetId
                                            StepsComputationAttempt = attempt
                                            ValidationSetId = validationSet.ValidationSetId
                                            ValidationName = validation.Name
                                            ValidationVersion = validation.Version
                                            SourceEventType = sourceEnvelope.EventType
                                            SourceEventTime = sourceEnvelope.EventTime
                                            CorrelationId = correlationId
                                        }

                                    webhookRequests.Add request
                                | _ -> ()
                            | ValidationExecutionMode.Synchronous ->
                                let validationResultId = Guid.NewGuid()
                                let validationResultActorProxy = ValidationResult.CreateActorProxy validationResultId repositoryId correlationId
                                let metadata = EventMetadata.New correlationId GraceSystemUser
                                metadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"
                                metadata.Properties[ "ActorId" ] <- $"{validationResultId}"

                                let validationResultDto =
                                    { ValidationResultDto.Default with
                                        ValidationResultId = validationResultId
                                        OwnerId = validationSet.OwnerId
                                        OrganizationId = validationSet.OrganizationId
                                        RepositoryId = repositoryId
                                        ValidationSetId = Some validationSet.ValidationSetId
                                        PromotionSetId = promotionSetId
                                        StepsComputationAttempt = stepsComputationAttempt
                                        ValidationName = validation.Name
                                        ValidationVersion = validation.Version
                                        Output =
                                            {
                                                Status = ValidationStatus.Pass
                                                Summary = $"Synchronous validation '{validation.Name}' recorded automatically from {sourceEnvelope.EventType}."
                                                ArtifactIds = []
                                            }
                                        OnBehalfOf = [ UserId GraceSystemUser ]
                                        CreatedAt = getCurrentInstant ()
                                    }

                                match! validationResultActorProxy.Handle (ValidationResultCommand.Record validationResultDto) metadata with
                                | Ok _ -> ()
                                | Error graceError ->
                                    log.LogWarning(
                                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed recording synchronous validation result for ValidationSetId {ValidationSetId}. Error: {GraceError}",
                                        getCurrentInstantExtended (),
                                        getMachineName,
                                        correlationId,
                                        validationSet.ValidationSetId,
                                        graceError
                                    )

                    for request in webhookRequests do
                        let! _ = sendWebhook request
                        ()
            }

        /// Requests validations using the current actor state and the saved ValidationSets.
        let private emitValidationRequestedEvents sendWebhook hubContext sourceEnvelope graceEvent =
            emitValidationRequestedEventsWith tryResolveAutomationBranchContext getValidationSets sendWebhook hubContext sourceEnvelope graceEvent

        /// Reads a property the Branch recorded on one of its events.
        let private recordedOn (recordedEvent: Grace.Types.Branch.BranchEvent) name =
            match recordedEvent.Metadata.Properties.TryGetValue name with
            | true, value when not (String.IsNullOrWhiteSpace value) -> value
            | _ ->
                invalidOp $"The Branch {getDiscriminatedUnionCaseName recordedEvent.Event} event {recordedEvent.Metadata.CorrelationId} doesn't record {name}."

        /// Tell only current readers of the changed Branch to refresh. The parent is resolved by Watch through GetParentBranch.
        let internal notifyParentBranchUpdated
            (hubContext: IHubContext<NotificationHub, IGraceClientConnection>)
            (services: IServiceProvider)
            (loadBranch: BranchId -> RepositoryId -> CorrelationId -> Task<Branch.BranchDto>)
            (branchEvent: Grace.Types.Branch.BranchEvent)
            =
            task {
                let repositoryId = Guid.Parse(recordedOn branchEvent (nameof RepositoryId))
                let branchId = Guid.Parse(recordedOn branchEvent (nameof BranchId))
                let registered = currentBranchRecipients repositoryId branchId

                if registered.Length > 0 then
                    let correlationId = branchEvent.Metadata.CorrelationId
                    let! branch = loadBranch branchId repositoryId correlationId
                    let evaluator = services.GetService<IGracePermissionEvaluator>()
                    let permitted = ResizeArray<string * int64>()

                    if branch.DeletedAt.IsNone then
                        for connectionId, principal, generation in registered do
                            match! checkCurrentBranchSubscription services evaluator principal correlationId repositoryId branchId branch with
                            | Permitted -> permitted.Add((connectionId, generation))
                            | _ -> ()

                    let recipients = currentBranchRecipientsStillRegistered repositoryId branchId (permitted.ToArray())

                    if recipients.Length > 0 then
                        do!
                            hubContext
                                .Clients
                                .Clients(recipients)
                                .NotifyParentBranchUpdated(repositoryId, branchId)
            }

        /// Brings a Branch's References in line with the Branch's current delete-related history when Service Bus delivers
        /// its LogicalDeleted or Undeleted event (#1405). Each Reference delete and undelete reuses the CorrelationId of
        /// the Branch event it carries out, and the Reference refuses a CorrelationId it already stored, so a late or
        /// duplicate delivery repeats nothing.
        ///
        /// - While the Branch is deleted, its current delete deletes every live Reference it hasn't already deleted, and
        ///   deletes again every Reference an undone delete of this Branch deleted, first storing the undelete that undid
        ///   it, so that Reference's retention starts with the current delete and a stale restore can't undo it.
        /// - While the Branch is live, every Reference whose latest delete is an undone delete of this Branch is restored
        ///   with the undelete that undid it. A Reference deleted on its own keeps its own delete.
        /// - Once the Branch is erased, a LogicalDeleted event deletes the live References with what the event carries,
        ///   and an Undeleted event restores nothing.
        ///
        /// A Reference left out of line, or a Branch deleted or undeleted during the delivery, fails it, so Service Bus
        /// redelivers it and the redelivery reads the Branch again.
        let internal reconcileReferencesOfBranch (branchEvent: Grace.Types.Branch.BranchEvent) =
            task {
                match branchEvent.Event with
                | Grace.Types.Branch.BranchEventType.LogicalDeleted _
                | Grace.Types.Branch.BranchEventType.Undeleted ->
                    let correlationId = branchEvent.Metadata.CorrelationId

                    let repositoryId = Guid.Parse(recordedOn branchEvent (nameof RepositoryId))
                    let branchId = Guid.Parse(recordedOn branchEvent (nameof BranchId))

                    /// Reads whether the Branch is stored, and its LogicalDeleted and Undeleted events in order.
                    let readBranchHistory () =
                        task {
                            let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId
                            let! events = branchActorProxy.GetEvents correlationId

                            let deletionEvents =
                                events
                                |> Seq.filter (fun stored ->
                                    match stored.Event with
                                    | Grace.Types.Branch.BranchEventType.LogicalDeleted _
                                    | Grace.Types.Branch.BranchEventType.Undeleted -> true
                                    | _ -> false)
                                |> Seq.toArray

                            return events.Count > 0, deletionEvents
                        }

                    let! branchIsStored, deletionEvents = readBranchHistory ()
                    let undoneBy, currentDeletes = Grace.Actors.Types.ReferenceCascade.deletionHistory deletionEvents

                    // The delete the References follow: the Branch's current one, or, once the Branch is erased, the
                    // delivered one.
                    let deletion =
                        if branchIsStored then
                            List.tryLast currentDeletes
                        else
                            match branchEvent.Event with
                            | Grace.Types.Branch.BranchEventType.LogicalDeleted _ -> Some branchEvent
                            | _ -> None

                    let! histories = getReferenceHistories repositoryId branchId correlationId
                    let steps = Grace.Actors.Types.ReferenceCascade.plan deletion undoneBy histories

                    let failedReferenceIds = System.Collections.Concurrent.ConcurrentBag<ReferenceId>()

                    do!
                        Parallel.ForEachAsync(
                            steps,
                            Constants.ParallelOptions,
                            (fun (referenceId, step) _ ->
                                ValueTask(
                                    task {
                                        let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId

                                        /// Sends one command with the Branch event's CorrelationId and the given metadata
                                        /// properties, and reports whether the Reference reads as `shouldBeDeleted`
                                        /// afterward. A listing that hasn't caught up shows a step this cascade already
                                        /// took, and the Reference refuses its CorrelationId again.
                                        let send command (stepCorrelationId: CorrelationId) (properties: (string * string) list) shouldBeDeleted =
                                            task {
                                                let metadata = EventMetadata.New stepCorrelationId GraceSystemUser
                                                metadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"

                                                for name, value in properties do
                                                    metadata.Properties[ name ] <- value

                                                match! referenceActorProxy.Handle command metadata with
                                                | Ok _ -> return true
                                                | Error error ->
                                                    let! deleted = referenceActorProxy.IsDeleted correlationId

                                                    if deleted <> shouldBeDeleted then
                                                        log.LogWarning(
                                                            "{CurrentInstant}: CorrelationId: {CorrelationId}; Reference {ReferenceId} of branch {BranchId} wasn't brought in line with the branch: {Error}",
                                                            getCurrentInstantExtended (),
                                                            correlationId,
                                                            referenceId,
                                                            branchId,
                                                            error
                                                        )

                                                    return deleted = shouldBeDeleted
                                            }

                                        /// Deletes the Reference with the given Branch LogicalDeleted event. A resend of that
                                        /// same delete from the Branch's physical-deletion reminder carries the delete's own
                                        /// time, and the Reference's retention counts from it (#1405, decision 13A).
                                        let deleteWith (deletion: Grace.Types.Branch.BranchEvent) =
                                            let retentionStart =
                                                match branchEvent.Metadata.Properties.TryGetValue Grace.Actors.Types.ReferenceCascade.RetentionStartsAt with
                                                | true, value when branchEvent.Metadata.CorrelationId = deletion.Metadata.CorrelationId ->
                                                    [
                                                        Grace.Actors.Types.ReferenceCascade.RetentionStartsAt, value
                                                    ]
                                                | _ -> []

                                            send
                                                (ReferenceCommand.DeleteLogical(true, $"Branch {recordedOn deletion (nameof BranchName)} is being deleted."))
                                                deletion.Metadata.CorrelationId
                                                ([
                                                    "RepositoryLogicalDeleteDays", recordedOn deletion "RepositoryLogicalDeleteDays"
                                                 ]
                                                 @ retentionStart)
                                                true

                                        let! inLine =
                                            match step with
                                            | Grace.Actors.Types.ReferenceCascade.DeleteWith deletion -> deleteWith deletion
                                            | Grace.Actors.Types.ReferenceCascade.RestoreWith undeleteCorrelationId ->
                                                send ReferenceCommand.Undelete undeleteCorrelationId [] false
                                            | Grace.Actors.Types.ReferenceCascade.RedeleteWith (undeleteCorrelationId, deletion) ->
                                                task {
                                                    match! send ReferenceCommand.Undelete undeleteCorrelationId [] false with
                                                    | true -> return! deleteWith deletion
                                                    | false -> return false
                                                }

                                        if not inLine then failedReferenceIds.Add referenceId
                                    }
                                    :> Task
                                ))
                        )

                    if not failedReferenceIds.IsEmpty then
                        invalidOp
                            $"References {String.Join(',', failedReferenceIds)} of branch {branchId} weren't brought in line with it; the event is redelivered."

                    // A delete or undelete stored during this delivery may have been carried out before this delivery's
                    // own steps, so the References are read again on redelivery.
                    let! _, deletionEventsAfter = readBranchHistory ()

                    if deletionEventsAfter.Length
                       <> deletionEvents.Length then
                        invalidOp $"Branch {branchId} was deleted or undeleted while its References were brought in line; the event is redelivered."
                | _ -> ()
            }
            :> Task

        /// Makes a revealed Branch's earlier References Public when Service Bus delivers a Branch Reveal that asked for its
        /// existing References (#1521). The saved event's Timestamp is the cutoff, and its Principal is recorded as the one
        /// who revealed each Reference. BranchRevealHistory decides which References are eligible. The Branch event is the
        /// only notification.
        ///
        /// - The References are listed once. One that the listing doesn't show yet may stay Private.
        /// - It never reads the Repository's visibility. If the Repository becomes Private, this job still finishes, and the
        ///   Repository's own job may overlap it.
        /// - A delivery that leaves an eligible Reference Private fails, so Service Bus redelivers it. The redelivery compares
        ///   with the same saved timestamp, so it never reveals later private work.
        let private revealReferences operationId (branchReveal: Grace.Types.Branch.BranchEvent) =
            task {
                let correlationId = branchReveal.Metadata.CorrelationId
                let repositoryId = Guid.Parse(recordedOn branchReveal (nameof RepositoryId))
                let branchId = Guid.Parse(recordedOn branchReveal (nameof BranchId))
                let! histories = getReferenceHistories repositoryId branchId correlationId

                let eligibleReferenceIds =
                    histories
                    |> Array.choose (Grace.Actors.Types.BranchRevealHistory.tryGetEligibleReferenceId branchReveal.Metadata.Timestamp)

                let failedReferenceIds = System.Collections.Concurrent.ConcurrentBag<ReferenceId>()

                do!
                    Parallel.ForEachAsync(
                        eligibleReferenceIds,
                        Constants.ParallelOptions,
                        (fun referenceId _ ->
                            ValueTask(
                                task {
                                    // One Reference that can't be written doesn't keep the others Private.
                                    try
                                        let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId
                                        let metadata = EventMetadata.New correlationId branchReveal.Metadata.Principal
                                        metadata.Properties[ nameof RepositoryId ] <- $"{repositoryId}"

                                        // The same operation on every redelivery, so a Reference already revealed by it isn't
                                        // revealed again.
                                        let command = ReferenceCommand.RevealWithBranch($"branch-reveal-{operationId}", "Revealed with its Branch.")

                                        match! referenceActorProxy.Handle command metadata with
                                        | Ok _ -> ()
                                        | Error error ->
                                            // Since it was listed, the Reference may have been revealed, deleted or erased.
                                            let! referenceDto = referenceActorProxy.Get correlationId

                                            if referenceDto.ReferenceId <> ReferenceId.Empty
                                               && referenceDto.DeletedAt.IsNone
                                               && referenceDto.Visibility = ResourceVisibility.Private then
                                                invalidOp $"{error}"
                                    with
                                    | ex ->
                                        log.LogWarning(
                                            ex,
                                            "{CurrentInstant}: CorrelationId: {CorrelationId}; Reference {ReferenceId} of branch {BranchId} wasn't revealed with its branch.",
                                            getCurrentInstantExtended (),
                                            correlationId,
                                            referenceId,
                                            branchId
                                        )

                                        failedReferenceIds.Add referenceId
                                }
                                :> Task
                            ))
                    )

                // An active Branch holds copies of its latest References, so its next read rebuilds them.
                do!
                    (Branch.CreateActorProxy branchId repositoryId correlationId)
                        .MarkForRecompute correlationId

                if not failedReferenceIds.IsEmpty then
                    invalidOp $"References {String.Join(',', failedReferenceIds)} of branch {branchId} weren't revealed with it; the event is redelivered."
            }
            :> Task

        /// Finishes the Public copy a default Branch Reveal promised when Service Bus delivers its event, so it exists even if
        /// the request was interrupted and nobody repeats it (#1521). The event names the Reference to copy, so work saved
        /// since is never copied. A delivery that can't finish fails, so Service Bus redelivers it. When the source was
        /// deleted or has expired, a redelivery can't help, so the delivery finishes without a copy.
        let private finishRevealCopy operationId sourceReferenceId (branchReveal: Grace.Types.Branch.BranchEvent) =
            task {
                let correlationId = branchReveal.Metadata.CorrelationId
                let repositoryId = Guid.Parse(recordedOn branchReveal (nameof RepositoryId))
                let branchId = Guid.Parse(recordedOn branchReveal (nameof BranchId))

                match! Grace.Actors.Branch.ensureRevealCopy repositoryId branchId operationId sourceReferenceId branchReveal with
                | Ok (Some _) ->
                    // An active Branch may not know the copy yet, so its next read rebuilds its latest References.
                    do!
                        (Branch.CreateActorProxy branchId repositoryId correlationId)
                            .MarkForRecompute correlationId
                | Ok None ->
                    log.LogWarning(
                        "{CurrentInstant}: CorrelationId: {CorrelationId}; Branch {BranchId} was revealed without a Public Reference, because the Reference to copy was deleted or has expired.",
                        getCurrentInstantExtended (),
                        correlationId,
                        branchId
                    )
                | Error error -> invalidOp $"The Public Reference of revealed branch {branchId} isn't finished; the event is redelivered. {error}"
            }
            :> Task

        let hubContext = lazy (serviceProvider.GetService<IHubContext<NotificationHub, IGraceClientConnection>>())

        //let private getHubContextOld () =
        //    if isNull hubContext then
        //        if isNull serviceProvider then
        //            log.LogWarning("NotificationHub context requested before the service provider was initialized.")
        //        else
        //            hubContext <- serviceProvider.GetService<IHubContext<NotificationHub, IGraceClientConnection>>()

        //            if isNull hubContext then
        //                log.LogWarning("NotificationHub context could not be resolved from the service provider.")

        //    hubContext

        //let private getHubContext () =
        //    if isNull hubContext then
        //        hubContext <- serviceProvider.GetService<IHubContext<NotificationHub, IGraceClientConnection>>()

        //        if isNull hubContext then
        //            log.LogWarning("NotificationHub context could not be resolved from the service provider.")

        //    hubContext

        /// Main processing for asynchronous event notifications received from the pub-sub system.
        let handleEvent (graceEvent: GraceEvent) =
            task {
                let hubContext = hubContext.Value

                match graceEvent with
                | BranchEvent branchEvent ->
                    let correlationId = branchEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received BranchEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )

                    do! reconcileReferencesOfBranch branchEvent

                    match branchEvent.Event with
                    | Grace.Types.Branch.BranchEventType.ParentBranchUpdated _ ->
                        do! notifyParentBranchUpdated hubContext serviceProvider getBranchDto branchEvent
                    | Grace.Types.Branch.BranchEventType.Revealed (operationId, true, _) -> do! revealReferences operationId branchEvent
                    | Grace.Types.Branch.BranchEventType.Revealed (operationId, false, Some sourceReferenceId) ->
                        do! finishRevealCopy operationId sourceReferenceId branchEvent
                    | _ -> ()
                | DirectoryVersionEvent directoryVersionEvent ->
                    let correlationId = directoryVersionEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received DirectoryVersionEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | OrganizationEvent organizationEvent ->
                    let correlationId = organizationEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received OrganizationEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | OwnerEvent ownerEvent ->
                    let correlationId = ownerEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received OwnerEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ReferenceEvent referenceEvent ->
                    let correlationId = referenceEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ReferenceEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )

                    do! ManifestContributionAccounting.handleReferenceEvent referenceEvent

                    match referenceEvent.Event with
                    | ReferenceEventType.Created (referenceId,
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
                                                  _) ->
                        let! currentReferenceDto = getReferenceDto referenceId repositoryId correlationId
                        let currentReferenceProjection = referenceProjectionOf currentReferenceDto
                        let referenceAllowsPublicNotification = shouldNotifyReferenceCreatedProjection referenceEvent.Metadata currentReferenceProjection

                        if shouldRecordDerivedReferenceCreatedProjection referenceEvent.Metadata currentReferenceProjection then
                            do! DerivedComputation.handleReferenceEvent referenceEvent

                        /// Emits the same-branch notification after Reference replay and branch recomputation complete.
                        let emitCurrentBranchReference (branchDto: Branch.BranchDto) =
                            task {
                                // Re-read just before delivery: branch recomputation and diffs run after the first read.
                                let! liveReferenceDto =
                                    if shouldNotifyCurrentBranchReference referenceType then
                                        getReferenceDto referenceId repositoryId correlationId
                                    else
                                        Task.FromResult ReferenceDto.Default

                                if shouldNotifyCurrentBranchReference referenceType
                                   && currentBranchReferenceIsLive liveReferenceDto then
                                    let payload =
                                        createCurrentBranchReferenceNotification
                                            referenceId
                                            ownerId
                                            organizationId
                                            repositoryId
                                            branchId
                                            branchDto.BranchName
                                            directoryId
                                            sha256Hash
                                            blake3Hash
                                            referenceType
                                            referenceText
                                            correlationId

                                    if isNull hubContext then
                                        log.LogWarning("No SignalR hub context available; cannot notify current branch clients of reference.")
                                    else
                                        let! _ = deliverCurrentBranchReference hubContext serviceProvider correlationId branchDto liveReferenceDto payload
                                        ()
                            }

                        match referenceType with
                        | ReferenceType.Promotion ->
                            let isTerminalPromotion =
                                links
                                |> Seq.exists (fun link ->
                                    match link with
                                    | ReferenceLinkType.PromotionSetTerminal _ -> true
                                    | _ -> false)

                            if isTerminalPromotion then
                                do!
                                    triggerQueuedPromotionSetRecompute
                                        repositoryId
                                        branchId
                                        $"Target branch advanced to terminal promotion {referenceId}."
                                        correlationId

                            do!
                                preparePromotionDiff
                                    (fun id -> getReferenceDto id repositoryId correlationId)
                                    (fun before after -> diffTwoDirectoryVersions before after repositoryId correlationId)
                                    directoryId
                                    links

                        | ReferenceType.Commit ->
                            let! branchDto = getBranchDto branchId repositoryId correlationId

                            let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId
                            let! exists = directoryVersionActorProxy.Exists correlationId

                            if exists then
                                // Create the zip file for this directory version.
                                do! warmCommitZip directoryId (directoryVersionActorProxy.GetZipFileUri correlationId)

                                // Create the diff between the new commit and the previous commit.
                                let! latestTwoCommits = getCommits repositoryId branchId 2 correlationId

                                if latestTwoCommits.Length = 2 then
                                    do!
                                        diffTwoDirectoryVersions
                                            latestTwoCommits[0].DirectoryId
                                            latestTwoCommits[1].DirectoryId
                                            branchDto.RepositoryId
                                            correlationId

                            do! emitCurrentBranchReference branchDto

                            if branchDto.ParentBranchId
                               <> Constants.DefaultParentBranchId then
                                // Create the diff between the commit and the parent branch's most recent promotion.
                                if exists then
                                    match! getLatestPromotion branchDto.RepositoryId branchDto.ParentBranchId with
                                    | Some latestPromotion ->
                                        do! diffTwoDirectoryVersions directoryId latestPromotion.DirectoryId branchDto.RepositoryId correlationId
                                    | None -> ()

                                let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId

                                if referenceAllowsPublicNotification
                                   && not <| isNull hubContext then
                                    do!
                                        hubContext
                                            .Clients
                                            .Group(parentBranchGroupKey branchDto.ParentBranchId)
                                            .NotifyOnCommit(branchDto.BranchName, parentBranchDto.BranchName, parentBranchDto.ParentBranchId, referenceId)
                                elif isNull hubContext then
                                    log.LogWarning("No SignalR hub context available; cannot notify clients of commit.")
                        | ReferenceType.Checkpoint ->
                            let! branchDto = getBranchDto branchId repositoryId correlationId

                            // Create the diff between the two most recent checkpoints.
                            let! checkpoints = getCheckpoints repositoryId branchId 2 correlationId

                            if checkpoints.Length = 2 then
                                do! diffTwoDirectoryVersions checkpoints[0].DirectoryId checkpoints[1].DirectoryId branchDto.RepositoryId correlationId

                            // Create a diff between the checkpoint and the most recent commit.
                            match! getLatestCommit repositoryId branchId with
                            | Some latestCommit -> do! diffTwoDirectoryVersions directoryId latestCommit.DirectoryId branchDto.RepositoryId correlationId
                            | None -> ()

                            do! emitCurrentBranchReference branchDto

                            if branchDto.ParentBranchId
                               <> Constants.DefaultParentBranchId then
                                let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId

                                if referenceAllowsPublicNotification
                                   && not <| isNull hubContext then
                                    do!
                                        hubContext
                                            .Clients
                                            .Group(parentBranchGroupKey branchDto.ParentBranchId)
                                            .NotifyOnCheckpoint(branchDto.BranchName, parentBranchDto.BranchName, parentBranchDto.ParentBranchId, referenceId)

                        | ReferenceType.Save ->
                            let! branchDto = getBranchDto branchId repositoryId correlationId

                            // Create the diff between the new save and the previous save.
                            let! latestTwoSaves = getSaves branchDto.RepositoryId branchId 2 correlationId

                            if latestTwoSaves.Length = 2 then
                                do! diffTwoDirectoryVersions latestTwoSaves[0].DirectoryId latestTwoSaves[1].DirectoryId branchDto.RepositoryId correlationId

                            // Create the diff between the new save and the most recent commit.
                            let mutable latestCommit = Reference.ReferenceDto.Default

                            match! getLatestCommit branchDto.RepositoryId branchDto.BranchId with
                            | Some latest ->
                                latestCommit <- latest

                                do! diffTwoDirectoryVersions latestCommit.DirectoryId directoryId branchDto.RepositoryId correlationId
                            | None -> ()

                            // Create the diff between the new save and the most recent checkpoint,
                            //   if the checkpoint is newer than the most recent commit.
                            match! getLatestCheckpoint branchDto.RepositoryId branchDto.BranchId with
                            | Some latestCheckpoint ->
                                if latestCheckpoint.CreatedAt > latestCommit.CreatedAt then
                                    do! diffTwoDirectoryVersions latestCheckpoint.DirectoryId directoryId branchDto.RepositoryId correlationId
                            | None -> ()

                            do! emitCurrentBranchReference branchDto

                            if branchDto.ParentBranchId
                               <> Constants.DefaultParentBranchId then
                                let! parentBranchDto = getBranchDto branchDto.ParentBranchId repositoryId correlationId

                                if referenceAllowsPublicNotification
                                   && not <| isNull hubContext then
                                    do!
                                        hubContext
                                            .Clients
                                            .Group(parentBranchGroupKey branchDto.ParentBranchId)
                                            .NotifyOnSave(branchDto.BranchName, parentBranchDto.BranchName, parentBranchDto.ParentBranchId, referenceId)
                                elif isNull hubContext then
                                    log.LogWarning("No SignalR hub context available; cannot notify clients of save.")

                        | ReferenceType.Tag
                        | ReferenceType.Rebase
                        | ReferenceType.External -> ()

                        if referenceAllowsPublicNotification then
                            do!
                                hubContext
                                    .Clients
                                    .Group(repositoryGroupKey repositoryId)
                                    .NotifyRepository(repositoryId, referenceId)
                    | _ -> ()
                | RepositoryEvent repositoryEvent ->
                    let correlationId = repositoryEvent.Metadata.CorrelationId

                    logToConsole
                        $"Received RepositoryEvent: {getDiscriminatedUnionFullName repositoryEvent.Event} {Environment.NewLine}{repositoryEvent.Metadata}"
                | PolicyEvent policyEvent ->
                    let correlationId = policyEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received PolicyEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )

                    do! DerivedComputation.handlePolicyEvent policyEvent
                | WorkItemEvent workItemEvent ->
                    let correlationId = workItemEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received WorkItemEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ReviewEvent reviewEvent ->
                    let correlationId = reviewEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ReviewEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | QueueEvent queueEvent ->
                    let correlationId = queueEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received QueueEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )

                    match queueEvent.Event with
                    | Grace.Types.Queue.PromotionQueueEventType.PromotionSetEnqueued promotionSetId ->
                        match tryGetRepositoryIdFromMetadata queueEvent.Metadata with
                        | Some repositoryId -> do! triggerPromotionSetRecompute repositoryId promotionSetId "PromotionSet enqueued." correlationId
                        | None -> ()
                    | _ -> ()
                | PromotionSetEvent promotionSetEvent ->
                    let correlationId = promotionSetEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received PromotionSetEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ValidationSetEvent validationSetEvent ->
                    let correlationId = validationSetEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ValidationSetEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ValidationResultEvent validationResultEvent ->
                    let correlationId = validationResultEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ValidationResultEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ArtifactEvent artifactEvent ->
                    let correlationId = artifactEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ArtifactEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | ApprovalRequestEvent approvalRequestEvent ->
                    let correlationId = approvalRequestEvent.Metadata.CorrelationId

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; Received ApprovalRequestEvent notification.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId
                    )
                | LibraryContentAvailableEvent payload ->
                    if not (isNull hubContext) then
                        let! _ = notifyLibraryContentAvailableClients hubContext payload
                        ()

                let! currentProjectionAllows =
                    currentSourceAllowsPublicProjectionWith WebhookDispatch.actorSourceReads graceEvent (getProjectionCorrelationId graceEvent)

                match EventingPublisher.tryCreateEnvelopeWithCurrentVisibility currentProjectionAllows graceEvent with
                | Some envelope ->
                    // Read before notifying clients. A failed read fails this event, and its retry would notify them again.
                    let! webhookRules =
                        WebhookDispatch.readRulesForEvent
                            WebhookCommon.readSavedRules
                            currentProjectionAllows
                            (getProjectionCorrelationId graceEvent)
                            graceEvent

                    // The terminal Reference supplies Watch's PromotionSetApplied payload. Keep Applied for webhook dispatch and validation.
                    match graceEvent with
                    | PromotionSetEvent { Event = PromotionSet.PromotionSetEventType.Applied _ } -> ()
                    | _ -> do! emitAutomationEvent hubContext envelope

                    let configuration = serviceProvider.GetRequiredService<IConfiguration>()
                    let hostEnvironment = serviceProvider.GetService<IHostEnvironment>()
                    use transport = new WebhookDispatch.HttpOutboundWebhookTransport(configuration, hostEnvironment)

                    let retries =
                        serviceProvider
                            .GetRequiredService<WebhookDispatch.RetryTopicConnection>()
                            .Retries

                    let! _ =
                        WebhookDispatch.dispatchCommittedEventAsyncWithCurrentVisibility
                            retries
                            log
                            configuration
                            hostEnvironment
                            (transport :> WebhookDispatch.IOutboundWebhookTransport)
                            WebhookDispatch.recheckDeliverySourceAsync
                            currentProjectionAllows
                            webhookRules
                            graceEvent
                            CancellationToken.None

                    if envelope.EventType = AutomationEventType.PromotionSetStepsUpdated then
                        let recomputeSucceededEnvelope =
                            { envelope with
                                EventId = Guid.NewGuid()
                                EventType = AutomationEventType.PromotionSetRecomputeSucceeded
                                EventTime = getCurrentInstant ()
                            }

                        do! emitAutomationEvent hubContext recomputeSucceededEnvelope

                    /// Sends one validation request to the rules already read for this event.
                    let sendValidationRequest request =
                        WebhookDispatch.dispatchValidationRequestAsync
                            retries
                            log
                            configuration
                            hostEnvironment
                            (transport :> WebhookDispatch.IOutboundWebhookTransport)
                            WebhookDispatch.recheckDeliverySourceAsync
                            webhookRules
                            request
                            CancellationToken.None

                    do! emitValidationRequestedEvents sendValidationRequest hubContext envelope graceEvent
                | None -> ()

            //return! setStatusCode StatusCodes.Status204NoContent next context
            }

        /// Represents grace event subscription service used by Grace Server APIs and background services.
        type GraceEventSubscriptionService(loggerFactory: ILoggerFactory) =
            let subscriptionLog = loggerFactory.CreateLogger("Notification.Server.Subscription")
            let mutable client: ServiceBusClient option = None
            let mutable processor: ServiceBusProcessor option = None

            /// Coordinates handle processor error processing for Grace Server.
            let handleProcessorError (args: ProcessErrorEventArgs) =
                handleProcessorErrorWith subscriptionLog args.Exception args.ErrorSource args.EntityPath args.FullyQualifiedNamespace args.Identifier

            /// Coordinates process grace event processing for Grace Server.
            let processGraceEvent (args: ProcessMessageEventArgs) =
                task {
                    /// Parses one body without exposing payload or serializer diagnostics to settlement evidence.
                    let parse (body: BinaryData) =
                        try
                            use bodyStream = body.ToStream()
                            let graceEvent = JsonSerializer.Deserialize<GraceEvent>(bodyStream, options = Constants.JsonSerializerOptions)

                            if isNull (box graceEvent) then
                                Error "GraceEvent JSON must not be null."
                            else
                                Ok graceEvent
                        with
                        | :? JsonException -> Error "The message body is not valid GraceEvent JSON."
                        | :? NotSupportedException -> Error "The message body is not a supported GraceEvent."

                    let dependencies =
                        {
                            Parse = parse
                            Handle =
                                fun graceEvent cancellationToken ->
                                    task {
                                        try
                                            cancellationToken.ThrowIfCancellationRequested()
                                            do! handleEvent graceEvent
                                        with
                                        | :? OperationCanceledException as ex -> return raise ex
                                        | ex ->
                                            subscriptionLog.LogError(
                                                ex,
                                                "GraceEvent handler failed for message {MessageId} (CorrelationId: {CorrelationId}); abandoning for broker retry.",
                                                args.Message.MessageId,
                                                args.Message.CorrelationId
                                            )

                                            return raise ex
                                    }
                                    :> Task
                            Complete = fun cancellationToken -> args.CompleteMessageAsync(args.Message, cancellationToken)
                            Abandon = fun cancellationToken -> args.AbandonMessageAsync(args.Message, cancellationToken = cancellationToken)
                            DeadLetter =
                                fun reason description cancellationToken -> args.DeadLetterMessageAsync(args.Message, reason, description, cancellationToken)
                        }

                    let metadata =
                        { MessageId = args.Message.MessageId; CorrelationId = args.Message.CorrelationId; DeliveryCount = args.Message.DeliveryCount }

                    do!
                        runProcessorMessageCallbackWith subscriptionLog metadata (fun () ->
                            processGraceEventWith dependencies metadata args.Message.Body args.CancellationToken)
                }

            /// Implements start azure service bus processor for the server request pipeline.
            let startAzureServiceBusProcessor (settings: AzureServiceBusPubSubSettings) (cancellationToken: CancellationToken) =
                task {
                    if processor.IsSome then
                        subscriptionLog.LogDebug("Grace pub-sub listener already running; skipping duplicate startup.")
                    else
                        let mutable ready = false

                        while not ready
                              && not cancellationToken.IsCancellationRequested do
                            try
                                let serviceBusClient =
                                    if settings.UseManagedIdentity then
                                        let fullyQualifiedNamespace =
                                            if not (String.IsNullOrWhiteSpace settings.FullyQualifiedNamespace) then
                                                settings.FullyQualifiedNamespace
                                            else
                                                AzureEnvironment.tryGetServiceBusFullyQualifiedNamespace ()
                                                |> Option.defaultWith (fun () ->
                                                    invalidOp "Azure Service Bus namespace must be configured when using a managed identity.")

                                        ServiceBusClient(fullyQualifiedNamespace, defaultAzureCredential.Value)
                                    else
                                        ServiceBusClient(settings.ConnectionString)

                                let serviceBusProcessorOptions =
                                    ServiceBusProcessorOptions(
                                        AutoCompleteMessages = false,
                                        MaxConcurrentCalls = 4,
                                        PrefetchCount = 16,
                                        Identifier = Environment.MachineName
                                    )

                                let serviceBusProcessor =
                                    serviceBusClient.CreateProcessor(settings.TopicName, settings.SubscriptionName, serviceBusProcessorOptions)

                                serviceBusProcessor.add_ProcessMessageAsync (Func<ProcessMessageEventArgs, Task>(fun args -> processGraceEvent args))
                                serviceBusProcessor.add_ProcessErrorAsync (Func<ProcessErrorEventArgs, Task>(fun args -> handleProcessorError args))

                                do! serviceBusProcessor.StartProcessingAsync(cancellationToken)

                                client <- Some serviceBusClient
                                processor <- Some serviceBusProcessor

                                subscriptionLog.LogInformation(
                                    "Started Grace pub-sub listener for topic {TopicName} / subscription {SubscriptionName}.",
                                    settings.TopicName,
                                    settings.SubscriptionName
                                )

                                ready <- true
                            with
                            | ex ->
                                subscriptionLog.LogWarning(ex, "Azure Service Bus not ready; pausing for five seconds to retry.")
                                do! Task.Delay(TimeSpan.FromSeconds(5.0), cancellationToken)
                }

            /// Implements stop azure service bus processor for the server request pipeline.
            let stopAzureServiceBusProcessor cancellationToken =
                task {
                    match processor with
                    | Some proc ->
                        try
                            do! proc.StopProcessingAsync(cancellationToken)
                        with
                        | ex -> subscriptionLog.LogWarning(ex, "Grace pub-sub processor stop failed; continuing with Dispose().")

                        do! proc.DisposeAsync()
                        processor <- None
                    | None -> ()

                    match client with
                    | Some clientInstance ->
                        do! clientInstance.DisposeAsync()
                        client <- None
                    | None -> ()
                }

            /// Implements start subscriber for the server request pipeline.
            let startSubscriber (cancellationToken: CancellationToken) : Task =
                match pubSubSettings with
                | { System = GracePubSubSystem.AzureServiceBus; AzureServiceBus = Some settings } -> startAzureServiceBusProcessor settings cancellationToken
                | { System = GracePubSubSystem.AzureServiceBus; AzureServiceBus = None } ->
                    subscriptionLog.LogWarning("Azure Service Bus pub-sub selected but settings were missing; skipping notification subscriber startup.")

                    Task.CompletedTask
                | { System = GracePubSubSystem.UnknownPubSubProvider } ->
                    subscriptionLog.LogInformation("Grace pub-sub disabled; notification subscriber will not start.")
                    Task.CompletedTask
                | otherSettings ->
                    subscriptionLog.LogWarning("Grace pub-sub system {System} is not supported for the notification subscriber.", otherSettings.System)

                    Task.CompletedTask

            interface IHostedService with
                /// Starts the Service Bus notification listener hosted by the server.
                member _.StartAsync(cancellationToken: CancellationToken) = startSubscriber cancellationToken

                /// Stops the Service Bus notification listener during host shutdown.
                member _.StopAsync(cancellationToken: CancellationToken) = task { do! stopAzureServiceBusProcessor cancellationToken }
