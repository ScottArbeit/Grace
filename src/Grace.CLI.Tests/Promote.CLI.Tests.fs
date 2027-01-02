namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Parameters.Branch
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Exercises Promote with in-memory status and SDK replies, without dispatching a command.
[<NonParallelizable>]
module PromoteOutputTests =
    /// Missing and blank messages must skip the handler and honor the selected output format.
    [<Test>]
    let ``promote refuses missing and blank messages before entering the handler``
        ([<Values("Normal", "Json", "Silent")>] format: string)
        ([<Values(null, "", "   ")>] message: string)
        =
        task {
            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "branch"
                        "promote"
                        "--output"
                        format
                        "--correlation-id"
                        "missing-message"
                        if not (isNull message) then
                            "-m"
                            message
                    |]
                )

            Assert.That(parsed.Errors, Is.Empty)
            let mutable calls = 0

            /// Records any attempt to enter the handler without performing its work.
            let handler _ _ =
                calls <- calls + 1
                Task.FromResult(Ok(GraceReturnValue.Create "unexpected" "missing-message"))

            use output = new StringWriter()
            let originalOut, original = Console.Out, AnsiConsole.Console
            let settings = AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput(output))
            settings.Enrichment <- ProfileEnrichment(UseDefaultEnrichers = false)

            try
                Console.SetOut(output)
                AnsiConsole.Console <- AnsiConsole.Create(settings)
                let! exitCode = Branch.runPromoteWith handler parsed
                Assert.That(calls, Is.Zero)
                Assert.That(exitCode, Is.EqualTo(-1))
                let expected = "A message is required for this reference."

                match format with
                | "Normal" -> Assert.That(output.ToString().Trim(), Is.EqualTo(expected))
                | "Json" ->
                    use json = JsonDocument.Parse(output.ToString())
                    Assert.That(json.RootElement.GetProperty("Error").GetString(), Is.EqualTo(expected))
                    Assert.That(json.RootElement.GetProperty("CorrelationId").GetString(), Is.EqualTo("missing-message"))
                | _ -> Assert.That(output.ToString(), Is.Empty)
            finally
                AnsiConsole.Console <- original
                Console.SetOut(originalOut)
        }

    /// Checks the order of the requests, where they stop and which reply reaches the renderer.
    [<Test>]
    let ``promote performs the same work in each output format``
        ([<Values("Normal", "Verbose", "Json", "Minimal", "Silent")>] format: string)
        ([<Values("success", "alias", "empty", "stale", "promote error", "rebase error")>] scenario: string)
        =
        task {
            let correlationId = "promote-output"
            let childId, parentId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let requestedId, returnedId = Guid.NewGuid(), Guid.NewGuid()
            let command = if scenario = "alias" then [| "promote" |] else [| "branch"; "promote" |]

            let args =
                Array.append
                    command
                    [|
                        "-m"
                        "  text  "
                        "--output"
                        format
                        "--owner-id"
                        string (Guid.NewGuid())
                        "--organization-id"
                        string (Guid.NewGuid())
                        "--repository-id"
                        string repositoryId
                        "--branch-id"
                        string childId
                        "--reference-id"
                        string requestedId
                        "--correlation-id"
                        correlationId
                    |]

            let parsed = GraceCommand.fullRootCommand.Value.Parse(GraceCommand.normalizeArguments args false)
            Assert.That(parsed.Errors, Is.Empty)
            Assert.That(parsed.CommandResult.Command.Action, Is.TypeOf<Branch.Promote>())

            let latest = { ReferenceDto.Default with ReferenceId = Guid.NewGuid() }
            let commit = { ReferenceDto.Default with ReferenceId = Guid.NewGuid(); DirectoryId = Guid.NewGuid() }
            let parent = { BranchDto.Default with BranchId = parentId; LatestPromotion = latest }

            let child =
                { BranchDto.Default with
                    BranchId = childId
                    RepositoryId = repositoryId
                    BasedOn = if scenario = "stale" then ReferenceDto.Default else latest
                    LatestCommit = if scenario = "empty" then ReferenceDto.Default else commit
                }

            let calls = ResizeArray<string>()
            let mutable promotion = None
            let mutable rebase = None

            /// Records the request before returning its synthetic reply.
            let reply name value =
                calls.Add(name)
                Task.FromResult(Ok(GraceReturnValue.Create value correlationId))

            /// Refuses only the selected write so later requests reveal a missed error.
            let write name (value: GraceReturnValue<string>) =
                calls.Add(name)

                Task.FromResult(
                    if scenario = name + " error" then
                        Error(GraceError.Create scenario correlationId)
                    else
                        Ok value
                )

            use output = new StringWriter()
            let originalOut, originalConsole = Console.Out, AnsiConsole.Console
            let settings = AnsiConsoleSettings()
            settings.Out <- AnsiConsoleOutput(output)

            try
                Console.SetOut(output)
                AnsiConsole.Console <- AnsiConsole.Create(settings)

                let promote =
                    Branch.promotionHandlerWith
                        (fun () ->
                            calls.Add("status")
                            Task.FromResult(GraceStatus.Default))
                        (fun _ -> reply "branch" child)
                        (fun _ -> reply "parent" parent)
                        (fun _ -> reply "references" (Seq.singleton commit))
                        (fun request ->
                            promotion <- Some request

                            write "promote" ((GraceReturnValue.Create "promoted" correlationId).enhance("ReferenceId", returnedId)))
                        (fun request ->
                            rebase <- Some request
                            write "rebase" (GraceReturnValue.Create "rebased" correlationId))

                let mutable replyFromHandler = None

                /// Capture the reply before the command renders it, preserving the existing SDK assertions.
                let handler (request: System.CommandLine.ParseResult) (message: string) =
                    task {
                        Assert.That(request, Is.SameAs(parsed))
                        Assert.That(message, Is.EqualTo("  text  "))
                        let! result = promote request message
                        replyFromHandler <- Some result
                        return result
                    }

                let! exitCode = Branch.runPromoteWith handler parsed
                let result = replyFromHandler.Value

                let expectedSteps, expectedError =
                    match scenario with
                    | "empty" -> 3, Some(BranchError.getErrorMessage BranchError.PromotionNotAvailableBecauseThereAreNoPromotableReferences)
                    | "stale" -> 4, Some(BranchError.getErrorMessage BranchError.BranchIsNotBasedOnLatestPromotion)
                    | "promote error" -> 5, Some scenario
                    | "rebase error" -> 6, Some scenario
                    | _ -> 6, None

                let steps = [| "status"; "branch"; "parent"; "references"; "promote"; "rebase" |]

                Assert.That(calls.ToArray(), Is.EqualTo(steps[.. expectedSteps - 1]))

                if expectedSteps >= 5 then
                    let request: PromoteParameters = promotion.Value
                    Assert.That(request.BranchId, Is.EqualTo(string parentId))
                    Assert.That(request.SourceBranchId, Is.EqualTo(childId))
                    Assert.That(request.DirectoryVersionId, Is.EqualTo(commit.DirectoryId))
                    Assert.That(request.Message, Is.EqualTo("text"))
                    Assert.That(request.ReferenceId, Is.EqualTo(requestedId))

                if expectedSteps = 6 then
                    let request: RebaseParameters = rebase.Value
                    Assert.That(request.BranchId, Is.EqualTo(string childId))
                    Assert.That(request.BasedOn, Is.EqualTo(returnedId))
                    Assert.That(request.ReferenceId, Is.EqualTo(Branch.buildPromotionRebaseReferenceId requestedId))

                match result, expectedError with
                | Ok value, None ->
                    Assert.That(exitCode, Is.Zero)
                    Assert.That(value.ReturnValue, Is.EqualTo("promoted"))

                    if format = "Json" then
                        use json = JsonDocument.Parse(output.ToString())

                        Assert.That(json.RootElement.GetProperty("ReturnValue").GetString(), Is.EqualTo("promoted"))
                    elif format = "Minimal" then
                        Assert.That(output.ToString(), Is.Empty)
                | Error error, Some expected ->
                    Assert.That(exitCode, Is.Not.Zero)
                    Assert.That(error.Error, Is.EqualTo(expected))
                    Assert.That(error.CorrelationId, Is.EqualTo(correlationId))
                | _ -> Assert.Fail($"Unexpected Promote result: {result}")

                if format = "Silent" then
                    Assert.That(output.ToString(), Is.Empty)
            finally
                AnsiConsole.Console <- originalConsole
                Console.SetOut(originalOut)
        }
