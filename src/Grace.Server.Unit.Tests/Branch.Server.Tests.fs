namespace Grace.Server.Tests

open Grace.Actors.Branch
open Grace.Shared.Parameters.Branch
open Grace.Shared.Constants
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Orleans.Storage

/// Simulates durable Branch state with a bounded number of definite write failures.
type private ScriptedBranchEventState(initialDurableEvents: seq<BranchEvent>, failedWrites: int, failedReads: int) =
    let mutable durableEvents = List<BranchEvent>(initialDurableEvents)
    let mutable activationEvents = List<BranchEvent>(durableEvents)
    let mutable remainingFailedWrites = failedWrites
    let mutable remainingFailedReads = failedReads
    let mutable writeCount = 0

    member _.WriteCount = writeCount

    member _.CreateReactivatedState() = ScriptedBranchEventState(durableEvents, 0, 0)

    interface IPersistentState<List<BranchEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            if remainingFailedReads > 0 then
                remainingFailedReads <- remainingFailedReads - 1
                Task.FromException(InvalidOperationException("simulated Branch reload failure"))
            else
                activationEvents <- List<BranchEvent>(durableEvents)
                Task.CompletedTask

        member _.WriteStateAsync() =
            writeCount <- writeCount + 1

            if remainingFailedWrites > 0 then
                remainingFailedWrites <- remainingFailedWrites - 1
                Task.FromException(InvalidOperationException("simulated Branch persistence failure"))
            else
                durableEvents <- List<BranchEvent>(activationEvents)
                Task.CompletedTask

        member _.ClearStateAsync() =
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// Simulates a Branch write that commits durably before returning an unknown failure outcome.
type private UnknownOutcomeBranchEventState(initialDurableEvents: seq<BranchEvent>) =
    let mutable durableEvents = List<BranchEvent>(initialDurableEvents)
    let mutable activationEvents = List<BranchEvent>(durableEvents)
    let mutable firstWrite = true

    member _.CreateReactivatedState() = UnknownOutcomeBranchEventState(durableEvents)

    interface IPersistentState<List<BranchEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            activationEvents <- List<BranchEvent>(durableEvents)
            Task.CompletedTask

        member _.WriteStateAsync() =
            durableEvents <- List<BranchEvent>(activationEvents)

            if firstWrite then
                firstWrite <- false
                Task.FromException(InvalidOperationException("simulated unknown Branch write outcome"))
            else
                Task.CompletedTask

        member _.ClearStateAsync() =
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// Covers branch Server Validation behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type BranchServerValidationTests() =

    /// Constructs parameters fixtures used by the server unit branch assertions.
    let createParameters directoryVersionId sha256Hash blake3Hash =
        let parameters = CreateReferenceParameters()
        parameters.DirectoryVersionId <- directoryVersionId
        parameters.Sha256Hash <- sha256Hash
        parameters.Blake3Hash <- blake3Hash
        parameters.Message <- "reference message"
        parameters

    /// Verifies that reference root locator validation rejects empty locator before command resolution.
    [<Test>]
    member _.``reference root locator validation rejects empty locator before command resolution``() =
        let parameters = createParameters DirectoryVersionId.Empty (Sha256Hash String.Empty) (Blake3Hash String.Empty)

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        match result with
        | Ok _ -> Assert.Fail("Expected an empty reference root locator to be rejected.")
        | Error error -> Assert.That(error, Is.EqualTo(BranchError.EitherDirectoryVersionIdOrSha256HashRequired))

    /// Verifies that reference root locator validation accepts Blake3-only locator.
    [<Test>]
    member _.``reference root locator validation accepts Blake3-only locator``() =
        let parameters =
            createParameters DirectoryVersionId.Empty (Sha256Hash String.Empty) (Blake3Hash "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f")

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies that reference root locator validation accepts legacy directory version id locator.
    [<Test>]
    member _.``reference root locator validation accepts legacy directory version id locator``() =
        let parameters = createParameters (Guid.NewGuid()) (Sha256Hash String.Empty) (Blake3Hash String.Empty)

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies Commit rejects a missing stable Reference identity before command dispatch.
    [<Test>]
    member _.``commit validation requires a stable reference id``() =
        let parameters = CommitReferenceParameters()

        let missingResult =
            (Grace.Server.Branch.validateCommitReferenceId parameters)
                .Result

        parameters.ReferenceId <- Guid.NewGuid()

        let presentResult =
            (Grace.Server.Branch.validateCommitReferenceId parameters)
                .Result

        match missingResult with
        | Error error -> Assert.That(error, Is.EqualTo(BranchError.InvalidReferenceId))
        | Ok _ -> Assert.Fail("Expected an empty Commit ReferenceId to be rejected.")

        Assert.That(Result.isOk presentResult, Is.True)

    /// Verifies every public Reference producer uses the same missing-identity validation result.
    [<Test>]
    member _.``all reference producer parameters require a stable reference id``() =
        let parameterIdentities =
            [|
                CreateBranchParameters().ReferenceId
                AssignParameters().ReferenceId
                RebaseParameters().ReferenceId
                CreateReferenceParameters().ReferenceId
                CommitReferenceParameters().ReferenceId
            |]

        for parameterIdentity in parameterIdentities do
            match (Grace.Server.Branch.validateReferenceId parameterIdentity)
                .Result
                with
            | Error error -> Assert.That(error, Is.EqualTo(BranchError.InvalidReferenceId))
            | Ok _ -> Assert.Fail("Expected an empty ReferenceId to be rejected for every producer parameter family.")

        Assert.That(
            (Grace.Server.Branch.validateReferenceId (Guid.NewGuid()))
                .Result
            |> Result.isOk,
            Is.True
        )

/// Covers deterministic identities used by durable orchestration producers.
[<Parallelizable(ParallelScope.All)>]
type ReferenceProducerIdentityTests() =

    /// Verifies repository initialization derives stable, role-separated child identities.
    [<Test>]
    member _.RepositoryInitialWorkflowIdentitiesAreStableAndRoleSeparated() =
        let repositoryId = Guid.Parse("11111111-7300-4000-8000-111111111111")
        let branchId = Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId

        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId, Is.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "promotion-reference" repositoryId, Is.Not.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "rebase-reference" repositoryId, Is.Not.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "directory-version" repositoryId, Is.Not.EqualTo(branchId))

    /// Verifies Repository Create replay uses immutable creation facts after mutable Repository settings change.
    [<Test>]
    member _.RepositoryCreateRetryUsesImmutableCreationFacts() =
        let repositoryId = Guid.Parse("22222222-7300-4000-8000-222222222222")
        let ownerId = Guid.Parse("33333333-7300-4000-8000-333333333333")
        let organizationId = Guid.Parse("44444444-7300-4000-8000-444444444444")
        let repositoryName = RepositoryName "stable-reference-retry"
        let provider = ObjectStorageProvider.AzureBlobStorage

        let created = RepositoryEventType.Created(repositoryName, repositoryId, ownerId, organizationId, provider)

        let historyAfterMutation =
            [
                created
                RepositoryEventType.NameSet(RepositoryName "renamed-after-create")
                RepositoryEventType.ObjectStorageProviderSet ObjectStorageProvider.AWSS3
            ]

        let exact = RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, provider)
        let renamed = RepositoryCommand.Create(RepositoryName "renamed-before-retry", repositoryId, ownerId, organizationId, provider)
        let changedProvider = RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, ObjectStorageProvider.AWSS3)

        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationEvent created exact, Is.True)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation exact, Is.True)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation renamed, Is.False)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation changedProvider, Is.False)

    /// Verifies Repository bootstrap accepts a persisted exact empty root while rejecting conflicting deterministic reuse.
    [<Test>]
    member _.RepositoryInitialDirectoryRetryRequiresExactImmutableData() =
        let directoryId = Guid.Parse("55555555-7300-4000-8000-555555555555")

        let expected =
            Grace.Types.Common.DirectoryVersion.CreateWithHashes
                directoryId
                (Guid.Parse("66666666-7300-4000-8000-666666666666"))
                (Guid.Parse("77777777-7300-4000-8000-777777777777"))
                (Guid.Parse("88888888-7300-4000-8000-888888888888"))
                RootDirectoryPath
                (Sha256Hash "empty-sha")
                (Blake3Hash "empty-blake3")
                (Collections.Generic.List<DirectoryVersionId>())
                (Collections.Generic.List<FileVersion>())
                0L

        let persisted =
            Grace.Types.Common.DirectoryVersion.CreateWithHashes
                expected.DirectoryVersionId
                expected.OwnerId
                expected.OrganizationId
                expected.RepositoryId
                expected.RelativePath
                expected.Sha256Hash
                expected.Blake3Hash
                (Collections.Generic.List<DirectoryVersionId>())
                (Collections.Generic.List<FileVersion>())
                expected.Size

        Assert.That(Grace.Actors.Repository.initialDirectoryMatches expected persisted, Is.True)

        persisted.Blake3Hash <- Blake3Hash "conflicting"
        Assert.That(Grace.Actors.Repository.initialDirectoryMatches expected persisted, Is.False)

