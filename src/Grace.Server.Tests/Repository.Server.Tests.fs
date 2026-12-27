namespace Grace.Server.Tests

open FSharpPlus
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open NUnit.Framework
open System
open System.Net
open System.Threading.Tasks
open System.IO
open System.Diagnostics
open Grace.Types.Common
open Grace.Types
open Grace.Types.Library
open System.Net.Http

/// Covers repository scenarios.
[<Parallelizable(ParallelScope.All)>]
type Repository() =

    /// Grant a role on just the Repository under test.
    let grantRepositoryRoleAsync repositoryId user role =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- user
            parameters.ScopeKind <- "repo"
            parameters.RoleId <- role
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Grant the fixture client administrative access.
    let grantRepositoryAdminAsync repositoryId = grantRepositoryRoleAsync repositoryId testUserId "RepositoryAdmin"

    /// Authenticate as a test user without inheriting the fixture client's bootstrap identity.
    let clientFor (user: string) =
        let client = new HttpClient(BaseAddress = Client.BaseAddress)
        client.DefaultRequestHeaders.Add("x-grace-user-id", user)
        client

    /// Builds a deterministic repository for integration setup fixture for the server integration repository assertions.
    let createRepositoryAsync () =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"AssertionRepository{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            return repositoryId
        }

    /// Gets repository from the running test server.
    let getRepositoryAsync repositoryId =
        task {
            let parameters = Parameters.Repository.GetRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/get", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))

            let returnValue = deserialize<GraceReturnValue<Repository.RepositoryDto>> responseText
            return returnValue.ReturnValue
        }

    /// Creates an organization under the shared test owner, so a name test sees only its own repositories.
    let createOrganizationAsync () =
        task {
            let parameters = Parameters.Organization.CreateOrganizationParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- $"{Guid.NewGuid()}"
            parameters.OrganizationName <- $"NameOrganization{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/organization/create", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            return parameters.OrganizationId
        }

    /// Asks Grace to create a repository with the given name in the given organization; returns its ID and the response.
    let postCreateRepositoryAsync (organization: string) (repositoryName: string) =
        task {
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organization
            parameters.RepositoryId <- $"{Guid.NewGuid()}"
            parameters.RepositoryName <- repositoryName
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            return parameters.RepositoryId, response.StatusCode, responseText
        }

    /// Creates a repository with the given name in the given organization and returns its ID.
    let createNamedRepositoryAsync (organization: string) (repositoryName: string) =
        task {
            let! repositoryId, status, responseText = postCreateRepositoryAsync organization repositoryName
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), responseText)
            return repositoryId
        }

    /// Grants repository admin on a repository in the given organization.
    let grantRepositoryAdminInAsync (organization: string) (repositoryId: string) =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organization
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- testUserId
            parameters.ScopeKind <- "repo"
            parameters.RoleId <- "RepositoryAdmin"
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
        }

    /// Asks Grace to rename a repository in the given organization; returns the response.
    let postSetRepositoryNameAsync (organization: string) (repositoryId: string) (newName: string) =
        task {
            let parameters = Parameters.Repository.SetRepositoryNameParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organization
            parameters.RepositoryId <- repositoryId
            parameters.NewName <- newName
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/setName", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            return response.StatusCode, responseText
        }

    /// Logically deletes a repository in the given organization.
    let deleteRepositoryAsync (organization: string) (repositoryId: string) =
        task {
            let parameters = Parameters.Repository.DeleteRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organization
            parameters.RepositoryId <- repositoryId
            parameters.DeleteReason <- "Proving a deleted repository keeps its name"
            parameters.Force <- true
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/delete", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
        }

    /// Lists the IDs of the live repositories in the given organization.
    let listRepositoryIdsAsync (organization: string) =
        task {
            let parameters = Parameters.Organization.ListRepositoriesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organization
            parameters.CorrelationId <- generateCorrelationId ()

            // This route closes its connection after answering, so it gets a client of its own.
            use listingClient = new HttpClient(BaseAddress = Client.BaseAddress)
            listingClient.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)
            let! response = listingClient.PostAsync("/organization/listRepositories", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)

            use document = System.Text.Json.JsonDocument.Parse responseText

            // This route answers with the RepositoryId -> RepositoryName map itself, not a GraceReturnValue.
            return
                document.RootElement.EnumerateObject()
                |> Seq.map (fun repository -> repository.Name)
                |> Set.ofSeq
        }

    /// Asserts that a response is the 400 Grace gives for a repository name its organization already uses.
    let assertNameAlreadyExists (status: HttpStatusCode) (responseText: string) =
        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), responseText)
        let error = deserialize<GraceError> responseText
        Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.RepositoryNameAlreadyExists), responseText)

    /// Verifies a second repository can't take a name its organization already uses, so a name means one repository.
    [<Test>]
    member _.CreateRejectsANameTheOrganizationAlreadyUses() =
        task {
            let! organization = createOrganizationAsync ()
            let! first = createNamedRepositoryAsync organization "nn"

            let! second, status, responseText = postCreateRepositoryAsync organization "nn"
            assertNameAlreadyExists status responseText

            let! listed = listRepositoryIdsAsync organization
            Assert.That(listed, Is.EquivalentTo [ first ], $"The rejected repository was {second}.")
        }

    /// Verifies repository names collide regardless of case.
    [<Test>]
    member _.CreateRejectsANameThatDiffersOnlyInCase() =
        task {
            let! organization = createOrganizationAsync ()
            let! _ = createNamedRepositoryAsync organization "nn"

            let! _, status, responseText = postCreateRepositoryAsync organization "NN"
            assertNameAlreadyExists status responseText
        }

    /// Verifies a repository name is unique only within its organization.
    [<Test>]
    member _.CreateAcceptsANameAnotherOrganizationUses() =
        task {
            let! organization = createOrganizationAsync ()
            let! otherOrganization = createOrganizationAsync ()
            let! _ = createNamedRepositoryAsync organization "nn"

            let! _ = createNamedRepositoryAsync otherOrganization "nn"
            ()
        }

    /// Verifies a repository can be renamed to its own name or a case-only variant, and still not to another's name.
    [<Test>]
    member _.SetNameAcceptsTheRepositorysOwnNameInAnyCase() =
        task {
            let! organization = createOrganizationAsync ()
            let! _ = createNamedRepositoryAsync organization "other"
            let! renamed = createNamedRepositoryAsync organization "myrepo"
            do! grantRepositoryAdminInAsync organization renamed

            let! status, responseText = postSetRepositoryNameAsync organization renamed "myrepo"
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), responseText)

            let! status, responseText = postSetRepositoryNameAsync organization renamed "MyRepo"
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), responseText)

            let! status, responseText = postSetRepositoryNameAsync organization renamed "OTHER"
            assertNameAlreadyExists status responseText
        }

    /// Verifies a name taken by a rename, not at creation, is held too.
    [<Test>]
    member _.CreateRejectsANameTakenByARename() =
        task {
            let! organization = createOrganizationAsync ()
            let! renamed = createNamedRepositoryAsync organization "before"
            do! grantRepositoryAdminInAsync organization renamed

            let! status, responseText = postSetRepositoryNameAsync organization renamed "after"
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), responseText)

            let! _, status, responseText = postCreateRepositoryAsync organization "after"
            assertNameAlreadyExists status responseText

            let! _ = createNamedRepositoryAsync organization "before"
            ()
        }

    /// Verifies a logically deleted repository keeps its name until permanent deletion, so undeleting it can't collide.
    [<Test>]
    member _.ALogicallyDeletedRepositoryKeepsItsName() =
        task {
            let! organization = createOrganizationAsync ()
            let! deleted = createNamedRepositoryAsync organization "nn"
            let! renamed = createNamedRepositoryAsync organization "mm"
            do! grantRepositoryAdminInAsync organization deleted
            do! grantRepositoryAdminInAsync organization renamed
            do! deleteRepositoryAsync organization deleted

            let! _, status, responseText = postCreateRepositoryAsync organization "nn"
            assertNameAlreadyExists status responseText

            let! status, responseText = postSetRepositoryNameAsync organization renamed "nn"
            assertNameAlreadyExists status responseText
        }

    /// Verifies the administrator who created a repository finds it by name, and a mistyped name gets the shared
    /// not-found answer (#1117).
    [<Test>]
    member _.AMistypedRepositoryNameIsNotFound() =
        task {
            let! organization = createOrganizationAsync ()
            let! repositoryId = createNamedRepositoryAsync organization "myrepo"

            let getByNameAsync (repositoryName: string) =
                task {
                    let parameters = Parameters.Repository.GetRepositoryParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organization
                    parameters.RepositoryName <- repositoryName
                    parameters.CorrelationId <- generateCorrelationId ()

                    let! response = Client.PostAsync("/repository/get", createJsonContent parameters)
                    let! responseText = response.Content.ReadAsStringAsync()
                    return response.StatusCode, responseText
                }

            let! status, responseText = getByNameAsync "myrepo"
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), responseText)
            let found = deserialize<GraceReturnValue<Repository.RepositoryDto>> responseText
            Assert.That($"{found.ReturnValue.RepositoryId}", Is.EqualTo(repositoryId), responseText)

            let! status, responseText = getByNameAsync "myrpeo"
            Assert.That(status, Is.EqualTo(HttpStatusCode.NotFound), responseText)
            let error = deserialize<GraceError> responseText
            Assert.That(error.Error, Is.EqualTo(Grace.Server.Security.EntityNotFound.Message), responseText)
        }

    /// Verifies hosted repository creation initializes the actor-keyed empty Library catalog exposed by the remote contract.
    [<Test>]
    member _.CreateInitializesMatchingEmptyLibraryCatalog() =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId

            let parameters = Parameters.Library.GetLibraryCatalogParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/libraries/catalog/get", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let result = deserialize<GraceReturnValue<LibraryCatalogDto>> body
            Assert.That(result.ReturnValue.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
            Assert.That(result.ReturnValue.Libraries, Is.Empty)
        }

    /// Verifies repository Reference lookup rejects any default ReferenceId before the repository query pipeline.
    [<Test>]
    member _.GetReferencesByReferenceIdRejectsEmptyReferenceId() =
        task {
            let! repositoryId = createRepositoryAsync ()
            let parameters = Parameters.Repository.GetReferencesByReferenceIdParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ReferenceIds <- [| ReferenceId.Empty |]
            parameters.MaxCount <- 1
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId

            use request = new HttpRequestMessage(HttpMethod.Post, "/repository/getReferencesByReferenceId")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters

            let! response = Client.SendAsync(request)
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)

            let error = deserialize<GraceError> body
            let expected = ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId
            Assert.That(error.Error, Is.EqualTo(expected))
            Assert.That(error.CorrelationId, Is.EqualTo(correlationId))

            Assert.That(
                response.Headers.GetValues(Constants.CorrelationIdHeaderKey)
                |> Seq.head,
                Is.EqualTo(correlationId)
            )
        }

    /// Verifies repository Reference lookup rejects a mixed list before a real Reference can reach Services.
    [<Test>]
    member _.GetReferencesByReferenceIdRejectsMixedEmptyReferenceId() =
        task {
            let! repositoryId = createRepositoryAsync ()
            let parameters = Parameters.Repository.GetReferencesByReferenceIdParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ReferenceIds <- [| Guid.NewGuid(); ReferenceId.Empty |]
            parameters.MaxCount <- 2
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId

            use request = new HttpRequestMessage(HttpMethod.Post, "/repository/getReferencesByReferenceId")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters

            let! response = Client.SendAsync(request)
            let! body = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)

            let error = deserialize<GraceError> body
            let expected = ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId
            Assert.That(error.Error, Is.EqualTo(expected))
            Assert.That(error.CorrelationId, Is.EqualTo(correlationId))

            Assert.That(
                response.Headers.GetValues(Constants.CorrelationIdHeaderKey)
                |> Seq.head,
                Is.EqualTo(correlationId)
            )
        }

    /// Verifies the set description with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetDescriptionWithValidValues() =
        task {
            let! repositoryId = createRepositoryAsync ()
            let parameters = Parameters.Repository.SetRepositoryDescriptionParameters()
            let expectedDescription = $"Description set at {getCurrentInstantGeneral ()}."

            parameters.Description <- expectedDescription
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            do! grantRepositoryAdminAsync parameters.RepositoryId

            let! response = Client.PostAsync("/repository/setDescription", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            Assert.That(returnValue.CorrelationId, Is.Not.Empty)

            let! stored = getRepositoryAsync repositoryId
            Assert.That(stored.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
            Assert.That(stored.Description, Is.EqualTo(expectedDescription))
        }

    /// Verifies the set description with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetDescriptionWithInvalidValues() =
        task {
            let parameters = Parameters.Repository.SetRepositoryDescriptionParameters()
            parameters.Description <- $"Description set at {getCurrentInstantGeneral ()}."
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- "not a guid"

            let! response = Client.PostAsync("/repository/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! content = response.Content.ReadAsStringAsync()
            Assert.That(content, Does.Contain("is not a valid Guid."))
        }

    /// Verifies the set description with empty description scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetDescriptionWithEmptyDescription() =
        task {
            let! repositoryId = createRepositoryAsync ()
            let baseline = "Repository description should survive invalid update."

            let validParameters = Parameters.Repository.SetRepositoryDescriptionParameters()
            validParameters.OwnerId <- ownerId
            validParameters.OrganizationId <- organizationId
            validParameters.RepositoryId <- repositoryId
            validParameters.Description <- baseline
            validParameters.CorrelationId <- generateCorrelationId ()

            do! grantRepositoryAdminAsync repositoryId

            let! validResponse = Client.PostAsync("/repository/setDescription", createJsonContent validParameters)
            validResponse.EnsureSuccessStatusCode() |> ignore

            let parameters = Parameters.Repository.SetRepositoryDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.Description <- String.Empty
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/setDescription", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.DescriptionIsRequired))
            Assert.That(error.CorrelationId, Is.Not.Empty)

            let! stored = getRepositoryAsync repositoryId
            Assert.That(stored.Description, Is.EqualTo(baseline))
        }

    /// Verifies the set save days with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetSaveDaysWithValidValues() =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId
            let parameters = Parameters.Repository.SetSaveDaysParameters()
            parameters.SaveDays <- 17.5f
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/setSaveDays", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore

            let! stored = getRepositoryAsync repositoryId
            Assert.That(stored.SaveDays, Is.EqualTo(parameters.SaveDays))
        }

    /// Verifies the set save days with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetSaveDaysWithInvalidValues() =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId
            let parameters = Parameters.Repository.SetSaveDaysParameters()
            parameters.SaveDays <- -1f
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId

            let! response = Client.PostAsync("/repository/setSaveDays", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.InvalidSaveDaysValue))
        }

    /// Verifies the set checkpoint days with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetCheckpointDaysWithValidValues() =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId
            let parameters = Parameters.Repository.SetCheckpointDaysParameters()
            parameters.CheckpointDays <- 17.5f
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/setCheckpointDays", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore

            let! stored = getRepositoryAsync repositoryId
            Assert.That(stored.CheckpointDays, Is.EqualTo(parameters.CheckpointDays))
        }

    /// Verifies the set checkpoint days with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetCheckpointDaysWithInvalidValues() =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId
            let parameters = Parameters.Repository.SetCheckpointDaysParameters()
            parameters.CheckpointDays <- -1f
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId

            let! response = Client.PostAsync("/repository/setCheckpointDays", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.InvalidCheckpointDaysValue))
        }

    /// Verifies the get branches with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.GetBranchesWithValidValues() =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryIds[(rnd.Next(0, numberOfRepositories))]

            let! response = Client.PostAsync("/repository/getBranches", createJsonContent parameters)
            let! content = response.Content.ReadAsStringAsync()
            response.EnsureSuccessStatusCode() |> ignore
            Assert.That(content.Length, Is.GreaterThan(0))
        }

    /// Verifies the get branches with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.GetBranchesWithInvalidValues() =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- "not a Guid"
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryIds[(rnd.Next(0, numberOfRepositories))]

            let! response = Client.PostAsync("/repository/getBranches", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.InvalidOwnerId))
        }

    /// Contributors can Save and Checkpoint, but only administrators can change retention, even after restoration.
    [<Test>]
    member this.RepositoryAdministrationRequiresAdmin() =
        /// Send the same change as each caller with a fresh correlation ID. This generic helper stays outside the task because a Debug
        /// build can't statically compile a task that defines one (FS3511).
        let post (repo: string) (client: HttpClient) (expected: HttpStatusCode) route (request: #Parameters.Repository.RepositoryParameters) =
            task {
                request.OwnerId <- ownerId
                request.OrganizationId <- organizationId
                request.RepositoryId <- repo
                request.CorrelationId <- generateCorrelationId ()
                use! response = client.PostAsync("/repository/" + route, createJsonContent request)
                Assert.That(response.StatusCode, Is.EqualTo(expected), route)
            }

        task {
            let! repo = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repo
            let user = string (Guid.NewGuid())
            do! grantRepositoryRoleAsync repo user "RepositoryContributor"
            use contributor = clientFor user
            let adminId = string (Guid.NewGuid())
            use admin = clientFor adminId

            /// Exercise each setting with a value different from the initial value.
            let changeSettings client expected =
                task {
                    do! post repo client expected "setAnonymousAccess" (Parameters.Repository.SetAnonymousAccessParameters(AnonymousAccess = true))
                    do! post repo client expected "setLogicalDeleteDays" (Parameters.Repository.SetLogicalDeleteDaysParameters(LogicalDeleteDays = 17.0f))
                    do! post repo client expected "setSaveDays" (Parameters.Repository.SetSaveDaysParameters(SaveDays = 12.0f))
                    do! post repo client expected "setCheckpointDays" (Parameters.Repository.SetCheckpointDaysParameters(CheckpointDays = 42.0f))
                    do! post repo client expected "setDiffCacheDays" (Parameters.Repository.SetDiffCacheDaysParameters(DiffCacheDays = 3.0f))

                    do!
                        post
                            repo
                            client
                            expected
                            "setDirectoryVersionCacheDays"
                            (Parameters.Repository.SetDirectoryVersionCacheDaysParameters(DirectoryVersionCacheDays = 4.0f))

                    do! post repo client expected "setStatus" (Parameters.Repository.SetRepositoryStatusParameters(Status = "Suspended"))
                }

            let! before = getRepositoryAsync repo
            do! changeSettings contributor HttpStatusCode.Forbidden
            do! changeSettings admin HttpStatusCode.NotFound
            let! unchanged = getRepositoryAsync repo
            Assert.That(unchanged.AnonymousAccess, Is.EqualTo(before.AnonymousAccess))
            Assert.That(unchanged.LogicalDeleteDays, Is.EqualTo(before.LogicalDeleteDays))
            Assert.That(unchanged.SaveDays, Is.EqualTo(before.SaveDays))
            Assert.That(unchanged.CheckpointDays, Is.EqualTo(before.CheckpointDays))
            Assert.That(unchanged.DiffCacheDays, Is.EqualTo(before.DiffCacheDays))
            Assert.That(unchanged.DirectoryVersionCacheDays, Is.EqualTo(before.DirectoryVersionCacheDays))
            Assert.That(unchanged.RepositoryStatus, Is.EqualTo(before.RepositoryStatus))

            // The initial Branch disallows Save and Checkpoint. Use a contributor's child Branch with the default permissions.
            let! parent = this.GetDefaultBranchAsync repo
            let child = Parameters.Branch.CreateBranchParameters()
            child.OwnerId <- ownerId
            child.OrganizationId <- organizationId
            child.RepositoryId <- repo
            child.BranchId <- string (Guid.NewGuid())
            child.BranchName <- $"Retention{Guid.NewGuid():N}"
            child.ParentBranchId <- string parent.BranchId
            child.ParentBranchName <- parent.BranchName
            child.ReferenceId <- Guid.NewGuid()
            child.CorrelationId <- generateCorrelationId ()
            use! created = contributor.PostAsync("/branch/create", createJsonContent child)
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), "create Branch")

            for route in [ "/branch/save"; "/branch/checkpoint" ] do
                let request = Parameters.Branch.CreateReferenceParameters()
                request.OwnerId <- ownerId
                request.OrganizationId <- organizationId
                request.RepositoryId <- repo
                request.BranchId <- child.BranchId
                request.ReferenceId <- Guid.NewGuid()
                request.DirectoryVersionId <- parent.LatestPromotion.DirectoryId
                request.Sha256Hash <- parent.LatestPromotion.Sha256Hash
                request.Message <- "Contributor retention test"
                request.CorrelationId <- generateCorrelationId ()
                use! response = contributor.PostAsync(route, createJsonContent request)
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), route)

            do! grantRepositoryRoleAsync repo adminId "RepositoryAdmin"
            let systemRoles = Parameters.Access.ListRoleAssignmentsParameters(ScopeKind = "system", CorrelationId = generateCorrelationId ())
            use! systemResponse = admin.PostAsync("/authorize/list-role-assignments", createJsonContent systemRoles)
            Assert.That(systemResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            do! deleteRepositoryAsync organizationId repo
            do! post repo contributor HttpStatusCode.Forbidden "undelete" (Parameters.Repository.UndeleteRepositoryParameters())
            let! deleted = getRepositoryAsync repo
            Assert.That(deleted.DeletedAt.IsSome, Is.True)
            do! post repo admin HttpStatusCode.OK "undelete" (Parameters.Repository.UndeleteRepositoryParameters())
            do! changeSettings admin HttpStatusCode.OK
            let! restored = getRepositoryAsync repo
            Assert.That(restored.DeletedAt.IsNone, Is.True)
            Assert.That(restored.AnonymousAccess, Is.True)
            Assert.That(restored.LogicalDeleteDays, Is.EqualTo(17.0f))
            Assert.That(restored.SaveDays, Is.EqualTo(12.0f))
            Assert.That(restored.CheckpointDays, Is.EqualTo(42.0f))
            Assert.That(restored.DiffCacheDays, Is.EqualTo(3.0f))
            Assert.That(restored.DirectoryVersionCacheDays, Is.EqualTo(4.0f))
            Assert.That(restored.RepositoryStatus, Is.EqualTo(RepositoryStatus.Suspended))
        }

    /// Verifies the set status with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetStatusWithValidValues() =
        task {
            let! repo = createRepositoryAsync ()
            let adminId = string (Guid.NewGuid())
            do! grantRepositoryRoleAsync repo adminId "RepositoryAdmin"
            use admin = clientFor adminId
            let parameters = Parameters.Repository.SetRepositoryStatusParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repo
            parameters.Status <- "Active"

            use! response = admin.PostAsync("/repository/setStatus", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            let ownerGuid = Common.requireGuidProperty (nameof OwnerId) returnValue.Properties[nameof OwnerId]
            Assert.That(ownerGuid, Is.EqualTo(Guid.Parse(ownerId)))
        }

    /// Verifies the set status with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetStatusWithInvalidValues() =
        task {
            let parameters = Parameters.Repository.SetRepositoryStatusParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- "this is an invalid OrganizationId"
            parameters.RepositoryId <- repositoryIds[(rnd.Next(0, numberOfRepositories))]
            parameters.Status <- "Active"

            let! response = Client.PostAsync("/repository/setStatus", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.InvalidOrganizationId))
        }

    /// Verifies the set status with empty status scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetStatusWithEmptyStatus() =
        task {
            let! repo = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repo
            let parameters = Parameters.Repository.SetRepositoryStatusParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repo
            parameters.Status <- String.Empty

            let! response = Client.PostAsync("/repository/setStatus", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! responseStream = response.Content.ReadAsStreamAsync()
            let! error = deserializeAsync<GraceError> responseStream
            Assert.That(error.Error, Is.EqualTo(getErrorMessage RepositoryError.InvalidRepositoryStatus))
        }

    /// Verifies the set visibility with valid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetVisibilityWithValidValues() =
        task {
            let! repositoryId, before = this.CreateFreshRepositoryForConnectAsync()
            let parameters = Parameters.Repository.SetRepositoryVisibilityParameters()

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.Visibility <- "Public"
            parameters.CorrelationId <- generateCorrelationId ()

            Assert.That(before.Visibility, Is.EqualTo(Visibility.ResourceVisibility.Private))
            Assert.That(before.LatestPromotion.ReferenceId, Is.Not.EqualTo(Guid.Empty))
            Assert.That(before.LatestPromotion.Visibility, Is.EqualTo(Visibility.ResourceVisibility.Private))
            let! response = Client.PostAsync("/repository/setVisibility", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore

            let! stored = getRepositoryAsync repositoryId
            Assert.That(stored.RepositoryType, Is.EqualTo(RepositoryType.Public))
            let! after = this.GetDefaultBranchAsync repositoryId
            Assert.That(after.BranchId, Is.EqualTo(before.BranchId))
            Assert.That(after.Visibility, Is.EqualTo(Visibility.ResourceVisibility.Public))
            Assert.That(after.Ownership, Is.EqualTo(before.Ownership))
            Assert.That(after.LatestPromotion.ReferenceId, Is.EqualTo(before.LatestPromotion.ReferenceId))
            Assert.That(after.LatestPromotion.Visibility, Is.EqualTo(before.LatestPromotion.Visibility))
            Assert.That(after.LatestPromotion.Ownership, Is.EqualTo(before.LatestPromotion.Ownership))
        }

    /// Verifies the set visibility with invalid values scenario.
    [<Test>]
    [<Repeat(1)>]
    member public this.SetVisibilityWithInvalidValues() =
        task {
            let parameters = Parameters.Repository.SetRepositoryVisibilityParameters()

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryIds[(rnd.Next(0, numberOfRepositories))]
            parameters.Visibility <- "Not a visibility value"

            let! response = Client.PostAsync("/repository/setVisibility", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! content = response.Content.ReadAsStringAsync()
            //Console.WriteLine($"{content}");
            Assert.That(content, Does.Contain("visibility"))
        }

    // #1191: fresh-repository `grace connect` through its real default path.

    /// Creates a real PAT for one fresh-connect assertion.
    member private _.CreateConnectTokenAsync() =
        task {
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"fresh-connect-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = Client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            return
                (deserialize<GraceReturnValue<PersonalAccessToken.PersonalAccessTokenCreated>> body)
                    .ReturnValue
                    .Token
        }

    /// Creates one repository through the public route and returns it with its default branch.
    member private this.CreateFreshRepositoryForConnectAsync() : Task<string * Branch.BranchDto> =
        task {
            let! repositoryId = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repositoryId
            let! branch = this.GetDefaultBranchAsync repositoryId
            return repositoryId, branch
        }

    /// Reads the initial Branch and its current Promotion through the public route.
    member private _.GetDefaultBranchAsync(repositoryId: string) : Task<Branch.BranchDto> =
        task {
            let branchParameters = Parameters.Branch.GetBranchParameters()
            branchParameters.OwnerId <- ownerId
            branchParameters.OrganizationId <- organizationId
            branchParameters.RepositoryId <- repositoryId
            branchParameters.BranchName <- Constants.InitialBranchName
            branchParameters.CorrelationId <- generateCorrelationId ()
            let! branchResponse = Client.PostAsync("/branch/get", createJsonContent branchParameters)
            let! branchBody = branchResponse.Content.ReadAsStringAsync()
            Assert.That(branchResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), branchBody)

            let branch =
                (deserialize<GraceReturnValue<Branch.BranchDto>> branchBody)
                    .ReturnValue

            return branch
        }

    /// Creating a child Branch is harmless. A Save on it counts even when it reuses the empty root.
    [<Test>]
    member this.RepositoryIsEmptyUntilChildBranchSave() =
        task {
            let! repo = createRepositoryAsync ()
            do! grantRepositoryAdminAsync repo

            /// Read through the same route that guards repository init.
            let assertEmpty (expected: bool) =
                task {
                    let request = Parameters.Repository.IsEmptyParameters()
                    request.OwnerId <- ownerId
                    request.OrganizationId <- organizationId
                    request.RepositoryId <- repo
                    request.CorrelationId <- generateCorrelationId ()
                    use! response = Client.PostAsync("/repository/isEmpty", createJsonContent request)
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                    Assert.That((deserialize<GraceReturnValue<bool>> body).ReturnValue, Is.EqualTo(expected), body)
                }

            do! assertEmpty true
            let! parent = this.GetDefaultBranchAsync repo
            let child = Parameters.Branch.CreateBranchParameters()
            child.OwnerId <- ownerId
            child.OrganizationId <- organizationId
            child.RepositoryId <- repo
            child.BranchId <- string (Guid.NewGuid())
            child.BranchName <- $"Init{Guid.NewGuid():N}"
            child.ParentBranchId <- string parent.BranchId
            child.ParentBranchName <- parent.BranchName
            child.ReferenceId <- Guid.NewGuid()
            child.CorrelationId <- generateCorrelationId ()
            use! created = Client.PostAsync("/branch/create", createJsonContent child)
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            do! assertEmpty true

            let save = Parameters.Branch.CreateReferenceParameters()
            save.OwnerId <- ownerId
            save.OrganizationId <- organizationId
            save.RepositoryId <- repo
            save.BranchId <- child.BranchId
            save.ReferenceId <- Guid.NewGuid()
            save.DirectoryVersionId <- parent.LatestPromotion.DirectoryId
            save.Sha256Hash <- parent.LatestPromotion.Sha256Hash
            save.Message <- "Save the initial root"
            save.CorrelationId <- generateCorrelationId ()
            use! saved = Client.PostAsync("/branch/save", createJsonContent save)
            Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            do! assertEmpty false
        }

    /// #1191: the exact boundary request `grace connect` sends with no selector (Connect.CLI.fs:467-486, UseDefault).
    [<Test; NonParallelizable>]
    member this.FreshRepositoryDefaultConnectBoundaryResolves() =
        task {
            let! repositoryId, branch = this.CreateFreshRepositoryForConnectAsync()
            let! token = this.CreateConnectTokenAsync()
            let root = Path.Combine(Path.GetTempPath(), $"grace-1191-sdk-{Guid.NewGuid():N}")
            let previousDirectory = Environment.CurrentDirectory

            try
                let configurationDirectory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))
                let configuration = Grace.Shared.Client.Configuration.GraceConfiguration()
                configuration.ServerUri <- graceServerBaseAddress
                Grace.Shared.Client.Configuration.saveConfigFile (Path.Combine(configurationDirectory.FullName, Constants.GraceConfigFileName)) configuration
                Environment.CurrentDirectory <- root
                Grace.Shared.Client.Configuration.resetConfiguration ()
                Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })

                let parameters =
                    Parameters.Branch.GetReferenceMaterializationBoundaryParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = $"{branch.BranchId}",
                        BranchName = branch.BranchName,
                        CorrelationId = generateCorrelationId ()
                    )

                match! Grace.SDK.Branch.GetReferenceMaterializationBoundary parameters with
                | Error error -> Assert.Fail($"Fresh default connect boundary failed: {error.Error}")
                | Ok returnValue ->
                    let boundary = returnValue.ReturnValue
                    Assert.That(boundary.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
                    Assert.That(boundary.BranchId, Is.EqualTo(branch.BranchId))
                    Assert.That(boundary.DirectoryId, Is.EqualTo(branch.LatestPromotion.DirectoryId))
                    Assert.That(String.IsNullOrWhiteSpace boundary.EventCursor, Is.False)
            finally
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.CurrentDirectory <- previousDirectory
                Grace.Shared.Client.Configuration.resetConfiguration ()

                try
                    Directory.Delete(root, true)
                with
                | _ -> ()
        }

    /// #1191: real `grace connect` with no selector on a new repository succeeds and leaves only `.grace` in the working copy.
    [<Test; NonParallelizable>]
    member this.FreshRepositoryGraceConnectLeavesEmptyWorkingCopy() =
        task {
            let! repositoryId, _ = this.CreateFreshRepositoryForConnectAsync()
            let! token = this.CreateConnectTokenAsync()
            let workingCopy = Path.Combine(Path.GetTempPath(), $"grace-1191-connect-{Guid.NewGuid():N}")
            Directory.CreateDirectory(workingCopy) |> ignore

            try
                let cliAssembly =
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

                let startInfo = ProcessStartInfo("dotnet")
                startInfo.WorkingDirectory <- workingCopy
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.UseShellExecute <- false

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceToken
                ] <- token

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceServerUri
                ] <- graceServerBaseAddress

                for argument in
                    [
                        cliAssembly
                        "connect"
                        "--owner-id"
                        ownerId
                        "--organization-id"
                        organizationId
                        "--repository-id"
                        repositoryId
                        "--server-address"
                        graceServerBaseAddress
                    ] do
                    startInfo.ArgumentList.Add(argument)

                use cliProcess = new Process(StartInfo = startInfo)
                Assert.That(cliProcess.Start(), Is.True)
                let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
                let standardError = cliProcess.StandardError.ReadToEndAsync()
                use timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(2.0))
                do! cliProcess.WaitForExitAsync(timeout.Token)
                let! output = standardOutput
                let! _ = standardError

                Assert.That(cliProcess.ExitCode, Is.Zero, "grace connect exited unsuccessfully.")

                let entries =
                    Directory.EnumerateFileSystemEntries(workingCopy)
                    |> Seq.map Path.GetFileName
                    |> Seq.toArray

                Assert.That((entries = [| Constants.GraceConfigDirectory |]), Is.True, "Expected the working copy to contain only .grace.")

                // #1197 receipt: fixed text only. Neither output stream, the paths, the IDs, nor the server address is
                // printed; stdout is only checked for the CLI's known success line.
                let wroteConfiguration = "Wrote new Grace configuration file."

                Common.writeProgressReceipt
                    "real CLI connect: dotnet <grace.dll> connect --owner-id <owner-id> --organization-id <organization-id> --repository-id <repository-id> --server-address <server-address>"

                if
                    output.Split([| '\r'; '\n' |])
                    |> Array.exists (fun line -> String.Equals(line, wroteConfiguration, StringComparison.Ordinal))
                then
                    Common.writeProgressReceipt "real CLI connect stdout: Wrote new Grace configuration file."

                Common.writeProgressReceipt $"real CLI connect: exit code {cliProcess.ExitCode}; working copy holds [.grace]"
            finally
                try
                    Directory.Delete(workingCopy, true)
                with
                | _ -> ()
        }
