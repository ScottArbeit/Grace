namespace Grace.Server.Tests

open Grace.CLI.Tests
open Grace.Server.Tests.MissingDirectoryVersionRecoveryHelpers
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Exercises the CLI against an ordinary hosted Repository with an unchanged manifest beside a small edit.
[<NonParallelizable>]
module WatchManifestServerTests =
    let private large = "a/large.bin"
    let private small = "a/child.txt"

    /// Runs the Release CLI in the same isolated profile and Repository as the initial Save.
    let private start (saved: SavedRepository) arguments trace =
        let info = ProcessStartInfo("dotnet", WorkingDirectory = saved.RootDirectory, UseShellExecute = false, CreateNoWindow = true)
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress
        TestUserDirectory.addTo info
        info.ArgumentList.Add(Path.GetFullPath("../../../../Grace.CLI/bin/Release/net11.0/grace.dll", AppContext.BaseDirectory))

        for argument in arguments do
            info.ArgumentList.Add argument

        let file = if trace then Some(CliRequestTrace.enable info) else None
        let child = Process.Start info
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()
        child, output, errors, file

    /// Reaps only the child this test started, including on timeout or assertion failure.
    let private stop (child: Process) =
        if not child.HasExited then
            child.Kill(true)

        Assert.That(child.WaitForExit(10000), Is.True, "Grace process did not exit.")

    /// Include both streams on failure, including when Watch handles a failed trace write.
    let private reportExit (child: Process) stdout (stderr: string) unexpected =
        let failed = stderr.Contains(CliRequestTrace.failureMarker, StringComparison.Ordinal)

        if unexpected || failed then
            let arguments = child.StartInfo.ArgumentList |> Seq.skip 1 |> String.concat " "
            TestContext.Error.WriteLine($"grace {arguments} exited with {child.ExitCode}.\nstdout:\n{stdout}\nstderr:\n{stderr}")

        Assert.That(failed, Is.False, "Could not record the CLI request trace.")

    /// Waits for a bounded CLI command while draining both output streams.
    let private run saved arguments trace =
        task {
            let child, output, errors, file = start saved arguments trace
            use command = child

            try
                let exited = command.WaitForExit(60000)

                if not exited then
                    stop command

                let! stdout = output
                let! stderr = errors
                reportExit command stdout stderr (not exited || command.ExitCode <> 0)
                Assert.That(exited, Is.True, "Grace command timed out.")
                return command.ExitCode, stdout, file
            finally
                stop command
        }

    /// Requires a fresh, clean publication for the expected root, including after the Switch quiet period.
    let private waitClean saved (watch: Process) (root: Guid) =
        task {
            let timer = Stopwatch.StartNew()
            let mutable clean = false

            while not clean && timer.Elapsed < TimeSpan.FromSeconds(60.0) do
                Assert.That(watch.HasExited, Is.False, "Watch stopped before publishing a clean root.")
                let! code, output, _ = run saved [ "--output"; "Json"; "watch"; "--check" ] false

                if code = 0 then
                    use document = JsonDocument.Parse output
                    let status = document.RootElement.GetProperty("ReturnValue")

                    clean <-
                        status.GetProperty("CanUseIncrementalStatus").GetBoolean()
                        && status.GetProperty("Mode").GetString() = "HealthyIncremental"
                        && status.GetProperty("RootDirectoryId").GetGuid() = root
                        && (status.GetProperty("SafetyFlags").EnumerateArray()
                            |> Seq.exists (fun flag -> flag.GetString() = "cleanWorkingTree"))

                if not clean then
                    do! Task.Delay(250)

            Assert.That(clean, Is.True, $"Watch did not publish a clean root {root}.")
            Assert.That(watch.HasExited, Is.False)
        }

    /// Checks the persisted local reference, including its binding to the current DirectoryVersion.
    let private checkLocal (status: GraceStatus) expected =
        let parent = status.Index[idInStatus status "a"]
        let file = parent.Files |> Seq.find (fun file -> file.RelativePath = large)
        let actual = Grace.CLI.Services.trySavedContentReference parent.DirectoryVersionId file
        Assert.That(actual, Is.EqualTo(Some expected))

    /// Looks up a single file through the server's saved Reference.
    let private findFile (tree: DirectoryVersion array) path =
        tree
        |> Seq.collect (fun directory -> directory.Files)
        |> Seq.filter (fun file -> file.RelativePath = path)
        |> Seq.exactlyOne

    /// Compares the entire reference and each ContentBlock in order, including offsets and lengths.
    let private checkManifest status tree (expected: FileContentReference) =
        let actual = (findFile tree large).ContentReference
        Assert.That(actual, Is.EqualTo(expected))
        Assert.That(actual.Manifest.Value.Blocks |> Seq.toArray, Is.EqualTo(expected.Manifest.Value.Blocks |> Seq.toArray))
        checkLocal status expected

    /// Requires exactly the original working files outside .grace and compares every byte.
    let private checkFiles (saved: SavedRepository) (bytes: byte array) =
        let paths =
            Directory.EnumerateFiles(saved.RootDirectory, "*", SearchOption.AllDirectories)
            |> Seq.map (fun file -> Path.GetRelativePath(saved.RootDirectory, file).Replace('\\', '/'))
            |> Seq.filter (fun path -> not (path.StartsWith(Constants.GraceConfigDirectory + "/", StringComparison.Ordinal)))
            |> Seq.toArray

        Assert.That(paths, Is.EquivalentTo(large :: savedFiles))

        for path in paths do
            let expected = if path = large then bytes else Encoding.UTF8.GetBytes($"first save of {path}")
            let actual = File.ReadAllBytes(Path.Combine(saved.RootDirectory, path))
            Assert.That(actual.AsSpan().SequenceEqual(expected), Is.True, path)

    /// Saves a deterministic binary file, then verifies that the server actually chose multiple distinct blocks.
    let private withManifest (testBody: SavedRepository -> GraceStatus -> byte array -> FileContentReference -> Task<string>) =
        task {
            let mutable workingCopy = ""
            let mutable receipt = ""

            do!
                withFirstSaveAsync (fun saved ->
                    task {
                        workingCopy <- saved.RootDirectory
                        let bytes = Array.zeroCreate<byte>(2 * 1024 * 1024)
                        Random(2473).NextBytes(bytes)
                        File.WriteAllBytes(Path.Combine(workingCopy, large), bytes)
                        saveThroughCli "add multi-block file"
                        let! status, tree = assertLatestSaveTreeIsCompleteAsync saved
                        let reference = (findFile tree large).ContentReference
                        Assert.That(reference.ReferenceType, Is.EqualTo(FileContentReferenceType.FileManifest))
                        let blocks = reference.Manifest.Value.Blocks
                        Assert.That(blocks |> Seq.distinctBy (fun block -> block.Address) |> Seq.length, Is.GreaterThan(1))
                        checkLocal status reference
                        checkFiles saved bytes
                        let! counts = testBody saved status bytes reference
                        receipt <- counts
                    })

            Assert.That(Directory.Exists workingCopy, Is.False, "Temporary working copy was not removed.")
            logToTestConsole $"Issue #2473 {receipt}. Temporary working copy removed."
        }

    /// Returns the latest Save after Watch has published the small edit to the server.
    let private waitForSave (saved: SavedRepository) (watch: Process) previous =
        task {
            /// Poll the server independently so these reads never enter the CLI request counts.
            let getBranch () = BranchServerTestHelpers.getBranchAsync (string saved.RepositoryId) (string saved.BranchId)
            let timer = Stopwatch.StartNew()
            let! initial = getBranch ()
            let mutable latest = initial.LatestSave

            while latest.ReferenceId = previous && timer.Elapsed < TimeSpan.FromSeconds(60.0) do
                Assert.That(watch.HasExited, Is.False)
                do! Task.Delay(250)
                let! branch = getBranch ()
                latest <- branch.LatestSave

            Assert.That(latest.ReferenceId, Is.Not.EqualTo(previous))
            return latest
        }

    /// Reads a completed child's measurements. The test profile owns any traces left by a failed command.
    let private readTrace file =
        let path = Option.get file
        let lines = File.ReadAllLines path
        File.Delete path
        Assert.That(lines, Does.Not.Contain("error"))
        Assert.That(lines, Does.Not.Contain("list"))
        lines

    /// Selects the root IDs for a single operation in request order.
    let private roots operation (lines: string array) =
        lines
        |> Array.filter (fun line -> line.StartsWith(operation + " ", StringComparison.Ordinal))
        |> Array.map (fun line -> Guid.Parse(line.Substring(operation.Length + 1)))

    /// Watch must save the small edit once and remain clean when Switch restores the earlier Reference.
    [<Test>]
    let WatchSavesOnceAndSwitchReadsOnlyTheSelectedRoot () =
        withManifest (fun saved original bytes reference ->
            task {
                let! before = saveCountAsync saved
                let! branch = BranchServerTestHelpers.getBranchAsync (string saved.RepositoryId) (string saved.BranchId)
                let earlier = branch.LatestSave
                // Issue #1649 can leave Watch's local boundary stale after Save. Keep Doctor outside the request trace.
                let! repairCode, _, _ = run saved [ "doctor"; "--repair-local-state" ] false
                Assert.That(repairCode, Is.Zero)
                let! repaired, tree = assertLatestSaveTreeIsCompleteAsync saved
                Assert.That(repaired.RootDirectoryId, Is.EqualTo(original.RootDirectoryId))
                checkManifest repaired tree reference
                checkFiles saved bytes
                let child, output, errors, trace = start saved [ "watch" ] true
                use watch = child
                let mutable stopped = false

                try
                    do! waitClean saved watch original.RootDirectoryId
                    let edit = "small edit observed by Watch"
                    File.WriteAllText(Path.Combine(saved.RootDirectory, small), edit)
                    let! automatic = waitForSave saved watch earlier.ReferenceId
                    do! waitClean saved watch automatic.DirectoryId
                    let! status, tree = assertLatestSaveTreeIsCompleteAsync saved
                    checkManifest status tree reference
                    Assert.That((findFile tree small).Blake3Hash, Is.EqualTo(ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes edit)))
                    let! afterEdit = saveCountAsync saved
                    Assert.That(afterEdit, Is.EqualTo(before + 1))

                    let! exitCode, _, switchTrace = run saved [ "branch"; "switch"; "--reference-id"; string earlier.ReferenceId ] true
                    Assert.That(exitCode, Is.Zero)
                    let switched = readTrace switchTrace
                    let reads = roots "read" switched
                    Assert.That(reads, Is.EqualTo([| original.RootDirectoryId |]))
                    Assert.That(roots "save" switched, Is.Empty)
                    do! waitClean saved watch original.RootDirectoryId
                    // Allow filesystem events from Switch to pass Watch's one-second quiet window and timer.
                    do! Task.Delay(3500)
                    do! waitClean saved watch original.RootDirectoryId
                    let! restored = Grace.CLI.Services.readGraceStatusFile ()
                    Assert.That(restored.RootDirectoryId, Is.EqualTo(original.RootDirectoryId))
                    checkLocal restored reference
                    checkFiles saved bytes
                    Assert.That(watch.HasExited, Is.False)
                    stop watch
                    stopped <- true
                    let! stdout = output
                    let! stderr = errors
                    reportExit watch stdout stderr false
                    let watched = readTrace trace
                    Assert.That(watched, Does.Contain("negotiate"))
                    Assert.That(watched, Does.Contain("events"))
                    let saves = roots "save" watched
                    let watchReads = roots "read" watched
                    Assert.That(saves, Is.EqualTo([| automatic.DirectoryId |]))
                    Assert.That(watchReads, Is.Empty)
                    let! afterSwitch = saveCountAsync saved
                    Assert.That(afterSwitch, Is.EqualTo(afterEdit))

                    return
                        $"Watch stopped, {saves.Length} Save, {watchReads.Length} recursive reads. "
                        + $"Switch made {reads.Length} selected-root read and {afterSwitch - afterEdit} extra Saves"
                finally
                    if not stopped then
                        stop watch
                        reportExit watch (output.GetAwaiter().GetResult()) (errors.GetAwaiter().GetResult()) true
            })

    /// Give the manifest's parent an unknown ID locally so the server refuses the first DirectoryVersion upload.
    [<Test>]
    let RecoveryRebuildsTheMissingParentWithItsExactManifest () =
        withManifest (fun saved original bytes reference ->
            task {
                let parent = idInStatus original "a"
                let missing = Guid.NewGuid()
                let! response = getDirectoryVersionResponseAsync saved.RepositoryId missing
                use answer = response
                do! assertTypedMissing [| missing |] answer
                do! renameInLocalStatus [ (parent, missing) ]
                let! before = saveCountAsync saved
                File.WriteAllText(Path.Combine(saved.RootDirectory, "c/sibling.txt"), "trigger recovery")
                let! code, _, trace = run saved [ "branch"; "save"; "--message"; "recover missing manifest parent" ] true
                Assert.That(code, Is.Zero)
                let requests = readTrace trace
                let uploads = requests |> Array.filter ((=) "upload")
                Assert.That(uploads.Length, Is.EqualTo(2))
                let! status, tree = assertLatestSaveTreeIsCompleteAsync saved
                let rebuilt = idInStatus status "a"
                Assert.That([ parent; missing ], Does.Not.Contain(rebuilt))
                Assert.That(tree |> Array.map (fun directory -> directory.DirectoryVersionId), Does.Contain(rebuilt))
                let recoveredParent = tree |> Array.find (fun directory -> directory.DirectoryVersionId = rebuilt)
                Assert.That((findFile [| recoveredParent |] large).ContentReference, Is.EqualTo(reference))
                checkManifest status tree reference
                Assert.That(File.ReadAllBytes(Path.Combine(saved.RootDirectory, large)).AsSpan().SequenceEqual(bytes), Is.True)
                let saves = roots "save" requests
                Assert.That(saves, Is.EqualTo([| status.RootDirectoryId |]))
                let! after = saveCountAsync saved
                Assert.That(after, Is.EqualTo(before + 1))
                let reads = roots "read" requests
                return $"Recovery made {uploads.Length} DirectoryVersion uploads, {reads.Length} recursive reads and {saves.Length} Save"
            })
