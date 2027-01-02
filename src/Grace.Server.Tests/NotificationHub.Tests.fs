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
                fun (options: HttpConnectionOptions) ->
                    if includeAuthentication then
                        options.Headers.Add("x-grace-user-id", testUserId)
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
                with ex ->
                    TestContext.Error.WriteLine($"SignalR session cleanup threw: {ex}")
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
                    Action<AutomationEventEnvelope>(fun envelope ->
                        if
                            envelope.RepositoryId = Guid.Parse(repositoryId)
                            && matchesExpectedEvent envelope
                        then
                            completion.TrySetResult(envelope) |> ignore)
                )

            use unexpectedSubscription =
                unexpectedConnection.On<AutomationEventEnvelope>(
                    "NotifyAutomationEvent",
                    Action<AutomationEventEnvelope>(fun envelope ->
                        if matchesExpectedEvent envelope then
                            unexpectedCompletion.TrySetResult(envelope) |> ignore)
                )

            use _registration =
                cts.Token.Register(fun () ->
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
                counts.AddOrUpdate(payload.ReferenceId, 1, (fun _ count -> count + 1)) |> ignore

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
                Action(fun () ->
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

                                Assert.That(result.ReturnValue.OperationId, Is.EqualTo(operationId))
                                Assert.That(sessionId, Is.Not.Empty)
                            }
                            :> Task)

                Assert.That(envelope.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
                Assert.That(envelope.ActorId, Is.EqualTo(agentId))
                Assert.That(envelope.EventType, Is.EqualTo(AutomationEventType.AgentWorkStarted))
                Assert.That(envelope.CorrelationId, Is.Not.Empty)
                Assert.That(envelope.DataJson, Does.Contain(operationId))
            with ex ->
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
                    with _ ->
                        stream.Dispose()
                        return null
                | None -> return null
            with _ ->
                return null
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

                let! category = ApplyFailure.applyFailureCategoryAsync stream activity.TraceId
                // The category can name where Apply stopped. That locates the failure and does not establish its cause.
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

    /// Applies one PromotionSet with a single input Promotion onto `targetBranch` as the bootstrap admin, which writes a
    /// terminal Promotion on the target.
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
            with :? TimeoutException ->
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
            Action(fun () ->
                Assert.That(registration.RegistrationCompleted, Is.True, $"{step}: Watch registration did not complete")
                Assert.That(registration.BranchId, Is.EqualTo(branchId), $"{step}: Watch registered the wrong branch")
                Assert.That(registration.TrustedParentBranchId, Is.EqualTo(parentBranchId), $"{step}: Watch trusts the wrong parent"))
        )

/// Checks where the same Watch saves an edit made after switching between two disposable Branches.
[<NonParallelizable>]
type WatchBranchSwitchTests() =

    /// Read the new Save through a separate Connect so the edited working copy cannot satisfy the assertion.
    [<TestCase(true); TestCase(false)>]
    member _.WatchSavesOnlyOnTheSelectedBranch(holdStatus: bool) =
        task {
            if not (OperatingSystem.IsWindows()) then
                Assert.Ignore("This test requires Windows file sharing semantics.")

            let repositoryId = repositoryIds[0]
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = BranchServerTestHelpers.createBranchAsync repositoryId main $"Parent{Guid.NewGuid():N}"
            do! BranchServerTestHelpers.enablePromotionAsync repositoryId parent
            do! BranchServerTestHelpers.enableAssignAsync repositoryId parent
            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "switch.txt" $"before {Guid.NewGuid():N}"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ file ]
            let! _ = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" parent root
            let! promoted = BranchServerTestHelpers.getBranchAsync repositoryId (string parent.BranchId)

            /// Give both Branches identical contents before the switch records its own Saves.
            let seed name =
                task {
                    let! branch = BranchServerTestHelpers.createBranchAsync repositoryId promoted $"{name}{Guid.NewGuid():N}"
                    let id = Guid.NewGuid()
                    do! NotificationHubTestHelpers.saveReferenceAsync Client repositoryId branch id "Initial switch content"
                    return string branch.BranchId, id
                }

            let! oldId, oldSeed = seed "Old"
            let! newId, newSeed = seed "New"
            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()

            /// Use the hosted test's isolated CLI environment for every command.
            let run directory arguments =
                task {
                    let! result = LibrarySynchronizationWindowsServerTests.runGraceWithTokenAsync (Some token) directory graceServerBaseAddress arguments
                    Assert.That(result.ExitCode, Is.Zero, $"grace {Array.head arguments} failed.")
                }

            /// Connect to the exact server Reference under test.
            let connect directory branchId referenceId =
                run
                    directory
                    [|
                        "connect"
                        "--owner-id"
                        ownerId
                        "--organization-id"
                        organizationId
                        "--repository-id"
                        repositoryId
                        "--branch-id"
                        branchId
                        "--server-address"
                        graceServerBaseAddress
                        "--reference-id"
                        string referenceId
                    |]

            /// An unexpected Save remains visible even after Watch has moved to the other Branch.
            let checkOld (expected: Guid) =
                task {
                    let! branch = BranchServerTestHelpers.getBranchAsync repositoryId oldId
                    Assert.That(branch.LatestSave.ReferenceId, Is.EqualTo(expected))
                }

            let copy = Directory.CreateTempSubdirectory("grace-switch-")

            try
                do! connect copy.FullName oldId oldSeed
                let status = Grace.CLI.Services.IpcFileNameForRootDirectory copy.FullName
                let started, output = LibrarySynchronizationWindowsServerTests.startWatch copy.FullName token
                use watch = started

                /// Ignore wrapping and console styles when checking redirected output.
                let waitFor (message: string) =
                    task {
                        let elapsed = Diagnostics.Stopwatch.StartNew()

                        /// Match the message even when Spectre splits it across lines.
                        let observed () = Text.RegularExpressions.Regex.Replace(String.Concat(output.ToArray()), @"\x1B\[[0-9;]*m|\s+", "").Contains(message)

                        while not (observed ()) && elapsed.Elapsed < TimeSpan.FromSeconds 30. do
                            Assert.That(watch.HasExited, Is.False)
                            do! Task.Delay 100

                        Assert.That(observed (), Is.True, message)
                    }

                try
                    do! waitFor "Startingtimer."
                    let startup = Diagnostics.Stopwatch.StartNew()

                    while not (File.Exists(status)) && startup.Elapsed < TimeSpan.FromSeconds 30. do
                        Assert.That(watch.HasExited, Is.False)
                        do! Task.Delay 100

                    Assert.That(File.Exists(status), Is.True, "Watch did not publish its initial status.")
                    do! checkOld oldSeed
                    let content = $"after {Guid.NewGuid():N}"
                    let mutable switchedSave = newSeed
                    let mutable previousSave = oldSeed

                    do!
                        task {
                            use held =
                                if holdStatus then
                                    File.Open(status, FileMode.Open, FileAccess.Read, FileShare.Read)
                                else
                                    null

                            do! run copy.FullName [| "branch"; "switch"; "--to-branch-id"; newId |]
                            // The command saves both Branches. Neither Save can include the edit below.
                            let! previous = BranchServerTestHelpers.getBranchAsync repositoryId oldId
                            Assert.That(previous.LatestSave.Sha256Hash, Is.EqualTo(root.Sha256Hash))
                            previousSave <- previous.LatestSave.ReferenceId
                            let! selected = BranchServerTestHelpers.getBranchAsync repositoryId newId
                            switchedSave <- selected.LatestSave.ReferenceId
                            File.WriteAllText(Path.Combine(copy.FullName, "switch.txt"), content)

                            if holdStatus then
                                do! waitFor "GraceWatchiswaitingtoupdatethestatusfile"
                                do! Task.Delay 1500
                                do! checkOld previousSave
                        }

                    /// Wait for a distinct Save and verify its contents independently of the watched copy.
                    let verifySave previous (expected: string) =
                        task {
                            let elapsed = Diagnostics.Stopwatch.StartNew()
                            let mutable saved = previous

                            while saved = previous && elapsed.Elapsed < TimeSpan.FromSeconds 90. do
                                Assert.That(watch.HasExited, Is.False)
                                do! Task.Delay 500
                                let! branch = BranchServerTestHelpers.getBranchAsync repositoryId newId
                                saved <- branch.LatestSave.ReferenceId

                            Assert.That(saved, Is.Not.EqualTo(previous))
                            Assert.That(saved, Is.Not.EqualTo(Guid.Empty))
                            let readback = Directory.CreateTempSubdirectory("grace-switch-readback-")

                            try
                                do! connect readback.FullName newId saved
                                Assert.That(File.ReadAllText(Path.Combine(readback.FullName, "switch.txt")), Is.EqualTo(expected))
                                do! checkOld previousSave
                                Assert.That(watch.HasExited, Is.False)

                                TestContext.Progress.WriteLine(
                                    $"Watch {watch.Id}, held {holdStatus}, old {oldId} unchanged at {previousSave}, new {newId} Save {saved}."
                                )

                                return saved
                            finally
                                readback.Delete(true)
                        }

                    let! first = verifySave switchedSave content

                    if holdStatus then
                        let next = $"unlocked {Guid.NewGuid():N}"
                        File.WriteAllText(Path.Combine(copy.FullName, "switch.txt"), next)
                        let! _ = verifySave first next
                        ()
                finally
                    if not watch.HasExited then
                        watch.Kill(true)

                    watch.WaitForExit()
                    File.Delete(status)
                    File.Delete(Path.Combine(Path.GetDirectoryName(status), Constants.WatchLockFileName))
            finally
                copy.Delete(true)
        }

