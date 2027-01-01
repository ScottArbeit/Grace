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

/// Checks conflict resolution requests and the messages shown to the reviewer.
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

    /// Run the CLI twice against a loopback server and inspect the decisions that actually crossed HTTP.
    [<Test>]
    let ResolveDecisionsFileOverLoopback () =
        let root = Directory.CreateTempSubdirectory("review-")
        let server, uri = ServerSelection.startListener ()
        use listener = server
        let id, step, artifact = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let owner, organization, repository = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let route = $"/promotion-set/{id}/resolve-conflicts"
        let file = Path.Combine(root.FullName, "review.json")
        let reason = ProposalRejected(step, "A.txt")
        let acceptB = """{"FilePath":"B.txt","Accepted":true,"OverrideContentArtifactId":null}"""

        /// Feed the previous blocked command ID to the next invocation. Never send the override bytes as JSON.
        let submit blocked decision status body =
            File.WriteAllText(file, $"[{decision},{acceptB}]")

            let args =
                [
                    "promotion-set"
                    "conflicts"
                    "resolve"
                    "--promotion-set"
                    string id
                    "--step"
                    string step
                    "--blocked-correlation-id"
                    blocked
                    "--decisions-file"
                    file
                    "--output"
                    "Json"
                    "--owner-id"
                    string owner
                    "--organization-id"
                    string organization
                    "--repository-id"
                    string repository
                ]

            let info = ServerSelection.startInfo root.FullName uri args
            info.Environment["NO_PROXY"] <- "127.0.0.1"
            use child = Diagnostics.Process.Start info
            let output = child.StandardOutput.ReadToEndAsync()
            let errors = child.StandardError.ReadToEndAsync()

            try
                let request = listener.GetContextAsync()
                let finished = child.WaitForExitAsync()
                let first = Threading.Tasks.Task.WhenAny(request :> Threading.Tasks.Task, finished).WaitAsync(TimeSpan.FromSeconds 45.).GetAwaiter().GetResult()
                Assert.That(first, Is.SameAs(request), "Expected a loopback POST before CLI exit.")
                let context = request.Result
                let method, path = context.Request.HttpMethod, context.Request.Url.AbsolutePath
                use reader = new StreamReader(context.Request.InputStream)
                let json = reader.ReadToEnd()
                let payload = Text.Encoding.UTF8.GetBytes(body: string)
                context.Response.StatusCode <- status
                context.Response.ContentType <- "application/json"
                context.Response.Close(payload, false)
                Assert.That(child.WaitForExit(45000), Is.True)
                Assert.That(method, Is.EqualTo "POST")
                Assert.That(path, Is.EqualTo route)
                let sent = Utilities.deserialize<Grace.Shared.Parameters.PromotionSet.ResolvePromotionSetConflictsParameters> json
                Assert.That(sent.PromotionSetId, Is.EqualTo(string id))
                Assert.That(sent.StepId, Is.EqualTo(string step))
                Assert.That(sent.BlockedCorrelationId, Is.EqualTo blocked)
                Assert.That(sent.Decisions.Length, Is.EqualTo 2)
                let a, b = sent.Decisions[0], sent.Decisions[1]
                Assert.That((b.FilePath, b.Accepted, b.OverrideContentArtifactId), Is.EqualTo(("B.txt", true, (Option.None: Guid option))))
                Assert.That(a.FilePath, Is.EqualTo "A.txt")
                Assert.That(a.Accepted, Is.EqualTo((status = 200)))
                Assert.That(a.OverrideContentArtifactId, Is.EqualTo(if status = 200 then Some artifact else Option.None))
                Assert.That((child.ExitCode = 0), Is.EqualTo((status = 200)))

                if status = 400 then
                    let error = Utilities.deserialize<GraceError> output.Result
                    Assert.That(error.Error, Is.EqualTo reason.Message)
                    Assert.That(error.CorrelationId, Is.EqualTo "review")
                else
                    use result = JsonDocument.Parse output.Result
                    Assert.That(result.RootElement.GetProperty("ReturnValue").GetString(), Is.EqualTo "Resolved")
            finally
                if not child.HasExited then
                    child.Kill(true)
                    child.WaitForExit()

                errors.GetAwaiter().GetResult() |> ignore

        try
            let config = root.CreateSubdirectory(Constants.GraceConfigDirectory)
            let settings = {| OwnerId = owner; OrganizationId = organization; RepositoryId = repository; BranchId = Guid.NewGuid(); ServerUri = uri |}
            File.WriteAllText(Path.Combine(config.FullName, Constants.GraceConfigFileName), Utilities.serialize settings)

            submit
                "initial"
                """{"FilePath":"A.txt","Accepted":false,"OverrideContentArtifactId":null}"""
                400
                (Utilities.serialize (GraceError.Create reason.Message "review"))

            let replace = $"""{{"FilePath":"A.txt","Accepted":true,"OverrideContentArtifactId":"{artifact}"}}"""
            submit "review" replace 200 (Utilities.serialize (GraceReturnValue.Create "Resolved" "override"))
        finally
            root.Delete(true)
