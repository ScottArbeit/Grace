namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Groups route helpers for the hosted Reference ordering scenarios.
module ReferenceServerTestHelpers =

    /// Reads a response body and fails the test with it when the route did not return 200 OK.
    let private requireOkAsync (route: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"POST {route}: {body}")
            return body
        }

    /// Gets one branch through the public branch route.
    let getBranchAsync (repositoryId: string) (branchId: string) =
        task {
            let parameters = Parameters.Branch.GetBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync("/branch/get", createJsonContent parameters)
            let! body = requireOkAsync "/branch/get" response

            return
                (deserialize<GraceReturnValue<Branch.BranchDto>> body)
                    .ReturnValue
        }

    /// Creates a child branch and waits until the branch route can read it.
    let createBranchAsync (repositoryId: string) (parentBranch: Branch.BranchDto) =
        task {
            let branchId = Guid.NewGuid()
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.BranchName <- $"ReferenceOrder{branchId:N}"
            parameters.ParentBranchId <- $"{parentBranch.BranchId}"
            parameters.ParentBranchName <- $"{parentBranch.BranchName}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync("/branch/create", createJsonContent parameters)
            let! _ = requireOkAsync "/branch/create" response

            let timeoutAt = DateTime.UtcNow.AddSeconds(15.0)
            let mutable branch = None

            while branch.IsNone && DateTime.UtcNow < timeoutAt do
                let getParameters = Parameters.Branch.GetBranchParameters()
                getParameters.OwnerId <- ownerId
                getParameters.OrganizationId <- organizationId
                getParameters.RepositoryId <- repositoryId
                getParameters.BranchId <- $"{branchId}"
                getParameters.CorrelationId <- generateCorrelationId ()

                use! getResponse = Client.PostAsync("/branch/get", createJsonContent getParameters)

                if getResponse.StatusCode = HttpStatusCode.OK then
                    let! body = getResponse.Content.ReadAsStringAsync()

                    branch <-
                        Some(
                            (deserialize<GraceReturnValue<Branch.BranchDto>> body)
                                .ReturnValue
                        )
                else
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            match branch with
            | Some branch -> return branch
            | None ->
                Assert.Fail($"Timed out waiting for branch {branchId} in repository {repositoryId}.")
                return Unchecked.defaultof<Branch.BranchDto>
        }

    /// Creates one Reference through a public reference route and returns the ReferenceId the client chose.
    let createReferenceAsync (route: string) (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let referenceId = Guid.NewGuid()
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- branch.BasedOn.Sha256Hash
            parameters.Blake3Hash <- branch.BasedOn.Blake3Hash
            parameters.Message <- $"Issue 1237 newest-first {route}"
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync(route, createJsonContent parameters)
            let! _ = requireOkAsync route response
            return referenceId
        }

    /// Lists References through a bounded public list route.
    let listReferencesAsync (route: string) (repositoryId: string) (branchId: BranchId) (maxCount: int) =
        task {
            let parameters = Parameters.Branch.GetReferencesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.MaxCount <- maxCount
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = requireOkAsync route response

            return
                (deserialize<GraceReturnValue<Reference.ReferenceDto array>> body)
                    .ReturnValue
        }

    /// Lists the ReferenceIds a bounded public list route returns, in the route's output order.
    let listReferenceIdsAsync route repositoryId branchId maxCount =
        task {
            let! references = listReferencesAsync route repositoryId branchId maxCount

            return
                references
                |> Array.map (fun reference -> reference.ReferenceId)
        }

    /// Waits until an unbounded branch listing can see every expected Reference, so bounded reads test ordering rather than visibility.
    let waitForReferencesAsync repositoryId branchId (expected: ReferenceId array) =
        task {
            let timeoutAt = DateTime.UtcNow.AddSeconds(15.0)
            let mutable visible = Array.empty<ReferenceId>

            while not (
                      expected
                      |> Array.forall (fun referenceId -> Array.contains referenceId visible)
                  )
                  && DateTime.UtcNow < timeoutAt do
                let! referenceIds = listReferenceIdsAsync "/branch/getReferences" repositoryId branchId 100
                visible <- referenceIds

                if
                    not
                        (
                            expected
                            |> Array.forall (fun referenceId -> Array.contains referenceId visible)
                        )
                then
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            return visible
        }

/// Covers how hosted Reference list routes choose the newest References before applying their limit.
[<Parallelizable(ParallelScope.All)>]
type ReferenceServer() =

    /// Verifies bounded Reference lists keep the newest matching References, with branch, type, and limit filters intact.
    [<Test>]
    member _.BoundedReferenceListsReturnTheNewestMatchingReferences() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch
            let! siblingBranch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch

            // Created strictly in sequence, so each Reference's recorded creation time is later than the one before it.
            let! save1 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save2 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save3 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save4 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! checkpoint = ReferenceServerTestHelpers.createReferenceAsync "/branch/checkpoint" repositoryId branch

            // Newest Reference in the same repository partition, on a different branch.
            let! siblingSave = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId siblingBranch

            let branchReferences =
                [|
                    save1
                    save2
                    save3
                    save4
                    checkpoint
                |]

            let! visible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId branch.BranchId branchReferences
            let! siblingVisible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId siblingBranch.BranchId [| siblingSave |]

            let! newestTwo = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getReferences" repositoryId branch.BranchId 2
            let! newestTwoSaves = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getSaves" repositoryId branch.BranchId 2
            let! newestThreeSaves = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getSaves" repositoryId branch.BranchId 3
            let! newestCheckpoint = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getCheckpoints" repositoryId branch.BranchId 1
            let! newestSiblingReference = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getReferences" repositoryId siblingBranch.BranchId 1

            Assert.Multiple(
                Action (fun () ->
                    // Every created Reference is visible, oldest first, and the sibling branch's Reference stays out.
                    Assert.That(
                        visible
                        |> Array.filter (fun referenceId -> Array.contains referenceId branchReferences),
                        Is.EqualTo(branchReferences)
                    )

                    Assert.That(visible, Does.Not.Contain(siblingSave))
                    Assert.That(siblingVisible, Does.Not.Contain(save4))

                    // The limit applies after choosing the newest; the routes still return the selected References oldest first.
                    Assert.That(newestTwo, Is.EqualTo([| save4; checkpoint |]), "getReferences MaxCount 2")
                    Assert.That(newestTwoSaves, Is.EqualTo([| save3; save4 |]), "getSaves MaxCount 2")
                    Assert.That(newestThreeSaves, Is.EqualTo([| save2; save3; save4 |]), "getSaves MaxCount 3")
                    Assert.That(newestCheckpoint, Is.EqualTo([| checkpoint |]), "getCheckpoints MaxCount 1")
                    Assert.That(newestSiblingReference, Is.EqualTo([| siblingSave |]), "sibling getReferences MaxCount 1"))
            )
        }
