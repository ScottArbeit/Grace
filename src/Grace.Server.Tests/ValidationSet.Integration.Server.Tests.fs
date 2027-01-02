namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Validation
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open Orleans.Runtime
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Checks the production projection against state written through the public routes.
module internal ValidationQueryChecks =
    /// Record page counts and require the persisted grain key.
    let requireGrainAsync (query: Microsoft.Azure.Cosmos.QueryDefinition) (expected: Guid) =
        task {
            let! host = AspireTestHost.startAsync testUserId
            use client = AspireTestHost.createCosmosClient host
            let container = client.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)
            use iterator = container.GetItemQueryIterator<Grace.Actors.Services.ActorIdValue>(query)
            let ids = ResizeArray<Guid>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for row in page do
                    ids.Add(Guid.Parse row.id)
                    TestContext.Out.WriteLine($"Returned grain {row.id}")

                TestContext.Out.WriteLine($"Validation page count={page.Count} RU={page.RequestCharge}")

            Assert.That(ids, Does.Contain(expected))
        }

/// Groups shared helpers for validation set integration helpers.
module private ValidationSetIntegrationHelpers =
    /// Defines scoped behavior for the surrounding tests used by the server integration validation Set Integration scenario.
    let scoped<'T when 'T :> ValidationParameters> (parameters: 'T) repositoryId : 'T =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Posts Async to the running test server.
    let postAsync (route: string) (content: HttpContent) =
        let request = new HttpRequestMessage(HttpMethod.Post, route)
        request.Headers.Add(Constants.CorrelationIdHeaderKey, generateCorrelationId ())
        request.Content <- content
        Client.SendAsync(request)

    /// Posts ok body to the running test server.
    let postOkBodyAsync route parameters =
        task {
            let! response = postAsync route (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Builds create parameters for route calls.
    let createParameters repositoryId validationSetId targetBranchId validationName =
        let parameters = scoped (CreateValidationSetParameters()) repositoryId
        parameters.ValidationSetId <- validationSetId
        parameters.TargetBranchId <- targetBranchId

        parameters.Rules <-
            [
                { EventTypes = [ AutomationEventType.PromotionSetCreated ]; BranchNameGlob = "main" }
            ]

        parameters.Validations <-
            [
                { Name = validationName; Version = "1.0"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
            ]

        parameters

    /// Builds update parameters for route calls.
    let updateParameters repositoryId validationSetId targetBranchId validationName =
        let parameters = scoped (UpdateValidationSetParameters()) repositoryId
        parameters.ValidationSetId <- validationSetId
        parameters.TargetBranchId <- targetBranchId

        parameters.Rules <-
            [
                { EventTypes = [ AutomationEventType.ValidationRequested ]; BranchNameGlob = "release/*" }
            ]

        parameters.Validations <-
            [
                { Name = validationName; Version = "2.0"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = false }
            ]

        parameters

    /// Gets Async from the running test server.
    let getAsync repositoryId validationSetId =
        task {
            let parameters = scoped (GetValidationSetParameters()) repositoryId
            parameters.ValidationSetId <- validationSetId
            let! body = postOkBodyAsync "/validation-set/get" parameters
            let response = deserialize<GraceReturnValue<ValidationSetDto>> body
            Assert.That(serialize response.Properties, Does.Contain(validationSetId))
            return response.ReturnValue
        }

    /// Defines delete behavior for the surrounding tests used by the server integration validation Set Integration scenario.
    let deleteAsync repositoryId validationSetId =
        task {
            let parameters = scoped (DeleteValidationSetParameters()) repositoryId
            parameters.ValidationSetId <- validationSetId
            parameters.Force <- true
            parameters.DeleteReason <- "validation-set hosted proof cleanup"
            return! postOkBodyAsync "/validation-set/delete" parameters
        }

/// Exercise Repository ownership through the hosted SDK with identities confined to this fixture.
module private ValidationSetOwnership =
    /// Give a fresh test principal access to just one disposable Repository and use the fixture's token issuer.
    let callerAsync repository role =
        task {
            let user = string (Guid.NewGuid())
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repository user role
            use client = BranchServerTestHelpers.createClientWithUserId user
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"validation-set-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK)
            let! body = response.Content.ReadAsStringAsync()
            let token = (deserialize<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> body).ReturnValue.Token
            Assert.That(String.IsNullOrWhiteSpace token, Is.False)
            return fun () -> Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))
        }

    /// Check the persisted grain keys independently of the active actor.
    let containsAsync (container: Microsoft.Azure.Cosmos.Container) (repository: string) (id: Guid) =
        task {
            use pages = container.GetItemQueryIterator<Grace.Actors.Services.ActorIdValue>(Grace.Actors.Services.validationSetQuery (Guid.Parse repository))
            let mutable found = false

            while pages.HasMoreResults && not found do
                let! page = pages.ReadNextAsync()
                found <- page |> Seq.exists (fun row -> Guid.Parse row.id = id)

            return found
        }

    /// Observe retirement without activating the grain. Never request retirement after the missing call.
    let waitUntilIdleAsync (management: IManagementGrain) (id: GrainId) =
        task {
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
            let mutable active = true

            while active do
                let! rows = management.GetDetailedGrainStatistics().WaitAsync(deadline.Token)
                active <- rows |> Array.exists (fun row -> row.GrainId = id)

                if active then
                    do! Task.Delay(100, deadline.Token)
        }

    /// Keep the request identical for the never-created, warm and cold cases.
    let missingAsync route repository branch id correlation =
        task {
            let get = ValidationSetIntegrationHelpers.scoped (GetValidationSetParameters()) repository
            let update = ValidationSetIntegrationHelpers.updateParameters repository id branch "replacement"
            let delete = ValidationSetIntegrationHelpers.scoped (DeleteValidationSetParameters()) repository
            get.ValidationSetId <- id
            delete.ValidationSetId <- id
            delete.DeleteReason <- "ownership check"
            get.CorrelationId <- correlation
            update.CorrelationId <- correlation
            delete.CorrelationId <- correlation

            let! result =
                task {
                    match route with
                    | "get" ->
                        let! reply = Grace.SDK.ValidationSet.Get get
                        return Result.map ignore reply
                    | "update" ->
                        let! reply = Grace.SDK.ValidationSet.Update update
                        return Result.map ignore reply
                    | "delete" ->
                        let! reply = Grace.SDK.ValidationSet.Delete delete
                        return Result.map ignore reply
                    | _ -> return invalidArg (nameof route) route
                }

            match result with
            | Ok _ -> return failwith $"{route} unexpectedly succeeded."
            | Error error ->
                Assert.That(error.Properties["StatusCode"], Is.EqualTo "BadRequest")
                Assert.That(error.Error, Is.EqualTo(ValidationSetError.getErrorMessage ValidationSetError.ValidationSetDoesNotExist))
                Assert.That(error.CorrelationId, Is.EqualTo correlation)
                error.Properties.Remove("ServerResponseTime") |> ignore
                return JsonSerializer.SerializeToNode({ error with EventTime = NodaTime.Instant.MinValue }, Constants.JsonSerializerOptions)
        }

    /// Read through B before observing history so that the server, not the test client, selects the partition.
    let snapshotAsync (actor: Grace.Actors.Interfaces.IValidationSetActor) (repository: string) (id: Guid) =
        task {
            let parameters = ValidationSetIntegrationHelpers.scoped (GetValidationSetParameters()) repository
            parameters.ValidationSetId <- string id

            match! Grace.SDK.ValidationSet.Get parameters with
            | Error _ -> return failwith "The owning Repository could not read its ValidationSet."
            | Ok response ->
                let dto = response.ReturnValue
                Assert.That(dto.RepositoryId, Is.EqualTo(Guid.Parse repository))
                Assert.That(dto.ValidationSetId, Is.EqualTo id)
                let! events = actor.GetEvents(generateCorrelationId ())
                Assert.That(events.Count, Is.EqualTo 1)
                return serialize (dto, Seq.toArray events)
        }

    /// Compare each route before creation, while B is loaded and after B has left the activation directory.
    let exerciseAsync () =
        task {
            let! host = AspireTestHost.startAsync testUserId
            Assert.That(Client.BaseAddress.IsLoopback, Is.True)
            Assert.That(Uri(host.GraceServerBaseAddress), Is.EqualTo Client.BaseAddress)
            Assert.That(Uri(graceServerBaseAddress), Is.EqualTo Client.BaseAddress)
            use cosmos = AspireTestHost.createCosmosClient host
            Assert.That(cosmos.Endpoint.IsLoopback, Is.True)
            let container = cosmos.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)
            let! a = BranchServerTestHelpers.createRepositoryAsync "ValidationCaller"
            let! b = BranchServerTestHelpers.createRepositoryAsync "ValidationOwner"
            let! branchA = BranchServerTestHelpers.stagingBranchId a
            let! branchB = BranchServerTestHelpers.stagingBranchId b
            let! useA = callerAsync a "RepositoryContributor"
            let! useB = callerAsync b "RepositoryReader"

            do!
                AspireTestHost.OrleansClient.withClientAsync host (fun client ->
                    task {
                        let management = client.GetGrain<IManagementGrain>(0L)

                        for route in [ "get"; "update"; "delete" ] do
                            let id = Guid.NewGuid()
                            let actor = client.GetGrain<Grace.Actors.Interfaces.IValidationSetActor>(id)
                            let grainId = actor.GetGrainId()
                            let correlation = generateCorrelationId ()
                            /// Send a new request on each activation with the same correlation and parameters.
                            let missing () = missingAsync route a branchA (string id) correlation
                            useA ()
                            let! baseline = missing ()
                            do! waitUntilIdleAsync management grainId
                            let create = ValidationSetIntegrationHelpers.createParameters b (string id) branchB "original"
                            let! _ = ValidationSetIntegrationHelpers.postOkBodyAsync "/validation-set/create" create
                            useB ()
                            let! original = snapshotAsync actor b id

                            for cold in [ false; true ] do
                                if cold then
                                    do! actor.AsReference<IGrainManagementExtension>().DeactivateOnIdle()
                                    do! waitUntilIdleAsync management grainId
                                else
                                    let! active = management.GetDetailedGrainStatistics()
                                    Assert.That(active |> Array.exists (fun row -> row.GrainId = grainId), Is.True)

                                useA ()
                                let! actual = missing ()
                                Assert.That(Nodes.JsonNode.DeepEquals(baseline, actual), Is.True, $"{route} cold={cold}")

                                if cold then
                                    do! waitUntilIdleAsync management grainId

                                useB ()
                                let! current = snapshotAsync actor b id
                                Assert.That(current, Is.EqualTo original)
                                let! inA = containsAsync container a id
                                let! inB = containsAsync container b id
                                Assert.That(inA, Is.False)
                                Assert.That(inB, Is.True)
                    }
                    :> Task)
        }

/// Covers validation set route scenarios.
[<NonParallelizable>]
type ValidationSetRouteIntegrationTests() =

    /// Pin SDK requests to the local fixture and restore the process settings even when an assertion fails.
    [<Test>]
    member _.ValidationSetOwnershipSurvivesWarmAndColdRequests() =
        task {
            let key = Constants.EnvironmentVariables.GraceServerUri
            let previous = Environment.GetEnvironmentVariable key

            try
                Environment.SetEnvironmentVariable(key, graceServerBaseAddress)
                do! ValidationSetOwnership.exerciseAsync ()
            finally
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.SetEnvironmentVariable(key, previous)
        }

    /// A refused delete must leave the Repository readable by both ValidationSet consumers.
    [<Test>]
    member _.UnknownValidationSetDeleteLeavesRepositoryAndRequiredValidationsReadable() =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "ValidationSetRefusal"
            let! branchId = BranchServerTestHelpers.stagingBranchId repositoryId
            let unknownId = Guid.NewGuid()
            let delete = ValidationSetIntegrationHelpers.scoped (DeleteValidationSetParameters()) repositoryId
            delete.ValidationSetId <- string unknownId
            delete.Force <- true
            delete.DeleteReason <- "Unknown ValidationSet"

            use! response = ValidationSetIntegrationHelpers.postAsync "/validation-set/delete" (createJsonContent delete)
            let expectedError = ValidationSetError.getErrorMessage ValidationSetError.ValidationSetDoesNotExist
            do! BranchServerTestHelpers.assertBadRequestGraceError expectedError response

            // A different ID leaves any record written by the refused delete visible to the Repository query.
            let setId = Guid.NewGuid()
            let create = ValidationSetIntegrationHelpers.createParameters repositoryId (string setId) branchId "after-refusal"
            let! _ = ValidationSetIntegrationHelpers.postOkBodyAsync "/validation-set/create" create

            let repository = Guid.Parse repositoryId
            let branch = Guid.Parse branchId
            let matches = Grace.Actors.Services.matchesValidationSet repository
            let! host = AspireTestHost.startAsync testUserId
            use cosmos = AspireTestHost.createCosmosClient host
            let container = cosmos.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)

            do!
                AspireTestHost.OrleansClient.withClientAsync host (fun client ->
                    task {
                        /// Resolve every projected ID before filtering, including any missing or malformed state.
                        let load (id: Guid) =
                            let actor = client.GetGrain<Grace.Actors.Interfaces.IValidationSetActor>(id)
                            actor.Get(generateCorrelationId ())

                        /// Use the hosted clients because the test process does not own the silo's storage context.
                        let scan fold =
                            task {
                                let query = Grace.Actors.Services.validationSetQuery repository
                                use iterator = container.GetItemQueryIterator<Grace.Actors.Services.ActorIdValue>(query)

                                /// Read a complete page through the same state checks used by PromotionSet Apply.
                                let read () =
                                    task {
                                        let! page = iterator.ReadNextAsync()
                                        let! rows = Grace.Actors.Services.loadValidationPage matches load page.Resource
                                        Assert.That(rows |> List.map (fun row -> row.ValidationSetId), Does.Not.Contain(unknownId))
                                        return rows
                                    }

                                return! Grace.Actors.Services.foldValidationPages (fun () -> iterator.HasMoreResults) read fold []
                            }

                        let! listed = scan (Grace.Actors.Services.collectValidationSets (fun _ -> true))

                        Assert.That(listed |> List.map (fun dto -> dto.ValidationSetId), Is.EqualTo([ setId ]))

                        let! required = scan (Grace.Actors.Services.collectRequirements branch)

                        let actual = required |> List.map (fun (_, id, validation) -> id, validation)

                        Assert.That(actual, Is.EqualTo([ setId, create.Validations.Head ]))
                    }
                    :> Task)
        }

    /// Checks that actor reads preserve rules, requirements and logical deletion.
    [<Test>]
    member _.ValidationSetPreservesRulesRequirementsAndDeleteState() =
        task {
            let repositoryId = repositoryIds[0]
            let targetBranchId = repositoryDefaultBranchIds[0]
            let validationSetId = Guid.NewGuid().ToString()

            let expected = ValidationSetIntegrationHelpers.createParameters repositoryId validationSetId targetBranchId "hosted-proof"
            let! createBody = ValidationSetIntegrationHelpers.postOkBodyAsync "/validation-set/create" expected

            Assert.That(createBody, Does.Contain("Validation set command succeeded."))

            let query = Grace.Actors.Services.validationSetQuery (Guid.Parse repositoryId)
            do! ValidationQueryChecks.requireGrainAsync query (Guid.Parse validationSetId)

            let! created = ValidationSetIntegrationHelpers.getAsync repositoryId validationSetId
            Assert.That(Grace.Actors.Services.matchesValidationSet (Guid.Parse repositoryId) (Guid.Parse validationSetId) created, Is.True)
            Assert.That(created.ValidationSetId, Is.EqualTo(Guid.Parse validationSetId))
            Assert.That(created.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
            Assert.That(created.TargetBranchId, Is.EqualTo(Guid.Parse targetBranchId))
            Assert.That(created.Rules, Is.EqualTo(expected.Rules))
            Assert.That(created.Validations, Is.EqualTo(expected.Validations))
            Assert.That(created.DeletedAt.IsNone, Is.True)
            Assert.That(created.DeleteReason, Is.Empty)

            let requirements = Grace.Actors.Services.collectRequirements (Guid.Parse targetBranchId) [] [ created ]
            Assert.That(requirements |> List.map (fun (_, _, v) -> v), Is.EqualTo(expected.Validations))
            let notifications = Grace.Actors.Services.collectValidationSets (fun dto -> dto.Rules = expected.Rules) [] [ created ]
            Assert.That(notifications, Is.EqualTo([ created ]))

            let update = ValidationSetIntegrationHelpers.updateParameters repositoryId validationSetId targetBranchId "hosted-proof-updated"
            let! _ = ValidationSetIntegrationHelpers.postOkBodyAsync "/validation-set/update" update
            let! updated = ValidationSetIntegrationHelpers.getAsync repositoryId validationSetId
            Assert.That(updated.Rules, Is.EqualTo(update.Rules))
            Assert.That(updated.Validations, Is.EqualTo(update.Validations))

            // Cross the Orleans wire as well as the route's in-silo copy boundary.
            let! host = AspireTestHost.startAsync testUserId

            do!
                AspireTestHost.OrleansClient.withClientAsync host (fun client ->
                    task {
                        let actor = client.GetGrain<Grace.Actors.Interfaces.IValidationSetActor>(Guid.Parse validationSetId)
                        let! current = actor.Get(generateCorrelationId ())
                        Assert.That(current, Is.EqualTo(Some updated))
                    }
                    :> Task)

            let! deleteBody = ValidationSetIntegrationHelpers.deleteAsync repositoryId validationSetId
            Assert.That(deleteBody, Does.Contain("Validation set command succeeded."))
            Assert.That(deleteBody, Does.Contain(validationSetId))

            let! deleted = ValidationSetIntegrationHelpers.getAsync repositoryId validationSetId
            Assert.That(deleted.ValidationSetId, Is.EqualTo(created.ValidationSetId))
            Assert.That(deleted.TargetBranchId, Is.EqualTo(created.TargetBranchId))
            Assert.That(deleted.Rules, Is.EqualTo(update.Rules))
            Assert.That(deleted.Validations, Is.EqualTo(update.Validations))
            Assert.That(deleted.DeletedAt.IsSome, Is.True)
            Assert.That(deleted.DeleteReason, Is.EqualTo("validation-set hosted proof cleanup"))
        }
