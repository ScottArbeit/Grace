namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Utilities
open NodaTime
open NUnit.Framework
open Spectre.Console
open System
open System.Globalization
open System.IO
open System.Text.Json

/// Groups history command coverage for the CLI test project.
[<TestFixture>]
module HistoryCommandTests =
    /// Builds a deterministic entry for test scenarios fixture for the CLI history assertions.
    let private createEntry (offsetMinutes: float) (source: string option) (commandLine: string) : HistoryStorage.HistoryEntry =
        let timestamp = getCurrentInstant ()
        let offset = Duration.FromMinutes(offsetMinutes)

        {
            id = Guid.NewGuid()
            timestampUtc = timestamp.Plus(offset)
            argvOriginal = [| "history"; "show" |]
            argvNormalized = [| "history"; "show" |]
            commandLine = commandLine
            cwd = Environment.CurrentDirectory
            repoRoot = None
            repoName = None
            repoBranch = None
            graceVersion = "0.1"
            exitCode = 0
            durationMs = 5L
            parseSucceeded = true
            redactions = List.empty
            source = source
        }

    /// Run alone because Common captures the process culture the first time the CLI loads.
    [<Test; NonParallelizable; Explicit("Requires a fresh test host for CLI language selection")>]
    let JapaneseHistoryWhen () =
        TestUserDirectory.requireRedirect ()
        let path = HistoryStorage.getHistoryFilePath ()
        let originalCulture = CultureInfo.CurrentCulture
        let originalConsole = AnsiConsole.Console
        use writer = new StringWriter()
        let entry = { createEntry -5.5 None "branch list" with cwd = "demo" }
        let options = JsonSerializerOptions(Constants.JsonSerializerOptions, WriteIndented = false)
        let line = JsonSerializer.Serialize(entry, options)
        use history = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)

        try
            history.Write(System.Text.Encoding.UTF8.GetBytes(line))
            history.Close()
            CultureInfo.CurrentCulture <- CultureInfo.GetCultureInfo("ja-JP")
            AnsiConsole.Console <- AnsiConsole.Create(AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput(writer)))
            AnsiConsole.Profile.Width <- 160
            let result = TestUserDirectory.runMain [| "history"; "show" |]
            let output = writer.ToString()
            TestContext.Out.WriteLine(output)
            Assert.That(result, Is.EqualTo 0)
            Assert.That(output, Does.Match @"(?m)^[║|]\s*#\s*[│|]\s*When\s*[│|]")
            Assert.That(output, Does.Match @"(?m)^[║|]\s*1\s*[│|]\s*5 分前\s*[│|].*branch list")
        finally
            CultureInfo.CurrentCulture <- originalCulture
            AnsiConsole.Console <- originalConsole
            history.Dispose()
            File.Delete(path)

    /// Verifies that filter entries applies case insensitive source filter.
    [<Test>]
    let ``filterEntries applies case insensitive source filter`` () =
        let entries =
            [
                createEntry 0.0 (Some "codex") "workitem show"
                createEntry 1.0 (Some "manual") "workitem show"
                createEntry 2.0 None "workitem show"
            ]

        let filtered = History.filterEntries entries 50 false false false None None (Some "CODEX")

        filtered.Length |> should equal 1
        filtered[0].source |> should equal (Some "codex")

    /// Verifies that filter entries combines source and text filters.
    [<Test>]
    let ``filterEntries combines source and text filters`` () =
        let entries =
            [
                createEntry 0.0 (Some "codex") "branch status"
                createEntry 1.0 (Some "codex") "workitem show --id 10"
                createEntry 2.0 (Some "manual") "workitem show --id 11"
            ]

        let filtered = History.filterEntries entries 50 false false false None (Some "workitem") (Some "codex")

        filtered.Length |> should equal 1
        filtered[0].source |> should equal (Some "codex")

        filtered[0].commandLine |> should contain "workitem"
