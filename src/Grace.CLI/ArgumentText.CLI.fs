namespace Grace.CLI

open Grace.CLI.Text
open System

/// Reads and adjusts command-line arguments as text, before System.CommandLine parses them. Every function here is pure.
module internal ArgumentText =

    /// Ends the options. Every argument after it belongs to the command, exactly as typed.
    [<Literal>]
    let Separator = "--"

    /// Checks whether a global option takes the next argument as its value. As in the parser, a name that ends with `=` or `:`
    /// takes it too.
    let isOptionWithValue (comparison: StringComparison) (token: string) =
        let name =
            if token.EndsWith('=') || token.EndsWith(':') then
                token.Substring(0, token.Length - 1)
            else
                token

        name.Equals(OptionName.Output, comparison)
        || name.Equals("-o", comparison)
        || name.Equals(OptionName.CorrelationId, comparison)
        || name.Equals("-c", comparison)
        || name.Equals(OptionName.Source, comparison)
        || name.Equals(OptionName.Select, comparison)

    /// Counts the arguments before the first standalone `--`.
    let private optionTokenCount (args: string array) =
        match Array.IndexOf(args, Separator) with
        | -1 -> args.Length
        | index -> index

    /// Returns the arguments before the first standalone `--`.
    let beforeSeparator (args: string array) = if isNull args then Array.empty else Array.take (optionTokenCount args) args

    /// Changes only the arguments before the first standalone `--`.
    let mapBeforeSeparator (change: string -> string) (args: string array) =
        let count = optionTokenCount args

        args |> Array.mapi (fun index arg -> if index < count then change arg else arg)

    /// Replaces each option name with the spelling the command declares, and leaves its value alone.
    ///
    /// A name ends at the first `=` or `:`. `tryFindDeclaredName` returns the declared spelling, or None for text that
    /// isn't an option name, such as the message in `-m "--Force now works"`. It is asked only about names that contain an
    /// uppercase letter, so finding the declared names can be expensive.
    let normalizeOptionNames (tryFindDeclaredName: string -> string option) (args: string array) =
        args
        |> mapBeforeSeparator (fun arg ->
            if arg.StartsWith("--", StringComparison.Ordinal) then
                let nameLength =
                    match arg.IndexOfAny([| '='; ':' |]) with
                    | -1 -> arg.Length
                    | index -> index

                let name = arg.Substring(0, nameLength)

                if name |> Seq.exists Char.IsUpper then
                    match tryFindDeclaredName name with
                    | Some declaredName -> declaredName + arg.Substring(nameLength)
                    | None -> arg
                else
                    arg
            else
                arg)

    /// Reads an option value written directly after its name: `=value`, `:value`, or attached `value`.
    let attachedValue (nameLength: int) (token: string) =
        let rest = token.Substring(nameLength)

        if
            rest.StartsWith("=", StringComparison.Ordinal)
            || rest.StartsWith(":", StringComparison.Ordinal)
        then
            rest.Substring(1)
        else
            rest

    /// Checks if the arguments ask for JSON, with `--output Json` in any form System.CommandLine accepts or with `--select`.
    /// This works on arguments that don't parse, so Grace can print the parse error itself as JSON.
    let requestsJson (args: string array) =
        let tokens = beforeSeparator args

        /// Checks if a token is an option name followed by `=` or `:` and a value.
        let hasValueAfter (optionName: string) (token: string) =
            token.StartsWith($"{optionName}=", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith($"{optionName}:", StringComparison.OrdinalIgnoreCase)

        /// Checks if an output value is Json, in any case.
        let isJson (value: string) = value.Equals("Json", StringComparison.OrdinalIgnoreCase)

        /// Walks the tokens, skipping the value of each `--output` that isn't Json.
        let rec loop index =
            if index >= tokens.Length then
                false
            else
                let token = tokens[index]

                if
                    token.Equals(OptionName.Output, StringComparison.OrdinalIgnoreCase)
                    || token.Equals("-o", StringComparison.OrdinalIgnoreCase)
                then
                    if index + 1 < tokens.Length && isJson tokens[index + 1] then
                        true
                    elif
                        index + 1 < tokens.Length
                        && tokens[index + 1].StartsWith("-", StringComparison.Ordinal)
                    then
                        loop (index + 1)
                    else
                        loop (index + 2)
                elif token |> hasValueAfter OptionName.Output then
                    isJson (attachedValue OptionName.Output.Length token) || loop (index + 1)
                elif token.StartsWith("-o", StringComparison.OrdinalIgnoreCase) then
                    isJson (attachedValue "-o".Length token) || loop (index + 1)
                else
                    token.Equals(OptionName.Select, StringComparison.OrdinalIgnoreCase)
                    || token |> hasValueAfter OptionName.Select
                    || loop (index + 1)

        loop 0
