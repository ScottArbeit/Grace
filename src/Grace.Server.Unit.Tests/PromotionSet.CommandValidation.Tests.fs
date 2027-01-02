namespace Grace.Server.Tests

open Grace.Actors
open Grace.Server
open Grace.Shared
open Grace.Shared.Parameters.PromotionSet
open Grace.Types.Events
open Grace.Types.PromotionSet
open Grace.Types.Common
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.AspNetCore.Http
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Exercise shutdown without a host, credentials, or Azure requests.
type RecomputeCompletionTests() =
    /// The CLI must receive the restart token exactly when termination is confirmed.
    [<Test>]
    member _.StatusWireIncludesOnlyTheRestartableToken() =
        for status in
            [
                RecomputeStatus.Running
                RecomputeStatus.Unconfirmed
                RecomputeStatus.NotComputing
                RecomputeStatus.Restartable
            ] do
            let ready = status = RecomputeStatus.Restartable
            let id = if ready then Some(Guid.NewGuid()) else Option.None
            let value = { RecomputeStatus = status; RestartAttemptId = System.Text.Json.Serialization.Skippable.ofOption id }
            let json = System.Text.Json.JsonSerializer.Serialize(value, Constants.JsonSerializerOptions)
            Assert.That(json.Contains("RestartAttemptId"), Is.EqualTo(ready))
            let decoded = System.Text.Json.JsonSerializer.Deserialize<RecomputeStatusDto>(json, Constants.JsonSerializerOptions)
            Assert.That(decoded, Is.EqualTo(value))

    /// A live coordinator overrides even a positive lookup. A released reservation alone proves nothing.
    [<Test>]
    member _.RestartRequiresTheExactReceiptAndAttempt() =
        task {
            let registry = RecomputeCompletion.Registry()
            use active = registry.TryEnter().Value
            let identity = active.Identity
            let mutable reads = 0

            let lookup id =
                reads <- reads + 1
                Task.FromResult((id = identity.ProcessId))

            let inspect = RecomputeCompletion.inspect registry lookup
            let! running = inspect (Some identity)
            Assert.That(running.RecomputeStatus, Is.EqualTo(RecomputeStatus.Running))
            Assert.That((System.Text.Json.Serialization.Skippable.toOption running.RestartAttemptId).IsNone)
            let! legacy = inspect Option.None
            Assert.That(legacy.RecomputeStatus, Is.EqualTo(RecomputeStatus.Unconfirmed))
            Assert.That(reads, Is.Zero)
            active.Dispose()
            let! missing = inspect (Some { identity with ProcessId = Guid.NewGuid() })
            Assert.That((System.Text.Json.Serialization.Skippable.toOption missing.RestartAttemptId).IsNone)
            let! ready = inspect (Some identity)
            Assert.That(ready.RecomputeStatus, Is.EqualTo(RecomputeStatus.Restartable))
            Assert.That((System.Text.Json.Serialization.Skippable.toOption ready.RestartAttemptId).Value, Is.EqualTo(identity.AttemptId))
            Assert.That(reads, Is.EqualTo(2))
        }

    /// Releasing the last coordinator after cancellation must not write a receipt or reopen admission.
    [<Test>]
    member _.CancelledDrainStaysClosedWithoutWriting() =
        task {
            use cancel = new System.Threading.CancellationTokenSource()
            let registry = RecomputeCompletion.Registry()
            let active = registry.TryEnter().Value
            let mutable writes = 0

            let save _ =
                writes <- writes + 1
                Task.CompletedTask

            let pending = registry.Complete(save, cancel.Token)
            cancel.Cancel()

            try
                do! pending
                Assert.Fail("Shutdown ignored cancellation.")
            with :? OperationCanceledException ->
                ()

            active.Dispose()
            Assert.That(writes, Is.Zero)
            Assert.That(registry.TryEnter().IsNone, Is.True)
        }

    /// Sealing is permanent even if the shutdown caller stops waiting.
    [<Test>]
    member _.DrainsAllAttemptsBeforeRecordingCompletion() =
        task {
            let registry = RecomputeCompletion.Registry()
            let first = registry.TryEnter().Value
            let second = registry.TryEnter().Value
            Assert.That(first.AttemptId, Is.Not.EqualTo second.AttemptId)
            Assert.That(first.ProcessId, Is.EqualTo second.ProcessId)
            let mutable writes = 0

            let save _ =
                writes <- writes + 1
                Task.CompletedTask

            let pending = registry.Complete(save, System.Threading.CancellationToken.None)
            Assert.That(registry.TryEnter().IsNone, Is.True)
            first.Dispose()
            first.Dispose()
            Assert.That(pending.IsCompleted, Is.False)
            Assert.That(writes, Is.Zero)
            second.Dispose()
            do! pending
            Assert.That(writes, Is.EqualTo 1)
            Assert.That(registry.TryEnter().IsNone, Is.True)
        }

    /// Missing, conflicting, and inaccessible receipts cannot prove completion.
    [<Test>]
    member _.OnlyExactCreateOrReadbackConfirmsCompletion() =
        task {
            let id = Guid.NewGuid()
            let receipt = RecomputeCompletion.Receipt("deployment", id)
            let mutable reads = 0
            let mutable stored: string option = Option.None

            let read (name: string) =
                Assert.That(name, Is.EqualTo $"recompute-completion/v1/deployment/{id:N}.json")
                reads <- reads + 1
                Task.FromResult stored

            let create _ body =
                stored <- Some body
                Task.CompletedTask

            let lost _ _ = Task.FromException(TimeoutException())
            let! absent = receipt.Confirm(lost, read)
            Assert.That(absent, Is.False)
            let! saved = receipt.Confirm(create, read)
            Assert.That(saved, Is.True)
            Assert.That(reads, Is.EqualTo 1)
            let! replay = receipt.Confirm(lost, read)
            Assert.That(replay, Is.True)
            let! wrong = RecomputeCompletion.Receipt("other", id).Exists(fun _ -> Task.FromResult stored)
            Assert.That(wrong, Is.False)
            stored <- Some "{}"
            let! malformed = receipt.Confirm(lost, read)
            Assert.That(malformed, Is.False)
            let! unavailable = receipt.Exists(fun _ -> Task.FromException<_>(TimeoutException()))
            Assert.That(unavailable, Is.False)
        }

