namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Automation
open Grace.Types.Common
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Groups shared helpers for agent session test helpers.
module private AgentSessionTestHelpers =

    /// Posts session to the running test server.
    let private postSessionAsync<'TResponse> (path: string) (parameters: obj) =
        task {
            let! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return deserialize<GraceReturnValue<'TResponse>> body
        }

    /// Builds create base parameters for route calls.
    let private createBaseParameters<'T when 'T :> Parameters.Common.AgentSessionParameters and 'T: (new: unit -> 'T)> repositoryId agentId agentDisplayName =
        let parameters = new 'T()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.AgentId <- agentId
        parameters.AgentDisplayName <- agentDisplayName
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds start parameters for route calls.
    let startParameters repositoryId agentId workItemId operationId =
        let parameters = createBaseParameters<Parameters.Common.StartAgentSessionParameters> repositoryId agentId $"Agent {agentId}"

        parameters.WorkItemIdOrNumber <- workItemId
        parameters.PromotionSetId <- $"{Guid.NewGuid()}"
        parameters.Source <- "server-tests"
        parameters.OperationId <- operationId
        parameters

    /// Builds stop parameters for route calls.
    let stopParameters repositoryId agentId sessionId workItemId operationId =
        let parameters = createBaseParameters<Parameters.Common.StopAgentSessionParameters> repositoryId agentId $"Agent {agentId}"

        parameters.SessionId <- sessionId
        parameters.WorkItemIdOrNumber <- workItemId
        parameters.StopReason <- "test complete"
        parameters.OperationId <- operationId
        parameters

    /// Builds status parameters for route calls.
    let statusParameters repositoryId agentId sessionId workItemId =
        let parameters = createBaseParameters<Parameters.Common.GetAgentSessionStatusParameters> repositoryId agentId $"Agent {agentId}"

        parameters.SessionId <- sessionId
        parameters.WorkItemIdOrNumber <- workItemId
        parameters

    /// Builds active parameters for route calls.
    let activeParameters repositoryId agentId workItemId =
        let parameters = createBaseParameters<Parameters.Common.GetActiveAgentSessionParameters> repositoryId agentId $"Agent {agentId}"

        parameters.WorkItemIdOrNumber <- workItemId
        parameters

    /// Builds list active parameters for route calls.
    let listActiveParameters repositoryId agentId maximumSessionCount =
        let parameters = createBaseParameters<Parameters.Common.ListActiveAgentSessionsParameters> repositoryId agentId $"Agent {agentId}"

        parameters.MaximumSessionCount <- maximumSessionCount
        parameters

    /// Defines start behavior for the surrounding tests used by the server integration agent Session scenario.
    let startAsync parameters = postSessionAsync<AgentSessionOperationResult> "/agent/session/start" parameters

    /// Defines stop behavior for the surrounding tests used by the server integration agent Session scenario.
    let stopAsync parameters = postSessionAsync<AgentSessionOperationResult> "/agent/session/stop" parameters

    /// Tries to resolve stop without failing the caller.
    let tryStopAsync repositoryId agentId sessionId workItemId =
        task {
            if not <| String.IsNullOrWhiteSpace sessionId then
                try
                    let parameters = stopParameters repositoryId agentId sessionId workItemId $"cleanup-stop-{Guid.NewGuid():N}"
                    let! response = Client.PostAsync("/agent/session/stop", createJsonContent parameters)

                    if not response.IsSuccessStatusCode then
                        let! body = response.Content.ReadAsStringAsync()
                        TestContext.Error.WriteLine($"Agent session cleanup failed: {response.StatusCode}; {body}")
                with ex ->
                    TestContext.Error.WriteLine($"Agent session cleanup threw: {ex}")
        }

    /// Defines status behavior for the surrounding tests used by the server integration agent Session scenario.
    let statusAsync parameters = postSessionAsync<AgentSessionOperationResult> "/agent/session/status" parameters

    /// Defines active behavior for the surrounding tests used by the server integration agent Session scenario.
    let activeAsync parameters = postSessionAsync<AgentSessionOperationResult> "/agent/session/active" parameters

    /// Lists active from the running test server.
    let listActiveAsync parameters = postSessionAsync<AgentSessionListResult> "/agent/session/listActive" parameters

