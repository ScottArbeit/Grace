namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Net.Http.Json

/// Covers access check permission scenarios.
[<Parallelizable(ParallelScope.All)>]
type AccessCheckPermissionTests() =

    /// Builds a deterministic client for integration setup fixture for the server integration access assertions.
    let createClient (userId: string) (groups: string list) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)

        if not groups.IsEmpty then
            client.DefaultRequestHeaders.Add("x-grace-groups", String.Join(";", groups))

        client

    /// Defines check permission behavior for the surrounding tests used by the server integration access scenario.
    let checkPermissionAsync (client: HttpClient) ownerId organizationId repositoryId resourceKind operation principalType principalId =
        task {
            let parameters = Parameters.Access.CheckPermissionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ResourceKind <- resourceKind
            parameters.Operation <- operation
            parameters.Path <- ""
            parameters.PrincipalType <- principalType
            parameters.PrincipalId <- principalId
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/check-permission", createJsonContent parameters)
        }

    /// Verifies the self check without principal specified returns ok scenario.
    [<Test>]
    member _.SelfCheckWithoutPrincipalSpecifiedReturnsOk() =
        task {
            let userId = $"{Guid.NewGuid()}"
            use client = createClient userId []

            let! response = checkPermissionAsync client $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" "repo" "RepositoryRead" "" ""
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the explicit self principal returns ok scenario.
    [<Test>]
    member _.ExplicitSelfPrincipalReturnsOk() =
        task {
            let userId = $"{Guid.NewGuid()}"
            use client = createClient userId []

            let! response = checkPermissionAsync client $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" "repo" "RepositoryRead" "User" userId

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the group principal member returns ok scenario.
    [<Test>]
    member _.GroupPrincipalMemberReturnsOk() =
        task {
            let userId = $"{Guid.NewGuid()}"
            let groupId = $"{Guid.NewGuid()}"
            use client = createClient userId [ groupId ]

            let! response = checkPermissionAsync client $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" "repo" "RepositoryRead" "Group" groupId

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the other principal requires admin scenario.
    [<Test>]
    member _.OtherPrincipalRequiresAdmin() =
        task {
            let userId = $"{Guid.NewGuid()}"
            use client = createClient userId []

            let! response =
                checkPermissionAsync client $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" $"{Guid.NewGuid()}" "repo" "RepositoryRead" "User" $"{Guid.NewGuid()}"

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }


namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Net.Http.Json

/// Covers access control security scenarios.
[<Parallelizable(ParallelScope.All)>]
type AccessControlSecurityTests() =

    /// Builds a deterministic client with user ID for integration setup fixture for the server integration access assertions.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Grants role needed by authorization-sensitive tests.
    let grantRoleAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Revokes role during authorization-sensitive tests.
    let revokeRoleAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.RevokeRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/revoke-role", createJsonContent parameters)
        }

    /// Lists role assignments from the running test server.
    let listRoleAssignmentsAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId =
        task {
            let parameters = Parameters.Access.ListRoleAssignmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.ScopeKind <- scopeKind
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/list-role-assignments", createJsonContent parameters)
        }

    /// Verifies the system scope requires system admin scenario.
    [<Test>]
    member _.SystemScopeRequiresSystemAdmin() =
        task {
            let adminUser = $"{Guid.NewGuid()}"
            let nonAdminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = grantRoleAsync Client "system" "" "" "" "" adminUser "SystemAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = createClientWithUserId adminUser
            use nonAdminClient = createClientWithUserId nonAdminUser

            let! allowed = grantRoleAsync adminClient "system" "" "" "" "" $"{Guid.NewGuid()}" "SystemAdmin"
            Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! forbidden = grantRoleAsync nonAdminClient "system" "" "" "" "" $"{Guid.NewGuid()}" "SystemAdmin"
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the owner scope boundaries enforced scenario.
    [<Test>]
    member _.OwnerScopeBoundariesEnforced() =
        task {
            let ownerA = $"{Guid.NewGuid()}"
            let ownerB = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = grantRoleAsync Client "owner" ownerA "" "" "" adminUser "OwnerAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = createClientWithUserId adminUser

            let! allowed = grantRoleAsync adminClient "owner" ownerA "" "" "" $"{Guid.NewGuid()}" "OwnerReader"
            Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! forbidden = grantRoleAsync adminClient "owner" ownerB "" "" "" $"{Guid.NewGuid()}" "OwnerReader"
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! revokeForbidden = revokeRoleAsync adminClient "owner" ownerB "" "" "" $"{Guid.NewGuid()}" "OwnerReader"
            Assert.That(revokeForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! listAllowed = listRoleAssignmentsAsync adminClient "owner" ownerA "" "" ""
            Assert.That(listAllowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! listForbidden = listRoleAssignmentsAsync adminClient "owner" ownerB "" "" ""
            Assert.That(listForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the organization scope boundaries enforced scenario.
    [<Test>]
    member _.OrganizationScopeBoundariesEnforced() =
        task {
            let ownerId = $"{Guid.NewGuid()}"
            let orgA = $"{Guid.NewGuid()}"
            let orgB = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = grantRoleAsync Client "org" ownerId orgA "" "" adminUser "OrganizationAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = createClientWithUserId adminUser

            let! allowed = grantRoleAsync adminClient "org" ownerId orgA "" "" $"{Guid.NewGuid()}" "OrganizationReader"
            Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! forbidden = grantRoleAsync adminClient "org" ownerId orgB "" "" $"{Guid.NewGuid()}" "OrganizationReader"
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! revokeForbidden = revokeRoleAsync adminClient "org" ownerId orgB "" "" $"{Guid.NewGuid()}" "OrganizationReader"
            Assert.That(revokeForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! listAllowed = listRoleAssignmentsAsync adminClient "org" ownerId orgA "" ""
            Assert.That(listAllowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! listForbidden = listRoleAssignmentsAsync adminClient "org" ownerId orgB "" ""
            Assert.That(listForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the repository scope boundaries enforced scenario.
    [<Test>]
    member _.RepositoryScopeBoundariesEnforced() =
        task {
            let ownerId = $"{Guid.NewGuid()}"
            let orgId = $"{Guid.NewGuid()}"
            let repoA = $"{Guid.NewGuid()}"
            let repoB = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = grantRoleAsync Client "repo" ownerId orgId repoA "" adminUser "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = createClientWithUserId adminUser

            let! allowed = grantRoleAsync adminClient "repo" ownerId orgId repoA "" $"{Guid.NewGuid()}" "RepositoryReader"
            Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! forbidden = grantRoleAsync adminClient "repo" ownerId orgId repoB "" $"{Guid.NewGuid()}" "RepositoryReader"
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! revokeForbidden = revokeRoleAsync adminClient "repo" ownerId orgId repoB "" $"{Guid.NewGuid()}" "RepositoryReader"
            Assert.That(revokeForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! listAllowed = listRoleAssignmentsAsync adminClient "repo" ownerId orgId repoA ""
            Assert.That(listAllowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! listForbidden = listRoleAssignmentsAsync adminClient "repo" ownerId orgId repoB ""
            Assert.That(listForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the branch scope boundaries enforced scenario.
    [<Test>]
    member _.BranchScopeBoundariesEnforced() =
        task {
            let ownerId = $"{Guid.NewGuid()}"
            let orgId = $"{Guid.NewGuid()}"
            let repoId = $"{Guid.NewGuid()}"
            let branchA = $"{Guid.NewGuid()}"
            let branchB = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = grantRoleAsync Client "branch" ownerId orgId repoId branchA adminUser "BranchAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = createClientWithUserId adminUser

            let! allowed = grantRoleAsync adminClient "branch" ownerId orgId repoId branchA $"{Guid.NewGuid()}" "BranchReader"
            Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! forbidden = grantRoleAsync adminClient "branch" ownerId orgId repoId branchB $"{Guid.NewGuid()}" "BranchReader"
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! revokeForbidden = revokeRoleAsync adminClient "branch" ownerId orgId repoId branchB $"{Guid.NewGuid()}" "BranchReader"
            Assert.That(revokeForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! listAllowed = listRoleAssignmentsAsync adminClient "branch" ownerId orgId repoId branchA
            Assert.That(listAllowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! listForbidden = listRoleAssignmentsAsync adminClient "branch" ownerId orgId repoId branchB
            Assert.That(listForbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the privilege escalation prevention scenario.
    [<Test>]
    member _.PrivilegeEscalationPrevention() =
        task {
            let ownerId = $"{Guid.NewGuid()}"
            let orgId = $"{Guid.NewGuid()}"
            let repoId = $"{Guid.NewGuid()}"

            let repoAdminUser = $"{Guid.NewGuid()}"
            let orgAdminUser = $"{Guid.NewGuid()}"
            let repoWriterUser = $"{Guid.NewGuid()}"

            let! grantRepositoryAdmin = grantRoleAsync Client "repo" ownerId orgId repoId "" repoAdminUser "RepositoryAdmin"
            Assert.That(grantRepositoryAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantOrganizationAdmin = grantRoleAsync Client "org" ownerId orgId "" "" orgAdminUser "OrganizationAdmin"
            Assert.That(grantOrganizationAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantRepositoryWrite = grantRoleAsync Client "repo" ownerId orgId repoId "" repoWriterUser "RepositoryContributor"
            Assert.That(grantRepositoryWrite.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use repoAdminClient = createClientWithUserId repoAdminUser
            use orgAdminClient = createClientWithUserId orgAdminUser
            use repoWriterClient = createClientWithUserId repoWriterUser

            let! repoAdminCannotGrantOrg = grantRoleAsync repoAdminClient "org" ownerId orgId "" "" $"{Guid.NewGuid()}" "OrganizationAdmin"

            Assert.That(repoAdminCannotGrantOrg.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! orgAdminCannotGrantOwner = grantRoleAsync orgAdminClient "owner" ownerId "" "" "" $"{Guid.NewGuid()}" "OwnerAdmin"

            Assert.That(orgAdminCannotGrantOwner.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! repoWriterCannotGrantRepositoryAdmin = grantRoleAsync repoWriterClient "repo" ownerId orgId repoId "" $"{Guid.NewGuid()}" "RepositoryAdmin"

            Assert.That(repoWriterCannotGrantRepositoryAdmin.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the grant role rejects invalid role scenario.
    [<Test>]
    member _.GrantRoleRejectsInvalidRole() =
        task {
            let ownerId = $"{Guid.NewGuid()}"
            let orgId = $"{Guid.NewGuid()}"
            let repoId = $"{Guid.NewGuid()}"

            let! response = grantRoleAsync Client "repo" ownerId orgId repoId "" $"{Guid.NewGuid()}" "NotARole"

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

namespace Grace.Server.Tests

open FSharp.Control
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Threading.Tasks

/// Groups shared helpers for access storage test data.
module AccessStorageTestData =
    /// Builds a deterministic file version for integration setup fixture for the server integration access assertions.
    let createFileVersion (relativePath: string) =
        FileVersion.CreateWithHashes
            (RelativePath relativePath)
            (Sha256Hash "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243")
            (Blake3Hash "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d")
            String.Empty
            false
            1L

/// Shares path rule changes and caller permission checks across hosted fixtures.
module PathPermissionTestHelpers =
    /// Defines upsert path permission behavior for the surrounding tests used by the server integration access scenario.
    let upsertPathPermissionAsync (client: HttpClient) ownerId organizationId repositoryId path claimPermissions =
        task {
            let parameters = Parameters.Access.UpsertPathPermissionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.Path <- path
            parameters.CorrelationId <- generateCorrelationId ()

            for (claim, permission) in claimPermissions do
                let claimPermission = Parameters.Access.ClaimPermissionParameters()
                claimPermission.Claim <- claim
                claimPermission.DirectoryPermission <- permission
                parameters.ClaimPermissions.Add(claimPermission)

            let! response = client.PostAsync("/authorize/upsert-path-permission", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Defines check permission behavior for the surrounding tests used by the server integration access scenario.
    let checkPermissionAsync (client: HttpClient) ownerId organizationId repositoryId resourceKind operation path =
        task {
            let parameters = Parameters.Access.CheckPermissionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ResourceKind <- resourceKind
            parameters.Operation <- operation
            parameters.Path <- path
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/authorize/check-permission", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<PermissionCheckResult>> response
            return returnValue.ReturnValue
        }

open PathPermissionTestHelpers

/// Covers access control scenarios.
[<Parallelizable(ParallelScope.All)>]
type AccessControl() =

    /// Builds a deterministic organization for integration setup fixture for the server integration access assertions.
    let createOrganizationAsync (client: HttpClient) =
        task {
            let organizationId = $"{Guid.NewGuid()}"

            let parameters = Parameters.Organization.CreateOrganizationParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.OrganizationName <- $"AuthzOrg{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/organization/create", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            return organizationId
        }

    /// Builds a deterministic repository for integration setup fixture for the server integration access assertions.
    let createRepositoryAsync (client: HttpClient) (organizationId: string) =
        task {
            let repositoryId = $"{Guid.NewGuid()}"

            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"AuthzRepo{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/repository/create", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            return repositoryId
        }

    /// Grants role needed by authorization-sensitive tests.
    let grantRoleAsync (client: HttpClient) ownerId organizationId repositoryId scopeKind roleId principalId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Revokes role during authorization-sensitive tests.
    let revokeRoleAsync (client: HttpClient) ownerId organizationId repositoryId scopeKind roleId principalId =
        task {
            let parameters = Parameters.Access.RevokeRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/authorize/revoke-role", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Lists role assignments from the running test server.
    let listRoleAssignmentsAsync (client: HttpClient) ownerId organizationId repositoryId scopeKind =
        task {
            let parameters = Parameters.Access.ListRoleAssignmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ScopeKind <- scopeKind
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/authorize/list-role-assignments", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            let returnValue = deserialize<GraceReturnValue<RoleAssignment list>> responseText
            return returnValue.ReturnValue
        }

    /// Builds a deterministic client with claims for integration setup fixture for the server integration access assertions.
    let createClientWithClaims (claims: string list) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)

        if not (List.isEmpty claims) then
            client.DefaultRequestHeaders.Add("x-grace-claims", String.Join(";", claims))

        client

    /// Builds a deterministic client with user ID for integration setup fixture for the server integration access assertions.
    let createClientWithUserId (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Verifies the role inheritance resolves permissions across organizations scenario.
    [<Test>]
    member _.RoleInheritanceResolvesPermissionsAcrossOrganizations() =
        task {
            let! orgA = createOrganizationAsync Client
            let! orgB = createOrganizationAsync Client
            let! repoA = createRepositoryAsync Client orgA
            let! repoB = createRepositoryAsync Client orgB

            let nonAdminUserId = $"{Guid.NewGuid()}"
            use nonAdminClient = createClientWithUserId nonAdminUserId

            do! grantRoleAsync Client ownerId orgA "" "org" "OrganizationAdmin" nonAdminUserId
            do! grantRoleAsync Client ownerId orgB "" "org" "OrganizationReader" nonAdminUserId

            let! repoAWrite = checkPermissionAsync nonAdminClient ownerId orgA repoA "repo" "RepositoryWrite" ""
            let! repoBWrite = checkPermissionAsync nonAdminClient ownerId orgB repoB "repo" "RepositoryWrite" ""
            let! repoBRead = checkPermissionAsync nonAdminClient ownerId orgB repoB "repo" "RepositoryRead" ""

            match repoAWrite with
            | Allowed _ -> ()
            | Denied reason -> Assert.Fail($"Expected repoA write to be allowed. {reason}")

            match repoBWrite with
            | Denied _ -> ()
            | Allowed reason -> Assert.Fail($"Expected repoB write to be denied. {reason}")

            match repoBRead with
            | Allowed _ -> ()
            | Denied reason -> Assert.Fail($"Expected repoB read to be allowed. {reason}")
        }

    /// Verifies the grant list revoke updates stored assignments and permission check scenario.
    [<Test>]
    member _.GrantListRevokeUpdatesStoredAssignmentsAndPermissionCheck() =
        task {
            let! organizationId = createOrganizationAsync Client
            let! repositoryId = createRepositoryAsync Client organizationId
            let principalId = $"{Guid.NewGuid()}"

            do! grantRoleAsync Client ownerId organizationId "" "org" "OrganizationAdmin" testUserId
            do! grantRoleAsync Client ownerId organizationId repositoryId "repo" "RepositoryReader" principalId

            let! afterGrant = listRoleAssignmentsAsync Client ownerId organizationId repositoryId "repo"

            let granted =
                afterGrant
                |> List.tryFind (fun assignment ->
                    assignment.Principal.PrincipalId = principalId
                    && assignment.RoleId = "RepositoryReader"
                    && assignment.Source = "test")

            Assert.That(granted.IsSome, Is.True)

            match granted.Value.Scope with
            | Scope.Repository(storedOwnerId, storedOrganizationId, storedRepositoryId) ->
                Assert.That(storedOwnerId, Is.EqualTo(Guid.Parse(ownerId)))
                Assert.That(storedOrganizationId, Is.EqualTo(Guid.Parse(organizationId)))
                Assert.That(storedRepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
            | other -> Assert.Fail($"Expected repository scope, got {other}.")

            use principalClient = createClientWithUserId principalId
            let! allowedPermission = checkPermissionAsync principalClient ownerId organizationId repositoryId "repo" "RepositoryRead" ""

            match allowedPermission with
            | Allowed reason -> Assert.That(reason, Does.Contain("RepositoryRead"))
            | Denied reason -> Assert.Fail($"Expected repo read to be allowed after grant. {reason}")

            do! revokeRoleAsync Client ownerId organizationId repositoryId "repo" "RepositoryReader" principalId

            let! afterRevoke = listRoleAssignmentsAsync Client ownerId organizationId repositoryId "repo"

            let stillPresent =
                afterRevoke
                |> List.exists (fun assignment ->
                    assignment.Principal.PrincipalId = principalId
                    && assignment.RoleId = "RepositoryReader")

            Assert.That(stillPresent, Is.False)

            let! deniedPermission = checkPermissionAsync principalClient ownerId organizationId repositoryId "repo" "RepositoryRead" ""

            match deniedPermission with
            | Denied reason -> Assert.That(reason, Does.Contain("RepositoryRead"))
            | Allowed reason -> Assert.Fail($"Expected repo read to be denied after revoke. {reason}")
        }

    /// Verifies the path permission deny overrides allow in check permission scenario.
    [<Test>]
    member _.PathPermissionDenyOverridesAllowInCheckPermission() =
        task {
            let! organizationId = createOrganizationAsync Client
            let! repositoryId = createRepositoryAsync Client organizationId

            do! grantRoleAsync Client ownerId organizationId "" "org" "OrganizationAdmin" testUserId

            do! upsertPathPermissionAsync Client ownerId organizationId repositoryId "/images" [ ("engineering", "NoAccess"); ("writers", "Modify") ]

            use claimsClient = createClientWithClaims [ "engineering"; "writers" ]

            let! permission = checkPermissionAsync claimsClient ownerId organizationId repositoryId "path" "PathWrite" "/images"

            match permission with
            | Denied _ -> ()
            | Allowed reason -> Assert.Fail($"Expected path write to be denied. {reason}")

            do! upsertPathPermissionAsync Client ownerId organizationId repositoryId "/images" [ ("engineering", "Modify") ]

            let! allowedPermission = checkPermissionAsync claimsClient ownerId organizationId repositoryId "path" "PathWrite" "/images"

            match allowedPermission with
            | Allowed _ -> ()
            | Denied reason -> Assert.Fail($"Expected path write to be allowed. {reason}")
        }

    /// Verifies the repository endpoint requires role assignment scenario.
    [<Test>]
    member _.RepositoryEndpointRequiresRoleAssignment() =
        task {
            let! orgId = createOrganizationAsync Client
            let! repoId = createRepositoryAsync Client orgId

            let parameters = Parameters.Repository.SetRepositoryDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- orgId
            parameters.RepositoryId <- repoId
            parameters.Description <- "Repo description update"
            parameters.CorrelationId <- generateCorrelationId ()

            let nonAdminUserId = $"{Guid.NewGuid()}"
            use nonAdminClient = createClientWithUserId nonAdminUserId

            let! deniedResponse = nonAdminClient.PostAsync("/repository/setDescription", createJsonContent parameters)
            Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            do! grantRoleAsync Client ownerId orgId "" "org" "OrganizationAdmin" nonAdminUserId

            let! allowedResponse = nonAdminClient.PostAsync("/repository/setDescription", createJsonContent parameters)
            Assert.That(allowedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the storage upload metadata respects path permissions scenario.
    [<Test>]
    member _.StorageUploadMetadataRespectsPathPermissions() =
        task {
            let! orgId = createOrganizationAsync Client
            let! repoId = createRepositoryAsync Client orgId

            do! grantRoleAsync Client ownerId orgId "" "org" "OrganizationAdmin" testUserId

            do! upsertPathPermissionAsync Client ownerId orgId repoId "images/foo.png" [ ("engineering", "NoAccess"); ("writers", "Modify") ]

            use claimsClient = createClientWithClaims [ "engineering"; "writers" ]

            let fileVersion = AccessStorageTestData.createFileVersion "images/foo.png"

            let uploadParameters = Parameters.Storage.GetUploadMetadataForFilesParameters()
            uploadParameters.OwnerId <- ownerId
            uploadParameters.OrganizationId <- orgId
            uploadParameters.RepositoryId <- repoId
            uploadParameters.FileVersions <- [| fileVersion |]
            uploadParameters.CorrelationId <- generateCorrelationId ()

            let! deniedResponse = claimsClient.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent uploadParameters)
            Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            do! upsertPathPermissionAsync Client ownerId orgId repoId "images/foo.png" [ ("engineering", "Modify") ]

            let! allowedResponse = claimsClient.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent uploadParameters)
            Assert.That(allowedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the branch annotate respects path read deny scenario.
    [<Test>]
    member _.BranchAnnotateRespectsPathReadDeny() =
        task {
            let repositoryId = repositoryIds[0]

            let branchParameters = Parameters.Branch.GetBranchParameters()
            branchParameters.OwnerId <- ownerId
            branchParameters.OrganizationId <- organizationId
            branchParameters.RepositoryId <- repositoryId
            branchParameters.BranchId <- repositoryDefaultBranchIds[0]
            branchParameters.CorrelationId <- generateCorrelationId ()

            let! branchResponse = Client.PostAsync("/branch/get", createJsonContent branchParameters)
            let! branchBody = branchResponse.Content.ReadAsStringAsync()
            Assert.That(branchResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchBody)

            let branch = (deserialize<GraceReturnValue<Grace.Types.Branch.BranchDto>> branchBody).ReturnValue

            do! grantRoleAsync Client ownerId organizationId repositoryId "repo" "RepositoryReader" testUserId

            do! upsertPathPermissionAsync Client ownerId organizationId repositoryId "sensitive/secret.txt" [ ("engineering", "NoAccess") ]

            use deniedClient = createClientWithClaims [ "engineering" ]

            let parameters = Parameters.Branch.AnnotateParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.BranchName <- $"{branch.BranchName}"
            parameters.TargetReferenceId <- branch.BasedOn.ReferenceId
            parameters.Path <- "sensitive/secret.txt"
            parameters.StartLine <- 1
            parameters.EndLine <- 1
            parameters.IncludeLineText <- true
            parameters.CorrelationId <- generateCorrelationId ()

            let! deniedResponse = deniedClient.PostAsync("/branch/annotate", createJsonContent parameters)
            let! deniedBody = deniedResponse.Content.ReadAsStringAsync()
            Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), deniedBody)
        }

    /// Verifies the access grant role requires admin scope scenario.
    [<Test>]
    member _.AccessGrantRoleRequiresAdminScope() =
        task {
            let nonAdminUserId = $"{Guid.NewGuid()}"
            use nonAdminClient = createClientWithUserId nonAdminUserId

            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.ScopeKind <- "system"
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- nonAdminUserId
            parameters.RoleId <- "SystemAdmin"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = nonAdminClient.PostAsync("/authorize/grant-role", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the access grant role rejects conflicting requested scope kind scenario.
    [<Test>]
    member _.AccessGrantRoleRejectsConflictingRequestedScopeKind() =
        task {
            let! organizationId = createOrganizationAsync Client
            let! repositoryId = createRepositoryAsync Client organizationId

            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ScopeKind <- "owner"
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- $"{Guid.NewGuid()}"
            parameters.RoleId <- "RepositoryReader"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the access revoke role rejects conflicting requested scope kind scenario.
    [<Test>]
    member _.AccessRevokeRoleRejectsConflictingRequestedScopeKind() =
        task {
            let! organizationId = createOrganizationAsync Client
            let! repositoryId = createRepositoryAsync Client organizationId

            let parameters = Parameters.Access.RevokeRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ScopeKind <- "owner"
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- $"{Guid.NewGuid()}"
            parameters.RoleId <- "RepositoryReader"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/revoke-role", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the bootstrap seeds system admin scenario.
    [<Test>]
    member _.BootstrapSeedsSystemAdmin() =
        task {
            let parameters = Parameters.Access.ListRoleAssignmentsParameters()
            parameters.ScopeKind <- "system"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/list-role-assignments", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore

            let! returnValue = deserializeContent<GraceReturnValue<RoleAssignment list>> response

            let seeded =
                returnValue.ReturnValue
                |> List.exists (fun assignment ->
                    assignment.RoleId.Equals("SystemAdmin", StringComparison.OrdinalIgnoreCase)
                    && assignment.Principal.PrincipalId = testUserId
                    && assignment.Source = "bootstrap")

            Assert.That(seeded, Is.True)
        }

    /// Verifies the access show role assignments without owner shows only current principal system assignments scenario.
    [<Test>]
    member _.AccessShowRoleAssignmentsWithoutOwnerShowsOnlyCurrentPrincipalSystemAssignments() =
        task {
            let currentUserId = $"{Guid.NewGuid()}"
            let otherUserId = $"{Guid.NewGuid()}"

            do! grantRoleAsync Client "" "" "" "system" "SystemReader" currentUserId
            do! grantRoleAsync Client "" "" "" "system" "SystemOperator" otherUserId

            use currentClient = createClientWithUserId currentUserId
            let parameters = Parameters.Access.ShowRoleAssignmentsParameters()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = currentClient.PostAsync("/authorize/show", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)

            let returnValue = deserialize<GraceReturnValue<RoleAssignment list>> responseText
            let assignments = returnValue.ReturnValue

            Assert.That(
                assignments
                |> List.exists (fun assignment ->
                    assignment.Principal.PrincipalId = currentUserId
                    && assignment.RoleId = "SystemReader"
                    && assignment.Scope = Scope.System),
                Is.True
            )

            Assert.That(
                assignments
                |> List.exists (fun assignment -> assignment.Principal.PrincipalId = otherUserId),
                Is.False
            )
        }

    /// Verifies the access show role assignments rejects repository without organization scenario.
    [<Test>]
    member _.AccessShowRoleAssignmentsRejectsRepositoryWithoutOrganization() =
        task {
            let parameters = Parameters.Access.ShowRoleAssignmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.RepositoryId <- $"{Guid.NewGuid()}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/show", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the access show role assignments rejects branch without repository scenario.
    [<Test>]
    member _.AccessShowRoleAssignmentsRejectsBranchWithoutRepository() =
        task {
            let! organizationId = createOrganizationAsync Client

            let parameters = Parameters.Access.ShowRoleAssignmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.BranchId <- $"{Guid.NewGuid()}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/show", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the access show role assignments rejects child scope without owner scenario.
    [<Test>]
    member _.AccessShowRoleAssignmentsRejectsChildScopeWithoutOwner() =
        task {
            let parameters = Parameters.Access.ShowRoleAssignmentsParameters()
            parameters.RepositoryId <- $"{Guid.NewGuid()}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/show", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the access list role assignments requires admin scope scenario.
    [<Test>]
    member _.AccessListRoleAssignmentsRequiresAdminScope() =
        task {
            let nonAdminUserId = $"{Guid.NewGuid()}"
            use nonAdminClient = createClientWithUserId nonAdminUserId

            let parameters = Parameters.Access.ListRoleAssignmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.ScopeKind <- "owner"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = nonAdminClient.PostAsync("/authorize/list-role-assignments", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Client.Configuration
open Grace.Types.Branch
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Net.Http.Json

/// Covers endpoint authorization scenarios.
[<Parallelizable(ParallelScope.All)>]
type EndpointAuthorizationTests() =

    /// Builds a deterministic client with user ID for integration setup fixture for the server integration access assertions.
    let createClientWithUserId (userId: string) =
        let client = PublishedAnswerCheck.CreateClient Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Builds a deterministic unauthenticated client for integration setup fixture for the server integration access assertions.
    let createUnauthenticatedClient () =
        let client = PublishedAnswerCheck.CreateClient Client.BaseAddress
        client

    /// Grants role needed by authorization-sensitive tests.
    let grantRoleAsync (client: HttpClient) scopeKind ownerId organizationId repositoryId branchId principalId roleId =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Count the persisted Branch events returned by IBranchActor.GetEvents as the setup user.
    let branchEventCountAsync repositoryId branchId =
        task {
            let parameters = BranchServerTestHelpers.getBranchParameters repositoryId branchId
            use! response = Client.PostAsync("/branch/getEvents", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! events = deserializeContent<GraceReturnValue<string array>> response
            Assert.That(events.ReturnValue, Is.Not.Empty)
            return events.ReturnValue.Length
        }

    /// Send the same command with distinct identities and correlation IDs. Every refusal must preserve the Branch event count.
    let checkBranchCommandAsync (route: string) (parameters: Parameters.Branch.BranchParameters) allowedRole rebasePath =
        task {
            let repositoryId = parameters.RepositoryId
            let branchId = parameters.BranchId
            let! before = branchEventCountAsync repositoryId branchId

            let roles =
                if rebasePath |> Option.isSome then
                    [ "NoGrant"; "BranchReader"; allowedRole ]
                else
                    [ "NoGrant"; "BranchReader"; "BranchWriter"; allowedRole ]

            for role in roles do
                let user = string (Guid.NewGuid())
                use caller = createClientWithUserId user

                if role <> "NoGrant" then
                    use! grant = grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId user role
                    grant.EnsureSuccessStatusCode() |> ignore

                // Rebase also checks RepositoryRead and the paths changed by its Reference.
                match rebasePath with
                | Some path when role = allowedRole ->
                    use! reader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryReader"
                    reader.EnsureSuccessStatusCode() |> ignore
                    caller.DefaultRequestHeaders.Add("x-grace-claims", user)

                    let rule =
                        Parameters.Access.UpsertPathPermissionParameters(
                            OwnerId = ownerId,
                            OrganizationId = organizationId,
                            RepositoryId = repositoryId,
                            Path = path,
                            CorrelationId = generateCorrelationId ()
                        )

                    rule.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = user, DirectoryPermission = "Modify"))
                    use! granted = Client.PostAsync("/authorize/upsert-path-permission", createJsonContent rule)
                    granted.EnsureSuccessStatusCode() |> ignore
                | _ -> ()

                // Each Branch role grants BranchRead. Verify visibility with the same caller before issuing the command.
                let hidden = role = "NoGrant"
                let get = BranchServerTestHelpers.getBranchParameters repositoryId branchId
                use! read = caller.PostAsync("/branch/get", createJsonContent get)
                let expectedRead = if hidden then HttpStatusCode.NotFound else HttpStatusCode.OK
                Assert.That(read.StatusCode, Is.EqualTo expectedRead, $"/branch/get as {role} before {route}")

                parameters.CorrelationId <- generateCorrelationId ()
                use! response = caller.PostAsync(route, createJsonContent (box parameters))

                if role = allowedRole then
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, $"{route} as {role}")
                else
                    let! after = branchEventCountAsync repositoryId branchId
                    Assert.That(after, Is.EqualTo before, $"{route} as {role} returned {response.StatusCode} and changed the Branch event count")
                    let expectedDenial = if hidden then HttpStatusCode.NotFound else HttpStatusCode.Forbidden
                    Assert.That(response.StatusCode, Is.EqualTo expectedDenial, $"{route} as {role}")
        }

    /// Gets default branch from the running test server.
    let getDefaultBranchAsync (repositoryId: string) =
        task {
            let repositoryIndex = repositoryIds |> Array.findIndex (fun candidate -> candidate = repositoryId)

            let branchId = repositoryDefaultBranchIds[repositoryIndex]
            let parameters = Parameters.Branch.GetBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            let timeoutAt = DateTime.UtcNow.AddSeconds(10.0)
            let mutable branch = None
            let mutable lastStatusCode = HttpStatusCode.OK
            let mutable lastResponseBody = String.Empty

            while branch.IsNone && DateTime.UtcNow < timeoutAt do
                parameters.CorrelationId <- generateCorrelationId ()

                let! response = Client.PostAsync("/branch/get", createJsonContent parameters)
                lastStatusCode <- response.StatusCode

                let! responseBody = response.Content.ReadAsStringAsync()
                lastResponseBody <- responseBody

                if response.IsSuccessStatusCode then
                    let returnValue = deserialize<GraceReturnValue<BranchDto>> responseBody
                    let branchDto = returnValue.ReturnValue

                    if
                        branchDto.BranchId <> Guid.Empty
                        && branchDto.LatestPromotion.ReferenceId <> Guid.Empty
                    then
                        branch <- Some branchDto

                if branch.IsNone then
                    do! System.Threading.Tasks.Task.Delay(TimeSpan.FromMilliseconds(250.0))

            match branch with
            | Some branch -> return branch
            | None ->
                Assert.Fail(
                    $"Timed out waiting for repository {repositoryId} to expose initial branch {branchId} through /branch/get. Last status: {lastStatusCode}; body: {lastResponseBody}"
                )

                return Unchecked.defaultof<BranchDto>
        }

    /// Builds create owner get parameters for route calls.
    let createOwnerGetParameters () =
        let parameters = Parameters.Owner.GetOwnerParameters()
        parameters.OwnerId <- ownerId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create owner set name parameters for route calls.
    let createOwnerSetNameParameters () =
        let parameters = Parameters.Owner.SetOwnerNameParameters()
        parameters.OwnerId <- ownerId
        parameters.NewName <- $"Owner{Guid.NewGuid():N}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create organization get parameters for route calls.
    let createOrganizationGetParameters () =
        let parameters = Parameters.Organization.GetOrganizationParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create organization set name parameters for route calls.
    let createOrganizationSetNameParameters () =
        let parameters = Parameters.Organization.SetOrganizationNameParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.NewName <- $"Org{Guid.NewGuid():N}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create repository get parameters for route calls.
    let createRepositoryGetParameters (repositoryId: string) =
        let parameters = Parameters.Repository.GetRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create repository set visibility parameters for route calls.
    let createRepositorySetVisibilityParameters (repositoryId: string) =
        let parameters = Parameters.Repository.SetRepositoryVisibilityParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.Visibility <- "Public"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create work item parameters for route calls.
    let createWorkItemParameters (repositoryId: string) =
        let parameters = Parameters.WorkItem.CreateWorkItemParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.WorkItemId <- $"{Guid.NewGuid()}"
        parameters.Title <- $"Work{Guid.NewGuid():N}"
        parameters.Description <- "Test work item"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create branch get parameters for route calls.
    let createBranchGetParameters (branch: BranchDto) =
        let parameters = Parameters.Branch.GetBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{branch.RepositoryId}"
        parameters.BranchId <- $"{branch.BranchId}"
        parameters.BranchName <- $"{branch.BranchName}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create branch annotate parameters for route calls.
    let createBranchAnnotateParameters (branch: BranchDto) =
        let parameters = Parameters.Branch.AnnotateParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{branch.RepositoryId}"
        parameters.BranchId <- $"{branch.BranchId}"
        parameters.BranchName <- $"{branch.BranchName}"
        parameters.TargetReferenceId <- branch.BasedOn.ReferenceId
        parameters.Path <- "does-not-matter-for-auth.txt"
        parameters.StartLine <- 1
        parameters.EndLine <- 1
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create branch commit parameters for route calls.
    let createBranchCommitParameters (branch: BranchDto) =
        let parameters = Parameters.Branch.CommitReferenceParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{branch.RepositoryId}"
        parameters.BranchId <- $"{branch.BranchId}"
        parameters.BranchName <- $"{branch.BranchName}"
        parameters.ReferenceId <- Guid.NewGuid()
        parameters.DirectoryVersionId <- branch.LatestPromotion.DirectoryId
        parameters.Sha256Hash <- $"{branch.LatestPromotion.Sha256Hash}"
        parameters.Message <- "Commit from test"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create branch enable commit parameters for route calls.
    let createBranchEnableCommitParameters (branch: BranchDto) =
        let parameters = Parameters.Branch.EnableFeatureParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{branch.RepositoryId}"
        parameters.BranchId <- $"{branch.BranchId}"
        parameters.BranchName <- $"{branch.BranchName}"
        parameters.Enabled <- true
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create download parameters for route calls.
    let createDownloadParameters (repositoryId: string) =
        let fileVersion = AccessStorageTestData.createFileVersion "images/test.txt"
        let parameters = Parameters.Storage.GetDownloadUriParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.ReferenceId <- Guid.NewGuid()
        parameters.RelativePath <- fileVersion.RelativePath
        parameters.Sha256Hash <- fileVersion.Sha256Hash
        parameters.Blake3Hash <- fileVersion.Blake3Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds create upload parameters for route calls.
    let createUploadParameters (repositoryId: string) =
        let parameters = Parameters.Storage.GetUploadUriParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId

        parameters.FileVersions <- [| AccessStorageTestData.createFileVersion "images/test.txt" |]

        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Saves one new file through the public CLI as a fresh principal on a new Branch, then checks the published Save,
    /// the Branch history the CLI returns to that principal, and the stored bytes without the CLI cache.
    /// `authorize` grants the principal's access for a RepositoryId, BranchId and principal, and returns the RelativeDirectory it writes.
    let cliSaveAsPrincipalAsync (authorize: string -> string -> string -> Threading.Tasks.Task<string>) (sendClaim: bool) =
        task {
            // A new repository gives the Branch and the empty working tree the same baseline.
            let repositoryId = string (Guid.NewGuid())

            let create =
                Parameters.Repository.CreateRepositoryParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    RepositoryName = $"PrincipalSave{Guid.NewGuid():N}",
                    CorrelationId = generateCorrelationId ()
                )

            use! created = Client.PostAsync("/repository/create", createJsonContent create)
            created.EnsureSuccessStatusCode() |> ignore
            let! result = deserializeContent<GraceReturnValue<Grace.Types.Repository.CreateRepositoryResult>> created

            let parentId =
                Common.requireGuidProperty (nameof BranchId) result.Properties[nameof BranchId]
                |> string

            let! parent = BranchServerTestHelpers.waitForBranchAsync repositoryId parentId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Principal{Guid.NewGuid():N}"
            let target = string branch.BranchId

            let enable =
                Parameters.Branch.EnableFeatureParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = target,
                    Enabled = true,
                    CorrelationId = generateCorrelationId ()
                )

            use! enabled = Client.PostAsync("/branch/enableSave", createJsonContent enable)
            enabled.EnsureSuccessStatusCode() |> ignore
            let user = string (Guid.NewGuid())
            let! folder = authorize repositoryId target user
            let! before = BranchServerTestHelpers.getBranchReferencesAsync repositoryId target
            let relativePath = folder + "/note.txt"
            let expected = Text.Encoding.UTF8.GetBytes($"principal save {Guid.NewGuid():N}")

            // Issue the CLI token as the principal; with sendClaim it carries the claim a path rule names.
            use agent = createClientWithUserId user

            if sendClaim then
                agent.DefaultRequestHeaders.Add("x-grace-claims", user)

            let request = Parameters.Auth.CreatePersonalAccessTokenParameters(TokenName = $"principal-{user}", CorrelationId = generateCorrelationId ())
            use! issued = agent.PostAsync("/authenticate/token/create", createJsonContent request)
            issued.EnsureSuccessStatusCode() |> ignore
            let! credentials = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> issued

            let! status, historyOutput =
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        let token = credentials.ReturnValue.Token
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                        Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })
                        let config = Current()
                        config.OwnerId <- Guid.Parse(ownerId)
                        config.OrganizationId <- Guid.Parse(organizationId)
                        config.RepositoryId <- Guid.Parse(repositoryId)
                        config.BranchId <- branch.BranchId
                        config.BranchName <- string branch.BranchName
                        config.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                        saveConfigFile (Path.Combine(config.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) config

                        Assert.That(
                            Directory.Exists(config.ObjectDirectory)
                            && not (Seq.isEmpty (Directory.EnumerateFiles(config.ObjectDirectory, "*", SearchOption.AllDirectories))),
                            Is.False
                        )

                        let path = Path.Combine(config.RootDirectory, relativePath)

                        Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore

                        File.WriteAllBytes(path, expected)

                        let exitCode, _ =
                            BranchServerTestHelpers.runGraceCommandWithCapturedStdout
                                [| "branch"; "save"; "--message"; "principal save"; "--output"; "Normal" |]

                        Assert.That(exitCode, Is.Zero)
                        let! status = Grace.CLI.Services.readGraceStatusFile ()

                        // The same principal reads the Branch history through the public CLI.
                        let historyExitCode, historyOutput =
                            BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "branch"; "get-references"; "--max-count"; "10"; "--output"; "Json" |]

                        Assert.That(historyExitCode, Is.Zero, historyOutput)
                        return status, historyOutput
                    })

            let! after = BranchServerTestHelpers.getBranchReferencesAsync repositoryId target

            let newSaves =
                after
                |> Array.filter (fun reference ->
                    reference.ReferenceType = ReferenceType.Save
                    && not (
                        before
                        |> Array.exists (fun existing -> existing.ReferenceId = reference.ReferenceId)
                    ))

            Assert.That(newSaves, Has.Length.EqualTo(1))
            let published = newSaves[0]
            let! saved = BranchServerTestHelpers.getBranchAsync repositoryId target
            let save = saved.LatestSave
            Assert.That(save.ReferenceId, Is.EqualTo(published.ReferenceId))
            Assert.That(saved.LatestReference.ReferenceId, Is.EqualTo(published.ReferenceId))
            Assert.That(save.BranchId, Is.EqualTo(branch.BranchId))
            Assert.That(status.RootDirectoryId, Is.Not.EqualTo(DirectoryVersionId.Empty))
            Assert.That(save.DirectoryId, Is.EqualTo(status.RootDirectoryId))
            Assert.That(save.Sha256Hash, Is.EqualTo(status.RootDirectorySha256Hash))
            Assert.That(save.Blake3Hash, Is.EqualTo(status.RootDirectoryBlake3Hash))
            let! unchanged = BranchServerTestHelpers.getBranchAsync repositoryId parentId
            Assert.That(unchanged.LatestReference.ReferenceId, Is.EqualTo(parent.LatestReference.ReferenceId))
            Assert.That(unchanged.LatestSave.ReferenceId, Is.EqualTo(parent.LatestSave.ReferenceId))

            // The principal's CLI history names this Branch and lists the same References, including the published Save.
            use history = Text.Json.JsonDocument.Parse(historyOutput)

            let historyBranch, historyReferences =
                deserialize<BranchDto * Grace.Types.Reference.ReferenceDto array>(history.RootElement.GetProperty("ReturnValue").GetRawText())

            Assert.That(historyBranch.BranchId, Is.EqualTo(branch.BranchId))

            Assert.That(
                historyReferences |> Array.map (fun reference -> reference.ReferenceId),
                Is.EquivalentTo(after |> Array.map (fun reference -> reference.ReferenceId))
            )

            Assert.That(
                historyReferences
                |> Array.exists (fun reference ->
                    reference.ReferenceId = published.ReferenceId
                    && reference.ReferenceType = ReferenceType.Save
                    && reference.DirectoryId = status.RootDirectoryId),
                Is.True
            )

            // Follow the published Save. A hash lookup could find the staged tree even if the Save points elsewhere.
            let listContents =
                Parameters.Branch.ListContentsParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = target,
                    ReferenceId = string published.ReferenceId,
                    CorrelationId = generateCorrelationId ()
                )

            use! listing = Client.PostAsync("/branch/listContents", createJsonContent listContents)
            listing.EnsureSuccessStatusCode() |> ignore
            let! contents = deserializeContent<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto array>> listing

            let root =
                contents.ReturnValue
                |> Seq.map (fun dto -> dto.DirectoryVersion)
                |> Seq.filter (fun directory -> directory.RelativePath = Constants.RootDirectoryPath)
                |> Seq.exactlyOne

            Assert.That(root.DirectoryVersionId, Is.EqualTo(status.RootDirectoryId))
            Assert.That(root.Sha256Hash, Is.EqualTo(status.RootDirectorySha256Hash))
            Assert.That(root.Blake3Hash, Is.EqualTo(status.RootDirectoryBlake3Hash))
            Assert.That(root.DirectoryVersionId, Is.EqualTo(published.DirectoryId))
            Assert.That(root.Sha256Hash, Is.EqualTo(published.Sha256Hash))
            Assert.That(root.Blake3Hash, Is.EqualTo(published.Blake3Hash))

            let file =
                contents.ReturnValue
                |> Seq.collect (fun dto -> dto.DirectoryVersion.Files)
                |> Seq.filter (fun file -> string file.RelativePath = relativePath)
                |> Seq.exactlyOne

            let download =
                Parameters.Storage.GetDownloadUriParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    ReferenceId = published.ReferenceId,
                    RelativePath = file.RelativePath,
                    Sha256Hash = file.Sha256Hash,
                    Blake3Hash = file.Blake3Hash,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = agent.PostAsync("/storage/getDownloadUri", createJsonContent download)
            response.EnsureSuccessStatusCode() |> ignore
            let! uri = response.Content.ReadAsStringAsync()
            use blob = new HttpClient()
            use! compressed = blob.GetStreamAsync(uri)
            use decoded = new GZipStream(compressed, CompressionMode.Decompress)
            use actual = new MemoryStream()
            do! decoded.CopyToAsync(actual)
            Assert.That(actual.ToArray(), Is.EqualTo(expected))
        }

    /// Verifies the allow anonymous endpoints return success scenario.
    [<Test>]
    member _.AllowAnonymousEndpointsReturnSuccess() =
        task {
            use client = createUnauthenticatedClient ()

            let! rootResponse = client.GetAsync("/")
            Assert.That(rootResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! healthResponse = client.GetAsync("/healthz")
            Assert.That(healthResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! configResponse = client.GetAsync("/authenticate/oidc/config")
            Assert.That(configResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! loginResponse = client.GetAsync("/authenticate/login")
            Assert.That(loginResponse.StatusCode, Is.AnyOf(HttpStatusCode.OK, HttpStatusCode.Redirect))

            let! providerLoginResponse = client.GetAsync("/authenticate/login/test")
            Assert.That(providerLoginResponse.StatusCode, Is.AnyOf(HttpStatusCode.OK, HttpStatusCode.Redirect, HttpStatusCode.NotFound))
        }

    /// Verifies the owner endpoints require authorization scenario.
    [<Test>]
    member _.OwnerEndpointsRequireAuthorization() =
        task {
            let ownerReader = $"{Guid.NewGuid()}"
            let ownerAdmin = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "owner" ownerId "" "" "" ownerReader "OwnerReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantAdmin = grantRoleAsync Client "owner" ownerId "" "" "" ownerAdmin "OwnerAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId ownerReader
            use adminClient = createClientWithUserId ownerAdmin
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthGet = unauthClient.PostAsync("/owner/get", createJsonContent (createOwnerGetParameters ()))
            Assert.That(unauthGet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedGet = unprivilegedClient.PostAsync("/owner/get", createJsonContent (createOwnerGetParameters ()))
            Assert.That(deniedGet.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! allowedGet = readerClient.PostAsync("/owner/get", createJsonContent (createOwnerGetParameters ()))
            Assert.That(allowedGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! unauthSet = unauthClient.PostAsync("/owner/setName", createJsonContent (createOwnerSetNameParameters ()))

            Assert.That(unauthSet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedSet = readerClient.PostAsync("/owner/setName", createJsonContent (createOwnerSetNameParameters ()))

            Assert.That(deniedSet.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! allowedSet = adminClient.PostAsync("/owner/setName", createJsonContent (createOwnerSetNameParameters ()))

            Assert.That(allowedSet.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the organization endpoints require authorization scenario.
    [<Test>]
    member _.OrganizationEndpointsRequireAuthorization() =
        task {
            let orgReader = $"{Guid.NewGuid()}"
            let orgAdmin = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "org" ownerId organizationId "" "" orgReader "OrganizationReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantAdmin = grantRoleAsync Client "org" ownerId organizationId "" "" orgAdmin "OrganizationAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId orgReader
            use adminClient = createClientWithUserId orgAdmin
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthGet = unauthClient.PostAsync("/organization/get", createJsonContent (createOrganizationGetParameters ()))
            Assert.That(unauthGet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedGet = unprivilegedClient.PostAsync("/organization/get", createJsonContent (createOrganizationGetParameters ()))
            Assert.That(deniedGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedGet = readerClient.PostAsync("/organization/get", createJsonContent (createOrganizationGetParameters ()))
            Assert.That(allowedGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! unauthSet = unauthClient.PostAsync("/organization/setName", createJsonContent (createOrganizationSetNameParameters ()))

            Assert.That(unauthSet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedSet = readerClient.PostAsync("/organization/setName", createJsonContent (createOrganizationSetNameParameters ()))

            Assert.That(deniedSet.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! allowedSet = adminClient.PostAsync("/organization/setName", createJsonContent (createOrganizationSetNameParameters ()))

            Assert.That(allowedSet.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// A caller who can't see an Organization gets the same answer for a missing one on the Repository listing and the six
    /// Organization admin routes. The admin routes also check requests from an admin of another Owner (#1704).
    [<Test>]
    member _.OrganizationAdminRoutesDontRevealTheOrganizationOrItsOwner() =
        task {
            let otherOwner = Parameters.Owner.CreateOwnerParameters()
            otherOwner.OwnerId <- $"{Guid.NewGuid()}"
            otherOwner.OwnerName <- $"Owner{Guid.NewGuid():N}"
            otherOwner.CorrelationId <- generateCorrelationId ()
            use! created = Client.PostAsync("/owner/create", createJsonContent otherOwner)
            Assert.That(created.StatusCode, Is.EqualTo HttpStatusCode.OK)

            let otherAdmin = $"{Guid.NewGuid()}"
            use! granted = grantRoleAsync Client "owner" otherOwner.OwnerId "" "" "" otherAdmin "OwnerAdmin"
            Assert.That(granted.StatusCode, Is.EqualTo HttpStatusCode.OK)

            // Every request in this test shares one correlation ID, so only the time can differ between two answers.
            let correlationId = generateCorrelationId ()

            /// The body one route takes for the Organization under the Owner.
            let parametersFor (route: string) (requestOwnerId: string) (requestOrganizationId: string) : obj =
                let parameters: Parameters.Organization.OrganizationParameters =
                    match route with
                    | "/organization/listRepositories" -> Parameters.Organization.ListRepositoriesParameters()
                    | "/organization/setName" -> Parameters.Organization.SetOrganizationNameParameters(NewName = $"Org{Guid.NewGuid():N}")
                    | "/organization/delete" -> Parameters.Organization.DeleteOrganizationParameters(DeleteReason = "Issue #1704 test")
                    | "/organization/setDescription" -> Parameters.Organization.SetOrganizationDescriptionParameters(Description = "Issue #1924 test")
                    | "/organization/setSearchVisibility" -> Parameters.Organization.SetOrganizationSearchVisibilityParameters(SearchVisibility = "NotVisible")
                    | "/organization/setType" -> Parameters.Organization.SetOrganizationTypeParameters(OrganizationType = "Private")
                    | _ -> Parameters.Organization.UndeleteOrganizationParameters()

                parameters.OwnerId <- requestOwnerId
                parameters.OrganizationId <- requestOrganizationId
                parameters.CorrelationId <- correlationId
                parameters

            /// Sends one request, and returns its status and its body without the time.
            let answerAsync (client: HttpClient) (route: string) (requestOwnerId: string) (requestOrganizationId: string) =
                task {
                    use! response = client.PostAsync(route, createJsonContent (parametersFor route requestOwnerId requestOrganizationId))
                    let! body = response.Content.ReadAsStringAsync()

                    let body =
                        match body.StartsWith '{' with
                        | true ->
                            let answer = System.Text.Json.Nodes.JsonNode.Parse(body).AsObject()

                            answer.Remove "EventTime" |> ignore
                            answer.ToJsonString()
                        | false -> body

                    return response.StatusCode, body
                }

            use noRole = createClientWithUserId $"{Guid.NewGuid()}"
            noRole.DefaultRequestHeaders.Add("X-Correlation-Id", correlationId)
            use otherOwnerAdmin = createClientWithUserId otherAdmin
            otherOwnerAdmin.DefaultRequestHeaders.Add("X-Correlation-Id", correlationId)

            let listing = "/organization/listRepositories"
            let! missing = answerAsync noRole listing ownerId $"{Guid.NewGuid()}"
            let! hidden = answerAsync noRole listing ownerId organizationId
            Assert.That(fst missing, Is.EqualTo HttpStatusCode.NotFound, listing)
            Assert.That(hidden, Is.EqualTo missing, listing)

            for route in
                [
                    "/organization/setName"
                    "/organization/delete"
                    "/organization/undelete"
                    "/organization/setDescription"
                    "/organization/setSearchVisibility"
                    "/organization/setType"
                ] do
                let! missingStatus, missingBody = answerAsync noRole route ownerId $"{Guid.NewGuid()}"
                Assert.That(missingStatus, Is.EqualTo HttpStatusCode.NotFound, $"{route} for a missing Organization: {missingBody}")

                for situation, client, requestOwnerId in
                    [
                        "no role, recorded Owner", noRole, ownerId
                        "no role, another Owner", noRole, otherOwner.OwnerId
                        "admin of another Owner", otherOwnerAdmin, otherOwner.OwnerId
                    ] do
                    let! status, body = answerAsync client route requestOwnerId organizationId
                    Assert.That((status, body), Is.EqualTo((missingStatus, missingBody)), $"{route}: {situation}")
        }

    /// Reading an Owner's or Organization's listing needs read on it, and changing its description, search visibility or
    /// type needs admin (#1924). A refused request changes nothing. A caller who can't see the Organization gets the answer
    /// a missing one gets.
    [<Test; NonParallelizable>]
    member _.OwnerAndOrganizationSettingsAndListingsRequireAGrant() =
        task {
            let newOwnerId = $"{Guid.NewGuid()}"
            let newOrganizationId = $"{Guid.NewGuid()}"

            /// Sends one request, and returns its status and body.
            let postAsync (client: HttpClient) (route: string) (parameters: obj) =
                task {
                    use! response = client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    return response.StatusCode, body
                }

            /// Sends one request as the test administrator, and requires it to succeed.
            let setUpAsync (route: string) (parameters: obj) =
                task {
                    let! status, body = postAsync Client route parameters
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{route}: {body}")
                    return body
                }

            let! _ = setUpAsync "/owner/create" (Parameters.Owner.CreateOwnerParameters(OwnerId = newOwnerId, OwnerName = $"Owner{Guid.NewGuid():N}"))

            let! _ =
                setUpAsync
                    "/organization/create"
                    (Parameters.Organization.CreateOrganizationParameters(
                        OwnerId = newOwnerId,
                        OrganizationId = newOrganizationId,
                        OrganizationName = $"Org{Guid.NewGuid():N}"
                    ))

            /// Creates a client for a new user who holds only this role.
            let clientWithRoleAsync (scope: string) (roleOrganizationId: string) (role: string) =
                task {
                    let user = $"{Guid.NewGuid()}"
                    use! granted = grantRoleAsync Client scope newOwnerId roleOrganizationId "" "" user role
                    Assert.That(granted.StatusCode, Is.EqualTo HttpStatusCode.OK, role)
                    return createClientWithUserId user
                }

            use noRole = createClientWithUserId $"{Guid.NewGuid()}"
            use! ownerReader = clientWithRoleAsync "owner" "" "OwnerReader"
            use! ownerContributor = clientWithRoleAsync "owner" "" "OwnerContributor"
            use! ownerAdmin = clientWithRoleAsync "owner" "" "OwnerAdmin"
            use! organizationReader = clientWithRoleAsync "org" newOrganizationId "OrganizationReader"
            use! organizationContributor = clientWithRoleAsync "org" newOrganizationId "OrganizationContributor"
            use! organizationAdmin = clientWithRoleAsync "org" newOrganizationId "OrganizationAdmin"

            /// Reads the six settings that the routes below can change.
            let settingsAsync () =
                task {
                    let! ownerBody = setUpAsync "/owner/get" (Parameters.Owner.GetOwnerParameters(OwnerId = newOwnerId))
                    let owner = (deserialize<GraceReturnValue<Grace.Types.Owner.OwnerDto>> ownerBody).ReturnValue

                    let! organizationBody =
                        setUpAsync
                            "/organization/get"
                            (Parameters.Organization.GetOrganizationParameters(OwnerId = newOwnerId, OrganizationId = newOrganizationId))

                    let organization = (deserialize<GraceReturnValue<Grace.Types.Organization.OrganizationDto>> organizationBody).ReturnValue

                    return
                        (owner.Description, owner.SearchVisibility, owner.OwnerType),
                        (organization.Description, organization.SearchVisibility, organization.OrganizationType)
                }

            let ownerSettings: (string * obj) list =
                [
                    "/owner/setDescription", Parameters.Owner.SetOwnerDescriptionParameters(OwnerId = newOwnerId, Description = "New Owner description")
                    "/owner/setSearchVisibility", Parameters.Owner.SetOwnerSearchVisibilityParameters(OwnerId = newOwnerId, SearchVisibility = "NotVisible")
                    "/owner/setType", Parameters.Owner.SetOwnerTypeParameters(OwnerId = newOwnerId, OwnerType = "Private")
                ]

            let organizationSettings: (string * obj) list =
                [
                    "/organization/setDescription",
                    Parameters.Organization.SetOrganizationDescriptionParameters(
                        OwnerId = newOwnerId,
                        OrganizationId = newOrganizationId,
                        Description = "New Organization description"
                    )
                    "/organization/setSearchVisibility",
                    Parameters.Organization.SetOrganizationSearchVisibilityParameters(
                        OwnerId = newOwnerId,
                        OrganizationId = newOrganizationId,
                        SearchVisibility = "NotVisible"
                    )
                    "/organization/setType",
                    Parameters.Organization.SetOrganizationTypeParameters(
                        OwnerId = newOwnerId,
                        OrganizationId = newOrganizationId,
                        OrganizationType = "Private"
                    )
                ]

            let listOrganizations: string * obj = "/owner/listOrganizations", Parameters.Owner.ListOrganizationsParameters(OwnerId = newOwnerId)

            let listRepositories: string * obj =
                "/organization/listRepositories", Parameters.Organization.ListRepositoriesParameters(OwnerId = newOwnerId, OrganizationId = newOrganizationId)

            let! original = settingsAsync ()

            let refused =
                [
                    for request in listOrganizations :: ownerSettings do
                        "no role", noRole, request, HttpStatusCode.Forbidden
                    for request in listRepositories :: organizationSettings do
                        "no role", noRole, request, HttpStatusCode.NotFound
                    for request in ownerSettings do
                        "OwnerReader", ownerReader, request, HttpStatusCode.Forbidden
                        "OwnerContributor", ownerContributor, request, HttpStatusCode.Forbidden
                    for request in organizationSettings do
                        "OrganizationReader", organizationReader, request, HttpStatusCode.Forbidden
                        "OrganizationContributor", organizationContributor, request, HttpStatusCode.Forbidden
                ]

            for caller, client, (route, parameters), expected in refused do
                let! status, body = postAsync client route parameters
                Assert.That(status, Is.EqualTo expected, $"{route} with {caller}: {body}")

            let! afterRefusals = settingsAsync ()
            Assert.That(afterRefusals, Is.EqualTo original, "A refused request changed a setting.")

            let allowed =
                [
                    "OwnerReader", ownerReader, listOrganizations
                    "OrganizationReader", organizationReader, listRepositories
                    for request in ownerSettings do
                        "OwnerAdmin", ownerAdmin, request
                    for request in organizationSettings do
                        "OrganizationAdmin", organizationAdmin, request
                ]

            for caller, client, (route, parameters) in allowed do
                let! status, body = postAsync client route parameters
                Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{route} with {caller}: {body}")

            let! changed = settingsAsync ()

            Assert.That(
                changed,
                Is.EqualTo(
                    (("New Owner description", SearchVisibility.NotVisible, OwnerType.Private),
                     ("New Organization description", SearchVisibility.NotVisible, OrganizationType.Private))
                )
            )

            /// Run the three public setters through the SDK as the same single-role administrator used above.
            let changeSettingsAsync (admin: HttpClient) (command: string) ids description =
                task {
                    let request =
                        Parameters.Auth.CreatePersonalAccessTokenParameters(
                            TokenName = $"settings-{Guid.NewGuid():N}",
                            CorrelationId = generateCorrelationId ()
                        )

                    use! issued = admin.PostAsync("/authenticate/token/create", createJsonContent request)
                    issued.EnsureSuccessStatusCode() |> ignore
                    let! credentials = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> issued
                    let created = credentials.ReturnValue

                    use cleanup =
                        { new IAsyncDisposable with
                            member _.DisposeAsync() =
                                System.Threading.Tasks.ValueTask(
                                    task {
                                        let revoke =
                                            Parameters.Auth.RevokePersonalAccessTokenParameters(
                                                TokenId = created.Summary.TokenId,
                                                CorrelationId = generateCorrelationId ()
                                            )

                                        use! response = admin.PostAsync("/authenticate/token/revoke", createJsonContent revoke)
                                        response.EnsureSuccessStatusCode() |> ignore
                                    }
                                )
                        }

                    do!
                        BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                            task {
                                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, created.Token)
                                Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some created.Token })

                                for action, option, value in
                                    [
                                        "set-description", "--description", description
                                        "set-search-visibility", "--search-visibility", "Visible"
                                        "set-type", $"--{command}-type", "Public"
                                    ] do
                                    let arguments = Array.concat [ [| command; action |]; ids; [| option; value; "--output"; "Json" |] ]
                                    let exitCode, _ = BranchServerTestHelpers.runGraceCommandWithCapturedStdout arguments
                                    Assert.That(exitCode, Is.Zero, $"{command} {action}")
                            })
                }

            let ownerIds = [| "--owner-id"; newOwnerId |]
            let organizationIds = Array.append ownerIds [| "--organization-id"; newOrganizationId |]
            do! changeSettingsAsync ownerAdmin "owner" ownerIds "CLI Owner"
            do! changeSettingsAsync organizationAdmin "organization" organizationIds "CLI Organization"
            let! afterCli = settingsAsync ()

            Assert.That(
                afterCli,
                Is.EqualTo((("CLI Owner", SearchVisibility.Visible, OwnerType.Public), ("CLI Organization", SearchVisibility.Visible, OrganizationType.Public)))
            )
        }

    /// Exercises the CLI and SDK as users who have only the Repository role needed for each operation.
    [<Test; NonParallelizable>]
    member _.RepositoryReaderAndAdminCanUseCliAndSdk() =
        task {
            let id = string (Guid.NewGuid())

            let create =
                Parameters.Repository.CreateRepositoryParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = id,
                    RepositoryName = $"Repo{Guid.NewGuid():N}"
                )

            use! created = Client.PostAsync("/repository/create", createJsonContent create)
            created.EnsureSuccessStatusCode() |> ignore
            let! result = deserializeContent<GraceReturnValue<Grace.Types.Repository.CreateRepositoryResult>> created
            let branchId = Common.requireGuidProperty (nameof BranchId) result.Properties[nameof BranchId]
            let! branch = BranchServerTestHelpers.waitForBranchAsync id (string branchId)

            /// Give each role its own user and temporary CLI configuration.
            let asRole role action =
                task {
                    let user = string (Guid.NewGuid())
                    use! granted = grantRoleAsync Client "repo" ownerId organizationId id "" user role
                    granted.EnsureSuccessStatusCode() |> ignore
                    use caller = createClientWithUserId user
                    let request = Parameters.Auth.CreatePersonalAccessTokenParameters(TokenName = $"repo-{user}", CorrelationId = generateCorrelationId ())
                    use! issued = caller.PostAsync("/authenticate/token/create", createJsonContent request)
                    issued.EnsureSuccessStatusCode() |> ignore
                    let! credentials = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> issued

                    return!
                        BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                            let token = credentials.ReturnValue.Token
                            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                            Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })
                            let config = Current()
                            config.OwnerId <- Guid.Parse ownerId
                            config.OrganizationId <- Guid.Parse organizationId
                            config.RepositoryId <- Guid.Parse id
                            config.BranchId <- branch.BranchId
                            config.BranchName <- string branch.BranchName
                            saveConfigFile (Path.Combine(config.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) config
                            action ())
                }

            /// Run the public command, which calls the corresponding F# SDK method.
            let run arguments =
                let code, output = BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "repository"; yield! arguments; "--output"; "Json" |]
                Assert.That(code, Is.Zero, output)
                output

            /// Require a successful SDK response before inspecting its value.
            let value (response: GraceResult<'T>) =
                match response with
                | Ok success -> success.ReturnValue
                | Error error -> failwith error.Error

            let! original =
                asRole "RepositoryReader" (fun () ->
                    task {
                        // The F# SDK has no Repository.Exists method.
                        let! exists =
                            Grace.SDK.Common.postServer<Parameters.Repository.RepositoryParameters, bool>(
                                createRepositoryGetParameters id,
                                "repository/exists"
                            )

                        Assert.That(value exists, Is.True)

                        let! empty =
                            Grace.SDK.Repository.IsEmpty(
                                Parameters.Repository.IsEmptyParameters(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = id)
                            )

                        Assert.That(value empty, Is.True)
                        use listed = Text.Json.JsonDocument.Parse(run [ "get-branches" ])
                        let branches = deserialize<BranchDto array>(listed.RootElement.GetProperty("ReturnValue").GetRawText())
                        Assert.That(branches |> Array.map _.BranchId, Is.EqualTo [| branch.BranchId |])

                        let! selected =
                            Grace.SDK.Repository.GetBranchesByBranchId(
                                Parameters.Repository.GetBranchesByBranchIdParameters(
                                    OwnerId = ownerId,
                                    OrganizationId = organizationId,
                                    RepositoryId = id,
                                    BranchIds = [| branch.BranchId |]
                                )
                            )

                        Assert.That(value selected |> Seq.map _.BranchId |> Seq.toArray, Is.EqualTo [| branch.BranchId |])
                        let! before = Grace.SDK.Repository.Get(createRepositoryGetParameters id)
                        return value before
                    })

            let newName = $"Renamed{Guid.NewGuid():N}"

            do!
                asRole "RepositoryAdmin" (fun () ->
                    task {
                        run
                            [
                                "set-allows-large-files"
                                "--allows-large-files"
                                if original.AllowsLargeFiles then "false" else "true"
                            ]
                        |> ignore

                        run
                            [
                                "set-conflict-resolution-policy"
                                "--conflict-resolution-policy"
                                "ConflictsAllowed"
                                "--confidence-threshold"
                                "0.25"
                            ]
                        |> ignore

                        run [ "set-name"; "--new-name"; newName ] |> ignore
                        let! after = Grace.SDK.Repository.Get(createRepositoryGetParameters id)
                        let changed = value after
                        Assert.That(string changed.RepositoryName, Is.EqualTo newName)
                        Assert.That(changed.AllowsLargeFiles, Is.EqualTo(not original.AllowsLargeFiles))
                        Assert.That(changed.ConflictResolutionPolicy, Is.EqualTo(ConflictResolutionPolicy.ConflictsAllowed 0.25f))
                    })
        }

    /// Reading a Repository's details or Branches needs read on it, and changing its name, large file setting or conflict
    /// resolution policy needs admin (#1925). A refused request changes nothing. A caller who can't see the Repository
    /// gets the answer a missing one gets.
    [<Test>]
    member _.RepositorySettingsAndReadsRequireAGrant() =
        task {
            let newRepositoryId = $"{Guid.NewGuid()}"

            /// Sends one request, and returns its status and body.
            let postAsync (client: HttpClient) (route: string) (parameters: obj) =
                task {
                    use! response = client.PostAsync(route, createJsonContent parameters)
                    let! body = response.Content.ReadAsStringAsync()
                    return response.StatusCode, body
                }

            /// Creates a client for a new user who holds only this role on the Repository.
            let clientWithRoleAsync (role: string) =
                task {
                    let user = $"{Guid.NewGuid()}"
                    use! granted = grantRoleAsync Client "repo" ownerId organizationId newRepositoryId "" user role
                    Assert.That(granted.StatusCode, Is.EqualTo HttpStatusCode.OK, role)
                    return createClientWithUserId user
                }

            let! createdStatus, createdBody =
                postAsync
                    Client
                    "/repository/create"
                    (Parameters.Repository.CreateRepositoryParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = newRepositoryId,
                        RepositoryName = $"Repo{Guid.NewGuid():N}"
                    ))

            Assert.That(createdStatus, Is.EqualTo HttpStatusCode.OK, createdBody)

            use noRole = createClientWithUserId $"{Guid.NewGuid()}"
            use! reader = clientWithRoleAsync "RepositoryReader"
            use! contributor = clientWithRoleAsync "RepositoryContributor"
            use! admin = clientWithRoleAsync "RepositoryAdmin"

            /// Reads the Repository as the test administrator.
            let repositoryAsync () =
                task {
                    let! status, body = postAsync Client "/repository/get" (createRepositoryGetParameters newRepositoryId)
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK, body)
                    return (deserialize<GraceReturnValue<Grace.Types.Repository.RepositoryDto>> body).ReturnValue
                }

            let! original = repositoryAsync ()
            let newName = $"Renamed{Guid.NewGuid():N}"

            let getBranches = Parameters.Repository.GetBranchesParameters(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = newRepositoryId)

            let! branchesStatus, branchesBody = postAsync Client "/repository/getBranches" getBranches
            Assert.That(branchesStatus, Is.EqualTo HttpStatusCode.OK, branchesBody)

            let branchIds =
                (deserialize<GraceReturnValue<Grace.Types.Branch.BranchDto array>> branchesBody).ReturnValue
                |> Array.map (fun branch -> branch.BranchId)

            Assert.That(branchIds, Is.Not.Empty)

            /// The four routes that read, for one Repository.
            let readsOf (repositoryId: string) : (string * obj) list =
                [
                    "/repository/exists", createRepositoryGetParameters repositoryId
                    "/repository/isEmpty", createRepositoryGetParameters repositoryId
                    "/repository/getBranches",
                    Parameters.Repository.GetBranchesParameters(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)
                    "/repository/getBranchesByBranchId",
                    Parameters.Repository.GetBranchesByBranchIdParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchIds = branchIds
                    )
                ]

            /// The three routes that change a setting, for one Repository.
            let settingsOf (repositoryId: string) : (string * obj) list =
                [
                    "/repository/setName",
                    Parameters.Repository.SetRepositoryNameParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        NewName = newName
                    )
                    "/repository/setAllowsLargeFiles",
                    Parameters.Repository.SetAllowsLargeFilesParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        AllowsLargeFiles = not original.AllowsLargeFiles
                    )
                    "/repository/setConflictResolutionPolicy",
                    Parameters.Repository.SetConflictResolutionPolicyParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        ConflictResolutionPolicy = nameof ConflictResolutionPolicy.ConflictsAllowed,
                        ConfidenceThreshold = 0.25f
                    )
                ]

            let reads = readsOf newRepositoryId
            let settings = settingsOf newRepositoryId
            let missingRepositoryId = $"{Guid.NewGuid()}"

            for (route, parameters), (_, missingParameters) in List.zip (reads @ settings) (readsOf missingRepositoryId @ settingsOf missingRepositoryId) do
                let! hiddenStatus, hiddenBody = postAsync noRole route parameters
                let! missingStatus, missingBody = postAsync noRole route missingParameters
                Assert.That(hiddenStatus, Is.EqualTo HttpStatusCode.NotFound, $"{route} with no role: {hiddenBody}")
                Assert.That(missingStatus, Is.EqualTo hiddenStatus, $"{route} for a missing Repository: {missingBody}")

                Assert.That(
                    (deserialize<GraceError> hiddenBody).Error,
                    Is.EqualTo((deserialize<GraceError> missingBody).Error),
                    $"{route}: a hidden and a missing Repository must get the same answer."
                )

            let refused =
                [
                    for request in settings do
                        "RepositoryReader", reader, request
                        "RepositoryContributor", contributor, request
                ]

            for caller, client, (route, parameters) in refused do
                let! status, body = postAsync client route parameters
                Assert.That(status, Is.EqualTo HttpStatusCode.Forbidden, $"{route} with {caller}: {body}")

            let! afterRefusals = repositoryAsync ()
            Assert.That(afterRefusals, Is.EqualTo original, "A refused request changed the Repository.")

            let allowed =
                [
                    for request in reads do
                        "RepositoryReader", reader, request
                        "RepositoryContributor", contributor, request
                    for request in settings do
                        "RepositoryAdmin", admin, request
                ]

            for caller, client, (route, parameters) in allowed do
                let! status, body = postAsync client route parameters
                Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{route} with {caller}: {body}")

            let! changed = repositoryAsync ()

            Assert.That(
                (string changed.RepositoryName, changed.AllowsLargeFiles, changed.ConflictResolutionPolicy),
                Is.EqualTo((newName, not original.AllowsLargeFiles, ConflictResolutionPolicy.ConflictsAllowed 0.25f))
            )
        }

    /// Verifies the repository endpoints require authorization scenario.
    [<Test>]
    member _.RepositoryEndpointsRequireAuthorization() =
        task {
            let repositoryId = repositoryIds[0]
            let repoReader = $"{Guid.NewGuid()}"
            let repoAdmin = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantAdmin = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoAdmin "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId repoReader
            use adminClient = createClientWithUserId repoAdmin
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthGet = unauthClient.PostAsync("/repository/get", createJsonContent (createRepositoryGetParameters repositoryId))
            Assert.That(unauthGet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedGet = unprivilegedClient.PostAsync("/repository/get", createJsonContent (createRepositoryGetParameters repositoryId))
            Assert.That(deniedGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedGet = readerClient.PostAsync("/repository/get", createJsonContent (createRepositoryGetParameters repositoryId))
            Assert.That(allowedGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! unauthSet = unauthClient.PostAsync("/repository/setVisibility", createJsonContent (createRepositorySetVisibilityParameters repositoryId))

            Assert.That(unauthSet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedSet = readerClient.PostAsync("/repository/setVisibility", createJsonContent (createRepositorySetVisibilityParameters repositoryId))

            Assert.That(deniedSet.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! allowedSet = adminClient.PostAsync("/repository/setVisibility", createJsonContent (createRepositorySetVisibilityParameters repositoryId))

            Assert.That(allowedSet.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the work create requires repository write scenario.
    [<Test>]
    member _.WorkCreateRequiresRepositoryWrite() =
        task {
            let repositoryId = repositoryIds[0]
            let repoReader = $"{Guid.NewGuid()}"
            let repoWriter = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" repoWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId repoReader
            use writerClient = createClientWithUserId repoWriter

            let! unauthResponse = unauthClient.PostAsync("/work/create", createJsonContent (createWorkItemParameters repositoryId))

            Assert.That(unauthResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedResponse = readerClient.PostAsync("/work/create", createJsonContent (createWorkItemParameters repositoryId))

            Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! allowedResponse = writerClient.PostAsync("/work/create", createJsonContent (createWorkItemParameters repositoryId))

            Assert.That(allowedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Only BranchAdmin may delete a Branch, change its parent or configure its settings.
    [<TestCase("/branch/delete")>]
    [<TestCase("/branch/enableAssign")>]
    [<TestCase("/branch/enableAutoRebase")>]
    [<TestCase("/branch/enableCheckpoint")>]
    [<TestCase("/branch/enableExternal")>]
    [<TestCase("/branch/enablePromotion")>]
    [<TestCase("/branch/enableSave")>]
    [<TestCase("/branch/enableTag")>]
    [<TestCase("/branch/setPromotionMode")>]
    [<TestCase("/branch/updateParentBranch")>]
    [<NonParallelizable>]
    member _.BranchAdministrationRequiresBranchAdmin(route: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! parent = getDefaultBranchAsync repositoryId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Admin{Guid.NewGuid():N}"

            let! parameters =
                task {
                    match route with
                    | "/branch/delete" ->
                        return
                            Parameters.Branch.DeleteBranchParameters(Force = true, DeleteReason = "Branch permission test")
                            :> Parameters.Branch.BranchParameters
                    | "/branch/setPromotionMode" ->
                        return
                            Parameters.Branch.SetPromotionModeParameters(PromotionMode = nameof BranchPromotionMode.GroupOnly)
                            :> Parameters.Branch.BranchParameters
                    | "/branch/updateParentBranch" ->
                        let! next = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Parent{Guid.NewGuid():N}"
                        do! BranchServerTestHelpers.enablePromotionAsync repositoryId next
                        return Parameters.Branch.UpdateParentBranchParameters(NewParentBranchId = string next.BranchId) :> Parameters.Branch.BranchParameters
                    | _ ->
                        let enabled =
                            match route with
                            | "/branch/enableAssign" -> branch.AssignEnabled
                            | "/branch/enableAutoRebase" -> branch.AutoRebaseEnabled
                            | "/branch/enableCheckpoint" -> branch.CheckpointEnabled
                            | "/branch/enableExternal" -> branch.ExternalEnabled
                            | "/branch/enablePromotion" -> branch.PromotionEnabled
                            | "/branch/enableSave" -> branch.SaveEnabled
                            | "/branch/enableTag" -> branch.TagEnabled
                            | _ -> invalidArg (nameof route) route

                        return Parameters.Branch.EnableFeatureParameters(Enabled = not enabled) :> Parameters.Branch.BranchParameters
                }

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- string branch.BranchId
            do! checkBranchCommandAsync route parameters "BranchAdmin" None
        }

    /// Both BranchWriter and BranchAdmin can rebase when the Reference path is writable.
    [<TestCase("BranchWriter")>]
    [<TestCase("BranchAdmin")>]
    [<NonParallelizable>]
    member _.BranchRebaseRequiresBranchWrite(role: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! main = getDefaultBranchAsync repositoryId
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId main $"Parent{Guid.NewGuid():N}"
            let path = $"rebase-{Guid.NewGuid():N}"
            let payload = Text.Encoding.UTF8.GetBytes("synthetic rebase")

            let file =
                FileVersion.CreateWithHashes
                    $"{path}/note.txt"
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            // Rebase validates immediate children even when both References use the same root DirectoryVersion.
            let nested = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId path file
            let root = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ nested ]
            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload file
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ nested; root ]
            use! save = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId parent root.DirectoryVersionId root.Sha256Hash
            save.EnsureSuccessStatusCode() |> ignore
            let! saved = BranchServerTestHelpers.getBranchAsync repositoryId (string parent.BranchId)
            let! promoted = BranchServerTestHelpers.assignLatestSaveAsync repositoryId saved
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId promoted $"Child{Guid.NewGuid():N}"

            let parameters =
                Parameters.Branch.RebaseParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = string child.BranchId,
                    ReferenceId = Guid.NewGuid(),
                    BasedOn = promoted.LatestPromotion.ReferenceId
                )

            do! checkBranchCommandAsync "/branch/rebase" parameters role (Some path)
            let! references = BranchServerTestHelpers.getBranchReferencesAsync repositoryId parameters.BranchId

            Assert.That(
                references
                |> Array.exists (fun reference ->
                    reference.ReferenceId = parameters.ReferenceId
                    && reference.ReferenceType = ReferenceType.Rebase),
                Is.True
            )
        }

    /// Save through the public CLI with only the assigned Branch and path grants, read the Branch history as that principal,
    /// then read the stored text without the CLI cache.
    [<Test; NonParallelizable>]
    member _.AssignedBranchNormalCliSavePublishesDownloadedBytes() =
        cliSaveAsPrincipalAsync
            (fun repositoryId target user ->
                task {
                    let folder = $"assigned-{user}/client"
                    use! reader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryReader"
                    use! writer = grantRoleAsync Client "branch" ownerId organizationId repositoryId target user "BranchWriter"
                    reader.EnsureSuccessStatusCode() |> ignore
                    writer.EnsureSuccessStatusCode() |> ignore

                    let rule =
                        Parameters.Access.UpsertPathPermissionParameters(
                            OwnerId = ownerId,
                            OrganizationId = organizationId,
                            RepositoryId = repositoryId,
                            Path = folder,
                            CorrelationId = generateCorrelationId ()
                        )

                    rule.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = user, DirectoryPermission = "Modify"))
                    use! granted = Client.PostAsync("/authorize/upsert-path-permission", createJsonContent rule)
                    granted.EnsureSuccessStatusCode() |> ignore
                    return folder
                })
            true

    /// Save through the public CLI as an ordinary RepositoryContributor whose configuration names the BranchId,
    /// read the Branch history as that principal, then read the stored text without the CLI cache.
    [<Test; NonParallelizable>]
    member _.RepositoryContributorNormalCliSavePublishesDownloadedBytes() =
        cliSaveAsPrincipalAsync
            (fun repositoryId _ user ->
                task {
                    use! contributor = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryContributor"
                    contributor.EnsureSuccessStatusCode() |> ignore
                    return $"contributor-{user}"
                })
            false

    /// Check whole-file upload responses with Branch and Repository grants, without using or printing the returned URLs.
    [<TestCase("/storage/getUploadMetadataForFiles"); TestCase("/storage/getUploadUri"); NonParallelizable>]
    member _.WholeFileUploadRequiresBranchAndPathPermissions(route: string) =
        task {
            let repositoryId = repositoryIds[2]
            let! parent = getDefaultBranchAsync repositoryId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Assigned{Guid.NewGuid():N}"
            let assigned = string branch.BranchId
            let other = string parent.BranchId
            let user = string (Guid.NewGuid())
            let contributorId = string (Guid.NewGuid())
            use agent = createClientWithUserId user
            use contributor = createClientWithUserId contributorId
            agent.DefaultRequestHeaders.Add("x-grace-claims", user)
            contributor.DefaultRequestHeaders.Add("x-grace-claims", contributorId)
            use! reader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryReader"
            use! writer = grantRoleAsync Client "branch" ownerId organizationId repositoryId assigned user "BranchWriter"
            use! granted = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" contributorId "RepositoryContributor"
            reader.EnsureSuccessStatusCode() |> ignore
            writer.EnsureSuccessStatusCode() |> ignore
            granted.EnsureSuccessStatusCode() |> ignore

            /// Apply the same explicit denial to both principals below the agent's permitted RelativePath.
            let setPermission path claims permission =
                task {
                    let rule =
                        Parameters.Access.UpsertPathPermissionParameters(
                            OwnerId = ownerId,
                            OrganizationId = organizationId,
                            RepositoryId = repositoryId,
                            Path = path,
                            CorrelationId = generateCorrelationId ()
                        )

                    for claim in claims do
                        rule.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = claim, DirectoryPermission = permission))

                    use! response = Client.PostAsync("/authorize/upsert-path-permission", createJsonContent rule)
                    response.EnsureSuccessStatusCode() |> ignore
                }

            let path = $"assigned-{user}/client"
            let allowed = path + "/test.txt"
            let denied = path + "/private/test.txt"
            do! setPermission path [ user ] "Modify"
            do! setPermission (path + "/private") [ user; contributorId ] "NoAccess"

            /// Omit BranchId on the wire for Repository-wide requests. Keep response bodies out of NUnit diagnostics.
            let check (label: string) (client: HttpClient) (branchId: string option) relativePath (expected: HttpStatusCode) =
                task {
                    let request =
                        {|
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = repositoryId
                            FileVersions = [| AccessStorageTestData.createFileVersion relativePath |]
                            CorrelationId = generateCorrelationId ()
                        |}

                    use content =
                        match branchId with
                        | Some id -> createJsonContent {| request with BranchId = id |}
                        | None -> createJsonContent request

                    use! response = client.PostAsync(route, content)
                    Assert.That(response.StatusCode, Is.EqualTo expected, label)
                    let! body = response.Content.ReadAsStringAsync()

                    if expected = HttpStatusCode.Forbidden then
                        let containsUrl = body.Replace("\\/", "/").Contains("://", StringComparison.Ordinal)

                        Assert.That(containsUrl, Is.False, label)
                        Assert.That(response.Headers.Location |> isNull, Is.True, label)
                    else
                        let hasUpload =
                            try
                                let uri =
                                    if route = "/storage/getUploadUri" then
                                        let uploads = deserialize<System.Collections.Generic.Dictionary<string, Uri>> body
                                        if uploads.Count = 1 then uploads[relativePath] else null
                                    else
                                        let metadata = (deserialize<GraceReturnValue<Parameters.Storage.UploadMetadata array>> body).ReturnValue

                                        if metadata.Length = 1 && metadata[0].RelativePath = relativePath then
                                            metadata[0].BlobUriWithSasToken
                                        else
                                            null

                                not (isNull uri)
                                && uri.IsAbsoluteUri
                                && (uri.Scheme = "https" || uri.Scheme = "http")
                            with _ ->
                                false

                        Assert.That(hasUpload, Is.True, label)
                }

            do! check "Agent, assigned Branch" agent (Some assigned) allowed HttpStatusCode.OK
            do! check "Agent, parent Branch" agent (Some other) allowed HttpStatusCode.Forbidden
            do! check "Agent, omitted BranchId" agent None allowed HttpStatusCode.Forbidden
            do! check "Agent, NoAccess" agent (Some assigned) denied HttpStatusCode.Forbidden
            let writable = $"contributor-{contributorId}/test.txt"
            do! check "Agent, no Modify" agent (Some assigned) writable HttpStatusCode.Forbidden
            do! check "Contributor, assigned Branch" contributor (Some assigned) writable HttpStatusCode.OK
            do! check "Contributor, parent Branch" contributor (Some other) writable HttpStatusCode.OK
            do! check "Contributor, omitted BranchId" contributor None writable HttpStatusCode.OK
            do! check "Contributor, NoAccess on Branch" contributor (Some assigned) denied HttpStatusCode.Forbidden
            do! check "Contributor, NoAccess without BranchId" contributor None denied HttpStatusCode.Forbidden

            for before in [ branch; parent ] do
                let! after = BranchServerTestHelpers.getBranchAsync repositoryId (string before.BranchId)
                Assert.That(after.LatestReference.ReferenceId, Is.EqualTo before.LatestReference.ReferenceId)
        }

    /// A RepositoryReader whose claim has a NoAccess rule on a directory gets 403 and no link for a file two levels
    /// below it, while a sibling file outside the rule downloads with its stored bytes. Denied bytes are never fetched.
    [<Test>]
    member _.DirectoryNoAccessDeniesDescendantDownloadButNotSibling() =
        task {
            // A run-owned Repository keeps this rule away from shared fixtures.
            let repositoryId = string (Guid.NewGuid())

            let create =
                Parameters.Repository.CreateRepositoryParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    RepositoryName = $"DirectoryDeny{Guid.NewGuid():N}",
                    CorrelationId = generateCorrelationId ()
                )

            use! created = Client.PostAsync("/repository/create", createJsonContent create)
            created.EnsureSuccessStatusCode() |> ignore

            let user = string (Guid.NewGuid())
            use reader = createClientWithUserId user
            reader.DefaultRequestHeaders.Add("x-grace-claims", user)
            use! granted = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryReader"
            granted.EnsureSuccessStatusCode() |> ignore

            let rule =
                Parameters.Access.UpsertPathPermissionParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    Path = "docs/private",
                    CorrelationId = generateCorrelationId ()
                )

            rule.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = user, DirectoryPermission = "NoAccess"))
            use! ruled = Client.PostAsync("/authorize/upsert-path-permission", createJsonContent rule)
            ruled.EnsureSuccessStatusCode() |> ignore

            /// Stores the payload as the setup user, so both files exist and only the rule separates them.
            let storeAsync relativePath (payload: byte array) =
                task {
                    let file =
                        FileVersion.CreateWithHashes
                            relativePath
                            (BranchServerTestHelpers.sha256Hex payload)
                            (BranchServerTestHelpers.blake3Hex payload)
                            String.Empty
                            false
                            (int64 payload.Length)

                    do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload file
                    return file
                }

            let! denied = storeAsync "docs/private/nested/secret.txt" (Text.Encoding.UTF8.GetBytes($"denied {Guid.NewGuid():N}"))
            let expected = Text.Encoding.UTF8.GetBytes($"sibling {Guid.NewGuid():N}")
            let! sibling = storeAsync "docs/private.txt" expected

            /// Builds one DirectoryVersion holding `children` and `files`, sized as both together, with Grace's hashes.
            let directoryAt (path: string) (children: Grace.Types.Common.DirectoryVersion list) (files: FileVersion list) =
                let relativePath = RelativePath path

                let entries =
                    [|
                        for child in children do
                            Grace.Shared.Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash
                        for file in files do
                            Grace.Shared.Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
                    |]

                Grace.Types.Common.DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repositoryId)
                    relativePath
                    (Grace.Shared.Services.computeSha256ForDirectoryEntries relativePath entries)
                    (Grace.Shared.Services.computeBlake3ForDirectory relativePath entries)
                    (Collections.Generic.List<DirectoryVersionId>(children |> List.map (fun child -> child.DirectoryVersionId)))
                    (Collections.Generic.List<FileVersion>(files))
                    ((children |> List.sumBy (fun child -> child.Size))
                     + (files |> List.sumBy (fun file -> file.Size)))

            // Downloads prove the file through a saved Reference, so save one tree that reaches both files.
            let nested = directoryAt "docs/private/nested" [] [ denied ]
            let privateDirectory = directoryAt "docs/private" [ nested ] []
            let docs = directoryAt "docs" [ privateDirectory ] [ sibling ]
            let root = directoryAt Constants.RootDirectoryPath [ docs ] []
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ nested; privateDirectory; docs; root ]
            let! parentBranchId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId parentBranchId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"DirectoryDeny{Guid.NewGuid():N}"
            use! saved = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            saved.EnsureSuccessStatusCode() |> ignore
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"

            /// Asks for a download link as the reader, proving the file through the saved Reference.
            let requestAsync (file: FileVersion) =
                let download =
                    Parameters.Storage.GetDownloadUriParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        ReferenceId = savedBranch.LatestSave.ReferenceId,
                        RelativePath = file.RelativePath,
                        Sha256Hash = file.Sha256Hash,
                        Blake3Hash = file.Blake3Hash,
                        CorrelationId = generateCorrelationId ()
                    )

                reader.PostAsync("/storage/getDownloadUri", createJsonContent download)

            // Keep the refused body out of NUnit diagnostics; check only that it carries no link.
            use! refused = requestAsync denied
            Assert.That(refused.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)
            let! refusedBody = refused.Content.ReadAsStringAsync()

            let containsUrl = refusedBody.Replace("\\/", "/").Contains("://", StringComparison.Ordinal)

            Assert.That(containsUrl, Is.False)
            Assert.That(refused.Headers.Location |> isNull, Is.True)

            use! allowed = requestAsync sibling
            allowed.EnsureSuccessStatusCode() |> ignore
            let! uri = allowed.Content.ReadAsStringAsync()
            use blob = new HttpClient()
            use! compressed = blob.GetStreamAsync(uri)
            use decoded = new GZipStream(compressed, CompressionMode.Decompress)
            use actual = new MemoryStream()
            do! decoded.CopyToAsync(actual)
            Assert.That(actual.ToArray(), Is.EqualTo(expected))
        }

    /// Stage a nested change and prove the destination independently rejects reuse outside the grant.
    [<Test; NonParallelizable>]
    member _.AssignedBranchDirectoryWritesAndReferenceChanges() =
        task {
            let repositoryId = repositoryIds[2]
            let! parent = getDefaultBranchAsync repositoryId
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parent $"Assigned{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enableCommitAsync repositoryId branch
            let target = string branch.BranchId
            let user = string (Guid.NewGuid())
            let folder = $"assigned-{user}"
            let path = folder + "/client"
            use agent = createClientWithUserId user
            agent.DefaultRequestHeaders.Add("x-grace-claims", user)
            use! reader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" user "RepositoryReader"
            use! writer = grantRoleAsync Client "branch" ownerId organizationId repositoryId target user "BranchWriter"
            reader.EnsureSuccessStatusCode() |> ignore
            writer.EnsureSuccessStatusCode() |> ignore
            let directory name children = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId name children
            let client = directory path []
            let src = directory folder [ client ]
            let root = directory "." [ src ]

            let single branchId =
                let p =
                    Parameters.DirectoryVersion.CreateParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = branchId,
                        DirectoryVersionId = string client.DirectoryVersionId,
                        DirectoryVersion = client,
                        CorrelationId = generateCorrelationId ()
                    )

                agent.PostAsync("/directory/create", createJsonContent p)

            use! noPath = single target
            Assert.That(noPath.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)

            let rule =
                Parameters.Access.UpsertPathPermissionParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    Path = path,
                    CorrelationId = generateCorrelationId ()
                )

            rule.ClaimPermissions.Add(Parameters.Access.ClaimPermissionParameters(Claim = user, DirectoryPermission = "Modify"))
            use! granted = Client.PostAsync("/authorize/upsert-path-permission", createJsonContent rule)
            granted.EnsureSuccessStatusCode() |> ignore
            use! other = single (string parent.BranchId)
            Assert.That(other.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)
            use! saved = single target
            saved.EnsureSuccessStatusCode() |> ignore

            let batch nodes =
                let p =
                    Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = target,
                        CorrelationId = generateCorrelationId ()
                    )

                p.DirectoryVersions.AddRange nodes
                agent.PostAsync("/directory/saveDirectoryVersions", createJsonContent p)

            let sibling = directory (folder + "/server") []
            use! mixed = batch [ src; sibling ]
            Assert.That(mixed.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)
            use! parents = batch [ root; src ]
            parents.EnsureSuccessStatusCode() |> ignore

            let commit destination (node: DirectoryVersion) =
                let p = createBranchCommitParameters destination
                p.DirectoryVersionId <- node.DirectoryVersionId
                p.Sha256Hash <- node.Sha256Hash
                agent.PostAsync("/branch/commit", createJsonContent p)

            use! otherDestination = commit parent root
            Assert.That(otherDestination.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)
            use! allowed = commit branch root
            allowed.EnsureSuccessStatusCode() |> ignore
            let changed = directory folder [ client; sibling ]
            let forbidden = directory "." [ changed ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ sibling; changed; forbidden ]
            use! denied = commit branch forbidden
            Assert.That(denied.StatusCode, Is.EqualTo HttpStatusCode.Forbidden)
            let! current = BranchServerTestHelpers.getBranchAsync repositoryId target
            Assert.That(current.LatestReference.DirectoryId, Is.EqualTo root.DirectoryVersionId)
        }

    /// Verifies the branch endpoints require authorization scenario.
    [<Test>]
    member _.BranchEndpointsRequireAuthorization() =
        task {
            let repositoryId = repositoryIds[0]
            let! branch = getDefaultBranchAsync repositoryId

            let branchReader = $"{Guid.NewGuid()}"
            let branchWriter = $"{Guid.NewGuid()}"
            let branchAdmin = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" branchReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" branchWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantAdmin = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" branchAdmin "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId branchReader
            use writerClient = createClientWithUserId branchWriter
            use adminClient = createClientWithUserId branchAdmin
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthGet = unauthClient.PostAsync("/branch/get", createJsonContent (createBranchGetParameters branch))
            Assert.That(unauthGet.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedGet = unprivilegedClient.PostAsync("/branch/get", createJsonContent (createBranchGetParameters branch))
            Assert.That(deniedGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedGet = readerClient.PostAsync("/branch/get", createJsonContent (createBranchGetParameters branch))
            Assert.That(allowedGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! unauthAnnotate = unauthClient.PostAsync("/branch/annotate", createJsonContent (createBranchAnnotateParameters branch))
            Assert.That(unauthAnnotate.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedAnnotate = unprivilegedClient.PostAsync("/branch/annotate", createJsonContent (createBranchAnnotateParameters branch))
            Assert.That(deniedAnnotate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerAnnotate = readerClient.PostAsync("/branch/annotate", createJsonContent (createBranchAnnotateParameters branch))
            Assert.That(readerAnnotate.StatusCode, Is.Not.EqualTo(HttpStatusCode.Unauthorized))
            Assert.That(readerAnnotate.StatusCode, Is.Not.EqualTo(HttpStatusCode.Forbidden))

            let! enableCommitResponse = adminClient.PostAsync("/branch/enableCommit", createJsonContent (createBranchEnableCommitParameters branch))

            Assert.That(enableCommitResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! deniedEnable = writerClient.PostAsync("/branch/enableCommit", createJsonContent (createBranchEnableCommitParameters branch))

            Assert.That(deniedEnable.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! unauthCommit = unauthClient.PostAsync("/branch/commit", createJsonContent (createBranchCommitParameters branch))

            Assert.That(unauthCommit.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedCommit = unprivilegedClient.PostAsync("/branch/commit", createJsonContent (createBranchCommitParameters branch))

            Assert.That(deniedCommit.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedCommit = writerClient.PostAsync("/branch/commit", createJsonContent (createBranchCommitParameters branch))

            Assert.That(allowedCommit.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the storage endpoints require path authorization scenario.
    [<Test>]
    member _.StorageEndpointsRequirePathAuthorization() =
        task {
            let repositoryId = repositoryIds[0]
            let pathReader = $"{Guid.NewGuid()}"
            let pathWriter = $"{Guid.NewGuid()}"

            let! grantReader = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathReader "RepositoryReader"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! grantWriter = grantRoleAsync Client "repo" ownerId organizationId repositoryId "" pathWriter "RepositoryContributor"
            Assert.That(grantWriter.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use unauthClient = createUnauthenticatedClient ()
            use readerClient = createClientWithUserId pathReader
            use writerClient = createClientWithUserId pathWriter
            use unprivilegedClient = createClientWithUserId $"{Guid.NewGuid()}"

            let! unauthDownload = unauthClient.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId))

            Assert.That(unauthDownload.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedDownload = unprivilegedClient.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId))

            Assert.That(deniedDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! unknownReferenceDownload = readerClient.PostAsync("/storage/getDownloadUri", createJsonContent (createDownloadParameters repositoryId))

            Assert.That(unknownReferenceDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            // A repository reader still gets a download URI when the request proves a visible Reference reaches the file.
            let payload = Text.Encoding.UTF8.GetBytes($"access-storage-download-{Guid.NewGuid():N}")

            let fileVersion =
                FileVersion.CreateWithHashes
                    (RelativePath $"images/access-download-{Guid.NewGuid():N}.txt")
                    (BranchServerTestHelpers.sha256Hex payload)
                    (BranchServerTestHelpers.blake3Hex payload)
                    String.Empty
                    false
                    (int64 payload.Length)

            let root = BranchServerTestHelpers.createRootDirectoryVersion repositoryId fileVersion
            do! BranchServerTestHelpers.uploadFileToObjectStorageAsync repositoryId payload fileVersion
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]
            let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"AccessStorageDownload{Guid.NewGuid():N}"

            let! saveResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash

            let! saveBody = saveResponse.Content.ReadAsStringAsync()
            Assert.That(saveResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), saveBody)
            let! savedBranch = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"

            let reachableDownloadParameters = createDownloadParameters repositoryId
            reachableDownloadParameters.ReferenceId <- savedBranch.LatestSave.ReferenceId
            reachableDownloadParameters.RelativePath <- fileVersion.RelativePath
            reachableDownloadParameters.Sha256Hash <- fileVersion.Sha256Hash
            reachableDownloadParameters.Blake3Hash <- fileVersion.Blake3Hash

            let! allowedDownload = readerClient.PostAsync("/storage/getDownloadUri", createJsonContent reachableDownloadParameters)

            let! allowedDownloadBody = allowedDownload.Content.ReadAsStringAsync()
            Assert.That(allowedDownload.StatusCode, Is.EqualTo(HttpStatusCode.OK), allowedDownloadBody)

            let! unauthUpload = unauthClient.PostAsync("/storage/getUploadUri", createJsonContent (createUploadParameters repositoryId))

            Assert.That(unauthUpload.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! deniedUpload = unprivilegedClient.PostAsync("/storage/getUploadUri", createJsonContent (createUploadParameters repositoryId))

            Assert.That(deniedUpload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! allowedUpload = writerClient.PostAsync("/storage/getUploadUri", createJsonContent (createUploadParameters repositoryId))

            Assert.That(allowedUpload.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }
