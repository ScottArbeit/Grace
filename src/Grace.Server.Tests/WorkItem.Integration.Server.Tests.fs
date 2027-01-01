namespace Grace.Server.Tests

open Microsoft.Azure.Cosmos
open Azure.Storage.Blobs
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Artifact
open Grace.Types.PersonalAccessToken
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Reminder
open Grace.Types.WorkItem
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups shared helpers for work item integration helpers.
module private WorkItemIntegrationHelpers =
    /// Coordinates a selected number of server requests at the test-only post-precheck description gate.
    type DescriptionClearPreAppendGate private (listener: TcpListener, expectedRequestCount: int) =
        let protocolTimeout = TimeSpan.FromSeconds(20.0)
        let clients = ResizeArray<TcpClient>()
        let readers = ResizeArray<StreamReader>()
        let writers = ResizeArray<StreamWriter>()

        /// Waits until every selected server request has classified its description operation as fresh.
        member _.WaitForFreshOperationsAsync() =
            task {
                use timeout = new CancellationTokenSource(protocolTimeout)

                for _ in 1..expectedRequestCount do
                    let! client = listener.AcceptTcpClientAsync(timeout.Token)
                    clients.Add client
                    let stream = client.GetStream()
                    readers.Add(new StreamReader(stream, Encoding.UTF8, false, 1024, true))
                    writers.Add(new StreamWriter(stream, Encoding.UTF8, 1024, true))

                let reads: Task<string> array =
                    readers
                    |> Seq.toArray
                    |> Seq.map (fun reader -> reader.ReadLineAsync(timeout.Token).AsTask())
                    |> Seq.toArray

                return! Task.WhenAll reads
            }

        /// Releases both server requests from the post-precheck clear gate.
        member _.ReleaseAsync() =
            task {
                use timeout = new CancellationTokenSource(protocolTimeout)

                let releases: Task<unit> array =
                    writers
                    |> Seq.map (fun writer ->
                        task {
                            do! writer.WriteLineAsync("release".AsMemory(), timeout.Token)

                            do! writer.FlushAsync(timeout.Token)
                        })
                    |> Seq.toArray

                let! _ = Task.WhenAll releases
                return ()
            }

        /// Reads the route result observed by each request after the test gate releases it.
        member _.ReadOutcomesAsync() =
            task {
                use timeout = new CancellationTokenSource(protocolTimeout)

                let reads: Task<string> array =
                    readers
                    |> Seq.toArray
                    |> Array.map (fun reader -> reader.ReadLineAsync(timeout.Token).AsTask())

                return! Task.WhenAll reads
            }

        interface IDisposable with
            member _.Dispose() =
                writers |> Seq.iter (fun writer -> writer.Dispose())

                readers |> Seq.iter (fun reader -> reader.Dispose())

                clients |> Seq.iter (fun client -> client.Dispose())

                AspireTestHost.releaseDescriptionClearPreAppendTestGate listener

        /// Creates a loopback gate for the selected number of externally hosted Grace.Server requests.
        static member Create(listener: TcpListener, expectedRequestCount: int) = new DescriptionClearPreAppendGate(listener, expectedRequestCount)

    /// Returns the shared Aspire host state required for direct durable-state assertions.
    let getSharedHostState () =
        HostState
        |> Option.defaultWith (fun () -> failwith "Aspire test host state is unavailable.")

    /// Reports whether the exact Artifact actor still has durable events rather than an empty Orleans storage shell.
    let artifactActorHasDurableEventsAsync (repositoryId: string) (artifactId: Guid) =
        task {
            let hostState = getSharedHostState ()
            use client = AspireTestHost.createCosmosClient hostState
            let container = client.GetContainer(hostState.CosmosDatabaseName, hostState.CosmosContainerName)

            let query =
                QueryDefinition(
                    "SELECT VALUE COUNT(1) FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND CONTAINS(c.id, @artifactId, true) AND ARRAY_LENGTH(c.State) > 0"
                )
                    .WithParameter("@grainType", "Artifact")
                    .WithParameter("@partitionKey", Guid.Parse repositoryId)
                    .WithParameter("@artifactId", artifactId.ToString("N"))

            use iterator = container.GetItemQueryIterator<int>(query)
            let mutable count = 0

            while iterator.HasMoreResults do
                let! response = iterator.ReadNextAsync()
                count <- count + (response.Resource |> Seq.sum)

            return count > 0
        }

    /// Reads the exact Artifact actor's persisted events directly from the hosted Cosmos container, for no-effect
    /// assertions and for the source PromotionSet stamped on its Created event.
    let getArtifactEventsAsync (repositoryId: string) (artifactId: Guid) =
        task {
            let hostState = getSharedHostState ()
            use client = AspireTestHost.createCosmosClient hostState
            let container = client.GetContainer(hostState.CosmosDatabaseName, hostState.CosmosContainerName)

            let query =
                QueryDefinition(
                    "SELECT c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND CONTAINS(c.id, @artifactId, true)"
                )
                    .WithParameter("@grainType", "Artifact")
                    .WithParameter("@partitionKey", Guid.Parse repositoryId)
                    .WithParameter("@artifactId", artifactId.ToString("N"))

            use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(query)
            let events = ResizeArray<ArtifactEvent>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    match document.TryGetValue "State" with
                    | true, (:? JsonElement as state) ->
                        let persisted = JsonSerializer.Deserialize<List<ArtifactEvent>>(state.GetRawText(), Constants.JsonSerializerOptions)

                        if not (isNull persisted) then
                            events.AddRange(persisted)
                    | _ -> ()

            return events.ToArray()
        }

    /// Counts the exact Artifact actor's persisted events, so a refused lifecycle request can be shown to have appended none.
    let getArtifactEventCountAsync (repositoryId: string) (artifactId: Guid) =
        task {
            let! events = getArtifactEventsAsync repositoryId artifactId
            return events.Length
        }

    /// Reads an Artifact's persisted Created events and the source PromotionSet stamp each carries, as raw text.
    let getArtifactCreatedStampsAsync (repositoryId: string) (artifactId: Guid) =
        task {
            let! events = getArtifactEventsAsync repositoryId artifactId

            return
                events
                |> Array.filter (fun artifactEvent -> artifactEvent.Event = ArtifactEventNames.Created)
                |> Array.map (fun created ->
                    match created.Metadata.Properties with
                    | null -> None
                    | properties ->
                        match properties.TryGetValue "PromotionSetId" with
                        | true, value -> Some value
                        | _ -> None)
        }

    /// Reads the exact WorkItem event stream directly from the hosted Cosmos container for durable no-effect assertions.
    let getWorkItemEventsAsync (repositoryId: string) (workItemId: Guid) =
        task {
            let hostState = getSharedHostState ()
            use client = AspireTestHost.createCosmosClient hostState
            let container = client.GetContainer(hostState.CosmosDatabaseName, hostState.CosmosContainerName)

            let query =
                QueryDefinition(
                    "SELECT c.State FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey AND CONTAINS(c.id, @workItemId, true)"
                )
                    .WithParameter("@grainType", "WorkItem")
                    .WithParameter("@partitionKey", Guid.Parse repositoryId)
                    .WithParameter("@workItemId", workItemId.ToString("N"))

            use iterator = container.GetItemQueryIterator<Dictionary<string, obj>>(query)
            let events = ResizeArray<WorkItemEvent>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    match document.TryGetValue "State" with
                    | true, (:? JsonElement as state) ->
                        let persisted = JsonSerializer.Deserialize<List<WorkItemEvent>>(state.GetRawText(), Constants.JsonSerializerOptions)

                        if not (isNull persisted) then
                            events.AddRange(persisted)
                    | _ -> ()

            return events.ToArray()
        }

    /// Checks the exact deterministic TextContent object through the hosted repository storage connection.
    let textContentObjectExistsAsync (repositoryId: string) (textContentId: TextContentId) =
        task {
            let hostState = getSharedHostState ()
            let! containerClient = AspireTestHost.getAzureStorageContainerClientAsync hostState (repositoryId.ToLowerInvariant())

            let blobClient = containerClient.GetBlobClient(StorageKeys.textContentObjectKey textContentId)
            let! exists = blobClient.ExistsAsync()
            return exists.Value
        }

    /// Resolves the exact hosted object for evidence inspection and deliberate retry-negative controls.
    let getTextContentBlobAsync (repositoryId: string) (textContentId: TextContentId) =
        task {
            let hostState = getSharedHostState ()
            let! containerClient = AspireTestHost.getAzureStorageContainerClientAsync hostState (repositoryId.ToLowerInvariant())
            return containerClient.GetBlobClient(StorageKeys.textContentObjectKey textContentId)
        }

    /// Checks original UTF-8 facts and compressed body from a single stored revision, returning its ETag.
    let assertTextContentEvidenceAsync repositoryId (reference: Grace.Types.TextContent.TextContent) (text: string) =
        task {
            let! blob = getTextContentBlobAsync repositoryId reference.TextContentId
            let! response = blob.DownloadStreamingAsync()
            use body = response.Value.Content
            let metadata = response.Value.Details.Metadata
            Assert.That(metadata["grace_textcontent_format"], Is.EqualTo("1"))

            Assert.That(metadata["grace_utf8_byte_length"], Is.EqualTo((Encoding.UTF8.GetByteCount(text)).ToString(Globalization.CultureInfo.InvariantCulture)))

            Assert.That(metadata["grace_blake3_hash"], Is.EqualTo(ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes(text))))
            Assert.That(Grace.Server.TextContentStorage.verifyCompressedText Int32.MaxValue reference body, Is.EqualTo(Ok text: Result<string, string>))
            return response.Value.Details.ETag
        }

    /// Removes one deterministic TextContent object so an exact replay must recreate its immutable storage before succeeding.
    let deleteTextContentObjectAsync (repositoryId: string) (textContentId: TextContentId) =
        task {
            let hostState = getSharedHostState ()
            let! containerClient = AspireTestHost.getAzureStorageContainerClientAsync hostState (repositoryId.ToLowerInvariant())
            let blobClient = containerClient.GetBlobClient(StorageKeys.textContentObjectKey textContentId)
            let! _ = blobClient.DeleteIfExistsAsync()
            return ()
        }

    /// Corrupts one deterministic TextContent object so exact replay cannot report success without verified immutable bytes.
    let overwriteTextContentObjectAsync (repositoryId: string) (textContentId: TextContentId) =
        task {
            let hostState = getSharedHostState ()
            let! containerClient = AspireTestHost.getAzureStorageContainerClientAsync hostState (repositoryId.ToLowerInvariant())
            let blobClient = containerClient.GetBlobClient(StorageKeys.textContentObjectKey textContentId)
            let! properties = blobClient.GetPropertiesAsync()
            use corrupt = new MemoryStream([| 0uy; 1uy; 2uy |])
            let options = Azure.Storage.Blobs.Models.BlobUploadOptions(Metadata = properties.Value.Metadata)
            let! _ = blobClient.UploadAsync(corrupt, options)
            return ()
        }

    /// Reads one reminder through the hosted server so its terminal actor state is observed independently of Artifact cleanup.
    let getReminderAsync (client: HttpClient) (repositoryId: string) (reminderId: Guid) =
        task {
            let parameters = Parameters.Reminder.GetReminderParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.ReminderId <- reminderId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = client.PostAsync("/reminder/get", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            return (deserialize<GraceReturnValue<ReminderDto>> body).ReturnValue
        }

    /// Requires every durable and physical cleanup source to be terminal before hosted proof can converge.
    let terminalAttachmentCleanupObserved linkPresent blobPresent artifactStatePresent reminderStatePresent =
        not linkPresent
        && not blobPresent
        && not artifactStatePresent
        && not reminderStatePresent

    /// Builds a deterministic authenticated client for integration setup fixture for the server integration work Item Integration assertions.
    let createAuthenticatedClient (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Builds a deterministic unauthenticated client for integration setup fixture for the server integration work Item Integration assertions.
    let createUnauthenticatedClient () =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client

    /// Grants repo role needed by authorization-sensitive tests.
    let grantRepoRoleAsync (repositoryId: string) (principalId: string) (roleId: string) =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- "repo"
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authorize/grant-role", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    /// Builds a deterministic repository for integration setup fixture for the server integration work Item Integration assertions.
    let createRepositoryAsync (repositoryNamePrefix: string) =
        task {
            let repositoryId = Guid.NewGuid().ToString()
            let parameters = Parameters.Repository.CreateRepositoryParameters()

            let prefix =
                if String.IsNullOrWhiteSpace(repositoryNamePrefix) then
                    "repo"
                else
                    repositoryNamePrefix.Trim()

            let maxPrefixLength = 31

            let boundedPrefix =
                if prefix.Length > maxPrefixLength then
                    prefix.Substring(0, maxPrefixLength)
                else
                    prefix

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"{boundedPrefix}-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected repository create success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
            else
                ()

            let hostState = getSharedHostState ()
            let! connectionString = AspireTestHost.getAzureStorageConnectionStringAsync hostState
            let serviceClient = BlobServiceClient(connectionString)
            let containerClient = serviceClient.GetBlobContainerClient(repositoryId.ToLowerInvariant())
            let! _ = containerClient.CreateIfNotExistsAsync()
            ()

            return repositoryId
        }

    /// Creates a work item with caller-selected free text and correlation data for replay and empty-description integration proof.
    let createWorkItemWithDescriptionResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemId: string)
        (title: string)
        (description: string)
        (correlationId: string)
        =
        task {
            let parameters = Parameters.WorkItem.CreateWorkItemParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemId
            parameters.Title <- title
            parameters.Description <- description
            parameters.CorrelationId <- correlationId

            use request = new HttpRequestMessage(HttpMethod.Post, "/work/create")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    /// Builds a deterministic work item with ID response for integration setup fixture for the server integration work Item Integration assertions.
    let createWorkItemWithIdResponseAsync (client: HttpClient) (repositoryId: string) (title: string) =
        task {
            let workItemId = Guid.NewGuid().ToString()

            let! response =
                createWorkItemWithDescriptionResponseAsync client repositoryId workItemId title "integration test work item" (generateCorrelationId ())

            return workItemId, response
        }

    /// Builds a deterministic work item response for integration setup fixture for the server integration work Item Integration assertions.
    let createWorkItemResponseAsync (client: HttpClient) (repositoryId: string) (title: string) =
        task {
            let! _, response = createWorkItemWithIdResponseAsync client repositoryId title
            return response
        }

    /// Creates a fixture work item and preserves the server's error body when creation fails.
    let createWorkItemAsync (repositoryId: string) (title: string) =
        task {
            let! workItemId, response = createWorkItemWithIdResponseAsync Client repositoryId title

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                raise (HttpRequestException($"Work item {workItemId} create returned HTTP {int response.StatusCode}: {body}", null, response.StatusCode))

            response.EnsureSuccessStatusCode() |> ignore
            return workItemId
        }

    /// Creates a public repository-owned PromotionSet that work-item link routes may observe.
    let createPromotionSetAsync (repositoryId: string) =
        task {
            let promotionSetId = Guid.NewGuid()
            let targetBranchId = Guid.NewGuid()
            let parameters = Grace.Shared.Parameters.PromotionSet.CreatePromotionSetParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId.ToString()
            parameters.TargetBranchId <- targetBranchId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/promotion-set/create", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return promotionSetId
        }

    /// Creates a Private, ContributorOwned PromotionSet whose audience is the calling contributor and repository admins.
    let createPrivatePromotionSetAsync (client: HttpClient) (repositoryId: string) =
        task {
            let promotionSetId = Guid.NewGuid()
            let parameters = Grace.Shared.Parameters.PromotionSet.CreatePromotionSetParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId.ToString()
            parameters.TargetBranchId <- Guid.NewGuid().ToString()
            parameters.Visibility <- "Private"
            parameters.Ownership <- "ContributorOwned"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/promotion-set/create", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return promotionSetId
        }

    /// Defines update work item response behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let updateWorkItemResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let parameters = Parameters.WorkItem.UpdateWorkItemParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.Title <- $"Updated {Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/update", createJsonContent parameters)
        }

    /// Sets one work-item description through the public route with caller-selected correlation data for replay proof.
    let setWorkItemDescriptionWithCorrelationResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (text: string)
        (correlationId: string)
        =
        task {
            let parameters = Parameters.WorkItem.SetWorkItemDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.Text <- text
            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/description/set")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    /// Sets one work-item description through the public route for hosted integration scenarios.
    let setWorkItemDescriptionResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (text: string) =
        setWorkItemDescriptionWithCorrelationResponseAsync client repositoryId workItemIdentifier text (generateCorrelationId ())

    /// Sets one description with independent caller cancellation and the private post-upload rendezvous.
    let setWorkItemDescriptionWithGateResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (text: string)
        (correlationId: string)
        (gatePort: int)
        (cancellationToken: CancellationToken)
        =
        task {
            let parameters = Parameters.WorkItem.SetWorkItemDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.Text <- text
            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/description/set")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Headers.Add("X-Grace-Test-Description-Clear-Gate-Port", string gatePort)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request, cancellationToken)
        }

    /// Clears one work-item description through the public route with caller-selected correlation data for replay proof.
    let clearWorkItemDescriptionWithCorrelationResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (correlationId: string) =
        task {
            let parameters = Parameters.WorkItem.ClearWorkItemDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/description/clear")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    /// Clears one description while selecting the private ephemeral hosted-race rendezvous.
    let clearWorkItemDescriptionWithGateResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (correlationId: string)
        (gatePort: int)
        =
        task {
            let parameters = Parameters.WorkItem.ClearWorkItemDescriptionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/description/clear")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Headers.Add("X-Grace-Test-Description-Clear-Gate-Port", string gatePort)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    /// Clears one work-item description through the public route for hosted integration scenarios.
    let clearWorkItemDescriptionResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        clearWorkItemDescriptionWithCorrelationResponseAsync client repositoryId workItemIdentifier (generateCorrelationId ())

    /// Gets work item response from the running test server.
    let getWorkItemResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let parameters = Parameters.WorkItem.GetWorkItemParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/get", createJsonContent parameters)
        }

    /// Gets work item DTO from the running test server.
    let getWorkItemDtoAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let! response = getWorkItemResponseAsync client repositoryId workItemIdentifier
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<WorkItemDto>> response
            return returnValue.ReturnValue
        }

    /// Gets work item links from the running test server.
    let getWorkItemLinksAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let parameters = Parameters.WorkItem.GetWorkItemLinksParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = client.PostAsync("/work/links/list", createJsonContent parameters)

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected links/list success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
                return WorkItemLinksDto.Default
            else
                let! returnValue = deserializeContent<GraceReturnValue<WorkItemLinksDto>> response
                return returnValue.ReturnValue
        }

    /// Lists work item attachments response from the running test server.
    let listWorkItemAttachmentsResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let parameters = Parameters.WorkItem.ListWorkItemAttachmentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/attachments/list", createJsonContent parameters)
        }

    /// Lists work item attachments from the running test server.
    let listWorkItemAttachmentsAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let! response = listWorkItemAttachmentsResponseAsync client repositoryId workItemIdentifier

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected attachments/list success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
                return Parameters.WorkItem.ListWorkItemAttachmentsResult()
            else
                let! returnValue = deserializeContent<GraceReturnValue<Parameters.WorkItem.ListWorkItemAttachmentsResult>> response
                return returnValue.ReturnValue
        }

    /// Defines show work item attachment response behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let showWorkItemAttachmentResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (attachmentType: string) (latest: bool) =
        task {
            let parameters = Parameters.WorkItem.ShowWorkItemAttachmentParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.AttachmentType <- attachmentType
            parameters.Latest <- latest
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/attachments/show", createJsonContent parameters)
        }

    /// Defines show work item attachment behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let showWorkItemAttachmentAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (attachmentType: string) (latest: bool) =
        task {
            let! response = showWorkItemAttachmentResponseAsync client repositoryId workItemIdentifier attachmentType latest

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected attachments/show success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
                return Parameters.WorkItem.ShowWorkItemAttachmentResult()
            else
                let! returnValue = deserializeContent<GraceReturnValue<Parameters.WorkItem.ShowWorkItemAttachmentResult>> response
                return returnValue.ReturnValue
        }

    /// Downloads work item attachment response through storage test infrastructure.
    let downloadWorkItemAttachmentResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let parameters = Parameters.WorkItem.DownloadWorkItemAttachmentParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/attachments/download", createJsonContent parameters)
        }

    /// Downloads work item attachment through storage test infrastructure.
    let downloadWorkItemAttachmentAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let! response = downloadWorkItemAttachmentResponseAsync client repositoryId workItemIdentifier artifactId

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected attachments/download success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
                return Parameters.WorkItem.DownloadWorkItemAttachmentResult()
            else
                let! returnValue = deserializeContent<GraceReturnValue<Parameters.WorkItem.DownloadWorkItemAttachmentResult>> response
                return returnValue.ReturnValue
        }

    /// Posts a logical deletion request for one work-item attachment and returns the raw response.
    let deleteWorkItemAttachmentResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) deleteReason =
        task {
            let parameters = Parameters.WorkItem.DeleteWorkItemAttachmentParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.DeleteReason <- deleteReason
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/attachments/delete", createJsonContent parameters)
        }

    /// Requests logical deletion for one exact owned work-item attachment.
    let deleteWorkItemAttachmentAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) deleteReason =
        task {
            let! response = deleteWorkItemAttachmentResponseAsync client repositoryId workItemIdentifier artifactId deleteReason
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return deserialize<GraceReturnValue<ArtifactDeletionResult>> body
        }

    /// Posts a recovery request for one work-item attachment and returns the raw response.
    let undeleteWorkItemAttachmentResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let parameters = Parameters.WorkItem.UndeleteWorkItemAttachmentParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/attachments/undelete", createJsonContent parameters)
        }

    /// Requests recovery for one exact owned work-item attachment.
    let undeleteWorkItemAttachmentAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let! response = undeleteWorkItemAttachmentResponseAsync client repositoryId workItemIdentifier artifactId
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    /// Sets the repository retention duration used by attachment deletion scheduling.
    let setLogicalDeleteDaysAsync (client: HttpClient) (repositoryId: string) (days: single) =
        task {
            let parameters =
                dict
                    [
                        "OwnerId", box ownerId
                        "OrganizationId", box organizationId
                        "RepositoryId", box repositoryId
                        "LogicalDeleteDays", box days
                        "CorrelationId", box (generateCorrelationId ())
                    ]

            let! response = client.PostAsync("/repository/setLogicalDeleteDays", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
        }

    let addSummaryResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (summaryContent: string)
        (promptContent: string option)
        (promptOrigin: string option)
        (summaryArtifactIdOverride: string option)
        (correlationId: string)
        =
        task {
            let parameters = Parameters.WorkItem.AddSummaryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.SummaryContent <- summaryContent
            parameters.SummaryMimeType <- "text/markdown"
            parameters.PromptContent <- promptContent |> Option.defaultValue String.Empty
            parameters.PromptMimeType <- if promptContent.IsSome then "text/markdown" else String.Empty
            parameters.PromptOrigin <- promptOrigin |> Option.defaultValue String.Empty

            parameters.SummaryArtifactId <- summaryArtifactIdOverride |> Option.defaultValue String.Empty

            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/add-summary")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    let addSummaryAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (summaryContent: string)
        (promptContent: string option)
        (promptOrigin: string option)
        (correlationId: string)
        =
        task {
            let! response = addSummaryResponseAsync client repositoryId workItemIdentifier summaryContent promptContent promptOrigin None correlationId

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected add-summary success but got {(int response.StatusCode)} {response.StatusCode}: {body}")
                return Parameters.WorkItem.AddSummaryResult()
            else
                let! returnValue = deserializeContent<GraceReturnValue<Parameters.WorkItem.AddSummaryResult>> response
                return returnValue.ReturnValue
        }

    /// Posts one add-summary request with a fixed summary and prompt, under the given correlation ID and optional source
    /// PromotionSet, and returns the raw response. Identical bytes let several requests share one correlation ID.
    let addSourcedSummaryResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (workItemIdentifier: string)
        (promotionSetId: Guid option)
        (correlationId: string)
        =
        task {
            let parameters = Parameters.WorkItem.AddSummaryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.SummaryContent <- "# Summary\nPrivate source work"
            parameters.SummaryMimeType <- "text/markdown"
            parameters.PromptContent <- "# Prompt\nPrivate source work"
            parameters.PromptMimeType <- "text/markdown"

            parameters.PromotionSetId <- promotionSetId |> Option.map string |> Option.defaultValue String.Empty

            parameters.CorrelationId <- correlationId
            use request = new HttpRequestMessage(HttpMethod.Post, "/work/add-summary")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            return! client.SendAsync(request)
        }

    /// Adds a summary and prompt whose source work is the named PromotionSet, as one add-summary request.
    let addSummaryForPromotionSetAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (promotionSetId: Guid) =
        task {
            let! response = addSourcedSummaryResponseAsync client repositoryId workItemIdentifier (Some promotionSetId) (generateCorrelationId ())
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            let returnValue = deserialize<GraceReturnValue<Parameters.WorkItem.AddSummaryResult>> body
            return returnValue.ReturnValue
        }

    /// Gets artifact download URI from the running test server.
    let getArtifactDownloadUriAsync (client: HttpClient) (repositoryId: string) (artifactId: Guid) =
        task {
            let correlationId = generateCorrelationId ()

            let route =
                $"/artifact/{artifactId}/download-uri?ownerId={ownerId}&organizationId={organizationId}&repositoryId={repositoryId}&correlationId={correlationId}"

            let! response = client.GetAsync(route)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<ArtifactDownloadUriResult>> response
            return returnValue.ReturnValue.DownloadUri
        }

    /// Gets artifact download URI response from the running test server.
    let getArtifactDownloadUriResponseAsync (client: HttpClient) (repositoryId: string) (artifactId: Guid) =
        task {
            let correlationId = generateCorrelationId ()

            let route =
                $"/artifact/{artifactId}/download-uri?ownerId={ownerId}&organizationId={organizationId}&repositoryId={repositoryId}&correlationId={correlationId}"

            return! client.GetAsync(route)
        }

    /// Defines link reference behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let linkReferenceAsync (repositoryId: string) (workItemIdentifier: string) (referenceId: Guid) =
        task {
            let parameters = Parameters.WorkItem.LinkReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ReferenceId <- referenceId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/work/link/reference", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Defines link promotion set behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let linkPromotionSetAsync (repositoryId: string) (workItemIdentifier: string) (promotionSetId: Guid) =
        task {
            let parameters = Parameters.WorkItem.LinkPromotionSetParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.PromotionSetId <- promotionSetId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/work/link/promotion-set", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    let createArtifactResponseAsync
        (client: HttpClient)
        (repositoryId: string)
        (artifactType: string)
        (mimeType: string)
        (size: int64)
        (artifactId: Guid option)
        =
        task {
            let parameters = Parameters.Artifact.CreateArtifactParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId

            parameters.ArtifactId <- artifactId |> Option.map string |> Option.defaultValue String.Empty

            parameters.ArtifactType <- artifactType
            parameters.MimeType <- mimeType
            parameters.Size <- size
            parameters.Sha256 <- ""
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/artifact/create", createJsonContent parameters)
        }

    /// Builds a deterministic artifact for integration setup fixture for the server integration work Item Integration assertions.
    let createArtifactAsync (repositoryId: string) (artifactType: string) =
        task {
            let! response = createArtifactResponseAsync Client repositoryId artifactType "text/plain" 16L None
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<ArtifactCreateResult>> response
            return returnValue.ReturnValue.ArtifactId
        }

    let createArtifactResultAsync
        (client: HttpClient)
        (repositoryId: string)
        (artifactType: string)
        (mimeType: string)
        (payload: byte array)
        (artifactId: Guid option)
        =
        task {
            let! response = createArtifactResponseAsync client repositoryId artifactType mimeType (int64 payload.Length) artifactId

            if not response.IsSuccessStatusCode then
                let! body = response.Content.ReadAsStringAsync()
                Assert.Fail($"Expected artifact create success but got {response.StatusCode}: {body}")

            let! returnValue = deserializeContent<GraceReturnValue<ArtifactCreateResult>> response
            return returnValue.ReturnValue
        }

    /// Defines link artifact behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let linkArtifactAsync (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let parameters = Parameters.WorkItem.LinkArtifactParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/work/link/artifact", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
        }

    /// Defines link artifact response behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let linkArtifactResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let parameters = Parameters.WorkItem.LinkArtifactParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/work/link/artifact", createJsonContent parameters)
        }

    /// Gets links response from the running test server.
    let getLinksResponseAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) =
        task {
            let parameters = Parameters.WorkItem.GetWorkItemLinksParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/work/links/list", createJsonContent parameters)
        }

    /// Defines remove reference link behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let removeReferenceLinkAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (referenceId: Guid) =
        task {
            let parameters = Parameters.WorkItem.RemoveReferenceLinkParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ReferenceId <- referenceId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/links/remove/reference", createJsonContent parameters)
        }

    /// Defines remove promotion set link behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let removePromotionSetLinkAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (promotionSetId: Guid) =
        task {
            let parameters = Parameters.WorkItem.RemovePromotionSetLinkParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.PromotionSetId <- promotionSetId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/links/remove/promotion-set", createJsonContent parameters)
        }

    /// Defines remove artifact link behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let removeArtifactLinkAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactId: Guid) =
        task {
            let parameters = Parameters.WorkItem.RemoveArtifactLinkParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactId <- artifactId.ToString()
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/links/remove/artifact", createJsonContent parameters)
        }

    /// Defines remove artifact type links behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let removeArtifactTypeLinksAsync (client: HttpClient) (repositoryId: string) (workItemIdentifier: string) (artifactType: string) =
        task {
            let parameters = Parameters.WorkItem.RemoveArtifactTypeLinksParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.ArtifactType <- artifactType
            parameters.CorrelationId <- generateCorrelationId ()
            return! client.PostAsync("/work/links/remove/artifact-type", createJsonContent parameters)
        }

    /// Uploads bytes with SAS through storage test infrastructure.
    let uploadBytesWithSasAsync (uploadUri: Uri) (payload: byte array) =
        task {
            let blobClient = Azure.Storage.Blobs.Specialized.BlockBlobClient(uploadUri)
            use stream = new System.IO.MemoryStream(payload, writable = false)
            let options = Azure.Storage.Blobs.Models.BlobUploadOptions()
            let! _ = blobClient.UploadAsync(stream, options)
            ()
        }

    /// Downloads bytes with SAS through storage test infrastructure.
    let downloadBytesWithSasAsync (downloadUri: string) =
        task {
            let blobClient = BlobClient(Uri downloadUri)
            let! response = blobClient.DownloadContentAsync()
            return response.Value.Content.ToArray()
        }

    /// Builds a deterministic personal access token for integration setup fixture for the server integration work Item Integration assertions.
    let createPersonalAccessTokenAsync () =
        task {
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"workitem-sdk-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore
            let! returnValue = deserializeContent<GraceReturnValue<PersonalAccessTokenCreated>> response
            return returnValue.ReturnValue.Token
        }

    /// Runs an SDK assertion against a real temporary repository configuration and restores process-global configuration state.
    let withExplicitSdkConfigurationForServerAsync (testBody: unit -> Task<'T>) =
        task {
            let root = Path.Combine(Path.GetTempPath(), $"grace-workitem-sdk-{Guid.NewGuid():N}")
            let configurationDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
            let configurationPath = Path.Combine(configurationDirectory, Constants.GraceConfigFileName)
            let previousDirectory = Environment.CurrentDirectory

            try
                Directory.CreateDirectory(configurationDirectory) |> ignore

                let configuration = GraceConfiguration()
                configuration.ServerUri <- graceServerBaseAddress
                saveConfigFile configurationPath configuration
                Environment.CurrentDirectory <- root
                resetConfiguration ()

                let loadedConfiguration = Current()
                Assert.That(loadedConfiguration.ServerUri, Is.EqualTo(graceServerBaseAddress))

                return! testBody ()
            finally
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.CurrentDirectory <- previousDirectory
                resetConfiguration ()

                if Directory.Exists(root) then
                    try
                        Directory.Delete(root, true)
                    with _ ->
                        ()
        }

    /// Defines configure SDK for server behavior for the surrounding tests used by the server integration work Item Integration scenario.
    let configureSdkForServerAsync () =
        task {
            let configuration = Current()
            configuration.ServerUri <- graceServerBaseAddress

            let! token = createPersonalAccessTokenAsync ()

            Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })
        }

