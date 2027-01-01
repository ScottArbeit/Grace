namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open NUnit.Framework

/// Groups command token parsing coverage for the CLI test project.
[<Parallelizable(ParallelScope.All)>]
module CommandTokenParsingTests =
    let private mixedCaseOutputFormats =
        [
            TestCaseData("nOrMaL", "Normal").SetName("mixed-case Normal")
            TestCaseData("mInImAl", "Minimal").SetName("mixed-case Minimal")
            TestCaseData("sIlEnT", "Silent").SetName("mixed-case Silent")
        ]

    /// Verifies that documented output values accept mixed casing under the case-insensitive platform policy. Json and
    /// Verbose are covered by the option-form and later-option tests below.
    [<TestCaseSource(nameof mixedCaseOutputFormats)>]
    let ``documented output values accept mixed casing`` suppliedValue canonicalValue =
        GraceCommand.normalizeOutputArguments [| "status"; "--output"; suppliedValue |] true
        |> should equal [| "status"; "--output"; canonicalValue |]

    let private outputOptionForms =
        [
            TestCaseData([| "--output"; "vErBoSe" |], [| "--output"; "Verbose" |]).SetName("split long output")
            TestCaseData([| "-o"; "vErBoSe" |], [| "-o"; "Verbose" |]).SetName("split short output")
            TestCaseData([| "--output=vErBoSe" |], [| "--output=Verbose" |]).SetName("equals long output")
            TestCaseData([| "-o=vErBoSe" |], [| "-o=Verbose" |]).SetName("equals short output")
        ]

    /// Verifies that all supported output option syntaxes select the canonical mode.
    [<TestCaseSource(nameof outputOptionForms)>]
    let ``output option forms select canonical verbose mode`` outputTokens expectedTokens =
        let args = Array.append [| "status" |] outputTokens

        GraceCommand.normalizeOutputArguments args true
        |> should equal (Array.append [| "status" |] expectedTokens)

    /// Verifies that unknown output values remain untouched for native parser diagnostics.
    [<Test>]
    let ``unknown output value remains a parser error`` () =
        let args = [| "status"; "--OuTpUt=Jsonish" |]
        let normalizedArgs = GraceCommand.normalizeOutputArguments args true
        normalizedArgs |> should equal args

    /// Verifies that case-sensitive platforms retain exact-case output validation.
    [<Test>]
    let ``case-sensitive policy preserves mixed-case output value`` () =
        let args = [| "status"; "--output"; "vErBoSe" |]
        let normalizedArgs = GraceCommand.normalizeOutputArguments args false
        normalizedArgs |> should equal args

    /// Verifies that output-looking tokens after the end-of-options marker are not rewritten.
    [<Test>]
    let ``output value after terminator is not rewritten`` () =
        let args = [| "status"; "--output"; "--"; "--output=vErBoSe" |]

        GraceCommand.normalizeOutputArguments args true |> should equal args

    /// Verifies that `-O` is ordinary text, because the parser knows only `-o`. The search text after it keeps its case.
    [<Test>]
    let ``text after an uppercase short output name is not rewritten`` () =
        let args = [| "history"; "search"; "--source"; "-O"; "json" |]
        GraceCommand.normalizeOutputArguments args true |> should equal args

    /// Verifies that canonicalization preserves the parser's later-option-wins behavior.
    [<Test>]
    let ``later output option still wins`` () =
        GraceCommand.normalizeOutputArguments [| "status"; "--output"; "jSoN"; "-o=vErBoSe" |] true
        |> should equal [| "status"; "--output"; "Json"; "-o=Verbose" |]

    let private malformedSplitOutputRecovery =
        [
            TestCaseData([| "--output"; "--output=vErBoSe" |], [| "--output"; "--output=Verbose" |]).SetName("malformed long output before long equals output")
            TestCaseData([| "--output"; "-o"; "vErBoSe" |], [| "--output"; "-o"; "Verbose" |]).SetName("malformed long output before short split output")
            TestCaseData([| "-o"; "-o"; "vErBoSe" |], [| "-o"; "-o"; "Verbose" |]).SetName("malformed short output before short split output")
            TestCaseData([| "-o"; "--output=vErBoSe" |], [| "-o"; "--output=Verbose" |]).SetName("malformed short output before long equals output")
        ]

    /// Verifies that a malformed split option does not hide a later recognized output option.
    [<TestCaseSource(nameof malformedSplitOutputRecovery)>]
    let ``malformed split output resumes normalization at the later option`` outputTokens expectedTokens =
        let args = Array.append outputTokens [| "repository"; "init" |]

        GraceCommand.normalizeOutputArguments args true
        |> should equal (Array.append expectedTokens [| "repository"; "init" |])

    /// Verifies that top level command returns none for empty args.
    [<Test>]
    let ``top level command returns none for empty args`` () = GraceCommand.tryGetTopLevelCommandFromArgs Array.empty true |> should equal None

    /// Verifies that top level command detects command token.
    [<Test>]
    let ``top level command detects command token`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "connect"; "owner/org/repo" |] true
        |> should equal (Some "connect")

    /// Verifies that top level command skips output option.
    [<Test>]
    let ``top level command skips output option`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "--output"; "Verbose"; "connect" |] true
        |> should equal (Some "connect")

    /// Verifies that top level command skips correlation id option.
    [<Test>]
    let ``top level command skips correlation id option`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "-c"; "abc123"; "connect" |] true
        |> should equal (Some "connect")

    /// Verifies that top level command skips source option.
    [<Test>]
    let ``top level command skips source option`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "--source"; "codex"; "connect" |] true
        |> should equal (Some "connect")

    /// Verifies that top level command skips schema option.
    [<Test>]
    let ``top level command skips schema option`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "--schema"; "repository"; "init" |] true
        |> should equal (Some "repository")

    /// Verifies that top level command honors end of options marker.
    [<Test>]
    let ``top level command honors end of options marker`` () =
        GraceCommand.tryGetTopLevelCommandFromArgs [| "--output"; "Verbose"; "--"; "connect" |] true
        |> should equal (Some "connect")

/// Covers building only the requested top-level command tree at startup, so `grace <command>` skips other commands' setup.
[<Parallelizable(ParallelScope.All)>]
module LazyCommandTreeTests =
    open System
    open System.CommandLine
    open System.CommandLine.Parsing

    /// Lists every command path in the full tree, depth first.
    let private allCommandPaths () =
        let rec walk (prefix: string list) (command: Command) =
            [
                for subcommand in command.Subcommands do
                    let path = prefix @ [ subcommand.Name ]
                    yield path
                    yield! walk path subcommand
            ]

        walk [] GraceCommand.fullRootCommand.Value

    /// Summarizes what a parse selected and reported, independent of which root produced it.
    let private parseSummary (parseResult: ParseResult) =
        let rec commandPath (result: CommandResult) =
            match result.Parent with
            | :? CommandResult as parent -> commandPath parent @ [ result.Command.Name ]
            | _ -> [ result.Command.Name ]

        let actionName =
            if isNull parseResult.Action then
                "<none>"
            else
                parseResult.Action.GetType().FullName

        let errors = parseResult.Errors |> Seq.map (fun error -> error.Message) |> Seq.toList

        let unmatched = parseResult.UnmatchedTokens |> Seq.toList
        commandPath parseResult.CommandResult, actionName, errors, unmatched

    /// Verifies each startup lookup entry lists exactly the name and aliases its command declares, so adding or renaming
    /// a command alias without updating the table fails here instead of silently building the full tree.
    [<Test>]
    let ``top-level command table matches each command's declared name and aliases`` () =
        let fromTree =
            GraceCommand.fullRootCommand.Value.Subcommands
            |> Seq.map (fun command -> Array.append [| command.Name |] (command.Aliases |> Seq.toArray))
            |> Seq.toArray

        GraceCommand.topLevelCommands |> Array.map fst |> should equal fromTree

    /// Verifies a recognized command or alias builds a root containing only that command.
    [<TestCase("branch", "branch")>]
    [<TestCase("br", "branch")>]
    [<TestCase("wi", "workitem")>]
    [<TestCase("alias", "alias")>]
    let ``recognized top-level token builds only that command`` (token: string) (expectedName: string) =
        let root = GraceCommand.buildRootCommand (Some token)

        root.Subcommands
        |> Seq.map (fun command -> command.Name)
        |> Seq.toList
        |> should equal [ expectedName ]

    /// Verifies input that doesn't exactly name a top-level command gets the full tree, so help and suggestions see every command.
    [<TestCase("Branch")>]
    [<TestCase("brnch")>]
    [<TestCase("status")>]
    [<TestCase("")>]
    let ``unrecognized top-level token builds the full tree`` (token: string) =
        let root = GraceCommand.buildRootCommand (Some token)

        obj.ReferenceEquals(root, GraceCommand.fullRootCommand.Value)
        |> should equal true

    /// Verifies a missing command token gets the full tree.
    [<Test>]
    let ``missing top-level token builds the full tree`` () =
        obj.ReferenceEquals(GraceCommand.buildRootCommand None, GraceCommand.fullRootCommand.Value)
        |> should equal true

    /// Verifies that, for every command path and common option placements, parsing through the startup root selects the
    /// same command and reports the same errors as the full tree.
    [<Test>]
    let ``every command parses the same through the startup root`` () =
        let cases =
            [
                for path in allCommandPaths () do
                    let path = List.toArray path
                    yield path
                    yield Array.append path [| "--bogus-option" |]
                    yield Array.append path [| "--output"; "Json" |]
                    yield Array.append [| "--output"; "Json" |] path
                    yield Array.append [| "-c"; "abc" |] path
                    yield Array.append path [| "extra-positional" |]
                    yield Array.append path [| "--help" |]

                yield [| "--"; "branch"; "status" |]
                yield [| "--unknown"; "branch"; "status" |]
                yield [| "--output"; "branch"; "status" |]
                yield [| "branch"; "--help"; "status" |]
            ]

        let mismatches =
            cases
            |> List.choose (fun args ->
                let startupRoot = GraceCommand.buildRootCommand (GraceCommand.tryGetTopLevelCommandFromArgs args false)
                let expected = parseSummary (GraceCommand.fullRootCommand.Value.Parse(args))
                let actual = parseSummary (startupRoot.Parse(args))

                if expected = actual then
                    None
                else
                    Some $"""grace {String.Join(" ", args)}: expected {expected}, got {actual}""")

        mismatches |> should be Empty

    /// Verifies name-based option lookups treat an option that only other commands declare as "not supplied" when the
    /// startup root holds just one command, instead of throwing.
    [<Test>]
    let ``name lookups for options other commands declare report not supplied`` () =
        let args = [| "maintenance"; "update-index" |]

        let parseResult = (GraceCommand.buildRootCommand (Some "maintenance")).Parse(args)

        Services.getResultByName parseResult Grace.CLI.Text.OptionName.BranchId
        |> isNull
        |> should equal true

        Services.getValueByName<Guid> parseResult Grace.CLI.Text.OptionName.BranchId
        |> should equal Guid.Empty

        Services.isOptionPresent parseResult Grace.CLI.Text.OptionName.BranchId
        |> should equal false

    /// Verifies the shared presence helpers accept every option name in the full tree for every top-level command's
    /// startup root, so shared code can ask about any option without knowing which commands were built.
    [<Test>]
    let ``shared presence helpers accept every option name on every startup root`` () =
        let rec optionNames (command: Command) =
            seq {
                for option in command.Options do
                    yield option.Name

                for subcommand in command.Subcommands do
                    yield! optionNames subcommand
            }

        let allNames = optionNames GraceCommand.fullRootCommand.Value |> Seq.distinct |> Seq.toArray

        let failures =
            [
                for (names, _) in GraceCommand.topLevelCommands do
                    let parseResult = (GraceCommand.buildRootCommand (Some names[0])).Parse([| names[0] |])

                    for name in allNames do
                        try
                            Services.isOptionPresent parseResult name |> ignore

                            Services.isOptionResultImplicit parseResult name |> ignore

                            Services.getValueByName<obj> parseResult name |> ignore
                        with ex ->
                            yield $"{names[0]} / {name}: {ex.Message}"
            ]

        failures |> should be Empty

/// Checks which commands accept a request to include deleted items without invoking any command.
[<Parallelizable(ParallelScope.All)>]
module IncludeDeletedParsingTests =
    open System.CommandLine

    /// An ordinary get accepts the same arguments until the caller adds the obsolete option.
    [<TestCase("owner", "--include-deleted")>]
    [<TestCase("owner", "-d")>]
    [<TestCase("organization", "--include-deleted")>]
    [<TestCase("organization", "-d")>]
    [<TestCase("branch", "--include-deleted")>]
    [<TestCase("branch", "-d")>]
    let ``get rejects the deleted item filter`` command option =
        let root = GraceCommand.buildRootCommand (Some command)
        let ordinary = root.Parse([| command; "get" |])
        Assert.That(ordinary.Errors, Is.Empty)
        Assert.That(ordinary.CommandResult.Command.Name, Is.EqualTo("get"))

        let filtered = root.Parse([| command; "get"; option |])
        Assert.That(filtered.UnmatchedTokens, Does.Contain(option))
        Assert.That(filtered.Errors, Is.Not.Empty)

    /// Requesting events on a Branch is independent of filtering deleted items.
    [<TestCase("--show-events")>]
    [<TestCase("-e")>]
    let ``branch get accepts a request for events`` option =
        let root = GraceCommand.buildRootCommand (Some "branch")
        let parsed = root.Parse([| "branch"; "get"; option |])
        Assert.That(parsed.Errors, Is.Empty)
        Assert.That(parsed.GetValue<bool>("--show-events"), Is.True)

    /// Lists exclude deleted items by default and still accept their existing ways to include them.
    [<TestCase("repository get-branches", "--include-deleted")>]
    [<TestCase("repository get-branches", "-d")>]
    [<TestCase("approval policy list", "--include-deleted")>]
    [<TestCase("webhook list", "--include-deleted")>]
    let ``lists include deleted items only on request`` (command: string) option =
        let args = command.Split(' ')
        let root = GraceCommand.buildRootCommand (Some args[0])
        let ordinary = root.Parse(args)
        Assert.That(ordinary.Errors, Is.Empty)
        Assert.That(ordinary.GetValue<bool>("--include-deleted"), Is.False)

        let filtered = root.Parse(Array.append args [| option |])
        Assert.That(filtered.Errors, Is.Empty)
        Assert.That(filtered.GetValue<bool>("--include-deleted"), Is.True)

/// Covers reflection-free output format names and parsing used on every CLI invocation.
[<Parallelizable(ParallelScope.All)>]
module OutputFormatTests =
    open Grace.CLI.Common
    open Microsoft.FSharp.Reflection

    /// Verifies output format names list every case, in declaration order.
    [<Test>]
    let ``output format Names match reflected case names`` () =
        OutputFormat.Names
        |> should
            equal
            (FSharpType.GetUnionCases typeof<OutputFormat>
             |> Array.map (fun case -> case.Name))

    /// Verifies every output format parses from its name in any casing.
    [<Test>]
    let ``output format TryParse accepts every name in any casing`` () =
        for format in OutputFormat.All do
            OutputFormat.TryParse(format.Name.ToUpperInvariant())
            |> should equal (Some format)

            OutputFormat.TryParse(format.Name.ToLowerInvariant())
            |> should equal (Some format)

    /// Verifies unknown or missing output format names don't parse.
    [<TestCase("Fancy")>]
    [<TestCase("")>]
    [<TestCase(null)>]
    let ``output format TryParse rejects unknown names`` (value: string) = OutputFormat.TryParse(value) |> should equal None

/// Covers predicting the start bar from arguments, so Grace draws it before building the command tree.
[<Parallelizable(ParallelScope.All)>]
module StartBannerTests =
    open Grace.CLI.GraceCommand

    let private configured () = true
    let private notConfigured () = false

    let private cases =
        [
            TestCaseData([| "branch"; "status" |], PlainStartBanner).SetName("normal output draws the plain bar")
            TestCaseData([| "br"; "status" |], PlainStartBanner).SetName("top-level alias draws the plain bar")
            TestCaseData([| "branch"; "status"; "--output"; "Normal" |], PlainStartBanner).SetName("explicit Normal draws the plain bar")
            TestCaseData([| "branch"; "status"; "--output"; "Verbose" |], VerboseStartBanner).SetName("Verbose draws the timed bar")
            TestCaseData([| "-o=Verbose"; "branch"; "status" |], VerboseStartBanner).SetName("short equals Verbose draws the timed bar")
            TestCaseData([| "branch"; "status"; "--output"; "Json"; "--output"; "Normal" |], NoStartBanner).SetName("repeated output draws no early bar")
            TestCaseData([| "branch"; "status"; "--output"; "Json" |], NoStartBanner).SetName("Json draws no bar")
            TestCaseData([| "branch"; "status"; "--output=Minimal" |], NoStartBanner).SetName("Minimal draws no bar")
            TestCaseData([| "branch"; "status"; "-o"; "Silent" |], NoStartBanner).SetName("Silent draws no bar")
            TestCaseData([| "branch"; "status"; "--output" |], NoStartBanner).SetName("missing output value draws no bar")
            TestCaseData([| "branch"; "status"; "--select"; "Name" |], NoStartBanner).SetName("select draws no bar")
            TestCaseData([| "branch"; "status"; "--help" |], NoStartBanner).SetName("help draws no bar")
            TestCaseData([| "branch"; "-h" |], NoStartBanner).SetName("short help draws no bar")
            TestCaseData([| "branch"; "status"; "--schema" |], NoStartBanner).SetName("schema draws no bar")
            TestCaseData([| "branch"; "status"; "--examples" |], NoStartBanner).SetName("examples draws no bar")
            TestCaseData([| "doctor" |], NoStartBanner).SetName("doctor draws no bar")
            TestCaseData([| "update" |], NoStartBanner).SetName("update draws no bar")
            TestCaseData([| "update"; "--check" |], NoStartBanner).SetName("update --check draws no bar")
            TestCaseData([| "brnch"; "status" |], NoStartBanner).SetName("unknown command draws no early bar")
            TestCaseData(Array.empty<string>, NoStartBanner).SetName("no arguments draws no bar")
            TestCaseData([| "branch"; "status"; "--"; "--help" |], PlainStartBanner).SetName("tokens after the separator are ignored")
            TestCaseData([| "branch"; "status"; "--output:Json" |], NoStartBanner).SetName("colon Json draws no bar")
            TestCaseData([| "branch"; "status"; "-o:Json" |], NoStartBanner).SetName("short colon Json draws no bar")
            TestCaseData([| "branch"; "status"; "-oJson" |], NoStartBanner).SetName("attached short Json draws no bar")
            TestCaseData([| "branch"; "status"; "-oVerbose" |], VerboseStartBanner).SetName("attached short Verbose draws the timed bar")
            TestCaseData([| "branch"; "status"; "--Output"; "Json" |], NoStartBanner).SetName("other-case output Json draws no bar")
            TestCaseData([| "branch"; "status"; "-O"; "Json" |], NoStartBanner).SetName("other-case short output Json draws no bar")
            TestCaseData([| "branch"; "status"; "--Schema" |], NoStartBanner).SetName("other-case schema draws no bar")
            TestCaseData([| "branch"; "status"; "--HELP" |], NoStartBanner).SetName("other-case help draws no bar")
            TestCaseData([| "branch"; "get"; "-do"; "Json" |], NoStartBanner).SetName("bundled short options with output draw no bar")
            TestCaseData([| "branch"; "get"; "-doJson" |], NoStartBanner).SetName("bundled attached output draws no bar")
            TestCaseData([| "branch"; "get"; "@args.rsp" |], NoStartBanner).SetName("response file draws no bar")
            TestCaseData([| "branch"; "get"; "-d" |], PlainStartBanner).SetName("short flag without o draws the plain bar")
            TestCaseData([| "branch"; "create"; "--branch-name"; "FOO" |], PlainStartBanner).SetName("option values containing o draw the plain bar")
        ]

    /// Verifies the start bar predicted for each argument shape when a graceconfig.json exists.
    [<TestCaseSource(nameof cases)>]
    let ``start bar prediction`` (args: string array) (expected: StartBanner) = startBannerFromArgs args configured |> should equal expected

    /// Verifies no early bar is drawn outside a configured repository, where Grace reports the missing configuration instead.
    [<Test>]
    let ``no start bar without a graceconfig`` () =
        startBannerFromArgs [| "branch"; "status" |] notConfigured
        |> should equal NoStartBanner

/// Covers changing only the name part of a declared option, so option values reach commands exactly as typed.
[<Parallelizable(ParallelScope.All)>]
module OptionNameCaseTests =
    open System
    open System.CommandLine
    open Grace.CLI.Text

    /// Looks up the option names a small synthetic command declares, ignoring case.
    let private tryFindDeclaredName (name: string) =
        [| OptionName.Output; OptionName.Message; "--workItemId" |]
        |> Array.tryFind (fun declared -> declared.Equals(name, StringComparison.OrdinalIgnoreCase))

    let private cases =
        [
            TestCaseData([| "-m"; "--Force now works on Windows" |], [| "-m"; "--Force now works on Windows" |])
                .SetName("a split value starting with dashes keeps its case")
            TestCaseData([| "--Message:Fix Login" |], [| "--message:Fix Login" |]).SetName("a colon value keeps its case")
            TestCaseData([| "--Message:Fix=Login" |], [| "--message:Fix=Login" |]).SetName("an equals sign inside a colon value keeps its case")
            TestCaseData([| "--Message=Fix:Login" |], [| "--message=Fix:Login" |]).SetName("a colon inside an equals value keeps its case")
            TestCaseData([| "--Message=" |], [| "--message=" |]).SetName("an empty attached value stays empty")
            TestCaseData([| "--Output"; "Json" |], [| "--output"; "Json" |]).SetName("a split option name uses its declared case")
            TestCaseData([| "--WORKITEMID"; "Ab" |], [| "--workItemId"; "Ab" |]).SetName("a declared mixed-case alias keeps its declared case")
            TestCaseData([| "--Unknown=Value"; "--Other" |], [| "--Unknown=Value"; "--Other" |]).SetName("undeclared names are unchanged")
            TestCaseData([| "--Output"; "Json"; "--"; "--Output"; "--Message=Hi" |], [| "--output"; "Json"; "--"; "--Output"; "--Message=Hi" |])
                .SetName("arguments after the separator are unchanged")
            TestCaseData([| "--"; "--Output" |], [| "--"; "--Output" |]).SetName("a leading separator protects every later argument")
            TestCaseData([| "Branch"; ""; "-O"; "/Help" |], [| "Branch"; ""; "-O"; "/Help" |]).SetName("arguments without two leading dashes are unchanged")
            TestCaseData(Array.empty<string>, Array.empty<string>).SetName("no arguments stay empty")
        ]

    /// Verifies the exact arguments produced for each way a value could be mistaken for an option name.
    [<TestCaseSource(nameof cases)>]
    let ``only declared option names change case`` (args: string array) (expected: string array) =
        let typed = Array.copy args

        ArgumentText.normalizeOptionNames tryFindDeclaredName args
        |> should equal expected

        args |> should equal typed

    let private commitMessages =
        [
            TestCaseData([| "commit"; "-m"; "--Force now works on Windows" |], "--Force now works on Windows")
                .SetName("commit alias with a split dashed message")
            TestCaseData([| "branch"; "commit"; "--message:Fix Login" |], "Fix Login").SetName("commit with a colon message")
            TestCaseData([| "branch"; "commit"; "--Message:Fix=Login" |], "Fix=Login").SetName("commit with an equals sign in a colon message")
            TestCaseData([| "--Output"; "Json"; "branch"; "commit"; "--MESSAGE=Hello" |], "Hello").SetName("commit after a differently cased global option")
            TestCaseData([| "commit"; "-m"; "--Force" |], "--Force").SetName("commit message that names another command's option")
            TestCaseData([| "branch"; "commit"; "--Message"; "--To-Branch-Name" |], "--To-Branch-Name")
                .SetName("commit message after a differently cased option name")
            TestCaseData([| "branch"; "-c"; "delete"; "commit"; "-m"; "--Force" |], "--Force")
                .SetName("commit after an option value that names another command")
            TestCaseData([| "branch"; "commit"; "-m"; "--Message=Hello" |], "Hello").SetName("the selected command's own option is still an option after -m")
        ]

    /// Verifies the message Grace's own commit command parses, without running the command.
    [<TestCaseSource(nameof commitMessages)>]
    let ``commit parses the message exactly as typed`` (args: string array) (expected: string) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(GraceCommand.normalizeArguments args true)

        parseResult.Errors |> should be Empty

        Services.getValueByName<string> parseResult OptionName.Message
        |> should equal expected

    /// Verifies text that is exactly an option's name keeps its case where the parser reads it as another option's value, and
    /// that a name beside it still works in any case. Each command is only parsed, never run.
    [<TestCase("commit|-m|--Output", OptionName.Message, "--Output", "Normal")>]
    [<TestCase("commit|-m|--Message", OptionName.Message, "--Message", "Normal")>]
    [<TestCase("branch|commit|--Message|--Output", OptionName.Message, "--Output", "Normal")>]
    [<TestCase("branch|commit|--Message=|--Output", OptionName.Message, "--Output", "Normal")>]
    [<TestCase("branch|commit|--Message:|--Output", OptionName.Message, "--Output", "Normal")>]
    [<TestCase("commit|-m|--Output|--Output|Json", OptionName.Message, "--Output", "Json")>]
    [<TestCase("--Output|Json|commit|-m|--Output", OptionName.Message, "--Output", "Json")>]
    [<TestCase("--Source|--Output|commit|-m|Hi", OptionName.Source, "--Output", "Normal")>]
    [<TestCase("connect|-fn|--Output", OptionName.RepositoryName, "--Output", "Normal")>]
    [<TestCase("commit|-m|-m|--Output|Json", OptionName.Message, "-m", "Json")>]
    [<TestCase("commit|-m|--Source|--Output|Json", OptionName.Message, "--Source", "Json")>]
    [<TestCase("commit|-m|Hi|--Output|Json", OptionName.Message, "Hi", "Json")>]
    [<TestCase("commit|--Message=Hi|--Output|Json", OptionName.Message, "Hi", "Json")>]
    [<TestCase("connect|-nf|--Output|Json", OptionName.RepositoryName, "f", "Json")>]
    [<TestCase("connect|-n|Hi|-f|--Output|Json", OptionName.RepositoryName, "Hi", "Json")>]
    [<TestCase("branch|get|-n|Hi|--organization-name|--Output|Json", OptionName.RepositoryName, "Hi", "Json")>]
    let ``a value that is exactly an option name keeps its case`` (typed: string) (option: string) (text: string) (output: string) =
        let args = GraceCommand.normalizeArguments (typed.Split('|')) true
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(args)

        parseResult.Errors |> should be Empty

        Services.getValueByName<string> parseResult option |> should equal text

        Services.getValueByName<string> parseResult OptionName.Output
        |> should equal output

    /// Verifies that a name declared by both the root and a command follows the parser: the root's option applies before the
    /// command, and the command's applies after it. Here the root's `--source` requires a value and the command's doesn't.
    /// This checks only the text of the arguments.
    [<TestCase("--Source|--Output|authorize|grant-role", "--source|--Output|authorize|grant-role")>]
    [<TestCase("authorize|--Source|--Output|grant-role", "authorize|--source|--Output|grant-role")>]
    [<TestCase("authorize|grant-role|--Source|--Output|Json", "authorize|grant-role|--source|--output|Json")>]
    let ``a name declared twice follows the option at its position`` (typed: string) (expected: string) =
        GraceCommand.normalizeArguments (typed.Split('|')) true
        |> should equal (expected.Split('|'))

    /// Verifies help still works in any case right after a true/false option. The parser never gives such an option the next
    /// option's name as its value, even when a value is required. Each command is only parsed, never run.
    [<TestCase("repository|delete|--force|--Help")>]
    [<TestCase("maintenance|list-contents|--list-files|--Help")>]
    let ``help after a true or false option works in any case`` (typed: string) =
        let args = GraceCommand.normalizeArguments (typed.Split('|')) true
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(args)

        Assert.That(parseResult.Action, Is.InstanceOf<System.CommandLine.Help.HelpAction>())

    /// Verifies every long option Grace declares still works in uppercase on the command that declares it.
    [<Test>]
    let ``every declared option name works in uppercase on its own command`` () =
        let rec check (path: string array) (command: Command) =
            [
                for option in command.Options do
                    for name in Seq.append [ option.Name ] option.Aliases do
                        if name.StartsWith("--", StringComparison.Ordinal) then
                            let actual = GraceCommand.normalizeArguments (Array.append path [| name.ToUpperInvariant() |]) true

                            if actual <> Array.append path [| name |] then
                                yield $"""{String.Join(" ", path)} {name}: got {String.Join(" ", actual)}"""

                for subcommand in command.Subcommands do
                    yield! check (Array.append path [| subcommand.Name |]) subcommand
            ]

        check Array.empty GraceCommand.fullRootCommand.Value |> should be Empty

    let private aliasCases =
        [
            TestCaseData([| "Commit"; "-m"; "Hi" |], [| "branch"; "commit"; "-m"; "Hi" |]).SetName("a leading alias expands")
            TestCaseData([| "--Output"; "json"; "status" |], [| "--output"; "Json"; "branch"; "status" |]).SetName("an alias after a global option expands")
            TestCaseData([| "--source="; "commit"; "status" |], [| "--source="; "commit"; "branch"; "status" |])
                .SetName("an alias name after an option ending in an equals sign is text")
            TestCaseData([| "status"; "--"; "Commit" |], [| "branch"; "status"; "--"; "Commit" |]).SetName("only the alias before the separator expands")
            TestCaseData([| "--"; "commit" |], [| "--"; "commit" |]).SetName("an alias name after a leading separator is text")
            TestCaseData([| "--output"; "Json"; "--"; "Status"; "--Force" |], [| "--output"; "Json"; "--"; "Status"; "--Force" |])
                .SetName("an alias name after an option and a separator is text")
            TestCaseData([| "branch"; "commit"; "-m"; "status" |], [| "branch"; "commit"; "-m"; "status" |]).SetName("an alias name used as a message is text")
        ]

    /// Verifies built-in aliases expand only where Grace reads a command, on both platform policies.
    [<TestCaseSource(nameof aliasCases)>]
    let ``aliases expand only before the separator`` (args: string array) (expected: string array) =
        GraceCommand.normalizeArguments args true |> should equal expected

    /// Verifies platforms with case-sensitive names also leave text after the separator alone.
    [<Test>]
    let ``case-sensitive policy leaves an alias name after the separator`` () =
        GraceCommand.normalizeArguments [| "--"; "commit" |] false
        |> should equal [| "--"; "commit" |]

    /// Verifies help and version still work in any case, since the root command declares them.
    [<TestCase("--HELP", "--help")>]
    [<TestCase("--Version", "--version")>]
    [<TestCase("--Schema", "--schema")>]
    let ``root options work in any case`` (typed: string) (expected: string) =
        GraceCommand.normalizeOptionNameCase [| typed |] true
        |> should equal [| expected |]

    /// Verifies platforms with case-sensitive names keep accepting only `--OUTPUT=value` in another case.
    [<Test>]
    let ``case-sensitive policy changes only the output equals form`` () =
        GraceCommand.normalizeOptionNameCase [| "branch"; "--Message=Hi"; "--OUTPUT=Json"; "--"; "--OUTPUT=Json" |] false
        |> should equal [| "branch"; "--Message=Hi"; "--output=Json"; "--"; "--OUTPUT=Json" |]

/// Covers recognizing a request for JSON from the arguments, which decides how Grace prints errors.
[<Parallelizable(ParallelScope.All)>]
module JsonOutputRequestTests =
    open System.CommandLine
    open System.CommandLine.Parsing
    open Grace.CLI.Text

    /// Builds a throwaway command with only an output option and a message option.
    let private syntheticRoot () =
        let output = Option<string>(OptionName.Output, [| "-o" |])
        let message = Option<string>(OptionName.Message, [| "-m" |])
        let root = RootCommand()
        root.Options.Add output
        root.Options.Add message
        root, output

    /// Checks the error decision after in-memory response expansion and dispatches valid input to a fake handler.
    [<TestCase("Json", true)>]
    [<TestCase("Normal", false)>]
    let ``response output reaches the handler and controls parse errors`` (value: string) (expected: bool) =
        let root = RootCommand()
        let output = Common.Options.createOutputOption false
        root.Options.Add output
        let mutable received = None

        root.SetAction(fun (result: ParseResult) ->
            received <- Some(result.GetValue(output))
            17)

        let configuration = ParserConfiguration()

        configuration.ResponseFileTokenReplacer <-
            TryReplaceToken(fun _ tokens _ ->
                tokens <- [| "--output"; value |]
                true)

        let invalid = [| "--bogus"; "@demo" |]
        let failed = root.Parse(invalid, configuration)
        Assert.That(failed.Errors.Count, Is.EqualTo(1))
        Assert.That(failed.GetValue(output), Is.EqualTo(value))
        Assert.That(GraceCommand.requestsJsonErrors Set.empty invalid failed, Is.EqualTo(expected))

        let args = [| "@demo" |]
        let parsed = root.Parse(args, configuration)
        Assert.That(parsed.Errors, Is.Empty)
        Assert.That(parsed.Invoke(), Is.EqualTo(17))
        Assert.That(received, Is.EqualTo(Some value))
        Assert.That(GraceCommand.requestsJsonErrors Set.empty args parsed, Is.EqualTo(expected))

    /// Uses the global option's validation policy without invoking any command.
    [<TestCase("--output:jSoN")>]
    [<TestCase("-o:jSoN")>]
    [<TestCase("-ojSoN")>]
    let ``mixed case Json parses on Windows`` (token: string) =
        for ignoreCase in [ true; false ] do
            let root = RootCommand()
            let output = Common.Options.createOutputOption ignoreCase
            root.Options.Add output
            let args = GraceCommand.normalizeOutputArguments [| token |] ignoreCase
            let parsed = root.Parse(args)

            if ignoreCase then
                Assert.That(parsed.Errors, Is.Empty)
                Assert.That(Common.OutputFormat.TryParse(parsed.GetValue(output)), Is.EqualTo(Some Common.OutputFormat.Json))
                Assert.That(GraceCommand.requestsJsonErrors Set.empty args parsed, Is.True)
            else
                Assert.That(parsed.Errors, Is.Not.Empty)

    /// System.CommandLine can consume an attached-looking token as the value of a preceding message option.
    [<TestCase("-ojSoN")>]
    [<TestCase("-OjSoN")>]
    [<TestCase("-O=json")>]
    [<TestCase("-O=normal")>]
    [<TestCase("--out\u200bput=json")>]
    let ``a split message keeps its case`` (text: string) =
        let root, _ = syntheticRoot ()
        let args = GraceCommand.normalizeOutputArguments [| "-m"; text |] true
        let parsed = root.Parse(args)
        Assert.That(parsed.Errors, Is.Empty)
        Assert.That(parsed.GetValue<string>(OptionName.Message), Is.EqualTo(text))

    /// A bundled output option counts only when the parser assigned it to output.
    [<TestCase("-doJson", true)>]
    [<TestCase("-m=-doJson", false)>]
    let ``bundled output differs from message text`` (token: string) (expected: bool) =
        let root, _ = syntheticRoot ()
        root.Options.Add(Option<bool>("--include-deleted", [| "-d" |]))
        let args = [| "--bogus"; token |]
        Assert.That(GraceCommand.requestsJsonErrors Set.empty args (root.Parse(args)), Is.EqualTo(expected))

    /// In a response file, only an output option that the parser accepts asks for JSON. Where names are case-sensitive, `--Output`
    /// isn't one, so its error stays as text.
    [<TestCase("--output", "--bogus", true)>]
    [<TestCase("--Output", "--bogus", false)>]
    [<TestCase("--Output", "-m|-oJson", false)>]
    [<TestCase("--Output", "-m|text|-oJson", true)>]
    let ``a response file asks for Json only through the parser`` (name: string) (typed: string) (expected: bool) =
        let root, _ = syntheticRoot ()
        let expanded = [| name; "Json"; yield! typed.Split('|') |]
        let parsed = root.Parse(expanded)
        Assert.That(parsed.Errors, Is.Not.Empty)
        Assert.That(GraceCommand.requestsJsonErrors (Set.ofList [ 0; 1 ]) expanded parsed, Is.EqualTo(expected))

    /// Text that the parser gave to another option isn't a request for JSON, but a real request beside it still counts.
    [<TestCase("-m -oJson", false)>]
    [<TestCase("-m -OJSON", false)>]
    [<TestCase("-m -oJson -- -oJson", false)>]
    [<TestCase("-m -oJson -o Normal", false)>]
    [<TestCase("-m text -oJson", true)>]
    [<TestCase("-m -oJson -oJson", true)>]
    [<TestCase("-m -oJson --output Json", true)>]
    [<TestCase("-m -oJson --output -oJson", true)>]
    [<TestCase("-m=-oJson --output -oJson", true)>]
    [<TestCase("-m --output Json", true)>]
    [<TestCase("-m -o Json", true)>]
    [<TestCase("-m --select Count", true)>]
    [<TestCase("-m=-- -- --output Json", false)>]
    [<TestCase("-dm -oJson", false)>]
    [<TestCase("-m a --message -oJson", false)>]
    [<TestCase("-m -O:Json", false)>]
    [<TestCase("-dm -oJson -oJson", true)>]
    [<TestCase("-m a --message b -oJson", true)>]
    [<TestCase("-d -oJson", true)>]
    [<TestCase("-m -o:Json", true)>]
    [<TestCase("-t -OJson", false)>]
    [<TestCase("-t -oJson", true)>]
    [<TestCase("--required-flag -oJson", true)>]
    [<TestCase("--optional-flag -OJson", true)>]
    let ``message text that looks like an output option is not a Json request`` (typed: string) (expected: bool) =
        let root, _ = syntheticRoot ()
        root.Options.Add(Option<string>(OptionName.Select))
        root.Options.Add(Option<bool>("--include-deleted", [| "-d" |]))
        root.Options.Add(Option<string>("--tag", [| "-t" |], Arity = ArgumentArity.ZeroOrOne))
        root.Options.Add(Option<System.Nullable<bool>>("--required-flag", Arity = ArgumentArity.ExactlyOne))
        root.Options.Add(Option<System.Nullable<bool>>("--optional-flag"))
        let args = [| "--bogus"; yield! typed.Split(' ') |]
        let parsed = root.Parse(args)
        Assert.That(parsed.Errors, Is.Not.Empty)
        Assert.That(GraceCommand.requestsJsonErrors Set.empty args parsed, Is.EqualTo(expected))

    let private jsonForms =
        [
            [| "--output"; "Json" |]
            [| "--output=Json" |]
            [| "--output:Json" |]
            [| "-o"; "Json" |]
            [| "-o=Json" |]
            [| "-o:Json" |]
            [| "-oJson" |]
        ]
        |> List.map (fun form ->
            let name = System.String.Join(" ", form)

            TestCaseData(box form).SetName($"Json requested with {name}"))

    /// Verifies every form System.CommandLine reads as Json is also recognized from the arguments, before and after an
    /// unknown option.
    [<TestCaseSource(nameof jsonForms)>]
    let ``each accepted Json form is recognized`` (form: string array) =
        let root, output = syntheticRoot ()

        root.Parse(form).GetValue(output) |> should equal "Json"

        ArgumentText.requestsJson form |> should equal true

        ArgumentText.requestsJson (Array.append [| "--bogus" |] form)
        |> should equal true

        ArgumentText.requestsJson (Array.append form [| "--bogus" |])
        |> should equal true

    let private otherRequests =
        [
            TestCaseData([| "--output"; "-oJson" |], true).SetName("Json after an output option without a value")
            TestCaseData([| "-OJSON" |], true).SetName("Json in another case")
            TestCaseData([| "--select"; "Name" |], true).SetName("select asks for Json")
            TestCaseData([| "--select=Name" |], true).SetName("select equals asks for Json")
            TestCaseData([| "--select:Name" |], true).SetName("select colon asks for Json")
            TestCaseData([| "branch"; "get" |], false).SetName("no output option")
            TestCaseData([| "--output:Normal" |], false).SetName("colon Normal")
            TestCaseData([| "-oNormal" |], false).SetName("attached Normal")
            TestCaseData([| "-o:Jsonish" |], false).SetName("unknown value starting with Json")
            TestCaseData([| "--outputJson" |], false).SetName("long names take no attached value")
            TestCaseData([| "--output-file"; "Json" |], false).SetName("a longer option name")
            TestCaseData([| "--output" |], false).SetName("missing output value")
            TestCaseData([| "branch"; "Json" |], false).SetName("Json as an ordinary argument")
            TestCaseData([| "--"; "--output"; "Json" |], false).SetName("split Json after the separator")
            TestCaseData([| "--"; "-oJson" |], false).SetName("attached Json after the separator")
            TestCaseData([| "--output"; "--"; "Json" |], false).SetName("separator before the value")
            TestCaseData(Array.empty<string>, false).SetName("empty arguments")
            TestCaseData(null, false).SetName("null arguments")
        ]

    /// Verifies the remaining argument shapes, so Normal output and text after `--` never turn on JSON errors.
    [<TestCaseSource(nameof otherRequests)>]
    let ``other argument shapes`` (args: string array) (expected: bool) = ArgumentText.requestsJson args |> should equal expected

/// Covers the Branch and Repository commands that change one boolean setting. These tests only parse, so no handler runs.
[<Parallelizable(ParallelScope.All)>]
module BooleanSettingParsingTests =
    open System
    open System.CommandLine
    open System.CommandLine.Invocation

    let private branchSettings =
        [
            "enable-assign"
            "enable-promotion"
            "enable-commit"
            "enable-checkpoints"
            "enable-save"
            "enable-tag"
            "enable-external"
            "enable-auto-rebase"
        ]
        |> List.map (fun command -> "branch", command, "--enabled")

    let private repositorySettings =
        [
            "repository", "set-anonymous-access", "--anonymous-access"
            "repository", "set-allows-large-files", "--allows-large-files"
            "repository", "set-record-saves", "--record-saves"
        ]

    /// Shares the same commands and option names with the introspection tests.
    let internal settings = branchSettings @ repositorySettings

    /// Parses one setting command with the supplied option tokens.
    let private parse (group, command, _) optionTokens = GraceCommand.fullRootCommand.Value.Parse(Array.append [| group; command |] optionTokens)

    /// Reads the parse error messages, so a failed assertion names them.
    let private errorMessages (parseResult: ParseResult) = parseResult.Errors |> Seq.map (fun error -> error.Message) |> Seq.toList

    /// Verifies that leaving out the value is a parse error that names the option. The parser then selects its own error
    /// action, so the command's handler never sends a request.
    [<Test>]
    let ``setting commands without a value name the missing option`` () =
        for (_, command, optionName) as setting in settings do
            let parseResult = parse setting [||]

            Assert.That(parseResult.Errors, Has.Count.EqualTo(1), command)
            Assert.That(parseResult.Errors[0].Message, Does.Contain(optionName), command)
            Assert.That(parseResult.Action, Is.InstanceOf<ParseErrorAction>(), command)

    /// Verifies that both explicit values still reach the command unchanged.
    [<TestCase("true", true)>]
    [<TestCase("false", false)>]
    let ``setting commands keep an explicit value`` (value: string, expected: bool) =
        for (_, command, optionName) as setting in settings do
            for tokens in [ [| optionName; value |]; [| $"{optionName}={value}" |] ] do
                let parseResult = parse setting tokens

                Assert.That(errorMessages parseResult, Is.Empty, command)
                Assert.That(parseResult.GetValue<Nullable<bool>>(optionName), Is.EqualTo(expected), command)
                Assert.That(parseResult.Action, Is.SameAs(parseResult.CommandResult.Command.Action), command)

    /// Verifies that a bare `--enabled` still means true on the Branch commands.
    [<Test>]
    let ``bare enabled flag turns the Branch feature on`` () =
        for (_, command, optionName) as setting in branchSettings do
            let parseResult = parse setting [| optionName |]

            Assert.That(errorMessages parseResult, Is.Empty, command)
            Assert.That(parseResult.GetValue<Nullable<bool>>(optionName), Is.EqualTo(true), command)

    /// Verifies that the Repository commands still reject their option when it has no value.
    [<Test>]
    let ``bare Repository setting option stays an error`` () =
        for (_, command, optionName) as setting in repositorySettings do
            let parseResult = parse setting [| optionName |]

            Assert.That(parseResult.Errors, Has.Count.EqualTo(1), command)
            Assert.That(parseResult.Errors[0].Message, Does.Contain(optionName), command)
            Assert.That(parseResult.Action, Is.InstanceOf<ParseErrorAction>(), command)
