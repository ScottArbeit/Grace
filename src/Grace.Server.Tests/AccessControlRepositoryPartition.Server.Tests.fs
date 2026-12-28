namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open System
open System.Net
open System.Threading

/// Prepares and verifies AccessControl grants around the shared server restart.
module AccessControlRepositoryPartitionScenario =
    /// Defers a setup failure to this scenario without recording an assertion in the shared NUnit setup context.
    let private requirePreparation condition message = if not condition then invalidOp message

    /// Posts a request through the hosted server and returns its success envelope.
    let postAsync (path: string) parameters =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            requirePreparation (response.StatusCode = HttpStatusCode.OK) $"{path}: {response.StatusCode}: {body}"
            return body
        }

    /// Reads all AccessControl scope keys under a first-level partition key.
    let readScopeKeysAsync (container: Container) firstKey =
        task {
            let query =
                QueryDefinition("SELECT VALUE c.PartitionKey3 FROM c WHERE c.PartitionKey = @key AND c.PartitionKey2 = 'AccessControl'")
                    .WithParameter("@key", string firstKey)

            use pages = container.GetItemQueryIterator<string>(query)
            let keys = ResizeArray<string>()

            while pages.HasMoreResults do
                let! page = pages.ReadNextAsync()
                keys.AddRange(page.Resource)

            return Set.ofSeq keys
        }

    /// Verifies key placement and query results, then returns the checks that require a server restart.
    let prepareAsync () =
        task {
            let owner, organization, repository, otherRepository = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let user, group, unrelated = string (Guid.NewGuid()), string (Guid.NewGuid()), string (Guid.NewGuid())

            let userBranch, groupBranch, collisionBranch, unrelatedBranch, otherBranch =
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

            let branch repo id = Scope.Branch(owner, organization, repo, id)

            let grantCases =
                [
                    Scope.System, "system", Guid.Empty, Guid.Empty, "User", unrelated, "SystemAdmin"
                    Scope.Owner owner, "owner", Guid.Empty, Guid.Empty, "User", user, "OwnerReader"
                    Scope.Organization(owner, organization), "org", Guid.Empty, Guid.Empty, "User", user, "OrganizationReader"
                    Scope.Repository(owner, organization, repository), "repo", repository, Guid.Empty, "User", user, "RepositoryReader"
                    branch repository userBranch, "branch", repository, userBranch, "User", user, "BranchReader"
                    branch repository groupBranch, "branch", repository, groupBranch, "Group", group, "BranchReader"
                    branch repository collisionBranch, "branch", repository, collisionBranch, "Group", user, "BranchReader"
                    branch repository unrelatedBranch, "branch", repository, unrelatedBranch, "User", unrelated, "BranchReader"
                    branch otherRepository otherBranch, "branch", otherRepository, otherBranch, "User", user, "BranchReader"
                ]

            for _, scopeKind, repoId, branchId, principalType, principalId, role in grantCases do
                let parameters =
                    Parameters.Access.GrantRoleParameters(
                        OwnerId = string owner,
                        OrganizationId = string organization,
                        RepositoryId = (if repoId = Guid.Empty then "" else string repoId),
                        BranchId = (if branchId = Guid.Empty then "" else string branchId),
                        ScopeKind = scopeKind,
                        PrincipalType = principalType,
                        PrincipalId = principalId,
                        RoleId = role,
                        Source = "test",
                        CorrelationId = generateCorrelationId ()
                    )

                let! _ = postAsync "/authorize/grant-role" parameters
                ()

            let host = HostState.Value
            use cosmos = AspireTestHost.createCosmosClient host
            let container = cosmos.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)

            let verifyStorageAsync () =
                task {
                    for scope, scopeKind, repoId, _, _, _, _ in grantCases do
                        let scopeKey = AccessControl.getScopeKey scope
                        let firstKey = if repoId = Guid.Empty then scopeKey else string repoId
                        let! keys = readScopeKeysAsync container firstKey
                        requirePreparation (keys.Contains scopeKey) $"Missing {scopeKind} scope {scopeKey} at {firstKey}."

                        if repoId <> Guid.Empty then
                            let! oldKeys = readScopeKeysAsync container scopeKey
                            requirePreparation oldKeys.IsEmpty $"Old key for {scopeKey} still holds assignments."
                }

            do! verifyStorageAsync ()

            let principals =
                [
                    { PrincipalType = PrincipalType.User; PrincipalId = user }
                    { PrincipalType = PrincipalType.Group; PrincipalId = group }
                ]

            let readAsync cancellationToken =
                Grace.Actors.Services.readBranchIdsForPrincipalsWith container (QueryRequestOptions(MaxItemCount = 1)) repository principals cancellationToken

            let! beforeRestart = readAsync CancellationToken.None
            requirePreparation (beforeRestart = Set.ofList [ userBranch; groupBranch ]) $"Unexpected Branch grants before restart: {beforeRestart}."

            let listParameters =
                Parameters.Access.ListRoleAssignmentsParameters(
                    OwnerId = string owner,
                    OrganizationId = string organization,
                    RepositoryId = string repository,
                    BranchId = string userBranch,
                    ScopeKind = "branch",
                    CorrelationId = generateCorrelationId ()
                )

            let listAssignmentsAsync () =
                task {
                    let! body = postAsync "/authorize/list-role-assignments" listParameters

                    return
                        (deserialize<GraceReturnValue<RoleAssignment list>> body)
                            .ReturnValue
                }

            let! assignments = listAssignmentsAsync ()

            let assignedPrincipals =
                assignments
                |> List.map (fun assignment -> assignment.Principal.PrincipalId)

            requirePreparation (assignedPrincipals = [ user ]) $"Unexpected principals before deactivation: {assignedPrincipals}."

            do!
                AspireTestHost.OrleansClient.withClientAsync host (fun client ->
                    client
                        .GetGrain<IAccessControlActor>(AccessControl.getScopeKey (branch repository userBranch))
                        .AsReference<IGrainManagementExtension>()
                        .DeactivateOnIdle()
                        .AsTask())

            let! reactivated = listAssignmentsAsync ()
            requirePreparation (reactivated = assignments) "Role assignments changed after actor reactivation."

            return
                fun () ->
                    task {
                        use cosmos = AspireTestHost.createCosmosClient host
                        let container = cosmos.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)

                        let readAsync cancellationToken =
                            Grace.Actors.Services.readBranchIdsForPrincipalsWith
                                container
                                (QueryRequestOptions(MaxItemCount = 1))
                                repository
                                principals
                                cancellationToken

                        let! restarted = listAssignmentsAsync ()
                        Assert.That(restarted, Is.EqualTo(assignments))

                        let revoke =
                            Parameters.Access.RevokeRoleParameters(
                                OwnerId = string owner,
                                OrganizationId = string organization,
                                RepositoryId = string repository,
                                BranchId = string userBranch,
                                ScopeKind = "branch",
                                PrincipalType = "User",
                                PrincipalId = user,
                                RoleId = "BranchReader",
                                CorrelationId = generateCorrelationId ()
                            )

                        let! _ = postAsync "/authorize/revoke-role" revoke
                        let! afterRevoke = readAsync CancellationToken.None
                        Assert.That(afterRevoke, Is.EqualTo(Set.singleton groupBranch))

                        use cancelled = new CancellationTokenSource()
                        cancelled.Cancel()

                        try
                            let! _ = readAsync cancelled.Token
                            Assert.Fail("A cancelled query returned a BranchId set.")
                        with
                        | :? OperationCanceledException -> ()
                    }
        }
