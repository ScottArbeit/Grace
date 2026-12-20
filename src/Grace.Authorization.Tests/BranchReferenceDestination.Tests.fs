namespace Grace.Authorization.Tests

open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open NUnit.Framework
open System

/// Pins that a Branch-scoped write grant authorizes only the Branch it names.
[<Parallelizable(ParallelScope.All)>]
type BranchReferenceDestinationTests() =

    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let branchA = Guid.Parse("44444444-4444-4444-4444-444444444444")
    let branchB = Guid.Parse("55555555-5555-5555-5555-555555555555")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "user-1" }

    /// Verifies a Branch write grant on one Branch does not authorize Reference creation on a sibling Branch.
    [<Test>]
    member _.BranchWriteGrantOnOneBranchDoesNotAuthorizeASiblingBranch() =
        let roleCatalog = RoleCatalog.getAll ()

        let assignment =
            {
                Principal = principal
                Scope = Scope.Branch(ownerId, organizationId, repositoryId, branchA)
                RoleId = "BranchWriter"
                Source = "test"
                SourceDetail = None
                CreatedAt = getCurrentInstant ()
            }

        let decide operation branchId =
            checkPermission roleCatalog [ assignment ] [] [ principal ] Set.empty operation (Resource.Branch(ownerId, organizationId, repositoryId, branchId))

        match decide Operation.BranchWrite branchA with
        | Allowed _ -> ()
        | Denied reason -> Assert.Fail($"Expected BranchWriter on Branch A to allow BranchWrite on Branch A, but got Denied: {reason}")

        for operation in
            [
                Operation.BranchWrite
                Operation.BranchAdmin
            ] do
            match decide operation branchB with
            | Denied _ -> ()
            | Allowed reason -> Assert.Fail($"Expected BranchWriter on Branch A not to allow {operation} on Branch B, but got Allowed: {reason}")
