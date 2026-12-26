namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.Diagnostics
open System.IO

/// Verifies that neither the test process nor a CLI process it starts uses the real per-user .grace directory.
[<NonParallelizable>]
module UserDirectoryIsolationTests =

    /// Verifies the whole test run is redirected. It compares paths only, so it never opens the real directory.
    [<Test>]
    let ``test run does not use the real user directory`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)
        Assert.That(UserConfiguration.getUserGraceDirectory (), Is.Not.EqualTo(realDirectory).IgnoreCase)

    /// A made-up location that no test creates.
    let private fictional = Path.Combine(Path.GetPathRoot(Path.GetTempPath()), "grace-fictional")

    /// Asserts that an action is refused by the user directory check, not by some other failure.
    let private assertRefused (action: unit -> unit) =
        let refusal = Assert.Throws<InvalidOperationException>(Action action)
        Assert.That(refusal.Message, Does.StartWith("Refusing to run Grace from a test"))

    /// Verifies which directories count as throwaway, using a made-up real directory.
    [<Test>]
    let ``only directories apart from the real one are accepted`` () =
        let real = Path.Combine(fictional, "home", ".grace")

        for refused in
            [
                None
                Some ""
                Some(Path.Combine("relative", ".grace"))
                Some real
                Some(real + string Path.DirectorySeparatorChar)
                Some(real.ToUpperInvariant())
                Some(Path.Combine(real, "aspire", "test-runs"))
                Some(Path.Combine(fictional, "other", "..", "home", ".grace"))
                Some(Path.Combine(fictional, "home"))
                Some(Path.GetPathRoot fictional)
            ] do
            assertRefused (fun () ->
                TestUserDirectory.verifyOutside real refused
                |> ignore)

        for accepted in
            [
                Path.Combine(fictional, "run", ".grace")
                real + "-tests"
                Path.Combine(real, "..", "sibling")
            ] do
            Assert.That(TestUserDirectory.verifyOutside real (Some accepted), Is.EqualTo(accepted))

    /// Verifies the check is applied to the actual real directory. It passes the path as text and opens nothing.
    [<Test>]
    let ``the developer's own directory is refused`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)

        assertRefused (fun () ->
            TestUserDirectory.verify (Some realDirectory)
            |> ignore)

    /// Runs an action with HOME and USERPROFILE set to a made-up profile, then restores both.
    let private withProfileVariables (profile: string) (action: unit -> unit) =
        let previous =
            [ "HOME"; "USERPROFILE" ]
            |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

        try
            for name, _ in previous do
                Environment.SetEnvironmentVariable(name, profile)

            action ()
        finally
            for name, value in previous do
                Environment.SetEnvironmentVariable(name, value)

    /// Verifies that switching HOME after the check is created doesn't change which directory it treats as real. Windows
    /// ignores HOME when .NET looks up the profile, so this reads HOME itself to act like Linux on every platform.
    [<Test>]
    let ``switching HOME does not change which directory is real`` () =
        let originalProfile = Path.Combine(fictional, "original")
        let throwawayProfile = Path.Combine(fictional, "throwaway")
        let original = Path.Combine(originalProfile, Constants.GraceConfigDirectory)
        let throwaway = Path.Combine(throwawayProfile, Constants.GraceConfigDirectory)

        withProfileVariables originalProfile (fun () ->
            let verify = TestUserDirectory.createVerify (fun () -> Environment.GetEnvironmentVariable "HOME")

            withProfileVariables throwawayProfile (fun () ->
                Assert.That(verify (Some throwaway), Is.EqualTo(throwaway))
                assertRefused (fun () -> verify (Some original) |> ignore)))

    /// Verifies the same for the check the tests really use. On Linux, .NET follows HOME, so this fails there if the check
    /// looks up the profile again. It passes the real path as text and opens nothing.
    [<Test>]
    let ``the developer's own directory is refused after HOME is switched`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)
        let throwawayProfile = Path.Combine(fictional, "throwaway")
        let throwaway = Path.Combine(throwawayProfile, Constants.GraceConfigDirectory)

        withProfileVariables throwawayProfile (fun () ->
            Assert.That(TestUserDirectory.verify (Some throwaway), Is.EqualTo(throwaway))

            assertRefused (fun () ->
                TestUserDirectory.verify (Some realDirectory)
                |> ignore))

    /// Verifies that nothing is accepted when the real profile's location is unknown.
    [<Test>]
    let ``every directory is refused when the real profile is unknown`` () =
        for unknown in [ ""; "relative" ] do
            assertRefused (fun () ->
                TestUserDirectory.createVerify (fun () -> unknown) (Some(Path.Combine(fictional, "run", ".grace")))
                |> ignore)

    /// Verifies that a refused directory reaches no create, cleanup, action or CLI callback, and leaves the redirect alone.
    /// The callbacks only record, so a broken check fails this test without touching any files.
    [<Test>]
    let ``refused directory causes no side effects`` () =
        let refused = Path.Combine("grace-fictional", "relative")
        let calls = ResizeArray<string>()
        let previous = UserConfiguration.userGraceDirectoryOverride

        assertRefused (fun () ->
            TestUserDirectory.createProfile calls.Add refused
            |> ignore)

        assertRefused (fun () -> TestUserDirectory.removeProfile calls.Add refused)
        assertRefused (fun () -> TestUserDirectory.using refused (fun () -> calls.Add "action"))

        for directory in [ None; Some refused ] do
            assertRefused (fun () ->
                TestUserDirectory.runGuarded
                    directory
                    (fun _ ->
                        calls.Add "main"
                        0)
                    [| "--version" |]
                |> ignore)

        Assert.That(calls, Is.Empty)
        Assert.That(UserConfiguration.userGraceDirectoryOverride, Is.EqualTo(previous))

    /// Verifies that an accepted directory reaches each callback unchanged. The callbacks only record.
    [<Test>]
    let ``accepted directory reaches the callbacks`` () =
        let profile = Path.Combine(fictional, "run")
        let directory = Path.Combine(profile, Constants.GraceConfigDirectory)
        let calls = ResizeArray<string>()

        Assert.That(TestUserDirectory.createProfile calls.Add profile, Is.EqualTo(directory))
        TestUserDirectory.using directory (fun () -> calls.Add(UserConfiguration.getUserGraceDirectory ()))
        Assert.That(TestUserDirectory.runGuarded (Some directory) (fun args -> args.Length) [| "one"; "two" |], Is.EqualTo(2))
        TestUserDirectory.removeProfile calls.Add profile

        Assert.That(calls, Is.EqualTo([ directory; directory; profile ]))

    /// Verifies a separate CLI process reads the test's user configuration. The command is read-only, so if isolation
    /// ever breaks, this test fails without changing the developer's files.
    [<Test>]
    let ``CLI process started by a test uses the test user directory`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-user-directory-{Guid.NewGuid():N}")
        TestUserDirectory.verify (Some root) |> ignore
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
