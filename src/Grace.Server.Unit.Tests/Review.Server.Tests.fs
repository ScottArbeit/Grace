namespace Grace.Server.Tests

open FsUnit
open Grace.Server
open Grace.Types.Common
open Grace.Types.Queue
open Grace.Types.Review
open Grace.Shared.Parameters.Review
open Grace.Types.PromotionSet
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Covers review Projection behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ReviewProjectionTests() =
    /// Constructs metadata fixtures used by the server unit review projection assertions.
    let createMetadata correlationId =
        {
            Timestamp = Instant.FromUtc(2026, 7, 9, 0, 0)
            CorrelationId = correlationId
            Principal = "reviewer"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// Constructs parameters fixtures used by the server unit review assertions.
    let createParameters (candidateId: string) =
        let parameters = ResolveCandidateIdentityParameters(CandidateId = candidateId)
        parameters.OwnerId <- Guid.NewGuid().ToString()
        parameters.OrganizationId <- Guid.NewGuid().ToString()
        parameters.RepositoryId <- Guid.NewGuid().ToString()
        parameters.CorrelationId <- Guid.NewGuid().ToString()
        parameters

    /// Builds the report for a computed PromotionSet from in-memory queue, notes, and checkpoint state.
    let buildReport queueState reviewNotes checkpoints =
        let promotionSetId = Guid.Parse("33333333-3333-3333-3333-333333333333")

        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = promotionSetId
                TargetBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
                Status = PromotionSetStatus.Ready
                StepsComputationStatus = StepsComputationStatus.Computed
            }

        let identity = CandidateIdentityProjection()
        identity.CandidateId <- promotionSetId.ToString()
        identity.PromotionSetId <- promotionSetId.ToString()
        identity.IdentityMode <- CandidateIdentityModes.DirectPromotionSetProjection

        let queue = { PromotionQueue.Default with State = queueState }
        let snapshot = Review.buildCandidateProjectionSnapshot identity promotionSet (Some queue) reviewNotes
        Review.buildReviewReport identity promotionSet snapshot reviewNotes checkpoints

    /// Finds one section of a report.
    let findSection sectionName (report: ReviewModels.ReviewReportResult) =
        report.Sections
        |> List.find (fun section -> section.Section = sectionName)

    /// Reads the values of one entry in the blocking section.
    let blockingValues key report =
        (findSection ReviewModels.ReviewReportSections.BlockingReasonsAndNextActions report)
            .Entries
        |> List.find (fun entry -> entry.Key = key)
        |> fun entry -> entry.Values

    /// The lookup limits every report explains in its work-item section.
    let workItemDiagnostics =
        [
            "Work item reverse lookup is not available for candidate projections."
            "Artifact summary is unavailable without authoritative work-item links."
        ]

    /// Verifies that resolve Candidate Identity Projection With Uses Direct Promotion Set Projection.
    [<Test>]
    member _.ResolveCandidateIdentityProjectionWithUsesDirectPromotionSetProjection() =
        let candidateId = Guid.NewGuid()
        let parameters = createParameters $"  {candidateId.ToString().ToUpperInvariant()}  "

        /// Resolves promotion Set through the same path exercised by the server unit review scenario.
        let resolvePromotionSet (promotionSetId: Guid) : Task<Grace.Types.PromotionSet.PromotionSetDto option> =
            task {
                let promotionSet = { PromotionSetDto.Default with PromotionSetId = promotionSetId }
                return Option.Some promotionSet
            }

        let resultTask = Review.resolveCandidateIdentityProjectionWith resolvePromotionSet parameters
        let result = resultTask.GetAwaiter().GetResult()

        match result with
        | Error error -> Assert.Fail($"Expected projection resolution to succeed, but received error: {error.Error}")
        | Ok projection ->
            Assert.That(projection.Identity.CandidateId, Is.EqualTo(candidateId.ToString()))
            Assert.That(projection.Identity.PromotionSetId, Is.EqualTo(candidateId.ToString()))
            Assert.That(projection.Identity.IdentityMode, Is.EqualTo(CandidateIdentityModes.DirectPromotionSetProjection))
            Assert.That(projection.Identity.Scope.OwnerId, Is.EqualTo(parameters.OwnerId))
            Assert.That(projection.Identity.Scope.OrganizationId, Is.EqualTo(parameters.OrganizationId))
            Assert.That(projection.Identity.Scope.RepositoryId, Is.EqualTo(parameters.RepositoryId))
            Assert.That(projection.SourceStates.Length, Is.EqualTo(1))
            Assert.That(projection.SourceStates[0].Section, Is.EqualTo("identity"))
            Assert.That(projection.SourceStates[0].SourceState, Is.EqualTo(ProjectionSourceStates.Authoritative))

    /// Verifies that resolve Candidate Identity Projection With Rejects Invalid Candidate Id Without Lookup.
    [<Test>]
    member _.ResolveCandidateIdentityProjectionWithRejectsInvalidCandidateIdWithoutLookup() =
        let parameters = createParameters "  not-a-guid  "
        let mutable resolveCalls = 0

        /// Resolves promotion Set through the same path exercised by the server unit review scenario.
        let resolvePromotionSet (_: Guid) : Task<Grace.Types.PromotionSet.PromotionSetDto option> =
            task {
                resolveCalls <- resolveCalls + 1
                return Option.None
            }

        let resultTask = Review.resolveCandidateIdentityProjectionWith resolvePromotionSet parameters
        let result = resultTask.GetAwaiter().GetResult()

        match result with
        | Ok _ -> Assert.Fail("Expected invalid candidate id to return an error.")
        | Error error ->
            Assert.That(resolveCalls, Is.EqualTo(0))
            Assert.That(error.Error, Is.EqualTo("CandidateId must be a valid non-empty Guid."))
            Assert.That(error.CorrelationId, Is.EqualTo(parameters.CorrelationId))
            Assert.That(error.Properties.ContainsKey("NormalizedCandidateId"), Is.True)
            Assert.That(error.Properties["NormalizedCandidateId"], Is.EqualTo("not-a-guid"))

    /// Verifies that resolve Candidate Identity Projection With Returns Deterministic Not Found Error.
    [<Test>]
    member _.ResolveCandidateIdentityProjectionWithReturnsDeterministicNotFoundError() =
        let candidateId = Guid.NewGuid()
        let parameters = createParameters (candidateId.ToString())

        let resolvePromotionSet (_: Guid) : Task<Grace.Types.PromotionSet.PromotionSetDto option> = task { return Option.None }

        let resultTask = Review.resolveCandidateIdentityProjectionWith resolvePromotionSet parameters
        let result = resultTask.GetAwaiter().GetResult()

        match result with
        | Ok _ -> Assert.Fail("Expected missing candidate projection to return an error.")
        | Error error ->
            Assert.That(error.Error, Is.EqualTo($"Candidate '{candidateId}' was not found in repository scope."))
            Assert.That(error.CorrelationId, Is.EqualTo(parameters.CorrelationId))
            Assert.That(error.Properties.ContainsKey("RepositoryId"), Is.True)
            Assert.That(error.Properties["RepositoryId"], Is.EqualTo(parameters.RepositoryId))
            Assert.That(error.Properties["NormalizedCandidateId"], Is.EqualTo(candidateId.ToString()))

    /// Verifies that hidden candidate PromotionSets use the same projection error as missing candidates.
    [<Test>]
    member _.ResolveCandidateIdentityProjectionWithTreatsHiddenPromotionSetAsMissing() =
        let candidateId = Guid.NewGuid()
        let parameters = createParameters (candidateId.ToString())
        let mutable backendWasAskedForCandidate = false

        let resolvePromotionSet (promotionSetId: Guid) : Task<Grace.Types.PromotionSet.PromotionSetDto option> =
            task {
                backendWasAskedForCandidate <- promotionSetId = candidateId
                return Option.None
            }

        let resultTask = Review.resolveCandidateIdentityProjectionWith resolvePromotionSet parameters
        let result = resultTask.GetAwaiter().GetResult()

        match result with
        | Ok _ -> Assert.Fail("Expected hidden candidate projection to return the missing-equivalent error.")
        | Error error ->
            Assert.That(backendWasAskedForCandidate, Is.True)
            Assert.That(error.Error, Is.EqualTo($"Candidate '{candidateId}' was not found in repository scope."))
            Assert.That(error.Properties["NormalizedCandidateId"], Is.EqualTo(candidateId.ToString()))

    /// Verifies that derive Candidate Required Actions Returns Ordered Deterministic Actions.
    [<Test>]
    member _.DeriveCandidateRequiredActionsReturnsOrderedDeterministicActions() =
        let actions, diagnostics =
            Review.deriveCandidateRequiredActions PromotionSetStatus.Blocked StepsComputationStatus.ComputeFailed (Option.Some QueueState.Paused) 2 false

        actions
        |> should
            equal
            [
                "RetryComputation"
                "ResolveConflicts"
                "ResumeQueue"
                "ResolveFindings"
                "ConfirmValidationSummary"
            ]

        Assert.That(diagnostics, Is.Empty)

    /// Verifies that build Candidate Projection Snapshot Includes Not Available Diagnostics.
    [<Test>]
    member _.BuildCandidateProjectionSnapshotIncludesNotAvailableDiagnostics() =
        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                Status = PromotionSetStatus.Ready
                StepsComputationStatus = StepsComputationStatus.Computed
            }

        let identity = CandidateIdentityProjection()
        identity.CandidateId <- promotionSet.PromotionSetId.ToString()
        identity.PromotionSetId <- promotionSet.PromotionSetId.ToString()
        identity.IdentityMode <- CandidateIdentityModes.DirectPromotionSetProjection
        let scope = CandidateProjectionScope()
        scope.OwnerId <- Guid.NewGuid().ToString()
        scope.OrganizationId <- Guid.NewGuid().ToString()
        scope.RepositoryId <- Guid.NewGuid().ToString()
        identity.Scope <- scope

        let snapshot = Review.buildCandidateProjectionSnapshot identity promotionSet Option.None Option.None

        snapshot.RequiredActions
        |> should equal [ "ConfirmValidationSummary" ]

        snapshot.Diagnostics
        |> should
            equal
            [
                "Queue state is unavailable for this candidate."
                "Review notes are not available for this candidate."
            ]

        Assert.That(snapshot.QueueState, Is.EqualTo(ProjectionSourceStates.NotAvailable))

        snapshot.SourceStates
        |> List.map (fun source -> source.Section)
        |> should
            equal
            [
                "identity"
                "promotionSet"
                "queue"
                "review"
            ]

    /// Verifies that review metadata inherits private PromotionSet visibility before automation publication.
    [<Test>]
    member _.ReviewMetadataInheritsPrivatePromotionSetVisibility() =
        let creatorUserId = Guid.NewGuid().ToString()

        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                Visibility = ResourceVisibility.Private
                Ownership = ResourceOwnership.ContributorOwned
                CreatorUserId = Some creatorUserId
            }

        let metadata = Review.inheritPromotionSetVisibilityMetadata (createMetadata "corr-review-private") promotionSet

        Assert.That(metadata.Properties["InheritedVisibility"], Is.EqualTo($"{ResourceVisibility.Private}"))
        Assert.That(metadata.Properties["InheritedOwnership"], Is.EqualTo($"{ResourceOwnership.ContributorOwned}"))
        Assert.That(metadata.Properties["InheritedCreatorUserId"], Is.EqualTo($"{creatorUserId}"))
        // Finding-resolution and other review events carry their owning PromotionSet from creation (Issue #638, decision 4).
        Assert.That(metadata.Properties[nameof PromotionSetId], Is.EqualTo($"{promotionSet.PromotionSetId}"))

    /// Verifies that review snapshots do not serialize hidden private running queue work.
    [<Test>]
    member _.BuildCandidateProjectionSnapshotUsesCallerVisibleQueueProjection() =
        let publicPromotionSetId = Guid.Parse("11111111-1111-1111-1111-111111111111")
        let hiddenRunningPromotionSetId = Guid.Parse("22222222-2222-2222-2222-222222222222")

        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = publicPromotionSetId
                Status = PromotionSetStatus.Ready
                StepsComputationStatus = StepsComputationStatus.Computed
            }

        let queue =
            { PromotionQueue.Default with
                State = QueueState.Running
                RunningPromotionSetId = Some hiddenRunningPromotionSetId
                UpdatedAt = Some(Instant.FromUtc(2026, 7, 9, 1, 0))
            }

        let projectedQueue = Review.projectQueueForReviewSnapshot queue [] Option.None
        let identity = CandidateIdentityProjection()
        identity.CandidateId <- publicPromotionSetId.ToString()
        identity.PromotionSetId <- publicPromotionSetId.ToString()
        identity.IdentityMode <- CandidateIdentityModes.DirectPromotionSetProjection

        let snapshot = Review.buildCandidateProjectionSnapshot identity promotionSet (Some projectedQueue) Option.None

        Assert.That(snapshot.QueueState, Is.EqualTo($"{QueueState.Idle}"))
        Assert.That(snapshot.RunningPromotionSetId, Is.EqualTo(String.Empty))
        Assert.That(snapshot.RunningPromotionSetId, Is.Not.EqualTo(hiddenRunningPromotionSetId.ToString()))

    /// Verifies that build Candidate Attestation Entries Marks Missing Sources As Not Available.
    [<Test>]
    member _.BuildCandidateAttestationEntriesMarksMissingSourcesAsNotAvailable() =
        let attestations, diagnostics, sourceStates = Review.buildCandidateAttestationEntries Option.None Option.None

        Assert.That(attestations.Length, Is.EqualTo(2))
        Assert.That(attestations[0].Name, Is.EqualTo("PolicySnapshot"))
        Assert.That(attestations[0].Status, Is.EqualTo(ProjectionSourceStates.NotAvailable))
        Assert.That(attestations[1].Name, Is.EqualTo("ReviewCheckpoint"))
        Assert.That(attestations[1].Status, Is.EqualTo(ProjectionSourceStates.NotAvailable))

        diagnostics
        |> should
            equal
            [
                "Policy snapshot context is unavailable for this candidate."
                "Review checkpoint context is unavailable for this candidate."
            ]

        sourceStates
        |> List.map (fun source -> source.Section)
        |> should equal [ "identity"; "policy"; "checkpoint" ]

    /// Verifies that a fully reviewed candidate has no blockers while the work-item section still explains the missing lookup.
    [<Test>]
    member _.BuildReviewReportHasNoBlockersForReviewedCandidate() =
        let finding =
            {
                FindingId = Guid.NewGuid()
                Severity = FindingSeverity.High
                Category = FindingCategory.Security
                Description = "Approved finding"
                Rationale = String.Empty
                RequiredActionType = String.Empty
                EvidenceReferences = []
                ResolutionState = FindingResolutionState.Approved
                ResolvedBy = Option.None
                ResolvedAt = Option.None
                ResolutionNote = Option.None
            }

        let reviewNotes =
            { ReviewNotes.Default with Findings = [ finding ]; ValidationSummary = Some { ValidationResultIds = []; Summary = "Validations passed." } }

        let checkpoint =
            {
                ReviewCheckpointId = Guid.NewGuid()
                PromotionSetId = Option.None
                ReviewedUpToReferenceId = Guid.NewGuid()
                PolicySnapshotId = "policy"
                Reviewer = UserId "reviewer"
                Timestamp = Instant.FromUtc(2026, 7, 9, 0, 0)
            }

        let report = buildReport QueueState.Running (Some reviewNotes) [ checkpoint ]

        blockingValues "Blockers" report
        |> should
            equal
            [
                "Info|blocking-reasons-and-next-actions|No blockers detected."
            ]

        blockingValues "NextActions" report
        |> should equal [ "No action required." ]

        (findSection ReviewModels.ReviewReportSections.WorkItemLinksAndArtifacts report)
            .Diagnostics
        |> should equal workItemDiagnostics

    /// Verifies that a paused queue ranks above missing review context, and that each missing source is still a blocker.
    [<Test>]
    member _.BuildReviewReportKeepsMissingReviewContextAsBlockers() =
        let report = buildReport QueueState.Paused Option.None []

        blockingValues "Blockers" report
        |> should
            equal
            [
                "Medium|queue-and-required-actions|Target branch queue is paused."
                "Low|validation-and-gate-outcomes|Validation summary is unavailable for this candidate."
                "Low|blocking-reasons-and-next-actions|Review checkpoint context is unavailable for this candidate."
                "Low|blocking-reasons-and-next-actions|Review notes are not available for this candidate."
                "Low|blocking-reasons-and-next-actions|Validation summary is not available for this candidate."
            ]

        blockingValues "NextActions" report
        |> should
            equal
            [
                "grace queue resume --branch 44444444-4444-4444-4444-444444444444"
                "grace review open --promotion-set 33333333-3333-3333-3333-333333333333"
                "grace review report show --candidate 33333333-3333-3333-3333-333333333333"
            ]

        (findSection ReviewModels.ReviewReportSections.WorkItemLinksAndArtifacts report)
            .Diagnostics
        |> should equal workItemDiagnostics
