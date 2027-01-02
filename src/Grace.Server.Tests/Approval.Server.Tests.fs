namespace Grace.Server.Tests

open Grace.Server
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Webhooks
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Groups shared helpers for approval test helpers.
module private ApprovalTestHelpers =

    /// Builds a deterministic authenticated client for integration setup fixture for the server integration approval assertions.
    let createAuthenticatedClient (userId: string) =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client.DefaultRequestHeaders.Add("x-grace-user-id", userId)
        client

    /// Reads a GraceReturnValue envelope whose CorrelationId must match the correlation ID the server echoed for the request.
    let readEnvelope<'T> (response: HttpResponseMessage) (responseText: string) =
        let envelope = deserialize<GraceReturnValue<'T>> responseText

        let echoedCorrelationId = response.Headers.GetValues(Constants.CorrelationIdHeaderKey) |> Seq.exactlyOne

        Assert.That(envelope.CorrelationId, Is.Not.Empty, responseText)
        Assert.That(envelope.CorrelationId, Is.EqualTo(echoedCorrelationId), responseText)
        envelope.ReturnValue

    /// Reads a GraceReturnValue envelope from a response body and checks its CorrelationId.
    let readEnvelopeAsync<'T> (response: HttpResponseMessage) =
        task {
            let! responseText = response.Content.ReadAsStringAsync()
            return readEnvelope<'T> response responseText
        }

    /// Unwraps a Grace.SDK result and checks the envelope carries the CorrelationId the SDK sent.
    let requireSdkValue<'T> (operation: string) (correlationId: string) (result: GraceResult<'T>) =
        match result with
        | Ok envelope ->
            Assert.That(envelope.CorrelationId, Is.EqualTo(correlationId), operation)
            envelope.ReturnValue
        | Error error -> raise (AssertionException($"{operation} failed through Grace.SDK: {error.Error}"))

    /// Builds a deterministic client with group for integration setup fixture for the server integration approval assertions.
    let createClientWithGroup (userId: string) (groupId: string) =
        let client = createAuthenticatedClient userId
        client.DefaultRequestHeaders.Add("x-grace-groups", groupId)
        client

    /// Builds a deterministic unauthenticated client for integration setup fixture for the server integration approval assertions.
    let createUnauthenticatedClient () =
        let client = new HttpClient()
        client.BaseAddress <- Client.BaseAddress
        client

    let grantRoleAsync
        (client: HttpClient)
        (scopeKind: string)
        (ownerId: string)
        (organizationId: string)
        (repositoryId: string)
        (branchId: string)
        (principalId: string)
        (roleId: string)
        =
        task {
            let parameters = Parameters.Access.GrantRoleParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.PrincipalType <- "User"
            parameters.PrincipalId <- principalId
            parameters.ScopeKind <- scopeKind
            parameters.RoleId <- roleId
            parameters.Source <- "test"
            parameters.CorrelationId <- generateCorrelationId ()

            return! client.PostAsync("/authorize/grant-role", createJsonContent parameters)
        }

    /// Creates a repository and returns its fresh repository and default branch scope identities.
    let createRepositoryScopeAsync () =
        task {
            let repositoryId = $"{Guid.NewGuid()}"
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"ApprovalRepository{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            let returnValue = deserialize<GraceReturnValue<string>> responseText
            let branchId = Common.requireGuidProperty (nameof BranchId) returnValue.Properties[nameof BranchId]
            return repositoryId, $"{branchId}"
        }

    /// Builds create policy parameters for route calls.
    let createPolicyParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Approval.CreateApprovalPolicyParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.Name <- $"policy-{Guid.NewGuid():N}"
        parameters.Subject <- "promotion"
        parameters.RequiredResponder <- "role:ApprovalResponder"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds show policy parameters for route calls.
    let showPolicyParameters (repositoryId: string) (branchId: string) (policyId: string) =
        let parameters = Parameters.Approval.ShowApprovalPolicyParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.ApprovalPolicyId <- policyId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    let policyIdParameters<'T when 'T :> Parameters.Approval.ApprovalPolicyParameters and 'T: (new: unit -> 'T)>
        (repositoryId: string)
        (branchId: string)
        (policyId: string)
        =
        let parameters = new 'T()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.ApprovalPolicyId <- policyId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds update policy parameters for route calls.
    let updatePolicyParameters (repositoryId: string) (branchId: string) (policyId: string) =
        let parameters = createPolicyParameters repositoryId branchId
        parameters.ApprovalPolicyId <- policyId
        parameters.Name <- $"updated-{Guid.NewGuid():N}"
        parameters

    /// Builds list policy parameters for route calls.
    let listPolicyParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Approval.ListApprovalPoliciesParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds list request parameters for route calls.
    let listRequestParameters (repositoryId: string) (branchId: string) =
        let parameters = Parameters.Approval.ListApprovalRequestsParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    let requestParameters<'T when 'T :> Parameters.Approval.ApprovalRequestParameters and 'T: (new: unit -> 'T)>
        (repositoryId: string)
        (branchId: string)
        (requestId: string)
        =
        let parameters = new 'T()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId
        parameters.ApprovalRequestId <- requestId
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds seed generated parameters for route calls.
    let seedGeneratedParameters (repositoryId: string) (branchId: string) (requestId: Guid option) (policyId: Guid) (selector: string) attempt =
        let parameters = Parameters.Approval.SeedGeneratedApprovalRequestParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.TargetBranchId <- branchId

        parameters.ApprovalRequestId <-
            match requestId with
            | Some value -> value.ToString()
            | None -> String.Empty

        parameters.ApprovalPolicyId <- policyId.ToString()
        parameters.ApprovalPolicyVersion <- 1
        parameters.Subject <- "promotion"
        parameters.RequiredResponder <- selector
        parameters.CorrelationId <- generateCorrelationId ()

        match attempt with
        | Some value -> parameters.StepsComputationAttempt <- Nullable value
        | None -> ()

        parameters

    /// Seeds request with attempt for integration test setup.
    let seedRequestWithAttempt (repositoryId: string) (branchId: string) (selector: string) attempt =
        task {
            let parameters = seedGeneratedParameters repositoryId branchId (Some(Guid.NewGuid())) (Guid.NewGuid()) selector attempt

            let! response = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
            let stored = readEnvelope<ApprovalRequest> response responseText
            Assert.That(stored.ApprovalRequestId, Is.Not.EqualTo(Guid.Empty))
            return stored.ApprovalRequestId.ToString()
        }

    /// Seeds request for integration test setup.
    let seedRequest (repositoryId: string) (branchId: string) (selector: string) = seedRequestWithAttempt repositoryId branchId selector None

    /// Builds a deterministic policy for integration setup fixture for the server integration approval assertions.
    let createPolicyAsync (client: HttpClient) repositoryId branchId =
        task {
            let! createResponse = client.PostAsync("/approval/policy/create", createJsonContent (createPolicyParameters repositoryId branchId))

            Assert.That(createResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            return! readEnvelopeAsync<ApprovalPolicy> createResponse
        }

    /// Asserts policy matches scope for integration responses.
    let assertPolicyMatchesScope (repositoryId: string) (branchId: string) (policy: ApprovalPolicy) =
        Assert.That(policy.Class, Is.EqualTo(nameof ApprovalPolicy))
        Assert.That(policy.Scope.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))
        Assert.That(policy.Scope.OrganizationId, Is.EqualTo(Guid.Parse(organizationId)))
        Assert.That(policy.Scope.RepositoryId, Is.EqualTo(Guid.Parse(repositoryId)))
        Assert.That(policy.Scope.TargetBranchId, Is.EqualTo(Guid.Parse(branchId)))
        Assert.That(policy.Subject, Is.EqualTo("promotion"))
        Assert.That(policy.RequiredResponder, Is.EqualTo("role:ApprovalResponder"))

