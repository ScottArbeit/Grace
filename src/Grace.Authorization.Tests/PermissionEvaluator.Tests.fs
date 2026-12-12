namespace Grace.Authorization.Tests

open Grace.Server.Security
open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open NUnit.Framework
open System
open System.Threading.Tasks

/// Contains tests covering permission evaluator behavior.
[<Parallelizable(ParallelScope.All)>]
type PermissionEvaluatorTests() =

    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "user-1" }
    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let branchId = Guid.Parse("44444444-4444-4444-4444-444444444444")

    /// Builds a deterministic assignment fixture for the authorization permission Evaluator assertions.
    let createAssignment scope roleId =
        { Principal = principal; Scope = scope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = getCurrentInstant () }

    /// Exercises empty path permissions coverage for the authorization permission Evaluator contract.
    let emptyPathPermissions (_repositoryId: RepositoryId, _correlationId: CorrelationId) = Task.FromResult([])

    /// Verifies that queries scopes for resource.
    [<Test>]
    member _.QueriesScopesForResource() =
        task {
            let capturedScopes = ResizeArray<Scope>()

            /// Gets assignments for scope.
            let getAssignmentsForScope (scope: Scope, _correlationId: CorrelationId) =
                capturedScopes.Add scope
                Task.FromResult([])

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions)
            let resource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! _ =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.RepositoryRead, resource)

            let expected = scopesForResource resource
            Assert.That(capturedScopes, Is.EquivalentTo(expected))
        }

    /// Verifies that unions assignments across scopes.
    [<Test>]
    member _.UnionsAssignmentsAcrossScopes() =
        task {
            /// Gets assignments for scope.
            let getAssignmentsForScope (scope: Scope, _correlationId: CorrelationId) =
                match scope with
                | Scope.Organization _ ->
                    Task.FromResult(
                        [
                            createAssignment scope "OrganizationAdmin"
                        ]
                    )
                | _ -> Task.FromResult([])

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions)
            let resource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! result =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.RepositoryWrite, resource)

            match result with
            | Decided (Allowed _) -> ()
            | other -> Assert.Fail($"Expected Allowed but got {other}")
        }

    /// Verifies that fetches path permissions only for path resources.
    [<Test>]
    member _.FetchesPathPermissionsOnlyForPathResources() =
        task {
            /// Tracks path Permission Calls changes so this scenario can assert the resulting side effect explicitly.
            let mutable pathPermissionCalls = 0

            /// Gets path permissions.
            let getPathPermissions (_repositoryId: RepositoryId, _correlationId: CorrelationId) =
                pathPermissionCalls <- pathPermissionCalls + 1
                Task.FromResult([])

            let evaluator = GracePermissionEvaluator((fun _ -> Task.FromResult([])), getPathPermissions)

            let repositoryResource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! _ =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.RepositoryRead, repositoryResource)

            Assert.That(pathPermissionCalls, Is.EqualTo(0))

            let pathResource = Resource.Path(ownerId, organizationId, repositoryId, "/docs/readme.md")

            let! _ =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.PathRead, pathResource)

            Assert.That(pathPermissionCalls, Is.EqualTo(1))
        }

    /// Verifies that fails closed when role missing.
    [<Test>]
    member _.FailsClosedWhenRoleMissing() =
        task {
            /// Gets assignments for scope.
            let getAssignmentsForScope (scope: Scope, _correlationId: CorrelationId) = Task.FromResult([ createAssignment scope "MissingRole" ])

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions)
            let resource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! result =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.RepositoryRead, resource)

            match result with
            | Decided (Denied _) -> ()
            | other -> Assert.Fail($"Expected Denied but got {other}")
        }

    /// Any failure to load assignments is "could not evaluate", never a denial, so callers answer retry, not forbidden.
    [<TestCase("timeout")>]
    [<TestCase("invalid-operation")>]
    [<TestCase("canceled")>]
    member _.AssignmentLoaderFailureCouldNotEvaluate(failure: string) =
        task {
            let thrown: exn =
                match failure with
                | "timeout" -> TimeoutException "assignment lookup timed out"
                | "canceled" -> OperationCanceledException "assignment lookup canceled"
                | _ -> InvalidOperationException "assignment store unavailable"

            let getAssignmentsForScope (_scope: Scope, _correlationId: CorrelationId) = Task.FromException<RoleAssignment list> thrown

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions)
            let resource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! result =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.RepositoryRead, resource)

            match result with
            | CouldNotEvaluate ex -> Assert.That(ex, Is.SameAs thrown)
            | Decided decision -> Assert.Fail($"Expected CouldNotEvaluate but got {decision}")
        }

    /// A path-permission lookup that fails is "could not evaluate" too, even when role assignments loaded.
    [<Test>]
    member _.PathPermissionLoaderFailureCouldNotEvaluate() =
        task {
            let getPathPermissions (_repositoryId: RepositoryId, _correlationId: CorrelationId) =
                Task.FromException<PathPermission list>(TimeoutException "path permissions timed out")

            let evaluator = GracePermissionEvaluator((fun (scope, _) -> Task.FromResult [ createAssignment scope "RepositoryAdmin" ]), getPathPermissions)
            let resource = Resource.Path(ownerId, organizationId, repositoryId, "/docs/readme.md")

            let! result =
                (evaluator :> IGracePermissionEvaluator)
                    .CheckAsync([ principal ], Set.empty, Operation.PathRead, resource)

            match result with
            | CouldNotEvaluate ex -> Assert.That(ex, Is.TypeOf<TimeoutException>())
            | Decided decision -> Assert.Fail($"Expected CouldNotEvaluate but got {decision}")
        }

    /// Builds the resource of one kind, as a route guard would check it.
    member private _.ResourceOfKind(kind: string) =
        match kind with
        | "System" -> Resource.System
        | "Owner" -> Resource.Owner ownerId
        | "Organization" -> Resource.Organization(ownerId, organizationId)
        | "Repository" -> Resource.Repository(ownerId, organizationId, repositoryId)
        | "Branch" -> Resource.Branch(ownerId, organizationId, repositoryId, branchId)
        | "Path" -> Resource.Path(ownerId, organizationId, repositoryId, "/docs/readme.md")
        | other -> invalidArg (nameof kind) other

    /// #1117: with no role, an Organization, Repository, Branch or Path's Repository is hidden; an Owner or the
    /// System is, because owner names are public.
    [<TestCase("System", true)>]
    [<TestCase("Owner", true)>]
    [<TestCase("Organization", false)>]
    [<TestCase("Repository", false)>]
    [<TestCase("Branch", false)>]
    [<TestCase("Path", false)>]
    member this.``with no role only an Owner or the System is visible``(kind: string, visible: bool) =
        task {
            let evaluator = GracePermissionEvaluator((fun _ -> Task.FromResult []), emptyPathPermissions) :> IGracePermissionEvaluator

            let! evaluation, visibility = evaluator.CheckForRouteAsync([ principal ], Set.empty, Operation.SystemAdmin, this.ResourceOfKind kind)

            match evaluation with
            | Decided (Denied _) -> ()
            | other -> Assert.Fail($"Expected Denied but got {other}")

            Assert.That(visibility, Is.EqualTo(if visible then EntityVisibility.Visible else EntityVisibility.Hidden))
        }

    /// #1117: the read permission at the entity's level makes it visible, even when the requested operation is denied.
    /// That is the case that keeps its 403.
    [<TestCase("Organization", "OrganizationReader", "OrganizationWrite")>]
    [<TestCase("Repository", "RepositoryReader", "RepositoryWrite")>]
    [<TestCase("Repository", "RepositoryContributor", "LibraryRead")>]
    [<TestCase("Branch", "BranchReader", "BranchWrite")>]
    [<TestCase("Path", "LibraryReader", "PathRead")>]
    member this.``a reader is denied a stronger operation but can see the entity``(kind: string, roleId: string, operationName: string) =
        task {
            let resource = this.ResourceOfKind kind

            let readerScope =
                match resource with
                | Resource.Organization (o, org) -> Scope.Organization(o, org)
                | Resource.Branch (o, org, r, b) -> Scope.Branch(o, org, r, b)
                | _ -> Scope.Repository(ownerId, organizationId, repositoryId)

            let getAssignmentsForScope (scope: Scope, _correlationId: CorrelationId) =
                Task.FromResult(if scope = readerScope then [ createAssignment scope roleId ] else [])

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions) :> IGracePermissionEvaluator

            let operation =
                (discriminatedUnionFromString<Operation> operationName)
                    .Value

            let! evaluation, visibility = evaluator.CheckForRouteAsync([ principal ], Set.empty, operation, resource)

            match evaluation with
            | Decided (Denied _) -> ()
            | other -> Assert.Fail($"Expected Denied but got {other}")

            Assert.That(visibility, Is.EqualTo EntityVisibility.Visible)
        }

    /// #1117 cost: deciding whether the caller can see the entity reads nothing beyond the permission check's own reads.
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    [<TestCase("Branch")>]
    [<TestCase("Path")>]
    member this.``seeing the entity costs no read beyond the permission check``(kind: string) =
        task {
            let mutable assignmentReads = 0
            let mutable pathPermissionReads = 0

            let getAssignmentsForScope (_scope: Scope, _correlationId: CorrelationId) =
                assignmentReads <- assignmentReads + 1
                Task.FromResult []

            let getPathPermissions (_repositoryId: RepositoryId, _correlationId: CorrelationId) =
                pathPermissionReads <- pathPermissionReads + 1
                Task.FromResult []

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, getPathPermissions) :> IGracePermissionEvaluator
            let resource = this.ResourceOfKind kind

            let! _ = evaluator.CheckAsync([ principal ], Set.empty, Operation.PathRead, resource)
            let checkReads = assignmentReads, pathPermissionReads
            assignmentReads <- 0
            pathPermissionReads <- 0

            let! _ = evaluator.CheckForRouteAsync([ principal ], Set.empty, Operation.PathRead, resource)

            Assert.That((assignmentReads, pathPermissionReads), Is.EqualTo checkReads)
            Assert.That(assignmentReads, Is.EqualTo((scopesForResource resource).Length))
        }

    /// #1117: a check made for the user alone still decides visibility from every principal the caller has. A caller
    /// whose group reads the repository is denied a permit that needs a direct user grant, but can see the repository,
    /// so the denial keeps its 403. The same reads as the check alone.
    [<Test>]
    member _.``a group reader denied a user-only check can still see the repository``() =
        task {
            let group = { PrincipalType = PrincipalType.Group; PrincipalId = "repository-readers" }
            let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)
            let mutable assignmentReads = 0

            let getAssignmentsForScope (scope: Scope, _correlationId: CorrelationId) =
                assignmentReads <- assignmentReads + 1

                Task.FromResult(
                    if scope = repositoryScope then
                        [
                            { createAssignment scope "RepositoryReader" with Principal = group }
                        ]
                    else
                        []
                )

            let evaluator = GracePermissionEvaluator(getAssignmentsForScope, emptyPathPermissions) :> IGracePermissionEvaluator
            let resource = Resource.Repository(ownerId, organizationId, repositoryId)

            let! userOnly, userOnlyVisibility = evaluator.CheckForRouteAsync([ principal ], Set.empty, Operation.RepositoryRead, resource)
            let checkReads = assignmentReads
            assignmentReads <- 0

            let! evaluation, visibility =
                evaluator.CheckWithCallerVisibilityAsync([ principal ], Set.empty, Operation.RepositoryRead, resource, [ principal; group ])

            match userOnly, evaluation with
            | Decided (Denied _), Decided (Denied _) -> ()
            | other -> Assert.Fail($"Expected the user-only check to be denied both ways but got {other}")

            Assert.That(userOnlyVisibility, Is.EqualTo EntityVisibility.Hidden, "Without the group, the repository is hidden.")
            Assert.That(visibility, Is.EqualTo EntityVisibility.Visible, "The caller's group can read the repository.")
            Assert.That(assignmentReads, Is.EqualTo checkReads, "Deciding visibility for the caller reads nothing more.")
        }

    /// #1117: the single point that answers a denial keeps 403 for a visible entity and gives not-found otherwise.
    [<Test>]
    member _.``a denial on a visible entity keeps its reason and one on a hidden entity is not-found``() =
        Assert.That(
            DenialAnswer.decide EntityVisibility.Visible "Denied: missing permission RepositoryWrite.",
            Is.EqualTo(DenialAnswer.Forbidden "Denied: missing permission RepositoryWrite.")
        )

        Assert.That(DenialAnswer.decide EntityVisibility.Hidden "Denied: missing permission RepositoryWrite.", Is.EqualTo DenialAnswer.NotFound)
