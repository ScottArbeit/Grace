namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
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

    /// Verifies bounded lists pick the newest References within one second, where stored timestamp text is out of order.
    ///
    /// Real-clock creation rarely lands on these values, so this test seeds Reference grain documents with controlled
    /// Metadata.Timestamp values straight into the hosted Cosmos container, serialized with Grace's JsonSerializerOptions
    /// (the same seam the size-diagnosis tests use). It checks Cosmos's ordinal string ordering and STARTSWITH(…, false)
    /// through the real /branch/getReferences and /branch/getSaves routes. It does not measure request units or latency.
    [<Test>]
    member _.BoundedReferenceListsPickTheNewestReferencesWithinOneSecond() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch

            // The branch's first Get (inside createBranchAsync) has already rebuilt its latest-Reference projection, and
            // nothing below changes the branch, so the routes under test read only the seeded documents' query results.
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)

            // Seeded seconds are an hour ahead, so they are newer than any Reference the branch already has.
            let now = SystemClock.Instance.GetCurrentInstant()
            let boundarySecond = Instant.FromUnixTimeSeconds(now.ToUnixTimeSeconds() + 3600L)
            let at (nanoseconds: int64) = boundarySecond.PlusNanoseconds(nanoseconds)
            let partitionKey = $"{Guid.Parse repositoryId}"

            /// Writes one Reference grain document holding a Created event recorded at the given time.
            let seed (referenceType: ReferenceType) (timestamp: Instant) =
                task {
                    let referenceId = Guid.NewGuid()

                    let created: Reference.ReferenceEvent =
                        {
                            Event =
                                Reference.ReferenceEventType.Created(
                                    referenceId,
                                    Guid.Parse ownerId,
                                    Guid.Parse organizationId,
                                    Guid.Parse repositoryId,
                                    branch.BranchId,
                                    branch.BasedOn.DirectoryId,
                                    branch.BasedOn.Sha256Hash,
                                    branch.BasedOn.Blake3Hash,
                                    referenceType,
                                    "Issue 1237 seeded boundary Reference",
                                    Seq.empty
                                )
                            Metadata =
                                {
                                    Timestamp = timestamp
                                    CorrelationId = generateCorrelationId ()
                                    Principal = "reference-ordering-seed"
                                    ClientType = None
                                    Properties = Dictionary<string, string>()
                                }
                        }

                    let document =
                        {| id = $"{referenceId}"; PartitionKey = partitionKey; GrainType = Grace.Actors.Constants.StateName.Reference; State = [| created |] |}

                    let! _ = container.CreateItemAsync(document, PartitionKey(partitionKey))
                    return referenceId
                }

            // Stored text, newest first by time: 06.3Z, 05.9Z, 05.1234561Z, 05.123456Z, 05.12Z, 05.1Z, 05Z, 04.5Z.
            // Ordinal text order instead puts the whole second and the shorter fractions first: 06.3Z, 05Z, 05.9Z,
            // 05.1Z, 05.12Z, 05.123456Z, 05.1234561Z, 04.5Z.
            let! newerSecond = seed ReferenceType.Save (boundarySecond.Plus(Duration.FromMilliseconds(1300L)))
            let! wholeSecond = seed ReferenceType.Save boundarySecond
            let! oneDigit = seed ReferenceType.Save (at 100_000_000L)
            let! twoDigits = seed ReferenceType.Save (at 120_000_000L)
            let! sixDigits = seed ReferenceType.Save (at 123_456_000L)
            let! sevenDigits = seed ReferenceType.Save (at 123_456_100L)
            let! checkpoint = seed ReferenceType.Checkpoint (at 900_000_000L)
            let! olderSecond = seed ReferenceType.Save (boundarySecond.Minus(Duration.FromMilliseconds(500L)))

            let seeded =
                [|
                    newerSecond
                    wholeSecond
                    oneDigit
                    twoDigits
                    sixDigits
                    sevenDigits
                    checkpoint
                    olderSecond
                |]

            let! visible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId branch.BranchId seeded

            // The bounded reads below prove ordering only if every seeded Reference is visible to the routes.
            let missing =
                seeded
                |> Array.filter (fun referenceId -> not (Array.contains referenceId visible))

            if missing.Length > 0 then
                Assert.Fail($"""Seeded References not visible before the bounded reads: {String.Join(", ", missing)}""")

            let list route maxCount = ReferenceServerTestHelpers.listReferenceIdsAsync route repositoryId branch.BranchId maxCount

            let! references1 = list "/branch/getReferences" 1
            let! references2 = list "/branch/getReferences" 2
            let! references3 = list "/branch/getReferences" 3
            let! saves1 = list "/branch/getSaves" 1
            let! saves2 = list "/branch/getSaves" 2
            let! saves3 = list "/branch/getSaves" 3

            Assert.Multiple(
                Action (fun () ->
                    // Each route returns the newest References by recorded time, oldest first.
                    Assert.That(references1, Is.EqualTo([| newerSecond |]), "getReferences MaxCount 1")
                    Assert.That(references2, Is.EqualTo([| checkpoint; newerSecond |]), "getReferences MaxCount 2")

                    Assert.That(
                        references3,
                        Is.EqualTo(
                            [|
                                sevenDigits
                                checkpoint
                                newerSecond
                            |]
                        ),
                        "getReferences MaxCount 3"
                    )

                    Assert.That(saves1, Is.EqualTo([| newerSecond |]), "getSaves MaxCount 1")
                    Assert.That(saves2, Is.EqualTo([| sevenDigits; newerSecond |]), "getSaves MaxCount 2")

                    Assert.That(
                        saves3,
                        Is.EqualTo(
                            [|
                                sixDigits
                                sevenDigits
                                newerSecond
                            |]
                        ),
                        "getSaves MaxCount 3"
                    ))
            )
        }