/// Covers approval API scenarios.
[<NonParallelizable>]
type ApprovalApiIntegrationTests() =

    /// An omitted or invalid RepositoryId must fail before a lookup, even with a valid policy ID.
    [<Test>]
    member _.EveryPolicyRouteRequiresRepositoryId() =
        task {
            let get =
                Parameters.Repository.GetRepositoryParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryIds[0],
                    CorrelationId = generateCorrelationId ()
                )

            use! fetched = Client.PostAsync("/repository/get", createJsonContent get)
            Assert.That(fetched.StatusCode, Is.EqualTo HttpStatusCode.OK)
            let! repository = ApprovalTestHelpers.readEnvelopeAsync<Grace.Types.Repository.RepositoryDto> fetched
            Assert.That(repository.RepositoryName, Is.Not.Empty)
            let id = Guid.NewGuid()
            let scope = {| OwnerId = ownerId; OrganizationId = organizationId; ApprovalPolicyId = id |}
            use noRole = ApprovalTestHelpers.createAuthenticatedClient (string (Guid.NewGuid()))
            let unknown = "missing-" + Guid.NewGuid().ToString("N")
            let expected = "RepositoryId is required and must be a non-empty GUID."

            for route in
                [
                    "create"
                    "list"
                    "evaluate"
                    "show"
                    "update"
                    "enable"
                    "disable"
                    "delete"
                ] do
                let path = "/approval/policy/" + route

                for body in
                    [
                        box scope
                        box {| scope with RepositoryId = Guid.Empty |}
                        box {| scope with RepositoryId = "bad" |}
                        box {| scope with RepositoryName = repository.RepositoryName |}
                    ] do
                    use! response = Client.PostAsync(path, createJsonContent body)
                    let! text = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, route)
                    Assert.That((deserialize<GraceError> text).Error, Is.EqualTo expected, route)

                // A caller with no role gets the same error for the fixture Repository and a synthetic unknown name.
                for name in [ repository.RepositoryName; unknown ] do
                    let named = {| scope with RepositoryName = name |}

                    for body in
                        [
                            box named
                            box {| named with RepositoryId = "" |}
                            box {| named with RepositoryId = Guid.Empty |}
                            box {| named with RepositoryId = "bad" |}
                        ] do
                        use! response = noRole.PostAsync(path, createJsonContent body)
                        let! text = response.Content.ReadAsStringAsync()
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, route)
                        Assert.That((deserialize<GraceError> text).Error, Is.EqualTo expected, route)
        }

    /// Verifies the policy lifecycle happy path scenario.
    [<Test>]
    member _.PolicyLifecycleHappyPath() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser

            let! createResponse =
                adminClient.PostAsync("/approval/policy/create", createJsonContent (ApprovalTestHelpers.createPolicyParameters repositoryId branchId))

            Assert.That(createResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! created = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> createResponse
            Assert.That(created.Status, Is.EqualTo(ApprovalPolicyStatus.Disabled))
            ApprovalTestHelpers.assertPolicyMatchesScope repositoryId branchId created
            Assert.That(created.Version, Is.EqualTo(1))
            Assert.That(created.CreatedBy, Is.EqualTo(adminUser))

            let showParameters = ApprovalTestHelpers.showPolicyParameters repositoryId branchId (created.ApprovalPolicyId.ToString())
            let! enableResponse = adminClient.PostAsync("/approval/policy/enable", createJsonContent showParameters)
            Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! showResponse = adminClient.PostAsync("/approval/policy/show", createJsonContent showParameters)
            Assert.That(showResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! enabled = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> showResponse
            ApprovalTestHelpers.assertPolicyMatchesScope repositoryId branchId enabled
            Assert.That(enabled.ApprovalPolicyId, Is.EqualTo(created.ApprovalPolicyId))
            Assert.That(enabled.Status, Is.EqualTo(ApprovalPolicyStatus.Enabled))

            let! evaluateResponse =
                adminClient.PostAsync("/approval/policy/evaluate", createJsonContent (ApprovalTestHelpers.createPolicyParameters repositoryId branchId))

            Assert.That(evaluateResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! evaluated = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy array> evaluateResponse

            Assert.That(evaluated |> Array.map (fun policy -> policy.ApprovalPolicyId), Does.Contain(created.ApprovalPolicyId))

            let evaluatedPolicy =
                evaluated
                |> Array.find (fun policy -> policy.ApprovalPolicyId = created.ApprovalPolicyId)

            Assert.That(evaluatedPolicy.Status, Is.EqualTo(ApprovalPolicyStatus.Enabled))
            ApprovalTestHelpers.assertPolicyMatchesScope repositoryId branchId evaluatedPolicy

            let! listResponse =
                adminClient.PostAsync("/approval/policy/list", createJsonContent (ApprovalTestHelpers.listPolicyParameters repositoryId branchId))

            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! listed = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy array> listResponse

            Assert.That(listed |> Array.map (fun policy -> policy.ApprovalPolicyId), Does.Contain(created.ApprovalPolicyId))

            let! disableResponse = adminClient.PostAsync("/approval/policy/disable", createJsonContent showParameters)
            Assert.That(disableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! disabled = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> disableResponse
            Assert.That(disabled.Status, Is.EqualTo(ApprovalPolicyStatus.Disabled))
            Assert.That(disabled.UpdatedAt.IsSome, Is.True)

            let! deleteResponse = adminClient.PostAsync("/approval/policy/delete", createJsonContent showParameters)
            Assert.That(deleteResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! deleted = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> deleteResponse
            Assert.That(deleted.Status, Is.EqualTo(ApprovalPolicyStatus.Deleted))
        }

    /// Verifies every Grace.SDK ApprovalPolicy method reads the running server's GraceReturnValue envelopes.
    [<Test>]
    member _.SdkRoundTripsApprovalPolicyEnvelopes() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = $"{Guid.NewGuid()}"

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        let createParameters = ApprovalTestHelpers.createPolicyParameters repositoryId branchId
                        let! createResult = Grace.SDK.ApprovalPolicy.Create createParameters
                        let created = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Create" createParameters.CorrelationId createResult
                        Assert.That(created.Name, Is.EqualTo(createParameters.Name))
                        Assert.That(created.Status, Is.EqualTo(ApprovalPolicyStatus.Disabled))
                        Assert.That(created.Version, Is.EqualTo(1))
                        ApprovalTestHelpers.assertPolicyMatchesScope repositoryId branchId created
                        let policyId = created.ApprovalPolicyId.ToString()

                        let listParameters = ApprovalTestHelpers.listPolicyParameters repositoryId branchId
                        let! listResult = Grace.SDK.ApprovalPolicy.List listParameters
                        let listed = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.List" listParameters.CorrelationId listResult

                        Assert.That(listed |> Seq.map (fun policy -> policy.ApprovalPolicyId), Is.EquivalentTo([| created.ApprovalPolicyId |]))

                        let showParameters = ApprovalTestHelpers.showPolicyParameters repositoryId branchId policyId
                        let! showResult = Grace.SDK.ApprovalPolicy.Show showParameters
                        let shown = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Show" showParameters.CorrelationId showResult
                        Assert.That(shown.ApprovalPolicyId, Is.EqualTo(created.ApprovalPolicyId))
                        Assert.That(shown.Name, Is.EqualTo(created.Name))

                        let updateParameters =
                            ApprovalTestHelpers.policyIdParameters<Parameters.Approval.UpdateApprovalPolicyParameters> repositoryId branchId policyId

                        updateParameters.Name <- $"updated-{Guid.NewGuid():N}"
                        updateParameters.Subject <- "promotion"
                        updateParameters.RequiredResponder <- "role:ApprovalResponder"
                        let! updateResult = Grace.SDK.ApprovalPolicy.Update updateParameters
                        let updated = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Update" updateParameters.CorrelationId updateResult
                        Assert.That(updated.ApprovalPolicyId, Is.EqualTo(created.ApprovalPolicyId))
                        Assert.That(updated.Name, Is.EqualTo(updateParameters.Name))
                        Assert.That(updated.Version, Is.EqualTo(2))

                        let enableParameters =
                            ApprovalTestHelpers.policyIdParameters<Parameters.Approval.EnableApprovalPolicyParameters> repositoryId branchId policyId

                        let! enableResult = Grace.SDK.ApprovalPolicy.Enable enableParameters
                        let enabled = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Enable" enableParameters.CorrelationId enableResult
                        Assert.That(enabled.Status, Is.EqualTo(ApprovalPolicyStatus.Enabled))

                        let evaluateParameters =
                            ApprovalTestHelpers.policyIdParameters<Parameters.Approval.EvaluateApprovalPolicyParameters> repositoryId branchId String.Empty

                        evaluateParameters.Subject <- "promotion"
                        let! evaluateResult = Grace.SDK.ApprovalPolicy.Evaluate evaluateParameters
                        let evaluated = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Evaluate" evaluateParameters.CorrelationId evaluateResult

                        Assert.That(evaluated |> Seq.map (fun policy -> policy.ApprovalPolicyId), Is.EquivalentTo([| created.ApprovalPolicyId |]))

                        let disableParameters =
                            ApprovalTestHelpers.policyIdParameters<Parameters.Approval.DisableApprovalPolicyParameters> repositoryId branchId policyId

                        let! disableResult = Grace.SDK.ApprovalPolicy.Disable disableParameters
                        let disabled = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Disable" disableParameters.CorrelationId disableResult
                        Assert.That(disabled.Status, Is.EqualTo(ApprovalPolicyStatus.Disabled))

                        let deleteParameters =
                            ApprovalTestHelpers.policyIdParameters<Parameters.Approval.DeleteApprovalPolicyParameters> repositoryId branchId policyId

                        let! deleteResult = Grace.SDK.ApprovalPolicy.Delete deleteParameters
                        let deleted = ApprovalTestHelpers.requireSdkValue "ApprovalPolicy.Delete" deleteParameters.CorrelationId deleteResult
                        Assert.That(deleted.Status, Is.EqualTo(ApprovalPolicyStatus.Deleted))
                    })
        }

    /// Verifies every Grace.SDK ApprovalRequest method reads the running server's GraceReturnValue envelopes.
    [<Test>]
    member _.SdkRoundTripsApprovalRequestEnvelopes() =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let selector = "role:ApprovalResponder"
            let! approveRequestId = ApprovalTestHelpers.seedRequest repositoryId branchId selector
            let! rejectRequestId = ApprovalTestHelpers.seedRequest repositoryId branchId selector

            do!
                BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        do! BranchServerTestHelpers.configureSdkForServerAsync ()

                        let listParameters = ApprovalTestHelpers.listRequestParameters repositoryId branchId
                        let! listResult = Grace.SDK.ApprovalRequest.List listParameters
                        let listed = ApprovalTestHelpers.requireSdkValue "ApprovalRequest.List" listParameters.CorrelationId listResult

                        Assert.That(
                            listed |> Seq.map (fun request -> request.ApprovalRequestId.ToString()),
                            Is.EquivalentTo([| approveRequestId; rejectRequestId |])
                        )

                        let showParameters =
                            ApprovalTestHelpers.requestParameters<Parameters.Approval.ShowApprovalRequestParameters> repositoryId branchId approveRequestId

                        let! showResult = Grace.SDK.ApprovalRequest.Show showParameters
                        let shown = ApprovalTestHelpers.requireSdkValue "ApprovalRequest.Show" showParameters.CorrelationId showResult
                        Assert.That(shown.ApprovalRequestId.ToString(), Is.EqualTo(approveRequestId))
                        Assert.That(shown.Status, Is.EqualTo(ApprovalRequestStatus.Pending))
                        Assert.That(shown.RequiredResponder, Is.EqualTo(selector))

                        let approveParameters =
                            ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId branchId approveRequestId

                        let! approveResult = Grace.SDK.ApprovalRequest.Approve approveParameters
                        let approved = ApprovalTestHelpers.requireSdkValue "ApprovalRequest.Approve" approveParameters.CorrelationId approveResult
                        Assert.That(approved.ApprovalRequestId.ToString(), Is.EqualTo(approveRequestId))
                        Assert.That(approved.Status, Is.EqualTo(ApprovalRequestStatus.Approved))

                        let rejectParameters =
                            ApprovalTestHelpers.requestParameters<Parameters.Approval.RejectApprovalRequestParameters> repositoryId branchId rejectRequestId

                        let! rejectResult = Grace.SDK.ApprovalRequest.Reject rejectParameters
                        let rejected = ApprovalTestHelpers.requireSdkValue "ApprovalRequest.Reject" rejectParameters.CorrelationId rejectResult
                        Assert.That(rejected.ApprovalRequestId.ToString(), Is.EqualTo(rejectRequestId))
                        Assert.That(rejected.Status, Is.EqualTo(ApprovalRequestStatus.Rejected))

                        let historyParameters =
                            ApprovalTestHelpers.requestParameters<Parameters.Approval.ApprovalRequestHistoryParameters> repositoryId branchId approveRequestId

                        let! historyResult = Grace.SDK.ApprovalRequest.History historyParameters
                        let history = ApprovalTestHelpers.requireSdkValue "ApprovalRequest.History" historyParameters.CorrelationId historyResult

                        Assert.That(
                            history |> Seq.map (fun request -> request.Status),
                            Is.EqualTo([| ApprovalRequestStatus.Pending; ApprovalRequestStatus.Approved |])
                        )
                    })
        }

    /// Verifies the policy create rejects blank required responder scenario.
    [<Test>]
    member _.PolicyCreateRejectsBlankRequiredResponder() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
            let parameters = ApprovalTestHelpers.createPolicyParameters repositoryId branchId
            parameters.RequiredResponder <- "   "

            let! createResponse = adminClient.PostAsync("/approval/policy/create", createJsonContent parameters)
            let! responseText = createResponse.Content.ReadAsStringAsync()

            Assert.That(createResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseText)
            Assert.That(responseText, Does.Contain("RequiredResponder is required."))
        }

    /// Verifies the policy update rejects blank required responder scenario.
    [<Test>]
    member _.PolicyUpdateRejectsBlankRequiredResponder() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let adminUser = $"{Guid.NewGuid()}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
            let! storedPolicy = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId branchId

            let updateParameters = ApprovalTestHelpers.updatePolicyParameters repositoryId branchId (storedPolicy.ApprovalPolicyId.ToString())
            updateParameters.RequiredResponder <- ""

            let! updateResponse = adminClient.PostAsync("/approval/policy/update", createJsonContent updateParameters)
            let! responseText = updateResponse.Content.ReadAsStringAsync()

            Assert.That(updateResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseText)
            Assert.That(responseText, Does.Contain("RequiredResponder is required."))
        }

    /// Verifies the no public approval request create route exists scenario.
    [<Test>]
    member _.NoPublicApprovalRequestCreateRouteExists() =
        task {
            use client = ApprovalTestHelpers.createAuthenticatedClient $"{Guid.NewGuid()}"
            let! response = client.PostAsync("/approval/request/create", createJsonContent (obj ()))
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
        }

    /// Verifies the policy list returns only requested authorized scope scenario.
    [<Test>]
    member _.PolicyListReturnsOnlyRequestedAuthorizedScope() =
        task {
            let repositoryId = repositoryIds[0]
            let allowedBranchId = $"{Guid.NewGuid()}"
            let otherBranchId = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
            let! allowedPolicy = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId allowedBranchId
            let! otherPolicy = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId otherBranchId

            let! listResponse =
                adminClient.PostAsync("/approval/policy/list", createJsonContent (ApprovalTestHelpers.listPolicyParameters repositoryId allowedBranchId))

            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            let! policies = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy array> listResponse

            Assert.That(policies |> Array.map (fun policy -> policy.ApprovalPolicyId), Is.EquivalentTo([| allowedPolicy.ApprovalPolicyId |]))

            Assert.That(
                policies
                |> Array.exists (fun policy -> policy.ApprovalPolicyId = otherPolicy.ApprovalPolicyId),
                Is.False
            )
        }

    /// Verifies the policy stored scope blocks body scope spoofing for show and update scenario.
    [<Test>]
    member _.PolicyStoredScopeBlocksBodyScopeSpoofingForShowAndUpdate() =
        task {
            let repositoryId = repositoryIds[0]
            let allowedBranchId = $"{Guid.NewGuid()}"
            let storedBranchId = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"
            let limitedUser = $"{Guid.NewGuid()}"

            let! grantAdmin = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
            let! storedPolicy = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId storedBranchId

            let! grantLimited = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId allowedBranchId limitedUser "BranchAdmin"

            Assert.That(grantLimited.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use limitedClient = ApprovalTestHelpers.createAuthenticatedClient limitedUser

            let spoofedShow = ApprovalTestHelpers.showPolicyParameters repositoryId allowedBranchId (storedPolicy.ApprovalPolicyId.ToString())

            let! showResponse = limitedClient.PostAsync("/approval/policy/show", createJsonContent spoofedShow)
            Assert.That(showResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))

            let spoofedUpdate = ApprovalTestHelpers.updatePolicyParameters repositoryId allowedBranchId (storedPolicy.ApprovalPolicyId.ToString())

            let! updateResponse = limitedClient.PostAsync("/approval/policy/update", createJsonContent spoofedUpdate)
            Assert.That(updateResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
        }

    /// Verifies the policy update rejects scope change even for stored scope manager scenario.
    [<Test>]
    member _.PolicyUpdateRejectsScopeChangeEvenForStoredScopeManager() =
        task {
            let repositoryId = repositoryIds[0]
            let storedBranchId = repositoryDefaultBranchIds[0]
            let otherBranchId = $"{Guid.NewGuid()}"
            let adminUser = $"{Guid.NewGuid()}"

            let! grantAdmin = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"
            Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
            let! storedPolicy = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId storedBranchId

            let movedUpdate = ApprovalTestHelpers.updatePolicyParameters repositoryId otherBranchId (storedPolicy.ApprovalPolicyId.ToString())

            let! updateResponse = adminClient.PostAsync("/approval/policy/update", createJsonContent movedUpdate)
            Assert.That(updateResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the request list returns only requested authorized scope scenario.
    [<Test>]
    member _.RequestListReturnsOnlyRequestedAuthorizedScope() =
        task {
            let repositoryId = repositoryIds[0]
            let allowedBranchId = $"{Guid.NewGuid()}"
            let otherBranchId = $"{Guid.NewGuid()}"
            let userId = $"{Guid.NewGuid()}"
            let! allowedRequestId = ApprovalTestHelpers.seedRequest repositoryId allowedBranchId $"user:{userId}"
            let! otherRequestId = ApprovalTestHelpers.seedRequest repositoryId otherBranchId $"user:{Guid.NewGuid()}"

            let! grantReader =
                ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId allowedBranchId userId "BranchApprovalResponder"

            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId

            let! listResponse =
                client.PostAsync("/approval/request/list", createJsonContent (ApprovalTestHelpers.listRequestParameters repositoryId allowedBranchId))

            let! listResponseText = listResponse.Content.ReadAsStringAsync()
            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listResponseText)

            let requests = ApprovalTestHelpers.readEnvelope<ApprovalRequest array> listResponse listResponseText

            Assert.That(requests |> Array.map (fun request -> request.ApprovalRequestId.ToString()), Is.EquivalentTo([| allowedRequestId |]))

            Assert.That(
                requests
                |> Array.exists (fun request -> request.ApprovalRequestId.ToString() = otherRequestId),
                Is.False
            )
        }

    /// Verifies the repeated generated create without stable request ID returns existing request for same attempt scenario.
    [<Test>]
    member _.RepeatedGeneratedCreateWithoutStableRequestIdReturnsExistingRequestForSameAttempt() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = $"{Guid.NewGuid()}"
            let policyId = Guid.NewGuid()
            let userId = $"{Guid.NewGuid()}"
            let parameters = ApprovalTestHelpers.seedGeneratedParameters repositoryId branchId None policyId "role:ApprovalResponder" (Some 5)

            let! firstResponse = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent parameters)
            let! firstText = firstResponse.Content.ReadAsStringAsync()
            Assert.That(firstResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstText)
            let first = ApprovalTestHelpers.readEnvelope<ApprovalRequest> firstResponse firstText

            parameters.CorrelationId <- generateCorrelationId ()
            let! retryResponse = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent parameters)
            let! retryText = retryResponse.Content.ReadAsStringAsync()
            Assert.That(retryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), retryText)
            let retry = ApprovalTestHelpers.readEnvelope<ApprovalRequest> retryResponse retryText

            Assert.That(retry.ApprovalRequestId, Is.EqualTo(first.ApprovalRequestId))

            let staleAttemptParameters = ApprovalTestHelpers.seedGeneratedParameters repositoryId branchId None policyId "role:ApprovalResponder" (Some 6)
            let! staleAttemptResponse = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent staleAttemptParameters)
            let! staleAttemptText = staleAttemptResponse.Content.ReadAsStringAsync()
            Assert.That(staleAttemptResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), staleAttemptText)
            let staleAttempt = ApprovalTestHelpers.readEnvelope<ApprovalRequest> staleAttemptResponse staleAttemptText

            Assert.That(staleAttempt.ApprovalRequestId, Is.Not.EqualTo(first.ApprovalRequestId))

            let! grantReader = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId userId "BranchApprovalResponder"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let listParameters = ApprovalTestHelpers.listRequestParameters repositoryId branchId
            let! listResponse = client.PostAsync("/approval/request/list", createJsonContent listParameters)
            let! listText = listResponse.Content.ReadAsStringAsync()
            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listText)
            let requests = ApprovalTestHelpers.readEnvelope<ApprovalRequest array> listResponse listText

            let attemptFiveRequests =
                requests
                |> Array.filter (fun request ->
                    request.ApprovalPolicyId = policyId
                    && request.Subject = "promotion"
                    && request.Scope.StepsComputationAttempt = Some 5)

            Assert.That(attemptFiveRequests, Has.Length.EqualTo(1))
            Assert.That(attemptFiveRequests[0].ApprovalRequestId, Is.EqualTo(first.ApprovalRequestId))
        }

    /// Verifies the concurrent generated create without stable request ID converges on one request for same logical key scenario.
    [<Test>]
    member _.ConcurrentGeneratedCreateWithoutStableRequestIdConvergesOnOneRequestForSameLogicalKey() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = $"{Guid.NewGuid()}"
            let policyId = Guid.NewGuid()
            let userId = $"{Guid.NewGuid()}"
            let selector = "role:ApprovalResponder"
            let attempt = Some 12

            /// Builds a deterministic one for integration setup fixture for the server integration approval assertions.
            let createOne _ =
                task {
                    let parameters = ApprovalTestHelpers.seedGeneratedParameters repositoryId branchId None policyId selector attempt
                    let! response = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent parameters)
                    let! text = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text)
                    return ApprovalTestHelpers.readEnvelope<ApprovalRequest> response text
                }

            let! created = [| 1..8 |] |> Array.map createOne |> Task.WhenAll

            let requestIds =
                created
                |> Array.map (fun request -> request.ApprovalRequestId)
                |> Array.distinct

            Assert.That(requestIds, Has.Length.EqualTo(1))
            Assert.That(requestIds[0], Is.Not.EqualTo(Guid.Empty))

            let nextAttemptParameters = ApprovalTestHelpers.seedGeneratedParameters repositoryId branchId None policyId selector (Some 13)
            let! nextAttemptResponse = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent nextAttemptParameters)
            let! nextAttemptText = nextAttemptResponse.Content.ReadAsStringAsync()
            Assert.That(nextAttemptResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), nextAttemptText)
            let nextAttempt = ApprovalTestHelpers.readEnvelope<ApprovalRequest> nextAttemptResponse nextAttemptText

            Assert.That(nextAttempt.ApprovalRequestId, Is.Not.EqualTo(requestIds[0]))

            let! grantReader = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId userId "BranchApprovalResponder"
            Assert.That(grantReader.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let listParameters = ApprovalTestHelpers.listRequestParameters repositoryId branchId
            let! listResponse = client.PostAsync("/approval/request/list", createJsonContent listParameters)
            let! listText = listResponse.Content.ReadAsStringAsync()
            Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listText)
            let requests = ApprovalTestHelpers.readEnvelope<ApprovalRequest array> listResponse listText

            let matchingRequests =
                requests
                |> Array.filter (fun request ->
                    request.ApprovalPolicyId = policyId
                    && request.Subject = "promotion"
                    && request.RequiredResponder = selector
                    && request.Scope.StepsComputationAttempt = attempt)

            Assert.That(matchingRequests, Has.Length.EqualTo(1))
            Assert.That(matchingRequests[0].ApprovalRequestId, Is.EqualTo(requestIds[0]))
        }

    /// Verifies the response rejects missing respond permission even when selector matches scenario.
    [<Test>]
    member _.ResponseRejectsMissingRespondPermissionEvenWhenSelectorMatches() =
        task {
            let repositoryId = repositoryIds[0]
            let branchId = repositoryDefaultBranchIds[0]
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId $"user:{userId}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" userId "RepositoryReader"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId branchId requestId
            let! response = client.PostAsync("/approval/request/approve", createJsonContent parameters)

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden))
        }

    /// Verifies the response rejects responder role caller when selector does not match scenario.
    [<Test>]
    member _.ResponseRejectsResponderRoleCallerWhenSelectorDoesNotMatch() =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId "group:release-managers"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId userId "BranchApprovalResponder"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.RejectApprovalRequestParameters> repositoryId branchId requestId
            let! response = client.PostAsync("/approval/request/reject", createJsonContent parameters)

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
        }

    /// Verifies the response accepts approval responder role selectors scenario.
    [<TestCase("role:BranchApprovalResponder", "branch", "BranchApprovalResponder", true)>]
    [<TestCase("role:RepositoryApprovalResponder", "repo", "RepositoryApprovalResponder", false)>]
    [<TestCase("role:ApprovalResponder", "branch", "BranchApprovalResponder", true)>]
    member _.ResponseAcceptsApprovalResponderRoleSelectors(selector: string, scopeKind: string, roleId: string, grantAtBranch: bool) =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId selector

            let grantBranchId = if grantAtBranch then branchId else ""
            let! grant = ApprovalTestHelpers.grantRoleAsync Client scopeKind ownerId organizationId repositoryId grantBranchId userId roleId
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId branchId requestId
            let! response = client.PostAsync("/approval/request/approve", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), responseText)
        }

    /// Verifies the response rejects mismatched split approval responder role selectors scenario.
    [<TestCase("role:RepositoryApprovalResponder", "branch", "BranchApprovalResponder")>]
    [<TestCase("role:BranchApprovalResponder", "repo", "RepositoryApprovalResponder")>]
    member _.ResponseRejectsMismatchedSplitApprovalResponderRoleSelectors(selector: string, scopeKind: string, roleId: string) =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId selector

            let grantBranchId =
                if scopeKind.Equals("branch", StringComparison.OrdinalIgnoreCase) then
                    branchId
                else
                    ""

            let! grant = ApprovalTestHelpers.grantRoleAsync Client scopeKind ownerId organizationId repositoryId grantBranchId userId roleId
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId branchId requestId
            let! response = client.PostAsync("/approval/request/approve", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), responseText)
        }

    /// Verifies the body supplied scope escalation does not bypass stored scope scenario.
    [<Test>]
    member _.BodySuppliedScopeEscalationDoesNotBypassStoredScope() =
        task {
            let! repositoryId, allowedBranchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let storedBranchId = $"{Guid.NewGuid()}"
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId storedBranchId $"user:{userId}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId allowedBranchId userId "BranchApprovalResponder"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApproveApprovalRequestParameters> repositoryId allowedBranchId requestId
            let! response = client.PostAsync("/approval/request/approve", createJsonContent parameters)
            let! responseText = response.Content.ReadAsStringAsync()

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), responseText)
        }

    /// Verifies the duplicate response is idempotent after terminal decision scenario.
    [<Test>]
    member _.DuplicateResponseIsIdempotentAfterTerminalDecision() =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId $"user:{userId}"

            let! grant = ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId userId "BranchApprovalResponder"
            Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let parameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.RejectApprovalRequestParameters> repositoryId branchId requestId
            let! first = client.PostAsync("/approval/request/reject", createJsonContent parameters)
            let! firstText = first.Content.ReadAsStringAsync()
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), firstText)

            let! duplicate = client.PostAsync("/approval/request/reject", createJsonContent parameters)
            Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.OK))
        }

    /// Verifies the request history returns actor backed events from stored repository partition scenario.
    [<Test>]
    member _.RequestHistoryReturnsActorBackedEventsFromStoredRepositoryPartition() =
        task {
            let! repositoryId, branchId = ApprovalTestHelpers.createRepositoryScopeAsync ()
            let userId = $"{Guid.NewGuid()}"
            let! requestId = ApprovalTestHelpers.seedRequest repositoryId branchId $"user:{userId}"

            let! grantResponder =
                ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId userId "BranchApprovalResponder"

            Assert.That(grantResponder.StatusCode, Is.EqualTo(HttpStatusCode.OK))

            use client = ApprovalTestHelpers.createAuthenticatedClient userId
            let rejectParameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.RejectApprovalRequestParameters> repositoryId branchId requestId
            rejectParameters.ClientDecisionId <- $"{Guid.NewGuid():N}"

            let! rejectResponse = client.PostAsync("/approval/request/reject", createJsonContent rejectParameters)
            let! rejectText = rejectResponse.Content.ReadAsStringAsync()
            Assert.That(rejectResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), rejectText)

            let historyParameters = ApprovalTestHelpers.requestParameters<Parameters.Approval.ApprovalRequestHistoryParameters> repositoryId branchId requestId
            let! historyResponse = client.PostAsync("/approval/request/history", createJsonContent historyParameters)
            let! historyText = historyResponse.Content.ReadAsStringAsync()
            Assert.That(historyResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), historyText)
            let history = ApprovalTestHelpers.readEnvelope<ApprovalRequest array> historyResponse historyText

            Assert.That(history, Has.Length.EqualTo(2))
            Assert.That(history[0].ApprovalRequestId.ToString(), Is.EqualTo(requestId))
            Assert.That(history[0].Status, Is.EqualTo(ApprovalRequestStatus.Pending))
            Assert.That(history[1].Status, Is.EqualTo(ApprovalRequestStatus.Rejected))
            Assert.That(history[1].Decision.IsSome, Is.True)
        }

