namespace Grace.CLI

open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Client
open Grace.Shared.Utilities
open NodaTime
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading

/// Groups the history storage command parser, handlers, and output helpers.
module HistoryStorage =

    [<Literal>]
    let Placeholder = "__REDACTED__"

    let private jsonlOptions =
        let options = JsonSerializerOptions(Constants.JsonSerializerOptions)
        options.WriteIndented <- false
        options

    /// Defines structured data exchanged by CLI helpers.
    type Redaction = { kind: string; name: string; argIndex: int; originalLength: int option; placeholder: string }

    /// Models history entry values passed between the parser and history storage handlers.
    type HistoryEntry =
        {
            id: Guid
            timestampUtc: Instant
            argvOriginal: string array
            argvNormalized: string array
            commandLine: string
            cwd: string
            repoRoot: string option
            repoName: string option
            repoBranch: string option
            graceVersion: string
            exitCode: int
            durationMs: int64
            parseSucceeded: bool
            redactions: Redaction list
            source: string option
        }

    /// Defines structured data exchanged by CLI helpers.
    type ReadResult = { Entries: HistoryEntry list; CorruptCount: int }

    /// Models record input values passed between the parser and history storage handlers.
    type RecordInput =
        {
            argvOriginal: string array
            argvNormalized: string array
            cwd: string
            exitCode: int
            durationMs: int64
            parseSucceeded: bool
            timestampUtc: Instant
            source: string option
        }

    let private lockBackoffMs =
        [|
            25
            50
            100
            150
            200
            250
            300
            400
            500
            750
        |]

    /// Reads history file path from ParseResult, local configuration, or Grace ids.
    let getHistoryFilePath () =
        let userGraceDir = UserConfiguration.getUserGraceDirectory ()
        Path.Combine(userGraceDir, "history.jsonl")

    /// Reads history lock path from ParseResult, local configuration, or Grace ids.
    let getHistoryLockPath () =
        let userGraceDir = UserConfiguration.getUserGraceDirectory ()
        Path.Combine(userGraceDir, "history.lock")

    /// Ensures required command context is present.
    let private ensureHistoryDirectory () =
        UserConfiguration.ensureUserGraceDirectory ()
        |> ignore

    /// Reads grace version from ParseResult, local configuration, or Grace ids.
    let private getGraceVersion () =
        try
            BuildInfo.current().InformationalVersion
        with
        | _ -> Constants.CurrentConfigurationVersion

    /// Tries to map acquire lock and returns a GraceError instead of throwing on unsupported input.
    let private tryAcquireLock () =
        ensureHistoryDirectory ()
        let lockPath = getHistoryLockPath ()
        let mutable acquired: FileStream option = None

        for attempt in 0 .. lockBackoffMs.Length - 1 do
            if acquired.IsNone then
                try
                    let stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)

                    acquired <- Some stream
                with
                | :? IOException -> Thread.Sleep(lockBackoffMs[attempt])

        acquired

    /// Shapes local command-history with history lock data for persistence or display.
    let private withHistoryLock (onLocked: unit -> 'T) (onFailure: unit -> 'T) =
        match tryAcquireLock () with
        | Some stream ->
            try
                onLocked ()
            finally
                stream.Dispose()
        | None -> onFailure ()

    /// Shapes local command-history quote arg data for persistence or display.
    let private quoteArg (arg: string) =
        if String.IsNullOrEmpty(arg) then
            "\"\""
        elif arg.IndexOfAny([| ' '; '\t'; '"' |]) >= 0 then
            "\"" + arg.Replace("\"", "\\\"") + "\""
        else
            arg

    /// Builds command objects or parameters for execution.
    let buildCommandLine (argv: string array) = argv |> Array.map quoteArg |> String.concat " "

    /// Tries to map find repo root and returns a GraceError instead of throwing on unsupported input.
    let tryFindRepoRoot (startDirectory: string) =
        try
            let mutable current = DirectoryInfo(startDirectory)
            let mutable found: string option = None

            while (not <| isNull current) && found.IsNone do
                let configPath = Path.Combine(current.FullName, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

                if File.Exists(configPath) then
                    found <- Some current.FullName
                else
                    current <- current.Parent

            found
        with
        | _ -> None

    /// Tries to map parse duration and returns a GraceError instead of throwing on unsupported input.
    let tryParseDuration (value: string) =
        if String.IsNullOrWhiteSpace(value) then
            Error "Duration cannot be empty."
        else
            let trimmed = value.Trim()
            let suffix = trimmed[trimmed.Length - 1]
            let numberPart = trimmed.Substring(0, trimmed.Length - 1)

            match Double.TryParse(numberPart) with
            | true, amount ->
                match suffix with
                | 's' -> Ok(Duration.FromSeconds(amount))
                | 'm' -> Ok(Duration.FromMinutes(amount))
                | 'h' -> Ok(Duration.FromHours(amount))
                | 'd' -> Ok(Duration.FromDays(amount))
                | _ -> Error "Duration must end with s, m, h, or d."
            | _ -> Error "Duration must be a number followed by s, m, h, or d."

    /// Tries to map get repo name and returns a GraceError instead of throwing on unsupported input.
    let private tryGetRepoName (repoRoot: string option) =
        match repoRoot with
        | Some root when not <| String.IsNullOrWhiteSpace(root) ->
            try
                let name = DirectoryInfo(root).Name
                if String.IsNullOrWhiteSpace(name) then None else Some name
            with
            | _ -> None
        | _ -> None

    /// Evaluates has git metadata against parsed options and command state.
    let private hasGitMetadata (repoRoot: string) =
        let gitPath = Path.Combine(repoRoot, ".git")
        Directory.Exists(gitPath) || File.Exists(gitPath)

    /// Tries to map get git branch and returns a GraceError instead of throwing on unsupported input.
    let private tryGetGitBranch (repoRoot: string option) =
        match repoRoot with
        | Some root when
            not <| String.IsNullOrWhiteSpace(root)
            && hasGitMetadata root
            ->
            try
                let startInfo = ProcessStartInfo()
                startInfo.FileName <- "git"
                startInfo.Arguments <- "rev-parse --abbrev-ref HEAD"
                startInfo.WorkingDirectory <- root
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.UseShellExecute <- false
                startInfo.CreateNoWindow <- true

                use proc = new Process()
                proc.StartInfo <- startInfo

                if proc.Start() then
                    if proc.WaitForExit(2000) then
                        let output = proc.StandardOutput.ReadToEnd().Trim()

                        if
                            proc.ExitCode = 0
                            && not <| String.IsNullOrWhiteSpace(output)
                            && not (output.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                        then
                            Some output
                        else
                            None
                    else
                        try
                            proc.Kill(true)
                        with
                        | _ -> ()

                        None
                else
                    None
            with
            | _ -> None
        | _ -> None

    /// Builds command objects or parameters for execution.
    let private buildSensitiveOptionSet (historyConfig: UserConfiguration.HistoryConfiguration) =
        let names = HashSet<string>(StringComparer.InvariantCultureIgnoreCase)

        for name in (UserConfiguration.defaultRedactOptionNames ()) do
            names.Add(name) |> ignore

        if not <| isNull historyConfig.RedactOptionNames then
            for name in historyConfig.RedactOptionNames do
                if not <| String.IsNullOrWhiteSpace(name) then names.Add(name.Trim()) |> ignore

        names

    /// Builds command objects or parameters for execution.
    let private buildRegexes (patterns: string array) =
        let regexes = ResizeArray<Regex>()

        if not <| isNull patterns then
            for pattern in patterns do
                if not <| String.IsNullOrWhiteSpace(pattern) then
                    try
                        regexes.Add(
                            Regex(
                                pattern,
                                RegexOptions.Compiled
                                ||| RegexOptions.CultureInvariant,
                                TimeSpan.FromSeconds(1.0)
                            )
                        )
                    with
                    | _ -> ()

        regexes |> Seq.toList

    /// Shapes local command-history redact options data for persistence or display.
    let private redactOptions (args: string array) (sensitiveOptions: HashSet<string>) =
        let redactions = ResizeArray<Redaction>()
        let redacted = Array.copy args

        let mutable i = 0

        while i < redacted.Length do
            let current = redacted[i]

            if
                not <| String.IsNullOrWhiteSpace(current)
                && current.StartsWith("--")
            then
                let optionPart = current.Substring(2)
                let equalsIndex = optionPart.IndexOf('=')

                if equalsIndex >= 0 then
                    let optionName = optionPart.Substring(0, equalsIndex)
                    let optionValue = optionPart.Substring(equalsIndex + 1)

                    if sensitiveOptions.Contains(optionName) then
                        redacted[i] <- $"--{optionName}={Placeholder}"

                        redactions.Add(
                            { kind = "OptionValue"; name = optionName; argIndex = i; originalLength = Some optionValue.Length; placeholder = Placeholder }
                        )
                else
                    let optionName = optionPart

                    if sensitiveOptions.Contains(optionName) then
                        if i + 1 < redacted.Length then
                            let optionValue = redacted[i + 1]
                            redacted[i + 1] <- Placeholder

                            redactions.Add(
                                {
                                    kind = "OptionValue"
                                    name = optionName
                                    argIndex = i + 1
                                    originalLength = Some optionValue.Length
                                    placeholder = Placeholder
                                }
                            )

            i <- i + 1

        redacted, redactions |> Seq.toList

    /// Shapes local command-history apply regex redactions data for persistence or display.
    let private applyRegexRedactions (args: string array) (regexes: Regex list) =
        let redactions = ResizeArray<Redaction>()
        let redacted = Array.copy args

        for i in 0 .. redacted.Length - 1 do
            let mutable updated = redacted[i]

            for regex in regexes do
                if not <| String.IsNullOrWhiteSpace(updated) then
                    let matches = regex.Matches(updated)

                    if matches.Count > 0 then
                        for m in matches do
                            let prefix = if m.Groups.Count > 1 then m.Groups[1].Value else String.Empty

                            let sensitiveLength =
                                if m.Groups.Count > 1 then
                                    Math.Max(0, m.Value.Length - prefix.Length)
                                else
                                    m.Value.Length

                            redactions.Add(
                                { kind = "RegexMatch"; name = regex.ToString(); argIndex = i; originalLength = Some sensitiveLength; placeholder = Placeholder }
                            )

                        updated <- regex.Replace(updated, (fun (m: Match) -> if m.Groups.Count > 1 then m.Groups[1].Value + Placeholder else Placeholder))

            redacted[i] <- updated

        redacted, redactions |> Seq.toList

    /// Shapes local command-history redact arguments data for persistence or display.
    let redactArguments (args: string array) (historyConfig: UserConfiguration.HistoryConfiguration) =
        if isNull args then
            Array.empty, List.empty
        else
            let sensitiveOptions = buildSensitiveOptionSet historyConfig
            let regexes = buildRegexes historyConfig.RedactRegexes

            let redactedAfterOptions, optionRedactions = redactOptions args sensitiveOptions
            let fullyRedacted, regexRedactions = applyRegexRedactions redactedAfterOptions regexes
            fullyRedacted, (optionRedactions @ regexRedactions)

    /// Retry the entire read so a partial result can never be used to rewrite history.
    let private readHistoryFile (path: string) empty read =
        /// Only an initially missing file counts as empty. A file lost during a read or retry is a failure.
        let openFile index =
            try
                Some(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException when index = 0 -> None

        /// Start each attempt with a fresh stream.
        let rec attempt index =
            try
                match openFile index with
                | None -> Ok empty
                | Some file ->
                    use stream = file
                    use reader = new StreamReader(stream, Encoding.UTF8)
                    Ok(read reader)
            with
            | :? IOException when index + 1 < lockBackoffMs.Length ->
                Thread.Sleep(lockBackoffMs[index])
                attempt (index + 1)
            | :? IOException
            | :? UnauthorizedAccessException -> Error "Failed to read local history."

        attempt 0

    /// Skip malformed lines while preserving file read errors for the caller.
    let readHistoryEntries () =
        readHistoryFile (getHistoryFilePath ()) { Entries = []; CorruptCount = 0 } (fun reader ->
            let entries = ResizeArray<HistoryEntry>()
            let mutable corrupt = 0
            let mutable line = reader.ReadLine()

            while not <| isNull line do
                if not <| String.IsNullOrWhiteSpace(line) then
                    try
                        let entry = JsonSerializer.Deserialize<HistoryEntry>(line, Constants.JsonSerializerOptions)

                        if obj.ReferenceEquals(entry, null) then
                            corrupt <- corrupt + 1
                        else
                            entries.Add(entry)
                    with
                    | _ -> corrupt <- corrupt + 1

                line <- reader.ReadLine()

            { Entries = entries |> Seq.toList; CorruptCount = corrupt })

    /// Replaces the history file with the given lines. The old file stays whole until the new one is flushed to disk.
    let private writeHistoryLines (lines: string seq) =
        ensureHistoryDirectory ()
        let historyPath = getHistoryFilePath ()
        let tempPath = historyPath + ".tmp"
        let backupPath = historyPath + ".bak"

        /// Tries to map delete file and returns a GraceError instead of throwing on unsupported input.
        let tryDeleteFile (path: string) =
            let mutable attempts = 0
            let mutable deleted = false

            while attempts < lockBackoffMs.Length && not deleted do
                try
                    if File.Exists(path) then File.Delete(path)
                    deleted <- true
                with
                | :? IOException
                | :? UnauthorizedAccessException ->
                    Thread.Sleep(lockBackoffMs[attempts])
                    attempts <- attempts + 1

        do
            use stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)
            use writer = new StreamWriter(stream, Encoding.UTF8)

            for line in lines do
                writer.WriteLine(line)

            writer.Flush()
            stream.Flush(true)

        let mutable attempts = 0
        let mutable replaced = false

        while attempts < lockBackoffMs.Length && not replaced do
            try
                if File.Exists(historyPath) then
                    try
                        File.Replace(tempPath, historyPath, backupPath, true)
                        tryDeleteFile backupPath
                    with
                    | :? IOException -> File.Move(tempPath, historyPath, true)
                else
                    File.Move(tempPath, historyPath)

                replaced <- true
            with
            | :? IOException
            | :? UnauthorizedAccessException ->
                Thread.Sleep(lockBackoffMs[attempts])
                attempts <- attempts + 1

        if not replaced then tryDeleteFile tempPath

    /// Counts the lines in the history file without parsing them.
    let private countHistoryLines (historyPath: string) =
        use stream = new FileStream(historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        let buffer = Array.zeroCreate<byte> 65536
        let mutable lines = 0
        let mutable bytesRead = stream.Read(buffer, 0, buffer.Length)

        while bytesRead > 0 do
            lines <-
                lines
                + MemoryExtensions.Count(ReadOnlySpan<byte>(buffer, 0, bytesRead), byte '\n')

            bytesRead <- stream.Read(buffer, 0, buffer.Length)

        lines

    /// Reads the start time of the first undamaged entry in the history file, which is normally the oldest.
    let private tryReadFirstTimestamp (historyPath: string) =
        File.ReadLines(historyPath)
        |> Seq.tryPick (fun line ->
            try
                use document = JsonDocument.Parse(line)

                document
                    .RootElement
                    .GetProperty("timestampUtc")
                    .Deserialize<Instant>(jsonlOptions)
                |> Some
            with
            | _ -> None)

    /// Finds the time before which entries are past the retention period, or None when entries are kept forever.
    let private tryGetRetentionCutoff (historyConfig: UserConfiguration.HistoryConfiguration) =
        if historyConfig.RetentionDays > 0 then
            Some(
                getCurrentInstant()
                    .Minus(Duration.FromDays(float historyConfig.RetentionDays))
            )
        else
            None

    /// Counts the bytes one line takes in the history file, including its line ending.
    let private lineSize (line: string) =
        int64 (
            Encoding.UTF8.GetByteCount(line)
            + Environment.NewLine.Length
        )

    /// The size of the byte order mark that starts the history file.
    let private byteOrderMarkSize = int64 Encoding.UTF8.Preamble.Length

    /// Checks whether a history file holding only this line would be within the size limit.
    let private fitsSizeLimit (historyConfig: UserConfiguration.HistoryConfiguration) (line: string) =
        historyConfig.MaxFileBytes <= 0L
        || byteOrderMarkSize + lineSize line
           <= historyConfig.MaxFileBytes

    /// Checks whether the history file needs rewriting, without parsing every entry, because this runs at the end of every
    /// recorded command. Entries can stay up to one day past the retention period, so a history that spans the whole period
    /// is rewritten at most once a day instead of whenever one more entry expires.
    ///
    /// Only the first entry's age is checked, so the first entry must be the oldest. A command that started before every
    /// recorded one but finished after them breaks that order, and rewriting the file sorts it again. This
    /// also happens while retention is off, because it can be turned on later.
    let private needsPruning (historyConfig: UserConfiguration.HistoryConfiguration) (added: HistoryEntry) =
        let historyPath = getHistoryFilePath ()

        try
            (historyConfig.MaxFileBytes > 0L
             && FileInfo(historyPath).Length > historyConfig.MaxFileBytes)
            || (historyConfig.MaxEntries > 0
                && countHistoryLines historyPath > historyConfig.MaxEntries)
            || (match tryReadFirstTimestamp historyPath with
                | Some first ->
                    added.timestampUtc < first
                    || tryGetRetentionCutoff historyConfig
                       |> Option.exists (fun cutoff -> first < cutoff.Minus(Duration.FromDays(1.0)))
                | None -> false)
        with
        // Another program has the file open. The next command checks again.
        | :? IOException -> false

    /// Rewrites the history file, oldest entry first, with the newest entries that fit its limits. When the entries are over
    /// the entry or size limit, this keeps 90% of that limit, so the following commands don't each have to rewrite the file
    /// again. The newest entry can use the whole size limit.
    let private pruneHistory (historyConfig: UserConfiguration.HistoryConfiguration) (entries: HistoryEntry list) =
        let cutoff = tryGetRetentionCutoff historyConfig

        let lines =
            entries
            |> List.filter (fun entry ->
                cutoff
                |> Option.forall (fun cutoff -> entry.timestampUtc >= cutoff))
            |> List.sortBy (fun entry -> entry.timestampUtc)
            |> List.map (fun entry -> JsonSerializer.Serialize(entry, jsonlOptions))
            |> List.filter (fitsSizeLimit historyConfig)
            |> List.toArray

        let entriesToKeep =
            if historyConfig.MaxEntries > 0
               && lines.Length > historyConfig.MaxEntries then
                historyConfig.MaxEntries
                - historyConfig.MaxEntries / 10
            else
                lines.Length

        let bytesToKeep =
            if historyConfig.MaxFileBytes > 0L
               && byteOrderMarkSize + Array.sumBy lineSize lines > historyConfig.MaxFileBytes then
                historyConfig.MaxFileBytes
                - historyConfig.MaxFileBytes / 10L
            else
                Int64.MaxValue

        let newest = lines.Length - 1
        let mutable first = lines.Length
        let mutable bytes = byteOrderMarkSize

        while first > 0
              && lines.Length - first < entriesToKeep
              && (first > newest
                  || bytes + lineSize lines[first - 1] <= bytesToKeep) do
            first <- first - 1
            bytes <- bytes + lineSize lines[first]

        writeHistoryLines lines[first..]

    /// Adds one entry to the end of the history file, then prunes the file if it is over a limit. An entry too large for the
    /// size limit is not recorded.
    let private appendHistoryEntry (entry: HistoryEntry) (historyConfig: UserConfiguration.HistoryConfiguration) =
        let json = JsonSerializer.Serialize(entry, jsonlOptions)

        if fitsSizeLimit historyConfig json then
            ensureHistoryDirectory ()
            let historyPath = getHistoryFilePath ()

            do
                use stream = new FileStream(historyPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)

                // A command that was killed while writing leaves a partial last line. End it, so only that entry is lost.
                let endsMidLine =
                    stream.Length > 0L
                    && (stream.Seek(-1L, SeekOrigin.End) |> ignore
                        stream.ReadByte() <> int '\n')

                stream.Seek(0L, SeekOrigin.End) |> ignore
                use writer = new StreamWriter(stream, Encoding.UTF8)
                if endsMidLine then writer.WriteLine()
                writer.WriteLine(json)
                writer.Flush()
                stream.Flush(true)

            if needsPruning historyConfig entry then
                match readHistoryEntries () with
                | Ok result when not result.Entries.IsEmpty -> pruneHistory historyConfig result.Entries
                | _ -> ()

    /// Tries to map get top level command and returns a GraceError instead of throwing on unsupported input.
    let private tryGetTopLevelCommand (tokens: string array) =
        if isNull tokens || tokens.Length = 0 then
            None
        else
            let comparison =
                if runningOnWindows then
                    StringComparison.InvariantCultureIgnoreCase
                else
                    StringComparison.InvariantCulture

            /// Skips leading options and their values to find the command being recorded.
            let rec loop index =
                if index >= tokens.Length then
                    None
                else
                    let token = tokens[index]

                    if token = "--" then
                        if index + 1 < tokens.Length then Some tokens[index + 1] else None
                    elif token.StartsWith("-", StringComparison.Ordinal) then
                        let nextIndex = if ArgumentText.isOptionWithValue comparison token then index + 2 else index + 1
                        loop nextIndex
                    else
                        Some token

            loop 0

    /// Normalizes Grace ids for source option by keeping explicit scope values and clearing implicit child scopes.
    let private normalizeSourceOption (value: string option) =
        value
        |> Option.bind (fun source -> if String.IsNullOrWhiteSpace(source) then None else Some(source.Trim()))

    /// Records should record information in the local command-history store.
    let shouldRecord (input: RecordInput) (historyConfig: UserConfiguration.HistoryConfiguration) =
        if not historyConfig.Enabled then
            false
        else
            let tokens = if isNull input.argvNormalized then Array.empty else input.argvNormalized

            let commandName =
                tryGetTopLevelCommand tokens
                |> Option.defaultValue String.Empty

            let isHistory = commandName.Equals("history", StringComparison.InvariantCultureIgnoreCase)

            if isHistory
               && not historyConfig.RecordHistoryCommands then
                false
            else
                true

    /// A user configuration read before the command ran, with the file stamp taken before the read.
    type PreloadedUserConfiguration = { Stamp: (int64 * DateTime) option; LoadResult: UserConfiguration.UserConfigurationLoadResult }

    /// Reads an existing user configuration now (which also warms Grace's JSON serializer), so history recording at exit
    /// doesn't pay for it. Takes the file stamp first, so a write during or after this read is always detected.
    /// Returns None without creating anything when the file doesn't exist: commands such as `grace doctor` must not
    /// create user configuration, and history recording creates the default file itself when it records.
    let preloadUserConfiguration () =
        match UserConfiguration.getUserConfigurationStamp () with
        | None -> None
        | stamp -> Some { Stamp = stamp; LoadResult = UserConfiguration.loadUserConfiguration () }

    /// Returns the preloaded configuration only when it was read cleanly and the file is unchanged since; otherwise reads
    /// it again. A command that changes its own history settings (for example `grace history off`) still decides whether
    /// it's recorded, and a transient read failure at startup doesn't fall back to defaults.
    let resolveUserConfiguration (preloaded: PreloadedUserConfiguration option) =
        match preloaded with
        | Some preloaded when
            not preloaded.LoadResult.WasCorrupt
            && preloaded.Stamp = UserConfiguration.getUserConfigurationStamp ()
            ->
            preloaded.LoadResult
        | _ -> UserConfiguration.loadUserConfiguration ()

    /// Builds the history entry for an invocation, using a preloaded user configuration when it is still current.
    let recordInvocationWith (preloaded: PreloadedUserConfiguration option) (input: RecordInput) =
        let loadResult = resolveUserConfiguration preloaded

        if not
           <| shouldRecord input loadResult.Configuration.History then
            None
        else
            let redactedNormalized, redactions = redactArguments input.argvNormalized loadResult.Configuration.History

            let redactedOriginal, _ = redactArguments input.argvOriginal loadResult.Configuration.History

            let entry =
                let repoRoot = tryFindRepoRoot input.cwd
                let repoName = tryGetRepoName repoRoot
                let repoBranch = tryGetGitBranch repoRoot

                {
                    id = Guid.NewGuid()
                    timestampUtc = input.timestampUtc
                    argvOriginal = redactedOriginal
                    argvNormalized = redactedNormalized
                    commandLine = buildCommandLine redactedNormalized
                    cwd = input.cwd
                    repoRoot = repoRoot
                    repoName = repoName
                    repoBranch = repoBranch
                    graceVersion = getGraceVersion ()
                    exitCode = input.exitCode
                    durationMs = input.durationMs
                    parseSucceeded = input.parseSucceeded
                    redactions = redactions
                    source = normalizeSourceOption input.source
                }

            Some(entry, loadResult.Configuration.History)

    /// Builds the history entry for an invocation, reading the user configuration now.
    let recordInvocation (input: RecordInput) = recordInvocationWith None input

    /// Appends an invocation to history when the user configuration allows it, using a preloaded configuration when it
    /// is still current. Lock failures are reported on stderr and skip recording.
    let tryRecordInvocationWith (preloaded: PreloadedUserConfiguration option) (input: RecordInput) =
        match recordInvocationWith preloaded input with
        | None -> ()
        | Some (entry, historyConfig) ->
            /// Shapes local command-history on failure data for persistence or display.
            let onFailure () = Console.Error.WriteLine("Grace history: failed to acquire history lock; skipping history recording.")

            withHistoryLock
                (fun () ->
                    appendHistoryEntry entry historyConfig
                    ())
                onFailure

    /// Appends an invocation to history when the user configuration allows it, reading the configuration now.
    let tryRecordInvocation (input: RecordInput) = tryRecordInvocationWith None input

    /// Clear history only after counting the entries successfully.
    let clearHistory () =
        /// Shapes local command-history on failure data for persistence or display.
        let onFailure () = Error "Grace history: failed to acquire history lock."

        withHistoryLock
            (fun () ->
                ensureHistoryDirectory ()
                let path = getHistoryFilePath ()

                /// Count nonblank lines, including malformed entries, before clearing the file.
                let countLines (reader: StreamReader) =
                    let mutable count = 0
                    let mutable line = reader.ReadLine()

                    while not <| isNull line do
                        if not <| String.IsNullOrWhiteSpace(line) then count <- count + 1
                        line <- reader.ReadLine()

                    count

                match readHistoryFile path 0 countLines with
                | Error error -> Error error
                | Ok removedCount ->
                    File.WriteAllText(path, String.Empty)
                    Ok removedCount)
            onFailure

    /// Evaluates is destructive against parsed options and command state.
    let isDestructive (commandLine: string) (historyConfig: UserConfiguration.HistoryConfiguration) =
        let patterns = historyConfig.DestructiveTokenRegexes
        let regexes = buildRegexes patterns

        regexes
        |> List.exists (fun regex -> regex.IsMatch(commandLine))
