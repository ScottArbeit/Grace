namespace Grace.Server.Tests

open Grace.CLI.Tests
open Grace.Server.Tests.Services
open Grace.Shared
open NUnit.Framework
open System
open System.Diagnostics
open System.IO

/// Uses the stock hosted test Repository and the same disposable CLI profile as the Reference tests.
type LiveWatchServer() =
    /// Seeds the writer and connects a fresh reader to each Reference under test.
    [<Test; NonParallelizable; Explicit("Requires approved disposable live Watch resources")>]
    member _.RunningWatchRefusesDuplicateAndSuppliesSave() =
        task {
            TestUserDirectory.requireRedirect ()

            if Environment.GetEnvironmentVariable "GRACE_1648_LIVE_WATCH" <> "1" then
                invalidOp "Live Watch was not enabled for this run."

            let server = Uri(graceServerBaseAddress, UriKind.Absolute)

            if not server.IsLoopback || HostState.IsNone then
                invalidOp "Expected the hosted test server."

            let id = Guid.NewGuid()
            let name = $"Grace1648-{id:N}"
            // The disposable profile already isolates this run. Avoid a second GUID directory above the Branch.
            let root = Path.Combine(Path.GetTempPath(), name)
            WatchAcceptance.checkLaunchPath (Path.Combine(root, "reader", "1"))
            let profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify)
            TestUserDirectory.checkRoot profile (Path.GetTempPath())

            if Path.Exists root then
                invalidOp "The Watch test root already exists."

            Directory.CreateDirectory root |> ignore
            TestUserDirectory.checkRoot profile root

            for copy in [ "writer"; "reader" ] do
                Directory.CreateDirectory(Path.Combine(root, copy)) |> ignore

            let repository = repositoryIds[0]
            let! parent = ReferenceServerTestHelpers.getBranchAsync repository repositoryDefaultBranchIds[0]
            let! branch = BranchServerTestHelpers.createBranchAsync repository parent name
            let! seed = ReferenceCliTestHelpers.saveEmptyRootAsync repository branch
            let! token = ReferenceCliTestHelpers.createTokenAsync ()

            /// Pass the hosted credentials only to each isolated CLI child.
            let isolate (info: ProcessStartInfo) =
                TestUserDirectory.addTo info
                info.Environment[Constants.EnvironmentVariables.GraceToken] <- token
                info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress

            let copies: WatchAcceptance.HostedCopies =
                {
                    RunId = id
                    BranchId = branch.BranchId
                    Seed = seed
                    Server = server
                    CliAssembly =
                        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))
                    Connect =
                        [
                            "connect"
                            "--owner-id"
                            ownerId
                            "--organization-id"
                            organizationId
                            "--repository-id"
                            repository
                            "--branch-id"
                            string branch.BranchId
                            "--server-address"
                            graceServerBaseAddress
                        ]
                }

            WatchAcceptance.runHosted copies isolate root

            // Leave failures to the profile owner's cleanup policy. A timed-out child may still need its working copy.
            ReferenceCliTestHelpers.deleteWorkingCopy root

            if Directory.Exists root then
                failwith "The hosted Watch working copies are still in use."
        }
