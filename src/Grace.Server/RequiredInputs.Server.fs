namespace Grace.Server

open System
open Grace.Shared.Utilities

/// Selects the inputs required before preparing a read query.
module internal RequiredInputs =
    /// Required IDs have no fallback when the caller omits the value.
    let parseId (value: string) error =
        match Guid.TryParse value with
        | true, id when id <> Guid.Empty -> Ok id
        | _ -> Error error

    /// Use the caller's error in the server's validation array.
    let validateId value error = parseId value error |> Result.map ignore |> returnValueTask
