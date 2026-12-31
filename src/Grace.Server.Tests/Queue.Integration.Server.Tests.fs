namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Common
open Grace.Types.Policy
open Grace.Types.PromotionSet
open Grace.Types.Queue
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks

/// Groups shared helpers for queue integration test helpers.
module internal QueueIntegrationTestHelpers =
    /// Builds get branch parameters for route calls.
    let getBranchParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Branch.GetBranchParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.BranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds queue status parameters for route calls.
    let queueStatusParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Queue.QueueStatusParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds queue action parameters for route calls.
    let queueActionParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Queue.QueueActionParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds enqueue parameters for route calls.
    let enqueueParameters (repositoryId: string) (branchId: string) (promotionSetId: string) =
        let parameters = Parameters.Queue.EnqueueParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.PromotionSetId <- promotionSetId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds dequeue parameters for route calls.
    let dequeueParameters (repositoryId: string) (branchId: string) (promotionSetId: string) =
        let parameters = Parameters.Queue.PromotionSetActionParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.PromotionSetId <- promotionSetId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Posts Async to the running test server.
    let postAsync (route: string) (content: HttpContent) =
        let request = new HttpRequestMessage(HttpMethod.Post, route)
        request.Headers.Add(Constants.CorrelationIdHeaderKey, generateCorrelationId ())
        request.Content <- content
        Client.SendAsync(request)

    /// Waits for for branch to become observable in the test host.
    let waitForBranchAsync (repositoryId: string) (branchId: string) =
        task {
            let timeoutAt = DateTime.UtcNow.AddSeconds(15.0)
            let mutable foundBranch: Branch.BranchDto option = Option.None
            let mutable lastBody = String.Empty
            let mutable lastStatus = HttpStatusCode.OK

            while foundBranch.IsNone && DateTime.UtcNow < timeoutAt do
                let! response = postAsync "/branch/get" (createJsonContent (getBranchParameters repositoryId branchId))
                let! body = response.Content.ReadAsStringAsync()
                lastBody <- body
                lastStatus <- response.StatusCode

                if response.StatusCode = HttpStatusCode.OK then
                    let returnValue = deserialize<GraceReturnValue<Branch.BranchDto>> body
                    foundBranch <- Some returnValue.ReturnValue
                else
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            if foundBranch.IsSome then
                return foundBranch.Value
            else
                Assert.Fail($"Timed out waiting for branch {branchId} in repository {repositoryId}. Last status: {lastStatus}; body: {lastBody}")
                return Unchecked.defaultof<Branch.BranchDto>
        }

    /// Builds a deterministic isolated branch for integration setup fixture for the server integration queue Integration assertions.
    let createIsolatedBranchAsync (repositoryId: string) =
        task {
            let parentBranchId = repositoryDefaultBranchIds[0]
            let! parentBranch = waitForBranchAsync repositoryId parentBranchId
            let branchId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.BranchName <- $"queue-proof-{Guid.NewGuid():N}"
            parameters.ParentBranchId <- $"{parentBranch.BranchId}"
            parameters.ParentBranchName <- $"{parentBranch.BranchName}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = postAsync "/branch/create" (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return! waitForBranchAsync repositoryId branchId
        }

    /// Builds a deterministic promotion set for integration setup fixture for the server integration queue Integration assertions.
    let createPromotionSetAsync (repositoryId: string) (branchId: string) =
        task {
            let promotionSetId = $"{Guid.NewGuid()}"
            let parameters = Parameters.PromotionSet.CreatePromotionSetParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId
            parameters.TargetBranchId <- branchId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = postAsync "/promotion-set/create" (createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return promotionSetId
        }

    /// Gets queue with body from the running test server.
    let getQueueWithBodyAsync (repositoryId: string) (branchId: string) =
        task {
            let! response = postAsync "/queue/status" (createJsonContent (queueStatusParameters repositoryId branchId))
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            use document = JsonDocument.Parse(body)
            let root = document.RootElement
            let mutable returnValueElement = Unchecked.defaultof<JsonElement>

            let queueJson =
                if root.TryGetProperty("ReturnValue", &returnValueElement) then
                    returnValueElement.GetRawText()
                elif root.TryGetProperty("returnValue", &returnValueElement) then
                    returnValueElement.GetRawText()
                else
                    body

            try
                return deserialize<PromotionQueue> queueJson, body
            with ex ->
                Assert.Fail($"Expected queue status JSON to deserialize as PromotionQueue. Body: {body}. Error: {ex.Message}")
                return PromotionQueue.Default, body
        }

    /// Gets queue from the running test server.
    let getQueueAsync repositoryId branchId =
        task {
            let! queue, _body = getQueueWithBodyAsync repositoryId branchId
            return queue
        }

    /// Posts ok with body to the running test server.
    let postOkWithBodyAsync (route: string) (content: HttpContent) =
        task {
            let! response = postAsync route content
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Posts ok to the running test server.
    let postOkAsync route content =
        task {
            let! _body = postOkWithBodyAsync route content
            return ()
        }

    /// Asserts bad request contains for integration responses.
    let assertBadRequestContainsAsync expectedText (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain(expectedText))
        }

/// Covers queue API scenarios.
[<NonParallelizable>]
type QueueApiIntegrationTests() =

    /// Hold the end of each HTTP body until both requests have started on the fresh Branch.
    [<Test>]
    member _.OverlappingFirstEnqueuesInitializeOnceAndKeepBothPromotionSets() =
        task {
            let repositoryId = repositoryIds[0]
            let! branch = QueueIntegrationTestHelpers.createIsolatedBranchAsync repositoryId
            let branchId = string branch.BranchId
            let! first = QueueIntegrationTestHelpers.createPromotionSetAsync repositoryId branchId
            let! second = QueueIntegrationTestHelpers.createPromotionSetAsync repositoryId branchId
            let bothStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable started = 0

            /// Flush a JSON prefix before waiting so even a fast server cannot finish either request alone.
            let enqueue promotionSetId =
                task {
                    let parameters = QueueIntegrationTestHelpers.enqueueParameters repositoryId branchId promotionSetId
                    use json = createJsonContent parameters
                    let! bytes = json.ReadAsByteArrayAsync()

                    use content =
                        { new HttpContent() with
                            override _.TryComputeLength(length) =
                                length <- int64 bytes.Length
                                true

                            override _.SerializeToStreamAsync(stream, _) =
                                task {
                                    do! stream.WriteAsync(bytes, 0, 1)
                                    do! stream.FlushAsync()

                                    if System.Threading.Interlocked.Increment(&started) = 2 then
                                        bothStarted.SetResult(())

                                    do! bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(30.0))
                                    do! stream.WriteAsync(bytes, 1, bytes.Length - 1)
                                }
                                :> Task
                        }

                    content.Headers.ContentType <- json.Headers.ContentType
                    use! response = QueueIntegrationTestHelpers.postAsync "/queue/enqueue" content
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
                }

            let! _ = Task.WhenAll [| enqueue first; enqueue second |]
            let! queue = QueueIntegrationTestHelpers.getQueueAsync repositoryId branchId
            Assert.That(queue.TargetBranchId, Is.EqualTo(branch.BranchId))
            Assert.That(queue.PolicySnapshotId, Is.EqualTo(PolicySnapshotId ""))
            Assert.That(queue.PromotionSetIds, Is.EquivalentTo([ Guid.Parse first; Guid.Parse second ]))

            do!
                AspireTestHost.OrleansClient.withClientAsync HostState.Value (fun client ->
                    task {
                        let actor = client.GetGrain<Grace.Actors.Interfaces.IPromotionQueueActor>(branch.BranchId)
                        let! events = actor.GetEvents(generateCorrelationId ())

                        let initializations =
                            events
                            |> Seq.choose (fun entry ->
                                match entry.Event with
                                | PromotionQueueEventType.Initialized(id, _) -> Some id
                                | _ -> Option.None)
                            |> Seq.toList

                        Assert.That(initializations, Is.EqualTo([ branch.BranchId ]))
                    }
                    :> Task)
        }

    /// Verifies the queue status enqueue pause resume and dequeue follow hosted lifecycle scenario.
    [<Test>]
    member _.QueueStatusEnqueuePauseResumeAndDequeueFollowHostedLifecycle() =
        task {
            let repositoryId = repositoryIds[0]
            let! branch = QueueIntegrationTestHelpers.createIsolatedBranchAsync repositoryId
            let branchId = $"{branch.BranchId}"
            let! promotionSetId = QueueIntegrationTestHelpers.createPromotionSetAsync repositoryId branchId

            let! enqueueBody =
                QueueIntegrationTestHelpers.postOkWithBodyAsync
                    "/queue/enqueue"
                    (createJsonContent (QueueIntegrationTestHelpers.enqueueParameters repositoryId branchId promotionSetId))

            let! enqueued, enqueuedBody = QueueIntegrationTestHelpers.getQueueWithBodyAsync repositoryId branchId
            let lifecycleMessage = $"Enqueue body: {enqueueBody}{Environment.NewLine}Status body: {enqueuedBody}"
            Assert.That(enqueued.TargetBranchId, Is.EqualTo(branch.BranchId), lifecycleMessage)
            Assert.That(enqueued.PolicySnapshotId, Is.EqualTo(PolicySnapshotId ""), lifecycleMessage)
            Assert.That(enqueued.State, Is.EqualTo(QueueState.Idle), lifecycleMessage)
            Assert.That(enqueued.PromotionSetIds, Does.Contain(Guid.Parse promotionSetId), lifecycleMessage)

            do!
                QueueIntegrationTestHelpers.postOkAsync
                    "/queue/pause"
                    (createJsonContent (QueueIntegrationTestHelpers.queueActionParameters repositoryId branchId))

            let! paused = QueueIntegrationTestHelpers.getQueueAsync repositoryId branchId
            Assert.That(paused.State, Is.EqualTo(QueueState.Paused))
            Assert.That(paused.PromotionSetIds, Does.Contain(Guid.Parse promotionSetId))

            do!
                QueueIntegrationTestHelpers.postOkAsync
                    "/queue/resume"
                    (createJsonContent (QueueIntegrationTestHelpers.queueActionParameters repositoryId branchId))

            let! resumed = QueueIntegrationTestHelpers.getQueueAsync repositoryId branchId
            Assert.That(resumed.State, Is.EqualTo(QueueState.Idle))
            Assert.That(resumed.PromotionSetIds, Does.Contain(Guid.Parse promotionSetId))

            do!
                QueueIntegrationTestHelpers.postOkAsync
                    "/queue/dequeue"
                    (createJsonContent (QueueIntegrationTestHelpers.dequeueParameters repositoryId branchId promotionSetId))

            let! dequeued = QueueIntegrationTestHelpers.getQueueAsync repositoryId branchId
            Assert.That(dequeued.State, Is.EqualTo(QueueState.Idle))
            Assert.That(dequeued.PromotionSetIds, Is.Empty)
        }

    /// Invalid and unknown PromotionSets still fail before queue initialization.
    [<Test>]
    member _.QueueEnqueueRejectsInvalidAndUnknownPromotionSets() =
        task {
            let repositoryId = repositoryIds[0]
            let invalidPromotionBranchId = $"{Guid.NewGuid()}"

            let! invalidPromotionResponse =
                QueueIntegrationTestHelpers.postAsync
                    "/queue/enqueue"
                    (createJsonContent (QueueIntegrationTestHelpers.enqueueParameters repositoryId invalidPromotionBranchId "not-a-promotion-set"))

            do! QueueIntegrationTestHelpers.assertBadRequestContainsAsync (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) invalidPromotionResponse

            let! stalePromotionResponse =
                QueueIntegrationTestHelpers.postAsync
                    "/queue/enqueue"
                    (createJsonContent (QueueIntegrationTestHelpers.enqueueParameters repositoryId invalidPromotionBranchId $"{Guid.NewGuid()}"))

            do! QueueIntegrationTestHelpers.assertBadRequestContainsAsync "The specified promotion set does not exist." stalePromotionResponse
        }
