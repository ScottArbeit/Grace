namespace Grace.Server.Security

open Grace.Server
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open System
open System.Threading
open System.Threading.Tasks

/// Reads the Branch-scope role assignments that let a caller observe a contributor-owned private Branch.
type IBranchScopeRoleReader =
    /// Lists the Branches in the Repository whose Branch-scope assignments name any of the principals. The list comes
    /// from a Cosmos DB query that can lag a grant or revoke, so it only proposes candidates.
    abstract member ReadCandidatesAsync: repositoryId: RepositoryId * principals: Principal list * cancellationToken: CancellationToken -> Task<Set<BranchId>>

    /// Reads one Branch scope's assignments from its AccessControl actor, which holds every completed grant and revoke.
    abstract member ReadAssignmentsAsync: scope: Scope * correlationId: CorrelationId -> Task<RoleAssignment list>

/// Proposes candidates with the by-Principal Cosmos DB query and confirms them through the AccessControl actor.
type BranchScopeRoleReader() =
    interface IBranchScopeRoleReader with
        /// Runs the single-partition query from Issue #1410.
        member _.ReadCandidatesAsync(repositoryId, principals, cancellationToken) =
            Grace.Actors.Services.readBranchIdsForPrincipals repositoryId principals cancellationToken

        /// Loads the scope's assignments the same way the permission evaluator does.
        member _.ReadAssignmentsAsync(scope, correlationId) = PermissionEvaluatorDefaults.getAssignmentsForScope (scope, correlationId)

