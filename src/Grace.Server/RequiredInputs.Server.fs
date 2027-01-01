namespace Grace.Server

open System
open Grace.Shared.Utilities
open Grace.Shared.Parameters.Validation
open Grace.Shared.Validation.Errors

/// Selects the inputs required before preparing a command or query.
module internal RequiredInputs =
    /// Required IDs have no fallback when the caller omits the value.
    let parseId (value: string) error =
        match Guid.TryParse value with
        | true, id when id <> Guid.Empty -> Ok id
        | _ -> Error error

    /// Use the caller's error in the server's validation array.
    let validateId value error = parseId value error |> Result.map ignore |> returnValueTask

    /// Read the ValidationSet and Branch IDs in validation order.
    let validationSetUpdateIds (parameters: UpdateValidationSetParameters) : Result<Guid * Guid, ValidationSetError> =
        match parseId parameters.ValidationSetId ValidationSetError.InvalidValidationSetId with
        | Error error -> Error error
        | Ok setId ->
            parseId parameters.TargetBranchId ValidationSetError.InvalidTargetBranchId
            |> Result.map (fun branchId -> setId, branchId)
