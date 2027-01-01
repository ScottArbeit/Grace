namespace Grace.Server

open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Extensions
open Grace.Shared.Parameters.Validation
open Grace.Shared.Utilities
open Grace.Shared.Validation.Common
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open Grace.Types.Common
open Grace.Types.Validation
open Microsoft.AspNetCore.Http
open NodaTime
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Contains Grace Server validation set behavior and supporting helpers.
module ValidationSet =
    /// Represents validations used by Grace Server APIs and background services.
    type Validations<'T when 'T :> ValidationParameters> = 'T -> ValueTask<Result<unit, ValidationSetError>> array

    /// Reads the authenticated principal name for validation-set audit metadata.
    let private getPrincipal (context: HttpContext) =
        if
            isNull context.User
            || isNull context.User.Identity
            || String.IsNullOrWhiteSpace(context.User.Identity.Name)
        then
            Grace.Shared.Constants.GraceSystemUser
        else
            context.User.Identity.Name

    /// Treats `new` as an empty validation-set id and otherwise requires a valid GUID.
    let private parseValidationSetIdOrNew (rawValidationSetId: string) =
        if String.IsNullOrWhiteSpace(rawValidationSetId) then
            Ok(Guid.NewGuid())
        else
            let mutable parsed = Guid.Empty

            if Guid.TryParse(rawValidationSetId, &parsed) && parsed <> Guid.Empty then
                Ok parsed
            else
                Error ValidationSetError.InvalidValidationSetId

    /// Coordinates process command processing for Grace Server.
    let private processCommand<'T when 'T :> ValidationParameters>
        (context: HttpContext)
        (parameters: 'T)
        (validations: Validations<'T>)
        (validationSetId: ValidationSetId)
        (command: ValidationSetCommand)
        =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context
            let metadata = createMetadata context
            let parameterDictionary = getParametersAsDictionary parameters

            let validationResults = validations parameters
            let! validationsPassed = validationResults |> allPass

            if validationsPassed then
                let actorProxy = ValidationSet.CreateActorProxy validationSetId graceIds.RepositoryId correlationId

                match! actorProxy.Handle command metadata with
                | Ok graceReturnValue ->
                    graceReturnValue
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof ValidationSetId, validationSetId)
                        .enhance("Path", context.Request.Path.Value)
                    |> ignore

                    return! context |> result200Ok graceReturnValue
                | Error graceError ->
                    graceError
                        .enhance(parameterDictionary)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof ValidationSetId, validationSetId)
                        .enhance("Path", context.Request.Path.Value)
                    |> ignore

                    return! context |> result400BadRequest graceError
            else
                let! validationError = validationResults |> getFirstError
                let graceError = GraceError.Create (ValidationSetError.getErrorMessage validationError) correlationId
                return! context |> result400BadRequest graceError
        }

    /// Return only the ValidationSet owned by the Repository resolved for this request.
    let private getForRepository validationSetId repositoryId correlationId =
        task {
            let actorProxy = ValidationSet.CreateActorProxy validationSetId repositoryId correlationId
            let! current = actorProxy.Get correlationId
            return current |> Option.filter (fun dto -> dto.RepositoryId = repositoryId)
        }

    /// Reads a ValidationSet or returns the existing missing response.
    let private processGet (context: HttpContext) (parameters: GetValidationSetParameters) (validationSetId: ValidationSetId) =
        task {
            let graceIds = getGraceIds context
            let correlationId = getCorrelationId context

            match! getForRepository validationSetId graceIds.RepositoryId correlationId with
            | Some validationSet ->
                let graceReturnValue =
                    (GraceReturnValue.Create validationSet correlationId)
                        .enhance(getParametersAsDictionary parameters)
                        .enhance(nameof OwnerId, graceIds.OwnerId)
                        .enhance(nameof OrganizationId, graceIds.OrganizationId)
                        .enhance(nameof RepositoryId, graceIds.RepositoryId)
                        .enhance(nameof ValidationSetId, validationSetId)
                        .enhance("Path", context.Request.Path.Value)

                return! context |> result200Ok graceReturnValue
            | None ->
                let graceError = GraceError.Create (ValidationSetError.getErrorMessage ValidationSetError.ValidationSetDoesNotExist) correlationId
                return! context |> result400BadRequest graceError
        }

    /// Creates a validation set.
    let Create: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let! parameters = context |> parse<CreateValidationSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                match parseValidationSetIdOrNew parameters.ValidationSetId with
                | Error validationSetError ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage validationSetError) (getCorrelationId context))
                | Ok validationSetId ->
                    /// Implements validations for the server request pipeline.
                    let validations (_: CreateValidationSetParameters) =
                        [|
                            Guid.isValidAndNotEmptyGuid parameters.TargetBranchId ValidationSetError.InvalidTargetBranchId
                            if parameters.Rules.IsEmpty then
                                Error ValidationSetError.ValidationSetRulesRequired
                            else
                                Ok()
                            |> returnValueTask
                            if parameters.Validations.IsEmpty then
                                Error ValidationSetError.ValidationDefinitionsRequired
                            else
                                Ok()
                            |> returnValueTask
                        |]

                    match RequiredInputs.parseId parameters.TargetBranchId ValidationSetError.InvalidTargetBranchId with
                    | Error error ->
                        return!
                            context
                            |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage error) (getCorrelationId context))
                    | Ok targetBranchId ->
                        let validationSetDto =
                            { ValidationSetDto.Default with
                                ValidationSetId = validationSetId
                                OwnerId = graceIds.OwnerId
                                OrganizationId = graceIds.OrganizationId
                                RepositoryId = graceIds.RepositoryId
                                TargetBranchId = targetBranchId
                                Rules = parameters.Rules
                                Validations = parameters.Validations
                                CreatedBy = UserId(getPrincipal context)
                                CreatedAt = getCurrentInstant ()
                            }

                        let command = ValidationSetCommand.Create validationSetDto
                        return! processCommand context parameters validations validationSetId command
            }

    /// Gets a validation set.
    let Get: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<GetValidationSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: GetValidationSetParameters) =
                    [|
                        RequiredInputs.validateId parameters.ValidationSetId ValidationSetError.InvalidValidationSetId
                    |]

                let validationResults = validations parameters
                let! validationsPassed = validationResults |> allPass

                if validationsPassed then
                    let validationSetId = Guid.Parse(parameters.ValidationSetId)
                    return! processGet context parameters validationSetId
                else
                    let! validationError = validationResults |> getFirstError

                    return!
                        context
                        |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage validationError) correlationId)
            }

    /// Select live ValidationSets by their current Branch, regardless of notification rules or required status.
    let internal listForBranch
        (read: RepositoryId -> (ValidationSetDto -> bool) -> CorrelationId -> Task<ValidationSetDto list>)
        repositoryId
        (targetBranchId: string)
        correlationId
        =
        task {
            match Guid.TryParse targetBranchId with
            | true, branchId when branchId <> Guid.Empty ->
                let! sets = read repositoryId (fun dto -> dto.TargetBranchId = branchId) correlationId
                return Ok sets
            | _ -> return Error ValidationSetError.InvalidTargetBranchId
        }

    /// Lists the selected Branch's ValidationSets with all their validation definitions.
    let List: HttpHandler =
        fun _ context ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<ListValidationSetsParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                match! listForBranch Grace.Actors.Services.getValidationSets graceIds.RepositoryId parameters.TargetBranchId correlationId with
                | Ok sets ->
                    let result =
                        (GraceReturnValue.Create sets correlationId)
                            .enhance(getParametersAsDictionary parameters)
                            .enhance(nameof OwnerId, graceIds.OwnerId)
                            .enhance(nameof OrganizationId, graceIds.OrganizationId)
                            .enhance(nameof RepositoryId, graceIds.RepositoryId)
                            .enhance("Path", context.Request.Path.Value)

                    return! context |> result200Ok result
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage error) correlationId)
            }

    /// Updates a validation set.
    let Update: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<UpdateValidationSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: UpdateValidationSetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.ValidationSetId ValidationSetError.InvalidValidationSetId
                        Guid.isValidAndNotEmptyGuid parameters.TargetBranchId ValidationSetError.InvalidTargetBranchId
                        if parameters.Rules.IsEmpty then
                            Error ValidationSetError.ValidationSetRulesRequired
                        else
                            Ok()
                        |> returnValueTask
                        if parameters.Validations.IsEmpty then
                            Error ValidationSetError.ValidationDefinitionsRequired
                        else
                            Ok()
                        |> returnValueTask
                    |]

                match RequiredInputs.validationSetUpdateIds parameters with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage error) (getCorrelationId context))
                | Ok(validationSetId, targetBranchId) ->
                    match! getForRepository validationSetId graceIds.RepositoryId correlationId with
                    | None ->
                        return!
                            context
                            |> result400BadRequest (
                                GraceError.Create (ValidationSetError.getErrorMessage ValidationSetError.ValidationSetDoesNotExist) correlationId
                            )
                    | Some currentValidationSet ->
                        let updatedValidationSet =
                            { currentValidationSet with TargetBranchId = targetBranchId; Rules = parameters.Rules; Validations = parameters.Validations }

                        let command = ValidationSetCommand.Update updatedValidationSet
                        return! processCommand context parameters validations validationSetId command
            }

    /// Logically deletes a validation set.
    let Delete: HttpHandler =
        fun (_next: HttpFunc) (context: HttpContext) ->
            task {
                let graceIds = getGraceIds context
                let correlationId = getCorrelationId context
                let! parameters = context |> parse<DeleteValidationSetParameters>
                parameters.OwnerId <- graceIds.OwnerIdString
                parameters.OrganizationId <- graceIds.OrganizationIdString
                parameters.RepositoryId <- graceIds.RepositoryIdString

                /// Implements validations for the server request pipeline.
                let validations (_: DeleteValidationSetParameters) =
                    [|
                        Guid.isValidAndNotEmptyGuid parameters.ValidationSetId ValidationSetError.InvalidValidationSetId
                    |]

                match RequiredInputs.parseId parameters.ValidationSetId ValidationSetError.InvalidValidationSetId with
                | Error error ->
                    return!
                        context
                        |> result400BadRequest (GraceError.Create (ValidationSetError.getErrorMessage error) (getCorrelationId context))
                | Ok validationSetId ->

                    let command = ValidationSetCommand.DeleteLogical(parameters.Force, DeleteReason parameters.DeleteReason)

                    return! processCommand context parameters validations validationSetId command
            }