/// Covers Branch aggregate retry decisions for caller-owned Reference identities.
[<Parallelizable(ParallelScope.All)>]
type BranchActorReferenceRetryTests() =

    let ownerId = Guid.Parse("11111111-7291-4000-8000-111111111111")
    let organizationId = Guid.Parse("22222222-7291-4000-8000-222222222222")
    let repositoryId = Guid.Parse("33333333-7291-4000-8000-333333333333")
    let branchId = Guid.Parse("44444444-7291-4000-8000-444444444444")
    let referenceId = Guid.Parse("55555555-7291-4000-8000-555555555555")
    let directoryVersionId = Guid.Parse("66666666-7291-4000-8000-666666666666")
    let sha256Hash = Sha256Hash "commit-sha256"
    let blake3Hash = Blake3Hash "commit-blake3"
    let referenceText = ReferenceText "idempotent commit"
    let earlier = Instant.FromUtc(2026, 7, 24, 12, 0)
    let later = Instant.FromUtc(2026, 7, 24, 12, 1)

    /// Builds the durable Commit Reference produced before an HTTP outcome becomes unknown.
    let persistedCommitAt referenceIdentity timestamp =
        { ReferenceDto.Default with
            ReferenceId = referenceIdentity
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = directoryVersionId
            Sha256Hash = sha256Hash
            Blake3Hash = blake3Hash
            ReferenceType = ReferenceType.Commit
            ReferenceText = referenceText
            UpdatedAt = Some timestamp
        }

    /// Builds the durable Commit Reference produced before an HTTP outcome becomes unknown.
    let persistedCommit () = persistedCommitAt referenceId earlier

    /// Builds a Branch projection with explicit latest Reference slots.
    let branchProjection latestReference latestCommit =
        { BranchDto.Default with LatestReference = latestReference; LatestCommit = latestCommit; ShouldRecomputeLatestReferences = false }

    /// Builds the Reference Create command used by the Commit witness.
    let referenceCommand (text: string) =
        ReferenceCommand.Create(
            referenceId,
            ownerId,
            organizationId,
            repositoryId,
            branchId,
            directoryVersionId,
            sha256Hash,
            blake3Hash,
            ReferenceType.Commit,
            ReferenceText text,
            List.empty,
            None
        )

    /// A Branch that owns the References the slot tests build.
    let owningBranch = { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId }

    /// Builds a Save on the owning Branch with the given identity and creation time.
    let saveAt (identity: string) timestamp =
        { persistedCommitAt (Guid.Parse(identity)) timestamp with ReferenceType = ReferenceType.Save; CreatedAt = timestamp }

    /// Runs the production recomputation selection with the durable Branch, projectable Promotion, query result, and a
    /// recording durable-Reference reader.
    let projectWith
        (durableBranch: BranchDto)
        (promotion: ReferenceDto option)
        (branch: BranchDto)
        (referenceTypes: ReferenceType array)
        (queried: (ReferenceType * ReferenceDto) list)
        (durable: ReferenceDto list)
        =
        task {
            let queriedReferences = Dictionary<ReferenceType, ReferenceDto>()

            for referenceType, referenceDto in queried do
                queriedReferences[referenceType] <- referenceDto

            let reads = List<ReferenceId>()

            let readReference referenceId =
                reads.Add(referenceId)

                durable
                |> List.tryFind (fun referenceDto -> referenceDto.ReferenceId = referenceId)
                |> Option.defaultValue ReferenceDto.Default
                |> Task.FromResult

            let! projected = projectLatestReferences branch durableBranch referenceTypes queriedReferences promotion readReference
            return projected, reads
        }

    /// Verifies an exact retry with the original correlation repairs an absent projection without a durable Branch transition.
    [<Test>]
    member _.SameCorrelationRetryAfterUnknownOutcomeRecoversProjectionOnly() =
        let durableCommit = persistedCommit ()
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let recovered, changed = reconcileReferenceProjection (branchProjection ReferenceDto.Default ReferenceDto.Default) durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation true disposition, Is.False)
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)
        Assert.That(changed, Is.True)
        Assert.That(recovered.LatestCommit, Is.EqualTo(durableCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(durableCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.True)
        Assert.That(shouldPublishBranchEvent (Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)), Is.False)

    /// #1114: a retry after an unknown outcome reads the Library catalog again, so it can carry a later anchor than the
    /// Reference that the first attempt already wrote. It is still an exact retry, so nothing is written again and the
    /// Reference keeps the anchor its first write stored.
    [<Test>]
    member _.RetryCarryingLaterLibraryAnchorIsExactRetryAndKeepsFirstAnchor() =
        let laterAnchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 9L; CatalogVersion = Guid.Parse("b2b2b2b2-b2b2-4b2b-8b2b-b2b2b2b2b2b2") }
        let durableCommit = persistedCommit ()

        let retry =
            match referenceCommand (string referenceText) with
            | ReferenceCommand.Create (a, b, c, d, e, f, g, h, i, j, k, _) -> ReferenceCommand.Create(a, b, c, d, e, f, g, h, i, j, k, Some laterAnchor)
            | other -> failwith $"Unexpected fixture command {other}."

        let disposition = classifyReferenceOperation retry (Some durableCommit)
        let recovered, _ = reconcileReferenceProjection (branchProjection ReferenceDto.Default ReferenceDto.Default) durableCommit

        Assert.Multiple(
            Action (fun () ->
                Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
                Assert.That(shouldApplyReferenceEvent disposition, Is.False)
                Assert.That(recovered.LatestCommit, Is.EqualTo(durableCommit)))
        )

    /// Verifies eligible Watch transitions persist in Branch order without duplicating Reference-owned publication.
    [<Test>]
    member _.EligibleWatchTransitionsPersistWithoutBranchPublication() =
        let durableCommit = persistedCommit ()
        let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
        let checkpointed = Checkpointed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
        let saved = Saved(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)

        for branchEventType in [ committed; checkpointed; saved ] do
            Assert.That(shouldPersistBranchEvent branchEventType, Is.True)
            Assert.That(shouldPublishBranchEvent branchEventType, Is.False)

    /// Verifies an exact retry repairs a missing eligible replay event once without taking over Reference publication.
    [<Test>]
    member _.MatchingRetryRepairsMissingWatchTransitionExactlyOnce() =
        let durableCommit = persistedCommit ()
        let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
        let persistedEvent = ({ Event = committed; Metadata = EventMetadata.New "persisted-commit" GraceSystemUser }: BranchEvent)

        Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed Seq.empty, Is.True)

        Assert.That(
            shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed [ persistedEvent ],
            Is.False,
            "A retry after the Branch event was persisted must not append a duplicate."
        )

        Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.NewReference committed Seq.empty, Is.False)
        Assert.That(shouldPublishBranchEvent committed, Is.False, "The repair must never duplicate Reference-owned publication.")

    /// A failed repair write reloads durable evidence, retries once, and remains exactly once after reactivation.
    [<Test>]
    member _.MatchingRetryRepairRequiresDurableWriteAndSurvivesReactivation() =
        task {
            let durableCommit = persistedCommit ()
            let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
            let branchEvent = ({ Event = committed; Metadata = EventMetadata.New "repair-write" GraceSystemUser }: BranchEvent)
            let state = ScriptedBranchEventState(Seq.empty, 1, 0)
            let persistentState = state :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery persistentState branchEvent with
            | BranchEventPersistenceOutcome.Persisted -> Assert.Fail("The forced first write must not report durable success.")
            | BranchEventPersistenceOutcome.FailedRecovered error -> Assert.That(error.Message, Is.EqualTo("simulated Branch persistence failure"))
            | BranchEventPersistenceOutcome.FailedUnrecoverable _ -> Assert.Fail("The durable reload should succeed in this witness.")

            Assert.That(persistentState.State, Is.Empty, "Failed activation-only mutation must be replaced by durable state.")
            Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed persistentState.State, Is.True)

            match! persistBranchEventWithDurableRecovery persistentState branchEvent with
            | BranchEventPersistenceOutcome.Persisted -> ()
            | outcome -> Assert.Fail($"The eventual successful write returned {outcome}.")

            Assert.That(state.WriteCount, Is.EqualTo(2))
            Assert.That(persistentState.State, Has.Count.EqualTo(1))
            Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed persistentState.State, Is.False)

            let reactivated = state.CreateReactivatedState() :> IPersistentState<List<BranchEvent>>
            Assert.That(reactivated.State, Has.Count.EqualTo(1))
            Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed reactivated.State, Is.False)
            Assert.That(shouldPublishBranchEvent committed, Is.False)
        }

    /// A failed write plus failed durable reload is never admitted as success and requires actor deactivation.
    [<Test>]
    member _.MatchingRetryRepairReloadFailureRequiresDeactivation() =
        task {
            let durableCommit = persistedCommit ()
            let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
            let branchEvent = ({ Event = committed; Metadata = EventMetadata.New "repair-reload" GraceSystemUser }: BranchEvent)
            let state = ScriptedBranchEventState(Seq.empty, 1, 1) :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery state branchEvent with
            | BranchEventPersistenceOutcome.FailedUnrecoverable (writeError, reloadError) as outcome ->
                Assert.That(writeError.Message, Is.EqualTo("simulated Branch persistence failure"))
                Assert.That(reloadError.Message, Is.EqualTo("simulated Branch reload failure"))
                Assert.That(branchPersistenceRequiresDeactivation outcome, Is.True)
            | outcome -> Assert.Fail($"Expected an unrecoverable persistence outcome, got {outcome}.")
        }

    /// An unknown write outcome reloads the committed event and prevents an exact retry from appending it again.
    [<Test>]
    member _.MatchingRetryUnknownWriteOutcomeUsesReloadedDurableEvidence() =
        task {
            let durableCommit = persistedCommit ()
            let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
            let branchEvent = ({ Event = committed; Metadata = EventMetadata.New "repair-unknown" GraceSystemUser }: BranchEvent)
            let scriptedState = UnknownOutcomeBranchEventState(Seq.empty)
            let state = scriptedState :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery state branchEvent with
            | BranchEventPersistenceOutcome.FailedRecovered error -> Assert.That(error.Message, Is.EqualTo("simulated unknown Branch write outcome"))
            | outcome -> Assert.Fail($"Expected a recovered unknown write outcome, got {outcome}.")

            Assert.That(state.State, Has.Count.EqualTo(1))
            Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed state.State, Is.False)

            let reactivated = scriptedState.CreateReactivatedState() :> IPersistentState<List<BranchEvent>>
            Assert.That(reactivated.State, Has.Count.EqualTo(1))
            Assert.That(shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry committed reactivated.State, Is.False)
        }

    /// Verifies a fresh-correlation retry against a completed projection is a projection no-op.
    [<Test>]
    member _.FreshCorrelationRetryAfterCompletedCommitIsProjectionNoOp() =
        let durableCommit = persistedCommit ()
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let current = branchProjection durableCommit durableCommit
        let recovered, changed = reconcileReferenceProjection current durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation false disposition, Is.False)
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)
        Assert.That(changed, Is.False)
        Assert.That(recovered, Is.EqualTo(current))

    /// Verifies a fresh-correlation retry advances stale projection slots from the newer durable Commit.
    [<Test>]
    member _.FreshCorrelationRetryRecoversStaleProjection() =
        let durableCommit = persistedCommitAt referenceId later
        let staleCommit = persistedCommitAt (Guid.Parse("77777777-7291-4000-8000-777777777777")) earlier
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let recovered, changed = reconcileReferenceProjection (branchProjection staleCommit staleCommit) durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation false disposition, Is.False)
        Assert.That(changed, Is.True)
        Assert.That(recovered.LatestCommit, Is.EqualTo(durableCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(durableCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.True)

    /// Verifies a late retry cannot replace newer latest Commit or Reference projections.
    [<Test>]
    member _.LateOlderRetryPreservesNewerProjection() =
        let olderCommit = persistedCommit ()
        let newerCommit = persistedCommitAt (Guid.Parse("77777777-7291-4000-8000-777777777777")) later
        let current = branchProjection newerCommit newerCommit
        let recovered, changed = reconcileReferenceProjection current olderCommit

        Assert.That(changed, Is.False)
        Assert.That(recovered.LatestCommit, Is.EqualTo(newerCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(newerCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.False)

    /// Verifies stable Reference reuse with different Commit data remains rejected.
    [<Test>]
    member _.SameReferenceIdWithDifferentCommitDataIsRejected() =
        let disposition = classifyReferenceOperation (referenceCommand "different commit") (Some(persistedCommit ()))

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.ConflictingReference))
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)

    /// Verifies duplicate correlation handling remains strict for a new Commit identity.
    [<Test>]
    member _.NewReferenceStillRejectsDuplicateCorrelation() =
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) None

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.NewReference))
        Assert.That(shouldRejectDuplicateCorrelation true disposition, Is.True)
        Assert.That(shouldApplyReferenceEvent disposition, Is.True)

    /// Verifies operation classification never uses ReferenceType as a reliability category.
    [<Test>]
    member _.ReferenceOperationClassificationIsTypeNeutral() =
        let referenceTypes =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Save
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            ]

        for referenceType in referenceTypes do
            let stored =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = sha256Hash
                    Blake3Hash = blake3Hash
                    ReferenceType = referenceType
                    ReferenceText = referenceText
                    UpdatedAt = Some earlier
                }

            let command =
                ReferenceCommand.Create(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryVersionId,
                    sha256Hash,
                    blake3Hash,
                    referenceType,
                    referenceText,
                    List.empty,
                    None
                )

            Assert.That(
                classifyReferenceOperation command (Some stored),
                Is.EqualTo(ReferenceOperationDisposition.MatchingRetry),
                $"Expected {referenceType} to use the same matching-retry rule."
            )

            Assert.That(
                classifyReferenceOperation command None,
                Is.EqualTo(ReferenceOperationDisposition.NewReference),
                $"Expected {referenceType} to use the same new-operation rule."
            )

    /// Verifies a Rebase projection event cannot replace the caller-owned operation Reference identity in response metadata.
    [<Test>]
    member _.RebaseResponseMetadataPreservesOperationReferenceId() =
        let operationReferenceId = Guid.Parse("77777777-7300-4000-8000-777777777777")
        let basedOnReferenceId = Guid.Parse("88888888-7300-4000-8000-888888888888")
        let properties = Dictionary<string, string>()
        properties[nameof ReferenceId] <- $"{operationReferenceId}"

        applyReferenceIdMetadata properties basedOnReferenceId

        Assert.That(properties[nameof ReferenceId], Is.EqualTo($"{operationReferenceId}"))

        let initiallyEmptyProperties = Dictionary<string, string>()
        applyReferenceIdMetadata initiallyEmptyProperties basedOnReferenceId

        Assert.That(initiallyEmptyProperties[nameof ReferenceId], Is.EqualTo($"{basedOnReferenceId}"))

    /// Verifies historical Promotions remain reconstruction inputs after Assign and Promotion are both disabled.
    [<Test>]
    member _.DisabledPromotionPermissionsStillReconstructHistoricalPromotion() =
        let assignOnly = { BranchDto.Default with AssignEnabled = true }
        let promotionOnly = { BranchDto.Default with PromotionEnabled = true }
        let both = { assignOnly with PromotionEnabled = true }
        let bothDisabled = BranchDto.Default

        for branch in
            [
                assignOnly
                promotionOnly
                both
                bothDisabled
            ] do
            Assert.That(
                projectionReconstructionReferenceTypes branch,
                Does.Contain(ReferenceType.Promotion),
                "Durable ordinary Promotions must remain visible to activation reconstruction after permissions change."
            )

    /// Verifies an exact Rebase retry repairs both latest Reference and BasedOn projections.
    [<Test>]
    member _.ExactRebaseRetryRecoversProjectionWithoutReplacingANewerBase() =
        let basedOnReference = { persistedCommitAt (Guid.Parse("88888888-7291-4000-8000-888888888888")) earlier with ReferenceType = ReferenceType.Promotion }

        let rebaseReference =
            { persistedCommitAt referenceId earlier with
                ReferenceType = ReferenceType.Rebase
                Links =
                    [
                        ReferenceLinkType.BasedOn basedOnReference.ReferenceId
                    ]
            }

        let retryCommand =
            ReferenceCommand.Create(
                rebaseReference.ReferenceId,
                rebaseReference.OwnerId,
                rebaseReference.OrganizationId,
                rebaseReference.RepositoryId,
                rebaseReference.BranchId,
                rebaseReference.DirectoryId,
                rebaseReference.Sha256Hash,
                rebaseReference.Blake3Hash,
                ReferenceType.Rebase,
                rebaseReference.ReferenceText,
                rebaseReference.Links,
                None
            )

        let retryDisposition = classifyReferenceOperation retryCommand (Some rebaseReference)
        let recovered, changed = reconcileRebaseProjection (branchProjection ReferenceDto.Default ReferenceDto.Default) rebaseReference basedOnReference

        Assert.That(retryDisposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldApplyReferenceEvent retryDisposition, Is.False, "An accepted-but-response-lost retry must not add another durable Rebase transition.")
        Assert.That(changed, Is.True)
        Assert.That(recovered.LatestReference, Is.EqualTo(rebaseReference))
        Assert.That(recovered.BasedOn, Is.EqualTo(basedOnReference))

        let newerReference = persistedCommitAt (Guid.Parse("99999999-7291-4000-8000-999999999999")) later
        let current = { branchProjection newerReference ReferenceDto.Default with BasedOn = newerReference }
        let lateRecovery, lateChanged = reconcileRebaseProjection current rebaseReference basedOnReference

        Assert.That(lateChanged, Is.False)
        Assert.That(lateRecovery.BasedOn, Is.EqualTo(newerReference))

    /// Verifies failed and nonterminal PromotionSet References cannot affect the public Branch projection.
    [<Test>]
    member _.PromotionSetProjectionRequiresSucceededTerminalOutput() =
        let promotionSetId = Guid.Parse("aaaaaaa1-7300-4000-8000-aaaaaaaaaaa1")

        let ordinaryPromotion = { persistedCommitAt (Guid.Parse("bbbbbbb1-7300-4000-8000-bbbbbbbbbbb1")) earlier with ReferenceType = ReferenceType.Promotion }

        let nonterminalPromotion =
            { ordinaryPromotion with
                ReferenceId = Guid.Parse("ccccccc1-7300-4000-8000-ccccccccccc1")
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                    ]
            }

        let terminalPromotion =
            { nonterminalPromotion with
                ReferenceId = Guid.Parse("ddddddd1-7300-4000-8000-ddddddddddd1")
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ReferenceLinkType.PromotionSetTerminal promotionSetId
                    ]
            }

        Assert.That(canProjectPromotionReference Option.None Option.None ordinaryPromotion, Is.True)

        Assert.That(
            canProjectPromotionReference
                (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded)
                (Some nonterminalPromotion.ReferenceId)
                nonterminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Failed) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Running) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference
                (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded)
                (Some(Guid.Parse("eeeeeee1-7300-4000-8000-eeeeeeeeeee1")))
                terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.True
        )

    /// Verifies Branch Create retry comparison remains anchored to immutable durable creation facts.
    [<Test>]
    member _.BranchCreateRetryUsesImmutableCreationFacts() =
        let parentBranchId = Guid.Parse("10101010-7300-4000-8000-101010101010")
        let basedOn = Guid.Parse("20202020-7300-4000-8000-202020202020")
        let createReferenceId = Guid.Parse("30303030-7300-4000-8000-303030303030")
        let branchName = BranchName "immutable-create"

        let permissions =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
            ]

        let visibility = ResourceVisibility.Public
        let ownership = ResourceOwnership.RepositoryOwned
        let creatorUserId = UserId "immutable-create-creator"

        let created =
            BranchEventType.Created(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let exact =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                List.rev permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let conflicting =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                Guid.Parse("40404040-7300-4000-8000-404040404040"),
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let conflictingPermissions =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                [ ReferenceType.Promotion ],
                visibility,
                ownership,
                creatorUserId
            )

        /// Builds a create command that matches the durable creation except for one visibility fact.
        let createWithVisibilityFacts commandVisibility commandOwnership commandCreatorUserId =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                commandVisibility,
                commandOwnership,
                commandCreatorUserId
            )

        let conflictingVisibility = createWithVisibilityFacts ResourceVisibility.Private ownership creatorUserId
        let conflictingOwnership = createWithVisibilityFacts visibility ResourceOwnership.ContributorOwned creatorUserId
        let conflictingCreator = createWithVisibilityFacts visibility ownership (UserId "different-creator")

        Assert.That(createCommandMatchesCreationEvent created exact, Is.True)
        Assert.That(createCommandMatchesCreationEvent created conflicting, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingPermissions, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingVisibility, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingOwnership, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingCreator, Is.False)

    /// Verifies the newest projectable Promotion or Rebase transition exclusively chooses public BasedOn.
    [<Test>]
    member _.NewestBaseChangingTransitionWins() =
        let durableBase = { persistedCommitAt (Guid.Parse("50505050-7300-4000-8000-505050505050")) earlier with CreatedAt = earlier }

        let olderPromotion =
            { persistedCommitAt (Guid.Parse("60606060-7300-4000-8000-606060606060")) earlier with ReferenceType = ReferenceType.Promotion; CreatedAt = earlier }

        let rebaseTransition =
            { persistedCommitAt (Guid.Parse("70707070-7300-4000-8000-707070707070")) later with ReferenceType = ReferenceType.Rebase; CreatedAt = later }

        let rebaseTarget =
            { persistedCommitAt (Guid.Parse("80808080-7300-4000-8000-808080808080")) earlier with ReferenceType = ReferenceType.Promotion; CreatedAt = earlier }

        let newerPromotion = { olderPromotion with ReferenceId = Guid.Parse("81818181-7300-4000-8000-818181818181"); CreatedAt = later }
        let olderRebaseTransition = { rebaseTransition with ReferenceId = Guid.Parse("82828282-7300-4000-8000-828282828282"); CreatedAt = earlier }
        let tiedPromotion = { newerPromotion with ReferenceId = Guid.Parse("83838383-7300-4000-8000-838383838383") }

        Assert.That(selectBasedOnProjection durableBase (Some(rebaseTransition, rebaseTarget)) (Some olderPromotion), Is.EqualTo(rebaseTarget))
        Assert.That(selectBasedOnProjection durableBase (Some(olderRebaseTransition, rebaseTarget)) (Some newerPromotion), Is.EqualTo(newerPromotion))
        Assert.That(selectBasedOnProjection durableBase (Some(rebaseTransition, rebaseTarget)) (Some tiedPromotion), Is.EqualTo(tiedPromotion))
        Assert.That(selectBasedOnProjection durableBase None None, Is.EqualTo(durableBase))

    /// Verifies a just-created durable Promotion remains a recomputation candidate before storage queries catch up.
    [<Test>]
    member _.CurrentDurablePromotionBridgesQueryVisibilityLag() =
        let currentPromotion =
            { persistedCommitAt (Guid.Parse("90909090-7300-4000-8000-909090909090")) later with ReferenceType = ReferenceType.Promotion; CreatedAt = later }

        let staleQueryCopy =
            { currentPromotion with
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet(Guid.Parse("91919191-7300-4000-8000-919191919191"))
                    ]
            }

        let candidates = orderPromotionCandidates [| staleQueryCopy |] None (Some currentPromotion)

        Assert.That(candidates, Has.Length.EqualTo(1))
        Assert.That(candidates[0], Is.EqualTo(currentPromotion))

    /// A Save just applied to the Branch stays its LatestSave while the latest-Reference query still returns an older
    /// Save, so a Branch read right after a save never moves LatestSave backward (#1180).
    [<Test>]
    member _.CurrentDurableSaveBridgesQueryVisibilityLag() =
        let olderSave = saveAt "a0a0a0a0-7300-4000-8000-a0a0a0a0a0a0" earlier
        let newerSave = saveAt "a1a1a1a1-7300-4000-8000-a1a1a1a1a1a1" later

        Assert.That(shouldReadDurableTypedSlot newerSave (Some olderSave), Is.True)
        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save (Some olderSave) newerSave, Is.EqualTo(Some newerSave))
        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save None newerSave, Is.EqualTo(Some newerSave))

    /// Once the query returns the slot's own Reference, recomputation reads nothing more; an empty slot reads nothing.
    [<Test>]
    member _.TypedSlotReadsDurableReferenceOnlyWhenQueryDisagrees() =
        let save = saveAt "a2a2a2a2-7300-4000-8000-a2a2a2a2a2a2" later

        Assert.That(shouldReadDurableTypedSlot save (Some save), Is.False)
        Assert.That(shouldReadDurableTypedSlot ReferenceDto.Default (Some save), Is.False)
        Assert.That(shouldReadDurableTypedSlot ReferenceDto.Default None, Is.False)
        Assert.That(shouldReadDurableTypedSlot save None, Is.True)

    /// A slot whose durable Reference was deleted, no longer exists, or is older than the query's pick yields to the query.
    [<Test>]
    member _.TypedSlotYieldsToQueryWhenDurableReferenceCannotWin() =
        let olderSave = saveAt "a3a3a3a3-7300-4000-8000-a3a3a3a3a3a3" earlier
        let newerSave = saveAt "a4a4a4a4-7300-4000-8000-a4a4a4a4a4a4" later
        let deletedNewerSave = { newerSave with DeletedAt = Some later }
        let select = selectTypedSlotReference owningBranch ReferenceType.Save

        Assert.That(select (Some olderSave) deletedNewerSave, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) ReferenceDto.Default, Is.EqualTo(Some olderSave))
        Assert.That(select (Some newerSave) olderSave, Is.EqualTo(Some newerSave))
        Assert.That(select None deletedNewerSave, Is.EqualTo(None))

    /// On a CreatedAt tie between two different Saves, the query's pick stays; the slot's Reference must be strictly newer.
    [<Test>]
    member _.TypedSlotTieOnCreatedAtKeepsQueryPick() =
        let queriedSave = saveAt "a9a9a9a9-7300-4000-8000-a9a9a9a9a9a9" later
        let slotSave = saveAt "aaaaaaaa-7300-4000-8000-aaaaaaaaaaaa" later

        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save (Some queriedSave) slotSave, Is.EqualTo(Some queriedSave))

    /// A Reference read at the slot's ID wins only when it belongs to this Branch's repository and Branch and has the
    /// slot's type; otherwise it counts as unusable, like a deleted or missing one.
    [<Test>]
    member _.TypedSlotRejectsDurableReferenceFromAnotherBranchRepositoryOrType() =
        let olderSave = saveAt "abababab-7300-4000-8000-abababababab" earlier
        let newerSave = saveAt "acacacac-7300-4000-8000-acacacacacac" later
        let select = selectTypedSlotReference owningBranch ReferenceType.Save

        Assert.That(select (Some olderSave) { newerSave with BranchId = Guid.NewGuid() }, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) { newerSave with RepositoryId = Guid.NewGuid() }, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) { newerSave with ReferenceType = ReferenceType.Checkpoint }, Is.EqualTo(Some olderSave))
        Assert.That(select None { newerSave with BranchId = Guid.NewGuid() }, Is.EqualTo(None))

    /// Recomputation keeps the Branch's newer Save, read from its durable Reference, when the query still returns an
    /// older Save: LatestSave and LatestReference stay on it, and the other queried types stay as the query returned
    /// them (#1180).
    [<Test>]
    member _.RecomputationKeepsNewerDurableSaveOverLaggingQuery() =
        task {
            let olderSave = saveAt "a5a5a5a5-7300-4000-8000-a5a5a5a5a5a5" earlier
            let newerSave = saveAt "a6a6a6a6-7300-4000-8000-a6a6a6a6a6a6" later
            let commit = { persistedCommit () with CreatedAt = earlier }
            let branch = { owningBranch with LatestSave = newerSave; LatestCommit = commit; SaveEnabled = true; CommitEnabled = true }

            let! projected, reads =
                projectWith
                    BranchDto.Default
                    None
                    branch
                    [|
                        ReferenceType.Commit
                        ReferenceType.Save
                    |]
                    [
                        ReferenceType.Save, olderSave
                        ReferenceType.Commit, commit
                    ]
                    [ newerSave ]

            Assert.That(projected.LatestSave, Is.EqualTo(newerSave))
            Assert.That(projected.LatestReference, Is.EqualTo(newerSave))
            Assert.That(projected.LatestCommit, Is.EqualTo(commit))
            Assert.That(projected.ShouldRecomputeLatestReferences, Is.False)
            Assert.That(reads, Is.EqualTo([ newerSave.ReferenceId ]))
        }

    /// When the slot's ID resolves to another Branch's newer Reference, recomputation keeps the query's Save.
    [<Test>]
    member _.RecomputationIgnoresSlotReferenceFromAnotherBranch() =
        task {
            let olderSave = saveAt "adadadad-7300-4000-8000-adadadadadad" earlier
            let foreignSave = { saveAt "aeaeaeae-7300-4000-8000-aeaeaeaeaeae" later with BranchId = Guid.NewGuid() }
            let branch = { owningBranch with LatestSave = foreignSave; SaveEnabled = true }

            let! projected, reads = projectWith BranchDto.Default None branch [| ReferenceType.Save |] [ ReferenceType.Save, olderSave ] [ foreignSave ]

            Assert.That(reads, Is.EqualTo([ foreignSave.ReferenceId ]))
            Assert.That(projected.LatestSave, Is.EqualTo(olderSave))
            Assert.That(projected.LatestReference, Is.EqualTo(olderSave))
        }

    /// When the query already returns each slot's own Reference, or a type wasn't queried, recomputation reads no durable
    /// Reference and projects the query result.
    [<Test>]
    member _.RecomputationReadsNothingWhenQueryAgreesWithSlots() =
        task {
            let save = saveAt "a7a7a7a7-7300-4000-8000-a7a7a7a7a7a7" later

            let unqueriedCheckpoint =
                { persistedCommitAt (Guid.Parse("a8a8a8a8-7300-4000-8000-a8a8a8a8a8a8")) later with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = later
                }

            let branch = { owningBranch with LatestSave = save; LatestCheckpoint = unqueriedCheckpoint; SaveEnabled = true }

            let! projected, reads = projectWith BranchDto.Default None branch [| ReferenceType.Save |] [ ReferenceType.Save, save ] []

            Assert.That(reads, Is.Empty)
            Assert.That(projected.LatestSave, Is.EqualTo(save))
            Assert.That(projected.LatestCheckpoint, Is.EqualTo(unqueriedCheckpoint))
        }

    /// A Save, Checkpoint, and Commit the Branch still names, but whose References expired and were deleted, leave
    /// their slots empty after recomputation, so `/branch/get` stops advertising References that no longer exist. The
    /// durable Branch still names them too, as folding its Saved, Checkpointed, and Committed events does. With every
    /// typed slot empty and no Promotion, LatestReference and BasedOn fall back to the durable BasedOn (#1190).
    [<Test>]
    member _.RecomputationClearsTypedSlotsWhoseReferencesNoLongerExist() =
        task {
            let expiredSave = saveAt "b0b0b0b0-7300-4000-8000-b0b0b0b0b0b0" earlier

            let expiredCheckpoint =
                { persistedCommitAt (Guid.Parse("b1b1b1b1-7300-4000-8000-b1b1b1b1b1b1")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let expiredCommit = { persistedCommitAt (Guid.Parse("b2b2b2b2-7300-4000-8000-b2b2b2b2b2b2")) earlier with CreatedAt = earlier }

            let durableBase =
                { persistedCommitAt (Guid.Parse("b3b3b3b3-7300-4000-8000-b3b3b3b3b3b3")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let branch =
                { owningBranch with
                    LatestSave = expiredSave
                    LatestCheckpoint = expiredCheckpoint
                    LatestCommit = expiredCommit
                    LatestReference = expiredSave
                    BasedOn = durableBase
                }

            let! projected, reads =
                projectWith
                    branch
                    None
                    branch
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save
                    |]
                    []
                    []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default), "LatestSave still names an expired Save.")
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(ReferenceDto.Default), "LatestCheckpoint still names an expired Checkpoint.")
                Assert.That(projected.LatestCommit, Is.EqualTo(ReferenceDto.Default), "LatestCommit still names an expired Commit.")
                Assert.That(projected.LatestReference, Is.EqualTo(durableBase))
                Assert.That(projected.BasedOn, Is.EqualTo(durableBase))
                Assert.That(projected.LatestPromotion, Is.EqualTo(ReferenceDto.Default))
                Assert.That(projected.ShouldRecomputeLatestReferences, Is.False)

                Assert.That(
                    reads,
                    Is.EquivalentTo(
                        [
                            expiredSave.ReferenceId
                            expiredCheckpoint.ReferenceId
                            expiredCommit.ReferenceId
                        ]
                    )
                ))
        }

    /// While the query hasn't caught up with any typed Reference, a Save, Checkpoint, and Commit that still exist keep
    /// their slots, and LatestReference is the newest of them (#1186's behavior with #1190's clearing in place).
    [<Test>]
    member _.RecomputationKeepsLiveTypedSlotsWhileQueryLags() =
        task {
            let middle = Instant.FromUtc(2026, 7, 24, 12, 0, 30)
            let liveSave = saveAt "b4b4b4b4-7300-4000-8000-b4b4b4b4b4b4" later

            let liveCheckpoint =
                { persistedCommitAt (Guid.Parse("b5b5b5b5-7300-4000-8000-b5b5b5b5b5b5")) middle with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = middle
                }

            let liveCommit = { persistedCommitAt (Guid.Parse("b6b6b6b6-7300-4000-8000-b6b6b6b6b6b6")) earlier with CreatedAt = earlier }

            let branch = { owningBranch with LatestSave = liveSave; LatestCheckpoint = liveCheckpoint; LatestCommit = liveCommit }

            let! projected, _ =
                projectWith
                    owningBranch
                    None
                    branch
                    [|
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save
                    |]
                    []
                    [ liveSave; liveCheckpoint; liveCommit ]

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(liveSave))
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(liveCheckpoint))
                Assert.That(projected.LatestCommit, Is.EqualTo(liveCommit))
                Assert.That(projected.LatestReference, Is.EqualTo(liveSave)))
        }

    /// Clearing expired typed slots leaves the Promotion rules alone: the projectable Promotion is LatestPromotion and
    /// BasedOn, and it becomes LatestReference when no typed Reference remains (#1190).
    [<Test>]
    member _.RecomputationClearingExpiredSlotsKeepsPromotionRules() =
        task {
            let expiredSave = saveAt "b7b7b7b7-7300-4000-8000-b7b7b7b7b7b7" earlier

            let durableBase =
                { persistedCommitAt (Guid.Parse("b8b8b8b8-7300-4000-8000-b8b8b8b8b8b8")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let promotion =
                { persistedCommitAt (Guid.Parse("b9b9b9b9-7300-4000-8000-b9b9b9b9b9b9")) later with ReferenceType = ReferenceType.Promotion; CreatedAt = later }

            let branch = { owningBranch with LatestSave = expiredSave; LatestReference = expiredSave; BasedOn = durableBase }

            let! projected, _ =
                projectWith
                    branch
                    (Some promotion)
                    branch
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Save
                    |]
                    [ ReferenceType.Promotion, promotion ]
                    []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default))
                Assert.That(projected.LatestPromotion, Is.EqualTo(promotion))
                Assert.That(projected.BasedOn, Is.EqualTo(promotion))
                Assert.That(projected.LatestReference, Is.EqualTo(promotion)))
        }

    /// Saves, Checkpoints, and Commits made before their type was disabled still leave their slots once their
    /// References expire: the production type selector includes every typed slot the Branch names (#1190).
    [<Test>]
    member _.RecomputationClearsExpiredSlotsOfTypesDisabledAfterUse() =
        task {
            let expiredSave = saveAt "c0c0c0c0-7300-4000-8000-c0c0c0c0c0c0" earlier

            let expiredCheckpoint =
                { persistedCommitAt (Guid.Parse("c1c1c1c1-7300-4000-8000-c1c1c1c1c1c1")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let expiredCommit = { persistedCommitAt (Guid.Parse("c2c2c2c2-7300-4000-8000-c2c2c2c2c2c2")) earlier with CreatedAt = earlier }

            let durableBase =
                { persistedCommitAt (Guid.Parse("c3c3c3c3-7300-4000-8000-c3c3c3c3c3c3")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let disable branchEventType branch =
                BranchDto.UpdateDto ({ Event = branchEventType; Metadata = EventMetadata.New "disable-after-use" GraceSystemUser }: BranchEvent) branch

            let branch =
                { owningBranch with
                    SaveEnabled = true
                    CheckpointEnabled = true
                    CommitEnabled = true
                    LatestSave = expiredSave
                    LatestCheckpoint = expiredCheckpoint
                    LatestCommit = expiredCommit
                    LatestReference = expiredSave
                    BasedOn = durableBase
                }
                |> disable (EnabledSave false)
                |> disable (EnabledCheckpoint false)
                |> disable (EnabledCommit false)

            let! projected, reads = projectWith branch None branch (projectionReconstructionReferenceTypes branch) [] []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default), "LatestSave still names an expired Save after Saves were disabled.")

                Assert.That(
                    projected.LatestCheckpoint,
                    Is.EqualTo(ReferenceDto.Default),
                    "LatestCheckpoint still names an expired Checkpoint after Checkpoints were disabled."
                )

                Assert.That(projected.LatestCommit, Is.EqualTo(ReferenceDto.Default), "LatestCommit still names an expired Commit after Commits were disabled.")
                Assert.That(projected.LatestReference, Is.EqualTo(durableBase))
                Assert.That(projected.BasedOn, Is.EqualTo(durableBase))
                Assert.That(BranchDto.IsValidPublicProjection projected, Is.True)

                Assert.That(
                    reads,
                    Is.EquivalentTo(
                        [
                            expiredSave.ReferenceId
                            expiredCheckpoint.ReferenceId
                            expiredCommit.ReferenceId
                        ]
                    )
                ))
        }

    /// Disabling a type never erases a Save, Checkpoint, or Commit that still exists, and a disabled type whose slot is
    /// empty is still left out of recomputation (#1190).
    [<Test>]
    member _.DisabledTypesKeepLiveSlotsAndSkipEmptyOnes() =
        task {
            let liveSave = saveAt "c4c4c4c4-7300-4000-8000-c4c4c4c4c4c4" later

            let liveCheckpoint =
                { persistedCommitAt (Guid.Parse("c5c5c5c5-7300-4000-8000-c5c5c5c5c5c5")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let liveCommit = { persistedCommitAt (Guid.Parse("c6c6c6c6-7300-4000-8000-c6c6c6c6c6c6")) earlier with CreatedAt = earlier }

            let disabledWithLiveSlots = { owningBranch with LatestSave = liveSave; LatestCheckpoint = liveCheckpoint; LatestCommit = liveCommit }

            let! projected, _ =
                projectWith
                    disabledWithLiveSlots
                    None
                    disabledWithLiveSlots
                    (projectionReconstructionReferenceTypes disabledWithLiveSlots)
                    []
                    [ liveSave; liveCheckpoint; liveCommit ]

            let emptyDisabledTypes = projectionReconstructionReferenceTypes owningBranch

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(liveSave))
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(liveCheckpoint))
                Assert.That(projected.LatestCommit, Is.EqualTo(liveCommit))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Save))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Checkpoint))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Commit)))
        }

