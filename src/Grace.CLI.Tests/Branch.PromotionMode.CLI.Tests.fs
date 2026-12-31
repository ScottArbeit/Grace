namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net
open System.Text
open System.Threading
open System.Threading.Tasks

/// Runs the installed test copy of grace.dll against a loopback listener with fabricated SDK responses.
[<NonParallelizable>]
type BranchPromotionModeCliTests() =
    /// Send a valid child and parent so Promote reaches the refusal and stops before Rebase.
    [<TestCase("assign"); TestCase("promote")>]
    member _.BranchPromotionCommandsRenderPromotionSetRequirement(command: string) =
        task {
            let message = "This Branch accepts Promotions only through a PromotionSet."
            let root = Directory.CreateTempSubdirectory("grace-mode-").FullName
            let previous = Environment.CurrentDirectory
            let server, uri = ServerSelection.startListener ()
            use listener = server
            let repositoryId, childId, parentId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let latest = { ReferenceDto.Default with ReferenceId = Guid.NewGuid(); BranchId = parentId; ReferenceType = ReferenceType.Promotion }

            let commit =
                { ReferenceDto.Default with
                    ReferenceId = Guid.NewGuid()
                    BranchId = childId
                    DirectoryId = Guid.NewGuid()
                    ReferenceType = ReferenceType.Commit
                }

            let child = { BranchDto.Default with BranchId = childId; RepositoryId = repositoryId; BasedOn = latest; LatestCommit = commit }

            let parent =
                { BranchDto.Default with
                    BranchId = parentId
                    RepositoryId = repositoryId
                    LatestPromotion = latest
                    PromotionMode = BranchPromotionMode.GroupOnly
                }

            let requests = ConcurrentQueue<string>()
            use stop = new CancellationTokenSource()

            let serve =
                task {
                    try
                        while not stop.IsCancellationRequested do
                            let! context = listener.GetContextAsync().WaitAsync(stop.Token)
                            use response = context.Response
                            use reader = new StreamReader(context.Request.InputStream)
                            let! _ = reader.ReadToEndAsync()
                            let path = context.Request.Url.AbsolutePath.ToLowerInvariant()
                            requests.Enqueue(path)

                            let status, body =
                                match path with
                                | "/branch/get" -> 200, serialize (GraceReturnValue.Create child "mode")
                                | "/branch/getparentbranch" -> 200, serialize (GraceReturnValue.Create parent "mode")
                                | "/repository/getreferencesbyreferenceid" -> 200, serialize (GraceReturnValue.Create [| commit |] "mode")
                                | path when path = "/branch/" + command -> 400, serialize (GraceError.Create message "mode")
                                | _ -> 400, serialize (GraceError.Create "Unexpected request" "mode")

                            let bytes = Encoding.UTF8.GetBytes body
                            response.StatusCode <- status
                            response.ContentType <- "application/json"
                            response.ContentLength64 <- int64 bytes.Length
                            do! response.OutputStream.WriteAsync(bytes, 0, bytes.Length)
                    with :? OperationCanceledException when stop.IsCancellationRequested ->
                        ()
                }

            try
                let configDirectory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))
                File.WriteAllText(Path.Combine(configDirectory.FullName, Constants.GraceConfigFileName), "{}")
                File.WriteAllText(Path.Combine(root, "tracked.txt"), "content")
                Environment.CurrentDirectory <- root
                resetConfiguration ()
                let config = Current()
                config.OwnerId <- Guid.NewGuid()
                config.OrganizationId <- Guid.NewGuid()
                config.RepositoryId <- repositoryId
                config.BranchId <- if command = "assign" then parentId else childId
                ServerSelection.configureServer root uri
                resetConfiguration ()
                MaintenanceCliTests.createIndex ()

                let args =
                    if command = "assign" then
                        [ "--blake3-hash"; String.replicate 64 "a" ]
                    else
                        [ "-m"; "candidate" ]

                let info = ServerSelection.startInfo root uri ([ "branch"; command; "--output"; "Normal" ] @ args)
                info.Environment["NO_PROXY"] <- "127.0.0.1"
                use cli = Process.Start(info)
                let stdout = cli.StandardOutput.ReadToEndAsync()
                let stderr = cli.StandardError.ReadToEndAsync()

                try
                    do! cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 45.)
                finally
                    if not cli.HasExited then
                        cli.Kill(true)
                        cli.WaitForExit()

                let! output = stdout
                let! errors = stderr

                let expected =
                    if command = "assign" then
                        [| "/branch/assign" |]
                    else
                        [|
                            "/branch/get"
                            "/branch/getparentbranch"
                            "/repository/getreferencesbyreferenceid"
                            "/branch/promote"
                        |]

                Assert.That(requests.ToArray(), Is.EqualTo(expected), output + errors)
                Assert.That(cli.ExitCode, Is.Not.Zero)
                Assert.That(output + errors, Does.Contain(message))
            finally
                stop.Cancel()

                try
                    serve.GetAwaiter().GetResult()
                finally
                    Environment.CurrentDirectory <- previous
                    resetConfiguration ()
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                    Directory.Delete(root, true)
        }