/// Exercises the public CLI and a single Watch child under the hosted test's disposable profile.
[<NonParallelizable>]
type WatchParentChangeTests() =

    /// Move C from A to B while Watch runs. Only B's terminal Promotion should start an automatic Rebase.
    [<Test>]
    member _.RunningWatchRebasesOnNewParentBAndIgnoresOldParentA() =
        task {
            let repositoryId = repositoryIds[0]
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! baseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "common.txt" $"base {Guid.NewGuid():N}"
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile ]

            /// Both parents begin with the same content and distinct Promotion identities.
            let createParent name =
                task {
                    let! branch = BranchServerTestHelpers.createBranchAsync repositoryId main $"{name}{Guid.NewGuid():N}"
                    do! BranchServerTestHelpers.enablePromotionAsync repositoryId branch
                    do! BranchServerTestHelpers.enableAssignAsync repositoryId branch
                    let! initial = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/assign" branch root
                    let! parent = BranchServerTestHelpers.getBranchAsync repositoryId (string branch.BranchId)
                    Assert.That(parent.LatestPromotion.ReferenceId, Is.EqualTo(initial))
                    return parent
                }

            let! parentA = createParent "Old"
            let! parentB = createParent "New"
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId parentA $"Child{Guid.NewGuid():N}"
            let seed = Guid.NewGuid()
            do! NotificationHubTestHelpers.saveReferenceAsync Client repositoryId child seed "Connect Watch on C"
            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
            let copy = Directory.CreateTempSubdirectory("grace-watch-parent-")

            /// Run the same Release CLI as Watch, in its own working copy. Never print the token or child environment.
            let run arguments =
                task {
                    let! result = LibrarySynchronizationWindowsServerTests.runGraceWithTokenAsync (Some token) copy.FullName graceServerBaseAddress arguments
                    Assert.That(result.ExitCode, Is.Zero, $"grace {Array.head arguments} failed in the Watch working copy.")
                }

            try
                do!
                    run
                        [|
                            "connect"
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                            "--repository-id"
                            repositoryId
                            "--branch-id"
                            string child.BranchId
                            "--server-address"
                            graceServerBaseAddress
                            "--reference-id"
                            string seed
                        |]

                // Observe actual Repository broadcasts separately. An accepted Apply alone says nothing about delivery.
                use observer = NotificationHubTestHelpers.createConnection true
                let events = ConcurrentQueue<AutomationEventEnvelope>()

                use subscription =
                    observer.On<AutomationEventEnvelope>(
                        "NotifyAutomationEvent",
                        Action<AutomationEventEnvelope>(fun e ->
                            if
                                e.RepositoryId = Guid.Parse repositoryId
                                && e.EventType = AutomationEventType.PromotionSetApplied
                            then
                                events.Enqueue e)
                    )

                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 2.)
                do! observer.StartAsync(timeout.Token)
                do! observer.InvokeAsync("RegisterRepository", Guid.Parse repositoryId, timeout.Token)
                let started, output = LibrarySynchronizationWindowsServerTests.startWatch copy.FullName token
                use watch = started

                /// Spectre resets and reapplies ANSI styles at line wraps, even between a Branch name and its ID.
                let transcript () = Text.RegularExpressions.Regex.Replace(String.Concat(output.ToArray()), @"\x1B\[[0-9;]*m|\s+", "")

                /// A reconnect could hide a missing parent-change notification by registering from scratch.
                let checkSession () =
                    Assert.That(watch.HasExited, Is.False, "Watch exited during the parent change.")
                    let text = transcript ()
                    Assert.That(text, Does.Not.Contain("SignalRconnectionreconnect"))
                    Assert.That(text, Does.Not.Contain("SignalRconnectionclosed"))
                    Assert.That(text, Does.Not.Contain("Automaticrebasefailed"))
                    Assert.That(text, Does.Not.Contain("Failedtoprocessautomationevent"))
                    Assert.That(text, Does.Not.Contain("FailedtorefreshSignalRparent"))
                    text

                /// Wait for positive evidence from the command or the hosted Repository, with a new deadline per step.
                let awaitEvidence description observed =
                    task {
                        let elapsed = Diagnostics.Stopwatch.StartNew()

                        while not (observed (checkSession ())) && elapsed.Elapsed < TimeSpan.FromSeconds 90. do
                            do! Task.Delay 200

                        Assert.That(observed (checkSession ()), Is.True, $"Watch PID {watch.Id} timed out waiting for {description}.")
                    }

                /// A Commit sent before Watch joins B can be missed. Accept any of up to three distinct Commit IDs.
                let confirmBGroup () =
                    task {
                        let! sibling = BranchServerTestHelpers.createBranchAsync repositoryId parentB $"Sibling{Guid.NewGuid():N}"
                        let markers = ResizeArray<Guid>()
                        let elapsed = Diagnostics.Stopwatch.StartNew()

                        /// Match only a Commit sent by this run to B's parent group.
                        let received (text: string) =
                            markers
                            |> Seq.tryFind (fun id -> text.Contains($"hasanewcommit;referenceId:{id}"))

                        while received (checkSession ()) |> Option.isNone
                              && elapsed.Elapsed < TimeSpan.FromSeconds 90. do
                            if markers.Count < 3 && elapsed.Elapsed.TotalSeconds >= 20. * float markers.Count then
                                let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "marker.txt" $"{Guid.NewGuid():N}"
                                let! markerRoot = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ baseFile; file ]
                                let! marker = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" sibling markerRoot
                                markers.Add marker

                            do! Task.Delay 200

                        return
                            received (checkSession ())
                            |> Option.defaultWith (fun () -> failwith $"Watch PID {watch.Id} received no Commit from B's group.")
                    }

                /// Apply distinct changes and match the broadcast to this exact PromotionSet, Branch and terminal Reference.
                let promote (parent: Grace.Types.Branch.BranchDto) name =
                    task {
                        let content = $"promotion {Guid.NewGuid():N}"
                        let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId name content
                        let! input = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "ParentMove" [ baseFile ] [ file ]

                        let! setId =
                            WatchWalkthroughHelpers.applyPromotionSetAsync
                                repositoryId
                                parent
                                {
                                    BranchId = input.Receiving.BranchId
                                    ReferenceId = input.PromotionReferenceId
                                    DirectoryVersionId = input.PromotedRoot.DirectoryVersionId
                                }

                        let! updated = BranchServerTestHelpers.getBranchAsync repositoryId (string parent.BranchId)
                        let terminal = updated.LatestPromotion.ReferenceId
                        Assert.That(terminal, Is.Not.EqualTo(parent.LatestPromotion.ReferenceId))

                        do!
                            awaitEvidence $"PromotionSet {setId} on {parent.BranchId}" (fun _ ->
                                events
                                |> Seq.exists (fun e ->
                                    use data = Text.Json.JsonDocument.Parse(e.DataJson)
                                    let payload = data.RootElement

                                    payload.GetProperty("promotionSetId").GetGuid() = Guid.Parse setId
                                    && payload.GetProperty("targetBranchId").GetGuid() = parent.BranchId
                                    && payload.GetProperty("terminalPromotionReferenceId").GetGuid() = terminal))

                        return terminal, content
                    }

                /// Require both the start of this exact Rebase and the resulting file and server-side BasedOn.
                let awaitRebase terminal name (content: string) count =
                    task {
                        let path = Path.Combine(copy.FullName, name)
                        let start = $"Parentbranch{parentB.BranchId}stillmatchesbranch{child.BranchId};startingauto-rebase"

                        do!
                            awaitEvidence $"Rebase on B {terminal}" (fun text ->
                                text.Contains($"Parentbranch{parentB.BranchId}receivedterminalpromotion{terminal}")
                                && Text.RegularExpressions.Regex.Matches(text, start).Count = count
                                && File.Exists(path))

                        let elapsed = Diagnostics.Stopwatch.StartNew()
                        let mutable basedOn = Guid.Empty

                        while basedOn <> terminal && elapsed.Elapsed < TimeSpan.FromSeconds 90. do
                            do! Task.Delay 500
                            let! current = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                            basedOn <- current.BasedOn.ReferenceId

                        Assert.That(basedOn, Is.EqualTo(terminal), "C did not finish rebasing on B.")
                        Assert.That(File.ReadAllText(path), Is.EqualTo(content))
                    }

                try
                    do!
                        awaitEvidence "initial registration on A" (fun text ->
                            text.Contains($"Listeningforchangesinparentbranch{parentA.BranchName}({parentA.BranchId})")
                            && text.Contains("Startingtimer."))

                    do!
                        run
                            [|
                                "branch"
                                "update-parent-branch"
                                "--new-parent-branch-id"
                                string parentB.BranchId
                            |]

                    let! moved = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                    Assert.That(moved.ParentBranchId, Is.EqualTo(parentB.BranchId))
                    let! marker = confirmBGroup ()
                    let! newPromotion, firstContent = promote parentB "from-b.txt"
                    do! awaitRebase newPromotion "from-b.txt" firstContent 1
                    let! oldPromotion, _ = promote parentA "from-a.txt"
                    let! afterA = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                    Assert.That(afterA.BasedOn.ReferenceId, Is.EqualTo(newPromotion))
                    Assert.That(Text.RegularExpressions.Regex.Matches(checkSession (), "startingauto-rebase").Count, Is.EqualTo(1))

                    // Only after the Repository observer receives A, send another real PromotionSetApplied on
                    // the same Repository stream. Require the same Watch to finish handling that later B event.
                    let! secondPromotion, secondContent = promote parentB "later-b.txt"
                    Assert.That(secondPromotion, Is.Not.EqualTo(newPromotion))
                    do! awaitRebase secondPromotion "later-b.txt" secondContent 2
                    let! finalChild = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                    let text = checkSession ()
                    Assert.That(text, Does.Not.Contain($"Parentbranch{parentA.BranchId}receivedterminalpromotion{oldPromotion}"))
                    Assert.That(Text.RegularExpressions.Regex.Matches(text, "startingauto-rebase").Count, Is.EqualTo(2))
                    Assert.That(finalChild.ParentBranchId, Is.EqualTo(parentB.BranchId))
                    Assert.That(finalChild.BasedOn.ReferenceId, Is.EqualTo(secondPromotion))
                    Assert.That(File.ReadAllText(Path.Combine(copy.FullName, "from-b.txt")), Is.EqualTo(firstContent))
                    Assert.That(File.Exists(Path.Combine(copy.FullName, "from-a.txt")), Is.False)

                    TestContext.Progress.WriteLine(
                        $"Watch PID {watch.Id}, C {child.BranchId}, B {parentB.BranchId} group Commit {marker}, B Rebases {newPromotion} and {secondPromotion}, intervening A {parentA.BranchId} broadcast {oldPromotion}, two starts."
                    )
                finally
                    if not watch.HasExited then
                        watch.Kill(true)

                    watch.WaitForExit()
            finally
                copy.Delete(true)
        }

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
            // The PromotionSet input is a Promotion made the supported way, on a run-owned Branch outside the watched
            // tree, so it records the base its work started from.
            let! inputBaseFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "watch-base.txt" $"watch base {Guid.NewGuid():N}\n"
            let! inputFile = BranchServerTestHelpers.uploadTextFileAsync repositoryId "watch-input.txt" $"watch input {Guid.NewGuid():N}\n"
            let! input = BranchServerTestHelpers.createBasedPromotionAsync repositoryId "WatchInput" [ inputBaseFile ] [ inputFile ]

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
                                                    parentPromotion.TrySetResult((envelope, Grace.Shared.Client.Configuration.Current().BranchId))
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
                                        if
                                            notifiedRepositoryId = repositoryGuid
                                            && referenceId = reconnectMarkerReferenceId
                                        then
                                            reconnectMarker.TrySetResult(()) |> ignore

                                        Task.CompletedTask
                                )

                            // Start and register.
                            do! connection.StartAsync(cts.Token)

                            match! WatchWalkthroughHelpers.registerWatchBranch connection watchProcessId cts.Token with
                            | Ok(Grace.CLI.Command.Watch.Registered(_, Some registeredParent)) ->
                                Assert.That(registeredParent.BranchId, Is.EqualTo(parentBranch.BranchId))
                            | other -> Assert.Fail($"Watch did not register branch {firstBranch.BranchId} with its parent: {other}")

                            WatchWalkthroughHelpers.assertWatchTrustsParent firstBranch.BranchId parentBranch.BranchId "start"

                            // Reconnect: the old connection's groups are gone, so Watch registers again on the new one.
                            let firstConnectionId = connection.ConnectionId
                            do! connection.StopAsync(cts.Token)
                            do! closed.Task.WaitAsync(cts.Token)

                            Assert.That((Grace.CLI.Command.Watch.signalRRegistrationForWatchTests ()).RegistrationCompleted, Is.False)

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
                                Action(fun () ->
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
                            let! promotionSetId =
                                WatchWalkthroughHelpers.applyPromotionSetAsync
                                    repositoryId
                                    parentBranch
                                    {
                                        BranchId = input.Receiving.BranchId
                                        ReferenceId = input.PromotionReferenceId
                                        DirectoryVersionId = input.PromotedRoot.DirectoryVersionId
                                    }

                            let! envelope, watchedBranchId =
                                WatchWalkthroughHelpers.waitForDeliveryAsync
                                    parentPromotion.Task
                                    (TimeSpan.FromSeconds(90.0))
                                    $"parent Promotion of target branch {parentBranch.BranchId} from PromotionSet {promotionSetId}"

                            Assert.Multiple(
                                Action(fun () ->
                                    Assert.That(envelope.EventType, Is.EqualTo(AutomationEventType.PromotionSetApplied))
                                    Assert.That(envelope.RepositoryId, Is.EqualTo(repositoryGuid))
                                    Assert.That(envelope.DataJson, Does.Contain($"{parentBranch.BranchId}"))
                                    Assert.That(watchedBranchId, Is.EqualTo(secondBranch.BranchId)))
                            )
                        finally
                            Grace.CLI.Command.Watch.resetSignalRSubscriptionRefreshForWatchTests ()
                    })
        }


