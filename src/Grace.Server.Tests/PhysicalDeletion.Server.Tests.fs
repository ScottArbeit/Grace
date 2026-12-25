namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Actors.Interfaces
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Microsoft.Azure.Cosmos
open NUnit.Framework
open Orleans
open Orleans.Core.Internal
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks

/// One kind of resource that has public delete and undelete routes, with what a test needs to drive and inspect it.
type internal DeletableResource =
    {
        /// The route prefix, such as "owner".
        Kind: string
        /// The Orleans storage state name of its event record.
        StateName: string
        /// The field of its Created event that holds its ID.
        CreatedIdField: string
        /// The property of its DTO that holds its ID.
        DtoIdField: string
        /// The actor name its physical-deletion reminder carries.
        ActorName: string
        /// Creates a new resource and returns its ID.
        Create: unit -> Task<string>
        /// Builds the delete parameters for the resource.
        DeleteParameters: string -> obj
        /// Builds the undelete parameters for the resource.
        UndeleteParameters: string -> obj
        /// Builds the get parameters for the resource.
        GetParameters: string -> obj
        /// Asks the resource's grain to deactivate, so the next request loads it from storage.
        Deactivate: IClusterClient -> string -> Task
    }

/// Proves #1162: a physical-deletion reminder erases an owner, organization, or repository only while the deletion
/// that scheduled it is still the current one. Each test delivers the reminder the delete really scheduled, through a
/// real Orleans client and the Reminder actor's own entry point, instead of waiting out the retention period. Also proves
/// #1155: once a repository is erased, a server whose cache still lists it answers like a missing repository.
[<NonParallelizable>]
type PhysicalDeletionAspireTests() =

    /// Sends a JSON POST with an explicit correlation ID, so the test knows the ID the delete's events and reminder carry.
    let postAsAsync (client: HttpClient) (path: string) (parameters: obj) (correlationId: string) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, path)
            request.Content <- createJsonContent parameters
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            use! response = client.SendAsync request
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Send the request as the creator.
    let postAsync path parameters correlationId = postAsAsync Client path parameters correlationId

    /// Posts and requires 200, and returns the correlation ID the request used.
    let postOkAsync (path: string) (setCorrelationId: string -> obj) =
        task {
            let correlationId = generateCorrelationId ()
            let! status, body = postAsync path (setCorrelationId correlationId) correlationId
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{path}: {body}")
            return correlationId
        }

    /// Marks a grain's activation for deactivation; Orleans delivers the next call to a new activation.
    let deactivate (grain: Runtime.IAddressable) =
        grain
            .AsReference<IGrainManagementExtension>()
            .DeactivateOnIdle()
            .AsTask()

    /// Sets the repository's logical-delete days.
    let setLogicalDeleteDaysAsync (repositoryId: string) (days: float32) =
        task {
            let parameters =
                dict [ "OwnerId", box ownerId
                       "OrganizationId", box organizationId
                       "RepositoryId", box repositoryId
                       "LogicalDeleteDays", box days
                       "CorrelationId", box (generateCorrelationId ()) ]

            use! response = Client.PostAsync("/repository/setLogicalDeleteDays", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, $"Setting the repository's logical-delete days to {days} failed.")
        }

    /// Sets the repository's logical-delete days to 0: a committed deletion's reminder erases only after the deletion's
    /// recorded recovery deadline, and these tests deliver that reminder right away (#1220).
    let setNoRecoveryPeriodAsync (repositoryId: string) = setLogicalDeleteDaysAsync repositoryId 0.0f

    let owner =
        {
            Kind = "owner"
            StateName = StateName.Owner
            CreatedIdField = "ownerId"
            DtoIdField = "OwnerId"
            ActorName = ActorName.Owner
            Create =
                fun () ->
                    task {
                        let id = $"{Guid.NewGuid()}"

                        let! _ =
                            postOkAsync "/owner/create" (fun correlationId ->
                                let parameters = Parameters.Owner.CreateOwnerParameters()
                                parameters.OwnerId <- id
                                parameters.OwnerName <- $"DeletionOwner{Guid.NewGuid():N}"
                                parameters.CorrelationId <- correlationId
                                parameters)

                        return id
                    }
            DeleteParameters =
                fun id ->
                    let parameters = Parameters.Owner.DeleteOwnerParameters()
                    parameters.OwnerId <- id
                    parameters.Force <- true
                    parameters.DeleteReason <- "#1162 physical-deletion test"
                    parameters
            UndeleteParameters =
                fun id ->
                    let parameters = Parameters.Owner.UndeleteOwnerParameters()
                    parameters.OwnerId <- id
                    parameters
            GetParameters =
                fun id ->
                    let parameters = Parameters.Owner.GetOwnerParameters()
                    parameters.OwnerId <- id
                    parameters
            Deactivate = fun client id -> deactivate (client.GetGrain<IOwnerActor>(Guid.Parse id))
        }

    let organization =
        {
            Kind = "organization"
            StateName = StateName.Organization
            CreatedIdField = "organizationId"
            DtoIdField = "OrganizationId"
            ActorName = ActorName.Organization
            Create =
                fun () ->
                    task {
                        let id = $"{Guid.NewGuid()}"

                        let! _ =
                            postOkAsync "/organization/create" (fun correlationId ->
                                let parameters = Parameters.Organization.CreateOrganizationParameters()
                                parameters.OwnerId <- ownerId
                                parameters.OrganizationId <- id
                                parameters.OrganizationName <- $"DeletionOrganization{Guid.NewGuid():N}"
                                parameters.CorrelationId <- correlationId
                                parameters)

                        return id
                    }
            DeleteParameters =
                fun id ->
                    let parameters = Parameters.Organization.DeleteOrganizationParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- id
                    parameters.Force <- true
                    parameters.DeleteReason <- "#1162 physical-deletion test"
                    parameters
            UndeleteParameters =
                fun id ->
                    let parameters = Parameters.Organization.UndeleteOrganizationParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- id
                    parameters
            GetParameters =
                fun id ->
                    let parameters = Parameters.Organization.GetOrganizationParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- id
                    parameters
            Deactivate = fun client id -> deactivate (client.GetGrain<IOrganizationActor>(Guid.Parse id))
        }

    let repository =
        {
            Kind = "repository"
            StateName = StateName.Repository
            CreatedIdField = "repositoryId"
            DtoIdField = "RepositoryId"
            ActorName = ActorName.Repository
            Create =
                fun () ->
                    task {
                        let id = $"{Guid.NewGuid()}"

                        let! _ =
                            postOkAsync "/repository/create" (fun correlationId ->
                                let parameters = Parameters.Repository.CreateRepositoryParameters()
                                parameters.OwnerId <- ownerId
                                parameters.OrganizationId <- organizationId
                                parameters.RepositoryId <- id
                                parameters.RepositoryName <- $"deletion-{Guid.NewGuid():N}"
                                parameters.CorrelationId <- correlationId
                                parameters)

                        return id
                    }
            DeleteParameters =
                fun id ->
                    let parameters = Parameters.Repository.DeleteRepositoryParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- id
                    parameters.Force <- true
                    parameters.DeleteReason <- "#1162 physical-deletion test"
                    parameters
            UndeleteParameters =
                fun id ->
                    let parameters = Parameters.Repository.UndeleteRepositoryParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- id
                    parameters
            GetParameters =
                fun id ->
                    let parameters = Parameters.Repository.GetRepositoryParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- id
                    parameters
            Deactivate = fun client id -> deactivate (client.GetGrain<IRepositoryActor>(Guid.Parse id))
        }

    let resourceOf kind =
        match kind with
        | "owner" -> owner
        | "organization" -> organization
        | "repository" -> repository
        | other -> failwith $"Unknown resource kind {other}."

    /// Runs `work`, which deletes a resource and delivers that delete's Reminder itself. For a repository, it first sets
    /// no recovery period, and holds the reminder service's lock throughout, so the delivered Reminder is past its
    /// recorded deadline and the host's ReminderService can't deliver it first (#1220). Other resources run `work` as is.
    let deliverOwnReminderAsync (state: TestHostState) (resource: DeletableResource) (id: string) (work: unit -> Task) =
        if resource.Kind = repository.Kind then
            HostedGrainProbes.withReminderServicePausedAsync state (fun () ->
                task {
                    do! setNoRecoveryPeriodAsync id
                    do! work ()
                })
            :> Task
        else
            work ()

    /// Sets the correlation ID on a parameters object built by the resource.
    let withCorrelationId (parameters: obj) (correlationId: string) =
        (parameters :?> Parameters.Common.CommonParameters).CorrelationId <- correlationId
        parameters

    /// Logically deletes the resource with force, and returns the delete's correlation ID.
    let deleteAsync (resource: DeletableResource) id = postOkAsync $"/{resource.Kind}/delete" (withCorrelationId (resource.DeleteParameters id))

    /// Undeletes the resource.
    let undeleteAsync (resource: DeletableResource) id =
        task {
            let! _ = postOkAsync $"/{resource.Kind}/undelete" (withCorrelationId (resource.UndeleteParameters id))
            return ()
        }

    /// Read the actor directly because HTTP get rejects deleted resources. Check identity on every read.
    let readDeletionAsync (client: IClusterClient) kind (expectedId: Guid) (stage: string) =
        task {
            let correlationId = generateCorrelationId ()

            if kind = owner.Kind then
                let! dto =
                    client
                        .GetGrain<IOwnerActor>(expectedId)
                        .Get(correlationId)

                Assert.That(dto.OwnerId, Is.EqualTo expectedId, $"Owner ID {stage}")
                return dto.DeletedAt
            else
                let! dto =
                    client
                        .GetGrain<IOrganizationActor>(expectedId)
                        .Get(correlationId)

                Assert.That(dto.OrganizationId, Is.EqualTo expectedId, $"Organization ID {stage}")
                Assert.That(dto.OwnerId, Is.EqualTo(Guid.Parse ownerId), $"Organization's owner {stage}")
                return dto.DeletedAt
        }

    /// Runs a Cosmos query that returns one value per matching document.
    let queryAsync (state: TestHostState) (query: QueryDefinition) : Task<'T list> =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            use iterator = container.GetItemQueryIterator<'T>(query)
            let values = ResizeArray<'T>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                values.AddRange page

            return List.ofSeq values
        }

    /// Counts the events in each stored record of the resource. A cleared record has no events, so it isn't listed.
    let eventCountsAsync (state: TestHostState) (resource: DeletableResource) (id: string) =
        QueryDefinition(
            $"SELECT VALUE ARRAY_LENGTH(c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.{resource.CreatedIdField} = @id"
        )
            .WithParameter("@grainType", resource.StateName)
            .WithParameter("@id", id)
        |> fun query -> (queryAsync state query: Task<int list>)

    /// Finds the physical-deletion reminder the delete with `deleteCorrelationId` scheduled.
    let findReminderAsync (state: TestHostState) (resource: DeletableResource) (deleteCorrelationId: string) =
        task {
            let! reminderIds =
                QueryDefinition(
                    "SELECT VALUE c.State.Reminder.ReminderId FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ActorName = @actorName AND c.State.Reminder.CorrelationId = @correlationId"
                )
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@actorName", resource.ActorName)
                    .WithParameter("@correlationId", deleteCorrelationId)
                |> fun query -> (queryAsync state query: Task<string list>)

            Assert.That(reminderIds, Has.Length.EqualTo 1, $"The {resource.Kind} delete schedules exactly one physical-deletion reminder.")
            return Guid.Parse reminderIds.Head
        }

    /// Delivers a reminder through the Reminder actor's entry point, the way the reminder service does when it's due.
    let deliverReminderAsync (state: TestHostState) (reminderId: Guid) =
        AspireTestHost.OrleansClient.withClientAsync state (fun client ->
            task {
                let! result =
                    client
                        .GetGrain<IReminderActor>(reminderId)
                        .Remind(generateCorrelationId ())

                match result with
                | Ok () -> ()
                | Error error -> Assert.Fail($"Delivering reminder {reminderId} failed: {error}")
            })

    /// Deactivates the resource's grain, so what the test reads next is what storage holds.
    let reloadAsync (state: TestHostState) (resource: DeletableResource) (id: string) =
        AspireTestHost.OrleansClient.withClientAsync state (fun client -> resource.Deactivate client id)

    /// Requires the resource's stored record to still hold exactly `expected` events.
    let assertKeptAsync state resource id (expected: int list) situation =
        task {
            do! reloadAsync state resource id
            let! after = eventCountsAsync state resource id
            Assert.That(after, Is.EqualTo expected, $"{resource.Kind}: {situation}")
        }

    /// Requires the resource's stored record to be gone.
    let assertErasedAsync state resource id situation =
        task {
            do! reloadAsync state resource id
            let! after = eventCountsAsync state resource id
            Assert.That(after, Is.Empty, $"{resource.Kind}: {situation}")
        }

    /// Reads the resource through its `/get` route and requires the same resource, not deleted.
    let assertReadsUndeletedAsync (resource: DeletableResource) (id: string) =
        task {
            let correlationId = generateCorrelationId ()
            let! status, body = postAsync $"/{resource.Kind}/get" (withCorrelationId (resource.GetParameters id) correlationId) correlationId
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{resource.Kind}: creator could not read the active resource. Body: {body}")
            use document = JsonDocument.Parse body
            let dto = document.RootElement.GetProperty("ReturnValue")

            Assert.That(dto.GetProperty(resource.DtoIdField).GetString(), Is.EqualTo(id).IgnoreCase, $"{resource.Kind}: the same resource. Body: {body}")

            match dto.TryGetProperty("DeletedAt") with
            | true, deletedAt -> Assert.That(deletedAt.ValueKind, Is.EqualTo JsonValueKind.Null, $"{resource.Kind}: still undeleted. Body: {body}")
            | _ -> ()
        }

    /// Writes one line naming the checks a case passed. Each test calls it as its last statement, so it is written
    /// only when every assertion before it held; Validate's console otherwise lists only failed and skipped tests. Like
    /// AspireTestHost's logProgress, it also writes to standard error, which the default console logger shows for a
    /// passing test.
    let writeReceipt (scenario: string) (kind: string) (checks: string) =
        let receipt = $"Grace.Server.Tests progress: #1162 receipt {scenario} {kind}: {checks}"
        TestContext.Progress.WriteLine(receipt)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(receipt)
        Console.Error.Flush()

    /// Creates a repository with the given ID and name in the given organization, and requires 200.
    let createRepositoryAsync (organization: string) (repositoryId: string) (repositoryName: string) =
        task {
            let! _ =
                postOkAsync "/repository/create" (fun correlationId ->
                    let parameters = Parameters.Repository.CreateRepositoryParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organization
                    parameters.RepositoryId <- repositoryId
                    parameters.RepositoryName <- repositoryName
                    parameters.CorrelationId <- correlationId
                    parameters)

            return ()
        }

    /// Calls `POST /repository/get` naming the organization and either the repository's ID or, when `repositoryId` is
    /// empty, its name.
    let getRepositoryAsync (organization: string) (repositoryId: string) (repositoryName: string) (correlationId: string) =
        let parameters = Parameters.Repository.GetRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organization
        parameters.RepositoryId <- repositoryId
        parameters.RepositoryName <- repositoryName
        parameters.CorrelationId <- correlationId
        postAsync "/repository/get" parameters correlationId

    /// Requires a `POST /repository/get` answer of 200 with the repository `repositoryId` recorded under the test owner
    /// and `organization`, the scope the same caller asked for.
    let assertRepositoryAnswer (organization: string) (repositoryId: string) (status: HttpStatusCode, body: string) (situation: string) =
        Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{situation}. Body: {body}")
        use document = JsonDocument.Parse body
        let repository = document.RootElement.GetProperty("ReturnValue")
        Assert.That(repository.GetProperty("RepositoryId").GetString(), Is.EqualTo(repositoryId).IgnoreCase, $"{situation}. Body: {body}")
        Assert.That(repository.GetProperty("OwnerId").GetString(), Is.EqualTo(ownerId).IgnoreCase, $"{situation}. Body: {body}")

        Assert.That(
            repository
                .GetProperty("OrganizationId")
                .GetString(),
            Is.EqualTo(organization).IgnoreCase,
            $"{situation}. Body: {body}"
        )

    /// Removes the time an answer was written and replaces `named` (an ID or name the request sent) with a
    /// placeholder, so two answers to requests that differ only in that value can be compared.
    let normalize (named: string) (body: string) =
        let node = Nodes.JsonNode.Parse body

        match node with
        | :? Nodes.JsonObject as answer ->
            [ "EventTime"; "eventTime" ]
            |> List.iter (fun name -> answer.Remove name |> ignore)
        | _ -> ()

        node
            .ToJsonString()
            .Replace(named, "<named>", StringComparison.OrdinalIgnoreCase)

    /// Sends `get` for `gone` and then for `missing` (an ID or name no repository has) with the same correlation ID,
    /// and requires the same status and body for both: the missing-repository answer, which ValidateIds gives as 404.
    let assertAnswersLikeMissingAsync (get: string -> string -> Task<HttpStatusCode * string>) (gone: string) (missing: string) (situation: string) =
        task {
            let correlationId = generateCorrelationId ()
            let! goneStatus, goneBody = get gone correlationId
            let! missingStatus, missingBody = get missing correlationId

            TestContext.Progress.WriteLine($"#1155 {situation}: erased repository -> {int goneStatus} {goneBody}")
            TestContext.Progress.WriteLine($"#1155 {situation}: missing repository -> {int missingStatus} {missingBody}")

            Assert.That(missingStatus, Is.EqualTo HttpStatusCode.NotFound, $"{situation}: a missing repository's answer. Body: {missingBody}")
            Assert.That(goneStatus, Is.EqualTo missingStatus, $"{situation}: status. Erased-repository body: {goneBody}")
            Assert.That(normalize gone goneBody, Is.EqualTo(normalize missing missingBody), $"{situation}: body.")
        }

    /// Logically deletes the repository with force, then delivers the physical-deletion reminder that delete scheduled,
    /// and requires its stored record to be gone. Requests in between pass ValidateIds on the server's cache.
    let eraseRepositoryAsync (state: TestHostState) (repositoryId: string) =
        deliverOwnReminderAsync state repository repositoryId (fun () ->
            task {
                let! deleteCorrelationId = deleteAsync repository repositoryId
                let! reminderId = findReminderAsync state repository deleteCorrelationId
                do! deliverReminderAsync state reminderId
                let! after = eventCountsAsync state repository repositoryId
                Assert.That(after, Is.Empty, "The reminder erased the repository's record.")
            })

    /// Requires a by-name `POST /repository/get` answer of 200 with `repositoryId` and the current name `currentName`.
    let assertRepositoryNamed (organization: string) (repositoryId: string) (currentName: string) (answer: HttpStatusCode * string) (situation: string) =
        assertRepositoryAnswer organization repositoryId answer situation
        use document = JsonDocument.Parse(snd answer)

        Assert.That(
            document
                .RootElement
                .GetProperty("ReturnValue")
                .GetProperty("RepositoryName")
                .GetString(),
            Is.EqualTo currentName,
            $"{situation}. Body: {snd answer}"
        )

    /// A failed initial branch step: the repository ID's initial branch survives physical deletion, recorded under the
    /// erased repository's organization.
    let initialBranchExists =
        [
            Validation.Errors.RepositoryError.getErrorMessage Validation.Errors.RepositoryError.FailedCreatingInitialBranch
            Validation.Errors.BranchError.getErrorMessage Validation.Errors.BranchError.BranchAlreadyExists
        ]

    /// Counts the events in each stored Repository record whose Created event has this ID, owner, organization, and
    /// name. Reads storage directly, so it doesn't depend on what `POST /repository/get` answers.
    let createdRecordEventCountsAsync (state: TestHostState) (organization: string) (repositoryId: string) (repositoryName: string) =
        QueryDefinition(
            "SELECT VALUE ARRAY_LENGTH(c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.repositoryId = @repositoryId AND LOWER(c.State[0].Event.created.ownerId) = @ownerId AND LOWER(c.State[0].Event.created.organizationId) = @organizationId AND c.State[0].Event.created.repositoryName = @repositoryName"
        )
            .WithParameter("@grainType", repository.StateName)
            .WithParameter("@repositoryId", repositoryId)
            .WithParameter("@ownerId", ownerId.ToLowerInvariant())
            .WithParameter("@organizationId", organization.ToLowerInvariant())
            .WithParameter("@repositoryName", repositoryName)
        |> fun query -> (queryAsync state query: Task<int list>)

    /// Calls `POST /repository/create` with the given ID and name in the given organization, and returns its answer.
    let tryCreateRepositoryAsync (organization: string) (repositoryId: string) (repositoryName: string) =
        let correlationId = generateCorrelationId ()
        let parameters = Parameters.Repository.CreateRepositoryParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organization
        parameters.RepositoryId <- repositoryId
        parameters.RepositoryName <- repositoryName
        parameters.CorrelationId <- correlationId
        postAsync "/repository/create" parameters correlationId

    /// Partial initialization: reusing an erased repository's ID through `POST /repository/create` answers 400 at an
    /// initialization step after the Repository grain has already persisted its Created event, which nothing rolls
    /// back. Requires that failure, naming the failed step, and requires storage to hold exactly one record for the new
    /// repository whose only event is that Created event, so later reads exercise the record it left.
    let createRepositoryPartiallyAsync (state: TestHostState) (organization: string) (repositoryId: string) (repositoryName: string) (failedStep: string list) =
        task {
            let! status, body = tryCreateRepositoryAsync organization repositoryId repositoryName

            Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, $"Partial initialization: the reusing create fails. Body: {body}")

            failedStep
            |> List.iter (fun message -> Assert.That(body, Does.Contain message, $"Partial initialization: the failed step. Body: {body}"))

            let! created = createdRecordEventCountsAsync state organization repositoryId repositoryName

            Assert.That(
                created,
                Is.EqualTo [ 1 ],
                "Partial initialization: storage holds the new repository's Created event, and nothing else, despite the 400."
            )
        }

    /// Reuses an erased repository's ID through `POST /repository/create` and requires neither answer. #1219 decides
    /// that Grace refuses this create until permanent deletion has removed everything the erased repository left; until
    /// then the answer depends on what was left. Requires only that storage holds exactly one record whose Created event
    /// names the new repository, so later reads exercise the record the create left.
    let reuseRepositoryIdAsync (state: TestHostState) (organization: string) (repositoryId: string) (repositoryName: string) =
        task {
            let! status, body = tryCreateRepositoryAsync organization repositoryId repositoryName
            TestContext.Progress.WriteLine($"#1155 create reusing an erased repository's ID -> {int status} {body}")

            let! created = createdRecordEventCountsAsync state organization repositoryId repositoryName

            Assert.That(
                List.length created,
                Is.EqualTo 1,
                $"Reused ID: storage holds one record created under the new name. The create answered {int status}: {body}"
            )
        }

    /// Creates a repository named `name`, warms the server's name cache with a by-name read, and erases it. Returns its
    /// ID.
    let createWarmByNameAndEraseAsync (state: TestHostState) (name: string) =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            do! createRepositoryAsync organizationId repositoryId name

            let! warm = getRepositoryAsync organizationId String.Empty name (generateCorrelationId ())
            assertRepositoryNamed organizationId repositoryId name warm "A by-name read before the deletion"

            do! eraseRepositoryAsync state repositoryId
            return repositoryId
        }

    /// Creates a repository named `oldName`, warms the server's name cache with a by-name read, erases it, and reuses
    /// its ID for `newName` in `newOrganization`, which leaves a partially initialized record (see
    /// createRepositoryPartiallyAsync).
    let eraseAndPartiallyReuseIdAsync (state: TestHostState) (oldName: string) (newOrganization: string) (newName: string) (failedStep: string list) =
        task {
            let! repositoryId = createWarmByNameAndEraseAsync state oldName
            do! createRepositoryPartiallyAsync state newOrganization repositoryId newName failedStep
        }

    /// Polls `read` once a second until `isDone` holds or `within` passes, requires it, and returns the last read.
    let pollWithinAsync (within: TimeSpan) (description: string) (read: unit -> Task<'T>) (isDone: 'T -> bool) =
        task {
            let deadline = DateTime.UtcNow.Add within
            let! first = read ()
            let mutable last = first

            while not (isDone last) && DateTime.UtcNow < deadline do
                do! Task.Delay(1000)
                let! next = read ()
                last <- next

            Assert.That(isDone last, Is.True, $"Timed out waiting for {description}.")
            return last
        }

    /// Polls `read` once a second for up to two minutes until `isDone` holds, requires it, and returns the last read.
    let pollAsync (description: string) (read: unit -> Task<'T>) (isDone: 'T -> bool) = pollWithinAsync (TimeSpan.FromMinutes 2.0) description read isDone

    /// The IDs of the stored References created on a branch, deleted or not.
    let referenceIdsOfBranchAsync (state: TestHostState) (branchId: Guid) =
        QueryDefinition(
            "SELECT VALUE c.State[0].Event.created.ReferenceId FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.BranchId = @branchId"
        )
            .WithParameter("@grainType", StateName.Reference)
            .WithParameter("@branchId", $"{branchId}")
        |> fun query -> (queryAsync state query: Task<string list>)

    /// The CorrelationIds of a stored Reference's events, in order.
    let referenceCorrelationsAsync (state: TestHostState) (referenceId: string) =
        task {
            let! rows =
                QueryDefinition(
                    "SELECT VALUE ARRAY(SELECT VALUE e.Metadata.CorrelationId FROM e IN c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.ReferenceId = @id"
                )
                    .WithParameter("@grainType", StateName.Reference)
                    .WithParameter("@id", referenceId)
                |> fun query -> (queryAsync state query: Task<string [] list>)

            Assert.That(rows, Has.Length.EqualTo 1, $"One stored record for Reference {referenceId}.")
            return List.ofArray rows.Head
        }

    /// A Reference's stored reminders that carry the CorrelationId, each as when it was created and when it is due.
    let referenceReminderTimesAsync (state: TestHostState) (referenceId: string) (correlationId: string) =
        task {
            let! rows =
                QueryDefinition(
                    "SELECT VALUE [c.State.Reminder.CreatedAt, c.State.Reminder.ReminderTime] FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ActorId = @actorId AND c.State.Reminder.CorrelationId = @correlationId"
                )
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@actorId", $"referenceactor/{Guid.Parse referenceId:N}")
                    .WithParameter("@correlationId", correlationId)
                |> fun query -> (queryAsync state query: Task<string [] list>)

            return
                rows
                |> List.map (fun row -> DateTimeOffset.Parse(row[0]), DateTimeOffset.Parse(row[1]))
        }

    /// Each stored Reference of the repository on any other branch, as "ReferenceId:event count", sorted.
    let otherReferencesAsync (state: TestHostState) (repositoryId: string) (branchId: Guid) =
        task {
            let! rows =
                QueryDefinition(
                    "SELECT VALUE CONCAT(c.State[0].Event.created.ReferenceId, ':', ToString(ARRAY_LENGTH(c.State))) FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @repositoryId AND c.State[0].Event.created.BranchId != @branchId"
                )
                    .WithParameter("@grainType", StateName.Reference)
                    .WithParameter("@repositoryId", repositoryId)
                    .WithParameter("@branchId", $"{branchId}")
                |> fun query -> (queryAsync state query: Task<string list>)

            return List.sort rows
        }

    /// How many DirectoryVersion records the repository stores.
    let directoryVersionCountAsync (state: TestHostState) (repositoryId: string) =
        task {
            let! counts =
                QueryDefinition("SELECT VALUE COUNT(1) FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @repositoryId")
                    .WithParameter("@grainType", StateName.DirectoryVersion)
                    .WithParameter("@repositoryId", repositoryId)
                |> fun query -> (queryAsync state query: Task<int list>)

            return counts.Head
        }

    /// Peeks every message on a subscription of the run's topic, or on its dead-letter queue, and returns the
    /// MessageIds of the Branch events with the CorrelationId. The Reference events a Branch delete's cascade sends carry
    /// the same CorrelationId, so they are left out.
    let peekCorrelatedAsync (state: TestHostState) (subscription: string) (deadLetter: bool) (correlationId: string) =
        task {
            use client = new Azure.Messaging.ServiceBus.ServiceBusClient(state.ServiceBusConnectionString)

            let options =
                if deadLetter then
                    Azure.Messaging.ServiceBus.ServiceBusReceiverOptions(SubQueue = Azure.Messaging.ServiceBus.SubQueue.DeadLetter)
                else
                    Azure.Messaging.ServiceBus.ServiceBusReceiverOptions()

            let receiver = client.CreateReceiver(state.ServiceBusTopic, subscription, options)
            let found = ResizeArray<string>()
            let mutable more = true

            while more do
                let! batch = receiver.PeekMessagesAsync(250)

                for message in batch do
                    let isBranchEvent =
                        match message.ApplicationProperties.TryGetValue "graceEventType" with
                        | true, eventType -> (string eventType).Contains("BranchEvent")
                        | _ -> false

                    if isBranchEvent
                       && message.CorrelationId = correlationId then
                        found.Add message.MessageId

                more <- batch.Count > 0

            do! receiver.DisposeAsync()
            return List.ofSeq found
        }

    /// The RetentionStartsAt property each Branch event with the CorrelationId carries on a subscription of the run's
    /// topic, or None where it carries none (#1405, decision 13A).
    let peekRetentionStartsAsync (state: TestHostState) (subscription: string) (correlationId: string) =
        task {
            use client = new Azure.Messaging.ServiceBus.ServiceBusClient(state.ServiceBusConnectionString)
            let receiver = client.CreateReceiver(state.ServiceBusTopic, subscription)
            let found = ResizeArray<string option>()
            let mutable more = true

            while more do
                let! batch = receiver.PeekMessagesAsync(250)

                for message in batch do
                    match message.ApplicationProperties.TryGetValue "graceEventType" with
                    | true, eventType when
                        (string eventType).Contains("BranchEvent")
                        && message.CorrelationId = correlationId
                        ->
                        let property =
                            Text.RegularExpressions.Regex.Match(
                                message.Body.ToString(),
                                $"\"{Grace.Actors.Types.ReferenceCascade.RetentionStartsAt}\"\s*:\s*\"([^\"]+)\""
                            )

                        found.Add(if property.Success then Some property.Groups[1].Value else None)
                    | _ -> ()

                more <- batch.Count > 0

            do! receiver.DisposeAsync()
            return List.ofSeq found
        }

    /// Sets the status of the server's subscription on the run's topic. ReceiveDisabled holds its messages: the topic
    /// still delivers to it, and the running subscriber can't receive them.
    let setServerSubscriptionStatusAsync (state: TestHostState) (status: Azure.Messaging.ServiceBus.Administration.EntityStatus) =
        task {
            let admin = Azure.Messaging.ServiceBus.Administration.ServiceBusAdministrationClient(state.ServiceBusConnectionString)
            let! current = admin.GetSubscriptionAsync(state.ServiceBusTopic, state.ServiceBusServerSubscription)
            let properties = current.Value
            properties.Status <- status
            let! _ = admin.UpdateSubscriptionAsync(properties)
            ()
        }

    /// Delivers a reminder through the Reminder actor's entry point and returns its answer: the reminder service deletes
    /// a reminder answered Ok and keeps one answered with an error for its next pass.
    let remindAsync (state: TestHostState) (reminderId: Guid) =
        task {
            let answer = ref (Error "not delivered")

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let! result =
                            client
                                .GetGrain<IReminderActor>(reminderId)
                                .Remind(generateCorrelationId ())

                        answer.Value <-
                            result
                            |> Result.mapError (fun error -> error.Error)
                    })

            return answer.Value
        }

    /// A branch's stored events, read through a fresh activation.
    let branchEventsAsync (state: TestHostState) (repositoryId: string) (branchId: Guid) =
        task {
            let events = ref List.empty<Grace.Types.Branch.BranchEvent>

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let grain = client.GetGrain<IBranchActor>(branchId)
                        do! deactivate grain
                        Runtime.RequestContext.Set(nameof Grace.Types.Common.RepositoryId, Guid.Parse repositoryId)
                        let! stored = grain.GetEvents(generateCorrelationId ())
                        events.Value <- List.ofSeq stored
                    })

            return events.Value
        }

    /// Undeletes a branch with the existing BranchCommand.Undelete through an Orleans client, and returns its
    /// CorrelationId.
    let undeleteBranchAsync (state: TestHostState) (repositoryId: string) (branchId: Guid) =
        task {
            let correlationId = generateCorrelationId ()

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let metadata = Grace.Types.Common.EventMetadata.New correlationId testUserId
                        metadata.Properties[ "RepositoryId" ] <- repositoryId
                        Runtime.RequestContext.Set(nameof Grace.Types.Common.RepositoryId, Guid.Parse repositoryId)

                        let! result = client.GetGrain<IBranchActor>(branchId).Handle Grace.Types.Branch.BranchCommand.Undelete metadata

                        Assert.That(Result.isOk result, Is.True, $"Branch undelete: {result}")
                    })

            return correlationId
        }

    /// The physical-deletion reminder a Branch delete with the CorrelationId stored.
    let branchReminderAsync (state: TestHostState) (deleteCorrelationId: string) =
        task {
            let! reminderIds =
                QueryDefinition(
                    "SELECT VALUE c.State.Reminder.ReminderId FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ActorName = @actorName AND c.State.Reminder.CorrelationId = @correlationId"
                )
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@actorName", ActorName.Branch)
                    .WithParameter("@correlationId", deleteCorrelationId)
                |> fun query -> (queryAsync state query: Task<string list>)

            Assert.That(reminderIds, Has.Length.EqualTo 1, "The Branch delete stores exactly one physical-deletion reminder.")
            return Guid.Parse reminderIds.Head
        }

    /// Each Reference's stored CorrelationIds, in the order of `referenceIds`.
    let referenceSnapshotAsync (state: TestHostState) (referenceIds: string list) =
        task {
            let snapshot = ResizeArray<string * string list>()

            for referenceId in referenceIds do
                let! correlations = referenceCorrelationsAsync state referenceId
                snapshot.Add((referenceId, correlations))

            return List.ofSeq snapshot
        }

    /// A stored reminder's due time, or None once no record holds it.
    let reminderDueAsync (state: TestHostState) (reminderId: Guid) =
        task {
            let! rows =
                QueryDefinition("SELECT VALUE c.State.Reminder.ReminderTime FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ReminderId = @id")
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@id", $"{reminderId}")
                |> fun query -> (queryAsync state query: Task<string list>)

            return
                rows
                |> List.tryHead
                |> Option.map DateTimeOffset.Parse
        }

    /// The reminder IDs the reminder service's own due query returns now: the 1,000 due reminders stored longest ago.
    let dueReminderIdsAsync (state: TestHostState) =
        QueryDefinition(
            "SELECT TOP @maxCount VALUE c.State.Reminder.ReminderId FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND c.State.Reminder.ReminderTime < GetCurrentDateTime() ORDER BY c._ts ASC"
        )
            .WithParameter("@maxCount", 1000)
            .WithParameter("@grainType", StateName.Reminder)
            .WithParameter("@partitionKey", StateName.Reminder)
        |> fun query -> (queryAsync state query: Task<string list>)

    /// How many refused sends of the event with the CorrelationId the running server process has logged.
    let refusalsAsync (state: TestHostState) (correlationId: string) =
        task {
            let! lines = AspireTestHost.readGraceServerFileLogLinesAsync state

            return
                lines
                |> List.filter (fun line ->
                    line.Contains(Grace.Actors.Services.BranchDeletionSendFault.RefusedMarker)
                    && line.Contains(correlationId))
                |> List.length
        }

    /// Logs one named outcome for Issue #1405 and asserts it.
    let named (name: string) (holds: bool) (detail: string) =
        let verdict = if holds then "PASS" else "FAIL"
        logToTestConsole $"Grace.Server.Tests progress: #1405 ASSERT {name}: {verdict}; {detail}"
        Assert.That(holds, Is.True, $"{name}: {detail}")

    /// Done when (#1155): after a right-organization `POST /repository/get` warms the server's cache and the
    /// repository is physically deleted, the same request gets the same status and body as a repository ID that
    /// doesn't exist, not 200 with an empty repository.
    [<Test>]
    member _.``a physically deleted repository named by ID answers like a missing repository on a warm cache``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = $"{Guid.NewGuid()}"
            do! createRepositoryAsync organizationId repositoryId $"erased-{Guid.NewGuid():N}"

            let! warm = getRepositoryAsync organizationId repositoryId String.Empty (generateCorrelationId ())
            assertRepositoryAnswer organizationId repositoryId warm "A right-organization read before the deletion"

            do! eraseRepositoryAsync state repositoryId

            do!
                assertAnswersLikeMissingAsync
                    (fun id correlationId -> getRepositoryAsync organizationId id String.Empty correlationId)
                    repositoryId
                    $"{Guid.NewGuid()}"
                    "by ID, cache warm"

            writeReceipt
                "erased-repository-by-id"
                "repository"
                "created 200; get 200; deleted 200; reminder erased the record; get answers 404 like a missing ID"
        }

    /// Done when (#1155): the same holds for a request that names the repository by name after a by-name lookup has
    /// cached the name.
    [<Test>]
    member _.``a physically deleted repository named by name answers like a missing repository on a warm cache``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = $"{Guid.NewGuid()}"
            let repositoryName = $"erased-{Guid.NewGuid():N}"
            do! createRepositoryAsync organizationId repositoryId repositoryName

            let! warm = getRepositoryAsync organizationId String.Empty repositoryName (generateCorrelationId ())
            assertRepositoryAnswer organizationId repositoryId warm "A right-organization read by name before the deletion"

            do! eraseRepositoryAsync state repositoryId

            do!
                assertAnswersLikeMissingAsync
                    (fun name correlationId -> getRepositoryAsync organizationId String.Empty name correlationId)
                    repositoryName
                    $"erased-{Guid.NewGuid():N}"
                    "by name, cache warm"

            writeReceipt
                "erased-repository-by-name"
                "repository"
                "created 200; get by name 200; deleted 200; reminder erased the record; get by name answers 404 like a missing name"
        }

    /// Done when (#1155), partial initialization: reusing an erased repository's ID in another organization fails at the
    /// initial branch step but leaves a Created record under that organization. A request for the old organization
    /// can't reach that record through the old repository's cache entry. Whether the left record should answer for its
    /// own organization is a separate question, so this test doesn't require either answer there.
    [<Test>]
    member _.``partial initialization: a record left by reusing an erased repository's ID elsewhere can't answer for the old organization``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let repositoryId = $"{Guid.NewGuid()}"
            do! createRepositoryAsync organizationId repositoryId $"erased-{Guid.NewGuid():N}"

            let! warm = getRepositoryAsync organizationId repositoryId String.Empty (generateCorrelationId ())
            assertRepositoryAnswer organizationId repositoryId warm "A right-organization read before the deletion"

            do! eraseRepositoryAsync state repositoryId

            let! otherOrganizationId = organization.Create()
            do! createRepositoryPartiallyAsync state otherOrganizationId repositoryId $"reused-{Guid.NewGuid():N}" initialBranchExists

            do!
                assertAnswersLikeMissingAsync
                    (fun id correlationId -> getRepositoryAsync organizationId id String.Empty correlationId)
                    repositoryId
                    $"{Guid.NewGuid()}"
                    "partial initialization: old organization, ID reused elsewhere, cache warm"

            writeReceipt
                "partial-initialization-reused-repository-id"
                "repository"
                "created 200; get 200; deleted 200; reminder erased the record; created again in another organization 400 at the initial branch step with its Created event stored; old organization get answers 404 like a missing ID"
        }

    /// Done when (#1155, review): reusing an erased repository's ID under another name in the same organization leaves
    /// a Created record with the new name. The old name answers like a missing name, as a cold lookup would. Whether
    /// that create should succeed is #1219's question, so this test doesn't require either answer from it.
    [<Test>]
    member _.``an erased repository's cached name can't answer for a record left by reusing its ID under another name``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let oldName = $"erased-{Guid.NewGuid():N}"
            let newName = $"reused-{Guid.NewGuid():N}"
            let! repositoryId = createWarmByNameAndEraseAsync state oldName
            do! reuseRepositoryIdAsync state organizationId repositoryId newName

            do!
                assertAnswersLikeMissingAsync
                    (fun name correlationId -> getRepositoryAsync organizationId String.Empty name correlationId)
                    oldName
                    $"erased-{Guid.NewGuid():N}"
                    "old name, ID reused under another name, cache warm"

            writeReceipt
                "reused-id-other-name"
                "repository"
                "created 200; get by name 200; deleted 200; reminder erased the record; created again with the ID under another name, its Created event stored; old name answers 404 like a missing name"
        }

    /// Done when (#1155, review), partial initialization: a by-name answer stays inside the organization the caller
    /// named. Reusing an erased repository's ID and name in another organization fails at the initial branch step but
    /// leaves a Created record there; it doesn't answer for the old organization.
    [<Test>]
    member _.``partial initialization: a record left by reusing a name and ID in another organization can't answer for the old organization``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let name = $"reused-{Guid.NewGuid():N}"
            let! otherOrganizationId = organization.Create()
            do! eraseAndPartiallyReuseIdAsync state name otherOrganizationId name initialBranchExists

            do!
                assertAnswersLikeMissingAsync
                    (fun repositoryName correlationId -> getRepositoryAsync organizationId String.Empty repositoryName correlationId)
                    name
                    $"reused-{Guid.NewGuid():N}"
                    "partial initialization: old organization, name and ID reused elsewhere, cache warm"

            writeReceipt
                "partial-initialization-reused-id-name-other-organization"
                "repository"
                "created 200; get by name 200; deleted 200; reminder erased the record; created again in another organization with the same ID and name 400 at the initial branch step with its Created event stored; old organization get by name answers 404 like a missing name"
        }

    /// Done when (#1155, review): a renamed repository keeps today's by-name access. Its created name still answers,
    /// with its current name in the answer, on a warm cache and after the cache's entry is bypassed by a new casing.
    [<Test>]
    member _.``a renamed repository still answers by its created name``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let repositoryId = $"{Guid.NewGuid()}"
            let createdName = $"created-{Guid.NewGuid():N}"
            let currentName = $"renamed-{Guid.NewGuid():N}"
            do! createRepositoryAsync organizationId repositoryId createdName

            let! warm = getRepositoryAsync organizationId String.Empty createdName (generateCorrelationId ())
            assertRepositoryNamed organizationId repositoryId createdName warm "A by-name read before the rename"

            let! _ =
                postOkAsync "/repository/setName" (fun correlationId ->
                    let parameters = Parameters.Repository.SetRepositoryNameParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.NewName <- currentName
                    parameters.CorrelationId <- correlationId
                    parameters)

            let! warmAfterRename = getRepositoryAsync organizationId String.Empty createdName (generateCorrelationId ())
            assertRepositoryNamed organizationId repositoryId currentName warmAfterRename "The created name answers after the rename"

            // The name caches are keyed by the name as sent, so an upper-case variant takes the cold lookup.
            let! coldAfterRename = getRepositoryAsync organizationId String.Empty (createdName.ToUpperInvariant()) (generateCorrelationId ())
            assertRepositoryNamed organizationId repositoryId currentName coldAfterRename "A case variant of the created name answers after the rename"

            writeReceipt
                "renamed-created-name"
                "repository"
                "created 200; get by name 200; renamed 200; get by created name 200 with current name; get by upper-case created name 200"
        }

    /// A second user cannot delete an active resource or restore one deleted by its creator, even with read access.
    [<TestCase("owner", false)>]
    [<TestCase("owner", true)>]
    [<TestCase("organization", false)>]
    [<TestCase("organization", true)>]
    member _.``a second user cannot delete or undelete without admin access``(kind: string, grantReader: bool) =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let resource = resourceOf kind
            let! id = resource.Create()
            let userId = $"{Guid.NewGuid()}"
            use secondUser = new HttpClient(BaseAddress = Client.BaseAddress)
            secondUser.DefaultRequestHeaders.Add("x-grace-user-id", userId)

            if grantReader then
                let grant = Parameters.Access.GrantRoleParameters()
                grant.PrincipalType <- "User"
                grant.PrincipalId <- userId
                grant.Source <- "test"
                grant.CorrelationId <- generateCorrelationId ()

                if kind = owner.Kind then
                    grant.ScopeKind <- "owner"
                    grant.OwnerId <- id
                    grant.RoleId <- "OwnerReader"
                else
                    grant.ScopeKind <- "org"
                    grant.OwnerId <- ownerId
                    grant.OrganizationId <- id
                    grant.RoleId <- "OrganizationReader"

                use! response = Client.PostAsync("/authorize/grant-role", createJsonContent grant)
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, grant.RoleId)

            // Check the second user's effective access while the resource is still active.
            let getPath = $"/{kind}/get"
            let correlationId = generateCorrelationId ()
            let! getStatus, _ = postAsAsync secondUser getPath (withCorrelationId (resource.GetParameters id) correlationId) correlationId
            // Owner names are public. An Organization stays hidden until the user can read it.
            let deniedStatus =
                if kind = "organization" && not grantReader then
                    HttpStatusCode.NotFound
                else
                    HttpStatusCode.Forbidden

            let expectedStatus = if grantReader then HttpStatusCode.OK else deniedStatus
            Assert.That(getStatus, Is.EqualTo expectedStatus, $"{getPath} before delete, grantReader={grantReader}")

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let readDeletedAtAsync = readDeletionAsync client kind (Guid.Parse id)

                        /// Compare the exact deletion timestamp before and after each refused request.
                        let assertRefusedAsync operation parameters before =
                            task {
                                let path = $"/{kind}/{operation}"
                                let correlationId = generateCorrelationId ()
                                let! status, _ = postAsAsync secondUser path (withCorrelationId parameters correlationId) correlationId
                                Assert.That(status, Is.EqualTo deniedStatus, path)
                                let! after = readDeletedAtAsync $"after refused {operation}"
                                Assert.That((after = before), Is.True, $"{path}: DeletedAt changed")
                            }

                        let! active = readDeletedAtAsync "after create"
                        Assert.That(active.IsNone, Is.True, "Expected an active resource")
                        do! assertRefusedAsync "delete" (resource.DeleteParameters id) active
                        do! assertReadsUndeletedAsync resource id
                        let! _ = deleteAsync resource id
                        let! deleted = readDeletedAtAsync "after creator delete"
                        Assert.That(deleted.IsSome, Is.True, "Expected a deleted resource")
                        // Both get routes reject deleted resources, so only the actor can show the preserved timestamp here.
                        do! assertRefusedAsync "undelete" (resource.UndeleteParameters id) deleted
                        do! undeleteAsync resource id
                    })
        }

    /// Done when: delete with force, undelete, then deliver the reminder the delete scheduled. The resource keeps all
    /// its events and still reads. For the creator's Owner and Organization, also check the identity and deletion
    /// timestamp at each step, before delivering the reminder.
    [<TestCase("repository")>]
    [<TestCase("owner")>]
    [<TestCase("organization")>]
    member _.``an undeleted resource survives the reminder its earlier delete scheduled``(kind: string) =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let resource = resourceOf kind
            let! id = resource.Create()
            let checkCreatorLifecycle = kind = owner.Kind || kind = organization.Kind
            let mutable deleteCorrelationId = String.Empty

            if checkCreatorLifecycle then
                do!
                    AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                        task {
                            let readDeletedAtAsync = readDeletionAsync client kind (Guid.Parse id)
                            let! created = readDeletedAtAsync "after create"
                            Assert.That(created.IsNone, Is.True, $"{kind}: DeletedAt after create")

                            // Compare at millisecond precision so serialization can drop fractional milliseconds.
                            let started = (getCurrentInstant ()).ToUnixTimeMilliseconds()
                            let! correlationId = deleteAsync resource id
                            let finished = (getCurrentInstant ()).ToUnixTimeMilliseconds()
                            deleteCorrelationId <- correlationId
                            let! deleted = readDeletedAtAsync "after delete"

                            match deleted with
                            | Some timestamp ->
                                Assert.That(timestamp.ToUnixTimeMilliseconds(), Is.InRange(started, finished), $"{kind}: DeletedAt during delete")
                            | None -> Assert.Fail($"{kind}: missing DeletedAt after delete")

                            do! undeleteAsync resource id
                            let! restored = readDeletedAtAsync "after undelete"
                            Assert.That(restored.IsNone, Is.True, $"{kind}: DeletedAt after undelete")
                        })
            else
                let! correlationId = deleteAsync resource id
                deleteCorrelationId <- correlationId
                do! undeleteAsync resource id

            let! reminderId = findReminderAsync state resource deleteCorrelationId
            let! before = eventCountsAsync state resource id
            Assert.That(before, Has.Length.EqualTo 1, $"{kind}: one stored record before the reminder.")

            do! deliverReminderAsync state reminderId

            do! assertKeptAsync state resource id before "an undeleted resource keeps its events after its old reminder."
            do! assertReadsUndeletedAsync resource id

            if checkCreatorLifecycle then
                writeReceipt "creator-lifecycle" kind "same identity throughout; DeletedAt absent after create, within delete bounds, cleared after undelete"

            writeReceipt
                "undeleted-survives"
                kind
                "created 200; deleted 200; undeleted 200; one scheduled reminder found; one stored Created-event document before; reminder delivered Ok; stored event count unchanged after deactivation request; get 200 same id DeletedAt null or absent"
        }

    /// Done when: delete, undelete, delete again, then deliver the first deletion's reminder. Nothing is erased; the
    /// second deletion's own reminder still erases it.
    [<TestCase("repository")>]
    [<TestCase("owner")>]
    [<TestCase("organization")>]
    member _.``a deletion's reminder erases nothing once a later deletion replaces it``(kind: string) =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let resource = resourceOf kind
            let! id = resource.Create()
            let! firstDelete = deleteAsync resource id
            do! undeleteAsync resource id

            do!
                deliverOwnReminderAsync state resource id (fun () ->
                    task {
                        let! secondDelete = deleteAsync resource id
                        let! firstReminder = findReminderAsync state resource firstDelete
                        let! secondReminder = findReminderAsync state resource secondDelete
                        let! before = eventCountsAsync state resource id
                        Assert.That(before, Has.Length.EqualTo 1, $"{kind}: one stored record before the reminders.")

                        do! deliverReminderAsync state firstReminder
                        do! assertKeptAsync state resource id before "the first deletion's reminder erases nothing after a second deletion."

                        do! deliverReminderAsync state secondReminder
                        do! assertErasedAsync state resource id "the second deletion's own reminder erases the resource."
                    })

            writeReceipt
                "replaced-deletion"
                kind
                "created 200; deleted 200; undeleted 200; deleted again 200; one scheduled reminder per deletion found; one stored Created-event document before; first reminder delivered Ok; stored event count unchanged after deactivation request; second reminder delivered Ok; no stored Created-event document after deactivation request"
        }

    /// Done when: a reminder for a deletion that is still current still erases the state, as today.
    [<TestCase("repository")>]
    [<TestCase("owner")>]
    [<TestCase("organization")>]
    member _.``a current deletion's reminder erases the resource``(kind: string) =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let resource = resourceOf kind
            let! id = resource.Create()

            do!
                deliverOwnReminderAsync state resource id (fun () ->
                    task {
                        let! deleteCorrelationId = deleteAsync resource id
                        let! reminderId = findReminderAsync state resource deleteCorrelationId
                        let! before = eventCountsAsync state resource id
                        Assert.That(before, Has.Length.EqualTo 1, $"{kind}: one stored record before the reminder, so an erase is visible.")
                        Assert.That(before.Head, Is.GreaterThan 0, $"{kind}: the stored record holds events before the reminder.")

                        do! deliverReminderAsync state reminderId

                        do! assertErasedAsync state resource id "a current deletion's reminder erases the resource."
                    })

            writeReceipt
                "current-deletion"
                kind
                "created 200; deleted 200; one scheduled reminder found; one stored Created-event document with events before; reminder delivered Ok; no stored Created-event document after deactivation request"
        }

    /// Counts the events in each stored record of a branch or Reference, found by the ID its Created event holds.
    member private _.StoredEventCountsAsync (state: TestHostState) (stateName: string) (createdIdField: string) (id: Guid) =
        QueryDefinition($"SELECT VALUE ARRAY_LENGTH(c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.{createdIdField} = @id")
            .WithParameter("@grainType", stateName)
            .WithParameter("@id", $"{id}")
        |> fun query -> (queryAsync state query: Task<int list>)

    /// Posts to a route naming the deleted repository and requires 400 with RepositoryIsDeleted.
    member private _.AssertRepositoryIsDeletedAsync (path: string) (parameters: Parameters.Common.CommonParameters) =
        task {
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! status, body = postAsync path parameters correlationId
            Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, $"{path} while the repository is deleted. Body: {body}")

            Assert.That(
                (deserialize<Grace.Types.Common.GraceError> body)
                    .Error,
                Is.EqualTo(Validation.Errors.RepositoryError.getErrorMessage Validation.Errors.RepositoryError.RepositoryIsDeleted),
                $"{path} while the repository is deleted. Body: {body}"
            )
        }

    /// Builds the parameters of `/branch/getReference` for one Reference on a branch.
    member private _.GetReferenceParameters (repositoryId: string) (branchId: Guid) (referenceId: Guid) =
        let parameters = Parameters.Branch.GetReferenceParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- $"{branchId}"
        parameters.ReferenceId <- $"{referenceId}"
        parameters

    /// Builds the parameters of `/branch/delete` for a branch, with Force.
    member private _.DeleteBranchParameters (repositoryId: string) (branchId: Guid) =
        let parameters = Parameters.Branch.DeleteBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- $"{branchId}"
        parameters.Force <- true
        parameters.DeleteReason <- "#1220 repository recovery test"
        parameters

    /// Reads the repository through `/repository/get` and returns its DeletedAt property.
    member private _.RepositoryDeletedAtAsync(repositoryId: string) =
        task {
            let correlationId = generateCorrelationId ()
            let! status, body = postAsync "/repository/get" (withCorrelationId (repository.GetParameters repositoryId) correlationId) correlationId
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"/repository/get. Body: {body}")
            use document = JsonDocument.Parse body

            return
                match document
                          .RootElement
                          .GetProperty("ReturnValue")
                          .TryGetProperty("DeletedAt")
                    with
                | true, deletedAt when deletedAt.ValueKind <> JsonValueKind.Null -> Some(deletedAt.GetRawText())
                | _ -> None
        }

    /// #1220: deleting a repository hides its branches and References and writes nothing to them; undeleting it brings
    /// back what was live, and a branch deleted before the repository stays deleted.
    [<Test; Explicit("Hosted regression for Issue #1220")>]
    member this.``undeleting a repository restores its live branch and save and leaves a deleted branch deleted``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repositoryId = repository.Create()
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            let main =
                branches
                |> Array.find (fun branch -> branch.BranchName = Grace.Shared.Constants.InitialBranchName)

            let! live = BranchServerTestHelpers.createBranchAsync repositoryId main $"live-{Guid.NewGuid():N}"
            let! gone = BranchServerTestHelpers.createBranchAsync repositoryId main $"gone-{Guid.NewGuid():N}"
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId live
            let! saved = BranchServerTestHelpers.getBranchAsync repositoryId $"{live.BranchId}"
            let saveId = saved.LatestSave.ReferenceId
            Assert.That(saveId, Is.Not.EqualTo Guid.Empty, "The live branch holds a Save.")

            let! _ = postOkAsync "/branch/delete" (withCorrelationId (this.DeleteBranchParameters repositoryId gone.BranchId))
            let! goneEvents = this.StoredEventCountsAsync state StateName.Branch "branchId" gone.BranchId
            let! liveEvents = this.StoredEventCountsAsync state StateName.Branch "branchId" live.BranchId
            let! saveEvents = this.StoredEventCountsAsync state StateName.Reference "ReferenceId" saveId
            Assert.That(liveEvents, Has.Length.EqualTo 1, "One stored record for the live branch.")
            Assert.That(saveEvents, Has.Length.EqualTo 1, "One stored record for the Save.")
            // A non-empty baseline for the deleted branch, so its later comparison can't pass on two empty reads.
            Assert.That(goneEvents, Has.Length.EqualTo 1, "One stored record for the deleted branch.")
            Assert.That(goneEvents.Head, Is.GreaterThan 0, "The deleted branch's record holds its events.")

            let! deleteCorrelationId = deleteAsync repository repositoryId
            let! _ = findReminderAsync state repository deleteCorrelationId

            // Hidden and frozen while the repository is deleted.
            do! this.AssertRepositoryIsDeletedAsync "/branch/get" (BranchServerTestHelpers.getBranchParameters repositoryId $"{live.BranchId}")
            do! this.AssertRepositoryIsDeletedAsync "/branch/getReference" (this.GetReferenceParameters repositoryId live.BranchId saveId)

            let saveParameters = Parameters.Branch.CreateReferenceParameters()
            saveParameters.OwnerId <- ownerId
            saveParameters.OrganizationId <- organizationId
            saveParameters.RepositoryId <- repositoryId
            saveParameters.BranchId <- $"{live.BranchId}"
            saveParameters.ReferenceId <- Guid.NewGuid()
            saveParameters.DirectoryVersionId <- saved.LatestSave.DirectoryId
            saveParameters.Sha256Hash <- saved.LatestSave.Sha256Hash
            saveParameters.Message <- "#1220 save while the repository is deleted"
            do! this.AssertRepositoryIsDeletedAsync "/branch/save" saveParameters
            do! this.AssertRepositoryIsDeletedAsync "/branch/delete" (this.DeleteBranchParameters repositoryId live.BranchId)

            // get stays open on the deleted repository itself.
            let! deletedAt = this.RepositoryDeletedAtAsync repositoryId
            Assert.That(deletedAt.IsSome, Is.True, "/repository/get answers for the deleted repository and shows it deleted.")

            // The delete wrote nothing to the live branch or its Save.
            let! liveAfterDelete = this.StoredEventCountsAsync state StateName.Branch "branchId" live.BranchId
            let! saveAfterDelete = this.StoredEventCountsAsync state StateName.Reference "ReferenceId" saveId
            Assert.That(liveAfterDelete, Is.EqualTo liveEvents, "The repository's delete wrote no event to the live branch.")
            Assert.That(saveAfterDelete, Is.EqualTo saveEvents, "The repository's delete wrote no event to the Save.")

            do! undeleteAsync repository repositoryId

            let! restored = BranchServerTestHelpers.getBranchAsync repositoryId $"{live.BranchId}"
            Assert.That(restored.DeletedAt.IsNone, Is.True, "The live branch reads as live after undelete.")
            Assert.That(restored.LatestSave.ReferenceId, Is.EqualTo saveId, "The live branch keeps its latest Save.")

            let referenceCorrelationId = generateCorrelationId ()
            let referenceParameters = this.GetReferenceParameters repositoryId live.BranchId saveId
            referenceParameters.CorrelationId <- referenceCorrelationId
            let! referenceStatus, referenceBody = postAsync "/branch/getReference" referenceParameters referenceCorrelationId
            Assert.That(referenceStatus, Is.EqualTo HttpStatusCode.OK, $"/branch/getReference after undelete. Body: {referenceBody}")
            // Reads the answer as the ReferenceDto the route declares, so a missing property can't pass silently.
            let reference =
                (deserialize<Grace.Types.Common.GraceReturnValue<Grace.Types.Reference.ReferenceDto>> referenceBody)
                    .ReturnValue

            Assert.That(reference.ReferenceId, Is.EqualTo saveId, $"/branch/getReference answers with the Save. Body: {referenceBody}")
            Assert.That(reference.DeletedAt.IsNone, Is.True, $"The Save reads as live. Body: {referenceBody}")
            Assert.That(reference.DirectoryId, Is.EqualTo saved.LatestSave.DirectoryId, $"The Save keeps its DirectoryId. Body: {referenceBody}")

            // The branch deleted earlier got no new event and isn't listed.
            let! goneAfter = this.StoredEventCountsAsync state StateName.Branch "branchId" gone.BranchId
            Assert.That(goneAfter, Is.EqualTo goneEvents, "The branch deleted before the repository got no new event.")
            let! listed = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            Assert.That(
                listed
                |> Array.exists (fun branch -> branch.BranchId = live.BranchId),
                Is.True,
                "getBranches lists the live branch."
            )

            Assert.That(
                listed
                |> Array.exists (fun branch -> branch.BranchId = gone.BranchId),
                Is.False,
                "getBranches doesn't list the branch deleted before the repository."
            )
        }

    /// #1220: without Force, a repository with a live branch isn't deleted.
    [<Test; Explicit("Hosted regression for Issue #1220")>]
    member this.``deleting a repository with a live branch without force is refused``() =
        task {
            let! _ = AspireTestHost.startAsync testUserId
            let! repositoryId = repository.Create()
            let parameters = repository.DeleteParameters repositoryId :?> Parameters.Repository.DeleteRepositoryParameters
            parameters.Force <- false
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! status, body = postAsync "/repository/delete" parameters correlationId

            Assert.That(status, Is.EqualTo HttpStatusCode.BadRequest, $"/repository/delete without Force. Body: {body}")

            Assert.That(
                (deserialize<Grace.Types.Common.GraceError> body)
                    .Error,
                Is.EqualTo(Validation.Errors.RepositoryError.getErrorMessage Validation.Errors.RepositoryError.RepositoryContainsBranches),
                $"/repository/delete without Force. Body: {body}"
            )

            let! deletedAt = this.RepositoryDeletedAtAsync repositoryId
            Assert.That(deletedAt.IsNone, Is.True, "The refused delete leaves the repository live.")
        }

    /// #1405: Service Bus never accepts a Branch delete's LogicalDeleted event. The Branch is stored as deleted, and its
    /// physical-deletion reminder can't erase it while its References still need that delete: each delivery sends the
    /// stored event again and keeps the Branch, and a resend Service Bus also refuses changes nothing. Once resends are
    /// accepted, the subscriber deletes each Reference once with the delete's retention, a late duplicate repeats
    /// nothing, and the next delivery of the same reminder erases the Branch. A reminder of an undone delete sends
    /// nothing. The refusals come from the server's test-only fault for this one repository (BranchDeletionSendFault).
    [<Test>]
    member this.``a branch delete whose event Service Bus never accepted is finished by its physical-deletion reminder``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let progress (message: string) = logToTestConsole $"Grace.Server.Tests progress: #1405 resend {message}"
            let repositoryId = AspireTestHost.branchDeletionSendFaultRepositoryId.ToString("D")
            do! createRepositoryAsync organizationId repositoryId $"resend-{Guid.NewGuid():N}"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            let main =
                branches
                |> Array.find (fun branch -> branch.BranchName = Grace.Shared.Constants.InitialBranchName)

            let! feature = BranchServerTestHelpers.createBranchAsync repositoryId main $"resend-{Guid.NewGuid():N}"
            let! undone = BranchServerTestHelpers.createBranchAsync repositoryId main $"undone-{Guid.NewGuid():N}"
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId undone
            let! referenceIds = referenceIdsOfBranchAsync state feature.BranchId
            let! undoneReferenceIds = referenceIdsOfBranchAsync state undone.BranchId
            Assert.That(referenceIds.Length, Is.GreaterThanOrEqualTo 2, "The feature branch holds References.")
            Assert.That(undoneReferenceIds, Is.Not.Empty, "The undone branch holds References.")
            progress $"repository {repositoryId}; feature {feature.BranchId} with {referenceIds.Length} References; undone {undone.BranchId}."

            // A delete Service Bus refuses, then undone: its reminder keeps the Branch and sends nothing.
            let! undoneBefore = referenceSnapshotAsync state undoneReferenceIds
            let! undoneDelete = postOkAsync "/branch/delete" (withCorrelationId (this.DeleteBranchParameters repositoryId undone.BranchId))
            let! _ = undeleteBranchAsync state repositoryId undone.BranchId
            let! undoneReminder = branchReminderAsync state undoneDelete
            let! undoneAnswer = remindAsync state undoneReminder
            let! undoneCounts = this.StoredEventCountsAsync state StateName.Branch "branchId" undone.BranchId
            let! undoneSent = peekCorrelatedAsync state state.ServiceBusTestSubscription false undoneDelete
            let! undoneAfter = referenceSnapshotAsync state undoneReferenceIds
            let! undoneRefusals = refusalsAsync state undoneDelete
            named "undone-delete-send-refused" (undoneRefusals = 1) $"refusals={undoneRefusals}"
            named "undone-reminder-answers-ok" (undoneAnswer = Ok()) $"answer=%A{undoneAnswer}"
            named "undone-branch-kept" (undoneCounts.Length = 1) $"stored counts={undoneCounts}"
            named "undone-reminder-sends-nothing" undoneSent.IsEmpty $"messages={undoneSent.Length}"
            named "undone-references-unchanged" (undoneAfter = undoneBefore) $"after={undoneAfter}"

            // The delete under test.
            let! before = referenceSnapshotAsync state referenceIds
            let! otherBefore = otherReferencesAsync state repositoryId feature.BranchId
            let! directoryVersionsBefore = directoryVersionCountAsync state repositoryId
            Assert.That(directoryVersionsBefore, Is.GreaterThan 0, "The repository stores DirectoryVersions.")
            let! deleteCorrelationId = postOkAsync "/branch/delete" (withCorrelationId (this.DeleteBranchParameters repositoryId feature.BranchId))
            progress $"POST /branch/delete answered 200 with correlation {deleteCorrelationId}."
            let! branchEvents = branchEventsAsync state repositoryId feature.BranchId

            let deletion =
                branchEvents
                |> List.tryFindBack (fun branchEvent ->
                    match branchEvent.Event with
                    | Grace.Types.Branch.BranchEventType.LogicalDeleted _ -> branchEvent.Metadata.CorrelationId = deleteCorrelationId
                    | _ -> false)

            named "branch-logical-delete-persisted" deletion.IsSome $"events={branchEvents.Length}"
            let deletion = deletion.Value

            let logicalDeleteDays = Double.Parse(deletion.Metadata.Properties["RepositoryLogicalDeleteDays"], Globalization.CultureInfo.InvariantCulture)

            let! reminderId = branchReminderAsync state deleteCorrelationId
            let! sentAfterDelete = peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId
            let! afterDelete = referenceSnapshotAsync state referenceIds
            named "original-send-never-accepted" sentAfterDelete.IsEmpty $"messages={sentAfterDelete.Length}"
            named "references-live-after-delete" (afterDelete = before) $"after={afterDelete}"

            // First delivery of the reminder: its resend is refused too.
            let! dueBefore = reminderDueAsync state reminderId
            let! firstAnswer = remindAsync state reminderId
            let! dueAfterFirst = reminderDueAsync state reminderId
            let! dueIdsAfterFirst = dueReminderIdsAsync state
            let! countsAfterFirst = this.StoredEventCountsAsync state StateName.Branch "branchId" feature.BranchId
            let! sentAfterFirst = peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId
            let! afterFirst = referenceSnapshotAsync state referenceIds
            let! refusals = refusalsAsync state deleteCorrelationId

            named
                "reminder-1-keeps-reminder-and-branch"
                (Result.isError firstAnswer
                 && countsAfterFirst.Length = 1)
                $"answer=%A{firstAnswer}; stored counts={countsAfterFirst}"

            named "reminder-1-resend-refused" (refusals = 2 && sentAfterFirst.IsEmpty) $"refusals={refusals}; messages={sentAfterFirst.Length}"
            named "references-live-after-refused-resend" (afterFirst = before) $"after={afterFirst}"

            // The kept reminder's record stays stored, deferred by the usual delay, and out of the service's due query, so
            // other due reminders go first.
            named
                "reminder-record-kept-and-deferred"
                (dueBefore.IsSome
                 && dueAfterFirst.IsSome
                 && dueAfterFirst.Value > DateTimeOffset.UtcNow
                 && dueAfterFirst.Value
                    <= DateTimeOffset.UtcNow.AddMinutes 1.0)
                $"due before={dueBefore}; due after={dueAfterFirst}"

            named
                "deferred-reminder-not-in-due-query"
                (not (
                    dueIdsAfterFirst
                    |> List.exists (fun id -> Guid.Parse id = reminderId)
                ))
                $"due reminders now={dueIdsAfterFirst.Length}"

            // The server's subscription holds what the topic delivers, so the cascade is delayed while two more deliveries
            // of the reminder find the References still pending and send the event again.
            do! setServerSubscriptionStatusAsync state Azure.Messaging.ServiceBus.Administration.EntityStatus.ReceiveDisabled

            try
                let! secondAnswer = remindAsync state reminderId
                let! thirdAnswer = remindAsync state reminderId
                let! countsWhileHeld = this.StoredEventCountsAsync state StateName.Branch "branchId" feature.BranchId

                let! accepted =
                    pollAsync
                        "two accepted resends on the test subscription"
                        (fun () -> peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId)
                        (fun ids -> ids.Length >= 2)

                let! held =
                    pollAsync
                        "both resends held on the server subscription"
                        (fun () -> peekCorrelatedAsync state state.ServiceBusServerSubscription false deleteCorrelationId)
                        (fun ids -> ids.Length >= 2)

                let! afterHeld = referenceSnapshotAsync state referenceIds

                named
                    "reminders-2-3-keep-branch-while-cascade-delayed"
                    (Result.isError secondAnswer
                     && Result.isError thirdAnswer
                     && countsWhileHeld.Length = 1)
                    $"answers=%A{secondAnswer},%A{thirdAnswer}; stored counts={countsWhileHeld}"

                named
                    "resends-accepted-with-distinct-message-ids"
                    (accepted.Length = 2
                     && (List.distinct accepted).Length = 2
                     && List.sort held = List.sort accepted)
                    $"test subscription={String.Join(',', accepted)}; server subscription={String.Join(',', held)}"

                named "references-live-while-held" (afterHeld = before) $"after={afterHeld}"
            finally
                (setServerSubscriptionStatusAsync state Azure.Messaging.ServiceBus.Administration.EntityStatus.Active)
                    .GetAwaiter()
                    .GetResult()

            /// Whether every Reference holds the delete.
            let allDeleted (snapshot: (string * string list) list) =
                snapshot
                |> List.forall (fun (_, correlations) -> correlations |> List.contains deleteCorrelationId)

            let! cascaded = pollAsync "the resends to delete every Reference" (fun () -> referenceSnapshotAsync state referenceIds) allDeleted

            let! _ =
                pollAsync
                    "the resends to leave the server subscription"
                    (fun () -> peekCorrelatedAsync state state.ServiceBusServerSubscription false deleteCorrelationId)
                    List.isEmpty

            let! cascadedAfterDrain = referenceSnapshotAsync state referenceIds

            let expected =
                before
                |> List.map (fun (id, correlations) -> id, correlations @ [ deleteCorrelationId ])

            named
                "each-reference-deleted-once"
                (cascaded = expected
                 && cascadedAfterDrain = expected)
                $"after={cascadedAfterDrain}"

            // Decision 13A: the recovered delete's References count their retention from the Branch delete, not from
            // when the resend reached them, through the one reminder each would have had anyway.
            let deletedAt = deletion.Metadata.Timestamp.ToDateTimeOffset()
            let retentionEnds = deletedAt + TimeSpan.FromDays logicalDeleteDays
            let reminderTimes = ResizeArray<DateTimeOffset * DateTimeOffset>()

            for referenceId in referenceIds do
                let! times = referenceReminderTimesAsync state referenceId deleteCorrelationId
                reminderTimes.AddRange times

            named
                "recovered-reference-retention-counts-from-branch-delete"
                (reminderTimes.Count = referenceIds.Length
                 && reminderTimes
                    |> Seq.forall (fun (createdAt, due) ->
                        (due - retentionEnds).Duration() < TimeSpan.FromSeconds 1.0
                        && createdAt - deletedAt > TimeSpan.FromSeconds 2.0))
                $"deleted at {deletedAt:o}; days={logicalDeleteDays}; reminders (created, due)={String.Join(',', reminderTimes)}"

            let! resentStarts = peekRetentionStartsAsync state state.ServiceBusTestSubscription deleteCorrelationId
            let deletedAtText = NodaTime.Text.InstantPattern.ExtendedIso.Format deletion.Metadata.Timestamp

            named
                "resends-carry-the-branch-delete-time"
                (resentStarts.Length = 2
                 && resentStarts
                    |> List.forall (fun start -> start = Some deletedAtText))
                $"delete time={deletedAtText}; carried={resentStarts}"

            let! otherAfter = otherReferencesAsync state repositoryId feature.BranchId
            let! directoryVersionsAfter = directoryVersionCountAsync state repositoryId
            named "other-references-unchanged" (otherAfter = otherBefore) $"before={otherBefore.Length}; after={otherAfter.Length}"

            named
                "shared-content-kept"
                (directoryVersionsAfter = directoryVersionsBefore)
                $"DirectoryVersions before={directoryVersionsBefore}; after={directoryVersionsAfter}"

            // The cascade is done, so the same reminder now erases the Branch.
            let! lastAnswer = remindAsync state reminderId
            let! countsAfterLast = this.StoredEventCountsAsync state StateName.Branch "branchId" feature.BranchId
            let! sentBeforeLate = peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId
            named "reminder-erases-after-cascade" (lastAnswer = Ok() && countsAfterLast.IsEmpty) $"answer=%A{lastAnswer}; stored counts={countsAfterLast}"
            named "erasing-reminder-sends-nothing" (sentBeforeLate.Length = 2) $"messages={sentBeforeLate.Length}"

            // A late duplicate of the event, after the Branch is erased, repeats nothing.
            do! AspireTestHost.sendGraceEventAsync state (Grace.Types.Events.GraceEvent.BranchEvent deletion) deletion.Metadata

            let! _ =
                pollAsync
                    "the late duplicate on the test subscription"
                    (fun () -> peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId)
                    (fun ids -> ids.Length = 3)

            let! _ =
                pollAsync
                    "the late duplicate to leave the server subscription"
                    (fun () -> peekCorrelatedAsync state state.ServiceBusServerSubscription false deleteCorrelationId)
                    List.isEmpty

            let! afterLate = referenceSnapshotAsync state referenceIds
            let lateReminderTimes = ResizeArray<DateTimeOffset * DateTimeOffset>()

            for referenceId in referenceIds do
                let! times = referenceReminderTimesAsync state referenceId deleteCorrelationId
                lateReminderTimes.AddRange times

            let! deadLettered = peekCorrelatedAsync state state.ServiceBusServerSubscription true deleteCorrelationId

            named
                "late-duplicate-changes-nothing"
                (afterLate = expected
                 && List.ofSeq lateReminderTimes = List.ofSeq reminderTimes)
                $"after={afterLate}"

            named "nothing-dead-lettered" deadLettered.IsEmpty $"dead-lettered={deadLettered.Length}"

            progress
                $"counts: refused sends={refusals}; accepted resends=2; test duplicates=1; Reference events added={referenceIds.Length}; Reference reminders added={reminderTimes.Count}; reminder deliveries=5 (4 kept and deferred, 1 erased)."
        }

    /// #1405: a Branch delete whose event Service Bus accepted. The subscriber deletes the References, and the delete's
    /// physical-deletion reminder erases the Branch on its first delivery without sending the event again.
    [<Test>]
    member this.``a branch delete whose event was delivered is erased by its first physical-deletion reminder without a resend``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let progress (message: string) = logToTestConsole $"Grace.Server.Tests progress: #1405 delivered {message}"
            // The repository keeps its default retention, so the References' retention is measurable.
            let repositoryId = $"{Guid.NewGuid()}"
            do! createRepositoryAsync organizationId repositoryId $"delivered-{Guid.NewGuid():N}"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            let main =
                branches
                |> Array.find (fun branch -> branch.BranchName = Grace.Shared.Constants.InitialBranchName)

            let! feature = BranchServerTestHelpers.createBranchAsync repositoryId main $"delivered-{Guid.NewGuid():N}"
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! referenceIds = referenceIdsOfBranchAsync state feature.BranchId
            let! before = referenceSnapshotAsync state referenceIds
            let! deleteCorrelationId = postOkAsync "/branch/delete" (withCorrelationId (this.DeleteBranchParameters repositoryId feature.BranchId))
            progress $"POST /branch/delete answered 200 with correlation {deleteCorrelationId}; {referenceIds.Length} References."

            let! cascaded =
                pollAsync
                    "the event to delete every Reference"
                    (fun () -> referenceSnapshotAsync state referenceIds)
                    (fun snapshot ->
                        snapshot
                        |> List.forall (fun (_, correlations) -> correlations |> List.contains deleteCorrelationId))

            let! _ =
                pollAsync
                    "the event to leave the server subscription"
                    (fun () -> peekCorrelatedAsync state state.ServiceBusServerSubscription false deleteCorrelationId)
                    List.isEmpty

            let expected =
                before
                |> List.map (fun (id, correlations) -> id, correlations @ [ deleteCorrelationId ])

            named "delivered-each-reference-deleted-once" (cascaded = expected) $"after={cascaded}"
            let! reminderId = branchReminderAsync state deleteCorrelationId

            // Decision 13A changes nothing here: the delivered event carries no retention start, and each Reference's
            // one reminder counts the whole retention from its own delete.
            let! branchEvents = branchEventsAsync state repositoryId feature.BranchId

            let logicalDeleteDays =
                branchEvents
                |> List.pick (fun branchEvent ->
                    match branchEvent.Event with
                    | Grace.Types.Branch.BranchEventType.LogicalDeleted _ when branchEvent.Metadata.CorrelationId = deleteCorrelationId ->
                        Some(Double.Parse(branchEvent.Metadata.Properties["RepositoryLogicalDeleteDays"], Globalization.CultureInfo.InvariantCulture))
                    | _ -> None)

            let! deliveredStarts = peekRetentionStartsAsync state state.ServiceBusTestSubscription deleteCorrelationId
            named "delivered-event-carries-no-retention-start" (deliveredStarts = [ None ]) $"carried={deliveredStarts}"
            let reminderTimes = ResizeArray<DateTimeOffset * DateTimeOffset>()

            for referenceId in referenceIds do
                let! times = referenceReminderTimesAsync state referenceId deleteCorrelationId
                reminderTimes.AddRange times

            named
                "delivered-reference-retention-counts-from-its-delete"
                (logicalDeleteDays > 0.0
                 && reminderTimes.Count = referenceIds.Length
                 && reminderTimes
                    |> Seq.forall (fun (createdAt, due) ->
                        (due
                         - createdAt
                         - TimeSpan.FromDays logicalDeleteDays)
                            .Duration() < TimeSpan.FromSeconds 1.0))
                $"days={logicalDeleteDays}; reminders (created, due)={String.Join(',', reminderTimes)}"

            // What the reminder's Reference-history query reads on this path: the production query text, run once.
            use cosmos = AspireTestHost.createCosmosClient state
            let container = cosmos.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let historyQuery =
                QueryDefinition(
                    "SELECT c.State FROM c WHERE STRINGEQUALS(c.State[0].Event.created.BranchId, @branchId, true) AND c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey"
                )
                    .WithParameter("@branchId", feature.BranchId)
                    .WithParameter("@grainType", StateName.Reference)
                    .WithParameter("@partitionKey", Guid.Parse repositoryId)

            use iterator = container.GetItemQueryStreamIterator(historyQuery)
            let mutable documents = 0
            let mutable bytes = 0L
            let mutable charge = 0.0

            while iterator.HasMoreResults do
                use! page = iterator.ReadNextAsync()
                use reader = new IO.StreamReader(page.Content)
                let! body = reader.ReadToEndAsync()
                use parsed = JsonDocument.Parse body

                documents <-
                    documents
                    + parsed
                        .RootElement
                        .GetProperty("_count")
                        .GetInt32()

                bytes <-
                    bytes
                    + int64 (Text.Encoding.UTF8.GetByteCount body)

                charge <- charge + page.Headers.RequestCharge

            progress
                $"normal reminder query reads {documents} Reference records ({referenceIds.Length} on the Branch), {bytes} bytes, {charge:F2} RU on the emulator."

            let! answer = remindAsync state reminderId
            let! counts = this.StoredEventCountsAsync state StateName.Branch "branchId" feature.BranchId
            let! sent = peekCorrelatedAsync state state.ServiceBusTestSubscription false deleteCorrelationId
            let! after = referenceSnapshotAsync state referenceIds
            named "delivered-reminder-erases-on-first-delivery" (answer = Ok() && counts.IsEmpty) $"answer=%A{answer}; stored counts={counts}"
            named "delivered-reminder-sends-nothing" (sent.Length = 1) $"messages={sent.Length}"
            named "delivered-references-unchanged-by-reminder" (after = expected) $"after={after}"
        }

    /// #1405, decision 13A: Service Bus misses a Branch delete's event, and the real reminder service recovers it only
    /// after the References' retention, counted from the Branch delete, has run out. Each Reference's one reminder is
    /// then due at once, so the References are erased on a following pass of the reminder service rather than a whole
    /// retention after the resend, and the content the main Branch still holds stays.
    [<Test>]
    member this.``a branch delete recovered after its References' retention ran out erases them without waiting a new retention``() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let progress (message: string) = logToTestConsole $"Grace.Server.Tests progress: #1405 expired {message}"
            let repositoryId = AspireTestHost.branchDeletionSendFaultExpiredRetentionRepositoryId.ToString("D")
            do! createRepositoryAsync organizationId repositoryId $"expired-{Guid.NewGuid():N}"

            // About one minute (60.48 seconds): longer than a reminder pass, which is five seconds apart in hosted runs, and
            // long enough to tell References erased on a following pass from References that waited out a new retention.
            let logicalDeleteDays = 0.0007f
            do! setLogicalDeleteDaysAsync repositoryId logicalDeleteDays
            let retention = TimeSpan.FromDays(float logicalDeleteDays)
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId

            let main =
                branches
                |> Array.find (fun branch -> branch.BranchName = Grace.Shared.Constants.InitialBranchName)

            let! feature = BranchServerTestHelpers.createBranchAsync repositoryId main $"expired-{Guid.NewGuid():N}"
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! _ = BranchServerTestHelpers.saveBranchAsync repositoryId feature
            let! referenceIds = referenceIdsOfBranchAsync state feature.BranchId
            let! otherBefore = otherReferencesAsync state repositoryId feature.BranchId
            let! directoryVersionsBefore = directoryVersionCountAsync state repositoryId
            Assert.That(referenceIds.Length, Is.GreaterThanOrEqualTo 2, "The feature branch holds References.")
            let! deleteCorrelationId = postOkAsync "/branch/delete" (withCorrelationId (this.DeleteBranchParameters repositoryId feature.BranchId))
            let! branchEvents = branchEventsAsync state repositoryId feature.BranchId

            let deletedAt =
                branchEvents
                |> List.pick (fun branchEvent ->
                    match branchEvent.Event with
                    | Grace.Types.Branch.BranchEventType.LogicalDeleted _ when branchEvent.Metadata.CorrelationId = deleteCorrelationId ->
                        Some(branchEvent.Metadata.Timestamp.ToDateTimeOffset())
                    | _ -> None)

            progress
                $"POST /branch/delete answered 200 with correlation {deleteCorrelationId} at {deletedAt:o}; {referenceIds.Length} References; retention {retention}."

            let! _ =
                pollWithinAsync
                    (TimeSpan.FromMinutes 8.0)
                    "the reminder service to erase the Branch"
                    (fun () -> this.StoredEventCountsAsync state StateName.Branch "branchId" feature.BranchId)
                    List.isEmpty

            let! remaining = pollAsync "the References to be erased" (fun () -> referenceIdsOfBranchAsync state feature.BranchId) List.isEmpty
            let! lines = AspireTestHost.readGraceServerFileLogLinesAsync state

            /// The logged time of each line holding every fragment, in order.
            let timesOf (fragments: string list) =
                lines
                |> List.filter (fun line ->
                    fragments
                    |> List.forall (fun (fragment: string) -> line.Contains fragment))
                |> List.map (fun line -> DateTimeOffset.Parse(line.Substring(0, line.IndexOf ' ')))
                |> List.sort

            let refused =
                timesOf [ deleteCorrelationId
                          Grace.Actors.Services.BranchDeletionSendFault.RefusedMarker ]

            let accepted =
                timesOf [ deleteCorrelationId
                          "tried to send its LogicalDeleted event again and Service Bus accepted it" ]

            let referencesErased =
                timesOf [ deleteCorrelationId
                          "Deleted physical state for reference" ]

            let! otherAfter = otherReferencesAsync state repositoryId feature.BranchId
            let! directoryVersionsAfter = directoryVersionCountAsync state repositoryId
            named "expired-original-send-refused" (refused.Length = 1) $"refusals={refused}"

            named
                "expired-resent-after-the-retention-ran-out"
                (not accepted.IsEmpty
                 && accepted.Head >= deletedAt + retention)
                $"deleted at {deletedAt:o}; retention ends {deletedAt + retention:o}; accepted resends at {accepted}"

            named
                "expired-references-erased-without-a-new-retention"
                (remaining.IsEmpty
                 && not accepted.IsEmpty
                 && referencesErased.Length = referenceIds.Length
                 && referencesErased
                    |> List.forall (fun erased ->
                        erased > accepted.Head
                        && erased - accepted.Head < retention))
                $"accepted at {accepted}; References erased at {referencesErased}; a new retention would end at {(List.tryHead accepted
                                                                                                                  |> Option.map (fun time -> time + retention))}"

            named "expired-other-references-unchanged" (otherAfter = otherBefore) $"before={otherBefore.Length}; after={otherAfter.Length}"

            named
                "expired-live-holder-content-kept"
                (directoryVersionsAfter = directoryVersionsBefore)
                $"DirectoryVersions before={directoryVersionsBefore}; after={directoryVersionsAfter}"
        }
