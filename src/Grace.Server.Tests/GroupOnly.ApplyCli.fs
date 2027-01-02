// Keep this outside Grace.Server.Tests. That namespace starts a hosted server in its NUnit setup.
namespace Grace.IsolatedApply.Tests

open Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Net
open System.Threading.Tasks

/// Send the real CLI's request to the in-process handler without hosting Grace or using a real identity.
module internal GroupOnlyApplyCli =
    /// Accept only one Apply request for the seeded set. Authentication is replaced by the test's claims principal.
    let invoke (setId: Guid) (route: Parameters.PromotionSet.ApplyPromotionSetParameters -> Task<int * string>) =
        task {
            let server, uri = ServerSelection.startListener ()
            use listener = server
            let root = Directory.CreateTempSubdirectory("group-only-")

            try
                let config = root.CreateSubdirectory(Constants.GraceConfigDirectory)
                File.WriteAllText(Path.Combine(config.FullName, Constants.GraceConfigFileName), "{}")

                let info =
                    ServerSelection.startInfo
                        root.FullName
                        uri
                        [
                            "promotion-set"
                            "apply"
                            "--promotion-set-id"
                            string setId
                            "--output"
                            "Json"
                        ]
                // Server tests use the ASP.NET shared framework. Run the CLI with its own dependency directory.
                info.ArgumentList[0] <-
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

                info.Environment["NO_PROXY"] <- "127.0.0.1"
                use cli = Process.Start info
                let stdout = cli.StandardOutput.ReadToEndAsync()
                let stderr = cli.StandardError.ReadToEndAsync()
                let exit = cli.WaitForExitAsync()
                let request = listener.GetContextAsync()

                try
                    let! winner = Task.WhenAny(request :> Task, exit).WaitAsync(TimeSpan.FromSeconds 30.)

                    if winner = exit then
                        Assert.Fail($"CLI exited before Apply with code {cli.ExitCode}.")

                    let! context = request
                    use response = context.Response
                    Assert.That(context.Request.HttpMethod, Is.EqualTo "POST")
                    Assert.That(context.Request.Url.AbsolutePath, Is.EqualTo "/promotion-set/apply")
                    use reader = new StreamReader(context.Request.InputStream)
                    let! json = reader.ReadToEndAsync()
                    let parameters = deserialize<Parameters.PromotionSet.ApplyPromotionSetParameters> json
                    Assert.That(parameters.PromotionSetId, Is.EqualTo(string setId))
                    let! status, body = route parameters
                    response.StatusCode <- status
                    response.ContentType <- "application/json"
                    response.Close(Text.Encoding.UTF8.GetBytes body, true)
                    do! exit.WaitAsync(TimeSpan.FromSeconds 30.)
                    let output = stdout.Result + stderr.Result
                    let succeeded = status = 200
                    Assert.That(cli.ExitCode = 0, Is.EqualTo succeeded, output)

                    if status <> 200 then
                        Assert.That(output, Does.Contain((deserialize<GraceError> body).Error))

                    return status, body
                finally
                    if not cli.HasExited then
                        cli.Kill()
                        cli.WaitForExit()
            finally
                root.Delete(true)
        }

/// The CLI runs with the same isolated profile and startup hook as other CLI tests.
[<NonParallelizable>]
type IsolatedGroupOnlyCliTests() =
    /// Execute the production command against the fabricated user's in-process Apply route.
    [<Test; Explicit("Requires the isolated grain environment")>]
    member _.CliRequiresValidationAndStoredApproval() = Grace.Server.Tests.ApprovalRequestSiloTests().RunGroupOnlyCli(GroupOnlyApplyCli.invoke)
