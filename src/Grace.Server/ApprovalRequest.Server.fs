namespace Grace.Server

open Giraffe
open Grace.Actors.Extensions
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Authorization
open Grace.Shared.Parameters.Approval
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks

/// Contains Grace Server approval request behavior and supporting helpers.
module ApprovalRequest =

    open ApprovalCommon

    /// Implements request seed enabled for the server request pipeline.
    let private requestSeedEnabled () =
        /// Determines whether development.
        let isDevelopment value = String.Equals(value, "Development", StringComparison.OrdinalIgnoreCase)

        Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1"
        || isDevelopment (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"))
        || isDevelopment (Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"))

    /// Checks whether the current caller may observe a loaded PromotionSet attached to an approval request.
    let internal canObservePromotionSet (context: HttpContext) (promotionSet: Grace.Types.PromotionSet.PromotionSetDto) =
        task {
            let callerUserId =
                PrincipalMapper.tryGetUserId context.User
                |> Option.map UserId

            let resource = Resource.Repository(promotionSet.OwnerId, promotionSet.OrganizationId, promotionSet.RepositoryId)
            let principals = PrincipalMapper.getPrincipals context.User
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

            let! repositoryAdminDecision = evaluator.CheckAsync(principals, claims, Operation.RepositoryAdmin, resource)

            let caller =
                { VisibilityCallerAudience.Anonymous with
                    UserId = callerUserId
                    HasRepositoryAdministration =
                        match repositoryAdminDecision with
                        | Decided (Allowed _) -> true
                        | Decided (Denied _) -> false
                        | CouldNotEvaluate ex -> AuthorizationMiddleware.failVisibilityCheck context Operation.RepositoryAdmin resource ex
                }

            let resource =
                {
                    AuthorityKey = promotionSet.PromotionSetId
                    Visibility = promotionSet.Visibility
                    Ownership = promotionSet.Ownership
                    CreatorUserId = promotionSet.CreatorUserId
                }

            return VisibilityAuthorization.canObservePromotionSet caller (fun _ -> VisibilityResourceAudience.None) resource
        }

    /// Checks whether the current caller may observe the PromotionSet scope attached to an approval request.
    let private canObservePromotionSetScope (context: HttpContext) (request: ApprovalRequest) =
        task {
            match request.Scope.PromotionSetId with
            | None -> return true
            | Some promotionSetId ->
                let correlationId = Services.getCorrelationId context
                let promotionSetActorProxy = ActorProxy.PromotionSet.CreateActorProxy promotionSetId request.Scope.RepositoryId correlationId
                let! promotionSet = promotionSetActorProxy.Get correlationId

                if promotionSet.PromotionSetId = PromotionSetId.Empty then
                    return false
                else
                    return! canObservePromotionSet context promotionSet
        }

    /// Builds the request lookup scope with the Repository ID resolved by request validation.
    let internal resolveRequestLookupScope (context: HttpContext) (parameters: ApprovalRequestParameters) =
        let scope = scopeFromRequestParameters parameters
        let graceIds = Services.getGraceIds context

        if graceIds.RepositoryId = RepositoryId.Empty then
            scope
        else
            { scope with RepositoryId = graceIds.RepositoryId }

    /// Implements request id from context for the server request pipeline.
    let private requestIdFromContext<'T when 'T :> ApprovalRequestParameters> (context: HttpContext) =
        task {
            context.Request.EnableBuffering()
            let! parameters = context.BindJsonAsync<'T>()

            context.Request.Body.Seek(0L, IO.SeekOrigin.Begin)
            |> ignore

            return
                tryParseGuid parameters.ApprovalRequestId
                |> Option.map (fun approvalRequestId ->
                    let scope = resolveRequestLookupScope context parameters
                    ApprovalStore.tryGetRequestAsync approvalRequestId scope (Services.getCorrelationId context))
        }

    /// Resolves resolve stored request for read data from request or repository state.
    let resolveStoredRequestForRead<'T when 'T :> ApprovalRequestParameters> (context: HttpContext) =
        task {
            let! requestTask = requestIdFromContext<'T> context

            let! request =
                match requestTask with
                | Some getRequest -> getRequest
                | None -> Task.FromResult None

            return
                match request with
                | Some approvalRequest -> Ok(Operation.ApprovalRequestRead, resourceFromApprovalScope approvalRequest.Scope)
                | None -> Error(error context "Approval request was not found.")
        }

    /// Resolves resolve stored request for respond data from request or repository state.
    let resolveStoredRequestForRespond<'T when 'T :> ApprovalRequestParameters> (context: HttpContext) =
        task {
            let! requestTask = requestIdFromContext<'T> context

            let! request =
                match requestTask with
                | Some getRequest -> getRequest
                | None -> Task.FromResult None

            return
                match request with
                | Some approvalRequest -> Ok(Operation.ApprovalRequestRespond, resourceFromApprovalScope approvalRequest.Scope)
                | None -> Error(error context "Approval request was not found.")
        }

    /// Represents approval responder role selector used by Grace Server APIs and background services.
    type private ApprovalResponderRoleSelector =
        | LegacyApprovalResponder
        | RepositoryApprovalResponder
        | BranchApprovalResponder

    /// Gets try get approval responder role selector data needed by the server flow.
    let private tryGetApprovalResponderRoleSelector (selector: string) =
        if selector.StartsWith("role:", StringComparison.OrdinalIgnoreCase) then
            let roleId = selector.Substring("role:".Length)

            if roleId.Equals("ApprovalResponder", StringComparison.OrdinalIgnoreCase) then
                Some LegacyApprovalResponder
            elif roleId.Equals("RepositoryApprovalResponder", StringComparison.OrdinalIgnoreCase) then
                Some RepositoryApprovalResponder
            elif roleId.Equals("BranchApprovalResponder", StringComparison.OrdinalIgnoreCase) then
                Some BranchApprovalResponder
            else
                None
        else
            None

    /// Implements split responder role assignment for the server request pipeline.
    let private splitResponderRoleAssignment selector (scope: ApprovalScope) =
        match selector with
        | LegacyApprovalResponder -> None
        | RepositoryApprovalResponder -> Some(Scope.Repository(scope.OwnerId, scope.OrganizationId, scope.RepositoryId), "RepositoryApprovalResponder")
        | BranchApprovalResponder ->
            if scope.TargetBranchId = BranchId.Empty then
                None
            else
                Some(Scope.Branch(scope.OwnerId, scope.OrganizationId, scope.RepositoryId, scope.TargetBranchId), "BranchApprovalResponder")

    /// Implements has split responder role for the server request pipeline.
    let private hasSplitResponderRole (principals: Principal list) scope roleId =
        let assignments =
            PermissionEvaluatorDefaults.getAssignmentsForScope (scope, generateCorrelationId ())
            |> fun getAssignments -> getAssignments.GetAwaiter().GetResult()

        assignments
        |> List.exists (fun assignment ->
            principals |> List.contains assignment.Principal
            && assignment.Scope = scope
            && assignment.RoleId.Equals(roleId, StringComparison.OrdinalIgnoreCase))

    /// Reports whether the caller matches the stored responder selector. `Error` means the legacy responder permission
    /// could not be checked, which the caller answers as a retryable 503 rather than a mismatch.
    let private selectorMatches (context: HttpContext) (request: ApprovalRequest) =
        let selector =
            if isNull request.RequiredResponder then
                String.Empty
            else
                request.RequiredResponder.Trim()

        let principals = PrincipalMapper.getPrincipals context.User
        let claims = PrincipalMapper.getEffectiveClaims context.User

        if selector.StartsWith("user:", StringComparison.OrdinalIgnoreCase) then
            let expected = selector.Substring("user:".Length)

            principals
            |> List.exists (fun principal ->
                principal.PrincipalType = PrincipalType.User
                && principal.PrincipalId.Equals(expected, StringComparison.OrdinalIgnoreCase))
            |> Ok
        elif selector.StartsWith("group:", StringComparison.OrdinalIgnoreCase) then
            let expected = selector.Substring("group:".Length)

            principals
            |> List.exists (fun principal ->
                principal.PrincipalType = PrincipalType.Group
                && principal.PrincipalId.Equals(expected, StringComparison.OrdinalIgnoreCase))
            |> Ok
        else
            match tryGetApprovalResponderRoleSelector selector with
            | Some LegacyApprovalResponder ->
                let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                let decision =
                    evaluator
                        .CheckAsync(principals, claims, Operation.ApprovalRequestRespond, resourceFromApprovalScope request.Scope)
                        .GetAwaiter()
                        .GetResult()

                match decision with
                | Decided (Allowed _) -> Ok true
                | Decided (Denied _) -> Ok false
                | CouldNotEvaluate ex -> Error ex
            | Some roleSelector ->
                match splitResponderRoleAssignment roleSelector request.Scope with
                | Some (scope, roleId) -> Ok(hasSplitResponderRole principals scope roleId)
                | None -> Ok false
            | None -> Ok false

    /// Handles the Grace Server respond request.
    let private respond decision approvalRequestId reason clientDecisionId fallbackScope : HttpHandler =
        fun _ context ->
            task {
                let correlationId = Services.getCorrelationId context

                match tryParseGuid approvalRequestId with
                | None -> return! Services.result404NotFound context
                | Some requestId ->
                    match! ApprovalStore.tryGetRequestAsync requestId fallbackScope correlationId with
                    | None -> return! Services.result404NotFound context
                    | Some request ->
                        let! canObservePromotionSet = canObservePromotionSetScope context request

                        if not canObservePromotionSet then
                            return! Services.result404NotFound context
                        else
                            match selectorMatches context request with
                            | Error ex ->
                                return!
                                    AuthorizationMiddleware.permissionUnavailable
                                        context
                                        Operation.ApprovalRequestRespond
                                        (resourceFromApprovalScope request.Scope)
                                        ex
                                        earlyReturn
                                        context
                            | Ok false ->
                                return!
                                    context
                                    |> Services.result400BadRequest (error context "Caller does not match the stored approval responder selector.")
                            | Ok true ->
                                let responder = currentUserId context

                                let normalizedClientDecisionId =
                                    if String.IsNullOrWhiteSpace clientDecisionId then
                                        $"{requestId:N}:{decision}:{responder}"
                                    else
                                        clientDecisionId

                                let requestDecision =
                                    { ApprovalRequestDecision.Default with
                                        Decision = decision
                                        DecidedBy = responder
                                        DecidedAt = getCurrentInstant ()
                                        Reason = if String.IsNullOrWhiteSpace reason then None else Some reason
                                        ClientDecisionId = normalizedClientDecisionId
                                    }

                                match!
                                    ApprovalStore.handleRequestCommandAsync
                                        requestId
                                        request.Scope.RepositoryId
                                        (ApprovalRequestCommand.RecordDecision requestDecision)
                                        correlationId
                                        $"{responder}"
                                    with
                                | Ok result ->
                                    return!
                                        context
                                        |> Services.result200Ok (GraceReturnValue.Create result.ReturnValue.Request correlationId)
                                | Error failure -> return! context |> Services.result400BadRequest failure
            }

    /// Handles the Grace Server list request.
    let List: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ListApprovalRequestsParameters> context
                let scope = resolveRequestLookupScope context parameters

                let correlationId = Services.getCorrelationId context
                let! requests = ApprovalStore.listRequestsAsync scope parameters.IncludeTerminal correlationId
                let visibleRequests = ResizeArray<ApprovalRequest>()

                for request in requests do
                    let! canObservePromotionSet = canObservePromotionSetScope context request

                    if canObservePromotionSet then visibleRequests.Add request

                return!
                    context
                    |> Services.result200Ok (GraceReturnValue.Create (visibleRequests.ToArray() :> IReadOnlyList<ApprovalRequest>) correlationId)
            }

    /// Handles the Grace Server seed generated request.
    let SeedGenerated: HttpHandler =
        fun _ context ->
            task {
                try
                    if requestSeedEnabled () |> not then
                        return! Services.result404NotFound context
                    else
                        let! parameters = Services.parse<SeedGeneratedApprovalRequestParameters> context

                        let promotionSetId = tryParseGuid parameters.PromotionSetId

                        let attempt =
                            if parameters.StepsComputationAttempt.HasValue then
                                Some parameters.StepsComputationAttempt.Value
                            else
                                None

                        let request =
                            { Grace.Types.Webhooks.ApprovalRequest.Default with
                                ApprovalRequestId =
                                    tryParseGuid parameters.ApprovalRequestId
                                    |> Option.defaultValue ApprovalRequestId.Empty
                                ApprovalPolicyId =
                                    tryParseGuid parameters.ApprovalPolicyId
                                    |> Option.defaultValue ApprovalPolicyId.Empty
                                ApprovalPolicyVersion = parameters.ApprovalPolicyVersion
                                Subject = parameters.Subject
                                Scope =
                                    { scopeFromRequestParameters parameters with
                                        PromotionSetId = promotionSetId
                                        StepsComputationAttempt = attempt
                                        ApprovalPolicyId = tryParseGuid parameters.ApprovalPolicyId
                                        ApprovalPolicyVersion = Some parameters.ApprovalPolicyVersion
                                    }
                                RequiredResponder = parameters.RequiredResponder
                                Status = ApprovalRequestStatus.Pending
                                CreatedBy = Grace.Types.Common.UserId parameters.CreatedBy
                                CreatedAt = getCurrentInstant ()
                            }

                        let correlationId = Services.getCorrelationId context

                        match! ApprovalStore.seedGeneratedRequestAsync request correlationId with
                        | Ok stored ->
                            return!
                                context
                                |> Services.result200Ok (GraceReturnValue.Create stored correlationId)
                        | Error failure -> return! context |> Services.result400BadRequest failure
                with
                | ex ->
                    return!
                        context
                        |> Services.result400BadRequest (
                            Grace.Types.Common.GraceError.CreateWithException ex "Approval request seed failed." (Services.getCorrelationId context)
                        )
            }

    /// Handles the Grace Server show request.
    let Show: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ShowApprovalRequestParameters> context

                match tryParseGuid parameters.ApprovalRequestId with
                | Some requestId ->
                    let scope = resolveRequestLookupScope context parameters

                    let correlationId = Services.getCorrelationId context

                    match! ApprovalStore.tryGetRequestAsync requestId scope correlationId with
                    | Some request ->
                        let! canObservePromotionSet = canObservePromotionSetScope context request

                        if canObservePromotionSet then
                            return!
                                context
                                |> Services.result200Ok (GraceReturnValue.Create request correlationId)
                        else
                            return! Services.result404NotFound context
                    | None -> return! Services.result404NotFound context
                | None -> return! Services.result404NotFound context
            }

    /// Handles the Grace Server approve request.
    let Approve: HttpHandler =
        fun next context ->
            task {
                let! parameters = Services.parse<ApproveApprovalRequestParameters> context
                let fallbackScope = resolveRequestLookupScope context parameters
                return! respond ApprovalDecision.Approve parameters.ApprovalRequestId parameters.Reason parameters.ClientDecisionId fallbackScope next context
            }

    /// Handles the Grace Server reject request.
    let Reject: HttpHandler =
        fun next context ->
            task {
                let! parameters = Services.parse<RejectApprovalRequestParameters> context
                let fallbackScope = resolveRequestLookupScope context parameters
                return! respond ApprovalDecision.Reject parameters.ApprovalRequestId parameters.Reason parameters.ClientDecisionId fallbackScope next context
            }

    /// Handles the Grace Server history request.
    let History: HttpHandler =
        fun _ context ->
            task {
                let! parameters = Services.parse<ApprovalRequestHistoryParameters> context

                match tryParseGuid parameters.ApprovalRequestId with
                | Some requestId ->
                    let scope = resolveRequestLookupScope context parameters
                    let correlationId = Services.getCorrelationId context
                    let! history = ApprovalStore.requestHistoryAsync requestId scope correlationId
                    let visibleHistory = ResizeArray<ApprovalRequest>()

                    for request in history do
                        let! canObservePromotionSet = canObservePromotionSetScope context request

                        if canObservePromotionSet then visibleHistory.Add request

                    return!
                        context
                        |> Services.result200Ok (GraceReturnValue.Create (visibleHistory.ToArray() :> IReadOnlyList<ApprovalRequest>) correlationId)
                | None ->
                    return!
                        context
                        |> Services.result400BadRequest (error context "ApprovalRequestId is required.")
            }