/// Covers work item number and links scenarios.
[<Parallelizable(ParallelScope.Self)>]
type WorkItemNumberAndLinksIntegrationTests() =

    /// Verifies create, exact replay, separate set identity and clear preserve original evidence and old objects.
    [<TestCase("é😀")>]
    [<TestCase("boundary")>]
    member _.DescriptionLifecyclePreservesOriginalBlobEvidence(sample: string) =
        task {
            let text = if sample = "boundary" then String.replicate 65_536 "😀" else sample
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-text-evidence"
            let workItemId = Guid.NewGuid().ToString()
            let createCorrelation = generateCorrelationId ()

            use! created =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync Client repositoryId workItemId "text evidence" text createCorrelation

            let! createdBody = created.Content.ReadAsStringAsync()
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), createdBody)

            let createdReference =
                (Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryId) (Guid.Parse workItemId) createCorrelation text).TextContent.Value

            let! createETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId createdReference text

            use! replay =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync Client repositoryId workItemId "text evidence" text createCorrelation

            let! replayBody = replay.Content.ReadAsStringAsync()
            Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.OK), replayBody)
            let! replayETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId createdReference text
            Assert.That(replayETag, Is.EqualTo(createETag))
            let setCorrelation = generateCorrelationId ()
            use! setResult = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text setCorrelation
            let! setResultBody = setResult.Content.ReadAsStringAsync()
            Assert.That(setResult.StatusCode, Is.EqualTo(HttpStatusCode.OK), setResultBody)

            let setReference =
                (Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryId) (Guid.Parse workItemId) setCorrelation text).TextContent.Value

            Assert.That(setReference.TextContentId, Is.Not.EqualTo(createdReference.TextContentId))
            let! setETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId setReference text
            use! setReplay = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text setCorrelation
            let! setReplayBody = setReplay.Content.ReadAsStringAsync()
            Assert.That(setReplay.StatusCode, Is.EqualTo(HttpStatusCode.OK), setReplayBody)
            let! setReplayETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId setReference text
            Assert.That(setReplayETag, Is.EqualTo(setETag))
            use! cleared = WorkItemIntegrationHelpers.clearWorkItemDescriptionResponseAsync Client repositoryId workItemId
            let! clearedBody = cleared.Content.ReadAsStringAsync()
            Assert.That(cleared.StatusCode, Is.EqualTo(HttpStatusCode.OK), clearedBody)
            let! retainedCreateETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId createdReference text
            let! retainedSetETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId setReference text
            Assert.That(retainedCreateETag, Is.EqualTo(createETag))
            Assert.That(retainedSetETag, Is.EqualTo(setETag))
        }

    /// Rejects metadata-less, unsupported and conflicting stored evidence on replay while event-backed reads still work.
    [<TestCase("grace_textcontent_format", "")>]
    [<TestCase("grace_textcontent_format", "2")>]
    [<TestCase("grace_utf8_byte_length", "six")>]
    [<TestCase("grace_utf8_byte_length", "7")>]
    [<TestCase("grace_blake3_hash", "bad-hash")>]
    member _.DescriptionReplayRejectsMetadataWithoutRepair(key: string, value: string) =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-text-evidence-negative"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "metadata rejection"
            let correlation = generateCorrelationId ()
            let text = "é😀"
            use! first = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlation
            let! firstBody = first.Content.ReadAsStringAsync()
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstBody)

            let reference =
                (Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryId) (Guid.Parse workItemId) correlation text).TextContent.Value

            let! _ = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId reference text
            let! blob = WorkItemIntegrationHelpers.getTextContentBlobAsync repositoryId reference.TextContentId
            let! properties = blob.GetPropertiesAsync()
            let metadata = Dictionary<string, string>(properties.Value.Metadata)
            if value = "" then metadata.Clear() else metadata[key] <- value
            let! mutation = blob.SetMetadataAsync(metadata)
            let! read = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(read.Description, Is.EqualTo(text))
            let! beforeEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)
            use! replay = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlation
            let! replayBody = replay.Content.ReadAsStringAsync()
            Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), replayBody)
            Assert.That(replayBody, Does.Contain("metadata verification failed"))
            let! after = blob.DownloadStreamingAsync()
            use body = after.Value.Content
            Assert.That(after.Value.Details.ETag, Is.EqualTo(mutation.Value.ETag))
            Assert.That(after.Value.Details.Metadata, Is.EquivalentTo(metadata))
            Assert.That(Grace.Server.TextContentStorage.verifyCompressedText 65_536 reference body, Is.EqualTo(Ok text: Result<string, string>))
            let! afterEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)
            Assert.That(afterEvents.Length, Is.EqualTo(beforeEvents.Length))
        }

    /// Retains uploaded evidence when the caller cancels before receiving a response, then converges to one accepted append on retry.
    [<Test; NonParallelizable>]
    member _.DescriptionCallerCancellationRetainsEvidenceForRetry() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-text-evidence-uncertain"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "uncertain text evidence"
            let correlation = generateCorrelationId ()
            let text = "unacknowledged é😀"

            let reference =
                (Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryId) (Guid.Parse workItemId) correlation text).TextContent.Value

            let! beforeEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)
            let gatePort, listener = AspireTestHost.getDescriptionClearPreAppendTestGate ()
            use gate = WorkItemIntegrationHelpers.DescriptionClearPreAppendGate.Create(listener, 1)
            use callerCancellation = new CancellationTokenSource()

            let pending =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithGateResponseAsync
                    Client
                    repositoryId
                    workItemId
                    text
                    correlation
                    gatePort
                    callerCancellation.Token

            let! entered = gate.WaitForFreshOperationsAsync()
            Assert.That(entered, Is.EqualTo(box [| "fresh-description-operation" |]))
            let! beforeETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId reference text
            callerCancellation.Cancel()

            let! callerObservedCancellation =
                task {
                    try
                        use! response = pending
                        return false
                    with :? OperationCanceledException ->
                        return true
                }

            Assert.That(callerObservedCancellation, Is.True, "The caller must lose the response after the upload is inspected and before the gate releases.")
            let! blockedEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)
            Assert.That(blockedEvents.Length, Is.EqualTo(beforeEvents.Length), "The independent gate still blocks append at this point.")
            let! afterETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId reference text
            Assert.That(afterETag, Is.EqualTo(beforeETag))
            do! gate.ReleaseAsync()
            use! retry = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlation
            let! retryBody = retry.Content.ReadAsStringAsync()
            Assert.That(retry.StatusCode, Is.EqualTo(HttpStatusCode.OK), retryBody)
            let! retryETag = WorkItemIntegrationHelpers.assertTextContentEvidenceAsync repositoryId reference text
            Assert.That(retryETag, Is.EqualTo(beforeETag))
            let! acceptedEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)
            Assert.That(acceptedEvents.Length, Is.EqualTo(beforeEvents.Length + 1))

            let acceptedDescriptions =
                acceptedEvents
                |> Array.choose (fun event ->
                    match event.Event with
                    | DescriptionSet description when description.TextContent = Some reference -> Some description
                    | _ -> None)

            Assert.That(acceptedDescriptions, Has.Length.EqualTo(1))
        }

    /// Verifies that immutable description writes hydrate the final accepted append for GUID and numeric reads.
    [<Test>]
    member _.DescriptionSetHydratesTheLastAcceptedAppend() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-set"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "description set"
            let! created = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            let! firstResponse = WorkItemIntegrationHelpers.setWorkItemDescriptionResponseAsync Client repositoryId workItemId "# First description"

            firstResponse.EnsureSuccessStatusCode() |> ignore

            let! byGuid = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            let! secondResponse =
                WorkItemIntegrationHelpers.setWorkItemDescriptionResponseAsync Client repositoryId (byGuid.WorkItemNumber.ToString()) "# Final description"

            secondResponse.EnsureSuccessStatusCode() |> ignore

            let! byNumber = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId (byGuid.WorkItemNumber.ToString())

            Assert.That(created.Description, Is.EqualTo("integration test work item"))
            Assert.That(byGuid.Description, Is.EqualTo("# First description"))
            Assert.That(byNumber.Description, Is.EqualTo("# Final description"))
        }

    /// Verifies clear appends empty descriptions without Blob effects, retains prior content, and permits a later set.
    [<Test>]
    member _.DescriptionClearRetainsPriorContentAndUsesAppendOrder() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-clear"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "description clear"
            let workItemGuid = Guid.Parse workItemId
            let setCorrelationId = "corr-description-clear-set"
            let clearCorrelationId = "corr-description-clear-first"
            let secondClearCorrelationId = "corr-description-clear-second"
            let originalText = "retained description"

            let! setResponse =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId originalText setCorrelationId

            setResponse.EnsureSuccessStatusCode() |> ignore

            let! beforeClear = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            let expectedSetDescriptionId, expectedSetTextContentId =
                Grace.Server.TextContentStorage.createIds (Guid.Parse repositoryId) workItemGuid setCorrelationId

            Assert.That(beforeClear.Description, Is.EqualTo(originalText))

            let! persistedTextObjectExistsBeforeClear = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId expectedSetTextContentId

            let! firstClear = WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId clearCorrelationId

            let! conflictingClear =
                WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId setCorrelationId

            let! exactClearRetry =
                WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId clearCorrelationId

            let! afterFirstClear = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            let! secondClear =
                WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryId
                    (afterFirstClear.WorkItemNumber.ToString())
                    secondClearCorrelationId

            let! afterClear = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let! eventsAfterClear = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            let persistedSetDescription =
                eventsAfterClear
                |> Array.pick (fun workItemEvent ->
                    match workItemEvent.Event with
                    | DescriptionSet description -> Some description
                    | _ -> None)

            let persistedTextContent =
                match persistedSetDescription.TextContent with
                | Some textContent -> textContent
                | None -> failwith "The persisted DescriptionSet event must retain its text-content reference."

            let! persistedTextObjectExistsAfterClear = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId persistedTextContent.TextContentId

            Assert.That(persistedSetDescription.DescriptionId, Is.EqualTo(expectedSetDescriptionId))
            Assert.That(persistedTextContent.TextContentId, Is.EqualTo(expectedSetTextContentId))
            Assert.That(persistedTextObjectExistsBeforeClear, Is.True)
            Assert.That(persistedTextObjectExistsAfterClear, Is.True)

            let! finalSet = WorkItemIntegrationHelpers.setWorkItemDescriptionResponseAsync Client repositoryId workItemId "set after clear"

            let! afterSet = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId (afterClear.WorkItemNumber.ToString())
            let! eventsAfterSet = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            let! supersededClearRetry =
                WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId clearCorrelationId

            let _, expectedClearTextContentId = Grace.Server.TextContentStorage.createIds (Guid.Parse repositoryId) workItemGuid clearCorrelationId

            firstClear.EnsureSuccessStatusCode() |> ignore

            exactClearRetry.EnsureSuccessStatusCode() |> ignore

            secondClear.EnsureSuccessStatusCode() |> ignore
            finalSet.EnsureSuccessStatusCode() |> ignore
            Assert.That(conflictingClear.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(supersededClearRetry.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(beforeClear.Description, Is.EqualTo(originalText))
            Assert.That(afterClear.Description, Is.EqualTo(String.Empty))

            let clearDescriptions =
                eventsAfterClear
                |> Array.choose (fun workItemEvent ->
                    match workItemEvent.Event with
                    | DescriptionCleared description -> Some description
                    | _ -> None)

            Assert.That(clearDescriptions, Has.Length.EqualTo(2))
            Assert.That(clearDescriptions[0].DescriptionId, Is.Not.EqualTo(clearDescriptions[1].DescriptionId))

            let! clearObjectExists = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId expectedClearTextContentId

            Assert.That(clearObjectExists, Is.False)
            Assert.That(eventsAfterSet.Length, Is.EqualTo(eventsAfterClear.Length + 1))
            Assert.That(afterSet.Description, Is.EqualTo("set after clear"))
        }

    /// Verifies two post-precheck clear requests force an actor duplicate and reclassify it from durable current state.
    [<Test; NonParallelizable>]
    member _.OverlappingExactDescriptionClearRetriesReturnSuccess() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-clear-overlap"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "description clear overlap"
            let workItemGuid = Guid.Parse workItemId
            let correlationId = "corr-description-clear-overlap"

            let gatePort, gateListener = AspireTestHost.getDescriptionClearPreAppendTestGate ()
            use gate = WorkItemIntegrationHelpers.DescriptionClearPreAppendGate.Create(gateListener, 2)

            let requests =
                [|
                    WorkItemIntegrationHelpers.clearWorkItemDescriptionWithGateResponseAsync Client repositoryId workItemId correlationId gatePort
                    WorkItemIntegrationHelpers.clearWorkItemDescriptionWithGateResponseAsync Client repositoryId workItemId correlationId gatePort
                |]

            let! freshOperations = gate.WaitForFreshOperationsAsync()

            Assert.That(freshOperations, Has.Length.EqualTo(2))

            Assert.That(
                freshOperations
                |> Array.forall (fun operation -> operation = "fresh-description-operation"),
                Is.True
            )

            do! gate.ReleaseAsync()

            let! responses = Task.WhenAll requests

            let! responseBodies =
                responses
                |> Array.map (fun response -> response.Content.ReadAsStringAsync())
                |> Task.WhenAll

            let failedResponses =
                responses
                |> Array.mapi (fun index response ->
                    if response.StatusCode = HttpStatusCode.OK then
                        None
                    else
                        Some $"request {index} returned {response.StatusCode}: {responseBodies[index]}")
                |> Array.choose id

            Assert.That(failedResponses, Is.Empty, String.Join(Environment.NewLine, failedResponses))

            let! outcomes = gate.ReadOutcomesAsync()
            Assert.That(outcomes, Does.Contain("append-succeeded"))
            Assert.That(outcomes, Does.Contain("duplicate-result-reclassified"))

            let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let! events = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            let clearDescriptions =
                events
                |> Array.choose (fun workItemEvent ->
                    match workItemEvent.Event with
                    | DescriptionCleared description -> Some description
                    | _ -> None)

            Assert.That(workItem.Description, Is.EqualTo(String.Empty))
            Assert.That(clearDescriptions, Has.Length.EqualTo(1))

            (gate :> IDisposable).Dispose()

            let recreatedGatePort, recreatedGateListener = AspireTestHost.getDescriptionClearPreAppendTestGate ()

            Assert.That(recreatedGatePort, Is.EqualTo(gatePort))
            Assert.That(Object.ReferenceEquals(recreatedGateListener, gateListener), Is.False)

            AspireTestHost.releaseDescriptionClearPreAppendTestGate recreatedGateListener
        }

    /// Verifies an empty create returns no hydrated text and bypasses the immutable description reference path.
    [<Test>]
    member _.CreateWithoutDescriptionReturnsEmptyText() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-empty"
            let workItemId = Guid.NewGuid().ToString()
            let correlationId = "corr-empty-description"

            let! createResponse =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "empty description"
                    String.Empty
                    correlationId

            createResponse.EnsureSuccessStatusCode() |> ignore

            let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let! events = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)

            let expectedTextContent =
                Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryId) (Guid.Parse workItemId) correlationId String.Empty
                |> fun description -> description.TextContent.Value

            let! textObjectExists = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId expectedTextContent.TextContentId

            Assert.That(workItem.Description, Is.EqualTo(String.Empty))
            Assert.That(events, Has.Length.EqualTo(1))

            match events[0].Event with
            | Created(_, _, _, _, _, _, None) -> ()
            | _ -> Assert.Fail("An empty create must persist only a Created event without a Description reference.")

            Assert.That(textObjectExists, Is.False)
        }

    /// Verifies a work-item GUID cannot reveal or change a description through a different repository request.
    [<Test>]
    member _.DescriptionGuidRejectsCrossRepositoryReadAndWrite() =
        task {
            let! repositoryA = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-repository-a"
            let! repositoryB = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-repository-b"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryA "repository-bound description"
            let workItemGuid = Guid.Parse workItemId
            let crossRepositoryText = "must not be written"
            let crossRepositoryCorrelationId = "corr-cross-repository-description"
            let! eventsBefore = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryA workItemGuid

            let! crossRepositorySet =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryB
                    workItemId
                    crossRepositoryText
                    crossRepositoryCorrelationId

            let! crossRepositoryClear =
                WorkItemIntegrationHelpers.clearWorkItemDescriptionWithCorrelationResponseAsync Client repositoryB workItemId "corr-cross-repository-clear"

            let! crossRepositoryGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync Client repositoryB workItemId
            let! original = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryA workItemId
            let! eventsAfter = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryA workItemGuid

            let requestRepositoryTextContent =
                Grace.Server.TextContentStorage.createDescription (Guid.Parse repositoryB) workItemGuid crossRepositoryCorrelationId crossRepositoryText
                |> fun description -> description.TextContent.Value

            let! requestRepositoryTextObjectExists =
                WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryB requestRepositoryTextContent.TextContentId

            Assert.That(crossRepositorySet.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(crossRepositoryClear.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(crossRepositoryGet.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! setError = deserializeContent<GraceError> crossRepositorySet
            let! clearError = deserializeContent<GraceError> crossRepositoryClear
            let! getError = deserializeContent<GraceError> crossRepositoryGet

            Assert.That(setError.Error, Is.EqualTo(WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist))
            Assert.That(clearError.Error, Is.EqualTo(WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist))
            Assert.That(getError.Error, Is.EqualTo(WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist))
            Assert.That(original.Description, Is.EqualTo("integration test work item"))
            Assert.That(eventsAfter, Is.EqualTo<WorkItemEvent>(eventsBefore))
            Assert.That(requestRepositoryTextObjectExists, Is.False)
        }

    /// Verifies create and set retries converge only for the current matching event and immutable description reference.
    [<Test>]
    member _.DescriptionRetriesRejectConflictingAndSupersededCorrelations() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-retry"
            let workItemId = Guid.NewGuid().ToString()
            let createCorrelationId = "corr-create-description-retry"

            let! createResponse =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "retry create"
                    "created description"
                    createCorrelationId

            let! exactCreateRetry =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "retry create"
                    "created description"
                    createCorrelationId

            let! conflictingCreateRetry =
                WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "retry create"
                    "conflicting created description"
                    createCorrelationId

            let setCorrelationId = "corr-set-description-retry"

            let! setResponse =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "first set description"
                    setCorrelationId

            let! exactSetRetry =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "first set description"
                    setCorrelationId

            let! laterAppend =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "later set description"
                    "corr-set-description-later"

            let! supersededSetRetry =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync
                    Client
                    repositoryId
                    workItemId
                    "first set description"
                    setCorrelationId

            let! current = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            createResponse.EnsureSuccessStatusCode() |> ignore

            exactCreateRetry.EnsureSuccessStatusCode() |> ignore

            setResponse.EnsureSuccessStatusCode() |> ignore
            exactSetRetry.EnsureSuccessStatusCode() |> ignore
            laterAppend.EnsureSuccessStatusCode() |> ignore
            Assert.That(conflictingCreateRetry.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(supersededSetRetry.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(current.Description, Is.EqualTo("later set description"))
        }

    /// Verifies exact description replay recreates only a missing deterministic object and rejects corruption without appending another event.
    [<Test>]
    member _.ExactDescriptionReplayRecreatesMissingStorageAndRejectsCorruption() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-replay-storage"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "description replay storage"
            let correlationId = "corr-description-replay-storage"
            let text = "immutable replay text"
            let workItemGuid = Guid.Parse workItemId
            let _, textContentId = Grace.Server.TextContentStorage.createIds (Guid.Parse repositoryId) workItemGuid correlationId

            let! firstSet = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlationId
            firstSet.EnsureSuccessStatusCode() |> ignore
            let! eventsBeforeReplay = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            do! WorkItemIntegrationHelpers.deleteTextContentObjectAsync repositoryId textContentId
            let! missingReplay = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlationId
            missingReplay.EnsureSuccessStatusCode() |> ignore
            let! recreated = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId textContentId
            let! hydratedAfterRecreate = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            do! WorkItemIntegrationHelpers.overwriteTextContentObjectAsync repositoryId textContentId
            let! corruptReplay = WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlationId
            let! eventsAfterCorruptReplay = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            Assert.That(recreated, Is.True)
            Assert.That(hydratedAfterRecreate.Description, Is.EqualTo(text))
            Assert.That(corruptReplay.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(eventsAfterCorruptReplay, Is.EqualTo<WorkItemEvent>(eventsBeforeReplay))
        }

    /// Verifies exact create replay verifies immutable storage, recreates only a missing object, and rejects corruption without another event.
    [<Test>]
    member _.ExactCreateDescriptionReplayRecreatesMissingStorageAndRejectsCorruption() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-create-description-replay-storage"
            let workItemId = Guid.NewGuid().ToString()
            let workItemGuid = Guid.Parse workItemId
            let correlationId = "corr-create-description-replay-storage"
            let title = "create replay storage"
            let text = "immutable create replay text"
            let _, textContentId = Grace.Server.TextContentStorage.createIds (Guid.Parse repositoryId) workItemGuid correlationId

            let! firstCreate = WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync Client repositoryId workItemId title text correlationId

            firstCreate.EnsureSuccessStatusCode() |> ignore
            let! eventsBeforeReplay = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            do! WorkItemIntegrationHelpers.deleteTextContentObjectAsync repositoryId textContentId

            let! missingReplay = WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync Client repositoryId workItemId title text correlationId

            missingReplay.EnsureSuccessStatusCode() |> ignore
            let! recreated = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId textContentId
            let! hydratedAfterRecreate = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            do! WorkItemIntegrationHelpers.overwriteTextContentObjectAsync repositoryId textContentId

            let! corruptReplay = WorkItemIntegrationHelpers.createWorkItemWithDescriptionResponseAsync Client repositoryId workItemId title text correlationId

            let! eventsAfterCorruptReplay = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid

            Assert.That(recreated, Is.True)
            Assert.That(hydratedAfterRecreate.Description, Is.EqualTo(text))
            Assert.That(corruptReplay.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(eventsAfterCorruptReplay, Is.EqualTo<WorkItemEvent>(eventsBeforeReplay))
        }

    /// Verifies a set request that creates immutable storage but reaches the actor second converges through exact replay without deleting the winner's object.
    [<Test; NonParallelizable>]
    member _.CreatorLosesExactDescriptionSetOverlapRetainsObjectAndHydrates() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-description-set-creator-loses"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "description set creator loses"
            let workItemGuid = Guid.Parse workItemId
            let correlationId = "corr-description-set-creator-loses"
            let text = "creator-loses immutable description"
            let _, textContentId = Grace.Server.TextContentStorage.createIds (Guid.Parse repositoryId) workItemGuid correlationId
            let gatePort, gateListener = AspireTestHost.getDescriptionClearPreAppendTestGate ()
            use gate = WorkItemIntegrationHelpers.DescriptionClearPreAppendGate.Create(gateListener, 1)

            let creatorRequest =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithGateResponseAsync
                    Client
                    repositoryId
                    workItemId
                    text
                    correlationId
                    gatePort
                    CancellationToken.None

            let! freshOperations = gate.WaitForFreshOperationsAsync()

            Assert.That(freshOperations, Has.Length.EqualTo(1))
            Assert.That(freshOperations[0], Is.EqualTo("fresh-description-operation"))

            let! objectCreatedBeforeActor = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId textContentId

            Assert.That(objectCreatedBeforeActor, Is.True)

            let! winnerResponse =
                WorkItemIntegrationHelpers.setWorkItemDescriptionWithCorrelationResponseAsync Client repositoryId workItemId text correlationId

            winnerResponse.EnsureSuccessStatusCode() |> ignore
            do! gate.ReleaseAsync()
            let! creatorResponse = creatorRequest

            creatorResponse.EnsureSuccessStatusCode() |> ignore

            let! events = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId workItemGuid
            let! objectRetained = WorkItemIntegrationHelpers.textContentObjectExistsAsync repositoryId textContentId
            let! hydrated = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            let descriptionEvents =
                events
                |> Array.choose (fun workItemEvent ->
                    match workItemEvent.Event with
                    | DescriptionSet description -> Some description
                    | _ -> None)

            Assert.That(descriptionEvents, Has.Length.EqualTo(1))
            Assert.That(objectRetained, Is.True)
            Assert.That(hydrated.Description, Is.EqualTo(text))
        }

    /// Verifies the create then fetch by guid and number returns same work item scenario.
    [<Test>]
    member _.CreateThenFetchByGuidAndNumberReturnsSameWorkItem() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-id-number"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "id-number test"
            let! byId = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let! byNumber = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId (byId.WorkItemNumber.ToString())

            Assert.That(byNumber.WorkItemId, Is.EqualTo(byId.WorkItemId))
            Assert.That(byNumber.WorkItemNumber, Is.EqualTo(byId.WorkItemNumber))
            Assert.That(byNumber.Title, Is.EqualTo(byId.Title))
            Assert.That(byNumber.Description, Is.EqualTo(byId.Description))
        }

    /// Verifies the unknown numeric identifier returns not found error scenario.
    [<Test>]
    member _.UnknownNumericIdentifierReturnsNotFoundError() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-unknown-number"
            let! response = WorkItemIntegrationHelpers.getWorkItemResponseAsync Client repositoryId (Int64.MaxValue.ToString())

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response

            Assert.That(error.Error, Does.Contain(WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist))
        }

    /// Verifies the non positive numeric identifier returns validation error scenario.
    [<Test>]
    member _.NonPositiveNumericIdentifierReturnsValidationError() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-invalid-number"
            let! response = WorkItemIntegrationHelpers.getWorkItemResponseAsync Client repositoryId "0"

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! error = deserializeContent<GraceError> response

            Assert.That(error.Error, Does.Contain(WorkItemError.getErrorMessage WorkItemError.InvalidWorkItemNumber))
        }

    /// Verifies the sequential creates produce unique monotonic numbers scenario.
    [<Test>]
    member _.SequentialCreatesProduceUniqueMonotonicNumbers() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-sequential"
            let createCount = 6
            let workItemIds = ResizeArray<string>()

            for index in 0 .. createCount - 1 do
                let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId $"sequential {index}"
                workItemIds.Add(workItemId)

            let! numbers =
                workItemIds.ToArray()
                |> Array.map (fun workItemId ->
                    task {
                        let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
                        return workItem.WorkItemNumber
                    })
                |> Task.WhenAll

            Assert.That(numbers |> Array.distinct |> Array.length, Is.EqualTo(numbers.Length))

            let strictlyIncreasing =
                numbers
                |> Array.pairwise
                |> Array.forall (fun (first, second) -> second > first)

            Assert.That(strictlyIncreasing, Is.True)
        }

    /// Verifies the concurrent creates produce unique numbers without collisions scenario.
    [<Test>]
    member _.ConcurrentCreatesProduceUniqueNumbersWithoutCollisions() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-concurrent"
            let createCount = 24

            let! workItemIds =
                [|
                    for index in 0 .. createCount - 1 -> WorkItemIntegrationHelpers.createWorkItemAsync repositoryId $"concurrent {index}"
                |]
                |> Task.WhenAll

            let! numbers =
                workItemIds
                |> Array.map (fun workItemId ->
                    task {
                        let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
                        return workItem.WorkItemNumber
                    })
                |> Task.WhenAll

            Assert.That(numbers.Length, Is.EqualTo(createCount))
            Assert.That(numbers |> Array.distinct |> Array.length, Is.EqualTo(createCount))
            Assert.That(numbers |> Array.forall (fun value -> value > 0L), Is.True)
        }

    /// Updates by number must change the WorkItem read back by GUID.
    [<Test>]
    member _.UpdateByNumberChangesTitleReadByGuid() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-number-update"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "original title"
            let! created = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            use! response = WorkItemIntegrationHelpers.updateWorkItemResponseAsync Client repositoryId (created.WorkItemNumber.ToString())
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! updated = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(updated.Title, Does.StartWith("Updated "))
        }

    /// Links added and removed by number must be visible through the same WorkItem's GUID.
    [<Test>]
    member _.LinkAndUnlinkByNumberRoundTripByGuid() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-number-links"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "numeric links"
            let! created = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let number = created.WorkItemNumber.ToString()
            let referenceId = Guid.NewGuid()
            let! promotionSetId = WorkItemIntegrationHelpers.createPromotionSetAsync repositoryId
            let! summaryId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "AgentSummary"
            let! promptId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "Prompt"

            do! WorkItemIntegrationHelpers.linkReferenceAsync repositoryId number referenceId
            do! WorkItemIntegrationHelpers.linkPromotionSetAsync repositoryId number promotionSetId
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId number summaryId
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId number promptId

            let! linked = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(linked.ReferenceIds, Has.Member(referenceId))
            Assert.That(linked.PromotionSetIds, Has.Member(promotionSetId))
            Assert.That(linked.ArtifactIds, Is.EquivalentTo([| summaryId; promptId |]))

            use! reference = WorkItemIntegrationHelpers.removeReferenceLinkAsync Client repositoryId number referenceId
            reference.EnsureSuccessStatusCode() |> ignore
            use! promotionSet = WorkItemIntegrationHelpers.removePromotionSetLinkAsync Client repositoryId number promotionSetId
            promotionSet.EnsureSuccessStatusCode() |> ignore
            use! summary = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId number summaryId
            summary.EnsureSuccessStatusCode() |> ignore

            let! remaining = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(remaining.ReferenceIds, Is.Empty)
            Assert.That(remaining.PromotionSetIds, Is.Empty)
            Assert.That(remaining.ArtifactIds, Is.EquivalentTo([| promptId |]))

            use! prompt = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId number "prompt"
            prompt.EnsureSuccessStatusCode() |> ignore
            let! unlinked = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(unlinked.ArtifactIds, Is.Empty)
        }

    /// Deleting and restoring by number changes the GUID listing and restores download access to the same summary.
    [<Test>]
    member _.AttachmentDeleteUndeleteAndDownloadByNumber() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-number-attachment"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "numeric attachment"
            let! created = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let number = created.WorkItemNumber.ToString()
            let! added = WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId "summary" None None (generateCorrelationId ())
            let artifactId = Guid.Parse added.SummaryArtifactId

            do! WorkItemIntegrationHelpers.setLogicalDeleteDaysAsync Client repositoryId 1.0f
            let! _ = WorkItemIntegrationHelpers.deleteWorkItemAttachmentAsync Client repositoryId number artifactId "superseded"
            let! hidden = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId
            Assert.That(hidden.Attachments, Is.Empty)

            do! WorkItemIntegrationHelpers.undeleteWorkItemAttachmentAsync Client repositoryId number artifactId
            let! restored = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId
            Assert.That(restored.Attachments |> Seq.map (fun attachment -> attachment.ArtifactId), Is.EquivalentTo([| added.SummaryArtifactId |]))

            let! download = WorkItemIntegrationHelpers.downloadWorkItemAttachmentAsync Client repositoryId number artifactId
            Assert.That(download.ArtifactId, Is.EqualTo(added.SummaryArtifactId))
            Assert.That(String.IsNullOrWhiteSpace(download.DownloadUri), Is.False)
        }

    /// Verifies the work item links lifecycle round trips across reference promotion set and artifacts scenario.
    [<Test>]
    member _.WorkItemLinksLifecycleRoundTripsAcrossReferencePromotionSetAndArtifacts() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-links-lifecycle"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "links lifecycle"
            let referenceId = Guid.NewGuid()
            let! promotionSetId = WorkItemIntegrationHelpers.createPromotionSetAsync repositoryId

            do! WorkItemIntegrationHelpers.linkReferenceAsync repositoryId workItemId referenceId
            do! WorkItemIntegrationHelpers.linkPromotionSetAsync repositoryId workItemId promotionSetId

            let! linkedBeforeArtifacts = WorkItemIntegrationHelpers.getWorkItemLinksAsync Client repositoryId workItemId

            Assert.That(linkedBeforeArtifacts.ReferenceIds, Has.Member(referenceId))
            Assert.That(linkedBeforeArtifacts.PromotionSetIds, Has.Member(promotionSetId))

            let! summaryArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "AgentSummary"
            let! promptArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "Prompt"
            let! notesArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "ReviewNotes"

            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId summaryArtifactId
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId promptArtifactId
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId notesArtifactId

            let! removedReference = WorkItemIntegrationHelpers.removeReferenceLinkAsync Client repositoryId workItemId referenceId

            removedReference.EnsureSuccessStatusCode() |> ignore

            let! removedPromotionSet = WorkItemIntegrationHelpers.removePromotionSetLinkAsync Client repositoryId workItemId promotionSetId

            removedPromotionSet.EnsureSuccessStatusCode() |> ignore

            let! removedArtifact = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId workItemId summaryArtifactId

            removedArtifact.EnsureSuccessStatusCode() |> ignore

            let! removedSummary = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId workItemId "summary"
            removedSummary.EnsureSuccessStatusCode() |> ignore

            let! removedPrompt = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId workItemId "prompt"
            removedPrompt.EnsureSuccessStatusCode() |> ignore

            let! removedNotes = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId workItemId "notes"
            removedNotes.EnsureSuccessStatusCode() |> ignore

            let! removedPromptArtifact = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId workItemId promptArtifactId

            removedPromptArtifact.EnsureSuccessStatusCode() |> ignore

            let! removedNotesArtifact = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId workItemId notesArtifactId

            removedNotesArtifact.EnsureSuccessStatusCode() |> ignore

            let! afterRemoval = WorkItemIntegrationHelpers.getWorkItemLinksAsync Client repositoryId workItemId

            Assert.That(afterRemoval.ReferenceIds, Is.Empty)
            Assert.That(afterRemoval.PromotionSetIds, Is.Empty)
            Assert.That(afterRemoval.AgentSummaryArtifactIds, Is.Empty)
            Assert.That(afterRemoval.PromptArtifactIds, Is.Empty)
            Assert.That(afterRemoval.ReviewNotesArtifactIds, Is.Empty)
            Assert.That(afterRemoval.OtherArtifactIds, Is.Empty)
            Assert.That(afterRemoval.ArtifactIds, Is.Empty)
        }

