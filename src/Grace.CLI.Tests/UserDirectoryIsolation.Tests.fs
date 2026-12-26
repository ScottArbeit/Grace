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
