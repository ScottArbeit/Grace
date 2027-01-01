namespace Grace.Server.Tests

open Grace.Server
open Grace.Types.Automation
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Grace.Shared.Parameters.Validation
open Grace.Shared.Validation
open Grace.Shared.Validation.Errors
open Grace.Types.Artifact
open Grace.Types.Validation
open NodaTime
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers validation Artifact Contract behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ValidationArtifactContractTests() =

    /// An omitted list defaults to empty. An explicit null must fail before any Artifact lookup.
    [<Test>]
    member _.ArtifactIdsDistinguishNullFromOmittedAndEmpty() =
        let valid = string (Guid.NewGuid())

        for json, expected in
            [
                "{}", Ok()
                """{"ArtifactIds":[]}""", Ok()
                $"""{{"ArtifactIds":["{valid}"]}}""", Ok()
                """{"ArtifactIds":null}""", Error ValidationResultError.InvalidArtifactId
                """{"ArtifactIds":[null]}""", Error ValidationResultError.InvalidArtifactId
                """{"ArtifactIds":[" "]}""", Error ValidationResultError.InvalidArtifactId
                """{"ArtifactIds":["invalid"]}""", Error ValidationResultError.InvalidArtifactId
                $"""{{"ArtifactIds":["{valid}","{Guid.Empty}"]}}""", Error ValidationResultError.InvalidArtifactId
            ] do
            let parameters = Grace.Shared.Utilities.deserialize<RecordValidationResultParameters> json
            Assert.That(ValidationResult.validateArtifactIds parameters.ArtifactIds, Is.EqualTo(expected), json)

    /// Verifies that artifact Blob Path Matches Contract.
    [<Test>]
    member _.ArtifactBlobPathMatchesContract() =
        let artifactId = Guid.Parse("78a3f80f-6dd4-4a38-b005-5178bc65f9cd")
        let timestamp = Instant.FromUtc(2026, 2, 19, 13, 0)

        let blobPath = Artifact.buildBlobPath timestamp artifactId

        Assert.That(blobPath, Is.EqualTo("grace-artifacts/2026/02/19/13/78a3f80f-6dd4-4a38-b005-5178bc65f9cd"))

    /// Verifies that deterministic Artifact Blob Path Uses By Id Partition.
    [<Test>]
    member _.DeterministicArtifactBlobPathUsesByIdPartition() =
        let artifactId = Guid.Parse("78a3f80f-6dd4-4a38-b005-5178bc65f9cd")

        let blobPath = Artifact.buildDeterministicBlobPath artifactId

        Assert.That(blobPath, Is.EqualTo("grace-artifacts/by-id/78a3f80f-6dd4-4a38-b005-5178bc65f9cd"))

    /// Verifies that deterministic Artifact Id Pins Known Vector.
    [<Test>]
    member _.DeterministicArtifactIdPinsKnownVector() =
        let artifactId = Artifact.createDeterministicArtifactId "promotion-set/validation/output"

        Assert.That(artifactId, Is.EqualTo(Guid.Parse("8b6502e5-4f50-524b-972e-1b932504e39d")))

    /// Verifies that deterministic Artifact Id Normalizes Empty And Whitespace Seeds.
    [<Test>]
    member _.DeterministicArtifactIdNormalizesEmptyAndWhitespaceSeeds() =
        let emptySeedArtifactId = Artifact.createDeterministicArtifactId String.Empty
        let whitespaceSeedArtifactId = Artifact.createDeterministicArtifactId "   "

        Assert.That(whitespaceSeedArtifactId, Is.EqualTo(emptySeedArtifactId))
        Assert.That(emptySeedArtifactId, Is.EqualTo(Guid.Parse("42c4b0e3-fc98-541c-9afb-f4c8996fb924")))

    /// Verifies that deterministic Artifact Id Normalizes Seed Case And Whitespace.
    [<Test>]
    member _.DeterministicArtifactIdNormalizesSeedCaseAndWhitespace() =
        let canonicalArtifactId = Artifact.createDeterministicArtifactId "artifact seed"
        let mixedArtifactId = Artifact.createDeterministicArtifactId " Artifact Seed "

        Assert.That(mixedArtifactId, Is.EqualTo(canonicalArtifactId))
        Assert.That(canonicalArtifactId, Is.EqualTo(Guid.Parse("d01d5ec6-e55b-5591-b80d-f0fcc46d8639")))

    /// Verifies that known Artifact Type Aliases Parse Case Insensitively.
    [<Test>]
    member _.KnownArtifactTypeAliasesParseCaseInsensitively() =
        let cases =
            [
                "agentsummary", ArtifactType.AgentSummary
                "CONFLICTREPORT", ArtifactType.ConflictReport
                "prompt", ArtifactType.Prompt
                "validationoutput", ArtifactType.ValidationOutput
                "reviewnotes", ArtifactType.ReviewNotes
                "other", ArtifactType.Other "Other"
            ]

        cases
        |> List.iter (fun (rawArtifactType, expected) ->
            let parsed = Artifact.parseArtifactType rawArtifactType

            Assert.That(parsed, Is.EqualTo(expected)))

    /// Verifies that unknown Artifact Type Maps To Other.
    [<Test>]
    member _.UnknownArtifactTypeMapsToOther() =
        let parsed = Artifact.parseArtifactType "CustomOutput"

        Assert.That(parsed, Is.EqualTo(ArtifactType.Other "CustomOutput"))

    /// Listing keeps both required and optional definitions on the selected Branch across pages.
    [<Test>]
    member _.ListValidationSetsReturnsOnlyLiveSetsForTheSelectedBranch() =
        task {
            let repositoryId, branchId = Guid.NewGuid(), Guid.NewGuid()
            let required = { Name = "build"; Version = "1"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
            let optional = { required with Name = "lint"; Version = "2"; RequiredForApply = false }

            let first =
                { ValidationSetDto.Default with
                    RepositoryId = repositoryId
                    TargetBranchId = branchId
                    ValidationSetId = Guid.NewGuid()
                    Validations = [ required; optional ]
                }

            let newer = { first with ValidationSetId = Guid.NewGuid(); CreatedAt = Instant.FromUtc(2026, 12, 26, 0, 0); Validations = [ optional ] }
            let deleted = { first with ValidationSetId = Guid.NewGuid(); DeletedAt = Some newer.CreatedAt }
            let other = { first with ValidationSetId = Guid.NewGuid(); TargetBranchId = Guid.NewGuid() }

            /// Use the Repository reader's page fold and ordering with in-memory rows.
            let read (repository: Guid) eligible (correlationId: string) =
                Assert.That(repository, Is.EqualTo(repositoryId))
                Assert.That(correlationId, Is.EqualTo("list"))

                [ [ first; other ]; [ deleted; newer ] ]
                |> List.fold (Grace.Actors.Services.collectValidationSets eligible) []
                |> Grace.Actors.Services.orderValidationSets
                |> Task.FromResult

            let! result = ValidationSet.listForBranch read repositoryId (string branchId) "list"
            Assert.That(result, Is.EqualTo(Ok [ newer; first ]: Result<ValidationSetDto list, ValidationSetError>))

            let! empty = ValidationSet.listForBranch read repositoryId (string (Guid.NewGuid())) "list"
            Assert.That(empty, Is.EqualTo(Ok []: Result<ValidationSetDto list, ValidationSetError>))
        }

    /// An omitted or invalid Branch must fail before the Repository scan starts.
    [<Test>]
    member _.ListValidationSetsRejectsInvalidBranchIdsBeforeReading() =
        task {
            /// A read would incorrectly accept a request without a usable Branch.
            let unexpectedRead _ _ _ = failwith "Unexpected ValidationSet read."

            for raw in [ null; ""; " "; "invalid"; string Guid.Empty ] do
                let! result = ValidationSet.listForBranch unexpectedRead (Guid.NewGuid()) raw "invalid"
                Assert.That(result, Is.EqualTo(Error ValidationSetError.InvalidTargetBranchId: Result<ValidationSetDto list, ValidationSetError>))
        }

    /// A failed page must not look like a successful empty list.
    [<Test>]
    member _.ListValidationSetsPropagatesReadFailure() =
        task {
            /// Simulate a failed continuation in the Repository query.
            let failedRead _ _ _ = Task.FromException<ValidationSetDto list>(TimeoutException())

            try
                let! _ = ValidationSet.listForBranch failedRead (Guid.NewGuid()) (string (Guid.NewGuid())) "timeout"
                Assert.Fail("The failed read returned a list.")
            with :? TimeoutException ->
                ()
        }

    /// Verifies that validation Result Requires Steps Computation Attempt When Promotion Set Scope Is Provided.
    [<Test>]
    member _.ValidationResultRequiresStepsComputationAttemptWhenPromotionSetScopeIsProvided() =
        let parameters = RecordValidationResultParameters()
        parameters.ValidationName <- "unit-tests"
        parameters.ValidationVersion <- "1.0"
        parameters.Status <- "Pass"
        parameters.PromotionSetId <- Guid.NewGuid().ToString()
        parameters.StepsComputationAttempt <- -1

        let firstError =
            ValidationResult.validationsForRecord parameters
            |> Utilities.getFirstError
            |> Async.AwaitTask
            |> Async.RunSynchronously

        Assert.That(firstError, Is.EqualTo(Some ValidationResultError.StepsComputationAttemptRequired))

    /// Verifies that validation Result Accepts Valid Promotion Set Scope.
    [<Test>]
    member _.ValidationResultAcceptsValidPromotionSetScope() =
        let parameters = RecordValidationResultParameters()
        parameters.ValidationName <- "unit-tests"
        parameters.ValidationVersion <- "1.0"
        parameters.Status <- "Pass"
        parameters.PromotionSetId <- Guid.NewGuid().ToString()
        parameters.StepsComputationAttempt <- 2

        let firstError =
            ValidationResult.validationsForRecord parameters
            |> Utilities.getFirstError
            |> Async.AwaitTask
            |> Async.RunSynchronously

        Assert.That(firstError, Is.EqualTo(None))

/// Exercise the same body binding and refusals used before validation set commands reach actors.
[<NonParallelizable>]
type ValidationExecutionTests() =
    /// Both commands must reject the removed mode and tell callers which mode they can send.
    [<TestCase("create")>]
    [<TestCase("update")>]
    member _.RejectSynchronous(command: string) =
        task {
            let bodyType =
                if command = "create" then
                    typeof<CreateValidationSetParameters>
                else
                    typeof<UpdateValidationSetParameters>

            let context = DefaultHttpContext()
            let path = $"/validation-set/{command}"
            context.Request.Path <- PathString path
            context.Request.Method <- "POST"
            context.Items[Grace.Shared.Constants.CorrelationId] <- "validation-mode"
            context.SetEndpoint(Endpoint(null, EndpointMetadataCollection([| box bodyType |]), path))
            let parameters = CreateValidationSetParameters(ValidationSetId = string (Guid.NewGuid()), TargetBranchId = string (Guid.NewGuid()))

            parameters.Rules <-
                [
                    { EventTypes = [ AutomationEventType.PromotionSetCreated ]; BranchNameGlob = "*" }
                ]

            parameters.Validations <-
                [
                    { Name = "build"; Version = "1"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
                ]

            let json = Grace.Shared.Utilities.serialize parameters
            use input = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes json)
            context.Request.Body <- input
            let! accepted = Services.deserializeToType bodyType context
            Assert.That(accepted.IsSome, Is.True, "AsyncCallback must bind")
            let invalid = json.Replace("asyncCallback", "Synchronous", StringComparison.OrdinalIgnoreCase)
            use rejected = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes invalid)
            context.Request.Body <- rejected
            let! parsed = Services.deserializeToType bodyType context
            Assert.That(parsed.IsNone, Is.True, $"{path} accepted Synchronous")
            rejected.Position <- 0L
            use output = new System.IO.MemoryStream()
            context.Response.Body <- output
            use activity = (new System.Diagnostics.Activity("validation")).Start()

            use services =
                ServiceCollection()
                    .AddSingleton<Giraffe.Json.ISerializer>(Giraffe.Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            context.RequestServices <- services
            let key = Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment
            let original = Environment.GetEnvironmentVariable key
            Environment.SetEnvironmentVariable(key, "Local")

            use restoreEnvironment =
                { new IDisposable with
                    member _.Dispose() = Environment.SetEnvironmentVariable(key, original)
                }

            let previous = ApplicationContext.loggerFactory

            try
                ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                let middleware =
                    Middleware.ValidateIdsMiddleware(RequestDelegate(fun _ -> Task.FromException(InvalidOperationException("Unexpected dispatch"))))

                do! middleware.Invoke context
            finally
                ApplicationContext.loggerFactory <- previous

            Assert.That(context.Response.StatusCode, Is.EqualTo 400)
            Assert.That(System.Text.Encoding.UTF8.GetString(output.ToArray()), Does.Contain "AsyncCallback")
        }

    /// A request starts work. Only a matching Pass for this attempt satisfies the requirement.
    [<Test>]
    member _.CallbackRequestsWorkAndWaitsForCurrentPass() =
        task {
            let repository, branch, promotion = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let required = { Name = "build"; Version = "1"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }

            let source =
                AutomationEventEnvelope.Create
                    AutomationEventType.PromotionSetCreated
                    Instant.MinValue
                    "request"
                    (Guid.NewGuid())
                    (Guid.NewGuid())
                    repository
                    (string promotion)
                    "{}"

            let validationSet =
                { ValidationSetDto.Default with
                    RepositoryId = repository
                    ValidationSetId = Guid.NewGuid()
                    TargetBranchId = branch
                    Rules = [ { EventTypes = [ source.EventType ]; BranchNameGlob = "main" } ]
                    Validations = [ required ]
                }

            let events = ResizeArray<AutomationEventEnvelope>()

            /// Apply the same selection to an in-memory page, including a rule for another Branch.
            let read _ eligible _ =
                [
                    validationSet
                    { validationSet with Rules = [ { EventTypes = [ source.EventType ]; BranchNameGlob = "release" } ] }
                ]
                |> List.filter eligible
                |> Task.FromResult

            /// Capture every outgoing event without starting a hub.
            let emit envelope = task { events.Add envelope }
            do! Notification.Subscriber.requestValidations read emit source (repository, branch, "main", Some promotion, Some 2)
            Assert.That(events.Count, Is.EqualTo 1)
            Assert.That(events[0].EventType, Is.EqualTo AutomationEventType.ValidationRequested)
            use payload = System.Text.Json.JsonDocument.Parse(events[0].DataJson)
            let data = payload.RootElement
            Assert.That(data.GetProperty("promotionSetId").GetGuid(), Is.EqualTo promotion)
            Assert.That(data.GetProperty("stepsComputationAttempt").GetInt32(), Is.EqualTo 2)
            Assert.That(data.GetProperty("validationName").GetString(), Is.EqualTo required.Name)
            Assert.That(data.GetProperty("validationVersion").GetString(), Is.EqualTo required.Version)

            let requirements =
                Grace.Actors.Services.collectRequirements branch [] [ validationSet ]
                |> List.map (fun (_, _, validation) -> validation)

            let pending = Grace.Actors.Services.remainingValidations promotion 2 requirements

            let pass =
                { ValidationResultDto.Default with
                    PromotionSetId = Some promotion
                    StepsComputationAttempt = Some 2
                    ValidationName = required.Name
                    ValidationVersion = required.Version
                    Output = { ValidationResultDto.Default.Output with Status = ValidationStatus.Pass }
                }

            Assert.That(pending [], Is.EqualTo [ required ])

            Assert.That(
                pending
                    [
                        { pass with StepsComputationAttempt = Some 1 }
                        { pass with Output = { pass.Output with Status = ValidationStatus.Fail } }
                    ],
                Is.EqualTo [ required ]
            )

            Assert.That(pending [ pass ], Is.Empty)
        }