/// Proves Connect boundary selection follows durable branch-event order instead of Reference timestamps.
[<Parallelizable(ParallelScope.All)>]
type ReferenceMaterializationBoundarySelectionTests() =
    let repositoryId = Guid.Parse("11111111-8020-4000-8000-111111111111")
    let branchId = Guid.Parse("22222222-8020-4000-8000-222222222222")

    let candidate position referenceId directoryId referenceType establishesBranchBase : Grace.Server.Branch.ReferenceMaterializationBoundaryCandidate =
        {
            EventPosition = position
            RepositoryId = repositoryId
            BranchId = branchId
            Reference =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryId
                    Sha256Hash = Sha256Hash $"sha-{position}"
                    Blake3Hash = Blake3Hash $"blake3-{position}"
                    ReferenceType = referenceType
                    CreatedAt = Instant.FromUnixTimeSeconds(100L - position)
                }
            EstablishesBranchBase = establishesBranchBase
            EligibleForWatchReplay =
                not establishesBranchBase
                && (referenceType = ReferenceType.Save
                    || referenceType = ReferenceType.Commit
                    || referenceType = ReferenceType.Checkpoint)
        }

    /// A later event wins even when its wall-clock timestamp is older.
    [<Test>]
    member _.ReferenceTypeSelectionUsesEventPosition() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.ReferenceType <- "Save"
        let olderId = Guid.Parse("33333333-8020-4000-8000-333333333333")
        let laterId = Guid.Parse("44444444-8020-4000-8000-444444444444")
        let laterRoot = Guid.Parse("55555555-8020-4000-8000-555555555555")

        let result =
            Grace.Server.Branch.trySelectReferenceMaterializationBoundary
                parameters
                [|
                    candidate 2L olderId (Guid.NewGuid()) ReferenceType.Save false
                    candidate 7L laterId laterRoot ReferenceType.Save false
                |]

        Assert.That(result.IsSome, Is.True)
        Assert.That(result.Value.DirectoryId, Is.EqualTo(laterRoot))
        Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:7"))

    /// Cross-root selectors cannot receive a cursor for an unrelated branch event.
    [<Test>]
    member _.UnknownDirectorySelectionHasNoBoundary() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.DirectoryVersionId <- Guid.Parse("66666666-8020-4000-8000-666666666666")

        let result =
            Grace.Server.Branch.trySelectReferenceMaterializationBoundary
                parameters
                [|
                    candidate 3L (Guid.NewGuid()) (Guid.Parse("77777777-8020-4000-8000-777777777777")) ReferenceType.Commit false
                |]

        Assert.That(result, Is.EqualTo(None))

    /// Default selection prefers the latest promotion, then the branch base recorded by Created or Rebased.
    [<Test>]
    member _.DefaultSelectionUsesPromotionThenBranchBase() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        let branchBase = candidate 0L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Commit true
        let promotion = candidate 5L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Promotion false
        let laterSave = candidate 7L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Save false

        let promoted = Grace.Server.Branch.trySelectReferenceMaterializationBoundary parameters [| branchBase; promotion; laterSave |]
        let basedOnly = Grace.Server.Branch.trySelectReferenceMaterializationBoundary parameters [| branchBase |]

        Assert.That(promoted.Value.DirectoryId, Is.EqualTo(promotion.Reference.DirectoryId))
        Assert.That(promoted.Value.EventCursor, Is.EqualTo("branch-event-v1:5"))
        Assert.That(basedOnly.Value.DirectoryId, Is.EqualTo(branchBase.Reference.DirectoryId))

    /// A stale Reference cache cannot override the durable DirectoryVersion hashes in the Connect materialization boundary.
    [<Test>]
    member _.MaterializationBoundaryUsesCanonicalDurableDirectoryVersionHashes() =
        let selected = candidate 8L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Promotion false

        let staleBoundary = Grace.Server.Branch.trySelectReferenceMaterializationBoundary (GetReferenceMaterializationBoundaryParameters()) [| selected |]

        let canonicalDirectoryVersion =
            DirectoryVersion.CreateWithHashes
                selected.Reference.DirectoryId
                (Guid.Parse("33333333-8020-4000-8000-333333333333"))
                (Guid.Parse("44444444-8020-4000-8000-444444444444"))
                repositoryId
                RootDirectoryPath
                (Sha256Hash "canonical-sha256")
                (Blake3Hash "canonical-blake3")
                (List<DirectoryVersionId>())
                (List<FileVersion>())
                0L

        let result =
            staleBoundary
            |> Option.bind (fun boundary -> Grace.Server.Branch.tryCreateCanonicalReferenceMaterializationBoundary boundary canonicalDirectoryVersion)

        Assert.That(result.IsSome, Is.True)
        Assert.That(staleBoundary.Value.Sha256Hash, Is.Not.EqualTo(canonicalDirectoryVersion.Sha256Hash))
        Assert.That(staleBoundary.Value.Blake3Hash, Is.Not.EqualTo(canonicalDirectoryVersion.Blake3Hash))
        Assert.That(result.Value.RepositoryId, Is.EqualTo(selected.RepositoryId))
        Assert.That(result.Value.BranchId, Is.EqualTo(selected.BranchId))
        Assert.That(result.Value.DirectoryId, Is.EqualTo(canonicalDirectoryVersion.DirectoryVersionId))
        Assert.That(result.Value.Sha256Hash, Is.EqualTo(canonicalDirectoryVersion.Sha256Hash))
        Assert.That(result.Value.Blake3Hash, Is.EqualTo(canonicalDirectoryVersion.Blake3Hash))
        Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:8"))

    /// A boundary cannot be returned when the durable DirectoryVersion violates the selected root contract.
    [<Test>]
    member _.MaterializationBoundaryRejectsInvalidDurableDirectoryVersion() =
        let selected = candidate 9L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Promotion false

        let selectedBoundary = Grace.Server.Branch.trySelectReferenceMaterializationBoundary (GetReferenceMaterializationBoundaryParameters()) [| selected |]

        let invalidCases =
            [|
                "mismatched directory identity", (fun (directoryVersion: DirectoryVersion) -> directoryVersion.DirectoryVersionId <- Guid.NewGuid())
                "mismatched repository", (fun directoryVersion -> directoryVersion.RepositoryId <- Guid.NewGuid())
                "empty directory identity", (fun directoryVersion -> directoryVersion.DirectoryVersionId <- DirectoryVersionId.Empty)
                "non-root path", (fun directoryVersion -> directoryVersion.RelativePath <- "src")
                "empty SHA-256", (fun directoryVersion -> directoryVersion.Sha256Hash <- Sha256Hash String.Empty)
                "empty BLAKE3", (fun directoryVersion -> directoryVersion.Blake3Hash <- Blake3Hash String.Empty)
            |]

        for caseName, invalidate in invalidCases do
            let directoryVersion =
                DirectoryVersion.CreateWithHashes
                    selected.Reference.DirectoryId
                    (Guid.Parse("33333333-8020-4000-8000-333333333333"))
                    (Guid.Parse("44444444-8020-4000-8000-444444444444"))
                    repositoryId
                    RootDirectoryPath
                    (Sha256Hash "durable-sha256")
                    (Blake3Hash "durable-blake3")
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            invalidate directoryVersion

            let result =
                selectedBoundary
                |> Option.bind (fun boundary -> Grace.Server.Branch.tryCreateCanonicalReferenceMaterializationBoundary boundary directoryVersion)

            Assert.That(result, Is.EqualTo(None), caseName)

    /// The latest exact eligible local root tuple wins even when an earlier eligible event has the same immutable root.
    [<Test>]
    member _.MissingCursorResolutionUsesLatestExactEligibleRootTuple() =
        let matching = candidate 3L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Save false
        let laterDuplicate = { matching with EventPosition = 4L; Reference = { matching.Reference with ReferenceId = Guid.NewGuid() } }
        let parameters = ResolveReferenceEventBoundaryParameters()
        parameters.DirectoryVersionId <- matching.Reference.DirectoryId
        parameters.Sha256Hash <- matching.Reference.Sha256Hash
        parameters.Blake3Hash <- matching.Reference.Blake3Hash

        let result = Grace.Server.Branch.tryResolveReferenceEventBoundary repositoryId branchId parameters 6 [| matching; laterDuplicate |]

        Assert.That(result.IsSome, Is.True)
        Assert.That(result.Value.DirectoryId, Is.EqualTo(matching.Reference.DirectoryId))
        Assert.That(result.Value.Sha256Hash, Is.EqualTo(matching.Reference.Sha256Hash))
        Assert.That(result.Value.Blake3Hash, Is.EqualTo(matching.Reference.Blake3Hash))
        Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:4"))

    /// Exact roots carried only by ineligible or branch-base events establish the immutable snapshot tail.
    [<Test>]
    member _.MissingCursorResolutionBaselinesExactIneligibleAndParentBaseRoots() =
        let cases =
            [|
                ReferenceType.Tag, false
                ReferenceType.Promotion, false
                ReferenceType.External, false
                ReferenceType.Commit, true
                ReferenceType.Rebase, true
            |]

        for referenceType, establishesBranchBase in cases do
            let ineligible = candidate 2L (Guid.NewGuid()) (Guid.NewGuid()) referenceType establishesBranchBase
            let parameters = ResolveReferenceEventBoundaryParameters()
            parameters.DirectoryVersionId <- ineligible.Reference.DirectoryId
            parameters.Sha256Hash <- ineligible.Reference.Sha256Hash
            parameters.Blake3Hash <- ineligible.Reference.Blake3Hash

            let result = Grace.Server.Branch.tryResolveReferenceEventBoundary repositoryId branchId parameters 6 [| ineligible |]

            Assert.That(result.IsSome, Is.True)
            Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:5"), $"{referenceType}, base={establishesBranchBase}")

    /// An unmatched local root is preserved while the same immutable snapshot tail becomes its conservative boundary.
    [<Test>]
    member _.MissingCursorResolutionUsesConservativeSnapshotBaseline() =
        let parameters = ResolveReferenceEventBoundaryParameters()
        parameters.DirectoryVersionId <- Guid.Parse("88888888-8040-4000-8000-888888888888")
        parameters.Sha256Hash <- Sha256Hash "local-unmatched-sha"
        parameters.Blake3Hash <- Blake3Hash "local-unmatched-blake3"

        let result =
            Grace.Server.Branch.tryResolveReferenceEventBoundary
                repositoryId
                branchId
                parameters
                6
                [|
                    candidate 3L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Save false
                |]

        Assert.That(result.IsSome, Is.True)
        Assert.That(result.Value.DirectoryId, Is.EqualTo(parameters.DirectoryVersionId))
        Assert.That(result.Value.Sha256Hash, Is.EqualTo(parameters.Sha256Hash))
        Assert.That(result.Value.Blake3Hash, Is.EqualTo(parameters.Blake3Hash))
        Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:5"))

    /// Empty branch history cannot invent an opaque cursor for an otherwise complete local root tuple.
    [<Test>]
    member _.MissingCursorResolutionLeavesEmptyHistoryUnresolved() =
        let parameters = ResolveReferenceEventBoundaryParameters()
        parameters.DirectoryVersionId <- Guid.NewGuid()
        parameters.Sha256Hash <- Sha256Hash "empty-history-sha"
        parameters.Blake3Hash <- Blake3Hash "empty-history-blake3"

        let result = Grace.Server.Branch.tryResolveReferenceEventBoundary repositoryId branchId parameters 0 Array.empty

        Assert.That(result, Is.EqualTo(None))

    /// A matching tuple from another branch cannot authorize recovery in the requested branch.
    [<Test>]
    member _.MissingCursorResolutionRejectsCrossBranchMatch() =
        let otherBranchId = Guid.Parse("99999999-8040-4000-8000-999999999999")
        let localRoot = candidate 2L (Guid.NewGuid()) (Guid.NewGuid()) ReferenceType.Commit false

        let crossBranch = { localRoot with BranchId = otherBranchId; Reference = { localRoot.Reference with BranchId = otherBranchId } }

        let parameters = ResolveReferenceEventBoundaryParameters()
        parameters.DirectoryVersionId <- localRoot.Reference.DirectoryId
        parameters.Sha256Hash <- localRoot.Reference.Sha256Hash
        parameters.Blake3Hash <- localRoot.Reference.Blake3Hash

        let result = Grace.Server.Branch.tryResolveReferenceEventBoundary repositoryId branchId parameters 6 [| crossBranch |]

        Assert.That(result.IsSome, Is.True)
        Assert.That(result.Value.EventCursor, Is.EqualTo("branch-event-v1:5"))

