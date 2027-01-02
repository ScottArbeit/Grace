namespace Grace.Server.Security

open Grace.Actors
open Grace.Actors.Extensions.ActorProxy
open Grace.Server.Services
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open System
open System.Threading.Tasks

/// Contains Grace Server creator scope admin grant behavior and supporting helpers.
module CreatorScopeAdminGrant =

    /// Represents creator admin grant result used by Grace Server APIs and background services.
    type CreatorAdminGrantResult =
        | InheritedAdminAlreadyApplies
        | DirectGrantPersisted

    /// Why a created scope's creator-admin grant did not succeed. The scope itself was already created.
    type CreatorAdminGrantFailure =
        /// The grant could not be made or proven; the create answers 500.
        | GrantFailed of GraceError
        /// The grant was saved, but the permission check that confirms it could not run; the create answers a
        /// retryable 503.
        | ConfirmationUnavailable of GraceError

        /// The error to report for this failure.
        member this.GraceError =
            match this with
            | GrantFailed error
            | ConfirmationUnavailable error -> error

    /// Answers a create whose creator-admin grant failed after the scope was created: 503 when only the confirming
    /// permission check could not run, 500 otherwise.
    let postSuccessFailureResult (failure: CreatorAdminGrantFailure) (context: HttpContext) =
        match failure with
        | GrantFailed error -> context |> result500ServerError error
        | ConfirmationUnavailable error -> context |> returnResult StatusCodes.Status503ServiceUnavailable error

    /// Represents admin check used by Grace Server APIs and background services.
    type AdminCheck = Principal list -> Set<string> -> Operation -> Resource -> Task<PermissionEvaluation>

    /// Represents grant creator admin used by Grace Server APIs and background services.
    type GrantCreatorAdmin = RoleAssignment -> Task<GraceResult<RoleAssignment list>>

    /// Computes resource for scope data used by Grace Server.
    let internal resourceForScope scope =
        match scope with
        | Scope.System -> Resource.System
        | Scope.Owner ownerId -> Resource.Owner ownerId
        | Scope.Organization(ownerId, organizationId) -> Resource.Organization(ownerId, organizationId)
        | Scope.Repository(ownerId, organizationId, repositoryId) -> Resource.Repository(ownerId, organizationId, repositoryId)
        | Scope.Branch(ownerId, organizationId, repositoryId, branchId) -> Resource.Branch(ownerId, organizationId, repositoryId, branchId)

    /// Selects the administrative RBAC operation needed for the created scope.
    let internal adminOperationForScope scope =
        match scope with
        | Scope.System -> Operation.SystemAdmin
        | Scope.Owner _ -> Operation.OwnerAdmin
        | Scope.Organization _ -> Operation.OrganizationAdmin
        | Scope.Repository _ -> Operation.RepositoryAdmin
        | Scope.Branch _ -> Operation.BranchAdmin

    /// Selects the administrative RBAC role granted for the created scope.
    let internal adminRoleForScope scope =
        match scope with
        | Scope.System -> "SystemAdmin"
        | Scope.Owner _ -> "OwnerAdmin"
        | Scope.Organization _ -> "OrganizationAdmin"
        | Scope.Repository _ -> "RepositoryAdmin"
        | Scope.Branch _ -> "BranchAdmin"

    /// Ensures creator admin core before the handler returns success.
    let internal ensureCreatorAdminCore
        (correlationId: CorrelationId)
        (creatorUserId: string option)
        (principals: Principal list)
        (effectiveClaims: Set<string>)
        (scope: Scope)
        (checkAdmin: AdminCheck)
        (grantCreatorAdmin: GrantCreatorAdmin)
        =
        task {
            match creatorUserId with
            | None ->
                return
                    Error(
                        GrantFailed(
                            GraceError.Create "Cannot grant creator admin because the authenticated principal has no mapped Grace user id." correlationId
                        )
                    )
            | Some userId when String.IsNullOrWhiteSpace userId ->
                return
                    Error(
                        GrantFailed(
                            GraceError.Create "Cannot grant creator admin because the authenticated principal has no mapped Grace user id." correlationId
                        )
                    )
            | Some userId ->
                let operation = adminOperationForScope scope
                let resource = resourceForScope scope

                // The first check only spares a redundant grant. When it cannot run, granting the creator admin directly
                // is still correct, and the proof below decides the outcome.
                match! checkAdmin principals effectiveClaims operation resource with
                | Decided(Allowed _) -> return Ok InheritedAdminAlreadyApplies
                | Decided(Denied _)
                | CouldNotEvaluate _ ->
                    let creatorPrincipal = { PrincipalType = PrincipalType.User; PrincipalId = userId }

                    let assignment =
                        {
                            Principal = creatorPrincipal
                            Scope = scope
                            RoleId = adminRoleForScope scope
                            Source = "scope-create"
                            SourceDetail = Some "creator-admin"
                            CreatedAt = getCurrentInstant ()
                        }

                    match! grantCreatorAdmin assignment with
                    | Error error -> return Error(GrantFailed error)
                    | Ok _ ->
                        match! checkAdmin [ creatorPrincipal ] Set.empty operation resource with
                        | Decided(Allowed _) -> return Ok DirectGrantPersisted
                        | CouldNotEvaluate _ ->
                            return
                                Error(
                                    ConfirmationUnavailable(
                                        GraceError.Create
                                            $"Creator admin grant for role '{assignment.RoleId}' on the new scope was saved, but permission could not be checked to confirm it."
                                            correlationId
                                    )
                                )
                        | Decided(Denied reason) ->
                            return
                                Error(
                                    GrantFailed(
                                        GraceError.Create
                                            $"Creator admin grant for role '{assignment.RoleId}' on the new scope could not be proven: {reason}"
                                            correlationId
                                    )
                                )
        }

    /// Only the attempt that saved AccessStarted may assign access. All retries are read-only.
    let internal finishRepositoryCreation
        (prepared: GraceReturnValue<string>)
        (assign: unit -> Task<Result<CreatorAdminGrantResult, CreatorAdminGrantFailure>>)
        (confirm: unit -> Task<PermissionEvaluation>)
        (finish: unit -> Task<GraceResult<string>>)
        =
        task {
            let! access =
                if string prepared.Properties["FirstAccessAttempt"] = "True" then
                    assign ()
                else
                    task {
                        let error =
                            GraceError.Create
                                "Repository creation needs confirmation of existing creator access. Missing access requires explicit recovery."
                                prepared.CorrelationId

                        match! confirm () with
                        | Decided(Allowed _) -> return Ok InheritedAdminAlreadyApplies
                        | Decided(Denied _) -> return Error(GrantFailed error)
                        | CouldNotEvaluate _ -> return Error(ConfirmationUnavailable error)
                    }

            match access with
            | Error error -> return Error error
            | Ok _ ->
                match! finish () with
                | Error error -> return Error(GrantFailed error)
                | Ok completed ->
                    prepared.Properties.Remove("FirstAccessAttempt") |> ignore

                    for key in [ "EventType"; "RepositoryEventType" ] do
                        prepared.Properties[key] <- completed.Properties[key]

                    return Ok()
        }

    /// Ensures creator admin for created scope before the handler returns success.
    let ensureCreatorAdminForCreatedScope (context: HttpContext) (scope: Scope) =
        let correlationId = getCorrelationId context
        let creatorUserId = PrincipalMapper.tryGetUserId context.User
        let principals = PrincipalMapper.getPrincipals context.User
        let effectiveClaims = PrincipalMapper.getEffectiveClaims context.User

        /// Checks admin through the authorization actor.
        let checkAdmin principals effectiveClaims operation resource =
            task {
                let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()
                return! evaluator.CheckAsync(principals, effectiveClaims, operation, resource)
            }

        /// Grants creator admin after verifying the created scope.
        let grantCreatorAdmin assignment =
            task {
                let scopeKey = AccessControl.getScopeKey assignment.Scope
                let actorProxy = Grace.Actors.Extensions.ActorProxy.AccessControl.CreateActorProxy scopeKey correlationId
                return! actorProxy.Handle (AccessControlCommand.GrantRole assignment) (createMetadata context)
            }

        ensureCreatorAdminCore correlationId creatorUserId principals effectiveClaims scope checkAdmin grantCreatorAdmin
