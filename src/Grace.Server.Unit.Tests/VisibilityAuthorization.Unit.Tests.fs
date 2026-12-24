namespace Grace.Server.Unit.Tests

open Grace.Server
open Grace.Server.Security
open Grace.Server.Security.VisibilityAuthorization
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Reference
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Security.Claims
open System.Threading
open System.Threading.Tasks

/// Covers server-side visibility helper behavior without HTTP hosting or Aspire resources.
[<Parallelizable(ParallelScope.All)>]
type VisibilityAuthorizationUnitTests() =

    /// Constructs a test user id from stable text so failed assertions are easy to read.
    let userId (value: string) = UserId value

    /// Constructs visibility resource facts used by the helper assertions.
    let resource key visibility ownership creator = { AuthorityKey = key; Visibility = visibility; Ownership = ownership; CreatorUserId = creator }

    /// Constructs an authenticated low-privilege audience.
    let caller userId = { VisibilityCallerAudience.Anonymous with UserId = Some userId }

    /// Resolves no resource-scoped reviewer, maintainer, or branch-admin authority for a candidate.
    let noResourceAudience _ = VisibilityResourceAudience.None

    /// Verifies that authorized contributor and elevated audiences can observe contributor-owned private branches.
    [<Test>]
    member _.``canObserveBranch allows contributor branch admin reviewer maintainer and elevated administrators``() =
        let owner = userId "creator"
        let hiddenBranch = resource "branch-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some owner)

        let creatorCaller = caller owner

        let reviewerAudience _ = { VisibilityResourceAudience.None with IsExplicitReviewer = true }

        let maintainerAudience _ = { VisibilityResourceAudience.None with IsExplicitMaintainer = true }

        let branchAdminAudience _ = { VisibilityResourceAudience.None with HasBranchScopeRole = true }

        let repositoryAdminCaller = { caller (userId "repo-admin") with HasRepositoryAdministration = true }

        let securityAdminCaller = { caller (userId "security-admin") with HasSecurityAdministration = true }

        Assert.That(canObserveBranch creatorCaller noResourceAudience hiddenBranch, Is.True)
        Assert.That(canObserveBranch (caller (userId "branch-admin")) branchAdminAudience hiddenBranch, Is.True)
        Assert.That(canObserveBranch (caller (userId "reviewer")) reviewerAudience hiddenBranch, Is.True)
        Assert.That(canObserveBranch (caller (userId "maintainer")) maintainerAudience hiddenBranch, Is.True)
        Assert.That(canObserveBranch repositoryAdminCaller noResourceAudience hiddenBranch, Is.True)
        Assert.That(canObserveBranch securityAdminCaller noResourceAudience hiddenBranch, Is.True)

    /// Verifies that anonymous and low-privilege callers do not inherit elevated contributor-owned branch observability.
    [<Test>]
    member _.``canObserveBranch fails closed for anonymous and low privilege callers``() =
        let hiddenBranch = resource "branch-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "creator"))

        Assert.That(canObserveBranch VisibilityCallerAudience.Anonymous noResourceAudience hiddenBranch, Is.False)
        Assert.That(canObserveBranch (caller (userId "other-user")) noResourceAudience hiddenBranch, Is.False)

    /// Verifies that branch administration authority is limited to branch-owned reference read surfaces.
    [<Test>]
    member _.``canObserveBranchReference allows branch administration while generic helpers ignore it``() =
        let hiddenResource = resource "reference-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "creator"))
        let branchAdminAudience _ = { VisibilityResourceAudience.None with HasBranchScopeRole = true }

        let branchAdminCaller = caller (userId "branch-admin")

        Assert.That(canObserveBranchReference branchAdminCaller branchAdminAudience hiddenResource, Is.True)
        Assert.That(canObserveReference branchAdminCaller branchAdminAudience hiddenResource, Is.False)
        Assert.That(canObservePromotionSet branchAdminCaller branchAdminAudience hiddenResource, Is.False)

    /// Verifies that hidden branches use the same route model that nonexistent branches use.
    [<Test>]
    member _.``requireObservableBranch returns route equivalent missing for hidden branch``() =
        let hiddenBranch = resource "branch-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "creator"))

        let missingModel = { Missing = "branch-id-does-not-exist" }

        let hiddenResult = requireObservableBranch (caller (userId "other-user")) noResourceAudience missingModel hiddenBranch

        match hiddenResult with
        | Observable _ -> Assert.Fail("Expected hidden branch to use the route-equivalent missing model.")
        | RouteEquivalentMissing routeModel -> Assert.That(routeModel, Is.EqualTo(missingModel))

    /// Verifies that reviewer and maintainer authority is resolved for each candidate before list shaping.
    [<Test>]
    member _.``filterVisibleWindow scopes reviewer and maintainer authority per resource``() =
        let reviewed = resource "reviewed" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "reviewed-owner"))
        let maintained = resource "maintained" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "maintained-owner"))
        let unrelated = resource "unrelated" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "unrelated-owner"))

        let resourceAudience candidate =
            match candidate.AuthorityKey with
            | "reviewed" -> { VisibilityResourceAudience.None with IsExplicitReviewer = true }
            | "maintained" -> { VisibilityResourceAudience.None with IsExplicitMaintainer = true }
            | _ -> VisibilityResourceAudience.None

        let window =
            [ reviewed; unrelated; maintained ]
            |> filterVisibleWindow None (canObserveBranch (caller (userId "resource-audience")) resourceAudience)

        Assert.That(window.Items.Length, Is.EqualTo(2))
        Assert.That(window.Items[0], Is.EqualTo(reviewed))
        Assert.That(window.Items[1], Is.EqualTo(maintained))
        Assert.That(window.VisibleCount, Is.EqualTo(2))
        Assert.That(window.Latest, Is.EqualTo(Some reviewed))
        Assert.That(window.HasMoreVisible, Is.False)

    /// Verifies that filtering happens before public list limits and counts are calculated.
    [<Test>]
    member _.``filterVisibleWindow filters before limit and count``() =
        let hidden1 = resource "hidden-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "hidden-1"))
        let visible1 = resource "visible-1" ResourceVisibility.Public ResourceOwnership.ContributorOwned (Some(userId "visible-1"))
        let hidden2 = resource "hidden-2" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "hidden-2"))
        let visible2 = resource "visible-2" ResourceVisibility.Public ResourceOwnership.ContributorOwned (Some(userId "visible-2"))

        let window =
            [ hidden1; visible1; hidden2; visible2 ]
            |> filterVisibleWindow (Some 1) (canObserveBranch VisibilityCallerAudience.Anonymous noResourceAudience)

        Assert.That(window.Items.Length, Is.EqualTo(1))
        Assert.That(window.Items.Head, Is.EqualTo(visible1))
        Assert.That(window.VisibleCount, Is.EqualTo(2))
        Assert.That(window.Latest, Is.EqualTo(Some visible1))
        Assert.That(window.HasMoreVisible, Is.True)

        let negativeLimitWindow =
            [ hidden1; visible1; visible2 ]
            |> filterVisibleWindow (Some -1) (canObserveBranch VisibilityCallerAudience.Anonymous noResourceAudience)

        Assert.That(negativeLimitWindow.Items, Is.Empty)
        Assert.That(negativeLimitWindow.VisibleCount, Is.EqualTo(2))

    /// Verifies that count and latest helpers ignore hidden rows before reducing public output.
    [<Test>]
    member _.``countVisible and tryLatestVisible ignore hidden candidates``() =
        let hidden = resource "hidden" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "hidden"))
        let latestVisible = resource "latest-visible" ResourceVisibility.Public ResourceOwnership.RepositoryOwned None
        let olderVisible = resource "older-visible" ResourceVisibility.Public ResourceOwnership.ContributorOwned (Some(userId "visible"))
        let canObserve = canObserveBranch VisibilityCallerAudience.Anonymous noResourceAudience

        Assert.That(countVisible canObserve [ hidden; latestVisible; olderVisible ], Is.EqualTo(2))
        Assert.That(tryLatestVisible canObserve [ hidden; latestVisible; olderVisible ], Is.EqualTo(Some latestVisible))

    /// Verifies that projection gating and traversal seams do not leak hidden resources.
    [<Test>]
    member _.``projection and root traversal gates reject hidden resources``() =
        let hidden = resource "hidden" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "hidden"))
        let visible = resource "visible" ResourceVisibility.Public ResourceOwnership.RepositoryOwned None
        let canObserve = canObserveBranch VisibilityCallerAudience.Anonymous noResourceAudience

        Assert.That(gateProjection canObserve (fun item -> item.Visibility.ToString()) hidden, Is.EqualTo(None))
        Assert.That(gateProjection canObserve (fun item -> item.Visibility.ToString()) visible, Is.EqualTo(Some "Public"))
        Assert.That(canTraverseRoot canObserve [ visible; hidden ], Is.False)
        Assert.That(canTraverseRoot canObserve [ visible ], Is.True)

    /// Verifies reference and promotion-set seams share the same fail-closed contributor-owned model.
    [<Test>]
    member _.``reference and promotion set helpers share branch visibility semantics``() =
        let hidden = resource "resource-1" ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(userId "creator"))
        let anonymous = VisibilityCallerAudience.Anonymous

        Assert.That(canObserveReference anonymous noResourceAudience hidden, Is.False)
        Assert.That(canObservePromotionSet anonymous noResourceAudience hidden, Is.False)