/// Proves Watch replay is closed by one immutable branch-event snapshot and server-owned cursor interpretation.
[<Parallelizable(ParallelScope.All)>]
type ReferenceEventReplayTests() =
    let repositoryId = Guid.Parse("11111111-8030-4000-8000-111111111111")
    let branchId = Guid.Parse("22222222-8030-4000-8000-222222222222")

    /// Builds a durable Branch event with deterministic Reference and root identity.
    let referenceEvent position referenceType =
        let referenceId = Guid.Parse($"{position + 10:D8}-8030-4000-8000-222222222222")
        let directoryId = Guid.Parse($"{position + 20:D8}-8030-4000-8000-222222222222")

        let reference =
            { ReferenceDto.Default with
                ReferenceId = referenceId
                OwnerId = Guid.Parse("33333333-8030-4000-8000-333333333333")
                OrganizationId = Guid.Parse("44444444-8030-4000-8000-444444444444")
                RepositoryId = repositoryId
                BranchId = branchId
                DirectoryId = directoryId
                Sha256Hash = Sha256Hash $"sha-{position}"
                Blake3Hash = Blake3Hash $"blake3-{position}"
                ReferenceType = referenceType
                ReferenceText = ReferenceText $"reference-{position}"
            }

        let event =
            match referenceType with
            | ReferenceType.Commit -> BranchEventType.Committed(reference, directoryId, reference.Sha256Hash, reference.Blake3Hash, reference.ReferenceText)
            | ReferenceType.Checkpoint ->
                BranchEventType.Checkpointed(reference, directoryId, reference.Sha256Hash, reference.Blake3Hash, reference.ReferenceText)
            | ReferenceType.Save -> BranchEventType.Saved(reference, directoryId, reference.Sha256Hash, reference.Blake3Hash, reference.ReferenceText)
            | ReferenceType.Tag -> BranchEventType.Tagged(reference, directoryId, reference.Sha256Hash, reference.Blake3Hash, reference.ReferenceText)
            | _ -> invalidArg (nameof referenceType) "Unsupported replay test Reference type."

        ({ Event = event; Metadata = EventMetadata.New $"correlation-{position}" GraceSystemUser }: BranchEvent)

    /// Eligible events preserve durable order and exact positions while ineligible events still close the scanned range.
    [<Test>]
    member _.EligibleEventsRemainOrderedAcrossIneligibleEvents() =
        let events =
            [|
                referenceEvent 0 ReferenceType.Tag
                referenceEvent 1 ReferenceType.Save
                referenceEvent 2 ReferenceType.Commit
                ({ Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "correlation-3" GraceSystemUser }: BranchEvent)
                referenceEvent 4 ReferenceType.Checkpoint
            |]

        let result = Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId "branch-event-v1:0" events

        match result with
        | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")
        | Ok replay ->
            Assert.That(
                replay.Events
                |> Array.map (fun replayEvent -> replayEvent.EventCursor)
                |> String.concat "|",
                Is.EqualTo("branch-event-v1:1|branch-event-v1:2|branch-event-v1:4")
            )

            Assert.That(
                replay.Events
                |> Array.map (fun replayEvent -> string replayEvent.Reference.ReferenceType)
                |> String.concat "|",
                Is.EqualTo("ReferenceType.Save|ReferenceType.Commit|ReferenceType.Checkpoint")
            )

            Assert.That(replay.ScannedThroughCursor, Is.EqualTo("branch-event-v1:4"))

    /// A publication-failed Reference retry appends its absent replay transition once at the durable Branch order boundary.
    [<Test>]
    member _.MatchingRetryRepairReplaysExactlyOnceInDurableOrder() =
        let events =
            ResizeArray<BranchEvent>(
                [
                    referenceEvent 0 ReferenceType.Tag
                    referenceEvent 1 ReferenceType.Commit
                ]
            )

        let repaired = referenceEvent 2 ReferenceType.Save

        if shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry repaired.Event events then
            events.Add repaired

        if shouldRepairMatchingRetryBranchEvent ReferenceOperationDisposition.MatchingRetry repaired.Event events then
            events.Add repaired

        match Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId "branch-event-v1:0" events with
        | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")
        | Ok replay ->
            Assert.That(replay.Events, Has.Length.EqualTo(2))

            Assert.That(
                replay.Events
                |> Array.map (fun replayEvent -> $"{replayEvent.EventCursor}:{replayEvent.Reference.ReferenceType}")
                |> String.concat "|",
                Is.EqualTo("branch-event-v1:1:ReferenceType.Commit|branch-event-v1:2:ReferenceType.Save")
            )

            Assert.That(replay.ScannedThroughCursor, Is.EqualTo("branch-event-v1:2"))

    /// An empty eligible interval advances only to the exact end of the immutable scanned snapshot.
    [<Test>]
    member _.EmptyEligibleIntervalReturnsScannedThroughClosure() =
        let events =
            [|
                referenceEvent 0 ReferenceType.Save
                referenceEvent 1 ReferenceType.Tag
                ({ Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "correlation-2" GraceSystemUser }: BranchEvent)
            |]

        match Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId "branch-event-v1:0" events with
        | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")
        | Ok replay ->
            Assert.That(replay.Events, Is.Empty)
            Assert.That(replay.ScannedThroughCursor, Is.EqualTo("branch-event-v1:2"))

    /// Cursor syntax, version, future position, and scope are rejected without a partial replay response.
    [<TestCase("not-a-cursor", ReferenceReplayCursorFailure.Malformed)>]
    [<TestCase("branch-event-v2:0", ReferenceReplayCursorFailure.UnsupportedVersion)>]
    [<TestCase("branch-event-v1:9", ReferenceReplayCursorFailure.Future)>]
    member _.InvalidCursorIsTyped(cursor, expectedFailure: int) =
        let result =
            Grace.Server.Branch.replayReferenceEventsAfterCursor
                repositoryId
                branchId
                repositoryId
                branchId
                cursor
                [|
                    referenceEvent 0 ReferenceType.Save
                |]

        match result with
        | Ok _ -> Assert.Fail("Expected cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(enum<ReferenceReplayCursorFailure> expectedFailure))

    /// Cursor scope is validated separately from its opaque position token.
    [<Test>]
    member _.CrossScopeCursorIsTyped() =
        let events =
            [|
                referenceEvent 0 ReferenceType.Save
            |]

        let crossRepository = Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId (Guid.NewGuid()) branchId "branch-event-v1:0" events

        let crossBranch = Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId (Guid.NewGuid()) "branch-event-v1:0" events

        match crossRepository with
        | Ok _ -> Assert.Fail("Expected repository-scoped cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(ReferenceReplayCursorFailure.RepositoryMismatch))

        match crossBranch with
        | Ok _ -> Assert.Fail("Expected branch-scoped cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(ReferenceReplayCursorFailure.BranchMismatch))

/// Wraps Library test storage so a proof can fail every write of one record type, as a crash or a lost storage call
/// would at that step of a Library turn, and can count the storage reads and writes a call makes.
type private FailingLibraryStorage(inner: IGrainStorage) =
    member val FailWritesOf: string option = None with get, set

    /// Every storage read and write since the log was last cleared, as "read <record type>" or "write <record type>".
    member val Calls = List<string>()

    interface IGrainStorage with
        member this.ReadStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) =
            this.Calls.Add $"read {grainType}"
            inner.ReadStateAsync(grainType, grainId, state)

        member this.WriteStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) =
            this.Calls.Add $"write {grainType}"

            if this.FailWritesOf = Some grainType then
                Task.FromException(InvalidOperationException($"Simulated {grainType} write failure."))
            else
                inner.WriteStateAsync(grainType, grainId, state)

        member _.ClearStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) = inner.ClearStateAsync(grainType, grainId, state)

