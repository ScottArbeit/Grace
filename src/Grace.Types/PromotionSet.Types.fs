namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Visibility
open Microsoft.Extensions.Configuration
open NodaTime
open Orleans
open System
open System.Collections.Generic
open System.Net.Http
open System.Net.Http.Headers
open System.Runtime.Serialization
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Contains promotion set helpers.
module PromotionSet =

    /// Represents promotion set status.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type PromotionSetStatus =
        | Ready
        | Running
        | Succeeded
        | Failed
        | Blocked

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<PromotionSetStatus>()

    /// Represents steps computation status.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type StepsComputationStatus =
        | NotComputed
        | Computing
        | Computed
        | ComputeFailed

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<StepsComputationStatus>()

    /// Represents step conflict status.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type StepConflictStatus =
        | NoConflicts
        | AutoResolved
        | BlockedPendingReview
        | Failed

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<StepConflictStatus>()

    /// Represents conflict resolution method.
    [<KnownType("GetKnownTypes"); GenerateSerializer>]
    type ConflictResolutionMethod =
        | None
        | ModelSuggested
        | ManualOverride

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ConflictResolutionMethod>()

    /// The complete proposed file. Empty text keeps the file. Deletion removes it.
    [<RequireQualifiedAccess; KnownType("GetKnownTypes")>]
    type ConflictProposal =
        | Text of content: string
        | Delete

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ConflictProposal>()

    /// Use Grace's Orleans JSON fallback to preserve the optional proposal in the report.
    type ConflictResolutionOutcome =
        {
            ModelResolution: string
            Confidence: float
            Accepted: bool option
            /// A missing proposal is unavailable and cannot be accepted.
            Proposal: System.Text.Json.Serialization.Skippable<ConflictProposal>
        }

    /// Represents the conflict hunk contract.
    [<GenerateSerializer>]
    type ConflictHunk =
        {
            [<Id(0u)>]
            StartLine: int
            [<Id(1u)>]
            EndLine: int
            [<Id(2u)>]
            OursContent: string
            [<Id(3u)>]
            TheirsContent: string
        }

    /// Represents conflict analysis.
    [<GenerateSerializer>]
    type ConflictAnalysis =
        {
            [<Id(0u)>]
            FilePath: string
            [<Id(1u)>]
            OriginalHunks: ConflictHunk list
            [<Id(2u)>]
            ProposedResolution: ConflictResolutionOutcome option
            [<Id(3u)>]
            ResolutionMethod: ConflictResolutionMethod
        }

    /// A zero page size requests only the saved summary. Continuations name the original block.
    [<GenerateSerializer>]
    type ConflictInspectionRequest =
        {
            [<Id(0u)>]
            BlockedCorrelationId: string
            [<Id(1u)>]
            Offset: int
            [<Id(2u)>]
            PageSize: int
            [<Id(3u)>]
            Path: string
        }

    /// Only a single-path request can carry the original analysis and file contents.
    [<GenerateSerializer>]
    type ConflictEntry =
        {
            [<Id(0u)>]
            RelativePath: string
            [<Id(1u)>]
            Kind: string
            [<Id(2u)>]
            IsBinary: bool option
            [<Id(3u)>]
            BaseSha256: string option
            [<Id(4u)>]
            AccumulatedSha256: string option
            [<Id(5u)>]
            IncomingSha256: string option
            [<Id(6u)>]
            Proposed: bool option
            [<Id(7u)>]
            Accepted: bool option
            [<Id(8u)>]
            Analysis: ConflictAnalysis option
            [<Id(9u)>]
            AccumulatedPath: RelativePath option
            [<Id(10u)>]
            IncomingPath: RelativePath option
        }

    /// Use Grace's Orleans JSON fallback for the full reply, including the nested proposal.
    /// AvailableCount describes the source inventory. ReturnedCount describes this page.
    type ConflictInspection =
        {
            PromotionSetId: PromotionSetId
            StepId: PromotionSetStepId
            Order: int
            BlockedCorrelationId: string
            Reason: string
            ReportStatus: string
            TotalCount: int
            AvailableCount: int
            ReturnedCount: int
            Complete: bool
            NextOffset: int option
            Recovery: string option
            Entries: ConflictEntry list
        }

    /// Selects an existing version without changing its object key.
    [<RequireQualifiedAccess; GenerateSerializer>]
    type ConflictVersion =
        | Accumulated
        | Incoming

    /// Represents the conflict resolution decision contract.
    [<GenerateSerializer>]
    type ConflictResolutionDecision =
        {
            [<Id(0u)>]
            FilePath: string
            [<Id(1u)>]
            Accepted: bool
            [<Id(2u)>]
            OverrideContentArtifactId: ArtifactId option
            [<Id(3u)>]
            SelectedVersion: System.Text.Json.Serialization.Skippable<ConflictVersion>
        }

    // PromotionPointer, PromotionSetStep and PromotionSetDto use Grace's Orleans JSON fallback.
    // Without field IDs the generated Orleans codecs and copiers omit every record field.
    /// Represents the promotion pointer contract.
    type PromotionPointer = { BranchId: BranchId; ReferenceId: ReferenceId; DirectoryVersionId: DirectoryVersionId }

    /// Represents promotion set approval policy snapshot.
    [<CLIMutable; GenerateSerializer>]
    type PromotionSetApprovalPolicySnapshot =
        {
            [<Id(0u)>]
            ApprovalPolicyId: Guid
            [<Id(1u)>]
            Version: int
            [<Id(2u)>]
            Subject: string
            [<Id(3u)>]
            OwnerId: OwnerId
            [<Id(4u)>]
            OrganizationId: OrganizationId
            [<Id(5u)>]
            RepositoryId: RepositoryId
            [<Id(6u)>]
            TargetBranchId: BranchId
            [<Id(7u)>]
            RequiredResponder: string
            [<Id(8u)>]
            TimeoutSeconds: int option
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                ApprovalPolicyId = Guid.Empty
                Version = 1
                Subject = String.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                TargetBranchId = BranchId.Empty
                RequiredResponder = String.Empty
                TimeoutSeconds = Option.None
            }

    /// Represents promotion set step.
    type PromotionSetStep =
        {
            [<Id(0u)>]
            StepId: PromotionSetStepId
            [<Id(1u)>]
            Order: int
            [<Id(2u)>]
            OriginalPromotion: PromotionPointer
            [<Id(3u)>]
            OriginalBasePromotionReferenceId: ReferenceId
            [<Id(4u)>]
            OriginalBaseDirectoryVersionId: DirectoryVersionId
            [<Id(5u)>]
            ComputedAgainstBaseDirectoryVersionId: DirectoryVersionId
            [<Id(6u)>]
            AppliedDirectoryVersionId: DirectoryVersionId
            [<Id(7u)>]
            ConflictSummaryArtifactId: ArtifactId option
            [<Id(8u)>]
            ConflictStatus: StepConflictStatus
        }

    /// Represents promotion set dto.
    type PromotionSetDto =
        {
            [<Id(0u)>]
            Class: string
            [<Id(1u)>]
            PromotionSetId: PromotionSetId
            [<Id(2u)>]
            OwnerId: OwnerId
            [<Id(3u)>]
            OrganizationId: OrganizationId
            [<Id(4u)>]
            RepositoryId: RepositoryId
            [<Id(5u)>]
            TargetBranchId: BranchId
            [<Id(6u)>]
            Visibility: ResourceVisibility
            [<Id(7u)>]
            Ownership: ResourceOwnership
            [<Id(8u)>]
            CreatorUserId: UserId option
            [<Id(9u)>]
            OnBehalfOf: UserId list
            [<Id(10u)>]
            Steps: PromotionSetStep list
            [<Id(11u)>]
            ComputedAgainstParentTerminalPromotionReferenceId: ReferenceId option
            [<Id(12u)>]
            StepsComputationStatus: StepsComputationStatus
            [<Id(13u)>]
            StepsComputationAttempt: int
            [<Id(14u)>]
            StepsComputationError: string option
            [<Id(15u)>]
            StepsComputationUpdatedAt: Instant option
            [<Id(16u)>]
            Status: PromotionSetStatus
            [<Id(17u)>]
            CreatedBy: UserId
            [<Id(18u)>]
            CreatedAt: Instant
            [<Id(19u)>]
            UpdatedAt: Instant option
            [<Id(20u)>]
            DeletedAt: Instant option
            [<Id(21u)>]
            DeleteReason: DeleteReason
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof PromotionSetDto
                PromotionSetId = PromotionSetId.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                TargetBranchId = BranchId.Empty
                Visibility = ResourceVisibility.Private
                Ownership = ResourceOwnership.RepositoryOwned
                CreatorUserId = Option.None
                OnBehalfOf = []
                Steps = []
                ComputedAgainstParentTerminalPromotionReferenceId = Option.None
                StepsComputationStatus = StepsComputationStatus.NotComputed
                StepsComputationAttempt = 0
                StepsComputationError = Option.None
                StepsComputationUpdatedAt = Option.None
                Status = PromotionSetStatus.Ready
                CreatedBy = UserId String.Empty
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = Option.None
                DeletedAt = Option.None
                DeleteReason = String.Empty
            }

    /// Recovery evidence for the currently committed computation.
    [<RequireQualifiedAccess>]
    type RecomputeStatus =
        | NotComputing
        | Running
        | Unconfirmed
        | Restartable

    /// Only a confirmed interruption supplies a restart token.
    type RecomputeStatusDto = { RecomputeStatus: RecomputeStatus; RestartAttemptId: System.Text.Json.Serialization.Skippable<Guid> }

    /// Represents promotion set command.
    [<KnownType("GetKnownTypes")>]
    type PromotionSetCommand =
        | CreatePromotionSet of
            promotionSetId: PromotionSetId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            targetBranchId: BranchId *
            visibility: ResourceVisibility *
            ownership: ResourceOwnership *
            creatorUserId: UserId option
        | UpdateInputPromotions of promotionPointers: PromotionPointer list
        | RestartRecompute of expectedAttemptId: Guid
        | RecomputeStepsIfStale of reason: string option
        | ResolveConflicts of stepId: PromotionSetStepId * blockedCorrelationId: CorrelationId * resolutions: ConflictResolutionDecision list
        /// `callerUserId` is the authenticated Grace user, recorded as the creator of an ApprovalRequest that Apply saves.
        /// Without one, that ApprovalRequest records the event metadata's Principal.
        | Apply of approvalPolicies: PromotionSetApprovalPolicySnapshot list * callerUserId: UserId option
        | DeleteLogical of force: bool * deleteReason: DeleteReason

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<PromotionSetCommand>()

    /// Names why conflict resolution blocked a PromotionSet. Model failures carry only the step ID and, for input refusals, the conflict number,
    /// so their messages cannot include a file path, configuration value or provider response.
    [<KnownType("GetKnownTypes")>]
    type PromotionSetBlockedReason =
        | BinaryConflictRequiresOverrideContent
        | BinaryConflictRequiresManualOverride
        | ConflictsNotAllowedByPolicy of stepId: PromotionSetStepId
        | ConfidenceBelowThreshold of stepId: PromotionSetStepId * confidence: float * threshold: float
        | ModelResolutionFailed of stepId: PromotionSetStepId
        | ModelResolutionReturnedNoContent of stepId: PromotionSetStepId
        | ModelResolutionReturnedNoProposal of stepId: PromotionSetStepId
        | StoredVersionRequired of stepId: PromotionSetStepId
        | ProposalRejected of stepId: PromotionSetStepId * filePath: RelativePath
        | SavedProposalWriteFailed of stepId: PromotionSetStepId
        | SavedProposalUnavailable of stepId: PromotionSetStepId
        | ModelApiKeyEnvVarMissing of stepId: PromotionSetStepId
        | ModelInputTooLong of stepId: PromotionSetStepId * conflictNumber: int

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<PromotionSetBlockedReason>()

        /// The sentence shown to a caller for this reason.
        member this.Message =
            match this with
            | BinaryConflictRequiresOverrideContent -> "Binary file conflicts require manual override content."
            | BinaryConflictRequiresManualOverride -> "Binary file conflicts require manual override and cannot be auto-merged."
            | ConflictsNotAllowedByPolicy stepId -> $"Conflict detected at step {stepId}, and repository policy is NoConflicts."
            | ConfidenceBelowThreshold(stepId, confidence, threshold) ->
                sprintf "Conflict confidence %.2f is below threshold %.2f at step %O." confidence threshold stepId
            | ModelInputTooLong(stepId, number) ->
                $"The model input for conflict {number} at step {stepId} is too long. Find item {number} in grace promotion-set conflicts show --promotion-set <id> --all and supply override content."
            | ModelResolutionFailed stepId -> $"Model resolution failed at step {stepId}."
            | ModelApiKeyEnvVarMissing stepId -> $"Model resolution failed at step {stepId}. Configure ApiKeyEnvVar."
            | ModelResolutionReturnedNoContent stepId -> $"Model resolution did not return content at step {stepId}."
            | ModelResolutionReturnedNoProposal stepId -> $"Model resolution did not return a proposal at step {stepId}."
            | SavedProposalUnavailable stepId -> $"The saved conflict proposal is unavailable at step {stepId}. Supply override content."
            | SavedProposalWriteFailed stepId -> $"Grace could not save the reviewed file at step {stepId}. Inspect the conflict and retry."
            | ProposalRejected(stepId, filePath) ->
                $"The reviewer rejected the proposal for {filePath} at step {stepId}. Supply override content to resolve the conflict."
            | StoredVersionRequired stepId -> $"Choose an existing Accumulated or Incoming version for each conflicting path at step {stepId}."

    /// Represents promotion set event type.
    [<KnownType("GetKnownTypes")>]
    type PromotionSetEventType =
        | Created of
            promotionSetId: PromotionSetId *
            ownerId: OwnerId *
            organizationId: OrganizationId *
            repositoryId: RepositoryId *
            targetBranchId: BranchId *
            visibility: ResourceVisibility *
            ownership: ResourceOwnership *
            creatorUserId: UserId option
        | InputPromotionsUpdated of promotionPointers: PromotionPointer list
        | RecomputeStarted of computedAgainstTerminal: ReferenceId
        | StepsUpdated of steps: PromotionSetStep list * computedAgainstTerminal: ReferenceId
        | RecomputeFailed of reason: string * computedAgainstTerminal: ReferenceId
        | Blocked of reason: PromotionSetBlockedReason * artifactId: ArtifactId option
        | ApplyStarted
        | Applied of terminalPromotionReferenceId: ReferenceId
        | ApplyFailed of reason: string
        | LogicalDeleted of force: bool * deleteReason: DeleteReason

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<PromotionSetEventType>()

    /// Represents the promotion set event contract.
    type PromotionSetEvent = { Event: PromotionSetEventType; Metadata: EventMetadata }

    /// Contains promotion set dto helpers.
    module PromotionSetDto =
        /// Reads a non-empty Guid metadata property, falling back when the property is missing or invalid.
        let private metadataGuidOr fallback propertyName (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue propertyName with
            | true, value ->
                match Guid.TryParse value with
                | true, parsed when parsed <> Guid.Empty -> parsed
                | _ -> fallback
            | _ -> fallback

        /// Reads resource visibility from metadata when older create payloads default the field.
        let private metadataVisibilityOr fallback (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue "Visibility" with
            | true, value -> ResourceVisibility.TryParsePublicInput value |> Option.defaultValue fallback
            | _ -> fallback

        /// Reads resource ownership from metadata when older create payloads default the field.
        let private metadataOwnershipOr fallback (metadata: EventMetadata) =
            match metadata.Properties.TryGetValue "Ownership" with
            | true, value -> ResourceOwnership.TryParsePublicInput value |> Option.defaultValue fallback
            | _ -> fallback

        /// Reads creator identity from metadata when older create payloads default the field.
        let private metadataCreatorOr fallback (metadata: EventMetadata) =
            match fallback with
            | Some _ -> fallback
            | Option.None ->
                match metadata.Properties.TryGetValue "CreatorUserId" with
                | true, value when String.IsNullOrWhiteSpace value |> not -> Some(UserId value)
                | _ -> Option.None

        /// Carries optional promotion-set fields that can be patched without replacing the full promotion set.
        let UpdateDto (promotionSetEvent: PromotionSetEvent) (currentDto: PromotionSetDto) =
            let updatedDto, shouldUpdateComputationTimestamp =
                match promotionSetEvent.Event with
                | Created(promotionSetId, ownerId, organizationId, repositoryId, targetBranchId, visibility, ownership, creatorUserId) ->
                    let metadata = promotionSetEvent.Metadata

                    { PromotionSetDto.Default with
                        PromotionSetId = metadataGuidOr promotionSetId (nameof PromotionSetId) metadata
                        OwnerId = metadataGuidOr ownerId (nameof OwnerId) metadata
                        OrganizationId = metadataGuidOr organizationId (nameof OrganizationId) metadata
                        RepositoryId = metadataGuidOr repositoryId (nameof RepositoryId) metadata
                        TargetBranchId = metadataGuidOr targetBranchId "TargetBranchId" metadata
                        Visibility = metadataVisibilityOr visibility metadata
                        Ownership = metadataOwnershipOr ownership metadata
                        CreatorUserId = metadataCreatorOr creatorUserId metadata
                        CreatedBy = UserId promotionSetEvent.Metadata.Principal
                        CreatedAt = promotionSetEvent.Metadata.Timestamp
                    },
                    false
                | InputPromotionsUpdated promotionPointers ->
                    let steps =
                        promotionPointers
                        |> List.mapi (fun index pointer ->
                            {
                                StepId = Guid.NewGuid()
                                Order = index
                                OriginalPromotion = pointer
                                OriginalBasePromotionReferenceId = ReferenceId.Empty
                                OriginalBaseDirectoryVersionId = DirectoryVersionId.Empty
                                ComputedAgainstBaseDirectoryVersionId = DirectoryVersionId.Empty
                                AppliedDirectoryVersionId = DirectoryVersionId.Empty
                                ConflictSummaryArtifactId = Option.None
                                ConflictStatus = StepConflictStatus.NoConflicts
                            })

                    { currentDto with
                        Steps = steps
                        Status = PromotionSetStatus.Ready
                        StepsComputationStatus = StepsComputationStatus.NotComputed
                        ComputedAgainstParentTerminalPromotionReferenceId = Option.None
                        StepsComputationError = Option.None
                    },
                    true
                | RecomputeStarted computedAgainstTerminal ->
                    { currentDto with
                        Status = PromotionSetStatus.Running
                        StepsComputationStatus = StepsComputationStatus.Computing
                        ComputedAgainstParentTerminalPromotionReferenceId = Some computedAgainstTerminal
                        StepsComputationError = Option.None
                    },
                    true
                | StepsUpdated(steps, computedAgainstTerminal) ->
                    { currentDto with
                        Steps = steps
                        Status = PromotionSetStatus.Ready
                        StepsComputationStatus = StepsComputationStatus.Computed
                        ComputedAgainstParentTerminalPromotionReferenceId = Some computedAgainstTerminal
                        StepsComputationAttempt = currentDto.StepsComputationAttempt + 1
                        StepsComputationError = Option.None
                    },
                    true
                | RecomputeFailed(reason, computedAgainstTerminal) ->
                    { currentDto with
                        Status = PromotionSetStatus.Failed
                        StepsComputationStatus = StepsComputationStatus.ComputeFailed
                        ComputedAgainstParentTerminalPromotionReferenceId = Some computedAgainstTerminal
                        StepsComputationError = Some reason
                    },
                    true
                | Blocked(reason, _) ->
                    { currentDto with
                        Status = PromotionSetStatus.Blocked
                        StepsComputationStatus = StepsComputationStatus.ComputeFailed
                        StepsComputationError = Some reason.Message
                    },
                    true
                | ApplyStarted -> { currentDto with Status = PromotionSetStatus.Running }, false
                | Applied _ -> { currentDto with Status = PromotionSetStatus.Succeeded }, false
                | ApplyFailed reason -> { currentDto with Status = PromotionSetStatus.Failed; StepsComputationError = Some reason }, false
                | LogicalDeleted(_, deleteReason) ->
                    { currentDto with DeletedAt = Some promotionSetEvent.Metadata.Timestamp; DeleteReason = deleteReason }, false

            let onBehalfOf =
                updatedDto.OnBehalfOf
                |> List.append [ UserId promotionSetEvent.Metadata.Principal ]
                |> List.distinct

            let computationUpdatedAt =
                if shouldUpdateComputationTimestamp then
                    Some promotionSetEvent.Metadata.Timestamp
                else
                    updatedDto.StepsComputationUpdatedAt

            { updatedDto with OnBehalfOf = onBehalfOf; UpdatedAt = Some promotionSetEvent.Metadata.Timestamp; StepsComputationUpdatedAt = computationUpdatedAt }

/// Contains promotion set conflict model helpers.
module PromotionSetConflictModel =

    /// Represents the conflict resolution model request contract.
    [<CLIMutable>]
    type ConflictResolutionModelRequest = { FilePath: string; BaseContent: string option; OursContent: string option; TheirsContent: string option }

    /// Represents the conflict resolution model response contract.
    [<CLIMutable>]
    type ConflictResolutionModelResponse = { ProposedContent: string option; ShouldDelete: bool; Confidence: float; Explanation: string option }

    /// Represents i conflict resolution model provider.
    type IConflictResolutionModelProvider =
        /// Identifies the conflict-resolution provider in diagnostics and result metadata.
        abstract member ProviderName: string
        /// Requests a model-backed conflict-resolution proposal for the supplied file contents.
        abstract member SuggestResolution: ConflictResolutionModelRequest -> Task<Result<ConflictResolutionModelResponse, string>>

    /// Represents the open router settings contract.
    type OpenRouterSettings = { ApiBase: string; ApiKeyEnvVar: string; Model: string; RequestHeaders: Dictionary<string, string> option }

    /// Represents the promotion set models settings contract.
    type PromotionSetModelsSettings = { Provider: string; OpenRouter: OpenRouterSettings }

    /// Converts option.
    let private toOption (value: string) = if String.IsNullOrWhiteSpace value then Option.None else Option.Some value

    /// Send every available version in full. Only the provider knows its input budget.
    let private buildPrompt (request: ConflictResolutionModelRequest) =
        let baseContent = request.BaseContent |> Option.defaultValue "<none>"

        let oursContent = request.OursContent |> Option.defaultValue "<none>"

        let theirsContent = request.TheirsContent |> Option.defaultValue "<none>"

        String.Join(
            Environment.NewLine,
            [|
                $"File path: {request.FilePath}"
                String.Empty
                "Resolve this merge conflict and return ONLY JSON with this exact schema:"
                "{"
                "  \"proposedContent\": string|null,"
                "  \"shouldDelete\": boolean,"
                "  \"confidence\": number,"
                "  \"explanation\": string"
                "}"
                String.Empty
                "Rules:"
                "- confidence must be between 0.0 and 1.0."
                "- use shouldDelete=true only when file should be deleted."
                "- when shouldDelete=false, proposedContent must contain full merged file content."
                "- do not include markdown code fences."
                String.Empty
                "BASE:"
                baseContent
                String.Empty
                "OURS:"
                oursContent
                String.Empty
                "THEIRS:"
                theirsContent
            |]
        )

    /// Attempts to extract json payload.
    let private tryExtractJsonPayload (content: string) =
        if String.IsNullOrWhiteSpace content then
            Option.None
        else
            let trimmed = content.Trim()

            if trimmed.StartsWith("{", StringComparison.Ordinal) then
                Option.Some trimmed
            else
                let firstBrace = trimmed.IndexOf('{')
                let lastBrace = trimmed.LastIndexOf('}')

                if firstBrace >= 0 && lastBrace > firstBrace then
                    Option.Some(trimmed.Substring(firstBrace, lastBrace - firstBrace + 1))
                else
                    Option.None

    /// Attempts to get property.
    let private tryGetProperty (name: string) (jsonElement: JsonElement) =
        let mutable propertyElement = Unchecked.defaultof<JsonElement>

        if jsonElement.TryGetProperty(name, &propertyElement) then
            Option.Some propertyElement
        else
            Option.None

    /// Use linear matching even for long provider messages.
    let private inputPatternOptions =
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        ||| System.Text.RegularExpressions.RegexOptions.CultureInvariant
        ||| System.Text.RegularExpressions.RegexOptions.NonBacktracking

    /// Compare the input count alone. A combined request can exceed the context solely because of its output budget.
    let private inputExceedsContext (message: string) =
        let readCount (pattern: string) =
            let matched = System.Text.RegularExpressions.Regex.Match(message, pattern, inputPatternOptions)
            Int64.TryParse(matched.Groups[1].Value.Replace(",", ""))

        match readCount @"\bmaximum context length is ([\d,]+) tokens\b" with
        | true, limit ->
            [
                @"\bmessages resulted in ([\d,]+) tokens\b"
                @"\b([\d,]+) (?:of text input|of input|tokens in (?:the )?(?:messages|prompt|input))\b"
            ]
            |> List.tryPick (fun pattern ->
                let parsed, input = readCount pattern
                if parsed then Some(input > limit) else Option.None)
        | _ -> Option.None

    /// Recognize explicit input refusals only. Status, rate limits and output limits are not evidence of oversized input.
    let isModelInputTooLong (message: string) =
        not (String.IsNullOrWhiteSpace message)
        && not (message.Contains("per minute", StringComparison.OrdinalIgnoreCase))
        && (inputExceedsContext message
            |> Option.defaultWith (fun () ->
                [
                    @"\b(?:input|prompt)(?: text| length)? (?:is )?too long\b"
                    @"\b(?:input|prompt|messages)(?: length)? exceed(?:s|ed)? (?:the )?(?:model's )?(?:maximum |max )?(?:context length|context window|input length|token limit|length limit)\b"
                    @"\bcontext (?:length|window) (?:has been |is )?exceeded\b"
                    @"\binput token count \([\d,]+\) exceeds the maximum number of tokens allowed\b"
                ]
                |> List.exists (fun pattern -> System.Text.RegularExpressions.Regex.IsMatch(message, pattern, inputPatternOptions))))

    /// Inspect only error fields. Never interpret choice content, request text or an output-budget rejection as a prompt error.
    let private inputRefused (root: JsonElement) =
        let field name (element: JsonElement) =
            if element.ValueKind = JsonValueKind.Object then
                tryGetProperty name element
            else
                Option.None

        let text name element =
            match field name element with
            | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
            | _ -> ""

        let rec check allowNested element =
            match field "error" element with
            | Some error when error.ValueKind = JsonValueKind.Object ->
                let metadata = field "metadata" error |> Option.defaultValue Unchecked.defaultof<JsonElement>
                let kind = text "error_type" metadata

                match text "param" error with
                | "input"
                | "messages" when kind = "context_length_exceeded" -> inputExceedsContext (text "message" error) |> Option.defaultValue true
                | "input"
                | "messages" when kind = "string_too_long" -> true
                | ""
                | "input"
                | "messages" ->
                    if kind = "rate_limit_exceeded" then
                        false
                    elif isModelInputTooLong (text "message" error) then
                        true
                    elif allowNested then
                        let raw = text "raw" metadata

                        if String.IsNullOrWhiteSpace raw then
                            false
                        else
                            try
                                use nested = JsonDocument.Parse raw
                                check false nested.RootElement
                            with :? JsonException ->
                                false
                    else
                        false
                | _ -> false
            | Some error when error.ValueKind = JsonValueKind.String -> isModelInputTooLong (error.GetString())
            | _ -> false

        check true root

    /// Attempts to parse model response.
    let tryParseModelResponse (content: string) =
        match tryExtractJsonPayload content with
        | Option.None -> Error "Model response did not contain a JSON payload."
        | Option.Some jsonPayload ->
            try
                use payloadDocument = JsonDocument.Parse(jsonPayload)
                let rootElement = payloadDocument.RootElement

                let confidence =
                    match tryGetProperty "confidence" rootElement with
                    | Option.Some confidenceElement when confidenceElement.ValueKind = JsonValueKind.Number ->
                        let mutable parsedConfidence = 0.0

                        if confidenceElement.TryGetDouble(&parsedConfidence) then
                            Ok parsedConfidence
                        else
                            Error "Model response confidence could not be parsed."
                    | _ -> Error "Model response is missing numeric confidence."

                let proposedContentResult =
                    match tryGetProperty "proposedContent" rootElement with
                    | Option.Some proposedContentElement when proposedContentElement.ValueKind = JsonValueKind.Null -> Ok Option.None
                    | Option.Some proposedContentElement when proposedContentElement.ValueKind = JsonValueKind.String ->
                        Ok(Option.Some(proposedContentElement.GetString()))
                    | Option.Some _ -> Error "Model response proposedContent must be string or null."
                    | Option.None -> Ok Option.None

                let shouldDeleteResult =
                    match tryGetProperty "shouldDelete" rootElement with
                    | Option.Some shouldDeleteElement when shouldDeleteElement.ValueKind = JsonValueKind.True -> Ok true
                    | Option.Some shouldDeleteElement when shouldDeleteElement.ValueKind = JsonValueKind.False -> Ok false
                    | _ -> Ok false

                let explanation =
                    match tryGetProperty "explanation" rootElement with
                    | Option.Some explanationElement when explanationElement.ValueKind = JsonValueKind.String -> toOption (explanationElement.GetString())
                    | _ -> Option.None

                match confidence, proposedContentResult, shouldDeleteResult with
                | Ok parsedConfidence, Ok proposedContent, Ok shouldDelete ->
                    if Double.IsNaN parsedConfidence || Double.IsInfinity parsedConfidence then
                        Error "Model response confidence must be finite."
                    elif parsedConfidence < 0.0 || parsedConfidence > 1.0 then
                        Error "Model response confidence must be in range [0.0, 1.0]."
                    elif not shouldDelete && proposedContent.IsNone then
                        Error "Model response proposedContent is required when shouldDelete is false."
                    else
                        Ok { ProposedContent = proposedContent; ShouldDelete = shouldDelete; Confidence = parsedConfidence; Explanation = explanation }
                | Error errorText, _, _
                | _, Error errorText, _
                | _, _, Error errorText -> Error errorText
            with ex ->
                Error $"Failed to parse model response JSON: {ex.Message}"

    /// An unavailable provider retains only whether the API key setting was missing.
    type NullConflictResolutionModelProvider internal (missingApiKeyEnvVar: bool) =
        /// No provider or model was selected.
        new() = NullConflictResolutionModelProvider(false)

        /// Only a configured model with an absent or blank variable name needs this diagnostic.
        member _.MissingApiKeyEnvVar = missingApiKeyEnvVar

        interface IConflictResolutionModelProvider with
            /// Identifies the conflict-resolution provider in diagnostics and result metadata.
            member _.ProviderName = "none"
            /// Requests a model-backed conflict-resolution proposal for the supplied file contents.
            member _.SuggestResolution _ = Task.FromResult(Error "Conflict resolution model provider is not configured.")

    /// Represents open router conflict resolution model provider.
    type OpenRouterConflictResolutionModelProvider internal (settings: OpenRouterSettings, httpClient: HttpClient, getApiKey: unit -> string) =

        let apiBase =
            if String.IsNullOrWhiteSpace settings.ApiBase then
                "https://openrouter.ai/api/v1"
            else
                settings.ApiBase.TrimEnd('/')

        let requestUri = Uri($"{apiBase}/chat/completions")

        /// Read the configured key when a proposal is requested.
        new(settings: OpenRouterSettings) =
            OpenRouterConflictResolutionModelProvider(settings, new HttpClient(), fun () -> Environment.GetEnvironmentVariable(settings.ApiKeyEnvVar))

        interface IConflictResolutionModelProvider with
            /// Identifies the conflict-resolution provider in diagnostics and result metadata.
            member _.ProviderName = "OpenRouter"

            /// Requests a model-backed conflict-resolution proposal.
            member _.SuggestResolution(request: ConflictResolutionModelRequest) =
                task {
                    let apiKey = getApiKey ()

                    if String.IsNullOrWhiteSpace apiKey then
                        return Error $"Conflict resolution model API key is not configured in environment variable '{settings.ApiKeyEnvVar}'."
                    else
                        try
                            let payload =
                                {|
                                    model = settings.Model
                                    temperature = 0.0
                                    // OpenRouter can otherwise drop the middle of a file on small-context endpoints.
                                    plugins = [| {| id = "context-compression"; enabled = false |} |]
                                    messages =
                                        [|
                                            {|
                                                role = "system"
                                                content = "You are a merge-conflict resolver. Return strict JSON only and no additional text."
                                            |}
                                            {| role = "user"; content = buildPrompt request |}
                                        |]
                                |}

                            let payloadJson = JsonSerializer.Serialize(payload)
                            use requestMessage = new HttpRequestMessage(HttpMethod.Post, requestUri)
                            requestMessage.Headers.Authorization <- AuthenticationHeaderValue("Bearer", apiKey)

                            settings.RequestHeaders
                            |> Option.defaultValue (Dictionary<string, string>())
                            |> Seq.iter (fun header ->
                                if not <| String.IsNullOrWhiteSpace header.Key then
                                    requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value)
                                    |> ignore)

                            requestMessage.Content <- new StringContent(payloadJson, Encoding.UTF8, "application/json")

                            use! responseMessage = httpClient.SendAsync(requestMessage)
                            let! responseBody = responseMessage.Content.ReadAsStringAsync()

                            try
                                use responseDocument = JsonDocument.Parse(responseBody)
                                let rootElement = responseDocument.RootElement

                                if
                                    responseMessage.StatusCode <> System.Net.HttpStatusCode.TooManyRequests
                                    && inputRefused rootElement
                                then
                                    return Error "Model input is too long."
                                elif not responseMessage.IsSuccessStatusCode then
                                    return Error "Conflict resolution model request failed."
                                else
                                    let choicesElement = rootElement.GetProperty("choices")

                                    if choicesElement.GetArrayLength() = 0 then
                                        return Error "Conflict resolution model response did not include choices."
                                    else
                                        let firstChoiceElement = choicesElement[0]

                                        // A parseable proposal can still be missing the end of the file.
                                        match tryGetProperty "finish_reason" firstChoiceElement with
                                        | Some reason when reason.ValueKind = JsonValueKind.String && reason.ValueEquals("length") ->
                                            return Error "Conflict resolution model reached its output limit."
                                        | _ ->
                                            let messageElement = firstChoiceElement.GetProperty("message")
                                            let content = messageElement.GetProperty("content").GetString()
                                            return tryParseModelResponse content
                            with
                            | :? JsonException when
                                not responseMessage.IsSuccessStatusCode
                                && responseMessage.StatusCode <> System.Net.HttpStatusCode.TooManyRequests
                                && not (isNull responseMessage.Content.Headers.ContentType)
                                && responseMessage.Content.Headers.ContentType.MediaType = "text/plain"
                                && isModelInputTooLong responseBody
                                ->
                                return Error "Model input is too long."
                            | _ -> return Error "Conflict resolution model response was malformed."
                        with
                        | ex when isModelInputTooLong ex.Message -> return Error "Model input is too long."
                        | _ -> return Error "Conflict resolution model request failed."
                }

    /// Attempts to get settings.
    let private tryGetSettings (configuration: IConfiguration) =
        if isNull configuration then
            Option.None
        else
            let promotionSetModelsSection = configuration.GetSection("Grace:PromotionSetModels")

            if isNull promotionSetModelsSection then
                Option.None
            else
                let openRouterSection = promotionSetModelsSection.GetSection("OpenRouter")
                let requestHeadersSection = openRouterSection.GetSection("RequestHeaders")

                let requestHeaders =
                    if isNull requestHeadersSection then
                        Option.None
                    else
                        let headers = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

                        requestHeadersSection.GetChildren()
                        |> Seq.iter (fun section ->
                            if not <| String.IsNullOrWhiteSpace section.Key then
                                headers[section.Key] <- section.Value)

                        if headers.Count = 0 then Option.None else Option.Some headers

                Option.Some
                    {
                        Provider = promotionSetModelsSection["Provider"]
                        OpenRouter =
                            {
                                ApiBase = openRouterSection["ApiBase"]
                                ApiKeyEnvVar = openRouterSection["ApiKeyEnvVar"]
                                Model = openRouterSection["Model"]
                                RequestHeaders = requestHeaders
                            }
                    }

    /// Select OpenRouter only when both the model and the API key environment variable are named.
    let createProvider (configuration: IConfiguration) =
        match tryGetSettings configuration with
        | Option.Some settings when not <| String.IsNullOrWhiteSpace settings.Provider ->
            match settings.Provider.Trim() with
            | "OpenRouter" when not (String.IsNullOrWhiteSpace settings.OpenRouter.Model) ->
                if String.IsNullOrWhiteSpace settings.OpenRouter.ApiKeyEnvVar then
                    NullConflictResolutionModelProvider(true) :> IConflictResolutionModelProvider
                else
                    OpenRouterConflictResolutionModelProvider(settings.OpenRouter) :> IConflictResolutionModelProvider
            | _ -> NullConflictResolutionModelProvider() :> IConflictResolutionModelProvider
        | _ -> NullConflictResolutionModelProvider() :> IConflictResolutionModelProvider
