namespace Grace.CLI.Tests

open Grace.Shared.Client
open System.Diagnostics
open System.Reflection

/// Keeps the tests, and the CLI processes they start, away from the real per-user .grace directory. Setting USERPROFILE
/// isn't enough: on Windows, .NET finds the user profile through the known-folder API and ignores that variable.
/// Grace.CLI.Tests and Grace.Server.Tests both compile this file.
module internal TestUserDirectory =

    /// Tells the startup hook in a child process which directory to use. Only these test projects read it.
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

namespace global

open Grace.CLI.Tests
open Grace.Shared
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

/// Gives the whole test run a temporary user directory. NUnit applies a fixture outside any namespace to every test, and
/// runs it before the fixtures inside a namespace, so the hosted tests' Aspire host starts after the redirect.
[<SetUpFixture>]
type UserDirectorySetUp() =
    let profile = Path.Combine(Path.GetTempPath(), $"grace-tests-user-{Guid.NewGuid():N}")
    let directory = Path.Combine(profile, Constants.GraceConfigDirectory)

    /// Says whether Aspire left something to look at: the state of a run it couldn't clean up, or a failed run's logs.
    let hasAspireLeftovers () =
        let aspire = Path.Combine(directory, "aspire")
        let runs = Path.Combine(aspire, "test-runs")

        Directory.Exists aspire
        && (TestContext.CurrentContext.Result.FailCount > 0
            || (Directory.Exists runs
                && Directory.EnumerateFileSystemEntries runs
                   |> Seq.isEmpty
                   |> not))

    /// Redirects this process before the first test.
    [<OneTimeSetUp>]
    member _.Redirect() =
        Directory.CreateDirectory(directory) |> ignore
        UserConfiguration.userGraceDirectoryOverride <- Some directory

    /// Removes the temporary user directory after the last test, unless Aspire left something to look at. The redirect
    /// stays until the process exits.
    [<OneTimeTearDown>]
    member _.Remove() =
        if hasAspireLeftovers () then
            TestContext.Progress.WriteLine($"Kept this test run's user directory: {profile}")
        else
            Directory.Delete(profile, true)