/// A Branch grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedBranchActor =
    inherit Grace.Actors.Interfaces.IBranchActor
    inherit Orleans.IGrainBase

/// One page of Cosmos query results.
type CosmosQueryPage<'T>(items: 'T array) =
    inherit Microsoft.Azure.Cosmos.FeedResponse<'T>()
    override _.ContinuationToken = null
    override _.Count = items.Length
    override _.IndexMetrics = String.Empty
    override _.GetEnumerator() = (items :> seq<'T>).GetEnumerator()
    override _.Headers = Microsoft.Azure.Cosmos.Headers()
    override _.Resource = items :> seq<'T>
    override _.StatusCode = Net.HttpStatusCode.OK
    override _.Diagnostics = null

/// A Cosmos query that returns its results in one page.
type CosmosQueryPages<'T>(items: 'T array) =
    inherit Microsoft.Azure.Cosmos.FeedIterator<'T>()
    let mutable served = false
    override _.HasMoreResults = not served

    override _.ReadNextAsync(_cancellationToken) =
        served <- true
        Task.FromResult(CosmosQueryPage<'T>(items) :> Microsoft.Azure.Cosmos.FeedResponse<'T>)

/// The results a query-only Cosmos container returns, and the query text it received.
type CosmosQueryResults() =
    /// The items every query returns.
    static member val Items: obj array = Array.empty with get, set

    /// The text of each query received, in order.
    static member val Queries = List<string>()

    /// Answers one query with the stored items.
    static member Query<'T>(query: Microsoft.Azure.Cosmos.QueryDefinition) : Microsoft.Azure.Cosmos.FeedIterator<'T> =
        CosmosQueryResults.Queries.Add query.QueryText
        new CosmosQueryPages<'T>(CosmosQueryResults.Items |> Array.map unbox<'T>) :> Microsoft.Azure.Cosmos.FeedIterator<'T>

/// Builds a Cosmos container that answers item queries by QueryDefinition from CosmosQueryResults, so a server route that
/// queries stored grain state directly can run in process. Every other Container member throws NotSupportedException.
/// Container has dozens of abstract members, so the subclass is generated rather than written out.
module CosmosQueryContainer =
    open System.Reflection.Emit

    /// Replaces a method's own generic parameters in a type with the override's.
    let rec private substitute (overrideParameters: Type array) (parameterType: Type) : Type =
        if parameterType.IsGenericMethodParameter then
            overrideParameters[parameterType.GenericParameterPosition]
        elif parameterType.IsArray then
            (substitute overrideParameters (parameterType.GetElementType()))
                .MakeArrayType()
        elif parameterType.IsGenericType then
            parameterType
                .GetGenericTypeDefinition()
                .MakeGenericType(
                    parameterType.GetGenericArguments()
                    |> Array.map (substitute overrideParameters)
                )
        else
            parameterType

    let private containerType =
        lazy
            (let container = typeof<Microsoft.Azure.Cosmos.Container>
             let name = AssemblyName("Grace.Server.Unit.Tests.CosmosQueryContainer")
             let assembly = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run)

             let typeBuilder =
                 assembly
                     .DefineDynamicModule(name.Name)
                     .DefineType("QueryOnlyContainer", TypeAttributes.Public ||| TypeAttributes.Sealed, container)

             let baseConstructor = container.GetConstructor(BindingFlags.Instance ||| BindingFlags.NonPublic, null, Type.EmptyTypes, null)
             let constructor = typeBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes)
             let constructorIl = constructor.GetILGenerator()
             constructorIl.Emit(OpCodes.Ldarg_0)
             constructorIl.Emit(OpCodes.Call, baseConstructor)
             constructorIl.Emit(OpCodes.Ret)

             let notSupported = typeof<NotSupportedException>.GetConstructor ([| typeof<string> |])
             let query = typeof<CosmosQueryResults>.GetMethod ("Query")

             for abstractMethod in
                 container.GetMethods(BindingFlags.Instance ||| BindingFlags.Public)
                 |> Array.filter (fun methodInfo -> methodInfo.IsAbstract) do
                 let methodBuilder =
                     typeBuilder.DefineMethod(
                         abstractMethod.Name,
                         MethodAttributes.Public
                         ||| MethodAttributes.Virtual
                         ||| MethodAttributes.HideBySig,
                         abstractMethod.CallingConvention
                     )

                 let overrideParameters =
                     if abstractMethod.IsGenericMethodDefinition then
                         methodBuilder.DefineGenericParameters(
                             abstractMethod.GetGenericArguments()
                             |> Array.map (fun parameter -> parameter.Name)
                         )
                         |> Array.map (fun parameter -> parameter :> Type)
                     else
                         Array.empty

                 let parameters = abstractMethod.GetParameters()
                 methodBuilder.SetReturnType(substitute overrideParameters abstractMethod.ReturnType)

                 methodBuilder.SetParameters(
                     parameters
                     |> Array.map (fun parameter -> substitute overrideParameters parameter.ParameterType)
                 )

                 let il = methodBuilder.GetILGenerator()

                 if abstractMethod.Name = "GetItemQueryIterator"
                    && parameters[0].ParameterType = typeof<Microsoft.Azure.Cosmos.QueryDefinition> then
                     il.Emit(OpCodes.Ldarg_1)
                     il.Emit(OpCodes.Call, query.MakeGenericMethod(overrideParameters))
                     il.Emit(OpCodes.Ret)
                 else
                     il.Emit(OpCodes.Ldstr, $"The query-only Cosmos container doesn't support {abstractMethod.Name}.")
                     il.Emit(OpCodes.Newobj, notSupported)
                     il.Emit(OpCodes.Throw)

                 typeBuilder.DefineMethodOverride(methodBuilder, abstractMethod)

             typeBuilder.CreateType())

    /// Creates a container whose item queries return CosmosQueryResults.Items.
    let create () = Activator.CreateInstance(containerType.Value) :?> Microsoft.Azure.Cosmos.Container