/// Decides whether a caller can observe a Branch, and the References read through it, with the Branch-scope rule from
/// Issue #1247: the creator, a caller with RepositoryAdmin, or a caller holding any role at the Branch's own scope.
/// Each request checks RepositoryAdmin at most once and runs the candidate query at most once per Repository, so the
/// work does not grow with the number of Branches it decides.
module BranchAudience =

    /// Returns the request's task for `key`, starting it on first use, so concurrent and repeated callers share one read.
    let private once<'T> (context: HttpContext) (key: string) (start: unit -> Task<'T>) : Task<'T> =
        match context.Items.TryGetValue key with
        | true, (:? Task<'T> as started) -> started
        | _ ->
            let started = start ()
            context.Items[key] <- box started
            started

    /// Projects a Branch's durable visibility facts into the shared visibility resource shape.
    let branchResource (branchDto: BranchDto) =
        let creatorUserId = if branchDto.UserId = UserId String.Empty then None else Some branchDto.UserId

        { AuthorityKey = branchDto.BranchId; Visibility = branchDto.Visibility; Ownership = branchDto.Ownership; CreatorUserId = creatorUserId }

    /// Projects a Reference's durable visibility facts into the shared visibility resource shape.
    let referenceResource (referenceDto: ReferenceDto) =
        {
            AuthorityKey = referenceDto.ReferenceId
            Visibility = referenceDto.Visibility
            Ownership = referenceDto.Ownership
            CreatorUserId = referenceDto.CreatorUserId
        }

    /// Checks RepositoryAdmin over the Repository once per request and returns the caller's audience facts.
    let getRepositoryCallerAudience (context: HttpContext) (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) =
        once context $"Grace.Server.BranchAudience.Caller:{repositoryId}" (fun () ->
            task {
                let callerUserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId

                let resource = Resource.Repository(ownerId, organizationId, repositoryId)
                let principals = PrincipalMapper.getPrincipals context.User
                let claims = PrincipalMapper.getEffectiveClaims context.User
                let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                let! hasRepositoryAdministration =
                    task {
                        match! evaluator.CheckAsync(principals, claims, Operation.RepositoryAdmin, resource) with
                        | Decided(Allowed _) -> return true
                        | Decided(Denied _) -> return false
                        | CouldNotEvaluate ex -> return AuthorizationMiddleware.failVisibilityCheck context Operation.RepositoryAdmin resource ex
                    }

                return { VisibilityCallerAudience.Anonymous with UserId = callerUserId; HasRepositoryAdministration = hasRepositoryAdministration }
            })

    /// Checks RepositoryAdmin over the Branch's Repository once per request and returns the caller's audience facts.
    let getCallerAudience (context: HttpContext) (branchDto: BranchDto) =
        getRepositoryCallerAudience context branchDto.OwnerId branchDto.OrganizationId branchDto.RepositoryId

    /// Reads, once per request, the Branches in the Repository whose Branch-scope assignments name one of the caller's
    /// principals. The list comes from a query that can lag a grant or revoke, so it only proposes candidates: a caller
    /// still needs the AccessControl actor's confirmation for each Branch.
    let readBranchScopeCandidates (context: HttpContext) (repositoryId: RepositoryId) =
        once context $"Grace.Server.BranchAudience.Candidates:{repositoryId}" (fun () ->
            let reader = context.RequestServices.GetRequiredService<IBranchScopeRoleReader>()
            reader.ReadCandidatesAsync(repositoryId, PrincipalMapper.getPrincipals context.User, context.RequestAborted))

    /// Checks whether the caller holds any role at the Branch's own scope. The candidate query runs once per request;
    /// a Branch it proposes is confirmed from the AccessControl actor, so a revoke that the query has not yet reflected
    /// never reveals the Branch. A request reads one actor per proposed Branch it decides, so actor reads grow with the
    /// Branches the caller holds a role on, not with the Branches it cannot see. A check that can't run fails the request
    /// rather than answering hidden.
    let private holdsBranchScopeRole (context: HttpContext) (branchDto: BranchDto) =
        once context $"Grace.Server.BranchAudience.Holds:{branchDto.RepositoryId}:{branchDto.BranchId}" (fun () ->
            task {
                let resource = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)

                try
                    let reader = context.RequestServices.GetRequiredService<IBranchScopeRoleReader>()
                    let principals = PrincipalMapper.getPrincipals context.User

                    let! candidates = readBranchScopeCandidates context branchDto.RepositoryId

                    if not (candidates.Contains branchDto.BranchId) then
                        return false
                    else
                        let scope = Scope.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)
                        let! assignments = reader.ReadAssignmentsAsync(scope, Services.getCorrelationId context)

                        return
                            assignments
                            |> List.exists (fun assignment -> principals |> List.contains assignment.Principal)
                with ex ->
                    return AuthorizationMiddleware.failVisibilityCheck context Operation.BranchRead resource ex
            })

    /// Runs, for this request, every permission check that could decide a Reference on the Branch. A read that loads only the
    /// References matching what the caller asked for calls this first. Otherwise, while permission checks can't run, a hidden
    /// match would fail the request and a missing one would not, which tells the caller that the hidden one exists.
    let resolveBranchAudience (context: HttpContext) (branchDto: BranchDto) =
        task {
            let! caller = getCallerAudience context branchDto

            if not caller.HasRepositoryAdministration then
                let! _ = holdsBranchScopeRole context branchDto
                ()
        }

    /// Decides with the least authority first: the caller's identity alone, then RepositoryAdmin, then the Branch-scope
    /// role. Each step only widens what the caller observes, so a step runs only when the previous one left something
    /// hidden. Public and Repository-owned content, and the creator's own, need no read.
    let private decideWithBranchAudience
        (context: HttpContext)
        (branchDto: BranchDto)
        (decide: VisibilityCallerAudience -> VisibilityResourceAudience -> 'T)
        (isComplete: 'T -> bool)
        =
        task {
            let identifiedCaller = { VisibilityCallerAudience.Anonymous with UserId = PrincipalMapper.tryGetUserId context.User |> Option.map UserId }

            let byIdentity = decide identifiedCaller VisibilityResourceAudience.None

            if isComplete byIdentity then
                return byIdentity
            else
                let! caller = getCallerAudience context branchDto
                let withoutRole = decide caller VisibilityResourceAudience.None

                if isComplete withoutRole then
                    return withoutRole
                else
                    let! holds = holdsBranchScopeRole context branchDto

                    return
                        if holds then
                            decide caller { VisibilityResourceAudience.None with HasBranchScopeRole = true }
                        else
                            withoutRole
        }

    /// Checks whether the caller can observe the Branch.
    let canObserveBranch (context: HttpContext) (branchDto: BranchDto) =
        let resource = branchResource branchDto
        decideWithBranchAudience context branchDto (fun caller audience -> VisibilityAuthorization.canObserveBranch caller (fun _ -> audience) resource) id

    /// Checks whether the caller has BranchRead on the Branch, once per request. A route's own permission check covers only
    /// the Branch the request names, so a handler that returns data from another Branch asks here first.
    let hasBranchRead (context: HttpContext) (branchDto: BranchDto) =
        once context $"Grace.Server.BranchAudience.BranchRead:{branchDto.RepositoryId}:{branchDto.BranchId}" (fun () ->
            task {
                let resource = Resource.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)
                let principals = PrincipalMapper.getPrincipals context.User
                let claims = PrincipalMapper.getEffectiveClaims context.User
                let evaluator = context.RequestServices.GetRequiredService<IGracePermissionEvaluator>()

                match! evaluator.CheckAsync(principals, claims, Operation.BranchRead, resource) with
                | Decided(Allowed _) -> return true
                | Decided(Denied _) -> return false
                | CouldNotEvaluate ex -> return AuthorizationMiddleware.failVisibilityCheck context Operation.BranchRead resource ex
            })

    /// Returns the live References of one Branch that the caller can observe through it: none when the Branch is hidden,
    /// otherwise each Reference the Branch-reference rule allows.
    let observableLiveReferencesInBranch (context: HttpContext) (branchDto: BranchDto) (branchReferences: ReferenceDto seq) =
        task {
            let liveReferences =
                branchReferences
                |> Seq.filter (fun referenceDto -> referenceDto.DeletedAt.IsNone)
                |> Seq.toArray

            if liveReferences.Length = 0 then
                return Array.empty<ReferenceDto>
            else
                let branch = branchResource branchDto

                let decide caller audience =
                    if not (VisibilityAuthorization.canObserveBranch caller (fun _ -> audience) branch) then
                        Array.empty<ReferenceDto>
                    else
                        liveReferences
                        |> Array.filter (fun referenceDto ->
                            VisibilityAuthorization.canObserveBranchReference caller (fun _ -> audience) (referenceResource referenceDto))

                return! decideWithBranchAudience context branchDto decide (fun observable -> observable.Length = liveReferences.Length)
        }

    /// Decides, from assignments already read at the Branch's scopes, whether one identity can observe a live Reference
    /// through its Branch, by the same rule as `canObserveReferenceInBranch`. RepositoryAdmin is checked from the
    /// Repository's scopes only, and a Branch-scope role from the Branch's own assignments, so this runs no Cosmos DB
    /// query and makes no read. Each rule only widens what the identity observes, so deciding with every fact at once
    /// gives the same answer as the least-authority order.
    let canObserveReferenceInBranchFrom
        (assignments: ScopeAssignments)
        (principal: Security.Claims.ClaimsPrincipal)
        (branchDto: BranchDto)
        (referenceDto: ReferenceDto)
        =
        let principals = PrincipalMapper.getPrincipals principal
        let repository = Resource.Repository(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId)
        let branchScope = Scope.Branch(branchDto.OwnerId, branchDto.OrganizationId, branchDto.RepositoryId, branchDto.BranchId)

        let hasRepositoryAdministration =
            match ScopeAssignments.check principals (PrincipalMapper.getEffectiveClaims principal) Operation.RepositoryAdmin repository assignments with
            | Allowed _ -> true
            | Denied _ -> false

        let caller =
            { VisibilityCallerAudience.Anonymous with
                UserId = PrincipalMapper.tryGetUserId principal |> Option.map UserId
                HasRepositoryAdministration = hasRepositoryAdministration
            }

        let audience =
            { VisibilityResourceAudience.None with
                HasBranchScopeRole =
                    ScopeAssignments.at branchScope assignments
                    |> List.exists (fun assignment -> principals |> List.contains assignment.Principal)
            }

        VisibilityAuthorization.canObserveBranch caller (fun _ -> audience) (branchResource branchDto)
        && VisibilityAuthorization.canObserveBranchReference caller (fun _ -> audience) (referenceResource { referenceDto with DeletedAt = None })

    /// Checks whether the caller can observe one Reference through its Branch.
    let canObserveReferenceInBranch (context: HttpContext) (branchDto: BranchDto) (referenceDto: ReferenceDto) =
        task {
            let! observable = observableLiveReferencesInBranch context branchDto [ { referenceDto with DeletedAt = None } ]

            return observable.Length = 1
        }