/// Owns Approval state carried across the shared Grace.Server restart fixture.
module internal ApprovalRestartScenario =

    /// Identifies the policies and request prepared before restart.
    type Context = { RepositoryId: string; BranchId: string; AdminUser: string; Policies: ApprovalPolicy array; PromotionSetId: Guid; ApprovalRequestId: Guid }

    /// Creates and observes an Approval policy and generated request before the shared Grace.Server restart.
    let prepareAsync branchId promotionSetId =
        task {
            try
                let repositoryId = repositoryIds[0]

                let adminUser = $"{Guid.NewGuid()}"

                let! grantAdmin = ApprovalTestHelpers.grantRoleAsync Client "repo" ownerId organizationId repositoryId "" adminUser "RepositoryAdmin"

                Assert.That(grantAdmin.StatusCode, Is.EqualTo(HttpStatusCode.OK))

                let! grantResponder =
                    ApprovalTestHelpers.grantRoleAsync Client "branch" ownerId organizationId repositoryId branchId adminUser "BranchApprovalResponder"

                Assert.That(grantResponder.StatusCode, Is.EqualTo(HttpStatusCode.OK))

                use adminClient = ApprovalTestHelpers.createAuthenticatedClient adminUser
                let! created = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId branchId
                let showParameters = ApprovalTestHelpers.showPolicyParameters repositoryId branchId (created.ApprovalPolicyId.ToString())
                let! enableResponse = adminClient.PostAsync("/approval/policy/enable", createJsonContent showParameters)
                Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))

                let! enabled = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> enableResponse

                let change route (policy: ApprovalPolicy) =
                    task {
                        let parameters = ApprovalTestHelpers.showPolicyParameters repositoryId branchId (string policy.ApprovalPolicyId)
                        use! response = adminClient.PostAsync("/approval/policy/" + route, createJsonContent parameters)
                        Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK)
                        return! ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> response
                    }

                let! second = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId branchId
                let! active = change "enable" second
                let! disabled = change "disable" active
                let! third = ApprovalTestHelpers.createPolicyAsync adminClient repositoryId branchId
                let! deleted = change "delete" third
                Assert.That(enabled.Status, Is.EqualTo ApprovalPolicyStatus.Enabled)
                Assert.That(disabled.Status, Is.EqualTo ApprovalPolicyStatus.Disabled)
                Assert.That(deleted.Status, Is.EqualTo ApprovalPolicyStatus.Deleted)

                let seedParameters =
                    ApprovalTestHelpers.seedGeneratedParameters
                        repositoryId
                        branchId
                        (Some(Guid.NewGuid()))
                        created.ApprovalPolicyId
                        $"user:{adminUser}"
                        (Some 264)

                let! seedResponse = Client.PostAsync("/approval/request/_seedGenerated", createJsonContent seedParameters)
                let! seedText = seedResponse.Content.ReadAsStringAsync()
                Assert.That(seedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), seedText)
                let seededRequest = ApprovalTestHelpers.readEnvelope<ApprovalRequest> seedResponse seedText

                let! beforeRestartPolicies =
                    adminClient.PostAsync("/approval/policy/evaluate", createJsonContent (ApprovalTestHelpers.createPolicyParameters repositoryId branchId))

                Assert.That(beforeRestartPolicies.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                let! policiesBeforeRestart = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy array> beforeRestartPolicies

                Assert.That(policiesBeforeRestart |> Array.map (fun policy -> policy.ApprovalPolicyId), Does.Contain(created.ApprovalPolicyId))

                return
                    {
                        RepositoryId = repositoryId
                        BranchId = branchId
                        AdminUser = adminUser
                        Policies = [| enabled; disabled; deleted |]
                        PromotionSetId = promotionSetId
                        ApprovalRequestId = seededRequest.ApprovalRequestId
                    }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart Approval preparation failed.", ex))
        }

    /// Checks saved policy settings and manual Apply after a server restart.
    let verifyAfterRestartAsync (context: Context) =
        task {
            use adminClient = ApprovalTestHelpers.createAuthenticatedClient context.AdminUser

            for policy in context.Policies do
                let parameters = ApprovalTestHelpers.showPolicyParameters context.RepositoryId context.BranchId (string policy.ApprovalPolicyId)
                use! response = adminClient.PostAsync("/approval/policy/show", createJsonContent parameters)
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK)
                let! saved = ApprovalTestHelpers.readEnvelopeAsync<ApprovalPolicy> response
                Assert.That(saved, Is.EqualTo policy)

            let apply = Parameters.PromotionSet.ApplyPromotionSetParameters()
            apply.OwnerId <- ownerId
            apply.OrganizationId <- organizationId
            apply.RepositoryId <- context.RepositoryId
            apply.PromotionSetId <- string context.PromotionSetId
            apply.CorrelationId <- generateCorrelationId ()
            use! refusal = Client.PostAsync("/promotion-set/apply", createJsonContent apply)
            let! body = refusal.Content.ReadAsStringAsync()
            Assert.That(refusal.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, body)
            Assert.That((deserialize<GraceError> body).Error, Is.EqualTo "Approval is required before apply can continue.")

            let! listPoliciesAfterRestart =
                adminClient.PostAsync(
                    "/approval/policy/list",
                    createJsonContent (ApprovalTestHelpers.listPolicyParameters context.RepositoryId context.BranchId)
                )

            let! listPoliciesAfterRestartText = listPoliciesAfterRestart.Content.ReadAsStringAsync()
            Assert.That(listPoliciesAfterRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK), listPoliciesAfterRestartText)
            let policiesAfterRestart = ApprovalTestHelpers.readEnvelope<ApprovalPolicy array> listPoliciesAfterRestart listPoliciesAfterRestartText

            Assert.That(
                policiesAfterRestart
                |> Array.exists (fun policy -> policy.ApprovalPolicyId = context.Policies[0].ApprovalPolicyId),
                Is.True
            )

            let! evaluateAfterRestart =
                adminClient.PostAsync(
                    "/approval/policy/evaluate",
                    createJsonContent (ApprovalTestHelpers.createPolicyParameters context.RepositoryId context.BranchId)
                )

            let! evaluateAfterRestartText = evaluateAfterRestart.Content.ReadAsStringAsync()
            Assert.That(evaluateAfterRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK), evaluateAfterRestartText)
            let evaluatedAfterRestart = ApprovalTestHelpers.readEnvelope<ApprovalPolicy array> evaluateAfterRestart evaluateAfterRestartText

            Assert.That(
                evaluatedAfterRestart
                |> Array.exists (fun policy -> policy.ApprovalPolicyId = context.Policies[0].ApprovalPolicyId),
                Is.True
            )

            let! listRequestsAfterRestart =
                adminClient.PostAsync(
                    "/approval/request/list",
                    createJsonContent (ApprovalTestHelpers.listRequestParameters context.RepositoryId context.BranchId)
                )

            let! listRequestsAfterRestartText = listRequestsAfterRestart.Content.ReadAsStringAsync()
            Assert.That(listRequestsAfterRestart.StatusCode, Is.EqualTo(HttpStatusCode.OK), listRequestsAfterRestartText)
            let requestsAfterRestart = ApprovalTestHelpers.readEnvelope<ApprovalRequest array> listRequestsAfterRestart listRequestsAfterRestartText

            Assert.That(requestsAfterRestart |> Array.map (fun request -> request.ApprovalRequestId), Does.Contain(context.ApprovalRequestId))
        }
