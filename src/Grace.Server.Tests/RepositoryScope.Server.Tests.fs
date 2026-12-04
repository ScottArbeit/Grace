namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Microsoft.Azure.Cosmos
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Proves that Grace answers a request naming a repository only for the owner and organization it recorded for that
/// repository. A request that sends another organization's ID gets the same answer as one naming a repository that
/// doesn't exist, whether the repository's grain is loaded and whether the server's repository-ID cache is warm.
[<NonParallelizable>]
type RepositoryScopeAspireTests() =

    /// A second organization under the shared test owner; the shared organization plays organization A.
    let mutable otherOrganizationId = String.Empty

    /// Sends a JSON POST with an explicit correlation ID, so two answers can be compared byte for byte.
    let postAsync (client: HttpClient) (path: string) (parameters: obj) (correlationId: string) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, path)
            request.Content <- createJsonContent parameters
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            use! response = client.SendAsync request
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Creates an organization under the shared test owner and returns its ID.
    let createOrganizationAsync () =
        task {
            let parameters = Parameters.Organization.CreateOrganizationParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- $"{Guid.NewGuid()}"
            parameters.OrganizationName <- $"ScopeOrganization{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            let! status, body = postAsync Client "/organization/create" parameters parameters.CorrelationId
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, body)
            return parameters.OrganizationId
        }

    /// Asks Grace to create a repository with the given ID in the given organization.
    let createRepositoryAsync (organization: string) (repositoryId: string) (repositoryName: string) =
        let parameters = Parameters.Repository.CreateRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organization
        parameters.RepositoryId <- repositoryId
        parameters.RepositoryName <- repositoryName
        parameters.CorrelationId <- generateCorrelationId ()
        postAsync Client "/repository/create" parameters parameters.CorrelationId

    /// Creates a repository in the given organization and returns its ID.
    let createRepositoryInAsync (organization: string) =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            let! status, body = createRepositoryAsync organization repositoryId $"scope-{Guid.NewGuid():N}"
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, body)
            return repositoryId
        }

    /// Calls `POST /repository/get` naming the organization and repository given.
    let getRepositoryAsync (client: HttpClient) (organization: string) (repositoryId: string) (correlationId: string) =
        let parameters = Parameters.Repository.GetRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organization
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- correlationId
        postAsync client "/repository/get" parameters correlationId

    /// Reads the repository with its recorded organization, and checks that Grace answers with that repository.
    let assertRepositoryReadsAsync (repositoryId: string) (expectedName: string option) =
        task {
            let! status, body = getRepositoryAsync Client organizationId repositoryId (generateCorrelationId ())
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"A right-organization read must succeed. Body: {body}")
            use document = JsonDocument.Parse body
            let repository = document.RootElement.GetProperty("ReturnValue")
            Assert.That(repository.GetProperty("RepositoryId").GetString(), Is.EqualTo repositoryId, body)

            Assert.That(
                repository
                    .GetProperty("OrganizationId")
                    .GetString(),
                Is.EqualTo organizationId,
                body
            )

            match expectedName with
            | Some name ->
                Assert.That(
                    repository
                        .GetProperty("RepositoryName")
                        .GetString(),
                    Is.EqualTo name,
                    body
                )
            | None -> ()
        }

    /// Removes the parts of an answer that differ between any two requests (the time it was written) and replaces the
    /// repository ID with a placeholder, so a wrong-organization answer can be compared with a missing-repository one.
    let normalize (repositoryId: string) (body: string) =
        let node = JsonNode.Parse body

        match node with
        | :? JsonObject as answer ->
            [ "EventTime"; "eventTime" ]
            |> List.iter (fun name -> answer.Remove name |> ignore)
        | _ -> ()

        node
            .ToJsonString()
            .Replace(repositoryId, "<repositoryId>", StringComparison.OrdinalIgnoreCase)

    /// Calls `POST /repository/get` naming the organization and the repository's name instead of its ID.
    let getRepositoryByNameAsync (client: HttpClient) (organization: string) (repositoryName: string) (correlationId: string) =
        let parameters = Parameters.Repository.GetRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organization
        parameters.RepositoryName <- repositoryName
        parameters.CorrelationId <- correlationId
        postAsync client "/repository/get" parameters correlationId

    /// Asks `get` for `present` (a repository recorded in organization A) under the other organization, then for
    /// `missing` (one no repository has) under the same organization. Both must get the missing-repository answer, the
    /// same status and body, which on a ValidateIds route is 400 (Decision 3 on #1137).
    let assertAnswersLikeMissingWithAsync
        (get: string -> string -> string -> Task<HttpStatusCode * string>)
        (present: string)
        (missing: string)
        (situation: string)
        =
        task {
            let correlationId = generateCorrelationId ()
            let! wrongStatus, wrongBody = get otherOrganizationId present correlationId
            let! missingStatus, missingBody = get otherOrganizationId missing correlationId

            TestContext.Progress.WriteLine($"{situation}: wrong organization -> {int wrongStatus} {wrongBody}")
            TestContext.Progress.WriteLine($"{situation}: missing repository -> {int missingStatus} {missingBody}")

            Assert.That(missingStatus, Is.EqualTo HttpStatusCode.BadRequest, $"{situation}: a missing repository's answer. Body: {missingBody}")
            Assert.That(wrongStatus, Is.EqualTo missingStatus, $"{situation}: status. Wrong-organization body: {wrongBody}")
            Assert.That(normalize present wrongBody, Is.EqualTo(normalize missing missingBody), $"{situation}: body.")
        }

    /// Asks for `repositoryId` under the other organization and checks that it gets the missing-repository answer.
    let assertAnswersLikeMissingAsync (client: HttpClient) (repositoryId: string) (situation: string) =
        assertAnswersLikeMissingWithAsync (getRepositoryAsync client) repositoryId $"{Guid.NewGuid()}" situation

    /// Forces the repository's grain to deactivate, so the next request loads it from storage again.
    let deactivateRepositoryAsync (state: TestHostState) (repositoryId: string) =
        AspireTestHost.OrleansClient.withClientAsync state (fun client ->
            task {
                let repository = client.GetGrain<IRepositoryActor>(Guid.Parse repositoryId)

                do!
                    repository
                        .AsReference<IGrainManagementExtension>()
                        .DeactivateOnIdle()
            // The activation is marked for deactivation before the call returns. Orleans holds any later message
            // until it finishes, then delivers it to a new activation that loads from storage.
            })

    /// Lists the partitions that hold a Repository record for `repositoryId`.
    let repositoryRecordPartitionsAsync (state: TestHostState) (repositoryId: string) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                QueryDefinition("SELECT VALUE c.PartitionKey FROM c WHERE c.GrainType = @grainType AND c.State[0].Event.created.repositoryId = @repositoryId")
                    .WithParameter("@grainType", StateName.Repository)
                    .WithParameter("@repositoryId", repositoryId)

            use iterator = container.GetItemQueryIterator<string>(query)
            let partitions = ResizeArray<string>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                partitions.AddRange page

            return List.ofSeq partitions
        }

    /// Creates a repository in organization A and sets up the server the way `situation` names: `warmCache` puts its
    /// ID in the repository-ID cache with a right-organization read, and `loadedGrain = false` deactivates its grain.
    /// Then a wrong-organization read must answer like a missing repository, and a right-organization read right
    /// after it must succeed.
    let assertWrongOrganizationReadAsync (warmCache: bool) (loadedGrain: bool) (situation: string) =
        task {
            let! state = AspireTestHost.startAsync testUserId

            // A new repository's ID isn't in the server's cache until a request finds it.
            let! repositoryId = createRepositoryInAsync organizationId

            if warmCache then do! assertRepositoryReadsAsync repositoryId None

            if not loadedGrain then do! deactivateRepositoryAsync state repositoryId

            do! assertAnswersLikeMissingAsync Client repositoryId situation
            do! assertRepositoryReadsAsync repositoryId None
        }

    /// Lists the run's live silos from its Orleans membership table as (silo port, gateway port), the address a client
    /// of the run's cluster connects to.
    let advertisedOrleansPortsAsync (state: TestHostState) =
        task {
            let! connectionString, clusterId, _ = AspireTestHost.getOrleansClientConfigurationAsync state

            let table =
                Azure
                    .Data
                    .Tables
                    .TableServiceClient(connectionString)
                    .GetTableClient("OrleansSiloInstances")

            let rows =
                table.Query<Azure.Data.Tables.TableEntity>(filter = $"PartitionKey eq '{clusterId}'")
                |> Seq.filter (fun row -> string row["Status"] = "Active")
                |> Seq.map (fun row -> int (string row["Port"]), int (string row["ProxyPort"]))
                |> Seq.toList

            return clusterId, rows
        }

    /// Creates the second organization once for every test in this fixture.
    [<OneTimeSetUp>]
    member _.CreateOtherOrganization() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let! created = createOrganizationAsync ()
            otherOrganizationId <- created
        }

    // Done when: `POST /repository/get` with a wrong organization answers like a missing repository whether the grain
    // is loaded or not and whether the repository-ID cache is warm or cold, and a right-organization read right after
    // it succeeds. One test per case, so each case shows its own result.

    /// The repository's ID isn't cached and its grain is loaded.
    [<Test>]
    member _.``a repository read naming another organization answers like a missing repository with a cold cache and a loaded grain``() =
        assertWrongOrganizationReadAsync false true "cache cold, grain loaded"

    /// The repository's ID isn't cached and its grain isn't loaded.
    [<Test>]
    member _.``a repository read naming another organization answers like a missing repository with a cold cache and an unloaded grain``() =
        assertWrongOrganizationReadAsync false false "cache cold, grain not loaded"

    /// The repository's ID is cached and its grain is loaded.
    [<Test>]
    member _.``a repository read naming another organization answers like a missing repository with a warm cache and a loaded grain``() =
        assertWrongOrganizationReadAsync true true "cache warm, grain loaded"

    /// The repository's ID is cached and its grain isn't loaded.
    [<Test>]
    member _.``a repository read naming another organization answers like a missing repository with a warm cache and an unloaded grain``() =
        assertWrongOrganizationReadAsync true false "cache warm, grain not loaded"

    /// A request that names a repository by name finds only that organization's repository, including after an
    /// earlier lookup has put the name in the server's cache.
    [<Test>]
    member _.``a repository name names a repository only in its own organization``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let repositoryName = $"scope-{Guid.NewGuid():N}"
            let! createdStatus, createdBody = createRepositoryAsync organizationId $"{Guid.NewGuid()}" repositoryName
            Assert.That(createdStatus, Is.EqualTo HttpStatusCode.OK, createdBody)

            let! foundStatus, foundBody = getRepositoryByNameAsync Client organizationId repositoryName (generateCorrelationId ())
            Assert.That(foundStatus, Is.EqualTo HttpStatusCode.OK, $"A name finds the repository in its own organization. Body: {foundBody}")

            do! assertAnswersLikeMissingWithAsync (getRepositoryByNameAsync Client) repositoryName $"scope-{Guid.NewGuid():N}" "by name, cache warm"
        }

    /// Done when: `GET /usage/storage` with the right owner, a wrong organization, and the repository's ID answers 404
    /// after the grain deactivates, and the right organization then gets the reading.
    [<Test>]
    member _.``a usage read naming another organization is not found and leaves the right one working``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = createRepositoryInAsync organizationId
            do! deactivateRepositoryAsync state repositoryId

            use! wrong = Client.GetAsync($"/usage/storage?OwnerId={ownerId}&OrganizationId={otherOrganizationId}&RepositoryId={repositoryId}")
            let! wrongBody = wrong.Content.ReadAsStringAsync()
            TestContext.Progress.WriteLine($"usage, wrong organization -> {int wrong.StatusCode} {wrongBody}")
            Assert.That(wrong.StatusCode, Is.EqualTo HttpStatusCode.NotFound, wrongBody)

            use! right = Client.GetAsync($"/usage/storage?OwnerId={ownerId}&OrganizationId={organizationId}&RepositoryId={repositoryId}")
            let! rightBody = right.Content.ReadAsStringAsync()
            TestContext.Progress.WriteLine($"usage, right organization -> {int right.StatusCode} {rightBody}")
            Assert.That(right.StatusCode, Is.EqualTo HttpStatusCode.OK, rightBody)
            use reading = JsonDocument.Parse rightBody

            let manifestClass =
                reading
                    .RootElement
                    .GetProperty("ReturnValue")
                    .GetProperty("ContentClasses")[0]

            Assert.That(
                manifestClass
                    .GetProperty("RetainedLogicalBytes")
                    .GetInt64(),
                Is.EqualTo 0L,
                "A new repository keeps nothing yet."
            )
        }

    /// Done when: creating a repository in organization B with the ID of organization A's repository, while A's grain
    /// isn't loaded, is rejected, and A's repository reads unchanged afterward.
    [<Test>]
    member _.``a create reusing another organization's repository ID is rejected``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = $"{Guid.NewGuid()}"
            let repositoryName = $"scope-{Guid.NewGuid():N}"
            let! createdStatus, createdBody = createRepositoryAsync organizationId repositoryId repositoryName
            Assert.That(createdStatus, Is.EqualTo HttpStatusCode.OK, createdBody)
            do! deactivateRepositoryAsync state repositoryId

            let! reuseStatus, reuseBody = createRepositoryAsync otherOrganizationId repositoryId $"scope-{Guid.NewGuid():N}"
            let! partitions = repositoryRecordPartitionsAsync state repositoryId
            TestContext.Progress.WriteLine($"create in the other organization -> {int reuseStatus} {reuseBody}")
            TestContext.Progress.WriteLine($"""Repository records for {repositoryId}: {partitions.Length} in partitions [{String.Join(", ", partitions)}]""")

            Assert.That(
                reuseStatus,
                Is.EqualTo HttpStatusCode.BadRequest,
                $"A create that reuses another organization's repository ID must fail. Body: {reuseBody}"
            )

            use reuseError = JsonDocument.Parse reuseBody

            Assert.That(
                reuseError
                    .RootElement
                    .GetProperty("Error")
                    .GetString(),
                Is.EqualTo(RepositoryError.getErrorMessage RepositoryError.RepositoryIdAlreadyExists),
                "The create is rejected before it writes anything, not by a later collision."
            )

            Assert.That(partitions, Is.EqualTo [ repositoryId ], "Grace keeps one Repository record, in the partition named by its own ID.")
            do! assertRepositoryReadsAsync repositoryId (Some repositoryName)
        }

    /// Done when: while A's repository grain is loaded, an admin of organization B who names B and A's repository ID
    /// gets the same status and body as for a repository ID that doesn't exist.
    [<Test>]
    member _.``an admin of another organization can't reach a loaded repository by naming their organization``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let! repositoryId = createRepositoryInAsync organizationId
            do! assertRepositoryReadsAsync repositoryId None

            let otherAdmin = $"{Guid.NewGuid()}"
            let grant = Parameters.Access.GrantRoleParameters()
            grant.OwnerId <- ownerId
            grant.OrganizationId <- otherOrganizationId
            grant.ScopeKind <- "org"
            grant.PrincipalType <- "User"
            grant.PrincipalId <- otherAdmin
            grant.RoleId <- "OrganizationAdmin"
            grant.Source <- "test"
            grant.CorrelationId <- generateCorrelationId ()
            let! grantStatus, grantBody = postAsync Client "/authorize/grant-role" grant grant.CorrelationId
            Assert.That(grantStatus, Is.EqualTo HttpStatusCode.OK, grantBody)

            use otherAdminClient = new HttpClient(BaseAddress = Client.BaseAddress)
            otherAdminClient.DefaultRequestHeaders.Add("x-grace-user-id", otherAdmin)
            do! assertAnswersLikeMissingAsync otherAdminClient repositoryId "another organization's admin, grain loaded"
        }

    /// Done when (#1154): the run's silo listens on the silo and gateway ports in Grace.Server's launch settings, which
    /// a hosted run leases for itself instead of Orleans' defaults that every other local silo uses, and its membership
    /// row advertises them, so a run that overlaps another reaches only its own silo. A GRACE_TEST_FIXED_PORTS run sets
    /// no ports, so its silo advertises Orleans' defaults.
    [<Test>]
    member _.``the run's silo advertises the Orleans ports in its launch settings``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! launchSettings = Grace.Server.TestDiagnostics.OrleansPortExpectations.graceServerOrleansPortSettingsAsync state.App
            let expected = Grace.Server.TestDiagnostics.OrleansPortExpectations.expectedOrleansPorts launchSettings
            let! clusterId, advertised = advertisedOrleansPortsAsync state

            TestContext.Progress.WriteLine(
                $"""Orleans cluster {clusterId}: launch settings {launchSettings}; expected (silo, gateway) {expected}; advertised [{String.Join(", ", advertised)}]"""
            )

            Assert.That(advertised, Is.Not.Empty, "The run's silo must have a live membership row.")
            Assert.That(advertised, Is.All.EqualTo expected, "Every live silo of the run advertises the ports in its launch settings.")
        }

    /// Done when: listing an organization's repositories returns exactly that organization's repositories.
    [<Test>]
    member _.``listing an organization's repositories returns exactly that organization's repositories``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let! listedOrganization = createOrganizationAsync ()
            let! first = createRepositoryInAsync listedOrganization
            let! second = createRepositoryInAsync listedOrganization
            let! elsewhere = createRepositoryInAsync otherOrganizationId

            let parameters = Parameters.Organization.ListRepositoriesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- listedOrganization
            parameters.CorrelationId <- generateCorrelationId ()
            let! status, body = postAsync Client "/organization/listRepositories" parameters parameters.CorrelationId
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, body)

            use document = JsonDocument.Parse body

            let listed =
                // This route answers with the RepositoryId -> RepositoryName map itself, not a GraceReturnValue.
                document.RootElement.EnumerateObject()
                |> Seq.map (fun repository -> repository.Name)
                |> Set.ofSeq

            Assert.That(listed, Is.EquivalentTo [ first; second ], $"Listed {body}; elsewhere: {elsewhere}")
        }

    /// Done when (#1153): `POST /organization/listRepositories` answers with only the RepositoryId -> RepositoryName
    /// map, and a `POST /repository/get` on the same client right after it succeeds.
    [<Test>]
    member _.``a repository read on the same client right after listing an organization's repositories succeeds``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let! listedOrganization = createOrganizationAsync ()
            let repositoryId = $"{Guid.NewGuid()}"
            let repositoryName = $"scope-{Guid.NewGuid():N}"
            let! createdStatus, createdBody = createRepositoryAsync listedOrganization repositoryId repositoryName
            Assert.That(createdStatus, Is.EqualTo HttpStatusCode.OK, createdBody)

            // One connection, so the read must go out on the connection that carried the listing's answer.
            use client = new HttpClient(new SocketsHttpHandler(MaxConnectionsPerServer = 1), BaseAddress = Client.BaseAddress)
            client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)

            let parameters = Parameters.Organization.ListRepositoriesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- listedOrganization
            parameters.CorrelationId <- generateCorrelationId ()
            let! listStatus, listBody = postAsync client "/organization/listRepositories" parameters parameters.CorrelationId
            Assert.That(listStatus, Is.EqualTo HttpStatusCode.OK, listBody)

            // Parsing the whole body fails if anything follows the map.
            use document = JsonDocument.Parse listBody

            let listed =
                document.RootElement.EnumerateObject()
                |> Seq.map (fun repository -> repository.Name, repository.Value.GetString())
                |> List.ofSeq

            Assert.That(listed, Is.EqualTo [ repositoryId, repositoryName ], listBody)

            let! readStatus, readBody = getRepositoryAsync client listedOrganization repositoryId (generateCorrelationId ())
            Assert.That(readStatus, Is.EqualTo HttpStatusCode.OK, $"The read after the listing must succeed. Body: {readBody}")
        }
