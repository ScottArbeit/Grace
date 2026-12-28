namespace Grace.Server.Security

open Giraffe
open Grace.Server.ApplicationContext
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open System
open System.Threading
open System.Threading.Tasks

/// Contains Grace Server authorization middleware behavior and supporting helpers.
module AuthorizationMiddleware =

    let private log = loggerFactory.CreateLogger("AuthorizationMiddleware.Server")

    let private includeReason = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1"

    /// Handles the Grace Server forbidden request.
    let private forbidden (reason: string) : HttpHandler =
        let message =
            if
                includeReason
                && not (String.IsNullOrWhiteSpace reason)
            then
                reason
            else
                "Forbidden."

        setStatusCode StatusCodes.Status403Forbidden
        >=> text message

    /// Answers a denied permission check through `DenialAnswer.decide`: 403 for an entity the caller can see, and the
    /// not-found answer a missing entity gets for one the caller can't see (#1117). Every route guard below denies here.
    let private answerDenial (visibility: EntityVisibility) (reason: string) : HttpHandler =
        match DenialAnswer.decide visibility reason with
        | DenialAnswer.Forbidden reason -> forbidden reason
        | DenialAnswer.NotFound -> fun _ context -> EntityNotFound.respond context

    /// Formats resource for structured logs or responses.
    let private formatResource (resource: Resource) =
        match resource with
        | Resource.System -> "System"
        | Resource.Owner ownerId -> $"Owner:{ownerId}"
        | Resource.Organization (ownerId, organizationId) -> $"Organization:{ownerId}/{organizationId}"
        | Resource.Repository (ownerId, organizationId, repositoryId) -> $"Repository:{ownerId}/{organizationId}/{repositoryId}"
        | Resource.Branch (ownerId, organizationId, repositoryId, branchId) -> $"Branch:{ownerId}/{organizationId}/{repositoryId}/{branchId}"
        | Resource.Path (ownerId, organizationId, repositoryId, relativePath) -> $"Path:{ownerId}/{organizationId}/{repositoryId}:{relativePath}"

    /// Formats resource summary for structured logs or responses.
    let private formatResourceSummary (resources: Resource list) =
        match resources with
        | [] -> "None"
        | head :: tail ->
            let headText = formatResource head
            if tail.IsEmpty then headText else $"{headText} (+{tail.Length} more)"

    /// Formats principal for structured logs or responses.
    let private formatPrincipal (principal: Principal) = $"{principal.PrincipalType}:{principal.PrincipalId}"

    /// Formats principals for structured logs or responses.
    let private formatPrincipals (principals: Principal list) =
        match principals with
        | [] -> "None"
        | _ ->
            principals
            |> List.map formatPrincipal
            |> String.concat ", "

    /// Formats operation summary for structured logs or responses.
    let private formatOperationSummary (operations: Operation list) =
        match operations with
        | [] -> "None"
        | [ operation ] -> $"{operation}"
        | _ ->
            operations
            |> List.map (fun operation -> $"{operation}")
            |> String.concat " OR "

    /// Gets try get identity name data needed by the server flow.
    let private tryGetIdentityName (context: HttpContext) =
        let identity = context.User.Identity

        if isNull identity
           || String.IsNullOrWhiteSpace identity.Name then
            None
        else
            Some identity.Name

    /// Formats principal summary for structured logs or responses.
    let private formatPrincipalSummary (context: HttpContext) (principals: Principal list) =
        if principals.IsEmpty then
            match tryGetIdentityName context with
            | Some name -> $"Identity:{name}"
            | None -> "None"
        else
            formatPrincipals principals

    /// Logs missing authentication with request and authorization context.
    let private logMissingAuthentication (context: HttpContext) (operation: Operation) (principalSummary: string) =
        if log.IsEnabled(LogLevel.Warning) then
            log.LogWarning(
                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Authorization: Authentication required for {operation}. Principal: {principal}. Path: {path}.",
                getCurrentInstantExtended (),
                getMachineName,
                getCorrelationId context,
                operation,
                principalSummary,
                context.Request.Path.ToString()
            )

    /// Logs denied with request and authorization context.
    let private logDenied (context: HttpContext) (operation: Operation) (principalSummary: string) (resourceSummary: string) (reason: string) =
        if log.IsEnabled(LogLevel.Warning) then
            log.LogWarning(
                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Authorization denied for {operation} by {principal} on {resourceSummary}. Reason: {reason}. Path: {path}.",
                getCurrentInstantExtended (),
                getMachineName,
                getCorrelationId context,
                operation,
                principalSummary,
                resourceSummary,
                reason,
                context.Request.Path.ToString()
            )

    /// Logs a permission check that could not run. The exception stays in the log; the caller never sees it.
    let logPermissionUnavailable (context: HttpContext) (operation: Operation) (resourceSummary: string) (ex: exn) =
        if log.IsEnabled(LogLevel.Warning) then
            log.LogWarning(
                ex,
                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Authorization could not be evaluated for {operation} on {resourceSummary}. Path: {path}.",
                getCurrentInstantExtended (),
                getMachineName,
                getCorrelationId context,
                operation,
                resourceSummary,
                context.Request.Path.ToString()
            )

    /// Answers a permission check that could not run with a retryable 503 and no exception text, so the caller retries
    /// instead of looking for a role it already has. The answer is the same whatever the resource, so it reveals nothing
    /// about whether the resource exists.
    let permissionUnavailable (context: HttpContext) (operation: Operation) (resource: Resource) (ex: exn) : HttpHandler =
        logPermissionUnavailable context operation (formatResource resource) ex

        ServerErrors.SERVICE_UNAVAILABLE(GraceError.Create PermissionEvaluation.UnavailableMessage (getCorrelationId context))

    /// The request item that holds a visibility decision's permission check that could not run.
    let private unavailableVisibilityCheckItemKey = "Grace.Server.UnavailableVisibilityCheck"

    /// Stops a visibility decision whose permission check could not run. The check is recorded on the request and its
    /// exception is rethrown, so the decision never answers hidden, denied, or visible; the request's error path then
    /// answers it with `permissionUnavailable`.
    let failVisibilityCheck<'T> (context: HttpContext) (operation: Operation) (resource: Resource) (ex: exn) : 'T =
        context.Items[ unavailableVisibilityCheckItemKey ] <- box (operation, resource, ex)

        Runtime
            .ExceptionServices
            .ExceptionDispatchInfo
            .Capture(ex)
            .Throw()

        Unchecked.defaultof<'T>

    /// Whether a handled exception is the recorded one, either itself or wrapped by an inner or aggregate exception.
    let rec private isOrWraps (recorded: exn) (handled: exn) =
        if isNull handled then
            false
        elif Object.ReferenceEquals(handled, recorded) then
            true
        else
            match handled with
            | :? AggregateException as aggregate when
                aggregate.InnerExceptions
                |> Seq.exists (isOrWraps recorded)
                ->
                true
            | _ -> isOrWraps recorded handled.InnerException

    /// Whether `handled` is the recorded visibility check that could not run. The record stays in place.
    let isUnavailableVisibilityCheck (context: HttpContext) (handled: exn) =
        match context.Items.TryGetValue unavailableVisibilityCheckItemKey with
        | true, (:? (Operation * Resource * exn) as recorded) ->
            let _, _, ex = recorded
            isOrWraps ex handled
        | _ -> false

    /// Takes the retryable 503 for the visibility check that could not run when it is what made the request fail with
    /// `handled`. The record is removed, so the failure is answered once; a different failure leaves it in place and
    /// gets no 503.
    let tryTakeUnavailableVisibilityCheck (context: HttpContext) (handled: exn) : HttpHandler option =
        match context.Items.TryGetValue unavailableVisibilityCheckItemKey with
        | true, (:? (Operation * Resource * exn) as recorded) ->
            let operation, resource, ex = recorded

            if isOrWraps ex handled then
                context.Items.Remove unavailableVisibilityCheckItemKey
                |> ignore

                Some(permissionUnavailable context operation resource ex)
            else
                None
        | _ -> None

    /// Answers a request that failed unexpectedly with `handled`: the retryable 503 when that failure is a visibility check
    /// that could not run, otherwise the 500 it always had.
    let serverErrorOrUnavailableVisibilityCheck (handled: exn) (graceError: GraceError) (context: HttpContext) =
        match tryTakeUnavailableVisibilityCheck context handled with
        | Some unavailable -> unavailable earlyReturn context
        | None -> result500ServerError graceError context

    /// Runs the rest of the request pipeline, answering the retryable 503 when it fails because a visibility check could
    /// not run. Any other failure propagates unchanged.
    let runAnsweringUnavailableVisibilityCheck (context: HttpContext) (next: unit -> Task) : Task =
        task {
            try
                do! next ()
            with
            | ex ->
                let unavailable =
                    if context.Response.HasStarted then
                        None
                    else
                        tryTakeUnavailableVisibilityCheck context ex

                match unavailable with
                | Some unavailable ->
                    let! _ = unavailable earlyReturn context
                    ()
                | None ->
                    Runtime
                        .ExceptionServices
                        .ExceptionDispatchInfo
                        .Capture(ex)
                        .Throw()
        }

    /// The request pipeline step Startup registers ahead of the endpoints, so a handler that lets a visibility failure
    /// escape still answers the retryable 503.
    let answerUnavailableVisibilityChecks =
        Func<HttpContext, RequestDelegate, Task>(fun context next -> runAnsweringUnavailableVisibilityCheck context (fun () -> next.Invoke(context)))

    /// Answers a route from `evaluate`'s decision as a permission guard does: 401 without a user, next on allow, the
    /// denial answer on deny, and 503 when the check could not run. `operation` names the check in logs.
    let private requiresEvaluation
        (operation: Operation)
        (resourceFromContext: HttpContext -> Task<Resource>)
        (evaluate: IGracePermissionEvaluator -> Principal list -> Set<string> -> Resource -> Task<PermissionEvaluation * EntityVisibility>)
        : HttpHandler
        =
        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None ->
                    let principalSummary =
                        PrincipalMapper.getPrincipals context.User
                        |> formatPrincipalSummary context

                    logMissingAuthentication context operation principalSummary
                    return! RequestErrors.UNAUTHORIZED "Grace" "Access" "Authentication required." next context
                | Some _ ->
                    let principals = PrincipalMapper.getPrincipals context.User
                    let principalSummary = formatPrincipals principals
                    let claims = PrincipalMapper.getEffectiveClaims context.User
                    let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                    let! resource = resourceFromContext context
                    let! decision, visibility = evaluate evaluator principals claims resource

                    match decision with
                    | Decided (Allowed _) -> return! next context
                    | Decided (Denied reason) ->
                        logDenied context operation principalSummary (formatResource resource) reason
                        return! answerDenial visibility reason next context
                    | CouldNotEvaluate ex -> return! permissionUnavailable context operation resource ex next context
            }

    /// Handles the Grace Server requires permission request.
    let requiresPermission (operation: Operation) (resourceFromContext: HttpContext -> Task<Resource>) : HttpHandler =
        requiresEvaluation operation resourceFromContext (fun evaluator principals claims resource ->
            evaluator.CheckForRouteAsync(principals, claims, operation, resource))

    /// Requires the whole-root ZIP rule (`WholeRootRead`) on the Repository the request names.
    let requiresWholeRootRead (resourceFromContext: HttpContext -> Task<Resource>) : HttpHandler =
        requiresEvaluation Operation.RepositoryRead resourceFromContext WholeRootRead.check

    /// Checks `operation` on the resource the request names, once `confirmRecordedScope` shows the request's IDs name
    /// that resource where Grace recorded it. A request whose IDs don't is refused exactly as a role check refuses a
    /// missing permission, so the answer reveals nothing about where the resource lives. A confirmation that cannot run
    /// answers a retryable 503, as a permission check that cannot run does.
    let requiresPermissionOnRecordedScope
        (operation: Operation)
        (resourceFromContext: HttpContext -> Task<Resource>)
        (confirmRecordedScope: HttpContext -> Resource -> Task<bool>)
        : HttpHandler
        =
        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None -> return! requiresPermission operation resourceFromContext next context
                | Some _ ->
                    let! resource = resourceFromContext context

                    let! confirmation =
                        task {
                            try
                                let! confirmed = confirmRecordedScope context resource
                                return Ok confirmed
                            with
                            | ex -> return Error ex
                        }

                    match confirmation with
                    | Ok true -> return! requiresPermission operation (fun _ -> Task.FromResult resource) next context
                    | Ok false ->
                        let principalSummary = formatPrincipals (PrincipalMapper.getPrincipals context.User)
                        logDenied context operation principalSummary (formatResource resource) "The request does not name the resource where Grace recorded it."
                        return! forbidden (Grace.Shared.Authorization.missingPermissionReason operation) next context
                    | Error ex -> return! permissionUnavailable context operation resource ex next context
            }

    /// Confirms that the owner a request names for an organization is the owner Grace recorded for it.
    /// `getRecordedOwner` reads the organization's record; None means no organization has the ID. Any other resource is
    /// not confirmed.
    let organizationRecordedUnderRequestOwner (getRecordedOwner: OrganizationId -> Task<OwnerId option>) (resource: Resource) =
        task {
            match resource with
            | Resource.Organization (ownerId, organizationId) ->
                let! recordedOwnerId = getRecordedOwner organizationId
                return recordedOwnerId = Some ownerId
            | _ -> return false
        }

    /// Handles the Grace Server requires any permission request.
    let requiresAnyPermission (operations: Operation list) (resourceFromContext: HttpContext -> Task<Resource>) : HttpHandler =
        if operations.IsEmpty then
            invalidArg (nameof operations) "At least one authorization operation is required."

        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None ->
                    let principalSummary =
                        PrincipalMapper.getPrincipals context.User
                        |> formatPrincipalSummary context

                    logMissingAuthentication context operations.Head principalSummary
                    return! RequestErrors.UNAUTHORIZED "Grace" "Access" "Authentication required." next context
                | Some _ ->
                    let principals = PrincipalMapper.getPrincipals context.User
                    let principalSummary = formatPrincipals principals
                    let claims = PrincipalMapper.getEffectiveClaims context.User
                    let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                    let! resource = resourceFromContext context
                    let mutable allowed = false
                    let mutable deniedReason: string option = None
                    let mutable deniedVisibility = EntityVisibility.Hidden
                    let mutable unavailable: (Operation * exn) option = None
                    let mutable index = 0

                    // A check that cannot run stops the search: a later denial would hide that the answer is unknown.
                    while not allowed
                          && unavailable.IsNone
                          && index < operations.Length do
                        let operation = operations[index]
                        let! decision, visibility = evaluator.CheckForRouteAsync(principals, claims, operation, resource)

                        match decision with
                        | Decided (Allowed _) -> allowed <- true
                        | Decided (Denied reason) ->
                            // Every check here is on the same resource, so each denial sees the entity the same way.
                            deniedVisibility <- visibility

                            deniedReason <-
                                match deniedReason with
                                | Some existing -> Some $"{existing}; {operation}: {reason}"
                                | None -> Some $"{operation}: {reason}"
                        | CouldNotEvaluate ex -> unavailable <- Some(operation, ex)

                        index <- index + 1

                    match allowed, unavailable with
                    | true, _ -> return! next context
                    | false, Some (operation, ex) -> return! permissionUnavailable context operation resource ex next context
                    | false, None ->
                        let reason =
                            deniedReason
                            |> Option.defaultValue "No matching authorization operation was allowed."

                        let operationSummary = formatOperationSummary operations
                        logDenied context operations.Head principalSummary (formatResource resource) $"{operationSummary}: {reason}"
                        return! answerDenial deniedVisibility reason next context
            }

    /// Handles the Grace Server requires permissions request.
    let requiresPermissions (operation: Operation) (resourcesFromContext: HttpContext -> Task<Resource list>) : HttpHandler =
        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None ->
                    let principalSummary =
                        PrincipalMapper.getPrincipals context.User
                        |> formatPrincipalSummary context

                    logMissingAuthentication context operation principalSummary
                    return! RequestErrors.UNAUTHORIZED "Grace" "Access" "Authentication required." next context
                | Some _ ->
                    let principals = PrincipalMapper.getPrincipals context.User
                    let principalSummary = formatPrincipals principals
                    let claims = PrincipalMapper.getEffectiveClaims context.User
                    let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                    let! resources = resourcesFromContext context

                    let mutable deniedReason: (string * EntityVisibility) option = None
                    let mutable unavailable: (Resource * exn) option = None

                    for resource in resources do
                        if deniedReason.IsNone && unavailable.IsNone then
                            let! decision, visibility = evaluator.CheckForRouteAsync(principals, claims, operation, resource)

                            match decision with
                            | Decided (Allowed _) -> ()
                            | Decided (Denied reason) -> deniedReason <- Some(reason, visibility)
                            | CouldNotEvaluate ex -> unavailable <- Some(resource, ex)

                    match deniedReason, unavailable with
                    | Some (reason, visibility), _ ->
                        logDenied context operation principalSummary (formatResourceSummary resources) reason
                        return! answerDenial visibility reason next context
                    | None, Some (resource, ex) -> return! permissionUnavailable context operation resource ex next context
                    | None, None -> return! next context
            }

    /// Only a definite denial permits the alternative. If both checks deny, preserve the first resource's
    /// visibility and reason. Report an unavailable check against the resource that failed.
    let internal checkResolved
        (token: CancellationToken)
        (check: Operation * Resource -> Task<PermissionEvaluation * EntityVisibility>)
        (permission, alternative)
        =
        task {
            let! first = (check permission).WaitAsync(token)

            match first, alternative with
            | (Decided (Denied _), _), Some fallback ->
                token.ThrowIfCancellationRequested()
                let! second = (check fallback).WaitAsync(token)

                match second with
                | Decided (Denied _), _ -> return permission, first
                | _ -> return fallback, second
            | _ -> return permission, first
        }

    /// Checks the permission a route resolves from its request, giving up at `deadline`. A route with a time budget
    /// passes its deadline so the permission check and its reads share one budget; a check the deadline cuts short is
    /// a retryable 503, not a decision.
    let private checkResolvedPermission
        (deadline: HttpContext -> CancellationToken)
        (answerError: 'error -> HttpFunc)
        (resolve: HttpContext -> Task<Result<(Operation * Resource) * (Operation * Resource) option, 'error>>)
        : HttpHandler
        =
        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None ->
                    let principalSummary =
                        PrincipalMapper.getPrincipals context.User
                        |> formatPrincipalSummary context

                    logMissingAuthentication context Operation.SystemAdmin principalSummary
                    return! RequestErrors.UNAUTHORIZED "Grace" "Access" "Authentication required." next context
                | Some _ ->
                    let! resolved = resolve context

                    match resolved with
                    | Error error -> return! answerError error context
                    | Ok permissions ->
                        let principals = PrincipalMapper.getPrincipals context.User
                        let principalSummary = formatPrincipals principals
                        let claims = PrincipalMapper.getEffectiveClaims context.User
                        let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                        let token = deadline context

                        let! decision =
                            task {
                                try
                                    let check (operation, resource) = evaluator.CheckForRouteAsync(principals, claims, operation, resource)

                                    let! decision = checkResolved token check permissions

                                    return Some decision
                                with
                                | :? OperationCanceledException when token.IsCancellationRequested -> return None
                            }

                        match decision with
                        | None ->
                            return!
                                ServerErrors.SERVICE_UNAVAILABLE
                                    (GraceError.Create "Permission could not be checked in time. Retry the request." (getCorrelationId context))
                                    next
                                    context
                        | Some (_, (Decided (Allowed _), _)) -> return! next context
                        | Some ((operation, resource), (Decided (Denied reason), visibility)) ->
                            logDenied context operation principalSummary (formatResource resource) reason
                            return! answerDenial visibility reason next context
                        | Some ((operation, resource), (CouldNotEvaluate ex, _)) -> return! permissionUnavailable context operation resource ex next context
            }

    /// Existing routes report a resolution error as a bad request.
    let requiresPermissionResolvedWithin deadline (resolve: HttpContext -> Task<Result<(Operation * Resource) * (Operation * Resource) option, GraceError>>) =
        checkResolvedPermission deadline result400BadRequest resolve

    /// A valid ID with no stored scope ends the request here. Deleted items still require permission on their stored scope.
    let requiresStoredMutationPermission (resolve: HttpContext -> Task<Result<Operation * Resource, GraceError option>>) : HttpHandler =
        checkResolvedPermission
            (fun _ -> CancellationToken.None)
            (function
            | None -> result404NotFound
            | Some error -> result400BadRequest error)
            (fun context ->
                task {
                    let! resolved = resolve context
                    return Result.map (fun permission -> permission, None) resolved
                })

    /// Handles the Grace Server requires permission resolved request.
    let requiresPermissionResolved (resolve: HttpContext -> Task<Result<Operation * Resource, GraceError>>) : HttpHandler =
        requiresPermissionResolvedWithin
            (fun _ -> CancellationToken.None)
            (fun context ->
                task {
                    let! resolved = resolve context
                    return Result.map (fun permission -> permission, None) resolved
                })

    /// Handles the Grace Server requires permission resolved optional request.
    let requiresPermissionResolvedOptional (resolve: HttpContext -> Task<Result<(Operation * Resource) option, GraceError>>) : HttpHandler =
        fun next context ->
            task {
                match PrincipalMapper.tryGetUserId context.User with
                | None ->
                    let principalSummary =
                        PrincipalMapper.getPrincipals context.User
                        |> formatPrincipalSummary context

                    logMissingAuthentication context Operation.SystemAdmin principalSummary
                    return! RequestErrors.UNAUTHORIZED "Grace" "Access" "Authentication required." next context
                | Some _ ->
                    let! resolved = resolve context

                    match resolved with
                    | Error error -> return! context |> result400BadRequest error
                    | Ok None -> return! next context
                    | Ok (Some (operation, resource)) ->
                        let principals = PrincipalMapper.getPrincipals context.User
                        let principalSummary = formatPrincipals principals
                        let claims = PrincipalMapper.getEffectiveClaims context.User
                        let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                        let! decision, visibility = evaluator.CheckForRouteAsync(principals, claims, operation, resource)

                        match decision with
                        | Decided (Allowed _) -> return! next context
                        | Decided (Denied reason) ->
                            logDenied context operation principalSummary (formatResource resource) reason
                            return! answerDenial visibility reason next context
                        | CouldNotEvaluate ex -> return! permissionUnavailable context operation resource ex next context
            }
