namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Validation
open Grace.Types.Automation
open Microsoft.AspNetCore.SignalR.Client
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Groups shared helpers for validation result integration helpers.
module private ValidationResultIntegrationHelpers =
    /// Builds record parameters for route calls.
    let recordParameters repositoryId validationResultId validationSetId promotionSetId promotionSetStepId stepsComputationAttempt artifactIds =
        let parameters = RecordValidationResultParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.ValidationResultId <- validationResultId
        parameters.ValidationSetId <- validationSetId
        parameters.PromotionSetId <- promotionSetId
        parameters.PromotionSetStepId <- promotionSetStepId
        parameters.StepsComputationAttempt <- stepsComputationAttempt
        parameters.ValidationName <- "hosted-proof"
        parameters.ValidationVersion <- "1.0"
        parameters.Status <- "Pass"
        parameters.Summary <- "Hosted validation result route proof."
        parameters.ArtifactIds <- artifactIds
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Posts with correlation to the running test server.
    let postWithCorrelationAsync (route: string) (correlationId: string) parameters =
        let request = new HttpRequestMessage(HttpMethod.Post, route)
        request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
        request.Content <- createJsonContent parameters
        Client.SendAsync(request)

    /// Defines record body behavior for the surrounding tests used by the server integration validation Result Integration scenario.
    let recordBodyAsync correlationId parameters =
        task {
            let! response = postWithCorrelationAsync "/validation-result/record" correlationId parameters
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Defines record bad request contains behavior for the surrounding tests used by the server integration validation Result Integration scenario.
    let recordBadRequestContainsAsync correlationId parameters expectedText =
        task {
            let! response = postWithCorrelationAsync "/validation-result/record" correlationId parameters
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(body, Does.Contain(expectedText))
        }

/// Covers validation result route scenarios.
[<Parallelizable(ParallelScope.Self)>]
type ValidationResultRouteIntegrationTests() =

    /// Checks the persisted output and replay behavior through the actor.
    [<Test>]
    member _.ValidationResultRecordPreservesOutputAndRejectsDuplicateCorrelationReplay() =
        task {
            let repositoryId = repositoryIds[0]
            let validationResultId = Guid.NewGuid().ToString()
            let validationSetId = Guid.NewGuid().ToString()
            let promotionSetId = Guid.NewGuid().ToString()
            let promotionSetStepId = Guid.NewGuid().ToString()
            let firstArtifactId = Guid.NewGuid()
            let secondArtifactId = Guid.NewGuid()
            let correlationId = generateCorrelationId ()

            let parameters =
                ValidationResultIntegrationHelpers.recordParameters
                    repositoryId
                    validationResultId
                    validationSetId
                    promotionSetId
                    promotionSetStepId
                    1
                    [| firstArtifactId.ToString(); secondArtifactId.ToString() |]

            let! recorded = ValidationResultIntegrationHelpers.recordBodyAsync correlationId parameters
            let query = Grace.Actors.Services.validationResultQuery (Guid.Parse repositoryId) (Guid.Parse promotionSetId) 1
            do! ValidationQueryChecks.requireGrainAsync query (Guid.Parse validationResultId)
            let parsed = deserialize<GraceReturnValue<ValidationResultDto>> recorded

            /// Both initial and repeated records carry the artifact metadata.
            let checkProperties (response: GraceReturnValue<ValidationResultDto>) =
                let properties = serialize response.Properties
                Assert.That(properties, Does.Contain(validationResultId))
                Assert.That(properties, Does.Contain(firstArtifactId.ToString()))
                Assert.That(properties, Does.Contain(secondArtifactId.ToString()))

            checkProperties parsed
            let result = parsed.ReturnValue
            let matches = Grace.Actors.Services.matchesValidationResult (Guid.Parse repositoryId) (Guid.Parse promotionSetId) 1
            Assert.That(matches (Guid.Parse validationResultId) result, Is.True)
            Assert.That(result.ValidationResultId, Is.EqualTo(Guid.Parse validationResultId))
            Assert.That(result.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
            Assert.That(result.ValidationSetId, Is.EqualTo(Some(Guid.Parse validationSetId)))
            Assert.That(result.PromotionSetId, Is.EqualTo(Some(Guid.Parse promotionSetId)))
            Assert.That(result.PromotionSetStepId, Is.EqualTo(Some(Guid.Parse promotionSetStepId)))
            Assert.That(result.StepsComputationAttempt, Is.EqualTo(Some 1))
            Assert.That(result.ValidationName, Is.EqualTo(parameters.ValidationName))
            Assert.That(result.ValidationVersion, Is.EqualTo(parameters.ValidationVersion))
            Assert.That(result.Output.Status, Is.EqualTo(ValidationStatus.Pass))
            Assert.That(result.Output.Summary, Is.EqualTo(parameters.Summary))
            Assert.That(result.Output.ArtifactIds, Is.EqualTo([ firstArtifactId; secondArtifactId ]))

            let required: Validation =
                {
                    Name = parameters.ValidationName
                    Version = parameters.ValidationVersion
                    ExecutionMode = ValidationExecutionMode.AsyncCallback
                    RequiredForApply = true
                }

            Assert.That(Grace.Actors.Services.remainingValidations (Guid.Parse promotionSetId) 1 [ required ] [ result ], Is.Empty)

            do!
                ValidationResultIntegrationHelpers.recordBadRequestContainsAsync
                    correlationId
                    parameters
                    "Duplicate correlation ID for ValidationResult command."

            let newCorrelationId = generateCorrelationId ()
            let! replayedWithNewCorrelation = ValidationResultIntegrationHelpers.recordBodyAsync newCorrelationId parameters
            let parsedReplay = deserialize<GraceReturnValue<ValidationResultDto>> replayedWithNewCorrelation
            checkProperties parsedReplay
            Assert.That(parsedReplay.ReturnValue, Is.EqualTo(result))

            parameters.ValidationVersion <- "conflicting-version"

            do!
                ValidationResultIntegrationHelpers.recordBadRequestContainsAsync
                    (generateCorrelationId ())
                    parameters
                    "ValidationResult identity already stores different data."

            let secondId = Guid.NewGuid().ToString()
            let second = ValidationResultIntegrationHelpers.recordParameters repositoryId secondId validationSetId promotionSetId promotionSetStepId 2 [||]
            second.Status <- "Skipped"
            let! body = ValidationResultIntegrationHelpers.recordBodyAsync (generateCorrelationId ()) second

            let skipped = (deserialize<GraceReturnValue<ValidationResultDto>> body).ReturnValue

            Assert.That(skipped.Output.Status, Is.EqualTo(ValidationStatus.Skipped))
            let! host = AspireTestHost.startAsync testUserId

            do!
                AspireTestHost.OrleansClient.withClientAsync host (fun client ->
                    task {
                        let actor = client.GetGrain<Grace.Actors.Interfaces.IValidationResultActor>(Guid.Parse secondId)
                        let! current = actor.Get(generateCorrelationId ())
                        Assert.That(current, Is.EqualTo(Some skipped))
                    }
                    :> Task)

            Assert.That(Grace.Actors.Services.remainingValidations (Guid.Parse promotionSetId) 2 [ required ] [ skipped ], Is.EqualTo([ required ]))
        }

/// Exercise the callback and both manual Apply requests against one isolated Branch.
[<NonParallelizable>]
type RequiredCallbackTests() =
    /// Read all result IDs for the exact attempt that Apply checks.
    let resultIds repository promotion attempt =
        task {
            let! host = AspireTestHost.startAsync testUserId
            use client = AspireTestHost.createCosmosClient host
            let container = client.GetContainer(host.CosmosDatabaseName, host.CosmosContainerName)
            let query = Grace.Actors.Services.validationResultQuery repository promotion attempt
            use iterator = container.GetItemQueryIterator<Grace.Actors.Services.ActorIdValue>(query)
            let ids = ResizeArray<Guid>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for row in page do
                    ids.Add(Guid.Parse row.id)

            return ids.ToArray()
        }

    /// A callback request leaves Apply blocked until the caller reports a Pass for the requested attempt.
    [<Test>]
    member _.ManualApplyWaitsForRequiredCallbackPass() =
        task {
            let repositoryId = repositoryIds[0]
            let repository = Guid.Parse repositoryId
            let! branch, promotion, inputs = EventingIntegrationHelpers.prepareVisiblePromotionSetAsync ()
            let branchId, promotionId = string branch.BranchId, string promotion
            let setId = string (Guid.NewGuid())
            let name = $"required-{Guid.NewGuid():N}"
            let create = ValidationSetIntegrationHelpers.createParameters repositoryId setId branchId name

            create.Rules <-
                [
                    { EventTypes = [ AutomationEventType.PromotionSetStepsUpdated ]; BranchNameGlob = branch.BranchName }
                ]

            let definition = List.exactlyOne create.Validations
            let! _ = ValidationSetIntegrationHelpers.postOkBodyAsync "/validation-set/create" create

            try
                use connection = NotificationHubTestHelpers.createConnection true
                let requested = TaskCompletionSource<AutomationEventEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously)

                use subscription =
                    connection.On<AutomationEventEnvelope>(
                        "NotifyAutomationEvent",
                        Action<AutomationEventEnvelope>(fun envelope ->
                            if
                                envelope.RepositoryId = repository
                                && envelope.EventType = AutomationEventType.ValidationRequested
                                && envelope.ActorId = setId
                            then
                                requested.TrySetResult(envelope) |> ignore)
                    )

                use timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes 2.)
                do! connection.StartAsync(timeout.Token)
                do! connection.InvokeAsync("RegisterRepository", repository, timeout.Token)
                let! _ = PromotionSetIntegrationHelpers.postOkAsync "/promotion-set/update-input-promotions" inputs
                let! envelope = requested.Task.WaitAsync(timeout.Token)
                use payload = System.Text.Json.JsonDocument.Parse(envelope.DataJson)
                let data = payload.RootElement
                let! current = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionId branchId
                let attempt = current.StepsComputationAttempt
                Assert.That(data.GetProperty("promotionSetId").GetGuid(), Is.EqualTo promotion)
                Assert.That(data.GetProperty("stepsComputationAttempt").GetInt32(), Is.EqualTo attempt)
                Assert.That(data.GetProperty("validationName").GetString(), Is.EqualTo name)
                Assert.That(data.GetProperty("validationVersion").GetString(), Is.EqualTo definition.Version)
                let! before = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                let expected = $"Required validations have not passed for StepsComputationAttempt {attempt}: {name}:{definition.Version}."
                let! refusal = PromotionSetIntegrationHelpers.applyBadRequestAsync repositoryId promotionId expected
                Assert.That((deserialize<GraceError> refusal).Error, Is.EqualTo expected)
                let! blocked = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(blocked.LatestPromotion.ReferenceId, Is.EqualTo before.LatestPromotion.ReferenceId)
                let! automatic = resultIds repository promotion attempt
                Assert.That(automatic, Is.Empty, "Requesting validation must not record a result.")

                let resultId = Guid.NewGuid()
                let record = ValidationResultIntegrationHelpers.recordParameters repositoryId (string resultId) setId promotionId String.Empty attempt [||]
                record.ValidationName <- name
                record.ValidationVersion <- definition.Version
                let! body = ValidationResultIntegrationHelpers.recordBodyAsync record.CorrelationId record
                let saved = (deserialize<GraceReturnValue<ValidationResultDto>> body).ReturnValue
                Assert.That(saved.Output.Status, Is.EqualTo ValidationStatus.Pass)
                let! recorded = resultIds repository promotion attempt
                Assert.That(recorded, Is.EqualTo [| resultId |])
                // Recording a Pass must leave the same attempt waiting for a manual Apply.
                let! waiting = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId promotionId branchId
                Assert.That(waiting.Status, Is.EqualTo Grace.Types.PromotionSet.PromotionSetStatus.Ready)
                Assert.That(waiting.StepsComputationAttempt, Is.EqualTo attempt)
                let! unapplied = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(unapplied.LatestPromotion.ReferenceId, Is.EqualTo before.LatestPromotion.ReferenceId)
                let! terminal = EventingIntegrationHelpers.applyVisiblePromotionSetAsync promotion
                let! applied = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(applied.LatestPromotion.ReferenceId, Is.EqualTo terminal)
                Assert.That(terminal, Is.Not.EqualTo before.LatestPromotion.ReferenceId)
            finally
                ValidationSetIntegrationHelpers.deleteAsync repositoryId setId
                |> fun cleanup -> cleanup.GetAwaiter().GetResult() |> ignore
        }
