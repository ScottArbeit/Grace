namespace Grace.Server.Tests

open Grace.Server.Security
open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers creator Scope Admin Grant Unit behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type CreatorScopeAdminGrantUnit() =

    let roleCatalog = RoleCatalog.getAll ()

    let userPrincipal userId = { PrincipalType = PrincipalType.User; PrincipalId = userId }

    let groupPrincipal groupId = { PrincipalType = PrincipalType.Group; PrincipalId = groupId }

    /// Builds assignment test data for the server unit creator Scope Admin Grant scenarios in this file.
    let assignment (principal: Principal) (scope: Scope) (roleId: RoleId) : RoleAssignment =
        { Principal = principal; Scope = scope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = getCurrentInstant () }

    /// Runs ensure through the server unit creator Scope Admin Grant path exercised by these tests.
    let runEnsure (creatorUserId: string option) (principals: Principal list) (initialAssignments: RoleAssignment list) (scope: Scope) =
        task {
            let grants = ResizeArray<RoleAssignment>()
            let mutable assignments: RoleAssignment list = initialAssignments

            /// Builds check Admin test data for the server unit creator Scope Admin Grant scenarios in this file.
            let checkAdmin principals effectiveClaims operation resource =
                Task.FromResult(Decided(checkPermission roleCatalog assignments [] principals effectiveClaims operation resource))

            /// Builds grant Creator Admin test data for the server unit creator Scope Admin Grant scenarios in this file.
            let grantCreatorAdmin (grant: RoleAssignment) =
                task {
                    grants.Add grant
                    assignments <- grant :: assignments
                    return Ok(GraceReturnValue.Create assignments "test-correlation")
                }

            let! result = CreatorScopeAdminGrant.ensureCreatorAdminCore "test-correlation" creatorUserId principals Set.empty scope checkAdmin grantCreatorAdmin

            return result, Seq.toList grants
        }

    /// Asserts the single Grant condition so failures identify the violated server unit creator Scope Admin Grant invariant.
    let assertSingleGrant (expectedPrincipal: Principal) (expectedScope: Scope) (expectedRole: RoleId) (grants: RoleAssignment list) =
        Assert.That(grants.Length, Is.EqualTo(1))
        let grant = grants.Head
        Assert.That(grant.Principal, Is.EqualTo(expectedPrincipal))
        Assert.That(grant.Scope, Is.EqualTo(expectedScope))
        Assert.That(grant.RoleId, Is.EqualTo(expectedRole))
        Assert.That(grant.Source, Is.EqualTo("scope-create"))
        Assert.That(grant.SourceDetail, Is.EqualTo(Some "creator-admin"))

    /// Runs the create handlers' post-success failure answer and returns its status and body.
    let answerFor (failure: CreatorScopeAdminGrant.CreatorAdminGrantFailure) =
        task {
            // ASP.NET Core sets the current activity in a hosted request; the shared result helpers expect one.
            use activity = new System.Diagnostics.Activity("creator-admin-grant-test")
            activity.Start() |> ignore
            let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
            context.Response.Body <- new System.IO.MemoryStream()

            use services =
                Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                    Microsoft
                        .Extensions
                        .DependencyInjection
                        .ServiceCollection()
                        .AddSingleton<Giraffe.Json.ISerializer>(Giraffe.Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                )

            context.RequestServices <- services
            let! _ = CreatorScopeAdminGrant.postSuccessFailureResult failure context
            context.Response.Body.Position <- 0L
            use reader = new System.IO.StreamReader(context.Response.Body)
            let! body = reader.ReadToEndAsync()
            return context.Response.StatusCode, body
        }

    /// Asserts the ok condition so failures identify the violated server unit creator Scope Admin Grant invariant.
    let assertOk
        (expected: CreatorScopeAdminGrant.CreatorAdminGrantResult)
        (result: Result<CreatorScopeAdminGrant.CreatorAdminGrantResult, CreatorScopeAdminGrant.CreatorAdminGrantFailure>)
        =
        match result with
        | Ok actual -> Assert.That(actual, Is.EqualTo(expected))
        | Error failure -> Assert.Fail($"Expected Ok {expected} but got Error: {failure}")

    /// Verifies that owner Creation Grants Owner Admin To Creator User When No Inherited Admin Applies.
    [<Test>]
    member _.OwnerCreationGrantsOwnerAdminToCreatorUserWhenNoInheritedAdminApplies() =
        task {
            let ownerId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let scope = Scope.Owner ownerId

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator ] [] scope

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator scope "OwnerAdmin" grants
        }

    /// Verifies that organization Creation By Owner Contributor Grants Organization Admin To Creator User.
    [<Test>]
    member _.OrganizationCreationByOwnerContributorGrantsOrganizationAdminToCreatorUser() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let ownerScope = Scope.Owner ownerId
            let organizationScope = Scope.Organization(ownerId, organizationId)

            let initialAssignments =
                [
                    assignment creator ownerScope "OwnerContributor"
                ]

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator ] initialAssignments organizationScope

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator organizationScope "OrganizationAdmin" grants
        }

    /// Verifies that repository Creation By Organization Contributor Grants Repository Admin To Creator User.
    [<Test>]
    member _.RepositoryCreationByOrganizationContributorGrantsRepositoryAdminToCreatorUser() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let organizationScope = Scope.Organization(ownerId, organizationId)
            let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)

            let initialAssignments =
                [
                    assignment creator organizationScope "OrganizationContributor"
                ]

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator ] initialAssignments repositoryScope

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator repositoryScope "RepositoryAdmin" grants
        }

    /// Verifies that branch Creation By Repository Contributor Grants Branch Admin To Creator User.
    [<Test>]
    member _.BranchCreationByRepositoryContributorGrantsBranchAdminToCreatorUser() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let repositoryId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)
            let branchScope = Scope.Branch(ownerId, organizationId, repositoryId, branchId)

            let initialAssignments =
                [
                    assignment creator repositoryScope "RepositoryContributor"
                ]

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator ] initialAssignments branchScope

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator branchScope "BranchAdmin" grants
        }

    /// Verifies that inherited Admin Does Not Create Redundant Direct Grant.
    [<Test>]
    member _.InheritedAdminDoesNotCreateRedundantDirectGrant() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let ownerScope = Scope.Owner ownerId
            let organizationScope = Scope.Organization(ownerId, organizationId)

            let initialAssignments =
                [
                    assignment creator ownerScope "OwnerAdmin"
                ]

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator ] initialAssignments organizationScope

            assertOk CreatorScopeAdminGrant.InheritedAdminAlreadyApplies result
            Assert.That(grants, Is.Empty)
        }

    /// Verifies that group Authorized Creation Grants Only The Creating User Principal.
    [<Test>]
    member _.GroupAuthorizedCreationGrantsOnlyTheCreatingUserPrincipal() =
        task {
            let ownerId = Guid.NewGuid()
            let organizationId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let group = groupPrincipal "owner-contributors"
            let ownerScope = Scope.Owner ownerId
            let organizationScope = Scope.Organization(ownerId, organizationId)

            let initialAssignments =
                [
                    assignment group ownerScope "OwnerContributor"
                ]

            let! result, grants = runEnsure (Some creator.PrincipalId) [ creator; group ] initialAssignments organizationScope

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator organizationScope "OrganizationAdmin" grants
        }

    /// Verifies that grant Persistence Failure Prevents Success.
    [<Test>]
    member _.GrantPersistenceFailurePreventsSuccess() =
        task {
            let ownerId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let scope = Scope.Owner ownerId
            let checkAdmin _ _ _ _ = Task.FromResult(Decided(Denied "missing admin"))
            let grantCreatorAdmin _ = Task.FromResult(Error(GraceError.Create "grant failed" "test-correlation"))

            let! result =
                CreatorScopeAdminGrant.ensureCreatorAdminCore
                    "test-correlation"
                    (Some creator.PrincipalId)
                    [ creator ]
                    Set.empty
                    scope
                    checkAdmin
                    grantCreatorAdmin

            match result with
            | Error (CreatorScopeAdminGrant.GrantFailed error) -> Assert.That(error.Error, Is.EqualTo("grant failed"))
            | Error other -> Assert.Fail($"Expected GrantFailed but got {other}.")
            | Ok value -> Assert.Fail($"Expected grant failure but got {value}.")
        }

    /// Verifies that unproven Grant Prevents Success.
    [<Test>]
    member _.UnprovenGrantPreventsSuccess() =
        task {
            let ownerId = Guid.NewGuid()
            let creator = userPrincipal "creator-user"
            let scope = Scope.Owner ownerId
            let checkAdmin _ _ _ _ = Task.FromResult(Decided(Denied "missing admin"))
            let grantCreatorAdmin _ = Task.FromResult(Ok(GraceReturnValue.Create [] "test-correlation"))

            let! result =
                CreatorScopeAdminGrant.ensureCreatorAdminCore
                    "test-correlation"
                    (Some creator.PrincipalId)
                    [ creator ]
                    Set.empty
                    scope
                    checkAdmin
                    grantCreatorAdmin

            match result with
            | Error (CreatorScopeAdminGrant.GrantFailed error) -> Assert.That(error.Error, Does.Contain("could not be proven"))
            | Error other -> Assert.Fail($"Expected GrantFailed but got {other}.")
            | Ok value -> Assert.Fail($"Expected unproven grant failure but got {value}.")
        }

    /// Verifies that missing Mapped Creator User Prevents Success.
    [<Test>]
    member _.MissingMappedCreatorUserPreventsSuccess() =
        task {
            let ownerId = Guid.NewGuid()
            let scope = Scope.Owner ownerId
            let checkAdmin _ _ _ _ = Task.FromResult(Decided(Denied "missing admin"))
            let grantCreatorAdmin _ = Task.FromResult(Ok(GraceReturnValue.Create [] "test-correlation"))

            let! result = CreatorScopeAdminGrant.ensureCreatorAdminCore "test-correlation" None [] Set.empty scope checkAdmin grantCreatorAdmin

            match result with
            | Error (CreatorScopeAdminGrant.GrantFailed error) -> Assert.That(error.Error, Does.Contain("no mapped Grace user id"))
            | Error other -> Assert.Fail($"Expected GrantFailed but got {other}.")
            | Ok value -> Assert.Fail($"Expected missing user failure but got {value}.")
        }

    /// When the first admin check cannot run, the creator still gets the direct grant, and the proof decides the outcome.
    [<Test>]
    member _.UnavailableFirstCheckStillGrantsAndProves() =
        task {
            let scope = Scope.Owner(Guid.NewGuid())
            let creator = userPrincipal "creator-user"
            let mutable calls = 0

            let checkAdmin _ _ _ _ =
                calls <- calls + 1

                if calls = 1 then
                    Task.FromResult(CouldNotEvaluate(TimeoutException "assignment lookup timed out"))
                else
                    Task.FromResult(Decided(Allowed "granted"))

            let grants = ResizeArray<RoleAssignment>()

            let grantCreatorAdmin (grant: RoleAssignment) =
                grants.Add grant
                Task.FromResult(Ok(GraceReturnValue.Create [ grant ] "test-correlation"))

            let! result =
                CreatorScopeAdminGrant.ensureCreatorAdminCore
                    "test-correlation"
                    (Some creator.PrincipalId)
                    [ creator ]
                    Set.empty
                    scope
                    checkAdmin
                    grantCreatorAdmin

            assertOk CreatorScopeAdminGrant.DirectGrantPersisted result
            assertSingleGrant creator scope "OwnerAdmin" (Seq.toList grants)
        }

    /// A grant whose proof cannot run is not reported as success, and the error carries no exception text.
    [<Test>]
    member _.UnavailableProofPreventsSuccess() =
        task {
            let scope = Scope.Owner(Guid.NewGuid())
            let creator = userPrincipal "creator-user"
            let checkAdmin _ _ _ _ = Task.FromResult(CouldNotEvaluate(TimeoutException "private lookup detail"))
            let grantCreatorAdmin (grant: RoleAssignment) = Task.FromResult(Ok(GraceReturnValue.Create [ grant ] "test-correlation"))

            let! result =
                CreatorScopeAdminGrant.ensureCreatorAdminCore
                    "test-correlation"
                    (Some creator.PrincipalId)
                    [ creator ]
                    Set.empty
                    scope
                    checkAdmin
                    grantCreatorAdmin

            match result with
            | Error (CreatorScopeAdminGrant.ConfirmationUnavailable error) ->
                Assert.That(error.Error, Does.Contain("was saved, but permission could not be checked"))
                Assert.That(error.Error, Does.Not.Contain("private lookup detail"))
            | Error other -> Assert.Fail($"Expected ConfirmationUnavailable but got {other}.")
            | Ok value -> Assert.Fail($"Expected an unconfirmed grant failure but got {value}.")
        }

    /// The owner, organization, repository, and branch create handlers answer a grant whose confirmation could not run
    /// with a retryable 503 that keeps the saved-grant message, and any other grant failure with 500.
    [<Test>]
    member _.CreateHandlersAnswerUnconfirmedGrantWith503AndOtherGrantFailuresWith500() =
        task {
            let scope = Scope.Repository(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())
            let creator = userPrincipal "creator-user"
            let checkAdmin _ _ _ _ = Task.FromResult(CouldNotEvaluate(TimeoutException "private lookup detail"))
            let grantCreatorAdmin (grant: RoleAssignment) = Task.FromResult(Ok(GraceReturnValue.Create [ grant ] "test-correlation"))

            let! result =
                CreatorScopeAdminGrant.ensureCreatorAdminCore
                    "test-correlation"
                    (Some creator.PrincipalId)
                    [ creator ]
                    Set.empty
                    scope
                    checkAdmin
                    grantCreatorAdmin

            match result with
            | Ok value -> Assert.Fail($"Expected an unconfirmed grant failure but got {value}.")
            | Error failure ->
                let! status, body = answerFor failure
                Assert.That(status, Is.EqualTo 503, body)

                let errorText =
                    System
                        .Text
                        .Json
                        .JsonDocument
                        .Parse(body)
                        .RootElement.GetProperty("Error")
                        .GetString()

                Assert.That(
                    errorText,
                    Is.EqualTo("Creator admin grant for role 'RepositoryAdmin' on the new scope was saved, but permission could not be checked to confirm it.")
                )

                Assert.That(body, Does.Not.Contain("private lookup detail"))

            let! failedStatus, failedBody = answerFor (CreatorScopeAdminGrant.GrantFailed(GraceError.Create "grant failed" "test-correlation"))
            Assert.That(failedStatus, Is.EqualTo 500, failedBody)
            Assert.That(failedBody, Does.Contain("grant failed"))
        }
