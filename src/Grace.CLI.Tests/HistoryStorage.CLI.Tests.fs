namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.Shared
open Grace.Shared.Client
open Grace.Shared.Utilities
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Text.Json

/// Groups history storage coverage for the CLI test project.
[<NonParallelizable>]
module HistoryStorageTests =

    /// Runs the supplied action with file backup applied.
    let private withFileBackup (path: string) (action: unit -> unit) =
        let backupPath = path + ".testbackup"
        let hadExisting = File.Exists(path)

        if hadExisting then File.Copy(path, backupPath, true)

        try
            action ()
        finally
            if hadExisting then
                File.Copy(backupPath, path, true)
                File.Delete(backupPath)
            elif File.Exists(path) then
                File.Delete(path)

    /// Builds random string test data used to exercise CLI history Storage behavior.
    let private randomString (random: Random) =
        let length = random.Next(8, 32)
        let chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
        let buffer = Array.zeroCreate<char> length

        for i in 0 .. length - 1 do
            buffer[i] <- chars[random.Next(chars.Length)]

        String(buffer)

    /// Verifies that redacts token values.
    [<Test>]
    let ``redacts --token values`` () =
        let config = UserConfiguration.UserConfiguration()
        let random = Random(1337)

        for _ in 0..49 do
            let value = randomString random
            let args = [| "--token"; value |]
            /// Builds redacted test data used to exercise CLI history Storage behavior.
            let redacted, _ = HistoryStorage.redactArguments args config.History

            redacted
            |> Array.exists (fun arg -> arg = value)
            |> should equal false

    /// Verifies that redacts token=value values.
    [<Test>]
    let ``redacts --token=value values`` () =
        let config = UserConfiguration.UserConfiguration()
        let random = Random(7331)

        for _ in 0..49 do
            let value = randomString random
            let args = [| $"--token={value}" |]
            /// Builds redacted test data used to exercise CLI history Storage behavior.
            let redacted, _ = HistoryStorage.redactArguments args config.History

            redacted
            |> Array.exists (fun arg -> arg.Contains(value, StringComparison.Ordinal))
            |> should equal false

    /// Verifies that parses valid durations.
    [<TestCase("30s", 30.0)>]
    [<TestCase("10m", 600.0)>]
    [<TestCase("24h", 86400.0)>]
    [<TestCase("7d", 604800.0)>]
    let ``parses valid durations`` (input: string, expectedSeconds: float) =
        match HistoryStorage.tryParseDuration input with
        | Ok duration ->
            duration.TotalSeconds
            |> should equal expectedSeconds
        | Error error -> Assert.Fail($"Expected Ok, got Error: {error}")

    /// Verifies that rejects invalid durations.
    [<TestCase("")>]
    [<TestCase("10x")>]
    [<TestCase("abc")>]
    [<TestCase("10")>]
    let ``rejects invalid durations`` (input: string) =
        match HistoryStorage.tryParseDuration input with
        | Ok _ -> Assert.Fail("Expected Error, got Ok.")
        | Error _ -> Assert.Pass()

    /// Verifies that read history entries skips corrupt lines.
    [<Test>]
    let ``readHistoryEntries skips corrupt lines`` () =
        let historyPath = HistoryStorage.getHistoryFilePath ()
        let historyDir = Path.GetDirectoryName(historyPath)
        Directory.CreateDirectory(historyDir) |> ignore

        let options = JsonSerializerOptions(Constants.JsonSerializerOptions)
        options.WriteIndented <- false

        let entry: HistoryStorage.HistoryEntry =
            {
                id = Guid.NewGuid()
                timestampUtc = getCurrentInstant ()
                argvOriginal = [| "branch"; "status" |]
                argvNormalized = [| "branch"; "status" |]
                commandLine = "branch status"
                cwd = Environment.CurrentDirectory
                repoRoot = None
                repoName = None
                repoBranch = None
                graceVersion = "0.1"
                exitCode = 0
                durationMs = 10L
                parseSucceeded = true
                redactions = List.empty
                source = None
            }

        let json = JsonSerializer.Serialize(entry, options)

        withFileBackup historyPath (fun () ->
            File.WriteAllLines(historyPath, [| json; "not json" |])
            let result = HistoryStorage.readHistoryEntries ()
            result.Entries.Length |> should equal 1
            result.CorruptCount |> should equal 1)

    /// Verifies that prunes history to max entries.
    [<Test>]
    let ``prunes history to max entries`` () =
        let historyPath = HistoryStorage.getHistoryFilePath ()
        let configPath = UserConfiguration.getUserConfigurationPath ()
        let historyDir = Path.GetDirectoryName(historyPath)
        Directory.CreateDirectory(historyDir) |> ignore

        withFileBackup configPath (fun () ->
            withFileBackup historyPath (fun () ->
                let configuration = UserConfiguration.UserConfiguration()
                configuration.History.Enabled <- true
                configuration.History.MaxEntries <- 2
                configuration.History.MaxFileBytes <- 1024L * 1024L
                configuration.History.RetentionDays <- 365

                match UserConfiguration.saveUserConfiguration configuration with
                | Ok _ -> ()
                | Error error -> Assert.Fail(error)

                File.WriteAllText(historyPath, String.Empty)

                let start = getCurrentInstant ()

                for offset in [ 0..2 ] do
                    let timestamp = start.Plus(Duration.FromMinutes(float offset))

                    HistoryStorage.tryRecordInvocation
                        {
                            argvOriginal = [| "branch"; "status" |]
                            argvNormalized = [| "branch"; "status" |]
                            cwd = Environment.CurrentDirectory
                            exitCode = 0
                            durationMs = 5L
                            parseSucceeded = true
                            timestampUtc = timestamp
                            source = None
                        }

                let result = HistoryStorage.readHistoryEntries ()
                result.Entries.Length |> should equal 2))

    /// Records one finished command with the given arguments and start time.
    let private recordCommand (argv: string array) (timestamp: Instant) =
        HistoryStorage.tryRecordInvocation
            {
                argvOriginal = argv
                argvNormalized = argv
                cwd = Path.GetTempPath()
                exitCode = 0
                durationMs = 5L
                parseSucceeded = true
                timestampUtc = timestamp
                source = None
            }

    /// Runs the action with an empty history file and history turned on with the given limits.
    let private withHistoryLimits (maxEntries: int) (maxFileBytes: int64) (retentionDays: int) (action: string -> unit) =
        let historyPath = HistoryStorage.getHistoryFilePath ()

        Directory.CreateDirectory(Path.GetDirectoryName(historyPath))
        |> ignore

        withFileBackup (UserConfiguration.getUserConfigurationPath ()) (fun () ->
            withFileBackup historyPath (fun () ->
                let configuration = UserConfiguration.UserConfiguration()
                configuration.History.Enabled <- true
                configuration.History.MaxEntries <- maxEntries
                configuration.History.MaxFileBytes <- maxFileBytes
                configuration.History.RetentionDays <- retentionDays

                match UserConfiguration.saveUserConfiguration configuration with
                | Ok _ -> ()
                | Error error -> Assert.Fail(error)

                File.WriteAllText(historyPath, String.Empty)
                action historyPath))

    /// Verifies that a command killed while writing its entry loses only that entry, not the next command's.
    [<Test>]
    let ``an entry recorded after a torn last line is kept`` () =
        withHistoryLimits 100 (1024L * 1024L) 365 (fun historyPath ->
            let start = getCurrentInstant ()
            recordCommand [| "branch"; "first" |] start
            File.AppendAllText(historyPath, "{\"id\":\"0b0f")
            recordCommand [| "branch"; "second" |] (start.Plus(Duration.FromMinutes(1.0)))
            recordCommand [| "branch"; "third" |] (start.Plus(Duration.FromMinutes(2.0)))

            let result = HistoryStorage.readHistoryEntries ()

            result.Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should
                equal
                [
                    "branch first"
                    "branch second"
                    "branch third"
                ]

            result.CorruptCount |> should equal 1)

    /// Verifies that the history file never stays larger than MaxFileBytes, and that the newest entries are the ones kept.
    [<Test>]
    let ``history file stays within its size limit and keeps the newest entries`` () =
        let maxFileBytes = 8L * 1024L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            let start = getCurrentInstant ()

            for index in 0..49 do
                recordCommand [| "branch"; $"command{index}" |] (start.Plus(Duration.FromSeconds(float index)))

                FileInfo(historyPath).Length
                |> should be (lessThanOrEqualTo maxFileBytes)

            let kept =
                (HistoryStorage.readHistoryEntries ()).Entries
                |> List.map (fun entry -> entry.commandLine)

            kept.Length |> should be (greaterThan 5)

            kept
            |> should
                equal
                [
                    for index in 50 - kept.Length .. 49 -> $"branch command{index}"
                ])

    /// Verifies that one entry too large for the size limit is dropped without taking the rest of the history with it.
    [<Test>]
    let ``an entry larger than the size limit does not remove the others`` () =
        let maxFileBytes = 8L * 1024L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            let start = getCurrentInstant ()
            recordCommand [| "branch"; "before" |] start
            recordCommand [| "branch"; String('x', 10000) |] (start.Plus(Duration.FromMinutes(1.0)))
            recordCommand [| "branch"; "after" |] (start.Plus(Duration.FromMinutes(2.0)))

            (HistoryStorage.readHistoryEntries ()).Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should equal [ "branch before"; "branch after" ]

            FileInfo(historyPath).Length
            |> should be (lessThanOrEqualTo maxFileBytes))

    /// Verifies that entries older than the retention period are removed, even when the file starts with a damaged line.
    [<Test>]
    let ``entries past the retention period are removed`` () =
        withHistoryLimits 1000 (1024L * 1024L) 365 (fun historyPath ->
            let now = getCurrentInstant ()
            File.WriteAllText(historyPath, $"not json{Environment.NewLine}")
            recordCommand [| "branch"; "old" |] (now.Minus(Duration.FromDays(30.0)))
            recordCommand [| "branch"; "recent" |] (now.Minus(Duration.FromDays(3.0)))

            let configuration =
                UserConfiguration
                    .loadUserConfiguration()
                    .Configuration

            configuration.History.RetentionDays <- 7

            match UserConfiguration.saveUserConfiguration configuration with
            | Ok _ -> ()
            | Error error -> Assert.Fail(error)

            recordCommand [| "branch"; "new" |] now

            (HistoryStorage.readHistoryEntries ()).Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should equal [ "branch recent"; "branch new" ])

    /// Verifies that record invocation trims source metadata.
    [<Test>]
    let ``recordInvocation trims source metadata`` () =
        let configPath = UserConfiguration.getUserConfigurationPath ()

        withFileBackup configPath (fun () ->
            let configuration = UserConfiguration.UserConfiguration()
            configuration.History.Enabled <- true
            configuration.History.RecordHistoryCommands <- true

            match UserConfiguration.saveUserConfiguration configuration with
            | Ok _ -> ()
            | Error error -> Assert.Fail(error)

            let input: HistoryStorage.RecordInput =
                {
                    argvOriginal = [| "branch"; "status" |]
                    argvNormalized = [| "branch"; "status" |]
                    cwd = Environment.CurrentDirectory
                    exitCode = 0
                    durationMs = 5L
                    parseSucceeded = true
                    timestampUtc = getCurrentInstant ()
                    source = Some "  codex-session  "
                }

            match HistoryStorage.recordInvocation input with
            | Some (entry, _) ->
                entry.source
                |> should equal (Some "codex-session")
            | None -> Assert.Fail("Expected recordInvocation to return a history entry."))

    /// Verifies that record invocation stores informational build identity.
    [<Test>]
    let ``recordInvocation stores informational build identity`` () =
        let configPath = UserConfiguration.getUserConfigurationPath ()

        withFileBackup configPath (fun () ->
            let configuration = UserConfiguration.UserConfiguration()
            configuration.History.Enabled <- true

            match UserConfiguration.saveUserConfiguration configuration with
            | Ok _ -> ()
            | Error error -> Assert.Fail(error)

            let input: HistoryStorage.RecordInput =
                {
                    argvOriginal = [| "branch"; "status" |]
                    argvNormalized = [| "branch"; "status" |]
                    cwd = Environment.CurrentDirectory
                    exitCode = 0
                    durationMs = 5L
                    parseSucceeded = true
                    timestampUtc = getCurrentInstant ()
                    source = None
                }

            match HistoryStorage.recordInvocation input with
            | Some (entry, _) ->
                entry.graceVersion
                |> should equal (BuildInfo.current().InformationalVersion)

                entry.graceVersion
                |> should not' (equal "0.2.0.0")
            | None -> Assert.Fail("Expected recordInvocation to return a history entry."))

    /// Verifies that should record treats history command with leading source option as history.
    [<Test>]
    let ``shouldRecord treats history command with leading source option as history`` () =
        let configuration = UserConfiguration.UserConfiguration()
        configuration.History.Enabled <- true
        configuration.History.RecordHistoryCommands <- false

        let input: HistoryStorage.RecordInput =
            {
                argvOriginal =
                    [|
                        "--source"
                        "codex"
                        "history"
                        "show"
                    |]
                argvNormalized =
                    [|
                        "--source"
                        "codex"
                        "history"
                        "show"
                    |]
                cwd = Environment.CurrentDirectory
                exitCode = 0
                durationMs = 5L
                parseSucceeded = true
                timestampUtc = getCurrentInstant ()
                source = Some "codex"
            }

        HistoryStorage.shouldRecord input configuration.History
        |> should equal false

    /// Builds a minimal recordable invocation for preload tests.
    let private branchStatusInput () : HistoryStorage.RecordInput =
        {
            argvOriginal = [| "branch"; "status" |]
            argvNormalized = [| "branch"; "status" |]
            cwd = Environment.CurrentDirectory
            exitCode = 0
            durationMs = 5L
            parseSucceeded = true
            timestampUtc = Instant.FromUtc(2026, 1, 2, 3, 4, 5)
            source = None
        }

    /// Saves a user configuration with history recording turned on or off.
    let private saveHistoryEnabled (enabled: bool) =
        let configuration = UserConfiguration.UserConfiguration()
        configuration.History.Enabled <- enabled

        match UserConfiguration.saveUserConfiguration configuration with
        | Ok _ -> ()
        | Error error -> Assert.Fail(error)

    /// Preloads the user configuration, failing the test when the preload finds no file to read.
    let private preloadExisting () =
        match HistoryStorage.preloadUserConfiguration () with
        | Some preloaded -> preloaded
        | None -> failwith "Expected preloadUserConfiguration to read the saved user configuration."

    /// Verifies the startup preload never creates a missing user configuration, so read-only commands such as
    /// `grace doctor` leave the user's .grace directory untouched.
    [<Test>]
    let ``preloadUserConfiguration does not create a missing user configuration`` () =
        let configPath = UserConfiguration.getUserConfigurationPath ()

        withFileBackup configPath (fun () ->
            if File.Exists(configPath) then File.Delete(configPath)

            HistoryStorage.preloadUserConfiguration ()
            |> Option.isNone
            |> should equal true

            File.Exists(configPath) |> should equal false)

    /// Verifies history recording uses the configuration preloaded at startup when the file hasn't changed since.
    [<Test>]
    let ``recordInvocationWith uses the preloaded configuration when the file is unchanged`` () =
        withFileBackup (UserConfiguration.getUserConfigurationPath ()) (fun () ->
            saveHistoryEnabled true
            let preloaded = preloadExisting ()

            // The preloaded copy says "disabled" while the unchanged file says "enabled", so the result shows which was used.
            preloaded.LoadResult.Configuration.History.Enabled <- false

            HistoryStorage.recordInvocationWith (Some preloaded) (branchStatusInput ())
            |> Option.isSome
            |> should equal false)

    /// Verifies a configuration change made during the run (for example `grace history off`) decides whether that run
    /// is recorded, even though the configuration was preloaded before the change.
    [<Test>]
    let ``recordInvocationWith rereads the configuration when the file changed after preload`` () =
        withFileBackup (UserConfiguration.getUserConfigurationPath ()) (fun () ->
            saveHistoryEnabled true
            let preloaded = preloadExisting ()

            saveHistoryEnabled false

            HistoryStorage.recordInvocationWith (Some preloaded) (branchStatusInput ())
            |> Option.isSome
            |> should equal false)

    /// Verifies recording without a preload reads the current configuration.
    [<Test>]
    let ``recordInvocationWith without a preload reads the current configuration`` () =
        withFileBackup (UserConfiguration.getUserConfigurationPath ()) (fun () ->
            saveHistoryEnabled true

            HistoryStorage.recordInvocationWith None (branchStatusInput ())
            |> Option.isSome
            |> should equal true)

    /// Verifies a startup read that fell back to defaults (for example, the file was briefly locked) isn't reused, so
    /// history recording still follows the user's real settings.
    [<Test>]
    let ``recordInvocationWith rereads the configuration when the preload fell back to defaults`` () =
        withFileBackup (UserConfiguration.getUserConfigurationPath ()) (fun () ->
            saveHistoryEnabled true
            let preloaded = preloadExisting ()
            let fallback = UserConfiguration.UserConfiguration()
            fallback.History.Enabled <- false

            let failedPreload = { preloaded with LoadResult = { preloaded.LoadResult with Configuration = fallback; WasCorrupt = true } }

            HistoryStorage.recordInvocationWith (Some failedPreload) (branchStatusInput ())
            |> Option.isSome
            |> should equal true)