/// #1114 proof of the Library anchor's read and restart behavior. The anchor names only committed Library state, comes
/// back unchanged from durable state after either actor restarts, and adds no new way for Reference creation to fail.
[<NonParallelizable>]
type ReferenceLibraryAnchorProofTests() =

    // Server and Library code read Azure settings once per process; Local mode needs none, as other server unit tests use.
    do Environment.SetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment, "Local")

    let repositoryId = Guid.Parse("c3d0a1b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d")
    let ownerId = Guid.Parse("d4e1b2c5-6f70-4b8c-9dae-1f2a3b4c5d6e")
    let organizationId = Guid.Parse("e5f2c3d6-7081-4c9d-aebf-2a3b4c5d6e7f")
    let branchId = Guid.Parse("f6031d4e-8192-4dae-bfc0-3b4c5d6e7f80")
    let referenceId = Guid.Parse("07142e5f-92a3-4ebf-80d1-4c5d6e7f8091")
    let directoryVersionId = Guid.Parse("18253f60-a3b4-4fc0-91e2-5d6e7f8091a2")
    let sha256Hash = Sha256Hash "anchor-proof-sha256"
    let blake3Hash = Blake3Hash "anchor-proof-blake3"
    let timestamp = Instant.FromUtc(2026, 12, 6, 9, 0)
    let controlType = "Grace.Library.Control.v2"
    let changeType = "Grace.Library.Change.v2"

    /// The anchor a Created event stores when its creation path read the Library catalog.
    let anchoredWith (anchor: Grace.Types.Library.LibraryAnchor) = System.Text.Json.Serialization.Include anchor

    let authorization: Grace.Types.Library.LibraryWriteAuthorization =
        { OwnerId = Guid.Empty; OrganizationId = Guid.Empty; Principals = Array.empty; EffectiveClaims = Array.empty }

    /// The catalog a repository has after its one Library, "Library", was added.
    let catalog: Grace.Types.Library.LibraryCatalogDto =
        {
            RepositoryId = repositoryId
            Version = Guid.Parse("29364071-b4c5-4fd1-a2f3-6e7f8091a2b3")
            Libraries = [| "Library" |]
            CreatedAt = timestamp
            CreatedBy = "user:test"
            PreviousVersion = None
        }

    /// Durable Library state with that catalog and no accepted change yet.
    let seededStorage () =
        let storage = LibraryMemoryTestStorage()

        storage.Store(
            controlType,
            repositoryId.ToString("D"),
            ({ SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }: Grace.Types.Library.LibraryControlDocument)
        )

        FailingLibraryStorage(storage), storage

    /// Activates a fresh RepositoryLibraryActor over durable storage, as Orleans does for a first call or after a restart.
    let activate (storage: IGrainStorage) =
        task {
            let services = ServiceCollection()

            for storageName in
                [|
                    Grace.Actors.LibraryRecords.ControlStorageName
                    Grace.Actors.LibraryRecords.ChangesStorageName
                    Grace.Actors.LibraryRecords.CurrentStorageName
                    Grace.Actors.LibraryRecords.ReceiptsStorageName
                    Grace.Actors.LibraryRecords.BaselinesStorageName
                |] do
                services.AddKeyedSingleton<IGrainStorage>(storageName, storage)
                |> ignore

            let provider = services.BuildServiceProvider()

            let authorize =
                Func<RepositoryId, Grace.Types.Library.LibraryWriteAuthorization, CancellationToken, Task<Grace.Types.Authorization.PermissionCheckResult>>
                    (fun _ _ _ -> Task.FromResult(Grace.Types.Authorization.Allowed "test"))

            let actor = Grace.Actors.RepositoryLibraryActor(provider, null, authorize, Array.create 32 7uy)
            let context = DispatchProxy.Create<IGrainContext, LibraryTestGrainContextProxy>()

            (context :?> LibraryTestGrainContextProxy).GrainId <- GrainId.Create(
                GrainType.Create("Grace.RepositoryLibraryActor"),
                GrainIdKeyExtensions.CreateGuidKey(repositoryId)
            )

            typeof<Orleans.Grain>
                .GetProperty(
                    "GrainContext",
                    BindingFlags.Instance
                    ||| BindingFlags.Public
                    ||| BindingFlags.NonPublic
                )
                .SetValue(actor, context)

            do! actor.OnActivateAsync(CancellationToken.None)
            return actor :> Grace.Actors.Interfaces.IRepositoryLibraryActor
        }

    /// Creates one folder at the Library root: one Library change.
    let createFolder (name: string) =
        Grace.Types.Library.LibraryChangeCommand.CreateDirectory(
            Guid.NewGuid(),
            $"create-{name}",
            { Kind = "root"; LibraryPath = Some "Library"; ItemId = None },
            name
        )

    /// Reads the durable control record back.
    let durableControl (storage: LibraryMemoryTestStorage) =
        storage
            .TryGet<Grace.Types.Library.LibraryControlDocument>(
                controlType,
                repositoryId.ToString("D")
            )
            .Value

    /// Runs a call that must fail, and returns its exception.
    let failureOf (call: unit -> Task<'T>) =
        task {
            try
                let! value = call ()
                return failwith $"Expected the call to fail, but it returned {value}."
            with
            | ex -> return ex
        }

    /// Runs a Save request through the real Branch command pipeline, with the given Library read standing in for the
    /// catalog read. Returns the status, the response body, and whether a Branch command was built.
    let saveThroughPipeline (readLibrary: string seq -> Task<string option * Grace.Types.Library.LibraryAnchor>) =
        task {
            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("anchor-failure-proof")).Start()

            try
                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                        .BuildServiceProvider()

                let parameters = CreateReferenceParameters()
                parameters.OwnerId <- string ownerId
                parameters.OrganizationId <- string organizationId
                parameters.RepositoryId <- string repositoryId
                parameters.BranchId <- string branchId
                parameters.ReferenceId <- referenceId
                parameters.DirectoryVersionId <- directoryVersionId
                parameters.Message <- "anchored save"
                parameters.CorrelationId <- "anchor-failure-proof"

                let context = DefaultHttpContext()
                context.RequestServices <- services
                context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-failure-proof"
                context.Items[ "Command" ] <- "Save"

                context.Items[ nameof GraceIds ] <-
                    { GraceIds.Default with
                        OwnerId = ownerId
                        OwnerIdString = string ownerId
                        OrganizationId = organizationId
                        OrganizationIdString = string organizationId
                        RepositoryId = repositoryId
                        RepositoryIdString = string repositoryId
                        BranchId = branchId
                        BranchIdString = string branchId
                        HasOwner = true
                        HasOrganization = true
                        HasRepository = true
                        HasBranch = true
                    }

                context.Request.ContentType <- "application/json"
                context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
                use response = new MemoryStream()
                context.Response.Body <- response

                let root =
                    DirectoryVersion.CreateWithHashes
                        directoryVersionId
                        ownerId
                        organizationId
                        repositoryId
                        RootDirectoryPath
                        sha256Hash
                        blake3Hash
                        (List<DirectoryVersionId>())
                        (List<FileVersion>())
                        0L

                let mutable built = false

                let command (_: CreateReferenceParameters) =
                    task {
                        let! branchCommand =
                            Grace.Server.Branch.libraryCheckedReferenceCommand
                                context
                                readLibrary
                                BranchCommand.Save
                                referenceId
                                root
                                [ "."; "Library/notes.txt" ]
                                (ReferenceText "anchored save")
                                "anchor-failure-proof"

                        built <- true
                        return branchCommand
                    }
                    |> ValueTask<BranchCommand>

                let! _ = Grace.Server.Branch.processCommand context (fun (_: CreateReferenceParameters) -> [||]) command
                return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), built
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
        }

    /// (a) A Library change whose turn stopped after its decision was saved isn't committed. While it can't be finished,
    /// the anchored read fails rather than naming it; once it is finished, the read names it, and only then.
    [<Test>]
    member _.AnchorNamesASavedLibraryChangeOnlyAfterItIsCommitted() =
        task {
            let storage, memory = seededStorage ()
            let! actor = activate storage

            storage.FailWritesOf <- Some changeType
            let! submitFailure = failureOf (fun () -> actor.Submit (createFolder "photos") "user:test" authorization "corr-crash-after-reserve")
            let saved = durableControl memory

            let! readFailure = failureOf (fun () -> actor.GetAnchoredCatalog "anchor-while-unfinished")
            let stillSaved = durableControl memory

            storage.FailWritesOf <- None
            let! anchored = actor.GetAnchoredCatalog "anchor-after-finish"
            let committed = durableControl memory

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(submitFailure.Message, Does.Contain("Simulated Grace.Library.Change.v2 write failure."))
                    Assert.That(saved.Pending.IsSome, Is.True, "The decision was saved before the journal write failed.")
                    Assert.That(saved.CommittedCursor, Is.EqualTo(0L))

                    Assert.That(
                        readFailure.Message,
                        Does.Contain("Simulated Grace.Library.Change.v2 write failure."),
                        "The read never names the unfinished change."
                    )

                    Assert.That(stillSaved.CommittedCursor, Is.EqualTo(0L))
                    Assert.That(committed.Pending.IsNone, Is.True)
                    Assert.That(committed.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 1L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (a) A Library change that fails before its decision is saved, or is rejected, never moves the anchor, even in the
    /// activation that decided it.
    [<Test>]
    member _.AnchorIgnoresLibraryChangesThatNeverCommitted() =
        task {
            let storage, memory = seededStorage ()
            let! actor = activate storage

            storage.FailWritesOf <- Some controlType
            let! reserveFailure = failureOf (fun () -> actor.Submit (createFolder "photos") "user:test" authorization "corr-reserve-fails")
            storage.FailWritesOf <- None

            let missingItem = Guid.NewGuid()

            let deleteMissing =
                Grace.Types.Library.LibraryChangeCommand.Delete(
                    Guid.NewGuid(),
                    "delete-missing",
                    missingItem,
                    { ItemId = missingItem; ExpectedNamespaceVersion = Guid.NewGuid() },
                    None
                )

            let! rejected = actor.Submit deleteMissing "user:test" authorization "corr-rejected"
            let! anchored = actor.GetAnchoredCatalog "anchor-after-failures"

            let outcome =
                match rejected with
                | Ok receipt -> receipt.Outcome
                | Error reason -> reason

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(reserveFailure.Message, Does.Contain("Simulated Grace.Library.Control.v2 write failure."))
                    Assert.That(outcome, Is.EqualTo(Grace.Types.Library.OutcomeKind.Rejected), $"{rejected}")

                    Assert.That(
                        durableControl memory,
                        Is.EqualTo(
                            ({ SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }: Grace.Types.Library.LibraryControlDocument)
                        )
                    )

                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 0L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (b) After the Library actor restarts, a fresh activation reads the same committed cursor and catalog version from
    /// durable state, not a reset cursor or an empty catalog version.
    [<Test>]
    member _.AnchorAfterLibraryRestartIsTheDurableCommittedState() =
        task {
            let storage, _ = seededStorage ()
            let! first = activate storage
            let! created = first.Submit (createFolder "photos") "user:test" authorization "corr-before-restart"

            let! added = first.ChangeCatalog true catalog.Version "Second" (Guid.NewGuid()) "add-second" "user:test" authorization true "corr-add-second"

            let! beforeRestart = first.GetAnchoredCatalog "anchor-before-restart"
            let! restarted = activate storage
            let! afterRestart = restarted.GetAnchoredCatalog "anchor-after-restart"

            let addedVersion =
                match added with
                | Ok result -> result.LibraryCatalog.Version
                | Error reason -> failwith $"Adding a Library failed: {reason}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(created |> Result.isOk, Is.True, $"{created}")
                    Assert.That(beforeRestart.Anchor, Is.EqualTo({ CommittedCursor = 1L; CatalogVersion = addedVersion }: Grace.Types.Library.LibraryAnchor))
                    Assert.That(afterRestart.Anchor, Is.EqualTo(beforeRestart.Anchor))
                    Assert.That(afterRestart.Anchor.CommittedCursor, Is.Not.EqualTo(0L))
                    Assert.That(afterRestart.Anchor.CatalogVersion, Is.Not.EqualTo(Guid.Empty)))
            )
        }

    /// (c) A Reference that reactivates loads its stored Created event with the anchor it was created with, and a retry
    /// that read a later anchor is still an exact retry, so the first anchor is the one kept. The anchor stays internal:
    /// the replayed Reference and the stored Branch event that embeds it carry no anchor. Each replay folds the stored
    /// events the way the actor's activation does, after the JSON round trip that grain storage takes.
    [<Test>]
    member _.ReferenceAndBranchRestartKeepTheFirstRecordedAnchor() =
        let first: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 3L; CatalogVersion = Guid.Parse("3a475182-c5d6-4fe2-b304-7f8091a2b3c4") }
        let later: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 5L; CatalogVersion = Guid.Parse("4b586293-d6e7-4f03-8415-8091a2b3c4d5") }

        let created: ReferenceEvent =
            {
                Event =
                    ReferenceEventType.Created(
                        referenceId,
                        ownerId,
                        organizationId,
                        repositoryId,
                        branchId,
                        directoryVersionId,
                        sha256Hash,
                        blake3Hash,
                        ReferenceType.Save,
                        ReferenceText "anchored save",
                        [],
                        anchoredWith first
                    )
                Metadata = EventMetadata.New "anchor-reference-created" "user:test"
            }

        let storedReferenceJson = Grace.Shared.Utilities.serialize (List<ReferenceEvent>([ created ]))
        let storedReferenceEvents = Grace.Shared.Utilities.deserialize<List<ReferenceEvent>> storedReferenceJson

        let storedAnchor =
            match storedReferenceEvents[0].Event with
            | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
            | other -> failwith $"Expected a Created event, got {other}."

        let replayedReference =
            storedReferenceEvents
            |> Seq.fold (fun referenceDto referenceEvent -> ReferenceDto.UpdateDto referenceEvent referenceDto) ReferenceDto.Default

        let retry =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                blake3Hash,
                ReferenceType.Save,
                ReferenceText "anchored save",
                [],
                Some later
            )

        let saved: BranchEvent =
            {
                Event = Saved(replayedReference, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "anchored save")
                Metadata = EventMetadata.New "anchor-branch-saved" GraceSystemUser
            }

        let storedBranchJson = Grace.Shared.Utilities.serialize (List<BranchEvent>([ saved ]))
        let storedBranchEvents = Grace.Shared.Utilities.deserialize<List<BranchEvent>> storedBranchJson

        let replayedBranch =
            storedBranchEvents
            |> Seq.fold (fun branchDto branchEvent -> branchDto |> BranchDto.UpdateDto branchEvent) BranchDto.Default

        Assert.Multiple(
            Action (fun () ->
                Assert.That(storedAnchor, Is.EqualTo(anchoredWith first))
                Assert.That(storedReferenceJson, Does.Contain("\"CommittedCursor\": 3"))
                Assert.That(classifyReferenceOperation retry (Some replayedReference), Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
                Assert.That(Grace.Shared.Utilities.serialize replayedReference, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                Assert.That(storedBranchJson, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                Assert.That(replayedBranch.LatestSave.ReferenceId, Is.EqualTo(referenceId))
                Assert.That(replayedBranch.LatestReference.ReferenceId, Is.EqualTo(referenceId)))
        )

    /// The Reference actor stores a Create command's anchor on the Created event it writes, and a command from a path
    /// that never read the catalog stores a Created event with none, which writes no anchor field at all.
    [<Test>]
    member _.CreateCommandStoresItsAnchorOnTheCreatedEventOnly() =
        let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 6L; CatalogVersion = catalog.Version }

        let command libraryAnchor =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                blake3Hash,
                ReferenceType.Save,
                ReferenceText "anchored save",
                [],
                libraryAnchor
            )

        let anchorOf eventType =
            match eventType with
            | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
            | other -> failwith $"Expected a Created event, got {other}."

        let anchored = Grace.Actors.Reference.createdEventFor (command (Some anchor))
        let unanchored = Grace.Actors.Reference.createdEventFor (command None)

        let storedUnanchored =
            Grace.Shared.Utilities.serialize ({ Event = unanchored; Metadata = EventMetadata.New "anchor-unanchored" "user:test" }: ReferenceEvent)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(anchorOf anchored, Is.EqualTo(anchoredWith anchor))

                Assert.That(
                    anchorOf unanchored,
                    Is.EqualTo(
                        System.Text.Json.Serialization.Skippable<Grace.Types.Library.LibraryAnchor>
                            .Skip
                    )
                )

                Assert.That(storedUnanchored, Does.Not.Contain("LibraryAnchor").IgnoreCase))
        )

    /// (d) A catalog read that fails fails the Save exactly as before: the request answers 500 with the read's own
    /// error, and no Branch command is built, so no Reference is written.
    [<Test>]
    member _.FailedCatalogReadFailsTheSaveBeforeAnyReferenceWrite() =
        task {
            let! status, body, built =
                saveThroughPipeline (fun _ ->
                    Task.FromException<string option * Grace.Types.Library.LibraryAnchor>(InvalidOperationException("Library catalog is not initialized.")))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(status, Is.EqualTo(StatusCodes.Status500InternalServerError), body)
                    Assert.That(body, Does.Contain("Library catalog is not initialized."))
                    Assert.That(built, Is.False, "No Branch command, so no Reference."))
            )
        }

    /// (d) A root holding a Library-owned path is rejected exactly as before: 400 with the same policy message, and the
    /// Branch command is never sent, so no Reference is written.
    [<Test>]
    member _.LibraryOwnedPathRejectsTheSaveWithTheSameErrorAndNoReference() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 2L; CatalogVersion = catalog.Version }
            let! status, body, built = saveThroughPipeline (fun _ -> Task.FromResult((Some "Library/notes.txt", anchor)))
            let error = Grace.Shared.Utilities.deserialize<GraceError> body

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(status, Is.EqualTo(StatusCodes.Status400BadRequest), body)

                    Assert.That(
                        error.Error,
                        Is.EqualTo("Path 'Library/notes.txt' belongs to the current Library policy and cannot be referenced as version-controlled content.")
                    )

                    Assert.That(built, Is.True, "The command is built, as on main, but the rejection stops it before the Branch actor."))
            )
        }

    /// (iii) The `/branch/getReference` body, written by the result writer that route uses, has exactly the Reference
    /// fields it had before anchors, even for a Reference whose Created event recorded an anchor.
    /// Those fields include the visibility fields #638 adds to ReferenceDto.
    [<Test>]
    member _.GetReferenceBodyCarriesNoLibraryAnchor() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 9L; CatalogVersion = catalog.Version }

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            ReferenceType.Save,
                            ReferenceText "anchored save",
                            [],
                            anchoredWith anchor
                        )
                    Metadata = EventMetadata.New "anchor-get-reference" "user:test"
                }

            let referenceDto = ReferenceDto.UpdateDto created ReferenceDto.Default

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            use activity = (new Activity("anchor-get-reference")).Start()
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-get-reference"
            use response = new MemoryStream()
            context.Response.Body <- response

            let! _ = Grace.Server.Services.result200Ok (GraceReturnValue.Create referenceDto "anchor-get-reference") context
            let body = Encoding.UTF8.GetString(response.ToArray())
            use json = System.Text.Json.JsonDocument.Parse(body)

            let returnedFields =
                json
                    .RootElement
                    .GetProperty("ReturnValue")
                    .EnumerateObject()
                |> Seq.map (fun property -> property.Name)
                |> Seq.toList

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK))

                    Assert.That(
                        returnedFields,
                        Is.EqualTo(
                            [
                                "Class"
                                "ReferenceId"
                                "OwnerId"
                                "OrganizationId"
                                "RepositoryId"
                                "BranchId"
                                "DirectoryId"
                                "Sha256Hash"
                                "Blake3Hash"
                                "ReferenceType"
                                "ReferenceText"
                                "Links"
                                "Visibility"
                                "Ownership"
                                "CreatorUserId"
                                "LastRevealOperationId"
                                "RevealedBy"
                                "RevealedAt"
                                "RevealReason"
                                "CreatedBy"
                                "CreatedAt"
                                "UpdatedAt"
                                "DeletedAt"
                                "DeleteReason"
                            ]
                        )
                    )

                    Assert.That(body, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                    Assert.That(body, Does.Not.Contain("CommittedCursor").IgnoreCase))
            )
        }

    /// (iv) The anchored read is the catalog read a save already made, not an extra one. Through the server's Library
    /// read, it replaces the one GetCatalog call with one GetAnchoredCatalog call and makes no other Library call. On an
    /// active Library grain with no pending decision, it costs exactly one control-record read and no write, the same
    /// as GetCatalog. Activation reads are outside this claim: the log is cleared after activation. So is the repair a
    /// saved pending decision triggers, which (a) proves. The server's Library read goes through the process-wide grain
    /// factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnchoredReadReplacesTheOneCatalogReadWithNoOtherLibraryCallOrWrite() =
        task {
            let calls = List<string>()

            let anchoredCatalog: Grace.Types.Library.LibraryAnchoredCatalogDto =
                { Catalog = catalog; Anchor = { CommittedCursor = 4L; CatalogVersion = catalog.Version } }

            let library =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor> (fun methodInfo _ ->
                    calls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "GetCatalog" -> box (Task.FromResult catalog)
                    | "GetAnchoredCatalog" -> box (Task.FromResult anchoredCatalog)
                    | name -> failwith $"Unexpected Library call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryLibraryActor> then
                        box library
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let paths =
                [
                    "."
                    "src/app.fs"
                    "Library/notes.txt"
                ]

            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let! mainPath = Grace.Server.Services.tryFindLibraryPath repositoryId "count-main-read" paths
                        let mainCalls = List.ofSeq calls
                        calls.Clear()
                        let! anchoredPath, anchoredAnchor = Grace.Server.Services.tryFindLibraryPathAndAnchor repositoryId "count-anchored-read" paths
                        observed.Value <- Some(mainPath, mainCalls, anchoredPath, anchoredAnchor, List.ofSeq calls)
                    }
                    :> Task)

            let mainPath, mainCalls, anchoredPath, anchoredAnchor, anchoredCalls = observed.Value.Value

            let storage, memory = seededStorage ()
            let! actor = activate storage
            let controlBefore = durableControl memory

            storage.Calls.Clear()
            let! _ = actor.GetCatalog "count-catalog-io"
            let catalogIo = List.ofSeq storage.Calls

            storage.Calls.Clear()
            let! anchored = actor.GetAnchoredCatalog "count-anchored-io"
            let anchoredIo = List.ofSeq storage.Calls

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(List.toArray mainCalls, Is.EqualTo([| "GetCatalog" |]))
                    Assert.That(List.toArray anchoredCalls, Is.EqualTo([| "GetAnchoredCatalog" |]))
                    Assert.That(anchoredPath, Is.EqualTo(mainPath))
                    Assert.That(anchoredPath, Is.EqualTo(Some "Library/notes.txt"))
                    Assert.That(anchoredAnchor, Is.EqualTo(anchoredCatalog.Anchor))
                    Assert.That(List.toArray anchoredIo, Is.EqualTo([| $"read {controlType}" |]), "Exactly one control-record read and no write.")
                    Assert.That(List.toArray catalogIo, Is.EqualTo([| $"read {controlType}" |]), "GetCatalog costs the same.")
                    Assert.That(durableControl memory, Is.EqualTo(controlBefore))
                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 0L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (c) through the real caller, the Reference actor's handler. A Save's Create command stores a Created event that
    /// carries the command's anchor, in the grain document grain storage writes. Its reply is then treated as lost: a
    /// fresh activation over that stored document receives the retry, which read a later anchor, and stores nothing,
    /// so the Reference keeps its first anchor. A Create from a path that never read the catalog stores no anchor field.
    /// Reference creation resolves its root through the process-wide grain factory, so this runs in the grain test
    /// process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceActorStoresTheCreateAnchorAndARestartedRetryKeepsIt() =
        task {
            let first: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 3L; CatalogVersion = catalog.Version }
            let later: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 5L; CatalogVersion = Guid.Parse("4b586293-d6e7-4f03-8415-8091a2b3c4d5") }

            let root =
                DirectoryVersion.CreateWithHashes
                    directoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    RootDirectoryPath
                    sha256Hash
                    blake3Hash
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))

            let directoryVersion =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root })
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            let referenceDocument () =
                StoredGrainDocument<List<ReferenceEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<ReferenceEvent>> (unbox<string> document)),
                    (fun () -> List<ReferenceEvent>())
                )

            /// Starts one activation of the real Reference grain over a stored document, as Orleans does after a restart.
            let activateReference (document: StoredGrainDocument<List<ReferenceEvent>>) =
                let grain = Grace.Actors.Reference.ReferenceActor(document.Activate(), exactRelationships)

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceId)))
                    factory
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> Grace.Actors.Interfaces.IReferenceActor

            let create libraryAnchor =
                ReferenceCommand.Create(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryVersionId,
                    sha256Hash,
                    blake3Hash,
                    ReferenceType.Save,
                    ReferenceText "anchored save",
                    [],
                    libraryAnchor
                )

            /// The stored document's events, read back as Cosmos grain storage loads them.
            let storedAnchors (document: StoredGrainDocument<List<ReferenceEvent>>) =
                ActorTestHarness.fromCosmosGrainDocument<List<ReferenceEvent>> (unbox<string> document.Document.Value)
                |> Seq.map (fun referenceEvent ->
                    match referenceEvent.Event with
                    | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
                    | other -> box other)
                |> Seq.toList

            let anchoredDocument = referenceDocument ()
            let unanchoredDocument = referenceDocument ()
            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let! created = (activateReference anchoredDocument).Handle (create (Some first)) (EventMetadata.New "anchor-create" "user:test")
                        let afterCreate = storedAnchors anchoredDocument

                        let! retried = (activateReference anchoredDocument).Handle (create (Some later)) (EventMetadata.New "anchor-create-retry" "user:test")

                        let afterRetry = storedAnchors anchoredDocument
                        let! unanchored = (activateReference unanchoredDocument).Handle (create None) (EventMetadata.New "anchor-create-unanchored" "user:test")
                        observed.Value <- Some(created, afterCreate, retried, afterRetry, unanchored)
                    }
                    :> Task)

            let created, afterCreate, retried, afterRetry, unanchored = observed.Value.Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(created |> Result.isOk, Is.True, $"{created}")
                    Assert.That(List.toArray afterCreate, Is.EqualTo([| box (anchoredWith first) |]), "The stored Created event carries the command's anchor.")
                    Assert.That(retried |> Result.isOk, Is.True, $"{retried}")
                    Assert.That(List.toArray afterRetry, Is.EqualTo([| box (anchoredWith first) |]), "The retry stored nothing; the first anchor stays.")
                    Assert.That(anchoredDocument.Writes, Is.EqualTo(1))
                    Assert.That(unanchored |> Result.isOk, Is.True, $"{unanchored}")

                    Assert.That(
                        storedAnchors unanchoredDocument,
                        Is.EqualTo(
                            [
                                box
                                    System.Text.Json.Serialization.Skippable<Grace.Types.Library.LibraryAnchor>
                                        .Skip
                            ]
                        )
                    )

                    Assert.That(unbox<string> unanchoredDocument.Document.Value, Does.Not.Contain("LibraryAnchor").IgnoreCase))
            )
        }

    /// (iv) end to end: the Save handler itself, from its validations through the Branch command it sends, reads the
    /// Library once. A Save request goes through the real Branch.Save handler with the real Library grain over durable
    /// storage. Across the whole request, the Library receives exactly one call, GetAnchoredCatalog, and its storage
    /// sees exactly one control-record read and no write. The Branch command the handler sends carries the anchor from
    /// that one read. Activation reads are outside this claim: the logs are cleared after the Library grain activates.
    /// The handler reaches grains through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SaveHandlerReadsTheLibraryOnceAndSendsThatAnchor() =
        task {
            let storage, memory = seededStorage ()
            let! realLibrary = activate storage
            let controlBefore = durableControl memory
            let libraryCalls = List<string>()

            /// The real Library grain, with each call it receives logged by name.
            let library =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor> (fun methodInfo arguments ->
                    libraryCalls.Add methodInfo.Name

                    try
                        methodInfo.Invoke(realLibrary, arguments)
                    with
                    | :? TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException)

            let root =
                DirectoryVersion.CreateWithHashes
                    directoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    RootDirectoryPath
                    sha256Hash
                    blake3Hash
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            let directoryVersion =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root })
                    | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Array.empty<Grace.Types.DirectoryVersion.DirectoryVersionDto>))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let sentCommands = List<BranchCommand>()

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult true)
                    | "Get" -> box (Task.FromResult { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId; SaveEnabled = true })
                    | "Handle" ->
                        sentCommands.Add(arguments[0] :?> BranchCommand)
                        box (Task.FromResult(Ok(GraceReturnValue.Create "saved" "anchor-save-handler"): GraceResult<string>))
                    | name -> failwith $"Unexpected Branch call {name}.")

            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)
            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryLibraryActor> then
                        box library
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("anchor-save-handler")).Start()

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let parameters = CreateReferenceParameters()
            parameters.BranchId <- string branchId
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Message <- "anchored save"
            parameters.CorrelationId <- "anchor-save-handler"

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-save-handler"

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            storage.Calls.Clear()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.Save (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 0L; CatalogVersion = catalog.Version }

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(200), Encoding.UTF8.GetString(response.ToArray()))
                    Assert.That(String.Join(" | ", libraryCalls), Is.EqualTo("GetAnchoredCatalog"), "The Save handler makes exactly one Library call.")

                    Assert.That(
                        String.Join(" | ", storage.Calls),
                        Is.EqualTo($"read {controlType}"),
                        "Across the Save handler, the Library reads its control record once and writes nothing."
                    )

                    Assert.That(
                        sentCommands.ToArray(),
                        Is.EqualTo(
                            [|
                                BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "anchored save", Some anchor)
                            |]
                        ),
                        "The Branch command carries the anchor from that one read."
                    )

                    Assert.That(durableControl memory, Is.EqualTo(controlBefore)))
            )
        }

    /// The hosted anchor test reads saved References through /branch/getReferences. This runs that route's real handler
    /// and query in process, over stored Reference state whose Created event carries a LibraryAnchor, and decodes the
    /// body the way the hosted test does: as Grace's ReferenceDto list. The body carries no anchor. The route queries
    /// stored grain state directly, so a query-only Cosmos container stands in for storage. The route reaches the Branch
    /// grain through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceListRouteBodyDecodesAsReferencesWithNoLibraryAnchor() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 6L; CatalogVersion = catalog.Version }

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            ReferenceType.Save,
                            ReferenceText "anchored save",
                            [],
                            anchoredWith anchor
                        )
                    Metadata = EventMetadata.New "anchor-reference-list" "user:test"
                }

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId })
                    | name -> failwith $"Unexpected Branch call {name}.")

            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // #638's branch and Reference visibility checks ask whether the caller administers the branch; this caller does
            // not. The Reference carries no inherited visibility, so it stays public and the route still returns it.
            let evaluator =
                { new Grace.Server.Security.IGracePermissionEvaluator with
                    member _.CheckAsync(_, _, _, _) =
                        Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "The test caller has no branch administration."))
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-reference-list"

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            let parameters = GetReferencesParameters()
            parameters.BranchId <- string branchId
            parameters.CorrelationId <- "anchor-reference-list"
            let route = Grace.Server.Branch.GetReferences

            let decode body =
                (Grace.Shared.Utilities.deserialize<GraceReturnValue<ReferenceDto array>> body)
                    .ReturnValue

            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            CosmosQueryResults.Queries.Clear()

            CosmosQueryResults.Items <-
                [|
                    box (Grace.Actors.Services.ReferenceEventValue(State = [| created |]))
                |]

            use activity = (new Activity("anchor-reference-list")).Start()

            try
                // Storage settings are process-wide, so they change only while this test holds the actor context.
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                            let previousContainer = Grace.Actors.Context.cosmosContainer

                            try
                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                Grace.Actors.Context.setCosmosContainer (CosmosQueryContainer.create ())
                                let! _ = route (fun context -> Task.FromResult(Some context)) context
                                ()
                            finally
                                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                                Grace.Actors.Context.setCosmosContainer previousContainer
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
                CosmosQueryResults.Items <- Array.empty

            let body = Encoding.UTF8.GetString(response.ToArray())

            let references, decodeError =
                try
                    decode body, String.Empty
                with
                | ex -> Array.empty, $"{ex.GetType().FullName}: {ex.Message}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(200), body)
                    Assert.That(CosmosQueryResults.Queries.Count, Is.EqualTo(1), "The route queried stored Reference state once.")
                    Assert.That(decodeError, Is.Empty, $"The route body decodes as GraceReturnValue<ReferenceDto array>. Body: {body}")

                    Assert.That(
                        references
                        |> Array.map (fun reference ->
                            reference.ReferenceId, reference.BranchId, reference.DirectoryId, reference.ReferenceType, string reference.ReferenceText),
                        Is.EqualTo(
                            [|
                                referenceId, branchId, directoryVersionId, ReferenceType.Save, "anchored save"
                            |]
                        ),
                        "The decoded list holds the stored Reference."
                    )

                    Assert.That(body, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                    Assert.That(body, Does.Not.Contain("CommittedCursor").IgnoreCase))
            )
        }

