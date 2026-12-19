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
/// request checks RepositoryAdmin and runs the candidate query at most once, and each distinct root is loaded once.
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

    /// Folds a Branch the way the scan does, from a Created event BasedOn `basedOn` (ReferenceDto.Default with an empty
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

        events, Grace.Actors.Services.foldListedBranchEvents branchId events

    /// Folds a Branch the way the scan does, from a Created event BasedOn a real Reference, with AutoRebase as given.
    let foldedBranch autoRebase = foldedBranchFrom (realReference (Guid.NewGuid()) 1L) [ ReferenceType.Save ] autoRebase (fun _ -> [])

    /// Runs the scan's check with counting readers: the target read answers from `targets` (Default when absent, as
    /// Reference.Get answers for a Reference with no state) and the stock Branch read raises as BranchActor.Get does.
    let runRebaseTargetCheck (targets: IDictionary<ReferenceId, ReferenceDto>) (branchDto: BranchDto) (branchReferences: ReferenceDto seq) =
        task {
            let targetReads = List<ReferenceId>()
            let branchReads = List<BranchId>()

            let readReference referenceId =
                targetReads.Add(referenceId)

                match targets.TryGetValue referenceId with
                | true, referenceDto -> Task.FromResult referenceDto
                | false, _ -> Task.FromResult ReferenceDto.Default

            let readBranchProjection (branchId: BranchId) : Task<unit> =
                branchReads.Add(branchId)
                raise (InvalidOperationException $"Branch '{branchId}' cannot be returned with incomplete or mismatched References.")

            let mutable failure: InvalidOperationException option = None

            try
                do! DirectoryVersion.requireStockProjectionWhenBaseMissing readReference readBranchProjection branchDto branchReferences
            with
            | :? InvalidOperationException as ex -> failure <- Some ex

            return targetReads.ToArray(), branchReads.ToArray(), failure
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

    /// Verifies the measured gap for root loads: 101 live references over 30 distinct roots load 30 roots, once each,
    /// in first-seen order, and reach every root and the child they share, each exactly once.
    [<Test>]
    member _.``reachable directory versions load each distinct root once``() =
        task {
            let branchDto = branch 1 ResourceVisibility.Public ResourceOwnership.RepositoryOwned String.Empty
            let roots = [| for _ in 1..30 -> Guid.NewGuid() |]
            // A subdirectory every root shares, as unchanged subdirectories are shared between versions. It is not a root.
            let sharedChild = Guid.NewGuid()

            let references =
                [|
                    for index in 0..100 do
                        { reference branchDto 0 ResourceVisibility.Public ResourceOwnership.RepositoryOwned None false roots[index % roots.Length] with
                            ReferenceId = Guid.NewGuid()
                        }
                |]

            let directoryVersionsUnder (rootDirectoryId: DirectoryVersionId) =
                [|
                    { DirectoryVersionDto.Default with DirectoryVersion = Grace.Types.Common.DirectoryVersion(DirectoryVersionId = rootDirectoryId) }
                    { DirectoryVersionDto.Default with DirectoryVersion = Grace.Types.Common.DirectoryVersion(DirectoryVersionId = sharedChild) }
                |]

            let loads = List<DirectoryVersionId>()

            let load rootDirectoryId =
                loads.Add rootDirectoryId
                Task.FromResult(directoryVersionsUnder rootDirectoryId :> seq<DirectoryVersionDto>)

            let! reachable = DirectoryVersion.collectReachableDirectoryVersions load references

            let reachableIds =
                reachable
                |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
                |> Seq.toList

            Assert.That(references.Length, Is.EqualTo 101)

            Assert.That(
                references
                |> Seq.map (fun referenceDto -> referenceDto.ReferenceId)
                |> Seq.distinct
                |> Seq.length,
                Is.EqualTo 101
            )

            Assert.That(roots, Does.Not.Contain sharedChild)
            Assert.That(loads.Count, Is.EqualTo 30)
            Assert.That(loads, Is.EqualTo(roots), "Each distinct root loads once, in first-seen order.")
            Assert.That(reachableIds.Length, Is.EqualTo 31, "Every root and the shared child, each exactly once.")
            Assert.That(reachableIds, Is.Unique)
            Assert.That(Set.ofList reachableIds, Is.EqualTo(Set.ofArray (Array.append roots [| sharedChild |])))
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

                let persisted = Grace.Actors.Services.foldListedBranchEvents fixture.BranchId persistedEvents
                let queried = Dictionary<ReferenceType, ReferenceDto>()
                queried[ReferenceType.Save] <- save

                let! rebuilt =
                    Grace.Actors.Branch.projectLatestReferences persisted persisted [| ReferenceType.Save |] queried None (fun _ ->
                        Task.FromResult ReferenceDto.Default)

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

    /// Verifies a listed Branch with no persisted events fails the scan, as BranchActor.Get fails on a Branch with no state,
    /// instead of being skipped or decided as a default Branch.
    [<Test>]
    member _.``listed branch with no persisted events fails the scan``() =
        let branchId = Guid.NewGuid()

        let failure =
            Assert.Throws<InvalidOperationException> (fun () ->
                Grace.Actors.Services.foldListedBranchEvents branchId Seq.empty
                |> ignore)

        Assert.That(failure.Message, Does.Contain($"{branchId}"))

    /// Verifies the scan rejects exactly when the stock BranchActor.Get rebuild rejects for the base it selects: the
    /// rebuild runs with the real projection rules and the real latest-by-type selection over the same References and
    /// target reads, for each shape a Rebase target can have and for a Branch with no real durable base. Only the selected
    /// target is read, and the stock Branch read happens only when the base the rebuild would take is missing.
    [<Test>]
    member _.``scan rejects a missing Branch base exactly as the stock Branch rebuild does``() =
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

            // name, AutoRebase, the Branch's Rebase References, the targets that exist, the target the check must read.
            let scenarios: (string * bool * (BranchDto -> ReferenceDto list) * (ReferenceId * ReferenceDto) list * ReferenceId option) list =
                [
                    "newest target real", true, olderAndNewest, [ newestTarget, real newestTarget ], Some newestTarget
                    "newest target logically deleted",
                    true,
                    olderAndNewest,
                    [
                        newestTarget, logicallyDeleted newestTarget
                    ],
                    Some newestTarget
                    "newest target physically missing", true, olderAndNewest, [ olderTarget, real olderTarget ], Some newestTarget
                    "newest Rebase deleted, its target missing",
                    true,
                    (fun b ->
                        [
                            rebase b (Guid.NewGuid()) 30L false (Some newestTarget)
                            rebase b (Guid.NewGuid()) 40L true (Some deletedRebaseTarget)
                        ]),
                    [ newestTarget, real newestTarget ],
                    Some newestTarget
                    "tie on creation time, higher ReferenceId missing",
                    true,
                    tied,
                    [
                        tiedLowerTarget, real tiedLowerTarget
                    ],
                    Some newestTarget
                    "tie on creation time, lower ReferenceId missing", true, tied, [ newestTarget, real newestTarget ], Some newestTarget
                    "newest Rebase has no BasedOn link",
                    true,
                    (fun b ->
                        [
                            rebase b (Guid.NewGuid()) 20L false (Some olderTarget)
                            rebase b (Guid.NewGuid()) 30L false None
                        ]),
                    [],
                    None
                    "AutoRebase disabled, target missing", false, olderAndNewest, [], None
                    "no Rebase References", true, (fun _ -> []), [], None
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

            let firstPromotion branchId =
                let promotion = { realReference (Guid.NewGuid()) 2L with BranchId = branchId }

                [
                    BranchEventType.Promoted(promotion, Guid.NewGuid(), promotion.Sha256Hash, promotion.Blake3Hash, ReferenceText "initial promotion")
                ]

            let noLink b =
                [
                    rebase b (Guid.NewGuid()) 20L false (Some olderTarget)
                    rebase b (Guid.NewGuid()) 30L false None
                ]

            // name, the folded Branch and its events, its Rebase References, the targets that exist, the target the
            // check must read. These Branches have no real durable base until a Promotion gives them one.
            let baseScenarios: (string * (BranchEvent list * BranchDto) * (BranchDto -> ReferenceDto list) * (ReferenceId * ReferenceDto) list * ReferenceId option) list =
                [
                    "initial Branch before its first Promotion", initialBranch true (fun _ -> []), (fun _ -> []), [], None
                    "initial Branch after its first Promotion", initialBranch true firstPromotion, (fun _ -> []), [], None
                    "AutoRebase disabled, durable base missing", initialBranch false (fun _ -> []), olderAndNewest, [], None
                    "newest Rebase has no BasedOn link, durable base missing", initialBranch true (fun _ -> []), noLink, [], None
                ]

            let mutable rejections = 0

            let allScenarios =
                (scenarios
                 |> List.map (fun (name, autoRebase, rebasesFor, existing, expectedTargetRead) ->
                     name, foldedBranch autoRebase, rebasesFor, existing, expectedTargetRead))
                @ baseScenarios

            for (name, (events, folded), rebasesFor, existing, expectedTargetRead) in allScenarios do

                // The References getReferences returns: oldest first, live and logically deleted alike.
                let branchReferences =
                    rebasesFor folded
                    |> List.sortBy (fun referenceDto -> referenceDto.CreatedAt, referenceDto.ReferenceId)
                    |> List.toArray

                let targets = Dictionary<ReferenceId, ReferenceDto>()

                for (id, referenceDto) in existing do
                    targets[id] <- referenceDto

                // The stock rebuild: the latest-by-type read selects the newest live Rebase from a newest-first query, then
                // the real projection rules read its target and decide BasedOn.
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

                // A Promotion the Branch's events record is the projectable Promotion the stock read finds.
                let latestProjectablePromotion =
                    if folded.LatestPromotion.ReferenceId = ReferenceId.Empty then
                        None
                    else
                        Some folded.LatestPromotion

                let! rebuilt =
                    Grace.Actors.Branch.projectLatestReferences folded folded referenceTypes queried latestProjectablePromotion (fun referenceId ->
                        match targets.TryGetValue referenceId with
                        | true, referenceDto -> Task.FromResult referenceDto
                        | false, _ -> Task.FromResult ReferenceDto.Default)

                let stockRejects = not (BranchDto.IsValidPublicProjection rebuilt)
                let! targetReads, branchReads, failure = runRebaseTargetCheck targets folded branchReferences

                if stockRejects then rejections <- rejections + 1

                Assert.That(failure.IsSome, Is.EqualTo(stockRejects), $"{name}: the scan must reject exactly when the stock rebuild rejects")
                Assert.That(targetReads, Is.EqualTo(Option.toArray expectedTargetRead), $"{name}: only the selected Rebase target is read")
                Assert.That(branchReads.Length, Is.EqualTo(if stockRejects then 1 else 0), $"{name}: the stock Branch read happens only for a missing base")

            // The scenarios must hold both answers, or the comparison would prove nothing.
            Assert.That(rejections, Is.EqualTo 5)
        }

    /// Verifies a Branch whose selected Rebase target is missing goes to the stock Branch read, and the scan goes on when
    /// that read accepts it, as it does when a newer Promotion replaces the target as BasedOn.
    [<Test>]
    member _.``missing Rebase target defers to the stock Branch read and continues when it accepts``() =
        task {
            let _, folded = foldedBranch true

            let branchReferences =
                [|
                    rebase folded (Guid.NewGuid()) 30L false (Some(Guid.NewGuid()))
                |]

            let branchReads = List<BranchId>()

            do!
                DirectoryVersion.requireStockProjectionWhenBaseMissing
                    (fun _ -> Task.FromResult ReferenceDto.Default)
                    (fun branchId ->
                        branchReads.Add(branchId)
                        Task.FromResult())
                    folded
                    branchReferences

            Assert.That(branchReads, Is.EqualTo([| folded.BranchId |]))
        }
