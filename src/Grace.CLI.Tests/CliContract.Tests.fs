namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.CommandOutputContract
open NUnit.Framework
open System
open System.Collections.Generic
open System.CommandLine
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Text.RegularExpressions

/// Executable CLI contract tests enforcing help sections, positional arguments, parsing hygiene, and output contracts.
[<Parallelizable(ParallelScope.All)>]
type CliContractTests() =

    static let singleByteOpCodes, multiByteOpCodes =
        let single = Array.zeroCreate<OpCode> 256
        let multi = Array.zeroCreate<OpCode> 256

        for field in typeof<OpCodes>.GetFields (BindingFlags.Public ||| BindingFlags.Static) do
            if field.FieldType = typeof<OpCode> then
                let opCode = field.GetValue(null) :?> OpCode
                let value = uint16 opCode.Value

                if value < 0x100us then
                    single[int value] <- opCode
                elif (value &&& 0xff00us) = 0xfe00us then
                    multi[int (value &&& 0xffus)] <- opCode

        single, multi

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

    /// Enforces via compiled IL inspection that Grace.CLI calls ParseResult.GetResult(string) only in Services.tryFindSymbolResultByName.
    [<Test>]
    member _.CliCodeDoesNotCallRawParseResultGetResultByStringName() =
        let cliAssembly = Assembly.Load("grace")
        Assert.That(cliAssembly.GetName().Name, Is.EqualTo("grace"))

        let bindingFlags =
            BindingFlags.Public
            ||| BindingFlags.NonPublic
            ||| BindingFlags.Instance
            ||| BindingFlags.Static
            ||| BindingFlags.DeclaredOnly

        let isParseResultGetResultByString (callee: MethodBase) =
            if not (isNull callee)
               && callee.DeclaringType = typeof<ParseResult>
               && callee.Name = "GetResult" then
                let parameters = callee.GetParameters()

                parameters.Length = 1
                && parameters[0].ParameterType = typeof<string>
            else
                false

        let callsParseResultGetResultByString (methodBase: MethodBase) =
            let body = methodBase.GetMethodBody()

            if isNull body then
                false
            else
                let il = body.GetILAsByteArray()

                if isNull il || il.Length = 0 then
                    false
                else
                    let typeArgs =
                        if
                            not (isNull methodBase.DeclaringType)
                            && methodBase.DeclaringType.IsGenericType
                        then
                            methodBase.DeclaringType.GetGenericArguments()
                        else
                            Array.empty

                    let methodArgs =
                        if methodBase.IsGenericMethod then
                            methodBase.GetGenericArguments()
                        else
                            Array.empty

                    let mutable pos = 0
                    let mutable found = false

                    while pos < il.Length && not found do
                        let b = il[pos]
                        pos <- pos + 1

                        let opCode =
                            if b = 0xfeuy then
                                let b2 = il[pos]
                                pos <- pos + 1
                                multiByteOpCodes[int b2]
                            else
                                singleByteOpCodes[int b]

                        if opCode = OpCodes.Call
                           || opCode = OpCodes.Callvirt
                           || opCode = OpCodes.Ldftn
                           || opCode = OpCodes.Ldvirtftn then
                            let metadataToken = BitConverter.ToInt32(il, pos)
                            let callee = methodBase.Module.ResolveMethod(metadataToken, typeArgs, methodArgs)

                            if isParseResultGetResultByString callee then found <- true

                        match opCode.OperandType with
                        | OperandType.InlineNone -> ()
                        | OperandType.ShortInlineBrTarget
                        | OperandType.ShortInlineI
                        | OperandType.ShortInlineVar -> pos <- pos + 1
                        | OperandType.InlineVar -> pos <- pos + 2
                        | OperandType.InlineI
                        | OperandType.ShortInlineR
                        | OperandType.InlineBrTarget
                        | OperandType.InlineField
                        | OperandType.InlineMethod
                        | OperandType.InlineSig
                        | OperandType.InlineString
                        | OperandType.InlineTok
                        | OperandType.InlineType -> pos <- pos + 4
                        | OperandType.InlineI8
                        | OperandType.InlineR -> pos <- pos + 8
                        | OperandType.InlineSwitch ->
                            let count = BitConverter.ToInt32(il, pos)
                            pos <- pos + 4 + (count * 4)
                        | other -> failwith $"Unsupported IL OperandType {other} in {methodBase.Name}"

                    found

        let callers =
            [|
                for declaredType in cliAssembly.GetTypes() do
                    let methods =
                        declaredType.GetMethods(bindingFlags)
                        |> Array.map (fun methodInfo -> methodInfo :> MethodBase)

                    let constructors =
                        declaredType.GetConstructors(bindingFlags)
                        |> Array.map (fun ctor -> ctor :> MethodBase)

                    for methodBase in Array.append methods constructors do
                        if callsParseResultGetResultByString methodBase then
                            let typeName =
                                if isNull declaredType.FullName then
                                    declaredType.Name
                                else
                                    declaredType.FullName

                            yield $"{typeName}.{methodBase.Name}"
            |]
            |> Array.distinct
            |> Array.sort

        Assert.That(
            callers,
            Is.EqualTo(
                [|
                    "Grace.CLI.Services.tryFindSymbolResultByName"
                |]
            ),
            $"""Use Services.getResultByName instead of raw ParseResult.GetResult(name). Found callers: {String.Join(", ", callers)}"""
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
                @"\b(?:GraceCommand\.main|TestUserDirectory|Environment\.CurrentDirectory|Environment\.SetEnvironmentVariable|Console\.SetOut|Console\.SetError|AnsiConsole\.Console|Configuration\.Current|UserConfiguration|HistoryStorage|ClientIdentity)\b"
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

    /// Enforces that every live leaf CLI command declares a single CommandOutputContract entry without duplicates or stale entries.
    [<Test>]
    member _.EveryLeafCommandHasCommandOutputContractEntry() =
        let discoveredList =
            CommandOutputContract.discoverLeafCommands GraceCommand.fullRootCommand.Value
            |> List.map (fun identity -> identity.CommandId)

        let registeredList =
            CommandOutputContract.entries
            |> List.map (fun entry -> entry.Identity.CommandId)

        let duplicatesIn ids =
            ids
            |> List.countBy id
            |> List.filter (fun (_, count) -> count > 1)
            |> List.map fst

        let duplicateLeafCommands = duplicatesIn discoveredList
        let duplicateContracts = duplicatesIn registeredList

        Assert.That(duplicateLeafCommands, Is.Empty, $"""Leaf commands discovered more than once: {String.Join(", ", duplicateLeafCommands)}.""")

        Assert.That(duplicateContracts, Is.Empty, $"""Commands with more than one output contract: {String.Join(", ", duplicateContracts)}.""")

        let discovered = Set.ofList discoveredList
        let registered = Set.ofList registeredList
        let missing = Set.difference discovered registered
        let stale = Set.difference registered discovered

        Assert.That(missing, Is.Empty, $"""Leaf commands missing from CommandOutputContract.CLI.fs: {String.Join(", ", missing)}""")

        Assert.That(stale, Is.Empty, $"""Stale entries in CommandOutputContract.CLI.fs: {String.Join(", ", stale)}""")
