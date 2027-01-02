namespace Grace.Server.Tests

open FsCheck
open FsCheck.NUnit
open Grace.Actors.Interfaces
open Grace.Actors.WorkItem
open Grace.Server
open Grace.Shared.Validation.Utilities
open Grace.Types.Artifact
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.TextContent
open Grace.Types.WorkItem
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open NodaTime
open System
open System.Collections.Generic
open System.Text
open System.Threading.Tasks
open Orleans.Runtime
open Orleans.Serialization
open Orleans.Serialization.NodaTime

/// Selects whether a scripted WorkItem persistence attempt changes durable events before completing.
type private ScriptedWorkItemWriteOutcome =
    | FailBeforePersist
    | PersistThenFail
    | PersistThenFailWithStaleRead
    | FailWithoutReload of committed: bool
    | Persist

/// Simulates WorkItem persistence outcomes while keeping activation and durable event streams independently observable.
type private ScriptedWorkItemEventState(initialDurableEvents: seq<WorkItemEvent>, writeOutcomes: seq<ScriptedWorkItemWriteOutcome>) =
    let mutable durableEvents = List<WorkItemEvent>(initialDurableEvents)
    let mutable activationEvents = List<WorkItemEvent>(durableEvents)
    let writeOutcomes = Queue<ScriptedWorkItemWriteOutcome>(writeOutcomes)
    let mutable writeCount = 0
    // Each replacement list is a new version. A stale read retains the previous version for the next conditional write.
    let mutable observed = durableEvents
    let mutable staleRead = false
    let mutable reloadFails = false

    /// Exposes committed events independently of the activation's reads.
    member _.DurableEvents = durableEvents |> Seq.toList

    member _.WriteCount = writeCount

    member _.CreateReactivatedState() = ScriptedWorkItemEventState(durableEvents, Seq.empty)

    interface IPersistentState<List<WorkItemEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            if reloadFails then
                Task.FromException(InvalidOperationException("simulated WorkItem reload failure"))
            else
                if not staleRead then
                    observed <- durableEvents

                staleRead <- false
                activationEvents <- List<WorkItemEvent>(observed)
                Task.CompletedTask

        member _.WriteStateAsync() =
            writeCount <- writeCount + 1

            let outcome = if writeOutcomes.Count = 0 then Persist else writeOutcomes.Dequeue()

            match outcome with
            | _ when not (Object.ReferenceEquals(observed, durableEvents)) ->
                Task.FromException(InvalidOperationException("simulated WorkItem version conflict"))
            | FailBeforePersist -> Task.FromException(InvalidOperationException("simulated WorkItem persistence failure"))
            | PersistThenFailWithStaleRead
            | PersistThenFail ->
                staleRead <- outcome = PersistThenFailWithStaleRead
                durableEvents <- List<WorkItemEvent>(activationEvents)
                Task.FromException(InvalidOperationException("simulated WorkItem persistence failure after durable copy"))
            | FailWithoutReload committed ->
                reloadFails <- true

                if committed then
                    durableEvents <- List<WorkItemEvent>(activationEvents)

                Task.FromException(InvalidOperationException("simulated lost WorkItem write result"))
            | Persist ->
                durableEvents <- List<WorkItemEvent>(activationEvents)
                observed <- durableEvents
                Task.CompletedTask

        member _.ClearStateAsync() =
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// Serves one real WorkItem projection and lets another request's append land after the next serialized actor read.
type private InterleavingWorkItemActor(state: IPersistentState<List<WorkItemEvent>>, projection: WorkItemProjection) =
    let mutable appendAfterNextRead: WorkItemEvent option = None

    /// Schedules an append that the actor serializes between this read and the caller's next actor call.
    member _.AppendAfterNextRead(workItemEvent: WorkItemEvent) = appendAfterNextRead <- Some workItemEvent

    /// Persists one event through the real WorkItem projection transition.
    member _.Append(workItemEvent: WorkItemEvent) =
        task {
            match! projection.PersistAndApply(state, [ workItemEvent ]) with
            | Persisted -> ()
            | outcome -> failwith $"Expected the interleaved append to persist, but got {outcome}."
        }

    /// Runs the scheduled append after a read has already produced its result.
    member private this.CompleteRead(result: 'T) =
        task {
            match appendAfterNextRead with
            | Some workItemEvent ->
                appendAfterNextRead <- None
                do! this.Append workItemEvent
            | None -> ()

            return result
        }

    interface IWorkItemActor with
        member _.Exists _ = Task.FromResult(projection.Current.WorkItem.WorkItemId <> WorkItemId.Empty)

        member _.Get _ = Task.FromResult projection.Current.WorkItem
        member this.GetState _ = this.CompleteRead projection.Current

        member this.GetEvents _ = this.CompleteRead(List<WorkItemEvent>(state.State) :> IReadOnlyList<WorkItemEvent>)

        member this.GetDescriptionReplayEvidence correlationId =
            this.CompleteRead(projection.Current, tryFindWorkItemEventByCorrelationId state.State correlationId)

        member _.Handle _ _ = raise (NotSupportedException("The replay evidence test drives appends directly."))

/// Covers work Item Server Unit behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type WorkItemServerUnitTests() =
    /// Constructs metadata fixtures used by the server unit work Item assertions.
    let metadata timestamp =
        {
            Timestamp = timestamp
            CorrelationId = "corr-work-item"
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// Runs validation through the server unit work Item path exercised by these tests.
    let runValidation (validation: Threading.Tasks.ValueTask<Result<unit, WorkItemError>>) = validation.AsTask() |> Async.AwaitTask |> Async.RunSynchronously

    /// Extracts validation Error from the scenario result so assertions stay focused on server unit work Item behavior.
    let getValidationError validations = validations |> getFirstError |> Async.AwaitTask |> Async.RunSynchronously

    /// Applies case Pattern inputs to drive the server unit work Item state transition under test.
    let applyCasePattern (pattern: bool array) (value: string) =
        let toggles = if isNull pattern then [||] else pattern

        value
        |> Seq.mapi (fun index character ->
            if Char.IsLetter character then
                let useUpper = if toggles.Length = 0 then false else toggles[index % toggles.Length]

                if useUpper then
                    Char.ToUpperInvariant character
                else
                    Char.ToLowerInvariant character
            else
                character)
        |> Seq.toArray
        |> String

    /// Verifies that update Commands Empty When No Fields Provided.
    [<Test>]
    member _.UpdateCommandsEmptyWhenNoFieldsProvided() =
        let parameters = UpdateWorkItemParameters(WorkItemId = Guid.NewGuid().ToString())
        let commands = WorkItem.buildUpdateCommands parameters
        Assert.That(commands, Is.Empty)

    /// Verifies that update Commands Ordered For Multiple Fields.
    [<Test>]
    member _.UpdateCommandsOrderedForMultipleFields() =
        let parameters =
            UpdateWorkItemParameters(
                WorkItemId = Guid.NewGuid().ToString(),
                Title = "Title",
                Status = WorkItemStatus.Active.ToString(),
                Constraints = "Constraints",
                Notes = "Notes",
                ArchitecturalNotes = "Architecture",
                MigrationNotes = "Migration"
            )

        let commands = WorkItem.buildUpdateCommands parameters

        let expected: WorkItemCommand list =
            [
                WorkItemCommand.SetTitle "Title"
                WorkItemCommand.SetStatus WorkItemStatus.Active
                WorkItemCommand.SetConstraints "Constraints"
                WorkItemCommand.SetNotes "Notes"
                WorkItemCommand.SetArchitecturalNotes "Architecture"
                WorkItemCommand.SetMigrationNotes "Migration"
            ]

        let matches = commands = expected
        Assert.That(matches, Is.True)

    /// Verifies that link Reference Validation Rejects Invalid Reference Id.
    [<Test>]
    member _.LinkReferenceValidationRejectsInvalidReferenceId() =
        let parameters = LinkReferenceParameters(WorkItemId = Guid.NewGuid().ToString(), ReferenceId = "not-a-guid")

        let validations = WorkItem.validateLinkReferenceParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidReferenceId))

    /// Verifies that link Reference Validation Accepts Valid Parameters.
    [<Test>]
    member _.LinkReferenceValidationAcceptsValidParameters() =
        let parameters = LinkReferenceParameters(WorkItemId = Guid.NewGuid().ToString(), ReferenceId = Guid.NewGuid().ToString())

        let validations = WorkItem.validateLinkReferenceParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that work Item Identifier Validation Rejects Non Positive Number.
    [<Test>]
    member _.WorkItemIdentifierValidationRejectsNonPositiveNumber() =
        let result = WorkItem.validateWorkItemIdentifier "0" |> runValidation

        Assert.That(result, Is.EqualTo(Error WorkItemError.InvalidWorkItemNumber: Result<unit, WorkItemError>))

    /// Verifies that work Item Identifier Validation Accepts Uppercase Guid.
    [<Test>]
    member _.WorkItemIdentifierValidationAcceptsUppercaseGuid() =
        let workItemId = Guid.NewGuid().ToString().ToUpperInvariant()

        let result = WorkItem.validateWorkItemIdentifier workItemId |> runValidation

        Assert.That(result, Is.EqualTo(Ok(): Result<unit, WorkItemError>))

    /// Verifies that work Item Identifier Validation Accepts Very Large Positive Number.
    [<Test>]
    member _.WorkItemIdentifierValidationAcceptsVeryLargePositiveNumber() =
        let result =
            Int64.MaxValue.ToString()
            |> WorkItem.validateWorkItemIdentifier
            |> runValidation

        Assert.That(result, Is.EqualTo(Ok(): Result<unit, WorkItemError>))

    /// Verifies that work Item Identifier Validation Rejects Invalid Identifier.
    [<Test>]
    member _.WorkItemIdentifierValidationRejectsInvalidIdentifier() =
        let result = WorkItem.validateWorkItemIdentifier "not-a-guid-or-number" |> runValidation

        Assert.That(result, Is.EqualTo(Error WorkItemError.InvalidWorkItemId: Result<unit, WorkItemError>))

    /// Verifies that link Promotion Set Validation Rejects Invalid Promotion Set Id.
    [<Test>]
    member _.LinkPromotionSetValidationRejectsInvalidPromotionSetId() =
        let parameters = LinkPromotionSetParameters(WorkItemId = Guid.NewGuid().ToString(), PromotionSetId = "not-a-guid")

        let validations = WorkItem.validateLinkPromotionSetParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidPromotionSetId))

    /// Verifies that link Promotion Set Validation Accepts Valid Parameters.
    [<Test>]
    member _.LinkPromotionSetValidationAcceptsValidParameters() =
        let parameters = LinkPromotionSetParameters(WorkItemId = Guid.NewGuid().ToString(), PromotionSetId = Guid.NewGuid().ToString())

        let validations = WorkItem.validateLinkPromotionSetParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that link Artifact Validation Rejects Invalid Artifact Id.
    [<Test>]
    member _.LinkArtifactValidationRejectsInvalidArtifactId() =
        let parameters = LinkArtifactParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = "not-a-guid")

        let validations = WorkItem.validateLinkArtifactParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactId))

    /// Verifies that link Artifact Validation Accepts Valid Parameters.
    [<Test>]
    member _.LinkArtifactValidationAcceptsValidParameters() =
        let parameters = LinkArtifactParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = Guid.NewGuid().ToString())

        let validations = WorkItem.validateLinkArtifactParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that add Summary Validation Accepts Numeric Identifier.
    [<Test>]
    member _.AddSummaryValidationAcceptsNumericIdentifier() =
        let parameters = AddSummaryParameters(WorkItemId = "42", SummaryContent = "Summary content")

        let result = WorkItem.validateAddSummaryParameters parameters

        match result with
        | Ok _ -> Assert.Pass()
        | Error errorMessage -> Assert.Fail($"Expected validation to succeed, but received '{errorMessage}'.")

    /// Verifies that add Summary Validation Rejects Non Positive Numeric Identifier.
    [<Test>]
    member _.AddSummaryValidationRejectsNonPositiveNumericIdentifier() =
        let parameters = AddSummaryParameters(WorkItemId = "0", SummaryContent = "Summary content")

        match WorkItem.validateAddSummaryParameters parameters with
        | Ok _ -> Assert.Fail("Expected validation to reject non-positive WorkItemNumber.")
        | Error errorMessage -> Assert.That(errorMessage, Does.Contain(WorkItemError.getErrorMessage WorkItemError.InvalidWorkItemNumber))

    /// Verifies that add Summary Validation Rejects Unsupported Artifact Reference Mode.
    [<Test>]
    member _.AddSummaryValidationRejectsUnsupportedArtifactReferenceMode() =
        let parameters = AddSummaryParameters(WorkItemId = "42", SummaryContent = "Summary content", SummaryArtifactId = Guid.NewGuid().ToString())

        match WorkItem.validateAddSummaryParameters parameters with
        | Ok _ -> Assert.Fail("Expected validation to reject caller-supplied artifact IDs.")
        | Error errorMessage ->
            Assert.That(errorMessage, Does.Contain("Caller-supplied artifact IDs are not supported"))
            Assert.That(errorMessage, Does.Contain(WorkItem.canonicalAddSummaryContractMessage))

    /// Verifies that add Summary Validation Rejects Prompt Origin Without Prompt Content.
    [<Test>]
    member _.AddSummaryValidationRejectsPromptOriginWithoutPromptContent() =
        let parameters = AddSummaryParameters(WorkItemId = "42", SummaryContent = "Summary content", PromptOrigin = "agent://codex")

        match WorkItem.validateAddSummaryParameters parameters with
        | Ok _ -> Assert.Fail("Expected validation to reject PromptOrigin when PromptContent is absent.")
        | Error errorMessage ->
            Assert.That(errorMessage, Does.Contain("PromptOrigin can only be provided when PromptContent is provided"))
            Assert.That(errorMessage, Does.Contain(WorkItem.canonicalAddSummaryContractMessage))

    /// Verifies that add Summary Validation Rejects Invalid Promotion Set Id.
    [<Test>]
    member _.AddSummaryValidationRejectsInvalidPromotionSetId() =
        let parameters = AddSummaryParameters(WorkItemId = "42", SummaryContent = "Summary content", PromotionSetId = "not-a-guid")

        match WorkItem.validateAddSummaryParameters parameters with
        | Ok _ -> Assert.Fail("Expected validation to reject invalid PromotionSetId.")
        | Error errorMessage -> Assert.That(errorMessage, Is.EqualTo("PromotionSetId must be a valid non-empty Guid."))

    /// Verifies that add Summary Artifact Seed Normalizes Correlation Id.
    [<Test>]
    member _.AddSummaryArtifactSeedNormalizesCorrelationId() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let workItemId = Guid.Parse("6d742a8e-5fd6-4d89-81cd-7ea3005570ef")
        let lowerSeed = WorkItem.buildAddSummaryArtifactSeed repositoryId workItemId "corr:add-summary:summary-artifact"
        let mixedSeed = WorkItem.buildAddSummaryArtifactSeed repositoryId workItemId " CoRR:Add-SuMMary:Summary-Artifact "

        Assert.That(lowerSeed, Is.EqualTo(mixedSeed))

    /// Verifies that deterministic Add Summary Artifact Id Is Stable For Replay.
    [<Test>]
    member _.DeterministicAddSummaryArtifactIdIsStableForReplay() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let workItemId = Guid.Parse("6d742a8e-5fd6-4d89-81cd-7ea3005570ef")
        let correlationId = "corr:add-summary:summary-artifact"

        let firstId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId correlationId
        let replayId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId correlationId

        Assert.That(firstId, Is.EqualTo(replayId))

    /// Verifies that add-summary artifact link metadata carries the PromotionSet scope for public projection gating.
    [<Test>]
    member _.AddSummaryArtifactLinkMetadataCarriesPromotionSetScope() =
        let promotionSetId = Guid.NewGuid()
        let originalMetadata = metadata (Instant.FromUtc(2026, 7, 9, 10, 15))
        originalMetadata.Properties["Unrelated"] <- "kept"

        let scopedMetadata = WorkItem.withPromotionSetProjectionScope (Some promotionSetId) originalMetadata

        Assert.That(scopedMetadata.Properties[nameof PromotionSetId], Is.EqualTo($"{promotionSetId}"))
        Assert.That(scopedMetadata.Properties["Unrelated"], Is.EqualTo("kept"))
        Assert.That(originalMetadata.Properties.ContainsKey(nameof PromotionSetId), Is.False)

    /// One AddSummary request without a PromotionSet shares its properties between events, so recording the summary's length
    /// must not make the prompt's events carry it too.
    [<Test>]
    member _.ObservedSummaryLengthStaysOffThePromptEvents() =
        let request = metadata (Instant.FromUtc(2026, 7, 9, 10, 20))
        request.Properties["Unrelated"] <- "kept"
        let summaryLink = WorkItem.addSummaryProjectionMetadata request "corr" "summary-link" None
        let promptLink = WorkItem.addSummaryProjectionMetadata request "corr" "prompt-link" None

        let observedAt = Instant.FromUtc(2026, 7, 9, 10, 21) + Duration.FromNanoseconds 1L

        let linked = WorkItem.withObservedArtifactLength (0L, observedAt) summaryLink

        Assert.That(linked.CorrelationId, Is.EqualTo summaryLink.CorrelationId)
        Assert.That(linked.Properties["Unrelated"], Is.EqualTo "kept")
        Assert.That(linked.Properties["ObservedArtifactLength"], Is.EqualTo "0")
        Assert.That(linked.Properties["ObservedArtifactAt"], Is.EqualTo "2026-07-09T10:21:00.000000001Z")
        Assert.That(promptLink.Properties.Keys, Is.EqualTo([ "Unrelated" ]))

    /// Neither a missing nor a differently scoped DTO needs a permission evaluator.
    [<Test>]
    member _.SummaryRejectsUnobservablePromotionSetBeforePreparingLinks() =
        task {
            let repositoryId = Guid.NewGuid()
            let id = Guid.NewGuid()
            let request = metadata (Instant.FromUtc(2026, 7, 9, 10, 25))
            let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
            let empty = Grace.Types.PromotionSet.PromotionSetDto.Default

            for dto in
                [
                    { empty with RepositoryId = repositoryId }
                    { empty with RepositoryId = Guid.NewGuid(); PromotionSetId = id }
                ] do
                let resolve _ = PromotionSet.observableRequestedPromotionSet context repositoryId dto
                let! result = WorkItem.prepareSummaryPromotionSetLink resolve request "corr" (Some id)

                match result with
                | Error error -> Assert.That(error.Error, Is.EqualTo "PromotionSet does not exist.")
                | Ok _ -> Assert.Fail("An unavailable PromotionSet must stop the summary.")

            let! omitted = WorkItem.prepareSummaryPromotionSetLink (fun _ -> failwith "Unexpected lookup") request "corr" None

            match omitted with
            | Ok None -> ()
            | _ -> Assert.Fail("An omitted PromotionSet must leave the summary unlinked.")
        }

    /// A replay uses the same link identity and copies visibility only onto the PromotionSet link.
    [<Test>]
    member _.SummaryPromotionSetLinkInheritsVisibilityOnReplay() =
        task {
            let dto =
                { Grace.Types.PromotionSet.PromotionSetDto.Default with
                    PromotionSetId = Guid.NewGuid()
                    Visibility = Grace.Types.Visibility.ResourceVisibility.Private
                    Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
                    CreatorUserId = Some(UserId "summary-author")
                }

            let request = metadata (Instant.FromUtc(2026, 7, 9, 10, 25))
            let id = Some dto.PromotionSetId
            let expected = WorkItem.addSummaryProjectionMetadata request "corr" "promotion-set-link" id

            for _ in 1..2 do
                let! result = WorkItem.prepareSummaryPromotionSetLink (fun _ -> Task.FromResult(Some dto)) request "corr" id

                match result with
                | Ok(Some(linkId, link)) ->
                    Assert.That(linkId, Is.EqualTo dto.PromotionSetId)
                    Assert.That(link.CorrelationId, Is.EqualTo expected.CorrelationId)
                    Assert.That(link.Properties["InheritedVisibility"], Is.EqualTo "Private")
                    Assert.That(link.Properties["InheritedOwnership"], Is.EqualTo "ContributorOwned")
                    Assert.That(link.Properties["InheritedCreatorUserId"], Is.EqualTo "summary-author")
                | _ -> Assert.Fail("The visible PromotionSet must be linked.")

            Assert.That(request.Properties.ContainsKey("InheritedVisibility"), Is.False)
        }

    /// Verifies that add-summary artifact creation, artifact link, and PromotionSet link metadata share projection scope.
    [<Test>]
    member _.AddSummaryProjectionMetadataCarriesPromotionSetScopeForAllFanoutSegments() =
        let promotionSetId = Guid.NewGuid()
        let originalMetadata = metadata (Instant.FromUtc(2026, 7, 9, 10, 25))
        let baseCorrelationId = "corr-add-summary"

        let segments =
            [|
                "summary-artifact"
                "summary-link"
                "prompt-artifact"
                "prompt-link"
                "promotion-set-link"
            |]

        for segment in segments do
            let scopedMetadata = WorkItem.addSummaryProjectionMetadata originalMetadata baseCorrelationId segment (Some promotionSetId)

            Assert.That(scopedMetadata.CorrelationId, Is.EqualTo($"{baseCorrelationId}:add-summary:{segment}"))
            Assert.That(scopedMetadata.Properties[nameof PromotionSetId], Is.EqualTo($"{promotionSetId}"))

        Assert.That(originalMetadata.Properties.ContainsKey(nameof PromotionSetId), Is.False)

    /// Verifies that deterministic Add Summary Artifact Id Differs By Repository Work Item And Correlation Segment.
    [<Test>]
    member _.DeterministicAddSummaryArtifactIdDiffersByRepositoryWorkItemAndCorrelationSegment() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let otherRepositoryId = Guid.Parse("0242c758-2055-4ae1-80c5-7c1638cc0cdf")
        let workItemId = Guid.Parse("6d742a8e-5fd6-4d89-81cd-7ea3005570ef")
        let otherWorkItemId = Guid.Parse("78ac36f4-9046-482c-981c-d173a3c94e94")
        let correlationId = "corr:add-summary:summary-artifact"

        let baselineId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId correlationId
        let otherRepositoryArtifactId = WorkItem.buildDeterministicAddSummaryArtifactId otherRepositoryId workItemId correlationId
        let otherWorkItemArtifactId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId otherWorkItemId correlationId
        let otherCorrelationSegmentId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId "corr:add-summary:prompt-artifact"

        Assert.That(otherRepositoryArtifactId, Is.Not.EqualTo(baselineId))
        Assert.That(otherWorkItemArtifactId, Is.Not.EqualTo(baselineId))
        Assert.That(otherCorrelationSegmentId, Is.Not.EqualTo(baselineId))

    /// Verifies that deterministic Add Summary Blob Path Uses Artifact Identity Partition.
    [<Test>]
    member _.DeterministicAddSummaryBlobPathUsesArtifactIdentityPartition() =
        let artifactId = Guid.Parse("7d535f96-e634-4313-b5ff-d9293ee9db57")
        let blobPath = WorkItem.buildDeterministicAddSummaryBlobPath artifactId

        Assert.That(blobPath, Is.EqualTo("grace-artifacts/by-id/7d535f96-e634-4313-b5ff-d9293ee9db57"))

    /// Verifies that add Summary Mime Type Defaults And Trims Whitespace.
    [<Test>]
    member _.AddSummaryMimeTypeDefaultsAndTrimsWhitespace() =
        Assert.That(WorkItem.normalizeAddSummaryMimeType null, Is.EqualTo("text/markdown"))
        Assert.That(WorkItem.normalizeAddSummaryMimeType String.Empty, Is.EqualTo("text/markdown"))
        Assert.That(WorkItem.normalizeAddSummaryMimeType "   ", Is.EqualTo("text/markdown"))
        Assert.That(WorkItem.normalizeAddSummaryMimeType "  application/json  ", Is.EqualTo("application/json"))

    /// Verifies that add Summary Content Hash Uses Lowercase Sha256 Hex.
    [<Test>]
    member _.AddSummaryContentHashUsesLowercaseSha256Hex() =
        let contentBytes = Encoding.UTF8.GetBytes("Grace add-summary content")

        let contentHash = WorkItem.computeSha256 contentBytes

        Assert.That(contentHash, Is.EqualTo("fe7b99b4ee981f8232f58cc18ac51e3999d3c52b01002d1070df8f751c92c423"))
        Assert.That(contentHash, Is.EqualTo(contentHash.ToLowerInvariant()))

    /// Verifies that recoverable Artifact Create Errors Allow Replay Conditions.
    [<Test>]
    member _.RecoverableArtifactCreateErrorsAllowReplayConditions() =
        let duplicateCorrelationError = GraceError.Create "Duplicate correlation ID for Artifact command." "corr-add-summary"
        let existingArtifactError = GraceError.Create "Artifact already exists." "corr-add-summary"
        let fatalError = GraceError.Create "Artifact content upload failed." "corr-add-summary"

        Assert.That(WorkItem.isRecoverableArtifactCreateError duplicateCorrelationError, Is.True)
        Assert.That(WorkItem.isRecoverableArtifactCreateError existingArtifactError, Is.True)
        Assert.That(WorkItem.isRecoverableArtifactCreateError fatalError, Is.False)

    /// Verifies that remove Artifact Type Validation Rejects Missing Artifact Type.
    [<Test>]
    member _.RemoveArtifactTypeValidationRejectsMissingArtifactType() =
        let parameters = RemoveArtifactTypeLinksParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactType = String.Empty)

        let validations = WorkItem.validateRemoveArtifactTypeLinksParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactType))

    /// Verifies that show Attachment Validation Rejects Missing Attachment Type.
    [<Test>]
    member _.ShowAttachmentValidationRejectsMissingAttachmentType() =
        let parameters = ShowWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), AttachmentType = String.Empty)

        let validations = WorkItem.validateShowWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactType))

    /// Verifies that list Attachment Validation Accepts Valid Parameters.
    [<Test>]
    member _.ListAttachmentValidationAcceptsValidParameters() =
        let parameters = ListWorkItemAttachmentsParameters(WorkItemId = Guid.NewGuid().ToString())

        let validations = WorkItem.validateListWorkItemAttachmentsParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that show Attachment Validation Accepts Valid Parameters.
    [<Test>]
    member _.ShowAttachmentValidationAcceptsValidParameters() =
        let parameters = ShowWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), AttachmentType = "summary")

        let validations = WorkItem.validateShowWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that download Attachment Validation Accepts Valid Parameters.
    [<Test>]
    member _.DownloadAttachmentValidationAcceptsValidParameters() =
        let parameters = DownloadWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = Guid.NewGuid().ToString())

        let validations = WorkItem.validateDownloadWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(None: WorkItemError option))

    /// Verifies that download Attachment Validation Rejects Missing Artifact Id.
    [<Test>]
    member _.DownloadAttachmentValidationRejectsMissingArtifactId() =
        let parameters = DownloadWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = String.Empty)

        let validations = WorkItem.validateDownloadWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactId))

    /// Verifies that download Attachment Validation Rejects Empty Guid Artifact Id.
    [<Test>]
    member _.DownloadAttachmentValidationRejectsEmptyGuidArtifactId() =
        let parameters = DownloadWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = Guid.Empty.ToString())

        let validations = WorkItem.validateDownloadWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactId))

    /// Verifies that download Attachment Validation Rejects Invalid Artifact Id.
    [<Test>]
    member _.DownloadAttachmentValidationRejectsInvalidArtifactId() =
        let parameters = DownloadWorkItemAttachmentParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactId = "not-a-guid")

        let validations = WorkItem.validateDownloadWorkItemAttachmentParameters parameters

        let error = validations |> getValidationError

        Assert.That(error, Is.EqualTo(Some WorkItemError.InvalidArtifactId))

    /// Verifies that remove Artifact Type Validation Accepts Known Aliases.
    [<Test>]
    member _.RemoveArtifactTypeValidationAcceptsKnownAliases() =
        let aliases = [ "summary"; "agentsummary"; "prompt"; "notes"; "reviewnotes" ]

        for alias in aliases do
            let parameters = RemoveArtifactTypeLinksParameters(WorkItemId = Guid.NewGuid().ToString(), ArtifactType = alias)

            let validations = WorkItem.validateRemoveArtifactTypeLinksParameters parameters

            let error = validations |> getValidationError

            Assert.That(error, Is.EqualTo(None: WorkItemError option), $"Expected artifact type alias '{alias}' to pass validation.")

    /// Verifies that work Item Identifier Validation Accepts Positive Number Strings.
    [<FsCheck.NUnit.Property(MaxTest = 100)>]
    member _.WorkItemIdentifierValidationAcceptsPositiveNumberStrings(positiveInt: PositiveInt) =
        let result =
            int64 positiveInt.Get
            |> string
            |> WorkItem.validateWorkItemIdentifier
            |> runValidation

        result = (Ok(): Result<unit, WorkItemError>)

    /// Verifies that work Item Identifier Validation Rejects Non Positive Number Strings.
    [<FsCheck.NUnit.Property(MaxTest = 100)>]
    member _.WorkItemIdentifierValidationRejectsNonPositiveNumberStrings(value: int) =
        let nonPositiveValue = if value > 0 then -value else value

        let result =
            nonPositiveValue
            |> string
            |> WorkItem.validateWorkItemIdentifier
            |> runValidation

        result = (Error WorkItemError.InvalidWorkItemNumber: Result<unit, WorkItemError>)

    /// Verifies that work Item Identifier Validation Accepts Non Empty Guid Strings.
    [<FsCheck.NUnit.Property(MaxTest = 100)>]
    member _.WorkItemIdentifierValidationAcceptsNonEmptyGuidStrings(guid: Guid) =
        let validGuid = if guid = Guid.Empty then Guid.NewGuid() else guid

        let result = validGuid.ToString() |> WorkItem.validateWorkItemIdentifier |> runValidation

        result = (Ok(): Result<unit, WorkItemError>)

    /// Verifies that parse Removable Artifact Type Is Case Insensitive.
    [<FsCheck.NUnit.Property(MaxTest = 100)>]
    member _.ParseRemovableArtifactTypeIsCaseInsensitive(pattern: bool array) =
        let expectedMappings =
            [
                "summary", ArtifactType.AgentSummary
                "agentsummary", ArtifactType.AgentSummary
                "prompt", ArtifactType.Prompt
                "notes", ArtifactType.ReviewNotes
                "reviewnotes", ArtifactType.ReviewNotes
            ]

        expectedMappings
        |> List.forall (fun (alias, expectedType) ->
            let caseVariant = applyCasePattern pattern alias

            match WorkItem.parseRemovableArtifactType caseVariant with
            | Ok artifactType -> artifactType = expectedType
            | Error _ -> false)

    /// Verifies that duplicate Correlation Detection Finds Matches.
    [<Test>]
    member _.DuplicateCorrelationDetectionFindsMatches() =
        let timestamp = Instant.FromUtc(2025, 1, 1, 0, 0)
        let eventMetadata = metadata timestamp
        let workItemEvent = { Event = WorkItemEventType.TitleSet "Title"; Metadata = eventMetadata }

        let duplicate = Grace.Actors.WorkItem.hasDuplicateCorrelationId [ workItemEvent ] eventMetadata
        let different = Grace.Actors.WorkItem.hasDuplicateCorrelationId [ workItemEvent ] { eventMetadata with CorrelationId = "corr-other" }

        Assert.That(duplicate, Is.True)
        Assert.That(different, Is.False)

    /// Verifies a GUID-backed work item cannot be used through a different repository context.
    [<Test>]
    member _.DescriptionRepositoryBindingRejectsAnotherRepository() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let otherRepositoryId = Guid.Parse("6d742a8e-5fd6-4d89-8c1d-7ea3005570ef")

        let state =
            {
                WorkItem = { WorkItemDto.Default with WorkItemId = Guid.Parse("9fc0ee05-67a9-4f90-9169-5c2a1d723434"); RepositoryId = repositoryId }
                Description = None
            }

        Assert.That(WorkItem.isWorkItemBoundToRepository repositoryId state, Is.True)
        Assert.That(WorkItem.isWorkItemBoundToRepository otherRepositoryId state, Is.False)

    /// Verifies retries require one matching persisted event and the still-current immutable description reference.
    [<Test>]
    member _.DescriptionReplayRejectsDifferentCommandsContentAndSupersededAppends() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let workItemId = Guid.Parse("6d742a8e-5fd6-4d89-8c1d-7ea3005570ef")
        let correlationId = "corr-description-replay"
        let expected = TextContentStorage.createDescription repositoryId workItemId correlationId "first"
        let later = TextContentStorage.createDescription repositoryId workItemId "corr-description-later" "later"

        let state description = { WorkItem = { WorkItemDto.Default with WorkItemId = workItemId; RepositoryId = repositoryId }; Description = Some description }

        let event eventType = { Event = eventType; Metadata = { metadata (Instant.FromUtc(2025, 1, 1, 0, 0)) with CorrelationId = correlationId } }


        let exact =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.SetDescription
                workItemId
                repositoryId
                (Some expected)
                (state expected)
                (Some(event (DescriptionSet expected)))

        let differentCommand =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.SetDescription
                workItemId
                repositoryId
                (Some expected)
                (state expected)
                (Some(event (TitleSet "other command")))

        let differentText =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.SetDescription
                workItemId
                repositoryId
                (Some expected)
                (state expected)
                (Some(event (DescriptionSet later)))

        let superseded =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.SetDescription
                workItemId
                repositoryId
                (Some expected)
                (state later)
                (Some(event (DescriptionSet expected)))

        let absent = WorkItem.classifyDescriptionReplay WorkItem.DescriptionOperation.SetDescription workItemId repositoryId (Some expected) (state later) None

        Assert.That(exact, Is.EqualTo(WorkItem.ExactDescriptionReplay))
        Assert.That(differentCommand, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
        Assert.That(differentText, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
        Assert.That(superseded, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
        Assert.That(absent, Is.EqualTo(WorkItem.FreshDescriptionOperation))

    /// Verifies replay evidence is the first persisted event under the request correlation, and none when it has no event.
    [<Test>]
    member _.DescriptionReplayEvidenceFindsTheFirstEventForTheCorrelationOnly() =
        let event correlationId eventType =
            { Event = eventType; Metadata = { metadata (Instant.FromUtc(2025, 1, 1, 0, 0)) with CorrelationId = correlationId } }

        let first = event "corr-replay" (TitleSet "first")

        let events =
            [
                event "corr-other" (TitleSet "other")
                first
                event "corr-replay" (TitleSet "second")
            ]

        Assert.That(tryFindWorkItemEventByCorrelationId events "corr-replay", Is.EqualTo(Some first))
        Assert.That(tryFindWorkItemEventByCorrelationId events "corr-absent", Is.EqualTo(None: WorkItemEvent option))

    /// Verifies the description replay answer keeps its state and correlated event through Orleans serialization and deep copy.
    [<Test>]
    member _.DescriptionReplayEvidenceCrossesTheOrleansBoundary() =
        let services = ServiceCollection()

        services.AddSerializer(fun builder ->
            builder.AddAssembly(typeof<WorkItemDto>.Assembly) |> ignore

            builder.AddAssembly(Reflection.Assembly.Load("Grace.Orleans.CodeGen")) |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidateType ->
                        not (String.IsNullOrEmpty candidateType.Namespace)
                        && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Grace.Shared.Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        use serviceProvider = services.BuildServiceProvider()
        let serializer = serviceProvider.GetRequiredService<Serializer<WorkItemState * WorkItemEvent option>>()
        let copier = serviceProvider.GetRequiredService<DeepCopier<WorkItemState * WorkItemEvent option>>()

        let repositoryId = Guid.Parse("3c6f0e1a-91b4-4f5e-8d2a-6b7c8d9e0f11")
        let workItemId = Guid.Parse("7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c22")
        let description = TextContentStorage.createDescription repositoryId workItemId "corr-boundary" "boundary é😀"

        let state =
            { WorkItem = { WorkItemDto.Default with WorkItemId = workItemId; RepositoryId = repositoryId; Title = "boundary" }; Description = Some description }

        let correlatedEvent =
            { Event = DescriptionSet description; Metadata = { metadata (Instant.FromUtc(2026, 12, 19, 0, 0)) with CorrelationId = "corr-boundary" } }

        for evidence in [ (state, Some correlatedEvent); (state, None) ] do
            let roundTripped = serializer.Deserialize(serializer.SerializeToArray(evidence))
            let copied = copier.Copy(evidence)

            for actual in [ roundTripped; copied ] do
                let actualState, actualEvent = actual
                Assert.That(actualState.Description, Is.EqualTo(state.Description))
                Assert.That(actualState.WorkItem.WorkItemId, Is.EqualTo(workItemId))
                Assert.That(actualState.WorkItem.RepositoryId, Is.EqualTo(repositoryId))

                Assert.That(
                    actualEvent |> Option.map (fun e -> e.Event, e.Metadata.CorrelationId),
                    Is.EqualTo(snd evidence |> Option.map (fun e -> e.Event, e.Metadata.CorrelationId))
                )

    /// Verifies a clear retry must prove the matching empty event and remain the current description.
    [<Test>]
    member _.ClearDescriptionReplayRejectsSetReuseAndSupersededClear() =
        let repositoryId = Guid.Parse("89f08f88-0d98-4562-a5f7-bce8d4e4c2ec")
        let workItemId = Guid.Parse("6d742a8e-5fd6-4d89-8c1d-7ea3005570ef")
        let correlationId = "corr-clear-description-replay"
        let descriptionId, _ = TextContentStorage.createIds repositoryId workItemId correlationId
        let expected = { DescriptionId = descriptionId; TextContent = None }
        let later = TextContentStorage.createDescription repositoryId workItemId "corr-description-later" "later"
        let state description = { WorkItem = { WorkItemDto.Default with WorkItemId = workItemId; RepositoryId = repositoryId }; Description = Some description }
        let event eventType = { Event = eventType; Metadata = { metadata (Instant.FromUtc(2025, 1, 1, 0, 0)) with CorrelationId = correlationId } }

        let exact =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.ClearDescription
                workItemId
                repositoryId
                (Some expected)
                (state expected)
                (Some(event (DescriptionCleared expected)))

        let setReuse =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.ClearDescription
                workItemId
                repositoryId
                (Some expected)
                (state expected)
                (Some(event (DescriptionSet later)))

        let superseded =
            WorkItem.classifyDescriptionReplay
                WorkItem.DescriptionOperation.ClearDescription
                workItemId
                repositoryId
                (Some expected)
                (state later)
                (Some(event (DescriptionCleared expected)))

        Assert.That(exact, Is.EqualTo(WorkItem.ExactDescriptionReplay))
        Assert.That(setReuse, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
        Assert.That(superseded, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))

    /// Verifies a definite persistence failure cannot leave a ghost WorkItem event for a later retry to publish or persist.
    [<Test>]
    member _.FailedWorkItemPersistenceDoesNotLeakAGhostEventAndRetryPersistsExactlyOnce() =
        task {
            let event = { Event = TitleSet "persist once"; Metadata = metadata (Instant.FromUtc(2026, 8, 10, 0, 0)) }
            let scriptedState = ScriptedWorkItemEventState(Seq.empty, [ FailBeforePersist ])
            let state = scriptedState :> IPersistentState<List<WorkItemEvent>>

            match! persistWorkItemEventsWithDurableRecovery state [ event ] with
            | FailedRecovered(false, error) -> Assert.That(error.Message, Is.EqualTo("simulated WorkItem persistence failure"))
            | outcome -> Assert.Fail($"Expected a recovered failed write, but got {outcome}.")

            Assert.That(state.State, Is.Empty, "A failed event must not remain visible to this activation.")

            let reactivatedAfterFailure = scriptedState.CreateReactivatedState() :> IPersistentState<List<WorkItemEvent>>
            Assert.That(reactivatedAfterFailure.State, Is.Empty, "A failed event must not become durable for a later activation.")

            match! persistWorkItemEventsWithDurableRecovery state [ event ] with
            | Persisted -> ()
            | outcome -> Assert.Fail($"The retry must persist exactly once, but got {outcome}.")

            Assert.That(scriptedState.WriteCount, Is.EqualTo(2))
            Assert.That(state.State, Has.Count.EqualTo(1))

            let reactivatedAfterRetry = scriptedState.CreateReactivatedState() :> IPersistentState<List<WorkItemEvent>>
            Assert.That(reactivatedAfterRetry.State, Has.Count.EqualTo(1))
            Assert.That(reactivatedAfterRetry.State[0], Is.EqualTo(event))
        }

    /// A stale recovery read misses a committed description until a conditional retry conflicts and reloads the current stream.
    [<Test>]
    member _.StaleWorkItemReloadMissesCommittedDescriptionUntilRetryConflicts() =
        task {
            let repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid()
            let correlationId = "stale-description"
            let description = TextContentStorage.createDescription repositoryId workItemId correlationId "accepted description"

            let created =
                {
                    Event = Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "title", None)
                    Metadata = { metadata (Instant.FromUnixTimeSeconds 0L) with CorrelationId = "created" }
                }

            let candidate = { Event = DescriptionSet description; Metadata = { metadata (Instant.FromUnixTimeSeconds 1L) with CorrelationId = correlationId } }
            let scripted = ScriptedWorkItemEventState([ created ], [ PersistThenFailWithStaleRead ])
            let state = scripted :> IPersistentState<List<WorkItemEvent>>
            let projection = WorkItemProjection()
            projection.Rebuild state.State

            /// Classifies the same request using only evidence visible to the activation.
            let replay () =
                WorkItem.classifyDescriptionReplay
                    WorkItem.DescriptionOperation.SetDescription
                    workItemId
                    repositoryId
                    (Some description)
                    projection.Current
                    (tryFindWorkItemEventByCorrelationId state.State correlationId)

            match! projection.PersistAndApply(state, [ candidate ]) with
            | FailedRecovered(false, error) -> Assert.That(error.Message, Is.EqualTo("simulated WorkItem persistence failure after durable copy"))
            | outcome -> Assert.Fail($"Expected a missed commit on the stale read, got {outcome}.")

            Assert.That(scripted.WriteCount, Is.EqualTo(1))
            Assert.That(scripted.DurableEvents, Is.EqualTo([ created; candidate ]))
            Assert.That(state.State, Has.Count.EqualTo(1))
            Assert.That(projection.Current.Description.IsNone, Is.True)
            Assert.That(replay (), Is.EqualTo(WorkItem.FreshDescriptionOperation))

            let retry = { candidate with Metadata = { candidate.Metadata with Timestamp = Instant.FromUnixTimeSeconds 2L } }

            match! projection.PersistAndApply(state, [ retry ]) with
            | FailedRecovered(true, error) -> Assert.That(error.Message, Is.EqualTo("simulated WorkItem version conflict"))
            | outcome -> Assert.Fail($"Expected confirmation after the version conflict, got {outcome}.")

            Assert.That(scripted.WriteCount, Is.EqualTo(2))
            Assert.That(scripted.DurableEvents, Is.EqualTo([ created; candidate ]))
            Assert.That(projection.Current.Description.Value.TextContent.Value.TextContentId, Is.EqualTo(description.TextContent.Value.TextContentId))
            Assert.That(replay (), Is.EqualTo(WorkItem.ExactDescriptionReplay))
        }

    /// Verifies a copied-then-failed description event rebuilds projection state so exact replay and later commands converge without duplicates.
    [<Test>]
    member _.PersistedThenFailedWorkItemDescriptionRebuildsProjectionAndConvergesLaterCommands() =
        task {
            let repositoryId = Guid.Parse("2d88e784-8f03-45a6-a497-820ea9c215ea")
            let workItemId = Guid.Parse("51d2b22c-da25-499a-a533-bbe91b77c130")
            let descriptionCorrelationId = "corr-persisted-then-failed-description"
            let description = TextContentStorage.createDescription repositoryId workItemId descriptionCorrelationId "persisted description"

            let created =
                {
                    Event = Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "original title", None)
                    Metadata = { metadata (Instant.FromUtc(2026, 8, 10, 0, 0)) with CorrelationId = "corr-created" }
                }

            let candidate =
                {
                    Event = DescriptionSet description
                    Metadata = { metadata (Instant.FromUtc(2026, 8, 10, 0, 1)) with CorrelationId = descriptionCorrelationId }
                }

            let unrelated =
                { Event = TitleSet "later title"; Metadata = { metadata (Instant.FromUtc(2026, 8, 10, 0, 2)) with CorrelationId = "corr-unrelated-title" } }

            let scriptedState = ScriptedWorkItemEventState([ created ], [ PersistThenFail; Persist ])
            let state = scriptedState :> IPersistentState<List<WorkItemEvent>>
            let projection = WorkItemProjection()
            projection.Rebuild state.State

            match! projection.PersistAndApply(state, [ candidate ]) with
            | FailedRecovered(true, error) -> Assert.That(error.Message, Is.EqualTo("simulated WorkItem persistence failure after durable copy"))
            | outcome -> Assert.Fail($"Expected a recovered durable candidate, but got {outcome}.")

            let recoveredState = projection.Current

            Assert.That(recoveredState.Description, Is.EqualTo(Some description))
            Assert.That(state.State, Has.Count.EqualTo(2))

            let exactRetry =
                WorkItem.classifyDescriptionReplay
                    WorkItem.DescriptionOperation.SetDescription
                    workItemId
                    repositoryId
                    (Some description)
                    recoveredState
                    (tryFindWorkItemEventByCorrelationId state.State descriptionCorrelationId)

            Assert.That(exactRetry, Is.EqualTo(WorkItem.ExactDescriptionReplay))

            match! projection.PersistAndApply(state, [ unrelated ]) with
            | Persisted -> ()
            | outcome -> Assert.Fail($"The unrelated command must persist from rebuilt state, but got {outcome}.")

            let convergedState = projection.Current

            Assert.That(state.State, Has.Count.EqualTo(3))

            Assert.That(
                state.State
                |> Seq.filter (fun workItemEvent -> workItemEvent.Metadata.CorrelationId = descriptionCorrelationId)
                |> Seq.length,
                Is.EqualTo(1)
            )

            Assert.That(convergedState.Description, Is.EqualTo(Some description))
            Assert.That(convergedState.WorkItem.Title, Is.EqualTo("later title"))
        }

    /// Verifies an original append serialized between a retry's actor reads cannot make the exact retry look like a conflict.
    [<Test>]
    member _.DescriptionReplayEvidenceStaysConsistentWhenTheOriginalAppendsBetweenRetryReads() =
        task {
            let repositoryId = Guid.Parse("0f4b6f43-3c51-4d49-9d1a-5a4f0d6f2a51")
            let workItemId = Guid.Parse("a4f6b0c1-6c43-4f0e-8f3b-7d1e2c9a5b60")
            let correlationId = "corr-description-interleaved-retry"
            let description = TextContentStorage.createDescription repositoryId workItemId correlationId "interleaved retry"

            let created =
                {
                    Event = Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "title", None)
                    Metadata = { metadata (Instant.FromUtc(2026, 12, 19, 0, 0)) with CorrelationId = "corr-created" }
                }

            let originalAppend =
                { Event = DescriptionSet description; Metadata = { metadata (Instant.FromUtc(2026, 12, 19, 0, 1)) with CorrelationId = correlationId } }

            let state = ScriptedWorkItemEventState([ created ], Seq.empty) :> IPersistentState<List<WorkItemEvent>>
            let projection = WorkItemProjection()
            projection.Rebuild state.State
            let actor = InterleavingWorkItemActor(state, projection)

            actor.AppendAfterNextRead originalAppend
            let! interleavedState, interleavedCorrelatedEvent = WorkItem.getDescriptionReplayEvidence actor correlationId

            let interleavedReplay =
                WorkItem.classifyDescriptionReplay
                    WorkItem.DescriptionOperation.SetDescription
                    workItemId
                    repositoryId
                    (Some description)
                    interleavedState
                    interleavedCorrelatedEvent

            Assert.That(
                interleavedReplay,
                Is.Not.EqualTo(WorkItem.ConflictingDescriptionCorrelation),
                "The retry must classify one actor view, not a state read from before the original append and events from after it."
            )

            let! settledState, settledCorrelatedEvent = WorkItem.getDescriptionReplayEvidence actor correlationId

            let settledReplay =
                WorkItem.classifyDescriptionReplay
                    WorkItem.DescriptionOperation.SetDescription
                    workItemId
                    repositoryId
                    (Some description)
                    settledState
                    settledCorrelatedEvent

            Assert.That(settledReplay, Is.EqualTo(WorkItem.ExactDescriptionReplay))

            let later = TextContentStorage.createDescription repositoryId workItemId "corr-description-superseding" "superseding"

            do!
                actor.Append
                    {
                        Event = DescriptionSet later
                        Metadata = { metadata (Instant.FromUtc(2026, 12, 19, 0, 2)) with CorrelationId = "corr-description-superseding" }
                    }

            let! supersededState, supersededCorrelatedEvent = WorkItem.getDescriptionReplayEvidence actor correlationId

            let supersededReplay =
                WorkItem.classifyDescriptionReplay
                    WorkItem.DescriptionOperation.SetDescription
                    workItemId
                    repositoryId
                    (Some description)
                    supersededState
                    supersededCorrelatedEvent

            Assert.That(supersededReplay, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
        }

    /// Verifies a contended WorkItemNumber lock is still taken after more attempts than the old fixed retry count.
    [<Test>]
    member _.WorkItemNumberLockKeepsWaitingPastTheOldAttemptLimit() =
        task {
            let mutable attempts = 0

            let tryAcquire () =
                attempts <- attempts + 1
                Task.FromResult(attempts > 150)

            let! acquired = WorkItem.acquireLockWithin (TimeSpan.FromSeconds(30.0)) TimeSpan.Zero tryAcquire

            Assert.That(acquired, Is.True)
            Assert.That(attempts, Is.EqualTo(151))
        }

    /// Verifies a WorkItemNumber lock that never frees reports failure once the wait budget elapses.
    [<Test>]
    member _.WorkItemNumberLockGivesUpWhenTheWaitBudgetElapses() =
        task {
            let mutable attempts = 0

            let tryAcquire () =
                attempts <- attempts + 1
                Task.FromResult(false)

            let waitBudget = TimeSpan.FromMilliseconds(100.0)
            let stopwatch = Diagnostics.Stopwatch.StartNew()

            let! acquired = WorkItem.acquireLockWithin waitBudget (TimeSpan.FromMilliseconds(10.0)) tryAcquire

            stopwatch.Stop()
            Assert.That(acquired, Is.False)
            Assert.That(attempts, Is.GreaterThan(1))
            Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(waitBudget))
        }

    /// Verifies a free WorkItemNumber lock is taken on the first attempt, even with no wait budget.
    [<Test>]
    member _.WorkItemNumberLockIsTakenImmediatelyWhenFree() =
        task {
            let mutable attempts = 0

            let tryAcquire () =
                attempts <- attempts + 1
                Task.FromResult(true)

            let! acquired = WorkItem.acquireLockWithin TimeSpan.Zero (TimeSpan.FromSeconds(30.0)) tryAcquire

            Assert.That(acquired, Is.True)
            Assert.That(attempts, Is.EqualTo(1))
        }

/// Classifies description retries from the real WorkItem grain hosted by an in-process Orleans silo.
[<NonParallelizable>]
type WorkItemDescriptionReplaySiloTests() =

    /// Builds one persisted WorkItem event under a correlation ID.
    let workItemEvent correlationId minute eventType =
        {
            Event = eventType
            Metadata =
                {
                    Timestamp = Instant.FromUtc(2026, 12, 19, 1, minute)
                    CorrelationId = correlationId
                    Principal = "tester"
                    ClientType = Microsoft.FSharp.Core.Option.None
                    Properties = Dictionary<string, string>()
                }
        }

    /// The real grain answers exact, absent, conflicting, and superseded retries from one turn's state and event.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RealWorkItemGrainReplayEvidenceClassifiesExactAbsentConflictingAndSupersededRetries() =
        task {
            let! silo = InProcessSilo.Start(TimeSpan.FromSeconds 30.0)

            try
                do!
                    ActorTestHarness.withActorContext silo.GrainFactory (fun () ->
                        task {
                            let repositoryId = Guid.NewGuid()
                            let currentWorkItemId = Guid.NewGuid()
                            let supersededWorkItemId = Guid.NewGuid()
                            let exactCorrelation = "corr-silo-exact"
                            let titleCorrelation = "corr-silo-title"
                            let exact = TextContentStorage.createDescription repositoryId currentWorkItemId exactCorrelation "exact"
                            let supersededOriginal = TextContentStorage.createDescription repositoryId supersededWorkItemId exactCorrelation "original"

                            let later = TextContentStorage.createDescription repositoryId supersededWorkItemId "corr-silo-later" "later"

                            let created workItemId =
                                workItemEvent "corr-silo-created" 0 (Created(workItemId, 1L, Guid.NewGuid(), Guid.NewGuid(), repositoryId, "silo title", None))

                            let exactEvent = workItemEvent exactCorrelation 1 (DescriptionSet exact)

                            let grain (workItemId: WorkItemId) = silo.GrainFactory.GetGrain<IWorkItemActor>(workItemId, string repositoryId)

                            silo.Storage.Seed(
                                Orleans.GrainExtensions.GetGrainId(grain currentWorkItemId),
                                List<WorkItemEvent>(
                                    [
                                        created currentWorkItemId
                                        exactEvent
                                        workItemEvent titleCorrelation 2 (TitleSet "renamed")
                                    ]
                                )
                            )

                            silo.Storage.Seed(
                                Orleans.GrainExtensions.GetGrainId(grain supersededWorkItemId),
                                List<WorkItemEvent>(
                                    [
                                        created supersededWorkItemId
                                        workItemEvent exactCorrelation 1 (DescriptionSet supersededOriginal)
                                        workItemEvent "corr-silo-later" 2 (DescriptionSet later)
                                    ]
                                )
                            )

                            let classify workItemId correlationId expected =
                                task {
                                    let! state, correlatedEvent = WorkItem.getDescriptionReplayEvidence (grain workItemId) correlationId

                                    return
                                        state,
                                        correlatedEvent,
                                        WorkItem.classifyDescriptionReplay
                                            WorkItem.DescriptionOperation.SetDescription
                                            workItemId
                                            repositoryId
                                            (Some expected)
                                            state
                                            correlatedEvent
                                }

                            let! exactState, exactEvidence, exactReplay = classify currentWorkItemId exactCorrelation exact
                            Assert.That(exactReplay, Is.EqualTo(WorkItem.ExactDescriptionReplay))
                            Assert.That(exactState.Description, Is.EqualTo(Some exact))
                            Assert.That(exactState.WorkItem.Title, Is.EqualTo("renamed"))
                            Assert.That(exactState.WorkItem.RepositoryId, Is.EqualTo(repositoryId))
                            Assert.That(exactEvidence |> Option.map (fun e -> e.Event), Is.EqualTo(Some exactEvent.Event))

                            let absentDescription = TextContentStorage.createDescription repositoryId currentWorkItemId "corr-silo-absent" "absent"
                            let! _, absentEvidence, absentReplay = classify currentWorkItemId "corr-silo-absent" absentDescription
                            Assert.That(absentEvidence, Is.EqualTo(None: WorkItemEvent option))
                            Assert.That(absentReplay, Is.EqualTo(WorkItem.FreshDescriptionOperation))

                            let reusedDescription = TextContentStorage.createDescription repositoryId currentWorkItemId titleCorrelation "reused"
                            let! _, _, reusedReplay = classify currentWorkItemId titleCorrelation reusedDescription
                            Assert.That(reusedReplay, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))

                            let! supersededState, _, supersededReplay = classify supersededWorkItemId exactCorrelation supersededOriginal
                            Assert.That(supersededState.Description, Is.EqualTo(Some later))
                            Assert.That(supersededReplay, Is.EqualTo(WorkItem.ConflictingDescriptionCorrelation))
                        }
                        :> Task)
            finally
                (silo :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()
        }

/// Checks which create failures let the server delete newly uploaded text, and which saved text counts as accepted.
[<NonParallelizable>]
type WorkItemTextAcceptanceActorTests() =

    /// Starts one activation of the real WorkItem grain over scripted storage and counts its deactivation requests.
    let activate (storage: ScriptedWorkItemEventState) workItemId =
        let mutable deactivations = 0
        let grain = WorkItemActor(storage)

        let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")

        ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create "workitem", GrainIdKeyExtensions.CreateGuidKey workItemId)) factory (fun () ->
            deactivations <- deactivations + 1)

        (grain.OnActivateAsync Threading.CancellationToken.None).GetAwaiter().GetResult()

        grain :> IWorkItemActor, (fun () -> deactivations)

    /// A lost create result keeps the uploaded text for retry. Only a saved event counts it, once, at its original UTF-8 length.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.UnknownCreateResultKeepsTextAndOnlySavedEventsCountOriginalBytes(committed: bool) =
        ActorTestHarness.withActorContext
            (ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}."))
            (fun () ->
                task {
                    let ownerId, organizationId, repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                    let scope: Grace.Types.Usage.UsageScope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
                    let text = String.replicate 512 "é😀"
                    let originalBytes = 3_072L

                    Assert.That(
                        TextContentStorage.compressText(text).LongLength,
                        Is.LessThan(originalBytes),
                        "The sample must distinguish original from stored bytes."
                    )

                    /// Sends one create carrying the reference that a text upload under this correlation would return.
                    let create (actor: IWorkItemActor) correlationId text =
                        let description = TextContentStorage.createDescription repositoryId workItemId correlationId text

                        let metadata: EventMetadata =
                            {
                                Timestamp = Instant.FromUnixTimeSeconds 1L
                                CorrelationId = correlationId
                                Principal = "tester"
                                ClientType = Microsoft.FSharp.Core.Option.None
                                Properties = Dictionary<string, string>()
                            }

                        actor.Handle (WorkItemCommand.Create(workItemId, 1L, ownerId, organizationId, repositoryId, "title", Some description)) metadata

                    /// Totals accepted text from saved events through the production decoder. No events means no saved document.
                    let accepted (storage: ScriptedWorkItemEventState) =
                        task {
                            let rows =
                                match storage.DurableEvents with
                                | [] -> [||]
                                | events ->
                                    use document = Text.Json.JsonDocument.Parse(Grace.Shared.Utilities.serialize {| State = events |})

                                    [| Grace.Actors.Services.decodeTextContentSizeDocument document.RootElement |]

                            let! bytes, count, _, _ =
                                Grace.Actors.Services.enumerateTextContentSizeWith
                                    (fun _ -> Task.FromResult(rows, false))
                                    scope
                                    Threading.CancellationToken.None

                            return bytes, count
                        }

                    let storage = ScriptedWorkItemEventState(Seq.empty, [ FailWithoutReload committed ])
                    let actor, deactivations = activate storage workItemId

                    match! create actor "create" text with
                    | Ok _ -> Assert.Fail("The actor must not report acceptance when it cannot reload the write result.")
                    | Error error -> Assert.That(WorkItem.classifyDescriptionAppendFailure error, Is.EqualTo(WorkItem.AmbiguousAppendOutcome))

                    Assert.That(deactivations (), Is.EqualTo(1))
                    let! afterLostResult = accepted storage
                    Assert.That(afterLostResult, Is.EqualTo(if committed then (originalBytes, 1L) else (0L, 0L)))

                    let reactivated = storage.CreateReactivatedState()
                    let retryActor, _ = activate reactivated workItemId
                    let! state, correlatedEvent = WorkItem.getDescriptionReplayEvidence retryActor "create"
                    let expected = TextContentStorage.createDescription repositoryId workItemId "create" text

                    let replay =
                        WorkItem.classifyDescriptionReplay
                            WorkItem.DescriptionOperation.CreateDescription
                            workItemId
                            repositoryId
                            (Some expected)
                            state
                            correlatedEvent

                    Assert.That(
                        replay,
                        Is.EqualTo(
                            if committed then
                                WorkItem.ExactDescriptionReplay
                            else
                                WorkItem.FreshDescriptionOperation
                        )
                    )

                    if not committed then
                        match! create retryActor "create" text with
                        | Ok _ -> ()
                        | Error error -> Assert.Fail($"The retry must be accepted, but got {error.Error}.")

                    // A saved event under the same correlation can reference the same text, so only the other create's text can be deleted.
                    for correlationId, expected in
                        [
                            "create", WorkItem.AmbiguousAppendOutcome
                            "another-create", WorkItem.ProvenPreAppendRejection
                        ] do
                        match! create retryActor correlationId "rejected é😀" with
                        | Ok _ -> Assert.Fail("A second create must be rejected.")
                        | Error error -> Assert.That(WorkItem.classifyDescriptionAppendFailure error, Is.EqualTo expected)

                    let! afterRejections = accepted reactivated
                    Assert.That(afterRejections, Is.EqualTo((originalBytes, 1L)))
                })

    /// Superseded and cleared text stays counted. The real actor saves a create, an edit to identical text and a clear,
    /// and the diagnostic reads that one saved document from two pages. Fixed pages stand in for Cosmos, so this is not E2E.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SavedIdenticalTextCountsOncePerIdentityAfterClearAndRepeatedPages() =
        let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Unexpected grain {grainInterface.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let ownerId, organizationId = Guid.NewGuid(), Guid.NewGuid()
                let repositoryId = Guid.Parse "11111111-1111-1111-1111-111111111111"
                let workItemId = Guid.Parse "22222222-2222-2222-2222-222222222222"
                // Seven UTF-8 bytes, but four UTF-16 units and three Unicode scalars.
                let text = "é😀x"
                let storage = ScriptedWorkItemEventState(Seq.empty, Seq.empty)
                let actor, _ = activate storage workItemId

                /// Sends one command that the actor must accept.
                let accept correlationId command =
                    task {
                        let metadata: EventMetadata =
                            {
                                Timestamp = Instant.FromUnixTimeSeconds 1L
                                CorrelationId = correlationId
                                Principal = "tester"
                                ClientType = Microsoft.FSharp.Core.Option.None
                                Properties = Dictionary<string, string>()
                            }

                        match! actor.Handle command metadata with
                        | Ok _ -> ()
                        | Error error -> Assert.Fail($"The {correlationId} command must be accepted, but got {error.Error}.")
                    }

                let describe correlationId = TextContentStorage.createDescription repositoryId workItemId correlationId text
                let clearId, _ = TextContentStorage.createIds repositoryId workItemId "clear"
                do! accept "create" (WorkItemCommand.Create(workItemId, 1L, ownerId, organizationId, repositoryId, "title", Some(describe "create")))
                do! accept "edit" (WorkItemCommand.SetDescription(describe "edit"))
                do! accept "clear" (WorkItemCommand.ClearDescription { DescriptionId = clearId; TextContent = Microsoft.FSharp.Core.Option.None })

                // Grain storage's own document envelope and serializer produce the JSON. Grace types take no part in reading it here.
                let savedJson = ActorTestHarness.toCosmosGrainDocument (List<WorkItemEvent>(storage.DurableEvents))
                use saved = Text.Json.JsonDocument.Parse savedJson
                let state = saved.RootElement.GetProperty "State"

                let savedEvents =
                    state.EnumerateArray()
                    |> Seq.map (fun item -> (item.GetProperty "Event").EnumerateObject() |> Seq.exactlyOne)
                    |> Seq.toArray

                Assert.That(savedEvents |> Array.map (fun event -> event.Name), Is.EqualTo [| "created"; "descriptionSet"; "descriptionCleared" |])

                let createdText = (savedEvents[0].Value.GetProperty "description").GetProperty "TextContent"

                let editedText = savedEvents[1].Value.GetProperty "TextContent"
                let clearedText = savedEvents[2].Value.GetProperty "TextContent"

                // SHA-256 of "{repository:N}|{work item:N}|{correlation}|text-content", computed outside Grace.
                Assert.That((createdText.GetProperty "TextContentId").GetString(), Is.EqualTo "3786daf6-06a6-f373-73e6-0d5be9235376")

                Assert.That((editedText.GetProperty "TextContentId").GetString(), Is.EqualTo "2a3b014a-1403-f9ca-89d6-3aadc39c07e8")

                Assert.That((createdText.GetProperty "Utf8ByteLength").GetInt64(), Is.EqualTo 7L)

                Assert.That((editedText.GetProperty "Utf8ByteLength").GetInt64(), Is.EqualTo 7L)

                Assert.That(
                    (editedText.GetProperty "Blake3Hash").GetString(),
                    Is.EqualTo((createdText.GetProperty "Blake3Hash").GetString()),
                    "Both saved texts must be identical, or deduplication by content would go unnoticed."
                )

                Assert.That(clearedText.ValueKind, Is.EqualTo Text.Json.JsonValueKind.Null)

                // The diagnostic selects only c.State, so each page holds that part of the JSON inspected above.
                use row = Text.Json.JsonDocument.Parse($"{{\"State\":{state.GetRawText()}}}")
                let page: Result<obj array, exn> = Ok [| box row.RootElement |]
                let container = Grace.Server.Unit.Tests.RecordingCosmosContainer(fun _ -> [ page; page ])
                let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                let previousContainer = Grace.Actors.Context.cosmosContainer
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container

                try
                    let scope: Grace.Types.Usage.UsageScope = { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
                    let! bytes, count, _, _ = Grace.Actors.Services.readTextContentSize scope Threading.CancellationToken.None
                    Assert.That((bytes, count), Is.EqualTo((14L, 2L)))
                    Assert.That(container.PagesRead, Is.EqualTo 2)
                finally
                    Grace.Actors.Context.setActorStateStorageProvider previousProvider
                    Grace.Actors.Context.setCosmosContainer previousContainer
            })