/// The Branch-scope audience rule (#1247) and the directory-version hash lookup's observable-root scan (#1246): a
/// Branch-scope role reveals a contributor-owned private Branch only after its AccessControl actor confirms it, each
/// request checks RepositoryAdmin and runs the candidate query at most once, and the DirectoryVersion walk finds a path
/// only through rows its authoritative check confirms.
[<NonParallelizable>]
type DirectoryVersionObservableRootScanTests() =

    let ownerId = Guid.Parse("4b6f2c1e-1f0a-4c55-9d1e-7a1b2c3d4e01")
    let organizationId = Guid.Parse("4b6f2c1e-1f0a-4c55-9d1e-7a1b2c3d4e02")
    let repositoryId = Guid.Parse("4b6f2c1e-1f0a-4c55-9d1e-7a1b2c3d4e03")
    let callerUserId = "observable-root-scan-caller"
    let otherUserId = "observable-root-scan-other"
    let callerPrincipal = { PrincipalType = PrincipalType.User; PrincipalId = callerUserId }
    let originalEnvironment = Environment.GetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment)
    let mutable originalLogger: Microsoft.Extensions.Logging.ILoggerFactory = null

    /// Counts the reads one request makes while deciding visibility.
    let newCounts () = {| Checks = ref 0; Queries = ref 0; ActorReads = ref 0 |}

    /// A permission evaluator that counts its checks and answers each operation as the scenario says.
    let countingEvaluator (decide: Operation -> PermissionEvaluation) (checks: int ref) =
        { new IGracePermissionEvaluator with
            member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check in direct handler."
            member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check in direct handler."
            member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."

            member _.CheckAsync(_, _, operation, _) =
                Interlocked.Increment(&checks.contents) |> ignore
                Task.FromResult(decide operation)
        }

    /// A Branch-scope role reader that counts its reads. The query proposes `candidates`; every Branch scope's
    /// AccessControl actor holds a BranchReader assignment for `holder`, when there is one.
    let countingRoleReader (candidates: Set<BranchId>) (holder: Principal option) (queries: int ref) (actorReads: int ref) =
        { new IBranchScopeRoleReader with
            member _.ReadCandidatesAsync(_, _, _) =
                Interlocked.Increment(&queries.contents) |> ignore
                Task.FromResult candidates

            member _.ReadAssignmentsAsync(scope, _) =
                Interlocked.Increment(&actorReads.contents)
                |> ignore

                holder
                |> Option.map (fun principal ->
                    { Principal = principal; Scope = scope; RoleId = "BranchReader"; Source = "test"; SourceDetail = None; CreatedAt = Instant.MinValue })
                |> Option.toList
                |> Task.FromResult
        }

    /// An authenticated request whose services hold the given evaluator and Branch-scope role reader.
    let createContext (evaluator: IGracePermissionEvaluator) (roleReader: IBranchScopeRoleReader) =
        let context = DefaultHttpContext()

        context.User <-
            ClaimsPrincipal(
                ClaimsIdentity(
                    [
                        Claim(PrincipalMapper.GraceUserIdClaim, callerUserId)
                    ],
                    "test"
                )
            )

        context.RequestServices <-
            ServiceCollection()
                .AddSingleton<IGracePermissionEvaluator>(evaluator)
                .AddSingleton<IBranchScopeRoleReader>(roleReader)
                .BuildServiceProvider()

        context

    let allowed = Decided(Allowed "Granted by the test.")
    let denied = Decided(Denied "Not granted by the test.")

    let branch index visibility ownership creator =
        { BranchDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = Guid.Parse($"4b6f2c1e-1f0a-4c55-9d1e-7a1b2c3d4f{index:D2}")
            Visibility = visibility
            Ownership = ownership
            UserId = creator
        }

    let reference (branchDto: BranchDto) index visibility ownership creator deleted rootDirectoryId =
        let branchNumber = int (branchDto.BranchId.ToByteArray()[15])

        { ReferenceDto.Default with
            ReferenceId = Guid.Parse($"4b6f2c1e-1f0a-4c55-9d1e-7a1b2c3d{branchNumber:D2}{index:D2}")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchDto.BranchId
            DirectoryId = rootDirectoryId
            Visibility = visibility
            Ownership = ownership
            CreatorUserId = creator
            CreatedAt = Instant.FromUnixTimeSeconds(int64 index)
            DeletedAt = if deleted then Some(Instant.FromUnixTimeSeconds 1L) else None
        }

    /// Branches the caller sees differently: public repository-owned, another contributor's private branch, and the
    /// caller's own private branch.
    let branches () =
        [
            branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty
            branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            branch 3 ResourceVisibility.Private ResourceOwnership.ContributorOwned callerUserId
        ]

    /// Each branch's references: public, another contributor's private one, the caller's own private one, and a
    /// deleted public one.
    let referencesFor (branchDto: BranchDto) =
        [|
            reference branchDto 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false (Guid.NewGuid())
            reference branchDto 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some otherUserId) false (Guid.NewGuid())
            reference branchDto 3 ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some callerUserId) false (Guid.NewGuid())
            reference branchDto 4 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None true (Guid.NewGuid())
        |]

    let idsOf (references: ReferenceDto seq) =
        references
        |> Seq.map (fun referenceDto -> referenceDto.ReferenceId)
        |> Seq.toList

    /// The caller facts each scenario sets up: the evaluator's answers, the Branches the candidate query lists, the
    /// principal each listed Branch's actor holds, and whether these let the caller see every live Reference.
    let roleScenarios () =
        let allBranches =
            branches ()
            |> List.map (fun branchDto -> branchDto.BranchId)
            |> Set.ofList

        [
            "nothing granted", (fun _ -> denied), Set.empty, None, false
            "RepositoryAdmin", (fun operation -> if operation = Operation.RepositoryAdmin then allowed else denied), Set.empty, None, true
            "Branch-scope role confirmed by the actor", (fun _ -> denied), allBranches, Some callerPrincipal, true
            "revoked role the query still lists", (fun _ -> denied), allBranches, None, false
            "role the query does not list yet", (fun _ -> denied), Set.empty, Some callerPrincipal, false
            "Group with the caller's ID", (fun _ -> denied), allBranches, Some { PrincipalType = PrincipalType.Group; PrincipalId = callerUserId }, false
        ]

    /// The live References a caller sees on a Branch from `referencesFor`: all three when widened, none on another
    /// contributor's hidden Branch, otherwise the public one and the caller's own private one.
    let expectedVisible widened (branchDto: BranchDto) =
        let references = referencesFor branchDto

        if widened then idsOf references[0..2]
        elif branchDto.UserId = otherUserId then []
        else idsOf [ references[0]; references[2] ]

    /// Fake storage for the DirectoryVersion walk: `parentsOf` maps a child to its parents, `rows` are the stored
    /// References, `confirm` stands in for the authoritative path check, and `failAt` names one read that raises.
    /// References come back two per page, filtered as the Cosmos DB query filters them, and every read is logged.
    let walkReads (parentsOf: Map<DirectoryVersionId, DirectoryVersionId list>) (rows: ReferenceDto list) confirm admin (candidates: Set<BranchId>) failAt =
        let log = List<string>()
        let unavailable name = TimeoutException($"{name} store detail")

        let failIf name = if failAt = Some name then raise (unavailable name)

        let passes filter (row: ReferenceDto) =
            match filter with
            | Grace.Actors.Services.AllReferences -> true
            | Grace.Actors.Services.ObservableWithoutBranchAuthority caller ->
                not (
                    row.Ownership = ResourceOwnership.ContributorOwned
                    && row.Visibility = ResourceVisibility.Private
                    && row.CreatorUserId <> caller
                )
            | Grace.Actors.Services.OnBranches branchIds -> branchIds |> Array.contains row.BranchId

        let filterName filter =
            match filter with
            | Grace.Actors.Services.AllReferences -> "all"
            | Grace.Actors.Services.ObservableWithoutBranchAuthority _ -> "grant-free"
            | Grace.Actors.Services.OnBranches branchIds -> $"branches:{branchIds.Length}"

        // Production reads RepositoryAdmin and the candidates once per request; the fakes do the same.
        let adminRead =
            lazy
                (log.Add "admin"
                 failIf "admin"
                 Task.FromResult admin)

        let candidatesRead =
            lazy
                (log.Add "candidates"
                 failIf "candidates"
                 Task.FromResult candidates)

        let reads: DirectoryVersion.ReachabilityReads =
            {
                CallerUserId = Some callerUserId
                ReadParents =
                    fun children ->
                        log.Add "parents"
                        failIf "parents"

                        children
                        |> Array.collect (fun child ->
                            parentsOf
                            |> Map.tryFind child
                            |> Option.defaultValue []
                            |> List.toArray)
                        |> Task.FromResult
                ScanReferences =
                    fun batch filter visit ->
                        task {
                            log.Add $"references:{filterName filter}"

                            let pages =
                                rows
                                |> List.filter (fun row ->
                                    batch |> Array.contains row.DirectoryId
                                    && passes filter row)
                                |> List.chunkBySize 2

                            let mutable stopped = false
                            let mutable remaining = pages

                            while not stopped && not remaining.IsEmpty do
                                failIf "reference page"
                                let! visited = visit (List.toArray remaining.Head)
                                stopped <- visited
                                remaining <- remaining.Tail

                            return stopped
                        }
                HasRepositoryAdministration = fun () -> adminRead.Force()
                BranchScopeCandidates = fun () -> candidatesRead.Force()
                ConfirmPath =
                    fun row ->
                        log.Add $"confirm:{row.ReferenceId}"
                        failIf "confirm"
                        Task.FromResult(confirm row)
            }

        reads, log

    /// A live Reference rooted at `root` on the Branch, with the Branch's visibility facts.
    let rootedReference (branchDto: BranchDto) index root =
        reference branchDto index branchDto.Visibility branchDto.Ownership (Some branchDto.UserId) false root

    /// A real Reference with both root hashes, as a Rebase target or BasedOn.
    let realReference (referenceId: ReferenceId) createdAt =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            ReferenceType = ReferenceType.Promotion
            Sha256Hash = Sha256Hash $"sha256-{referenceId:N}"
            Blake3Hash = Blake3Hash $"blake3-{referenceId:N}"
            CreatedAt = Instant.FromUnixTimeSeconds createdAt
            UpdatedAt = Some(Instant.FromUnixTimeSeconds createdAt)
        }

    /// A Rebase Reference on the Branch, created at the given second, optionally linked BasedOn a target.
    let rebase (branchDto: BranchDto) (referenceId: ReferenceId) createdAt deleted (target: ReferenceId option) =
        { realReference referenceId createdAt with
            BranchId = branchDto.BranchId
            ReferenceType = ReferenceType.Rebase
            Links =
                target
                |> Option.map ReferenceLinkType.BasedOn
                |> Option.toArray
            DeletedAt = if deleted then Some(Instant.FromUnixTimeSeconds(createdAt + 1L)) else None
        }

    /// A Branch's persisted events and their fold: a Created event BasedOn `basedOn` (ReferenceDto.Default with an empty
    /// BasedOn id, as Repository initialization records its initial Branch) with the given permissions, AutoRebase as
    /// given, then the later events `laterEvents` makes for the Branch id.
    let foldedBranchFrom (basedOn: ReferenceDto) permissions autoRebase (laterEvents: BranchId -> BranchEventType list) =
        let branchId = Guid.NewGuid()
        let metadata = EventMetadata.New "rebase-target-scan" Grace.Shared.Constants.GraceSystemUser
        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn

        let created =
            BranchEventType.Created(
                branchId,
                BranchName $"rebase-target-{branchId:N}",
                Grace.Shared.Constants.DefaultParentBranchId,
                basedOn.ReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                ResourceVisibility.Public,
                ResourceOwnership.RepositoryOwned,
                String.Empty
            )

        let later eventType : BranchEvent = { Event = eventType; Metadata = EventMetadata.New "rebase-target-scan" Grace.Shared.Constants.GraceSystemUser }

        let events: BranchEvent list =
            [
                { Event = created; Metadata = metadata }
            ]
            @ (BranchEventType.EnabledAutoRebase autoRebase
               :: laterEvents branchId
               |> List.map later)

        events, Grace.Actors.Services.foldPersistedBranchEvents events

    /// A Branch folded from a Created event BasedOn a real Reference, with AutoRebase as given.
    let foldedBranch autoRebase = foldedBranchFrom (realReference (Guid.NewGuid()) 1L) [ ReferenceType.Save ] autoRebase (fun _ -> [])

    /// BranchActor.Get for a Branch marked for recompute, built from the same functions its updateLatestReferences runs,
    /// with storage answered from the fixture: the projection types the Branch's events prove, the newest live Rebase
    /// from a newest-first page, the projectable Promotion the events record, and Reference reads from `targets`
    /// (ReferenceDto.Default when absent, as Reference.Get answers for a Reference with no state). It raises exactly as
    /// Get raises when the projection can't cross the public boundary.
    let stockBranchGet (events: BranchEvent list) (folded: BranchDto) (branchReferences: ReferenceDto array) (targets: IDictionary<ReferenceId, ReferenceDto>) =
        task {
            let referenceTypes = Grace.Actors.Branch.projectionReconstructionReferenceTypes events folded
            let queried = Dictionary<ReferenceType, ReferenceDto>()

            if referenceTypes
               |> Array.contains ReferenceType.Rebase then
                let mutable served = false

                let source: Grace.Actors.Services.ReferencePageSource =
                    {
                        HasMoreResults = fun () -> not served
                        ReadNextAsync =
                            fun () ->
                                served <- true
                                Task.FromResult(Grace.Actors.Services.sortNewestFirst branchReferences)
                    }

                let! latestRebase = Grace.Actors.Services.findNewestQualifyingReferenceAsync Grace.Actors.Services.isNotDeletedReference source

                match latestRebase with
                | Some referenceDto -> queried[ReferenceType.Rebase] <- referenceDto
                | None -> ()

            let latestProjectablePromotion =
                if folded.LatestPromotion.ReferenceId = ReferenceId.Empty then
                    None
                else
                    Some folded.LatestPromotion

            let! rebuilt, _ =
                Grace.Actors.Branch.projectLatestReferences
                    folded
                    folded
                    ReferenceId.Empty
                    referenceTypes
                    queried
                    latestProjectablePromotion
                    (fun promotionSetId -> failwith $"Unexpected read of PromotionSet {promotionSetId}.")
                    (fun referenceId ->
                        match targets.TryGetValue referenceId with
                        | true, referenceDto -> Task.FromResult referenceDto
                        | false, _ -> Task.FromResult ReferenceDto.Default)

            if not (BranchDto.IsValidPublicProjection rebuilt) then
                raise (InvalidOperationException $"Branch '{rebuilt.BranchId}' cannot be returned with incomplete or mismatched References.")

            return rebuilt
        }

    /// A failed read is recorded and answered through the server's logging and configuration, which need the local
    /// environment and a logger.
    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment, "Local")
        originalLogger <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

    /// Restores the environment and logger this fixture changed.
    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- originalLogger
        Environment.SetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment, originalEnvironment)

    /// A visible first Promotion cannot make an unavailable second input eligible for submission.
    [<Test>]
    member _.PromotionSetInputsRequireEveryPromotionToBeLiveAndObservable() =
        task {
            let publicBranch = branches () |> List.head
            let first = { (referencesFor publicBranch |> Array.head) with ReferenceId = Guid.NewGuid(); ReferenceType = ReferenceType.Promotion }

            /// Build the submitted pointer from the stored Promotion.
            let pointer (row: ReferenceDto) : Grace.Types.PromotionSet.PromotionPointer =
                { BranchId = row.BranchId; ReferenceId = row.ReferenceId; DirectoryVersionId = row.DirectoryId }

            for scenario, decide, candidates, holder, widened in roleScenarios () do
                for source in branches () do
                    let expected = expectedVisible widened source

                    for row in referencesFor source do
                        let promotion = { row with ReferenceType = ReferenceType.Promotion }
                        let counts = newCounts ()

                        let context =
                            createContext (countingEvaluator decide counts.Checks) (countingRoleReader candidates holder counts.Queries counts.ActorReads)

                        /// Model the Branch and Reference reads for this submission.
                        let readBranch id = Task.FromResult(if id = publicBranch.BranchId then publicBranch else source)
                        /// Return the Promotion named by each pointer.
                        let readReference id = Task.FromResult(if id = promotion.ReferenceId then promotion else first)
                        let! accepted = PromotionSet.canSubmitInputPromotions context repositoryId readReference readBranch [ pointer first; pointer promotion ]
                        Assert.That(accepted, Is.EqualTo(List.contains promotion.ReferenceId expected), $"{scenario}, {promotion.ReferenceId}")
        }

    /// Verifies the Branch-scope rule for every caller fact and Branch shape: RepositoryAdmin or a Branch-scope role the
    /// AccessControl actor confirms reveals everything live; a role only the query still lists, a role the query does
    /// not list yet, or a Group with the caller's ID reveals nothing beyond the caller's own work and public content.
    [<Test>]
    member _.``Branch-scope role reveals contributor-owned content only when the AccessControl actor confirms it``() =
        task {
            for (scenario, decide, candidates, holder, widened) in roleScenarios () do
                for branchDto in branches () do
                    let counts = newCounts ()

                    let context = createContext (countingEvaluator decide counts.Checks) (countingRoleReader candidates holder counts.Queries counts.ActorReads)

                    let! visible = BranchAudience.observableLiveReferencesInBranch context branchDto (referencesFor branchDto)
                    let! branchVisible = BranchAudience.canObserveBranch context branchDto
                    let expected = expectedVisible widened branchDto

                    Assert.That(idsOf visible, Is.EqualTo(expected), $"{scenario}; branch {branchDto.BranchId}")
                    Assert.That(branchVisible, Is.EqualTo(not expected.IsEmpty), $"{scenario}; branch {branchDto.BranchId}")
                    Assert.That(counts.Checks.Value, Is.AtMost 1, $"{scenario}: RepositoryAdmin is checked once per request.")
                    Assert.That(counts.Queries.Value, Is.AtMost 1, $"{scenario}: the candidate query runs once per request.")

                    if candidates.IsEmpty then
                        Assert.That(counts.ActorReads.Value, Is.EqualTo 0, $"{scenario}: a Branch the query does not list is not read.")
        }

    /// Verifies the read budget: deciding many hidden Branches and their References in one request checks RepositoryAdmin
    /// once, runs the candidate query once and reads only the AccessControl actors of the Branches the query lists. Actor
    /// reads therefore grow with the Branches the caller holds a role on, which are the Branches revealed, and not with
    /// the Branches the caller cannot see.
    [<Test>]
    member _.``a request reads one AccessControl actor per Branch it reveals, however many Branches are hidden``() =
        task {
            let readsFor branchCount listedCount =
                task {
                    let hidden =
                        [
                            for index in 1..branchCount do
                                { branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId with BranchId = Guid.NewGuid() }
                        ]

                    let listed =
                        hidden
                        |> List.take listedCount
                        |> List.map (fun branchDto -> branchDto.BranchId)
                        |> Set.ofList

                    let counts = newCounts ()

                    let context =
                        createContext
                            (countingEvaluator (fun _ -> denied) counts.Checks)
                            (countingRoleReader listed (Some callerPrincipal) counts.Queries counts.ActorReads)

                    let mutable visibleBranches = 0

                    let template = referencesFor (branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId)

                    for branchDto in hidden do
                        let references =
                            template
                            |> Array.map (fun referenceDto -> { referenceDto with BranchId = branchDto.BranchId })

                        let! observable = BranchAudience.canObserveBranch context branchDto
                        let! _ = BranchAudience.observableLiveReferencesInBranch context branchDto references
                        if observable then visibleBranches <- visibleBranches + 1

                    return visibleBranches, counts.Checks.Value, counts.Queries.Value, counts.ActorReads.Value
                }

            let! small = readsFor 10 2
            let! large = readsFor 200 2
            let! manyListed = readsFor 200 20

            Assert.That(small, Is.EqualTo((2, 1, 1, 2)))
            Assert.That(large, Is.EqualTo small)
            Assert.That(manyListed, Is.EqualTo((20, 1, 1, 20)))
        }

    /// A Cache fill uses the preparing caller's Group and observes a revoke before the source URI is released.
    [<Test>]
    member _.ZipVisibilityUsesThePreparingCallerAndRechecksBranchAccess() =
        task {
            let group = { PrincipalType = PrincipalType.Group; PrincipalId = "zip-readers" }
            let branchDto = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned callerUserId
            let counts = newCounts ()
            let mutable granted = true

            let reader =
                { new IBranchScopeRoleReader with
                    member _.ReadCandidatesAsync(_, principals, _) =
                        Task.FromResult(
                            if List.contains group principals then
                                Set.singleton branchDto.BranchId
                            else
                                Set.empty
                        )

                    member _.ReadAssignmentsAsync(scope, correlationId) =
                        let holder = if granted then Some group else None

                        (countingRoleReader Set.empty holder counts.Queries counts.ActorReads)
                            .ReadAssignmentsAsync(scope, correlationId)
                }

            let request = createContext (countingEvaluator (fun _ -> denied) counts.Checks) reader
            request.Items[ Grace.Shared.Constants.CorrelationId ] <- "zip-visibility"

            let principals =
                [
                    { callerPrincipal with PrincipalId = otherUserId }
                    group
                ]

            let check () =
                let fresh = DirectoryVersion.zipVisibilityContext request principals (Set.singleton group.PrincipalId)
                BranchAudience.canObserveBranch fresh branchDto

            let! before = check ()
            Assert.That(before, Is.True)
            granted <- false
            let! after = check ()
            Assert.That(after, Is.False)
            Assert.That(counts.ActorReads.Value, Is.EqualTo(2))
            Assert.That(PrincipalMapper.tryGetUserId request.User, Is.EqualTo(Some callerUserId))
        }

    /// Verifies that public and Repository-owned content, and the caller's own work, need no permission check or query,
    /// so a Repository without other contributors' hidden content keeps the reads it had before visibility.
    [<Test>]
    member _.``content the caller can see without authority needs no read``() =
        task {
            let publicBranch = branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty
            let ownBranch = branch 3 ResourceVisibility.Private ResourceOwnership.ContributorOwned callerUserId

            let references (branchDto: BranchDto) =
                [|
                    reference branchDto 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false (Guid.NewGuid())
                    reference branchDto 3 ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some callerUserId) false (Guid.NewGuid())
                |]

            for branchDto in [ publicBranch; ownBranch ] do
                let counts = newCounts ()

                let context =
                    createContext (countingEvaluator (fun _ -> denied) counts.Checks) (countingRoleReader Set.empty None counts.Queries counts.ActorReads)

                let! observable = BranchAudience.canObserveBranch context branchDto
                let! visible = BranchAudience.observableLiveReferencesInBranch context branchDto (references branchDto)

                Assert.That(observable, Is.True)
                Assert.That(visible.Length, Is.EqualTo 2)
                Assert.That((counts.Checks.Value, counts.Queries.Value, counts.ActorReads.Value), Is.EqualTo((0, 0, 0)))
        }

    /// Verifies a Branch with no live reference costs no read and contributes nothing.
    [<Test>]
    member _.``branch scan skips reads for a branch with no live reference``() =
        task {
            let branchDto = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId

            let references =
                [|
                    reference branchDto 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None true (Guid.NewGuid())
                |]

            for candidate in [ references; Array.empty ] do
                let counts = newCounts ()

                let context =
                    createContext
                        (countingEvaluator (fun _ -> allowed) counts.Checks)
                        (countingRoleReader (Set.singleton branchDto.BranchId) (Some callerPrincipal) counts.Queries counts.ActorReads)

                let! visible = BranchAudience.observableLiveReferencesInBranch context branchDto candidate
                Assert.That(visible, Is.Empty)
                Assert.That((counts.Checks.Value, counts.Queries.Value, counts.ActorReads.Value), Is.EqualTo((0, 0, 0)))
        }

    /// Verifies that a RepositoryAdmin check, candidate query or AccessControl actor read that can't run fails the
    /// decision and records it for the retryable answer, instead of answering hidden or returning a shortened list.
    [<Test>]
    member _.``a Branch-scope read that cannot run fails the decision``() =
        task {
            let branchDto = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            let unavailable = TimeoutException("branch-scope role store detail")
            let listed = Set.singleton branchDto.BranchId

            let failingQuery =
                { new IBranchScopeRoleReader with
                    member _.ReadCandidatesAsync(_, _, _) = Task.FromException<Set<BranchId>>(unavailable)
                    member _.ReadAssignmentsAsync(_, _) = failwith "No actor read follows a failed query."
                }

            let failingActor =
                { new IBranchScopeRoleReader with
                    member _.ReadCandidatesAsync(_, _, _) = Task.FromResult listed
                    member _.ReadAssignmentsAsync(_, _) = Task.FromException<RoleAssignment list>(unavailable)
                }

            let cases =
                [
                    "RepositoryAdmin check", countingEvaluator (fun _ -> CouldNotEvaluate unavailable) (ref 0), countingRoleReader listed None (ref 0) (ref 0)
                    "candidate query", countingEvaluator (fun _ -> denied) (ref 0), failingQuery
                    "AccessControl actor read", countingEvaluator (fun _ -> denied) (ref 0), failingActor
                ]

            for (name, evaluator, roleReader) in cases do
                for decide in
                    [
                        fun context ->
                            task {
                                let! _ = BranchAudience.canObserveBranch context branchDto
                                return ()
                            }
                        fun context ->
                            task {
                                let! _ = BranchAudience.observableLiveReferencesInBranch context branchDto (referencesFor branchDto)
                                return ()
                            }
                    ] do
                    let context = createContext evaluator roleReader

                    let! failure =
                        task {
                            try
                                do! decide context
                                return None
                            with
                            | ex -> return Some ex
                        }

                    Assert.That(failure, Is.EqualTo(Some(unavailable :> exn)), name)

                    Assert.That(
                        (AuthorizationMiddleware.tryTakeUnavailableVisibilityCheck context unavailable)
                            .IsSome,
                        Is.True,
                        name
                    )
        }

    /// Verifies the SHA and BLAKE3 scans can fold a Branch's persisted events instead of asking BranchActor.Get, which
    /// may first rebuild the latest-Reference projection: for every branch shape and evaluator answer, the folded Branch
    /// keeps exactly the references the rebuilt Branch keeps.
    [<Test>]
    member _.``persisted branch events decide the scan exactly as the rebuilt branch projection``() =
        task {
            for fixture in branches () do
                let basedOn =
                    { reference fixture 90 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false (Guid.NewGuid()) with
                        Sha256Hash = Sha256Hash "based-on-sha256"
                        Blake3Hash = Blake3Hash "based-on-blake3"
                        ReferenceType = ReferenceType.Promotion
                    }

                let save =
                    { reference fixture 91 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false (Guid.NewGuid()) with
                        Sha256Hash = Sha256Hash "save-sha256"
                        Blake3Hash = Blake3Hash "save-blake3"
                        ReferenceType = ReferenceType.Save
                        UpdatedAt = Some(Instant.FromUnixTimeSeconds 91L)
                    }

                let branchEvent eventType =
                    let metadata = EventMetadata.New "persisted-branch-events" Grace.Shared.Constants.GraceSystemUser
                    metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn
                    ({ Event = eventType; Metadata = metadata }: BranchEvent)

                let persistedEvents =
                    [
                        branchEvent (
                            BranchEventType.Created(
                                fixture.BranchId,
                                BranchName $"persisted-{fixture.BranchId:N}",
                                Grace.Shared.Constants.DefaultParentBranchId,
                                basedOn.ReferenceId,
                                fixture.OwnerId,
                                fixture.OrganizationId,
                                fixture.RepositoryId,
                                [ ReferenceType.Save ],
                                fixture.Visibility,
                                fixture.Ownership,
                                fixture.UserId
                            )
                        )
                        branchEvent (BranchEventType.EnabledCommit true)
                        branchEvent (BranchEventType.NameSet(BranchName $"renamed-{fixture.BranchId:N}"))
                    ]

                let persisted = Grace.Actors.Services.foldPersistedBranchEvents persistedEvents
                let queried = Dictionary<ReferenceType, ReferenceDto>()
                queried[ReferenceType.Save] <- save

                let! rebuilt, _ =
                    Grace.Actors.Branch.projectLatestReferences
                        persisted
                        persisted
                        ReferenceId.Empty
                        [| ReferenceType.Save |]
                        queried
                        None
                        (fun promotionSetId -> failwith $"Unexpected read of PromotionSet {promotionSetId}.")
                        (fun _ -> Task.FromResult ReferenceDto.Default)

                // The rebuild must change the projection, or the comparison below would prove nothing.
                Assert.That(persisted.ShouldRecomputeLatestReferences, Is.True)
                Assert.That(rebuilt.LatestSave.ReferenceId, Is.EqualTo save.ReferenceId)
                Assert.That(persisted.LatestSave.ReferenceId, Is.Not.EqualTo save.ReferenceId)

                for (scenario, decide, candidates, holder, _) in roleScenarios () do
                    let references = referencesFor fixture
                    let contextFor () = createContext (countingEvaluator decide (ref 0)) (countingRoleReader candidates holder (ref 0) (ref 0))
                    let! expected = BranchAudience.observableLiveReferencesInBranch (contextFor ()) rebuilt references
                    let! actual = BranchAudience.observableLiveReferencesInBranch (contextFor ()) persisted references
                    let! fromFixture = BranchAudience.observableLiveReferencesInBranch (contextFor ()) fixture references

                    Assert.That(idsOf actual, Is.EqualTo(idsOf expected), $"{scenario}; branch {fixture.BranchId}")
                    Assert.That(idsOf actual, Is.EqualTo(idsOf fromFixture), $"{scenario}; branch {fixture.BranchId}")
        }



    /// Verifies the walk climbs every level of a diamond, visits each DirectoryVersion once, and reads the private path's
    /// Branch-scope candidates only after the grant-free pass up the whole ancestry found no path.
    [<Test>]
    member _.``walk climbs a diamond once per DirectoryVersion and finds a granted path at the top``() =
        task {
            let leaf, left, right, root = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

            let parentsOf =
                Map.ofList [ leaf, [ left; right ]
                             left, [ root ]
                             right, [ root ] ]

            let hidden = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            let path = rootedReference hidden 1 root

            let reads, log = walkReads parentsOf [ path ] (fun _ -> true) false (Set.singleton hidden.BranchId) None
            let reachability = DirectoryVersion.DirectoryVersionReachability(reads)
            let! observable = reachability.CanObserveAsync leaf

            Assert.That(observable, Is.True)
            Assert.That(reachability.Visited, Is.EqualTo 4, "leaf, two parents and the shared root, each once")

            Assert.That(
                List.ofSeq log,
                Is.EqualTo(
                    [
                        "references:grant-free"
                        "parents"
                        "references:grant-free"
                        "parents"
                        "references:grant-free"
                        "parents"
                        "admin"
                        "candidates"
                        "references:branches:1"
                        $"confirm:{path.ReferenceId}"
                    ]
                )
            )

            // The root and the leaf are now known observable, so a second read costs nothing.
            log.Clear()
            let! again = reachability.CanObserveAsync leaf
            Assert.That((again, log.Count), Is.EqualTo((true, 0)))
        }

    /// Verifies a public path is found with no RepositoryAdmin check and no candidate read, even when the caller holds
    /// Branch-scope roles elsewhere, and that a missing DirectoryVersion's walk ends without a path.
    [<Test>]
    member _.``public path needs no authority read and an unreachable DirectoryVersion answers missing``() =
        task {
            let leaf, root, orphan = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let publicBranch = branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty
            let elsewhere = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            let path = rootedReference publicBranch 1 root
            let reads, log = walkReads (Map.ofList [ leaf, [ root ] ]) [ path ] (fun _ -> true) false (Set.singleton elsewhere.BranchId) None
            let reachability = DirectoryVersion.DirectoryVersionReachability(reads)

            let! observable = reachability.CanObserveAsync leaf
            Assert.That(observable, Is.True)
            Assert.That(log, Does.Not.Contain "admin")
            Assert.That(log, Does.Not.Contain "candidates")

            let! missing = reachability.CanObserveAsync orphan
            Assert.That(missing, Is.False)
        }

    /// Verifies a shared subdirectory under more roots than one query names finds the only granted path in the last batch,
    /// confirms only rows the queries return, and answers missing when that path's confirmation fails.
    [<Test>]
    member _.``shared subdirectory finds the only path among many hidden roots in a later batch``() =
        task {
            let leaf = Guid.NewGuid()
            let roots = List.init 40 (fun _ -> Guid.NewGuid())
            let hidden = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            let granted = branch 4 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId

            let rows =
                (roots
                 |> List.take 39
                 |> List.mapi (fun index root -> rootedReference hidden (index + 1) root))
                @ [
                    rootedReference granted 50 (List.last roots)
                ]

            let pathId = (List.last rows).ReferenceId

            for confirmed in [ true; false ] do
                let confirm (row: ReferenceDto) = confirmed && row.ReferenceId = pathId
                let reads, log = walkReads (Map.ofList [ leaf, roots ]) rows confirm false (Set.singleton granted.BranchId) None
                let reachability = DirectoryVersion.DirectoryVersionReachability(reads)
                let! observable = reachability.CanObserveAsync leaf

                Assert.That(observable, Is.EqualTo confirmed)
                Assert.That(reachability.Visited, Is.EqualTo 41)

                Assert.That(
                    log
                    |> Seq.filter (fun entry -> entry.StartsWith "confirm:")
                    |> Seq.toList,
                    Is.EqualTo([ $"confirm:{pathId}" ]),
                    "Only the granted Branch's row is confirmed."
                )
        }

    /// Verifies RepositoryAdmin reads every Reference without the candidate query, still needs a confirmed live path, and
    /// that more candidates than the Branch filter names give the same answer from the unfiltered query.
    [<Test>]
    member _.``RepositoryAdmin and many candidates read unfiltered and keep the same answers``() =
        task {
            let leaf, root = Guid.NewGuid(), Guid.NewGuid()
            let hidden = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId
            let path = rootedReference hidden 1 root
            let parentsOf = Map.ofList [ leaf, [ root ] ]

            for live in [ true; false ] do
                let reads, log = walkReads parentsOf [ path ] (fun _ -> live) true Set.empty None

                let! observable =
                    DirectoryVersion
                        .DirectoryVersionReachability(reads)
                        .CanObserveAsync leaf

                Assert.That(observable, Is.EqualTo live, $"RepositoryAdmin, live path {live}")
                Assert.That(log, Does.Contain "references:all")
                Assert.That(log, Does.Not.Contain "candidates")

            let manyCandidates count =
                Set.ofList (
                    hidden.BranchId
                    :: List.init (count - 1) (fun _ -> Guid.NewGuid())
                )

            for count in
                [
                    DirectoryVersion.maxFilteredBranchScopeCandidates
                    DirectoryVersion.maxFilteredBranchScopeCandidates
                    + 1
                ] do
                let reads, log = walkReads parentsOf [ path ] (fun _ -> true) false (manyCandidates count) None

                let! observable =
                    DirectoryVersion
                        .DirectoryVersionReachability(reads)
                        .CanObserveAsync leaf

                Assert.That(observable, Is.True, $"{count} candidates")

                let expectedQuery =
                    if count > DirectoryVersion.maxFilteredBranchScopeCandidates then
                        "references:all"
                    else
                        $"references:branches:{count}"

                Assert.That(log, Does.Contain expectedQuery, $"{count} candidates")
        }

    /// Verifies a read that fails at any stage fails the whole decision, before or after part of the walk said no path,
    /// instead of answering missing or observable from what it read so far.
    [<Test>]
    member _.``a failed read at any stage fails the decision instead of answering from part of the walk``() =
        task {
            let leaf, root = Guid.NewGuid(), Guid.NewGuid()
            let hidden = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId

            let rows =
                [
                    rootedReference hidden 1 root
                    rootedReference hidden 2 root
                    rootedReference hidden 3 root
                ]

            for stage in
                [
                    "parents"
                    "reference page"
                    "admin"
                    "candidates"
                    "confirm"
                ] do
                let reads, _ = walkReads (Map.ofList [ leaf, [ root ] ]) rows (fun _ -> false) false (Set.singleton hidden.BranchId) (Some stage)
                let reachability = DirectoryVersion.DirectoryVersionReachability(reads)

                let! failure =
                    task {
                        try
                            let! answer = reachability.CanObserveAsync leaf
                            return Error answer
                        with
                        | ex -> return Ok ex.Message
                    }

                Assert.That(failure, Is.EqualTo(Ok $"{stage} store detail": Result<string, bool>), stage)
        }

    /// Verifies a hash prefix resolves against observable DirectoryVersions only: hidden matches neither answer nor make
    /// the prefix ambiguous, and the candidate read stops at the second observable match.
    [<Test>]
    member _.``hash prefix ignores hidden matches and stops at the second observable one``() =
        task {
            let directory (hash: string) = Grace.Types.Common.DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), Sha256Hash = Sha256Hash hash)
            let hiddenMatches = List.init 5 (fun index -> directory $"abc{index}")
            let visibleA, visibleB, unrelated = directory "abcA", directory "abcB", directory "xyz"
            let publicBranch = branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty
            let hidden = branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId

            let rootedAt (branchDto: BranchDto) (directoryVersion: Grace.Types.Common.DirectoryVersion) index =
                rootedReference branchDto index directoryVersion.DirectoryVersionId

            let rows =
                (hiddenMatches
                 |> List.mapi (fun index directoryVersion -> rootedAt hidden directoryVersion (index + 1)))
                @ [
                    rootedAt publicBranch visibleA 20
                    rootedAt publicBranch visibleB 21
                ]

            let resolve (candidates: Grace.Types.Common.DirectoryVersion list) =
                task {
                    let reads, _ = walkReads Map.empty rows (fun _ -> true) false Set.empty None
                    let reachability = DirectoryVersion.DirectoryVersionReachability(reads)
                    let pagesRead = ref 0

                    let scan (visit: Grace.Types.Common.DirectoryVersion array -> Task<bool>) =
                        task {
                            let mutable stopped = false

                            for page in candidates |> List.chunkBySize 2 do
                                if not stopped then
                                    pagesRead.Value <- pagesRead.Value + 1
                                    let! visited = visit (List.toArray page)
                                    stopped <- visited
                        }

                    let! resolution = reachability.ResolveHashPrefixAsync scan "abc" (fun directoryVersion -> $"{directoryVersion.Sha256Hash}")
                    return resolution, pagesRead.Value
                }

            let idOf resolution =
                match resolution with
                | Grace.Actors.Services.UniqueMatch (directoryVersion: Grace.Types.Common.DirectoryVersion) -> Some directoryVersion.DirectoryVersionId
                | _ -> None

            let! hiddenOnly, _ = resolve (unrelated :: hiddenMatches)

            Assert.That(
                hiddenOnly,
                Is.EqualTo(Grace.Actors.Services.NoMatches: Grace.Actors.Services.VersionHashPrefixResolution<Grace.Types.Common.DirectoryVersion>)
            )

            let! unique, _ = resolve (hiddenMatches @ [ visibleA ])
            Assert.That(idOf unique, Is.EqualTo(Some visibleA.DirectoryVersionId))

            let! ambiguous, pages = resolve ([ visibleA; visibleB ] @ hiddenMatches)

            match ambiguous with
            | Grace.Actors.Services.AmbiguousMatches matches -> Assert.That(matches.Length, Is.EqualTo 2)
            | other -> Assert.Fail $"Expected ambiguity, got {other}."

            Assert.That(pages, Is.EqualTo 1, "The read stops once two observable matches settle the answer.")
        }

    /// Verifies the shared page loop never lets a caller decide on part of a query: a later page that fails raises after
    /// the earlier page was visited, a request cancelled between pages raises before the next page is read, and every
    /// read is given the request's token so a read in flight stops too.
    [<Test>]
    member _.``paged reads raise on a failed or cancelled later page after visiting an earlier one``() =
        task {
            let run (failSecond: bool) =
                task {
                    use cancellation = new CancellationTokenSource()
                    let reads = List<string>()
                    let visited = List<string>()
                    let tokens = List<CancellationToken>()
                    let pages = Queue<string>([ "page 1"; "page 2"; "page 3" ])

                    let readNext (token: CancellationToken) =
                        let page = pages.Dequeue()
                        reads.Add page
                        tokens.Add token

                        if failSecond && page = "page 2" then
                            raise (TimeoutException "page 2 store detail")

                        Task.FromResult page

                    let visit (page: string) =
                        visited.Add page

                        // The request is aborted while the first page is being decided.
                        if not failSecond then cancellation.Cancel()

                        Task.FromResult false

                    let! failure =
                        task {
                            try
                                let! stopped = Grace.Actors.Services.readPagesUntilAsync (fun () -> pages.Count > 0) readNext visit cancellation.Token

                                return Error stopped
                            with
                            | ex -> return Ok(ex.GetType().Name)
                        }

                    Assert.That(
                        tokens
                        |> Seq.forall (fun token -> token = cancellation.Token),
                        Is.True,
                        "Every read carries the request token."
                    )

                    return failure, List.ofSeq reads, List.ofSeq visited
                }

            let! failed, failedReads, failedVisits = run true
            Assert.That(failed, Is.EqualTo(Ok "TimeoutException": Result<string, bool>))
            Assert.That(failedReads, Is.EqualTo([ "page 1"; "page 2" ]))
            Assert.That(failedVisits, Is.EqualTo([ "page 1" ]))

            let! cancelled, cancelledReads, cancelledVisits = run false
            Assert.That(cancelled, Is.EqualTo(Ok "OperationCanceledException": Result<string, bool>))
            Assert.That(cancelledReads, Is.EqualTo([ "page 1" ]), "No page is read after the request is cancelled.")
            Assert.That(cancelledVisits, Is.EqualTo([ "page 1" ]))
        }

    /// Verifies a hash prefix whose first page already held an observable match fails, rather than answering that match
    /// as unique, when a later page fails or the request is cancelled before the scan finishes.
    [<Test>]
    member _.``hash prefix fails instead of answering from an earlier page``() =
        task {
            let directory (hash: string) = Grace.Types.Common.DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), Sha256Hash = Sha256Hash hash)
            let visible, later = directory "abcA", directory "abcB"
            let publicBranch = branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty

            let rows =
                [
                    rootedReference publicBranch 1 visible.DirectoryVersionId
                ]

            for laterFailure in
                [
                    TimeoutException "page 2 store detail" :> exn
                    OperationCanceledException "request aborted" :> exn
                ] do
                let reads, _ = walkReads Map.empty rows (fun _ -> true) false Set.empty None
                let reachability = DirectoryVersion.DirectoryVersionReachability(reads)
                let firstPageObservable = ref false

                let scan (visit: Grace.Types.Common.DirectoryVersion array -> Task<bool>) =
                    task {
                        let! _ = visit [| visible |]
                        firstPageObservable.Value <- true
                        raise laterFailure
                        let! _ = visit [| later |]
                        ()
                    }

                let! outcome =
                    task {
                        try
                            let! resolution = reachability.ResolveHashPrefixAsync scan "abc" (fun directoryVersion -> $"{directoryVersion.Sha256Hash}")
                            return Error $"{resolution}"
                        with
                        | ex -> return Ok ex.Message
                    }

                Assert.That(firstPageObservable.Value, Is.True, "The first page was read and decided before the failure.")
                Assert.That(outcome, Is.EqualTo(Ok laterFailure.Message: Result<string, string>))
        }

    /// Verifies the order and caching of the stock Branch projection read on a candidate path: it is read last, once per
    /// Branch per request; a projection read that raises fails the decision; a projection that returns the Branch live
    /// accepts and one that no longer does denies; and a Branch with no events, a row the caller can't observe, or a
    /// Reference that changed denies with no projection read. The real projection rules are exercised by the next test.
    [<Test>]
    member _.``a path is accepted only when the stock Branch projection returns its Branch``() =
        task {
            let publicBranch =
                { branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty with BranchName = BranchName "path-confirmation" }

            let hiddenBranch =
                { branch 2 ResourceVisibility.Private ResourceOwnership.ContributorOwned otherUserId with BranchName = BranchName "hidden-confirmation" }

            let eventsOf (branchDto: BranchDto) =
                let basedOn =
                    { reference branchDto 90 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false (Guid.NewGuid()) with
                        Sha256Hash = Sha256Hash "based-on-sha256"
                        Blake3Hash = Blake3Hash "based-on-blake3"
                        ReferenceType = ReferenceType.Promotion
                    }

                let metadata = EventMetadata.New "path-confirmation" Grace.Shared.Constants.GraceSystemUser
                metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn

                [|
                    ({
                         Event =
                             BranchEventType.Created(
                                 branchDto.BranchId,
                                 branchDto.BranchName,
                                 Grace.Shared.Constants.DefaultParentBranchId,
                                 basedOn.ReferenceId,
                                 branchDto.OwnerId,
                                 branchDto.OrganizationId,
                                 branchDto.RepositoryId,
                                 [ ReferenceType.Save ],
                                 branchDto.Visibility,
                                 branchDto.Ownership,
                                 branchDto.UserId
                             )
                         Metadata = metadata
                     }: BranchEvent)
                |]

            let missingBase = InvalidOperationException "cannot be returned with incomplete or mismatched References."

            /// Confirms `rows` in order with one request's PathConfirmation and returns each answer, or the failure, and
            /// the reads made.
            let confirm (branchEvents: BranchEvent array) (projection: BranchDto -> Task<BranchDto>) (current: ReferenceDto -> ReferenceDto) rows =
                task {
                    let log = List<string>()
                    let work = Grace.Actors.Services.DirectoryVersionReachabilityWork()
                    let context = createContext (countingEvaluator (fun _ -> denied) (ref 0)) (countingRoleReader Set.empty None (ref 0) (ref 0))

                    let rowsById =
                        rows
                        |> List.map (fun (row: ReferenceDto) -> row.ReferenceId, row)
                        |> Map.ofList

                    let reads: DirectoryVersion.PathConfirmationReads =
                        {
                            ReadBranchEvents =
                                fun branchId ->
                                    log.Add "events"

                                    branchEvents
                                    |> Array.filter (fun branchEvent ->
                                        match branchEvent.Event with
                                        | BranchEventType.Created (id, _, _, _, _, _, _, _, _, _, _) -> id = branchId
                                        | _ -> false)
                                    :> IReadOnlyList<BranchEvent>
                                    |> Task.FromResult
                            ReadBranchProjection =
                                fun branchId ->
                                    log.Add "projection"
                                    let folded = Grace.Actors.Services.foldPersistedBranchEvents branchEvents
                                    projection { folded with BranchId = branchId }
                            ReadReference =
                                fun referenceId ->
                                    log.Add "reference"
                                    Task.FromResult(current rowsById[referenceId])
                        }

                    let confirmation = DirectoryVersion.PathConfirmation(context, ownerId, organizationId, repositoryId, reads, work)

                    let! answers =
                        task {
                            try
                                let answers = List<bool>()

                                for row in rows do
                                    let! answer = confirmation.ConfirmAsync row
                                    answers.Add answer

                                return Ok(List.ofSeq answers)
                            with
                            | ex -> return Error ex.Message
                        }

                    Assert.That(work.BranchProjectionReads, Is.EqualTo(log |> Seq.filter ((=) "projection") |> Seq.length))
                    return answers, List.ofSeq log
                }

            let root = Guid.NewGuid()
            let publicRow = rootedReference publicBranch 1 root
            let secondPublicRow = rootedReference publicBranch 2 root
            let accept = fun (projected: BranchDto) -> Task.FromResult projected
            let unchanged = id

            // A projection that returns the Branch live: accepted, and the Branch is read once.
            let! replaced, replacedLog = confirm (eventsOf publicBranch) accept unchanged [ publicRow; secondPublicRow ]
            Assert.That(replaced, Is.EqualTo(Ok [ true; true ]: Result<bool list, string>))

            Assert.That(
                replacedLog,
                Is.EqualTo(
                    [
                        "events"
                        "reference"
                        "projection"
                        "reference"
                    ]
                )
            )

            // A missing base nothing replaces: the stock read raises, and so does the decision.
            let! missing, missingLog = confirm (eventsOf publicBranch) (fun _ -> raise missingBase) unchanged [ publicRow ]
            Assert.That(missing, Is.EqualTo(Error missingBase.Message: Result<bool list, string>))
            Assert.That(missingLog, Is.EqualTo([ "events"; "reference"; "projection" ]))

            // A projection that no longer returns the Branch live.
            let deleted = fun (projected: BranchDto) -> Task.FromResult { projected with DeletedAt = Some(Instant.FromUnixTimeSeconds 9L) }
            let! gone, _ = confirm (eventsOf publicBranch) deleted unchanged [ publicRow ]
            Assert.That(gone, Is.EqualTo(Ok [ false ]: Result<bool list, string>))

            // Denials decided before the projection never read it.
            let! noEvents, noEventsLog = confirm [||] (fun _ -> raise missingBase) unchanged [ publicRow ]
            Assert.That(noEvents, Is.EqualTo(Ok [ false ]: Result<bool list, string>))
            Assert.That(noEventsLog, Is.EqualTo([ "events" ]))

            let hiddenRow = rootedReference hiddenBranch 1 root
            let! hidden, hiddenLog = confirm (eventsOf hiddenBranch) (fun _ -> raise missingBase) unchanged [ hiddenRow ]
            Assert.That(hidden, Is.EqualTo(Ok [ false ]: Result<bool list, string>))
            Assert.That(hiddenLog, Is.EqualTo([ "events" ]))

            let moved = fun (row: ReferenceDto) -> { row with DirectoryId = Guid.NewGuid() }
            let! changed, changedLog = confirm (eventsOf publicBranch) (fun _ -> raise missingBase) moved [ publicRow ]
            Assert.That(changed, Is.EqualTo(Ok [ false ]: Result<bool list, string>))
            Assert.That(changedLog, Is.EqualTo([ "events"; "reference" ]))
        }

    /// Verifies the production path decision keeps the receiving Branch's stock-projection behavior for every Branch base
    /// shape: each scenario runs PathConfirmation with BranchActor.Get's own projection rules as the projection read, and
    /// the decision fails exactly when that projection can't return the Branch, and grants the path otherwise. The cases
    /// are the epic's Rebase-target and durable-base cases, plus a missing Rebase target a later Promotion replaces.
    [<Test>]
    member _.``a path fails exactly when the stock Branch projection rejects the Branch's base``() =
        task {
            let newestTarget = Guid.Parse("00000000-0000-0000-0000-0000000000b2")
            let olderTarget = Guid.Parse("00000000-0000-0000-0000-0000000000b1")
            let deletedRebaseTarget = Guid.Parse("00000000-0000-0000-0000-0000000000b3")
            let tiedLowerTarget = Guid.Parse("00000000-0000-0000-0000-0000000000b4")
            let tiedLowerRebaseId = Guid.Parse("00000000-0000-0000-0000-0000000000a1")
            let tiedHigherRebaseId = Guid.Parse("00000000-0000-0000-0000-0000000000a2")

            let real id = realReference id 5L
            let logicallyDeleted id = { real id with DeletedAt = Some(Instant.FromUnixTimeSeconds 6L) }

            let olderAndNewest b =
                [
                    rebase b (Guid.NewGuid()) 20L false (Some olderTarget)
                    rebase b (Guid.NewGuid()) 30L false (Some newestTarget)
                ]

            let tied b =
                [
                    rebase b tiedLowerRebaseId 30L false (Some tiedLowerTarget)
                    rebase b tiedHigherRebaseId 30L false (Some newestTarget)
                ]

            let noLink b =
                [
                    rebase b (Guid.NewGuid()) 20L false (Some olderTarget)
                    rebase b (Guid.NewGuid()) 30L false None
                ]

            let firstPromotion branchId =
                let promotion = { realReference (Guid.NewGuid()) 40L with BranchId = branchId }

                [
                    BranchEventType.Promoted(promotion, Guid.NewGuid(), promotion.Sha256Hash, promotion.Blake3Hash, ReferenceText "promotion")
                ]

            // Repository initialization creates its initial Branch with an empty BasedOn, Promotion, Tag, and External
            // permissions, and no Rebase Reference, then promotes it.
            let initialBranch autoRebase laterEvents =
                foldedBranchFrom
                    ReferenceDto.Default
                    [
                        ReferenceType.Promotion
                        ReferenceType.Tag
                        ReferenceType.External
                    ]
                    autoRebase
                    laterEvents

            // name, the Branch's events and fold, its Rebase References, and the Rebase targets that exist.
            let scenarios: (string * (BranchEvent list * BranchDto) * (BranchDto -> ReferenceDto list) * (ReferenceId * ReferenceDto) list) list =
                [
                    "newest target real", foldedBranch true, olderAndNewest, [ newestTarget, real newestTarget ]
                    "newest target logically deleted",
                    foldedBranch true,
                    olderAndNewest,
                    [
                        newestTarget, logicallyDeleted newestTarget
                    ]
                    "newest target physically missing", foldedBranch true, olderAndNewest, [ olderTarget, real olderTarget ]
                    "newest Rebase deleted, its target missing",
                    foldedBranch true,
                    (fun b ->
                        [
                            rebase b (Guid.NewGuid()) 30L false (Some newestTarget)
                            rebase b (Guid.NewGuid()) 40L true (Some deletedRebaseTarget)
                        ]),
                    [ newestTarget, real newestTarget ]
                    "tie on creation time, higher ReferenceId missing",
                    foldedBranch true,
                    tied,
                    [
                        tiedLowerTarget, real tiedLowerTarget
                    ]
                    "tie on creation time, lower ReferenceId missing", foldedBranch true, tied, [ newestTarget, real newestTarget ]
                    "newest Rebase has no BasedOn link", foldedBranch true, noLink, []
                    "AutoRebase disabled, target missing", foldedBranch false, olderAndNewest, []
                    "no Rebase References", foldedBranch true, (fun _ -> []), []
                    "initial Branch before its first Promotion", initialBranch true (fun _ -> []), (fun _ -> []), []
                    "initial Branch after its first Promotion", initialBranch true firstPromotion, (fun _ -> []), []
                    "AutoRebase disabled, durable base missing", initialBranch false (fun _ -> []), olderAndNewest, []
                    "newest Rebase has no BasedOn link, durable base missing", initialBranch true (fun _ -> []), noLink, []
                    "newest target missing, a later Promotion replaces it",
                    foldedBranchFrom
                        (realReference (Guid.NewGuid()) 1L)
                        [
                            ReferenceType.Save
                            ReferenceType.Promotion
                        ]
                        true
                        firstPromotion,
                    olderAndNewest,
                    [ olderTarget, real olderTarget ]
                ]

            let outcomes = Dictionary<string, Result<bool, string>>()

            for (name, (events, folded), rebasesFor, existing) in scenarios do
                let branchReferences =
                    rebasesFor folded
                    |> List.sortBy (fun referenceDto -> referenceDto.CreatedAt, referenceDto.ReferenceId)
                    |> List.toArray

                let targets = Dictionary<ReferenceId, ReferenceDto>()

                for (id, referenceDto) in existing do
                    targets[id] <- referenceDto

                // The stock answer, computed on its own.
                let! stockRejects =
                    task {
                        try
                            let! _ = stockBranchGet events folded branchReferences targets
                            return false
                        with
                        | :? InvalidOperationException -> return true
                    }

                // A live public Save on the Branch, the path the decision confirms.
                let row =
                    { realReference (Guid.NewGuid()) 50L with
                        BranchId = folded.BranchId
                        DirectoryId = Guid.NewGuid()
                        ReferenceType = ReferenceType.Save
                        Visibility = ResourceVisibility.Public
                        Ownership = ResourceOwnership.RepositoryOwned
                    }

                let work = Grace.Actors.Services.DirectoryVersionReachabilityWork()
                let context = createContext (countingEvaluator (fun _ -> denied) (ref 0)) (countingRoleReader Set.empty None (ref 0) (ref 0))

                let reads: DirectoryVersion.PathConfirmationReads =
                    {
                        ReadBranchEvents = fun _ -> Task.FromResult(List.toArray events :> IReadOnlyList<BranchEvent>)
                        ReadBranchProjection = fun _ -> stockBranchGet events folded branchReferences targets
                        ReadReference = fun _ -> Task.FromResult row
                    }

                let confirmation = DirectoryVersion.PathConfirmation(context, ownerId, organizationId, repositoryId, reads, work)

                let! outcome =
                    task {
                        try
                            let! granted = confirmation.ConfirmAsync row
                            return Ok granted
                        with
                        | :? InvalidOperationException as ex -> return Error ex.Message
                    }

                outcomes[name] <- outcome

                match outcome with
                | Error _ -> Assert.That(stockRejects, Is.True, $"{name}: the decision failed where the stock projection accepts")
                | Ok granted ->
                    Assert.That(stockRejects, Is.False, $"{name}: the decision answered where the stock projection rejects")
                    Assert.That(granted, Is.True, $"{name}: a usable projection grants the live path")

                Assert.That(work.BranchProjectionReads, Is.EqualTo 1, name)

            let failed =
                outcomes
                |> Seq.filter (fun pair -> pair.Value |> Result.isError)
                |> Seq.map (fun pair -> pair.Key)
                |> Seq.sort
                |> Seq.toList

            // The epic's five rejections, and a missing Rebase target answered both ways, or the comparison proves nothing.
            let expectedFailures =
                [
                    "newest target physically missing"
                    "tie on creation time, higher ReferenceId missing"
                    "initial Branch before its first Promotion"
                    "AutoRebase disabled, durable base missing"
                    "newest Rebase has no BasedOn link, durable base missing"
                ]

            Assert.That(String.Join("; ", failed), Is.EqualTo(String.Join("; ", List.sort expectedFailures)))

            Assert.That(
                outcomes["newest target missing, a later Promotion replaces it"],
                Is.EqualTo(Ok true: Result<bool, string>),
                "A missing Rebase target a later Promotion replaces still grants the path."
            )
        }
