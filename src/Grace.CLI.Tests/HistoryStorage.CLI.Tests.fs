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

        if hadExisting then
            File.Copy(path, backupPath, true)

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

            redacted |> Array.exists (fun arg -> arg = value) |> should equal false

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
        | Ok duration -> duration.TotalSeconds |> should equal expectedSeconds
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

    /// Requires a successful read before checking individual entries.
    let private readEntries () =
        match HistoryStorage.readHistoryEntries () with
        | Ok result -> result
        | Error error -> failwith error

    /// Dispatches show without recording the test command in the file being checked.
    let private showHistory () =
        let history: GraceCommand.InvocationHistory = { PreloadUserConfiguration = (fun () -> None); RecordInvocation = (fun _ _ -> ()) }

        use writer = new StringWriter()
        let original = Console.Out

        try
            Console.SetOut(writer)

            let code = GraceCommand.runWithHistory history [| "--output"; "Json"; "history"; "show" |]

            code, writer.ToString()
        finally
            Console.SetOut(original)

    /// Missing and empty files are successful reads. An exclusive lock must produce an error and preserve the file.
    [<Test>]
    let ``history show distinguishes unreadable history from empty history`` () =
        let root = Directory.CreateTempSubdirectory("grace-history-")

        try
            TestUserDirectory.using root.FullName (fun () ->
                let path = Path.Combine(root.FullName, "history.jsonl")
                Assert.That(HistoryStorage.getHistoryFilePath (), Is.EqualTo(path))

                for exists in [ false; true ] do
                    if exists then
                        File.WriteAllText(path, String.Empty)

                    let code, output = showHistory ()
                    Assert.That(code, Is.Zero, output)
                    Assert.That((readEntries ()).Entries, Is.Empty)

                let original = "synthetic history line"
                File.WriteAllText(path, original)

                do
                    use locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    let code, output = showHistory ()
                    Assert.That(code, Is.Not.Zero)
                    use document = JsonDocument.Parse(output)
                    Assert.That(document.RootElement.ToString(), Does.Contain("Failed to read local history."))
                    Assert.That(HistoryStorage.clearHistory () |> Result.isError, Is.True)

                Assert.That(File.ReadAllText(path), Is.EqualTo(original)))
        finally
            root.Delete(true)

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
            let result = readEntries ()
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

                let result = readEntries ()
                result.Entries.Length |> should equal 2))

    /// Records one finished command with the given source, arguments, and start time.
    let private recordCommandFrom (source: string option) (argv: string array) (timestamp: Instant) =
        HistoryStorage.tryRecordInvocation
            {
                argvOriginal = argv
                argvNormalized = argv
                cwd = Path.GetTempPath()
                exitCode = 0
                durationMs = 5L
                parseSucceeded = true
                timestampUtc = timestamp
                source = source
            }

    /// Records one finished command with the given arguments and start time.
    let private recordCommand = recordCommandFrom None

    /// Reads the command lines now in the history file, in file order.
    let private recordedCommandLines () = (readEntries ()).Entries |> List.map (fun entry -> entry.commandLine)

    /// Changes the saved history settings, as a user editing their configuration would.
    let private changeHistorySettings (change: UserConfiguration.HistoryConfiguration -> unit) =
        let configuration = UserConfiguration.loadUserConfiguration().Configuration

        change configuration.History

        match UserConfiguration.saveUserConfiguration configuration with
        | Ok _ -> ()
        | Error error -> Assert.Fail(error)

    /// Runs the action with an empty history file and history turned on with the given limits.
    let private withHistoryLimits (maxEntries: int) (maxFileBytes: int64) (retentionDays: int) (action: string -> unit) =
        let historyPath = HistoryStorage.getHistoryFilePath ()

        Directory.CreateDirectory(Path.GetDirectoryName(historyPath)) |> ignore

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

            let result = readEntries ()

            result.Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should equal [ "branch first"; "branch second"; "branch third" ]

            result.CorruptCount |> should equal 1)

    /// Verifies that the history file never stays larger than MaxFileBytes, and that the newest entries are the ones kept.
    [<Test>]
    let ``history file stays within its size limit and keeps the newest entries`` () =
        let maxFileBytes = 8L * 1024L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            let start = getCurrentInstant ()

            for index in 0..49 do
                recordCommand [| "branch"; $"command{index}" |] (start.Plus(Duration.FromSeconds(float index)))

                FileInfo(historyPath).Length |> should be (lessThanOrEqualTo maxFileBytes)

            let kept = (readEntries ()).Entries |> List.map (fun entry -> entry.commandLine)

            kept.Length |> should be (greaterThan 5)

            kept
            |> should equal [ for index in 50 - kept.Length .. 49 -> $"branch command{index}" ])

    /// Verifies that one entry too large for the size limit is dropped without taking the rest of the history with it.
    [<Test>]
    let ``an entry larger than the size limit does not remove the others`` () =
        let maxFileBytes = 8L * 1024L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            let start = getCurrentInstant ()
            recordCommand [| "branch"; "before" |] start
            recordCommand [| "branch"; String('x', 10000) |] (start.Plus(Duration.FromMinutes(1.0)))
            recordCommand [| "branch"; "after" |] (start.Plus(Duration.FromMinutes(2.0)))

            (readEntries ()).Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should equal [ "branch before"; "branch after" ]

            FileInfo(historyPath).Length |> should be (lessThanOrEqualTo maxFileBytes))

    /// Verifies that entries older than the retention period are removed, even when the file starts with a damaged line.
    [<Test>]
    let ``entries past the retention period are removed`` () =
        withHistoryLimits 1000 (1024L * 1024L) 365 (fun historyPath ->
            let now = getCurrentInstant ()
            File.WriteAllText(historyPath, $"not json{Environment.NewLine}")
            recordCommand [| "branch"; "old" |] (now.Minus(Duration.FromDays(30.0)))
            recordCommand [| "branch"; "recent" |] (now.Minus(Duration.FromDays(3.0)))

            changeHistorySettings (fun history -> history.RetentionDays <- 7)

            recordCommand [| "branch"; "new" |] now

            (readEntries ()).Entries
            |> List.map (fun entry -> entry.commandLine)
            |> should equal [ "branch recent"; "branch new" ])

    /// Verifies that a command which started long ago but finished recently, so its entry follows newer ones, still expires,
    /// even when retention was off while it was recorded.
    [<TestCase(365)>]
    [<TestCase(-1)>]
    let ``an expired entry behind a newer first entry is removed`` (earlierRetentionDays: int) =
        withHistoryLimits 1000 (1024L * 1024L) earlierRetentionDays (fun _ ->
            let now = getCurrentInstant ()
            recordCommand [| "branch"; "recent" |] (now.Minus(Duration.FromDays(3.0)))
            recordCommand [| "watch" |] (now.Minus(Duration.FromDays(30.0)))
            changeHistorySettings (fun history -> history.RetentionDays <- 7)
            recordCommand [| "branch"; "new" |] now

            recordedCommandLines () |> should equal [ "branch recent"; "branch new" ])

    /// Verifies that the newest entry is kept whenever it fits the size limit by itself, up to filling the file exactly.
    [<TestCase(7372)>]
    [<TestCase(7500)>]
    [<TestCase(8189)>]
    let ``the newest entry is kept when it fits the size limit`` (lineBytes: int) =
        let maxFileBytes = 8192L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            // Whole seconds, so that every entry's start time takes the same number of bytes.
            let start = Instant.FromUnixTimeSeconds(getCurrentInstant().ToUnixTimeSeconds())
            let byteOrderMark = 3

            recordCommandFrom (Some "s") [| "branch"; "newest" |] start

            let sourceLength = lineBytes - (int (FileInfo(historyPath).Length) - byteOrderMark) + 1

            File.WriteAllText(historyPath, String.Empty)

            for index in 1..4 do
                recordCommand [| "branch"; "older" |] (start.Minus(Duration.FromMinutes(float (10 - index))))

            recordCommandFrom (Some(String('s', sourceLength))) [| "branch"; "newest" |] start

            recordedCommandLines () |> List.last |> should equal "branch newest"

            FileInfo(historyPath).Length |> should be (lessThanOrEqualTo maxFileBytes)

            FileInfo(historyPath).Length
            |> should be (greaterThanOrEqualTo (int64 (lineBytes + byteOrderMark))))

    /// Verifies that an entry too large for the size limit pushes nothing out of a history that is at its entry limit.
    [<Test>]
    let ``an oversized entry removes nothing from a history at its entry limit`` () =
        withHistoryLimits 10 8192L 365 (fun _ ->
            let start = getCurrentInstant ()

            for index in 1..10 do
                recordCommand [| "branch"; $"command{index}" |] (start.Plus(Duration.FromSeconds(float index)))

            recordCommand [| "branch"; String('x', 10000) |] (start.Plus(Duration.FromMinutes(1.0)))

            recordedCommandLines ()
            |> should equal [ for index in 1..10 -> $"branch command{index}" ])

    /// Verifies that an entry too large for the size limit pushes nothing out of a history that nearly fills its size limit.
    [<Test>]
    let ``an oversized entry removes nothing from a history near its size limit`` () =
        let maxFileBytes = 8192L

        withHistoryLimits 1000 maxFileBytes 365 (fun historyPath ->
            // Whole seconds, so that both entries' start times take the same number of bytes.
            let start = Instant.FromUnixTimeSeconds(getCurrentInstant().ToUnixTimeSeconds())
            let byteOrderMark = 3L

            recordCommandFrom (Some "s") [| "branch"; "command" |] start

            // Pad a second entry's source so that it fills the file to exactly 95% of the limit.
            let nearLimit = maxFileBytes * 95L / 100L
            let firstLength = FileInfo(historyPath).Length

            let sourceLength = int (nearLimit - firstLength - (firstLength - byteOrderMark) + 1L)

            recordCommandFrom (Some(String('s', sourceLength))) [| "branch"; "command" |] start

            FileInfo(historyPath).Length |> should equal nearLimit

            let before = recordedCommandLines ()
            before.Length |> should equal 2
            recordCommand [| "branch"; String('x', 10000) |] (start.Plus(Duration.FromMinutes(1.0)))

            recordedCommandLines () |> should equal before)

    /// Verifies that when a lower size limit leaves an entry too large to keep, that entry doesn't count against the others.
    [<Test>]
    let ``an entry made oversized by a lower limit removes nothing else`` () =
        withHistoryLimits 10 (1024L * 1024L) 365 (fun _ ->
            let start = getCurrentInstant ()
            recordCommand [| "branch"; String('x', 10000) |] start

            for index in 1..9 do
                recordCommand [| "branch"; $"command{index}" |] (start.Plus(Duration.FromSeconds(float index)))

            changeHistorySettings (fun history -> history.MaxFileBytes <- 8192L)
            recordCommand [| "branch"; "command10" |] (start.Plus(Duration.FromSeconds(10.0)))

            recordedCommandLines ()
            |> should equal [ for index in 1..10 -> $"branch command{index}" ])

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
            | Some(entry, _) -> entry.source |> should equal (Some "codex-session")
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
            | Some(entry, _) ->
                entry.graceVersion |> should equal (BuildInfo.current().InformationalVersion)

                entry.graceVersion |> should not' (equal "0.2.0.0")
            | None -> Assert.Fail("Expected recordInvocation to return a history entry."))

    /// Verifies that should record treats history command with leading source option as history.
    [<Test>]
    let ``shouldRecord treats history command with leading source option as history`` () =
        let configuration = UserConfiguration.UserConfiguration()
        configuration.History.Enabled <- true
        configuration.History.RecordHistoryCommands <- false

        let input: HistoryStorage.RecordInput =
            {
                argvOriginal = [| "--source"; "codex"; "history"; "show" |]
                argvNormalized = [| "--source"; "codex"; "history"; "show" |]
                cwd = Environment.CurrentDirectory
                exitCode = 0
                durationMs = 5L
                parseSucceeded = true
                timestampUtc = getCurrentInstant ()
                source = Some "codex"
            }

        HistoryStorage.shouldRecord input configuration.History |> should equal false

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

    /// The command after --select determines whether to record the invocation, even when the selector is named history.
    [<TestCase("Count", "history", false, false)>]
    [<TestCase("Count", "history", true, true)>]
    [<TestCase("history", "quux", false, true)>]
    let ``shouldRecord skips the select value`` (selector: string, command: string, recordHistory: bool, expected: bool) =
        let settings = UserConfiguration.HistoryConfiguration(Enabled = true, RecordHistoryCommands = recordHistory)

        let tokens = [| "--output"; "Json"; "--select"; selector; command; "quux-peek" |]

        let input = { branchStatusInput () with argvOriginal = tokens; argvNormalized = tokens }

        HistoryStorage.shouldRecord input settings |> should equal expected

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
            if File.Exists(configPath) then
                File.Delete(configPath)

            HistoryStorage.preloadUserConfiguration () |> Option.isNone |> should equal true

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

    /// Runs history show through the CLI and checks what each invocation leaves on disk.
    [<Test>]
    let ``history show with a Count selector is saved only when history commands are enabled`` () =
        withHistoryLimits 100 8192L 7 (fun _ ->
            let argv = [| "--output"; "Json"; "--select"; "Count"; "history"; "show" |]
            recordCommand [| "branch"; "status" |] (getCurrentInstant ())
            changeHistorySettings (fun history -> history.RecordHistoryCommands <- false)
            TestUserDirectory.runMain argv |> should equal 0
            recordedCommandLines () |> should equal [ "branch status" ]
            changeHistorySettings (fun history -> history.RecordHistoryCommands <- true)
            TestUserDirectory.runMain argv |> should equal 0

            recordedCommandLines ()
            |> should equal [ "branch status"; "--output Json --select Count history show" ])

    /// Twenty equal lines fit. The next command leaves eighteen, with room for two ordinary appends.
    [<Test>]
    let ``size pruning leaves room for appends even after an oversized command`` () =
        withHistoryLimits 100 1048576L 7 (fun path ->
            let start = Instant.FromUnixTimeSeconds(getCurrentInstant().ToUnixTimeSeconds())
            /// Uses fixed width arguments and whole seconds so that each line occupies the same space.
            let record (index: int) = recordCommand [| "branch"; $"command{index:D2}" |] (start.Plus(Duration.FromSeconds(float index)))

            record 0
            let lineBytes = FileInfo(path).Length - 3L
            let limit = 20L * lineBytes + 10L
            changeHistorySettings (fun history -> history.MaxFileBytes <- limit)

            for index in 1..19 do
                record index

            FileInfo(path).Length |> should equal (20L * lineBytes + 3L)
            record 20

            recordedCommandLines ()
            |> should equal [ for index in 3..20 -> $"branch command{index:D2}" ]

            // A rewrite serializes the JSON again and removes this optional space.
            let spaced = " " + File.ReadAllText(path)
            File.WriteAllText(path, spaced, Text.Encoding.UTF8)
            recordCommand [| "branch"; String('x', int limit) |] (start.Plus(Duration.FromSeconds(21.0)))
            File.ReadAllText(path) |> should equal spaced
            record 22
            record 23

            File.ReadAllText(path).StartsWith(spaced, StringComparison.Ordinal)
            |> should equal true

            FileInfo(path).Length |> should be (lessThanOrEqualTo limit)

            recordedCommandLines ()
            |> should equal [ for index in [ 3..20 ] @ [ 22; 23 ] -> $"branch command{index:D2}" ])
