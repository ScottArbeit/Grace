namespace Grace.CLI.Tests

open Grace.Shared.Client.UserConfiguration
open NUnit.Framework
open System
open System.IO

/// Checks the shared readers without dispatching a command. The user directory override is process-wide.
[<NonParallelizable>]
module UserConfigurationParsingTests =

    /// Give each case a separate directory under the test run's redirected directory. Check the path before any file access.
    let private withUserFile action =
        let root =
            userGraceDirectoryOverride
            |> Option.defaultWith (fun () -> failwith "The test user directory was not set.")

        let directory = Path.Combine(root, $"configuration-{Guid.NewGuid():N}")
        let path = Path.Combine(directory, "userconfig.json")

        TestUserDirectory.using directory (fun () ->
            Assert.That(getUserConfigurationPath (), Is.EqualTo(path))
            Directory.CreateDirectory(directory) |> ignore
            action path)

    /// Inspection must report the existing file, and loading must distinguish a read failure from first use.
    let private assertReadFailure (path: string) =
        let inspection = tryInspectUserConfiguration ()
        Assert.That(inspection.Path, Is.EqualTo(path))
        Assert.That(inspection.Exists, Is.True)
        Assert.That(inspection.Configuration.IsNone, Is.True)
        Assert.That(inspection.ErrorMessage |> Option.defaultValue "", Is.Not.Empty)

        let loaded = loadUserConfiguration ()
        Assert.That(loaded.WasCorrupt, Is.True)
        Assert.That(loaded.CreatedNew, Is.False)
        Assert.That(loaded.ErrorMessage |> Option.defaultValue "", Is.Not.Empty)

    /// Neither reader should replace a mistyped setting, an unfinished edit or an empty configuration with defaults.
    [<TestCase("""{"History":{"Enabled":true,"RetentionDays":9o}}""")>]
    [<TestCase("""{"History":{"Enabled":"ture"}}""")>]
    [<TestCase("""{"History":{"MaxEntries":42""")>]
    [<TestCase("null")>]
    [<TestCase("")>]
    let ``invalid user configuration survives both reads byte for byte`` (contents: string) =
        withUserFile (fun path ->
            File.WriteAllText(path, contents)
            let original = File.ReadAllBytes(path)
            assertReadFailure path
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original)))

    /// A temporary sharing violation must leave the original settings available on the next read.
    [<Test>]
    let ``a locked user configuration can be read after the lock is released`` () =
        withUserFile (fun path ->
            File.WriteAllText(path, """{"History":{"Enabled":true,"MaxEntries":37}}""")
            let original = File.ReadAllBytes(path)

            do
                use _lock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                assertReadFailure path

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original))
            let loaded = loadUserConfiguration ()
            Assert.That(loaded.WasCorrupt, Is.False)
            Assert.That(loaded.Configuration.History.Enabled, Is.True)
            Assert.That(loaded.Configuration.History.MaxEntries, Is.EqualTo(37)))

    /// Inspection leaves a missing file alone. Only the first load creates it.
    [<Test>]
    let ``a missing user configuration is created once`` () =
        withUserFile (fun path ->
            let inspection = tryInspectUserConfiguration ()
            Assert.That(inspection.Exists, Is.False)
            Assert.That(inspection.ErrorMessage.IsNone, Is.True)
            Assert.That(File.Exists(path), Is.False)

            let first = loadUserConfiguration ()
            Assert.That(first.CreatedNew, Is.True)
            Assert.That(first.WasCorrupt, Is.False)
            Assert.That(File.Exists(path), Is.True)
            let next = loadUserConfiguration ()
            Assert.That(next.CreatedNew, Is.False)
            Assert.That(next.WasCorrupt, Is.False)
            Assert.That(next.Configuration.History.Enabled, Is.False))
