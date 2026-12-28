namespace Grace.CLI.Command

open System
open System.CommandLine
open System.CommandLine.Parsing

/// Matches explicitly enumerated arguments while leaving the original tokens available for diagnostics.
module internal Selector =
    /// System.CommandLine validates the choice but returns the spelling the user typed.
    let private parse (names: string array) (result: ArgumentResult) =
        if result.Tokens.Count = 0 then
            null
        else
            let value = result.Tokens[0].Value

            names
            |> Array.tryFind (fun name -> StringComparer.OrdinalIgnoreCase.Equals(name, value))
            |> Option.defaultValue value

    /// Returns the declared spelling to handlers that pass a string to the SDK.
    let option (names: string array) (symbol: Option<string>) =
        symbol.CustomParser <- Func<_, _>(parse names)
        symbol.AcceptOnlyFromAmong(StringComparer.OrdinalIgnoreCase, names)
