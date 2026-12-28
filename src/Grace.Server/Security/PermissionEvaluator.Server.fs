namespace Grace.Server.Security

open Grace.Actors
open Grace.Server
open Grace.Shared
open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open System
open System.Threading.Tasks

/// The server-only outcome of one permission check. `Decided` carries the public allow or deny answer; `CouldNotEvaluate`
/// means the check itself could not run, so the caller must answer "retry" instead of "forbidden". It never becomes an
/// allow. Clients still see only `PermissionCheckResult`.
type PermissionEvaluation =
    | Decided of PermissionCheckResult
    | CouldNotEvaluate of exn

/// Shared wording for a permission check that could not run.
module PermissionEvaluation =

    /// The retryable answer a caller gets when a permission check could not run. It carries no exception text.
    [<Literal>]
    let UnavailableMessage = "Permission could not be checked. Retry the request."

/// Whether the caller can see the Organization, Repository or Branch that an authorization resource names. Owner names
/// are public, so an Owner or System resource is always `Visible`. `Hidden` means the entity may exist, but the caller
/// must not learn that it does.
[<RequireQualifiedAccess>]
type EntityVisibility =
    | Visible
    | Hidden

/// The rule for seeing an entity, decided from the role assignments a permission check has already loaded.
module EntityVisibility =

    /// The read permission that makes the entity a resource names visible: OrganizationRead on an Organization,
    /// RepositoryRead on a Repository (and on the Repository that holds a Path), and BranchRead on a Branch. Its scopes
    /// are the resource's own, so the assignments loaded for any check on the resource decide it with no further read.
    let readPermissionFor (resource: Resource) =
        match resource with
        | Resource.System
        | Resource.Owner _ -> None
        | Resource.Organization _ -> Some(Operation.OrganizationRead, resource)
        | Resource.Repository _ -> Some(Operation.RepositoryRead, resource)
        | Resource.Branch _ -> Some(Operation.BranchRead, resource)
        | Resource.Path (ownerId, organizationId, repositoryId, _relativePath) ->
            Some(Operation.RepositoryRead, Resource.Repository(ownerId, organizationId, repositoryId))

    /// Decides whether the principals can see the entity `resource` names, from assignments already loaded for it.
    let decide (roleCatalog: RoleDefinition list) (assignments: RoleAssignment list) (principalSet: Principal list) (resource: Resource) =
        match readPermissionFor resource with
        | None -> EntityVisibility.Visible
        | Some (readOperation, entity) ->
            if (effectiveOperations roleCatalog assignments principalSet entity)
                .Contains readOperation then
                EntityVisibility.Visible
            else
                EntityVisibility.Hidden

/// The one answer for an Organization, Repository or Branch that doesn't exist or that the caller can't see (#1117).
/// ValidateIds answers a missing entity with it, and a route guard answers a denial on an entity the caller can't see
/// with it, so the two can't be told apart by status, headers, body or message.
module EntityNotFound =

    /// The message both cases carry. It names no entity kind, so it doesn't say which level of the request failed.
    [<Literal>]
    let Message = "The organization, repository, or branch in this request doesn't exist, or you don't have access to it."

    /// The error body both cases carry, created at `eventTime` truncated to the whole second. Grace serializes an
    /// Instant with only the fractional digits it needs, so a sub-second time would change the body's length, and its
    /// Content-Length, from one answer to the next. A whole-second time keeps every answer with the same correlation ID
    /// the same length.
    let errorAt (eventTime: NodaTime.Instant) (correlationId: CorrelationId) =
        { GraceError.Create Message correlationId with EventTime = NodaTime.Instant.FromUnixTimeSeconds(eventTime.ToUnixTimeSeconds()) }

    /// The error body both cases carry, created now.
    let error (correlationId: CorrelationId) = errorAt (getCurrentInstant ()) correlationId

    /// The request's clock: the `IClock` the request's services register, or the system clock.
    let private clockFor (context: HttpContext) =
        match (if isNull context.RequestServices then
                   null
               else
                   context.RequestServices.GetService(typeof<NodaTime.IClock>))
            with
        | :? NodaTime.IClock as clock -> clock
        | _ -> NodaTime.SystemClock.Instance :> NodaTime.IClock

    /// Writes the answer: 404 with the error body, created at the request's clock time.
    let respond (context: HttpContext) =
        let answer = errorAt ((clockFor context).GetCurrentInstant()) (Services.getCorrelationId context)
        Services.returnResult StatusCodes.Status404NotFound answer context