/// Covers agent session server scenarios.
[<Parallelizable(ParallelScope.Self)>]
type AgentSessionServerTests() =

    /// Two agents may reuse a start operation ID. Each CLI sends its own saved session ID on status and stop.
    [<TestCase(0, "262")>]
    [<TestCase(0, "263")>]
    [<TestCase(1, "262")>]
    member _.SharedOperationIdKeepsAgentSessionsIndependent(secondRepository: int, secondWorkItem: string) =
        task {
            let operationId = $"start-{Guid.NewGuid():N}"
            let first = AgentSessionTestHelpers.startParameters repositoryIds[0] $"agent-{Guid.NewGuid():N}" "262" operationId
            let second = AgentSessionTestHelpers.startParameters repositoryIds[secondRepository] $"agent-{Guid.NewGuid():N}" secondWorkItem operationId

            /// Check the returned identity as well as lifecycle, even when both agents chose the same WorkItem.
            let checkSession
                (request: Parameters.Common.StartAgentSessionParameters)
                (sessionId: string)
                (state: AgentSessionLifecycleState)
                (session: AgentSessionInfo)
                =
                Assert.That(session.SessionId, Is.EqualTo(sessionId))
                Assert.That(session.AgentId, Is.EqualTo(request.AgentId))
                Assert.That(session.WorkItemIdOrNumber, Is.EqualTo(request.WorkItemIdOrNumber))
                Assert.That(session.LifecycleState, Is.EqualTo(state))

            /// Resolve status by the saved ID, just as the CLI does.
            let status (request: Parameters.Common.StartAgentSessionParameters) sessionId state =
                task {
                    let! result =
                        AgentSessionTestHelpers.statusAsync (
                            AgentSessionTestHelpers.statusParameters request.RepositoryId request.AgentId sessionId request.WorkItemIdOrNumber
                        )

                    checkSession request sessionId state result.ReturnValue.Session
                }

            /// Stop one session and confirm the server removed its active lookup.
            let stop (request: Parameters.Common.StartAgentSessionParameters) sessionId =
                task {
                    let! result =
                        AgentSessionTestHelpers.stopAsync (
                            AgentSessionTestHelpers.stopParameters
                                request.RepositoryId
                                request.AgentId
                                sessionId
                                request.WorkItemIdOrNumber
                                $"stop-{Guid.NewGuid():N}"
                        )

                    checkSession request sessionId AgentSessionLifecycleState.Stopped result.ReturnValue.Session
                    do! status request sessionId AgentSessionLifecycleState.Inactive
                }

            try
                let retry = AgentSessionTestHelpers.startParameters first.RepositoryId first.AgentId first.WorkItemIdOrNumber operationId
                retry.PromotionSetId <- first.PromotionSetId

                let! starts =
                    Task.WhenAll
                        [|
                            AgentSessionTestHelpers.startAsync first
                            AgentSessionTestHelpers.startAsync retry
                        |]

                let a = starts[0]
                Assert.That(starts[1].ReturnValue.Session.SessionId, Is.EqualTo(a.ReturnValue.Session.SessionId))
                Assert.That(starts[1].ReturnValue.WasIdempotentReplay, Is.Not.EqualTo(a.ReturnValue.WasIdempotentReplay))
                let! b = AgentSessionTestHelpers.startAsync second
                Assert.That(b.ReturnValue.WasIdempotentReplay, Is.False)
                let firstId = a.ReturnValue.Session.SessionId
                let secondId = b.ReturnValue.Session.SessionId
                Assert.That(firstId, Is.Not.Empty)
                Assert.That(secondId, Is.Not.Empty)
                Assert.That(secondId, Is.Not.EqualTo(firstId))

                for request, id in [ first, firstId; second, secondId ] do
                    let! replay = AgentSessionTestHelpers.startAsync request
                    Assert.That(replay.ReturnValue.WasIdempotentReplay, Is.True)
                    Assert.That(replay.ReturnValue.OperationId, Is.EqualTo(operationId))
                    checkSession request id AgentSessionLifecycleState.Active replay.ReturnValue.Session
                    do! status request id AgentSessionLifecycleState.Active

                do! stop first firstId
                do! status second secondId AgentSessionLifecycleState.Active
                do! stop second secondId
            with ex ->
                // Clean up by the test's own agent keys even if the returned IDs were not distinct.
                for request in [ first; second ] do
                    try
                        let! _ =
                            AgentSessionTestHelpers.stopAsync (
                                AgentSessionTestHelpers.stopParameters
                                    request.RepositoryId
                                    request.AgentId
                                    String.Empty
                                    request.WorkItemIdOrNumber
                                    $"cleanup-{Guid.NewGuid():N}"
                            )

                        ()
                    with _ ->
                        ()

                return raise ex
        }


    /// Verifies the agent session lifecycle preserves replay conflict wrong repository and stop idempotency scenario.
    [<Test>]
    member _.AgentSessionLifecyclePreservesReplayConflictWrongRepositoryAndStopIdempotency() =
        task {
            let repositoryId = repositoryIds[0]
            let wrongRepositoryId = repositoryIds[1]
            let agentId = $"agent-{Guid.NewGuid():N}"
            let firstWorkItem = "262"
            let secondWorkItem = "263"
            let firstStartOperationId = $"start-{Guid.NewGuid():N}"
            let mutable firstSessionId = String.Empty
            let mutable replacementSessionId = String.Empty

            try
                let! started =
                    AgentSessionTestHelpers.startAsync (AgentSessionTestHelpers.startParameters repositoryId agentId firstWorkItem firstStartOperationId)

                firstSessionId <- started.ReturnValue.Session.SessionId

                Assert.That(started.ReturnValue.WasIdempotentReplay, Is.False)
                Assert.That(started.ReturnValue.OperationId, Is.EqualTo(firstStartOperationId))
                Assert.That(firstSessionId, Is.Not.Empty)
                Assert.That(started.ReturnValue.Session.AgentId, Is.EqualTo(agentId))
                Assert.That(started.ReturnValue.Session.WorkItemIdOrNumber, Is.EqualTo(firstWorkItem))
                Assert.That(started.ReturnValue.Session.Source, Is.EqualTo("server-tests"))
                Assert.That(started.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                let! duplicateStart =
                    AgentSessionTestHelpers.startAsync (AgentSessionTestHelpers.startParameters repositoryId agentId firstWorkItem firstStartOperationId)

                Assert.That(duplicateStart.ReturnValue.WasIdempotentReplay, Is.True)
                Assert.That(duplicateStart.ReturnValue.Session.SessionId, Is.EqualTo(started.ReturnValue.Session.SessionId))

                let conflictingStartParameters = AgentSessionTestHelpers.startParameters repositoryId agentId secondWorkItem $"start-{Guid.NewGuid():N}"

                let! conflictingStart = Client.PostAsync("/agent/session/start", createJsonContent conflictingStartParameters)

                let! conflictingStartBody = conflictingStart.Content.ReadAsStringAsync()
                Assert.That(conflictingStart.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), conflictingStartBody)
                Assert.That(conflictingStartBody, Does.Contain(firstWorkItem))

                let! active = AgentSessionTestHelpers.activeAsync (AgentSessionTestHelpers.activeParameters repositoryId agentId firstWorkItem)

                Assert.That(active.ReturnValue.Session.SessionId, Is.EqualTo(started.ReturnValue.Session.SessionId))
                Assert.That(active.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                let! listed = AgentSessionTestHelpers.listActiveAsync (AgentSessionTestHelpers.listActiveParameters repositoryId agentId 10)

                Assert.That(
                    listed.ReturnValue.Sessions
                    |> List.exists (fun session -> session.SessionId = started.ReturnValue.Session.SessionId),
                    Is.True
                )

                let! wrongRepositoryStatus =
                    AgentSessionTestHelpers.statusAsync (
                        AgentSessionTestHelpers.statusParameters wrongRepositoryId agentId started.ReturnValue.Session.SessionId firstWorkItem
                    )

                Assert.That(wrongRepositoryStatus.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Inactive))

                let! wrongRepositoryStop =
                    AgentSessionTestHelpers.stopAsync (
                        AgentSessionTestHelpers.stopParameters
                            wrongRepositoryId
                            agentId
                            started.ReturnValue.Session.SessionId
                            firstWorkItem
                            $"stop-wrong-{Guid.NewGuid():N}"
                    )

                Assert.That(wrongRepositoryStop.ReturnValue.WasIdempotentReplay, Is.True)
                Assert.That(wrongRepositoryStop.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Inactive))

                let! stillActive =
                    AgentSessionTestHelpers.statusAsync (
                        AgentSessionTestHelpers.statusParameters repositoryId agentId started.ReturnValue.Session.SessionId firstWorkItem
                    )

                Assert.That(stillActive.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                let stopOperationId = $"stop-{Guid.NewGuid():N}"

                let! stopped =
                    AgentSessionTestHelpers.stopAsync (
                        AgentSessionTestHelpers.stopParameters repositoryId agentId started.ReturnValue.Session.SessionId firstWorkItem stopOperationId
                    )

                Assert.That(stopped.ReturnValue.WasIdempotentReplay, Is.False)
                Assert.That(stopped.ReturnValue.OperationId, Is.EqualTo(stopOperationId))
                Assert.That(stopped.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Stopped))

                let! duplicateStop =
                    AgentSessionTestHelpers.stopAsync (
                        AgentSessionTestHelpers.stopParameters repositoryId agentId started.ReturnValue.Session.SessionId firstWorkItem stopOperationId
                    )

                Assert.That(duplicateStop.ReturnValue.WasIdempotentReplay, Is.True)
                Assert.That(duplicateStop.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Stopped))

                let! inactiveAfterStop =
                    AgentSessionTestHelpers.statusAsync (
                        AgentSessionTestHelpers.statusParameters repositoryId agentId started.ReturnValue.Session.SessionId firstWorkItem
                    )

                Assert.That(inactiveAfterStop.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Inactive))

                let secondStartOperationId = $"start-{Guid.NewGuid():N}"

                let! replacementStart =
                    AgentSessionTestHelpers.startAsync (AgentSessionTestHelpers.startParameters repositoryId agentId secondWorkItem secondStartOperationId)

                replacementSessionId <- replacementStart.ReturnValue.Session.SessionId

                Assert.That(replacementStart.ReturnValue.WasIdempotentReplay, Is.False)
                Assert.That(replacementStart.ReturnValue.OperationId, Is.EqualTo(secondStartOperationId))
                Assert.That(replacementSessionId, Is.Not.EqualTo(firstSessionId))
                Assert.That(replacementStart.ReturnValue.Session.WorkItemIdOrNumber, Is.EqualTo(secondWorkItem))
                Assert.That(replacementStart.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                let! replacementStopped =
                    AgentSessionTestHelpers.stopAsync (
                        AgentSessionTestHelpers.stopParameters
                            repositoryId
                            agentId
                            replacementStart.ReturnValue.Session.SessionId
                            secondWorkItem
                            $"stop-{Guid.NewGuid():N}"
                    )

                Assert.That(replacementStopped.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Stopped))
            with ex ->
                do! AgentSessionTestHelpers.tryStopAsync repositoryId agentId replacementSessionId secondWorkItem
                do! AgentSessionTestHelpers.tryStopAsync repositoryId agentId firstSessionId firstWorkItem
                return raise ex
        }

