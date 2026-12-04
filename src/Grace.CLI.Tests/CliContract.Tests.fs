namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open NUnit.Framework
open System
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Text.RegularExpressions

/// Executable CLI contract tests replacing prose rules in src/Grace.CLI/AGENTS.md and src/Grace.CLI.Tests/AGENTS.md.
[<Parallelizable(ParallelScope.All)>]
type CliContractTests() =

    let cliRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.CLI"))
    let cliTestsRoot = __SOURCE_DIRECTORY__
    let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))

    let relativePath (path: string) =
        Path
            .GetRelativePath(repoRoot, path)
            .Replace('\\', '/')

    /// Verifies that every top-level command and every grouped command subcommand appears in HelpSections without falling into "Other".
    [<Test>]
    member _.EveryTopLevelAndGroupedCommandAppearsInHelpSections() =
        let fullRoot = GraceCommand.fullRootCommand.Value

        let rootDeclared =
            fullRoot.Subcommands
            |> Seq.map (fun command -> command.Name)
            |> Set.ofSeq

        let rootMapped =
            GraceCommand.rootHelpSections
            |> List.collect (fun section -> section.CommandNames)
            |> Set.ofList

        let rootMissing = Set.difference rootDeclared rootMapped
        let rootStale = Set.difference rootMapped rootDeclared

        Assert.That(rootMissing, Is.Empty, $"""Top-level commands missing from rootHelpSections: {String.Join(", ", rootMissing)}""")
        Assert.That(rootStale, Is.Empty, $"""Stale commands in rootHelpSections: {String.Join(", ", rootStale)}""")

        let groupedErrors = ResizeArray<string>()
        let checkedSubtrees = HashSet<Command>()

        for entry in GraceCommand.groupedHelpSectionsByCommandName do
            let command =
                fullRoot.Subcommands
                |> Seq.tryFind (fun subcommand ->
                    subcommand.Name.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)
                    || subcommand.Aliases
                       |> Seq.exists (fun alias -> alias.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)))

            match command with
            | None -> groupedErrors.Add($"groupedHelpSectionsByCommandName key '{entry.Key}' does not match any top-level command.")
            | Some topCommand when checkedSubtrees.Add(topCommand) ->
                let declared =
                    topCommand.Subcommands
                    |> Seq.map (fun subcommand -> subcommand.Name)
                    |> Set.ofSeq

                let mapped =
                    entry.Value
                    |> List.collect (fun section -> section.CommandNames)
                    |> Set.ofList

                let missing = Set.difference declared mapped
                let stale = Set.difference mapped declared

                if not missing.IsEmpty then
                    groupedErrors.Add($"""{topCommand.Name} subcommands missing from HelpSections: {String.Join(", ", missing)}""")

                if not stale.IsEmpty then
                    groupedErrors.Add($"""{topCommand.Name} HelpSections has stale entries: {String.Join(", ", stale)}""")
            | Some _ -> ()

        Assert.That(groupedErrors, Is.Empty, String.Join(Environment.NewLine, groupedErrors))

    /// Enforces that positional arguments exist only on the explicitly approved CLI commands; new commands must use named options.
    [<Test>]
    member _.PositionalArgumentsMatchExplicitAllowlist() =
        let fullRoot = GraceCommand.fullRootCommand.Value

        let rec collectPositionalCommands (prefix: string list) (command: Command) =
            [
                let path = prefix @ [ command.Name ]

                if command.Arguments.Count > 0 then yield String.Join(" ", path)

                for subcommand in command.Subcommands do
                    yield! collectPositionalCommands path subcommand
            ]

        let actual =
            fullRoot.Subcommands
            |> Seq.collect (collectPositionalCommands [])
            |> Set.ofSeq

        // Legacy/ergonomic shortcuts already shipped; new commands should use named options instead of extending this list.
        let expectedAllowlist =
            set [ "authenticate token revoke"
                  "authorize can"
                  "connect"
                  "history run"
                  "history search"
                  "library add"
                  "library get"
                  "library remove"
                  "library rename"
                  "workitem attachments add"
                  "workitem attachments delete"
                  "workitem attachments download"
                  "workitem attachments list"
                  "workitem attachments show"
                  "workitem attachments undelete"
                  "workitem description clear"
                  "workitem description set"
                  "workitem link prset"
                  "workitem link ref"
                  "workitem links list"
                  "workitem links remove prset"
                  "workitem links remove ref"
                  "workitem set-status"
                  "workitem show" ]

        let unexpected = Set.difference actual expectedAllowlist
        let removed = Set.difference expectedAllowlist actual

        Assert.That(
            unexpected,
            Is.Empty,
            $"""Commands must use named options rather than introducing new positional arguments: {String.Join(", ", unexpected)}"""
        )

        Assert.That(
            removed,
            Is.Empty,
            $"""Positional argument allowlist contains commands that no longer declare positional arguments: {String.Join(", ", removed)}"""
        )

    /// Enforces that CLI helpers use Services.getResultByName / Services.getValueByName rather than raw ParseResult.GetResult(optionName).
    [<Test>]
    member _.CliCodeDoesNotCallRawParseResultGetResultByStringName() =
        let fsFiles =
            Directory.EnumerateFiles(cliRoot, "*.fs", SearchOption.AllDirectories)
            |> Seq.filter (fun path ->
                not (
                    path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                ))
            |> Seq.sort
            |> Seq.toArray

        let rawStringGetResultPattern = Regex(@"parseResult\.GetResult\s*\(\s*(?:""|OptionName\.)")

        let violations =
            [
                for path in fsFiles do
                    let fileName = Path.GetFileName(path)
                    let lines = File.ReadAllLines(path)

                    for index in 0 .. lines.Length - 1 do
                        let line = lines[index]

                        if
                            not (
                                line
                                    .TrimStart()
                                    .StartsWith("//", StringComparison.Ordinal)
                            )
                            && not (
                                fileName.Equals("Services.CLI.fs", StringComparison.OrdinalIgnoreCase)
                                && line.Contains("parseResult.GetResult(name)", StringComparison.Ordinal)
                            )
                            && rawStringGetResultPattern.IsMatch(line)
                        then
                            yield $"{relativePath path}:{index + 1}: {line.Trim()}"
            ]

        Assert.That(
            violations,
            Is.Empty,
            $"""Use Services.getResultByName instead of raw ParseResult.GetResult(name):{Environment.NewLine}{String.Join(Environment.NewLine, violations)}"""
        )

    /// Enforces that `grace history` never requires a repository graceconfig.json (`Configuration.Current`).
    [<Test>]
    member _.HistoryCommandsDoNotReadRepositoryConfiguration() =
        let historyPath = Path.Combine(cliRoot, "Command", "History.CLI.fs")
        let lines = File.ReadAllLines(historyPath)

        let violations =
            [
                for index in 0 .. lines.Length - 1 do
                    let line = lines[index]

                    if
                        not
                            (
                                line
                                    .TrimStart()
                                    .StartsWith("//", StringComparison.Ordinal)
                            )
                        && Regex.IsMatch(line, @"\bConfiguration\.Current\s*\(")
                    then
                        yield $"{relativePath historyPath}:{index + 1}: {line.Trim()}"
            ]

        Assert.That(
            violations,
            Is.Empty,
            $"""grace history must work without graceconfig.json:{Environment.NewLine}{String.Join(Environment.NewLine, violations)}"""
        )

    /// Enforces that *.CLI.Parsing.Tests.fs files stay parallelizable and side-effect free.
    [<Test>]
    member _.ParsingTestFilesAreParallelizableAndSideEffectFree() =
        let parsingTestFiles =
            Directory.EnumerateFiles(cliTestsRoot, "*.CLI.Parsing.Tests.fs", SearchOption.TopDirectoryOnly)
            |> Seq.sort
            |> Seq.toArray

        Assert.That(parsingTestFiles, Is.Not.Empty, "Expected at least one *.CLI.Parsing.Tests.fs file.")

        let forbiddenPattern =
            Regex(
                @"\b(?:GraceCommand\.main|Environment\.CurrentDirectory|Environment\.SetEnvironmentVariable|Console\.SetOut|Console\.SetError|AnsiConsole\.Console|Configuration\.Current|UserConfiguration|HistoryStorage|ClientIdentity)\b"
            )

        let violations = ResizeArray<string>()

        for path in parsingTestFiles do
            let text = File.ReadAllText(path)

            if not (text.Contains("Parallelizable(ParallelScope.All)", StringComparison.Ordinal)) then
                violations.Add($"{relativePath path}: missing [<Parallelizable(ParallelScope.All)>].")

            let lines = File.ReadAllLines(path)

            for index in 0 .. lines.Length - 1 do
                let line = lines[index]

                if
                    not
                        (
                            line
                                .TrimStart()
                                .StartsWith("//", StringComparison.Ordinal)
                        )
                    && forbiddenPattern.IsMatch(line)
                then
                    violations.Add($"{relativePath path}:{index + 1}: forbidden stateful API in pure parsing test: {line.Trim()}")

        Assert.That(violations, Is.Empty, String.Join(Environment.NewLine, violations))
