namespace Grace.CLI.Tests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading

/// Exercises two disposable working copies connected to the same test Branch.
module internal WatchAcceptance =
    /// Drain even unterminated lines in fixed chunks. Only known phrases can leave this reader.
    let private watchDiagnostics (stream: StreamReader) =
        task {
            let reasons =
                [
                    "GraceWatch is already running"
                    "Grace Watch requires healthy initialized local state"
                    "Grace Watch could not read initialized local status"
                    "Grace Watch requires a complete initialized local status tree"
                    "Grace Watch requires a matching initialized remote-event boundary"
                    "Grace Watch local state changed"
                    "couldn't read this repository's Library catalog"
                    "No access token is available"
                    "Unable to acquire an access token"
                    "SignalR negotiation failed with 401"
                    "Failed to retrieve branch metadata"
                    "Grace Watch startup scan failure"
                    "UnauthorizedAccessException"
                    "InvalidOperationException"
                    "FileNotFoundException"
                    "DirectoryNotFoundException"
                    "PathTooLongException"
                    "SqliteException"
                    "HttpRequestException"
                    "SocketException"
                    "OperationCanceledException"
                    "TimeoutException"
                    "IOException"
                    "Unhandled exception"
                ]

            let buffer = Array.zeroCreate<char> 1024
            let mutable tail = ""
            let mutable matches = Set.empty
            let mutable reading = true

            try
                while reading do
                    let! count = stream.ReadAsync(buffer, 0, buffer.Length)

                    if count = 0 then
                        reading <- false
                    else
                        // Console rendering can wrap a startup message across lines or reads.
                        let chunk = System.Text.RegularExpressions.Regex.Replace(tail + String(buffer, 0, count), @"\s+", " ")

                        for reason in reasons do
                            if chunk.Contains(reason, StringComparison.OrdinalIgnoreCase) then
                                matches <- Set.add reason matches

                        tail <- chunk.Substring(max 0 (chunk.Length - 96))

                if matches.IsEmpty then
                    return "no recognized error"
                else
                    return String.concat ", " matches
            with _ ->
                return "stream unavailable"
        }

    /// Requests normal cancellation only over the pipe owned by this Watch child. Never escalate to termination.
    let private finishNormally (child: Process) =
        if child.StartInfo.RedirectStandardInput then
            child.StandardInput.Close()

        if not (child.WaitForExit 10000) then
            failwithf "CLI child PID %d did not exit within 10 seconds of cleanup. It was left running." child.Id

    /// The hosted test supplies the same selection directly without changing process-wide settings.
    type HostedCopies = { RunId: Guid; BranchId: Guid; Server: Uri; Seed: Guid; Connect: string list; CliAssembly: string }

    /// Leave room for the 44-character tracked filename and its separator on ordinary Windows paths.
    let checkLaunchPath (directory: string) =
        if OperatingSystem.IsWindows() && directory.Length > 214 then
            failwithf "Hosted Watch working directory has %d characters. Maximum is 214." directory.Length

    /// Runs the hosted Watch through Save readback and requests normal cancellation.
    let runHosted (copies: HostedCopies) (isolate: ProcessStartInfo -> unit) (root: string) =
        let writer = Path.Combine(root, "writer")
        let reader = Path.Combine(root, "reader")

        let runId, branchId, server, cli = copies.RunId, copies.BranchId, copies.Server, copies.CliAssembly

        let name = $"Grace1648-{runId:N}"

        if
            runId = Guid.Empty
            || branchId = Guid.Empty
            || Path.GetFileName root <> name
            || not server.IsLoopback
            || not (List.contains server.Scheme [ "http"; "https" ])
        then
            invalidOp "Expected a run-specific root, Branch and loopback server."

        /// Refuses links before entering a copy or its configuration directory.
        let checkDirectory (path: string) =
            if
                not (Path.IsPathFullyQualified path && Directory.Exists path)
                || File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint
            then
                invalidOp "Expected an owned disposable directory."

        for path in [ root; writer; reader ] do
            checkDirectory path

        /// Refuses unrelated copies before any file edit or Reference command.
        let identity path =
            checkDirectory (Path.Combine(path, ".grace"))
            let config = Path.Combine(path, ".grace", "graceconfig.json")

            if File.GetAttributes(config).HasFlag FileAttributes.ReparsePoint then
                invalidOp "Linked configuration."

            use document = JsonDocument.Parse(File.ReadAllBytes config)
            let settings = document.RootElement

            if
                settings.GetProperty("ServerUri").GetString() <> server.OriginalString
                || settings.GetProperty("BranchId").GetGuid() <> branchId
                || settings.GetProperty("BranchName").GetString() <> name
                || settings.GetProperty("ConfigurationVersionId").GetGuid() = Guid.Empty
            then
                invalidOp "Unexpected test configuration."

            settings.GetProperty("RepositoryId").GetGuid()

        /// Starts the built CLI with the same startup hook as other Watch tests.
        let launch directory (arguments: string list) =
            checkLaunchPath directory

            let info =
                ProcessStartInfo(
                    "dotnet",
                    UseShellExecute = false,
                    WorkingDirectory = directory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                )

            info.ArgumentList.Add(cli)

            for arg in arguments do
                info.ArgumentList.Add arg

            isolate info
            info.Environment.Remove("GRACE_1648_CHILD") |> ignore

            match arguments with
            | "watch" :: rest when not (List.contains "--check" rest) ->
                info.RedirectStandardInput <- true
                info.Environment["GRACE_1648_CHILD"] <- "watch"
            | "branch" :: "save" :: _ -> info.Environment["GRACE_1648_CHILD"] <- "save"
            | _ -> ()

            Process.Start info

        /// Drains both streams concurrently and bounds even a mistakenly admitted second Watch.
        let invoke directory arguments =
            use child = launch directory arguments
            let stdout = child.StandardOutput.ReadToEndAsync()
            let stderr = child.StandardError.ReadToEndAsync()

            if not (child.WaitForExit 30000) then
                finishNormally child
                failwithf "CLI child PID %d exceeded the 30-second command limit." child.Id

            child.ExitCode, stdout.Result, stderr.Result

        /// Report only recognized CLI reasons. Raw output can contain private paths, URLs or authentication details.
        let diagnostic (output: string) (error: string) =
            [
                "the Grace Watch status file is missing."
                "Grace Watch is not running"
                "Branch switch refused before mutation"
                "Branch switch refused before state precomputation"
                "Access or the selected Reference changed"
                "Invalid Connect selection"
                "Branch changed during Connect"
                "Connect retrieval was cancelled"
                "Unauthorized"
                "Forbidden"
                "NotFound"
                "HttpRequestException"
                "IOException"
            ]
            |> List.tryFind (fun reason ->
                output.Contains(reason, StringComparison.OrdinalIgnoreCase)
                || error.Contains(reason, StringComparison.OrdinalIgnoreCase))
            |> Option.defaultValue "Unclassified CLI failure"

        /// Correlate failures with the hosted request without printing arbitrary command output.
        let require directory arguments =
            let correlation = Guid.NewGuid().ToString("N")
            let code, output, error = invoke directory (arguments @ [ "--correlation-id"; correlation ])

            if code <> 0 then
                failwithf "%A failed with exit %d (%s), correlation %s" arguments code (diagnostic output error) correlation

            output

        /// Connect to an exact Reference without switching a working copy that has no running Watch.
        let connect (copies: HostedCopies) directory reference =
            require directory (copies.Connect @ [ "--reference-id"; string reference ])
            |> ignore

        connect copies writer copies.Seed

        let repository = identity writer

        if repository = Guid.Empty then
            invalidOp "Expected the same test Repository."

        /// Reads the CLI's JSON envelope without retaining the document.
        let value (output: string) =
            let first = output.IndexOf '{'
            use doc = JsonDocument.Parse(output.Substring(first, output.LastIndexOf '}' - first + 1))
            doc.RootElement.GetProperty("ReturnValue").Clone()

        /// Waits for a usable snapshot while the specific child is alive.
        let ready directory (child: Process) previous =
            let timer = Stopwatch.StartNew()

            let rec check () =
                if child.HasExited then
                    failwith "Watch exited before readiness."

                if timer.Elapsed.TotalSeconds > 60. then
                    failwith "Watch readiness exceeded 60 seconds."

                let code, output, _ = invoke directory [ "watch"; "--check"; "--output"; "Json" ]

                if code <> 0 then
                    Thread.Sleep 200
                    check ()
                else
                    let state = value output

                    if
                        child.HasExited
                        || not (
                            state.GetProperty("IsRunning").GetBoolean()
                            && state.GetProperty("CanUseIncrementalStatus").GetBoolean()
                        )
                    then
                        failwith "Watch is not usable."

                    let current = state.GetProperty("RootDirectoryId").GetGuid()

                    if Some current = previous then
                        Thread.Sleep 200
                        check ()
                    else
                        current

            check ()

        /// Keeps Watch alive through readback, then requests normal cancellation.
        let watch directory action =
            let correlation = Guid.NewGuid().ToString("N")
            use child = launch directory [ "watch"; "--correlation-id"; correlation ]
            let mutable primaryFailure: exn option = None
            let stdout = watchDiagnostics child.StandardOutput
            let stderr = watchDiagnostics child.StandardError

            /// Bound the wait for trailing pipe data even if another handle keeps a stream open.
            let exitSummary () =
                let describe (result: System.Threading.Tasks.Task<string>) = if result.Wait(500) then result.Result else "stream still open"
                $"Watch PID {child.Id} exited with code {child.ExitCode}, correlation {correlation}, stdout [{describe stdout}], stderr [{describe stderr}]."

            try
                try
                    action child (ready directory child None)

                    if child.HasExited then
                        failwithf "Watch exited before cleanup with code %d." child.ExitCode
                with ex ->
                    if child.HasExited then
                        let failure = InvalidOperationException(exitSummary (), ex)
                        primaryFailure <- Some failure
                        raise failure

                    primaryFailure <- Some ex
                    reraise ()
            finally
                try
                    finishNormally child
                with cleanup ->
                    match primaryFailure with
                    | Some failure -> raise (AggregateException("Watch test and cleanup both failed.", [| failure; cleanup |]))
                    | None -> reraise ()

                if primaryFailure.IsNone then
                    if child.ExitCode <> 0 then
                        failwith (exitSummary ())

                    let status = Grace.CLI.Services.IpcFileNameForRootDirectory directory
                    let lockPath = Path.Combine(Path.GetDirectoryName status, Grace.Shared.Constants.WatchLockFileName)

                    if
                        File.Exists status
                        || Grace.CLI.WatchSession.fileLockOperations.Observe lockPath
                           <> Grace.CLI.WatchSession.Free
                    then
                        failwith "Watch left its status or lock behind."

        /// Pins each readback to the exact Reference made by this run.
        let publish command =
            let id = Guid.NewGuid().ToString()

            require writer [ "branch"; command; "--message"; id; "--reference-id"; id ]
            |> ignore

            id

        let mutable readbackNumber = 0

        /// Downloads the requested Reference into the other working copy.
        let download id =
            // The CLI selects the exact Reference by ID. Only the local directory name needs a short unique suffix.
            readbackNumber <- readbackNumber + 1
            let path = Path.Combine(reader, string readbackNumber)
            checkLaunchPath path

            if Path.Exists path then
                invalidOp "The Watch readback path already exists."

            Directory.CreateDirectory path |> ignore
            checkDirectory path
            connect copies path id

            if identity path <> repository then
                invalidOp "Readback connected to a different Repository."

            path

        let token = Guid.NewGuid().ToString("N")
        let tracked = token + "-tracked.txt"
        let added = token + "-added.txt"
        let read directory name = File.ReadAllText(Path.Combine(directory, name))
        File.WriteAllText(Path.Combine(writer, tracked), "before")
        let baseline = download (publish "commit")

        if read baseline tracked <> "before" || File.Exists(Path.Combine(baseline, added)) then
            failwith "Unexpected baseline."

        // Commit changed the seed copy's status without advancing its remote-event boundary.
        // The hosted baseline Connect materialized both together. Save readback gets a separate fresh copy.
        let active = baseline
        let elapsed = Stopwatch.StartNew()

        watch active (fun child snapshot ->
            let code, output, error = invoke active [ "watch"; "--output"; "Normal" ]

            if code = 0 || not ((output + error).Contains("GraceWatch is already running.")) then
                failwith "Expected duplicate Watch refusal."

            if ready active child None <> snapshot then
                failwith "Original Watch lost its snapshot."

            // Wait for this edit to reach a new Watch snapshot before saving.
            let updated = token + "-watched"
            File.WriteAllText(Path.Combine(active, tracked), updated)
            let replacementRoot = ready active child (Some snapshot)
            let restart = elapsed.Elapsed

            let save = Guid.NewGuid().ToString()
            let exitCode, output, diagnostics = invoke active [ "branch"; "save"; "--message"; save; "--reference-id"; save ]

            if exitCode <> 0 then
                failwithf "Save %s failed with exit code %d (%s)." save exitCode (diagnostic output diagnostics)

            if
                not (
                    diagnostics.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.contains $"WatchReference {save} {replacementRoot:D}"
                )
            then
                failwith "Save did not create this Reference directly from the observed Watch root."

            let history =
                require active [ "branch"; "get-references"; "--max-count"; "10"; "--output"; "Json" ]
                |> value

            let references =
                if history.ValueKind = JsonValueKind.Array then
                    history[1]
                else
                    history.GetProperty("Item2")

            let stored =
                references.EnumerateArray()
                |> Seq.find (fun item -> item.GetProperty("ReferenceId").GetGuid() = Guid.Parse save)

            if
                replacementRoot = Guid.Empty
                || stored.GetProperty("DirectoryId").GetGuid() <> replacementRoot
            then
                failwith "Save differs from Watch."

            let saved = download save

            if read saved tracked <> updated then
                failwith "Save omitted the watched edit."

            printfn
                "%s Watch start through new publication %O, duplicate refused, Save %s matched Watch root %O."
                Environment.OSVersion.VersionString
                restart
                save
                replacementRoot)