/// Holds one Artifact payload in memory. `submit` decides what a PUT without overwrite does, and `read` what a download returns.
type private ScriptedArtifactBlob(submit: byte array -> unit, read: unit -> byte array) =
    inherit Azure.Storage.Blobs.BlobClient()

    override _.UploadAsync(stream: IO.Stream, overwrite: bool, _: Threading.CancellationToken) =
        Assert.That(overwrite, Is.False)
        use bytes = new IO.MemoryStream()
        stream.CopyTo bytes
        submit (bytes.ToArray())
        Task.FromResult(Azure.Response.FromValue(Azure.Storage.Blobs.Models.BlobsModelFactory.BlobContentInfo(eTag = Azure.ETag "created"), null))

    override _.DownloadContentAsync() =
        Task.FromResult(Azure.Response.FromValue(Azure.Storage.Blobs.Models.BlobsModelFactory.BlobDownloadResult(content = BinaryData(read ())), null))

/// The request can omit the link, name an absent PromotionSet or name the contributor's own PromotionSet.
[<RequireQualifiedAccess>]
type private SummaryPromotionSet =
    | Omitted
    | Missing
    | Visible

/// Checks AddSummary's stored payload and optional PromotionSet link across fresh activations.
[<NonParallelizable>]
type WorkItemSummaryPayloadActorTests() =

    /// Keeps one actor's events as the grain document JSON that each new activation reads.
    let storedEvents () =
        StoredGrainDocument<List<'T>>(
            (ActorTestHarness.toCosmosGrainDocument >> box),
            (unbox<string> >> ActorTestHarness.fromCosmosGrainDocument<List<'T>>),
            (fun () -> List<'T>())
        )

    /// Run AddSummary against fresh activations backed by this test's documents and Blob.
    let runSummary scenario =
        let promotionSetId =
            match scenario with
            | SummaryPromotionSet.Omitted -> None
            | SummaryPromotionSet.Missing
            | SummaryPromotionSet.Visible -> Some(Guid.NewGuid())

        let ownerId, organizationId, repositoryId, workItemId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let correlationId = "summary-payload"
        let content = "é😀"
        let submitted = Encoding.UTF8.GetBytes content

        let repository =
            { Grace.Types.Repository.RepositoryDto.Default with
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                StorageAccountName = "summary-payload-test"
            }

        let artifactId = WorkItem.buildDeterministicAddSummaryArtifactId repositoryId workItemId $"{correlationId}:add-summary:summary-artifact"
        let path = WorkItem.buildDeterministicAddSummaryBlobPath artifactId

        let artifacts: StoredGrainDocument<List<ArtifactEvent>> = storedEvents ()
        let workItems: StoredGrainDocument<List<WorkItemEvent>> = storedEvents ()

        let mutable stored: byte array option = None
        let mutable rejectPut = promotionSetId.IsNone
        let mutable rejectRead = false
        let mutable submissions = 0
        let mutable promotionSetReads = 0

        let submit (bytes: byte array) =
            submissions <- submissions + 1
            Assert.That(bytes, Is.EqualTo submitted)

            if rejectPut then
                raise (Azure.RequestFailedException(403, "rejected PUT", "AuthorizationFailure", null))

            if stored.IsSome then
                raise (Azure.RequestFailedException(409, "existing", "BlobAlreadyExists", null))

            stored <- Some bytes

        let read () =
            if rejectRead then
                raise (Azure.RequestFailedException(403, "rejected GET", "AuthorizationFailure", null))

            stored.Value

        let container =
            { new Azure.Storage.Blobs.BlobContainerClient() with
                override _.Name = string repositoryId

                override _.CreateIfNotExistsAsync
                    (
                        _: Azure.Storage.Blobs.Models.PublicAccessType,
                        _: IDictionary<string, string>,
                        _: Azure.Storage.Blobs.Models.BlobContainerEncryptionScopeOptions,
                        _: Threading.CancellationToken
                    ) =
                    Task.FromResult<Azure.Response<Azure.Storage.Blobs.Models.BlobContainerInfo>>(null)

                override _.ExistsAsync(_) = Task.FromResult(Azure.Response.FromValue(true, null))

                override _.GetBlobClient(key) =
                    Assert.That(key, Is.EqualTo path)
                    ScriptedArtifactBlob(submit, read)
            }

        let mutable factory = Unchecked.defaultof<Orleans.IGrainFactory>

        /// Starts a fresh activation from the saved document.
        let activate (grain: Orleans.Grain) kind (key: Guid) =
            ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create kind, GrainIdKeyExtensions.CreateGuidKey key)) factory ignore

            (grain.OnActivateAsync Threading.CancellationToken.None).GetAwaiter().GetResult()

            box grain

        factory <-
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IArtifactActor> && key = box artifactId then
                    activate (Grace.Actors.Artifact.ArtifactActor(artifacts.Activate())) "artifact" artifactId
                elif kind = typeof<IWorkItemActor> && key = box workItemId then
                    activate (WorkItemActor(workItems.Activate())) "workitem" workItemId
                elif kind = typeof<IPromotionSetActor> && promotionSetId = Some(unbox<Guid> key) then
                    let dto =
                        { Grace.Types.PromotionSet.PromotionSetDto.Default with
                            OwnerId = ownerId
                            OrganizationId = organizationId
                            RepositoryId = repositoryId
                            PromotionSetId = promotionSetId.Value
                            Visibility = Grace.Types.Visibility.ResourceVisibility.Private
                            Ownership = Grace.Types.Visibility.ResourceOwnership.ContributorOwned
                            CreatorUserId = Some Grace.Server.Unit.Tests.EntityNotFoundAnswers.principal.PrincipalId
                        }

                    box (
                        ActorTestHarness.dispatchProxy<IPromotionSetActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" ->
                                promotionSetReads <- promotionSetReads + 1

                                let result =
                                    if scenario = SummaryPromotionSet.Missing then
                                        Grace.Types.PromotionSet.PromotionSetDto.Default
                                    else
                                        dto

                                box (Task.FromResult result)
                            | name -> failwith $"Unexpected PromotionSet call {name}.")
                    )
                elif kind = typeof<IRepositoryActor> && key = box repositoryId then
                    box (
                        ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" -> box (Task.FromResult repository)
                            | name -> failwith $"Unexpected Repository call {name}.")
                    )
                else
                    failwith $"Unexpected grain {kind.Name}/{key}.")

        /// Sends the same AddSummary request through the server handler.
        let addSummary () =
            let context = Grace.Server.Unit.Tests.EntityNotFoundAnswers.createContext []
            let parameters = AddSummaryParameters(WorkItemId = string workItemId, SummaryContent = content, SummaryMimeType = "text/plain")
            promotionSetId |> Option.iter (fun id -> parameters.PromotionSetId <- string id)
            context.Request.Body <- new IO.MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                }

            Grace.Server.Unit.Tests.EntityNotFoundAnswers.run WorkItem.AddSummary context

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let seed = workItems.Activate()

                seed.State.Add(
                    {
                        Event = WorkItemEventType.Created(workItemId, 1L, ownerId, organizationId, repositoryId, "title", None)
                        Metadata = EventMetadata.New "create" "tester"
                    }
                )

                do! seed.WriteStateAsync()
                let unlinked = workItems.Document
                let cacheKey = $"Con:{repository.StorageAccountName}-{repositoryId}"
                let previousLoggerFactory = ApplicationContext.loggerFactory
                ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(Grace.Shared.Utilities.memoryCache, cacheKey, container)
                |> ignore

                try
                    match promotionSetId with
                    | Some _ when scenario = SummaryPromotionSet.Missing ->
                        let saved = artifacts.Document, workItems.Document
                        let writes = artifacts.Writes, workItems.Writes
                        let! refused = addSummary ()
                        Assert.That(promotionSetReads, Is.Positive)
                        Assert.That(refused.Status, Is.EqualTo 400, refused.Body)
                        Assert.That(Grace.Server.Unit.Tests.EntityNotFoundAnswers.messageOf refused.Body, Is.EqualTo "PromotionSet does not exist.")
                        Assert.That((artifacts.Document, workItems.Document), Is.EqualTo saved)
                        Assert.That((artifacts.Writes, workItems.Writes), Is.EqualTo writes)
                        Assert.That(submissions, Is.Zero)
                        Assert.That(stored.IsNone, Is.True)
                    | Some id ->
                        let! first = addSummary ()
                        Assert.That(first.Status, Is.EqualTo 200, first.Body)
                        Assert.That(stored, Is.EqualTo(Some submitted))
                        Assert.That(artifacts.Activate().State.Count, Is.EqualTo 1)

                        let events = workItems.Activate().State
                        Assert.That(events.Count, Is.EqualTo 3)
                        Assert.That(events[1].Event, Is.EqualTo(WorkItemEventType.ArtifactLinked artifactId))
                        Assert.That(events[2].Event, Is.EqualTo(WorkItemEventType.PromotionSetLinked id))
                        let properties = events[2].Metadata.Properties
                        Assert.That(properties["InheritedVisibility"], Is.EqualTo "Private")
                        Assert.That(properties["InheritedOwnership"], Is.EqualTo "ContributorOwned")
                        Assert.That(properties["InheritedCreatorUserId"], Is.EqualTo Grace.Server.Unit.Tests.EntityNotFoundAnswers.principal.PrincipalId)

                        let saved = artifacts.Document, workItems.Document
                        let writes = artifacts.Writes, workItems.Writes
                        let! replay = addSummary ()
                        Assert.That(replay.Status, Is.EqualTo 200, replay.Body)
                        Assert.That((artifacts.Document, workItems.Document), Is.EqualTo saved)
                        Assert.That((artifacts.Writes, workItems.Writes), Is.EqualTo writes)
                    | None ->
                        let! failedPut = addSummary ()
                        Assert.That(failedPut.Status, Is.EqualTo 400, failedPut.Body)
                        Assert.That(failedPut.Body, Does.Contain "rejected PUT")
                        Assert.That(stored.IsNone, Is.True)
                        Assert.That(workItems.Document, Is.EqualTo unlinked)

                        let created = artifacts.Activate().State |> Seq.exactlyOne
                        Assert.That(created.Event, Is.EqualTo ArtifactEventNames.Created)
                        Assert.That(created.BlobPath, Is.EqualTo path)
                        Assert.That(created.Size, Is.EqualTo 6L)
                        let recorded = artifacts.Document

                        /// Repeats the request over `payload`, which must be refused without changing either saved document.
                        let refuse (payload: byte array) (reason: string) =
                            task {
                                stored <- Some payload
                                let! answer = addSummary ()
                                Assert.That(answer.Status, Is.EqualTo 400, answer.Body)
                                Assert.That(answer.Body, Does.Contain reason)
                                Assert.That(stored, Is.EqualTo(Some payload))
                                Assert.That(artifacts.Document, Is.EqualTo recorded, reason)
                                Assert.That(workItems.Document, Is.EqualTo unlinked, reason)
                            }

                        rejectPut <- false
                        do! refuse submitted[0..1] "Stored Artifact content differs"

                        let sameLength = Encoding.UTF8.GetBytes "é😁"
                        Assert.That(sameLength.Length, Is.EqualTo submitted.Length)
                        do! refuse sameLength "Stored Artifact content differs"

                        rejectRead <- true
                        do! refuse submitted "rejected GET"

                        rejectRead <- false
                        let beforeObservation = Grace.Shared.Utilities.getCurrentInstant ()
                        let! completed = addSummary ()
                        let afterLink = Grace.Shared.Utilities.getCurrentInstant ()
                        Assert.That(completed.Status, Is.EqualTo 200, completed.Body)

                        // The WorkItem gains this one link and nothing else.
                        let added =
                            workItems.Activate().State
                            |> Seq.skip 1
                            |> Seq.map (fun event -> event.Event)
                            |> Seq.toList

                        Assert.That(added, Is.EqualTo([ WorkItemEventType.ArtifactLinked artifactId ]))

                        let! workItem = (activate (WorkItemActor(workItems.Activate())) "workitem" workItemId :?> IWorkItemActor).Get correlationId

                        Assert.That(workItem.ArtifactIds, Is.EqualTo([ artifactId ]))

                        // The link records the length read back from storage on this attempt, not the time of the first failed one.
                        let link = (Seq.last (workItems.Activate().State)).Metadata
                        Assert.That(link.Properties["ObservedArtifactLength"], Is.EqualTo "6")

                        let observedAt = (NodaTime.Text.InstantPattern.ExtendedIso.Parse(link.Properties["ObservedArtifactAt"])).Value

                        Assert.That(observedAt, Is.GreaterThanOrEqualTo beforeObservation)
                        Assert.That(observedAt, Is.LessThanOrEqualTo afterLink)

                        // Completing the upload adds nothing to the Artifact. Its Created event holds only the submitted length.
                        Assert.That(artifacts.Document, Is.EqualTo recorded)

                        // Repeating the request reads the bytes again but keeps the first saved observation.
                        let linked = workItems.Document
                        let! repeated = addSummary ()
                        Assert.That(repeated.Status, Is.EqualTo 200, repeated.Body)
                        Assert.That(workItems.Document, Is.EqualTo linked)
                finally
                    Grace.Shared.Utilities.memoryCache.Remove cacheKey
                    ApplicationContext.loggerFactory <- previousLoggerFactory
            })

    /// The recorded Size comes from the submitted bytes and is saved before the PUT. A failed PUT, a stored payload with other
    /// bytes at any length, or a failed download must leave both saved documents alone. Only a download of the submitted bytes
    /// completes the retry, which adds exactly one link.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RecordedSizeAloneNeverLinksASummaryWhoseStoredBytesAreMissingDifferentOrUnreadable() = runSummary SummaryPromotionSet.Omitted

    /// Replaying a contributor's summary must keep the original Artifact and both links, including the PromotionSet audience.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.VisiblePromotionSetSummaryReplayPreservesOneLinkAndItsVisibility() = runSummary SummaryPromotionSet.Visible

    /// A missing PromotionSet stops AddSummary before the first Artifact, Blob upload or WorkItem link.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.MissingPromotionSetStopsSummaryBeforeAnyWrite() = runSummary SummaryPromotionSet.Missing

