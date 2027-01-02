namespace Grace.Server

open Giraffe
open Grace.Actors
open Grace.Actors.Extensions.ActorProxy
open Grace.Server.Security
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Extensions
open Grace.Shared.Parameters.PromotionSet
open Grace.Shared.Parameters.Visibility
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open Grace.Types.Authorization
open Grace.Types.PromotionSet
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Contains Grace Server promotion set behavior and supporting helpers.
module PromotionSet =
    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> PromotionSetParameters> = 'T -> ValueTask<Result<unit, QueueError>> array

    /// Treats `new` as an empty promotion-set id and otherwise requires a valid GUID.
    let private parsePromotionSetIdOrNew (rawPromotionSetId: string) =
        if String.IsNullOrWhiteSpace(rawPromotionSetId) then
            Ok(Guid.NewGuid())
        else
            let mutable parsed = Guid.Empty

            if Guid.TryParse(rawPromotionSetId, &parsed) && parsed <> Guid.Empty then
                Ok parsed
            else
                Error QueueError.InvalidPromotionSetId

    /// Validates validate promotion pointers inputs before server processing continues.
    let private validatePromotionPointers (promotionPointers: PromotionPointer list) =
        if promotionPointers.IsEmpty then
            Some "At least one promotion pointer is required."
        else
            promotionPointers
            |> List.tryPick (fun pointer ->
                if pointer.BranchId = BranchId.Empty then
                    Some "PromotionPointer.BranchId must be a non-empty Guid."
                elif pointer.ReferenceId = ReferenceId.Empty then
                    Some "PromotionPointer.ReferenceId must be a non-empty Guid."
                elif pointer.DirectoryVersionId = DirectoryVersionId.Empty then
                    Some "PromotionPointer.DirectoryVersionId must be a non-empty Guid."
                else
                    Option.None)

    let private approvalSubject = "promotion"

    /// Checks visibility and route permissions against the supplied resource.
    let private canPerformOperation (context: HttpContext) operation resource =
        task {
            let principals = PrincipalMapper.getPrincipals context.User
            let claims = PrincipalMapper.getEffectiveClaims context.User
            let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

            match! evaluator.CheckAsync(principals, claims, operation, resource) with
            | Decided(Allowed _) -> return true
            | Decided(Denied _) -> return false
            | CouldNotEvaluate ex -> return AuthorizationMiddleware.failVisibilityCheck context operation resource ex
        }

    /// Checks repository administration even when no PromotionSet remains to supply the scope.
    let internal hasRepositoryAdministration context ownerId organizationId repositoryId =
        canPerformOperation context Operation.RepositoryAdmin (Resource.Repository(ownerId, organizationId, repositoryId))

    /// Converts the authenticated request into caller facts for PromotionSet visibility checks.
    let private getVisibilityCallerAudience (context: HttpContext) (promotionSet: PromotionSetDto) =
        task {
            let callerUserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId

            let! hasRepositoryAdministration = hasRepositoryAdministration context promotionSet.OwnerId promotionSet.OrganizationId promotionSet.RepositoryId

            return { VisibilityCallerAudience.Anonymous with UserId = callerUserId; HasRepositoryAdministration = hasRepositoryAdministration }
        }

    /// Projects durable PromotionSet visibility facts into the shared hidden-as-missing helper shape.
    let private promotionSetVisibilityResource (promotionSet: PromotionSetDto) =
        {
            AuthorityKey = promotionSet.PromotionSetId
            Visibility = promotionSet.Visibility
            Ownership = promotionSet.Ownership
            CreatorUserId = promotionSet.CreatorUserId
        }

    /// Checks whether the current caller may observe a loaded PromotionSet.
    let internal canObservePromotionSet (context: HttpContext) (promotionSet: PromotionSetDto) =
        task {
            let! caller = getVisibilityCallerAudience context promotionSet

            return
                VisibilityAuthorization.canObservePromotionSet caller (fun _ -> VisibilityResourceAudience.None) (promotionSetVisibilityResource promotionSet)
        }

    /// An active grain can answer by PromotionSetId without reading the requested Repository partition.
    let private canObserveRequestedPromotionSet context repositoryId (promotionSet: PromotionSetDto) =
        if promotionSet.RepositoryId <> repositoryId then
            Task.FromResult false
        else
            canObservePromotionSet context promotionSet

    /// Review, Queue and WorkItem treat missing, out-of-scope and hidden PromotionSets alike.
    let internal observableRequestedPromotionSet context repositoryId (promotionSet: PromotionSetDto) =
        task {
            if promotionSet.PromotionSetId = PromotionSetId.Empty then
                return Option.None
            else
                let! visible = canObserveRequestedPromotionSet context repositoryId promotionSet
                return if visible then Some promotionSet else Option.None
        }

    /// Builds the stable route-equivalent missing DTO for unused and hidden private PromotionSet ids.
    let internal missingPromotionSetDtoForRoute () = PromotionSetDto.Default

    /// Builds the route-equivalent missing response for an unobservable PromotionSet.
    let private hiddenPromotionSetReturnValue correlationId = GraceReturnValue.Create (missingPromotionSetDtoForRoute ()) correlationId

    /// Builds the same successful create envelope for hidden duplicate PromotionSet ids as an unused caller-supplied id.
    let internal hiddenPromotionSetCreateReturnValue (context: HttpContext) (parameters: CreatePromotionSetParameters) promotionSetId =
        let graceIds = getGraceIds context
        let correlationId = getCorrelationId context

        let graceReturnValue = GraceReturnValue.Create "Promotion set command succeeded." correlationId

        graceReturnValue
            .enhance(getParametersAsDictionary parameters)
            .enhance(nameof OwnerId, graceIds.OwnerId)
            .enhance(nameof OrganizationId, graceIds.OrganizationId)
            .enhance(nameof RepositoryId, graceIds.RepositoryId)
            .enhance(nameof PromotionSetId, promotionSetId)
            .enhance("Path", context.Request.Path.Value)
        |> ignore

        graceReturnValue

    /// Refuses a private or contributor-owned PromotionSet while this server's contributor-owned work setting is off
    /// (Issue #1248). Either request alone asks for contributor-owned work.
    let internal contributorOwnedPromotionSetRefusal (contributorOwnedWorkEnabled: bool) (parameters: CreatePromotionSetParameters) =
        let asksForContributorOwnedWork =
            match tryParseVisibilityInput parameters.Visibility, tryParseOwnershipInput parameters.Ownership with
            | Some ResourceVisibility.Private, _
            | _, Some ResourceOwnership.ContributorOwned -> true
            | _ -> false

        if asksForContributorOwnedWork && not contributorOwnedWorkEnabled then
            Some(BranchError.getErrorMessage BranchError.ContributorOwnedWorkIsNotEnabled)
        else
            Option.None

    /// Resolves create-time visibility into implemented public/private PromotionSet semantics.
    let internal resolvePromotionSetVisibility (parameters: CreatePromotionSetParameters) =
        let visibility =
            if String.IsNullOrWhiteSpace parameters.Visibility then
                Ok Option.None
            else
                match tryParseVisibilityInput parameters.Visibility with
                | Some parsed -> Ok(Some parsed)
                | Microsoft.FSharp.Core.Option.None -> Error "PromotionSet visibility must be Public or Private."

        let ownership =
            if String.IsNullOrWhiteSpace parameters.Ownership then
                Ok Option.None
            else
                match tryParseOwnershipInput parameters.Ownership with
                | Some parsed -> Ok(Some parsed)
                | Microsoft.FSharp.Core.Option.None -> Error "PromotionSet ownership must be RepositoryOwned or ContributorOwned."

        match visibility, ownership with
        | Error message, _
        | _, Error message -> Error message
        | Ok(Some ResourceVisibility.Private), Ok(Some ResourceOwnership.RepositoryOwned) ->
            Error "Private PromotionSet visibility requires ContributorOwned ownership."
        | Ok(Some ResourceVisibility.Public), Ok(Some ResourceOwnership.ContributorOwned) ->
            Error "ContributorOwned PromotionSet ownership requires Private visibility."
        | Ok(Some ResourceVisibility.Private), _ -> Ok(ResourceVisibility.Private, ResourceOwnership.ContributorOwned)
        | _, Ok(Some ResourceOwnership.ContributorOwned) -> Ok(ResourceVisibility.Private, ResourceOwnership.ContributorOwned)
        | Ok(Some ResourceVisibility.Public), _
        | _, Ok(Some ResourceOwnership.RepositoryOwned)
        | Ok Option.None, Ok Option.None -> Ok(ResourceVisibility.Public, ResourceOwnership.RepositoryOwned)

    /// Implements approval scope from promotion set for the server request pipeline.
    let private approvalScopeFromPromotionSet (promotionSet: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        { ApprovalScope.Default with
            OwnerId = promotionSet.OwnerId
            OrganizationId = promotionSet.OrganizationId
            RepositoryId = promotionSet.RepositoryId
            TargetBranchId = promotionSet.TargetBranchId
            PromotionSetId = Some promotionSet.PromotionSetId
            StepsComputationAttempt = Some promotionSet.StepsComputationAttempt
            ApprovalPolicyId = Some policy.ApprovalPolicyId
            ApprovalPolicyVersion = Some policy.Version
        }

    /// Implements policy snapshot for the server request pipeline.
    let private policySnapshot (policy: ApprovalPolicy) : PromotionSetApprovalPolicySnapshot =
        { PromotionSetApprovalPolicySnapshot.Default with
            ApprovalPolicyId = policy.ApprovalPolicyId
            Version = policy.Version
            Subject = policy.Subject
            OwnerId = policy.Scope.OwnerId
            OrganizationId = policy.Scope.OrganizationId
            RepositoryId = policy.Scope.RepositoryId
            TargetBranchId = policy.Scope.TargetBranchId
            RequiredResponder = policy.RequiredResponder
            TimeoutSeconds = policy.TimeoutSeconds
        }

    /// Implements matching approval policies for the server request pipeline.
    let private matchingApprovalPolicies ownerId organizationId repositoryId targetBranchId correlationId =
        task {
            let scope =
                { ApprovalScope.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; TargetBranchId = targetBranchId }

            let! policies = ApprovalStore.listPolicies scope false correlationId

            return
                policies
                |> Seq.filter (fun (policy: ApprovalPolicy) -> policy.Status = ApprovalPolicyStatus.Enabled)
                |> Seq.filter (fun (policy: ApprovalPolicy) -> String.Equals(policy.Subject, approvalSubject, StringComparison.OrdinalIgnoreCase))
                |> Seq.map policySnapshot
                |> Seq.sortBy (fun policy -> policy.ApprovalPolicyId, policy.Version)
                |> Seq.toList

        }

    /// Represents approval policy snapshot resolver used by Grace Server APIs and background services.
    type ApprovalPolicySnapshotResolver() =
        interface Grace.Actors.IApprovalPolicySnapshotResolver with
            /// Loads approval policies that apply to the promotion set before a promotion apply command is issued.
            member _.GetCurrentApprovalPoliciesForPromotionApply(ownerId, organizationId, repositoryId, targetBranchId, correlationId) =
                matchingApprovalPolicies ownerId organizationId repositoryId targetBranchId correlationId

    /// Implements approval summary from request for the server request pipeline.
    let internal approvalSummaryFromRequest
        (promotionSet: PromotionSetDto)
        (policy: PromotionSetApprovalPolicySnapshot)
        (request: ApprovalRequest option)
        : PromotionSetApprovalSummary
        =
        let baseSummary = PromotionSetApprovalSummary.NotRequired promotionSet.PromotionSetId promotionSet.TargetBranchId promotionSet.StepsComputationAttempt

        /// Implements policy summary for the server request pipeline.
        let policySummary state reason =
            { baseSummary with
                State = state
                ApprovalPolicyId = Some policy.ApprovalPolicyId
                ApprovalRequestId = request |> Option.map (fun approvalRequest -> approvalRequest.ApprovalRequestId)
                RequiredResponder = Some policy.RequiredResponder
                LastDecisionAt =
                    request
                    |> Option.bind (fun approvalRequest -> approvalRequest.Decision |> Option.map (fun decision -> decision.DecidedAt))
                ExpiresAt = request |> Option.bind (fun approvalRequest -> approvalRequest.ExpiresAt)
                Reason = reason
            }

        let now = getCurrentInstant ()

        match request with
        | Option.None -> policySummary PromotionSetApprovalState.Pending (Option.Some "Approval is required before apply can continue.")
        | Option.Some approvalRequest ->
            match approvalRequest.Status with
            | ApprovalRequestStatus.Pending
            | ApprovalRequestStatus.Approved when approvalRequest.ExpiresAt |> Option.exists (fun expiresAt -> expiresAt <= now) ->
                policySummary PromotionSetApprovalState.Stale (Some "Approval request is expired.")
            | ApprovalRequestStatus.Pending -> policySummary PromotionSetApprovalState.Pending (Some "Approval is required before apply can continue.")
            | ApprovalRequestStatus.Approved -> policySummary PromotionSetApprovalState.Approved Option.None
            | ApprovalRequestStatus.Rejected -> policySummary PromotionSetApprovalState.Rejected (Some "Approval request was rejected.")

    /// Implements multiple policies approval summary for the server request pipeline.
    let private multiplePoliciesApprovalSummary (promotionSet: PromotionSetDto) =
        { (PromotionSetApprovalSummary.NotRequired promotionSet.PromotionSetId promotionSet.TargetBranchId promotionSet.StepsComputationAttempt) with
            State = PromotionSetApprovalState.Stale
            Reason = Some "Multiple enabled approval policies match promotion apply scope; apply requires exactly one."
        }

    /// Implements invalid policy approval summary for the server request pipeline.
    let private invalidPolicyApprovalSummary (promotionSet: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        { (PromotionSetApprovalSummary.NotRequired promotionSet.PromotionSetId promotionSet.TargetBranchId promotionSet.StepsComputationAttempt) with
            State = PromotionSetApprovalState.Stale
            ApprovalPolicyId = Some policy.ApprovalPolicyId
            RequiredResponder = Some policy.RequiredResponder
            Reason = Some "Approval policy is invalid for apply because RequiredResponder is blank or policy identity is invalid."
        }

    /// Summarize the same policy snapshots used by Apply.
    let internal summaryForPolicies matchingPolicies (promotionSet: PromotionSetDto) correlationId =
        task {
            match Grace.Actors.PromotionSet.selectApprovalPolicyOrInvalid promotionSet matchingPolicies with
            | Error(Grace.Actors.PromotionSet.InvalidMatchingApprovalPolicy policy) -> return invalidPolicyApprovalSummary promotionSet policy
            | Error(Grace.Actors.PromotionSet.MultipleMatchingApprovalPolicies _) -> return multiplePoliciesApprovalSummary promotionSet
            | Ok Option.None ->
                return PromotionSetApprovalSummary.NotRequired promotionSet.PromotionSetId promotionSet.TargetBranchId promotionSet.StepsComputationAttempt
            | Ok(Option.Some policy) ->
                let scope = approvalScopeFromPromotionSet promotionSet policy

                let requestTemplate =
                    { ApprovalRequest.Default with
                        ApprovalPolicyId = policy.ApprovalPolicyId
                        ApprovalPolicyVersion = policy.Version
                        Subject = approvalSubject
                        Scope = scope
                        RequiredResponder = policy.RequiredResponder
                    }

                let approvalRequestId = ApprovalStore.buildGeneratedApprovalRequestId requestTemplate
                let! request = ApprovalStore.tryGetRequestAsync approvalRequestId scope correlationId

                match request with
                | Option.Some approvalRequest when
                    approvalRequest.ApprovalPolicyId = policy.ApprovalPolicyId
                    && approvalRequest.ApprovalPolicyVersion = policy.Version
                    && approvalRequest.Subject = approvalSubject
                    && approvalRequest.RequiredResponder = policy.RequiredResponder
                    && approvalRequest.Scope = scope
                    ->
                    return approvalSummaryFromRequest promotionSet policy (Option.Some approvalRequest)
                | Option.Some approvalRequest ->
                    return
                        { approvalSummaryFromRequest promotionSet policy (Option.Some approvalRequest) with
                            State = PromotionSetApprovalState.Stale
                            Reason = Option.Some "Approval request is not valid for the current apply attempt."
                        }
                | Option.None -> return approvalSummaryFromRequest promotionSet policy Option.None
        }

    /// Check the entire replacement before the actor records any inputs. Base verification stays in recomputation.
    let internal canSubmitInputPromotions
        (context: HttpContext)
        (repositoryId: RepositoryId)
        (readReference: ReferenceId -> Task<Grace.Types.Reference.ReferenceDto>)
        (readBranch: BranchId -> Task<Grace.Types.Branch.BranchDto>)
        (pointers: PromotionPointer list)
        =
        task {
            let mutable accepted = true
            use inputs = (pointers :> seq<_>).GetEnumerator()

            while accepted && inputs.MoveNext() do
                let pointer = inputs.Current
                let! promotion = readReference pointer.ReferenceId

                match Grace.Actors.PromotionSet.validateInputPromotion repositoryId pointer promotion with
                | Error _ -> accepted <- false
                | Ok _ ->
                    let! branch = readBranch pointer.BranchId

                    if
                        branch.BranchId <> pointer.BranchId
                        || branch.RepositoryId <> repositoryId
                        || branch.DeletedAt.IsSome
                    then
                        accepted <- false
                    else
                        let! visible = BranchAudience.canObserveReferenceInBranch context branch promotion
                        accepted <- visible

            return accepted
        }

    /// Returns the first conflict-resolution route error without exposing hidden PromotionSet state.
    let internal tryGetConflictResolutionPrecheckError (isObservable: bool) (currentPromotionSet: PromotionSetDto) (correlationId: CorrelationId) =
        if currentPromotionSet.PromotionSetId = PromotionSetId.Empty || not isObservable then
            GraceError.Create "PromotionSet does not exist." correlationId |> Option.Some
        elif currentPromotionSet.Status <> PromotionSetStatus.Blocked then
            GraceError.Create "PromotionSet is not blocked for conflict resolution." correlationId
            |> Option.Some
        else
            Option.None

    /// Only visible PromotionSets can produce a permission error. Each route keeps its own missing response.
    [<RequireQualifiedAccess>]
    type private Access =
        | Missing
        | Forbidden
        | Granted

    /// Check visibility before asking for permission on the scope recorded by the PromotionSet.
    let private checkAccess context repositoryId (promotionSet: PromotionSetDto) permission =
        task {
            if promotionSet.PromotionSetId = PromotionSetId.Empty then
                return Access.Missing
            else
                let! visible = canObserveRequestedPromotionSet context repositoryId promotionSet

                if not visible then
                    return Access.Missing
                else
                    let operation, resource = permission promotionSet
                    let! allowed = canPerformOperation context operation resource
                    return if allowed then Access.Granted else Access.Forbidden
        }

    /// Reading a PromotionSet requires access to its Repository, including for named reviewers.
    let private readPermission (dto: PromotionSetDto) = Operation.RepositoryRead, Resource.Repository(dto.OwnerId, dto.OrganizationId, dto.RepositoryId)

    /// Changes require write access to the Branch receiving the Promotion.
    let private writePermission (dto: PromotionSetDto) =
        Operation.BranchWrite, Resource.Branch(dto.OwnerId, dto.OrganizationId, dto.RepositoryId, dto.TargetBranchId)

    /// Create has its own route permission. Restart keeps its existing visibility check.
    let private processCommand<'T when 'T :> PromotionSetParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (promotionSetId: PromotionSetId)
        (command: PromotionSetCommand)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let metadata = createMetadata context
            let parameterDictionary = getParametersAsDictionary parameters
            let validationResults = validations parameters
            let! validationsPassed = validationResults |> allPass

            if validationsPassed then
                let actorProxy = PromotionSet.CreateActorProxy promotionSetId graceIds.RepositoryId correlationId

                let! access =
                    match command with
                    | PromotionSetCommand.CreatePromotionSet _ -> Task.FromResult(Access.Granted, Option.None)
                    | _ ->
                        task {
                            let! promotionSet =
                                match command with
                                | PromotionSetCommand.RestartRecompute _
                                | PromotionSetCommand.RecomputeStepsIfStale _
                                | PromotionSetCommand.Apply _ -> actorProxy.GetForOperation()
                                | _ -> actorProxy.Get correlationId

                            let! decision =
                                match command with
                                | PromotionSetCommand.RestartRecompute _ ->
                                    task {
                                        if promotionSet.PromotionSetId = PromotionSetId.Empty then
                                            return Access.Missing
                                        else
                                            let! visible = canObserveRequestedPromotionSet context graceIds.RepositoryId promotionSet
                                            return if visible then Access.Granted else Access.Missing
                                    }
                                | _ -> checkAccess context graceIds.RepositoryId promotionSet writePermission

                            match decision, command with
                            | Access.Forbidden, _ -> return decision, Option.None
                            | _, PromotionSetCommand.ResolveConflicts _ ->
                                return decision, tryGetConflictResolutionPrecheckError (decision = Access.Granted) promotionSet correlationId
                            | _ -> return decision, Option.None
                        }

                match access with
                | Access.Forbidden, _ -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
                | _, Some error -> return! context |> result400BadRequest error
                | Access.Missing, Option.None ->
                    let graceError =
                        (GraceError.Create "PromotionSet does not exist." correlationId)
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof PromotionSetId, promotionSetId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result400BadRequest graceError
                | Access.Granted, Option.None ->
                    match command with
                    | PromotionSetCommand.CreatePromotionSet(createdPromotionSetId,
                                                             ownerId,
                                                             organizationId,
                                                             repositoryId,
                                                             targetBranchId,
                                                             visibility,
                                                             ownership,
                                                             creatorUserId) ->
                        metadata.Properties[nameof PromotionSetId] <- $"{createdPromotionSetId}"
                        metadata.Properties[nameof OwnerId] <- $"{ownerId}"
                        metadata.Properties[nameof OrganizationId] <- $"{organizationId}"
                        metadata.Properties[nameof RepositoryId] <- $"{repositoryId}"
                        metadata.Properties[nameof BranchId] <- $"{targetBranchId}"
                        metadata.Properties["TargetBranchId"] <- $"{targetBranchId}"
                        metadata.Properties["Visibility"] <- $"{visibility}"
                        metadata.Properties["Ownership"] <- $"{ownership}"

                        creatorUserId
                        |> Option.iter (fun creator -> metadata.Properties["CreatorUserId"] <- $"{creator}")
                    | _ -> ()

                    let! commandResult =
                        match command with
                        | PromotionSetCommand.CreatePromotionSet(createdPromotionSetId,
                                                                 ownerId,
                                                                 organizationId,
                                                                 repositoryId,
                                                                 targetBranchId,
                                                                 visibility,
                                                                 ownership,
                                                                 creatorUserId) ->
                            actorProxy.CreatePromotionSet(
                                createdPromotionSetId,
                                ownerId,
                                organizationId,
                                repositoryId,
                                targetBranchId,
                                visibility,
                                ownership,
                                creatorUserId,
                                metadata
                            )
                        | PromotionSetCommand.UpdateInputPromotions pointers ->
                            task {
                                /// Read the stored Promotion in the request's Repository.
                                let readReference id = (Reference.CreateActorProxy id graceIds.RepositoryId correlationId).Get correlationId

                                /// Read its Branch for the caller's audience check.
                                let readBranch id = (Branch.CreateActorProxy id graceIds.RepositoryId correlationId).Get correlationId

                                let! accepted = canSubmitInputPromotions context graceIds.RepositoryId readReference readBranch pointers

                                if accepted then
                                    return! actorProxy.Handle command metadata
                                else
                                    return Error(GraceError.Create Grace.Actors.PromotionSet.InputPromotionNotFoundMessage correlationId)
                            }
                        | PromotionSetCommand.RestartRecompute expected -> actorProxy.RestartRecompute expected metadata
                        | PromotionSetCommand.RecomputeStepsIfStale reason -> actorProxy.Recompute reason metadata
                        | PromotionSetCommand.Apply([], caller) -> actorProxy.Apply caller metadata
                        | _ -> actorProxy.Handle command metadata

                    match commandResult with
                    | Ok graceReturnValue ->
                        graceReturnValue
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof PromotionSetId, promotionSetId)
                            .enhance("Path", context.Request.Path.Value)
                        |> ignore

                        return! context |> result200Ok graceReturnValue
                    | Error graceError ->
                        graceError
                            .enhance(parameterDictionary)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof PromotionSetId, promotionSetId)
                            .enhance("Path", context.Request.Path.Value)
                        |> ignore

                        if graceError.Error = Grace.Actors.PromotionSet.PoliciesUnavailable then
                            return! context |> returnResult StatusCodes.Status503ServiceUnavailable graceError
                        elif graceError.Error = Grace.Actors.PromotionSet.OperationInProgress then
                            return! context |> returnResult StatusCodes.Status409Conflict graceError
                        else
                            return! context |> result400BadRequest graceError
            else
                let! validationError = validationResults |> getFirstError

                // Preserve the conflict route's missing response without looking up an empty ID.
                let message =
                    match command, validationError with
                    | PromotionSetCommand.ResolveConflicts _, Some QueueError.InvalidPromotionSetId when promotionSetId = PromotionSetId.Empty ->
                        "PromotionSet does not exist."
                    | _ -> QueueError.getErrorMessage validationError

                return! context |> result400BadRequest (GraceError.Create message correlationId)
        }

    /// Reports whether the receiving Branch has moved since these steps were computed. A failed check gives no answer, so
    /// the PromotionSet can still be read and nobody is told that its steps are current.
    let private tryReadStepsOutOfDate (promotionSet: PromotionSetDto) correlationId =
        task {
            try
                return! Grace.Actors.PromotionSet.readStepsOutOfDate promotionSet correlationId
            with ex ->
                let loggerFactory =
                    if isNull ApplicationContext.loggerFactory then
                        NullLoggerFactory.Instance :> ILoggerFactory
                    else
                        ApplicationContext.loggerFactory

                let log = loggerFactory.CreateLogger("PromotionSet.Server")

                log.LogWarning(
                    ex,
                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Could not check whether the steps of PromotionSetId {PromotionSetId} are out of date.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    correlationId,
                    promotionSet.PromotionSetId
                )

                return Option.None
        }

    /// Coordinates process get processing for Grace Server.
    let private processGet (context: HttpContext) (parameters: GetPromotionSetParameters) (promotionSetId: PromotionSetId) =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let actorProxy = PromotionSet.CreateActorProxy promotionSetId graceIds.RepositoryId correlationId
            let! promotionSet = actorProxy.Get correlationId

            let! access = checkAccess context graceIds.RepositoryId promotionSet readPermission

            match access with
            | Access.Missing -> return! context |> result200Ok (hiddenPromotionSetReturnValue correlationId)
            | Access.Forbidden -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
            | Access.Granted ->
                let! inspection =
                    task {
                        match parameters.ConflictInspection with
                        | Option.None -> return Ok Option.None
                        | Some request ->
                            let summary =
                                request.PageSize = 0
                                && request.Offset = 0
                                && String.IsNullOrEmpty request.Path
                                && String.IsNullOrEmpty request.BlockedCorrelationId

                            if
                                request.Offset < 0
                                || request.PageSize < 0
                                || request.PageSize > 1000
                                || (request.Offset > 0
                                    && (request.PageSize = 0
                                        || String.IsNullOrWhiteSpace request.BlockedCorrelationId
                                        || not (String.IsNullOrEmpty request.Path)))
                            then
                                return Error "Invalid conflict page. Continuations require the blocked correlation ID and a page size from 1 to 1000."
                            elif
                                promotionSet.Status <> PromotionSetStatus.Blocked
                                && String.IsNullOrEmpty request.BlockedCorrelationId
                            then
                                return Ok Option.None
                            else
                                let! page = actorProxy.InspectConflicts request correlationId

                                if page.IsNone && not summary then
                                    return Error "The blocked computation changed or has no recorded details. Refresh the conflict summary."
                                else
                                    return Ok page
                    }

                match inspection with
                | Error message -> return! context |> result400BadRequest (GraceError.Create message correlationId)
                | Ok page ->
                    let! policies =
                        matchingApprovalPolicies
                            promotionSet.OwnerId
                            promotionSet.OrganizationId
                            promotionSet.RepositoryId
                            promotionSet.TargetBranchId
                            correlationId

                    let! approvalSummary = summaryForPolicies policies promotionSet correlationId
                    let! stepsOutOfDate = tryReadStepsOutOfDate promotionSet correlationId

                    let graceReturnValue =
                        (GraceReturnValue.Create promotionSet correlationId)
                            .enhance(getParametersAsDictionary parameters)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance(nameof PromotionSetId, promotionSetId)
                            .enhance("ApprovalSummary", approvalSummary)
                            .enhance("Path", context.Request.Path.Value)

                    graceReturnValue.Properties.Remove "parameter:ConflictInspection" |> ignore

                    page
                    |> Option.iter (fun value -> graceReturnValue.enhance ("ConflictInspection", value) |> ignore)

                    stepsOutOfDate
                    |> Option.iter (fun value -> graceReturnValue.enhance ("StepsOutOfDate", value) |> ignore)

                    return! context |> result200Ok graceReturnValue
        }

    /// Coordinates process get events processing for Grace Server.
    let private processGetEvents (context: HttpContext) (parameters: GetPromotionSetEventsParameters) (promotionSetId: PromotionSetId) =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let actorProxy = PromotionSet.CreateActorProxy promotionSetId graceIds.RepositoryId correlationId
            let! promotionSet = actorProxy.Get correlationId

            let! access = checkAccess context graceIds.RepositoryId promotionSet readPermission

            match access with
            | Access.Forbidden -> return! RequestErrors.FORBIDDEN "Forbidden." earlyReturn context
            | Access.Missing
            | Access.Granted ->
                let! events =
                    if access = Access.Granted then
                        actorProxy.GetEvents correlationId
                    else
                        Task.FromResult(ResizeArray<PromotionSetEvent>() :> IReadOnlyList<PromotionSetEvent>)

                let graceReturnValue =
                    (GraceReturnValue.Create events correlationId)
                        .enhance(getParametersAsDictionary parameters)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof PromotionSetId, promotionSetId)
                        .enhance("Path", context.Request.Path.Value)

                return! context |> result200Ok graceReturnValue
        }

    /// Creates a promotion set.
    let Create: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<CreatePromotionSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                match contributorOwnedPromotionSetRefusal (ApplicationContext.ContributorOwnedWorkEnabled()) parameters with
                | Some refusal ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create refusal (getCorrelationId context))
                | Option.None ->
                    match parsePromotionSetIdOrNew parameters.PromotionSetId with
                    | Error validationError ->
                        return!
                            context
                            |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage validationError) (getCorrelationId context))
                    | Ok promotionSetId ->
                        /// Implements validations for the server request pipeline.
                        let validations (_: CreatePromotionSetParameters) =
                            [|
                                Guid.isValidAndNotEmptyGuid parameters.TargetBranchId QueueError.InvalidTargetBranchId
                            |]

                        match resolvePromotionSetVisibility parameters with
                        | Error errorMessage ->
                            return!
                                context
                                |> result400BadRequest (GraceError.Create errorMessage (getCorrelationId context))
                        | Ok(visibility, ownership) ->
                            let creatorUserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId

                            match RequiredInputs.parseId parameters.TargetBranchId QueueError.InvalidTargetBranchId with
                            | Error error ->
                                return!
                                    context
                                    |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                            | Ok targetBranchId ->
                                let command =
                                    PromotionSetCommand.CreatePromotionSet(
                                        promotionSetId,
                                        graceIds.OwnerId,
                                        graceIds.OrganizationId,
                                        graceIds.RepositoryId,
                                        targetBranchId,
                                        visibility,
                                        ownership,
                                        creatorUserId
                                    )

                                let correlationId = getCorrelationId context
                                let actorProxy = PromotionSet.CreateActorProxy promotionSetId graceIds.RepositoryId correlationId
                                let! existingPromotionSet = actorProxy.Get correlationId

                                if existingPromotionSet.PromotionSetId = PromotionSetId.Empty then
                                    return! processCommand context parameters validations promotionSetId command
                                else
                                    let! isObservable = canObserveRequestedPromotionSet context graceIds.RepositoryId existingPromotionSet

                                    if isObservable then
                                        return! processCommand context parameters validations promotionSetId command
                                    else
                                        return!
                                            context
                                            |> result200Ok (hiddenPromotionSetCreateReturnValue context parameters promotionSetId)
            }

    /// Gets a promotion set.
    let Get: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<GetPromotionSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: GetPromotionSetParameters) =
                    [|
                        RequiredInputs.validateId parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let promotionSetId = Guid.Parse(parameters.PromotionSetId)
                    return! processGet context parameters promotionSetId
                else
                    let! validationError = validationResults |> getFirstError

                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage validationError) correlationId)
            }

    /// Gets all promotion set events.
    let GetEvents: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<GetPromotionSetEventsParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: GetPromotionSetEventsParameters) =
                    [|
                        RequiredInputs.validateId parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let promotionSetId = Guid.Parse(parameters.PromotionSetId)
                    return! processGetEvents context parameters promotionSetId
                else
                    let! validationError = validationResults |> getFirstError

                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage validationError) correlationId)
            }

    /// Updates the input promotion pointers for a promotion set.
    let UpdateInputPromotions: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                let! parameters = context |> parse<UpdatePromotionSetInputPromotionsParameters>

                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: UpdatePromotionSetInputPromotionsParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                match validatePromotionPointers parameters.PromotionPointers with
                | Option.Some errorMessage -> return! context |> result400BadRequest (GraceError.Create errorMessage correlationId)
                | Option.None ->
                    match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                    | Error error ->
                        return!
                            context
                            |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                    | Ok promotionSetId ->
                        let command = PromotionSetCommand.UpdateInputPromotions parameters.PromotionPointers
                        return! processCommand context parameters validations promotionSetId command
            }

    /// Hide inaccessible sets exactly like unused ids and never consult their process records.
    let RecomputeStatus: HttpHandler =
        fun _ context ->
            task {
                let ids = getGraceIds context
                let correlation = getCorrelationId context
                let! parameters = context |> parse<RecomputeStatusParameters>

                match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) correlation)
                | Ok id ->
                    let actor = PromotionSet.CreateActorProxy id ids.RepositoryId correlation
                    let! dto = actor.GetForOperation()

                    let! visible =
                        if dto.PromotionSetId = PromotionSetId.Empty then
                            Task.FromResult false
                        else
                            canObserveRequestedPromotionSet context ids.RepositoryId dto

                    let! status =
                        if visible then
                            actor.RecomputeStatus()
                        else
                            Task.FromResult
                                {
                                    RecomputeStatus = Grace.Types.PromotionSet.RecomputeStatus.NotComputing
                                    RestartAttemptId = System.Text.Json.Serialization.Skippable.Skip
                                }

                    return! context |> result200Ok (GraceReturnValue.Create status correlation)
            }

    /// Require the token supplied by an explicit status inspection.
    let RestartRecompute: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<RestartRecomputeParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: RestartRecomputeParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                | Ok _ when parameters.ExpectedAttemptId = Guid.Empty ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create "ExpectedAttemptId is required." (getCorrelationId context))
                | Ok promotionSetId ->
                    return! processCommand context parameters validations promotionSetId (PromotionSetCommand.RestartRecompute parameters.ExpectedAttemptId)
            }

    /// Requests server-side recomputation for a promotion set.
    let Recompute: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<RecomputePromotionSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: RecomputePromotionSetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                | Ok promotionSetId ->
                    let reason =
                        if String.IsNullOrWhiteSpace(parameters.Reason) then
                            Option.None
                        else
                            Option.Some parameters.Reason

                    let command = PromotionSetCommand.RecomputeStepsIfStale reason
                    return! processCommand context parameters validations promotionSetId command
            }

    /// The server host alone binds this Service. No binding is installed until a processor is hosted.
    type internal QueueProcessorIdentity = QueueProcessorIdentity of Principal

    /// Read only the exact Repository's current assignments. Inherited permissions cannot authorize dispatch.
    let private queuePublisher scope correlationId =
        task {
            try
                match ApplicationContext.serviceProvider.GetService(typeof<QueueProcessorIdentity>) with
                | :? QueueProcessorIdentity as binding ->
                    let (QueueProcessorIdentity principal) = binding

                    if
                        principal.PrincipalType <> PrincipalType.Service
                        || String.IsNullOrWhiteSpace principal.PrincipalId
                        || String.Equals(principal.PrincipalId, Constants.GraceSystemUser, StringComparison.OrdinalIgnoreCase)
                    then
                        return Error(GraceError.Create "Invalid queue processor identity." correlationId)
                    else
                        let! assignments = PermissionEvaluatorDefaults.getAssignmentsForScope (scope, correlationId)

                        let granted =
                            assignments
                            |> List.exists (fun assignment ->
                                assignment.Scope = scope
                                && assignment.Principal = principal
                                && String.Equals(assignment.RoleId, Authorization.RoleCatalog.QueueProcessor, StringComparison.OrdinalIgnoreCase))

                        if granted then
                            return Ok principal.PrincipalId
                        else
                            return Error(GraceError.Create "Queue processor is not authorized for this Repository." correlationId)
                | _ -> return Error(GraceError.Create "Queue processor is not bound." correlationId)
            with _ ->
                return Error(GraceError.Create "Queue processor authorization is unavailable." correlationId)
        }

    /// Dispatch one selected head using ordinary Apply. A snapshot cannot exclude concurrent queue changes.
    /// Keep Apply outside the grant lookup's error handler because publication may already have started.
    let internal applyQueuedHead repositoryId branchId promotionSetId =
        task {
            let correlationId = generateCorrelationId ()
            let queue = PromotionQueue.CreateActorProxy branchId repositoryId correlationId
            let! queueJson = queue.GetForRoute correlationId
            let snapshot = deserialize<Grace.Types.Queue.PromotionQueue> queueJson

            if
                snapshot.TargetBranchId <> branchId
                || snapshot.State <> Grace.Types.Queue.QueueState.Idle
                || snapshot.RunningPromotionSetId.IsSome
                || List.tryHead snapshot.PromotionSetIds <> Some promotionSetId
            then
                return Error(GraceError.Create "PromotionSet is not the idle queue head." correlationId)
            else
                let actor = PromotionSet.CreateActorProxy promotionSetId repositoryId correlationId
                let! dto = actor.Get correlationId

                if
                    dto.PromotionSetId <> promotionSetId
                    || dto.RepositoryId <> repositoryId
                    || dto.TargetBranchId <> branchId
                    || dto.DeletedAt.IsSome
                    || dto.Status <> PromotionSetStatus.Ready
                    || dto.StepsComputationStatus <> StepsComputationStatus.Computed
                then
                    return Error(GraceError.Create "Queued PromotionSet is not ready." correlationId)
                else
                    match! queuePublisher (Scope.Repository(dto.OwnerId, dto.OrganizationId, dto.RepositoryId)) correlationId with
                    | Error error -> return Error error
                    | Ok publisher -> return! actor.Apply Option.None (EventMetadata.New correlationId publisher)
        }

    /// Applies a promotion set.
    let Apply: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<ApplyPromotionSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: ApplyPromotionSetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                | Ok promotionSetId ->
                    // Event metadata names an identity without a name claim, such as a personal access token, "http".
                    let callerUserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId

                    let command = PromotionSetCommand.Apply([], callerUserId)
                    return! processCommand context parameters validations promotionSetId command
            }

    /// Resolves blocked conflicts for a promotion set.
    let ResolveConflicts (routePromotionSetId: PromotionSetId) : HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context

                let! parameters = context |> parse<ResolvePromotionSetConflictsParameters>

                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString
                parameters.PromotionSetId <- $"{routePromotionSetId}"

                /// Implements validations for the server request pipeline.
                let validations (_: ResolvePromotionSetConflictsParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                if String.IsNullOrWhiteSpace parameters.BlockedCorrelationId then
                    return!
                        context
                        |> result400BadRequest (GraceError.Create "BlockedCorrelationId is required." correlationId)
                elif parameters.Decisions.IsEmpty then
                    return!
                        context
                        |> result400BadRequest (GraceError.Create "At least one conflict resolution decision is required." correlationId)
                else
                    let mutable stepId = Guid.Empty

                    if not (Guid.TryParse(parameters.StepId, &stepId) && stepId <> Guid.Empty) then
                        return!
                            context
                            |> result400BadRequest (
                                GraceError.Create (ValidationResultError.getErrorMessage ValidationResultError.InvalidPromotionSetStepId) correlationId
                            )
                    else
                        let command = PromotionSetCommand.ResolveConflicts(stepId, parameters.BlockedCorrelationId, parameters.Decisions)
                        return! processCommand context parameters validations routePromotionSetId command
            }

    /// Logically deletes a promotion set.
    let Delete: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<DeletePromotionSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: DeletePromotionSetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.PromotionSetId QueueError.InvalidPromotionSetId
                    |]

                match RequiredInputs.parseId parameters.PromotionSetId QueueError.InvalidPromotionSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId context))
                | Ok promotionSetId ->
                    let command = PromotionSetCommand.DeleteLogical(parameters.Force, DeleteReason parameters.DeleteReason)
                    return! processCommand context parameters validations promotionSetId command
            }
