namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading

/// Verifies that neither the test process nor a CLI process it starts uses the real per-user .grace directory.
[<NonParallelizable>]
module UserDirectoryIsolationTests =

    /// Verifies the whole test run is redirected. It compares paths only, so it never opens the real directory.
    [<Test>]
    let ``test run does not use the real user directory`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)
        Assert.That(UserConfiguration.getUserGraceDirectory (), Is.Not.EqualTo(realDirectory).IgnoreCase)

    /// Verifies the run uses the exact directory its launcher put in this process's environment before the process started.
    /// Visual Studio can't choose a new one for each run, so there it only checks for a throwaway profile.
    [<Test>]
    let ``test run uses the directory its launcher selected`` () =
        match Environment.GetEnvironmentVariable TestUserDirectory.VariableName with
        | TestUserDirectory.SelectInTestProcess ->
            let profile = Path.GetDirectoryName(UserConfiguration.getUserGraceDirectory ())
            Assert.That(Path.GetFileName profile, Does.StartWith(TestUserDirectory.ProfilePrefix))
        | selected -> Assert.That(UserConfiguration.getUserGraceDirectory (), Is.EqualTo(selected))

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
        let profile = Path.Combine(Path.GetTempPath(), "never-created")
        let directory = Path.Combine(profile, Constants.GraceConfigDirectory)
        let calls = ResizeArray<string>()

        Assert.That(TestUserDirectory.createProfile calls.Add profile, Is.EqualTo(directory))
        TestUserDirectory.using directory (fun () -> calls.Add(UserConfiguration.getUserGraceDirectory ()))
        Assert.That(TestUserDirectory.runGuarded (Some directory) (fun args -> args.Length) [| "one"; "two" |], Is.EqualTo(2))
        TestUserDirectory.removeProfile calls.Add profile

        Assert.That(calls, Is.EqualTo([ directory; directory; profile ]))

    /// Verifies that only a GUID-named profile directly in the temporary directory is selected, written exactly as the launcher
    /// writes it. Everything else is refused, including other spellings of the same place.
    [<Test>]
    let ``only a throwaway profile chosen by the launcher is selected`` () =
        let id = Guid.NewGuid().ToString("N")
        let name = TestUserDirectory.ProfilePrefix + id
        let profile = Path.Combine(fictional, name)
        let separator = string Path.DirectorySeparatorChar

        for refused in
            [
                None
                Some ""
                Some(Path.Combine(name, ".grace"))
                Some profile
                Some(Path.Combine(profile, "other"))
                Some(Path.Combine(profile, ".GRACE"))
                Some(Path.Combine(profile, ".grace") + separator)
                Some(Path.Combine(profile, ".", ".grace"))
                Some(Path.Combine(fictional, "other", "..", name, ".grace"))
                Some(
                    fictional
                    + separator
                    + separator
                    + name
                    + separator
                    + ".grace"
                )
                Some(Path.Combine(fictional, "nested", name, ".grace"))
                Some(Path.Combine(fictional, "run", ".grace"))
                Some(Path.Combine(fictional, TestUserDirectory.ProfilePrefix + "synthetic", ".grace"))
                Some(Path.Combine(fictional, name + "0", ".grace"))
                Some(Path.Combine(Path.GetPathRoot fictional, name, ".grace"))
                Some(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grace"))
            ] do
            assertRefused (fun () ->
                TestUserDirectory.selectProfile fictional refused
                |> ignore)

        Assert.That(TestUserDirectory.selectProfile fictional (Some(Path.Combine(profile, ".grace"))), Is.EqualTo(profile))

        /// Selects a profile the way a Visual Studio run does.
        let selectInTestProcess () = TestUserDirectory.selectProfile fictional (Some TestUserDirectory.SelectInTestProcess)
        Assert.That(selectInTestProcess (), Is.Not.EqualTo(selectInTestProcess ()))

    /// Verifies that a child grace.dll process is given this run's directory. It builds the start information and starts nothing.
    [<Test>]
    let ``child process is given the test run's directory`` () =
        let startInfo = ProcessStartInfo("not-started")
        TestUserDirectory.addTo startInfo
        Assert.That(startInfo.Environment[TestUserDirectory.VariableName], Is.EqualTo(UserConfiguration.getUserGraceDirectory ()))

        Assert.That(
            startInfo.Environment[TestUserDirectory.RealProfileVariableName],
            Is.EqualTo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
        )

        Assert.That(startInfo.Environment["DOTNET_STARTUP_HOOKS"], Is.EqualTo(typeof<UserDirectorySetUp>.Assembly.Location))

    /// Runs an action with a new directory that only this test uses, then deletes it.
    let private withOwnedRoot (action: string -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-profile-cleanup-{Guid.NewGuid():N}")
        Directory.CreateDirectory(root) |> ignore

        try
            action root
        finally
            Directory.Delete(root, true)

    /// The child must never fall back to PATH when the runtime's host is absent, corrupt or built for another machine.
    [<Test>]
    let ``x64 child host refuses an unusable runtime installation`` () =
        withOwnedRoot (fun root ->
            let runtime = Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.1")
            let host = Path.Combine(root, "dotnet.exe")
            Directory.CreateDirectory runtime |> ignore

            /// Exercise the host lookup without launching any file from the fake installation.
            let refused () = assertRefused (fun () -> TestUserDirectory.x64Host runtime |> ignore)
            refused ()
            File.WriteAllText(host, "not an executable")
            refused ()
            File.Copy(typeof<TestAttribute>.Assembly.Location, host, true)
            refused ())

    /// Runs only disposable stand-ins. An x64 parent outside the SDK directory resolves bare dotnet via PATH.
    [<Test>]
    [<Platform("Win")>]
    let ``x64 child host loads the hook even with native Arm64 dotnet on PATH`` () =
        withOwnedRoot (fun root ->
            let expected = TestUserDirectory.x64Host (RuntimeEnvironment.GetRuntimeDirectory())

            let native =
                if RuntimeInformation.OSArchitecture = Architecture.Arm64 then
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")
                else
                    Path.GetDirectoryName expected

            let home = Path.Combine(root, "developer")
            Directory.CreateDirectory home |> ignore

            // The same source builds an x64 launcher containing the hook and a portable child.
            File.WriteAllText(
                Path.Combine(root, "Probe.cs"),
                """
using System;
using System.Diagnostics;
using System.IO;
// The launcher doubles as the x64 startup hook for a portable child.
public class StartupHook {
    // Called by dotnet before the portable child's Main.
    public static void Initialize() { Console.WriteLine("hook"); }
    // Run the interruption pair, launch the portable stand-in or report the host that loaded us.
    public static int Main(string[] args) {
        if (args.Length == 1 && args[0] == "relay") {
            var start = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "wait");
            start.UseShellExecute = false;
            using (var leaf = Process.Start(start)) {
                Console.WriteLine(leaf.Id);
                return leaf.WaitForExit(20000) ? 1 : 2;
            }
        }
        if (args.Length == 1 && args[0] == "wait") {
            // Bound the lifetime even if the test host disappears before releasing us.
            using (File.Create("held")) {
                var timer = Stopwatch.StartNew();
                while (!File.Exists("release") && timer.ElapsedMilliseconds < 15000)
                    System.Threading.Thread.Sleep(25);
                return File.Exists("release") ? 0 : 3;
            }
        }
        if (args.Length == 0) {
            Console.WriteLine(Process.GetCurrentProcess().MainModule.FileName);
            return 0;
        }
        var info = new ProcessStartInfo(args[0], "Child.dll") { UseShellExecute = false };
        if (args.Length == 2) info.EnvironmentVariables["DOTNET_STARTUP_HOOKS"] = args[1];
        using (var p = Process.Start(info)) { p.WaitForExit(); return p.ExitCode; }
    }
}
"""
            )

            File.WriteAllText(
                Path.Combine(root, "Child.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}"""
            )

            /// Prepares a compiler or stand-in with only the synthetic profile and system paths.
            let prepare (program: string) (args: string list) =
                let info = ProcessStartInfo(program, WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true)
                info.Environment.Clear()
                info.Environment[ "SystemRoot" ] <- Environment.GetEnvironmentVariable "SystemRoot"
                info.Environment[ "PATH" ] <- native

                info.Environment[
                    "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"
                ] <- "true"

                for name in
                    [
                        "HOME"
                        "USERPROFILE"
                        "DOTNET_CLI_HOME"
                        "APPDATA"
                        "LOCALAPPDATA"
                        "TMP"
                        "TEMP"
                        "TMPDIR"
                    ] do
                    info.Environment[ name ] <- home

                args |> List.iter info.ArgumentList.Add
                info

            /// Runs a bounded compiler or host check.
            let run program args =
                use child = Process.Start(prepare program args)
                let output = child.StandardOutput.ReadToEndAsync()

                if not (child.WaitForExit 30000) then
                    child.Kill true
                    Assert.That(child.WaitForExit 5000, Is.True, "Synthetic host probe did not stop.")
                    Assert.Fail "Synthetic host probe timed out."

                let result =
                    output
                        .WaitAsync(TimeSpan.FromSeconds 5.0)
                        .Result.Trim()

                Assert.That(child.ExitCode, Is.Zero, result)
                result

            let compiler = Path.Combine(Environment.GetEnvironmentVariable "SystemRoot", @"Microsoft.NET\Framework64\v4.0.30319\csc.exe")

            for platform, file in
                [
                    "x64", "Parent.exe"
                    "anycpu", "Child.dll"
                ] do
                run
                    compiler
                    [
                        "/nologo"
                        $"/platform:{platform}"
                        $"/out:{file}"
                        "Probe.cs"
                    ]
                |> ignore

            let parent = Path.Combine(root, "Parent.exe")
            let selected = ProcessStartInfo("dotnet")
            TestUserDirectory.addTo selected

            if RuntimeInformation.OSArchitecture = Architecture.Arm64 then
                let resolved = run parent [ "dotnet" ]

                let nativeHost = Path.Combine(native, "dotnet.exe")
                Assert.That(resolved, Is.EqualTo(nativeHost).IgnoreCase)

                use stream = File.OpenRead resolved
                use image = new Reflection.PortableExecutable.PEReader(stream)
                Assert.That(image.PEHeaders.CoffHeader.Machine, Is.EqualTo(Reflection.PortableExecutable.Machine.Arm64))
                let runtime = Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.1")
                Directory.CreateDirectory runtime |> ignore
                File.Copy(resolved, Path.Combine(root, "dotnet.exe"))
                assertRefused (fun () -> TestUserDirectory.x64Host runtime |> ignore)
                Assert.That(selected.FileName, Is.EqualTo(expected))
                TestContext.Out.WriteLine("Bare dotnet resolved to Arm64. Refused an Arm64 replacement for the x64 host.")
            else
                Assert.That(selected.FileName, Is.EqualTo("dotnet"))

            let output = run parent [ selected.FileName; parent ]
            let expectedOutput = $"hook{Environment.NewLine}{expected}"
            Assert.That(output, Is.EqualTo(expectedOutput).IgnoreCase)
            TestContext.Out.WriteLine("The x64 hook ran before the stand-in child entered Main.")

            // Interrupt only the inert relay. Keep the descendant handle open across the interruption.
            let held = Path.Combine(root, "held")
            let release = Path.Combine(root, "release")
            use relay = Process.Start(prepare parent [ "relay" ])

            try
                let line = relay.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds 5.0).Result
                use leaf = Process.GetProcessById(Int32.Parse line)
                leaf.Handle |> ignore

                try
                    Assert.That(SpinWait.SpinUntil((fun () -> File.Exists held), 5000), Is.True)
                    relay.Kill()
                    Assert.That(relay.WaitForExit 5000, Is.True)
                    Assert.That(leaf.HasExited, Is.False)
                    Assert.That(File.Exists held, Is.True)
                finally
                    File.WriteAllText(release, "")
                    Assert.That(leaf.WaitForExit 5000, Is.True)

                Assert.That(leaf.ExitCode, Is.Zero)
                File.Delete held
                Assert.That(Directory.GetFiles(root, "held"), Is.Empty)
                TestContext.Progress.WriteLine("Synthetic relay exited. Descendant survived, then exited on release. Marker removed.")
            finally
                if not (relay.HasExited) then
                    relay.Kill true
                    Assert.That(relay.WaitForExit 5000, Is.True))

    /// Checks child preparation without starting a process, then simulates a separate run with two sibling profiles.
    [<Test>]
    let ``the selected profile reaches child preparation and missing redirects stop operations`` () =
        let completed = UserDirectorySetUp.CompletedProfile
        TestContext.Out.WriteLine($"CLI test process architecture: {Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}")
        let previous = UserConfiguration.userGraceDirectoryOverride
        let directory = TestUserDirectory.verifyOwned previous
        let profile = Path.GetDirectoryName directory
        let temporary = Path.Combine(profile, "t")
        Assert.That((completed = Some profile), Is.True, "No matching redirect completion was observed before the test.")

        let mutable entered = false

        /// Records entry without calling Grace.
        let standIn _ =
            entered <- true
            0

        TestUserDirectory.cliPaths profile directory temporary
        |> TestUserDirectory.checkRefusals

        let child = ProcessStartInfo("not-started")
        child.Environment.Clear()

        try
            UserConfiguration.userGraceDirectoryOverride <- None
            assertRefused TestUserDirectory.requireRedirect

            assertRefused (fun () ->
                TestUserDirectory.runGuarded UserConfiguration.userGraceDirectoryOverride standIn [||]
                |> ignore)

            Assert.That(entered, Is.False)
            assertRefused (fun () -> TestUserDirectory.addTo child)
            Assert.That(child.Environment, Is.Empty)
        finally
            UserConfiguration.userGraceDirectoryOverride <- previous

        TestUserDirectory.requireRedirect ()
        TestUserDirectory.runGuarded UserConfiguration.userGraceDirectoryOverride standIn [||]
        |> ignore

        Assert.That(entered, Is.True)
        TestUserDirectory.addTo child
        Assert.That(child.Environment[TestUserDirectory.OwnedProfileVariableName], Is.EqualTo(profile))
        Assert.That(child.Environment[TestUserDirectory.VariableName], Is.EqualTo(directory))
        Assert.That(child.Environment["DOTNET_STARTUP_HOOKS"], Is.EqualTo(typeof<UserDirectorySetUp>.Assembly.Location))
        Assert.That(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Is.EqualTo(temporary))

        withOwnedRoot (fun root ->
            let home = Path.Combine(root, "developer")
            let original = Path.Combine(home, ".grace")
            Directory.CreateDirectory original |> ignore

            // Exercise the same startup check used by NUnit and the child hook without starting Grace.
            let limit = AppContext.GetData RepositorySearch.RootSetting

            try
                AppContext.SetData(RepositorySearch.RootSetting, original)
                let refusal = Assert.Throws<InvalidOperationException>(fun () -> TestUserDirectory.checkStartupPaths profile directory temporary)
                Assert.That(refusal.Message, Does.Contain("repository search root differs"))
            finally
                AppContext.SetData(RepositorySearch.RootSetting, limit)

            TestUserDirectory.checkStartupPaths profile directory temporary

            let selected = Path.Combine(root, $"grace-tests-user-{Guid.NewGuid():N}", ".grace")
            let owned = TestUserDirectory.selectProfile root (Some selected)
            TestUserDirectory.claimProfile owned

            child.Environment[
                TestUserDirectory.RealProfileVariableName
            ] <- home

            child.Environment[
                TestUserDirectory.OwnedProfileVariableName
            ] <- owned

            child.Environment[ TestUserDirectory.VariableName ] <- selected

            /// Reads the simulated environment without falling back to the parent process.
            let read name =
                match child.Environment.TryGetValue name with
                | true, value -> Some value
                | _ -> None

            Assert.That(TestUserDirectory.acceptFromParent home read, Is.EqualTo((owned, selected)))
            child.Environment[ TestUserDirectory.VariableName ] <- original

            assertRefused (fun () ->
                TestUserDirectory.acceptFromParent home read
                |> ignore)

            child.Environment.Remove TestUserDirectory.VariableName
            |> ignore

            assertRefused (fun () ->
                TestUserDirectory.acceptFromParent home read
                |> ignore))

    /// Creates a link to a directory. Windows needs no special permission for a junction, unlike a symbolic link.
    let private createLink (path: string) (destination: string) =
        if OperatingSystem.IsWindows() then
            use mklink = Process.Start("cmd.exe", $"/c mklink /J \"{path}\" \"{destination}\"")
            mklink.WaitForExit()
            Assert.That(mklink.ExitCode, Is.Zero)
        else
            Directory.CreateSymbolicLink(path, destination)
            |> ignore

    /// Verifies that a run never takes over a directory that already exists, because it would later delete its files.
    [<Test>]
    let ``existing profile is refused and left alone`` () =
        withOwnedRoot (fun root ->
            let profile =
                Path.Combine(
                    root,
                    TestUserDirectory.ProfilePrefix
                    + Guid.NewGuid().ToString("N")
                )

            let file = Path.Combine(profile, "keep.txt")
            Directory.CreateDirectory(profile) |> ignore
            File.WriteAllText(file, "keep")

            assertRefused (fun () -> TestUserDirectory.claimProfile profile)

            Assert.That(Directory.GetFileSystemEntries profile, Is.EqualTo([| file |])))

    /// Verifies that when several runs claim the same new profile at once, one gets it and the others leave its files alone.
    /// Each round releases every claim together, so a check that is separate from creation lets two runs through.
    [<Test>]
    let ``only one of several competing runs gets a profile`` () =
        withOwnedRoot (fun root ->
            let competitors = 4

            for _ in 1..200 do
                let profile =
                    Path.Combine(
                        root,
                        TestUserDirectory.ProfilePrefix
                        + Guid.NewGuid().ToString("N")
                    )

                use start = new Barrier(competitors)
                let winners = ConcurrentQueue<string>()
                let refusals = ConcurrentQueue<string>()

                /// Claims the profile and, only when that succeeds, writes a file there as a run would.
                let compete (id: int) =
                    start.SignalAndWait()

                    try
                        TestUserDirectory.claimProfile profile
                        let file = Path.Combine(profile, $"run-{id}.txt")
                        File.WriteAllText(file, string id)
                        winners.Enqueue file
                    with
                    | :? InvalidOperationException as refusal -> refusals.Enqueue refusal.Message

                let threads =
                    [
                        for id in 1..competitors -> Thread((fun () -> compete id), IsBackground = true)
                    ]

                threads
                |> List.iter (fun thread -> thread.Start())

                threads |> List.iter (fun thread -> thread.Join())

                Assert.That(winners, Has.Count.EqualTo(1))
                Assert.That(refusals, Has.Count.EqualTo(competitors - 1))
                Assert.That(refusals, Has.All.StartsWith("Refusing to run Grace from a test"))

                Assert.That(
                    Directory.GetFileSystemEntries profile,
                    Is.EquivalentTo(
                        [
                            Path.Combine(profile, Constants.GraceConfigDirectory)
                            TestUserDirectory.temporaryDirectory profile
                            Seq.head winners
                        ]
                    )
                ))

    /// A made-up user's profile. Nothing creates it, and the tests that use it never touch the disk.
    let private fictionalHome = Path.Combine(fictional, "fictional-user")

    /// Checks a temporary directory against the made-up profile, on a made-up disk where every path exists. A path in `links` is
    /// a link, and each short name in `shortNames` stands for a long one. Returns whether it was accepted and the paths it looked at.
    let private checkOnFictionalDisk (links: string list) (shortNames: (string * string) list) (device: string -> string) (root: string) =
        let attempted = ResizeArray<string>()

        /// Records the path, then answers as a disk would.
        let locate (path: string) =
            attempted.Add path

            if List.contains path links then
                None
            else
                shortNames
                |> List.fold (fun (path: string) (short, long) -> path.Replace(short, long)) path
                |> Some

        let accepted =
            try
                TestUserDirectory.checkRootWith { Device = device; Locate = locate } fictionalHome root
                true
            with
            | :? InvalidOperationException as refusal ->
                Assert.That(refusal.Message, Does.StartWith("Refusing to run Grace from a test"))
                false

        accepted, List.ofSeq attempted

    /// What Windows reports for an ordinary drive.
    let private ordinaryDrive (_: string) = @"\Device\HarddiskVolume1"

    /// The made-up profile and the directories above it, in the order the check should look at them.
    let private aboveFictionalHome =
        [
            Path.GetPathRoot fictional
            fictional
            fictionalHome
        ]

    /// Verifies that a temporary directory whose text already shows it is, or may be, in a .grace directory is refused before
    /// the check looks at anything on disk.
    [<Test>]
    let ``temporary directory that names .grace is refused before any lookup`` () =
        let real = Path.Combine(fictionalHome, Constants.GraceConfigDirectory)

        for refused in
            [
                real
                Path.Combine(real, "temp")
                Path.Combine(fictionalHome, ".GRACE", "temp")
                Path.Combine(fictionalHome, "other", "..", ".grace", "temp")
                Path.Combine("relative", "temp")
                ""

                if OperatingSystem.IsWindows() then
                    @"\\?\" + Path.Combine(real, "temp")
                    @"\\.\" + Path.Combine(real, "temp")
                    Path.Combine(real, "temp").Replace('\\', '/')
                    Path.Combine(fictionalHome, ".grace.", "temp")
                    Path.Combine(fictionalHome, ".grace ", "temp")
                    Path.Combine(fictionalHome, ".grace::$INDEX_ALLOCATION", "temp")
                    Path.Combine(fictional, "FICTIO~1", ".grace", "temp")
                    @"\\fictional-server\share\temp"
                    @"\\?\UNC\fictional-server\share\temp"
            ] do
            Assert.That(checkOnFictionalDisk [] [] ordinaryDrive refused, Is.EqualTo((false, List.empty<string>)), refused)

    /// Verifies that a link stops the check, so it never looks at anything through the link.
    [<Test>]
    let ``temporary directory check stops at a link`` () =
        let link = Path.Combine(fictional, "link")

        let expected =
            aboveFictionalHome
            @ [
                Path.GetPathRoot fictional
                fictional
                link
            ]

        Assert.That(checkOnFictionalDisk [ link ] [] ordinaryDrive (Path.Combine(link, "temp")), Is.EqualTo((false, expected)))

    /// Verifies that an ordinary temporary directory in the profile is accepted, and that the check looks only at it, the
    /// profile and the directories above them.
    [<Test>]
    let ``temporary directory check looks only at its parents`` () =
        let temporary = Path.Combine(fictionalHome, "temp")

        let expected =
            aboveFictionalHome
            @ aboveFictionalHome @ [ temporary ]

        Assert.That(checkOnFictionalDisk [] [] ordinaryDrive temporary, Is.EqualTo((true, expected)))

    /// Verifies that a Windows short name directly in the profile is refused before the check looks at it, because it may stand
    /// for .grace. A short name anywhere else is safe to look up, and GitHub's Windows runners have one in TEMP.
    [<Test>]
    [<Platform("Win")>]
    let ``short name that may be .grace is refused before it is looked up`` () =
        let root = Path.GetPathRoot fictional
        let shortHome = Path.Combine(fictional, "FICTIO~1")

        let shortNames =
            [
                "FICTIO~1", "fictional-user"
                "GRACE~1", ".grace"
            ]

        let check = checkOnFictionalDisk [] shortNames ordinaryDrive

        Assert.That(check (Path.Combine(fictionalHome, "GRACE~1", "temp")), Is.EqualTo((false, aboveFictionalHome @ aboveFictionalHome)))

        Assert.That(
            check (Path.Combine(shortHome, "GRACE~1", "temp")),
            Is.EqualTo(
                (false,
                 aboveFictionalHome
                 @ [ root; fictional; shortHome ])
            )
        )

        // The check goes on from the long name it was told, so it can compare the next parent with the profile.
        Assert.That(
            check (Path.Combine(shortHome, "temp")),
            Is.EqualTo(
                (true,
                 aboveFictionalHome
                 @ [
                     root
                     fictional
                     shortHome
                     Path.Combine(fictionalHome, "temp")
                 ])
            )
        )

    /// Verifies that a drive that stands for another directory or a network share is refused before the check looks at it.
    /// Looking at the top of such a drive could already open .grace.
    [<Test>]
    [<Platform("Win")>]
    let ``temporary directory on a substituted drive is refused before any lookup`` () =
        let real = Path.Combine(fictionalHome, Constants.GraceConfigDirectory)

        for device in
            [
                @"\??\" + real
                @"\Device\HarddiskVolume1" + real.Substring 2
                @"\Device\LanmanRedirector\;Q:0000000000000001\fictional-server\share"
                ""
            ] do
            /// Answers for the made-up drive Q: and treats every other drive as ordinary.
            let deviceFor drive = if drive = "Q:" then device else ordinaryDrive drive
            Assert.That(checkOnFictionalDisk [] [] deviceFor @"Q:\temp", Is.EqualTo((false, List.empty<string>)), device)

    /// Verifies that a temporary directory is refused when a link in its path, or in the real profile's, could hide that they
    /// meet. The links and the made-up real profile are in this test's own directory, and the profile never gets a .grace.
    [<Test>]
    let ``temporary directory reached through a link is refused`` () =
        withOwnedRoot (fun root ->
            /// Creates a directory in this test's directory.
            let create (name: string) =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, name)
                    )
                    .FullName

            /// Creates a link in this test's directory.
            let link (name: string) (destination: string) =
                let path = Path.Combine(root, name)
                createLink path destination
                path

            let realProfile = create "home"
            let temporary = create (Path.Combine("home", "temp"))
            let linkedTemporary = link "linked-temp" temporary
            let linkedProfile = link "linked-home" realProfile

            Assert.DoesNotThrow(Action(fun () -> TestUserDirectory.checkRoot realProfile temporary))

            for profile, refused in
                [
                    realProfile, linkedTemporary
                    realProfile, Path.Combine(linkedProfile, "temp")
                    linkedProfile, temporary
                    realProfile, Path.Combine(root, "missing")
                ] do
                assertRefused (fun () -> TestUserDirectory.checkRoot profile refused)

            Assert.That(Directory.GetFileSystemEntries temporary, Is.Empty))

    /// Verifies that Windows' own answer is used for where a temporary directory is. A \\?\ path looks unrelated to the same path
    /// without that prefix. The made-up real profile and its .grace are in this test's own directory.
    [<Test>]
    [<Platform("Win")>]
    let ``temporary directory inside the real one is refused under another spelling`` () =
        withOwnedRoot (fun root ->
            let outside =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, "temp")
                    )
                    .FullName

            let inside =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, ".grace", "temp")
                    )
                    .FullName

            Assert.DoesNotThrow(Action(fun () -> TestUserDirectory.checkRoot root (@"\\?\" + outside)))
            assertRefused (fun () -> TestUserDirectory.checkRoot root (@"\\?\" + inside)))

    /// Creates a made-up repository, so that a search that looks here finds something.
    let private createRepository (directory: string) =
        let configDirectory = Path.Combine(directory, Constants.GraceConfigDirectory)

        Directory.CreateDirectory configDirectory
        |> ignore

        Configuration.saveConfigFile (Path.Combine(configDirectory, Constants.GraceConfigFileName)) (Configuration.GraceConfiguration())

    /// Checks the search used by config write --directory. The working directory has its own configuration.
    /// A second configuration in the made-up home stops even an unrestricted search inside this test's files.
    [<Test>]
    let ``explicit directory inspection stops before a parent profile`` () =
        withOwnedRoot (fun root ->
            let home = Path.Combine(root, "home")
            let allowed = Path.Combine(home, "allowed")
            let empty = Path.Combine(allowed, "empty")
            let repository = Path.Combine(allowed, "repository")
            let nested = Path.Combine(repository, "nested")

            for directory in [ empty; nested ] do
                Directory.CreateDirectory directory |> ignore

            for directory in [ root; home; repository ] do
                createRepository directory

            let previousDirectory = Environment.CurrentDirectory
            let previousLimit = AppContext.GetData RepositorySearch.RootSetting

            /// Reports malformed files separately so a parse error cannot pass as a refused lookup.
            let inspect directory =
                match Configuration.tryInspectDirectoryConfiguration directory with
                | Ok inspection -> Some inspection.RootDirectory
                | Error (Configuration.ConfigurationFileNotFound _) -> None
                | Error (Configuration.ConfigurationFileMalformed (_, message)) -> failwith message

            try
                Environment.CurrentDirectory <- repository
                AppContext.SetData(RepositorySearch.RootSetting, home)
                Assert.That(inspect empty, Is.EqualTo(Some home))

                AppContext.SetData(RepositorySearch.RootSetting, allowed)
                Assert.That(inspect empty, Is.EqualTo((None: string option)))
                Assert.That(inspect nested, Is.EqualTo(Some repository))

                AppContext.SetData(RepositorySearch.RootSetting, TestUserDirectory.NoSearch)
                Assert.That(inspect nested, Is.EqualTo((None: string option)))
            finally
                AppContext.SetData(RepositorySearch.RootSetting, previousLimit)
                Environment.CurrentDirectory <- previousDirectory)

    /// Exercises SDK address resolution without starting a request or allowing an unrestricted search.
    [<Test>]
    let ``SDK fallback cannot select a server from outside the allowed directory`` () =
        withOwnedRoot (fun root ->
            let key = Constants.EnvironmentVariables.GraceServerUri
            let previousUri = Environment.GetEnvironmentVariable key
            let previousDirectory = Environment.CurrentDirectory
            let previousLimit = AppContext.GetData RepositorySearch.RootSetting

            let allowed =
                Directory
                    .CreateDirectory(
                        Path.Combine(root, "allowed")
                    )
                    .FullName

            let directory = Directory.CreateDirectory(Path.Combine(root, Constants.GraceConfigDirectory))
            let uri = "https://ancestor.invalid"
            Configuration.saveConfigFile (Path.Combine(directory.FullName, Constants.GraceConfigFileName)) (Configuration.GraceConfiguration(ServerUri = uri))

            try
                Environment.SetEnvironmentVariable(key, null)
                Environment.CurrentDirectory <- allowed
                Configuration.resetConfiguration ()
                AppContext.SetData(RepositorySearch.RootSetting, allowed)

                Assert.Throws<InvalidOperationException> (fun () ->
                    Grace.SDK.Common.resolveGraceServerUri ()
                    |> ignore)
                |> ignore

                AppContext.SetData(RepositorySearch.RootSetting, root)
                Assert.That(Grace.SDK.Common.resolveGraceServerUri (), Is.EqualTo(uri))
            finally
                AppContext.SetData(RepositorySearch.RootSetting, previousLimit)
                Environment.CurrentDirectory <- previousDirectory
                Environment.SetEnvironmentVariable(key, previousUri)
                Configuration.resetConfiguration ())

    /// Runs both repository searches from a directory with a given limit, then restores everything. Returns what each found.
    let private searchFrom (directory: string) (limit: string) =
        let previousDirectory = Environment.CurrentDirectory
        let previousLimit = AppContext.GetData RepositorySearch.RootSetting

        try
            Environment.CurrentDirectory <- directory
            AppContext.SetData(RepositorySearch.RootSetting, limit)
            Configuration.resetConfiguration ()

            let shared =
                match Configuration.tryInspectCurrentDirectoryConfiguration () with
                | Ok inspection -> Some inspection.RootDirectory
                | Error _ -> None

            shared, Grace.CLI.HistoryStorage.tryFindRepoRoot directory
        finally
            AppContext.SetData(RepositorySearch.RootSetting, previousLimit)
            Environment.CurrentDirectory <- previousDirectory
            Configuration.resetConfiguration ()

    /// Verifies that searches find a repository inside the allowed directory and nothing outside it, however the path to the
    /// outside is spelled. A made-up profile with its own repository stands in for the real one. The repository at the top
    /// stops an unlimited search before it can leave this test's directory.
    [<Test>]
    let ``repository searches stay inside the allowed directory`` () =
        withOwnedRoot (fun root ->
            let home = Path.Combine(root, "home")
            let allowed = Path.Combine(home, "allowed")
            let work = Path.Combine(allowed, "work")
            let repository = Path.Combine(allowed, "repository")
            let nested = Path.Combine(repository, "nested")
            let linkOutside = Path.Combine(root, "home-link")
            let linkInside = Path.Combine(allowed, "home-link")

            for directory in [ work; nested ] do
                Directory.CreateDirectory directory |> ignore

            for directory in [ root; home; repository ] do
                createRepository directory

            createLink linkOutside home
            createLink linkInside home

            try
                /// Checks that both searches found the same repository, or that neither found one.
                let check directory limit (expected: string option) =
                    let shared, history = searchFrom directory limit
                    Assert.That(shared, Is.EqualTo expected, $"Configuration searched from {directory} with limit {limit}")
                    Assert.That(history, Is.EqualTo expected, $"History searched from {directory} with limit {limit}")

                // The control: without a limit, the search reaches the made-up profile.
                check work null (Some home)
                check nested allowed (Some repository)
                check work allowed None
                check home allowed None
                check root allowed None
                check (Path.Combine(linkInside, "allowed", "work")) allowed None
                check linkInside allowed None

                // Windows keeps the spelling of a current directory. Linux and macOS replace a link with the place it leads to.
                if OperatingSystem.IsWindows() then
                    check (Path.Combine(linkOutside, "allowed", "repository")) allowed None
                    check (repository.ToUpperInvariant()) allowed None
                    check (@"\\?\" + repository) allowed None

                // What runtimeconfig.json sets, and other values that aren't full paths.
                for limit in [ TestUserDirectory.NoSearch; ""; "." ] do
                    check nested limit None
            finally
                // Deletes the links first, so that deleting this test's directory can't follow one.
                for link in [ linkOutside; linkInside ] do
                    if Directory.Exists link then Directory.Delete link)

    /// Verifies that a linked .grace directory or configuration file isn't followed out of the allowed directory.
    [<Test>]
    let ``repository searches do not follow a linked configuration`` () =
        withOwnedRoot (fun root ->
            let allowed = Path.Combine(root, "allowed")
            let outside = Path.Combine(root, "outside")
            let link = Path.Combine(allowed, Constants.GraceConfigDirectory)
            Directory.CreateDirectory allowed |> ignore
            createRepository outside
            createLink link (Path.Combine(outside, Constants.GraceConfigDirectory))

            try
                Assert.That(searchFrom allowed null, Is.EqualTo((Some allowed, Some allowed)))
                Assert.That(searchFrom allowed root, Is.EqualTo((None, None)))
            finally
                Directory.Delete link)

    /// Verifies that code running before the redirect, such as while NUnit finds the tests, can't learn the real user
    /// directory. It asks only for the path and opens nothing.
    [<Test>]
    let ``user directory is refused before the redirect`` () =
        let previous = UserConfiguration.userGraceDirectoryOverride

        try
            UserConfiguration.userGraceDirectoryOverride <- None

            let refusal =
                Assert.Throws<InvalidOperationException>(
                    Action (fun () ->
                        UserConfiguration.getUserGraceDirectory ()
                        |> ignore)
                )

            Assert.That(refusal.Message, Does.StartWith("Refusing to use the real user directory"))
        finally
            UserConfiguration.userGraceDirectoryOverride <- previous

    /// Verifies that a run refuses to start when searches weren't refused from the start of its process. This run's own limit
    /// has moved on to its temporary directory, so it is an example of one that is refused.
    [<Test>]
    let ``run must start with searches refused`` () =
        let previous = AppContext.GetData RepositorySearch.RootSetting

        try
            assertRefused TestUserDirectory.requireNoSearchYet
            AppContext.SetData(RepositorySearch.RootSetting, null)
            assertRefused TestUserDirectory.requireNoSearchYet
            AppContext.SetData(RepositorySearch.RootSetting, TestUserDirectory.NoSearch)
            Assert.DoesNotThrow(Action TestUserDirectory.requireNoSearchYet)
        finally
            AppContext.SetData(RepositorySearch.RootSetting, previous)

    /// Verifies what a child process accepts from the test run, using a made-up real profile and run profile. A changed HOME, a
    /// directory outside the run's profile and one reached through a link are all refused.
    [<Test>]
    let ``child process keeps the test run's profile and refuses a changed HOME`` () =
        withOwnedRoot (fun root ->
            let real = Path.Combine(root, "home")

            let profile =
                Path.Combine(
                    root,
                    TestUserDirectory.ProfilePrefix
                    + Guid.NewGuid().ToString("N")
                )

            let directory = Path.Combine(profile, Constants.GraceConfigDirectory)
            let link = Path.Combine(profile, "link")

            for path in [ real; directory ] do
                Directory.CreateDirectory path |> ignore

            createLink link real

            /// Acts like a child whose real profile is `current` and which was given these three values.
            let accept current originalReal owned selected =
                TestUserDirectory.acceptFromParent current (fun name ->
                    if name = TestUserDirectory.RealProfileVariableName then originalReal
                    elif name = TestUserDirectory.OwnedProfileVariableName then owned
                    else selected)

            try
                Assert.That(accept real (Some real) (Some profile) (Some directory), Is.EqualTo((profile, directory)))

                for current, originalReal, owned, selected in
                    [
                        // HOME changed, so the child would protect the wrong directory.
                        profile, Some real, Some profile, Some directory
                        "", Some real, Some profile, Some directory
                        real, None, Some profile, Some directory
                        real, Some real, None, Some directory
                        real, Some real, Some root, Some directory
                        real, Some real, Some real, Some(Path.Combine(real, Constants.GraceConfigDirectory))
                        real, Some real, Some profile, None
                        real, Some real, Some profile, Some profile
                        real, Some real, Some profile, Some(Path.Combine(real, Constants.GraceConfigDirectory))
                        real, Some real, Some profile, Some(Path.Combine(link, Constants.GraceConfigDirectory))
                        real, Some real, Some profile, Some(Path.Combine(profile, "..", "home", Constants.GraceConfigDirectory))
                    ] do
                    assertRefused (fun () ->
                        accept current originalReal owned selected
                        |> ignore)
            finally
                Directory.Delete link)

    /// Verifies that a user directory outside this run's profile is refused even though it is also outside the real one.
    [<Test>]
    let ``only directories in this run's profile can be used`` () =
        let calls = ResizeArray<string>()
        let outside = Path.Combine(fictional, "run", Constants.GraceConfigDirectory)
        assertRefused (fun () -> TestUserDirectory.using outside (fun () -> calls.Add "action"))

        assertRefused (fun () ->
            TestUserDirectory.runGuarded
                (Some outside)
                (fun _ ->
                    calls.Add "main"
                    0)
                [||]
            |> ignore)

        Assert.That(calls, Is.Empty)

    /// Checks the two Doctor results and says whether the malformed file was the one the test wrote.
    let private foundMalformedConfig (configPath: string) (report: System.Text.Json.JsonElement) =
        let checks =
            report
                .GetProperty("ReturnValue")
                .GetProperty("Checks")

        Assert.That(checks.GetArrayLength(), Is.EqualTo(2))
        Assert.That(checks[ 0 ].GetProperty("Id").GetString(), Is.EqualTo("user-config.file.discover"))
        Assert.That(checks[ 0 ].GetProperty("Status").GetString(), Is.EqualTo("Ok"))
        Assert.That(checks[ 1 ].GetProperty("Id").GetString(), Is.EqualTo("user-config.file.parse"))
        Assert.That(checks[ 1 ].GetProperty("Status").GetString(), Is.EqualTo("Failed"))
        Assert.That(checks[ 1 ].GetProperty("Summary").GetString(), Does.StartWith("Could not parse user configuration:"))
        checks[ 0 ].GetProperty("Summary").GetString() = $"Found user configuration at {configPath}."

    /// A parse failure from another directory must not pass. Neither path is opened and no child starts.
    [<Test>]
    let ``Doctor reporting another malformed user configuration does not establish isolation`` () =
        let root = TestUserDirectory.verifyOwned UserConfiguration.userGraceDirectoryOverride
        let expected = Path.Combine(root, "first", "userconfig.json")
        let other = Path.Combine(root, "second", "userconfig.json")

        let checks =
            [|
                {| Id = "user-config.file.discover"; Status = "Ok"; Summary = $"Found user configuration at {other}." |}
                {| Id = "user-config.file.parse"; Status = "Failed"; Summary = "Could not parse user configuration: invalid JSON" |}
            |]

        let report = System.Text.Json.JsonSerializer.SerializeToElement({| ReturnValue = {| Checks = checks |} |})
        Assert.That(foundMalformedConfig expected report, Is.False)

    /// Verifies a separate CLI process reads the test's user configuration. The command is read-only, so if isolation
    /// ever breaks, this test fails without changing the developer's files.
    [<Test>]
    let ``CLI process started by a test uses the test user directory`` () =
        let root = Path.Combine(Path.GetTempPath(), $"grace-user-directory-{Guid.NewGuid():N}")
        TestUserDirectory.verify (Some root) |> ignore
        Directory.CreateDirectory(root) |> ignore

        try
            TestUserDirectory.using root (fun () ->
                let configPath = Path.Combine(root, "userconfig.json")
                File.WriteAllText(configPath, "{ synthetic malformed configuration")

                let startInfo =
                    ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

                for argument in
                    [
                        Path.Combine(AppContext.BaseDirectory, "grace.dll")
                        "--output"
                        "Json"
                        "doctor"
                        "--check"
                        "user-config.file.discover"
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

                Assert.That(cli.ExitCode, Is.EqualTo(1), error.Result)
                use document = System.Text.Json.JsonDocument.Parse(output.Result)
                Assert.That(foundMalformedConfig configPath document.RootElement, Is.True, "The child did not find the test's userconfig.json."))
        finally
            Directory.Delete(root, true)
