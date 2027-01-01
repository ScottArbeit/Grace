namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.PromotionSet
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Prepare the receiving Branch independently of the identity used for each command.
module private GroupOnlySetup =
    /// Change the receiving Branch through the public route.
    let mode repositoryId branchId value =
        task {
            let parameters =
                Parameters.Branch.SetPromotionModeParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = branchId,
                    PromotionMode = value,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/branch/setPromotionMode", createJsonContent parameters)
            do! BranchServerTestHelpers.assertOk response
        }

    /// Give the receiving Branch its own initial Promotion before changing its mode.
    let receiving repositoryId =
        task {
            let! mainId = BranchServerTestHelpers.stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId

            let! branchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync Client repositoryId main $"Receiving{Guid.NewGuid():N}" "Public" "RepositoryOwned"

            let! branch = BranchServerTestHelpers.waitForBranchAsync repositoryId branchId
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId branch
            do! BranchServerTestHelpers.enableAssignAsync repositoryId branch
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId []
            let! initial = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" branch root
            let! seeded = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            Assert.That(seeded.LatestPromotion.ReferenceId, Is.EqualTo(initial))
            return seeded
        }

    /// Connect reads the Owner and Organization. Revoke the setup PAT before using the Repository role.
    let connectAsSetupUser copy repositoryId source commit =
        task {
            let! setup = ReferenceCliTestHelpers.createTokenRecordAsync ()
            use _cleanup = ReferenceCliTestHelpers.revokeOnDispose setup
            do! ReferenceCliTestHelpers.connectAsync setup.Token copy repositoryId source commit
        }

open GroupOnlySetup

/// Direct commands run as a fresh Repository principal on a new disposable Repository per case.
[<NonParallelizable>]
type GroupOnlyDirectTests() =
    let message = "This Branch accepts Promotions only through a PromotionSet."

    /// Remove the test principal's only grant, including when an assertion fails.
    let revokeRole repositoryId user role =
        { new IAsyncDisposable with
            member _.DisposeAsync() =
                ValueTask(
                    task {
                        let request =
                            Parameters.Access.RevokeRoleParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repositoryId,
                                PrincipalType = "User",
                                PrincipalId = user,
                                ScopeKind = "repo",
                                RoleId = role,
                                CorrelationId = generateCorrelationId ()
                            )

                        use! response = Client.PostAsync("/authorize/revoke-role", createJsonContent request)
                        do! BranchServerTestHelpers.assertOk response
                    }
                )
        }

    /// Revoke the PAT as its owner before removing the grant.
    let revokeToken (caller: HttpClient) tokenId =
        { new IAsyncDisposable with
            member _.DisposeAsync() =
                ValueTask(
                    task {
                        let request = Parameters.Auth.RevokePersonalAccessTokenParameters(TokenId = tokenId, CorrelationId = generateCorrelationId ())
                        use! response = caller.PostAsync("/authenticate/token/revoke", createJsonContent request)
                        response.EnsureSuccessStatusCode() |> ignore
                    }
                )
        }

    /// Exercise the same receiving Branch through HTTP and the CLI, then allow the same HTTP request after a mode change.
    [<TestCase("RepositoryContributor", "assign");
      TestCase("RepositoryContributor", "promote");
      TestCase("RepositoryAdmin", "assign");
      TestCase("RepositoryAdmin", "promote");
      Explicit("Requires disposable test roles, PAT and direct Branch commands")>]
    member _.DirectCommandsFollowGroupOnly(role: string, command: string) =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "GroupOnly"
            let! parent = receiving repositoryId
            let branchId = string parent.BranchId

            let! sourceId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync Client repositoryId parent $"Source{Guid.NewGuid():N}" "Public" "RepositoryOwned"

            let! source = BranchServerTestHelpers.waitForBranchAsync repositoryId sourceId
            Assert.That(source.BasedOn.ReferenceId, Is.EqualTo(parent.LatestPromotion.ReferenceId))
            do! BranchServerTestHelpers.enableCommitAsync repositoryId source
            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "change.txt" (string (Guid.NewGuid()))
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ file ]
            let! commit = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" source root
            let copy = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                do! connectAsSetupUser copy repositoryId source commit
                let user = string (Guid.NewGuid())
                use issuer = BranchServerTestHelpers.createClientWithUserId user
                do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId user role
                use _grant = revokeRole repositoryId user role
                let request = Parameters.Auth.CreatePersonalAccessTokenParameters(TokenName = $"mode-{user}", CorrelationId = generateCorrelationId ())
                use! issued = issuer.PostAsync("/authenticate/token/create", createJsonContent request)
                issued.EnsureSuccessStatusCode() |> ignore
                let! credentials = deserializeContent<GraceReturnValue<PersonalAccessToken.PersonalAccessTokenCreated>> issued
                use _token = revokeToken issuer credentials.ReturnValue.Summary.TokenId
                let token = credentials.ReturnValue.Token
                // Use the same PAT as the CLI, without the test identity header.
                use caller = new HttpClient(BaseAddress = Client.BaseAddress, Timeout = Client.Timeout)
                caller.DefaultRequestHeaders.Authorization <- Headers.AuthenticationHeaderValue("Bearer", token)
                let id = Guid.NewGuid()
                let cliId = Guid.NewGuid()

                /// Keep the ReferenceId and content identical for the positive control.
                let post () =
                    if command = "assign" then
                        let parameters =
                            Parameters.Branch.AssignParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repositoryId,
                                BranchId = branchId,
                                ReferenceId = id,
                                DirectoryVersionId = root.DirectoryVersionId,
                                Message = "candidate",
                                CorrelationId = generateCorrelationId ()
                            )

                        caller.PostAsync("/branch/assign", createJsonContent parameters)
                    else
                        let parameters = BranchServerTestHelpers.promoteParameters repositoryId parent source parent.LatestPromotion.ReferenceId id root
                        caller.PostAsync("/branch/promote", createJsonContent parameters)

                do! mode repositoryId branchId "GroupOnly"
                let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(before.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly))
                use! refused = post ()
                do! BranchServerTestHelpers.assertBadRequestGraceError message refused
                let! afterHttp = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(afterHttp, Is.EqualTo(before))

                let args =
                    [|
                        "branch"
                        command
                        "--reference-id"
                        string cliId
                        "--output"
                        "Normal"
                        if command = "assign" then
                            "--branch-id"
                            branchId
                            "--directory-version-id"
                            string root.DirectoryVersionId
                        else
                            "-m"
                            "candidate"
                    |]

                let! result = ReferenceCliTestHelpers.runGraceAsync token copy args

                if
                    result.ExitCode = 0
                    || not ((result.StandardOutput + result.StandardError).Contains(message))
                then
                    ReferenceCliTestHelpers.report token $"{role} {command}" result

                Assert.That(result.ExitCode, Is.Not.Zero)
                Assert.That((result.StandardOutput + result.StandardError).Contains(message), Is.True)
                let! afterCli = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(afterCli, Is.EqualTo(afterHttp))

                for key in [ id; cliId ] do
                    let! missing = BranchServerTestHelpers.getReferenceAsync repositoryId parent.BranchId key
                    Assert.That(missing.ReferenceId, Is.EqualTo(ReferenceId.Empty))

                let allowed = if role = "RepositoryAdmin" then "Hybrid" else "IndividualOnly"
                do! mode repositoryId branchId allowed
                use! accepted = post ()
                do! BranchServerTestHelpers.assertOk accepted
                let! advanced = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(advanced.LatestPromotion.ReferenceId, Is.EqualTo(id))
                Assert.That(advanced.LatestPromotion.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy copy
        }