/// Covers work item add summary scenarios.
[<Parallelizable(ParallelScope.Self)>]
type WorkItemAddSummaryIntegrationTests() =
    /// A replay must preserve both payloads and links, even when only the prompt changes or the length stays equal.
    [<Test>]
    member _.AddSummaryRejectsChangedBytesAndPreservesOriginalArtifacts() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-summary-retry"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "summary retry"
            let correlationId = generateCorrelationId ()
            let! first = WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId "abcde" (Some "prompt") None correlationId
            let! before = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            for summary, prompt in [ "123456789", "prompt"; "ABCDE", "prompt"; "abcde", "PROMPT" ] do
                use! response = WorkItemIntegrationHelpers.addSummaryResponseAsync Client repositoryId workItemId summary (Some prompt) None None correlationId
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            for id, expected in [ first.SummaryArtifactId, "abcde"; first.PromptArtifactId, "prompt" ] do
                let! uri = WorkItemIntegrationHelpers.getArtifactDownloadUriAsync Client repositoryId (Guid.Parse id)
                let! stored = (BlobClient uri).DownloadContentAsync()
                Assert.That(stored.Value.Content.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes expected))

            let! retry = WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId "abcde" (Some "prompt") None correlationId
            Assert.That(retry.SummaryArtifactId, Is.EqualTo(first.SummaryArtifactId))
            Assert.That(retry.PromptArtifactId, Is.EqualTo(first.PromptArtifactId))
            let! after = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            Assert.That(after.ArtifactIds, Is.EquivalentTo([ Guid.Parse first.SummaryArtifactId; Guid.Parse first.PromptArtifactId ]))

            Assert.That(after.UpdatedAt, Is.EqualTo(before.UpdatedAt))
        }


    /// Verifies the add summary with guid creates summary link and download URI scenario.
    [<Test>]
    member _.AddSummaryWithGuidCreatesSummaryLinkAndDownloadUri() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-add-summary-guid"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "add-summary guid"
            let summaryContent = $"# Summary{Environment.NewLine}Guid flow replay validation"

            let! firstResult = WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId summaryContent None None (generateCorrelationId ())

            Assert.That(firstResult.WorkItemId, Is.EqualTo(workItemId))
            Assert.That(firstResult.PromptArtifactId, Is.EqualTo(String.Empty))

            let summaryArtifactId = Guid.Parse(firstResult.SummaryArtifactId)
            let! workItemByGuid = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let! workItemByNumber = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId (workItemByGuid.WorkItemNumber.ToString())

            Assert.That(workItemByGuid.ArtifactIds, Has.Member(summaryArtifactId))
            Assert.That(workItemByNumber.ArtifactIds, Has.Member(summaryArtifactId))

            let summaryArtifactCountByGuid =
                workItemByGuid.ArtifactIds
                |> List.filter (fun artifactId -> artifactId = summaryArtifactId)
                |> List.length

            Assert.That(summaryArtifactCountByGuid, Is.EqualTo(1))

            let! summaryDownloadUri = WorkItemIntegrationHelpers.getArtifactDownloadUriAsync Client repositoryId summaryArtifactId
            Assert.That(summaryDownloadUri, Is.Not.Null)
            Assert.That(String.IsNullOrWhiteSpace(summaryDownloadUri.AbsoluteUri), Is.False)
        }

    /// Verifies logical hide, exact recovery, re-delete generation, and eventual durable blob and link cleanup.
    [<Test>]
    member _.AttachmentDeleteUndeleteAndPhysicalCleanupConverge() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachment-delete"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "attachment delete lifecycle"

            let! added =
                WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId "# Summary\nDeletion lifecycle" None None (generateCorrelationId ())

            let artifactId = Guid.Parse added.SummaryArtifactId
            let! downloadUri = WorkItemIntegrationHelpers.getArtifactDownloadUriAsync Client repositoryId artifactId
            let blobClient = BlobClient downloadUri
            let! blobBeforeDelete = blobClient.ExistsAsync()
            Assert.That(blobBeforeDelete.Value, Is.True)
            let! artifactStateBeforeDelete = WorkItemIntegrationHelpers.artifactActorHasDurableEventsAsync repositoryId artifactId
            Assert.That(artifactStateBeforeDelete, Is.True)

            let! exactUnlinkBeforeDelete = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId workItemId artifactId
            Assert.That(exactUnlinkBeforeDelete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let! typeUnlinkBeforeDelete = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId workItemId "summary"
            Assert.That(typeUnlinkBeforeDelete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let! beforeDeleteAfterRejectedUnlinks = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(beforeDeleteAfterRejectedUnlinks.ArtifactIds, Has.Member artifactId)
            let! blobAfterRejectedUnlinks = blobClient.ExistsAsync()
            Assert.That(blobAfterRejectedUnlinks.Value, Is.True)

            do! WorkItemIntegrationHelpers.setLogicalDeleteDaysAsync Client repositoryId 1.0f

            let! firstDeletion = WorkItemIntegrationHelpers.deleteWorkItemAttachmentAsync Client repositoryId workItemId artifactId "superseded summary"

            Assert.That(
                firstDeletion.ReturnValue.PhysicalDeletionAt
                - firstDeletion.ReturnValue.DeletedAt,
                Is.EqualTo(Duration.FromDays(1.0)),
                "The recovery proof must use a real nonzero retention window before undelete."
            )

            let! firstReminder = WorkItemIntegrationHelpers.getReminderAsync Client repositoryId firstDeletion.ReturnValue.DeletionGeneration
            Assert.That(firstReminder.ReminderId, Is.EqualTo(firstDeletion.ReturnValue.DeletionGeneration))

            let! exactUnlinkAfterDelete = WorkItemIntegrationHelpers.removeArtifactLinkAsync Client repositoryId workItemId artifactId
            Assert.That(exactUnlinkAfterDelete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let! typeUnlinkAfterDelete = WorkItemIntegrationHelpers.removeArtifactTypeLinksAsync Client repositoryId workItemId "summary"
            Assert.That(typeUnlinkAfterDelete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let! repeatedDeletion =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentAsync Client repositoryId workItemId artifactId "ignored replacement reason"

            Assert.That(repeatedDeletion.ReturnValue.DeletionGeneration, Is.EqualTo(firstDeletion.ReturnValue.DeletionGeneration))
            Assert.That(repeatedDeletion.ReturnValue.DeletedAt, Is.EqualTo(firstDeletion.ReturnValue.DeletedAt))
            Assert.That(repeatedDeletion.ReturnValue.PhysicalDeletionAt, Is.EqualTo(firstDeletion.ReturnValue.PhysicalDeletionAt))
            Assert.That(repeatedDeletion.ReturnValue.DeleteReason, Is.EqualTo(firstDeletion.ReturnValue.DeleteReason))

            let! afterDeleteRejectedUnlinks = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            Assert.That(afterDeleteRejectedUnlinks.ArtifactIds, Has.Member artifactId)
            let! blobAfterDeletedRejectedUnlinks = blobClient.ExistsAsync()
            Assert.That(blobAfterDeletedRejectedUnlinks.Value, Is.True)

            let! hiddenAttachments = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId
            Assert.That(hiddenAttachments.Attachments, Is.Empty)

            let! hiddenDownload = WorkItemIntegrationHelpers.downloadWorkItemAttachmentResponseAsync Client repositoryId workItemId artifactId
            Assert.That(hiddenDownload.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            do! WorkItemIntegrationHelpers.undeleteWorkItemAttachmentAsync Client repositoryId workItemId artifactId
            let! restoredAttachments = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId
            Assert.That(restoredAttachments.Attachments, Has.Count.EqualTo(1))

            do! WorkItemIntegrationHelpers.setLogicalDeleteDaysAsync Client repositoryId 0.0f

            let! secondDeletion = WorkItemIntegrationHelpers.deleteWorkItemAttachmentAsync Client repositoryId workItemId artifactId "retention expired"

            Assert.That(secondDeletion.ReturnValue.DeletionGeneration, Is.Not.EqualTo(firstDeletion.ReturnValue.DeletionGeneration))
            Assert.That(secondDeletion.ReturnValue.PhysicalDeletionAt, Is.EqualTo(secondDeletion.ReturnValue.DeletedAt))

            let mutable cleanupConverged = false
            let mutable attempts = 0
            let mutable lastLinkPresent = true
            let mutable lastBlobPresent = true
            let mutable lastArtifactStatePresent = true
            let mutable lastReminderStatePresent = true

            Assert.That(
                WorkItemIntegrationHelpers.terminalAttachmentCleanupObserved false false true true,
                Is.False,
                "Link and blob progress alone must not claim terminal cleanup while Artifact and reminder state remain."
            )

            while not cleanupConverged && attempts < 75 do
                let! currentWorkItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
                let! blobExists = blobClient.ExistsAsync()
                let! artifactStateExists = WorkItemIntegrationHelpers.artifactActorHasDurableEventsAsync repositoryId artifactId
                let! reminder = WorkItemIntegrationHelpers.getReminderAsync Client repositoryId secondDeletion.ReturnValue.DeletionGeneration

                let linkPresent = currentWorkItem.ArtifactIds |> List.contains artifactId

                let reminderStatePresent = reminder.ReminderId <> ReminderId.Empty

                lastLinkPresent <- linkPresent
                lastBlobPresent <- blobExists.Value
                lastArtifactStatePresent <- artifactStateExists
                lastReminderStatePresent <- reminderStatePresent

                cleanupConverged <-
                    WorkItemIntegrationHelpers.terminalAttachmentCleanupObserved linkPresent blobExists.Value artifactStateExists reminderStatePresent

                if not cleanupConverged then
                    do! Task.Delay(TimeSpan.FromSeconds(1.0))

                attempts <- attempts + 1

            Assert.That(
                cleanupConverged,
                Is.True,
                $"Expected terminal cleanup. Link={lastLinkPresent}; Blob={lastBlobPresent}; ArtifactState={lastArtifactStatePresent}; ReminderState={lastReminderStatePresent}."
            )
        }

    /// Verifies the add summary with work item number round trips prompt and links across both identifiers scenario.
    [<Test>]
    member _.AddSummaryWithWorkItemNumberRoundTripsPromptAndLinksAcrossBothIdentifiers() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-add-summary-number"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "add-summary number"
            let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let workItemNumber = workItem.WorkItemNumber.ToString()
            let summaryContent = $"# Summary{Environment.NewLine}Number flow"
            let promptContent = $"# Prompt{Environment.NewLine}Number flow"

            let! addSummaryResult =
                WorkItemIntegrationHelpers.addSummaryAsync
                    Client
                    repositoryId
                    workItemNumber
                    summaryContent
                    (Some promptContent)
                    (Some "agent://codex")
                    (generateCorrelationId ())

            let summaryArtifactId = Guid.Parse(addSummaryResult.SummaryArtifactId)
            let promptArtifactId = Guid.Parse(addSummaryResult.PromptArtifactId)

            let! workItemByNumber = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemNumber
            let! workItemByGuid = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId

            Assert.That(workItemByNumber.WorkItemId, Is.EqualTo(Guid.Parse(workItemId)))
            Assert.That(workItemByGuid.WorkItemId, Is.EqualTo(Guid.Parse(workItemId)))
            Assert.That(workItemByNumber.WorkItemNumber, Is.EqualTo(workItem.WorkItemNumber))
            Assert.That(workItemByGuid.WorkItemNumber, Is.EqualTo(workItem.WorkItemNumber))

            Assert.That(workItemByNumber.ArtifactIds, Has.Member(summaryArtifactId))
            Assert.That(workItemByNumber.ArtifactIds, Has.Member(promptArtifactId))
            Assert.That(workItemByGuid.ArtifactIds, Has.Member(summaryArtifactId))
            Assert.That(workItemByGuid.ArtifactIds, Has.Member(promptArtifactId))

            let! summaryDownloadUri = WorkItemIntegrationHelpers.getArtifactDownloadUriAsync Client repositoryId summaryArtifactId
            let! promptDownloadUri = WorkItemIntegrationHelpers.getArtifactDownloadUriAsync Client repositoryId promptArtifactId

            Assert.That(summaryDownloadUri, Is.Not.Null)
            Assert.That(promptDownloadUri, Is.Not.Null)
            Assert.That(String.IsNullOrWhiteSpace(summaryDownloadUri.AbsoluteUri), Is.False)
            Assert.That(String.IsNullOrWhiteSpace(promptDownloadUri.AbsoluteUri), Is.False)
        }

    /// Verifies the add summary rejects caller supplied artifact IDs for numeric identifiers scenario.
    [<Test>]
    member _.AddSummaryRejectsCallerSuppliedArtifactIdsForNumericIdentifiers() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-add-summary-reject-artifact-id"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "reject caller supplied artifact id"
            let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let workItemNumber = workItem.WorkItemNumber.ToString()

            let! response =
                WorkItemIntegrationHelpers.addSummaryResponseAsync
                    Client
                    repositoryId
                    workItemNumber
                    "summary content"
                    None
                    None
                    (Some(Guid.NewGuid().ToString()))
                    (generateCorrelationId ())

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! graceError = deserializeContent<GraceError> response

            Assert.That(graceError.Error, Does.Contain("Caller-supplied artifact IDs are not supported by add-summary"))
            Assert.That(graceError.Error, Does.Contain("Canonical add-summary requests must provide SummaryContent"))
        }

/// Covers work item attachment endpoints scenarios.
[<Parallelizable(ParallelScope.Self)>]
type WorkItemAttachmentEndpointsIntegrationTests() =

    /// Verifies the attachment list supports guid and number and filters to reviewer attachment types scenario.
    [<Test>]
    member _.AttachmentListSupportsGuidAndNumberAndFiltersToReviewerAttachmentTypes() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachments-list"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "attachments list"

            let! addSummaryResult =
                WorkItemIntegrationHelpers.addSummaryAsync
                    Client
                    repositoryId
                    workItemId
                    "summary list content"
                    (Some "prompt list content")
                    None
                    (generateCorrelationId ())

            let! otherArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "Other"
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId otherArtifactId

            let! workItemByGuid = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let workItemNumber = workItemByGuid.WorkItemNumber.ToString()

            let! attachmentsByGuid = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId
            let! attachmentsByNumber = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemNumber

            Assert.That(attachmentsByGuid.WorkItemId, Is.EqualTo(workItemId))
            Assert.That(attachmentsByGuid.WorkItemNumber, Is.EqualTo(workItemByGuid.WorkItemNumber))
            Assert.That(attachmentsByNumber.WorkItemId, Is.EqualTo(workItemId))
            Assert.That(attachmentsByNumber.WorkItemNumber, Is.EqualTo(workItemByGuid.WorkItemNumber))

            let attachmentIdsByGuid =
                attachmentsByGuid.Attachments
                |> Seq.map (fun attachment -> attachment.ArtifactId)
                |> Seq.toArray

            let attachmentIdsByNumber =
                attachmentsByNumber.Attachments
                |> Seq.map (fun attachment -> attachment.ArtifactId)
                |> Seq.toArray

            Assert.That(attachmentIdsByGuid, Is.EquivalentTo(attachmentIdsByNumber))
            Assert.That(attachmentIdsByGuid, Has.Member(addSummaryResult.SummaryArtifactId))
            Assert.That(attachmentIdsByGuid.Length, Is.GreaterThanOrEqualTo(1))
        }

    /// Verifies the attachment show selects deterministic latest or earliest by attachment type scenario.
    [<Test>]
    member _.AttachmentShowSelectsDeterministicLatestOrEarliestByAttachmentType() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachments-show"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "attachments show"
            let firstSummaryContent = "first summary content"
            let secondSummaryContent = "second summary content"

            let! firstResult =
                WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId firstSummaryContent None None (generateCorrelationId ())

            do! Task.Delay(20)

            let! secondResult =
                WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId secondSummaryContent None None (generateCorrelationId ())

            let! workItemByGuid = WorkItemIntegrationHelpers.getWorkItemDtoAsync Client repositoryId workItemId
            let workItemNumber = workItemByGuid.WorkItemNumber.ToString()
            let! attachmentList = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync Client repositoryId workItemId

            let orderedAttachmentIds =
                attachmentList.Attachments
                |> Seq.map (fun attachment -> attachment.ArtifactId)
                |> Seq.toArray

            let! showEarliest = WorkItemIntegrationHelpers.showWorkItemAttachmentAsync Client repositoryId workItemId "summary" false

            let! showLatest = WorkItemIntegrationHelpers.showWorkItemAttachmentAsync Client repositoryId workItemNumber "summary" true
            let! showLatestAgain = WorkItemIntegrationHelpers.showWorkItemAttachmentAsync Client repositoryId workItemNumber "summary" true

            Assert.That(orderedAttachmentIds.Length, Is.GreaterThanOrEqualTo(1))
            Assert.That(String.IsNullOrWhiteSpace(showEarliest.ArtifactId), Is.False)
            Assert.That(showEarliest.SelectedUsingLatest, Is.False)
            Assert.That(showEarliest.AvailableAttachmentCount, Is.GreaterThanOrEqualTo(1))

            Assert.That(showLatest.ArtifactId, Is.EqualTo(showLatestAgain.ArtifactId))
            Assert.That(showLatest.SelectedUsingLatest, Is.True)
            Assert.That(showLatest.AvailableAttachmentCount, Is.GreaterThanOrEqualTo(1))
        }

    /// Verifies the attachment download returns download URI for linked reviewer attachment and rejects invalid artifacts scenario.
    [<Test>]
    member _.AttachmentDownloadReturnsDownloadUriForLinkedReviewerAttachmentAndRejectsInvalidArtifacts() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachments-download"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "attachments download"
            let summaryContent = "download summary content"

            let! addSummaryResult =
                WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId summaryContent None None (generateCorrelationId ())

            let! linkedOtherArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "Other"
            do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId linkedOtherArtifactId

            let summaryArtifactId = Guid.Parse(addSummaryResult.SummaryArtifactId)
            let! downloadResult = WorkItemIntegrationHelpers.downloadWorkItemAttachmentAsync Client repositoryId workItemId summaryArtifactId

            Assert.That(downloadResult.ArtifactId, Is.EqualTo(summaryArtifactId.ToString()))
            Assert.That(downloadResult.AttachmentType, Is.EqualTo("summary"))
            Assert.That(downloadResult.MimeType, Is.EqualTo("text/markdown"))
            Assert.That(downloadResult.Size, Is.EqualTo(Encoding.UTF8.GetByteCount(summaryContent)))
            Assert.That(String.IsNullOrWhiteSpace(downloadResult.DownloadUri), Is.False)

            let! downloadedBytes = WorkItemIntegrationHelpers.downloadBytesWithSasAsync downloadResult.DownloadUri
            let downloadedContent = Encoding.UTF8.GetString(downloadedBytes)

            Assert.That(downloadedContent, Is.EqualTo(summaryContent))

            let! notLinkedResponse = WorkItemIntegrationHelpers.downloadWorkItemAttachmentResponseAsync Client repositoryId workItemId (Guid.NewGuid())

            Assert.That(notLinkedResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
            let! notLinkedError = deserializeContent<GraceError> notLinkedResponse
            Assert.That(notLinkedError.Error, Does.Contain("Attachment is unavailable for this work item."))
        }

