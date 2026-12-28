namespace Grace.Shared

open Grace.Shared.Client.Configuration
open System

/// Compiled into the CLI and SDK so both select the same Grace Server without exposing a public API.
module internal ServerAddress =
    /// Reads repository configuration only when the environment supplies no server.
    let private resolve fallback =
        let environmentUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)

        if String.IsNullOrWhiteSpace environmentUri then
            fallback ()
        else
            environmentUri.Trim()

    /// Requires a server for a request, preserving configuration errors from Current.
    let resolveGraceServerUri () = resolve (fun () -> string (Current().ServerUri))

    /// Allows interactive authentication outside a Repository without a server.
    let tryResolveGraceServerUri () =
        let uri =
            resolve (fun () ->
                match tryCurrent () with
                | Ok configuration -> configuration.ServerUri
                | Error _ -> String.Empty)

        if String.IsNullOrWhiteSpace uri then None else Some uri
