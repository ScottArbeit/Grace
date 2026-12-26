namespace Grace.Server.Tests

open Grace.Server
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
            let required = { Name = "build"; Version = "1"; ExecutionMode = ValidationExecutionMode.Synchronous; RequiredForApply = true }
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

            for raw in
                [
                    null
                    ""
                    " "
                    "invalid"
                    string Guid.Empty
                ] do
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
            with
            | :? TimeoutException -> ()
        }

    /// Verifies that validation Result Requires Steps Computation Attempt When Promotion Set Scope Is Provided.
    [<Test>]
    member _.ValidationResultRequiresStepsComputationAttemptWhenPromotionSetScopeIsProvided() =
        let parameters = RecordValidationResultParameters()
        parameters.ValidationName <- "quick-scan"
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
        parameters.ValidationName <- "quick-scan"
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
