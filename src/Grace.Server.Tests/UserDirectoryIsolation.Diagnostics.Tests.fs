namespace Grace.Server.TestDiagnostics

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.IO
open System.Threading.Tasks

/// Removes the state and log folders that building a run's AppHost model creates.
module internal TestRunFolders =

    /// Passes each folder to remove. Without a throwaway user directory it fails before it calls resolve or remove, because
    /// the folders would then be inside the developer's real .grace directory.
    let removeWith (directory: string option) (resolve: unit -> string list) (remove: string -> unit) =
        Grace.CLI.Tests.TestUserDirectory.verify directory
        |> ignore

        resolve () |> List.iter remove

    /// Deletes one run's folders, if they exist, from this test process's throwaway user directory.
    let remove (runId: string) =
        removeWith
            UserConfiguration.userGraceDirectoryOverride
            (fun () ->
                [
                    Program.GetTestRunStateRoot runId
                    Program.GetTestRunLogDirectory runId
                ])
            (fun folder -> if Directory.Exists folder then Directory.Delete(folder, true))

/// Verifies that the hosted suite keeps out of the real per-user .grace directory. This sits outside the
/// Grace.Server.Tests namespace, so the hosted suite's setup doesn't run for it.
[<NonParallelizable>]
module UserDirectoryIsolationDiagnosticsTests =

    /// Calls the hosted suite's startup code with recording substitutes for Docker and Service Bus.
    [<Test>]
    let ``host startup refuses a missing redirect before any external operation`` () =
        let previous = UserConfiguration.userGraceDirectoryOverride
        let calls = ResizeArray<string>()

        /// Stops the attempt at the first unexpected external operation.
        let unexpected name =
            calls.Add name
            invalidOp $"Unexpected {name} during host startup."

        let operations: Grace.Server.Tests.AspireTestHost.RunOperations =
            {
                CreateTopicAsync = fun _ _ _ _ -> unexpected "topic creation"
                RunDockerAsync = fun _ -> unexpected "Docker command"
                DeleteTopicAsync = fun _ _ -> unexpected "topic deletion"
            }

        task {
            try
                UserConfiguration.userGraceDirectoryOverride <- None

                let! refusal =
                    Assert.ThrowsAsync<InvalidOperationException> (fun () ->
                        let attempt = Grace.Server.Tests.AspireTestHost.startNewHostWithOperationsAsync operations false ""
                        attempt.WaitAsync(TimeSpan.FromSeconds 10.0) :> Task)

                Assert.That(refusal.Message, Does.StartWith("Refusing to run Grace from a test"))
                Assert.That(calls, Is.Empty)
            finally
                UserConfiguration.userGraceDirectoryOverride <- previous
        }

    /// Verifies the CLI's user files and Aspire's run state both leave the real directory. It compares paths only, so it
    /// never opens the real directory.
    [<Test>]
    let ``CLI files and Aspire state stay out of the real user directory`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(UserConfiguration.getUserGraceDirectory (), Is.Not.EqualTo(realDirectory).IgnoreCase)

                for path in
                    [
                        Program.LocalStateRoot
                        Program.GetTestRunStateRoot "synthetic"
                        Program.GetTestRunLogDirectory "synthetic"
                    ] do
                    Assert.That(
                        path,
                        Does
                            .Not
                            .StartWith(
                                realDirectory + string Path.DirectorySeparatorChar
                            )
                            .IgnoreCase
                    ))
        )

    /// Verifies the AppHost model's paths are inside the profile this run's launcher selected. It builds no AppHost.
    [<Test>]
    let ``AppHost paths are inside the selected user directory`` () =
        let completed = UserDirectorySetUp.CompletedProfile
        TestContext.Out.WriteLine($"Server test process architecture: {Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}")

        let selected =
            match Environment.GetEnvironmentVariable Grace.CLI.Tests.TestUserDirectory.VariableName with
            | Grace.CLI.Tests.TestUserDirectory.SelectInTestProcess -> UserConfiguration.getUserGraceDirectory ()
            | selected -> selected

        Assert.That((completed = Some(Path.GetDirectoryName selected)), Is.True, "No matching redirect completion was observed before the test.")
        Assert.That(Program.LocalStateRoot, Is.EqualTo(Path.Combine(selected, "aspire")))

        let state = Path.Combine(selected, "aspire", "test-runs")
        let logs = Path.Combine(selected, "aspire", "logs", "test-runs")
        let run = Path.Combine(state, "synthetic")

        let database, managed =
            Program
                .GetGraceCacheStoragePaths("synthetic", "unused-db", "unused-root", "unused-local")
                .ToTuple()

        [
            "Aspire root", Path.Combine(selected, "aspire"), Program.LocalStateRoot
            "Cosmos certificates", Path.Combine(selected, "aspire", "cosmos-cert"), Program.CosmosCertificateDirectory
            "runs", state, Program.TestRunsRoot
            "logs", logs, Program.TestRunLogsRoot
            "run state", run, Program.GetTestRunStateRoot "synthetic"
            "run logs", Path.Combine(logs, "synthetic"), Program.GetTestRunLogDirectory "synthetic"
            "address", Path.Combine(run, "grace-server.address"), Program.GetGraceServerListenAddressFile "synthetic"
            "server temp", Path.Combine(run, "temp"), Program.GetIsolatedRunTempDirectory "synthetic"
            "cache database", Path.Combine(run, "cache", "cache.db"), database
            "managed cache", Path.Combine(run, "cache", "managed"), managed
            "Azurite", Path.Combine(run, "azurite"), Program.GetTestRunAzuriteDirectory "synthetic"
        ]
        |> Grace.CLI.Tests.TestUserDirectory.checkRefusals

        Assert.That(Program.TestRunsRoot, Is.EqualTo(state))
        Assert.That(Program.TestRunLogsRoot, Is.EqualTo(logs))
        Assert.That(Program.GetTestRunStateRoot "synthetic", Is.EqualTo(Path.Combine(state, "synthetic")))
        Assert.That(Program.GetTestRunLogDirectory "synthetic", Is.EqualTo(Path.Combine(logs, "synthetic")))
        Assert.That(Program.GetGraceServerListenAddressFile "synthetic", Is.EqualTo(Path.Combine(state, "synthetic", "grace-server.address")))

        for path in
            [
                Program.GetTestRunStateRoot "synthetic"
                Program.GetTestRunLogDirectory "synthetic"
            ] do
            Assert.That(
                path,
                Does.StartWith(
                    Program.LocalStateRoot
                    + string Path.DirectorySeparatorChar
                )
            )

    /// Without a redirect, cleanup must fail before it works out a folder's path or removes anything. With one, it must
    /// remove every folder. The callbacks only record their calls, so this touches no files.
    [<Test>]
    let ``Run folder cleanup makes no calls without a redirect`` () =
        let calls = ResizeArray<string>()

        /// Runs the cleanup with recording callbacks.
        let clean directory =
            TestRunFolders.removeWith
                directory
                (fun () ->
                    calls.Add "resolve"
                    [ "state"; "logs" ])
                (fun folder -> calls.Add $"remove {folder}")

        Assert.Throws<InvalidOperationException>(Action(fun () -> clean None))
        |> ignore

        Assert.That(calls, Is.Empty)

        clean (Some(Path.Combine(Path.GetTempPath(), "grace-tests-user-synthetic", Constants.GraceConfigDirectory)))

        Assert.That(
            calls,
            Is.EqualTo(
                [
                    "resolve"
                    "remove state"
                    "remove logs"
                ]
            )
        )
