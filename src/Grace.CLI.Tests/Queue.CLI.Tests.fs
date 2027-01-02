namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Parameters.Queue
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Queue
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Groups queue command coverage for the CLI test project.
[<NonParallelizable>]
module QueueCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private branchId = Guid.NewGuid()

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

    /// Verifies that queue enqueue rejects invalid promotion set id.
    [<Test>]
    let ``queue enqueue rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "queue"
                        "enqueue"
                        "--branch-id"
                        branchId.ToString()
                        "--promotion-set"
                        "not-a-guid"
                    |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Check the SDK request bodies for status, pause/resume, enqueue and dequeue without sending them.
    [<Test>]
    let ``queue requests keep branch and promotion set IDs without a work item`` () =
        let branch = branchId.ToString()
        let promotion = Guid.NewGuid().ToString()

        /// Read the content produced by the same serializer used by the SDK.
        let check request expectedPromotion =
            use content = createJsonContent request
            use document = JsonDocument.Parse(content.ReadAsStringAsync().GetAwaiter().GetResult())
            let body = document.RootElement
            body.GetProperty("TargetBranchId").GetString() |> should equal branch
            body.TryGetProperty("WorkItemId") |> fst |> should equal false

            match expectedPromotion with
            | Some id -> body.GetProperty("PromotionSetId").GetString() |> should equal id
            | None -> body.TryGetProperty("PromotionSetId") |> fst |> should equal false

        check (QueueStatusParameters(TargetBranchId = branch)) None
        check (QueueActionParameters(TargetBranchId = branch)) None
        check (EnqueueParameters(TargetBranchId = branch, PromotionSetId = promotion)) (Some promotion)
        check (PromotionSetActionParameters(TargetBranchId = branch, PromotionSetId = promotion)) (Some promotion)

    /// Verifies that queue dequeue rejects invalid promotion set id.
    [<Test>]
    let ``queue dequeue rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "queue"
                        "dequeue"
                        "--branch-id"
                        branchId.ToString()
                        "--promotion-set"
                        "not-a-guid"
                    |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    let private promotionSetId = Guid.NewGuid()

    /// Builds the answer the PromotionQueue actor gives after it stores an event.
    let private applied eventType : GraceResult<string> =
        Ok(
            (GraceReturnValue.Create "Promotion queue command succeeded." "queue-output")
                .enhance(nameof PromotionQueueEventType, getDiscriminatedUnionFullName eventType)
        )

    /// Builds the server's answer when it skips a queue action without storing an event.
    let private skipped (command: string) : GraceResult<string> =
        if command = "enqueue" then
            Ok((GraceReturnValue.Create "The PromotionSet is already queued." "queue-output").enhance(nameof BranchId, branchId))
        else
            let commandName = if command = "resume" then "Resume" else "Pause"
            Ok(GraceReturnValue.Create $"{commandName} skipped because no caller-visible queue work exists." "queue-output")

    let private rejected: GraceResult<string> = Error(GraceError.Create "The server said no." "queue-output")

    /// Gives the line each command prints when the server did what was asked, and the event behind it.
    let private success command =
        match command with
        | "pause" -> "Queue paused.", Paused
        | "resume" -> "Queue resumed.", Resumed
        | "enqueue" -> $"Enqueued promotion set {promotionSetId}", PromotionSetEnqueued promotionSetId
        | _ -> $"Dequeued promotion set {promotionSetId}", PromotionSetDequeued promotionSetId

    /// Runs one queue handler and renderOutput with a made-up answer in place of the request. Returns the exit code and stdout.
    /// Every ID is explicit, so the handler reads no Grace configuration and looks nothing up.
    let private run command (outputArguments: string array) (answer: GraceResult<string>) =
        // A successful answer passes through Grace's JSON, as it does on its way from the server.
        let answer =
            answer
            |> Result.map (fun value -> deserialize<GraceReturnValue<string>>(serialize value))

        let commandArguments =
            [|
                if command = "enqueue" || command = "dequeue" then
                    "--promotion-set"
                    promotionSetId.ToString()
            |]

        let parseResult =
            Array.concat
                [
                    outputArguments
                    [| "queue"; command; "--branch-id"; branchId.ToString() |]
                    commandArguments
                ]
            |> withIds
            |> GraceCommand.fullRootCommand.Value.Parse

        parseResult.Errors.Count |> should equal 0
        let mutable requests = 0

        /// Counts the request and gives the made-up answer.
        let send _ =
            requests <- requests + 1
            Task.FromResult answer

        let originalOut = Console.Out
        let originalAnsiConsole = AnsiConsole.Console
        use writer = new StringWriter()

        try
            Console.SetOut(writer)
            // Spectre.Console's default enrichers turn color back on when GITHUB_ACTIONS is set, even with AnsiSupport.No.
            let settings = AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput(writer))
            settings.Enrichment <- ProfileEnrichment(UseDefaultEnrichers = false)
            let console = AnsiConsole.Create(settings)
            console.Profile.Width <- 500
            AnsiConsole.Console <- console

            let result =
                match command with
                | "pause" -> QueueCommand.pauseHandler send parseResult
                | "resume" -> QueueCommand.resumeHandler send parseResult
                | "enqueue" -> QueueCommand.enqueueHandler send parseResult
                | _ -> QueueCommand.dequeueHandler send parseResult

            let exitCode = result.GetAwaiter().GetResult() |> Common.renderOutput parseResult

            requests |> should equal 1
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalAnsiConsole

    /// Splits captured output into its nonblank lines.
    let private lines (output: string) = output.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

    /// Verifies that a rejected request prints the error once, prints nothing else, and fails.
    [<Test>]
    let ``queue command prints only the error when the server rejects it``
        ([<Values("pause", "resume", "enqueue", "dequeue")>] command: string)
        ([<Values("Normal", "Minimal")>] output: string)
        =
        let exitCode, stdout = run command [| "--output"; output |] rejected

        lines stdout |> should equal [| "The server said no." |]

        exitCode |> should equal -1

    /// Verifies that a request the server carried out still prints its success line.
    [<Test>]
    let ``queue command prints its success line when the server did it``
        ([<Values("pause", "resume", "enqueue", "dequeue")>] command: string)
        ([<Values("Normal", "Minimal")>] output: string)
        =
        let line, eventType = success command
        let exitCode, stdout = run command [| "--output"; output |] (applied eventType)
        lines stdout |> should equal [| line |]
        exitCode |> should equal 0

    /// A successful string reply has no Status field. Verbose diagnostics must leave the JSON selection error intact.
    [<Test>]
    let ``queue Verbose selection emits only JSON after success`` ([<Values("pause", "resume", "enqueue", "dequeue")>] command: string) =
        let _, eventType = success command
        let exitCode, stdout = run command [| "--output"; "Verbose"; "--select"; "Status" |] (applied eventType)
        exitCode |> should equal -1
        use selected = JsonDocument.Parse(stdout)
        selected.RootElement.GetProperty("Error").GetString() |> should contain "Status"

    /// Verifies that a skipped pause, resume or enqueue prints the server's own message and still exits with 0.
    [<Test>]
    let ``queue prints the server message when it skips an action``
        ([<Values("pause", "resume", "enqueue")>] command: string)
        ([<Values("Normal", "Minimal")>] output: string)
        =
        let answer = skipped command
        let exitCode, stdout = run command [| "--output"; output |] answer

        match answer with
        | Ok value -> lines stdout |> should equal [| value.ReturnValue |]
        | Error error -> Assert.Fail(error.Error)

        exitCode |> should equal 0

    /// Dequeue rejects a missing entry. Only pause, resume and enqueue can succeed without storing an event.
    let private queueOutcomes =
        [
            for command in [ "pause"; "resume"; "enqueue"; "dequeue" ] do
                yield TestCaseData(command, "applied")
                yield TestCaseData(command, "rejected")

                if command <> "dequeue" then
                    yield TestCaseData(command, "skipped")
        ]

    /// Verifies the Verbose message and exit code, clean JSON and select output, and empty Silent output.
    [<TestCaseSource(nameof queueOutcomes)>]
    let ``queue command reports the outcome in Verbose, JSON, select and Silent output`` (command: string) (kind: string) =
        let answer =
            match kind with
            | "applied" -> applied (snd (success command))
            | "skipped" -> skipped command
            | _ -> rejected

        let propertyName, expectedText, expectedExitCode =
            match answer with
            | Ok value -> "ReturnValue", value.ReturnValue, 0
            | Error error -> "Error", error.Error, -1

        let verboseExitCode, verboseStdout = run command [| "--output"; "Verbose" |] answer
        verboseExitCode |> should equal expectedExitCode
        let successLine, _ = success command
        let expectedLine = if kind = "applied" then successLine else expectedText

        // Verbose also prints the parsed command and diagnostics around the action's message.
        lines verboseStdout
        |> Array.filter (fun line -> line = successLine || line = expectedLine)
        |> should equal [| expectedLine |]

        let silentExitCode, silentStdout = run command [| "--output"; "Silent" |] answer
        silentStdout |> should equal String.Empty
        silentExitCode |> should equal expectedExitCode

        let jsonExitCode, jsonStdout = run command [| "--output"; "Json" |] answer
        jsonExitCode |> should equal expectedExitCode
        use json = JsonDocument.Parse(jsonStdout)

        json.RootElement.GetProperty(propertyName).GetString()
        |> should equal expectedText

        // A successful action returns plain text with no Status property. Rejections keep their original error.
        let selectExitCode, selectStdout = run command [| "--select"; "Status" |] answer
        selectExitCode |> should equal -1
        use selected = JsonDocument.Parse(selectStdout)

        selected.RootElement.ValueKind |> should equal JsonValueKind.Object