/// Covers private behavior in no-Aspire server unit tests.
type private FixedApprovalPolicySnapshotResolver(policies: PromotionSetApprovalPolicySnapshot list) =
    interface IApprovalPolicySnapshotResolver with
        /// Verifies that get Current Approval Policies For Promotion Apply.
        member _.GetCurrentApprovalPoliciesForPromotionApply(_, _, _, _, _) = Task.FromResult policies

/// Covers promotion Set Command Validation behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type PromotionSetCommandValidationTests() =

    /// Constructs metadata fixtures used by the server unit promotion Set Command Validation assertions.
    let createMetadata correlationId =
        {
            Timestamp = Instant.FromUtc(2026, 2, 21, 11, 0)
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// Builds existing Promotion Set test data for the server unit promotion Set Command Validation scenarios in this file.
    let existingPromotionSet status computationStatus =
        { PromotionSetDto.Default with
            PromotionSetId = Guid.NewGuid()
            OwnerId = Guid.NewGuid()
            OrganizationId = Guid.NewGuid()
            RepositoryId = Guid.NewGuid()
            TargetBranchId = Guid.NewGuid()
            Status = status
            StepsComputationStatus = computationStatus
        }

    /// Builds approval Policy For test data for the server unit promotion Set Command Validation scenarios in this file.
    let approvalPolicyFor (dto: PromotionSetDto) policyId version =
        { PromotionSetApprovalPolicySnapshot.Default with
            ApprovalPolicyId = policyId
            Version = version
            Subject = "promotion"
            OwnerId = dto.OwnerId
            OrganizationId = dto.OrganizationId
            RepositoryId = dto.RepositoryId
            TargetBranchId = dto.TargetBranchId
            RequiredResponder = "role:ApprovalResponder"
        }

    /// Builds stored Approval Policy For test data for the server unit promotion Set Command Validation scenarios in this file.
    let storedApprovalPolicyFor (dto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        { ApprovalPolicy.Default with
            ApprovalPolicyId = policy.ApprovalPolicyId
            Version = policy.Version
            Subject = policy.Subject
            Scope =
                { ApprovalScope.Default with
                    OwnerId = dto.OwnerId
                    OrganizationId = dto.OrganizationId
                    RepositoryId = dto.RepositoryId
                    TargetBranchId = dto.TargetBranchId
                    ApprovalPolicyId = Some policy.ApprovalPolicyId
                    ApprovalPolicyVersion = Some policy.Version
                }
            RequiredResponder = policy.RequiredResponder
            TimeoutSeconds = policy.TimeoutSeconds
            Status = ApprovalPolicyStatus.Enabled
        }

    /// Builds approval Request For test data for the server unit promotion Set Command Validation scenarios in this file.
    let approvalRequestFor (dto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        { ApprovalRequest.Default with
            ApprovalRequestId = Guid.NewGuid()
            ApprovalPolicyId = policy.ApprovalPolicyId
            ApprovalPolicyVersion = policy.Version
            Subject = "promotion"
            Scope = PromotionSet.approvalScope dto policy
            RequiredResponder = policy.RequiredResponder
            Status = ApprovalRequestStatus.Pending
        }

    /// Asserts the past Expires At Summary Is Stale For condition so failures identify the violated server unit promotion Set Command Validation invariant.
    let assertPastExpiresAtSummaryIsStaleFor status =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let policy = approvalPolicyFor dto (Guid.NewGuid()) 1

        let request = { approvalRequestFor dto policy with Status = status; ExpiresAt = Some(Instant.FromUtc(2026, 1, 1, 0, 0)) }

        let summary = Grace.Server.PromotionSet.approvalSummaryFromRequest dto policy (Some request)

        Assert.That(summary.State, Is.EqualTo(PromotionSetApprovalState.Stale))
        Assert.That(summary.ApprovalPolicyId, Is.EqualTo(Some policy.ApprovalPolicyId))
        Assert.That(summary.Reason, Is.EqualTo(Some "Approval request is expired."))

    /// Verifies that hidden PromotionSet get uses the stable empty missing DTO shape.
    [<Test>]
    member _.MissingPromotionSetRouteDtoKeepsEmptyPromotionSetId() =
        let missingDto = PromotionSet.missingPromotionSetDtoForRoute ()

        Assert.That(missingDto, Is.EqualTo(PromotionSetDto.Default))
        Assert.That(missingDto.PromotionSetId, Is.EqualTo(PromotionSetId.Empty))

    /// Verifies that hidden conflict resolution states do not leak blocked or attempt-specific information.
    [<Test>]
    member _.ConflictResolutionPrecheckHidesStateBeforeStatusAndAttemptChecks() =
        let correlationId = "corr-hidden-conflict"
        let hiddenBlocked = existingPromotionSet PromotionSetStatus.Blocked StepsComputationStatus.ComputeFailed
        let hiddenNotBlocked = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let hiddenBlockedError = PromotionSet.tryGetConflictResolutionPrecheckError false hiddenBlocked correlationId
        let hiddenNotBlockedError = PromotionSet.tryGetConflictResolutionPrecheckError false hiddenNotBlocked correlationId
        let missingError = PromotionSet.tryGetConflictResolutionPrecheckError false PromotionSetDto.Default correlationId

        for error in [ hiddenBlockedError; hiddenNotBlockedError; missingError ] do
            match error with
            | Option.Some graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet does not exist."))
            | Option.None -> Assert.Fail("Expected hidden or missing conflict resolution to return the missing-equivalent error.")

    /// Verifies that observable conflict resolution still reports state-specific route errors.
    [<Test>]
    member _.ConflictResolutionPrecheckKeepsObservableStateSpecificErrors() =
        let correlationId = "corr-visible-conflict"
        let notBlocked = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let blocked = existingPromotionSet PromotionSetStatus.Blocked StepsComputationStatus.ComputeFailed
        let notBlockedError = PromotionSet.tryGetConflictResolutionPrecheckError true notBlocked correlationId
        let allowed = PromotionSet.tryGetConflictResolutionPrecheckError true blocked correlationId

        match notBlockedError with
        | Option.Some graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet is not blocked for conflict resolution."))
        | Option.None -> Assert.Fail("Expected an observable non-blocked PromotionSet to keep the route-specific error.")

        Assert.That(allowed.IsNone, Is.True)

    /// An already applied command must reach the no-op handler.
    [<Test>]
    member _.ApplyAllowedWhenPromotionSetAlreadySucceeded() =
        let dto = existingPromotionSet PromotionSetStatus.Succeeded StepsComputationStatus.Computed
        let result = PromotionSet.validateCommandForState [] dto (PromotionSetCommand.Apply([], Option.None)) (createMetadata "repeat")
        Assert.That(Result.isOk result, Is.True)

    /// Verifies that apply Rejected When Promotion Set Already Running.
    [<Test>]
    member _.ApplyRejectedWhenPromotionSetAlreadyRunning() =
        let dto = existingPromotionSet PromotionSetStatus.Running StepsComputationStatus.Computing
        let metadata = createMetadata "corr-apply-running"

        match PromotionSet.validateCommandForState [] dto (PromotionSetCommand.Apply([], Option.None)) metadata with
        | Ok _ -> Assert.Fail("Expected apply validation to fail for running PromotionSet.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet is already running."))

    /// Verifies that recompute Rejected When Steps Already Computing.
    [<Test>]
    member _.RecomputeRejectedWhenStepsAlreadyComputing() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computing
        let metadata = createMetadata "corr-recompute-computing"

        match PromotionSet.validateCommandForState [] dto (PromotionSetCommand.RecomputeStepsIfStale(Option.None)) metadata with
        | Ok _ -> Assert.Fail("Expected recompute validation to fail while already computing.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet steps are already computing."))

    /// Verifies that resolve Conflicts Rejected When Not Blocked.
    [<Test>]
    member _.ResolveConflictsRejectedWhenNotBlocked() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.ComputeFailed
        let metadata = createMetadata "corr-resolve-not-blocked"

        let resolutions =
            [
                {
                    FilePath = "src/app.fs"
                    Accepted = true
                    OverrideContentArtifactId = Option.None
                    SelectedVersion = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        match PromotionSet.validateCommandForState [] dto (PromotionSetCommand.ResolveConflicts(Guid.NewGuid(), "blocked", resolutions)) metadata with
        | Ok _ -> Assert.Fail("Expected resolve validation to fail when PromotionSet is not blocked.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet is not blocked for conflict review."))

    /// Verifies that duplicate Correlation Id Rejected.
    [<Test>]
    member _.DuplicateCorrelationIdRejected() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let duplicateCorrelationId = "corr-duplicate"

        let existingEvents: PromotionSet.StoredPromotionSetEvent list =
            [
                {
                    Event = PromotionSetEventType.ApplyStarted
                    Metadata = createMetadata duplicateCorrelationId
                    RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        match PromotionSet.validateCommandForState existingEvents dto (PromotionSetCommand.Apply([], Option.None)) (createMetadata duplicateCorrelationId) with
        | Ok _ -> Assert.Fail("Expected duplicate correlation ID validation to fail.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("Duplicate correlation ID for PromotionSet command."))

    /// Decision 34R1A: an Apply that stopped after ApplyStarted with computed steps can be applied again, even under its
    /// own correlation. No other command may reuse that correlation, and an interrupted Recompute is still refused.
    [<Test>]
    member _.OnlyAnInterruptedApplyWithComputedStepsCanBeAppliedAgain() =
        let started: PromotionSet.StoredPromotionSetEvent list =
            [
                {
                    Event = PromotionSetEventType.InputPromotionsUpdated []
                    Metadata = createMetadata "corr-earlier-command"
                    RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                }
                {
                    Event = PromotionSetEventType.ApplyStarted
                    Metadata = createMetadata "corr-stopped-apply"
                    RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        let validate status computation command correlationId =
            PromotionSet.validateCommandForState started (existingPromotionSet status computation) command (createMetadata correlationId)

        let apply = PromotionSetCommand.Apply([], Option.None)

        for correlationId in [ "corr-resume"; "corr-stopped-apply" ] do
            let result = validate PromotionSetStatus.Running StepsComputationStatus.Computed apply correlationId
            Assert.That(Result.isOk result, Is.True, $"{correlationId}: {result}")

        match
            validate PromotionSetStatus.Running StepsComputationStatus.Computed (PromotionSetCommand.RecomputeStepsIfStale Option.None) "corr-stopped-apply"
        with
        | Ok _ -> Assert.Fail("Only the stopped Apply may repeat its correlation.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("Duplicate correlation ID for PromotionSet command."))

        // Even an Apply may not reuse an earlier command's correlation.
        match validate PromotionSetStatus.Running StepsComputationStatus.Computed apply "corr-earlier-command" with
        | Ok _ -> Assert.Fail("An Apply must not reuse an earlier command's correlation.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("Duplicate correlation ID for PromotionSet command."))

        // An interrupted Recompute ends with RecomputeStarted and leaves its steps Computing.
        let recomputing: PromotionSet.StoredPromotionSetEvent list =
            started
            @ [
                {
                    Event = PromotionSetEventType.RecomputeStarted(Guid.NewGuid())
                    Metadata = createMetadata "corr-recompute"
                    RecomputeIdentity = System.Text.Json.Serialization.Skippable.Skip
                    BlockedDetails = System.Text.Json.Serialization.Skippable.Skip
                }
            ]

        let interruptedRecompute = existingPromotionSet PromotionSetStatus.Running StepsComputationStatus.Computing

        for correlationId in [ "corr-resume"; "corr-recompute" ] do
            match PromotionSet.validateCommandForState recomputing interruptedRecompute apply (createMetadata correlationId) with
            | Ok _ -> Assert.Fail($"{correlationId}: an interrupted Recompute must not be applied again.")
            | Error graceError ->
                Assert.That(
                    graceError.Error,
                    Is.EqualTo(
                        if correlationId = "corr-resume" then
                            "PromotionSet is already running."
                        else
                            "Duplicate correlation ID for PromotionSet command."
                    )
                )

    /// Verifies that approval Policy Selection Uses Deterministic Matching Order.
    [<Test>]
    member _.ApprovalPolicySelectionUsesDeterministicMatchingOrder() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let laterPolicy = approvalPolicyFor dto (Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")) 1
        let earlierPolicy = approvalPolicyFor dto (Guid.Parse("11111111-1111-1111-1111-111111111111")) 3

        let nonPromotionPolicy = { approvalPolicyFor dto (Guid.Parse("00000000-0000-0000-0000-000000000001")) 1 with Subject = "webhook" }

        let wrongScopePolicy = { approvalPolicyFor dto (Guid.Parse("00000000-0000-0000-0000-000000000002")) 1 with RepositoryId = Guid.NewGuid() }

        match PromotionSet.selectApprovalPolicy dto [ laterPolicy; wrongScopePolicy; nonPromotionPolicy; earlierPolicy ] with
        | Option.Some selected -> Assert.That(selected.ApprovalPolicyId, Is.EqualTo(earlierPolicy.ApprovalPolicyId))
        | Option.None -> Assert.Fail("Expected a matching approval policy.")

    /// Verifies that invalid Matching Approval Policy Is Reported Instead Of Dropped.
    [<Test>]
    member _.InvalidMatchingApprovalPolicyIsReportedInsteadOfDropped() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let invalidPolicy = { approvalPolicyFor dto (Guid.Parse("11111111-1111-1111-1111-111111111111")) 1 with RequiredResponder = " " }
        let validPolicy = approvalPolicyFor dto (Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")) 1

        match PromotionSet.selectApprovalPolicyOrInvalid dto [ validPolicy; invalidPolicy ] with
        | Error(PromotionSet.InvalidMatchingApprovalPolicy selected) -> Assert.That(selected.ApprovalPolicyId, Is.EqualTo(invalidPolicy.ApprovalPolicyId))
        | Ok _ -> Assert.Fail("Expected invalid matching approval policy to block apply gate selection.")
        | Error _ -> Assert.Fail("Expected the invalid matching approval policy to be reported.")

    /// Verifies that multiple Matching Approval Policies Are Rejected Instead Of Collapsed.
    [<Test>]
    member _.MultipleMatchingApprovalPoliciesAreRejectedInsteadOfCollapsed() =
        let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
        let firstPolicy = approvalPolicyFor dto (Guid.Parse("11111111-1111-1111-1111-111111111111")) 1
        let secondPolicy = approvalPolicyFor dto (Guid.Parse("22222222-2222-2222-2222-222222222222")) 1

        match PromotionSet.selectApprovalPolicyOrInvalid dto [ secondPolicy; firstPolicy ] with
        | Error(PromotionSet.MultipleMatchingApprovalPolicies matchingPolicies) ->
            Assert.That(matchingPolicies.Length, Is.EqualTo(2))
            Assert.That(matchingPolicies[0].ApprovalPolicyId, Is.EqualTo(firstPolicy.ApprovalPolicyId))
        | Ok _ -> Assert.Fail("Expected multiple matching approval policies to block apply gate selection.")
        | Error _ -> Assert.Fail("Expected multiple matching approval policies to be reported.")

    /// Verifies that current Policy Resolver Overrides Stale Caller Snapshot At Apply Gate.
    [<Test>]
    member _.CurrentPolicyResolverOverridesStaleCallerSnapshotAtApplyGate() =
        task {
            let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
            let stalePolicy = approvalPolicyFor dto (Guid.Parse("11111111-1111-1111-1111-111111111111")) 1
            let currentPolicy = approvalPolicyFor dto (Guid.Parse("22222222-2222-2222-2222-222222222222")) 2
            let resolver = FixedApprovalPolicySnapshotResolver([ currentPolicy ]) :> IApprovalPolicySnapshotResolver

            let! policiesResult = PromotionSet.currentApprovalPoliciesForGate (Some resolver) dto [ stalePolicy ] "corr-current-policy"

            match policiesResult with
            | Ok policies ->
                match PromotionSet.selectApprovalPolicy dto policies with
                | Option.Some selected -> Assert.That(selected.ApprovalPolicyId, Is.EqualTo(currentPolicy.ApprovalPolicyId))
                | Option.None -> Assert.Fail("Expected current resolver policy to be selected.")
            | Error graceError -> Assert.Fail($"Expected resolver policies, but got {graceError.Error}.")
        }

    /// Verifies that missing Current Policy Resolver Fails Closed When No Fallback Snapshots Exist.
    [<Test>]
    member _.MissingCurrentPolicyResolverFailsClosedWhenNoFallbackSnapshotsExist() =
        task {
            let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed

            let! policiesResult = PromotionSet.currentApprovalPoliciesForGate Option.None dto [] "corr-missing-policy-resolver"

            match policiesResult with
            | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("Approval policy resolver is unavailable for promotion apply."))
            | Ok _ -> Assert.Fail("Expected missing resolver without fallback snapshots to fail closed.")
        }

    /// Verifies that non Hosted Fallback Snapshots Remain Usable When Explicitly Supplied.
    [<Test>]
    member _.NonHostedFallbackSnapshotsRemainUsableWhenExplicitlySupplied() =
        task {
            let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
            let fallbackPolicy = approvalPolicyFor dto (Guid.Parse("11111111-1111-1111-1111-111111111111")) 1

            let! policiesResult = PromotionSet.currentApprovalPoliciesForGate Option.None dto [ fallbackPolicy ] "corr-fallback-policy"

            match policiesResult with
            | Ok [ selected ] -> Assert.That(selected.ApprovalPolicyId, Is.EqualTo(fallbackPolicy.ApprovalPolicyId))
            | Ok policies -> Assert.Fail($"Expected one fallback policy, got {policies.Length}.")
            | Error graceError -> Assert.Fail($"Expected fallback snapshots, but got {graceError.Error}.")
        }

    /// Verifies that derived Approval Summary Reports Invalid Matching Policy As Stale.
    [<Test>]
    member _.DerivedApprovalSummaryReportsInvalidMatchingPolicyAsStale() =
        task {
            let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
            let invalidPolicy = { approvalPolicyFor dto (Guid.NewGuid()) 1 with RequiredResponder = " " }

            Grace.Server.ApprovalStore.upsertPolicy (storedApprovalPolicyFor dto invalidPolicy)
            |> ignore

            let! summary = Grace.Server.PromotionSet.deriveApprovalSummary dto "corr-invalid-summary"

            Assert.That(summary.State, Is.EqualTo(PromotionSetApprovalState.Stale))
            Assert.That(summary.ApprovalPolicyId, Is.EqualTo(Some invalidPolicy.ApprovalPolicyId))

            Assert.That(
                summary.Reason,
                Is.EqualTo(Some "Approval policy is invalid for apply because RequiredResponder is blank or policy identity is invalid.")
            )
        }

    /// Verifies that derived Approval Summary Reports Multiple Matching Policies As Stale.
    [<Test>]
    member _.DerivedApprovalSummaryReportsMultipleMatchingPoliciesAsStale() =
        task {
            let dto = existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed
            let firstPolicy = approvalPolicyFor dto (Guid.NewGuid()) 1
            let secondPolicy = approvalPolicyFor dto (Guid.NewGuid()) 1

            Grace.Server.ApprovalStore.upsertPolicy (storedApprovalPolicyFor dto firstPolicy)
            |> ignore

            Grace.Server.ApprovalStore.upsertPolicy (storedApprovalPolicyFor dto secondPolicy)
            |> ignore

            let! summary = Grace.Server.PromotionSet.deriveApprovalSummary dto "corr-multiple-summary"

            Assert.That(summary.State, Is.EqualTo(PromotionSetApprovalState.Stale))
            Assert.That(summary.ApprovalPolicyId.IsNone, Is.True)
            Assert.That(summary.Reason, Is.EqualTo(Some "Multiple enabled approval policies match promotion apply scope; apply requires exactly one."))
        }

    /// Verifies that derived Approval Summary Reports Past Expires At Pending Request As Stale.
    [<Test>]
    member _.DerivedApprovalSummaryReportsPastExpiresAtPendingRequestAsStale() = assertPastExpiresAtSummaryIsStaleFor ApprovalRequestStatus.Pending

    /// Verifies that derived Approval Summary Reports Past Expires At Approved Request As Stale.
    [<Test>]
    member _.DerivedApprovalSummaryReportsPastExpiresAtApprovedRequestAsStale() = assertPastExpiresAtSummaryIsStaleFor ApprovalRequestStatus.Approved

    /// Verifies that approval Request Must Match Exact Current Attempt Identity.
    [<Test>]
    member _.ApprovalRequestMustMatchExactCurrentAttemptIdentity() =
        let dto = { existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed with StepsComputationAttempt = 4 }

        let policy = approvalPolicyFor dto (Guid.NewGuid()) 2
        let currentRequest = approvalRequestFor dto policy

        let priorAttemptRequest = { currentRequest with Scope = { currentRequest.Scope with StepsComputationAttempt = Option.Some 3 } }

        let priorPolicyVersionRequest =
            { currentRequest with
                ApprovalPolicyVersion = policy.Version - 1
                Scope = { currentRequest.Scope with ApprovalPolicyVersion = Option.Some(policy.Version - 1) }
            }

        Assert.That(PromotionSet.requestMatchesCurrentAttempt dto policy currentRequest, Is.True)
        Assert.That(PromotionSet.requestMatchesCurrentAttempt dto policy priorAttemptRequest, Is.False)
        Assert.That(PromotionSet.requestMatchesCurrentAttempt dto policy priorPolicyVersionRequest, Is.False)

    /// Verifies that generated Approval Request Id Includes Current Attempt Identity.
    [<Test>]
    member _.GeneratedApprovalRequestIdIncludesCurrentAttemptIdentity() =
        let dto = { existingPromotionSet PromotionSetStatus.Ready StepsComputationStatus.Computed with StepsComputationAttempt = 4 }

        let policy = approvalPolicyFor dto (Guid.NewGuid()) 1
        let currentRequest = approvalRequestFor dto policy

        let replayRequest = { currentRequest with ApprovalRequestId = Guid.NewGuid() }

        let nextAttemptRequest = { currentRequest with Scope = { currentRequest.Scope with StepsComputationAttempt = Option.Some 5 } }

        Assert.That(PromotionSet.buildGeneratedApprovalRequestId replayRequest, Is.EqualTo(PromotionSet.buildGeneratedApprovalRequestId currentRequest))

        Assert.That(
            PromotionSet.buildGeneratedApprovalRequestId nextAttemptRequest,
            Is.Not.EqualTo(PromotionSet.buildGeneratedApprovalRequestId currentRequest)
        )

    /// Verifies promotion retries reuse identity only while every varying immutable Reference input remains exact.
    [<Test>]
    member _.PromotionReferenceIdentityIsStableAndImmutableInputScoped() =
        let promotionSetId = Guid.Parse("11111111-7300-4000-8000-111111111111")
        let stepId = Guid.Parse("22222222-7300-4000-8000-222222222222")
        let appliedDirectoryVersionId = Guid.Parse("33333333-7300-4000-8000-333333333333")

        let step: PromotionSetStep =
            {
                StepId = stepId
                Order = 1
                OriginalPromotion =
                    {
                        BranchId = Guid.Parse("44444444-7300-4000-8000-444444444444")
                        ReferenceId = Guid.Parse("55555555-7300-4000-8000-555555555555")
                        DirectoryVersionId = Guid.Parse("66666666-7300-4000-8000-666666666666")
                    }
                OriginalBasePromotionReferenceId = Guid.Parse("77777777-7300-4000-8000-777777777777")
                OriginalBaseDirectoryVersionId = Guid.Parse("88888888-7300-4000-8000-888888888888")
                ComputedAgainstBaseDirectoryVersionId = Guid.Parse("99999999-7300-4000-8000-999999999999")
                AppliedDirectoryVersionId = appliedDirectoryVersionId
                ConflictSummaryArtifactId = Option.None
                ConflictStatus = StepConflictStatus.NoConflicts
            }

        let baseId = Guid.NewGuid()
        let referenceId = PromotionSet.buildPromotionReferenceId promotionSetId baseId step false
        Assert.That(PromotionSet.buildPromotionReferenceId promotionSetId (Guid.NewGuid()) step false, Is.Not.EqualTo(referenceId))

        Assert.That(PromotionSet.buildPromotionReferenceId promotionSetId baseId step false, Is.EqualTo(referenceId))

        Assert.That(
            PromotionSet.buildPromotionReferenceId promotionSetId baseId { step with AppliedDirectoryVersionId = Guid.NewGuid() } false,
            Is.Not.EqualTo(referenceId)
        )

        Assert.That(PromotionSet.buildPromotionReferenceId promotionSetId baseId { step with Order = 2 } false, Is.Not.EqualTo(referenceId))
        Assert.That(PromotionSet.buildPromotionReferenceId promotionSetId baseId { step with StepId = Guid.NewGuid() } false, Is.Not.EqualTo(referenceId))
        Assert.That(PromotionSet.buildPromotionReferenceId promotionSetId baseId step true, Is.Not.EqualTo(referenceId))

    /// Verifies that update Input Promotions Rejected After Success.
    [<Test>]
    member _.UpdateInputPromotionsRejectedAfterSuccess() =
        let dto = existingPromotionSet PromotionSetStatus.Succeeded StepsComputationStatus.Computed
        let metadata = createMetadata "corr-update-succeeded"

        let pointers =
            [
                { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
            ]

        match PromotionSet.validateCommandForState [] dto (PromotionSetCommand.UpdateInputPromotions pointers) metadata with
        | Ok _ -> Assert.Fail("Expected update-input validation to fail for succeeded PromotionSet.")
        | Error graceError -> Assert.That(graceError.Error, Is.EqualTo("PromotionSet has already succeeded and cannot be edited."))

    /// Verifies that blank PromotionSet visibility inputs preserve the existing public workflow default.
    [<Test>]
    member _.PromotionSetVisibilityResolverDefaultsToPublicRepositoryOwned() =
        let parameters = CreatePromotionSetParameters()

        match Grace.Server.PromotionSet.resolvePromotionSetVisibility parameters with
        | Ok(visibility, ownership) ->
            Assert.That(visibility, Is.EqualTo(ResourceVisibility.Public))
            Assert.That(ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))
        | Error errorMessage -> Assert.Fail($"Expected default visibility resolution, got {errorMessage}.")

    /// Verifies that private PromotionSet visibility always resolves to contributor-owned hidden workflow state.
    [<Test>]
    member _.PromotionSetVisibilityResolverMakesPrivateContributorOwned() =
        let parameters = CreatePromotionSetParameters()
        parameters.Visibility <- "Private"

        match Grace.Server.PromotionSet.resolvePromotionSetVisibility parameters with
        | Ok(visibility, ownership) ->
            Assert.That(visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))
        | Error errorMessage -> Assert.Fail($"Expected private visibility resolution, got {errorMessage}.")

    /// Verifies that conflicting PromotionSet visibility inputs are rejected instead of becoming observable no-ops.
    [<Test>]
    member _.PromotionSetVisibilityResolverRejectsPrivateRepositoryOwnedConflict() =
        let parameters = CreatePromotionSetParameters()
        parameters.Visibility <- "Private"
        parameters.Ownership <- "RepositoryOwned"

        match Grace.Server.PromotionSet.resolvePromotionSetVisibility parameters with
        | Error errorMessage -> Assert.That(errorMessage, Is.EqualTo("Private PromotionSet visibility requires ContributorOwned ownership."))
        | Ok _ -> Assert.Fail("Expected private RepositoryOwned conflict to be rejected.")

    /// Verifies that hidden duplicate creates use the same success body type as unused caller-supplied create ids.
    [<Test>]
    member _.HiddenDuplicateCreateReturnValueMatchesCreateSuccessEnvelopeShape() =
        let promotionSetId: PromotionSetId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee")
        let context = DefaultHttpContext()
        context.Items[Constants.CorrelationId] <- "corr-hidden-duplicate-create"
        context.Request.Path <- PathString("/promotionSet/create")

        let parameters = CreatePromotionSetParameters()
        parameters.PromotionSetId <- $"{promotionSetId}"
        parameters.TargetBranchId <- "ffffffff-ffff-ffff-ffff-ffffffffffff"
        parameters.Visibility <- "Private"

        let returnValue = Grace.Server.PromotionSet.hiddenPromotionSetCreateReturnValue context parameters promotionSetId

        Assert.That(returnValue.ReturnValue, Is.EqualTo("Promotion set command succeeded."))
        Assert.That(returnValue.CorrelationId, Is.EqualTo("corr-hidden-duplicate-create"))
        Assert.That(returnValue.Properties[nameof PromotionSetId], Is.EqualTo(box promotionSetId))
        Assert.That(returnValue.Properties["Path"], Is.EqualTo("/promotionSet/create"))
