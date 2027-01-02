namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Common
open Grace.Types.Automation
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.CommandLine.Parsing
open System.IO
open System.Text.Json

/// Groups agent command coverage for the CLI test project.
[<NonParallelizable>]
module AgentCommandTests =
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

    /// Runs the supplied action with ids and silent applied.
    let private withIdsAndSilent (args: string array) = args |> Array.append [| "--output"; "Silent" |] |> withIds

    /// Invokes the parsed CLI command for test scenarios.
    let private invoke (args: string array) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(args)
        parseResult.Invoke()

    /// Captures plain text and Spectre output for a command action.
    let private captureOutput (action: unit -> int) =
        use writer = new StringWriter()
        let originalOut = Console.Out
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        let originalAnsiConsole = AnsiConsole.Console

        try
            Console.SetOut(writer)
            AnsiConsole.Console <- AnsiConsole.Create(settings)
            let exitCode = action ()
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalAnsiConsole

    /// Runs the supplied action with temp dir applied.
    let private withTempDir (action: string -> unit) =
        let tempDir = Path.Combine(Path.GetTempPath(), $"grace-agent-tests-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempDir) |> ignore
        let originalDir = Environment.CurrentDirectory

        try
            Environment.CurrentDirectory <- tempDir
            resetConfiguration ()
            action tempDir
        finally
            Environment.CurrentDirectory <- originalDir
            resetConfiguration ()

            if Directory.Exists(tempDir) then
                try
                    Directory.Delete(tempDir, true)
                with _ ->
                    ()

    /// Writes local state needed by the test scenario.
    let private writeLocalState (root: string) (agentId: Guid) (sessionId: string) (workItemId: string) =
        let graceDirectory = Path.Combine(root, ".grace")

        Directory.CreateDirectory(graceDirectory) |> ignore

        let json =
            sprintf
                """{
  "AgentId": "%s",
  "AgentDisplayName": "Codex",
  "Source": "codex",
  "ActiveSessionId": "%s",
  "ActiveWorkItemIdOrNumber": "%s",
  "ActivePromotionSetId": "",
  "LastOperationId": "op-1",
  "LastCorrelationId": "corr-1",
  "LastUpdatedAtUtc": "2026-02-27T00:00:00Z"
}"""
                (agentId.ToString())
                sessionId
                workItemId

        File.WriteAllText(Path.Combine(graceDirectory, "agent-session-state.json"), json)

    /// Verifies that agent add summary rejects invalid work item id.
    [<Test>]
    let ``agent add-summary rejects invalid work item id`` () =
        let missingSummary = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.md")

        let exitCode =
            invoke (
                withIdsAndSilent
                    [|
                        "agent"
                        "add-summary"
                        "--work-item-id"
                        "not-a-guid"
                        "--summary-file"
                        missingSummary
                    |]
            )

        exitCode |> should equal -1

    /// Verifies that agent add summary rejects missing summary file.
    [<Test>]
    let ``agent add-summary rejects missing summary file`` () =
        let missingSummary = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.md")

        let exitCode =
            invoke (
                withIdsAndSilent
                    [|
                        "agent"
                        "add-summary"
                        "--work-item-id"
                        Guid.NewGuid().ToString()
                        "--summary-file"
                        missingSummary
                    |]
            )

        exitCode |> should equal -1

    /// Verifies that agent bootstrap succeeds without repository config.
    [<Test>]
    let ``agent bootstrap succeeds without repository config`` () =
        withTempDir (fun root ->
            let agentId = Guid.NewGuid()

            let exitCode =
                invoke
                    [|
                        "agent"
                        "bootstrap"
                        "--agent-id"
                        agentId.ToString()
                        "--display-name"
                        "Codex"
                        "--output"
                        "Silent"
                    |]

            exitCode |> should equal 0

            File.Exists(Path.Combine(root, ".grace", "agent-session-state.json"))
            |> should equal true)

    /// Writes the configuration of a directory that is connected to a made-up Repository.
    let private writeConnectedConfiguration (root: string) =
        let graceDirectory = Path.Combine(root, ".grace")

        Directory.CreateDirectory(graceDirectory) |> ignore

        GraceConfiguration(
            OwnerId = ownerId,
            OwnerName = "guide-owner",
            OrganizationId = organizationId,
            OrganizationName = "guide-organization",
            RepositoryId = repositoryId,
            RepositoryName = "guide-repository",
            BranchId = Guid.NewGuid(),
            BranchName = "guide-branch"
        )
        |> saveConfigFile (Path.Combine(graceDirectory, "graceconfig.json"))

    /// Reads the content of every file outside .grace, by path.
    let private filesOutsideGrace (root: string) =
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(root, path), File.ReadAllText(path))
        |> Array.filter (fun (path, _) -> not (path.StartsWith($".grace{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        |> Array.sort

    /// Captures the public CLI entry point for existing command tests.
    let private runWithCapturedOutput args = captureOutput (fun () -> TestUserDirectory.runMain args)

    /// Exercises the bootstrap action in a temporary directory without starting the CLI or running startup services.
    let private captureBootstrap (args: string array) =
        let parsed = GraceCommand.fullRootCommand.Value.Parse(args)
        Assert.That(parsed.Errors, Is.Empty)

        captureOutput (fun () ->
            (Grace.CLI.Command.AgentCommand.Bootstrap()).InvokeAsync(parsed, System.Threading.CancellationToken.None).GetAwaiter().GetResult())

    /// Runs bootstrap with JSON output and returns its ReturnValue. Fails if stdout holds anything but one JSON document.
    let private bootstrapJson (args: string array) =
        let exitCode, output = captureBootstrap (Array.append [| "agent"; "bootstrap"; "--output"; "Json" |] args)

        exitCode |> should equal 0
        use document = JsonDocument.Parse(output)

        document.RootElement.GetProperty("ReturnValue").Clone()

    /// Checks the source on disk before and after a successful start, capturing the request without contacting a server.
    [<TestCase("codex", "", "codex")>]
    [<TestCase("codex", "cli", "cli")>]
    [<TestCase("", "", "cli")>]
    let ``bootstrap source persists through work start`` (bootstrapSource: string) (startSource: string) (expected: string) =
        withTempDir (fun root ->
            writeConnectedConfiguration root
            let agentId = Guid.NewGuid().ToString()
            let path = Path.Combine(root, ".grace", "agent-session-state.json")

            /// Reads a fresh copy so the assertions reflect what a later command would load.
            let readState () =
                use document = JsonDocument.Parse(File.ReadAllText(path))
                document.RootElement.Clone()

            bootstrapJson
                [|
                    "--agent-id"
                    agentId
                    "--display-name"
                    "Codex"
                    if bootstrapSource <> "" then
                        "--source"
                        bootstrapSource
                |]
            |> ignore

            (readState ()).GetProperty("Source").GetString()
            |> should equal (if bootstrapSource = "" then "cli" else bootstrapSource)

            resetConfiguration ()

            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "agent"
                        "work"
                        "start"
                        "--work-item-id"
                        "42"
                        "--output"
                        "Silent"
                        if startSource <> "" then
                            "--source"
                            startSource
                    |]
                )

            Assert.That(parsed.Errors, Is.Empty)
            let requests = ResizeArray<StartAgentSessionParameters>()

            /// Return a successful local response with the source the CLI actually sent.
            let captureStart (request: StartAgentSessionParameters) =
                requests.Add(request)

                let result =
                    { AgentSessionOperationResult.Default with
                        Session =
                            { AgentSessionInfo.Default with
                                SessionId = "test-session"
                                Source = request.Source
                                WorkItemIdOrNumber = request.WorkItemIdOrNumber
                            }
                    }

                System.Threading.Tasks.Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

            let result = Grace.CLI.Command.AgentCommand.workStartWith captureStart parsed

            match result.GetAwaiter().GetResult() with
            | Error error -> Assert.Fail(error.Error)
            | Ok _ -> ()

            requests.Count |> should equal 1
            requests[0].RepositoryId |> should equal (repositoryId.ToString())
            requests[0].AgentId |> should equal agentId
            requests[0].WorkItemIdOrNumber |> should equal "42"
            requests[0].Source |> should equal expected
            let saved = readState ()
            saved.GetProperty("ActiveWorkItemIdOrNumber").GetString() |> should equal "42"
            saved.GetProperty("Source").GetString() |> should equal expected)

    /// Splits a guide into its command lines and its prose.
    let private commandsAndProse (guide: string) =
        guide.Split(Environment.NewLine)
        |> Array.partition (fun line -> line.TrimStart().StartsWith("grace ", StringComparison.Ordinal))

    /// Verifies the guide names where the agent is, stays short, and leaves the working directory alone.
    [<Test; Category("BootstrapGuide")>]
    let ``agent bootstrap prints a short guide and changes no files outside .grace`` () =
        withTempDir (fun root ->
            writeConnectedConfiguration root
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), "Project instructions")
            let before = filesOutsideGrace root

            let exitCode, output = captureBootstrap [| "agent"; "bootstrap" |]

            exitCode |> should equal 0

            for name in [ "guide-owner"; "guide-organization"; "guide-repository"; "guide-branch" ] do
                output |> should contain name

            output.TrimEnd().Split(Environment.NewLine).Length
            |> should be (lessThanOrEqualTo 60)

            filesOutsideGrace root |> should equal before

            File.Exists(Path.Combine(root, ".grace", "agent-session-state.json"))
            |> should equal false)

    /// Verifies the CLI accepts every command and option in both guides, and that the guide covers the promised work.
    [<Test; Category("BootstrapGuide")>]
    let ``every command and option in the agent guides exists`` () =
        withTempDir (fun root ->
            let notConnectedGuide = (bootstrapJson [||]).GetProperty("Guide").GetString()

            writeConnectedConfiguration root

            let connectedGuide = (bootstrapJson [||]).GetProperty("Guide").GetString()

            let rootCommand = GraceCommand.fullRootCommand.Value

            /// Parses every command line in a guide, and returns the full names of the commands.
            let commandsIn guide =
                let commands, prose = commandsAndProse guide

                for word in prose |> Array.collect (fun line -> line.Split(' ')) do
                    if word.StartsWith("--", StringComparison.Ordinal) then
                        rootCommand.Options
                        |> Seq.map (fun option -> option.Name)
                        |> Seq.toArray
                        |> should contain word

                commands
                |> Array.map (fun line ->
                    let args = CommandLineParser.SplitCommandLine(line) |> Seq.skip 1 |> Seq.toArray

                    let parseResult = rootCommand.Parse(GraceCommand.normalizeArguments args false)

                    let errors = String.Join("; ", parseResult.Errors |> Seq.map (fun error -> error.Message))

                    Assert.That(errors, Is.Empty, line)

                    let rec path (result: CommandResult) =
                        match result.Parent with
                        | :? CommandResult as parent -> path parent @ [ result.Command.Name ]
                        | _ -> []

                    String.Join(" ", path parseResult.CommandResult))

            let connected = commandsIn connectedGuide

            for command in
                [
                    "branch status"
                    "branch save"
                    "branch commit"
                    "diff commit"
                    "branch rebase"
                    "branch promote"
                    "workitem link ref"
                ] do
                connected |> should contain command

            commandsIn notConnectedGuide |> should contain "connect")

    /// Verifies that saving an identity also returns the guide, in one JSON document that keeps the existing fields.
    [<Test; Category("BootstrapGuide")>]
    let ``agent bootstrap with an identity saves it and returns the guide`` () =
        withTempDir (fun root ->
            writeConnectedConfiguration root
            let before = filesOutsideGrace root
            let agentId = Guid.NewGuid().ToString()

            let result =
                bootstrapJson
                    [|
                        "--agent-id"
                        agentId
                        "--display-name"
                        "Example agent"
                        "--source"
                        "example"
                    |]

            result.GetProperty("Guide").GetString() |> should contain "guide-repository"

            result.GetProperty("Session").GetProperty("AgentId").GetString()
            |> should equal agentId

            use state = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, ".grace", "agent-session-state.json")))

            state.RootElement.GetProperty("AgentId").GetString() |> should equal agentId

            state.RootElement.GetProperty("AgentDisplayName").GetString()
            |> should equal "Example agent"

            state.RootElement.GetProperty("Source").GetString() |> should equal "example"

            filesOutsideGrace root |> should equal before)

    /// Verifies that bootstrap outside a Repository says so, shows how to connect, and creates nothing.
    [<Test; Category("BootstrapGuide")>]
    let ``agent bootstrap shows how to connect when the directory is not connected`` () =
        withTempDir (fun root ->
            let exitCode, output = captureBootstrap [| "agent"; "bootstrap" |]

            exitCode |> should equal 0

            output |> should contain "isn't connected to a Grace Repository"

            output |> should contain "grace connect "

            Directory.GetFileSystemEntries(root) |> should be Empty)

    /// Runs the built CLI without identity options and checks the disconnected guide and the files left on disk.
    [<Test; Category("BootstrapGuide")>]
    let ``built CLI prints one disconnected bootstrap guide without saving an identity`` () =
        withTempDir (fun root ->
            Assert.That(configurationFileExists (), Is.False, "The temporary directory is inside a Grace Repository.")

            let project =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, "project")
                    )
                    .FullName

            let profile =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, "profile")
                    )
                    .FullName

            File.WriteAllText(Path.Combine(project, "example.txt"), "Keep this text.")
            let before = filesOutsideGrace project

            TestUserDirectory.using profile (fun () ->
                let startInfo =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        WorkingDirectory = project,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

                for argument in
                    [
                        "agent"
                        "bootstrap"
                        "--output"
                        "Json"
                    ] do
                    startInfo.ArgumentList.Add(argument)

                TestUserDirectory.addTo startInfo

                for key in
                    [
                        Grace.Shared.Constants.EnvironmentVariables.GraceToken
                        Grace.Shared.Constants.EnvironmentVariables.GraceTokenFile
                        Grace.Shared.Constants.EnvironmentVariables.GraceAuthOidcM2mClientSecret
                    ] do
                    startInfo.Environment.Remove(key) |> ignore

                use cli = Diagnostics.Process.Start(startInfo)
                let output = cli.StandardOutput.ReadToEndAsync()
                let error = cli.StandardError.ReadToEndAsync()

                if not (cli.WaitForExit(60000)) then
                    cli.Kill(true)
                    cli.WaitForExit()
                    Assert.Fail("grace agent bootstrap did not exit within 60 seconds.")

                Assert.That(cli.ExitCode, Is.Zero, error.Result)
                use document = JsonDocument.Parse(output.Result)

                let guide =
                    document
                        .RootElement
                        .GetProperty("ReturnValue")
                        .GetProperty("Guide")
                        .GetString()

                guide
                |> should contain "isn't connected to a Grace Repository"

                guide |> should contain "grace connect "

                Directory.GetFileSystemEntries(project)
                |> should
                    equal
                    [|
                        Path.Combine(project, "example.txt")
                    |]

                filesOutsideGrace project |> should equal before

                Directory.GetFiles(root, "agent-session-state.json", SearchOption.AllDirectories)
                |> should be Empty))

    /// Verifies that bootstrap still rejects part of an identity instead of ignoring it.
    [<Category("BootstrapGuide")>]
    [<TestCase("--agent-id", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("--display-name", "Example agent")>]
    [<TestCase("--source", "example")>]
    let ``agent bootstrap rejects a partial identity`` (option: string) (value: string) =
        withTempDir (fun root ->
            let parsed = GraceCommand.fullRootCommand.Value.Parse([| "agent"; "bootstrap"; option; value |])

            Assert.That(parsed.Errors, Is.Not.Empty)

            Directory.GetFileSystemEntries(root) |> should be Empty)

    /// Verifies that agent work start reports actionable missing config.
    [<Test>]
    let ``agent work start reports actionable missing config`` () =
        withTempDir (fun _ ->
            let exitCode, output = runWithCapturedOutput [| "agent"; "work"; "start"; "--work-item-id"; "42"; "--output"; "Silent" |]

            exitCode |> should equal -1
            output |> should contain "graceconfig.json")

    /// Verifies that agent work start rejects stale local state mismatch.
    [<Test>]
    let ``agent work start rejects stale local state mismatch`` () =
        withTempDir (fun root ->
            writeLocalState root (Guid.NewGuid()) "session-1" "41"

            let exitCode = invoke (withIdsAndSilent [| "agent"; "work"; "start"; "--work-item-id"; "42" |])

            exitCode |> should equal -1)

    /// Verifies that agent work start handles idempotent local replay.
    [<Test>]
    let ``agent work start handles idempotent local replay`` () =
        withTempDir (fun root ->
            writeLocalState root (Guid.NewGuid()) "session-1" "42"

            let exitCode = invoke (withIdsAndSilent [| "agent"; "work"; "start"; "--work-item-id"; "42" |])

            exitCode |> should equal 0)

    /// Verifies that agent work stop is idempotent when no active local session exists.
    [<Test>]
    let ``agent work stop is idempotent when no active local session exists`` () =
        withTempDir (fun _ ->
            let bootstrapExitCode =
                invoke
                    [|
                        "agent"
                        "bootstrap"
                        "--agent-id"
                        Guid.NewGuid().ToString()
                        "--display-name"
                        "Codex"
                        "--output"
                        "Silent"
                    |]

            bootstrapExitCode |> should equal 0

            let stopExitCode = invoke (withIdsAndSilent [| "agent"; "work"; "stop" |])

            stopExitCode |> should equal 0)

    /// Verifies that agent work status rejects stale session override.
    [<Test>]
    let ``agent work status rejects stale session override`` () =
        withTempDir (fun root ->
            writeLocalState root (Guid.NewGuid()) "session-1" "42"

            let exitCode = invoke (withIdsAndSilent [| "agent"; "work"; "status"; "--session-id"; "session-2" |])

            exitCode |> should equal -1)
