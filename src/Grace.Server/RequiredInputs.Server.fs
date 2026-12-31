namespace Grace.Server

open System
open System.Linq
open Grace.Shared.Utilities
open Grace.Shared.Parameters.Repository
open Grace.Shared.Validation.Errors

/// Selects the inputs required before preparing a read query.
module internal RequiredInputs =
    /// Required IDs have no fallback when the caller omits the value.
    let parseId (value: string) error =
        match Guid.TryParse value with
        | true, id when id <> Guid.Empty -> Ok id
        | _ -> Error error

    /// Use the caller's error in the server's validation array.
    let validateId value error = parseId value error |> Result.map ignore |> returnValueTask

    /// Check the Reference IDs before dispatching the query.
    let referenceIdError (parameters: GetReferencesByReferenceIdParameters) =
        if isNull parameters.ReferenceIds then
            Some(RepositoryError.getErrorMessage RepositoryError.ReferenceIdsAreRequired)
        elif
            parameters.ReferenceIds
            |> Seq.exists (fun referenceId -> referenceId = Guid.Empty)
        then
            Some(ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId)
        else
            None

    /// Materialize Branch IDs for the query count.
    let branchIds (parameters: GetBranchesByBranchIdParameters) : Result<ResizeArray<Guid>, RepositoryError> =
        if isNull parameters.BranchIds then
            Error RepositoryError.BranchIdsAreRequired
        else
            Ok(parameters.BranchIds.ToList())
