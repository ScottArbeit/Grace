namespace Grace.Authorization.Tests

open Grace.Shared.Authorization
open Grace.Shared.Parameters.Access
open Grace.Shared.Utilities
open Grace.Types.Authorization
open NUnit.Framework
open System

/// Pins the narrow Repository-scoped DirectoryVersionWriter role and that every existing role is unchanged.
[<Parallelizable(ParallelScope.All)>]
type DirectoryVersionWriterRoleTests() =

    let roleCatalog = RoleCatalog.getAll ()

    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "agent-1" }
    let ownerId = Guid.Parse("12600000-0000-4000-8000-000000000001")
    let organizationId = Guid.Parse("12600000-0000-4000-8000-000000000002")
    let repositoryId = Guid.Parse("12600000-0000-4000-8000-000000000003")
    let branchA = Guid.Parse("12600000-0000-4000-8000-00000000000a")

    let repositoryScope = Scope.Repository(ownerId, organizationId, repositoryId)
    let branchScope = Scope.Branch(ownerId, organizationId, repositoryId, branchA)

    let assignment scope roleId =
        { Principal = principal; Scope = scope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = getCurrentInstant () }

    let roleParameters () =
        let parameters = AccessParameters()
        parameters.OwnerId <- string ownerId
        parameters.OrganizationId <- string organizationId
        parameters.RepositoryId <- string repositoryId
        parameters.BranchId <- string branchA
        parameters

    let findRole roleId =
        match RoleCatalog.tryGet roleId with
        | Some role -> role
        | None -> failwith $"Role '{roleId}' is not in the catalog."

    /// The new role resolves by its RoleId, applies only to Repository scope, and carries exactly DirectoryVersionWrite.
    [<Test>]
    member _.DirectoryVersionWriterResolvesAsARepositoryRoleCarryingOnlyDirectoryVersionWrite() =
        let role = findRole "DirectoryVersionWriter"

        Assert.That(role.RoleId, Is.EqualTo("DirectoryVersionWriter"))
        Assert.That(role.AppliesTo, Is.EquivalentTo([ "repository" ]))
        Assert.That(RoleCatalog.tryGetSingleScopeKind "DirectoryVersionWriter", Is.EqualTo(Some "repository"))
        Assert.That((role.AllowedOperations = set [ DirectoryVersionWrite ]), Is.True, $"Expected only DirectoryVersionWrite, got {role.AllowedOperations}.")

        for broaderOperation in
            [
                RepositoryWrite
                BranchWrite
                PathWrite
            ] do
            Assert.That(role.AllowedOperations.Contains broaderOperation, Is.False, $"DirectoryVersionWriter must not carry {broaderOperation}.")

    /// A Repository-scoped DirectoryVersionWriter assignment yields exactly DirectoryVersionWrite on the Repository.
    [<Test>]
    member _.RepositoryScopedAssignmentYieldsExactlyDirectoryVersionWrite() =
        let operations =
            effectiveOperations
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                ]
                [ principal ]
                (Resource.Repository(ownerId, organizationId, repositoryId))

        Assert.That((operations = set [ DirectoryVersionWrite ]), Is.True, $"Expected only DirectoryVersionWrite, got {operations}.")

        match
            checkPermission
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                ]
                []
                [ principal ]
                Set.empty
                DirectoryVersionWrite
                (Resource.Repository(ownerId, organizationId, repositoryId))
            with
        | Allowed _ -> ()
        | Denied reason -> Assert.Fail($"Expected DirectoryVersionWrite on the Repository to be allowed, got Denied: {reason}")

    /// The Repository-scoped grant covers a Branch in the same Repository through the existing scope rule.
    [<Test>]
    member _.RepositoryScopedAssignmentCoversABranchInThatRepository() =
        let branchResource = Resource.Branch(ownerId, organizationId, repositoryId, branchA)

        let operations =
            effectiveOperations
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                ]
                [ principal ]
                branchResource

        Assert.That((operations = set [ DirectoryVersionWrite ]), Is.True, $"Expected only DirectoryVersionWrite on Branch A, got {operations}.")

        match
            checkPermission
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                ]
                []
                [ principal ]
                Set.empty
                DirectoryVersionWrite
                branchResource
            with
        | Allowed _ -> ()
        | Denied reason -> Assert.Fail($"Expected DirectoryVersionWrite on Branch A to be allowed, got Denied: {reason}")

    /// BranchWriter on the assigned Branch stays a separate assignment that adds only its own operations.
    [<Test>]
    member _.BranchWriterStaysASeparateGrantAlongsideDirectoryVersionWriter() =
        let branchResource = Resource.Branch(ownerId, organizationId, repositoryId, branchA)

        let directoryVersionWriterOnly =
            effectiveOperations
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                ]
                [ principal ]
                branchResource

        let branchWriterOnly =
            effectiveOperations
                roleCatalog
                [
                    assignment branchScope "BranchWriter"
                ]
                [ principal ]
                branchResource

        let both =
            effectiveOperations
                roleCatalog
                [
                    assignment repositoryScope "DirectoryVersionWriter"
                    assignment branchScope "BranchWriter"
                ]
                [ principal ]
                branchResource

        Assert.That((directoryVersionWriterOnly = set [ DirectoryVersionWrite ]), Is.True, $"Got {directoryVersionWriterOnly}.")
        Assert.That((branchWriterOnly = set [ BranchWrite; BranchRead ]), Is.True, $"Got {branchWriterOnly}.")

        Assert.That(
            (both = set [ DirectoryVersionWrite
                          BranchWrite
                          BranchRead ]),
            Is.True,
            $"Got {both}."
        )

        Assert.That(both.Contains RepositoryWrite, Is.False)

    /// Every existing role keeps exactly the operations and assignment scope it had before DirectoryVersionWriter was added.
    [<Test>]
    member _.ExistingRolesKeepTheirOperationSets() =
        let expected: (string * string * Set<Operation>) list =
            [
                "SystemAdmin",
                "system",
                set [ SystemAdmin
                      SystemOperate
                      SystemRead
                      OwnerAdmin
                      OwnerWrite
                      OwnerRead
                      OrganizationAdmin
                      OrganizationWrite
                      OrganizationRead
                      RepositoryAdmin
                      RepositoryWrite
                      RepositoryRead
                      LibraryRead
                      LibraryWrite
                      BranchAdmin
                      BranchWrite
                      BranchRead
                      PathRead
                      PathWrite
                      ApprovalPolicyManage
                      ApprovalRequestRead
                      ApprovalRequestRespond
                      WebhookManage
                      WebhookDeliveryRead ]
                "SystemOperator",
                "system",
                set [ SystemOperate
                      SystemRead
                      OwnerAdmin
                      OwnerWrite
                      OwnerRead
                      OrganizationAdmin
                      OrganizationWrite
                      OrganizationRead
                      RepositoryAdmin
                      RepositoryWrite
                      RepositoryRead
                      LibraryRead
                      LibraryWrite
                      BranchAdmin
                      BranchWrite
                      BranchRead
                      PathRead
                      PathWrite
                      ApprovalPolicyManage
                      ApprovalRequestRead
                      ApprovalRequestRespond
                      WebhookManage
                      WebhookDeliveryRead ]
                "SystemReader",
                "system",
                set [ SystemRead
                      OwnerRead
                      OrganizationRead
                      RepositoryRead
                      BranchRead
                      PathRead
                      ApprovalRequestRead
                      WebhookDeliveryRead ]
                "OwnerAdmin",
                "owner",
                set [ OwnerAdmin
                      OwnerWrite
                      OwnerRead
                      OrganizationAdmin
                      OrganizationWrite
                      OrganizationRead
                      RepositoryAdmin
                      RepositoryWrite
                      RepositoryRead
                      LibraryRead
                      LibraryWrite
                      BranchAdmin
                      BranchWrite
                      BranchRead
                      PathRead
                      PathWrite
                      ApprovalPolicyManage
                      ApprovalRequestRead
                      ApprovalRequestRespond
                      WebhookManage
                      WebhookDeliveryRead ]
                "OwnerContributor",
                "owner",
                set [ OwnerWrite
                      OwnerRead
                      OrganizationWrite
                      OrganizationRead
                      RepositoryWrite
                      RepositoryRead
                      BranchWrite
                      BranchRead
                      PathWrite
                      PathRead ]
                "OwnerReader",
                "owner",
                set [ OwnerRead
                      OrganizationRead
                      RepositoryRead
                      BranchRead
                      PathRead ]
                "OrganizationAdmin",
                "organization",
                set [ OrganizationAdmin
                      OrganizationWrite
                      OrganizationRead
                      RepositoryAdmin
                      RepositoryWrite
                      RepositoryRead
                      LibraryRead
                      LibraryWrite
                      PathWrite
                      PathRead
                      BranchAdmin
                      BranchWrite
                      BranchRead
                      ApprovalPolicyManage
                      ApprovalRequestRead
                      ApprovalRequestRespond
                      WebhookManage
                      WebhookDeliveryRead ]
                "OrganizationContributor",
                "organization",
                set [ OrganizationWrite
                      OrganizationRead
                      RepositoryWrite
                      RepositoryRead
                      PathWrite
                      PathRead
                      BranchWrite
                      BranchRead ]
                "OrganizationReader",
                "organization",
                set [ OrganizationRead
                      RepositoryRead
                      PathRead
                      BranchRead ]
                "RepositoryAdmin",
                "repository",
                set [ RepositoryAdmin
                      RepositoryWrite
                      RepositoryRead
                      LibraryRead
                      LibraryWrite
                      PathWrite
                      PathRead
                      BranchAdmin
                      BranchWrite
                      BranchRead
                      ApprovalPolicyManage
                      ApprovalRequestRead
                      ApprovalRequestRespond
                      WebhookManage
                      WebhookDeliveryRead ]
                "RepositoryContributor",
                "repository",
                set [ RepositoryWrite
                      RepositoryRead
                      PathWrite
                      PathRead
                      BranchWrite
                      BranchRead ]
                "RepositoryReader",
                "repository",
                set [ RepositoryRead
                      PathRead
                      BranchRead
                      ApprovalRequestRead ]
                "LibraryReader", "repository", set [ RepositoryRead; LibraryRead ]
                "LibraryWriter",
                "repository",
                set [ RepositoryRead
                      LibraryRead
                      LibraryWrite ]
                "BranchAdmin",
                "branch",
                set [ BranchAdmin
                      BranchWrite
                      BranchRead ]
                "BranchWriter", "branch", set [ BranchWrite; BranchRead ]
                "BranchReader", "branch", set [ BranchRead ]
                "RepositoryApprovalResponder",
                "repository",
                set [ ApprovalRequestRead
                      ApprovalRequestRespond ]
                "BranchApprovalResponder",
                "branch",
                set [ ApprovalRequestRead
                      ApprovalRequestRespond ]
            ]

        for roleId, scopeKind, operations in expected do
            let role = findRole roleId
            Assert.That(role.AppliesTo, Is.EquivalentTo([ scopeKind ]), $"Role '{roleId}' assignment scope changed.")
            Assert.That((role.AllowedOperations = operations), Is.True, $"Role '{roleId}' operations changed: {role.AllowedOperations}.")

        let directoryVersionWriteHolders =
            roleCatalog
            |> List.filter (fun role -> role.AllowedOperations.Contains DirectoryVersionWrite)
            |> List.map (fun role -> role.RoleId)

        Assert.That(directoryVersionWriteHolders, Is.EquivalentTo([ "DirectoryVersionWriter" ]))

    /// The existing role-scope validation accepts DirectoryVersionWriter at Repository scope, whether inferred or named.
    [<Test>]
    member _.RoleScopeValidationAcceptsDirectoryVersionWriterAtRepositoryScope() =
        for requestedScopeKind in [ String.Empty; "repository"; "repo" ] do
            match Grace.Server.Access.parseRevokeRoleScope "DirectoryVersionWriter" requestedScopeKind (roleParameters ()) (string (Guid.NewGuid())) with
            | Ok scope -> Assert.That(scope, Is.EqualTo(repositoryScope), $"ScopeKind '{requestedScopeKind}'.")
            | Error error -> Assert.Fail($"Expected ScopeKind '{requestedScopeKind}' to resolve to Repository scope, got {error.Error}.")

    /// The existing role-scope validation keeps DirectoryVersionWriter off every non-Repository scope.
    [<Test>]
    member _.RoleScopeValidationKeepsDirectoryVersionWriterAtRepositoryScopeOnly() =
        for requestedScopeKind in
            [
                "system"
                "owner"
                "organization"
                "branch"
            ] do
            match Grace.Server.Access.parseRevokeRoleScope "DirectoryVersionWriter" requestedScopeKind (roleParameters ()) (string (Guid.NewGuid())) with
            | Error error ->
                Assert.That(
                    error.Error,
                    Is.EqualTo($"ScopeKind '{requestedScopeKind}' conflicts with role 'DirectoryVersionWriter' assignment scope 'repository'.")
                )
            | Ok scope -> Assert.Fail($"Expected ScopeKind '{requestedScopeKind}' to be refused for DirectoryVersionWriter, got {scope}.")