/// #1191 through the real connect boundary route. A new repository's main branch keeps only Created in its durable
/// Branch stream, because the Reference actor records the initial Promotion. Default Connect selects that Promotion only
/// when the Branch's latest Promotion is the one Repository creation recorded, the same Branch read shows nothing
/// replayable, and its durable root is empty. The route reaches the Branch and
/// DirectoryVersion grains through the process-wide grain factory, so these run in the grain test process.
[<NonParallelizable>]
type FreshRepositoryDefaultConnectTests() =
    let repositoryId = Guid.Parse("11111111-1191-4000-8000-0000000000f1")
    let ownerId = Guid.Parse("22222222-1191-4000-8000-0000000000f1")
    let organizationId = Guid.Parse("33333333-1191-4000-8000-0000000000f1")
    let branchId = Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId
    let emptyRootId = Grace.Actors.Repository.buildInitialWorkflowId "directory-version" repositoryId
    let laterRootId = Guid.Parse("55555555-1191-4000-8000-0000000000f1")
    let savedRootId = Guid.Parse("66666666-1191-4000-8000-0000000000f1")
    let olderRootId = Guid.Parse("77777777-1191-4000-8000-0000000000f1")
    let noOrderedBoundary = "The selected root has no ordered Reference event boundary in this branch."

    /// A durable root DirectoryVersion with the given files.
    let root directoryVersionId (sha256Hash: string) (blake3Hash: string) (files: FileVersion list) =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            RootDirectoryPath
            (Sha256Hash sha256Hash)
            (Blake3Hash blake3Hash)
            (List<DirectoryVersionId>())
            (List<FileVersion>(files))
            0L

    let oneFile (name: string) =
        [
            FileVersion.CreateWithHashes (RelativePath name) (Sha256Hash $"{name}-sha256") (Blake3Hash $"{name}-blake3") String.Empty false 1L
        ]

    let emptyRoot = root emptyRootId "empty-root-sha256" "empty-root-blake3" []
    let laterRoot = root laterRootId "later-root-sha256" "later-root-blake3" (oneFile "later.txt")
    let savedRoot = root savedRootId "saved-root-sha256" "saved-root-blake3" (oneFile "saved.txt")
    let olderRoot = root olderRootId "older-root-sha256" "older-root-blake3" (oneFile "older.txt")

    /// A Reference on this branch whose root and hashes are the given DirectoryVersion's.
    let reference referenceId referenceType (directoryVersion: DirectoryVersion) =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = directoryVersion.DirectoryVersionId
            Sha256Hash = directoryVersion.Sha256Hash
            Blake3Hash = directoryVersion.Blake3Hash
            ReferenceType = referenceType
        }

    let initialPromotion = reference (Grace.Actors.Repository.buildInitialWorkflowId "promotion-reference" repositoryId) ReferenceType.Promotion emptyRoot

    let laterPromotion = reference (Guid.Parse("44444444-1191-4000-8000-0000000000f1")) ReferenceType.Promotion laterRoot
    let olderPromotion = reference (Guid.Parse("88888888-1191-4000-8000-0000000000f1")) ReferenceType.Promotion olderRoot
    let save = reference (Guid.Parse("99999999-1191-4000-8000-0000000000f1")) ReferenceType.Save savedRoot

    let created =
        BranchEventType.Created(
            branchId,
            BranchName InitialBranchName,
            DefaultParentBranchId,
            ReferenceId.Empty,
            ownerId,
            organizationId,
            repositoryId,
            [|
                ReferenceType.Promotion
                ReferenceType.Tag
                ReferenceType.External
            |],
            ResourceVisibility.Private,
            ResourceOwnership.RepositoryOwned,
            UserId String.Empty
        )

    let promoted (referenceDto: ReferenceDto) =
        BranchEventType.Promoted(referenceDto, referenceDto.DirectoryId, referenceDto.Sha256Hash, referenceDto.Blake3Hash, referenceDto.ReferenceText)

    let saved (referenceDto: ReferenceDto) =
        BranchEventType.Saved(referenceDto, referenceDto.DirectoryId, referenceDto.Sha256Hash, referenceDto.Blake3Hash, referenceDto.ReferenceText)

    let branchEvent eventType =
        let metadata = EventMetadata.New "fresh-connect-1191" GraceSystemUser

        // Branch.Actor.ApplyEvent records the BasedOn Reference on Created before the event is applied or persisted.
        match eventType with
        | BranchEventType.Created _ -> metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize ReferenceDto.Default
        | _ -> ()

        ({ Event = eventType; Metadata = metadata }: BranchEvent)

    /// The durable Branch stream: only what shouldPersistBranchEvent admits.
    let persisted (emitted: BranchEventType list) =
        emitted
        |> List.filter shouldPersistBranchEvent
        |> List.map branchEvent
        |> List<BranchEvent>
        :> IReadOnlyList<BranchEvent>

    /// The Branch projection after every emitted event is applied in grain order.
    let projection (emitted: BranchEventType list) =
        emitted
        |> List.fold (fun dto eventType -> BranchDto.UpdateDto (branchEvent eventType) dto) BranchDto.Default

    let defaultParameters () = GetReferenceMaterializationBoundaryParameters()

    /// Runs the real GetReferenceMaterializationBoundary handler over these Branch and DirectoryVersion grains and returns
    /// the status, the body, and how many times the route read the Branch.
    let runRoute
        (parameters: GetReferenceMaterializationBoundaryParameters)
        (durableEvents: IReadOnlyList<BranchEvent>)
        (branchGet: unit -> Task<BranchDto>)
        (roots: DirectoryVersion list)
        =
        task {
            let branchGets = ref 0

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetEvents" -> box (Task.FromResult durableEvents)
                    | "Get" ->
                        branchGets.Value <- branchGets.Value + 1
                        box (branchGet ())
                    | name -> failwith $"Unexpected Branch call {name}.")

            let directoryVersion (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        let dto =
                            match roots
                                  |> List.tryFind (fun root -> root.DirectoryVersionId = directoryVersionId)
                                with
                            | Some root -> { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }
                            | None -> Grace.Types.DirectoryVersion.DirectoryVersionDto.Default

                        box (Task.FromResult dto)
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        let directoryVersionId = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns grainId (directoryVersion directoryVersionId))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "fresh-connect-1191"

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            parameters.BranchId <- string branchId
            parameters.CorrelationId <- "fresh-connect-1191"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("fresh-connect-1191")).Start()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.GetReferenceMaterializationBoundary (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), branchGets.Value
        }

    let decodeBoundary body =
        (Grace.Shared.Utilities.deserialize<GraceReturnValue<ReferenceMaterializationBoundaryDto>> body)
            .ReturnValue

    /// A new repository's main branch: Repository creation emits Created then the initial Promotion, and only Created is
    /// durable. Default Connect gets the empty root with the snapshot's only position as its cursor, and replay accepts it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FreshRepositoryDefaultConnectRouteSelectsTheInitialPromotion() =
        task {
            let emitted = [ created; promoted initialPromotion ]
            let durableEvents = persisted emitted
            let live = projection emitted

            let! status, body, branchGets = runRoute (defaultParameters ()) durableEvents (fun () -> Task.FromResult live) [ emptyRoot ]

            Assert.That(durableEvents.Count, Is.EqualTo(1), "Only Created is durable.")
            Assert.That(BranchDto.IsValidPublicProjection live, Is.True, "The live Branch can return its projection.")
            Assert.That(status, Is.EqualTo(200), body)
            Assert.That(branchGets, Is.EqualTo(1))

            let boundary = decodeBoundary body
            Assert.That(boundary.RepositoryId, Is.EqualTo(repositoryId))
            Assert.That(boundary.BranchId, Is.EqualTo(branchId))
            Assert.That(boundary.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(boundary.Sha256Hash, Is.EqualTo(emptyRoot.Sha256Hash))
            Assert.That(boundary.Blake3Hash, Is.EqualTo(emptyRoot.Blake3Hash))
            Assert.That(boundary.EventCursor, Is.EqualTo("branch-event-v1:0"))

            match Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId boundary.EventCursor durableEvents with
            | Ok replay ->
                Assert.That(replay.Events, Is.Empty)
                Assert.That(replay.ScannedThroughCursor, Is.EqualTo(boundary.EventCursor))
            | Error failure -> Assert.Fail($"The fresh-connect cursor was rejected: {failure}.")
        }

    /// Connect read the Branch stream while it held only Created; then, before it read the Branch's Promotion, a Save,
    /// a later Promotion, or both landed. None of them is paired with cursor 0, so Watch can never replay a Save that
    /// predates the root the client materialized.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SnapshotGapNeverPairsALaterPromotionOrASaveWithTheOldCursor() =
        task {
            let snapshot =
                persisted [ created
                            promoted initialPromotion ]

            let cases =
                [
                    "Save then later Promotion",
                    [
                        created
                        promoted initialPromotion
                        saved save
                        promoted laterPromotion
                    ]
                    "later Promotion only",
                    [
                        created
                        promoted initialPromotion
                        promoted laterPromotion
                    ]
                    "Save only",
                    [
                        created
                        promoted initialPromotion
                        saved save
                    ]
                ]

            for caseName, emittedByGetTime in cases do
                let atGet = projection emittedByGetTime

                let! status, body, branchGets = runRoute (defaultParameters ()) snapshot (fun () -> Task.FromResult atGet) [ emptyRoot; laterRoot; savedRoot ]

                Assert.That(status, Is.EqualTo(400), $"{caseName}: {body}")
                Assert.That(body, Does.Contain(noOrderedBoundary), caseName)
                Assert.That(branchGets, Is.EqualTo(1), caseName)
        }

    /// After reactivation the Branch rebuilds its Promotion from Reference queries, which can name an older Promotion
    /// than the newest. A non-empty Promotion is never the new repository's initial one, so it is refused.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReactivatedBranchOfferingAnOlderPromotionIsRefused() =
        task {
            let snapshot = persisted [ created ]

            let rebuilt =
                { projection [ created ] with
                    BasedOn = olderPromotion
                    LatestReference = olderPromotion
                    LatestPromotion = olderPromotion
                    ShouldRecomputeLatestReferences = false
                }

            let! status, body, branchGets = runRoute (defaultParameters ()) snapshot (fun () -> Task.FromResult rebuilt) [ olderRoot; emptyRoot ]

            Assert.That(BranchDto.IsValidPublicProjection rebuilt, Is.True, "The rebuilt Branch can return its projection.")
            Assert.That(status, Is.EqualTo(400), body)
            Assert.That(body, Does.Contain(noOrderedBoundary))
            Assert.That(branchGets, Is.EqualTo(1))
        }

    /// A reactivated main branch whose Promotion query found nothing folds to a projection Branch.Get refuses to return.
    /// The route answers "no boundary", not a server error.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.IncompleteBranchProjectionGivesNoBoundary() =
        task {
            let snapshot = persisted [ created ]
            let incomplete = projection [ created ]

            let refuse () =
                Task.FromException<BranchDto>(InvalidOperationException($"Branch '{branchId}' cannot be returned with incomplete or mismatched References."))

            let! status, body, branchGets = runRoute (defaultParameters ()) snapshot refuse [ emptyRoot ]

            Assert.That(BranchDto.IsValidPublicProjection incomplete, Is.False, "Branch.Get refuses this projection.")
            Assert.That(status, Is.EqualTo(400), body)
            Assert.That(body, Does.Contain(noOrderedBoundary))
            Assert.That(branchGets, Is.EqualTo(1))
        }

    /// Where today's selection finds a boundary, the route returns it unchanged and never reads the Branch; a default
    /// request on a branch whose snapshot holds a Reference but no default root still fails, also without a Branch read.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PopulatedBranchSelectionIsUnchangedAndNeverReadsTheBranch() =
        task {
            let firstSave = reference (Guid.Parse("aaaaaaaa-1191-4000-8000-0000000000f1")) ReferenceType.Save olderRoot

            let snapshot =
                persisted [ created
                            saved firstSave
                            saved save ]

            let unexpected () = failwith "The route read the Branch."

            let bySave = defaultParameters ()
            bySave.ReferenceType <- "Save"

            let! status, body, branchGets = runRoute bySave snapshot unexpected [ olderRoot; savedRoot ]

            Assert.That(status, Is.EqualTo(200), body)
            Assert.That(branchGets, Is.EqualTo(0))

            let boundary = decodeBoundary body
            Assert.That(boundary.DirectoryId, Is.EqualTo(savedRootId))
            Assert.That(boundary.Sha256Hash, Is.EqualTo(savedRoot.Sha256Hash))
            Assert.That(boundary.Blake3Hash, Is.EqualTo(savedRoot.Blake3Hash))
            Assert.That(boundary.EventCursor, Is.EqualTo("branch-event-v1:2"))

            let! defaultStatus, defaultBody, defaultBranchGets = runRoute (defaultParameters ()) snapshot unexpected [ olderRoot; savedRoot ]

            Assert.That(defaultStatus, Is.EqualTo(400), defaultBody)
            Assert.That(defaultBody, Does.Contain(noOrderedBoundary))
            Assert.That(defaultBranchGets, Is.EqualTo(0))
        }

    /// A later Promotion of the same empty root, under a new ReferenceId, is not the Promotion Repository creation
    /// recorded, so default Connect refuses it even though its root, its hashes, and the Branch's slots all look fresh.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LaterPromotionOfTheInitialEmptyRootIsRefused() =
        task {
            let laterEmptyPromotion = reference (Guid.Parse("bbbbbbbb-1191-4000-8000-0000000000f1")) ReferenceType.Promotion emptyRoot

            let emitted =
                [
                    created
                    promoted initialPromotion
                    promoted laterEmptyPromotion
                ]

            let atGet = projection emitted

            let! status, body, branchGets = runRoute (defaultParameters ()) (persisted emitted) (fun () -> Task.FromResult atGet) [ emptyRoot ]

            Assert.That(atGet.LatestPromotion.ReferenceId, Is.EqualTo(laterEmptyPromotion.ReferenceId))
            Assert.That(atGet.LatestPromotion.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(BranchDto.IsValidPublicProjection atGet, Is.True, "The Branch can return its projection.")
            Assert.That(status, Is.EqualTo(400), body)
            Assert.That(body, Does.Contain(noOrderedBoundary))
            Assert.That(branchGets, Is.EqualTo(1))
        }

    /// Connect read the Branch stream before Save A existed. A then persisted and expired before Connect read the Branch,
    /// so the Branch's Save slot is empty while A's durable Saved event follows cursor 0. A later empty-root Promotion is
    /// refused. The initial Promotion is accepted, and replaying A after it is correct, because Repository creation
    /// recorded that Promotion before A could exist.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExpiredSaveAfterTheCursorNeverReplaysOverALaterPromotion() =
        task {
            let snapshot = persisted [ created ]
            let laterEmptyPromotion = reference (Guid.Parse("cccccccc-1191-4000-8000-0000000000f1")) ReferenceType.Promotion emptyRoot

            let expired (emitted: BranchEventType list) = { projection emitted with LatestSave = ReferenceDto.Default }

            let laterPromotionAtGet =
                expired [ created
                          promoted initialPromotion
                          saved save
                          promoted laterEmptyPromotion ]

            let initialPromotionAtGet =
                expired [ created
                          promoted initialPromotion
                          saved save ]

            let! refusedStatus, refusedBody, _ = runRoute (defaultParameters ()) snapshot (fun () -> Task.FromResult laterPromotionAtGet) [ emptyRoot ]

            let! acceptedStatus, acceptedBody, _ = runRoute (defaultParameters ()) snapshot (fun () -> Task.FromResult initialPromotionAtGet) [ emptyRoot ]

            Assert.That(laterPromotionAtGet.LatestSave.ReferenceId, Is.EqualTo(ReferenceId.Empty), "A has expired from the Save slot.")
            Assert.That(refusedStatus, Is.EqualTo(400), refusedBody)
            Assert.That(refusedBody, Does.Contain(noOrderedBoundary))
            Assert.That(acceptedStatus, Is.EqualTo(200), acceptedBody)

            let boundary = decodeBoundary acceptedBody
            Assert.That(boundary.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(boundary.EventCursor, Is.EqualTo("branch-event-v1:0"))

            // Watch later reads the stream with A's Saved event after the cursor and replays A after the empty root.
            match
                Grace.Server.Branch.replayReferenceEventsAfterCursor
                    repositoryId
                    branchId
                    repositoryId
                    branchId
                    boundary.EventCursor
                    (persisted [ created; saved save ])
                with
            | Ok replay ->
                Assert.That(
                    replay.Events
                    |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId),
                    Is.EqualTo([| save.ReferenceId |])
                )
            | Error failure -> Assert.Fail($"The fresh-connect cursor was rejected: {failure}.")
        }

/// A Reference grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedReferenceActor =
    inherit Grace.Actors.Interfaces.IReferenceActor
    inherit Orleans.IGrainBase

/// Covers the `/branch/getReference` route: an authorized request answers the documented `GraceReturnValue` holding one
/// completed `ReferenceDto` that the SDK decodes.
[<NonParallelizable>]
type BranchGetReferenceRouteTests() =
    let ownerId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000001")
    let organizationId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000002")
    let repositoryId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000003")
    let branchId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000004")
    let referenceId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000005")
    let directoryVersionId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000006")
    let correlationId = "get-reference-route"

    /// Runs the real `GetReference` handler over a Reference grain that returns one stored Reference. The route reaches
    /// the Branch and Reference grains through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GetReferenceRouteBodyDecodesAsTheRequestedReference() =
        task {
            let stored =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = Sha256Hash "get-reference-sha256"
                    Blake3Hash = Blake3Hash "get-reference-blake3"
                    ReferenceType = ReferenceType.Commit
                    ReferenceText = ReferenceText "get reference"
                    CreatedAt = Instant.FromUtc(2026, 12, 6, 12, 0)
                }

            let referenceCalls = List<string>()

            let reference =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                    referenceCalls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult stored)
                    | name -> failwith $"Unexpected Reference call {name}.")

            let branchCalls = List<string>()

            // #638 reads the requested branch to check it is observable, then the Reference's own branch to check the
            // Reference is.
            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    branchCalls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Get" ->
                        box (
                            Task.FromResult
                                { BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = branchId }
                        )
                    | name -> failwith $"Unexpected Branch call {name}.")

            let turns = SimulatedGrainTurns("get-reference", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))
            let referenceGrainId = GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(referenceId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> turns branchGrainId branch)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        box (ActorTestHarness.turnGated<IGatedReferenceActor> turns referenceGrainId reference)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // #638's branch and Reference visibility checks ask whether the caller administers the branch; this caller does
            // not. The branch is repository-owned and the Reference carries no inherited visibility, so the route still returns it.
            let evaluator =
                { new Grace.Server.Security.IGracePermissionEvaluator with
                    member _.CheckAsync(_, _, _, _) =
                        Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "The test caller has no branch administration."))
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- correlationId

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            let parameters = GetReferenceParameters()
            parameters.BranchId <- string branchId
            parameters.ReferenceId <- string referenceId
            parameters.CorrelationId <- correlationId

            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity(correlationId)).Start()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.GetReference (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            let body = Encoding.UTF8.GetString(response.ToArray())

            // The SDK's `Branch.GetReference` reads a success body as `GraceReturnValue<ReferenceDto>` with these options.
            let decoded, decodeError =
                try
                    Some(System.Text.Json.JsonSerializer.Deserialize<GraceReturnValue<ReferenceDto>>(body, Grace.Shared.Constants.JsonSerializerOptions)),
                    String.Empty
                with
                | ex -> None, $"{ex.GetType().FullName}: {ex.Message}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK), body)
                    Assert.That(decodeError, Is.Empty, $"The body decodes as GraceReturnValue<ReferenceDto>. Body: {body}")
                    Assert.That(List.toArray (List.ofSeq referenceCalls), Is.EqualTo([| "Get" |]), "The route makes one Reference actor call.")

                    Assert.That(
                        List.toArray (List.ofSeq branchCalls),
                        Is.EqualTo([| "Get"; "Get" |]),
                        "#638 reads the requested branch, then the Reference's branch."
                    )

                    match decoded with
                    | Some returnValue ->
                        let returned = returnValue.ReturnValue

                        Assert.That(
                            (returned.ReferenceId,
                             returned.OwnerId,
                             returned.OrganizationId,
                             returned.RepositoryId,
                             returned.BranchId,
                             returned.DirectoryId,
                             returned.ReferenceType,
                             string returned.ReferenceText,
                             returned.CreatedAt),
                            Is.EqualTo(
                                (referenceId,
                                 ownerId,
                                 organizationId,
                                 repositoryId,
                                 branchId,
                                 directoryVersionId,
                                 ReferenceType.Commit,
                                 "get reference",
                                 stored.CreatedAt)
                            ),
                            $"The ReturnValue is the requested Reference. Body: {body}"
                        )
                    | None -> ())
            )
        }
