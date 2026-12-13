namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Reference
open Microsoft.AspNetCore.Http.Connections.Client
open Microsoft.AspNetCore.SignalR.Client
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks

/// Groups shared helpers for notification hub test helpers.
module private NotificationHubTestHelpers =

    /// Builds a deterministic connection for integration setup fixture for the server integration notification Hub assertions.
    let createConnection includeAuthentication =
        let builder = HubConnectionBuilder()

        builder
            .WithUrl(
                $"{graceServerBaseAddress}/notifications",
                fun (options: HttpConnectionOptions) -> if includeAuthentication then options.Headers.Add("x-grace-user-id", testUserId)
            )
            .AddJsonProtocol(fun options -> options.PayloadSerializerOptions <- Constants.JsonSerializerOptions)
            .WithAutomaticReconnect()
            .Build()

    /// Creates an authenticated HTTP caller with optional Watch-origin delivery metadata.
    let createSaveClient (watchProcessId: Guid option) =
        let client = new HttpClient(BaseAddress = Uri graceServerBaseAddress)
        client.DefaultRequestHeaders.Add("x-grace-user-id", testUserId)

        watchProcessId
        |> Option.iter (fun processId -> client.DefaultRequestHeaders.Add(Constants.WatchProcessIdHeaderKey, processId.ToString("N")))

        client

    /// Posts one same-root Save through the authenticated production route and returns after the durable command succeeds.
    let saveReferenceAsync (client: HttpClient) repositoryId (branch: Grace.Types.Branch.BranchDto) referenceId message =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- string branch.BranchId
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- string branch.BasedOn.Sha256Hash
            parameters.Blake3Hash <- string branch.BasedOn.Blake3Hash
            parameters.Message <- message
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = client.PostAsync("/branch/save", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.IsSuccessStatusCode, Is.True, body)
        }

    /// Defines start agent session behavior for the surrounding tests used by the server integration notification Hub scenario.
    let startAgentSessionAsync repositoryId agentId workItemId operationId =
        task {
            let parameters = Parameters.Common.StartAgentSessionParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.AgentId <- agentId
            parameters.AgentDisplayName <- $"Agent {agentId}"
            parameters.WorkItemIdOrNumber <- workItemId
            parameters.PromotionSetId <- $"{Guid.NewGuid()}"
            parameters.Source <- "signalr-server-test"
            parameters.OperationId <- operationId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/agent/session/start", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            response.EnsureSuccessStatusCode() |> ignore
            return deserialize<GraceReturnValue<AgentSessionOperationResult>> body
        }

    /// Tries to resolve stop agent session without failing the caller.
    let tryStopAgentSessionAsync repositoryId agentId sessionId workItemId =
        task {
            if not <| String.IsNullOrWhiteSpace sessionId then
                try
                    let parameters = Parameters.Common.StopAgentSessionParameters()
                    parameters.OwnerId <- ownerId
                    parameters.OrganizationId <- organizationId
                    parameters.RepositoryId <- repositoryId
                    parameters.AgentId <- agentId
                    parameters.SessionId <- sessionId
                    parameters.WorkItemIdOrNumber <- workItemId
                    parameters.StopReason <- "signalr test cleanup"
                    parameters.OperationId <- $"cleanup-stop-{Guid.NewGuid():N}"
                    parameters.CorrelationId <- generateCorrelationId ()

                    let! response = Client.PostAsync("/agent/session/stop", createJsonContent parameters)

                    if not response.IsSuccessStatusCode then
                        let! body = response.Content.ReadAsStringAsync()
                        TestContext.Error.WriteLine($"SignalR session cleanup failed: {response.StatusCode}; {body}")
                with
                | ex -> TestContext.Error.WriteLine($"SignalR session cleanup threw: {ex}")
        }

    let waitForAutomationEventAsync
        (connection: HubConnection)
        (unexpectedConnection: HubConnection)
        (repositoryId: string)
        (unexpectedRepositoryId: string)
        (agentId: string)
        (expectedEventType: AutomationEventType)
        (operationId: string)
        (triggerAsync: unit -> Task)
        =
        task {
            use cts = new CancellationTokenSource(TimeSpan.FromSeconds(30.0))

            let completion = TaskCompletionSource<AutomationEventEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously)
            let unexpectedCompletion = TaskCompletionSource<AutomationEventEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously)

            /// Defines matches expected event behavior for the surrounding tests used by the server integration notification Hub scenario.
            let matchesExpectedEvent (envelope: AutomationEventEnvelope) =
                envelope.ActorId.Equals(agentId, StringComparison.OrdinalIgnoreCase)
                && envelope.EventType = expectedEventType
                && envelope.DataJson.Contains(operationId, StringComparison.OrdinalIgnoreCase)

            use subscription =
                connection.On<AutomationEventEnvelope>(
                    "NotifyAutomationEvent",
                    Action<AutomationEventEnvelope> (fun envelope ->
                        if envelope.RepositoryId = Guid.Parse(repositoryId)
                           && matchesExpectedEvent envelope then
                            completion.TrySetResult(envelope) |> ignore)
                )

            use unexpectedSubscription =
                unexpectedConnection.On<AutomationEventEnvelope>(
                    "NotifyAutomationEvent",
                    Action<AutomationEventEnvelope> (fun envelope ->
                        if matchesExpectedEvent envelope then
                            unexpectedCompletion.TrySetResult(envelope)
                            |> ignore)
                )

            use _registration =
                cts.Token.Register (fun () ->
                    completion.TrySetException(TimeoutException($"Timed out waiting for {expectedEventType} SignalR automation event."))
                    |> ignore)

            do! connection.InvokeAsync("RegisterRepository", Guid.Parse(repositoryId), cts.Token)
            do! unexpectedConnection.InvokeAsync("RegisterRepository", Guid.Parse(unexpectedRepositoryId), cts.Token)
            do! triggerAsync ()

            let! firstObserved = Task.WhenAny(completion.Task, unexpectedCompletion.Task)

            if obj.ReferenceEquals(firstObserved, unexpectedCompletion.Task) then
                let! unexpectedEnvelope = unexpectedCompletion.Task

                Assert.Fail(
                    $"SignalR connection registered to repository {unexpectedRepositoryId} received event {unexpectedEnvelope.EventType} for repository {unexpectedEnvelope.RepositoryId}."
                )

            let! envelope = completion.Task
            let! negativeObservation = Task.WhenAny(unexpectedCompletion.Task, Task.Delay(TimeSpan.FromSeconds(1.0), cts.Token))

            if obj.ReferenceEquals(negativeObservation, unexpectedCompletion.Task) then
                let! unexpectedEnvelope = unexpectedCompletion.Task

                Assert.Fail(
                    $"SignalR connection registered to repository {unexpectedRepositoryId} received event {unexpectedEnvelope.EventType} for repository {unexpectedEnvelope.RepositoryId}."
                )

            return envelope
        }

