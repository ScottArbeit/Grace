namespace Grace.Server.TestDiagnostics

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.IO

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
        let selected =
            match Environment.GetEnvironmentVariable Grace.CLI.Tests.TestUserDirectory.VariableName with
            | Grace.CLI.Tests.TestUserDirectory.SelectInTestProcess -> UserConfiguration.getUserGraceDirectory ()
            | selected -> selected

        Assert.That(Program.LocalStateRoot, Is.EqualTo(Path.Combine(selected, "aspire")))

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
