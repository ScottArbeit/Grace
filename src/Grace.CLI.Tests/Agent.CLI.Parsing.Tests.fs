namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open NUnit.Framework
open System

/// Groups agent command parsing coverage for the CLI test project.
[<Parallelizable(ParallelScope.All)>]
module AgentCommandParsingTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()

    /// Runs the supplied action with ids applied.
    let private withIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
            |]

    /// Verifies that agent add summary accepts guid work item identifier.
    [<Test>]
    let ``agent add-summary accepts guid work item identifier`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds
                    [|
                        "agent"
                        "add-summary"
                        "--work-item-id"
                        (Guid.NewGuid().ToString())
                        "--summary-file"
                        "C:\\temp\\missing-summary.md"
                    |]
            )

        parseResult.Errors.Count |> should equal 0

    /// Verifies that agent add summary refuses both spellings of the removed prompt origin option, and parses without it.
    [<TestCase("--prompt-origin")>]
    [<TestCase("--promptOrigin")>]
    let ``agent add-summary refuses prompt origin as an unknown option`` (optionName: string) =
        let args =
            withIds
                [|
                    "agent"
                    "add-summary"
                    "--work-item-id"
                    "42"
                    "--summary-file"
                    "C:\\temp\\missing-summary.md"
                    "--prompt-file"
                    "C:\\temp\\missing-prompt.md"
                |]

        let withoutOption = GraceCommand.fullRootCommand.Value.Parse(args)

        let withOption = GraceCommand.fullRootCommand.Value.Parse(Array.append args [| optionName; "agent://codex" |])

        withoutOption.Errors.Count |> should equal 0

        withOption.UnmatchedTokens |> should contain optionName

        withOption.Errors |> should not' (be Empty)

    /// Verifies that agent add summary accepts prompt and promotion set options with numeric identifier.
    [<Test>]
    let ``agent add-summary accepts prompt and promotion-set options with numeric identifier`` () =
        let promotionSetId = Guid.NewGuid().ToString()

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds
                    [|
                        "agent"
                        "add-summary"
                        "--work-item-id"
                        "42"
                        "--summary-file"
                        "C:\\temp\\missing-summary.md"
                        "--prompt-file"
                        "C:\\temp\\missing-prompt.md"
                        "--promotion-set-id"
                        promotionSetId
                    |]
            )

        parseResult.Errors.Count |> should equal 0

    /// Verifies which source a new work session gets. An empty explicitSource means --source is omitted.
    [<TestCase("codex", "", "codex")>]
    [<TestCase("codex", "example-agent", "example-agent")>]
    [<TestCase("codex", "cli", "cli")>]
    [<TestCase("", "example-agent", "example-agent")>]
    [<TestCase("", "", "cli")>]
    [<TestCase(null, "", "cli")>]
    let ``agent work start selects the explicit source, then the bootstrap source, then cli``
        (savedSource: string)
        (explicitSource: string)
        (expectedSource: string)
        =
        let args =
            [|
                "work"
                "start"
                "--work-item-id"
                "42"
                if explicitSource <> "" then
                    "--source"
                    explicitSource
            |]

        let parseResult = AgentCommand.Build.Parse(args)

        parseResult.Errors.Count |> should equal 0

        AgentCommand.selectWorkStartSource savedSource parseResult
        |> should equal expectedSource