/// Covers notification hub scenarios.
[<NonParallelizable>]
type NotificationHubTests() =

    /// Verifies Watch-originated Save delivery excludes only its exact source while preserving peers, branch isolation, and reconnect fallback.
    [<Test>]
    member _.WatchSaveExcludesExactSourceAndReconnectFallsBackToOrdinaryGroupDelivery() =
        task {
            let repositoryId = repositoryIds[0]
            let! defaultBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repositoryId defaultBranch $"signalr-source-{Guid.NewGuid():N}"
            let! otherBranch = BranchServerTestHelpers.createBranchAsync repositoryId defaultBranch $"signalr-isolation-{Guid.NewGuid():N}"
            let sourceProcessId = Guid.NewGuid()
            let peerProcessId = Guid.NewGuid()
            let otherProcessId = Guid.NewGuid()
            let targetReferenceId = Guid.NewGuid()
            let fallbackReferenceId = Guid.NewGuid()
            let otherBranchReferenceId = Guid.NewGuid()
            let sourceCounts = ConcurrentDictionary<Guid, int>()
            let peerCounts = ConcurrentDictionary<Guid, int>()
            let otherCounts = ConcurrentDictionary<Guid, int>()
            let sourceFallback = TaskCompletionSource<CurrentBranchReferenceNotification>(TaskCreationOptions.RunContinuationsAsynchronously)
            let peerTarget = TaskCompletionSource<CurrentBranchReferenceNotification>(TaskCreationOptions.RunContinuationsAsynchronously)
            let peerFallback = TaskCompletionSource<CurrentBranchReferenceNotification>(TaskCreationOptions.RunContinuationsAsynchronously)
            let otherBranchMarker = TaskCompletionSource<CurrentBranchReferenceNotification>(TaskCreationOptions.RunContinuationsAsynchronously)

            /// Records one connection's exact Reference deliveries and completes only the expected deterministic markers.
            let observe
                (counts: ConcurrentDictionary<Guid, int>)
                (target: TaskCompletionSource<CurrentBranchReferenceNotification> option)
                (fallback: TaskCompletionSource<CurrentBranchReferenceNotification> option)
                (otherMarker: TaskCompletionSource<CurrentBranchReferenceNotification> option)
                (payload: CurrentBranchReferenceNotification)
                =
                counts.AddOrUpdate(payload.ReferenceId, 1, (fun _ count -> count + 1))
                |> ignore

                if payload.ReferenceId = targetReferenceId then
                    target
                    |> Option.iter (fun completion -> completion.TrySetResult(payload) |> ignore)
                elif payload.ReferenceId = fallbackReferenceId then
                    fallback
                    |> Option.iter (fun completion -> completion.TrySetResult(payload) |> ignore)
                elif payload.ReferenceId = otherBranchReferenceId then
                    otherMarker
                    |> Option.iter (fun completion -> completion.TrySetResult(payload) |> ignore)

            use sourceConnection = NotificationHubTestHelpers.createConnection true
            use peerConnection = NotificationHubTestHelpers.createConnection true
            use otherConnection = NotificationHubTestHelpers.createConnection true

            use sourceSubscription =
                sourceConnection.On<CurrentBranchReferenceNotification>(
                    "NotifyCurrentBranchReference",
                    Action<CurrentBranchReferenceNotification>(observe sourceCounts None (Some sourceFallback) None)
                )

            use peerSubscription =
                peerConnection.On<CurrentBranchReferenceNotification>(
                    "NotifyCurrentBranchReference",
                    Action<CurrentBranchReferenceNotification>(observe peerCounts (Some peerTarget) (Some peerFallback) None)
                )

            use otherSubscription =
                otherConnection.On<CurrentBranchReferenceNotification>(
                    "NotifyCurrentBranchReference",
                    Action<CurrentBranchReferenceNotification>(observe otherCounts None None (Some otherBranchMarker))
                )

            do! sourceConnection.StartAsync()
            do! peerConnection.StartAsync()
            do! otherConnection.StartAsync()

            use cts = new CancellationTokenSource(TimeSpan.FromSeconds(45.0))
            let repositoryGuid = Guid.Parse repositoryId

            do! sourceConnection.InvokeAsync("RegisterCurrentBranchSource", repositoryGuid, branch.BranchId, sourceProcessId.ToString("N"), cts.Token)

            do! peerConnection.InvokeAsync("RegisterCurrentBranchSource", repositoryGuid, branch.BranchId, peerProcessId.ToString("N"), cts.Token)

            do! otherConnection.InvokeAsync("RegisterCurrentBranchSource", repositoryGuid, otherBranch.BranchId, otherProcessId.ToString("N"), cts.Token)

            use sourceClient = NotificationHubTestHelpers.createSaveClient (Some sourceProcessId)
            do! NotificationHubTestHelpers.saveReferenceAsync sourceClient repositoryId branch targetReferenceId "hosted source exclusion proof"

            let! _ = peerTarget.Task.WaitAsync(cts.Token)

            // These completed hub invocations are per-connection ordering barriers for the preceding server fan-out.
            do! sourceConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, branch.BranchId, cts.Token)

            do! peerConnection.InvokeAsync("RegisterCurrentBranchSource", repositoryGuid, branch.BranchId, peerProcessId.ToString("N"), cts.Token)

            do! otherConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, otherBranch.BranchId, cts.Token)

            Assert.That(sourceCounts.GetValueOrDefault(targetReferenceId), Is.Zero, "the exact source connection must not receive its own Save")
            Assert.That(peerCounts.GetValueOrDefault(targetReferenceId), Is.EqualTo(1), "a distinct same-branch Watch process must receive the Save once")
            Assert.That(otherCounts.GetValueOrDefault(targetReferenceId), Is.Zero, "another branch must not receive the Save")

            do! sourceConnection.StopAsync(cts.Token)
            do! sourceConnection.StartAsync(cts.Token)
            do! sourceConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, branch.BranchId, cts.Token)

            use ordinaryClient = NotificationHubTestHelpers.createSaveClient None
            do! NotificationHubTestHelpers.saveReferenceAsync ordinaryClient repositoryId branch fallbackReferenceId "hosted reconnect fallback proof"
            let! _ = sourceFallback.Task.WaitAsync(cts.Token)
            let! _ = peerFallback.Task.WaitAsync(cts.Token)

            do! NotificationHubTestHelpers.saveReferenceAsync ordinaryClient repositoryId otherBranch otherBranchReferenceId "hosted branch isolation marker"

            let! _ = otherBranchMarker.Task.WaitAsync(cts.Token)

            // Confirm each non-target connection has processed all frames queued before the branch-isolation marker.
            do! sourceConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, branch.BranchId, cts.Token)
            do! peerConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, branch.BranchId, cts.Token)
            do! otherConnection.InvokeAsync("RegisterCurrentBranch", repositoryGuid, otherBranch.BranchId, cts.Token)

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(sourceCounts.GetValueOrDefault(fallbackReferenceId), Is.EqualTo(1))
                    Assert.That(peerCounts.GetValueOrDefault(fallbackReferenceId), Is.EqualTo(1))
                    Assert.That(otherCounts.GetValueOrDefault(fallbackReferenceId), Is.Zero)
                    Assert.That(sourceCounts.GetValueOrDefault(otherBranchReferenceId), Is.Zero)
                    Assert.That(peerCounts.GetValueOrDefault(otherBranchReferenceId), Is.Zero)
                    Assert.That(otherCounts.GetValueOrDefault(otherBranchReferenceId), Is.EqualTo(1)))
            )
        }

    /// Verifies the authenticated client receives repository automation event scenario.
    [<Test>]
    member _.AuthenticatedClientReceivesRepositoryAutomationEvent() =
        task {
            let repositoryId = repositoryIds[0]
            let unexpectedRepositoryId = repositoryIds[1]
            let agentId = $"signalr-agent-{Guid.NewGuid():N}"
            let workItemId = "262"
            let operationId = $"signalr-start-{Guid.NewGuid():N}"
            let mutable sessionId = String.Empty

            use connection = NotificationHubTestHelpers.createConnection true
            use unexpectedConnection = NotificationHubTestHelpers.createConnection true
            do! connection.StartAsync()
            do! unexpectedConnection.StartAsync()

            try
                let! envelope =
                    NotificationHubTestHelpers.waitForAutomationEventAsync
                        connection
                        unexpectedConnection
                        repositoryId
                        unexpectedRepositoryId
                        agentId
                        AutomationEventType.AgentWorkStarted
                        operationId
                        (fun () ->
                            task {
                                let! result = NotificationHubTestHelpers.startAgentSessionAsync repositoryId agentId workItemId operationId
                                sessionId <- result.ReturnValue.Session.SessionId

                                Assert.That(result.ReturnValue.Session.SessionId, Is.EqualTo(operationId))
                            }
                            :> Task)

                Assert.That(envelope.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                Assert.That(envelope.ActorId, Is.EqualTo(agentId))
                Assert.That(envelope.EventType, Is.EqualTo(AutomationEventType.AgentWorkStarted))
                Assert.That(envelope.CorrelationId, Is.Not.Empty)
                Assert.That(envelope.DataJson, Does.Contain(operationId))
            with
            | ex ->
                do! NotificationHubTestHelpers.tryStopAgentSessionAsync repositoryId agentId sessionId workItemId
                return raise ex

            do! NotificationHubTestHelpers.tryStopAgentSessionAsync repositoryId agentId sessionId workItemId
        }

    /// Verifies the unauthenticated client cannot connect to notifications hub scenario.
    [<Test>]
    member _.UnauthenticatedClientCannotConnectToNotificationsHub() =
        task {
            use connection = NotificationHubTestHelpers.createConnection false

            try
                do! connection.StartAsync()
                Assert.Fail("Unauthenticated SignalR connection unexpectedly succeeded.")
            with
            | :? HttpRequestException as ex -> Assert.That(ex.Message, Does.Contain("401").Or.Contain("Unauthorized"))
            | :? InvalidOperationException as ex -> Assert.That(ex.Message, Does.Contain("401").Or.Contain("Unauthorized"))
        }

/// Groups the admin setup and Watch wiring of the hosted Watch walkthrough.
module private WatchWalkthroughHelpers =

    /// Keep the same file open across apply. A rotated log must not supply an unrelated byte range.
    let private openApplyLogAsync () =
        task {
            try
                let! path = AspireTestHost.tryGetGraceServerLogPathAsync HostState.Value

                match path with
                | Some path ->
                    let stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete, 1)

                    try
                        stream.Seek(0L, SeekOrigin.End) |> ignore
                        return stream
                    with
                    | _ ->
                        stream.Dispose()
                        return null
                | None -> return null
            with
            | _ -> return null
        }

    /// Read one boundary byte and at most 64 KiB of complete lines. Never infer uniqueness from a partial tail.
    let private readApplyLinesAsync (stream: FileStream) =
        task {
            let start = stream.Position
            let size = stream.Length - start

            if size < 0L then
                return Error "truncated"
            elif size = 0L then
                return Error "no-bytes"
            elif size > 65536L then
                return Error "oversized"
            else
                if start > 0L then stream.Position <- start - 1L

                if start > 0L && stream.ReadByte() <> 10 then
                    return Error "incomplete"
                else
                    let bytes = Array.zeroCreate<byte> (int size)
                    do! stream.ReadExactlyAsync(bytes.AsMemory())

                    if bytes[bytes.Length - 1] <> 10uy then
                        return Error "incomplete"
                    else
                        return
                            Text
                                .UTF8Encoding(false, true)
                                .GetString(bytes)
                                .Split('\n')
                            |> Ok
        }

    /// Only the exception immediately following a unique middleware error in this request's scope is relevant.
    let private applyFailureCategoryAsync (stream: FileStream) (traceId: Diagnostics.ActivityTraceId) =
        task {
            try
                let! evidence =
                    if isNull stream then
                        Task.FromResult(Error "log-unavailable")
                    else
                        readApplyLinesAsync stream

                match evidence with
                | Error reason -> return $"unknown reason={reason}"
                | Ok lines ->
                    let trace = $", TraceId:{traceId}, ParentId:"

                    let errors =
                        lines
                        |> Seq.pairwise
                        |> Seq.filter (fun (header, _) ->
                            header.Contains(" [Error] ValidateIdsMiddleware.Server: ")
                            && header.Contains("An unhandled exception occurred in the ValidateIdsMiddleware middleware. [Scope: SpanId:")
                            && header.Contains(trace))
                        |> Seq.truncate 2
                        |> Seq.toList

                    match errors with
                    | [ _, line ] when line.StartsWith("System.TimeoutException:", StringComparison.Ordinal) -> return "timeout"
                    | [ _, line ] when line.StartsWith("System.InvalidOperationException:", StringComparison.Ordinal) -> return "invalid-operation"
                    | [] -> return "unknown reason=no-match"
                    | [ _ ] -> return "unknown reason=unrecognized"
                    | _ -> return "unknown reason=ambiguous"
            with
            | _ ->
                // A missing or unreadable log must not replace the failed HTTP assertion.
                return "unknown reason=unreadable"
        }

    /// Give this apply its own trace even when the test runner has already started an activity.
    let postApplyAsync (parameters: 'T) =
        task {
            use! stream = openApplyLogAsync ()
            use activity = new Diagnostics.Activity("Watch promotion apply")

            activity
                .SetParentId(Diagnostics.ActivityTraceId.CreateRandom(), Diagnostics.ActivitySpanId.CreateRandom(), Diagnostics.ActivityTraceFlags.None)
                .Start()
            |> ignore

            let started = Diagnostics.Stopwatch.GetTimestamp()
            use! response = Client.PostAsync("/promotion-set/apply", createJsonContent parameters)

            if not response.IsSuccessStatusCode then
                let elapsed = Diagnostics.Stopwatch.GetElapsedTime(started)

                let! category = applyFailureCategoryAsync stream activity.TraceId
                // The route identifies the request. It cannot identify which downstream operation failed.
                Assert.Fail($"status={int response.StatusCode} request=promotion-set-apply category={category} elapsed_ms={int64 elapsed.TotalMilliseconds}")
        }

    /// Posts one request as the bootstrap admin and fails the test unless the server accepts it.
    let postAdminOkAsync (route: string) (parameters: 'T) =
        task {
            use! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.IsSuccessStatusCode, Is.True, $"{route}: {body}")
        }

    /// Grants `userId` the RepositoryReader role, which carries RepositoryRead, on one repository as the bootstrap admin.
    let grantRepositoryReaderAsync repositoryId userId =
        let parameters = Parameters.Access.GrantRoleParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.PrincipalType <- "User"
        parameters.PrincipalId <- userId
        parameters.ScopeKind <- "repo"
        parameters.RoleId <- "RepositoryReader"
        parameters.Source <- "test"
        parameters.CorrelationId <- generateCorrelationId ()
        postAdminOkAsync "/authorize/grant-role" parameters

    /// Mints a personal access token for `userId`, signed in as that user.
    let createPersonalAccessTokenForUserAsync (userId: string) =
        task {
            use client = new HttpClient(BaseAddress = Uri graceServerBaseAddress)
            client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"watch-walkthrough-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = client.PostAsync("/authenticate/token/create", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.IsSuccessStatusCode, Is.True, body)

            let returnValue = deserialize<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> body

            return returnValue.ReturnValue.Token
        }

    /// Scopes one PromotionSet request to the fixture's owner, organization, and `repositoryId`.
    let private scopedPromotionSet<'T when 'T :> Parameters.PromotionSet.PromotionSetParameters> (parameters: 'T) repositoryId promotionSetId : 'T =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.PromotionSetId <- promotionSetId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Applies one PromotionSet onto `targetBranch` as the bootstrap admin. Its single input carries the target's own base
    /// directory, so the apply writes a terminal Promotion on the target without changing its content.
    let applyPromotionSetAsync repositoryId (targetBranch: Grace.Types.Branch.BranchDto) (input: Grace.Types.PromotionSet.PromotionPointer) =
        task {
            let promotionSetId = $"{Guid.NewGuid()}"

            let create = scopedPromotionSet (Parameters.PromotionSet.CreatePromotionSetParameters()) repositoryId promotionSetId
            create.TargetBranchId <- $"{targetBranch.BranchId}"
            do! postAdminOkAsync "/promotion-set/create" create

            let update = scopedPromotionSet (Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters()) repositoryId promotionSetId
            update.PromotionPointers <- [ input ]
            do! postAdminOkAsync "/promotion-set/update-input-promotions" update

            do! postApplyAsync (scopedPromotionSet (Parameters.PromotionSet.ApplyPromotionSetParameters()) repositoryId promotionSetId)
            return promotionSetId
        }

    /// Waits at most `timeout` for one delivery, failing the test with `description` when the deadline passes first.
    let waitForDeliveryAsync (completion: Task<'T>) (timeout: TimeSpan) (description: string) =
        task {
            try
                return! completion.WaitAsync(timeout)
            with
            | :? TimeoutException ->
                Assert.Fail($"Timed out after {timeout.TotalSeconds:n0}s waiting for {description}.")
                return Unchecked.defaultof<'T>
        }

    /// Opens a hub connection the way Watch does: Server-Sent Events, Grace's JSON protocol, automatic reconnect, and the
    /// user's personal access token as the access token.
    let createWatchConnection (accessToken: string) =
        HubConnectionBuilder()
            .WithAutomaticReconnect()
            .WithUrl(
                $"{graceServerBaseAddress}/notifications",
                fun (options: HttpConnectionOptions) ->
                    options.Transports <- Microsoft.AspNetCore.Http.Connections.HttpTransportType.ServerSentEvents
                    options.AccessTokenProvider <- Func<Task<string>>(fun () -> Task.FromResult accessToken)
            )
            .AddJsonProtocol(fun options -> Grace.CLI.Command.Watch.configureGraceSignalRJsonProtocolForWatchTests options)
            .Build()

    /// Runs Watch's own branch registration, repository then current branch then parent branch, on `connection`.
    let registerWatchBranch (connection: HubConnection) (watchProcessId: Guid) (cancellationToken: CancellationToken) =
        Grace.CLI.Command.Watch.registerCurrentSignalRParentBranchOnConnectionForWatchTests
            (fun () -> connection.State)
            (fun () -> $"{connection.ConnectionId}")
            (fun parameters -> Grace.SDK.Branch.GetParentBranch(parameters))
            (fun repositoryId cancellationToken -> connection.InvokeAsync("RegisterRepository", repositoryId, cancellationToken))
            (fun repositoryId branchId cancellationToken ->
                connection.InvokeAsync("RegisterCurrentBranchSource", repositoryId, branchId, watchProcessId.ToString("N"), cancellationToken))
            (fun branchId parentBranchId cancellationToken -> connection.InvokeAsync("RegisterParentBranch", branchId, parentBranchId, cancellationToken))
            cancellationToken

    /// Asserts that Watch now trusts `parentBranchId` as the granted parent of `branchId` in a completed registration.
    let assertWatchTrustsParent (branchId: BranchId) (parentBranchId: BranchId) (step: string) =
        let registration = Grace.CLI.Command.Watch.signalRRegistrationForWatchTests ()

        Assert.Multiple(
            Action (fun () ->
                Assert.That(registration.RegistrationCompleted, Is.True, $"{step}: Watch registration did not complete")
                Assert.That(registration.BranchId, Is.EqualTo(branchId), $"{step}: Watch registered the wrong branch")
                Assert.That(registration.TrustedParentBranchId, Is.EqualTo(parentBranchId), $"{step}: Watch trusts the wrong parent"))
        )

/// Covers the hosted Watch walkthrough for a user who holds only RepositoryReader.
[<NonParallelizable>]
type WatchHostedWalkthroughTests() =

    /// Verifies that a RepositoryReader user's Watch registers, registers again after a reconnect and after a branch
    /// change, and then acts on a real parent Promotion that reaches it through Azure Service Bus.
    [<Test>]
    member _.RepositoryReaderWatchRegistersReconnectsChangesBranchAndReceivesParentPromotion() =
        task {
            let repositoryId = repositoryIds[0]
            let repositoryGuid = Guid.Parse repositoryId
            let readerUserId = $"{Guid.NewGuid()}"
            let watchProcessId = Guid.NewGuid()

            // A fresh parent branch, so no approval policy or required validation from another test applies to its apply.
            let! defaultBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parentBranch = BranchServerTestHelpers.createBranchAsync repositoryId defaultBranch $"watch-parent-{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parentBranch
            let! firstBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"watch-first-{Guid.NewGuid():N}"
            let! secondBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"watch-second-{Guid.NewGuid():N}"
            let! sourceBranch = BranchServerTestHelpers.createBranchAsync repositoryId parentBranch $"watch-source-{Guid.NewGuid():N}"

            do! WatchWalkthroughHelpers.grantRepositoryReaderAsync repositoryId readerUserId
            let! readerToken = WatchWalkthroughHelpers.createPersonalAccessTokenForUserAsync readerUserId

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        use cts = new CancellationTokenSource(TimeSpan.FromMinutes(3.0))

                        // Watch reads the repository and branch from the CLI configuration and calls Grace as the reader.
                        Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some readerToken })
                        let configuration = Grace.Shared.Client.Configuration.Current()
                        configuration.OwnerId <- Guid.Parse ownerId
                        configuration.OrganizationId <- Guid.Parse organizationId
                        configuration.RepositoryId <- repositoryGuid
                        configuration.BranchId <- firstBranch.BranchId
                        configuration.BranchName <- firstBranch.BranchName
                        Grace.CLI.Command.Watch.resetSignalRSubscriptionRefreshForWatchTests ()

                        let closed = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let reconnectMarkerReferenceId = Guid.NewGuid()
                        let reconnectMarker = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let parentPromotion = TaskCompletionSource<AutomationEventEnvelope * BranchId>(TaskCreationOptions.RunContinuationsAsynchronously)

                        use connection = WatchWalkthroughHelpers.createWatchConnection readerToken

                        try
                            // Watch ends the registration generation when its connection closes or starts reconnecting.
                            connection.add_Closed (fun _ ->
                                Grace.CLI.Command.Watch.invalidateSignalRRegistrationForConnectionLossForWatchTests ()
                                closed.TrySetResult() |> ignore
                                Task.CompletedTask)

                            connection.add_Reconnecting (fun _ ->
                                Grace.CLI.Command.Watch.invalidateSignalRRegistrationForConnectionLossForWatchTests ()
                                Task.CompletedTask)

                            // Watch's own automation-event handler decides whether a Promotion is a trusted parent's; its
                            // auto-rebase step here only records what reached it.
                            use _automation =
                                connection.On<AutomationEventEnvelope>(
                                    "NotifyAutomationEvent",
                                    fun envelope ->
                                        (Grace.CLI.Command.Watch.handleSignalRAutomationEventForWatchTests
                                            (fun () -> Task.FromResult GraceStatus.Default)
                                            (fun _ ->
                                                task {
                                                    parentPromotion.TrySetResult(
                                                        (envelope,
                                                         Grace
                                                             .Shared
                                                             .Client
                                                             .Configuration
                                                             .Current()
                                                             .BranchId)
                                                    )
                                                    |> ignore
                                                })
                                            envelope)
                                        :> Task
                                )

                            // Only the repository group receives NotifyRepository, so the marker proves the repository join.
                            use _repository =
                                connection.On<RepositoryId, ReferenceId>(
                                    "NotifyRepository",
                                    fun notifiedRepositoryId referenceId ->
                                        if notifiedRepositoryId = repositoryGuid
                                           && referenceId = reconnectMarkerReferenceId then
                                            reconnectMarker.TrySetResult(()) |> ignore

                                        Task.CompletedTask
                                )

                            // Start and register.
                            do! connection.StartAsync(cts.Token)

                            match! WatchWalkthroughHelpers.registerWatchBranch connection watchProcessId cts.Token with
                            | Ok (Grace.CLI.Command.Watch.Registered (_, Some registeredParent)) ->
                                Assert.That(registeredParent.BranchId, Is.EqualTo(parentBranch.BranchId))
                            | other -> Assert.Fail($"Watch did not register branch {firstBranch.BranchId} with its parent: {other}")

                            WatchWalkthroughHelpers.assertWatchTrustsParent firstBranch.BranchId parentBranch.BranchId "start"

                            // Reconnect: the old connection's groups are gone, so Watch registers again on the new one.
                            let firstConnectionId = connection.ConnectionId
                            do! connection.StopAsync(cts.Token)
                            do! closed.Task.WaitAsync(cts.Token)

                            Assert.That(
                                (Grace.CLI.Command.Watch.signalRRegistrationForWatchTests ())
                                    .RegistrationCompleted,
                                Is.False
                            )

                            do! connection.StartAsync(cts.Token)
                            let replacementConnectionId = connection.ConnectionId
                            Assert.That(replacementConnectionId, Is.Not.Null.And.Not.Empty)
                            Assert.That(replacementConnectionId, Is.Not.EqualTo(firstConnectionId), "the reconnect did not open a new hub connection")

                            Assert.That(
                                Grace.CLI.Command.Watch.refreshSignalRSubscriptionsForActiveConnectionForWatchTests (fun () ->
                                    WatchWalkthroughHelpers.registerWatchBranch connection watchProcessId cts.Token),
                                Is.True,
                                "Watch did not register again after the reconnect"
                            )

                            WatchWalkthroughHelpers.assertWatchTrustsParent firstBranch.BranchId parentBranch.BranchId "reconnect"

                            // Before the branch change registers again, one repository notification reaches the replacement.
                            do!
                                NotificationHubTestHelpers.saveReferenceAsync
                                    Client
                                    repositoryId
                                    sourceBranch
                                    reconnectMarkerReferenceId
                                    "hosted Watch walkthrough reconnect marker"

                            do!
                                WatchWalkthroughHelpers.waitForDeliveryAsync
                                    reconnectMarker.Task
                                    (TimeSpan.FromSeconds(60.0))
                                    $"NotifyRepository for Reference {reconnectMarkerReferenceId} on replacement connection {replacementConnectionId}"

                            // Branch change: the transition clears parent trust, and Watch registers the new branch.
                            configuration.BranchId <- secondBranch.BranchId
                            configuration.BranchName <- secondBranch.BranchName
                            Grace.CLI.Command.Watch.clearSignalRBranchSubscriptionForTransitionForWatchTests ()
                            let clearedRegistration = Grace.CLI.Command.Watch.signalRRegistrationForWatchTests ()

                            Assert.Multiple(
                                Action (fun () ->
                                    Assert.That(clearedRegistration.RegistrationCompleted, Is.False, "the branch change left the old registration complete")

                                    Assert.That(
                                        clearedRegistration.TrustedParentBranchId,
                                        Is.EqualTo(BranchId.Empty),
                                        "the branch change left parent trust in place"
                                    ))
                            )

                            Assert.That(
                                Grace.CLI.Command.Watch.refreshSignalRSubscriptionsForActiveConnectionForWatchTests (fun () ->
                                    WatchWalkthroughHelpers.registerWatchBranch connection watchProcessId cts.Token),
                                Is.True,
                                "Watch did not register the new branch after the branch change"
                            )

                            WatchWalkthroughHelpers.assertWatchTrustsParent secondBranch.BranchId parentBranch.BranchId "branch change"

                            // The admin promotes onto the parent; the terminal Promotion reaches Watch through Service Bus.
                            let sourceReferenceId = Guid.NewGuid()

                            do!
                                NotificationHubTestHelpers.saveReferenceAsync
                                    Client
                                    repositoryId
                                    sourceBranch
                                    sourceReferenceId
                                    "hosted Watch walkthrough promotion input"

                            let! promotionSetId =
                                WatchWalkthroughHelpers.applyPromotionSetAsync
                                    repositoryId
                                    parentBranch
                                    { BranchId = sourceBranch.BranchId; ReferenceId = sourceReferenceId; DirectoryVersionId = sourceBranch.BasedOn.DirectoryId }

                            let! envelope, watchedBranchId =
                                WatchWalkthroughHelpers.waitForDeliveryAsync
                                    parentPromotion.Task
                                    (TimeSpan.FromSeconds(90.0))
                                    $"parent Promotion of target branch {parentBranch.BranchId} from PromotionSet {promotionSetId}"

                            Assert.Multiple(
                                Action (fun () ->
                                    Assert.That(envelope.EventType, Is.EqualTo(AutomationEventType.PromotionSetApplied))
                                    Assert.That(envelope.RepositoryId, Is.EqualTo(repositoryGuid))
                                    Assert.That(envelope.DataJson, Does.Contain($"{parentBranch.BranchId}"))
                                    Assert.That(watchedBranchId, Is.EqualTo(secondBranch.BranchId)))
                            )
                        finally
                            Grace.CLI.Command.Watch.resetSignalRSubscriptionRefreshForWatchTests ()
                    })
        }
