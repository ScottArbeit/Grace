namespace Grace.CLI.Command

open Grace.CLI
open Grace.CLI.Common
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Client
open Grace.Shared.Utilities
open Grace.Types.Common
open NodaTime
open Spectre.Console
open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Diagnostics
open System.IO
open System.Linq
open System.Threading.Tasks

/// Groups the history command parser, handlers, and output helpers.
module History =

    /// Defines the options parsed by the history command handlers.
    module private Options =
        let limit =
            new Option<int>(
                OptionName.Limit,
                Required = false,
                Description = "Maximum number of history entries to show.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> 50)
            )

        let repo =
            new Option<bool>(
                OptionName.Repo,
                Required = false,
                Description = "Filter to entries whose repoRoot matches the current directory.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let failed =
            new Option<bool>(
                OptionName.Failed,
                Required = false,
                Description = "Show only failed commands.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let success =
            new Option<bool>(
                OptionName.Success,
                Required = false,
                Description = "Show only successful commands.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let since =
            new Option<string>(
                OptionName.Since,
                Required = false,
                Description = "Only show entries since a duration (e.g. 10m, 24h, 7d).",
                Arity = ArgumentArity.ExactlyOne
            )

        let contains =
            new Option<string>(
                OptionName.Contains,
                Required = false,
                Description = "Substring match against the stored command line.",
                Arity = ArgumentArity.ExactlyOne
            )

        let showId =
            new Option<bool>(
                OptionName.Id,
                Required = false,
                Description = "Show the stable id column.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let runNumber = new Argument<int>("number", Description = "History number (from most recent = 1).", Arity = ArgumentArity.ZeroOrOne)

        let runId =
            new Option<Guid>(
                OptionName.Id,
                Required = false,
                Description = "Run by stable id instead of history number.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> Guid.Empty)
            )

        let yes =
            new Option<bool>(
                OptionName.Yes,
                Required = false,
                Description = "Skip confirmation prompts.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let useCurrentCwd =
            new Option<bool>(
                OptionName.UseCurrentCwd,
                Required = false,
                Description = "Run from the current working directory instead of the recorded one.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let dryRun =
            new Option<bool>(
                OptionName.DryRun,
                Required = false,
                Description = "Print the resolved command and working directory without executing.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let replace =
            new Option<string []>(
                OptionName.Replace,
                Required = false,
                Description = "Provide replacements for redacted values (name=value or argIndex=value).",
                Arity = ArgumentArity.OneOrMore
            )

    /// Coordinates warn on corrupt config behavior for this CLI command path.
    let private warnOnCorruptConfig (parseResult: ParseResult) (loadResult: UserConfiguration.UserConfigurationLoadResult) =
        if
            loadResult.WasCorrupt && not (parseResult |> json)
            && not (parseResult |> silent)
        then
            let message =
                match loadResult.ErrorMessage with
                | Some error -> error
                | None -> "User configuration is invalid; using defaults."

            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(message)}[/]")

    /// Formats duration values into the text shown in Spectre.Console tables or command output.
    let private formatDuration (durationMs: int64) = $"{(float durationMs) / 1000.0:F3}s"

    /// Coordinates abbreviate path behavior for this CLI command path.
    let private abbreviatePath (value: string) =
        if String.IsNullOrWhiteSpace(value) then String.Empty
        elif value.Length <= 40 then value
        else "..." + value.Substring(value.Length - 37)

    /// Formats repo name values into the text shown in Spectre.Console tables or command output.
    let private formatRepoName (entry: HistoryStorage.HistoryEntry) =
        match entry.repoName with
        | Some name -> name
        | None ->
            match entry.repoRoot with
            | Some root ->
                try
                    let name = DirectoryInfo(root).Name
                    if String.IsNullOrWhiteSpace(name) then String.Empty else name
                with
                | _ -> String.Empty
            | None -> String.Empty

    /// Formats repo branch values into the text shown in Spectre.Console tables or command output.
    let private formatRepoBranch (entry: HistoryStorage.HistoryEntry) =
        entry.repoBranch
        |> Option.defaultValue String.Empty

    /// Coordinates filter entries behavior for this CLI command path.
    let internal filterEntries
        (entries: HistoryStorage.HistoryEntry list)
        (limit: int)
        (filterRepo: bool)
        (filterFailed: bool)
        (filterSuccess: bool)
        (sinceDuration: Duration option)
        (containsText: string option)
        (sourceText: string option)
        =
        let normalizedContainsText =
            containsText
            |> Option.bind (fun text -> if String.IsNullOrWhiteSpace(text) then None else Some(text.Trim()))

        let normalizedSourceText =
            sourceText
            |> Option.bind (fun source -> if String.IsNullOrWhiteSpace(source) then None else Some(source.Trim()))

        let mutable filtered = entries

        if filterRepo then
            match HistoryStorage.tryFindRepoRoot Environment.CurrentDirectory with
            | Some repoRoot ->
                let comparer =
                    if runningOnWindows then
                        StringComparer.InvariantCultureIgnoreCase
                    else
                        StringComparer.InvariantCulture

                filtered <-
                    filtered
                    |> List.filter (fun entry ->
                        match entry.repoRoot with
                        | Some entryRoot -> comparer.Equals(entryRoot, repoRoot)
                        | None -> false)
            | None -> filtered <- List.empty

        match sinceDuration with
        | Some duration ->
            let cutoff = getCurrentInstant().Minus(duration)

            filtered <-
                filtered
                |> List.filter (fun entry -> entry.timestampUtc >= cutoff)
        | None -> ()

        match normalizedContainsText with
        | Some text ->
            filtered <-
                filtered
                |> List.filter (fun entry ->
                    entry.commandLine.IndexOf(text, StringComparison.InvariantCultureIgnoreCase)
                    >= 0)
        | None -> ()

        match normalizedSourceText with
        | Some source ->
            filtered <-
                filtered
                |> List.filter (fun entry ->
                    match entry.source with
                    | Some entrySource -> entrySource.Equals(source, StringComparison.OrdinalIgnoreCase)
                    | None -> false)
        | None -> ()

        if filterFailed && not filterSuccess then
            filtered <-
                filtered
                |> List.filter (fun entry -> entry.exitCode <> 0)
        elif filterSuccess && not filterFailed then
            filtered <-
                filtered
                |> List.filter (fun entry -> entry.exitCode = 0)

        let ordered =
            filtered
            |> List.sortByDescending (fun entry -> entry.timestampUtc)

        if limit > 0 then
            ordered
            |> List.truncate (min limit ordered.Length)
        else
            ordered

    /// Renders table results only when the selected output mode includes human-readable console text.
    let private renderTable (entries: HistoryStorage.HistoryEntry list) (showId: bool) =
        let table = Table(Border = TableBorder.DoubleEdge, ShowHeaders = true)

        let columns =
            if showId then
                [|
                    TableColumn($"[bold]#[/]")
                    TableColumn($"[bold]When[/]")
                    TableColumn($"[bold]Exit[/]")
                    TableColumn($"[bold]Dur[/]")
                    TableColumn($"[bold]Cwd[/]")
                    TableColumn($"[bold]Repo[/]")
                    TableColumn($"[bold]Branch[/]")
                    TableColumn($"[bold]Command[/]")
                    TableColumn($"[bold]Id[/]")
                |]
            else
                [|
                    TableColumn($"[bold]#[/]")
                    TableColumn($"[bold]When[/]")
                    TableColumn($"[bold]Exit[/]")
                    TableColumn($"[bold]Dur[/]")
                    TableColumn($"[bold]Cwd[/]")
                    TableColumn($"[bold]Repo[/]")
                    TableColumn($"[bold]Branch[/]")
                    TableColumn($"[bold]Command[/]")
                |]

        table.AddColumns(columns) |> ignore

        entries
        |> List.iteri (fun index entry ->
            let row =
                if showId then
                    [|
                        $"{index + 1}"
                        Markup.Escape(ago entry.timestampUtc)
                        $"{entry.exitCode}"
                        formatDuration entry.durationMs
                        Markup.Escape(abbreviatePath entry.cwd)
                        Markup.Escape(formatRepoName entry)
                        Markup.Escape(formatRepoBranch entry)
                        Markup.Escape(entry.commandLine)
                        $"{entry.id}"
                    |]
                else
                    [|
                        $"{index + 1}"
                        Markup.Escape(ago entry.timestampUtc)
                        $"{entry.exitCode}"
                        formatDuration entry.durationMs
                        Markup.Escape(abbreviatePath entry.cwd)
                        Markup.Escape(formatRepoName entry)
                        Markup.Escape(formatRepoBranch entry)
                        Markup.Escape(entry.commandLine)
                    |]

            table.AddRow(row) |> ignore)

        AnsiConsole.Write(table)

    /// Converts command data into the required shape.
    let private toHistoryEntryDto (entry: HistoryStorage.HistoryEntry) : LocalOutputDto.HistoryEntryDto =
        {
            Id = entry.id
            TimestampUtc = entry.timestampUtc
            CommandLine = entry.commandLine
            Cwd = entry.cwd
            RepoRoot = entry.repoRoot
            RepoName = entry.repoName
            RepoBranch = entry.repoBranch
            GraceVersion = entry.graceVersion
            ExitCode = entry.exitCode
            DurationMs = entry.durationMs
            ParseSucceeded = entry.parseSucceeded
            Source = entry.source
            RedactionCount = entry.redactions.Length
        }

    /// Coordinates output entries behavior for this CLI command path.
    let private outputEntries (parseResult: ParseResult) (entries: HistoryStorage.HistoryEntry list) (showId: bool) (corruptCount: int) =
        if parseResult |> json then
            let dto: LocalOutputDto.HistoryEntriesDto =
                {
                    Entries =
                        entries
                        |> List.map toHistoryEntryDto
                        |> List.toArray
                    Count = entries.Length
                    CorruptCount = corruptCount
                }

            GraceReturnValue.Create dto (getCorrelationId parseResult)
            |> Ok
            |> renderOutput parseResult
        elif parseResult |> silent then
            0
        else
            if corruptCount > 0 then
                AnsiConsole.MarkupLine($"[yellow]Skipped {corruptCount} corrupt history entries.[/]")

            renderTable entries showId
            AnsiConsole.WriteLine()
            0

    /// Never save the defaults returned after a failed read over the user's existing settings.
    let internal setHistoryEnabled enabled =
        let loadResult = UserConfiguration.loadUserConfiguration ()

        if loadResult.WasCorrupt then
            let reason =
                loadResult.ErrorMessage
                |> Option.defaultValue "Could not read user configuration."

            Error $"{UserConfiguration.getUserConfigurationPath ()}: {reason}"
        else
            loadResult.Configuration.History.Enabled <- enabled

            UserConfiguration.saveUserConfiguration loadResult.Configuration
            |> Result.mapError (fun reason -> $"{UserConfiguration.getUserConfigurationPath ()}: {reason}")

    /// Enables command history and reports the result.
    type HistoryOn() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history on action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            task {
                match setHistoryEnabled true with
                | Ok _ ->
                    if parseResult |> json then
                        let dto: LocalOutputDto.HistoryRecordingDto = { Enabled = true }

                        return
                            GraceReturnValue.Create dto (getCorrelationId parseResult)
                            |> Ok
                            |> renderOutput parseResult
                    elif parseResult |> silent then
                        return 0
                    else
                        AnsiConsole.MarkupLine("[green]History recording enabled.[/]")
                        return 0
                | Error error ->
                    return
                        GraceError.Create error (getCorrelationId parseResult)
                        |> Error
                        |> renderOutput parseResult
            }

    /// Disables command history and reports the result.
    type HistoryOff() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history off action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            task {
                match setHistoryEnabled false with
                | Ok _ ->
                    if parseResult |> json then
                        let dto: LocalOutputDto.HistoryRecordingDto = { Enabled = false }

                        return
                            GraceReturnValue.Create dto (getCorrelationId parseResult)
                            |> Ok
                            |> renderOutput parseResult
                    elif parseResult |> silent then
                        return 0
                    else
                        AnsiConsole.MarkupLine("[green]History recording disabled.[/]")
                        return 0
                | Error error ->
                    return
                        GraceError.Create error (getCorrelationId parseResult)
                        |> Error
                        |> renderOutput parseResult
            }

    /// Executes the history show command by binding ParseResult values to the SDK request and CLI output contract.
    type HistoryShow() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history show action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            task {
                let limit = parseResult.GetValue(Options.limit)
                let filterRepo = parseResult.GetValue(Options.repo)
                let filterFailed = parseResult.GetValue(Options.failed)
                let filterSuccess = parseResult.GetValue(Options.success)
                let sinceText = parseResult.GetValue(Options.since)
                let containsText = parseResult.GetValue(Options.contains)
                let sourceText = parseResult.GetValue(Common.Options.source)
                let showId = parseResult.GetValue(Options.showId)

                if limit < 0 then
                    return
                        GraceError.Create "Limit must be positive." (getCorrelationId parseResult)
                        |> Error
                        |> renderOutput parseResult
                else
                    let sinceDuration =
                        if String.IsNullOrWhiteSpace(sinceText) then
                            Ok None
                        else
                            match HistoryStorage.tryParseDuration sinceText with
                            | Ok duration -> Ok(Some duration)
                            | Error error -> Error error

                    match sinceDuration with
                    | Error error ->
                        return
                            GraceError.Create error (getCorrelationId parseResult)
                            |> Error
                            |> renderOutput parseResult
                    | Ok since ->
                        match HistoryStorage.readHistoryEntries () with
                        | Error error ->
                            return
                                GraceError.Create error (getCorrelationId parseResult)
                                |> Error
                                |> renderOutput parseResult
                        | Ok readResult ->
                            let filtered =
                                filterEntries
                                    readResult.Entries
                                    limit
                                    filterRepo
                                    filterFailed
                                    filterSuccess
                                    since
                                    (if String.IsNullOrWhiteSpace(containsText) then None else Some containsText)
                                    (if String.IsNullOrWhiteSpace(sourceText) then None else Some sourceText)

                            return outputEntries parseResult filtered showId readResult.CorruptCount
            }

    /// Executes the history search command by binding ParseResult values to the SDK request and CLI output contract.
    type HistorySearch() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history search action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            task {
                let searchText = parseResult.GetValue<string>("text")
                let limit = parseResult.GetValue(Options.limit)
                let filterRepo = parseResult.GetValue(Options.repo)
                let filterFailed = parseResult.GetValue(Options.failed)
                let filterSuccess = parseResult.GetValue(Options.success)
                let sinceText = parseResult.GetValue(Options.since)
                let sourceText = parseResult.GetValue(Common.Options.source)
                let showId = parseResult.GetValue(Options.showId)

                if limit < 0 then
                    return
                        GraceError.Create "Limit must be positive." (getCorrelationId parseResult)
                        |> Error
                        |> renderOutput parseResult
                else
                    let sinceDuration =
                        if String.IsNullOrWhiteSpace(sinceText) then
                            Ok None
                        else
                            match HistoryStorage.tryParseDuration sinceText with
                            | Ok duration -> Ok(Some duration)
                            | Error error -> Error error

                    match sinceDuration with
                    | Error error ->
                        return
                            GraceError.Create error (getCorrelationId parseResult)
                            |> Error
                            |> renderOutput parseResult
                    | Ok since ->
                        match HistoryStorage.readHistoryEntries () with
                        | Error error ->
                            return
                                GraceError.Create error (getCorrelationId parseResult)
                                |> Error
                                |> renderOutput parseResult
                        | Ok readResult ->
                            let filtered =
                                filterEntries
                                    readResult.Entries
                                    limit
                                    filterRepo
                                    filterFailed
                                    filterSuccess
                                    since
                                    (if String.IsNullOrWhiteSpace(searchText) then None else Some searchText)
                                    (if String.IsNullOrWhiteSpace(sourceText) then None else Some sourceText)

                            return outputEntries parseResult filtered showId readResult.CorruptCount
            }

    /// Parses command input into typed values.
    let private parseReplacements (values: string array) =
        let replacements = Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase)
        let errors = ResizeArray<string>()

        if isNull values then
            Ok replacements
        else
            for value in values do
                let trimmed = if isNull value then String.Empty else value.Trim()
                let equalsIndex = trimmed.IndexOf('=')

                if equalsIndex <= 0 then
                    errors.Add($"Invalid replacement '{trimmed}'. Expected name=value.")
                else
                    let name = trimmed.Substring(0, equalsIndex).Trim()
                    let replacement = trimmed.Substring(equalsIndex + 1)

                    if String.IsNullOrWhiteSpace(name) then
                        errors.Add($"Invalid replacement '{trimmed}'. Name cannot be empty.")
                    else
                        replacements[name] <- replacement

            if errors.Count > 0 then
                Error(String.Join(Environment.NewLine, errors))
            else
                Ok replacements

    /// Coordinates replace first behavior for this CLI command path.
    let private replaceFirst (text: string) (replacement: string) =
        let index = text.IndexOf(HistoryStorage.Placeholder, StringComparison.Ordinal)

        if index < 0 then
            text
        else
            text.Substring(0, index)
            + replacement
            + text.Substring(index + HistoryStorage.Placeholder.Length)

    /// Updates CLI authentication state for apply replacements while keeping token handling centralized.
    let private applyReplacements (argv: string array) (redactions: HistoryStorage.Redaction list) (replacements: IDictionary<string, string>) =
        let updated = Array.copy argv
        let missing = ResizeArray<HistoryStorage.Redaction>()

        for redaction in redactions do
            let indexKey = $"{redaction.argIndex}"

            let replacement =
                if replacements.ContainsKey(indexKey) then
                    Some replacements[indexKey]
                elif replacements.ContainsKey(redaction.name) then
                    Some replacements[redaction.name]
                else
                    None

            match replacement with
            | Some value ->
                let currentArg = updated[redaction.argIndex]
                updated[redaction.argIndex] <- replaceFirst currentArg value
            | None -> missing.Add(redaction)

        updated, missing |> Seq.toList

    /// Coordinates prompt for replacements behavior for this CLI command path.
    let private promptForReplacements (missing: HistoryStorage.Redaction list) (replacements: IDictionary<string, string>) =
        for redaction in missing do
            let key = $"{redaction.argIndex}"

            if not <| replacements.ContainsKey(key) then
                let prompt =
                    TextPrompt<string>($"Replacement for {redaction.name} (arg #{redaction.argIndex + 1}):")
                        .Secret()

                let value = AnsiConsole.Prompt(prompt)
                replacements[key] <- value

    /// Resolves working directory from command options, configuration, or local state.
    let private resolveWorkingDirectory (entryCwd: string) (useCurrentCwd: bool) (canPrompt: bool) (yes: bool) =
        if useCurrentCwd then
            Ok(Environment.CurrentDirectory, false)
        elif String.IsNullOrWhiteSpace(entryCwd) then
            Error "History entry did not record a working directory. Use --use-current-cwd to run from the current directory."
        elif Directory.Exists(entryCwd) then
            Ok(entryCwd, false)
        else if canPrompt && not yes then
            let message = $"Recorded working directory not found: {Markup.Escape(entryCwd)}. Use current directory instead?"

            let useCurrent = AnsiConsole.Confirm(message, defaultValue = true)

            if useCurrent then
                Ok(Environment.CurrentDirectory, true)
            else
                Error $"Recorded working directory not found: {entryCwd}."
        else
            Error $"Recorded working directory not found: {entryCwd}. Use --use-current-cwd to run from the current directory."

    /// Executes the history run command by binding ParseResult values to the SDK request and CLI output contract.
    type HistoryRun() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history run action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            let number = parseResult.GetValue(Options.runNumber)
            let byId = parseResult.GetValue(Options.runId)
            let yes = parseResult.GetValue(Options.yes)
            let useCurrentCwd = parseResult.GetValue(Options.useCurrentCwd)
            let dryRun = parseResult.GetValue(Options.dryRun)
            let replacementsInput = parseResult.GetValue(Options.replace)

            let canPrompt =
                not Console.IsInputRedirected
                && not Console.IsOutputRedirected

            let loadResult = UserConfiguration.loadUserConfiguration ()
            warnOnCorruptConfig parseResult loadResult
            let historyConfig = loadResult.Configuration.History

            /// Look up the requested entry only after the entire file was read.
            let findEntry (readResult: HistoryStorage.ReadResult) =
                let ordered =
                    readResult.Entries
                    |> List.sortByDescending (fun entry -> entry.timestampUtc)

                if byId <> Guid.Empty then
                    ordered
                    |> List.tryFind (fun entry -> entry.id = byId)
                else if number <= 0 || number > ordered.Length then
                    None
                else
                    Some ordered[number - 1]

            let exitCode =
                match HistoryStorage.readHistoryEntries ()
                      |> Result.map findEntry
                    with
                | Error error ->
                    GraceError.Create error (getCorrelationId parseResult)
                    |> Error
                    |> renderOutput parseResult
                | Ok None ->
                    AnsiConsole.MarkupLine("[red]History entry not found.[/]")
                    -1
                | Ok (Some entry) ->
                    match parseReplacements replacementsInput with
                    | Error error ->
                        AnsiConsole.MarkupLine($"[red]{Markup.Escape(error)}[/]")
                        -1
                    | Ok replacements ->
                        let mutable argvToRun = entry.argvNormalized
                        let mutable missingRedactions = List.empty

                        if entry.redactions.Length > 0 then
                            let updated, missing = applyReplacements argvToRun entry.redactions replacements
                            argvToRun <- updated
                            missingRedactions <- missing

                            if missingRedactions.Length > 0
                               && canPrompt
                               && not yes then
                                promptForReplacements missingRedactions replacements
                                let updatedAfterPrompt, missingAfterPrompt = applyReplacements argvToRun entry.redactions replacements

                                argvToRun <- updatedAfterPrompt
                                missingRedactions <- missingAfterPrompt

                        let stillRedacted =
                            argvToRun
                            |> Array.exists (fun arg -> arg.Contains(HistoryStorage.Placeholder))

                        if missingRedactions.Length > 0 || stillRedacted then
                            let missingKeys =
                                missingRedactions
                                |> List.map (fun redaction -> $"{redaction.name} (arg #{redaction.argIndex + 1})")
                                |> Seq.distinct
                                |> String.concat ", "

                            AnsiConsole.MarkupLine($"[red]Missing replacements for redacted values: {Markup.Escape(missingKeys)}[/]")
                            -1
                        else
                            match resolveWorkingDirectory entry.cwd useCurrentCwd canPrompt yes with
                            | Error message ->
                                AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]")
                                -1
                            | Ok (cwd, usedFallback) ->
                                if usedFallback && not (parseResult |> silent) then
                                    AnsiConsole.MarkupLine($"[yellow]Recorded working directory not found; using current directory: {Markup.Escape(cwd)}[/]")

                                let commandLine = HistoryStorage.buildCommandLine argvToRun

                                AnsiConsole.MarkupLine($"[bold]About to run:[/] grace {Markup.Escape(commandLine)}")

                                AnsiConsole.MarkupLine($"[bold]Working directory:[/] {Markup.Escape(cwd)}")

                                let shouldProceed =
                                    if HistoryStorage.isDestructive commandLine historyConfig
                                       && not yes then
                                        AnsiConsole.Confirm("This command looks destructive. Re-run?", defaultValue = false)
                                    else
                                        true

                                if not shouldProceed then
                                    1
                                else if dryRun then
                                    0
                                else
                                    let executablePath = Environment.ProcessPath

                                    if String.IsNullOrWhiteSpace(executablePath) then
                                        AnsiConsole.MarkupLine("[red]Failed to locate Grace executable.[/]")
                                        -1
                                    else
                                        try
                                            let startInfo = ProcessStartInfo()
                                            startInfo.FileName <- executablePath
                                            startInfo.WorkingDirectory <- cwd
                                            startInfo.UseShellExecute <- false
                                            startInfo.RedirectStandardInput <- false
                                            startInfo.RedirectStandardOutput <- false
                                            startInfo.RedirectStandardError <- false

                                            argvToRun |> Array.iter startInfo.ArgumentList.Add

                                            use proc = new Process()
                                            proc.StartInfo <- startInfo

                                            if proc.Start() then
                                                proc.WaitForExit()
                                                proc.ExitCode
                                            else
                                                AnsiConsole.MarkupLine("[red]Failed to start Grace process.[/]")
                                                -1
                                        with
                                        | ex ->
                                            AnsiConsole.MarkupLine($"[red]Failed to start Grace process: {Markup.Escape(ex.Message)}[/]")
                                            -1

            Task.FromResult(exitCode)

    /// Executes the history delete command by binding ParseResult values to the SDK request and CLI output contract.
    type HistoryDelete() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous history delete action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: Threading.CancellationToken) : Task<int> =
            task {
                match HistoryStorage.clearHistory () with
                | Ok removed ->
                    if parseResult |> json then
                        let dto: LocalOutputDto.HistoryDeleteDto = { Deleted = true; Removed = removed }

                        return
                            GraceReturnValue.Create dto (getCorrelationId parseResult)
                            |> Ok
                            |> renderOutput parseResult
                    elif parseResult |> silent then
                        return 0
                    else
                        AnsiConsole.MarkupLine("[green]History cleared.[/]")
                        return 0
                | Error error ->
                    return
                        GraceError.Create error (getCorrelationId parseResult)
                        |> Error
                        |> renderOutput parseResult
            }

    let Build =
        let historyCommand = Command("history", Description = "Manage local Grace CLI history.")

        let onCommand = Command("on", Description = "Enable history recording.")
        onCommand.Action <- HistoryOn()

        let offCommand = Command("off", Description = "Disable history recording.")
        offCommand.Action <- HistoryOff()

        let showCommand = Command("show", Description = "Show history entries.")

        showCommand
        |> addOption Options.limit
        |> addOption Options.repo
        |> addOption Options.failed
        |> addOption Options.success
        |> addOption Options.since
        |> addOption Options.contains
        |> addOption Options.showId
        |> ignore

        showCommand.Action <- HistoryShow()

        let searchCommand = Command("search", Description = "Search history entries.")
        let searchText = new Argument<string>("text", Description = "Text to search for.")
        searchCommand.Arguments.Add(searchText)

        searchCommand
        |> addOption Options.limit
        |> addOption Options.repo
        |> addOption Options.failed
        |> addOption Options.success
        |> addOption Options.since
        |> addOption Options.showId
        |> ignore

        searchCommand.Action <- HistorySearch()

        let runCommand = Command("run", Description = "Re-run a prior command.")
        runCommand.Arguments.Add(Options.runNumber)

        runCommand
        |> addOption Options.runId
        |> addOption Options.yes
        |> addOption Options.useCurrentCwd
        |> addOption Options.dryRun
        |> addOption Options.replace
        |> ignore

        runCommand.Action <- HistoryRun()

        let deleteCommand = Command("delete", Description = "Clear history.")
        deleteCommand.Action <- HistoryDelete()

        historyCommand.Subcommands.Add(onCommand)
        historyCommand.Subcommands.Add(offCommand)
        historyCommand.Subcommands.Add(showCommand)
        historyCommand.Subcommands.Add(searchCommand)
        historyCommand.Subcommands.Add(runCommand)
        historyCommand.Subcommands.Add(deleteCommand)

        historyCommand
