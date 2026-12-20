namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Validation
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
                    [|
                        firstArtifactId.ToString()
                        secondArtifactId.ToString()
                    |]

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
                    ExecutionMode = ValidationExecutionMode.Synchronous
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

            let skipped =
                (deserialize<GraceReturnValue<ValidationResultDto>> body)
                    .ReturnValue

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
