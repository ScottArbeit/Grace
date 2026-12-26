namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Reflection

/// Keeps the tests, and the CLI processes they start, away from the real per-user .grace directory. Setting USERPROFILE
/// isn't enough: on Windows, .NET finds the user profile through the known-folder API and ignores that variable.
module internal TestUserDirectory =

    /// Tells the startup hook in a child process which directory to use. Only this test project reads it.
    [<Literal>]
    let VariableName = "GRACE_CLI_TESTS_USER_DIRECTORY"

    /// Uses a directory as the user's .grace directory while the action runs, then goes back to the previous one.
    let using (directory: string) (action: unit -> unit) =
        let previous = UserConfiguration.userGraceDirectoryOverride
        UserConfiguration.userGraceDirectoryOverride <- Some directory

        try
            action ()
        finally
            UserConfiguration.userGraceDirectoryOverride <- previous

    /// Gives a grace.dll process the test's user directory. Every test that starts grace.dll must call this. Other
    /// programs must not get the hook, because they may be unable to load this assembly.
    let addTo (startInfo: ProcessStartInfo) =
        startInfo.Environment[ VariableName ] <- UserConfiguration.getUserGraceDirectory ()
        startInfo.Environment[ "DOTNET_STARTUP_HOOKS" ] <- Assembly.GetExecutingAssembly().Location

/// Verifies that neither the test process nor a CLI process it starts uses the real per-user .grace directory.
[<NonParallelizable>]
module UserDirectoryIsolationTests =

    /// Verifies the whole test run is redirected. It compares paths only, so it never opens the real directory.
    [<Test>]
    let ``test run does not use the real user directory`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)
        Assert.That(UserConfiguration.getUserGraceDirectory (), Is.Not.EqualTo(realDirectory).IgnoreCase)

    /// Verifies a separate CLI process reads the test's user configuration. The command is read-only, so if isolation
    /// ever breaks, this test fails without changing the developer's files.
    [<Test>]
    let ``CLI process started by a test uses the test user directory`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-user-directory-{Guid.NewGuid():N}")
        Directory.CreateDirectory(root) |> ignore

        try
            TestUserDirectory.using root (fun () ->
                File.WriteAllText(Path.Combine(root, "userconfig.json"), "{ synthetic malformed configuration")

                let startInfo =
                    ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

                for argument in
                    [
                        Path.Combine(AppContext.BaseDirectory, "grace.dll")
                        "--output"
                        "Json"
                        "doctor"
                        "--check"
                        "user-config.file.parse"
                    ] do
                    startInfo.ArgumentList.Add(argument)

                TestUserDirectory.addTo startInfo
                use cli = Process.Start(startInfo)
                let output = cli.StandardOutput.ReadToEndAsync()
                let error = cli.StandardError.ReadToEndAsync()

                if not (cli.WaitForExit(TimeSpan.FromSeconds(60.0))) then
                    cli.Kill(true)
                    Assert.Fail("grace doctor did not exit within 60 seconds.")

                Assert.That(output.Result, Does.Contain("Could not parse"), error.Result))
        finally
            Directory.Delete(root, true)

namespace global

open Grace.CLI.Tests
open Grace.Shared.Client
open NUnit.Framework
open System
open System.IO

/// Runs before Main in each grace.dll process the tests start, and points that process at the test's user directory. .NET
/// requires this exact type name outside any namespace. See DOTNET_STARTUP_HOOKS.
type internal StartupHook =
    /// Applies the user directory chosen by the test process.
    static member Initialize() : unit =
        UserConfiguration.userGraceDirectoryOverride <-
            Environment.GetEnvironmentVariable(TestUserDirectory.VariableName)
            |> Option.ofObj

/// Gives the whole test run a temporary user directory. NUnit applies a fixture outside any namespace to every test.
[<SetUpFixture>]
type UserDirectorySetUp() =
    let directory = Path.Combine(Path.GetTempPath(), $"grace-cli-tests-user-{Guid.NewGuid():N}")

    /// Redirects this process before the first test.
    [<OneTimeSetUp>]
    member _.Redirect() =
        Directory.CreateDirectory(directory) |> ignore
        UserConfiguration.userGraceDirectoryOverride <- Some directory

    /// Removes the temporary user directory after the last test. The redirect stays until the process exits.
    [<OneTimeTearDown>]
    member _.Remove() = Directory.Delete(directory, true)
