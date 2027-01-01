namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors
open Grace.Server.ManifestContributionDiagnosis
open Grace.Server.ManifestContributionRepair
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Reference
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module RepositoryContentCounterActor = Grace.Actors.RepositoryContentCounter
module ManifestContributionDiagnosis = Grace.Server.ManifestContributionDiagnosis
module ManifestContributionRepair = Grace.Server.ManifestContributionRepair

/// Proves finite manifest repair from production-reachable bounded diagnosis reports without starting Aspire.
[<Parallelizable(ParallelScope.All)>]
type ManifestContributionRepairServerTests() =

    let ownerId = Guid.Parse("11111111-7350-4000-8000-111111111111")

    let organizationId = Guid.Parse("22222222-7350-4000-8000-222222222222")

    let repositoryId = Guid.Parse("33333333-7350-4000-8000-333333333333")

    let rootDirectoryVersionId = Guid.Parse("44444444-7350-4000-8000-444444444444")

    let childDirectoryVersionId = Guid.Parse("55555555-7350-4000-8000-555555555555")

    let staleDirectoryVersionId = Guid.Parse("66666666-7350-4000-8000-666666666666")

    let referenceId = Guid.Parse("77777777-7350-4000-8000-777777777777")

    let storagePoolId = StoragePoolId "repair:pool"
    let fileContentHash = FileContentHash(String.replicate 64 "b")

    let finalizedManifest =
        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId "fixed-v1",
                fileContentHash,
                4L,
                storagePoolId,
                [
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "c"), 0L, 2L)
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "d"), 2L, 2L)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    let manifestAddress = finalizedManifest.ManifestAddress

    let workflowRanges =
        finalizedManifest.Blocks
        |> Seq.distinctBy (fun block -> block.Address)
        |> Seq.map (fun block -> { StoragePoolId = storagePoolId; ContentBlockAddress = block.Address })
        |> Seq.toArray

    /// Creates one DirectoryVersion source with optional children and direct manifest content.
    let directoryVersionDto id children includesManifest =
        let files = List<FileVersion>()

        if includesManifest then
            let file = FileVersion.CreateWithHashes (RelativePath "repair.bin") (Sha256Hash "sha-repair") (Blake3Hash fileContentHash) "" true 4L

            file.ContentReference <- FileContentReference.FileManifest finalizedManifest

            files.Add file

        let directories = List<DirectoryVersionId>()
        children |> Seq.iter directories.Add

        {
            DirectoryVersion =
                DirectoryVersion.CreateWithHashes
                    id
                    ownerId
                    organizationId
                    repositoryId
                    (RelativePath ".")
                    (Sha256Hash $"sha-{id:N}")
                    (Blake3Hash $"b3-{id:N}")
                    directories
                    files
                    (if includesManifest then 4L else 0L)
            RecursiveSize = if includesManifest then 4L else 0L
            DeletedAt = None
            DeleteReason = String.Empty
            HashesValidated = true
        }

    /// Creates one live Reference source for any supported ReferenceType.
    let referenceDto referenceType =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = Guid.Parse("88888888-7350-4000-8000-888888888888")
            DirectoryId = rootDirectoryVersionId
            Sha256Hash = Sha256Hash "sha-root"
            Blake3Hash = Blake3Hash "b3-root"
            ReferenceType = referenceType
            CreatedAt = NodaTime.Instant.FromUtc(2026, 7, 28, 12, 0)
        }

    /// Creates the exact manifest relationship named by one DirectoryVersion source.
    let manifestRelationship directoryVersionId =
        ExactRelationship.DirectoryVersionManifest
            { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = directoryVersionId }

    /// Creates the exact parent relationship named by the root DirectoryVersion source.
    let parentRelationship =
        ExactRelationship.ParentChild
            { RepositoryId = repositoryId; ParentDirectoryVersionId = rootDirectoryVersionId; ChildDirectoryVersionId = childDirectoryVersionId }

    /// Creates the exact Reference-root relationship named by the live Reference source.
    let referenceRelationship =
        ExactRelationship.ReferenceRoot { RepositoryId = repositoryId; RootDirectoryVersionId = rootDirectoryVersionId; ReferenceId = referenceId }

    /// Creates a completed physical contribution workflow for the source manifest ranges.
    let completedWorkflow counterRevision =
        let operationId = ManifestContributionWorkflowOperationId "repair-completed"

        { ManifestContributionWorkflowDto.Default with
            RepositoryId = repositoryId
            StoragePoolId = storagePoolId
            ManifestAddress = manifestAddress
            Direction = ManifestContributionDirection.Increment
            LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
            StartOperationId = Some operationId
            LastOperationId = Some operationId
            Ranges = workflowRanges
            CompletedRanges =
                workflowRanges
                |> Array.map (fun range ->
                    { OperationId = operationId; RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; Range = range })
            FailedRanges = Array.empty
            CounterRevision = counterRevision
            Revision = 8L
        }

    /// Creates a valid finite exact-relationship read bound.
    let readBound value =
        match ExactRelationshipReadBound.create value with
        | Ok bound -> bound
        | Error error -> invalidOp error

    /// Creates production-shaped diagnosis dependencies over mutable actor, workflow, and projection state.
    let diagnosisDependenciesWithWorkflow
        currentReference
        (directoryVersions: Map<DirectoryVersionId, DirectoryVersionDto>)
        (relationships: HashSet<ExactRelationship>)
        (counter: unit -> RepositoryContentCounterDto)
        (workflow: unit -> ManifestContributionWorkflowDto)
        =
        {
            GetReference = fun _ _ _ -> Task.FromResult currentReference
            GetDirectoryVersion =
                fun _ id _ ->
                    Task.FromResult(
                        directoryVersions
                        |> Map.tryFind id
                        |> Option.defaultValue DirectoryVersionDto.Default
                    )
            EnumerateRelationships =
                fun partition _ continuationToken _ ->
                    if continuationToken.IsSome then
                        Task.FromResult { Relationships = Array.empty; ContinuationToken = None }
                    else
                        let matching =
                            relationships
                            |> Seq.filter (fun relationship -> ExactRelationshipKey.partition relationship = Ok partition)
                            |> Seq.toArray

                        Task.FromResult { Relationships = matching; ContinuationToken = None }
            VerifyRelationship =
                fun relationship _ ->
                    Task.FromResult(
                        if relationships.Contains relationship then
                            ExactRelationshipPresence.Present
                        else
                            ExactRelationshipPresence.Absent
                    )
            GetCounter = fun _ _ -> Task.FromResult(counter ())
            GetWorkflow = fun _ _ -> Task.FromResult(workflow ())
            GetRecentResult = fun _ _ _ -> Task.FromResult None
        }

    /// Creates production-shaped diagnosis dependencies with completed Increment accounting.
    let diagnosisDependencies
        currentReference
        (directoryVersions: Map<DirectoryVersionId, DirectoryVersionDto>)
        (relationships: HashSet<ExactRelationship>)
        (counter: unit -> RepositoryContentCounterDto)
        =
        diagnosisDependenciesWithWorkflow currentReference directoryVersions relationships counter (fun () -> completedWorkflow (counter ()).Revision)

    /// Runs the production diagnosis engine for one selector and mutable test state.
    let diagnose dependencies selector = diagnoseWith dependencies "2026-07-28T12:00:00Z" "corr-repair" CancellationToken.None (readBound 20) selector

    /// Returns a fully initialized logical counter snapshot.
    let logicalCounter count revision =
        { RepositoryContentCounterDto.Default with
            RepositoryId = repositoryId
            StoragePoolId = storagePoolId
            ManifestAddress = manifestAddress
            Count = count
            Revision = revision
        }

    /// Extracts a successful repair plan with assertion-friendly failure output.
    let expectPlan report =
        match buildPlan report with
        | Ok plan -> plan
        | Error error ->
            Assert.Fail($"Expected a valid repair plan, got {error}.")
            Array.empty

    /// Verifies report digest validation rejects mismatches, tampering, and JSON literal null.
    [<Test>]
    member _.RequestValidationRejectsWrongHashTamperingAndNullReport() =
        task {
            let relationships = HashSet<ExactRelationship>([ manifestRelationship rootDirectoryVersionId ])

            let counter = logicalCounter 1L 7L

            let dependencies =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList
                        [
                            rootDirectoryVersionId, directoryVersionDto rootDirectoryVersionId Array.empty true
                        ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose dependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let serialized = JsonSerializer.Serialize(report, Grace.Shared.Constants.JsonSerializerOptions)

            match validateRequest serialized (String.replicate 64 "0") false with
            | Ok _ -> Assert.Fail("Expected the wrong digest to reject.")
            | Error error -> Assert.That(error, Does.Contain("does not match"))

            let tampered = serialized.Replace("\"StoredCount\": 1", "\"StoredCount\": 2")

            match validateRequest tampered report.ReportSha256 false with
            | Ok _ -> Assert.Fail("Expected tampered report JSON to reject.")
            | Error error -> Assert.That(error, Does.Contain("SHA-256"))

            match validateRequest "null" report.ReportSha256 false with
            | Ok _ -> Assert.Fail("Expected JSON literal null to reject.")
            | Error error -> Assert.That(error, Does.Contain("diagnosis JSON"))
        }

    /// Verifies the HTTP route handles a JSON literal null body without dereferencing request parameters.
    [<Test>]
    member _.NullRequestBodyReturnsBadRequest() =
        task {
            let context = DefaultHttpContext()
            let bytes = Encoding.UTF8.GetBytes("null")
            context.Request.Body <- new MemoryStream(bytes)
            context.Request.ContentType <- "application/json"
            context.Response.Body <- new MemoryStream()

            context.RequestServices <-
                ServiceCollection().AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions)).BuildServiceProvider()

            let next: HttpFunc = fun httpContext -> Task.FromResult(Some httpContext)

            let! _ = ManifestContributionRepair.Repair next context

            Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest))
        }

    /// Supplies a kept ReferenceType and an automatically deleted one to the uniform original-event republication proof.
    static member ReferenceTypes = [| ReferenceType.Commit; ReferenceType.Save |]

    /// Verifies a missing Reference root uses the same original Created-event republication action for each ReferenceType.
    [<TestCaseSource("ReferenceTypes")>]
    member _.MissingReferenceRootRepublishesOriginalCreatedEvent(referenceType) =
        task {
            let reference = referenceDto referenceType

            let relationships = HashSet<ExactRelationship>([ manifestRelationship rootDirectoryVersionId ])

            let counter = logicalCounter 1L 7L

            let dependencies =
                diagnosisDependencies
                    reference
                    (Map.ofList
                        [
                            rootDirectoryVersionId, directoryVersionDto rootDirectoryVersionId Array.empty true
                        ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose dependencies (DiagnosisSelector.ReferenceId(referenceId, None))

            let action =
                expectPlan report
                |> Array.find (fun mutation -> mutation.Action.Kind = "RepublishReferenceCreated")

            let mutable reads = 0
            let mutable republishes = 0

            let repairDependencies =
                {
                    GetReference =
                        fun id ->
                            reads <- reads + 1
                            Assert.That(id, Is.EqualTo(referenceId))
                            Task.FromResult reference
                    RepublishReferenceCreated =
                        fun id ->
                            republishes <- republishes + 1
                            Assert.That(id, Is.EqualTo(referenceId))
                            Task.CompletedTask
                    GetDirectoryVersion =
                        fun _ ->
                            Task.FromException<DirectoryVersionDto>(InvalidOperationException("Reference repair must not use DirectoryVersion accounting."))
                    GetOrAdd =
                        fun _ _ ->
                            Task.FromException<ExactRelationshipWriteOutcome>(
                                InvalidOperationException("Reference-root repair must flow through event republication.")
                            )
                }

            do! repairMissingRelationshipWith repairDependencies report action CancellationToken.None

            Assert.That(reads, Is.EqualTo(1))
            Assert.That(republishes, Is.EqualTo(1))
        }

    /// Issue #1159, decision 1159R2A: the relationship repair rejects a missing DirectoryVersionManifest relationship before
    /// it reads or writes anything, so a caller that skips repairWith's refusal can't write one either.
    [<Test>]
    member _.MissingManifestRelationshipIsRejectedByTheRelationshipRepair() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true

            let relationships = HashSet<ExactRelationship>()
            let counter = logicalCounter 1L 7L

            let dependencies = diagnosisDependencies ReferenceDto.Default (Map.ofList [ rootDirectoryVersionId, source ]) relationships (fun () -> counter)

            let! report = diagnose dependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let action = expectPlan report |> Array.exactlyOne
            let calls = ResizeArray<string>()

            let repairDependencies =
                {
                    GetReference =
                        fun _ ->
                            calls.Add "GetReference"
                            Task.FromResult ReferenceDto.Default
                    RepublishReferenceCreated =
                        fun _ ->
                            calls.Add "RepublishReferenceCreated"
                            Task.CompletedTask
                    GetDirectoryVersion =
                        fun _ ->
                            calls.Add "GetDirectoryVersion"
                            Task.FromResult source
                    GetOrAdd =
                        fun _ _ ->
                            calls.Add "GetOrAdd"
                            Task.FromResult ExactRelationshipWriteOutcome.Changed
                }

            let! error =
                Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                    repairMissingRelationshipWith repairDependencies report action CancellationToken.None :> Task)

            Assert.That(error.Message, Does.Contain "Save retry")
            Assert.That(calls, Is.Empty)
        }

    /// Issue #1159, decision 1159R2A: a repair leaves a missing DirectoryVersionManifest relationship, and its manifest's
    /// count, to the Save retry. The waiting Save has neither counted the manifest nor written its relationship. When another
    /// Save has counted it and not yet written its own relationship, the count looks correct. Writing the waiting Save's
    /// relationship would then leave three relationships and a count of 2. With no other Save in progress, raising the count
    /// would make the retry count the manifest twice.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.OperatorRepairLeavesAMissingManifestRelationshipToTheSaveRetry(otherSaveInProgress: bool) =
        task {
            let completeId, inProgressId, waitingId = rootDirectoryVersionId, childDirectoryVersionId, staleDirectoryVersionId
            let relationships = HashSet<ExactRelationship>()
            let metadata = EventMetadata.New "corr-missing-link" "GraceSystem"
            let mutable counter = RepositoryContentCounterDto.Default

            let withoutRedis =
                { new IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None
                    member _.TrySetAsync(_, _, _, _, _) = Task.FromResult false
                }

            let persist snapshot =
                counter <- snapshot
                Task.CompletedTask

            let verify relationship _ =
                Task.FromResult(
                    if relationships.Contains relationship then
                        ExactRelationshipPresence.Present
                    else
                        ExactRelationshipPresence.Absent
                )

            /// Accounts for one DirectoryVersion's manifest the way a delivered Save does.
            let save directoryVersionId writeRelationship =
                let relationship =
                    { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = directoryVersionId }

                let addReference () =
                    task {
                        let command =
                            RepositoryContentCounterCommand.AddReference(
                                Grace.Server.ManifestContributionAccounting.directoryVersionManifestOperationId relationship,
                                repositoryId,
                                storagePoolId,
                                manifestAddress,
                                finalizedManifest.Size
                            )

                        match!
                            RepositoryContentCounterActor.handleWithRecentResult withoutRedis persist None counter command metadata CancellationToken.None
                        with
                        | Ok _ -> ()
                        | Error error -> invalidOp error.Error
                    }
                    :> Task

                Grace.Server.ManifestContributionAccounting.ensureDirectoryVersionManifestWith
                    verify
                    addReference
                    writeRelationship
                    (ExactRelationship.DirectoryVersionManifest relationship)
                    CancellationToken.None
                :> Task

            let writeRelationship relationship _ =
                relationships.Add relationship |> ignore
                Task.FromResult ExactRelationshipWriteOutcome.Changed

            // The first add started the physical contribution, so the completed workflow records its revision.
            let diagnosisDeps =
                diagnosisDependenciesWithWorkflow
                    ReferenceDto.Default
                    ([ completeId; inProgressId; waitingId ]
                     |> List.map (fun id -> id, directoryVersionDto id Array.empty true)
                     |> Map.ofList)
                    relationships
                    (fun () -> counter)
                    (fun () -> completedWorkflow 1L)

            let selector = DiagnosisSelector.DirectoryVersionId(waitingId, None)

            let repairDependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction = fun _ _ action _ -> invalidOp $"The repair ran {action.Action.Kind}."
                }

            /// Runs the operator repair as a dry run and then for real, and requires both to change nothing.
            let refuseRepair (expectedStored: int64) (expectedRebuilt: int64) =
                task {
                    let counterBefore = counter
                    let relationshipsBefore = Seq.toArray relationships
                    let! signed = diagnose diagnosisDeps selector
                    let evidence = Array.exactlyOne signed.CountEvidence
                    Assert.That(evidence.StoredCount, Is.EqualTo(Some expectedStored))
                    Assert.That(evidence.RebuiltCount, Is.EqualTo(Some expectedRebuilt))

                    for execute in [ false; true ] do
                        let! refused =
                            repairWith repairDependencies "2026-12-25T21:10:00Z" "corr-missing-link" CancellationToken.None (readBound 20) signed execute

                        Assert.That(refused.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain, refused.Message)
                        Assert.That(refused.ProposedActions, Is.Empty)
                        Assert.That(refused.AppliedActions, Is.Empty)
                        Assert.That(refused.Message, Does.Contain "Save retry")
                        Assert.That(refused.Message, Does.Contain(ManifestContributionDiagnosis.relationshipIdentity (manifestRelationship waitingId)))
                        Assert.That(refused.Message, Does.Not.Contain "Refused to lower")

                    Assert.That(counter, Is.EqualTo counterBefore, "The refused repair must not change the counter.")
                    Assert.That(relationships, Is.EquivalentTo relationshipsBefore, "The refused repair must not change relationships.")
                }

            do! save completeId writeRelationship

            if otherSaveInProgress then
                // The repair runs after this Save counts its manifest and before it writes the relationship.
                do!
                    save inProgressId (fun relationship cancellationToken ->
                        task {
                            do! refuseRepair 2L 2L
                            return! writeRelationship relationship cancellationToken
                        })
            else
                do! refuseRepair 1L 2L

            do! save waitingId writeRelationship

            let expectedHolders = if otherSaveInProgress then 3 else 2
            Assert.That(relationships, Has.Count.EqualTo expectedHolders)
            Assert.That(counter.Count, Is.EqualTo(int64 expectedHolders), "The Save retry must leave one count for each relationship.")

            let! afterRetry = diagnose diagnosisDeps selector
            Assert.That(afterRetry.Outcome, Is.EqualTo DiagnosisOutcome.VerifiedComplete)
        }

    /// Issue #1159, decision 1159R2A: a missing DirectoryVersionManifest relationship holds itself and its manifest's count,
    /// but not the removal of a stale relationship to the same manifest. A stored count of 1 is below the two DirectoryVersions
    /// that name the manifest, and 2 matches them. A stored count of 3 is above them, which still holds the stale relationship.
    [<TestCase(1L, true)>]
    [<TestCase(2L, true)>]
    [<TestCase(3L, false)>]
    member _.MissingManifestRelationshipDoesNotHoldStaleRelationshipRemoval(storedCount: int64, removesStale: bool) =
        task {
            let completeId, waitingId = rootDirectoryVersionId, childDirectoryVersionId
            let stale = manifestRelationship staleDirectoryVersionId

            let relationships = HashSet<ExactRelationship>([ manifestRelationship completeId; stale ])

            let counter = logicalCounter storedCount 7L

            let sources =
                Map.ofList
                    [
                        completeId, directoryVersionDto completeId Array.empty true
                        waitingId, directoryVersionDto waitingId Array.empty true
                        staleDirectoryVersionId, directoryVersionDto staleDirectoryVersionId Array.empty false
                    ]

            let diagnosisDeps = diagnosisDependencies ReferenceDto.Default sources relationships (fun () -> counter)
            let selector = DiagnosisSelector.DirectoryVersionId(waitingId, None)

            let removal =
                {
                    GetDirectoryVersion = fun id -> Task.FromResult sources[id]
                    GetCounter = fun _ -> Task.FromResult counter
                    GetWorkflow = fun _ -> Task.FromResult(completedWorkflow counter.Revision)
                    EnsureAbsent =
                        fun relationship _ ->
                            relationships.Remove relationship |> ignore
                            Task.FromResult ExactRelationshipWriteOutcome.Changed
                }

            let repairDependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction =
                        fun signedReport currentReport action cancellationToken ->
                            match action.Action.Kind, action.Target with
                            | "RemoveStaleExactRelationship", RepairMutationTarget.Relationship(ExactRelationship.DirectoryVersionManifest relationship) ->
                                removeStaleRelationshipWith removal signedReport currentReport action.Action.Identity relationship cancellationToken :> Task
                            | _ -> invalidOp $"The repair ran {action.Action.Kind}."
                }

            let! signed = diagnose diagnosisDeps selector
            let! repaired = repairWith repairDependencies "2026-12-25T21:20:00Z" "corr-missing-and-stale" CancellationToken.None (readBound 20) signed true

            let expectedActions =
                if removesStale then
                    [|
                        { Kind = "RemoveStaleExactRelationship"; Identity = ManifestContributionDiagnosis.relationshipIdentity stale }
                    |]
                else
                    Array.empty

            let expectedRelationships =
                [
                    manifestRelationship completeId
                    if not removesStale then
                        stale
                ]

            Assert.That(repaired.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain, repaired.Message)
            Assert.That(repaired.ProposedActions, Is.EqualTo(expectedActions :> obj))
            Assert.That(repaired.AppliedActions, Is.EqualTo(expectedActions :> obj))
            Assert.That(relationships, Is.EquivalentTo expectedRelationships)
            Assert.That(repaired.Message, Does.Contain "Save retry")
            Assert.That(repaired.Message.Contains("Refused to lower"), Is.EqualTo(not removesStale))
        }

    /// Verifies incomplete physical evidence retains a missing manifest relationship for normal accounting replay.
    [<Test>]
    member _.MissingManifestRelationshipWithIncompleteEvidenceProducesNoRepairMutation() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true
            let relationship = manifestRelationship rootDirectoryVersionId
            let relationships = HashSet<ExactRelationship>()
            let counter = logicalCounter 0L 7L

            let incompleteWorkflow =
                { completedWorkflow counter.Revision with
                    LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress
                    CompletedRanges = Array.empty
                }

            let diagnosisDeps =
                diagnosisDependenciesWithWorkflow
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, source ])
                    relationships
                    (fun () -> counter)
                    (fun () -> incompleteWorkflow)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)
            let! report = diagnose diagnosisDeps selector

            Assert.That(report.MissingRelationships, Does.Contain(ManifestContributionDiagnosis.relationshipIdentity relationship))

            Assert.That(report.CountEvidence, Has.Exactly(1).Matches<ManifestCountEvidence>(fun evidence -> evidence.Completeness = "IncompleteRetain"))

            Assert.That(report.RepairTargets, Has.None.StartsWith("GetOrAddExactRelationship:"))

            let plan = expectPlan report
            Assert.That(plan, Is.Empty)

            let mutable writes = 0

            let repairDependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ _ _ ->
                            writes <- writes + 1
                            Task.CompletedTask
                }

            let! repaired = repairWith repairDependencies "2026-07-28T12:00:30Z" "corr-incomplete" CancellationToken.None (readBound 20) report true

            Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.IncompleteRetain))
            Assert.That(repaired.ProposedActions, Is.Empty)
            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(writes, Is.Zero)
            Assert.That(relationships.Contains relationship, Is.False)
        }

    /// Verifies complete signed evidence that becomes incomplete is rejected before the count is raised.
    [<Test>]
    member _.CountRepairRejectsEvidenceDowngradeBeforeExecution() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true
            let other = directoryVersionDto childDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship rootDirectoryVersionId
                        manifestRelationship childDirectoryVersionId
                    ]
                )

            let counter = logicalCounter 1L 7L
            let mutable workflow = completedWorkflow counter.Revision

            let diagnosisDeps =
                diagnosisDependenciesWithWorkflow
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, source; childDirectoryVersionId, other ])
                    relationships
                    (fun () -> counter)
                    (fun () -> workflow)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)
            let! signed = diagnose diagnosisDeps selector

            Assert.That((expectPlan signed |> Array.exactlyOne).Action.Kind, Is.EqualTo "ReconcileRepositoryContentCount")

            let mutable diagnosisCalls = 0
            let mutable writes = 0

            let repairDependencies =
                {
                    DiagnoseCurrent =
                        fun _ _ _ ->
                            diagnosisCalls <- diagnosisCalls + 1

                            if diagnosisCalls = 2 then
                                workflow <-
                                    { workflow with LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress; CompletedRanges = Array.empty }

                            diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ _ _ ->
                            writes <- writes + 1
                            Task.CompletedTask
                }

            let! repaired = repairWith repairDependencies "2026-07-28T12:00:45Z" "corr-downgrade" CancellationToken.None (readBound 20) signed true

            Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.IncompleteRetain))
            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(writes, Is.Zero)
            Assert.That(diagnosisCalls, Is.EqualTo(2))
        }

    /// Verifies a missing parent projection is written only after both current endpoints still establish the exact child edge.
    [<Test>]
    member _.MissingParentRelationshipUsesGetOrAddAfterImmediateEndpointRereads() =
        task {
            let root = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false

            let child = directoryVersionDto childDirectoryVersionId Array.empty true

            let relationships = HashSet<ExactRelationship>([ manifestRelationship childDirectoryVersionId ])

            let counter = logicalCounter 1L 7L

            let dependencies =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, root; childDirectoryVersionId, child ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose dependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let action =
                expectPlan report
                |> Array.find (fun mutation -> mutation.Target = RepairMutationTarget.Relationship parentRelationship)

            let calls = ResizeArray<string>()

            let repairDependencies =
                {
                    GetReference = fun _ -> Task.FromException<ReferenceDto>(InvalidOperationException())
                    RepublishReferenceCreated = fun _ -> Task.FromException(InvalidOperationException())
                    GetDirectoryVersion =
                        fun id ->
                            calls.Add $"read:{id:D}"

                            if id = rootDirectoryVersionId then
                                Task.FromResult root
                            elif id = childDirectoryVersionId then
                                Task.FromResult child
                            else
                                Task.FromException<DirectoryVersionDto>(InvalidOperationException($"Unexpected DirectoryVersion read: {id:D}"))
                    GetOrAdd =
                        fun exact _ ->
                            calls.Add "write"
                            Assert.That(exact, Is.EqualTo(parentRelationship))
                            Task.FromResult ExactRelationshipWriteOutcome.Changed
                }

            do! repairMissingRelationshipWith repairDependencies report action CancellationToken.None

            Assert.That(
                calls.ToArray(),
                Is.EqualTo(
                    [|
                        $"read:{rootDirectoryVersionId:D}"
                        $"read:{childDirectoryVersionId:D}"
                        "write"
                    |]
                    :> obj
                )
            )
        }

    /// Verifies either endpoint changing after diagnosis retains ParentChild repair without a projection write.
    [<Test>]
    member _.MissingParentRelationshipRejectsChangedEndpointsBeforeGetOrAdd() =
        task {
            let root = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false

            let child = directoryVersionDto childDirectoryVersionId Array.empty true

            let relationships = HashSet<ExactRelationship>([ manifestRelationship childDirectoryVersionId ])

            let counter = logicalCounter 1L 7L

            let diagnosisDependencies =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, root; childDirectoryVersionId, child ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose diagnosisDependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let wrongRepository = directoryVersionDto childDirectoryVersionId Array.empty true
            wrongRepository.DirectoryVersion.RepositoryId <- Guid.Parse("99999999-7350-4000-8000-999999999999")

            let wrongId = directoryVersionDto staleDirectoryVersionId Array.empty true
            let parentWithoutChild = directoryVersionDto rootDirectoryVersionId Array.empty false

            let changedEndpoints: (string * DirectoryVersionDto * (unit -> Task<DirectoryVersionDto>) * int) array =
                [|
                    "parent source changed", parentWithoutChild, (fun () -> Task.FromResult child), 0
                    "child cleared", root, (fun () -> Task.FromResult DirectoryVersionDto.Default), 1
                    "child unreadable", root, (fun () -> Task.FromException<DirectoryVersionDto>(InvalidOperationException("cleared"))), 1
                    "child wrong repository", root, (fun () -> Task.FromResult wrongRepository), 1
                    "child wrong id", root, (fun () -> Task.FromResult wrongId), 1
                |]

            let mutable scenarioIndex = 0

            while scenarioIndex < changedEndpoints.Length do
                let label, currentParent, readChild, expectedChildReads = changedEndpoints[scenarioIndex]
                let mutable writes = 0
                let mutable childReads = 0

                let missingDependencies =
                    {
                        GetReference = fun _ -> Task.FromException<ReferenceDto>(InvalidOperationException())
                        RepublishReferenceCreated = fun _ -> Task.FromException(InvalidOperationException())
                        GetDirectoryVersion =
                            fun id ->
                                if id = rootDirectoryVersionId then
                                    Task.FromResult currentParent
                                elif id = childDirectoryVersionId then
                                    childReads <- childReads + 1
                                    readChild ()
                                else
                                    Task.FromException<DirectoryVersionDto>(InvalidOperationException($"Unexpected DirectoryVersion read: {id:D}"))
                        GetOrAdd =
                            fun _ _ ->
                                writes <- writes + 1
                                Task.FromResult ExactRelationshipWriteOutcome.Changed
                    }

                let repairDependencies =
                    {
                        DiagnoseCurrent = fun _ _ _ -> Task.FromResult report
                        ApplyAction =
                            fun _ currentReport mutation cancellationToken ->
                                repairMissingRelationshipWith missingDependencies currentReport mutation cancellationToken
                    }

                let! repaired =
                    repairWith repairDependencies "2026-07-28T12:00:40Z" $"corr-endpoint-{scenarioIndex}" CancellationToken.None (readBound 20) report true

                Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.FailedRetain), label)
                Assert.That(repaired.AppliedActions, Is.Empty, label)
                Assert.That(childReads, Is.EqualTo(expectedChildReads), label)
                Assert.That(writes, Is.Zero, label)
                scenarioIndex <- scenarioIndex + 1
        }

    /// Verifies stale removal requires immediate source absence and unchanged signed counter/workflow facts.
    [<Test>]
    member _.StaleRemovalRequiresCurrentAbsenceAndUnchangedPhysicalEvidence() =
        task {
            let currentSource = directoryVersionDto rootDirectoryVersionId Array.empty true

            let staleSource = directoryVersionDto staleDirectoryVersionId Array.empty false

            let expected = manifestRelationship rootDirectoryVersionId

            let stale = manifestRelationship staleDirectoryVersionId

            let relationships = HashSet<ExactRelationship>([ expected; stale ])

            let counter = logicalCounter 1L 7L

            let dependencies =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, currentSource; staleDirectoryVersionId, staleSource ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose dependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let staleIdentity = ManifestContributionDiagnosis.relationshipIdentity stale

            let staleRelationship =
                match stale with
                | ExactRelationship.DirectoryVersionManifest relationship -> relationship
                | _ -> failwith "unreachable"

            let mutable removals = 0

            let valid =
                {
                    GetDirectoryVersion = fun _ -> Task.FromResult staleSource
                    GetCounter = fun _ -> Task.FromResult counter
                    GetWorkflow = fun _ -> Task.FromResult(completedWorkflow counter.Revision)
                    EnsureAbsent =
                        fun _ _ ->
                            removals <- removals + 1
                            Task.FromResult ExactRelationshipWriteOutcome.Changed
                }

            do! removeStaleRelationshipWith valid report report staleIdentity staleRelationship CancellationToken.None

            Assert.That(removals, Is.EqualTo(1))

            let changedSource = directoryVersionDto staleDirectoryVersionId Array.empty true

            let changed = { valid with GetDirectoryVersion = fun _ -> Task.FromResult changedSource }

            let mutable rejected = false

            try
                do! removeStaleRelationshipWith changed report report staleIdentity staleRelationship CancellationToken.None
            with :? InvalidOperationException ->
                rejected <- true

            Assert.That(rejected, Is.True)
            Assert.That(removals, Is.EqualTo(1))
        }

    /// Verifies positive logical reconciliation changes count and revision once and emits no physical contribution work.
    [<Test>]
    member _.PositiveLogicalCountRepairIsAtomicAndPhysicalContributionFree() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true

            let other = directoryVersionDto childDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship rootDirectoryVersionId
                        manifestRelationship childDirectoryVersionId
                    ]
                )

            let counter = logicalCounter 1L 7L

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, source; childDirectoryVersionId, other ])
                    relationships
                    (fun () -> counter)

            let! report = diagnose diagnosisDeps (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let action = expectPlan report |> Array.exactlyOne

            let target, rebuiltCount =
                match action.Target with
                | RepairMutationTarget.Counter(target, rebuiltCount) -> target, rebuiltCount
                | _ -> failwith "Expected a logical counter repair."

            let mutable commands = Array.empty<RepositoryContentCounterRepairCommand>

            let reconciliation =
                {
                    GetCounter = fun _ -> Task.FromResult counter
                    GetWorkflow = fun _ -> Task.FromResult(completedWorkflow counter.Revision)
                    Reconcile =
                        fun command ->
                            commands <- Array.append commands [| command |]

                            RepositoryContentCounterActor.decideRepairForKey None counter command (EventMetadata.New "corr-counter" "GraceSystem")
                            |> function
                                | Ok decision -> Task.FromResult decision
                                | Error error -> Task.FromException<RepositoryContentCounterDecision>(InvalidOperationException error.Error)
                }

            do! reconcileCounterWith reconciliation report report (readBound 20) target rebuiltCount

            Assert.That(commands, Has.Length.EqualTo(1))
            Assert.That(commands[0].ExpectedRevision, Is.EqualTo(7L))
            Assert.That(commands[0].RebuiltCount, Is.EqualTo(2L))
        }

    /// Issue #1159: a count above its relationships has two causes that the stored evidence cannot tell apart. Either a
    /// Save has counted its manifest and not yet written the relationship, or a retried Save counted the manifest twice.
    /// The operator repair refuses to lower the count in both. The Save in progress then keeps its content until its own
    /// DirectoryVersion is deleted. The manifest counted twice keeps its bytes in the storage reading.
    [<TestCase(true, 0L)>]
    [<TestCase(false, 4L)>]
    member _.OperatorRepairRefusesToLowerACountAboveItsRelationships(saveInProgress: bool, expectedReading: int64) =
        task {
            let retried = directoryVersionDto rootDirectoryVersionId Array.empty true
            let releases = ResizeArray<RepositoryContentCounterIntent>()
            let other = directoryVersionDto childDirectoryVersionId Array.empty true
            let relationships = HashSet<ExactRelationship>()
            let metadata = EventMetadata.New "corr-double-count" "GraceSystem"
            let mutable counter = RepositoryContentCounterDto.Default
            let mutable meter = Usage.RepositoryStorageMeterDto.Default

            let withoutRedis =
                { new IRepositoryCounterRecentResult with
                    member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None
                    member _.TrySetAsync(_, _, _, _, _) = Task.FromResult false
                }

            let persist snapshot =
                counter <- snapshot
                Task.CompletedTask

            let accept (result: Result<RepositoryContentCounterDecision, GraceError>) =
                match result with
                | Ok decision ->
                    decision.Intents
                    |> List.filter (fun intent -> intent.IsDecrementManifestReferenceCount)
                    |> releases.AddRange

                    decision
                | Error error -> invalidOp error.Error

            let verify relationship _ =
                Task.FromResult(
                    if relationships.Contains relationship then
                        ExactRelationshipPresence.Present
                    else
                        ExactRelationshipPresence.Absent
                )

            /// Accounts for one DirectoryVersion's manifest the way a delivered Save does.
            let save directoryVersionId writeRelationship =
                let relationship =
                    { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = directoryVersionId }

                let addReference () =
                    task {
                        let command =
                            RepositoryContentCounterCommand.AddReference(
                                Grace.Server.ManifestContributionAccounting.directoryVersionManifestOperationId relationship,
                                repositoryId,
                                storagePoolId,
                                manifestAddress,
                                finalizedManifest.Size
                            )

                        let! result =
                            RepositoryContentCounterActor.handleWithRecentResult withoutRedis persist None counter command metadata CancellationToken.None

                        accept result |> ignore
                    }
                    :> Task

                Grace.Server.ManifestContributionAccounting.ensureDirectoryVersionManifestWith
                    verify
                    addReference
                    writeRelationship
                    (ExactRelationship.DirectoryVersionManifest relationship)
                    CancellationToken.None
                :> Task

            let writeRelationship relationship _ =
                relationships.Add relationship |> ignore
                Task.FromResult ExactRelationshipWriteOutcome.Changed

            let failRelationshipWrite _ _ = Task.FromException<ExactRelationshipWriteOutcome>(TimeoutException "relationship write failed")

            /// Applies the counter's pending changes to the storage reading.
            let readStorage () =
                task {
                    let dependencies: RepositoryStorageMeter.SweepDependencies =
                        {
                            Collect = fun _ -> Task.FromResult counter.PendingMeterChanges
                            Release =
                                fun _ revisions ->
                                    counter <- RepositoryContentCounterActor.releaseMeterChanges revisions counter
                                    Task.CompletedTask
                            Record = fun _ _ -> Task.CompletedTask
                            Persist =
                                fun next ->
                                    meter <- next
                                    Task.CompletedTask
                            ReportUnreached = fun _ ex -> raise ex
                        }

                    let! _ = RepositoryStorageMeter.sweepWith dependencies meter [ storagePoolId, manifestAddress ]
                    return meter.RetainedManifestBytes
                }

            /// Physically deletes one DirectoryVersion, which releases its manifest.
            let delete (source: DirectoryVersionDto) =
                task {
                    let dependencies: Grace.Actors.DirectoryVersion.PhysicalDeletionDependencies =
                        {
                            EnumerateIncoming = fun _ _ _ -> Task.FromResult Array.empty
                            Verify = verify
                            EnsureAbsent =
                                fun relationship _ ->
                                    relationships.Remove relationship |> ignore
                                    Task.FromResult ExactRelationshipWriteOutcome.Changed
                            ReleaseManifest =
                                fun relationship _ metadata cancellationToken ->
                                    task {
                                        let command =
                                            RepositoryContentCounterCommand.RemoveReference(
                                                Grace.Actors.DirectoryVersion.manifestReleaseOperationId relationship,
                                                repositoryId,
                                                storagePoolId,
                                                manifestAddress
                                            )

                                        let! result =
                                            RepositoryContentCounterActor.handleWithRecentResult
                                                withoutRedis
                                                persist
                                                None
                                                counter
                                                command
                                                metadata
                                                cancellationToken

                                        accept result |> ignore
                                        return Grace.Actors.DirectoryVersion.Released
                                    }
                            ConfirmManifestRelease =
                                fun relationship metadata _ ->
                                    task {
                                        let! result =
                                            RepositoryContentCounterActor.completeRelationshipChange
                                                persist
                                                None
                                                counter
                                                (Grace.Actors.DirectoryVersion.manifestReleaseOperationId relationship)
                                                metadata

                                        accept result |> ignore
                                    }
                                    :> Task
                            BatchLimit = 100
                        }

                    let! disposition = Grace.Actors.DirectoryVersion.convergePhysicalDeletionWith dependencies source metadata CancellationToken.None

                    Assert.That(disposition, Is.EqualTo Grace.Actors.DirectoryVersion.PhysicalDeletionDisposition.ReadyToClear)
                }

            // The first add started the physical contribution, so the completed workflow records its revision.
            let diagnosisDeps =
                diagnosisDependenciesWithWorkflow
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, retried; childDirectoryVersionId, other ])
                    relationships
                    (fun () -> counter)
                    (fun () -> completedWorkflow 1L)

            let selector = DiagnosisSelector.DirectoryVersionId(childDirectoryVersionId, None)

            let reconciliation =
                {
                    GetCounter = fun _ -> Task.FromResult counter
                    GetWorkflow = fun _ -> Task.FromResult(completedWorkflow 1L)
                    Reconcile =
                        fun command ->
                            task {
                                let! result = RepositoryContentCounterActor.handlePositiveCountRepair persist None counter command metadata
                                return accept result
                            }
                }

            let repairDependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction =
                        fun signedReport currentReport action _ ->
                            match action.Target with
                            | RepairMutationTarget.Counter(target, rebuiltCount) ->
                                reconcileCounterWith reconciliation signedReport currentReport (readBound 20) target rebuiltCount :> Task
                            | _ -> invalidOp $"The repair planned {action.Action.Kind}."
                }

            /// Runs the operator repair as a dry run and then for real, and requires both to change nothing.
            let refuseRepair () =
                task {
                    let counterBefore = counter
                    let relationshipsBefore = Seq.toArray relationships
                    let! signed = diagnose diagnosisDeps selector

                    for execute in [ false; true ] do
                        let! refused = repairWith repairDependencies "2026-12-25T12:00:00Z" "corr-refused" CancellationToken.None (readBound 20) signed execute

                        Assert.That(refused.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain, refused.Message)
                        Assert.That(refused.ProposedActions, Is.Empty)
                        Assert.That(refused.AppliedActions, Is.Empty)
                        Assert.That(refused.Message, Does.Contain "Refused to lower")
                        Assert.That(refused.Message, Does.Contain $"{manifestAddress}")

                    Assert.That(counter, Is.EqualTo counterBefore, "The refused repair must not change the counter.")
                    Assert.That(relationships, Is.EquivalentTo relationshipsBefore, "The refused repair must not change relationships.")
                }

            if saveInProgress then
                do! save childDirectoryVersionId writeRelationship

                // The repair runs after this Save counts its manifest and before it writes the relationship.
                do!
                    save rootDirectoryVersionId (fun relationship cancellationToken ->
                        task {
                            Assert.That(counter.Count, Is.EqualTo 2L)
                            Assert.That(relationships, Has.Count.EqualTo 1)
                            do! refuseRepair ()
                            return! writeRelationship relationship cancellationToken
                        })

                Assert.That(counter.Count, Is.EqualTo 2L)
            else
                let! _ = Assert.ThrowsAsync<TimeoutException>(fun () -> save rootDirectoryVersionId failRelationshipWrite)
                do! save childDirectoryVersionId writeRelationship
                do! save rootDirectoryVersionId writeRelationship
                Assert.That(counter.Count, Is.EqualTo 3L, "The retried Save must have counted the manifest twice.")
                do! refuseRepair ()

            Assert.That(relationships, Has.Count.EqualTo 2)
            let! beforeDeletion = readStorage ()
            Assert.That(beforeDeletion, Is.EqualTo finalizedManifest.Size)

            do! delete retried
            let! afterFirstDeletion = readStorage ()
            Assert.That(afterFirstDeletion, Is.EqualTo finalizedManifest.Size, "The other DirectoryVersion still holds the manifest.")
            Assert.That(counter.Count, Is.GreaterThan 0L)
            Assert.That(releases, Is.Empty, "Content must not be released while a DirectoryVersion holds the manifest.")

            do! delete other
            let! afterLastDeletion = readStorage ()
            Assert.That(relationships, Is.Empty)
            Assert.That(afterLastDeletion, Is.EqualTo expectedReading)
            Assert.That(releases, Has.Count.EqualTo(if saveInProgress then 1 else 0))
        }

    /// A Save stopped after writing ReferenceRoot. If repair links the child now, normal processing skips its manifest.
    /// Incomplete workflow evidence omits the manifest action from the plan but leaves the same gap in the traversal.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.RepairLeavesTheChildReachableForSaveRetry(completeEvidence: bool) =
        task {
            let reference = referenceDto ReferenceType.Save

            let sources =
                Map.ofList
                    [
                        rootDirectoryVersionId, directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false
                        childDirectoryVersionId, directoryVersionDto childDirectoryVersionId [] true
                        staleDirectoryVersionId, directoryVersionDto staleDirectoryVersionId [] true
                    ]

            let other = manifestRelationship staleDirectoryVersionId
            let child = manifestRelationship childDirectoryVersionId
            let edges = HashSet<ExactRelationship>([ referenceRelationship; other ])
            let mutable counter = logicalCounter 1L 7L
            let mutable completed = completeEvidence

            let workflow () =
                let current = completedWorkflow counter.Revision

                if completed then
                    current
                else
                    { current with LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress; CompletedRanges = Array.empty }

            let deps = diagnosisDependenciesWithWorkflow reference sources edges (fun () -> counter) workflow
            let selector = DiagnosisSelector.ReferenceId(referenceId, Some repositoryId)

            let add edge _ =
                Task.FromResult(
                    if edges.Add edge then
                        ExactRelationshipWriteOutcome.Changed
                    else
                        ExactRelationshipWriteOutcome.AlreadyConverged
                )

            let missing =
                {
                    GetReference = fun _ -> Task.FromResult reference
                    RepublishReferenceCreated = fun _ -> invalidOp "The Reference root already exists."
                    GetDirectoryVersion = fun id -> Task.FromResult sources[id]
                    GetOrAdd = add
                }

            let repair =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose deps selector
                    ApplyAction = fun _ current action ct -> repairMissingRelationshipWith missing current action ct :> Task
                }

            let! signed = diagnose deps selector
            Assert.That(signed.MissingRelationships, Does.Contain(relationshipIdentity child))
            Assert.That(signed.MissingRelationships, Does.Contain(relationshipIdentity parentRelationship))

            let hasChildAction =
                expectPlan signed
                |> Array.exists (fun action -> action.Target = RepairMutationTarget.Relationship child)

            Assert.That(hasChildAction, Is.EqualTo completeEvidence)
            let! repaired = repairWith repair "2026-12-29T00:00:00Z" "corr-retry" CancellationToken.None (readBound 20) signed true
            let afterRepair = Seq.toArray edges

            // Let the existing workflow finish before delivering the original Reference event again.
            completed <- true

            let store =
                { new IExactRelationshipStore with
                    member _.EnsurePresentAsync(edge, ct) = add edge ct
                    member _.EnsureAbsentAsync(_, _) = invalidOp "No removal expected."
                    member _.EnumerateAsync(partition, bound, token, ct) = deps.EnumerateRelationships partition bound token ct
                    member _.VerifyAsync(edge, ct) = deps.VerifyRelationship edge ct
                }

            let increment () =
                counter <- { counter with Count = counter.Count + 1L; Revision = counter.Revision + 1L }
                Task.CompletedTask

            let accounting: Grace.Server.ManifestContributionAccounting.ManifestContributionAccountingDependencies =
                {
                    GetReference = fun _ _ _ -> Task.FromResult reference
                    GetDirectoryVersion = fun _ id _ -> Task.FromResult sources[id]
                    BeginGroup = fun _ _ keys _ -> Task.FromResult(Some(keys.Length, fun () -> Task.CompletedTask))
                    AcceptsOutgoingEdges = fun _ _ _ -> Task.FromResult true
                    ExactRelationships = store
                    EnsureAutomaticPhysicalDeletionReminder = fun _ _ _ _ -> Task.CompletedTask
                    EnsureDirectoryVersionManifest =
                        fun relationship _ _ ct ->
                            Grace.Server.ManifestContributionAccounting.ensureDirectoryVersionManifestWith
                                deps.VerifyRelationship
                                increment
                                add
                                (ExactRelationship.DirectoryVersionManifest relationship)
                                ct
                            :> Task
                    ScheduleRootReclaim = fun _ _ _ _ _ _ -> invalidOp "The Reference is retained."
                }

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            reference.BranchId,
                            rootDirectoryVersionId,
                            reference.Sha256Hash,
                            reference.Blake3Hash,
                            ReferenceType.Save,
                            ReferenceText "retry",
                            [],
                            System.Text.Json.Serialization.Skippable.Skip
                        )
                    Metadata = EventMetadata.New "corr-retry" "test"
                }

            for _ in 1..2 do
                do! Grace.Server.ManifestContributionAccounting.handleReferenceCreatedWith accounting CancellationToken.None created
                Assert.That(counter.Count, Is.EqualTo 2L)
                Assert.That(edges, Is.EquivalentTo [ referenceRelationship; other; child; parentRelationship ])

            let! final = diagnose deps selector
            Assert.That(final.Outcome, Is.EqualTo DiagnosisOutcome.VerifiedComplete)
            Assert.That(afterRepair, Is.EquivalentTo [ referenceRelationship; other ])
            Assert.That(repaired.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain)
            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(repaired.Message, Does.Contain "ParentChild")
        }

    /// A high count and a missing manifest relationship independently prevent repair from changing this manifest.
    /// Linking its parent would also prevent the Save retry from visiting the child.
    [<Test>]
    member _.RefusedCountAndMissingManifestHoldTheParentRelationship() =
        task {
            let root = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false
            let child = directoryVersionDto childDirectoryVersionId Array.empty true
            let relationships = HashSet<ExactRelationship>()
            let counter = logicalCounter 3L 7L

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, root; childDirectoryVersionId, child ])
                    relationships
                    (fun () -> counter)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)
            let! signed = diagnose diagnosisDeps selector

            let dependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ action _ ->
                            match action.Target with
                            | RepairMutationTarget.Relationship relationship ->
                                relationships.Add relationship |> ignore
                                Task.CompletedTask
                            | RepairMutationTarget.Counter _ -> invalidOp "The repair must not change the count."
                }

            let! repaired = repairWith dependencies "2026-12-25T12:01:00Z" "corr-refused-mixed" CancellationToken.None (readBound 20) signed true

            Assert.That(repaired.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain, repaired.Message)
            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(repaired.AppliedActions, Is.EqualTo(repaired.ProposedActions :> obj))
            Assert.That(relationships, Is.Empty)
            Assert.That(repaired.Message, Does.Contain "Refused to lower")
        }

    /// Issue #1159: a repair that refused to lower a count never reports VerifiedComplete, even when the count matches its
    /// relationships by the final diagnosis. Here a Save had counted the manifest without writing its relationship. It then
    /// finished, and its DirectoryVersion was deleted, before the final diagnosis. The refused repair verified nothing.
    [<Test>]
    member _.RefusedRepairStaysIncompleteWhenTheFinalDiagnosisIsClean() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true

            let relationships = HashSet<ExactRelationship>([ manifestRelationship rootDirectoryVersionId ])

            let mutable counter = logicalCounter 2L 7L

            let diagnosisDeps = diagnosisDependencies ReferenceDto.Default (Map.ofList [ rootDirectoryVersionId, source ]) relationships (fun () -> counter)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)
            let! signed = diagnose diagnosisDeps selector
            let outcomes = ResizeArray<DiagnosisOutcome>()

            let dependencies =
                {
                    DiagnoseCurrent =
                        fun _ _ _ ->
                            task {
                                // The first diagnosis checks the signed evidence. The second is the final one.
                                if outcomes.Count = 1 then
                                    counter <- logicalCounter 1L 9L

                                let! current = diagnose diagnosisDeps selector
                                outcomes.Add current.Outcome
                                return current
                            }
                    ApplyAction = fun _ _ action _ -> invalidOp $"The refused repair ran {action.Action.Kind}."
                }

            let! repaired = repairWith dependencies "2026-12-25T12:02:00Z" "corr-refused-clean" CancellationToken.None (readBound 20) signed true

            Assert.That(
                outcomes.ToArray(),
                Is.EqualTo([| DiagnosisOutcome.IncompleteRetain; DiagnosisOutcome.VerifiedComplete |] :> obj),
                "The final diagnosis must be clean."
            )

            Assert.That(repaired.Outcome, Is.EqualTo RepairOutcome.IncompleteRetain, repaired.Message)
            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(repaired.Message, Does.Contain "Refused to lower")
        }

    /// Verifies duplicate actions, oversized plans, and rebuilt-zero counter repair are rejected before execution.
    [<Test>]
    member _.PlanValidationRejectsDuplicatesOversizeAndRebuiltZero() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true

            let relationship = manifestRelationship rootDirectoryVersionId

            let relationships = HashSet<ExactRelationship>()
            let counter = logicalCounter 1L 7L

            let dependencies = diagnosisDependencies ReferenceDto.Default (Map.ofList [ rootDirectoryVersionId, source ]) relationships (fun () -> counter)

            let! missingReport = diagnose dependencies (DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None))

            let identity = ManifestContributionDiagnosis.relationshipIdentity relationship

            let duplicate =
                { missingReport with
                    MissingRelationships = [| identity; identity |]
                    RepairTargets =
                        [|
                            $"GetOrAddExactRelationship:{identity}"
                            $"GetOrAddExactRelationship:{identity}"
                        |]
                }

            match buildPlan duplicate with
            | Ok _ -> Assert.Fail("Expected duplicate actions to reject.")
            | Error error -> Assert.That(error, Does.Contain("duplicate"))

            let oversizedRelationships =
                [|
                    referenceRelationship
                    parentRelationship
                    ExactRelationship.ParentChild
                        { RepositoryId = repositoryId; ParentDirectoryVersionId = rootDirectoryVersionId; ChildDirectoryVersionId = staleDirectoryVersionId }
                |]

            let oversized =
                { missingReport with
                    MaxRelationships = 1
                    MissingRelationships =
                        oversizedRelationships
                        |> Array.map ManifestContributionDiagnosis.relationshipIdentity
                    RepairTargets =
                        [|
                            $"RepublishReferenceCreated:{ManifestContributionDiagnosis.relationshipIdentity referenceRelationship}"
                            $"GetOrAddExactRelationship:{ManifestContributionDiagnosis.relationshipIdentity parentRelationship}"
                            $"GetOrAddExactRelationship:{ManifestContributionDiagnosis.relationshipIdentity oversizedRelationships[2]}"
                        |]
                    CountEvidence = Array.empty
                }

            match buildPlan oversized with
            | Ok _ -> Assert.Fail("Expected the oversized plan to reject.")
            | Error error -> Assert.That(error, Does.Contain("2 * MaxRelationships"))

            let counterIdentity = $"{repositoryId:D}|{storagePoolId}|{manifestAddress}"

            let zero =
                { missingReport with
                    MissingRelationships = Array.empty
                    CountEvidence =
                        [|
                            {
                                RepositoryId = $"{repositoryId:D}"
                                StoragePoolId = storagePoolId
                                ManifestAddress = manifestAddress
                                StoredCount = Some 1L
                                RebuiltCount = Some 0L
                                Completeness = "Complete"
                            }
                        |]
                    RepairTargets = [| $"ReconcileRepositoryContentCount:{counterIdentity}" |]
                }

            match buildPlan zero with
            | Ok _ -> Assert.Fail("Expected rebuilt-zero repair to reject.")
            | Error error -> Assert.That(error, Does.Contain("positive"))
        }

    /// Runs a two-action production diagnosis and fails or cancels the second action after confirming the first.
    member private _.ProveAppliedPrefixPreserved cancel =
        task {
            let root = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false

            let child = directoryVersionDto childDirectoryVersionId Array.empty true

            let other = directoryVersionDto staleDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship childDirectoryVersionId
                        manifestRelationship staleDirectoryVersionId
                    ]
                )

            let mutable counter = logicalCounter 1L 7L

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList
                        [
                            rootDirectoryVersionId, root
                            childDirectoryVersionId, child
                            staleDirectoryVersionId, other
                        ])
                    relationships
                    (fun () -> counter)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)

            let! signed = diagnose diagnosisDeps selector
            let attempts = ResizeArray<string>()

            let dependencies =
                {
                    DiagnoseCurrent =
                        fun currentSelector _ _ ->
                            Assert.That(currentSelector, Is.EqualTo(selector))
                            diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ action _ ->
                            task {
                                attempts.Add action.Action.Identity

                                if attempts.Count = 1 then
                                    match action.Target with
                                    | RepairMutationTarget.Relationship relationship -> relationships.Add relationship |> ignore
                                    | _ -> failwith "Expected relationship action."
                                elif cancel then
                                    raise (OperationCanceledException("cancelled after first action"))
                                else
                                    invalidOp "failed after first action"
                            }
                            :> Task
                }

            let! repaired = repairWith dependencies "2026-07-28T12:01:00Z" "corr-prefix" CancellationToken.None (readBound 20) signed true

            Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.FailedRetain))

            Assert.That(repaired.AppliedActions, Has.Length.EqualTo(1))
            Assert.That(attempts, Has.Count.EqualTo(2))
            Assert.That(attempts |> Seq.distinct |> Seq.length, Is.EqualTo(2))
            Assert.That(repaired.Message, Does.Contain("fresh diagnosis"))
        }

    /// Verifies dependency exceptions preserve the confirmed applied prefix and never retry the failed action.
    [<Test>]
    member this.ExceptionPreservesAppliedPrefix() = this.ProveAppliedPrefixPreserved false

    /// Verifies cancellation preserves the confirmed applied prefix and never retries the cancelled action.
    [<Test>]
    member this.CancellationPreservesAppliedPrefix() = this.ProveAppliedPrefixPreserved true

    /// Verifies one finite execution applies each signed action once and completes with one final bounded diagnosis.
    [<Test>]
    member _.FiniteExecutionRepairsProjectionThenLogicalCountOnce() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false

            let child = directoryVersionDto childDirectoryVersionId Array.empty true

            let other = directoryVersionDto staleDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship childDirectoryVersionId
                        manifestRelationship staleDirectoryVersionId
                    ]
                )

            let mutable counter = logicalCounter 1L 7L

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList
                        [
                            rootDirectoryVersionId, source
                            childDirectoryVersionId, child
                            staleDirectoryVersionId, other
                        ])
                    relationships
                    (fun () -> counter)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)

            let! signed = diagnose diagnosisDeps selector

            Assert.That(
                signed.CountEvidence,
                Has
                    .Exactly(1)
                    .Matches<ManifestCountEvidence>(fun evidence ->
                        evidence.Completeness = "Complete"
                        && evidence.StoredCount = Some 1L
                        && evidence.RebuiltCount = Some 2L)
            )

            let attempts = ResizeArray<string>()
            let mutable diagnosisCalls = 0

            let dependencies =
                {
                    DiagnoseCurrent =
                        fun _ _ _ ->
                            diagnosisCalls <- diagnosisCalls + 1
                            diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ action _ ->
                            task {
                                attempts.Add action.Action.Kind

                                match action.Target with
                                | RepairMutationTarget.Relationship exact -> relationships.Add exact |> ignore
                                | RepairMutationTarget.Counter(_, rebuiltCount) ->
                                    let command =
                                        {
                                            OperationId =
                                                RepositoryContentCounterActor.repairOperationId
                                                    repositoryId
                                                    storagePoolId
                                                    manifestAddress
                                                    counter.Revision
                                                    rebuiltCount
                                            RepositoryId = repositoryId
                                            StoragePoolId = storagePoolId
                                            ManifestAddress = manifestAddress
                                            ExpectedRevision = counter.Revision
                                            RebuiltCount = rebuiltCount
                                        }

                                    let decision =
                                        RepositoryContentCounterActor.decideRepairForKey None counter command (EventMetadata.New "corr-finite" "GraceSystem")
                                        |> function
                                            | Ok value -> value
                                            | Error error -> invalidOp error.Error

                                    Assert.That(decision.Intents, Is.Empty)
                                    counter <- decision.Counter
                            }
                            :> Task
                }

            let! repaired = repairWith dependencies "2026-07-28T12:02:00Z" "corr-finite" CancellationToken.None (readBound 20) signed true

            Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.VerifiedComplete))

            Assert.That(attempts.ToArray(), Is.EqualTo([| "GetOrAddExactRelationship"; "ReconcileRepositoryContentCount" |] :> obj))

            Assert.That(repaired.AppliedActions, Has.Length.EqualTo(2))
            Assert.That(diagnosisCalls, Is.EqualTo(4))
            Assert.That(counter.Count, Is.EqualTo(2L))
            Assert.That(counter.Revision, Is.EqualTo(8L))
        }

    /// Verifies an expected-revision conflict is retained as unknown and requires a fresh diagnosis.
    [<Test>]
    member _.ExpectedRevisionConflictRequiresFreshDiagnosis() =
        task {
            let source = directoryVersionDto rootDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship rootDirectoryVersionId
                        manifestRelationship childDirectoryVersionId
                    ]
                )

            let counter = logicalCounter 1L 7L
            let other = directoryVersionDto childDirectoryVersionId Array.empty true

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList [ rootDirectoryVersionId, source; childDirectoryVersionId, other ])
                    relationships
                    (fun () -> counter)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)

            let! signed = diagnose diagnosisDeps selector

            let dependencies =
                {
                    DiagnoseCurrent = fun _ _ _ -> diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ _ _ ->
                            Task.FromException(InvalidOperationException("RepositoryContentCounter repair expected revision 7, but current revision is 8."))
                }

            let! repaired = repairWith dependencies "2026-07-28T12:03:00Z" "corr-conflict" CancellationToken.None (readBound 20) signed true

            Assert.That(repaired.Outcome, Is.EqualTo(RepairOutcome.FailedRetain))

            Assert.That(repaired.AppliedActions, Is.Empty)
            Assert.That(repaired.Message, Does.Contain("fresh diagnosis"))
        }

    /// A signed diagnosis whose plan adds one exact relationship and reconciles one RepositoryContentCounter, with the
    /// repair dependencies that record each applied action, the counter, and the diagnosis calls.
    member private _.CounterRepairScenarioAsync(correlationId: string) =
        task {
            let source = directoryVersionDto rootDirectoryVersionId [ childDirectoryVersionId ] false
            let child = directoryVersionDto childDirectoryVersionId Array.empty true
            let other = directoryVersionDto staleDirectoryVersionId Array.empty true

            let relationships =
                HashSet<ExactRelationship>(
                    [
                        manifestRelationship childDirectoryVersionId
                        manifestRelationship staleDirectoryVersionId
                    ]
                )

            let counter = ref (logicalCounter 1L 7L)

            let diagnosisDeps =
                diagnosisDependencies
                    ReferenceDto.Default
                    (Map.ofList
                        [
                            rootDirectoryVersionId, source
                            childDirectoryVersionId, child
                            staleDirectoryVersionId, other
                        ])
                    relationships
                    (fun () -> counter.Value)

            let selector = DiagnosisSelector.DirectoryVersionId(rootDirectoryVersionId, None)
            let! signed = diagnose diagnosisDeps selector
            let attempts = ResizeArray<string>()
            let diagnosisCalls = ref 0

            let dependencies =
                {
                    DiagnoseCurrent =
                        fun _ _ _ ->
                            diagnosisCalls.Value <- diagnosisCalls.Value + 1
                            diagnose diagnosisDeps selector
                    ApplyAction =
                        fun _ _ action _ ->
                            task {
                                attempts.Add action.Action.Kind

                                match action.Target with
                                | RepairMutationTarget.Relationship exact -> relationships.Add exact |> ignore
                                | RepairMutationTarget.Counter(_, rebuiltCount) ->
                                    let command =
                                        {
                                            OperationId =
                                                RepositoryContentCounterActor.repairOperationId
                                                    repositoryId
                                                    storagePoolId
                                                    manifestAddress
                                                    counter.Value.Revision
                                                    rebuiltCount
                                            RepositoryId = repositoryId
                                            StoragePoolId = storagePoolId
                                            ManifestAddress = manifestAddress
                                            ExpectedRevision = counter.Value.Revision
                                            RebuiltCount = rebuiltCount
                                        }

                                    let decision =
                                        RepositoryContentCounterActor.decideRepairForKey
                                            None
                                            counter.Value
                                            command
                                            (EventMetadata.New correlationId "GraceSystem")
                                        |> function
                                            | Ok value -> value
                                            | Error error -> invalidOp error.Error

                                    counter.Value <- decision.Counter
                            }
                            :> Task
                }

            return signed, dependencies, attempts, counter, diagnosisCalls
        }

    /// #1220: a repair, dry run or executed, whose target Repository is deleted is refused with RepositoryIsDeleted before
    /// it reads or changes anything else: no action runs and the RepositoryContentCounter is unchanged.
    [<TestCase(true)>]
    [<TestCase(false)>]
    member this.RepairIsRefusedWhileTheTargetRepositoryIsDeleted(execute: bool) =
        task {
            let! signed, dependencies, attempts, counter, diagnosisCalls = this.CounterRepairScenarioAsync "corr-deleted-repository"
            let counterBefore = counter.Value
            let reads = ResizeArray<RepositoryId>()

            let repositoryIsDeleted repositoryId =
                reads.Add repositoryId
                Task.FromResult true

            let! outcome =
                repairUnlessRepositoryDeletedWith
                    repositoryIsDeleted
                    dependencies
                    "2026-07-28T12:04:00Z"
                    "corr-deleted-repository"
                    CancellationToken.None
                    (readBound 20)
                    signed
                    execute

            Assert.That(counter.Value, Is.EqualTo counterBefore, "The RepositoryContentCounter is unchanged.")
            Assert.That(attempts, Is.Empty, "No repair action ran.")

            match outcome with
            | Ok report -> Assert.Fail($"The repair ran on a deleted Repository: {report.Outcome}.")
            | Error error ->
                Assert.That(
                    error,
                    Is.EqualTo(
                        Grace.Shared.Validation.Errors.RepositoryError.getErrorMessage Grace.Shared.Validation.Errors.RepositoryError.RepositoryIsDeleted
                    )
                )

            Assert.That(reads.ToArray(), Is.EqualTo([| repositoryId |] :> obj), "One Repository read, for the target Repository.")
            Assert.That(diagnosisCalls.Value, Is.EqualTo 0, "Nothing else was read.")
        }

    /// #1220: a repair whose target Repository is live reads that Repository once and then repairs as before.
    [<Test>]
    member this.RepairProceedsWhileTheTargetRepositoryIsLive() =
        task {
            let! signed, dependencies, attempts, counter, diagnosisCalls = this.CounterRepairScenarioAsync "corr-live-repository"
            let counterBefore = counter.Value
            let reads = ResizeArray<RepositoryId>()

            let repositoryIsDeleted repositoryId =
                reads.Add repositoryId
                Task.FromResult false

            let! outcome =
                repairUnlessRepositoryDeletedWith
                    repositoryIsDeleted
                    dependencies
                    "2026-07-28T12:05:00Z"
                    "corr-live-repository"
                    CancellationToken.None
                    (readBound 20)
                    signed
                    true

            match outcome with
            | Error error -> Assert.Fail($"The repair was refused on a live Repository: {error}")
            | Ok report -> Assert.That(report.Outcome, Is.EqualTo(RepairOutcome.VerifiedComplete))

            Assert.That(reads.ToArray(), Is.EqualTo([| repositoryId |] :> obj), "One Repository read, for the target Repository.")

            Assert.That(attempts.ToArray(), Is.EqualTo([| "GetOrAddExactRelationship"; "ReconcileRepositoryContentCount" |] :> obj))

            Assert.That(counter.Value, Is.Not.EqualTo counterBefore, "The RepositoryContentCounter was reconciled.")
            Assert.That(diagnosisCalls.Value, Is.EqualTo 4)
        }

    /// #1220: the repair guard's Repository read is on the repair route only. The Grace.Server files that ask whether a
    /// Repository is deleted are the ones that did before the guard, plus the repair module and the operator comparison
    /// (#1367), which makes ValidateIds's check after its permission check. Ordinary Save and read paths make no added
    /// Repository read.
    [<Test>]
    member _.TheRepairGuardAddsNoRepositoryReadOutsideRepair() =
        let serverDirectory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server"))

        /// The Grace.Server files whose source matches a pattern, relative to Grace.Server, sorted.
        let filesMatching (pattern: string) =
            Directory.GetFiles(serverDirectory, "*.fs", SearchOption.AllDirectories)
            |> Array.filter (fun file -> RegularExpressions.Regex.IsMatch(File.ReadAllText file, pattern))
            |> Array.map (fun file -> Path.GetRelativePath(serverDirectory, file).Replace('\\', '/'))
            |> Array.sort

        Assert.That(
            filesMatching @"\brepositoryIsDeleted\b",
            Is.EqualTo(
                [|
                    "ManifestContributionRepair.Server.fs"
                    "ManifestHolderComparison.Server.fs"
                    "Middleware/ValidateIds.Decisions.fs"
                    "Middleware/ValidateIds.Middleware.fs"
                    "Repository.Server.fs"
                    "Validations.Server.fs"
                |]
                :> obj
            ),
            "Files that ask whether a Repository is deleted."
        )

        Assert.That(
            filesMatching @"\brepairUnlessRepositoryDeletedWith\b",
            Is.EqualTo([| "ManifestContributionRepair.Server.fs" |] :> obj),
            "The repair guard runs only on the repair route."
        )