/// Keep CLI Apply outside the direct-command selector while Issue #1350 is held.
[<NonParallelizable>]
type GroupOnlyApplyTests() =
    /// Only an explicitly invoked CLI Apply may publish this computed set.
    [<Test; Explicit("Requires separate explicit Apply authorization under Issue #1350")>]
    member _.ExplicitCliApplyPublishesToGroupOnly() =
        task {
            let repositoryId = repositoryIds[0]
            let! parent = receiving repositoryId
            let branchId = string parent.BranchId
            do! mode repositoryId branchId "GroupOnly"
            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "addition.txt" (string (Guid.NewGuid()))
            let! input = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "Mode" [] [ file ]

            let pointer =
                { BranchId = input.Receiving.BranchId; ReferenceId = input.PromotionReferenceId; DirectoryVersionId = input.PromotedRoot.DirectoryVersionId }

            let! setId, status, body = PromotionBaseHelpers.submitInputsAsync repositoryId parent [ pointer ]
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let! ready = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            Assert.That(ready.Status, Is.EqualTo(PromotionSetStatus.Ready))
            let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
            Assert.That(before.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly))
            Assert.That(before.LatestPromotion.ReferenceId, Is.EqualTo(parent.LatestPromotion.ReferenceId))
            let! created = ReferenceCliTestHelpers.createTokenRecordAsync ()
            use _cleanup = ReferenceCliTestHelpers.revokeOnDispose created
            let copy = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                do! ReferenceCliTestHelpers.connectAsync created.Token copy repositoryId before before.LatestPromotion.ReferenceId

                let! result =
                    ReferenceCliTestHelpers.runGraceAsync created.Token copy [| "promotion-set"; "apply"; "--promotion-set-id"; setId; "--output"; "Json" |]

                if result.ExitCode <> 0 then
                    ReferenceCliTestHelpers.report created.Token "explicit Apply" result

                Assert.That(result.ExitCode, Is.Zero)
                let! applied = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
                Assert.That(applied.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                let! after = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(after.PromotionMode, Is.EqualTo(BranchPromotionMode.GroupOnly))
                Assert.That(after.LatestPromotion.ReferenceId, Is.Not.EqualTo(before.LatestPromotion.ReferenceId))

                Assert.That(
                    after.LatestPromotion.Links
                    |> Seq.contains (ReferenceLinkType.PromotionSetTerminal applied.PromotionSetId),
                    Is.True
                )

                Assert.That(after.LatestPromotion.DirectoryId, Is.EqualTo((List.exactlyOne ready.Steps).AppliedDirectoryVersionId))
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy copy
        }