/// How a route answers a permission check that denied the caller.
[<RequireQualifiedAccess>]
type DenialAnswer =
    /// The caller can see the entity but lacks the operation: 403, as before.
    | Forbidden of reason: string
    /// The caller can't see the entity: the same answer as an entity that doesn't exist.
    | NotFound

/// The single point that turns a denial into its answer.
module DenialAnswer =

    /// A denial on an entity the caller can see keeps its 403; one on an entity the caller can't see is not-found.
    let decide (visibility: EntityVisibility) (reason: string) =
        match visibility with
        | EntityVisibility.Visible -> DenialAnswer.Forbidden reason
        | EntityVisibility.Hidden -> DenialAnswer.NotFound

/// The role assignments read once at each scope of one resource, so many callers can be decided against the same
/// reads. It is a snapshot of one moment: use it for one delivery and read again for the next.
[<NoEquality; NoComparison>]
type ScopeAssignments = { ByScope: Map<Scope, RoleAssignment list> }

/// Decisions made from role assignments already read.
module ScopeAssignments =

    /// The assignments read at `scope`. A scope that was not read raises, so a caller can't mistake it for no grants.
    let at (scope: Scope) (scopeAssignments: ScopeAssignments) =
        match scopeAssignments.ByScope.TryFind scope with
        | Some assignments -> assignments
        | None -> invalidArg (nameof scope) $"The assignments at {scope} were not read."

    /// Decides one permission for the principals from the assignments at `resource`'s own scopes only, as the evaluator
    /// would. A Path resource also needs path permissions, which are never read here, so it raises.
    let check (principalSet: Principal list) (effectiveClaims: Set<string>) (operation: Operation) (resource: Resource) scopeAssignments =
        match resource with
        | Resource.Path _ -> invalidArg (nameof resource) "A Path check needs path permissions."
        | _ ->
            let assignments =
                scopesForResource resource
                |> List.collect (fun scope -> at scope scopeAssignments)

            checkPermission (RoleCatalog.getAll ()) assignments List.empty principalSet effectiveClaims operation resource

/// Defines the contract for igrace permission evaluator.
type IGracePermissionEvaluator =
    /// Evaluates one permission. Any failure to evaluate is reported as `CouldNotEvaluate`, never as a denial.
    abstract member CheckAsync:
        principalSet: Principal list * effectiveClaims: Set<string> * operation: Operation * resource: Resource -> Task<PermissionEvaluation>

    /// Evaluates one permission for a route guard and, from the same role assignments, whether the caller can see the
    /// entity the resource names. Seeing costs no read beyond the check's own. The visibility matters only with a denial.
    abstract member CheckForRouteAsync:
        principalSet: Principal list * effectiveClaims: Set<string> * operation: Operation * resource: Resource -> Task<PermissionEvaluation * EntityVisibility>

    /// Evaluates one permission for `principalSet` and, from the same role assignments, whether `callerPrincipals` can
    /// see the entity. For a check made for fewer principals than the caller has, such as a cache permit that requires
    /// a direct user grant: the caller's groups still decide whether a denial is 403 or not-found. No extra read.
    abstract member CheckWithCallerVisibilityAsync:
        principalSet: Principal list * effectiveClaims: Set<string> * operation: Operation * resource: Resource * callerPrincipals: Principal list ->
            Task<PermissionEvaluation * EntityVisibility>

    /// Reads the role assignments at each of `resource`'s scopes once, with the same reads a check makes, for deciding
    /// many callers with `ScopeAssignments.check`. A read that fails raises; it never becomes a denial.
    abstract member ReadScopeAssignmentsAsync: resource: Resource * correlationId: CorrelationId -> Task<ScopeAssignments>

