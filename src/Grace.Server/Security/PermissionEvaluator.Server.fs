namespace Grace.Server.Security

open Grace.Actors
open Grace.Shared
open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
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

/// Defines the contract for igrace permission evaluator.
type IGracePermissionEvaluator =
    /// Evaluates one permission. Any failure to evaluate is reported as `CouldNotEvaluate`, never as a denial.
    abstract member CheckAsync:
        principalSet: Principal list * effectiveClaims: Set<string> * operation: Operation * resource: Resource -> Task<PermissionEvaluation>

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

    interface IGracePermissionEvaluator with
        /// Evaluates principals, scoped role assignments, and path permissions for one authorization decision.
        member _.CheckAsync(principalSet, effectiveClaims, operation, resource) =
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

                    return Decided(checkPermission roleCatalog allAssignments pathPermissions principalSet effectiveClaims operation resource)
                with
                | ex -> return CouldNotEvaluate ex
            }