/// Exercise rejection through the stock CLI with a fresh child Branch for every case.
module RebaseRefusal =
    open BranchServerTestHelpers
    open Grace.CLI.Tests
    open System.Diagnostics

    /// Capture working bytes and the persisted root independently of CLI output.
    let internal snapshot root =
        task {
            let db = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
            let! revision = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly db

            let! status =
                Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnly db (Guid.Parse ownerId) (Guid.Parse organizationId) (Guid.Parse repositoryIds[0])

            let saved = status |> Result.defaultWith failwith

            let files =
                Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                |> Array.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'), path)
                |> Array.filter (fun (name, _) -> not (name.StartsWith(Constants.GraceConfigDirectory + "/", StringComparison.OrdinalIgnoreCase)))
                |> Array.map (fun (name, path) -> name, Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes path)))
                |> Map.ofArray

            TestContext.Out.WriteLine(
                $"Revision {revision} root {saved.RootDirectoryId} SHA256 {saved.RootDirectorySha256Hash} BLAKE3 {saved.RootDirectoryBlake3Hash} files {files}"
            )

            return files, revision, saved.RootDirectoryId, saved.RootDirectorySha256Hash, saved.RootDirectoryBlake3Hash
        }

    /// No child is killed on timeout. Keep the disposable copy if it might still be in use.
    [<TestCase("both");
      TestCase("parent-delete");
      TestCase("child-delete");
      TestCase("both-add");
      TestCase("watch");
      NonParallelizable;
      Explicit("Disposable loopback Rebase acceptance only")>]
    let ConflictPreservesCopy (scenario: string) =
        task {
            TestUserDirectory.requireRedirect ()

            if
                HostState.IsNone
                || not (Uri(graceServerBaseAddress).IsLoopback)
                || Environment.GetEnvironmentVariable("GRACE_1675_REFUSAL") <> "1"
            then
                invalidOp "Expected an explicitly selected disposable hosted run."

            let repo = repositoryIds[0]
            let automatic = scenario = "watch"
            let added = automatic || scenario = "both-add"
            let suffix = Guid.NewGuid().ToString("N")
            let! main = getBranchAsync repo repositoryDefaultBranchIds[0]
            let! original = uploadTextFileAsync repo "a.txt" $"original {suffix}"
            let! common = uploadTextFileAsync repo "b.txt" $"common {suffix}"
            let! local = uploadTextFileAsync repo "b.txt" $"local {suffix}"
            let! incoming = uploadTextFileAsync repo "b.txt" $"incoming {suffix}"
            let! changed = uploadTextFileAsync repo "a.txt" $"changed {suffix}"
            let basis = if added then [ original ] else [ original; common ]
            let! initial = saveRootWithFilesAsync repo basis
            let! parent = createBranchAsync repo main $"Parent{suffix}"
            do! enablePromotionAsync repo parent
            do! enableAssignAsync repo parent
            let! prior = createRootReferenceAsync repo "/branch/assign" parent initial
            let! parent = getBranchAsync repo (string parent.BranchId)
            let! child = createBranchAsync repo parent $"Child{suffix}"
            Assert.That(child.BasedOn.ReferenceId, Is.EqualTo prior)
            let childFiles = if scenario = "child-delete" then [ original ] else [ original; local ]
            let! childRoot = saveRootWithFilesAsync repo childFiles
            let! seed = createRootReferenceAsync repo "/branch/commit" child childRoot

            let! input =
                if automatic then
                    task { let! source = createBasedPromotionAsync repo "Conflict" basis [ incoming ] in return Some source }
                else
                    Task.FromResult None

            let request = Parameters.Auth.CreatePersonalAccessTokenParameters()
            request.TokenName <- $"rebase-{suffix}"
            use! response = Client.PostAsync("/authenticate/token/create", createJsonContent request)
            response.EnsureSuccessStatusCode() |> ignore
            let! issued = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> response

            use _revoke =
                { new IAsyncDisposable with
                    member _.DisposeAsync() =
                        ValueTask(
                            task {
                                let revoke = Parameters.Auth.RevokePersonalAccessTokenParameters()
                                revoke.TokenId <- issued.ReturnValue.Summary.TokenId
                                use! revoked = Client.PostAsync("/authenticate/token/revoke", createJsonContent revoke)
                                revoked.EnsureSuccessStatusCode() |> ignore
                            }
                            :> Task
                        )
                }

            let copy = Directory.CreateTempSubdirectory("grace-1675-")
            let root = copy.FullName
            let mutable retained = false

            /// Launch only the built CLI in the redirected test profile.
            let launch watch (args: string list) =
                let info =
                    ProcessStartInfo(
                        "dotnet",
                        WorkingDirectory = root,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = watch
                    )

                TestUserDirectory.addTo info
                info.Environment[Constants.EnvironmentVariables.GraceToken] <- issued.ReturnValue.Token
                info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress
                info.Environment.Remove("GRACE_1648_CHILD") |> ignore

                if watch then
                    info.Environment["GRACE_1648_CHILD"] <- "watch"

                info.ArgumentList.Add(
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))
                )

                for arg in args do
                    info.ArgumentList.Add arg

                let proc = new Process(StartInfo = info)
                let output = ConcurrentQueue<string>()

                let collect (line: DataReceivedEventArgs) =
                    if not (isNull line.Data) then
                        output.Enqueue line.Data

                proc.OutputDataReceived.Add collect
                proc.ErrorDataReceived.Add collect
                Assert.That(proc.Start(), Is.True)
                retained <- true
                proc.BeginOutputReadLine()
                proc.BeginErrorReadLine()
                proc, (fun () -> Text.RegularExpressions.Regex.Replace(String.Concat(output.ToArray()), @"\x1B\[[0-9;]*m|\s+", ""))

            /// Wait for a normal exit and drain output before inspecting it.
            let finish (proc: Process) =
                if not (proc.WaitForExit 120000) then
                    failwith $"Test-owned PID {proc.Id} did not exit. Copy retained."

                proc.WaitForExit()
                retained <- false
                proc.ExitCode

            /// Only report recognized reasons, never arbitrary output from an authenticated child.
            let reason (text: string) =
                [
                    "InvalidConnectselection"
                    "BranchchangedduringConnect"
                    "Connectretrievalwascancelled"
                    "Unauthorized"
                    "Forbidden"
                    "NotFound"
                    "HttpRequestException"
                    "IOException"
                    "SignalRconnectionclosed"
                    "Failedtoprocessautomationevent"
                    "Unhandledexception"
                ]
                |> List.tryFind (fun phrase -> text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                |> Option.defaultValue "Unclassified CLI failure"

            let run args =
                let childProcess, output = launch false args
                use proc = childProcess
                let code = finish proc
                code, output ()

            try
                let connected, connectText =
                    run
                        [
                            "connect"
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                            "--repository-id"
                            repo
                            "--branch-id"
                            string child.BranchId
                            "--server-address"
                            graceServerBaseAddress
                            "--reference-id"
                            string seed
                        ]

                Assert.That(connected, Is.Zero, $"Connect exit {connected}. {reason connectText}")

                let refs () =
                    task {
                        let! values = getBranchReferencesAsync repo (string child.BranchId)
                        return values |> Seq.map (fun item -> item.ReferenceId) |> Set.ofSeq
                    }

                let! beforeRefs = refs ()
                Assert.That(beforeRefs.Contains seed, Is.True)
                let! before = snapshot root
                let paths, _, rootId, _, _ = before
                Assert.That(paths.Count, Is.EqualTo childFiles.Length)
                Assert.That(File.ReadAllText(Path.Combine(root, "a.txt")), Is.EqualTo $"original {suffix}")

                if scenario = "child-delete" then
                    Assert.That(File.Exists(Path.Combine(root, "b.txt")), Is.False)
                else
                    Assert.That(File.ReadAllText(Path.Combine(root, "b.txt")), Is.EqualTo $"local {suffix}")

                Assert.That(rootId, Is.EqualTo childRoot.DirectoryVersionId)

                let check (text: string) =
                    Assert.That(text, Does.Contain "Rebaseconflictat'b.txt'")
                    Assert.That(text, Does.Not.Contain "Rebasesucceeded")
                    Assert.That(text, Does.Not.Contain "Unhandledexception")

                match input with
                | None ->
                    let! next = saveRootWithFilesAsync repo (if scenario = "parent-delete" then [ changed ] else [ changed; incoming ])
                    let! terminal = createRootReferenceAsync repo "/branch/assign" parent next
                    let code, text = run [ "branch"; "rebase" ]
                    Assert.That(code, Is.Not.Zero)
                    check text
                    TestContext.Out.WriteLine($"Manual conflict b.txt exit {code} Promotion {terminal}")
                | Some source ->
                    let started, output = launch true [ "watch"; "--output"; "Verbose" ]
                    use watch = started

                    let mutable failure: exn option = None

                    let waitFor (text: string) =
                        task {
                            let clock = Stopwatch.StartNew()

                            while not (output().Contains text) && clock.Elapsed < TimeSpan.FromSeconds 90. do
                                Assert.That(watch.HasExited, Is.False, $"Watch exited before {text}. {reason (output ())}")
                                do! Task.Delay 200

                            Assert.That(output().Contains text, Is.True, $"Missing Watch evidence for {text}. {reason (output ())}")
                        }

                    try
                        do! waitFor $"Listeningforchangesinparentbranch{parent.BranchName}({parent.BranchId})"
                        do! waitFor "Startingtimer."
                        let! ready = snapshot root
                        let content (paths, _, rootId, sha, blake) = paths, rootId, sha, blake
                        Assert.That(content ready, Is.EqualTo(content before))

                        let! setId =
                            WatchWalkthroughHelpers.applyPromotionSetAsync
                                repo
                                parent
                                {
                                    BranchId = source.Receiving.BranchId
                                    ReferenceId = source.PromotionReferenceId
                                    DirectoryVersionId = source.PromotedRoot.DirectoryVersionId
                                }

                        let! latest = getBranchAsync repo (string parent.BranchId)
                        let terminal = latest.LatestPromotion.ReferenceId
                        Assert.That(terminal, Is.Not.EqualTo prior)
                        do! waitFor $"Parentbranch{parent.BranchId}receivedterminalpromotion{terminal}"
                        do! waitFor "Automaticrebasefailed.Watchwillcontinuewithoutretryingthisnotification."
                        check (output ())
                        let! during = snapshot root
                        Assert.That(during, Is.EqualTo ready)
                        Assert.That(watch.HasExited, Is.False)
                        TestContext.Out.WriteLine($"Watch PID {watch.Id} conflict b.txt PromotionSet {setId} terminal {terminal}")
                    with error ->
                        failure <- Some error

                    try
                        watch.StandardInput.Close()
                        let exitCode = finish watch
                        Assert.That(exitCode, Is.Zero, $"Watch PID {watch.Id} exit {exitCode}. {reason (output ())}")
                    with cleanup ->
                        match failure with
                        | Some original -> raise (AggregateException("Watch test and cleanup both failed.", [| original; cleanup |]))
                        | None -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanup).Throw()

                    match failure with
                    | Some original -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw()
                    | None -> ()

                let! after = snapshot root
                let afterFiles, _, afterId, afterSha, afterBlake = after
                let _, _, _, sha, blake = before
                Assert.That((afterFiles, afterId, afterSha, afterBlake), Is.EqualTo((paths, rootId, sha, blake)))

                if not automatic then
                    Assert.That(after, Is.EqualTo before)

                let! afterRefs = refs ()
                Assert.That(afterRefs, Is.EqualTo beforeRefs)
                let! final = getBranchAsync repo (string child.BranchId)
                Assert.That(final.BasedOn.ReferenceId, Is.EqualTo prior)
                TestContext.Out.WriteLine($"Child {child.BranchId} seed {seed} BasedOn {prior} unchanged References {afterRefs}")
            finally
                if not retained then
                    copy.Delete(true)
        }