/// Checks what a direct LinkArtifact request saves about the stored Blob. The Artifact's recorded Size is only what the caller
/// declared, and the upload URI lets the caller overwrite the Blob, so neither can stand in for a read.
[<NonParallelizable>]
type WorkItemArtifactLinkObservationTests() =

    /// The link must save the stored length and not the declared one. A failed read must leave the length unknown without
    /// blocking the link, a retry must keep the first saved values, a later link must save what storage holds by then, and a
    /// refused link must never reach storage.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DirectLinkSavesOnlyWhatOneStorageReadReported() =
        let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let workItemId, artifactId = Guid.NewGuid(), Guid.NewGuid()
        let path = $"grace-artifacts/{artifactId}"

        let mutable artifact =
            { ArtifactMetadata.Default with
                ArtifactId = artifactId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                Size = 99L
                BlobPath = path
            }

        let workItems =
            StoredGrainDocument<List<WorkItemEvent>>(
                (ActorTestHarness.toCosmosGrainDocument >> box),
                (unbox<string> >> ActorTestHarness.fromCosmosGrainDocument<List<WorkItemEvent>>),
                (fun () -> List<WorkItemEvent>())
            )

        let mutable storedLength: unit -> int64 = fun () -> 5L
        let mutable reads = 0

        let readLength (actualRepositoryId: RepositoryId) (actualPath: string) (cancellationToken: Threading.CancellationToken) =
            task {
                reads <- reads + 1
                Assert.That(actualRepositoryId, Is.EqualTo repositoryId)
                Assert.That(actualPath, Is.EqualTo path)
                Assert.That(cancellationToken.CanBeCanceled, Is.True, "The read must have a time limit.")
                return storedLength ()
            }

        let mutable factory = Unchecked.defaultof<Orleans.IGrainFactory>

        factory <-
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<IArtifactActor> && key = box artifactId then
                    box (
                        ActorTestHarness.dispatchProxy<IArtifactActor>(fun methodInfo _ ->
                            match methodInfo.Name with
                            | "Get" -> box (Task.FromResult(Some artifact))
                            | name -> failwith $"Unexpected Artifact call {name}.")
                    )
                elif kind = typeof<IWorkItemActor> && key = box workItemId then
                    let grain = WorkItemActor(workItems.Activate())

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create "workitem", GrainIdKeyExtensions.CreateGuidKey workItemId))
                        factory
                        ignore

                    (grain.OnActivateAsync Threading.CancellationToken.None).GetAwaiter().GetResult()

                    box grain
                else
                    failwith $"Unexpected grain {kind.Name}/{key}.")

        /// Sends one LinkArtifact request and checks its status and how often it read storage.
        let link (correlationId: string) (expectedStatus: int) (expectedReads: int) =
            task {
                reads <- 0
                let context = Grace.Server.Unit.Tests.EntityNotFoundAnswers.createContext []
                let parameters = LinkArtifactParameters(WorkItemId = string workItemId, ArtifactId = string artifactId)
                context.Request.Body <- new IO.MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
                context.Items[Grace.Shared.Constants.CorrelationId] <- correlationId

                context.Items[nameof GraceIds] <-
                    { GraceIds.Default with
                        OwnerId = ownerId
                        OwnerIdString = string ownerId
                        OrganizationId = organizationId
                        OrganizationIdString = string organizationId
                        RepositoryId = repositoryId
                        RepositoryIdString = string repositoryId
                    }

                let! answer = Grace.Server.Unit.Tests.EntityNotFoundAnswers.run (WorkItem.linkArtifactWith readLength) context
                Assert.That(answer.Status, Is.EqualTo expectedStatus, answer.Body)
                Assert.That(reads, Is.EqualTo expectedReads, correlationId)
            }

        /// The last saved event, which must be this request's link.
        let savedLink (correlationId: string) =
            let event = Seq.last (workItems.Activate().State)
            Assert.That(event.Event, Is.EqualTo(WorkItemEventType.ArtifactLinked artifactId))
            Assert.That(event.Metadata.CorrelationId, Is.EqualTo correlationId)
            event.Metadata.Properties

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let previousLoggerFactory = ApplicationContext.loggerFactory
                ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance

                try
                    let seed = workItems.Activate()

                    seed.State.Add(
                        {
                            Event = WorkItemEventType.Created(workItemId, 1L, ownerId, organizationId, repositoryId, "title", None)
                            Metadata = EventMetadata.New "create" "tester"
                        }
                    )

                    do! seed.WriteStateAsync()

                    let before = Grace.Shared.Utilities.getCurrentInstant ()
                    do! link "first" 200 1
                    let after = Grace.Shared.Utilities.getCurrentInstant ()
                    let first = savedLink "first"
                    Assert.That(first["ObservedArtifactLength"], Is.EqualTo "5")

                    let observedAt = (NodaTime.Text.InstantPattern.ExtendedIso.Parse(first["ObservedArtifactAt"])).Value

                    Assert.That(observedAt, Is.GreaterThanOrEqualTo before)
                    Assert.That(observedAt, Is.LessThanOrEqualTo after)

                    // The Blob was overwritten. A retry of the first request is still answered as a duplicate and changes nothing.
                    storedLength <- fun () -> 9L
                    let afterFirst = workItems.Document
                    do! link "first" 400 1
                    Assert.That(workItems.Document, Is.EqualTo afterFirst)

                    do! link "overwritten" 200 1
                    Assert.That((savedLink "overwritten")["ObservedArtifactLength"], Is.EqualTo "9")

                    // An empty Blob is a known length, unlike a Blob that couldn't be read.
                    storedLength <- fun () -> 0L
                    do! link "empty" 200 1
                    Assert.That((savedLink "empty")["ObservedArtifactLength"], Is.EqualTo "0")

                    let failures: (string * exn) list =
                        [
                            "missing", Azure.RequestFailedException(404, "missing", "BlobNotFound", null) :> exn
                            "forbidden", Azure.RequestFailedException(403, "forbidden", "AuthorizationFailure", null) :> exn
                            "timed out", OperationCanceledException() :> exn
                        ]

                    for name, failure in failures do
                        storedLength <- fun () -> raise failure
                        do! link name 200 1
                        let properties = savedLink name
                        Assert.That(properties.ContainsKey("ObservedArtifactLength"), Is.False, name)
                        Assert.That(properties.ContainsKey("ObservedArtifactAt"), Is.False, name)

                    // An Artifact that belongs to another WorkItem is refused before storage is read.
                    artifact <- { artifact with WorkItemId = Some(Guid.NewGuid()) }
                    let beforeRefusal = workItems.Document
                    do! link "refused" 400 0
                    Assert.That(workItems.Document, Is.EqualTo beforeRefusal)
                finally
                    ApplicationContext.loggerFactory <- previousLoggerFactory
            })