/// Contains Grace Server permission evaluator defaults behavior and supporting helpers.
module PermissionEvaluatorDefaults =

    /// Loads RBAC assignments for the exact scope being evaluated.
    let getAssignmentsForScope (scope: Scope, correlationId: CorrelationId) =
        task {
            let scopeKey = AccessControl.getScopeKey scope
            let actorProxy = Extensions.ActorProxy.AccessControl.CreateActorProxy scopeKey correlationId
            return! actorProxy.GetAssignments None correlationId
        }

    /// Loads repository path permissions when the authorization resource targets a repository path.
    let getPathPermissionsForRepository (repositoryId: RepositoryId, correlationId: CorrelationId) =
        task {
            let actorProxy = Extensions.ActorProxy.RepositoryPermission.CreateActorProxy repositoryId correlationId
            return! actorProxy.GetPathPermissions None correlationId
        }

    /// Read the assigned Branch and its enclosing grants once for a batch or Reference.
    let directoryWritePolicy (ids: GraceIds) branchId user correlationId =
        task {
            let branch = Resource.Branch(ids.OwnerId, ids.OrganizationId, ids.RepositoryId, branchId)
            let repository = Resource.Repository(ids.OwnerId, ids.OrganizationId, ids.RepositoryId)
            let principals = PrincipalMapper.getPrincipals user

            let! assignments =
                scopesForResource branch
                |> List.map (fun scope -> getAssignmentsForScope (scope, correlationId))
                |> Task.WhenAll

            let operations = effectiveOperations (RoleCatalog.getAll ()) (List.concat assignments) principals
            let repositoryOps = operations repository

            if
                PrincipalMapper.tryGetUserId user |> Option.isNone
                || not
                    (
                        repositoryOps.Contains RepositoryRead
                        && (operations branch).Contains BranchWrite
                    )
            then
                return None
            else
                let! rules = getPathPermissionsForRepository (ids.RepositoryId, correlationId)
                let policy = directoryWritePaths (repositoryOps.Contains PathWrite) rules (PrincipalMapper.getEffectiveClaims user)
                return Some policy
        }

