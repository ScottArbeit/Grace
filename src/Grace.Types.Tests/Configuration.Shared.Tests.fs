namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Client.Theme
open NUnit.Framework
open System
open System.Drawing
open System.IO
open System.Reflection
open System.Runtime.Loader

/// Covers what callers see when graceconfig.json can or can't be read while Grace picks its output colors.
/// Colors are chosen once per process, so each case loads its own copy of Grace.Shared.
/// Every file lives below the test output directory, and none of these cases reads the user's profile.
[<TestFixture; NonParallelizable>]
type ConfigurationSharedTests() =

    /// Runs an action with a disposable repository directory as the current directory.
    let withConfigurationFile (contents: string) action =
        let root = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"configuration-{Guid.NewGuid():N}")
        let configurationPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
        let previousDirectory = Environment.CurrentDirectory

        Directory.CreateDirectory(Path.GetDirectoryName configurationPath)
        |> ignore

        try
            File.WriteAllText(configurationPath, contents)
            Environment.CurrentDirectory <- root
            action configurationPath
        finally
            Environment.CurrentDirectory <- previousDirectory
            Directory.Delete(root, recursive = true)

    /// Loads a separate copy of Grace.Shared, so its colors are chosen again, and returns its Configuration module.
    let loadConfigurationModule () =
        let context = AssemblyLoadContext($"configuration-{Guid.NewGuid():N}")
        let assembly = context.LoadFromAssemblyPath(typeof<GraceConfiguration>.Assembly.Location)
        assembly.GetType("Grace.Shared.Client.Configuration", throwOnError = true)

    /// Reads the color for important text from a loaded Configuration module.
    let importantColor (configurationModule: Type) =
        configurationModule
            .GetNestedType("Colors")
            .GetProperty("Important")
            .GetValue(null)
        :?> string

    /// Calls Current() and returns the exception that its caller would catch.
    let currentFailure (configurationModule: Type) =
        let reflected =
            Assert.Throws<TargetInvocationException> (fun () ->
                configurationModule
                    .GetMethod("Current")
                    .Invoke(null, Array.empty)
                |> ignore)

        reflected.InnerException

    /// Checks that an unreadable file gives one clear error, default colors, and no change to the file.
    let assertUnreadableConfiguration configurationPath =
        let configurationModule = loadConfigurationModule ()
        let failure = currentFailure configurationModule

        Assert.Multiple (fun () ->
            Assert.That(failure, Is.TypeOf<InvalidOperationException>())
            Assert.That(failure.Message, Does.Contain(configurationPath: string))
            Assert.That(failure.Message, Does.Not.Contain("Stack trace"))
            Assert.That(failure.Message, Does.Not.Contain("   at "))
            Assert.That(importantColor configurationModule, Is.EqualTo(DefaultTheme.DisplayColorOptions[DisplayColor.Important])))

        failure

    /// A theme saved in a valid configuration file still supplies the colors.
    [<Test>]
    member _.ValidConfigurationKeepsItsChosenTheme() =
        let chosen = Theme.Create "Chosen" (Array.create 8 (Color.FromArgb(0x12, 0x34, 0x56)))

        withConfigurationFile (Utilities.serialize (GraceConfiguration(Themes = [| chosen |]))) (fun _ ->
            Assert.That(loadConfigurationModule () |> importantColor, Is.EqualTo("#123456")))

    /// Invalid JSON is reported with the file's name and the position of the mistake.
    [<Test>]
    member _.InvalidJsonNamesTheFileAndUsesDefaultColors() =
        let contents = "{ not json"

        withConfigurationFile contents (fun configurationPath ->
            let failure = assertUnreadableConfiguration configurationPath
            Assert.That(failure.Message, Does.Contain("LineNumber: 0"))
            Assert.That(File.ReadAllText configurationPath, Is.EqualTo(contents)))

    /// Verbose output asks for a color first. Falling back to that color must not hide a mistyped setting or cache defaults.
    [<Test>]
    member _.ChoosingColorsFirstStillReportsAMistypedSettingAndAllowsCorrection() =
        withConfigurationFile """{"Prefetch":"main"}""" (fun path ->
            let original = File.ReadAllBytes(path)
            let configurationModule = loadConfigurationModule ()
            Assert.That(importantColor configurationModule, Is.EqualTo(DefaultTheme.DisplayColorOptions[DisplayColor.Important]))
            let failure = currentFailure configurationModule
            Assert.That(failure, Is.TypeOf<InvalidOperationException>())
            Assert.That(failure.Message, Does.Contain(path))
            Assert.That(failure.Message, Does.Contain("$.Prefetch"))
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original))

            File.WriteAllText(path, """{"Prefetch":["main"]}""")

            let corrected =
                configurationModule
                    .GetMethod("Current")
                    .Invoke(null, Array.empty)

            let prefetch =
                corrected
                    .GetType()
                    .GetProperty("Prefetch")
                    .GetValue(corrected)
                :?> string array

            Assert.That(prefetch, Is.EqualTo([| "main" |])))

    /// A file that another program holds open is reported the same way.
    [<Test>]
    member _.LockedFileNamesTheFileAndUsesDefaultColors() =
        withConfigurationFile (Utilities.serialize (GraceConfiguration())) (fun configurationPath ->
            use _ = new FileStream(configurationPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)

            assertUnreadableConfiguration configurationPath
            |> ignore)