/// Covers work item links authorization scenarios.
[<Parallelizable(ParallelScope.All)>]
type WorkItemLinksAuthorizationIntegrationTests() =

    /// Verifies the work item and attachment routes enforce repository permissions by role and repository scope scenario.
    [<Test>]
    member _.WorkItemAndAttachmentRoutesEnforceRepositoryPermissionsByRoleAndRepositoryScope() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-permission-target"
            let! otherRepositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-permission-other"
            let repoReader = $"{Guid.NewGuid()}"
            let repoWriter = $"{Guid.NewGuid()}"
            let repoAdmin = $"{Guid.NewGuid()}"
            let crossRepoPrincipal = $"{Guid.NewGuid()}"

            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoReader "RepositoryReader"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoWriter "RepositoryContributor"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoAdmin "RepositoryAdmin"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync otherRepositoryId crossRepoPrincipal "RepositoryAdmin"

            use unauthenticatedClient = WorkItemIntegrationHelpers.createUnauthenticatedClient ()
            use noRoleClient = WorkItemIntegrationHelpers.createAuthenticatedClient $"{Guid.NewGuid()}"
            use readerClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoReader
            use writerClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoWriter
            use adminClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoAdmin
            use crossRepoClient = WorkItemIntegrationHelpers.createAuthenticatedClient crossRepoPrincipal

            let! unauthenticatedCreate = WorkItemIntegrationHelpers.createWorkItemResponseAsync unauthenticatedClient repositoryId "unauth create"
            Assert.That(unauthenticatedCreate.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! noRoleCreate = WorkItemIntegrationHelpers.createWorkItemResponseAsync noRoleClient repositoryId "no role create"
            Assert.That(noRoleCreate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerCreate = WorkItemIntegrationHelpers.createWorkItemResponseAsync readerClient repositoryId "reader create"
            Assert.That(readerCreate.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! crossRepoCreate = WorkItemIntegrationHelpers.createWorkItemResponseAsync crossRepoClient repositoryId "cross repo create"
            Assert.That(crossRepoCreate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! workItemId, writerCreate = WorkItemIntegrationHelpers.createWorkItemWithIdResponseAsync writerClient repositoryId "writer create"
            Assert.That(writerCreate.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! createdWorkItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync writerClient repositoryId workItemId
            let workItemNumber = createdWorkItem.WorkItemNumber.ToString()

            let! adminCreate = WorkItemIntegrationHelpers.createWorkItemResponseAsync adminClient repositoryId "admin create"
            Assert.That(adminCreate.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! noRoleGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync noRoleClient repositoryId workItemId
            Assert.That(noRoleGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! crossRepoGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync crossRepoClient repositoryId workItemId
            Assert.That(crossRepoGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync readerClient repositoryId workItemNumber
            Assert.That(readerGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! writerGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync writerClient repositoryId workItemId
            Assert.That(writerGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! adminGet = WorkItemIntegrationHelpers.getWorkItemResponseAsync adminClient repositoryId workItemId
            Assert.That(adminGet.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! readerUpdate = WorkItemIntegrationHelpers.updateWorkItemResponseAsync readerClient repositoryId workItemId
            Assert.That(readerUpdate.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! crossRepoUpdate = WorkItemIntegrationHelpers.updateWorkItemResponseAsync crossRepoClient repositoryId workItemId
            Assert.That(crossRepoUpdate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! writerUpdate = WorkItemIntegrationHelpers.updateWorkItemResponseAsync writerClient repositoryId workItemId
            Assert.That(writerUpdate.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! adminUpdate = WorkItemIntegrationHelpers.updateWorkItemResponseAsync adminClient repositoryId workItemId
            Assert.That(adminUpdate.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! linkedArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "ValidationOutput"
            let! readerLink = WorkItemIntegrationHelpers.linkArtifactResponseAsync readerClient repositoryId workItemId linkedArtifactId
            Assert.That(readerLink.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! crossRepoLink = WorkItemIntegrationHelpers.linkArtifactResponseAsync crossRepoClient repositoryId workItemId linkedArtifactId
            Assert.That(crossRepoLink.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! writerLink = WorkItemIntegrationHelpers.linkArtifactResponseAsync writerClient repositoryId workItemId linkedArtifactId
            Assert.That(writerLink.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! linksForReader = WorkItemIntegrationHelpers.getLinksResponseAsync readerClient repositoryId workItemId
            Assert.That(linksForReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! linksForNoRole = WorkItemIntegrationHelpers.getLinksResponseAsync noRoleClient repositoryId workItemId
            Assert.That(linksForNoRole.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! linksForCrossRepo = WorkItemIntegrationHelpers.getLinksResponseAsync crossRepoClient repositoryId workItemId
            Assert.That(linksForCrossRepo.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let summaryContent = "permission matrix summary"

            let! readerAddSummary =
                WorkItemIntegrationHelpers.addSummaryResponseAsync readerClient repositoryId workItemId summaryContent None None None (generateCorrelationId ())

            Assert.That(readerAddSummary.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! crossRepoAddSummary =
                WorkItemIntegrationHelpers.addSummaryResponseAsync
                    crossRepoClient
                    repositoryId
                    workItemId
                    summaryContent
                    None
                    None
                    None
                    (generateCorrelationId ())

            Assert.That(crossRepoAddSummary.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! addedSummary =
                WorkItemIntegrationHelpers.addSummaryAsync writerClient repositoryId workItemId summaryContent None None (generateCorrelationId ())

            let summaryArtifactId = Guid.Parse(addedSummary.SummaryArtifactId)

            let! readerAttachments = WorkItemIntegrationHelpers.listWorkItemAttachmentsResponseAsync readerClient repositoryId workItemNumber
            Assert.That(readerAttachments.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! noRoleAttachments = WorkItemIntegrationHelpers.listWorkItemAttachmentsResponseAsync noRoleClient repositoryId workItemId
            Assert.That(noRoleAttachments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! crossRepoAttachments = WorkItemIntegrationHelpers.listWorkItemAttachmentsResponseAsync crossRepoClient repositoryId workItemId
            Assert.That(crossRepoAttachments.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerShow = WorkItemIntegrationHelpers.showWorkItemAttachmentResponseAsync readerClient repositoryId workItemNumber "summary" true
            Assert.That(readerShow.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! noRoleShow = WorkItemIntegrationHelpers.showWorkItemAttachmentResponseAsync noRoleClient repositoryId workItemId "summary" true
            Assert.That(noRoleShow.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerDownload = WorkItemIntegrationHelpers.downloadWorkItemAttachmentResponseAsync readerClient repositoryId workItemId summaryArtifactId
            Assert.That(readerDownload.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! noRoleDownload = WorkItemIntegrationHelpers.downloadWorkItemAttachmentResponseAsync noRoleClient repositoryId workItemId summaryArtifactId
            Assert.That(noRoleDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerRemoveReference = WorkItemIntegrationHelpers.removeReferenceLinkAsync readerClient repositoryId workItemId (Guid.NewGuid())
            Assert.That(readerRemoveReference.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! writerRemoveReference = WorkItemIntegrationHelpers.removeReferenceLinkAsync writerClient repositoryId workItemId (Guid.NewGuid())
            Assert.That(writerRemoveReference.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! adminRemoveArtifact = WorkItemIntegrationHelpers.removeArtifactLinkAsync adminClient repositoryId workItemId linkedArtifactId
            Assert.That(adminRemoveArtifact.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the artifact routes enforce repository permissions and preserve download identity path and bytes scenario.
    [<Test>]
    member _.ArtifactRoutesEnforceRepositoryPermissionsAndPreserveDownloadIdentityPathAndBytes() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "artifact-permission-target"
            let! otherRepositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "artifact-permission-other"
            let repoReader = $"{Guid.NewGuid()}"
            let repoWriter = $"{Guid.NewGuid()}"
            let crossRepoPrincipal = $"{Guid.NewGuid()}"

            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoReader "RepositoryReader"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoWriter "RepositoryContributor"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync otherRepositoryId crossRepoPrincipal "RepositoryAdmin"

            use unauthenticatedClient = WorkItemIntegrationHelpers.createUnauthenticatedClient ()
            use noRoleClient = WorkItemIntegrationHelpers.createAuthenticatedClient $"{Guid.NewGuid()}"
            use readerClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoReader
            use writerClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoWriter
            use crossRepoClient = WorkItemIntegrationHelpers.createAuthenticatedClient crossRepoPrincipal

            let payload = Encoding.UTF8.GetBytes("artifact permission payload")
            let artifactId = Guid.NewGuid()

            let! unauthenticatedCreate =
                WorkItemIntegrationHelpers.createArtifactResponseAsync
                    unauthenticatedClient
                    repositoryId
                    "ValidationOutput"
                    "text/plain"
                    (int64 payload.Length)
                    (Some artifactId)

            Assert.That(unauthenticatedCreate.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized))

            let! noRoleCreate =
                WorkItemIntegrationHelpers.createArtifactResponseAsync
                    noRoleClient
                    repositoryId
                    "ValidationOutput"
                    "text/plain"
                    (int64 payload.Length)
                    (Some artifactId)

            Assert.That(noRoleCreate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! readerCreate =
                WorkItemIntegrationHelpers.createArtifactResponseAsync
                    readerClient
                    repositoryId
                    "ValidationOutput"
                    "text/plain"
                    (int64 payload.Length)
                    (Some artifactId)

            Assert.That(readerCreate.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))

            let! crossRepoCreate =
                WorkItemIntegrationHelpers.createArtifactResponseAsync
                    crossRepoClient
                    repositoryId
                    "ValidationOutput"
                    "text/plain"
                    (int64 payload.Length)
                    (Some artifactId)

            Assert.That(crossRepoCreate.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! createResult =
                WorkItemIntegrationHelpers.createArtifactResultAsync writerClient repositoryId "ValidationOutput" "text/plain" payload (Some artifactId)

            Assert.That(createResult.ArtifactId, Is.EqualTo(artifactId))
            Assert.That(createResult.BlobPath, Does.Contain(artifactId.ToString()))
            Assert.That(createResult.BlobPath, Does.StartWith("grace-artifacts/"))

            do! WorkItemIntegrationHelpers.uploadBytesWithSasAsync createResult.UploadUri payload

            let! noRoleDownload = WorkItemIntegrationHelpers.getArtifactDownloadUriResponseAsync noRoleClient repositoryId artifactId
            Assert.That(noRoleDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! crossRepoDownload = WorkItemIntegrationHelpers.getArtifactDownloadUriResponseAsync crossRepoClient repositoryId artifactId
            Assert.That(crossRepoDownload.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let! mismatchedScopeDownload = WorkItemIntegrationHelpers.getArtifactDownloadUriResponseAsync crossRepoClient otherRepositoryId artifactId
            Assert.That(mismatchedScopeDownload.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))

            let! mismatchedScopeBody = mismatchedScopeDownload.Content.ReadAsStringAsync()
            Assert.That(mismatchedScopeBody, Does.Contain(ArtifactError.getErrorMessage ArtifactError.ArtifactDoesNotExist))

            let! readerDownloadResponse = WorkItemIntegrationHelpers.getArtifactDownloadUriResponseAsync readerClient repositoryId artifactId
            Assert.That(readerDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! readerDownloadReturnValue = deserializeContent<GraceReturnValue<ArtifactDownloadUriResult>> readerDownloadResponse
            Assert.That(readerDownloadReturnValue.ReturnValue.ArtifactId, Is.EqualTo(artifactId))

            let downloadUri = readerDownloadReturnValue.ReturnValue.DownloadUri
            Assert.That(String.IsNullOrWhiteSpace(downloadUri.AbsoluteUri), Is.False)

            let! downloadedBytes = WorkItemIntegrationHelpers.downloadBytesWithSasAsync downloadUri.AbsoluteUri
            Assert.That(Convert.ToHexString(downloadedBytes), Is.EqualTo(Convert.ToHexString(payload)))
        }

    /// Issue #1378: attachment delete and undelete follow the audience of the private PromotionSet that the add-summary
    /// request named. It fails if an attachment's Created event doesn't carry exactly that source stamp; if a writer outside
    /// the audience changes the attachment, gets a status or error text that differs from the route's missing response,
    /// appends an Artifact event or loses the WorkItem link; if the creator's or a repository admin's operation is refused
    /// or appends no Artifact event; if a public attachment on the same WorkItem is refused too; if the prompt escapes the
    /// check; or if removing the WorkItem's PromotionSet link makes the attachment public.
    [<Test>]
    member _.AttachmentLifecycleFollowsPrivateSourcePromotionSetAudience() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachment-private-source"
            let creator = $"{Guid.NewGuid()}"
            let outsider = $"{Guid.NewGuid()}"
            let repoAdmin = $"{Guid.NewGuid()}"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId creator "RepositoryContributor"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId outsider "RepositoryContributor"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId repoAdmin "RepositoryAdmin"
            use creatorClient = WorkItemIntegrationHelpers.createAuthenticatedClient creator
            use outsiderClient = WorkItemIntegrationHelpers.createAuthenticatedClient outsider
            use adminClient = WorkItemIntegrationHelpers.createAuthenticatedClient repoAdmin
            let observations = ResizeArray<{| Step: string; Status: int; Error: string |}>()

            /// Records one lifecycle response for the evidence file and returns its status and error text.
            let observeAsync step (response: HttpResponseMessage) =
                task {
                    let! body = response.Content.ReadAsStringAsync()

                    let error =
                        if response.IsSuccessStatusCode then
                            String.Empty
                        else
                            (deserialize<GraceError> body).Error

                    observations.Add({| Step = step; Status = int response.StatusCode; Error = error |})
                    return response.StatusCode, error
                }

            let eventCounts = ResizeArray<{| AfterStep: string; ArtifactId: Guid; Events: int |}>()

            /// Reads an Artifact's persisted event count and records it, with the last observed step, for the evidence file.
            let countEventsAsync (artifactId: Guid) =
                task {
                    let! count = WorkItemIntegrationHelpers.getArtifactEventCountAsync repositoryId artifactId

                    let afterStep =
                        if observations.Count = 0 then
                            "setup"
                        else
                            observations[observations.Count - 1].Step

                    eventCounts.Add({| AfterStep = afterStep; ArtifactId = artifactId; Events = count |})
                    return count
                }

            let! workItemId, createdWorkItem =
                WorkItemIntegrationHelpers.createWorkItemWithIdResponseAsync creatorClient repositoryId "private source attachment"

            Assert.That(createdWorkItem.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! promotionSetId = WorkItemIntegrationHelpers.createPrivatePromotionSetAsync creatorClient repositoryId
            let! privateSource = WorkItemIntegrationHelpers.addSummaryForPromotionSetAsync creatorClient repositoryId workItemId promotionSetId
            let privateSummaryId = Guid.Parse privateSource.SummaryArtifactId
            let privatePromptId = Guid.Parse privateSource.PromptArtifactId

            let! publicSource =
                WorkItemIntegrationHelpers.addSummaryAsync creatorClient repositoryId workItemId "# Summary\nPublic source" None None (generateCorrelationId ())

            let publicSummaryId = Guid.Parse publicSource.SummaryArtifactId

            // Each attachment's source is the PromotionSet stamped on its accepted Created event, written in the same actor
            // turn that creates it, so no point in the add-summary request leaves it on the WorkItem without its source.
            for artifactId, name, expected in
                [
                    privateSummaryId, "private summary", Some(string promotionSetId)
                    privatePromptId, "private prompt", Some(string promotionSetId)
                    publicSummaryId, "public summary", None
                ] do
                let! stamps = WorkItemIntegrationHelpers.getArtifactCreatedStampsAsync repositoryId artifactId
                Assert.That(stamps, Is.EqualTo([| expected |]), $"The {name} must have one Created event with the expected source stamp.")

            /// Asserts the WorkItem still links an attachment and reports whether the creator's list shows it as not deleted.
            let isLinkedAndListedAsync (artifactId: Guid) =
                task {
                    let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync creatorClient repositoryId workItemId
                    Assert.That(workItem.ArtifactIds, Has.Member artifactId, "The WorkItem link must not change.")
                    let! listed = WorkItemIntegrationHelpers.listWorkItemAttachmentsAsync creatorClient repositoryId workItemId

                    return
                        listed.Attachments
                        |> Seq.exists (fun attachment -> attachment.ArtifactId = artifactId.ToString())
                }

            // The route's missing response, from an attachment ID that was never created.
            let! unknownDelete =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId (Guid.NewGuid()) "unknown"

            let! missingDeleteStatus, missingDeleteError = observeAsync "outsider deletes an unknown attachment" unknownDelete
            let! unknownUndelete = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId (Guid.NewGuid())
            let! missingUndeleteStatus, missingUndeleteError = observeAsync "outsider undeletes an unknown attachment" unknownUndelete
            Assert.That(missingDeleteStatus, Is.EqualTo(HttpStatusCode.BadRequest))
            Assert.That(missingUndeleteStatus, Is.EqualTo(HttpStatusCode.BadRequest))

            for artifactId, name in [ privateSummaryId, "summary"; privatePromptId, "prompt" ] do
                let! eventsBefore = countEventsAsync artifactId
                Assert.That(eventsBefore, Is.GreaterThan(0), $"The private {name} must have a persisted Artifact event baseline.")
                let! response = WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId artifactId "outsider"
                let! status, error = observeAsync $"outsider deletes the private {name}" response
                Assert.That(status, Is.EqualTo(missingDeleteStatus), $"Outsider delete of the private {name}")
                Assert.That(error, Is.EqualTo(missingDeleteError), $"Outsider delete of the private {name}")
                let! eventsAfter = countEventsAsync artifactId
                Assert.That(eventsAfter, Is.EqualTo(eventsBefore), $"The refused delete of the private {name} must append no Artifact event.")
                let! listed = isLinkedAndListedAsync artifactId
                Assert.That(listed, Is.True, $"The private {name} must stay undeleted.")

            // An attachment on the same WorkItem without private source work stays manageable by any writer.
            let! publicDelete =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId publicSummaryId "outsider"

            let! publicDeleteStatus, _ = observeAsync "outsider deletes the public summary" publicDelete
            Assert.That(publicDeleteStatus, Is.EqualTo(HttpStatusCode.OK))
            let! publicUndelete = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId publicSummaryId
            let! publicUndeleteStatus, _ = observeAsync "outsider undeletes the public summary" publicUndelete
            Assert.That(publicUndeleteStatus, Is.EqualTo(HttpStatusCode.OK))

            // The creator is in the audience; the outsider cannot recover what the creator deleted.
            let! eventsBeforeCreatorDelete = countEventsAsync privateSummaryId

            let! creatorDelete =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync creatorClient repositoryId workItemId privateSummaryId "creator"

            let! creatorDeleteStatus, _ = observeAsync "creator deletes the private summary" creatorDelete
            Assert.That(creatorDeleteStatus, Is.EqualTo(HttpStatusCode.OK))
            let! deletedEvents = countEventsAsync privateSummaryId
            Assert.That(deletedEvents, Is.GreaterThan(eventsBeforeCreatorDelete), "The creator's delete must append an Artifact event.")
            let! outsiderUndelete = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId privateSummaryId
            let! outsiderUndeleteStatus, outsiderUndeleteError = observeAsync "outsider undeletes the private summary" outsiderUndelete
            Assert.That(outsiderUndeleteStatus, Is.EqualTo(missingUndeleteStatus))
            Assert.That(outsiderUndeleteError, Is.EqualTo(missingUndeleteError))
            let! eventsAfterOutsiderUndelete = countEventsAsync privateSummaryId
            Assert.That(eventsAfterOutsiderUndelete, Is.EqualTo(deletedEvents), "The refused undelete must append no Artifact event.")
            let! listedWhileDeleted = isLinkedAndListedAsync privateSummaryId
            Assert.That(listedWhileDeleted, Is.False, "The private summary must stay deleted.")
            let! creatorUndelete = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync creatorClient repositoryId workItemId privateSummaryId
            let! creatorUndeleteStatus, _ = observeAsync "creator undeletes the private summary" creatorUndelete
            Assert.That(creatorUndeleteStatus, Is.EqualTo(HttpStatusCode.OK))
            let! recoveredEvents = countEventsAsync privateSummaryId
            Assert.That(recoveredEvents, Is.GreaterThan(deletedEvents), "The creator's undelete must append an Artifact event.")
            let! listedAfterRecovery = isLinkedAndListedAsync privateSummaryId
            Assert.That(listedAfterRecovery, Is.True)

            // A repository admin is in every PromotionSet audience.
            let! eventsBeforeAdminDelete = countEventsAsync privatePromptId
            let! adminDelete = WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync adminClient repositoryId workItemId privatePromptId "admin"
            let! adminDeleteStatus, _ = observeAsync "repository admin deletes the private prompt" adminDelete
            Assert.That(adminDeleteStatus, Is.EqualTo(HttpStatusCode.OK))
            let! eventsAfterAdminDelete = countEventsAsync privatePromptId
            Assert.That(eventsAfterAdminDelete, Is.GreaterThan(eventsBeforeAdminDelete), "The admin's delete must append an Artifact event.")
            let! adminUndelete = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync adminClient repositoryId workItemId privatePromptId
            let! adminUndeleteStatus, _ = observeAsync "repository admin undeletes the private prompt" adminUndelete
            Assert.That(adminUndeleteStatus, Is.EqualTo(HttpStatusCode.OK))
            let! eventsAfterAdminUndelete = countEventsAsync privatePromptId
            Assert.That(eventsAfterAdminUndelete, Is.GreaterThan(eventsAfterAdminDelete), "The admin's undelete must append an Artifact event.")

            // The source is the add-summary request's PromotionSet, so removing the WorkItem's link does not reveal it.
            let! unlink = WorkItemIntegrationHelpers.removePromotionSetLinkAsync creatorClient repositoryId workItemId promotionSetId
            let! unlinkStatus, _ = observeAsync "creator removes the WorkItem's PromotionSet link" unlink
            Assert.That(unlinkStatus, Is.EqualTo(HttpStatusCode.OK))

            let! eventsBeforeUnlinkedDelete = countEventsAsync privateSummaryId

            let! unlinkedDelete =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId privateSummaryId "outsider"

            let! unlinkedDeleteStatus, unlinkedDeleteError = observeAsync "outsider deletes the private summary after unlink" unlinkedDelete
            Assert.That(unlinkedDeleteStatus, Is.EqualTo(missingDeleteStatus))
            Assert.That(unlinkedDeleteError, Is.EqualTo(missingDeleteError))
            let! eventsAfterUnlinkedDelete = countEventsAsync privateSummaryId
            Assert.That(eventsAfterUnlinkedDelete, Is.EqualTo(eventsBeforeUnlinkedDelete), "The refused delete after unlink must append no Artifact event.")
            let! listedAfterUnlink = isLinkedAndListedAsync privateSummaryId
            Assert.That(listedAfterUnlink, Is.True)

            // Logical deletion keeps the creator in the audience. Treating it as absence would refuse this delete.
            let removeSource = Grace.Shared.Parameters.PromotionSet.DeletePromotionSetParameters()
            removeSource.OwnerId <- ownerId
            removeSource.OrganizationId <- organizationId
            removeSource.RepositoryId <- repositoryId
            removeSource.PromotionSetId <- string promotionSetId
            removeSource.Force <- true
            removeSource.DeleteReason <- "verify retained audience"
            removeSource.CorrelationId <- generateCorrelationId ()
            let! removed = adminClient.PostAsync("/promotion-set/delete", createJsonContent removeSource)
            Assert.That(removed.StatusCode, Is.EqualTo HttpStatusCode.OK)
            let! known = WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync creatorClient repositoryId workItemId privatePromptId "known"
            let! knownStatus, _ = observeAsync "creator deletes after source logical deletion" known
            Assert.That(knownStatus, Is.EqualTo HttpStatusCode.OK)
            let! hidden = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId privatePromptId
            let! hiddenResult = observeAsync "outsider undeletes after source logical deletion" hidden
            Assert.That(hiddenResult, Is.EqualTo((missingUndeleteStatus, missingUndeleteError)))

            // A malformed stamp, empty stream or failed deserialization must never grant admin cleanup.
            // Only a missing record permits it, and a contributor must still see the unknown-attachment response.
            let host = WorkItemIntegrationHelpers.getSharedHostState ()
            use cosmos = AspireTestHost.createCosmosClient host
            let container = cosmos.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)
            TestContext.Progress.WriteLine($"Fixture topic {host.ServiceBusTopic}")
            let corrupt = string (Guid.NewGuid())

            /// Copy real envelopes to fresh keys so the first actor activation reads the seeded history.
            let copyHistory (grain: string) (original: Guid) (newWorkItem: Guid) (template: Guid) (newArtifact: Guid) (stamp: string) =
                task {
                    let key =
                        if grain = "WorkItem" then
                            $"{original:N}+{Guid.Parse repositoryId}"
                        else
                            $"{original:N}"

                    let query =
                        QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @grain AND c.PartitionKey3 = @id")
                            .WithParameter("@repo", repositoryId)
                            .WithParameter("@grain", grain)
                            .WithParameter("@id", key)

                    use iterator = container.GetItemQueryIterator<JsonElement>(query)
                    let! page = iterator.ReadNextAsync()
                    let mutable json = (Seq.exactlyOne page.Resource).GetRawText()

                    for previous, replacement in [ Guid.Parse workItemId, newWorkItem; template, newArtifact ] do
                        json <- json.Replace($"{previous:N}", $"{replacement:N}").Replace(string previous, string replacement)

                    let copy = Nodes.JsonNode.Parse(json).AsObject()

                    for key in [ "_rid"; "_self"; "_etag"; "_attachments"; "_ts" ] do
                        copy.Remove key |> ignore

                    if grain = "Artifact" then
                        let created = copy["State"].AsArray()[0]
                        let properties = (created["Metadata"]["Properties"]).AsObject()
                        properties["PromotionSetId"] <- Nodes.JsonValue.Create stamp
                    elif grain = "PromotionSet" then
                        copy["id"] <- Nodes.JsonValue.Create(copy["id"].GetValue<string>().Replace($"{original:N}", $"{Guid.Parse stamp:N}"))

                        copy["PartitionKey3"] <- Nodes.JsonValue.Create($"{Guid.Parse stamp:N}")

                        if stamp = corrupt then
                            copy["State"] <- Nodes.JsonValue.Create "invalid event stream"
                        else
                            copy["State"] <- Nodes.JsonArray()

                    let key = PartitionKeyBuilder().Add(repositoryId).Add(grain).Add(copy["PartitionKey3"].GetValue<string>()).Build()

                    let! _ = container.CreateItemAsync(copy, key)
                    return ()
                }

            let unreadable = string (Guid.NewGuid())
            let absent = string (Guid.NewGuid())

            for stamp in [ "malformed"; string Guid.Empty; unreadable; corrupt; absent ] do
                let item, artifact = Guid.NewGuid(), Guid.NewGuid()

                if stamp = unreadable || stamp = corrupt then
                    do! copyHistory "PromotionSet" promotionSetId item privateSummaryId artifact stamp

                do! copyHistory "WorkItem" (Guid.Parse workItemId) item privateSummaryId artifact stamp
                do! copyHistory "Artifact" privateSummaryId item privateSummaryId artifact stamp
                let! stamps = WorkItemIntegrationHelpers.getArtifactCreatedStampsAsync repositoryId artifact
                Assert.That(stamps, Is.EqualTo([| Some stamp |]))
                let! before = countEventsAsync artifact
                let refused = if stamp = absent then outsiderClient else adminClient
                let! denied = WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync refused repositoryId (string item) artifact "refused"

                if stamp = corrupt then
                    Assert.That(int denied.StatusCode, Is.GreaterThanOrEqualTo 500)
                else
                    let! result = observeAsync $"refused delete {stamp}" denied
                    Assert.That(result, Is.EqualTo((missingDeleteStatus, missingDeleteError)))

                let! after = countEventsAsync artifact
                Assert.That(after, Is.EqualTo before)

                if stamp = absent then
                    let! deleted = WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync adminClient repositoryId (string item) artifact "cleanup"
                    let! status, _ = observeAsync "admin deletes after confirmed absence" deleted
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK, "Admin delete with confirmed missing source")
                    let! count = countEventsAsync artifact
                    Assert.That(count, Is.EqualTo(before + 1))

                // Undelete checks IsDeleted before loading the source. Use the deleted prompt when delete was refused.
                let! item, artifact =
                    task {
                        if stamp = absent then
                            return item, artifact
                        else
                            let deletedItem, deletedArtifact = Guid.NewGuid(), Guid.NewGuid()
                            do! copyHistory "WorkItem" (Guid.Parse workItemId) deletedItem privatePromptId deletedArtifact stamp
                            do! copyHistory "Artifact" privatePromptId deletedItem privatePromptId deletedArtifact stamp
                            return deletedItem, deletedArtifact
                    }

                let! beforeRestore = countEventsAsync artifact
                let! restore = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync refused repositoryId (string item) artifact

                if stamp = corrupt then
                    Assert.That(int restore.StatusCode, Is.GreaterThanOrEqualTo 500)
                else
                    let! result = observeAsync $"refused undelete {stamp}" restore
                    Assert.That(result, Is.EqualTo((missingUndeleteStatus, missingUndeleteError)))

                let! afterRestore = countEventsAsync artifact
                Assert.That(afterRestore, Is.EqualTo beforeRestore)

                if stamp = absent then
                    let! restored = WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync adminClient repositoryId (string item) artifact
                    let! status, _ = observeAsync "admin undeletes after confirmed absence" restored
                    Assert.That(status, Is.EqualTo HttpStatusCode.OK)
                    let! count = countEventsAsync artifact
                    Assert.That(count, Is.EqualTo(beforeRestore + 1))

            let evidencePath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"issue-1378-attachment-visibility-{repositoryId}.json")

            let evidence =
                {|
                    Issue = 1378
                    RepositoryId = repositoryId
                    WorkItemId = workItemId
                    PromotionSetId = promotionSetId
                    PrivateSummaryId = privateSummaryId
                    PrivatePromptId = privatePromptId
                    PublicSummaryId = publicSummaryId
                    Observations = observations
                    ArtifactEventCounts = eventCounts
                |}

            do! File.WriteAllTextAsync(evidencePath, JsonSerializer.Serialize(evidence, JsonSerializerOptions(WriteIndented = true)))
            TestContext.AddTestAttachment(evidencePath, "Issue #1378 attachment lifecycle responses")
        }

    /// Decision 34A: an attachment's source is the PromotionSet stamped on its accepted Artifact Created event, and nothing
    /// a later request sends changes it. It fails if concurrent add-summary requests sharing a correlation ID don't all
    /// succeed with the same attachment IDs, or leave more than one Created event; if lifecycle visibility doesn't follow
    /// the accepted stamp; if a same-correlation replay naming a different source, or none, changes the stamp or the
    /// lifecycle answer; or if an unstamped attachment, whose WorkItem is linked to a private PromotionSet by the
    /// add-summary link correlation as older records were, is refused to a writer outside that PromotionSet's audience.
    [<Test>]
    member _.AttachmentSourceComesFromAcceptedArtifactCreatedEvent() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-attachment-accepted-source"
            let creator = $"{Guid.NewGuid()}"
            let outsider = $"{Guid.NewGuid()}"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId creator "RepositoryContributor"
            do! WorkItemIntegrationHelpers.grantRepoRoleAsync repositoryId outsider "RepositoryContributor"
            use creatorClient = WorkItemIntegrationHelpers.createAuthenticatedClient creator
            use outsiderClient = WorkItemIntegrationHelpers.createAuthenticatedClient outsider
            let! workItemId, createdWorkItem = WorkItemIntegrationHelpers.createWorkItemWithIdResponseAsync creatorClient repositoryId "accepted source"
            Assert.That(createdWorkItem.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! promotionSetId = WorkItemIntegrationHelpers.createPrivatePromotionSetAsync creatorClient repositoryId
            let source = Some promotionSetId
            let stampOf (value: Guid option) = value |> Option.map string
            let evidence = ResizeArray<obj>()

            // The route's missing response, from an attachment ID that was never created.
            let! unknownDelete =
                WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId (Guid.NewGuid()) "unknown"

            let! unknownBody = unknownDelete.Content.ReadAsStringAsync()
            let missingStatus = unknownDelete.StatusCode
            let missingError = (deserialize<GraceError> unknownBody).Error
            Assert.That(missingStatus, Is.EqualTo(HttpStatusCode.BadRequest))

            /// Sends add-summary requests in parallel, one per listed source, all under one correlation ID, and returns the
            /// summary and prompt IDs every request must agree on.
            let submitConcurrentlyAsync scenario (sources: Guid option list) correlationId =
                task {
                    let requests =
                        sources
                        |> List.map (fun requestSource ->
                            task {
                                let! response =
                                    WorkItemIntegrationHelpers.addSourcedSummaryResponseAsync creatorClient repositoryId workItemId requestSource correlationId

                                let! body = response.Content.ReadAsStringAsync()
                                return requestSource, response.StatusCode, body
                            })
                        |> List.toArray

                    let! responses = Task.WhenAll(requests)

                    let results =
                        responses
                        |> Array.map (fun (requestSource, status, body) ->
                            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"{scenario}: {body}")

                            let result = (deserialize<GraceReturnValue<Parameters.WorkItem.AddSummaryResult>> body).ReturnValue

                            requestSource, result)

                    let summaryIds =
                        results
                        |> Array.map (fun (_, result) -> result.SummaryArtifactId)
                        |> Array.distinct

                    let promptIds =
                        results
                        |> Array.map (fun (_, result) -> result.PromptArtifactId)
                        |> Array.distinct

                    Assert.That(summaryIds.Length, Is.EqualTo(1), $"{scenario}: every request must return the same summary.")
                    Assert.That(promptIds.Length, Is.EqualTo(1), $"{scenario}: every request must return the same prompt.")

                    evidence.Add(
                        {|
                            Scenario = scenario
                            CorrelationId = correlationId
                            Responses =
                                results
                                |> Array.map (fun (requestSource, result) ->
                                    {| RequestedSource = stampOf requestSource; EchoedPromotionSetId = result.PromotionSetId |})
                        |}
                    )

                    return Guid.Parse summaryIds[0], Guid.Parse promptIds[0]
                }

            /// Reads an attachment's single accepted Created event stamp, then checks that an outsider's delete and undelete
            /// follow it: refused with the missing response and no Artifact event when stamped, allowed when unstamped.
            let assertLifecycleFollowsStampAsync scenario (artifactId: Guid) =
                task {
                    let! stamps = WorkItemIntegrationHelpers.getArtifactCreatedStampsAsync repositoryId artifactId
                    Assert.That(stamps.Length, Is.EqualTo(1), $"{scenario}: {artifactId} must have exactly one Created event.")
                    let stamp = stamps[0]
                    let! eventsBefore = WorkItemIntegrationHelpers.getArtifactEventCountAsync repositoryId artifactId

                    let! deleteResponse =
                        WorkItemIntegrationHelpers.deleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId artifactId "outsider"

                    let! deleteBody = deleteResponse.Content.ReadAsStringAsync()
                    let! eventsAfterDelete = WorkItemIntegrationHelpers.getArtifactEventCountAsync repositoryId artifactId

                    match stamp with
                    | Some value ->
                        Assert.That(value, Is.EqualTo(string promotionSetId), $"{scenario}: the stamp must name the requested PromotionSet.")
                        Assert.That(deleteResponse.StatusCode, Is.EqualTo(missingStatus), $"{scenario}: outsider delete of {artifactId}")
                        Assert.That((deserialize<GraceError> deleteBody).Error, Is.EqualTo(missingError), $"{scenario}: outsider delete of {artifactId}")
                        Assert.That(eventsAfterDelete, Is.EqualTo(eventsBefore), $"{scenario}: a refused delete must append no Artifact event.")
                    | None ->
                        Assert.That(deleteResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{scenario}: outsider delete of {artifactId}: {deleteBody}")
                        Assert.That(eventsAfterDelete, Is.GreaterThan(eventsBefore), $"{scenario}: an allowed delete must append an Artifact event.")

                        let! undeleteResponse =
                            WorkItemIntegrationHelpers.undeleteWorkItemAttachmentResponseAsync outsiderClient repositoryId workItemId artifactId

                        let! undeleteBody = undeleteResponse.Content.ReadAsStringAsync()

                        Assert.That(
                            undeleteResponse.StatusCode,
                            Is.EqualTo(HttpStatusCode.OK),
                            $"{scenario}: outsider undelete of {artifactId}: {undeleteBody}"
                        )

                    evidence.Add(
                        {|
                            Scenario = scenario
                            ArtifactId = artifactId
                            AcceptedStamp = stamp
                            OutsiderDeleteStatus = int deleteResponse.StatusCode
                            EventsBefore = eventsBefore
                            EventsAfterDelete = eventsAfterDelete
                        |}
                    )

                    return stamp
                }

            // Concurrent requests that share a correlation ID and a source converge on one stamped Created event.
            let! sameSummaryId, samePromptId = submitConcurrentlyAsync "concurrent, same source" (List.replicate 4 source) (generateCorrelationId ())
            let! sameSummaryStamp = assertLifecycleFollowsStampAsync "concurrent, same source" sameSummaryId
            let! samePromptStamp = assertLifecycleFollowsStampAsync "concurrent, same source" samePromptId
            Assert.That(sameSummaryStamp, Is.EqualTo(stampOf source))
            Assert.That(samePromptStamp, Is.EqualTo(stampOf source))

            // Concurrent requests that disagree about the source: whichever Create the Artifact actor accepts decides, per
            // attachment, and the lifecycle answer follows that accepted stamp.
            let! mixedSummaryId, mixedPromptId = submitConcurrentlyAsync "concurrent, mixed sources" [ source; None; source; None ] (generateCorrelationId ())

            let! _ = assertLifecycleFollowsStampAsync "concurrent, mixed sources" mixedSummaryId
            let! _ = assertLifecycleFollowsStampAsync "concurrent, mixed sources" mixedPromptId

            // A replay that drops the source can't make a stamped attachment public.
            let stampedFirst = generateCorrelationId ()
            let! stampedSummaryId, stampedPromptId = submitConcurrentlyAsync "stamped, then replayed" [ source ] stampedFirst
            let! replayedSummaryId, replayedPromptId = submitConcurrentlyAsync "stamped, then replayed without source" [ None ] stampedFirst
            Assert.That((replayedSummaryId, replayedPromptId), Is.EqualTo((stampedSummaryId, stampedPromptId)))
            let! stampedSummaryStamp = assertLifecycleFollowsStampAsync "stamped, then replayed without source" stampedSummaryId
            let! stampedPromptStamp = assertLifecycleFollowsStampAsync "stamped, then replayed without source" stampedPromptId
            Assert.That(stampedSummaryStamp, Is.EqualTo(stampOf source))
            Assert.That(stampedPromptStamp, Is.EqualTo(stampOf source))

            // An unstamped submission replayed with a source keeps no source. The replay records the PromotionSet link under
            // the add-summary link correlation, the shape older records have: link present, Created event unstamped.
            let unstampedFirst = generateCorrelationId ()
            let! unstampedSummaryId, unstampedPromptId = submitConcurrentlyAsync "unstamped" [ None ] unstampedFirst
            let! _ = submitConcurrentlyAsync "unstamped, then replayed with source" [ source ] unstampedFirst
            let! workItemEvents = WorkItemIntegrationHelpers.getWorkItemEventsAsync repositoryId (Guid.Parse workItemId)

            let olderShapeLink =
                workItemEvents
                |> Array.exists (fun (workItemEvent: WorkItemEvent) ->
                    workItemEvent.Metadata.CorrelationId = $"{unstampedFirst}:add-summary:promotion-set-link"
                    && (match workItemEvent.Event with
                        | WorkItemEventType.PromotionSetLinked linked -> linked = promotionSetId
                        | _ -> false))

            Assert.That(olderShapeLink, Is.True, "The replay must link the PromotionSet under the add-summary link correlation.")
            let! workItem = WorkItemIntegrationHelpers.getWorkItemDtoAsync creatorClient repositoryId workItemId
            Assert.That(workItem.PromotionSetIds, Has.Member promotionSetId)
            let! unstampedSummaryStamp = assertLifecycleFollowsStampAsync "unstamped record with linked private PromotionSet" unstampedSummaryId
            let! unstampedPromptStamp = assertLifecycleFollowsStampAsync "unstamped record with linked private PromotionSet" unstampedPromptId
            Assert.That(unstampedSummaryStamp, Is.EqualTo(None: string option))
            Assert.That(unstampedPromptStamp, Is.EqualTo(None: string option))

            let evidencePath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"decision-34a-accepted-source-{repositoryId}.json")

            let document =
                {|
                    Issue = 1378
                    Decision = "34A"
                    RepositoryId = repositoryId
                    WorkItemId = workItemId
                    PromotionSetId = promotionSetId
                    MissingStatus = int missingStatus
                    MissingError = missingError
                    Steps = evidence
                |}

            do! File.WriteAllTextAsync(evidencePath, JsonSerializer.Serialize(document, JsonSerializerOptions(WriteIndented = true)))
            TestContext.AddTestAttachment(evidencePath, "Decision 34A accepted-source evidence")
        }

/// Covers work item SDK smoke scenarios.
[<NonParallelizable>]
type WorkItemSdkSmokeIntegrationTests() =

    /// Runs with SDK authentication with the configured test context.
    let runWithSdkAuthentication (testBody: unit -> Task<unit>) =
        WorkItemIntegrationHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
            task {
                do! WorkItemIntegrationHelpers.configureSdkForServerAsync ()
                return! testBody ()
            })

    /// Verifies the SDK work item link apis round trip scenario.
    [<Test>]
    member _.SdkWorkItemLinkApisRoundTrip() =
        task {
            do!
                runWithSdkAuthentication (fun () ->
                    task {
                        let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-sdk-roundtrip"
                        let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "sdk links"
                        let referenceId = Guid.NewGuid()
                        let! promotionSetId = WorkItemIntegrationHelpers.createPromotionSetAsync repositoryId

                        do! WorkItemIntegrationHelpers.linkReferenceAsync repositoryId workItemId referenceId
                        do! WorkItemIntegrationHelpers.linkPromotionSetAsync repositoryId workItemId promotionSetId

                        let linksParameters = Parameters.WorkItem.GetWorkItemLinksParameters()
                        linksParameters.OwnerId <- ownerId
                        linksParameters.OrganizationId <- organizationId
                        linksParameters.RepositoryId <- repositoryId
                        linksParameters.WorkItemId <- workItemId
                        linksParameters.CorrelationId <- generateCorrelationId ()

                        let! linksResult = Grace.SDK.WorkItem.GetLinks linksParameters

                        let linked =
                            match linksResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected SDK GetLinks success but got error: {error.Error}")
                                WorkItemLinksDto.Default

                        Assert.That(linked.ReferenceIds, Has.Member(referenceId))
                        Assert.That(linked.PromotionSetIds, Has.Member(promotionSetId))

                        let! summaryArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "AgentSummary"
                        let! promptArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "Prompt"
                        let! notesArtifactId = WorkItemIntegrationHelpers.createArtifactAsync repositoryId "ReviewNotes"

                        do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId summaryArtifactId
                        do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId promptArtifactId
                        do! WorkItemIntegrationHelpers.linkArtifactAsync repositoryId workItemId notesArtifactId

                        let removeReferenceParameters = Parameters.WorkItem.RemoveReferenceLinkParameters()
                        removeReferenceParameters.OwnerId <- ownerId
                        removeReferenceParameters.OrganizationId <- organizationId
                        removeReferenceParameters.RepositoryId <- repositoryId
                        removeReferenceParameters.WorkItemId <- workItemId
                        removeReferenceParameters.ReferenceId <- referenceId.ToString()
                        removeReferenceParameters.CorrelationId <- generateCorrelationId ()

                        let! removeReferenceResult = Grace.SDK.WorkItem.RemoveReferenceLink removeReferenceParameters
                        Assert.That(removeReferenceResult.IsOk, Is.True)

                        let removePromotionParameters = Parameters.WorkItem.RemovePromotionSetLinkParameters()
                        removePromotionParameters.OwnerId <- ownerId
                        removePromotionParameters.OrganizationId <- organizationId
                        removePromotionParameters.RepositoryId <- repositoryId
                        removePromotionParameters.WorkItemId <- workItemId
                        removePromotionParameters.PromotionSetId <- promotionSetId.ToString()
                        removePromotionParameters.CorrelationId <- generateCorrelationId ()

                        let! removePromotionResult = Grace.SDK.WorkItem.RemovePromotionSetLink removePromotionParameters
                        Assert.That(removePromotionResult.IsOk, Is.True)

                        let removeArtifactParameters = Parameters.WorkItem.RemoveArtifactLinkParameters()
                        removeArtifactParameters.OwnerId <- ownerId
                        removeArtifactParameters.OrganizationId <- organizationId
                        removeArtifactParameters.RepositoryId <- repositoryId
                        removeArtifactParameters.WorkItemId <- workItemId
                        removeArtifactParameters.ArtifactId <- summaryArtifactId.ToString()
                        removeArtifactParameters.CorrelationId <- generateCorrelationId ()

                        let! removeArtifactResult = Grace.SDK.WorkItem.RemoveArtifactLink removeArtifactParameters
                        Assert.That(removeArtifactResult.IsOk, Is.True)

                        let removeSummaryParameters = Parameters.WorkItem.RemoveArtifactTypeLinksParameters()
                        removeSummaryParameters.OwnerId <- ownerId
                        removeSummaryParameters.OrganizationId <- organizationId
                        removeSummaryParameters.RepositoryId <- repositoryId
                        removeSummaryParameters.WorkItemId <- workItemId
                        removeSummaryParameters.ArtifactType <- "summary"
                        removeSummaryParameters.CorrelationId <- generateCorrelationId ()

                        let! removeSummaryResult = Grace.SDK.WorkItem.RemoveArtifactTypeLinks removeSummaryParameters
                        Assert.That(removeSummaryResult.IsOk, Is.True)

                        let removePromptParameters = Parameters.WorkItem.RemoveArtifactTypeLinksParameters()
                        removePromptParameters.OwnerId <- ownerId
                        removePromptParameters.OrganizationId <- organizationId
                        removePromptParameters.RepositoryId <- repositoryId
                        removePromptParameters.WorkItemId <- workItemId
                        removePromptParameters.ArtifactType <- "prompt"
                        removePromptParameters.CorrelationId <- generateCorrelationId ()

                        let! removePromptResult = Grace.SDK.WorkItem.RemoveArtifactTypeLinks removePromptParameters
                        Assert.That(removePromptResult.IsOk, Is.True)

                        let removeNotesParameters = Parameters.WorkItem.RemoveArtifactTypeLinksParameters()
                        removeNotesParameters.OwnerId <- ownerId
                        removeNotesParameters.OrganizationId <- organizationId
                        removeNotesParameters.RepositoryId <- repositoryId
                        removeNotesParameters.WorkItemId <- workItemId
                        removeNotesParameters.ArtifactType <- "notes"
                        removeNotesParameters.CorrelationId <- generateCorrelationId ()

                        let! removeNotesResult = Grace.SDK.WorkItem.RemoveArtifactTypeLinks removeNotesParameters
                        Assert.That(removeNotesResult.IsOk, Is.True)

                        let removePromptArtifactParameters = Parameters.WorkItem.RemoveArtifactLinkParameters()
                        removePromptArtifactParameters.OwnerId <- ownerId
                        removePromptArtifactParameters.OrganizationId <- organizationId
                        removePromptArtifactParameters.RepositoryId <- repositoryId
                        removePromptArtifactParameters.WorkItemId <- workItemId
                        removePromptArtifactParameters.ArtifactId <- promptArtifactId.ToString()
                        removePromptArtifactParameters.CorrelationId <- generateCorrelationId ()

                        let! removePromptArtifactResult = Grace.SDK.WorkItem.RemoveArtifactLink removePromptArtifactParameters
                        Assert.That(removePromptArtifactResult.IsOk, Is.True)

                        let removeNotesArtifactParameters = Parameters.WorkItem.RemoveArtifactLinkParameters()
                        removeNotesArtifactParameters.OwnerId <- ownerId
                        removeNotesArtifactParameters.OrganizationId <- organizationId
                        removeNotesArtifactParameters.RepositoryId <- repositoryId
                        removeNotesArtifactParameters.WorkItemId <- workItemId
                        removeNotesArtifactParameters.ArtifactId <- notesArtifactId.ToString()
                        removeNotesArtifactParameters.CorrelationId <- generateCorrelationId ()

                        let! removeNotesArtifactResult = Grace.SDK.WorkItem.RemoveArtifactLink removeNotesArtifactParameters
                        Assert.That(removeNotesArtifactResult.IsOk, Is.True)

                        let! linksAfterResult = Grace.SDK.WorkItem.GetLinks linksParameters

                        let afterRemoval =
                            match linksAfterResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected SDK GetLinks success but got error after removals: {error.Error}")
                                WorkItemLinksDto.Default

                        Assert.That(afterRemoval.ReferenceIds, Is.Empty)
                        Assert.That(afterRemoval.PromotionSetIds, Is.Empty)
                        Assert.That(afterRemoval.AgentSummaryArtifactIds, Is.Empty)
                        Assert.That(afterRemoval.PromptArtifactIds, Is.Empty)
                        Assert.That(afterRemoval.ReviewNotesArtifactIds, Is.Empty)
                        Assert.That(afterRemoval.OtherArtifactIds, Is.Empty)
                    })
        }

    /// Verifies the SDK work item attachment apis support list show and download scenario.
    [<Test>]
    member _.SdkWorkItemAttachmentApisSupportListShowAndDownload() =
        task {
            do!
                runWithSdkAuthentication (fun () ->
                    task {
                        let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-sdk-attachments"
                        let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "sdk attachments"

                        let firstSummaryContent = "sdk summary one"
                        let secondSummaryContent = "sdk summary two"

                        let! firstSummary =
                            WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId firstSummaryContent None None (generateCorrelationId ())

                        do! Task.Delay(20)

                        let! secondSummary =
                            WorkItemIntegrationHelpers.addSummaryAsync Client repositoryId workItemId secondSummaryContent None None (generateCorrelationId ())

                        let listParameters = Parameters.WorkItem.ListWorkItemAttachmentsParameters()
                        listParameters.OwnerId <- ownerId
                        listParameters.OrganizationId <- organizationId
                        listParameters.RepositoryId <- repositoryId
                        listParameters.WorkItemId <- workItemId
                        listParameters.CorrelationId <- generateCorrelationId ()

                        let! listResult = Grace.SDK.WorkItem.ListAttachments listParameters

                        let attachments =
                            match listResult with
                            | Ok returnValue -> returnValue.ReturnValue.Attachments |> Seq.toArray
                            | Error error ->
                                Assert.Fail($"Expected SDK ListAttachments success but got error: {error.Error}")
                                Array.empty

                        Assert.That(attachments |> Array.map (fun attachment -> attachment.ArtifactId), Has.Member(firstSummary.SummaryArtifactId))

                        Assert.That(attachments |> Array.map (fun attachment -> attachment.ArtifactId), Has.Member(secondSummary.SummaryArtifactId))

                        let orderedAttachmentIds = attachments |> Array.map (fun attachment -> attachment.ArtifactId)

                        Assert.That(orderedAttachmentIds.Length, Is.GreaterThanOrEqualTo(1))

                        let showParameters = Parameters.WorkItem.ShowWorkItemAttachmentParameters()
                        showParameters.OwnerId <- ownerId
                        showParameters.OrganizationId <- organizationId
                        showParameters.RepositoryId <- repositoryId
                        showParameters.WorkItemId <- workItemId
                        showParameters.AttachmentType <- "summary"
                        showParameters.Latest <- true
                        showParameters.CorrelationId <- generateCorrelationId ()

                        let! showResult = Grace.SDK.WorkItem.ShowAttachment showParameters

                        let shownAttachment =
                            match showResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected SDK ShowAttachment success but got error: {error.Error}")
                                Parameters.WorkItem.ShowWorkItemAttachmentResult()

                        Assert.That(String.IsNullOrWhiteSpace(shownAttachment.ArtifactId), Is.False)

                        let downloadParameters = Parameters.WorkItem.DownloadWorkItemAttachmentParameters()
                        downloadParameters.OwnerId <- ownerId
                        downloadParameters.OrganizationId <- organizationId
                        downloadParameters.RepositoryId <- repositoryId
                        downloadParameters.WorkItemId <- workItemId
                        downloadParameters.ArtifactId <- shownAttachment.ArtifactId
                        downloadParameters.CorrelationId <- generateCorrelationId ()

                        let! downloadResult = Grace.SDK.WorkItem.DownloadAttachment downloadParameters

                        let download =
                            match downloadResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error ->
                                Assert.Fail($"Expected SDK DownloadAttachment success but got error: {error.Error}")
                                Parameters.WorkItem.DownloadWorkItemAttachmentResult()

                        Assert.That(download.ArtifactId, Is.EqualTo(shownAttachment.ArtifactId))
                        Assert.That(download.AttachmentType, Is.EqualTo("summary"))
                        Assert.That(String.IsNullOrWhiteSpace(download.DownloadUri), Is.False)
                    })
        }

    /// Verifies the SDK work item link apis propagate validation not found and authorization errors scenario.
    [<Test>]
    member _.SdkWorkItemLinkApisPropagateValidationNotFoundAndAuthorizationErrors() =
        task {
            let! repositoryId = WorkItemIntegrationHelpers.createRepositoryAsync "wi-sdk-errors"
            let! workItemId = WorkItemIntegrationHelpers.createWorkItemAsync repositoryId "sdk errors"

            do!
                runWithSdkAuthentication (fun () ->
                    task {
                        let invalidParameters = Parameters.WorkItem.GetWorkItemLinksParameters()
                        invalidParameters.OwnerId <- ownerId
                        invalidParameters.OrganizationId <- organizationId
                        invalidParameters.RepositoryId <- repositoryId
                        invalidParameters.WorkItemId <- "0"
                        invalidParameters.CorrelationId <- generateCorrelationId ()

                        let! invalidResult = Grace.SDK.WorkItem.GetLinks invalidParameters

                        match invalidResult with
                        | Ok _ -> Assert.Fail("Expected validation error for non-positive WorkItemNumber.")
                        | Error error -> Assert.That(error.Error, Does.Contain(WorkItemError.getErrorMessage WorkItemError.InvalidWorkItemNumber))

                        let notFoundParameters = Parameters.WorkItem.GetWorkItemLinksParameters()
                        notFoundParameters.OwnerId <- ownerId
                        notFoundParameters.OrganizationId <- organizationId
                        notFoundParameters.RepositoryId <- repositoryId
                        notFoundParameters.WorkItemId <- Int64.MaxValue.ToString()
                        notFoundParameters.CorrelationId <- generateCorrelationId ()

                        let! notFoundResult = Grace.SDK.WorkItem.GetLinks notFoundParameters

                        match notFoundResult with
                        | Ok _ -> Assert.Fail("Expected not-found error for unknown WorkItemNumber.")
                        | Error error -> Assert.That(error.Error, Does.Contain(WorkItemError.getErrorMessage WorkItemError.WorkItemDoesNotExist))

                        Grace.SDK.Auth.clearTokenProvider ()

                        let unauthorizedParameters = Parameters.WorkItem.GetWorkItemLinksParameters()
                        unauthorizedParameters.OwnerId <- ownerId
                        unauthorizedParameters.OrganizationId <- organizationId
                        unauthorizedParameters.RepositoryId <- repositoryId
                        unauthorizedParameters.WorkItemId <- workItemId
                        unauthorizedParameters.CorrelationId <- generateCorrelationId ()

                        let! unauthorizedResult = Grace.SDK.WorkItem.GetLinks unauthorizedParameters

                        match unauthorizedResult with
                        | Ok _ -> Assert.Fail("Expected authorization error when SDK token provider is not configured.")
                        | Error _ -> ()
                    })
        }