/// Represents grace permission evaluator used by Grace Server APIs and background services.
type GracePermissionEvaluator
    (
        getAssignmentsForScope: Scope * CorrelationId -> Task<RoleAssignment list>,
        getPathPermissionsForRepository: RepositoryId * CorrelationId -> Task<PathPermission list>
    ) =

    new() = GracePermissionEvaluator(PermissionEvaluatorDefaults.getAssignmentsForScope, PermissionEvaluatorDefaults.getPathPermissionsForRepository)

    /// Loads the role assignments and path permissions for one resource once, and decides both the permission, for
    /// `principalSet`, and whether `visibilityPrincipals` can see the entity the resource names.
    member private _.Evaluate(principalSet, effectiveClaims, operation, resource, visibilityPrincipals) =
        task {
            try
                let correlationId = generateCorrelationId ()
                let roleCatalog = RoleCatalog.getAll ()
                let scopes = scopesForResource resource

                let! assignments =
                    scopes
                    |> List.map (fun scope -> getAssignmentsForScope (scope, correlationId))
                    |> Task.WhenAll

                let allAssignments = assignments |> Seq.collect id |> Seq.toList

                let! pathPermissions =
                    match resource with
                    | Resource.Path (_, _, repositoryId, _) -> getPathPermissionsForRepository (repositoryId, correlationId)
                    | _ -> Task.FromResult List.empty

                let decision = checkPermission roleCatalog allAssignments pathPermissions principalSet effectiveClaims operation resource
                let visibility = EntityVisibility.decide roleCatalog allAssignments visibilityPrincipals resource
                return Decided decision, visibility
            with
            | ex -> return CouldNotEvaluate ex, EntityVisibility.Hidden
        }

    interface IGracePermissionEvaluator with
        /// Evaluates principals, scoped role assignments, and path permissions for one authorization decision.
        member this.CheckAsync(principalSet, effectiveClaims, operation, resource) =
            task {
                let! evaluation, _visibility = this.Evaluate(principalSet, effectiveClaims, operation, resource, principalSet)
                return evaluation
            }

        /// Evaluates one route permission and whether the caller can see the entity, from one set of reads.
        member this.CheckForRouteAsync(principalSet, effectiveClaims, operation, resource) =
            this.Evaluate(principalSet, effectiveClaims, operation, resource, principalSet)

        /// Evaluates one permission for `principalSet` and whether `callerPrincipals` can see the entity, from one set of
        /// reads.
        member this.CheckWithCallerVisibilityAsync(principalSet, effectiveClaims, operation, resource, callerPrincipals) =
            this.Evaluate(principalSet, effectiveClaims, operation, resource, callerPrincipals)

        /// Reads each of the resource's scopes once, in parallel, as `Evaluate` does.
        member _.ReadScopeAssignmentsAsync(resource, correlationId) =
            task {
                let scopes = scopesForResource resource

                let! assignments =
                    scopes
                    |> List.map (fun scope -> getAssignmentsForScope (scope, correlationId))
                    |> Task.WhenAll

                return
                    {
                        ByScope =
                            List.zip scopes (List.ofArray assignments)
                            |> Map.ofList
                    }
            }

/// The whole-root ZIP rule from #1200, shared by `/directory/getZipFile` and the Grace Cache routes: RepositoryRead,
/// directly or through a group, and no `NoAccess` path rule in the Repository that applies to the caller's claims. Every
/// rule in the Repository counts, so the check needs no walk of the root's tree and can only refuse more.
module WholeRootRead =

    /// A denial anywhere in the Repository rules out a complete ZIP, even when the selected tree lacks that path.
    let hasDenial (claims: Set<string>) (rules: PathPermission list) =
        rules
        |> List.exists (fun rule ->
            rule.Permissions
            |> Seq.exists (fun permission ->
                permission.DirectoryPermission = DirectoryPermission.NoAccess
                && claims.Contains permission.Claim))

    /// Checks the rule. A caller without RepositoryRead gets that check's answer and visibility, so hidden Repositories
    /// stay hidden. Only a caller who can read the Repository costs one more read, of its in-memory path rules. A read
    /// that fails is `CouldNotEvaluate`, never an allow. The denial names no path, since the caller may not see it.
    let check (evaluator: IGracePermissionEvaluator) (principals: Principal list) (claims: Set<string>) (repository: Resource) =
        task {
            match! evaluator.CheckForRouteAsync(principals, claims, Operation.RepositoryRead, repository) with
            | Decided (Allowed _), visibility ->
                match repository with
                | Resource.Repository (_, _, repositoryId) ->
                    try
                        let! rules = PermissionEvaluatorDefaults.getPathPermissionsForRepository (repositoryId, generateCorrelationId ())

                        if hasDenial claims rules then
                            return Decided(Denied "A whole-root ZIP requires access to every path in the Repository."), visibility
                        else
                            return Decided(Allowed "Allowed by role assignments and path permissions for a whole-root ZIP."), visibility
                    with
                    | ex -> return CouldNotEvaluate ex, visibility
                | _ -> return CouldNotEvaluate(ArgumentException("A whole-root ZIP check needs a Repository resource.")), visibility
            | answer -> return answer
        }
