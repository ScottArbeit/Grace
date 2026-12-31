namespace Grace.Types

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Automation
open Grace.Types.Common
open NodaTime
open Orleans
open System
open System.Runtime.Serialization

/// Contains validation helpers.
module Validation =

    /// Represents validation execution mode.
    /// Use Grace's JSON codec because the generated Orleans copier loses the union case.
    [<KnownType("GetKnownTypes")>]
    type ValidationExecutionMode =
        | Synchronous
        | AsyncCallback

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationExecutionMode>()

    /// Represents validation status.
    /// Use Grace's JSON codec to preserve non-Pass cases across actor calls.
    [<KnownType("GetKnownTypes")>]
    type ValidationStatus =
        | Pass
        | Fail
        | Block
        | Skipped

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationStatus>()

    /// Represents the validation contract.
    [<GenerateSerializer>]
    type Validation =
        {
            [<Id(0u)>]
            Name: string
            [<Id(1u)>]
            Version: string
            [<Id(2u)>]
            ExecutionMode: ValidationExecutionMode
            [<Id(3u)>]
            RequiredForApply: bool
        }

    /// Represents the validation set rule contract.
    [<GenerateSerializer>]
    type ValidationSetRule =
        {
            [<Id(0u)>]
            EventTypes: AutomationEventType list
            [<Id(1u)>]
            BranchNameGlob: string
        }

    /// Represents validation set dto.
    [<GenerateSerializer>]
    type ValidationSetDto =
        {
            [<Id(0u)>]
            Class: string
            [<Id(1u)>]
            ValidationSetId: ValidationSetId
            [<Id(2u)>]
            OwnerId: OwnerId
            [<Id(3u)>]
            OrganizationId: OrganizationId
            [<Id(4u)>]
            RepositoryId: RepositoryId
            [<Id(5u)>]
            TargetBranchId: BranchId
            [<Id(6u)>]
            Rules: ValidationSetRule list
            [<Id(7u)>]
            Validations: Validation list
            [<Id(8u)>]
            OnBehalfOf: UserId list
            [<Id(9u)>]
            CreatedBy: UserId
            [<Id(10u)>]
            CreatedAt: Instant
            [<Id(11u)>]
            UpdatedAt: Instant option
            [<Id(12u)>]
            DeletedAt: Instant option
            [<Id(13u)>]
            DeleteReason: DeleteReason
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof ValidationSetDto
                ValidationSetId = ValidationSetId.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                TargetBranchId = BranchId.Empty
                Rules = []
                Validations = []
                OnBehalfOf = []
                CreatedBy = UserId String.Empty
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = None
                DeletedAt = None
                DeleteReason = String.Empty
            }

    /// Represents validation set command.
    [<KnownType("GetKnownTypes")>]
    type ValidationSetCommand =
        | Create of validationSet: ValidationSetDto
        | Update of validationSet: ValidationSetDto
        | DeleteLogical of force: bool * deleteReason: DeleteReason

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationSetCommand>()

    /// Represents validation set event type.
    [<KnownType("GetKnownTypes")>]
    type ValidationSetEventType =
        | Created of validationSet: ValidationSetDto
        | Updated of validationSet: ValidationSetDto
        | LogicalDeleted of force: bool * deleteReason: DeleteReason

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationSetEventType>()

    /// Represents the validation set event contract.
    type ValidationSetEvent = { Event: ValidationSetEventType; Metadata: EventMetadata }

    /// Represents the validation output contract.
    [<GenerateSerializer>]
    type ValidationOutput =
        {
            [<Id(0u)>]
            Status: ValidationStatus
            [<Id(1u)>]
            Summary: string
            [<Id(2u)>]
            ArtifactIds: ArtifactId list
        }

    /// Represents validation result dto.
    [<GenerateSerializer>]
    type ValidationResultDto =
        {
            [<Id(0u)>]
            Class: string
            [<Id(1u)>]
            ValidationResultId: ValidationResultId
            [<Id(2u)>]
            OwnerId: OwnerId
            [<Id(3u)>]
            OrganizationId: OrganizationId
            [<Id(4u)>]
            RepositoryId: RepositoryId
            [<Id(5u)>]
            ValidationSetId: ValidationSetId option
            [<Id(6u)>]
            PromotionSetId: PromotionSetId option
            [<Id(7u)>]
            PromotionSetStepId: PromotionSetStepId option
            [<Id(8u)>]
            StepsComputationAttempt: int option
            [<Id(9u)>]
            ValidationName: string
            [<Id(10u)>]
            ValidationVersion: string
            [<Id(11u)>]
            Output: ValidationOutput
            [<Id(12u)>]
            OnBehalfOf: UserId list
            [<Id(13u)>]
            CreatedAt: Instant
            [<Id(14u)>]
            UpdatedAt: Instant option
        }

        /// Represents the deterministic default instance used when callers need an initialized contract value.
        static member Default =
            {
                Class = nameof ValidationResultDto
                ValidationResultId = ValidationResultId.Empty
                OwnerId = OwnerId.Empty
                OrganizationId = OrganizationId.Empty
                RepositoryId = RepositoryId.Empty
                ValidationSetId = None
                PromotionSetId = None
                PromotionSetStepId = None
                StepsComputationAttempt = None
                ValidationName = String.Empty
                ValidationVersion = String.Empty
                Output = { Status = ValidationStatus.Skipped; Summary = String.Empty; ArtifactIds = [] }
                OnBehalfOf = []
                CreatedAt = Constants.DefaultTimestamp
                UpdatedAt = None
            }

    /// Represents validation result command.
    [<KnownType("GetKnownTypes")>]
    type ValidationResultCommand =
        | Record of validationResult: ValidationResultDto

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationResultCommand>()

    /// Represents validation result event type.
    [<KnownType("GetKnownTypes")>]
    type ValidationResultEventType =
        | Recorded of validationResult: ValidationResultDto

        /// Returns known nested union types for serializers.
        static member GetKnownTypes() = GetKnownTypes<ValidationResultEventType>()

    /// Represents the validation result event contract.
    type ValidationResultEvent = { Event: ValidationResultEventType; Metadata: EventMetadata }

    /// Contains validation set dto helpers.
    module ValidationSetDto =
        /// Carries optional validation fields that can be patched without replacing the full validation record.
        let UpdateDto (validationSetEvent: ValidationSetEvent) (current: ValidationSetDto) =
            let updated =
                match validationSetEvent.Event with
                | ValidationSetEventType.Created validationSet -> validationSet
                | ValidationSetEventType.Updated validationSet -> validationSet
                | ValidationSetEventType.LogicalDeleted (_, deleteReason) ->
                    { current with DeletedAt = Some validationSetEvent.Metadata.Timestamp; DeleteReason = deleteReason }

            let onBehalfOf =
                updated.OnBehalfOf
                |> List.append [ UserId validationSetEvent.Metadata.Principal ]
                |> List.distinct

            { updated with OnBehalfOf = onBehalfOf; UpdatedAt = Some validationSetEvent.Metadata.Timestamp }

    /// Contains validation result dto helpers.
    module ValidationResultDto =
        /// Carries optional validation fields that can be patched without replacing the full validation record.
        let UpdateDto (validationResultEvent: ValidationResultEvent) (_current: ValidationResultDto) =
            match validationResultEvent.Event with
            | ValidationResultEventType.Recorded validationResult ->
                let onBehalfOf =
                    validationResult.OnBehalfOf
                    |> List.append [ UserId validationResultEvent.Metadata.Principal ]
                    |> List.distinct

                { validationResult with OnBehalfOf = onBehalfOf; UpdatedAt = Some validationResultEvent.Metadata.Timestamp }
