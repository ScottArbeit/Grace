namespace Grace.CLI

open Grace.CLI.Command
open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Resources.Text
open Grace.Shared.Resources.Utilities
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation
open Microsoft.Extensions.Logging
open NodaTime
open NodaTime.Text
open Spectre.Console
open System
open System.Collections
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Help
open System.CommandLine.Parsing
open System.Diagnostics
open System.Globalization
open System.IO
open System.Linq
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.Extensions.Caching.Memory
open System.CommandLine.Help
open FSharpPlus.Control
open System.CommandLine.Invocation

/// Groups the program command parser, handlers, and output helpers.
module Configuration =

    /// Defines structured data exchanged by CLI helpers.
    type GraceCLIConfiguration = { GraceWatchStatus: GraceWatchStatus }

    let mutable private cliConfiguration = { GraceWatchStatus = GraceWatchStatus.Default }

    /// Defines root parser cliconfiguration behavior for Grace CLI startup and help output.
    let CLIConfiguration () = cliConfiguration
    /// Defines root parser update configuration behavior for Grace CLI startup and help output.
    let updateConfiguration (config: GraceCLIConfiguration) = cliConfiguration <- config

/// Groups the program command parser, handlers, and output helpers.
module GraceCommand =

    exception private IntrospectionExit of int

    /// Defines root parser delete grace watch ipc file if owned behavior for Grace CLI startup and help output.
    let private deleteGraceWatchIpcFileIfOwned () =
        if graceWatchStatusUpdateTime <> Instant.MinValue then
            try
                let ipcFileName = IpcFileName()

                if File.Exists(ipcFileName) then
                    let status = File.ReadAllText(ipcFileName) |> deserialize<GraceWatchStatus>

                    if status.UpdatedAt = graceWatchStatusUpdateTime then
                        File.Delete(ipcFileName)
            with _ ->
                ()

    /// Built-in aliases for Grace commands.
    let private aliases =
        let aliases = Dictionary<string, string seq>()
        aliases.Add("aliases", [ "alias"; "list" ])
        aliases.Add("branches", [ "repository"; "get-branches" ])
        aliases.Add("checkpoint", [ "branch"; "checkpoint" ])
        aliases.Add("checkpoints", [ "branch"; "get-checkpoints" ])
        aliases.Add("commit", [ "branch"; "commit" ])
        aliases.Add("commits", [ "branch"; "get-commits" ])
        aliases.Add("dir", [ "maint"; "list-contents" ])
        aliases.Add("login", [ "authenticate"; "login" ])
        aliases.Add("logout", [ "authenticate"; "logout" ])
        aliases.Add("ls", [ "maint"; "list-contents" ])
        aliases.Add("promote", [ "branch"; "promote" ])
        aliases.Add("promotions", [ "branch"; "get-promotions" ])
        aliases.Add("rebase", [ "branch"; "rebase" ])
        aliases.Add("refs", [ "branch"; "get-references" ])
        aliases.Add("save", [ "branch"; "save" ])
        aliases.Add("saves", [ "branch"; "get-saves" ])
        aliases.Add("sdir", [ "branch"; "list-contents" ])
        aliases.Add("sls", [ "branch"; "list-contents" ])
        aliases.Add("status", [ "branch"; "status" ])
        aliases.Add("switch", [ "branch"; "switch" ])
        aliases.Add("tag", [ "branch"; "tag" ])
        aliases.Add("tags", [ "branch"; "get-tags" ])
        //aliases.Add("", [""; ""])
        aliases

    /// Reads alias list dto from ParseResult, local configuration, or Grace ids.
    let private getAliasListDto () =
        let items: LocalOutputDto.AliasListItemDto array =
            aliases
            |> Seq.map (fun alias ->
                let commandPath = alias.Value |> Seq.toArray
                let command = String.Join(" ", commandPath)

                let item: LocalOutputDto.AliasListItemDto = { Alias = $"grace {alias.Key}"; CommandPath = commandPath; Command = $"grace {command}" }

                item)
            |> Seq.sortBy (fun item -> item.Alias)
            |> Seq.toArray

        let dto: LocalOutputDto.AliasListDto = { Aliases = items; Count = items.Length }
        dto

    /// The character sequences that Grace will recognize as a request for help.
    let helpOptions = [| "-h"; "/h"; "--help"; "-?"; "/?" |]

    /// Prints the aliases for Grace commands.
    let printAliases () =
        let table = Table(Border = TableBorder.DoubleEdge)

        table.AddColumns(
            [|
                TableColumn($"[{Colors.Important}]Alias[/]")
                TableColumn($"[{Colors.Important}]Grace command[/]")
            |]
        )
        |> ignore

        aliases
        |> Seq.iter (fun alias ->
            table.AddRow($"grace {alias.Key}", $"grace {alias.Value.First()} {alias.Value.Last()}")
            |> ignore)

        AnsiConsole.Write(table)

    /// Renders aliases results only when the selected output mode includes human-readable console text.
    let private renderAliases (parseResult: ParseResult) =
        if parseResult |> json then
            let result =
                GraceReturnValue.Create (getAliasListDto ()) (getCorrelationId parseResult)
                |> Ok

            renderOutput parseResult result
        elif parseResult |> silent then
            0
        else
            printAliases ()
            0

    /// Tries to map get top level command from args and returns a GraceError instead of throwing on unsupported input.
    let internal tryGetTopLevelCommandFromArgs (args: string array) (isCaseInsensitive: bool) =
        if isNull args || args.Length = 0 then
            None
        else
            let comparison =
                if isCaseInsensitive then
                    StringComparison.InvariantCultureIgnoreCase
                else
                    StringComparison.InvariantCulture

            /// Skips leading options and their values to find the command to parse.
            let rec loop index =
                if index >= args.Length then
                    None
                else
                    let token = args[index]

                    if token = "--" then
                        if index + 1 < args.Length then Some args[index + 1] else None
                    elif token.StartsWith("-", StringComparison.Ordinal) then
                        let nextIndex = if ArgumentText.isOptionWithValue comparison token then index + 2 else index + 1
                        loop nextIndex
                    else
                        Some token

            loop 0

    /// Gathers the available options for the current command and all its parents, which are applied hierarchically.
    [<TailCall>]
    let rec gatherAllOptions (command: Command) (allOptions: List<Option>) =
        allOptions.AddRange(command.Options)
        let parentCommand = command.Parents.OfType<Command>().FirstOrDefault()

        if not <| isNull parentCommand then
            gatherAllOptions parentCommand allOptions
        else
            allOptions

    /// Defines root parser command identity from command result behavior for Grace CLI startup and help output.
    let private commandIdentityFromCommandResult (commandResult: CommandResult) =
        /// Defines root parser rec behavior for Grace CLI startup and help output.
        let rec loop (current: SymbolResult) (names: string list) =
            match current with
            | :? CommandResult as currentCommand ->
                let nextNames =
                    if currentCommand.Command :? RootCommand then
                        names
                    else
                        currentCommand.Command.Name :: names

                if isNull currentCommand.Parent then
                    nextNames
                else
                    loop currentCommand.Parent nextNames
            | _ -> names

        let path = loop commandResult []

        match path with
        | [] -> CommandOutputContract.commandIdentity [] commandResult.Command.Name
        | _ ->
            let commandName = path |> List.last
            let groupPath = path |> List.take (path.Length - 1)
            CommandOutputContract.commandIdentity groupPath commandName

    /// Says where an argument came from after response files are expanded.
    type private ArgumentOrigin =
        | Typed
        | FromFile
        /// A `@file` that couldn't be read.
        | UnreadFile

    /// Replaces each response file (`@file`) with the arguments in it, and says where each argument came from. A file that can't
    /// be read stays as `@file`.
    ///
    /// A command without options reads the files as the real one does, because System.CommandLine expands them before it
    /// looks for option names. Without options it also leaves `--schema=true` whole. Text that a file puts first on the
    /// command line is then read as if it were typed there, so a directive such as `[suggest]` works from a file too.
    let private expandResponseFiles (args: string array) =
        let reader = RootCommand()
        reader.Options.Clear()
        reader.Directives.Clear()
        let configuration = ParserConfiguration()
        let readResponseFile = configuration.ResponseFileTokenReplacer
        let mark = "\000"

        configuration.ResponseFileTokenReplacer <-
            TryReplaceToken(fun path tokens error ->
                // Text from a file gets a mark, which no typed argument can contain. A nested `@file` and a `--` stay unmarked, so
                // the parser still acts on them. It would expand an unread `@file` again without end, so that gets the mark too.
                if readResponseFile.Invoke(path, &tokens, &error) then
                    tokens <-
                        tokens
                        |> Seq.map (fun text ->
                            if text = ArgumentText.Separator || text.StartsWith('@') then
                                text
                            else
                                mark + text)
                        |> Seq.toArray
                else
                    tokens <- [| $"{mark}@{path}" |]
                    error <- null

                true)

        reader.Parse(args, configuration).Tokens
        |> Seq.map (fun token ->
            let text = token.Value

            if text.StartsWith($"{mark}@", StringComparison.Ordinal) then
                text.Substring mark.Length, UnreadFile
            elif text.StartsWith(mark, StringComparison.Ordinal) then
                text.Substring mark.Length, FromFile
            else
                text, Typed)
        |> Seq.toArray

    /// Parses arguments that name response files. Also returns the arguments with the files expanded, and the positions of those
    /// that came from a file. A file that can't be read is left out of them, because the parser skips it: in
    /// `-m @missing -oJson`, `-oJson` is the message.
    ///
    /// `normalizeNames` corrects option names after the files are expanded, because a file can name the command, or end with
    /// an option whose value is typed after it. When a file can't be read, the parser tries it again, so that it reports the
    /// file.
    let private parseWithResponseFiles (normalizeNames: string array -> string array) (rootCommand: RootCommand) (args: string array) =
        let expanded, origins = expandResponseFiles args |> Array.unzip
        let normalized = normalizeNames expanded

        let configuration = ParserConfiguration()

        if not (origins |> Array.contains UnreadFile) then
            configuration.ResponseFileTokenReplacer <- null

        let read, readOrigins =
            Array.zip normalized origins
            |> Array.filter (fun (_, origin) -> origin <> UnreadFile)
            |> Array.unzip

        let fromFiles =
            readOrigins
            |> Seq.indexed
            |> Seq.filter (fun (_, origin) -> origin = FromFile)
            |> Seq.map fst
            |> Set.ofSeq

        rootCommand.Parse(normalized, configuration), read, fromFiles

    /// Defines root parser introspection request from tokens behavior for Grace CLI startup and help output.
    let private introspectionRequestFromTokens (args: string array) =
        let tokens =
            if isNull args then
                Array.empty
            else
                args
                |> Array.takeWhile (fun token -> not (token.Equals("--", StringComparison.Ordinal)))

        /// Defines the contains option used by this command parser.
        let containsOption optionName =
            tokens
            |> Array.exists (fun token -> token.Equals(optionName, StringComparison.OrdinalIgnoreCase))

        let schema = containsOption OptionName.Schema
        let examples = containsOption OptionName.Examples

        match schema, examples with
        | false, false -> None
        | true, false -> Some(Ok CommandOutputContract.IntrospectionKind.Schema)
        | false, true -> Some(Ok CommandOutputContract.IntrospectionKind.Examples)
        | true, true -> Some(Error "--schema and --examples cannot be used together.")

    /// Writes one Grace error with the invocation's correlation ID.
    let private writeJsonError parseResult message =
        let error = GraceError.Create message (getCorrelationId parseResult)
        Common.writeJsonErrorStdout error
        -1

    /// Match omitted options by symbol because System.CommandLine localizes the error text.
    let private isOmittedIntrospectionOption commandId (error: ParseError) =
        match error.SymbolResult with
        | :? OptionResult as result when result.Implicit && result.Option.Required ->
            match commandId, result.Option.Name with
            | "branch.enable-assign", OptionName.Enabled
            | "branch.enable-promotion", OptionName.Enabled
            | "branch.enable-commit", OptionName.Enabled
            | "branch.enable-checkpoints", OptionName.Enabled
            | "branch.enable-save", OptionName.Enabled
            | "branch.enable-tag", OptionName.Enabled
            | "branch.enable-external", OptionName.Enabled
            | "branch.enable-auto-rebase", OptionName.Enabled
            | "diff.blake3", OptionName.Blake3Hash1
            | "diff.blake3", OptionName.Blake3Hash2
            | "diff.directoryid", OptionName.DirectoryVersionId1
            | "diff.sha", OptionName.Sha256Hash1
            | "diff.tag", OptionName.Tag
            | "repository.set-anonymous-access", OptionName.AnonymousAccess
            | "repository.set-allows-large-files", OptionName.AllowsLargeFiles
            | "repository.set-record-saves", OptionName.RecordSaves -> true
            | _ -> false
        | _ -> false

    /// Introspection can omit positional arguments, Boolean settings and Diff inputs. Keep all other diagnostics.
    let private blockingIntrospectionParseErrors commandId (parseResult: ParseResult) =
        parseResult.Errors
        |> Seq.filter (fun error ->
            not (
                (error.Message.StartsWith("Required argument ", StringComparison.Ordinal)
                 && error.Message.Contains(" missing for command: ", StringComparison.Ordinal))
                || isOmittedIntrospectionOption commandId error
            ))
        |> Seq.map (fun error -> error.Message)
        |> Seq.toList

    /// Reports blocking errors or writes the selected command's schema or examples.
    let private handleIntrospectionRequest (parseResult: ParseResult) kind =
        let identity = commandIdentityFromCommandResult parseResult.CommandResult

        match blockingIntrospectionParseErrors identity.CommandId parseResult with
        | [] ->
            match CommandOutputContract.tryFind identity with
            | Some entry ->
                let document = CommandOutputContract.introspectionDocument kind entry
                Common.writeJsonStdout document
                0
            | None -> writeJsonError parseResult $"Command '{identity.CommandId}' does not have CLI output contract metadata."
        | errors -> writeJsonError parseResult (String.concat Environment.NewLine errors)

    /// Preserve existing diagnostics when JSON was already requested. A selection supplied only by
    /// a response file needs JSON too, without adding exception details to the output.
    type private ErrorOutput =
        | TextErrors
        | RequestedJson
        | ResponseFileSelection

    /// Finds the option that a name or alias belongs to. When several commands on the path declare the same name, the
    /// innermost one's option applies, as in the parser. Only names starting with `--` can ignore case.
    let private tryFindOption ignoreCase (options: Option list) (name: string) =
        let comparison =
            if ignoreCase && name.StartsWith("--", StringComparison.Ordinal) then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        options
        |> List.tryFindBack (fun option ->
            Seq.append [ option.Name ] option.Aliases
            |> Seq.exists (fun declared -> declared.Equals(name, comparison)))

    /// Checks if an option can take any text as its value. A true/false option takes only `true` or `false`.
    let private takesText (option: Option) =
        option.Arity.MaximumNumberOfValues > 0
        && option.ValueType <> typeof<bool>
        && option.ValueType <> typeof<Nullable<bool>>

    /// Checks if an option takes the next argument as its value even when that argument is an option's name.
    let private requiresValue (option: Option) = option.Arity.MinimumNumberOfValues > 0 && takesText option

    /// Finds the option at the end of an argument, if it takes the next argument as its value. The argument can be `-m`,
    /// `--message=`, or `-fm` for `-f -m`.
    let private tryFindAwaitingOption (takesNext: Option -> bool) (tryFind: string -> Option option) (arg: string) =
        let name =
            if arg.EndsWith('=') || arg.EndsWith(':') then
                arg.Substring(0, arg.Length - 1)
            else
                arg

        match tryFind name with
        | Some option -> Some option |> Option.filter takesNext
        | None when
            arg.Length > 2
            && arg[0] = '-'
            && not (arg.StartsWith("--", StringComparison.Ordinal))
            ->
            let flags = arg[1 .. arg.Length - 2]

            if
                flags
                |> Seq.forall (fun letter -> tryFind $"-{letter}" |> Option.exists (requiresValue >> not))
            then
                tryFind $"-{arg[arg.Length - 1]}" |> Option.filter takesNext
            else
                None
        | None -> None

    /// Lists the options that can be named at each position, starting with the last position. A new entry starts after each
    /// subcommand's name. The value of an option may also be a subcommand's name, so values are skipped.
    let private optionScopes ignoreCase (root: Command) (args: string array) =
        let args = ArgumentText.beforeSeparator args

        /// Follows subcommand names from the given argument.
        let rec follow (command: Command) index scopes =
            if index >= args.Length then
                scopes
            else
                let options = scopes |> List.head |> snd

                match tryFindAwaitingOption requiresValue (tryFindOption ignoreCase options) args[index] with
                | Some _ -> follow command (index + 2) scopes
                | None ->
                    let subcommand =
                        command.Subcommands
                        |> Seq.tryFind (fun subcommand -> subcommand.Name = args[index] || subcommand.Aliases.Contains args[index])

                    match subcommand with
                    | Some subcommand -> follow subcommand (index + 1) ((index + 1, options @ List.ofSeq subcommand.Options) :: scopes)
                    | None -> follow command (index + 1) scopes

        follow root 0 [ 0, List.ofSeq root.Options ]

    /// Finds the option that takes an argument as its value, as the parser decides it. In `-m -m --output`, the second `-m`
    /// is a value, so `--output` is an option. An option's name with text attached, such as `--output=Json`, is never a value.
    let rec private tryFindValueOwner ignoreCase (scopes: (int * Option list) list) (args: string array) index =
        if index = 0 then
            None
        else
            let options = scopes |> List.find (fun (start, _) -> start < index) |> snd

            let tryFind = tryFindOption ignoreCase options

            let arg = args[index]
            let nameLength = arg.IndexOfAny([| '='; ':' |])
            let isAttachedOption = nameLength >= 0 && (tryFind arg[.. nameLength - 1]).IsSome

            /// Checks if an option takes this argument. One whose value is optional takes only text that isn't an option.
            let takesArgument (option: Option) =
                requiresValue option
                || takesText option
                   && (tryFind arg).IsNone
                   && not (arg.Length > 2 && arg[0] = '-' && arg[1] <> '-' && (tryFind arg[..1]).IsSome)

            if isAttachedOption then
                None
            else
                tryFindAwaitingOption takesArgument tryFind args[index - 1]
                |> Option.filter (fun _ -> tryFindValueOwner ignoreCase scopes args (index - 1) |> Option.isNone)

    /// Blanks text that can't be a typed request for JSON: text from a response file, and text such as the `-oJson` in
    /// `-m -oJson`, which is another option's value. Every argument keeps its position.
    ///
    /// A bare `--output`, `-o` or `--select` stays. After an option whose value was left out, as in `--source --output Json`,
    /// the parser takes that name as the value, but the caller still asked for JSON. The value of `--output` stays too.
    let private possibleJsonRequests (fromFiles: Set<int>) (args: string array) (parseResult: ParseResult) =
        let options = ArgumentText.beforeSeparator args
        let scopes = optionScopes false parseResult.RootCommandResult.Command options

        /// Checks if an argument is only the name of an option that can ask for JSON.
        let isBareName (arg: string) =
            [ OptionName.Output; "-o"; OptionName.Select ]
            |> List.exists (fun name -> name.Equals(arg, StringComparison.OrdinalIgnoreCase))

        /// Checks if the argument is another option's value.
        let isOtherValue index =
            tryFindValueOwner false scopes options index
            |> Option.exists (fun owner -> owner.Name <> OptionName.Output)

        options
        |> Array.mapi (fun index arg ->
            if fromFiles.Contains index || (not (isBareName arg) && isOtherValue index) then
                String.Empty
            else
                arg)

    /// Chooses how to report an error. `args` holds the arguments with response files expanded, and `fromFiles` the positions of
    /// those that came from a file.
    ///
    /// The text check ignores case and works on malformed input and before parsing finishes, so it applies only to what the caller
    /// typed. For a response file, the parser decides. The parsed `--select` is present even when the file omits its value.
    let private errorOutput (fromFiles: Set<int>) (args: string array) (parseResult: ParseResult) =
        /// Checks if the parser gave `Json` to `--output`.
        let parsedJson () =
            match Services.getResultByName parseResult OptionName.Output with
            | null -> false
            | output ->
                output.Tokens
                |> Seq.exists (fun token -> token.Value.Equals("Json", StringComparison.OrdinalIgnoreCase))

        if isNull parseResult then
            if ArgumentText.requestsJson args then RequestedJson else TextErrors
        elif
            ArgumentText.requestsJson (possibleJsonRequests fromFiles args parseResult)
            || parsedJson ()
        then
            RequestedJson
        elif not (isNull (parseResult.GetResult(Options.select))) then
            ResponseFileSelection
        else
            TextErrors

    /// Parse errors use the same JSON envelope for either source of the request.
    let internal requestsJsonErrors fromFiles args parseResult = errorOutput fromFiles args parseResult <> TextErrors

    /// Writes json parse error data through the CLI output contract.
    let private writeJsonParseError (parseResult: ParseResult) =
        let message =
            parseResult.Errors
            |> Seq.map (fun error -> error.Message)
            |> String.concat Environment.NewLine

        writeJsonError parseResult message

    /// Include the correlation ID without serializing the exception.
    let private writeCommandFailure parseResult = writeJsonError parseResult "The command failed."

    /// Let System.CommandLine handle non-JSON diagnostics. Handler exceptions can contain private details,
    /// so only the fixed message and the correlation ID go into the Grace error.
    let private invokeCommand (parseResult: ParseResult) (invoke: InvocationConfiguration -> Task<int>) =
        if parseResult.Errors.Count > 0 || not (json parseResult) then
            invoke parseResult.InvocationConfiguration
        else
            task {
                try
                    return! invoke (InvocationConfiguration(EnableDefaultExceptionHandler = false))
                with
                // Match System.CommandLine's silent cancellation exit.
                | :? OperationCanceledException -> return 1
                | _ -> return writeCommandFailure parseResult
            }

    /// Writes json exception data through the CLI output contract.
    let private writeJsonException (parseResult: ParseResult) (ex: exn) =
        let correlationId =
            if isNull parseResult then
                generateCorrelationId ()
            else
                getCorrelationId parseResult

        let error = GraceError.CreateWithException ex ex.Message correlationId
        Common.writeJsonErrorStdout error
        -1

    /// Reports an exception raised outside the command handler.
    let internal reportException fromFiles args parseResult (ex: exn) =
        match errorOutput fromFiles args parseResult with
        | RequestedJson -> writeJsonException parseResult ex
        | ResponseFileSelection -> writeCommandFailure parseResult
        | TextErrors ->
            AnsiConsole.WriteException ex
            -1

    /// Checks a `--select` request before the command runs: its syntax, whether the command supports it, and whether the
    /// command's declared result could hold the field. Returns the error to report, or `None` when the command may run.
    let private tryValidateSelectRequest
        (findContract: CommandOutputContract.CommandIdentity -> CommandOutputContract.CommandContractEntry option)
        (parseResult: ParseResult)
        =
        match Common.tryGetSelect parseResult with
        | None -> None
        | Some selectorText ->
            let correlationId = getCorrelationId parseResult

            match SelectProjection.tryParse correlationId selectorText with
            | Error error -> Some error
            | Ok selector ->
                let identity = commandIdentityFromCommandResult parseResult.CommandResult

                match findContract identity with
                | Some entry when entry.SupportsSelect ->
                    match CommandOutputContract.checkReturnValuePath entry (SelectProjection.segments selector) with
                    | Ok() -> None
                    | Error SelectProjection.Missing -> Some(SelectProjection.notFound correlationId selector)
                    | Error SelectProjection.Ambiguous -> Some(SelectProjection.ambiguous correlationId selector)
                | Some _ -> Some(GraceError.Create $"Command '{identity.CommandId}' does not support --select in this release." correlationId)
                | None -> Some(GraceError.Create $"Command '{identity.CommandId}' does not have CLI output contract metadata for --select." correlationId)

    /// Tries to map find grace configuration file for json mode and returns a GraceError instead of throwing on unsupported input.
    let private tryFindGraceConfigurationFileForJsonMode () =
        /// Defines root parser rec behavior for Grace CLI startup and help output.
        let rec loop (directory: DirectoryInfo) =
            if isNull directory then
                None
            else
                let candidate = Path.Combine(directory.FullName, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

                if
                    Grace.Shared.Client.RepositorySearch.mayLookFor candidate
                    && File.Exists candidate
                then
                    Some candidate
                else
                    loop directory.Parent

        loop (DirectoryInfo(Environment.CurrentDirectory))

    /// Tries to map get json configuration error and returns a GraceError instead of throwing on unsupported input.
    let private tryGetJsonConfigurationError (parseResult: ParseResult) =
        if parseResult |> json then
            match tryFindGraceConfigurationFileForJsonMode () with
            | Some graceConfigurationFilePath ->
                try
                    use fileStream = new FileStream(graceConfigurationFilePath, FileMode.Open, FileAccess.Read, FileShare.Read)

                    JsonSerializer.Deserialize<GraceConfiguration>(fileStream, Constants.JsonSerializerOptions)
                    |> ignore

                    None
                with ex ->
                    Some(GraceError.CreateWithException ex ex.Message (getCorrelationId parseResult))
            | None -> None
        else
            None

    /// Defines root parser replace default value behavior for Grace CLI startup and help output.
    let private replaceDefaultValue (line: string) (defaultValueText: string) =
        let startIndex = line.IndexOf("[default:", StringComparison.OrdinalIgnoreCase)

        if startIndex >= 0 then
            let endIndex = line.IndexOf("]", startIndex)

            if endIndex > startIndex then
                $"{line.Substring(0, startIndex)}[default: {defaultValueText}]{line.Substring(endIndex + 1)}"
            else
                line
        else
            line

    /// Defines root parser rewrite help defaults behavior for Grace CLI startup and help output.
    let private rewriteHelpDefaults (helpText: string) (defaultsByAlias: IDictionary<string, string>) =
        let lines = helpText.Split(Environment.NewLine)
        let output = ResizeArray<string>(lines.Length)
        let mutable pendingAlias: string option = None
        let mutable i = 0

        while i < lines.Length do
            let line = lines[i]

            let matchedAlias = defaultsByAlias.Keys |> Seq.tryFind (fun alias -> line.Contains(alias))

            match matchedAlias with
            | Some alias -> pendingAlias <- Some alias
            | None -> ()

            match pendingAlias with
            | Some alias when line.Contains("[default:", StringComparison.OrdinalIgnoreCase) ->
                let startIndex = line.IndexOf("[default:", StringComparison.OrdinalIgnoreCase)
                let endIndex = line.IndexOf("]", startIndex)

                if endIndex > startIndex then
                    output.Add(replaceDefaultValue line defaultsByAlias[alias])
                    pendingAlias <- None
                    i <- i + 1
                else
                    let prefix = line.Substring(0, startIndex)
                    output.Add($"{prefix}[default: {defaultsByAlias[alias]}]")
                    pendingAlias <- None

                    let mutable j = i + 1
                    let mutable foundEnd = false

                    while j < lines.Length && not foundEnd do
                        let continuation = lines[j]
                        let continuationEndIndex = continuation.IndexOf("]")

                        if continuationEndIndex >= 0 then
                            let suffix =
                                if continuationEndIndex < continuation.Length - 1 then
                                    continuation.Substring(continuationEndIndex + 1)
                                else
                                    String.Empty

                            if not <| String.IsNullOrWhiteSpace(suffix) then
                                output.Add(suffix)

                            foundEnd <- true

                        j <- j + 1

                    i <- j
            | Some alias when alias = OptionName.CorrelationId && line.Contains("CorrelationId") ->
                if not <| line.Contains("[default:", StringComparison.OrdinalIgnoreCase) then
                    output.Add($"{line} [default: {defaultsByAlias[alias]}]")
                else
                    output.Add(line)

                pendingAlias <- None
                i <- i + 1
            | _ ->
                output.Add(line)
                i <- i + 1

        String.Join(Environment.NewLine, output)

    /// Defines structured data exchanged by CLI helpers.
    type internal HelpSection = { Heading: string; CommandNames: string list }

    let internal rootHelpSections =
        [
            { Heading = "Getting started"; CommandNames = [ "authenticate"; "connect"; "config"; "doctor" ] }
            { Heading = "Day-to-day development"; CommandNames = [ "branch"; "diff"; "directory-version"; "library"; "watch" ] }
            {
                Heading = "Review and promotion"
                CommandNames =
                    [
                        "workitem"
                        "review"
                        "candidate"
                        "queue"
                        "promotion-set"
                        "validation-set"
                        "validation-result"
                        "approval"
                        "webhook"
                        "agent"
                    ]
            }
            { Heading = "Administration and authorization"; CommandNames = [ "owner"; "organization"; "repository"; "authorize"; "admin" ] }
            { Heading = "Local utilities"; CommandNames = [ "history"; "maintenance"; "alias"; "update" ] }
        ]

    let private repositoryHelpSections =
        [
            { Heading = "Create and initialize"; CommandNames = [ "create"; "init" ] }
            { Heading = "Inspect"; CommandNames = [ "get"; "get-branches"; "usage" ] }
            {
                Heading = "Configuration"
                CommandNames =
                    [
                        "set-visibility"
                        "set-status"
                        "set-anonymous-access"
                        "set-allows-large-files"
                        "set-record-saves"
                        "set-default-server-api-version"
                        "set-save-days"
                        "set-checkpoint-days"
                        "set-diff-cache-days"
                        "set-directory-version-cache-days"
                        "set-logical-delete-days"
                        "set-name"
                        "set-description"
                        "set-conflict-resolution-policy"
                    ]
            }
            { Heading = "Lifecycle"; CommandNames = [ "delete"; "undelete" ] }
        ]

    let private libraryHelpSections =
        [
            { Heading = "Configure Libraries"; CommandNames = [ "list"; "get"; "add"; "remove" ] }
            { Heading = "Synchronize files"; CommandNames = [ "sync"; "rename" ] }
        ]

    let private branchHelpSections =
        [
            { Heading = "Create and contribute"; CommandNames = [ "create"; "switch"; "commit"; "checkpoint"; "save"; "tag"; "create-external" ] }
            { Heading = "Promotion workflow"; CommandNames = [ "promote"; "assign"; "rebase" ] }
            {
                Heading = "Inspect"
                CommandNames =
                    [
                        "status"
                        "annotate"
                        "list-contents"
                        "get-recursive-size"
                        "get"
                        "get-references"
                        "get-promotions"
                        "get-commits"
                        "get-checkpoints"
                        "get-saves"
                        "get-tags"
                        "get-externals"
                    ]
            }
            {
                Heading = "Settings"
                CommandNames =
                    [
                        "enable-assign"
                        "enable-promotion"
                        "enable-commit"
                        "enable-checkpoints"
                        "enable-save"
                        "enable-tag"
                        "enable-external"
                        "enable-auto-rebase"
                        "set-promotion-mode"
                        "set-name"
                        "update-parent-branch"
                    ]
            }
            { Heading = "Lifecycle"; CommandNames = [ "delete" ] }
        ]

    let private ownerHelpSections =
        [
            { Heading = "Create and inspect"; CommandNames = [ "create"; "get" ] }
            { Heading = "Settings"; CommandNames = [ "set-name"; "set-type"; "set-search-visibility"; "set-description" ] }
            { Heading = "Lifecycle"; CommandNames = [ "delete"; "undelete" ] }
        ]

    let private organizationHelpSections =
        [
            { Heading = "Create and inspect"; CommandNames = [ "create"; "get" ] }
            { Heading = "Settings"; CommandNames = [ "set-name"; "set-type"; "set-search-visibility"; "set-description" ] }
            { Heading = "Lifecycle"; CommandNames = [ "delete"; "undelete" ] }
        ]

    let private workItemHelpSections =
        [
            { Heading = "Create and update"; CommandNames = [ "create"; "show"; "description"; "set-status" ] }
            { Heading = "Link and attach"; CommandNames = [ "link"; "attachments"; "links" ] }
        ]

    let internal groupedHelpSectionsByCommandName =
        let lookup = Dictionary<string, HelpSection list>(StringComparer.InvariantCultureIgnoreCase)
        lookup["repository"] <- repositoryHelpSections
        lookup["repo"] <- repositoryHelpSections
        lookup["library"] <- libraryHelpSections
        lookup["branch"] <- branchHelpSections
        lookup["br"] <- branchHelpSections
        lookup["owner"] <- ownerHelpSections
        lookup["organization"] <- organizationHelpSections
        lookup["org"] <- organizationHelpSections
        lookup["workitem"] <- workItemHelpSections
        lookup["work"] <- workItemHelpSections
        lookup["work-item"] <- workItemHelpSections
        lookup["wi"] <- workItemHelpSections
        lookup

    /// Formats display name values into the text shown in Spectre.Console tables or command output.
    let private formatDisplayName (command: Command) =
        let aliases =
            command.Aliases
            |> Seq.filter (fun alias -> not <| alias.Equals(command.Name, StringComparison.InvariantCultureIgnoreCase))
            |> Seq.distinctBy (fun alias -> alias.ToLowerInvariant())
            |> Seq.toArray

        if aliases.Length = 0 then
            command.Name
        else
            let aliasText = String.Join(", ", aliases)
            $"{command.Name} ({aliasText})"

    /// Reads grouped commands from ParseResult, local configuration, or Grace ids.
    let private getGroupedCommands (command: Command) (sections: HelpSection list) =
        let lookup = Dictionary<string, Command>(StringComparer.InvariantCultureIgnoreCase)

        command.Subcommands
        |> Seq.cast<Command>
        |> Seq.iter (fun command -> lookup[command.Name] <- command)

        let mappedNames = HashSet<string>(StringComparer.InvariantCultureIgnoreCase)

        let sections =
            sections
            |> List.choose (fun section ->
                let commands =
                    section.CommandNames
                    |> List.choose (fun name ->
                        match lookup.TryGetValue(name) with
                        | true, command ->
                            mappedNames.Add(command.Name) |> ignore
                            Some command
                        | _ -> None)

                if commands.IsEmpty then None else Some(section.Heading, commands))

        let unmapped =
            command.Subcommands
            |> Seq.cast<Command>
            |> Seq.filter (fun command -> not <| mappedNames.Contains(command.Name))
            |> Seq.sortBy (fun command -> command.Name)
            |> Seq.toList

        sections, unmapped

    /// Builds command objects or parameters for execution.
    let private buildGroupedCommandLines (command: Command) (sections: HelpSection list) (indent: string) =
        let sections, unmapped = getGroupedCommands command sections
        let allCommands = (sections |> List.collect snd) @ unmapped

        let maxNameWidth =
            allCommands
            |> Seq.map formatDisplayName
            |> Seq.fold (fun current name -> max current name.Length) 0

        let lines = ResizeArray<string>()
        lines.Add($"{indent}Commands:")
        lines.Add(String.Empty)

        /// Writes section data through the CLI output contract.
        let writeSection heading commands =
            lines.Add($"{indent}  {heading}:")

            for command in commands do
                let name = formatDisplayName command
                let description = command.Description

                if String.IsNullOrWhiteSpace(description) then
                    lines.Add($"{indent}    {name}")
                else
                    lines.Add($"{indent}    {name.PadRight(maxNameWidth)}  {description}")

            lines.Add(String.Empty)

        for (heading, commands) in sections do
            writeSection heading commands

        if not unmapped.IsEmpty then
            writeSection "Other" unmapped

        lines.ToArray()

    /// Defines root parser strip ansi behavior for Grace CLI startup and help output.
    let private stripAnsi (text: string) =
        if String.IsNullOrEmpty(text) then
            text
        else
            let withoutCsi = Regex.Replace(text, "\x1B\\[[0-9;?]*[A-Za-z]", String.Empty)
            Regex.Replace(withoutCsi, "\x1B\\][^\x07]*\x07", String.Empty)

    /// Defines root parser rewrite help commands behavior for Grace CLI startup and help output.
    let private rewriteHelpCommands (helpText: string) (command: Command) (sections: HelpSection list) =
        if command.Subcommands.Count = 0 then
            helpText
        else
            let normalizedHelpText = helpText.Replace("\r\n", "\n")
            let lines = normalizedHelpText.Split('\n')

            let commandHeaderIndex =
                lines
                |> Array.tryFindIndex (fun line ->
                    let cleanedLine = stripAnsi line

                    cleanedLine.Trim().Equals("Commands:", StringComparison.Ordinal))

            match commandHeaderIndex with
            | None -> helpText
            | Some startIndex ->
                let mutable endIndex = lines.Length
                let mutable i = startIndex + 1

                while i < lines.Length && endIndex = lines.Length do
                    let line = stripAnsi lines[i]

                    if (not <| String.IsNullOrWhiteSpace(line)) && not (line.StartsWith(" ")) then
                        endIndex <- i
                    else
                        i <- i + 1

                let before = if startIndex > 0 then lines[0 .. startIndex - 1] else Array.empty

                let after = if endIndex < lines.Length then lines[endIndex..] else Array.empty

                let headerLine = stripAnsi lines[startIndex]

                let indentLength = headerLine.IndexOf("Commands:", StringComparison.Ordinal)

                let indent = if indentLength > 0 then headerLine.Substring(0, indentLength) else String.Empty

                let grouped = buildGroupedCommandLines command sections indent

                String.Join(Environment.NewLine, Array.concat [ before; grouped; after ])

    /// Defines root parser find target help command result behavior for Grace CLI startup and help output.
    let private findTargetHelpCommandResult (commandResult: CommandResult) =
        let mutable current = commandResult
        let mutable searching = true

        while searching do
            match current.Children.OfType<CommandResult>() |> Seq.tryLast with
            | Some childResult -> current <- childResult
            | None -> searching <- false

        current

    /// Builds the `alias` command, which lists Grace's built-in command aliases.
    let private buildAliasCommand () =
        let Alias = Command("alias", "Display aliases for Grace commands.")
        let ListAliases = Command("list", "Display aliases for Grace commands.")
        ListAliases.SetAction(fun parseResult -> renderAliases parseResult)
        Alias.Subcommands.Add(ListAliases)
        Alias

    /// Explains why `grace update` and `grace update --check` can't run in the build with the given informational version.
    ///
    /// Directory.Build.props writes the build kind into the version: `0.2.0-dev.local` is a developer build,
    /// `0.2.0-ci.1234+abcdef1` is a CI build, and a release build has no suffix before the `+`.
    let internal describeUpdateUnavailable (informationalVersion: string) =
        let buildKind =
            match (informationalVersion.Split('+')[0]).Split('-', 2) with
            | [| _; suffix |] -> suffix.Split('.')[0]
            | _ -> String.Empty

        let nothingHappened = "Grace didn't check for updates, and this installation was not changed."

        match buildKind with
        | "dev" -> $"Grace can't update a developer build. This copy of Grace ({informationalVersion}) is not a release. {nothingHappened}"
        | "ci" -> $"Grace can't update a CI build. This copy of Grace ({informationalVersion}) is not a release. {nothingHappened}"
        | _ -> $"Grace can't update itself in this release. {nothingHappened}"

    /// Reports that Grace can't upgrade its own installation yet, and returns the failure exit code. It doesn't start a
    /// package manager, look for a newer version, or change anything.
    let private renderUpdateUnavailable (parseResult: ParseResult) =
        // Read this assembly's version, because the entry assembly is the test runner when tests call Grace in-process.
        let buildInfo = BuildInfo.fromAssembly (System.Reflection.Assembly.GetExecutingAssembly())
        let error = GraceError.Create (describeUpdateUnavailable buildInfo.InformationalVersion) (getCorrelationId parseResult)
        let result: GraceResult<string> = Error error
        renderOutput parseResult result

    /// Builds the `update` command, which always fails, with or without `--check`, until Grace can upgrade its own installation.
    let private buildUpdateCommand () =
        let updateCommand = Command("update", "Update the Grace CLI. Not available in this release.")

        updateCommand.Options.Add(
            new Option<bool>(
                OptionName.Check,
                Required = false,
                Description = "Check for a newer Grace CLI without installing it. Not available in this release."
            )
        )

        updateCommand.SetAction(fun parseResult -> renderUpdateUnavailable parseResult)
        updateCommand

    /// Every top-level command's name and aliases, in help order, paired with the function that builds its subtree.
    ///
    /// Reading a command's `Build` value initializes that command's whole source file, so startup builds only the entry
    /// the user asked for. A CLI test checks each entry against its command's declared name and aliases.
    let topLevelCommands: (string array * (unit -> Command)) array =
        [|
            [| "connect" |], (fun () -> Connect.Build)
            [| "watch"; "w" |], (fun () -> Watch.Build)
            [| "branch"; "br" |], (fun () -> Branch.Build)
            [| "directory-version"; "dv"; "ver" |], (fun () -> DirectoryVersion.Build)
            [| "diff" |], (fun () -> Diff.Build)
            [| "repository"; "repo" |], (fun () -> Repository.Build)
            [| "library" |], (fun () -> LibraryCommand.Build)
            [| "organization"; "org" |], (fun () -> Organization.Build)
            [| "owner" |], (fun () -> Owner.Build)
            [| "config" |], (fun () -> Config.Build)
            [| "history" |], (fun () -> History.Build)
            [| "authenticate"; "authn" |], (fun () -> Auth.Build)
            [| "maintenance"; "maint" |], (fun () -> Maintenance.Build)
            [| "doctor" |], (fun () -> Doctor.Build)
            [| "workitem"; "work"; "work-item"; "wi" |], (fun () -> WorkItemCommand.Build)
            [| "review" |], (fun () -> ReviewCommand.Build)
            [| "candidate" |], (fun () -> CandidateCommand.Build)
            [| "queue" |], (fun () -> QueueCommand.Build)
            [| "webhook" |], (fun () -> WebhookCommand.Build)
            [| "approval" |], (fun () -> ApprovalCommand.Build)
            [| "promotion-set"; "prset" |], (fun () -> PromotionSetCommand.Build)
            [| "validation-set" |], (fun () -> ValidationCommand.BuildValidationSet)
            [| "validation-result" |], (fun () -> ValidationCommand.BuildValidationResult)
            [| "agent" |], (fun () -> AgentCommand.Build)
            [| "admin" |], (fun () -> Admin.Build)
            [| "authorize"; "authz" |], (fun () -> Access.Build)
            [| "alias" |], buildAliasCommand
            [| "update" |], buildUpdateCommand
        |]

    /// Creates the root command with Grace's global options and the given top-level commands.
    let private createRootCommand (subcommands: Command seq) =
        let rootCommand = new RootCommand("Grace Version Control System")

        // Turning this off means getting much more flexible in our input handling, and that's not happening for a while.
        rootCommand.TreatUnmatchedTokensAsErrors <- true

        // Create global options - these appear on every command in the system.
        rootCommand.Options.Add(Options.correlationId)
        rootCommand.Options.Add(Options.source)
        rootCommand.Options.Add(Options.output)
        rootCommand.Options.Add(Options.schema)
        rootCommand.Options.Add(Options.examples)
        rootCommand.Options.Add(Options.select)

        for subcommand in subcommands do
            rootCommand.Subcommands.Add(subcommand)

        rootCommand

    /// Finds the argument that Grace reads as the top-level command or alias. Text after a standalone `--` is never a command.
    let private tryFindTopLevelCommandIndex (args: string array) (isCaseInsensitive: bool) =
        let comparison =
            if isCaseInsensitive then
                StringComparison.InvariantCultureIgnoreCase
            else
                StringComparison.InvariantCulture

        /// Skips options and their values until the first ordinary argument.
        let rec loop index =
            if index >= args.Length || args[index] = ArgumentText.Separator then
                None
            elif args[index].StartsWith("-", StringComparison.Ordinal) then
                loop (
                    if ArgumentText.isOptionWithValue comparison args[index] then
                        index + 2
                    else
                        index + 1
                )
            else
                Some index

        loop 0

    /// Replaces a built-in alias, such as `commit`, with the command it stands for.
    let private expandAlias (args: string array) (isCaseInsensitive: bool) =
        match tryFindTopLevelCommandIndex args isCaseInsensitive with
        | Some index ->
            let token = if isCaseInsensitive then args[index].ToLowerInvariant() else args[index]

            match aliases.TryGetValue(token) with
            | true, commandPath -> Array.concat [ args[.. index - 1]; Seq.toArray commandPath; args[index + 1 ..] ]
            | _ -> args
        | None -> args

    /// Replaces option names typed in another case with the spelling Grace declares, and leaves every other argument exactly
    /// as typed. When names are case-sensitive, only `--OUTPUT=value` changes. Expects arguments after alias expansion.
    ///
    /// The declared names come from the root and from each command on the way to the selected one, so a value that names
    /// some other command's option is left alone. So is a value that is exactly one of these names, such as the message in
    /// `-m --Output`. With text attached, as in `-m --Output=Json`, it is still read as that option.
    /// Commands are built only when a name typed with an uppercase letter isn't a root option or follows another option, so
    /// ordinary input doesn't delay the start bar.
    let internal normalizeOptionNameCase (args: string array) (isCaseInsensitive: bool) =
        if isCaseInsensitive then
            let rootOptions = lazy (createRootCommand [] |> fun root -> List.ofSeq root.Options)

            let scopes =
                lazy
                    (tryFindTopLevelCommandIndex args true
                     |> Option.bind (fun index ->
                         topLevelCommands
                         |> Array.tryFind (fun (names, _) -> names |> Array.contains args[index]))
                     |> Option.map (fun (_, build) -> optionScopes true (createRootCommand [ build () ]) args)
                     |> Option.defaultWith (fun () -> [ 0, rootOptions.Value ]))

            /// Lists the options' names and aliases.
            let namesOf (options: Option list) =
                options
                |> Seq.collect (fun option -> Seq.append [ option.Name ] option.Aliases)
                |> Seq.toArray

            let rootNames = lazy (namesOf rootOptions.Value)

            let commandNames = lazy (scopes.Value |> List.head |> snd |> namesOf)

            /// Finds the declared spelling of a name in one list, preferring an exact match.
            let tryFind (name: string) (names: string array) =
                if names |> Array.contains name then
                    Some name
                else
                    names
                    |> Array.tryFind (fun declared -> declared.Equals(name, StringComparison.OrdinalIgnoreCase))

            args
            |> ArgumentText.normalizeOptionNames (fun name ->
                tryFind name rootNames.Value
                |> Option.orElseWith (fun () -> tryFind name commandNames.Value))
            |> Array.mapi (fun index normalized ->
                let typed = args[index]

                // The first two checks avoid building the command for ordinary input.
                if
                    normalized <> typed
                    && index > 0
                    && args[index - 1].StartsWith("-", StringComparison.Ordinal)
                    && tryFindValueOwner true scopes.Value args index |> Option.isSome
                then
                    typed
                else
                    normalized)
        else
            let outputEqualsPrefix = $"{OptionName.Output}="

            args
            |> ArgumentText.mapBeforeSeparator (fun arg ->
                if arg.StartsWith(outputEqualsPrefix, StringComparison.OrdinalIgnoreCase) then
                    outputEqualsPrefix + arg.Substring(outputEqualsPrefix.Length)
                else
                    arg)

    /// The full command tree (every top-level command), as root help, suggestions, and tests see it. Wrapped in `lazy`
    /// so reading other values in this file at startup doesn't build every command.
    let fullRootCommand = lazy (createRootCommand [ for (_, build) in topLevelCommands -> build () ])

    /// Builds the root command for one invocation. When `topLevelToken` exactly names a top-level command or alias (the
    /// same ordinal match System.CommandLine uses), only that command's subtree is built; otherwise (root help, no
    /// command, typos, other casing) the full tree is used so help and suggestions still see every command.
    let buildRootCommand (topLevelToken: string option) =
        let selected =
            topLevelToken
            |> Option.bind (fun token ->
                topLevelCommands
                |> Array.tryFind (fun (names, _) ->
                    names
                    |> Array.exists (fun name -> String.Equals(name, token, StringComparison.Ordinal))))

        match selected with
        | Some(_, build) -> createRootCommand [ build () ]
        | None -> fullRootCommand.Value

    /// The start bar Grace draws before a command runs.
    type StartBanner =
        /// No start bar: machine-readable or quiet output, help, introspection, or a command that draws none.
        | NoStartBanner
        /// The plain rule drawn for Normal output.
        | PlainStartBanner
        /// The rule showing the start time, drawn for Verbose output.
        | VerboseStartBanner

    /// Predicts from the arguments alone the start bar `main` draws after parsing, so it can be drawn before the command
    /// tree is built and the user sees Grace respond right away. Expects arguments after alias expansion and output-value
    /// canonicalization.
    ///
    /// A wrong "no early bar" is harmless, because `main` still draws the bar after parsing; a wrong early bar would put
    /// a rule in front of JSON on stdout. So any option form this can't read exactly (other casing, `:` or attached
    /// values, bundled short options, response files, a repeated `--output`) predicts no early bar.
    let internal startBannerFromArgs (args: string array) (configurationExists: unit -> bool) =
        let tokens =
            if isNull args then
                Array.empty
            else
                args
                |> Array.takeWhile (fun token -> not (token.Equals("--", StringComparison.Ordinal)))

        // Every output value supplied, in any form System.CommandLine accepts. Anything starting with `--output` or `-o`
        // counts, so an unreadable form never looks like Normal output.
        let outputValues =
            tokens
            |> Array.indexed
            |> Array.choose (fun (index, token) ->
                if
                    token.Equals(OptionName.Output, StringComparison.OrdinalIgnoreCase)
                    || token.Equals("-o", StringComparison.OrdinalIgnoreCase)
                then
                    Some(if index + 1 < tokens.Length then tokens[index + 1] else String.Empty)
                elif token.StartsWith(OptionName.Output, StringComparison.OrdinalIgnoreCase) then
                    Some(ArgumentText.attachedValue OptionName.Output.Length token)
                elif
                    token.StartsWith("-o", StringComparison.OrdinalIgnoreCase)
                    && not (token.StartsWith("--", StringComparison.Ordinal))
                then
                    Some(ArgumentText.attachedValue "-o".Length token)
                elif
                    token.StartsWith("-", StringComparison.Ordinal)
                    && not (token.StartsWith("--", StringComparison.Ordinal))
                    && token.Substring(1).Contains("o", StringComparison.OrdinalIgnoreCase)
                then
                    // A bundle of short options such as `-do Json` may include -o; its value can't be read here.
                    Some String.Empty
                else
                    None)

        let drawsNoBars =
            tokens
            |> Array.exists (fun token ->
                helpOptions
                |> Array.exists (fun helpOption -> helpOption.Equals(token, StringComparison.OrdinalIgnoreCase))
                || token.StartsWith(OptionName.Schema, StringComparison.OrdinalIgnoreCase)
                || token.StartsWith(OptionName.Examples, StringComparison.OrdinalIgnoreCase)
                || token.StartsWith(OptionName.Select, StringComparison.OrdinalIgnoreCase)
                // A response file (`@file`) can supply any option, including --output Json.
                || token.StartsWith("@", StringComparison.Ordinal))

        let isRecognizedCommand =
            match tryGetTopLevelCommandFromArgs args false with
            | Some token when
                not (token.Equals("doctor", StringComparison.Ordinal))
                && not (token.Equals("update", StringComparison.Ordinal))
                ->
                topLevelCommands
                |> Array.exists (fun (names, _) -> names |> Array.exists (fun name -> name.Equals(token, StringComparison.Ordinal)))
            | _ -> false

        if not isRecognizedCommand || drawsNoBars then
            NoStartBanner
        else
            // System.CommandLine rejects a repeated --output, so only zero or one exactly-canonical value draws early.
            match outputValues with
            | [||]
            | [| "Normal" |] -> if configurationExists () then PlainStartBanner else NoStartBanner
            | [| "Verbose" |] -> if configurationExists () then VerboseStartBanner else NoStartBanner
            | _ -> NoStartBanner

    /// Draws the start bar for the given banner kind.
    let private writeStartBanner (banner: StartBanner) (startTime: Instant) =
        match banner with
        | NoStartBanner -> ()
        | PlainStartBanner -> AnsiConsole.Write(new Rule())
        | VerboseStartBanner -> AnsiConsole.Write((new Rule($"[{Colors.Important}]Started: {formatInstantExtended startTime}.[/]")).RightJustified())

    ///// Converts tokens to the exact casing defined in their options, enabling case-insensitive parsing on Windows.
    //let caseInsensitiveMiddleware (rootCommand: Command, isCaseInsensitive) =
    //    if isCaseInsensitive then
    //        let parseResult = rootCommand.Parse()
    //        let commandOptions = rootCommand.Options

    //        // Collect all of the aliases for all of the options.
    //        let allAliases = commandOptions |> Seq.collect (fun option -> option.Aliases)

    //        /// Finds tokens that are either aliases for options, or pre-defined valid values for an option (i.e. completions), and converts them to the exact case found in the option definitions.
    //        let getCorrectTokenCase (tokens: string array) =
    //            /// The case-corrected list of tokens.
    //            let newTokens = List<string>(tokens.Length)

    //            // Loop through every token.
    //            for i = 0 to (tokens.Length - 1) do
    //                let token = tokens[i]
    //                // First, check if this is an alias for an option.
    //                match
    //                    allAliases
    //                    |> Seq.tryFind (fun alias -> alias.Equals(token, StringComparison.InvariantCultureIgnoreCase))
    //                with
    //                | Some alias ->
    //                    // We found an alias, so we'll use the alias from the option definition to get the case exactly right.
    //                    newTokens.Add(alias)
    //                | None ->
    //                    // This is either a value, or just an invalid option we didn't find.
    //                    // If it's a known value (i.e. completion) for an option, we want to use the completion value defined in the option to get the case right.
    //                    // If we don't recognize it, we'll just leave it as-is.
    //                    if i > 0 then
    //                        // Check if the previous token is an option. If it is, there's a chance it has completions.
    //                        let previousToken = tokens[i - 1]

    //                        match
    //                            commandOptions
    //                            |> Seq.tryFind (fun option -> option.Aliases.Contains(previousToken, StringComparer.InvariantCultureIgnoreCase))
    //                        with
    //                        | Some option ->
    //                            // We found an option for the previous token, so we'll check if it has completions.
    //                            let dlk = Completions.CompletionContext.Empty

    //                            let completions =
    //                                option.GetCompletions(parseResult.GetCompletionContext())
    //                                |> Seq.map (fun completion -> completion.InsertText)
    //                                |> Seq.toArray

    //                            // If we have completions, and this token is one of them, we'll use the actual completion value to get the case right.
    //                            if completions.Length > 0 then
    //                                newTokens.Add(
    //                                    completions.FirstOrDefault(
    //                                        (fun completion -> token.Equals(completion, StringComparison.InvariantCultureIgnoreCase)),
    //                                        token
    //                                    )
    //                                )
    //                            else
    //                                // There are no completions, so we'll just use the current token as-is.
    //                                newTokens.Add(token)
    //                        | None ->
    //                            // We didn't find an option for the previous token, so we'll just use the current token as-is.
    //                            newTokens.Add(token)
    //                    else
    //                        // This is the first token, so we'll just use it as-is. If this were a valid option, we would have matched it and returned `Some alias`.
    //                        newTokens.Add(token)

    //            newTokens.ToArray()

    //        // Get the text from all tokens on the command-line into an array.
    //        let tokens = parseResult.Tokens.Select(fun token -> token.Value).ToArray()

    //        // Convert the tokens to the correct case.
    //        let newTokens =
    //            match tokens.Count with
    //            | 0 ->
    //                // There are no tokens, so we'll just return an empty array.
    //                Array.empty<string>
    //            | 1 ->
    //                // This could be a command like `grace branch`, which is a valid request for help. I'll convert the token to lower-case to match Grace's command structure.
    //                [| tokens[0].ToLowerInvariant() |]
    //            | _ ->
    //                // We've already converted aliases to their noun-verb form, so we know the first two tokens should be converted to lower-case to match Grace's command structure.
    //                // The rest of the tokens are either options or values, and will be converted to their exact casing based on the option definitions.

    //                // In case someone typed `grace --some-option blah`, which is invalid, I want to leave it alone.
    //                if tokens[0].StartsWith("-") then
    //                    tokens
    //                else
    //                    // Convert the first two tokens to lower-case.
    //                    //Array.append [| tokens[0].ToLowerInvariant(); tokens[1].ToLowerInvariant() |] (getCorrectTokenCase tokens[2..])
    //                    Array.append [| tokens[0].ToLowerInvariant() |] (getCorrectTokenCase tokens[1..])

    //        // Replace the old ParseResult with one based on the updated tokens with exact casing.
    //        rootCommand.Parse(newTokens)
    //    else
    //        rootCommand.Parse()

    /// Checks if the command is a `grace watch` command.
    let isGraceWatch (parseResult: ParseResult) = if (parseResult.CommandResult.Command.Name = "watch") then true else false

    /// Checks if the command is a `grace doctor` command.
    let isGraceDoctor (parseResult: ParseResult) =
        if isNull parseResult then
            false
        else
            Seq.append [ parseResult.CommandResult.Command ] (parseResult.CommandResult.Command.Parents.OfType<Command>())
            |> Seq.exists (fun command -> command.Name.Equals("doctor", StringComparison.OrdinalIgnoreCase))

    /// Checks if the parse selected the root `--version` action, which reports the running build without repository configuration.
    let isVersionRequest (parseResult: ParseResult) =
        not (isNull parseResult)
        && not (isNull parseResult.Action)
        && parseResult.RootCommandResult.Command.Options
           |> Seq.exists (fun option ->
               option :? VersionOption
               && obj.ReferenceEquals(option.Action, parseResult.Action))

    /// Checks if the command is the top-level `grace update`, which runs without repository configuration. Other commands
    /// named `update`, such as `grace webhook update`, don't match.
    let isGraceUpdate (parseResult: ParseResult) = (commandIdentityFromCommandResult parseResult.CommandResult).CommandId = "update"

    /// Checks if the command is a foreground `grace watch` command.
    let isGraceWatchForeground (parseResult: ParseResult) =
        (parseResult |> isGraceWatch)
        && not (Command.Watch.isCheckRequested parseResult)

    /// Check the canonical command before loading configuration. Some Diff commands create a Save.
    /// `grace config write` is not listed, because it checks the directory that --directory names instead of the current one.
    let private changesWorkingDirectory (parseResult: ParseResult) =
        let identity = commandIdentityFromCommandResult parseResult.CommandResult

        match identity.CommandId with
        | "watch" -> isGraceWatchForeground parseResult
        | "diff.directoryid" -> Command.Diff.directoryIdUsesWorkingTree parseResult
        | "diff.sha" -> Command.Diff.shaUsesWorkingTree parseResult
        | "owner.create"
        | "organization.create"
        | "repository.create"
        | "branch.create" -> not (getValueByName<bool> parseResult OptionName.DoNotSwitch)
        | "connect"
        | "owner.set-name"
        | "repository.init"
        | "branch.switch"
        | "branch.rebase"
        | "branch.assign"
        | "branch.promote"
        | "branch.commit"
        | "branch.checkpoint"
        | "branch.save"
        | "branch.tag"
        | "branch.create-external"
        | "diff.promotion"
        | "diff.commit"
        | "diff.checkpoint"
        | "diff.save"
        | "diff.tag"
        | "maintenance.update-index"
        | "maintenance.clear-journal"
        | "library.rename"
        | "library.sync.enable"
        | "library.sync.run"
        | "library.sync.pause"
        | "library.sync.resume" -> true
        | _ -> false

    /// Checks if this is `grace config write --overwrite` in a directory whose configuration can't be read.
    /// The command refuses to overwrite that file and says why, so it must run without the configuration being loaded first.
    let private isConfigOverwriteOfUnreadableConfiguration (parseResult: ParseResult) =
        let identity = commandIdentityFromCommandResult parseResult.CommandResult

        identity.CommandId = "config.write"
        && parseResult.Errors.Count = 0
        && getValueByName<bool> parseResult OptionName.Overwrite
        && (match tryInspectCurrentDirectoryConfiguration () with
            | Error(ConfigurationFileMalformed _) -> true
            | _ -> false)

    /// Canonicalizes documented output values before parser validation on platforms with case-insensitive CLI policy. The short
    /// name is only `-o`, as in the parser, so `-O=json` stays as typed when it is a message.
    let internal normalizeOutputArguments (args: string array) (isCaseInsensitive: bool) =
        let normalizedArgs = args |> Array.copy

        if isCaseInsensitive then
            let canonicalOutputFormats = OutputFormat.Names |> Seq.toArray

            /// Maps a recognized output spelling to the canonical value advertised by CLI help.
            let tryCanonicalOutputFormat value =
                canonicalOutputFormats
                |> Array.tryFind (fun canonical -> canonical.Equals(value, StringComparison.OrdinalIgnoreCase))

            /// Walks option tokens until the end-of-options marker while preserving unrelated arguments.
            let rec normalize index =
                if index < normalizedArgs.Length && normalizedArgs[index] <> "--" then
                    let token = normalizedArgs[index]
                    let equalsIndex = token.IndexOf('=')

                    if equalsIndex > 0 then
                        let optionName = token.Substring(0, equalsIndex)

                        if
                            optionName.Equals(OptionName.Output, StringComparison.OrdinalIgnoreCase)
                            || optionName.Equals("-o", StringComparison.Ordinal)
                        then
                            let suppliedValue = token.Substring(equalsIndex + 1)

                            match tryCanonicalOutputFormat suppliedValue with
                            | Some canonical -> normalizedArgs[index] <- $"{optionName}={canonical}"
                            | None -> ()

                        normalize (index + 1)
                    elif
                        token.Equals(OptionName.Output, StringComparison.OrdinalIgnoreCase)
                        || token.Equals("-o", StringComparison.Ordinal)
                    then
                        if index + 1 < normalizedArgs.Length then
                            let nextToken = normalizedArgs[index + 1]

                            if nextToken.StartsWith("-", StringComparison.Ordinal) then
                                normalize (index + 1)
                            else
                                match tryCanonicalOutputFormat nextToken with
                                | Some canonical -> normalizedArgs[index + 1] <- canonical
                                | None -> ()

                                normalize (index + 2)
                        else
                            normalize (index + 1)
                    else
                        normalize (index + 1)

            normalize 0

        normalizedArgs

    /// Corrects the case of output values and expands a built-in alias.
    let private prepareArguments (args: string array) (isCaseInsensitive: bool) =
        expandAlias (normalizeOutputArguments args isCaseInsensitive) isCaseInsensitive

    /// Prepares typed arguments for parsing and history. It corrects the case of output values, expands a built-in alias, and
    /// corrects the case of option names.
    let internal normalizeArguments (args: string array) (isCaseInsensitive: bool) =
        normalizeOptionNameCase (prepareArguments args isCaseInsensitive) isCaseInsensitive

    /// Models feedback section values passed between the parser and program handlers.
    type FeedbackSection(action: HelpAction) =
        inherit SynchronousCommandLineAction()

        /// Gets the help action used to render this feedback section.
        member _.HelpAction = action

        /// Runs the asynchronous feedback section action when System.CommandLine dispatches the parsed command.
        override _.Invoke(parseResult: ParseResult) =
            let result = action.Invoke(parseResult)
            AnsiConsole.WriteLine()
            AnsiConsole.WriteLine("More help and feedback:")

            AnsiConsole.WriteLine(
                "  For more help, or to give us feedback, please join us in Discussions, or create an issue in our repo, at https://github.com/scottarbeit/grace."
            )

            result

    /// The per-user configuration read and history write that surround one invocation. Tests supply their own, so running
    /// the CLI in a test never touches the profile of the person running it.
    type internal InvocationHistory =
        {
            /// Reads the existing user configuration while the command runs.
            PreloadUserConfiguration: unit -> HistoryStorage.PreloadedUserConfiguration option
            /// Records the finished invocation, given the preloaded user configuration.
            RecordInvocation: HistoryStorage.PreloadedUserConfiguration option -> HistoryStorage.RecordInput -> unit
        }

    /// Tests can supply a synthetic output contract, inert handlers and history for one invocation.
    let internal runWithCommands findContract (buildCommands: string option -> RootCommand) (invocationHistory: InvocationHistory) (args: string array) =
        let startTime = getCurrentInstant ()

        // Read an existing user configuration (warming Grace's JSON serializer) on a background thread while the command runs,
        // so history recording at exit doesn't wait for it.
        let userConfigurationPreload = Task.Run<HistoryStorage.PreloadedUserConfiguration option> invocationHistory.PreloadUserConfiguration

        // Create a MemoryCache instance.
        //let memoryCacheOptions = MemoryCacheOptions(TrackStatistics = false, TrackLinkedCacheEntries = false)
        //memoryCache <- new MemoryCache(memoryCacheOptions)

        /// True if the OS is case-insensitive (i.e. Windows), false otherwise.
        let isCaseInsensitive = Environment.OSVersion.Platform = PlatformID.Win32NT
        let argvOriginal = args |> Array.copy

        let mutable argvNormalized = normalizeArguments args isCaseInsensitive

        // Draw the start bar now, before the command tree is built, when the arguments show the command will draw one.
        let earlyStartBanner = startBannerFromArgs argvNormalized configurationFileExists
        writeStartBanner earlyStartBanner startTime

        (task {
            let mutable parseResult: ParseResult = null
            let mutable returnValue: int = 0
            let mutable parseSucceeded: bool = false
            let mutable isIntrospection: bool = false
            // The arguments with response files expanded, once they have been read, and the positions of those from a file.
            let mutable argvExpanded = argvNormalized
            let mutable argvFromFiles = Set.empty

            try
                try
                    Auth.configureSdkAuth ()
                    Services.configureSdkClientIdentity ()
                    Services.resetInvocationCorrelationId ()
                    Common.resetLifecycleWarningSuppression ()

                    //let commandLineConfiguration = ParserConfiguration rootCommand

                    let argvToParse = if args.Length = 0 then [| helpOptions[0] |] else argvNormalized

                    // Build only the requested top-level command's subtree; unrecognized input gets the full tree. Reporting the
                    // version needs no commands at all.
                    let rootCommand =
                        match argvToParse with
                        | [| "--version" |] -> createRootCommand []
                        | _ -> buildCommands (tryGetTopLevelCommandFromArgs argvToParse false)

                    let parsed, expandedArgv, fromFiles =
                        if
                            argvToParse
                            |> Array.exists (fun arg -> arg.StartsWith("@", StringComparison.Ordinal))
                        then
                            // Windows ignores the case of option names in a response file, as it does for typed ones. Other
                            // platforms leave the file's names alone.
                            if isCaseInsensitive then
                                parseWithResponseFiles (fun arguments -> normalizeOptionNameCase arguments true) rootCommand (prepareArguments args true)
                            else
                                parseWithResponseFiles id rootCommand argvToParse
                        else
                            rootCommand.Parse(argvToParse), argvToParse, Set.empty

                    parseResult <- parsed
                    argvExpanded <- expandedArgv
                    argvFromFiles <- fromFiles
                    parseSucceeded <- parseResult.Errors.Count = 0

                    match introspectionRequestFromTokens expandedArgv with
                    | Some(Ok kind) ->
                        isIntrospection <- true
                        Services.parseResult <- parseResult

                        returnValue <- handleIntrospectionRequest parseResult kind

                        raise (IntrospectionExit returnValue)
                    | Some(Error message) ->
                        isIntrospection <- true
                        Services.parseResult <- parseResult
                        returnValue <- writeJsonError parseResult message
                        raise (IntrospectionExit returnValue)
                    | None ->
                        // Write the ParseResult to Services as global context for the CLI.
                        Services.parseResult <- parseResult

                        if
                            parseResult.Errors.Count > 0
                            && requestsJsonErrors fromFiles expandedArgv parseResult
                        then
                            returnValue <- writeJsonParseError parseResult
                            raise (IntrospectionExit returnValue)

                        if parseResult.Errors.Count = 0 then
                            match tryValidateSelectRequest findContract parseResult with
                            | Some error ->
                                Common.writeJsonErrorStdout error
                                returnValue <- -1
                                raise (IntrospectionExit returnValue)
                            | None -> ()

                        if not (parseResult |> isGraceDoctor) then
                            LocalStateDb.setVerbose (parseResult |> verbose)

                    use _catalog =
                        Services.beginLibraryCatalog (fun parameters ->
                            parameters.CorrelationId <- getCorrelationId parseResult
                            Services.readLibraryCatalog parameters)

                    let helpAction =
                        match parseResult.Action with
                        | :? HelpAction as action -> Some action
                        | :? FeedbackSection as feedback -> Some feedback.HelpAction
                        | _ -> None

                    // A parse error can hide a request for help, as in `--record-saves --help`, so look for the text then. Without
                    // an error the parser has already found any request, and text such as the `-h` in `-m -h` is an option's value.
                    let hasHelpToken =
                        parseResult.Errors.Count > 0
                        && ArgumentText.beforeSeparator expandedArgv |> Array.exists helpOptions.Contains

                    let isHelpRequest = helpAction.IsSome || args.Length = 0 || hasHelpToken

                    if isHelpRequest then
                        let helpCommandResult = findTargetHelpCommandResult parseResult.CommandResult
                        let helpCommand = helpCommandResult.Command

                        let isRootHelp = obj.ReferenceEquals(helpCommand, rootCommand) || helpCommand :? RootCommand

                        // A command without sections of its own keeps the default help, which lists its own subcommands.
                        let groupedHelpSections =
                            if isRootHelp then
                                Some rootHelpSections
                            elif
                                helpCommand.Name = "sync"
                                && tryGetTopLevelCommandFromArgs argvNormalized isCaseInsensitive = Some "library"
                            then
                                Some
                                    [
                                        { Heading = "Synchronize files"; CommandNames = [ "enable"; "run"; "status" ] }
                                    ]
                            else
                                match groupedHelpSectionsByCommandName.TryGetValue(helpCommand.Name) with
                                | true, sections -> Some sections
                                | _ -> None

                        if
                            isRootHelp
                            && (parseResult.Tokens.Count = 0
                                || (parseResult.Tokens.Count = 1
                                    && helpOptions.Contains(parseResult.Tokens[0].Value)))
                        then
                            // This is where we configure how help is displayed by Grace.
                            // We want to show the help text for the command, and then the feedback section at the end.
                            let graceFiglet = FigletText($"Grace")
                            graceFiglet.Justification <- Justify.Center
                            graceFiglet.Color <- Color.Green3_1
                            AnsiConsole.Write(graceFiglet)
                            let graceFiglet = FigletText($"Version Control System")
                            graceFiglet.Justification <- Justify.Center
                            graceFiglet.Color <- Color.DarkOrange
                            AnsiConsole.Write(graceFiglet)
                            AnsiConsole.WriteLine()

                            for i in 0 .. rootCommand.Options.Count - 1 do
                                match rootCommand.Options[i] with
                                | :? HelpOption as defaultHelpOption ->
                                    // The root command can be reused in one process; wrap the default help action only once.
                                    match defaultHelpOption.Action with
                                    | :? HelpAction as defaultHelpAction -> defaultHelpOption.Action <- FeedbackSection(defaultHelpAction)
                                    | _ -> ()
                                | _ -> ()

                        //helpAction.Builder.CustomizeLayout(fun layoutContext ->
                        //    HelpBuilder.Default
                        //        .GetLayout()
                        //        .Where(fun section ->
                        //            not
                        //            <| section.Method.Name.Contains("Synopsis", StringComparison.InvariantCultureIgnoreCase))
                        //        .Append(feedbackSection))

                        // We're passing a new List<Option> here, because we're going to be adding to it recursively in gatherAllOptions.
                        let allOptions = gatherAllOptions helpCommand (List<Option>())

                        // This section sets the display of the default value for these options in all commands in Grace CLI.
                        // Without setting the display values here, by default, we'd get something like
                        //   "[default: thing-we-said-in-the-Option-definition] [default:e4def31b-4547-4f6b-9324-56eba666b4b2]"
                        //   i.e. whatever the generated Guid value on create might be.
                        let optionsToUpdate =
                            {
                                OptionAlias = OptionName.CorrelationId
                                CurrentDisplay = "new NanoId"
                                CreateDisplay = "new NanoId"
                                CreateParentCommand = String.Empty
                            }
                            :: Common.hierarchyIdentityDefaultDisplays

                        let isCreate = helpCommand.Name.Equals("create", StringComparison.OrdinalIgnoreCase)

                        let parentCommands = helpCommand.Parents.OfType<Command>()

                        let defaultsByAlias =
                            optionsToUpdate
                            |> Seq.map (fun optionToUpdate ->
                                let useCreateDisplay =
                                    isCreate
                                    && not <| String.IsNullOrWhiteSpace(optionToUpdate.CreateParentCommand)
                                    && parentCommands.Any(fun parent ->
                                        parent.Name.Equals(optionToUpdate.CreateParentCommand, StringComparison.OrdinalIgnoreCase))

                                let defaultValueText =
                                    if useCreateDisplay then
                                        optionToUpdate.CreateDisplay
                                    else
                                        optionToUpdate.CurrentDisplay

                                optionToUpdate.OptionAlias, defaultValueText)
                            |> dict

                        use writer = new StringWriter()
                        let originalOut = Console.Out

                        let invokeResult =
                            try
                                Console.SetOut(writer)
                                parseResult.Invoke()
                            finally
                                Console.SetOut(originalOut)

                        let helpText = writer.ToString()
                        let rewrittenHelpText = rewriteHelpDefaults helpText defaultsByAlias

                        let finalHelpText =
                            match groupedHelpSections with
                            | Some sections -> rewriteHelpCommands rewrittenHelpText helpCommand sections
                            | None -> rewrittenHelpText

                        Console.Write(finalHelpText)
                        returnValue <- invokeResult
                    else if
                        parseResult |> isGraceDoctor
                        || parseResult |> isVersionRequest
                        || parseResult |> isGraceUpdate
                    then
                        let! invokedReturnValue = invokeCommand parseResult (fun configuration -> Task.FromResult(parseResult.Invoke(configuration)))
                        returnValue <- invokedReturnValue
                    else if
                        configurationFileExists ()
                        && not (parseResult |> isConfigOverwriteOfUnreadableConfiguration)
                    then
                        match tryGetJsonConfigurationError parseResult with
                        | Some error ->
                            Common.writeJsonErrorStdout error
                            returnValue <- -1
                        | None when
                            changesWorkingDirectory parseResult
                            && (Current()).FilteredReferenceId <> Guid.Empty
                            ->
                            let! reason = WorkingDirectoryUpdate.Connect.describeFilteredRefusal (Current())

                            let error = GraceError.Create (Option.get reason) (getCorrelationId parseResult)

                            if parseResult |> json then
                                Common.writeJsonErrorStdout error
                            else
                                Console.Error.WriteLine(error.Error)

                            returnValue <- -1
                        | None ->
                            //parseResult <- caseInsensitiveMiddleware (rootCommand, parseResult, isCaseInsensitive)

                            if (parseResult |> json) && (parseResult |> isGraceWatchForeground) then
                                let error =
                                    GraceError.Create
                                        "watch is a continuous foreground workflow; JSON mode requires a cancellation-aware automation host in this release."
                                        (getCorrelationId parseResult)

                                Common.writeJsonErrorStdout error
                                returnValue <- -1
                            else
                                // Draw the start bar here unless it was already drawn before the command tree was built.
                                if
                                    earlyStartBanner = NoStartBanner
                                    && (parseResult |> hasOutput)
                                    && not (parseResult |> json)
                                then
                                    writeStartBanner (if parseResult |> verbose then VerboseStartBanner else PlainStartBanner) startTime

                                // If this instance isn't foreground `grace watch`, we want to check if `grace watch` is running by trying to read the IPC file.
                                if not <| (parseResult |> isGraceWatchForeground) then
                                    let! graceWatchStatus = getGraceWatchStatus ()

                                    match graceWatchStatus with
                                    | Some status -> Configuration.updateConfiguration { GraceWatchStatus = status }
                                    | None -> ()

                                // Now we can invoke the command!
                                let! invokedReturnValue = invokeCommand parseResult (fun configuration -> parseResult.InvokeAsync(configuration))
                                returnValue <- invokedReturnValue

                                // Stuff to do after the command has been invoked:

                                // If this instance is foreground `grace watch`, we'll actually delete the IPC file in the finally clause below, but
                                //   we'll write the "we deleted the file" message to the console here, so it comes before the last Rule() is written.
                                if parseResult |> isGraceWatchForeground then
                                    logToAnsiConsole Colors.Important (getLocalizedString StringResourceName.InterprocessFileDeleted)

                                // If we're writing output, or already drew the start bar, write the final Rule() to the console.
                                if
                                    earlyStartBanner <> NoStartBanner
                                    || ((parseResult |> hasOutput) && not (parseResult |> json))
                                then
                                    let finishTime = getCurrentInstant ()

                                    let elapsed = (finishTime - startTime).Plus(Duration.FromMilliseconds(110.0)) // Adding 110ms for .NET Runtime startup time.

                                    if parseResult |> verbose then
                                        AnsiConsole.Write(
                                            (new Rule(
                                                $"[{Colors.Important}]Elapsed: {elapsed.TotalSeconds:F3}s. Exit code: {returnValue}. Finished: {formatInstantExtended finishTime}[/]"
                                            ))
                                                .RightJustified()
                                        )
                                    else
                                        AnsiConsole.Write(
                                            (new Rule($"[{Colors.Important}]Elapsed: {elapsed.TotalSeconds:F3}s. Exit code: {returnValue}.[/]"))
                                                .RightJustified()
                                        )

                                    AnsiConsole.WriteLine()
                    else
                        // No config file was loaded. Run the commands that work without one. For any other command, write an error message and exit.
                        let comparison =
                            if isCaseInsensitive then
                                StringComparison.InvariantCultureIgnoreCase
                            else
                                StringComparison.InvariantCulture

                        let allowedCommands = [ "config"; "history"; "authenticate"; "connect"; "alias"; "doctor" ]

                        let isAllowed =
                            let command = parseResult.CommandResult.Command

                            let commandLineage = Seq.append [ command ] (command.Parents.OfType<Command>())

                            let isAgentBootstrap =
                                (commandLineage |> Seq.exists (fun cmd -> cmd.Name.Equals("agent", comparison)))
                                && (commandLineage
                                    |> Seq.exists (fun cmd -> cmd.Name.Equals("bootstrap", comparison)))

                            let isSystemAuthorizationCheck =
                                (commandLineage
                                 |> Seq.exists (fun cmd -> cmd.Name.Equals("authorize", comparison)))
                                && (commandLineage |> Seq.exists (fun cmd -> cmd.Name.Equals("check", comparison)))
                                && String.Equals(getValueByName<string> parseResult OptionName.ResourceKind, "system", comparison)

                            isAgentBootstrap
                            || isSystemAuthorizationCheck
                            || (commandLineage
                                |> Seq.exists (fun cmd ->
                                    allowedCommands
                                    |> List.exists (fun allowed -> cmd.Name.Equals(allowed, comparison))))
                            || (tryGetTopLevelCommandFromArgs argvNormalized isCaseInsensitive
                                |> Option.exists (fun topLevel ->
                                    allowedCommands
                                    |> List.exists (fun allowed -> topLevel.Equals(allowed, comparison))))

                        if isAllowed then
                            let! invokedReturnValue = invokeCommand parseResult (fun configuration -> parseResult.InvokeAsync(configuration))
                            returnValue <- invokedReturnValue
                            ()
                        else
                            let message = getLocalizedString StringResourceName.GraceConfigFileNotFound

                            if parseResult |> json then
                                let error = GraceError.Create message (getCorrelationId parseResult)
                                Common.writeJsonErrorStdout error
                            else
                                AnsiConsole.Write(new Rule())
                                AnsiConsole.MarkupLine($"[{Colors.Important}]{message}[/]")

                                let finishTime = getCurrentInstant ()

                                let elapsed = (finishTime - startTime).Plus(Duration.FromMilliseconds(110.0)) // Adding 110ms for .NET Runtime startup time.

                                AnsiConsole.Write((new Rule($"[{Colors.Important}]Elapsed: {elapsed.TotalSeconds:F3}s. Exit code: -1.[/]")).RightJustified())

                            returnValue <- -1

                    return returnValue
                with
                | IntrospectionExit exitCode -> return exitCode
                | ex ->
                    returnValue <- reportException argvFromFiles argvExpanded parseResult ex
                    return returnValue
            finally
                let finishTime = getCurrentInstant ()

                let durationMs = (finishTime - startTime).TotalMilliseconds |> int64

                if not isIntrospection && not (parseResult |> isGraceDoctor) then
                    let preloadedUserConfiguration =
                        try
                            userConfigurationPreload.GetAwaiter().GetResult()
                        with _ ->
                            None

                    invocationHistory.RecordInvocation
                        preloadedUserConfiguration
                        {
                            argvOriginal = argvOriginal
                            argvNormalized = argvNormalized
                            cwd = Environment.CurrentDirectory
                            exitCode = returnValue
                            durationMs = durationMs
                            parseSucceeded = parseSucceeded
                            timestampUtc = startTime
                            source = resolveInvocationSource parseResult
                        }

                // If this was foreground grace watch, delete the inter-process communication file, then release the Watch lock.
                if not <| isNull (parseResult) && parseResult |> isGraceWatchForeground then
                    deleteGraceWatchIpcFileIfOwned ()
                    releaseGraceWatchLock ()
        })
            .Result

    /// Runs one Grace CLI invocation, using the given history for its user configuration read and history write.
    let internal runWithHistory (invocationHistory: InvocationHistory) (args: string array) =
        runWithCommands CommandOutputContract.tryFind buildRootCommand invocationHistory args

    /// This is the main entry point for Grace CLI. It uses the current user's configuration and history.
    [<EntryPoint>]
    let main args =
        runWithHistory { PreloadUserConfiguration = HistoryStorage.preloadUserConfiguration; RecordInvocation = HistoryStorage.tryRecordInvocationWith } args
