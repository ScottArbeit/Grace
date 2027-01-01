namespace Grace.CLI.Tests

open Grace.CLI
open Grace.Shared
open Grace.Types.Common
open Grace.Types.PromotionSet
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json

/// Tests the SDK response reader and CLI renderer without dispatching a command.
[<NonParallelizable>]
module PromotionSetOutputTests =
    /// The SDK must preserve the server's correlation and the CLI must print the literal rejected path.
    [<TestCase("Normal")>]
    [<TestCase("Json")>]
    let RejectedProposalOutput (mode: string) =
        let stepId = Guid.NewGuid()
        let path = "src/[review] 100%25/Grüße.fs"
        let reason = ProposalRejected(stepId, path)
        let error = GraceError.Create reason.Message "server-review"
        use response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        response.Content <- new StringContent(Utilities.serialize error, System.Text.Encoding.UTF8, "application/json")
        let route = $"promotion-set/{Guid.NewGuid()}/resolve-conflicts"

        let result =
            Grace.SDK.Common.readPostResponse<string> "client" route NodaTime.Duration.Zero response
            |> fun read -> read.GetAwaiter().GetResult()

        let root = System.CommandLine.RootCommand()
        root.Options.Add(Common.Options.output)
        let parsed = root.Parse([| "--output"; mode |])
        Assert.That(parsed.Errors, Is.Empty)
        use writer = new StringWriter()
        let original = Console.Out
        let console = AnsiConsole.Console

        try
            Console.SetOut writer
            let settings = AnsiConsoleSettings()
            settings.Out <- AnsiConsoleOutput(writer)
            AnsiConsole.Console <- AnsiConsole.Create settings
            AnsiConsole.Console.Profile.Width <- 400
            Assert.That(Common.renderOutput parsed result, Is.EqualTo -1)
        finally
            AnsiConsole.Console <- console
            Console.SetOut original
            root.Options.Remove Common.Options.output |> ignore

        let output = writer.ToString().Trim()

        let message =
            if mode = "Json" then
                use document = JsonDocument.Parse output
                Assert.That(document.RootElement.GetProperty("CorrelationId").GetString(), Is.EqualTo "server-review")
                document.RootElement.GetProperty("Error").GetString()
            else
                output

        Assert.That(message, Does.Contain(path).And.Contain(string stepId).And.Contain("rejected"))