/// Exercise normal CLI retry against the disposable hosted server.
module HostedRetry =
    open BranchServerTestHelpers
    open Grace.Shared.Client.Configuration



    /// Run a command in the launcher's disposable working copy.
    let run arguments =
        let code, _ = runGraceCommandWithCapturedStdout arguments
        Assert.That(code, Is.Zero)

    /// Start a working copy at the assigned root, without copying the parent's later objects into its cache.
    let withCopy (repositoryId: string) (branch: Grace.Types.Branch.BranchDto) (basis: DirectoryVersion) (files: Map<string, string>) work =
        withExplicitSdkConfigurationForServerAsync (fun () ->
            task {
                let request = Parameters.Auth.CreatePersonalAccessTokenParameters()
                request.TokenName <- $"rebase-{Guid.NewGuid():N}"
                use! response = Client.PostAsync("/authenticate/token/create", createJsonContent request)
                response.EnsureSuccessStatusCode() |> ignore
                let! issued = deserializeContent<GraceReturnValue<Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated>> response

                // Release SQLite handles before the enclosing helper deletes this copy, even when Rebase fails.
                use _cleanup =
                    { new IAsyncDisposable with
                        member _.DisposeAsync() =
                            ValueTask(
                                task {
                                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                                    let revoke = Parameters.Auth.RevokePersonalAccessTokenParameters()
                                    revoke.TokenId <- issued.ReturnValue.Summary.TokenId
                                    use! revoked = Client.PostAsync("/authenticate/token/revoke", createJsonContent revoke)
                                    revoked.EnsureSuccessStatusCode() |> ignore
                                    TestContext.Out.WriteLine($"Revoked working copy token for Branch {branch.BranchId}.")
                                }
                                :> Task
                            )
                    }

                let token = issued.ReturnValue.Token
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))
                let cfg = Current()
                cfg.OwnerId <- Guid.Parse ownerId
                cfg.OrganizationId <- Guid.Parse organizationId
                cfg.RepositoryId <- Guid.Parse repositoryId
                cfg.BranchId <- branch.BranchId
                cfg.BranchName <- branch.BranchName
                cfg.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                saveConfigFile (Path.Combine(cfg.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) cfg

                for KeyValue(path, content) in files do
                    File.WriteAllText(path, content)

                let local = Grace.CLI.Services.confirmedLocalDirectoryVersion basis DateTime.MinValue

                let status =
                    Grace.CLI.Command.Branch.selectedReferenceTargetStatus GraceStatus.Default [ local ]
                    |> Result.defaultWith failwith

                do! Grace.CLI.Services.writeGraceStatusFile status
                return! work token
            })

    /// Read a Save through the Branch API and verify the exact root and every file's two hashes.
    let checkSave repositoryId child (reference: ReferenceDto) (expected: Map<string, string>) =
        task {
            use! response = listContentsByShaAndBlake3HashResponseAsync repositoryId child reference.Sha256Hash reference.Blake3Hash
            do! assertOk response
            let! result = deserializeContent<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto array>> response
            let dirs = result.ReturnValue |> Array.map (fun dto -> dto.DirectoryVersion)
            Assert.That(dirs |> Array.map (fun dv -> dv.DirectoryVersionId), Does.Contain reference.DirectoryId)

            let actual =
                dirs
                |> Array.collect (fun dv ->
                    dv.Files
                    |> Seq.map (fun f -> f.RelativePath, f.Sha256Hash, f.Blake3Hash)
                    |> Seq.toArray)

            let hashes =
                expected
                |> Map.toArray
                |> Array.map (fun (path, content) ->
                    let bytes = Text.Encoding.UTF8.GetBytes(content)
                    path, sha256Hex bytes, blake3Hex bytes)

            Assert.That(actual, Is.EquivalentTo hashes)
            TestContext.Out.WriteLine($"Save {reference.ReferenceId} root {reference.DirectoryId} verified {actual.Length} paths and both hashes.")
        }

    module Coordination = Grace.CLI.Command.WorkingDirectoryUpdateCoordination
    module Update = Grace.CLI.Command.WorkingDirectoryUpdate.BranchDirectoryVersion

    open Grace.CLI.Tests
    open Grace.Types.Branch
    open System.Diagnostics

    /// Bind marker reads to this working copy.
    let private scope () =
        let cfg = Current()

        Coordination.Scope.create cfg.RepositoryId cfg.RootDirectory
        |> Result.defaultWith invalidOp

    /// Keep downloads bound to real content even when the pending Promotion ID is synthetic.
    let private attempt (child: BranchDto) (parent: BranchDto) promotion (request: Guid) suffix stage (exitCode: int) =
        task {
            let cfg = Current()
            let ownerId, organizationId, repo = string cfg.OwnerId, string cfg.OrganizationId, string cfg.RepositoryId
            let! status = Grace.CLI.Services.readGraceStatusFile ()
            let capture = Grace.CLI.Services.defaultCliCurrentStateCaptureOperations suffix
            let read id = Grace.CLI.Services.getSavedDirectoryVersionsForRootDirectory id suffix

            let download (files: FileVersion array) =
                let p =
                    Parameters.Storage.GetDownloadUriParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repo,
                        ReferenceId = promotion,
                        CorrelationId = suffix
                    )

                Grace.CLI.Services.downloadFileVersionsFromObjectStorage p files suffix

            let mutable stopped = false

            let stop () =
                if exitCode <> 0 then
                    let marker, _ = Coordination.Marker.readForCapture (scope ()) |> Option.get

                    if marker.ProcessId <> Environment.ProcessId then
                        invalidOp "Unexpected marker owner."

                    Environment.Exit(exitCode)

                stopped <- true
                raise (IOException $"test stop {stage}")

            let injection =
                { Grace.CLI.Command.WorkingDirectoryUpdate.BranchDirectoryVersion.none with
                    ThrowAt =
                        fun point ->
                            if
                                (stage = "before-commit" && point = Update.BeforeCommit)
                                || (stage = "after-commit" && point = Update.AfterCommit)
                            then
                                stop ()
                }

            let save id (root: LocalDirectoryVersion) message =
                task {
                    if stage = "before-save" then
                        stop ()

                    let! saved =
                        Grace.SDK.Branch.Save(
                            Parameters.Branch.CreateReferenceParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repo,
                                BranchId = string child.BranchId,
                                ReferenceId = id,
                                DirectoryVersionId = root.DirectoryVersionId,
                                Sha256Hash = root.Sha256Hash,
                                Blake3Hash = root.Blake3Hash,
                                Message = message,
                                CorrelationId = suffix
                            )
                        )

                    return Result.map (fun _ -> id) saved
                }

            let record (id: Guid) (basedOn: Guid) =
                Assert.That(id, Is.EqualTo request)
                Assert.That(basedOn, Is.EqualTo parent.LatestPromotion.ReferenceId)
                Assert.That(stage, Is.EqualTo "before-record")
                stop ()

            let! first = Grace.CLI.Command.Branch.rebaseWithInjection injection capture read download save record request child parent status suffix

            match first with
            | Ok() -> failwith "Expected stop"
            | Error _ -> Assert.That(stopped, Is.True)

        }

    /// Only the test executable dispatches this entry point. Never exit the test host or the stock CLI.
    let internal worker stage (request: Guid) (branchId: Guid) (promotion: Guid) =
        task {
            TestUserDirectory.requireRedirect ()
            let root = Path.GetFullPath(Environment.CurrentDirectory)
            TestUserDirectory.verifyOwned (Some root) |> ignore
            let cfg = Current()
            let endpoint = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri
            let token = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceToken

            if
                Environment.GetEnvironmentVariable("GRACE_1675_EXIT") <> "1"
                || Environment.GetEnvironmentVariable("GRACE_1675_WORKER") <> string request
                || not Console.IsInputRedirected
                || Console.ReadLine() <> string request
                || not (Path.GetFileName(root).StartsWith("grace-branch-sdk-", StringComparison.Ordinal))
                || not (Uri(endpoint).IsLoopback)
                || Uri(cfg.ServerUri) <> Uri(endpoint)
                || String.IsNullOrWhiteSpace token
                || cfg.BranchId <> branchId
                || Path.GetFullPath(cfg.GraceStatusFile)
                   <> Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)
                || (Grace.CLI.LocalStateDb.readRebaseRecovery cfg.GraceStatusFile).IsSome
            then
                invalidOp "Expected the parent's disposable working copy."

            let code =
                match stage with
                | "before-commit" -> 71
                | "after-commit" -> 72
                | _ -> invalidOp "Unexpected stage."

            Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))
            let suffix = request.ToString("N")

            let args =
                Parameters.Branch.GetBranchParameters(
                    OwnerId = string cfg.OwnerId,
                    OrganizationId = string cfg.OrganizationId,
                    RepositoryId = string cfg.RepositoryId,
                    BranchId = string branchId,
                    CorrelationId = suffix
                )

            let! childResult = Grace.SDK.Branch.Get args
            let! parentResult = Grace.SDK.Branch.GetParentBranch args
            let child = (childResult |> Result.defaultWith (fun _ -> invalidOp "Child unavailable.")).ReturnValue
            let parent = (parentResult |> Result.defaultWith (fun _ -> invalidOp "Parent unavailable.")).ReturnValue

            if
                child.BranchId <> branchId
                || child.ParentBranchId <> parent.BranchId
                || parent.LatestPromotion.ReferenceId <> promotion
            then
                invalidOp "Unexpected Rebase inputs."

            do! attempt child parent promotion request suffix stage code
            invalidOp "Worker missed the commit callback."
        }

    /// Keep the copy and token alive until this exact child exits. Never forward CLI output or kill a slow child.
    let private launch token (workerArgs: string list) (cliArgs: string list) =
        task {
            let workerMode = not workerArgs.IsEmpty

            let info =
                ProcessStartInfo(
                    "dotnet",
                    WorkingDirectory = Environment.CurrentDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                )

            TestUserDirectory.addTo info
            info.Environment.Remove("GRACE_1648_CHILD") |> ignore
            info.Environment.Remove("GRACE_1675_WORKER") |> ignore
            info.Environment[Constants.EnvironmentVariables.GraceToken] <- token
            info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress

            if workerMode then
                // This executable calls redirectChild itself. The startup hook belongs only to grace.dll.
                info.Environment.Remove("DOTNET_STARTUP_HOOKS") |> ignore
                info.Environment["GRACE_1675_WORKER"] <- workerArgs[1]
                info.ArgumentList.Add(typeof<StartupHook>.Assembly.Location)
                info.ArgumentList.Add("retry-worker")

                for arg in workerArgs do
                    info.ArgumentList.Add arg
            else
                info.ArgumentList.Add(
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))
                )

                for arg in cliArgs do
                    info.ArgumentList.Add arg

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
            use proc = Process.Start info
            let pid = proc.Id
            let stdout = proc.StandardOutput.BaseStream.CopyToAsync(Stream.Null)
            let stderr = proc.StandardError.BaseStream.CopyToAsync(Stream.Null)

            try
                if workerMode then
                    proc.StandardInput.WriteLine(workerArgs[1])
            finally
                try
                    proc.StandardInput.Close()
                with :? IOException ->
                    ()

                if not (proc.WaitForExit(120000)) then
                    TestContext.Progress.WriteLine($"Waiting for test child {pid} before cleanup.")
                    proc.WaitForExit()

            do! Task.WhenAll(stdout, stderr)
            TestContext.Out.WriteLine($"Worker={workerMode} PID {pid} exit {proc.ExitCode}")
            return pid, proc.ExitCode
        }

    /// Return a successful empty result unchanged. A failed request must never count as absence.
    let private lookup (id: Guid) =
        task {
            let cfg = Current()

            let! result =
                Grace.SDK.Branch.GetReference(
                    Parameters.Branch.GetReferenceParameters(
                        OwnerId = string cfg.OwnerId,
                        OrganizationId = string cfg.OrganizationId,
                        RepositoryId = string cfg.RepositoryId,
                        BranchId = string cfg.BranchId,
                        ReferenceId = string id,
                        CorrelationId = generateCorrelationId ()
                    )
                )

            return result |> Result.map (fun value -> value.ReturnValue)
        }

    /// Compare the entire recovery row, including both snapshots, without logging its contents.
    let private recoveryDigest db =
        let builder = Microsoft.Data.Sqlite.SqliteConnectionStringBuilder()
        builder.DataSource <- db
        builder.Mode <- Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
        use connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString())
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT value FROM meta WHERE key = 'RebaseRecovery'"
        let json = command.ExecuteScalar() :?> string
        Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes json))

    /// Inject a failed lookup first, then use the real CLI and server for a never-issued ID.
    let private abandon token (child: BranchDto) (pending: Grace.CLI.LocalStateDb.RebaseRecovery) (promotion: Guid) expected =
        task {
            let root = Environment.CurrentDirectory
            let db = (Current()).GraceStatusFile
            let repo = string child.RepositoryId
            let! snapshot = RebaseRefusal.snapshot root
            let digest = recoveryDigest db
            let marker = Coordination.Marker.readForCapture (scope ())
            let! refs = getBranchReferencesAsync repo (string child.BranchId)
            let ids (items: ReferenceDto array) = items |> Array.map (fun item -> item.ReferenceId) |> Array.sort

            let read id =
                task {
                    let! result = lookup id

                    return
                        result
                        |> Result.defaultWith (fun _ -> failwith "Expected successful Reference read.")
                }

            let verify () =
                task {
                    let! now = RebaseRefusal.snapshot root
                    Assert.That(now, Is.EqualTo snapshot)
                    let! branch = getBranchAsync repo (string child.BranchId)
                    Assert.That(branch.BasedOn.ReferenceId, Is.EqualTo pending.BasedOnId)
                    let! current = getBranchReferencesAsync repo (string child.BranchId)
                    Assert.That(ids current, Is.EqualTo(ids refs))
                    let! save = read pending.SaveId
                    Assert.That(save.ReferenceId, Is.EqualTo pending.SaveId)
                    Assert.That(save.ReferenceType, Is.EqualTo ReferenceType.Save)
                    Assert.That(save.DeletedAt.IsNone, Is.True)
                    Assert.That(save.BranchId, Is.EqualTo child.BranchId)
                    Assert.That(save.DirectoryId, Is.EqualTo pending.Merged.RootDirectoryId)
                    Assert.That(save.Sha256Hash, Is.EqualTo pending.Merged.RootDirectorySha256Hash)
                    Assert.That(save.Blake3Hash, Is.EqualTo pending.Merged.RootDirectoryBlake3Hash)
                    do! checkSave repo child save expected
                    let! real = read promotion
                    Assert.That(real.ReferenceId, Is.EqualTo promotion)
                    let! missing = read pending.PromotionId
                    let! unrecorded = read pending.ReferenceId
                    Assert.That(missing.ReferenceId, Is.EqualTo Guid.Empty)
                    Assert.That(unrecorded.ReferenceId, Is.EqualTo Guid.Empty)
                }

            do! verify ()
            let calls = ResizeArray<Guid>()

            let failPromotion id =
                calls.Add(id)

                if id = pending.PromotionId then
                    Task.FromResult(Error(GraceError.Create "test lookup unavailable" (generateCorrelationId ())))
                else
                    lookup id

            let! result = Grace.CLI.Command.Branch.abandonRebaseWith (fun () -> failwith "Unexpected Branch read") failPromotion
            Assert.That(calls.ToArray(), Is.EqualTo [| pending.SaveId; pending.PromotionId |])

            match result with
            | Ok() -> failwith "Failed lookup cleared recovery."
            | Error reason -> Assert.That(reason, Does.Contain "test lookup unavailable")

            Assert.That(recoveryDigest db, Is.EqualTo digest)
            Assert.That(Coordination.Marker.readForCapture (scope ()), Is.EqualTo marker)
            do! verify ()
            let! _, code = launch token [] [ "branch"; "rebase"; "--abandon" ]
            Assert.That(code, Is.Zero)
            Assert.That((Grace.CLI.LocalStateDb.readRebaseRecovery db).IsNone, Is.True)
            Assert.That((Coordination.Marker.readForCapture (scope ())).IsNone, Is.True)
            do! verify ()
            TestContext.Out.WriteLine($"Never-issued {pending.PromotionId} original {promotion} Save {pending.SaveId} BasedOn {pending.BasedOnId}")
        }

    /// Share the same hosted setup and postconditions across exception and process recovery.
    let private exercise (optIn: string) stage separate missing =
        task {
            Grace.CLI.Tests.TestUserDirectory.requireRedirect ()

            if
                HostState.IsNone
                || not (Uri(graceServerBaseAddress).IsLoopback)
                || Environment.GetEnvironmentVariable(optIn) <> "1"
            then
                invalidOp "Expected a disposable loopback server."

            let repo = repositoryIds[0]
            let suffix = Guid.NewGuid().ToString("N")
            let! main = getBranchAsync repo repositoryDefaultBranchIds[0]
            let! initial = uploadTextFileAsync repo "a.txt" $"initial {suffix}"
            let! draft = uploadTextFileAsync repo "b.txt" $"child {suffix}"
            let! file = uploadTextFileAsync repo "a.txt" $"incoming {suffix}"
            let! later = uploadTextFileAsync repo "a.txt" $"newer {suffix}"
            let! basis = saveRootWithFilesAsync repo [ initial ]
            let! local = saveRootWithFilesAsync repo [ initial; draft ]
            let! incoming = saveRootWithFilesAsync repo [ file ]
            let! newer = saveRootWithFilesAsync repo [ later ]
            let! parent = createBranchAsync repo main $"Parent{suffix}"
            do! enablePromotionAsync repo parent
            do! enableAssignAsync repo parent
            let! prior = createRootReferenceAsync repo "/branch/assign" parent basis
            let! parent = getBranchAsync repo (string parent.BranchId)
            let! child = createBranchAsync repo parent $"Child{suffix}"
            let! seed = createRootReferenceAsync repo "/branch/commit" child local
            let! child = getBranchAsync repo (string child.BranchId)
            let! promotion = createRootReferenceAsync repo "/branch/assign" parent incoming
            let! parent = getBranchAsync repo (string parent.BranchId)
            Assert.That(child.BasedOn.ReferenceId, Is.EqualTo prior)
            Assert.That(parent.LatestPromotion.ReferenceId, Is.EqualTo promotion)
            let files = Map.ofList [ "a.txt", $"initial {suffix}"; "b.txt", $"child {suffix}" ]

            do!
                withCopy repo child local files (fun token ->
                    task {
                        let db = (Current()).GraceStatusFile
                        // Branch creation records its own Rebase. Retry must preserve it and add only the original request.
                        let! originalRefs = getBranchReferencesAsync repo (string child.BranchId)

                        let initialRebases =
                            originalRefs
                            |> Array.filter (fun r -> r.ReferenceType = ReferenceType.Rebase)
                            |> Array.map (fun r -> r.ReferenceId)

                        Assert.That(initialRebases, Has.Length.EqualTo 1)
                        let request = Guid.NewGuid()
                        let recordedPromotion = if missing then Guid.NewGuid() else promotion

                        if missing then
                            let! absent = lookup recordedPromotion

                            let empty =
                                absent
                                |> Result.defaultWith (fun _ -> failwith "Missing ID did not read successfully.")

                            Assert.That(empty.ReferenceId, Is.EqualTo Guid.Empty)

                        if separate then
                            let! pid, code = launch token [ stage; string request; string child.BranchId; string promotion ] []
                            Assert.That(code, Is.EqualTo(if stage = "before-commit" then 71 else 72))
                            let marker, _ = Coordination.Marker.readForCapture (scope ()) |> Option.get
                            Assert.That(marker.ProcessId, Is.EqualTo pid)
                            let recovery = Grace.CLI.LocalStateDb.readRebaseRecovery db |> Option.get
                            Assert.That(marker.OperationId, Is.EqualTo recovery.OperationId)
                            let! _, revision, rootId, _, _ = RebaseRefusal.snapshot Environment.CurrentDirectory
                            Assert.That(revision, Is.EqualTo recovery.Revision)

                            Assert.That(
                                rootId,
                                Is.EqualTo(
                                    if recovery.Applied then
                                        recovery.Merged.RootDirectoryId
                                    else
                                        recovery.Accepted.RootDirectoryId
                                )
                            )
                        else
                            // Only the recovery plan sees this synthetic identity. The download and Save use real server objects.
                            let input = { parent with LatestPromotion = { parent.LatestPromotion with ReferenceId = recordedPromotion } }
                            do! attempt child input promotion request suffix stage 0

                        let pending = Grace.CLI.LocalStateDb.readRebaseRecovery db |> Option.get
                        Assert.That(pending.ReferenceId, Is.EqualTo request)
                        Assert.That(pending.PromotionId, Is.EqualTo recordedPromotion)
                        Assert.That(pending.BasedOnId, Is.EqualTo prior)
                        Assert.That(pending.Applied, Is.EqualTo(stage <> "before-commit"))
                        Assert.That(pending.Saved, Is.EqualTo((stage = "before-record")))
                        let! paused = getBranchAsync repo (string child.BranchId)
                        Assert.That(paused.BasedOn.ReferenceId, Is.EqualTo prior)

                        if missing then
                            File.WriteAllText("b.txt", "later edit")
                            do! abandon token child pending promotion (files.Add("a.txt", $"incoming {suffix}"))
                        else
                            let! next = createRootReferenceAsync repo "/branch/assign" parent newer
                            let! advanced = getBranchAsync repo (string parent.BranchId)
                            Assert.That(advanced.LatestPromotion.ReferenceId, Is.EqualTo next)
                            Assert.That(next, Is.Not.EqualTo promotion)

                            if pending.Applied then
                                File.WriteAllText("b.txt", "later edit")

                            if separate then
                                let! _, code = launch token [] [ "branch"; "rebase" ]
                                Assert.That(code, Is.Zero)
                                let! _, _, rootId, sha, blake = RebaseRefusal.snapshot Environment.CurrentDirectory

                                Assert.That(
                                    (rootId, sha, blake),
                                    Is.EqualTo(
                                        (pending.Merged.RootDirectoryId, pending.Merged.RootDirectorySha256Hash, pending.Merged.RootDirectoryBlake3Hash)
                                    )
                                )

                                Assert.That((Coordination.Marker.readForCapture (scope ())).IsNone, Is.True)
                            else
                                run [| "branch"; "rebase" |]

                            let! final = getBranchAsync repo (string child.BranchId)
                            Assert.That(final.BasedOn.ReferenceId, Is.EqualTo promotion)
                            Assert.That(Grace.CLI.LocalStateDb.readRebaseRecovery db |> Option.isNone, Is.True)
                            let! refs = getBranchReferencesAsync repo (string child.BranchId)
                            let saves = refs |> Array.filter (fun r -> r.ReferenceType = ReferenceType.Save)
                            let recorded = refs |> Array.filter (fun r -> r.ReferenceType = ReferenceType.Rebase)
                            Assert.That(saves |> Array.map (fun r -> r.ReferenceId), Is.EqualTo [| pending.SaveId |])
                            Assert.That(recorded |> Array.map (fun r -> r.ReferenceId), Is.EquivalentTo(Array.append initialRebases [| request |]))
                            Assert.That(saves[0].DirectoryId, Is.EqualTo pending.Merged.RootDirectoryId)
                            do! checkSave repo child saves[0] (files.Add("a.txt", $"incoming {suffix}"))
                            Assert.That(File.ReadAllText "a.txt", Is.EqualTo $"incoming {suffix}")
                            Assert.That(File.ReadAllText "b.txt", Is.EqualTo(if pending.Applied then "later edit" else files["b.txt"]))

                            TestContext.Out.WriteLine(
                                $"Seed {seed} operation {pending.OperationId} Promotion {promotion} newer {next} Save {pending.SaveId} Rebase {request}"
                            )
                    })
        }

    /// Stop a disposable Rebase at a recorded stage, then retry through the public command.
    [<TestCase("before-commit"); TestCase("before-save"); TestCase("before-record"); NonParallelizable; Explicit("Disposable hosted retry only")>]
    let RetryOriginalPromotion (stage: string) = exercise "GRACE_1675_RETRY" stage false false

    /// The server has never issued this ID. This does not simulate the deletion of a historical Promotion.
    [<Test; NonParallelizable; Explicit("Disposable hosted abandonment only")>]
    let AbandonNeverIssuedPromotion () = exercise "GRACE_1675_ABANDON" "before-record" false true

    /// Verify a fresh CLI retry after the test worker exits with the working copy marker still present.
    [<TestCase("before-commit"); TestCase("after-commit"); NonParallelizable; Explicit("Disposable self-exit worker only")>]
    let RetryAfterWorkerExit (stage: string) = exercise "GRACE_1675_EXIT" stage true false