/// Owns the Agent Session state carried across the shared Grace.Server restart fixture.
module internal AgentSessionRestartScenario =

    /// Identifies the active session whose process-local state must disappear after restart.
    type Context = { RepositoryId: string; AgentId: string; WorkItemId: string; SessionId: string }

    /// Creates and observes an active Agent Session before the shared Grace.Server restart.
    let prepareAsync () =
        task {
            try
                let repositoryId = repositoryIds[0]
                let agentId = $"agent-{Guid.NewGuid():N}"
                let workItemId = "264"
                let startOperationId = $"start-{Guid.NewGuid():N}"

                let! started = AgentSessionTestHelpers.startAsync (AgentSessionTestHelpers.startParameters repositoryId agentId workItemId startOperationId)

                Assert.That(started.ReturnValue.OperationId, Is.EqualTo(startOperationId))
                Assert.That(started.ReturnValue.Session.SessionId, Is.Not.Empty)
                Assert.That(started.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                let! activeBeforeRestart = AgentSessionTestHelpers.activeAsync (AgentSessionTestHelpers.activeParameters repositoryId agentId workItemId)

                Assert.That(activeBeforeRestart.ReturnValue.Session.SessionId, Is.EqualTo(started.ReturnValue.Session.SessionId))
                Assert.That(activeBeforeRestart.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Active))

                return { RepositoryId = repositoryId; AgentId = agentId; WorkItemId = workItemId; SessionId = started.ReturnValue.Session.SessionId }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart Agent Session preparation failed.", ex))
        }

    /// Confirms the prepared Agent Session is absent after the shared Grace.Server restart.
    let verifyAfterRestartAsync context =
        task {
            // Contract: active agent sessions are process-local coordination state and are intentionally lost on restart.
            let! statusAfterRestart =
                AgentSessionTestHelpers.statusAsync (
                    AgentSessionTestHelpers.statusParameters context.RepositoryId context.AgentId context.SessionId context.WorkItemId
                )

            Assert.That(statusAfterRestart.ReturnValue.Session.SessionId, Is.EqualTo(context.SessionId))
            Assert.That(statusAfterRestart.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Inactive))

            let! activeAfterRestart =
                AgentSessionTestHelpers.activeAsync (AgentSessionTestHelpers.activeParameters context.RepositoryId context.AgentId context.WorkItemId)

            Assert.That(activeAfterRestart.ReturnValue.Session.LifecycleState, Is.EqualTo(AgentSessionLifecycleState.Inactive))

            let! listedAfterRestart =
                AgentSessionTestHelpers.listActiveAsync (AgentSessionTestHelpers.listActiveParameters context.RepositoryId context.AgentId 10)

            Assert.That(
                listedAfterRestart.ReturnValue.Sessions
                |> List.exists (fun session -> session.SessionId = context.SessionId),
                Is.False
            )
        }
