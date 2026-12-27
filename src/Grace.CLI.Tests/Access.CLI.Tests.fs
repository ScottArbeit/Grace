namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Parameters.Access
open Grace.Types.Authorization
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.CommandLine.Invocation
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Exercises the permission handlers with synthetic SDK replies and explicit scope IDs.
[<NonParallelizable>]
module PermissionOutputTests =
    let private correlationId = "permission-output-test"
    let private reason = "Rule [read]"
    let private missing = "Branch not found"
    let private progressText = "synthetic progress"

    /// Captures both output writers while the handler checks a single Branch permission.
    let private run (command: string) (format: string) (extraArgs: string array) (reply: GraceResult<PermissionCheckResult>) =
        let branchId = Guid.NewGuid().ToString()

        let parsed =
            (GraceCommand.buildRootCommand (Some "authorize"))
                .Parse(
                    [|
                        "--correlation-id"
                        correlationId
                        "--output"
                        format
                        "authorize"
                        command
                        if command = "check" then
                            yield!
                                [|
                                    "--operation"
                                    "BranchRead"
                                    "--resource"
                                    "branch"
                                |]
                        else
                            yield! [| "read"; "branch" |]
                        "--owner-id"
                        Guid.NewGuid().ToString()
                        "--organization-id"
                        Guid.NewGuid().ToString()
                        "--repository-id"
                        Guid.NewGuid().ToString()
                        "--branch-id"
                        branchId
                        yield! extraArgs
                    |]
                )

        Assert.That(parsed.Errors, Is.Empty)
        let calls = ResizeArray<CheckPermissionParameters>()

        /// Records the request without contacting the server.
        let check parameters =
            calls.Add(parameters)
            Task.FromResult reply

        use writer = new StringWriter()
        let originalOut = Console.Out
        let originalConsole = AnsiConsole.Console

        let settings =
            AnsiConsoleSettings(
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = AnsiConsoleOutput(writer),
                Enrichment = ProfileEnrichment(UseDefaultEnrichers = false)
            )

        // Give progress its own interactive console so an immediate reply still writes to the capture in CI.
        let progressConsole =
            AnsiConsole.Create(
                AnsiConsoleSettings(Ansi = AnsiSupport.Yes, Interactive = InteractionSupport.Yes, Out = settings.Out, Enrichment = settings.Enrichment)
            )

        let progress = progressConsole.Progress(AutoRefresh = false)
        progress.RenderHook <- Func<_, _, _>(fun _ _ -> Text(progressText))

        let handler: AsynchronousCommandLineAction =
            match command with
            | "check" -> Access.CheckPermission(check, progress)
            | "can" -> Access.Can(check, progress)
            | _ -> invalidArg "command" command

        try
            Console.SetOut(writer)
            AnsiConsole.Console <- AnsiConsole.Create(settings)
            AnsiConsole.Console.Profile.Width <- 512

            let code =
                handler
                    .InvokeAsync(parsed, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

            Assert.That(calls, Has.Count.EqualTo(1))
            Assert.That(calls[0].Operation, Is.EqualTo("BranchRead"))
            Assert.That(calls[0].ResourceKind, Is.EqualTo("branch"))
            Assert.That(calls[0].BranchId, Is.EqualTo(branchId))
            Assert.That(calls[0].CorrelationId, Is.EqualTo(correlationId))
            code, writer.ToString()
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalConsole

    /// Builds a successful check. Denial is a decision, so it also exits successfully.
    let private decision allowed = Ok(GraceReturnValue.Create (if allowed then Allowed reason else Denied reason) correlationId)

    /// Minimal prints just the decision. Normal and Verbose keep the reason, including literal brackets.
    [<Test>]
    let ``text reports the decision once``
        ([<Values("check", "can")>] command: string)
        ([<Values("Minimal", "Normal", "Verbose")>] format: string)
        ([<Values>] allowed: bool)
        =
        let code, output = run command format [||] (decision allowed)
        let expected, opposite = if allowed then "Allowed", "Denied" else "Denied", "Allowed"
        Assert.That(code, Is.Zero)
        Assert.That(output.Split(expected).Length - 1, Is.EqualTo(1), output)
        Assert.That(output, Does.Not.Contain(opposite))

        if format = "Minimal" then
            Assert.That(output, Is.EqualTo(expected + Environment.NewLine))
        else
            Assert.That(output, Does.Contain(progressText))
            Assert.That(output, Does.Contain($"{expected}: {reason}"))

    /// Report leaked progress explicitly before checking for other text or a second document.
    let private readJson (output: string) =
        Assert.That(output, Does.Not.Contain(progressText))
        JsonDocument.Parse(output)

    /// Checks the server error and the request it belongs to.
    let private assertMissingBranch (output: string) =
        use doc = readJson output
        let root = doc.RootElement
        Assert.That(root.GetProperty("Error").GetString(), Is.EqualTo(missing))
        Assert.That(root.GetProperty("CorrelationId").GetString(), Is.EqualTo(correlationId))

    /// A missing Branch must stay an error, even though Denied is a successful check.
    [<Test>]
    let ``missing Branch reports one error`` ([<Values("check", "can")>] command: string) ([<Values("Normal", "Minimal", "Json", "Silent")>] format: string) =
        let code, output = run command format [||] (Error(GraceError.Create missing correlationId))
        Assert.That(code, Is.EqualTo(-1))

        match format with
        | "Silent" -> Assert.That(output, Is.Empty)
        | "Json" -> assertMissingBranch output
        | _ ->
            Assert.That(output.Split(missing).Length - 1, Is.EqualTo(1), output)
            Assert.That(output, Does.Not.Contain("Denied"))
            Assert.That(output, Does.Not.Contain("Allowed"))

    /// Verbose prints one human-readable error followed by one detailed error document.
    [<Test>]
    let ``Verbose reports the missing Branch and its details`` ([<Values("check", "can")>] command: string) =
        let code, output = run command "Verbose" [||] (Error(GraceError.Create missing correlationId))
        Assert.That(code, Is.EqualTo(-1))
        let details = output.IndexOf('{')
        Assert.That(details, Is.Positive, output)
        let summary = output.Substring(0, details)
        Assert.That(summary, Does.Contain(progressText))
        Assert.That(summary.Split(missing).Length - 1, Is.EqualTo(1), summary)

        Assert.That(summary, Does.Not.Contain("Allowed"))
        Assert.That(summary, Does.Not.Contain("Denied"))
        assertMissingBranch (output.Substring(details))

    /// A failed request has no decision to project. Preserve the server error as one JSON document.
    [<Test>]
    let ``select preserves the server error`` ([<Values("check", "can")>] command: string) ([<Values("Normal", "Verbose", "Minimal")>] format: string) =
        let code, output = run command format [| "--select"; "denied" |] (Error(GraceError.Create missing correlationId))
        Assert.That(code, Is.EqualTo(-1))
        assertMissingBranch output

    /// Checks the existing JSON union case and reason in a single response.
    [<Test>]
    let ``Json keeps the decision and correlation ID`` ([<Values("check", "can")>] command: string) ([<Values>] allowed: bool) =
        let code, output = run command "Json" [||] (decision allowed)
        Assert.That(code, Is.Zero)
        use doc = readJson output
        let caseName = if allowed then "allowed" else "denied"
        let root = doc.RootElement
        let result = root.GetProperty("ReturnValue")
        Assert.That(result.GetProperty(caseName).GetString(), Is.EqualTo(reason))
        Assert.That(root.GetProperty("CorrelationId").GetString(), Is.EqualTo(correlationId))

    /// Silent must suppress even a successful Denied response.
    [<TestCase("check")>]
    [<TestCase("can")>]
    let ``Silent omits the decision`` command =
        let code, output = run command "Silent" [||] (decision false)
        Assert.That(code, Is.Zero)
        Assert.That(output, Is.Empty)

    /// A selected field replaces the human-readable decision, including in Minimal.
    [<Test>]
    let ``select prints only the selected reason`` ([<Values("check", "can")>] command: string) ([<Values("Normal", "Verbose", "Minimal")>] format: string) =
        let code, output = run command format [| "--select"; "denied" |] (decision false)
        Assert.That(code, Is.Zero)
        use doc = readJson output
        Assert.That(doc.RootElement.GetString(), Is.EqualTo(reason))

    /// The allowed field is valid for this command but absent from a Denied reply.
    [<Test>]
    let ``select preserves a missing field error`` ([<Values("check", "can")>] command: string) ([<Values("Normal", "Verbose", "Minimal")>] format: string) =
        let code, output = run command format [| "--select"; "allowed" |] (decision false)
        Assert.That(code, Is.EqualTo(-1))
        use doc = readJson output
        let root = doc.RootElement
        let error = root.GetProperty("Error").GetString()
        Assert.That(error, Does.Contain("'allowed' was not found in ReturnValue"))
        Assert.That(root.GetProperty("CorrelationId").GetString(), Is.EqualTo(correlationId))
