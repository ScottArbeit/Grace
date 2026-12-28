namespace Grace.Server.Tests

open Grace.Actors.ValidationResult
open Grace.Server
open Grace.Shared.Parameters.Policy
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open Grace.Types.Common
open Grace.Types.Events
open Grace.Types.Validation
open NUnit.Framework
open NodaTime
open System
open System.Collections.Generic

/// Covers policy Validation Derived behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type PolicyValidationDerivedTests() =
    /// Constructs metadata fixtures used by the server unit policy Validation Derived assertions.
    let metadata correlationId timestamp =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    let ownerId = Guid.Parse("11111111-7291-4000-8000-111111111111")
    let organizationId = Guid.Parse("22222222-7291-4000-8000-222222222222")
    let repositoryId = Guid.Parse("33333333-7291-4000-8000-333333333333")
    let createdAt = Instant.FromUtc(2026, 7, 24, 12, 34)

    /// One recorded result, as a caller of the record route would supply it.
    let recordedResult =
        { ValidationResultDto.Default with
            ValidationResultId = Guid.Parse("37322fc3-668f-5584-aa71-8b13c305d81c")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            ValidationName = "unit-tests"
            ValidationVersion = "1.0"
            Output = { Status = ValidationStatus.Pass; Summary = "All unit tests passed."; ArtifactIds = [] }
            OnBehalfOf =
                [
                    UserId Grace.Shared.Constants.GraceSystemUser
                ]
            CreatedAt = createdAt
        }

    /// Verifies that validation Result Rejects Duplicate Correlation Ids.
    [<Test>]
    member _.ValidationResultRejectsDuplicateCorrelationIds() =
        let timestamp = Instant.FromUtc(2025, 3, 1, 0, 0)
        let eventMetadata = metadata "corr-validation" timestamp

        let validationResultEvent: ValidationResultEvent = { Event = ValidationResultEventType.Recorded ValidationResultDto.Default; Metadata = eventMetadata }

        let duplicate = Grace.Actors.ValidationResult.hasDuplicateCorrelationId [ validationResultEvent ] eventMetadata

        let different = Grace.Actors.ValidationResult.hasDuplicateCorrelationId [ validationResultEvent ] { eventMetadata with CorrelationId = "corr-other" }

        Assert.That(duplicate, Is.True)
        Assert.That(different, Is.False)

    /// Verifies correlation replay rejection takes precedence over matching or conflicting deterministic identity data.
    [<Test>]
    member _.ValidationResultRecordAttemptClassifiesCorrelationReplayBeforeIdentityData() =
        let incoming = recordedResult

        let recordedEvent = { Event = ValidationResultEventType.Recorded incoming; Metadata = metadata "persisted-correlation" createdAt }

        let stored = durableRecordForComparison [ recordedEvent ] ValidationResultDto.Default
        let retry = { incoming with CreatedAt = createdAt + Duration.FromSeconds(1L) }
        let conflicting = { retry with ValidationVersion = "conflicting-version" }

        let duplicateMatching = classifyRecordAttempt [ recordedEvent ] stored retry (metadata "persisted-correlation" createdAt)

        let duplicateConflicting = classifyRecordAttempt [ recordedEvent ] stored conflicting (metadata "persisted-correlation" createdAt)

        let freshMatching = classifyRecordAttempt [ recordedEvent ] stored retry (metadata "fresh-matching-correlation" createdAt)

        let freshConflicting = classifyRecordAttempt [ recordedEvent ] stored conflicting (metadata "fresh-conflicting-correlation" createdAt)

        Assert.That(duplicateMatching, Is.EqualTo(ValidationResultRecordDisposition.DuplicateCorrelationReplay))
        Assert.That(duplicateConflicting, Is.EqualTo(ValidationResultRecordDisposition.DuplicateCorrelationReplay))
        Assert.That(freshMatching, Is.EqualTo(ValidationResultRecordDisposition.MatchingResult))
        Assert.That(freshConflicting, Is.EqualTo(ValidationResultRecordDisposition.ConflictingResult))

    /// Verifies sequential duplicate records add one saved result and then converge as a matching replay.
    [<Test>]
    member _.SequentialDuplicateRecordConvergesWithoutSecondEvent() =
        let incoming = recordedResult
        let firstDisposition = classifyRecord ValidationResultDto.Default incoming

        let stored =
            ValidationResultDto.UpdateDto
                {
                    Event = ValidationResultEventType.Recorded incoming
                    Metadata = { metadata "first-record" createdAt with Principal = Grace.Shared.Constants.GraceSystemUser }
                }
                ValidationResultDto.Default

        let retryDisposition = classifyRecord stored incoming

        Assert.That(firstDisposition, Is.EqualTo(ValidationResultRecordDisposition.NewResult))
        Assert.That(shouldApplyRecord firstDisposition, Is.True)
        Assert.That(retryDisposition, Is.EqualTo(ValidationResultRecordDisposition.MatchingResult))
        Assert.That(shouldApplyRecord retryDisposition, Is.False)

    /// Verifies replay comparison uses the original Record rather than projection-added principal metadata.
    [<Test>]
    member _.ValidationResultReplayUsesOriginalPersistedRecord() =
        let incoming = { recordedResult with OnBehalfOf = [] }

        let recordedEvent =
            {
                Event = ValidationResultEventType.Recorded incoming
                Metadata = { metadata "record-with-principal" createdAt with Principal = "projection-principal" }
            }

        let projected = ValidationResultDto.UpdateDto recordedEvent ValidationResultDto.Default
        let stored = durableRecordForComparison [ recordedEvent ] projected

        Assert.That(projected.OnBehalfOf, Is.Not.EqualTo(incoming.OnBehalfOf))
        Assert.That(stored, Is.EqualTo(incoming))
        Assert.That(classifyRecord stored incoming, Is.EqualTo(ValidationResultRecordDisposition.MatchingResult))

    /// Verifies that reusing a ValidationResultId with conflicting data remains rejected.
    [<Test>]
    member _.ConflictingStoredResultIsRejected() =
        let incoming = recordedResult
        let stored = { incoming with ValidationVersion = "conflicting-version"; UpdatedAt = Some createdAt }
        let disposition = classifyRecord stored incoming

        Assert.That(disposition, Is.EqualTo(ValidationResultRecordDisposition.ConflictingResult))
        Assert.That(shouldApplyRecord disposition, Is.False)

    /// Verifies that policy Acknowledge Rejects Missing Snapshot Id.
    [<Test>]
    member _.PolicyAcknowledgeRejectsMissingSnapshotId() =
        let parameters = AcknowledgePolicyParameters(TargetBranchId = Guid.NewGuid().ToString(), PolicySnapshotId = String.Empty)

        let validations = Policy.validateAcknowledgeParameters parameters

        let error =
            validations
            |> getFirstError
            |> Async.AwaitTask
            |> Async.RunSynchronously

        Assert.That(error, Is.EqualTo(Some PolicyError.InvalidPolicySnapshotId))

    /// Verifies that policy Acknowledge Rejects Invalid Branch Id.
    [<Test>]
    member _.PolicyAcknowledgeRejectsInvalidBranchId() =
        let parameters = AcknowledgePolicyParameters(TargetBranchId = "not-a-guid", PolicySnapshotId = "snapshot")

        let validations = Policy.validateAcknowledgeParameters parameters

        let error =
            validations
            |> getFirstError
            |> Async.AwaitTask
            |> Async.RunSynchronously

        Assert.That(error, Is.EqualTo(Some PolicyError.InvalidTargetBranchId))
