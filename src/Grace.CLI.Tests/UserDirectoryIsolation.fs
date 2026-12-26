namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client
open System
open System.Diagnostics
open System.IO
open System.Reflection

/// Keeps the tests, and the CLI processes they start, away from the real per-user .grace directory. Setting USERPROFILE
/// isn't enough: on Windows, .NET finds the user profile through the known-folder API and ignores that variable.
/// Grace.CLI.Tests and Grace.Server.Tests both compile this file.
module internal TestUserDirectory =

    /// Tells the startup hook in a child process which directory to use. Only these test projects read it.
    [<Literal>]
    let VariableName = "GRACE_CLI_TESTS_USER_DIRECTORY"

    /// Returns a throwaway directory, or fails when there is none, either path isn't a full path, or it is the real .grace
    /// directory, inside it or above it. It compares paths only, so it never opens either directory.
    let verifyOutside (real: string) (directory: string option) =
        /// Normalizes a path and ends it with one separator, so a name that only starts like another doesn't match it.
        let normalize (path: string) =
            let full = Path.GetFullPath path

            if Path.EndsInDirectorySeparator full then
                full
            else
                full + string Path.DirectorySeparatorChar

        /// Says whether the first normalized path is the second one or inside it.
        let isWithin (path: string) (parent: string) = path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)

        match directory with
        | Some directory when
            Path.IsPathFullyQualified real
            && Path.IsPathFullyQualified directory
            && not (isWithin (normalize directory) (normalize real))
            && not (isWithin (normalize real) (normalize directory))
            ->
            directory
        | _ -> invalidOp "Refusing to run Grace from a test: no throwaway user directory is set, so it could use the developer's real .grace directory."

    /// Reads the real profile's location once, and returns a check that keeps using it.
    let createVerify (readProfile: unit -> string) : string option -> string =
        let real = Path.Combine(readProfile (), Constants.GraceConfigDirectory)
        verifyOutside real

    /// Returns a throwaway directory, or fails when it could hold or belong to the developer's real .grace directory. This is
    /// a value, so it finds the real directory once, when UserDirectorySetUp first uses it, before any test changes HOME. On
    /// Linux, .NET follows HOME, so a later lookup would mistake a test's throwaway profile for the real one. DoNotVerify
    /// returns the path without checking that it exists.
    let verify: string option -> string =
        createVerify (fun () -> Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify))

    /// Uses a directory as the user's .grace directory while the action runs, then goes back to the previous one. It fails
    /// before the action runs when the directory isn't a throwaway one. A caller that creates the directory must call
    /// verify before it does.
    let using (directory: string) (action: unit -> unit) =
        let directory = verify (Some directory)
        let previous = UserConfiguration.userGraceDirectoryOverride
        UserConfiguration.userGraceDirectoryOverride <- Some directory

        try
            action ()
        finally
            UserConfiguration.userGraceDirectoryOverride <- previous

    /// Creates the .grace directory of a throwaway profile and returns its path. A refused profile is never passed to create.
    let createProfile (create: string -> unit) (profile: string) =
        let directory = Path.Combine(verify (Some profile), Constants.GraceConfigDirectory)
        create directory
        directory

    /// Cleans up a throwaway profile. A refused profile is never passed to remove.
    let removeProfile (remove: string -> unit) (profile: string) = verify (Some profile) |> remove

    /// Runs a CLI entry point in this process, or fails before it starts when the user directory isn't a throwaway one.
    let runGuarded (directory: string option) (entryPoint: string array -> int) (args: string array) =
        verify directory |> ignore
        entryPoint args

    /// Runs the CLI in this process with the test's user directory. Tests must call this and not GraceCommand.main.
    let runMain (args: string array) = runGuarded UserConfiguration.userGraceDirectoryOverride Grace.CLI.GraceCommand.main args

    /// Fails unless this test process uses a throwaway user directory. Call it before building the Aspire AppHost, which
    /// creates its state directories as it is built.
    let requireRedirect () =
        verify UserConfiguration.userGraceDirectoryOverride
        |> ignore

    /// Gives a grace.dll process the test's user directory, or fails when there is none. Every test that starts grace.dll
    /// must call this. Other programs must not get the hook, because they may be unable to load this assembly.
    let addTo (startInfo: ProcessStartInfo) =
        startInfo.Environment[ VariableName ] <- verify UserConfiguration.userGraceDirectoryOverride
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
    /// Applies the user directory chosen by the test process. Without a throwaway one it fails, so Main never runs.
    static member Initialize() : unit =
        UserConfiguration.userGraceDirectoryOverride <-
            Environment.GetEnvironmentVariable(TestUserDirectory.VariableName)
            |> Option.ofObj
            |> TestUserDirectory.verify
            |> Some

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

    /// Redirects this process before the first test. An unsafe profile is refused before anything is created.
    [<OneTimeSetUp>]
    member _.Redirect() =
        let directory = TestUserDirectory.createProfile (fun path -> Directory.CreateDirectory(path) |> ignore) profile
        UserConfiguration.userGraceDirectoryOverride <- Some directory

    /// Removes the temporary user directory after the last test, unless Aspire left something to look at. NUnit calls this
    /// even when Redirect failed, so an unsafe profile is refused before anything is read or deleted. The redirect stays
    /// until the process exits.
    [<OneTimeTearDown>]
    member _.Remove() =
        profile
        |> TestUserDirectory.removeProfile (fun path ->
            if hasAspireLeftovers () then
                TestContext.Progress.WriteLine($"Kept this test run's user directory: {path}")
            else
                Directory.Delete(path, true))
