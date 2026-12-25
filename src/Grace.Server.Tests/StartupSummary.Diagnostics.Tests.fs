namespace Grace.Server.TestDiagnostics

open Grace.Server
open Grace.Server.Tests
open Grace.Shared
open Microsoft.Extensions.Configuration.UserSecrets
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Reflection
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// Runs the built Grace.Server through its real Program and Startup path in a contained child process: a copy of its
/// build output under a fresh owned temp root, an environment holding only OS paths and synthetic service settings,
/// and owned folders for every per-user location. With no library token secret, startup stops on purpose in
/// Startup.ConfigureServices, after the Startup constructor and before the host starts, so it reaches no silo,
/// listener, or service. Each run is a real startup failure, not a healthy server.
module ContainedGraceServer =

    /// Marks every secret part of the synthetic connection strings. It is base64-safe, so the storage key parses.
    let marker = "SYNTHETIC1199MARKER"

    /// Finds the marker in any spelling these tests use.
    let markerPattern = Regex("SYNTHETIC-?1199-?MARKER", RegexOptions.IgnoreCase)

    /// Finds a connection-string key whose value is shown rather than redacted.
    let connectionKeyPattern = Regex(@"(SharedAccessKeyName|SharedAccessKey|AccountKey)\s*=\s*[^*\s;]", RegexOptions.IgnoreCase)

    /// The error Startup.ConfigureServices raises when no library token secret is set: this proof's controlled stop.
    let libraryTokenStop = "A library token secret is required."

    /// The line Program.main writes when the host fails to build or run.
    let fatalLine = "Fatal error starting Grace Server."

    /// The Service Bus topic the synthetic settings name.
    let topic = "grace-1199-contained"

    /// The Service Bus subscription the synthetic settings name.
    let subscription = "grace-server"

    /// The hosted shape's subscription, which carries a connection-string fragment and a control character. It meets no
    /// Azure naming rule, so startup output may show only its placeholder.
    let hazardousSubscription = $"grace-server;SharedAccessKey={marker}SUB\t"

    /// How long a contained startup may run before the harness ends it.
    let startupDeadline = TimeSpan.FromSeconds(40.0)

    /// How long the harness waits after a deadline for an overdue child to end and its output streams to close. With
    /// startupDeadline, a contained startup returns within 50 seconds.
    let cleanupBudget = TimeSpan.FromSeconds(10.0)

    /// The summary's namespace text for connection-string authentication, which both shapes use.
    let namespaceNotShown = "<not shown for connection-string authentication>"

    /// Which Grace.Server startup a run reproduces. Both authenticate to Service Bus with a connection string, so the
    /// summary must neither show nor read the namespace setting.
    type Shape =
        /// A developer's DebugLocal run, with the Service Bus namespace set. The namespace carries the marker and U+FF20,
        /// which the IDN mapping rejects when the host is read.
        | DebugLocal
        /// The hosted test run's Grace.Server, which reads the Service Bus namespace from its connection string. The
        /// first of two Endpoint segments is a DNS name carrying the marker, which becomes the namespace setting; the
        /// Azure SDK connects to the last one.
        | Hosted

    /// What one bounded child process run produced.
    type ChildOutcome =
        {
            ChildId: int
            ExitCode: int option
            /// The child's exit and the end of both output streams were not all seen strictly before the deadline, on
            /// the runner's stopwatch, which starts before the child does.
            DeadlineReached: bool
            /// The child's own exit was seen strictly before the deadline on the same stopwatch.
            ExitedBeforeDeadline: bool
            /// The child's exit was seen through the reference the OS gave when it started.
            Exited: bool
            /// The runner itself asked the child to end, through its launch handle.
            RunnerSignalledChild: bool
            StdOut: string
            StdErr: string
            /// Both output streams were read to their end.
            StreamsComplete: bool
            /// Anything the harness could not confirm ended: the child, or an output stream still open.
            Residue: string list
            Elapsed: TimeSpan
        }

    /// What one contained startup produced, with the owned paths it used.
    type Run =
        {
            Shape: Shape
            Root: string
            AppDirectory: string
            Port: int
            /// The synthetic Grace settings the child received, which are what the hosted fixture would describe.
            GraceEnvironment: Map<string, string>
            EnvProbePaths: string list
            AppDataDirectory: string
            SecretsDirectory: string
            LogDirectory: string
            ListenAddressFile: string
            Outcome: ChildOutcome
            ListenerSawConnection: bool
            CopiedFiles: int
            SkippedOptionalAssets: int
            AppDllSha256: string
        }

    /// Names a fresh owned scratch root; removal accepts nothing else.
    let private ownedRootPattern = Regex("^grace-1199-contained-[0-9a-f]{32}$")

    /// Compares paths the way this OS's file system does.
    let private pathComparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    /// Returns the SHA-256 of some bytes as lowercase hex.
    let sha256 (bytes: byte array) =
        Convert
            .ToHexString(SHA256.HashData(bytes))
            .ToLowerInvariant()

    /// Resolves a path inside a root and fails if it escapes the root.
    let under (root: string) (relative: string) =
        let rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
        let fullPath = Path.GetFullPath(Path.Combine(rootPath, relative))

        if not (fullPath.StartsWith(rootPath + string Path.DirectorySeparatorChar, pathComparison)) then
            invalidOp $"Path '{relative}' resolves outside '{rootPath}'."

        fullPath

    /// Reads one path entry's attributes without following it, or None when nothing is there.
    let private tryGetAttributes (path: string) =
        try
            Some(File.GetAttributes(path))
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> None

    /// Reports whether an existing path entry is a link of any kind: a symbolic link, a junction, or another reparse
    /// point. It reads the entry itself, never what it points to.
    let isLink (path: string) =
        let attributes = File.GetAttributes(path)

        let info: FileSystemInfo =
            if attributes.HasFlag(FileAttributes.Directory) then
                DirectoryInfo(path)
            else
                FileInfo(path)

        attributes.HasFlag(FileAttributes.ReparsePoint)
        || not (isNull info.LinkTarget)

    /// Lists an approved anchor and every component below it down to a path, root first, after checking the path is
    /// lexically inside the anchor.
    let private chainOf (anchor: string) (path: string) =
        let anchorPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchor))
        let fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))

        if String.Equals(fullPath, anchorPath, pathComparison) then
            [ anchorPath ]
        elif fullPath.StartsWith(anchorPath + string Path.DirectorySeparatorChar, pathComparison) then
            fullPath
                .Substring(anchorPath.Length + 1)
                .Split(Path.DirectorySeparatorChar)
            |> Array.scan (fun current part -> Path.Combine(current, part)) anchorPath
            |> List.ofArray
        else
            invalidOp $"'{fullPath}' is not inside '{anchorPath}'."

    /// Checks an approved anchor and each component below it down to a path, root first, without following any of
    /// them, and fails at the first link. It returns false at the first component that does not exist, so a caller
    /// reads or copies the path only after every component on the way to it has been checked.
    let checkUnlinkedChain (anchor: string) (path: string) =
        let rec check components =
            match components with
            | [] -> true
            | current :: rest ->
                match tryGetAttributes current with
                | None -> false
                | Some _ when isLink current -> invalidOp $"'{current}' is a link; the contained harness never follows one."
                | Some _ -> check rest

        check (chainOf anchor path)

    /// Fails unless a path exists and no component from the approved anchor down to it is a link.
    let requireUnlinkedChain (anchor: string) (path: string) =
        if not (checkUnlinkedChain anchor path) then
            invalidOp $"'{path}' does not exist."

    /// Creates a directory under an approved anchor one component at a time, checking that each component, existing or
    /// new, is a real directory before going below it.
    let ensureUnlinkedDirectory (anchor: string) (path: string) =
        for current in chainOf anchor path do
            match tryGetAttributes current with
            | None -> Directory.CreateDirectory(current) |> ignore
            | Some _ -> ()

            if isLink current then
                invalidOp $"'{current}' is a link; the contained harness never follows one."

            if
                not
                    (
                        File
                            .GetAttributes(current)
                            .HasFlag(FileAttributes.Directory)
                    )
            then
                invalidOp $"'{current}' is not a directory."

        path

    /// Removes one link itself, never what it points to, after checking it is inside an owned root.
    let removeLink (root: string) (path: string) =
        chainOf root path |> ignore

        if not (isLink path) then invalidOp $"'{path}' is not a link."

        if
            OperatingSystem.IsWindows()
            && File.GetAttributes(path).HasFlag(FileAttributes.Directory)
        then
            Directory.Delete(path, false)
        else
            File.Delete(path)

    /// Lists every file under an owned directory, never following a link; a link inside it fails the listing. The
    /// excluded directory, when given, is skipped.
    let listOwnedFiles (directory: string) (excluded: string option) =
        let files = ResizeArray<string>()

        let rec visit (current: string) =
            for entry in
                Directory.GetFileSystemEntries(current)
                |> Array.sort do
                if isLink entry then
                    invalidOp $"'{entry}' is a link inside an owned folder."
                elif File
                         .GetAttributes(entry)
                         .HasFlag(FileAttributes.Directory) then
                    match excluded with
                    | Some skipped when String.Equals(Path.GetFullPath(entry), Path.GetFullPath(skipped), pathComparison) -> ()
                    | _ -> visit entry
                else
                    files.Add(entry)

        if isLink directory then invalidOp $"'{directory}' is a link."

        visit directory
        List.ofSeq files

    /// Creates a fresh owned scratch root directly under the temp directory.
    let createOwnedRoot () =
        let root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"grace-1199-contained-{Guid.NewGuid():N}"))
        Directory.CreateDirectory(root) |> ignore

        if isLink root then invalidOp $"'{root}' is a link."

        root

    /// Removes an owned scratch root after checking it is one this module created directly under the temp directory.
    /// It walks the tree itself: a link is removed as a link, nonrecursively, so nothing outside the root is touched.
    let removeRoot (root: string) =
        let fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
        let tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))

        if
            not (String.Equals(Path.GetDirectoryName(fullRoot), tempDirectory, pathComparison))
            || not (ownedRootPattern.IsMatch(Path.GetFileName(fullRoot)))
        then
            invalidOp $"Refusing to remove '{fullRoot}', which is not an owned scratch root."

        let rec empty (directory: string) =
            for entry in Directory.GetFileSystemEntries(directory) do
                let entryPath = Path.GetFullPath(entry)
                chainOf fullRoot entryPath |> ignore

                if isLink entryPath then
                    removeLink fullRoot entryPath
                elif File
                         .GetAttributes(entryPath)
                         .HasFlag(FileAttributes.Directory) then
                    empty entryPath
                    Directory.Delete(entryPath, false)
                else
                    File.SetAttributes(entryPath, FileAttributes.Normal)
                    File.Delete(entryPath)

        match tryGetAttributes fullRoot with
        | None -> ()
        | Some _ when isLink fullRoot -> invalidOp $"Refusing to remove '{fullRoot}', which is a link."
        | Some _ ->
            empty fullRoot
            Directory.Delete(fullRoot, false)

    /// Finds the Grace source folder, the anchor every build-output path is checked from, and Grace.Server's build
    /// output for this test build's configuration. It checks the output is the build this test process loaded, so a
    /// run never uses a stale server.
    let private findServerBuildOutput () =
        let testOutput = DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
        let targetFramework = testOutput.Name
        let configuration = testOutput.Parent.Name
        let sourceRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
        let serverOutput = under sourceRoot (Path.Combine("Grace.Server", "bin", configuration, targetFramework))
        requireUnlinkedChain sourceRoot serverOutput

        let serverDll = under serverOutput "Grace.Server.dll"
        let loadedDll = typeof<Application.Startup>.Assembly.Location
        requireUnlinkedChain sourceRoot serverDll
        requireUnlinkedChain sourceRoot loadedDll

        if
            sha256 (File.ReadAllBytes(serverDll))
            <> sha256 (File.ReadAllBytes(loadedDll))
        then
            invalidOp $"Grace.Server build output '{serverOutput}' differs from the Grace.Server this test loaded; rebuild first."

        sourceRoot, serverOutput

    /// Lists the files Grace.Server needs to run, from its deps.json: assemblies by file name, satellite resources by
    /// culture, runtime-specific assets by their relative path, and the deps and runtimeconfig metadata. Nothing else
    /// in the build output is copied: no appsettings, .env, or log file. The manifest's whole path from the source
    /// anchor is checked before it is read.
    let listAppAssets (sourceAnchor: string) (serverOutput: string) =
        let assets = ResizeArray<string * bool>()
        assets.Add("Grace.Server.deps.json", true)
        assets.Add("Grace.Server.runtimeconfig.json", true)

        let depsPath = under serverOutput "Grace.Server.deps.json"
        requireUnlinkedChain sourceAnchor depsPath
        use deps = JsonDocument.Parse(File.ReadAllText(depsPath))

        let targetName =
            deps
                .RootElement
                .GetProperty("runtimeTarget")
                .GetProperty("name")
                .GetString()

        for library in
            deps
                .RootElement
                .GetProperty("targets")
                .GetProperty(targetName)
                .EnumerateObject() do
            /// Lists one kind of asset a library declares.
            let declared (kind: string) =
                match library.Value.TryGetProperty(kind) with
                | true, value -> value.EnumerateObject() |> Seq.toList
                | _ -> []

            for asset in declared "runtime" do
                assets.Add(Path.GetFileName(asset.Name), true)

            for asset in declared "native" do
                assets.Add(Path.GetFileName(asset.Name), true)

            for asset in declared "resources" do
                let culture = asset.Value.GetProperty("locale").GetString()
                assets.Add(Path.Combine(culture, Path.GetFileName(asset.Name)), false)

            for asset in declared "runtimeTargets" do
                assets.Add(asset.Name.Replace('/', Path.DirectorySeparatorChar), false)

        assets |> Seq.distinctBy fst |> Seq.toList

    /// Copies Grace.Server's listed assets into the owned app directory and returns how many it copied and how many
    /// optional assets the build output did not have. Each source path is checked from the source anchor, and each
    /// destination folder from the destination anchor, before anything is read or written there.
    let copyApp (sourceAnchor: string) (serverOutput: string) (destinationAnchor: string) (appDirectory: string) =
        requireUnlinkedChain sourceAnchor serverOutput

        ensureUnlinkedDirectory destinationAnchor appDirectory
        |> ignore

        let mutable copied = 0
        let mutable skipped = 0

        for relativePath, required in listAppAssets sourceAnchor serverOutput do
            let source = under serverOutput relativePath

            if checkUnlinkedChain sourceAnchor source then
                if File
                    .GetAttributes(source)
                       .HasFlag(FileAttributes.Directory) then
                    invalidOp $"'{source}' is a directory, not a declared file."

                let destination = under appDirectory relativePath

                ensureUnlinkedDirectory destinationAnchor (Path.GetDirectoryName(destination))
                |> ignore

                if checkUnlinkedChain destinationAnchor destination then
                    invalidOp $"'{destination}' already exists."

                File.Copy(source, destination)
                requireUnlinkedChain destinationAnchor destination
                copied <- copied + 1
            elif required then
                invalidOp $"Grace.Server build output is missing '{relativePath}'."
            else
                skipped <- skipped + 1

        copied, skipped

    /// Reads the tracked Grace.Server launch profile's environment, the values a developer's DebugLocal run uses.
    let private launchProfileEnvironment (sourceRoot: string) =
        let launchSettings = under sourceRoot (Path.Combine("Grace.Server", "Properties", "launchSettings.json"))
        requireUnlinkedChain sourceRoot launchSettings
        use document = JsonDocument.Parse(File.ReadAllText(launchSettings))

        let values =
            document
                .RootElement
                .GetProperty("profiles")
                .GetProperty("Grace.Server")
                .GetProperty("environmentVariables")
                .EnumerateObject()
            |> Seq.map (fun property -> property.Name, property.Value.GetString())
            |> Seq.toList

        for name, _ in values do
            if
                not (name.StartsWith("ASPNETCORE_", StringComparison.Ordinal))
                && not (name.StartsWith("DOTNET_", StringComparison.Ordinal))
            then
                invalidOp $"The Grace.Server launch profile sets '{name}', which this proof does not expect."

        if
            not
                (
                    values
                    |> List.exists (fun (name, _) -> name = "ASPNETCORE_ENVIRONMENT")
                )
        then
            invalidOp "The Grace.Server launch profile no longer sets ASPNETCORE_ENVIRONMENT."

        values

    /// Finds the dotnet host that runs this test process.
    let private findDotnetHost () =
        let dotnetRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."))
        let host = Path.Combine(dotnetRoot, (if OperatingSystem.IsWindows() then "dotnet.exe" else "dotnet"))

        if not (File.Exists(host)) then invalidOp $"No dotnet host at '{host}'."

        dotnetRoot, host

    /// Checks that the user-secrets path for an ID resolves inside the owned AppData directory, using the supported
    /// API with APPDATA pointed there for the call only. A dummy ID is checked first; no file is read.
    let private verifySecretsPath (appDataDirectory: string) (secretsId: string) =
        let previous = Environment.GetEnvironmentVariable("APPDATA")

        try
            Environment.SetEnvironmentVariable("APPDATA", appDataDirectory)

            for id in
                [
                    $"grace-1199-dummy-{Guid.NewGuid():N}"
                    secretsId
                ] do
                let expected = Path.Combine(appDataDirectory, "Microsoft", "UserSecrets", id, "secrets.json")
                let resolved = PathHelper.GetSecretsPathFromSecretsId(id)

                if resolved <> expected then
                    invalidOp $"User secrets for '{id}' resolve to '{resolved}', not the owned '{expected}'."
        finally
            Environment.SetEnvironmentVariable("APPDATA", previous)

    /// The GNU coreutils timeout(1) binaries the harness accepts on Linux, each with the dpkg package that installs it,
    /// in the order they are tried. Ubuntu 26.04's gnu-coreutils installs GNU timeout as /usr/bin/gnutimeout, while
    /// /usr/bin/timeout there belongs to coreutils-from-uutils or coreutils-from-gnu. Ubuntu 24.04's coreutils installs
    /// GNU timeout as /usr/bin/timeout. Both packages are Multi-Arch: foreign, so dpkg lists their files in
    /// <package>.list.
    let gnuTimeoutCandidates =
        [
            "/usr/bin/gnutimeout", "gnu-coreutils"
            "/usr/bin/timeout", "coreutils"
        ]

    /// Finds GNU timeout(1) under a system root, "/" for this host: the first candidate that is a regular file, not a
    /// link, which dpkg's file list for its package, itself a regular file and not a link, names exactly. It never
    /// searches PATH, and a candidate or file list that is itself a link is refused, so a timeout(1) from another
    /// implementation is refused, not trusted. A refusal names each candidate and why it was refused, in fixed words.
    let resolveGnuTimeout (systemRoot: string) =
        let onRoot (absolutePath: string) = Path.Combine(systemRoot, absolutePath.TrimStart('/'))

        // Why an entry is not a regular file that isn't a link, or None when it is one.
        let notARegularFile (path: string) =
            match tryGetAttributes path with
            | None -> Some "missing"
            | Some _ when isLink path -> Some "a link"
            | Some attributes when attributes.HasFlag(FileAttributes.Directory) -> Some "a directory"
            | Some _ -> None

        let check (binary: string, package: string) =
            let listPath = onRoot $"/var/lib/dpkg/info/{package}.list"

            match notARegularFile (onRoot binary) with
            | Some reason -> Error $"{binary} is {reason}"
            | None ->
                match notARegularFile listPath with
                | Some reason -> Error $"{binary} has no usable {package} file list: it is {reason}"
                | None when File.ReadLines(listPath) |> Seq.contains binary -> Ok(onRoot binary)
                | None -> Error $"{binary} is not listed by {package}"

        let results = gnuTimeoutCandidates |> List.map check

        match results
              |> List.tryPick (function
                  | Ok path -> Some path
                  | Error _ -> None)
            with
        | Some path -> Ok path
        | None ->
            let reasons =
                results
                |> List.choose (function
                    | Error reason -> Some reason
                    | Ok _ -> None)

            Error
                $"""The contained harness bounds Linux children with GNU timeout, and found none it trusts ({String.Join("; ", reasons)}); it started nothing."""

    /// The OS a contained run starts on, which decides how the runner may end a child that outlives its deadline.
    type Platform =
        | Windows
        /// Linux, with the GNU timeout(1) that bounds its children.
        | Linux of gnuTimeout: string
        /// Any other OS, named in the refusal.
        | Other of string

    /// Names the OS this test process runs on. On Linux it first finds GNU timeout(1) and fails, before anything
    /// starts, if it finds none it trusts.
    let currentPlatform () =
        if OperatingSystem.IsWindows() then
            Windows
        elif OperatingSystem.IsLinux() then
            match resolveGnuTimeout "/" with
            | Ok gnuTimeout -> Linux gnuTimeout
            | Error reason -> invalidOp reason
        else
            Other RuntimeInformation.OSDescription

    /// How the runner starts one child, and whether it may end that child itself at the deadline.
    type LaunchPlan =
        {
            FileName: string
            Arguments: string list
            /// The runner ends an overdue child through the handle Process.Start returned for it. When false, the
            /// runner sends no signal at all: an overdue child is left to whatever bounds it and reported if it is
            /// still running.
            EndsChildAtDeadline: bool
        }

    /// Plans how to start a command so the runner never signals a process it would have to find by ID. On Windows the
    /// runner ends an overdue child through the handle Process.Start holds, which names that one process even after it
    /// exits. On Linux .NET signals a child only by its ID, so the runner never signals: the command runs under GNU
    /// timeout(1), whose timer runs for the deadline rounded up to whole seconds from after the child starts. When it
    /// expires, timeout kills its own unreaped child and its own process group and exits 137; otherwise it exits with
    /// the command's status. Elsewhere the runner starts nothing.
    let launchPlan (platform: Platform) (fileName: string) (arguments: string list) (deadline: TimeSpan) =
        match platform with
        | Windows -> Ok { FileName = fileName; Arguments = arguments; EndsChildAtDeadline = true }
        | Linux gnuTimeout ->
            Ok
                {
                    FileName = gnuTimeout
                    Arguments =
                        [
                            "-s"
                            "KILL"
                            $"{int (Math.Ceiling(deadline.TotalSeconds))}s"
                            fileName
                        ]
                        @ arguments
                    EndsChildAtDeadline = false
                }
        | Other name -> Error $"The contained harness can bound and end a child only on Windows and Linux, not on {name}; it started nothing."

    /// Builds a hidden child process with redirected input and output and exactly the given environment.
    let childStartInfo (fileName: string) (arguments: string list) (workingDirectory: string) (environment: (string * string) list) =
        let startInfo = ProcessStartInfo(fileName)

        for argument in arguments do
            startInfo.ArgumentList.Add(argument)

        startInfo.WorkingDirectory <- workingDirectory
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardInput <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.StandardOutputEncoding <- Encoding.UTF8
        startInfo.StandardErrorEncoding <- Encoding.UTF8
        startInfo.Environment.Clear()

        for name, value in environment do
            startInfo.Environment[ name ] <- value

        startInfo

    /// Ends a still-running child the runner started, through the handle Process.Start holds for it. It ends only the
    /// child: .NET's tree walk would open each descendant again by an ID read from a process list. It says whether it
    /// sent the end request; whether the child exited is checked afterward, with everything else.
    let private endChild (child: Process) (residue: ResizeArray<string>) =
        try
            if child.HasExited then
                false
            else
                child.Kill()
                true
        with
        | ex ->
            residue.Add($"Could not end child {child.Id}: {ex.Message}")
            false

    /// Lists the child if it is still running and each output stream not read to its end, then releases this process's
    /// ends of those streams so a pending read ends on its own instead of holding the caller. Which streams ended is
    /// taken by the caller once, before this releases any: a released read can still finish successfully with partial
    /// text, so checking again afterward could report a stream as both open and complete.
    let private collectResidue (child: Process) (stdOutEnded: bool) (stdErrEnded: bool) (residue: ResizeArray<string>) =
        if not child.HasExited then residue.Add($"Child {child.Id} is still running.")

        if not stdOutEnded then
            residue.Add("stdout is still open.")

            try
                child.StandardOutput.Dispose()
            with
            | _ -> ()

        if not stdErrEnded then
            residue.Add("stderr is still open.")

            try
                child.StandardError.Dispose()
            with
            | _ -> ()

    /// Whether something reached the deadline on the runner's clock: it was not seen to finish strictly before the
    /// deadline. A finish is seen a little after it happens, never before, so a run the deadline ended always counts as
    /// reaching it.
    let reachedDeadline (deadline: TimeSpan) (seenAt: TimeSpan option) =
        match seenAt with
        | Some at -> at >= deadline
        | None -> true

    /// Runs one child under a launch plan, reading stdout and stderr together, and returns within deadline plus cleanup
    /// budget. The run ends normally once the child has exited and both streams have ended. At the deadline the runner
    /// ends the child only when the plan lets it. It never finds, signals, or waits on any other process. Whatever is
    /// still running or open once the cleanup budget is spent is returned as residue, so a run never reports an end it
    /// did not see.
    ///
    /// Every deadline is measured on one clock: the runner's stopwatch, started before the child. The runner ends a
    /// child only once that clock reaches the deadline, and the Linux timeout(1) timer is armed after the child starts
    /// and never expires early, so an end the deadline forced is always seen at or after the deadline. Which timer wakes
    /// first never decides a field: each finish is stamped with the stopwatch when it is seen.
    let runPlanned (plan: LaunchPlan) (workingDirectory: string) (environment: (string * string) list) (deadline: TimeSpan) (cleanup: TimeSpan) =
        task {
            let stopwatch = Stopwatch.StartNew()
            use child = new Process(StartInfo = childStartInfo plan.FileName plan.Arguments workingDirectory environment)

            if not (child.Start()) then invalidOp $"'{plan.FileName}' did not start."

            let childId = child.Id
            child.StandardInput.Close()

            let stdOutTask = child.StandardOutput.ReadToEndAsync()
            let stdErrTask = child.StandardError.ReadToEndAsync()
            let exitTask = child.WaitForExitAsync()

            let finished =
                Task.WhenAll(
                    [|
                        exitTask
                        stdOutTask :> Task
                        stdErrTask :> Task
                    |]
                )

            let stamp (seen: Task) = seen.ContinueWith((fun (_: Task) -> stopwatch.Elapsed), TaskContinuationOptions.ExecuteSynchronously)

            let finishedAt = stamp finished
            let exitedAt = stamp exitTask
            let seenAt (stamped: Task<TimeSpan>) = if stamped.IsCompletedSuccessfully then Some stamped.Result else None

            // Task.Delay may wake a little before the stopwatch reaches the deadline, so wait on the stopwatch itself.
            while not finishedAt.IsCompleted
                  && stopwatch.Elapsed < deadline do
                do! (Task.WhenAny(finishedAt, Task.Delay(max TimeSpan.Zero (deadline - stopwatch.Elapsed))) :> Task)

            let deadlineReached = reachedDeadline deadline (seenAt finishedAt)
            let residue = ResizeArray<string>()

            let signalled =
                deadlineReached
                && plan.EndsChildAtDeadline
                && endChild child residue

            if not finishedAt.IsCompleted then
                do! (Task.WhenAny(finishedAt, Task.Delay(cleanup)) :> Task)

            // Checked whichever wait finished first: a stream that closed doesn't show that a process exited. Each stream
            // counts as read to its end only if its read finished successfully before any stream is released.
            let stdOutEnded = stdOutTask.IsCompletedSuccessfully
            let stdErrEnded = stdErrTask.IsCompletedSuccessfully
            collectResidue child stdOutEnded stdErrEnded residue

            // Observe the tasks a bounded failure leaves behind, so they never surface as unobserved exceptions.
            for pending in
                [
                    exitTask
                    stdOutTask :> Task
                    stdErrTask :> Task
                ] do
                pending.ContinueWith(fun (completed: Task) -> completed.Exception |> ignore)
                |> ignore

            let read (stream: Task<string>) = if stream.IsCompletedSuccessfully then stream.Result else String.Empty

            return
                {
                    ChildId = childId
                    ExitCode = if child.HasExited then Some child.ExitCode else None
                    DeadlineReached = deadlineReached
                    ExitedBeforeDeadline = not (reachedDeadline deadline (seenAt exitedAt))
                    Exited = child.HasExited
                    RunnerSignalledChild = signalled
                    StdOut = read stdOutTask
                    StdErr = read stdErrTask
                    StreamsComplete = stdOutEnded && stdErrEnded
                    Residue = List.ofSeq residue
                    Elapsed = stopwatch.Elapsed
                }
        }

    /// Runs a command under this OS's launch plan. On an OS with no plan, or a Linux host without a GNU timeout(1) it
    /// trusts, it fails before starting anything.
    let runBounded
        (fileName: string)
        (arguments: string list)
        (workingDirectory: string)
        (environment: (string * string) list)
        (deadline: TimeSpan)
        (cleanup: TimeSpan)
        =
        match launchPlan (currentPlatform ()) fileName arguments deadline with
        | Error reason -> invalidOp reason
        | Ok plan -> runPlanned plan workingDirectory environment deadline cleanup

    /// Runs one contained Grace.Server startup and returns what it produced. The scratch root stays until removeRoot.
    let start (shape: Shape) =
        let root = createOwnedRoot ()

        try
            let sourceRoot, serverOutput = findServerBuildOutput ()

            // Program probes for .env three and four levels above its base directory; both land in owned folders.
            let appDirectory = under root (Path.Combine("d1", "d2", "d3", "d4", "app"))

            let envProbePaths =
                [
                    under root (Path.Combine("d1", "d2", ".env"))
                    under root (Path.Combine("d1", ".env"))
                ]

            let owned name = ensureUnlinkedDirectory root (under root name)

            let workingDirectory = owned "cwd"
            let appDataDirectory = owned "appdata"
            let localAppDataDirectory = owned "localappdata"
            let userProfileDirectory = owned "userprofile"
            let homeDirectory = owned "home"
            let tempDirectory = owned "tmp"
            let logDirectory = owned "logs"
            let dotnetCliHome = owned "dotnetclihome"

            let secretsId =
                typeof<Application.Startup>
                    .Assembly
                    .GetCustomAttribute<UserSecretsIdAttribute>()
                    .UserSecretsId

            verifySecretsPath appDataDirectory secretsId

            // An existing empty folder keeps the user-secrets source from falling back to another directory.
            let secretsDirectory = ensureUnlinkedDirectory root (under appDataDirectory (Path.Combine("Microsoft", "UserSecrets", secretsId)))

            let copiedFiles, skippedOptionalAssets = copyApp sourceRoot serverOutput root appDirectory

            for path in envProbePaths do
                if checkUnlinkedChain root path then
                    invalidOp $"An .env probe path exists in the owned root: '{path}'."

            let appDll = under appDirectory "Grace.Server.dll"
            requireUnlinkedChain root appDll
            let appDllSha256 = sha256 (File.ReadAllBytes(appDll))
            let dotnetRoot, host = findDotnetHost ()

            // Every synthetic service endpoint is this listener, which never accepts; a connection attempt shows up as
            // a pending connection.
            let listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()

            try
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port
                let loopback = $"127.0.0.1:{port}"
                let listenAddressFile = under tempDirectory "listen-address.txt"

                // The hosted shape's first Endpoint is a DNS name carrying the marker, which Grace keeps as the namespace
                // setting. Its last Endpoint, the one the Azure SDK connects to, carries synthetic user information,
                // path, and query on the loopback host. Its subscription carries a connection-string fragment. DebugLocal
                // names its namespace separately, with the marker and U+FF20, and keeps a plain Endpoint and
                // subscription. Startup output may show no namespace and only placeholders for invalid names.
                let serviceBusEndpoints, serviceBusSubscription =
                    if shape = Hosted then
                        $"Endpoint=sb://{marker}first.servicebus.windows.net/;Endpoint=sb://grace1199:{marker}PASS@{loopback}/{marker}PATH?{marker}QUERY=1",
                        hazardousSubscription
                    else
                        $"Endpoint=sb://{loopback}/", subscription

                let graceEnvironment =
                    [
                        Constants.EnvironmentVariables.DebugEnvironment, "Local"
                        Constants.EnvironmentVariables.GraceLogDirectory, logDirectory
                        Constants.EnvironmentVariables.GraceListenAddressFile, listenAddressFile
                        Constants.EnvironmentVariables.OrleansClusterId, "grace-1199-contained"
                        Constants.EnvironmentVariables.OrleansServiceId, "grace-1199-contained"
                        Constants.EnvironmentVariables.GracePubSubSystem, "AzureServiceBus"
                        Constants.EnvironmentVariables.AzureServiceBusConnectionString,
                        $"{serviceBusEndpoints};SharedAccessKeyName={marker}NAME;SharedAccessKey={marker}KEY"
                        Constants.EnvironmentVariables.AzureServiceBusTopic, topic
                        Constants.EnvironmentVariables.AzureServiceBusSubscription, serviceBusSubscription
                        Constants.EnvironmentVariables.AzureStorageConnectionString,
                        $"DefaultEndpointsProtocol=http;AccountName=gracesynthetic1199;AccountKey={marker}STORAGEKEY000;BlobEndpoint=http://{loopback}/gracesynthetic1199;QueueEndpoint=http://{loopback}/gracesynthetic1199;TableEndpoint=http://{loopback}/gracesynthetic1199;"
                        Constants.EnvironmentVariables.AzureCosmosDBConnectionString, $"AccountEndpoint=http://{loopback}/;AccountKey={marker}COSMOSKEY0000;"
                        Constants.EnvironmentVariables.AzureCosmosDBDatabaseName, "grace-1199-contained"
                        Constants.EnvironmentVariables.AzureCosmosDBContainerName, "grace-1199-contained"
                        if shape = DebugLocal then
                            Constants.EnvironmentVariables.AzureServiceBusNamespace, $"grace1199＠{marker}.servicebus.windows.net"
                    ]

                let systemEnvironment =
                    if OperatingSystem.IsWindows() then
                        let systemRoot = Environment.GetEnvironmentVariable("SystemRoot")

                        [
                            "SystemRoot", systemRoot
                            "windir", systemRoot
                            "PATH",
                            String.Join(
                                Path.PathSeparator,
                                [
                                    dotnetRoot
                                    Path.Combine(systemRoot, "System32")
                                    systemRoot
                                ]
                            )
                        ]
                    else
                        [
                            "PATH", String.Join(Path.PathSeparator, [ dotnetRoot; "/usr/bin"; "/bin" ])
                            "HOME", homeDirectory
                        ]

                let environment =
                    [
                        yield! systemEnvironment
                        "TEMP", tempDirectory
                        "TMP", tempDirectory
                        "TMPDIR", tempDirectory
                        "APPDATA", appDataDirectory
                        "LOCALAPPDATA", localAppDataDirectory
                        "USERPROFILE", userProfileDirectory
                        "DOTNET_CLI_HOME", dotnetCliHome
                        "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
                        yield! launchProfileEnvironment sourceRoot
                        "ASPNETCORE_URLS", "http://127.0.0.1:0"
                        yield! graceEnvironment
                    ]

                // Grace.Server starts no processes; anything holding its output open, or the child itself, is residue.
                let outcome =
                    (runBounded host [ appDll ] workingDirectory environment startupDeadline cleanupBudget)
                        .GetAwaiter()
                        .GetResult()

                {
                    Shape = shape
                    Root = root
                    AppDirectory = appDirectory
                    Port = port
                    GraceEnvironment = Map.ofList graceEnvironment
                    EnvProbePaths = envProbePaths
                    AppDataDirectory = appDataDirectory
                    SecretsDirectory = secretsDirectory
                    LogDirectory = logDirectory
                    ListenAddressFile = listenAddressFile
                    Outcome = outcome
                    ListenerSawConnection = listener.Pending()
                    CopiedFiles = copiedFiles
                    SkippedOptionalAssets = skippedOptionalAssets
                    AppDllSha256 = appDllSha256
                }
            finally
                listener.Stop()
        with
        | _ ->
            removeRoot root
            reraise ()

    /// The exit code Program.main's -1 becomes on this OS.
    let expectedExitCode = if OperatingSystem.IsWindows() then -1 else 255

    /// Shows a child's exit code, or that it had none.
    let exitCodeText (outcome: ChildOutcome) =
        outcome.ExitCode
        |> Option.map string
        |> Option.defaultValue "none"

    /// The summary a run's synthetic Service Bus settings should produce.
    let expectedSummary (run: Run) =
        let shownSubscription = if run.Shape = Hosted then "<not a valid subscription name>" else subscription
        $"Grace pub-sub: provider AzureServiceBus; namespace {namespaceNotShown}; topic {topic}; subscription {shownSubscription}; authentication connection string."

    /// Splits captured output into lines.
    let toLines (output: string) =
        output.Split([| "\r\n"; "\n" |], StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray

    /// Counts the occurrences of a value in some text.
    let count (value: string) (text: string) = text.Split(value).Length - 1

    /// Lists every file the run wrote under its owned root outside the app copy, with its text.
    let ownedFiles (run: Run) =
        listOwnedFiles run.Root (Some run.AppDirectory)
        |> List.map (fun path -> Path.GetRelativePath(run.Root, path), File.ReadAllText(path))

    /// Names each place a text shows the marker or an unredacted connection-string key, without quoting it.
    let secretHits (sources: (string * string) list) =
        [
            for name, text in sources do
                for index, line in toLines text |> List.indexed do
                    if markerPattern.IsMatch(line) then $"{name} line {index + 1}: marker"

                    if connectionKeyPattern.IsMatch(line) then
                        $"{name} line {index + 1}: connection-string key"
        ]

    /// Lines a dependency could log that show a secret in the ways the failure messages have to handle: a key on its own,
    /// a key inside a sentence, a SQL password, and a setting that Grace.Server's environment doesn't hold.
    let leakyLines =
        [
            $"{marker}KEY"
            $"Signature check failed for '{marker}STORAGEKEY000' (attempt 3)."
            $"Login failed. Server=127.0.0.1;User ID=sa;Password={marker}SQL;Encrypt=False"
            $"SQL Server rejected {marker}SQL"
            $"retrying with SharedAccessKey = {marker}UNKNOWN"
            $"Login failed. Server=127.0.0.1;Password=\"first; {marker}QUOTED\";Encrypt=False"
            $"SQL Server rejected first; {marker}QUOTED"
            $"retrying with Password='second; {marker}UNKNOWN'"
        ]

    /// Adds the settings the synthetic run leaves out: a plain and a quoted SQL password that leakyLines shows, and an
    /// empty one.
    let withSqlSecrets (env: Map<string, string>) =
        env
        |> Map.add Constants.EnvironmentVariables.OperationsSqlConnectionString $"Server=127.0.0.1;User ID=sa;Password={marker}SQL;Encrypt=False"
        |> Map.add "grace__quoted__password" $"Server=127.0.0.1;Password=\"first; {marker}QUOTED\";Encrypt=False"
        |> Map.add "grace__empty__password" "Server=127.0.0.1;Password=;Encrypt=False"

    /// Lists every captured stream and owned file of a run as named texts.
    let allCaptures (run: Run) =
        [
            "stdout", run.Outcome.StdOut
            "stderr", run.Outcome.StdErr
            yield! ownedFiles run
        ]

    /// Describes a run for the test log once it has passed its secret checks, with the owned root shown as <R>.
    let describeEvidence (run: Run) =
        let outcome = run.Outcome
        let sanitize (text: string) = text.Replace(run.Root, "<R>")
        let builder = StringBuilder()
        let line (text: string) = builder.AppendLine(sanitize text) |> ignore

        line
            $"Contained Grace.Server startup failure, shape {run.Shape}: exit code {exitCodeText outcome}, deadline reached {outcome.DeadlineReached}, exited {outcome.Exited}, streams complete {outcome.StreamsComplete}, residue {outcome.Residue.Length}, elapsed {outcome.Elapsed.TotalSeconds:n1}s."

        line
            $"Copied {run.CopiedFiles} allowlisted build files ({run.SkippedOptionalAssets} optional assets absent); Grace.Server.dll SHA-256 {run.AppDllSha256}."

        line
            $"stdout SHA-256 {sha256 (Encoding.UTF8.GetBytes(outcome.StdOut))}; stderr SHA-256 {sha256 (Encoding.UTF8.GetBytes(outcome.StdErr))}; listener saw a connection: {run.ListenerSawConnection}."

        line "--- stdout ---"
        line outcome.StdOut
        line "--- stderr ---"
        line outcome.StdErr

        for path, text in ownedFiles run do
            line $"--- owned file {path}: {text.Length} chars, SHA-256 {sha256 (Encoding.UTF8.GetBytes(text))} ---"
            line text

        builder.ToString()

    /// Checks one contained run: it stopped at the controlled ConfigureServices error after writing the summary once,
    /// ended cleanly within its deadline, reached no service, read no .env or user secret, and showed no secret
    /// anywhere it wrote.
    let assertControlledStop (run: Run) =
        let summary = expectedSummary run
        let outcome = run.Outcome
        let stdOut = outcome.StdOut

        Assert.That(secretHits (allCaptures run), Is.Empty, "No captured output or owned file shows a synthetic secret.")

        Assert.That(
            allCaptures run
            |> List.exists (fun (_, text) -> text.Contains("grace1199:")),
            Is.False,
            "No captured output or owned file shows the Endpoint's user information."
        )

        Assert.That(outcome.DeadlineReached, Is.False, "Startup and both output streams ended before the deadline.")
        Assert.That(outcome.Exited, Is.True, "The contained process exited.")
        Assert.That(outcome.StreamsComplete, Is.True, "Both output streams were read to their end.")
        Assert.That(outcome.Residue, Is.Empty, "Nothing the run started was left running or open.")
        Assert.That(outcome.ExitCode, Is.EqualTo(Some expectedExitCode), "Program.main returned its startup-failure code.")
        Assert.That(count libraryTokenStop stdOut, Is.EqualTo(1), "Startup stopped at the missing library token secret.")
        Assert.That(count fatalLine stdOut, Is.EqualTo(1), "Program.main reported the startup failure.")
        Assert.That(count "Grace pub-sub:" stdOut, Is.EqualTo(1), "Startup wrote one pub-sub line.")
        Assert.That(count summary stdOut, Is.EqualTo(1), "Startup wrote the summary of the synthetic Service Bus settings.")
        let summaryIndex = stdOut.IndexOf(summary, StringComparison.Ordinal)
        Assert.That(stdOut.IndexOf("Grace Server logs will be written to", StringComparison.Ordinal), Is.InRange(0, summaryIndex))
        Assert.That(stdOut.IndexOf(fatalLine, StringComparison.Ordinal), Is.GreaterThan(summaryIndex))

        for servicePhase in
            [
                "Orleans clustering using Azure Tables"
                "Azure Table endpoint"
                "Cosmos DB"
                "Grace Server is ready."
            ] do
            Assert.That(count servicePhase stdOut, Is.EqualTo(0), $"Startup never reached '{servicePhase}'.")

        for path in run.EnvProbePaths do
            Assert.That(count $"Checking for .env file at {path}." stdOut, Is.EqualTo(1), "Program probed the owned .env path.")
            Assert.That(checkUnlinkedChain run.Root path, Is.False)

        Assert.That(count "Loading environment variables from" stdOut, Is.EqualTo(0), "Program loaded no .env file.")
        requireUnlinkedChain run.Root run.SecretsDirectory
        Assert.That(Directory.GetFileSystemEntries(run.SecretsDirectory), Is.Empty, "The owned user-secrets folder stayed empty.")
        Assert.That(listOwnedFiles run.AppDataDirectory None, Is.Empty, "Nothing was written under the owned AppData folder.")
        Assert.That(run.ListenerSawConnection, Is.False, "No synthetic service endpoint was contacted.")
        Assert.That(checkUnlinkedChain run.Root run.ListenAddressFile, Is.False, "Grace.Server never bound a listener.")

/// A health endpoint that always answers 503, standing in for a Grace.Server that never becomes ready. It makes no
/// network call.
type internal UnavailableHealthHandler() =
    inherit HttpMessageHandler()

    let paths = ConcurrentQueue<string>()

    /// The request paths the readiness wait asked for.
    member _.Paths = paths |> Seq.toList

    /// Answers every request with 503 Service Unavailable.
    override _.SendAsync(request: HttpRequestMessage, _: CancellationToken) =
        paths.Enqueue(request.RequestUri.AbsolutePath)
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))

/// Proves what Grace.Server's real startup writes about pub-sub, from contained child processes that run its Program
/// and Startup path with synthetic settings and stop on purpose before the host starts. The hosted tests feed that
/// real output through AspireTestHost's startup and HTTP readiness failure diagnostics. Aspire's own log ingestion
/// is not exercised here: a hosted run needs a real Service Bus namespace.
[<TestFixture>]
[<NonParallelizable>]
type StartupSummaryDiagnosticsTests() =

    let mutable debugLocalRun: ContainedGraceServer.Run option = None
    let mutable hostedRun: ContainedGraceServer.Run option = None

    /// Starts one contained Grace.Server per shape.
    [<OneTimeSetUp>]
    member _.StartContainedServers() =
        debugLocalRun <- Some(ContainedGraceServer.start ContainedGraceServer.DebugLocal)
        hostedRun <- Some(ContainedGraceServer.start ContainedGraceServer.Hosted)

    /// Removes each contained run's owned scratch root.
    [<OneTimeTearDown>]
    member _.RemoveContainedServers() =
        for run in [ debugLocalRun; hostedRun ] |> List.choose id do
            ContainedGraceServer.removeRoot run.Root

    /// Verifies a DebugLocal Grace.Server startup writes the pub-sub summary once and no connection-string secret,
    /// then stops at its controlled ConfigureServices error before reaching any service.
    [<Test>]
    member _.DebugLocalStartupWritesTheSummaryWithoutSecretsBeforeItsControlledStop() =
        let run = debugLocalRun.Value
        ContainedGraceServer.assertControlledStop run
        TestContext.Out.WriteLine(ContainedGraceServer.describeEvidence run)

    /// Verifies the hosted run's Grace.Server startup, which reads the namespace from the connection string, writes the
    /// pub-sub summary once and no connection-string secret before its controlled stop.
    [<Test>]
    member _.HostedStartupWritesTheSummaryWithoutSecretsBeforeItsControlledStop() =
        let run = hostedRun.Value
        ContainedGraceServer.assertControlledStop run
        TestContext.Out.WriteLine(ContainedGraceServer.describeEvidence run)

    /// Verifies the hosted fixture's startup environment lines, followed by the child's real output, keep the Service
    /// Bus endpoint and the summary and show no connection-string secret.
    [<Test>]
    member _.HostedStartupOutputCarriesTheSummaryWithoutSecrets() =
        let run = hostedRun.Value

        let fixtureLines = AspireTestHost.FixtureDiagnostics.describeStartupEnvironment run.GraceEnvironment

        let output =
            String.Join(Environment.NewLine, fixtureLines)
            + Environment.NewLine
            + run.Outcome.StdOut
            + Environment.NewLine
            + run.Outcome.StdErr

        Assert.That(ContainedGraceServer.secretHits [ "hosted startup output", output ], Is.Empty)
        Assert.That(output, Does.Contain($"ServiceBusEndpoint: sb://127.0.0.1:{run.Port}"))
        Assert.That(output, Does.Contain("AccountKey=***"))
        Assert.That(ContainedGraceServer.count (ContainedGraceServer.expectedSummary run) output, Is.EqualTo(1))

    /// Verifies the failure raised when Grace.Server never reports healthy, built from the child's real output and its
    /// own log file, shows the end of that output and the log file and no connection-string secret.
    [<Test>]
    member _.HostedStartupFailureShowsTheChildOutputAndLogFileWithoutSecrets() =
        let run = hostedRun.Value

        let outputLines =
            ContainedGraceServer.toLines run.Outcome.StdOut
            @ ContainedGraceServer.toLines run.Outcome.StdErr

        let failure =
            AspireTestHost.FixtureDiagnostics.formatStartupFailure
                "State=Exited; Health=Unhealthy"
                (ContainedGraceServer.withSqlSecrets run.GraceEnvironment)
                (ContainedGraceServer.leakyLines
                 @ outputLines[outputLines.Length - 5 ..])

        Assert.That(ContainedGraceServer.secretHits [ "startup failure", failure ], Is.Empty)
        Assert.That(failure, Does.Contain("Signature check failed for '***' (attempt 3)."))
        Assert.That(failure, Does.Contain("Server=127.0.0.1;User ID=sa;Password=***;Encrypt=False"))
        Assert.That(failure, Does.Contain("Last grace-server logs:"))
        Assert.That(failure, Does.Contain(List.last outputLines))
        Assert.That(failure, Does.Contain($"Latest Grace.Server log: {run.LogDirectory}"))
        Assert.That(failure, Does.Contain($"ServiceBusEndpoint=sb://127.0.0.1:{run.Port}"))

    /// Verifies an HTTP readiness failure, raised by the real readiness wait against a health endpoint that answers 503
    /// and described by the hosted fixture from the child's real output and log file, keeps the readiness error as its
    /// inner exception, carries the summary once, and shows no connection-string secret.
    [<Test>]
    member _.HostedHttpReadinessFailureCarriesTheSummaryWithoutSecrets() =
        let run = hostedRun.Value

        let outputLines =
            ContainedGraceServer.toLines run.Outcome.StdOut
            @ ContainedGraceServer.toLines run.Outcome.StdErr

        let sources: AspireTestHost.FixtureDiagnostics.HttpReadinessFailureSources =
            {
                DescribeState =
                    fun () -> $"Contained child capture, not Aspire ingestion: Grace.Server exited with code {ContainedGraceServer.exitCodeText run.Outcome}."
                GetGraceServerLogsAsync = fun () -> Task.FromResult(ContainedGraceServer.leakyLines @ outputLines)
                GetResourceLogSnapshotAsync =
                    fun () ->
                        let lines =
                            "Aspire resource log snapshot: not collected; this test runs no Aspire app."
                            :: ContainedGraceServer.leakyLines

                        Task.FromResult(String.Join(Environment.NewLine, lines))
                GetDockerDiagnosticsAsync =
                    fun () ->
                        let lines =
                            ContainedGraceServer.leakyLines
                            @ [
                                "Docker diagnostics: not collected; this test runs no containers."
                            ]

                        Task.FromResult(String.Join(Environment.NewLine, lines))
            }

        let handler = new UnavailableHealthHandler()
        use client = new HttpClient(handler, BaseAddress = Uri($"http://127.0.0.1:{run.Port}/"))
        // Half a second off the wait's one-second retry beat, so the deadline always lands inside a retry delay.
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.5))

        let describeFailure =
            AspireTestHost.FixtureDiagnostics.describeHttpReadinessFailureAsync sources (ContainedGraceServer.withSqlSecrets run.GraceEnvironment)

        let failure =
            try
                (AspireTestHost.FixtureDiagnostics.waitWithReadinessDiagnosticsAsync describeFailure (fun () ->
                    AspireTestHost.waitForGraceServerHttpReadyAsync client timeout.Token))
                    .GetAwaiter()
                    .GetResult()

                None
            with
            | ex -> Some ex

        Assert.That(failure.IsSome, Is.True, "The readiness wait failed.")
        let failure = failure.Value
        let message = failure.Message

        Assert.That(ContainedGraceServer.secretHits [ "readiness failure", message ], Is.Empty)
        Assert.That(failure.GetType(), Is.EqualTo(typeof<Exception>))
        Assert.That(failure.InnerException, Is.InstanceOf<TimeoutException>())
        Assert.That(message, Does.StartWith("Grace-server HTTP readiness failed. Contained child capture, not Aspire ingestion"))

        // The wait records its own first timeout as the last error before its final one, so the 503 comes through nested.
        Assert.That(
            message,
            Does.Contain(
                $"Error: Timed out waiting for Grace.Server HTTP readiness. Last error: Timed out waiting for Grace.Server HTTP readiness. Last error: Status 503 ServiceUnavailable{Environment.NewLine}Env: "
            )
        )

        Assert.That(failure.InnerException.Message, Does.EndWith("Last error: Status 503 ServiceUnavailable"))

        Assert.That(message, Does.Contain($"Grace.Server resource logs:{Environment.NewLine}"))
        Assert.That(message, Does.Contain($"Latest Grace.Server log: {run.LogDirectory}"))
        Assert.That(message, Does.Contain("Aspire resource log snapshot: not collected"))
        Assert.That(message, Does.EndWith("Docker diagnostics: not collected; this test runs no containers."))
        Assert.That(ContainedGraceServer.count (ContainedGraceServer.expectedSummary run) message, Is.EqualTo(1))
        Assert.That(handler.Paths, Is.Not.Empty.And.All.EqualTo("/healthz"))

/// Synthetic helpers for the contained harness's own regressions: owned build trees with links in them, and small
/// owned scripts that outlive a deadline or leave a descendant holding the output pipe. Every script ends on its own
/// after a set time, so nothing it starts outlives the test even when the harness sends no signal. Everything lives
/// under one fresh owned root.
module ContainedHarnessHelpers =

    /// The bytes every synthetic outside asset holds; a copy or read of one would carry them.
    let outsideBytes = Encoding.ASCII.GetBytes("grace-1199 synthetic outside asset")

    /// Writes a synthetic file, creating its folder under the owned root first.
    let writeFile (root: string) (path: string) (bytes: byte array) =
        ContainedGraceServer.ensureUnlinkedDirectory root (Path.GetDirectoryName(path))
        |> ignore

        File.WriteAllBytes(path, bytes)
        path

    /// Writes a synthetic script from its lines.
    let private writeScript (root: string) (name: string) (newLine: string) (lines: string list) =
        writeFile root (ContainedGraceServer.under root name) (Encoding.ASCII.GetBytes(String.Join(newLine, lines)))

    /// The environment every synthetic helper process gets: OS paths and owned per-user folders only.
    let helperEnvironment (root: string) =
        let owned name = ContainedGraceServer.ensureUnlinkedDirectory root (ContainedGraceServer.under root name)

        if OperatingSystem.IsWindows() then
            let systemRoot = Environment.GetEnvironmentVariable("SystemRoot")

            [
                "SystemRoot", systemRoot
                "windir", systemRoot
                "PATH",
                String.Join(
                    Path.PathSeparator,
                    [
                        Path.Combine(systemRoot, "System32")
                        systemRoot
                    ]
                )
                "TEMP", owned "tmp"
                "TMP", owned "tmp"
                "APPDATA", owned "appdata"
                "LOCALAPPDATA", owned "localappdata"
                "USERPROFILE", owned "userprofile"
            ]
        else
            [
                "PATH", "/usr/bin:/bin"
                "HOME", owned "home"
                "TMPDIR", owned "tmp"
            ]

    /// Runs a synthetic helper within a short deadline and fails unless it exits with code 0.
    let runHelper (root: string) (fileName: string) (arguments: string list) =
        let outcome =
            (ContainedGraceServer.runBounded fileName arguments root (helperEnvironment root) (TimeSpan.FromSeconds(10.0)) (TimeSpan.FromSeconds(5.0)))
                .GetAwaiter()
                .GetResult()

        if outcome.ExitCode <> Some 0
           || not outcome.Residue.IsEmpty then
            invalidOp $"Helper '{Path.GetFileName(fileName)}' failed: exit {ContainedGraceServer.exitCodeText outcome}; {outcome.StdOut}{outcome.StdErr}"

    /// Finds pwsh.exe on the test host's PATH. A helper's own PATH holds only the Windows folders, so it needs the full path.
    let findPwsh () =
        Environment
            .GetEnvironmentVariable("PATH")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun folder -> Path.Combine(folder, "pwsh.exe"))
        |> Array.tryFind File.Exists
        |> Option.defaultWith (fun () -> invalidOp "pwsh.exe was not found on PATH. Install PowerShell 7 to run this test.")

    /// Creates a directory link under the owned root that points to another owned directory: a junction on Windows,
    /// which needs no privilege, and a symbolic link elsewhere.
    let createDirectoryLink (root: string) (link: string) (target: string) =
        ContainedGraceServer.under root (Path.GetRelativePath(root, link))
        |> ignore

        ContainedGraceServer.requireUnlinkedChain root target

        if OperatingSystem.IsWindows() then
            let script =
                writeScript
                    root
                    "junction.ps1"
                    "\r\n"
                    [
                        "New-Item -ItemType Junction -Path $args[0] -Target $args[1] -ErrorAction Stop | Out-Null"
                    ]

            runHelper
                root
                (findPwsh ())
                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-File"
                    script
                    link
                    target
                ]
        else
            Directory.CreateSymbolicLink(link, target)
            |> ignore

        if not (ContainedGraceServer.isLink link) then
            invalidOp $"'{link}' was not created as a link."

    /// Tries to create a file symbolic link under the owned root. Windows allows this only with a privilege these tests
    /// never grant, so there it may return the reason it could not.
    let tryCreateFileLink (root: string) (link: string) (target: string) =
        ContainedGraceServer.requireUnlinkedChain root target

        try
            File.CreateSymbolicLink(link, target) |> ignore
            Ok()
        with
        | :? UnauthorizedAccessException as ex -> Error ex.Message
        | :? IOException as ex when OperatingSystem.IsWindows() -> Error ex.Message

    /// Holds a file open with no sharing, so any read of it fails with a sharing error rather than returning bytes.
    let lockExclusively (path: string) = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)

    /// Writes the synthetic sleeper script. It writes one line, sleeps for the seconds its first argument names, and,
    /// when given a second argument, then writes that file to show it ended on its own.
    let writeSleeper (root: string) =
        if OperatingSystem.IsWindows() then
            writeScript
                root
                "sleeper.ps1"
                "\r\n"
                [
                    "[Console]::Out.WriteLine('synthetic helper is holding its output')"
                    "[Console]::Out.Flush()"
                    "[System.Threading.Thread]::Sleep([int]$args[0] * 1000)"
                    "if ($args.Count -gt 1) { [System.IO.File]::WriteAllText($args[1], 'ended on its own') }"
                ]
        else
            writeScript
                root
                "sleeper.sh"
                "\n"
                [
                    "echo 'synthetic helper is holding its output'"
                    "sleep \"$1\""
                    "if [ -n \"$2\" ]; then echo 'ended on its own' > \"$2\"; fi"
                    ""
                ]

    /// The command that runs the sleeper for some seconds, under the host's existing script policy, with the file it
    /// writes once it ends on its own.
    let sleeperCommand (sleeper: string) (seconds: int) (endedFile: string option) =
        let arguments =
            [
                sleeper
                string seconds
                yield! Option.toList endedFile
            ]

        if OperatingSystem.IsWindows() then
            findPwsh (),
            [
                "-NoProfile"
                "-NonInteractive"
                "-File"
                yield! arguments
            ]
        else
            "/bin/sh", arguments

    /// Writes the synthetic parent script and returns the command that runs it. The parent starts the sleeper in the
    /// background, sharing its own output, writes one line, and exits.
    let parentCommand (root: string) (sleeper: string) (seconds: int) (endedFile: string) =
        let sleeperFile, sleeperArguments = sleeperCommand sleeper seconds (Some endedFile)

        if OperatingSystem.IsWindows() then
            let quoteForPowerShell (value: string) = "'" + value.Replace("'", "''") + "'"

            let argumentLine =
                sleeperArguments
                |> List.map (fun argument -> $"\"{argument}\"")
                |> String.concat " "

            let parent =
                writeScript
                    root
                    "parent.ps1"
                    "\r\n"
                    [
                        $"Start-Process -NoNewWindow -FilePath {quoteForPowerShell sleeperFile} -ArgumentList {quoteForPowerShell argumentLine}"
                        "[Console]::Out.WriteLine('synthetic parent started its descendant and is exiting')"
                        "exit 0"
                    ]

            sleeperFile,
            [
                "-NoProfile"
                "-NonInteractive"
                "-File"
                parent
            ]
        else
            let quoted =
                sleeperFile :: sleeperArguments
                |> List.map (fun argument -> $"\"{argument}\"")
                |> String.concat " "

            let parent =
                writeScript
                    root
                    "parent.sh"
                    "\n"
                    [
                        $"{quoted} &"
                        "echo 'synthetic parent started its descendant and is exiting'"
                        "exit 0"
                        ""
                    ]

            "/bin/sh", [ parent ]

    /// Awaits a harness run under an independent watchdog, so even a harness that never returns cannot hold the test.
    /// The watchdog only fails the test; it signals nothing.
    let awaitWithWatchdog (run: Task<ContainedGraceServer.ChildOutcome>) =
        let watchdog = TimeSpan.FromSeconds(30.0)

        if run.Wait(watchdog) then
            Ok run.Result
        else
            Error $"The harness did not return within the {watchdog.TotalSeconds:n0}-second watchdog; nothing was signalled."

    /// Waits at most 30 seconds for a helper the harness left running to write its file, showing it ended on its own.
    let endedOnItsOwn (root: string) (endedFile: string) =
        let clock = Stopwatch.StartNew()

        while not (ContainedGraceServer.checkUnlinkedChain root endedFile)
              && clock.Elapsed < TimeSpan.FromSeconds(30.0) do
            Thread.Sleep(100)

        ContainedGraceServer.checkUnlinkedChain root endedFile

/// Regressions for the contained harness itself: it must never read or copy through a link in a build tree, and it
/// must return within its deadline plus cleanup budget, signal only the child it started through the reference the OS
/// gave it, and report anything still running or open instead of claiming a clean end. Each test builds its own
/// synthetic state under a fresh owned root.
[<TestFixture>]
[<NonParallelizable>]
type ContainedHarnessTests() =

    /// How long an overdue helper sleeps before it ends on its own, well past any run's deadline plus cleanup budget.
    let overdueSeconds = 12

    /// Runs a test body with a fresh owned root and removes the root afterward. A helper that ended on its own can hold
    /// its working directory for a moment after writing its last file, so removal is retried for up to ten seconds.
    let withOwnedRoot (body: string -> unit) =
        let root = ContainedGraceServer.createOwnedRoot ()

        try
            body root
        finally
            let clock = Stopwatch.StartNew()
            let mutable removed = false

            while not removed do
                try
                    ContainedGraceServer.removeRoot root
                    removed <- true
                with
                | :? IOException
                | :? UnauthorizedAccessException when clock.Elapsed < TimeSpan.FromSeconds(10.0) -> Thread.Sleep(200)

            Assert.That(Directory.Exists(root), Is.False, "The owned root was removed.")

    /// Calls a harness function that should refuse a link and returns its error, or the unexpected outcome.
    let refusal (call: unit -> 'T) =
        try
            call () |> ignore
            Error "The harness accepted the path."
        with
        | :? InvalidOperationException as ex -> Ok ex.Message
        | ex -> Error $"The harness failed with {ex.GetType().Name} instead of refusing the link: {ex.Message}"

    /// Runs an owned helper command through the production runner, this OS's launch plan and its preflight included,
    /// and awaits it under the watchdog.
    let runOwned (root: string) (fileName: string, arguments: string list) (deadline: TimeSpan) (cleanup: TimeSpan) =
        ContainedGraceServer.runBounded fileName arguments root (ContainedHarnessHelpers.helperEnvironment root) deadline cleanup
        |> ContainedHarnessHelpers.awaitWithWatchdog

    /// Verifies copying a build tree copies its ordinary nested assets and refuses an asset reached through a linked
    /// folder before reading it, so nothing outside the approved build tree is copied.
    [<Test>]
    member _.CopyRefusesAnAssetBehindALinkedFolderBeforeReadingIt() =
        withOwnedRoot (fun root ->
            let sourceAnchor = ContainedHarnessHelpers.writeFile root (ContainedGraceServer.under root (Path.Combine("src", ".keep"))) [||]
            let sourceAnchor = Path.GetDirectoryName(sourceAnchor)
            let buildOutput = ContainedGraceServer.under sourceAnchor (Path.Combine("bin", "out"))
            let file relative bytes = ContainedHarnessHelpers.writeFile root (ContainedGraceServer.under buildOutput relative) bytes

            let deps =
                """{"runtimeTarget":{"name":"Synthetic"},"targets":{"Synthetic":{"Synthetic.Normal/1.0.0":{"runtime":{"lib/net11.0/Synthetic.Normal.dll":{}},"resources":{"lib/net11.0/de/Synthetic.resources.dll":{"locale":"de"}},"runtimeTargets":{"nested/real/Synthetic.Nested.dll":{"rid":"any","assetType":"runtime"}}},"Synthetic.Redirected/1.0.0":{"runtimeTargets":{"runtimes/win/lib/Synthetic.Redirected.dll":{"rid":"win","assetType":"runtime"}}}}}}"""

            let normalAssets =
                [
                    "Grace.Server.deps.json", Encoding.ASCII.GetBytes(deps)
                    "Grace.Server.runtimeconfig.json", Encoding.ASCII.GetBytes("{}")
                    "Synthetic.Normal.dll", Encoding.ASCII.GetBytes("normal")
                    Path.Combine("de", "Synthetic.resources.dll"), Encoding.ASCII.GetBytes("resources")
                    Path.Combine("nested", "real", "Synthetic.Nested.dll"), Encoding.ASCII.GetBytes("nested")
                ]

            for relative, bytes in normalAssets do
                file relative bytes |> ignore

            let outsideAsset =
                ContainedHarnessHelpers.writeFile
                    root
                    (ContainedGraceServer.under root (Path.Combine("outside", "runtimes", "win", "lib", "Synthetic.Redirected.dll")))
                    ContainedHarnessHelpers.outsideBytes

            let link = ContainedGraceServer.under buildOutput "runtimes"
            ContainedHarnessHelpers.createDirectoryLink root link (ContainedGraceServer.under root (Path.Combine("outside", "runtimes")))
            let destinationAnchor = ContainedGraceServer.ensureUnlinkedDirectory root (ContainedGraceServer.under root "dest")
            let appDirectory = ContainedGraceServer.under destinationAnchor "app"

            try
                let result =
                    use _ = ContainedHarnessHelpers.lockExclusively outsideAsset
                    refusal (fun () -> ContainedGraceServer.copyApp sourceAnchor buildOutput destinationAnchor appDirectory)

                match result with
                | Error problem -> Assert.Fail(problem)
                | Ok message -> Assert.That(message, Does.Contain($"'{link}' is a link"))

                for relative, bytes in normalAssets do
                    let copied = ContainedGraceServer.under appDirectory relative
                    ContainedGraceServer.requireUnlinkedChain destinationAnchor copied
                    Assert.That(File.ReadAllBytes(copied), Is.EqualTo(bytes), $"The ordinary asset '{relative}' was copied.")

                let destinationFiles = ContainedGraceServer.listOwnedFiles destinationAnchor None
                Assert.That(destinationFiles.Length, Is.EqualTo(normalAssets.Length), "Only the ordinary assets were copied.")

                for path in destinationFiles do
                    Assert.That(File.ReadAllBytes(path), Is.Not.EqualTo(ContainedHarnessHelpers.outsideBytes))
            finally
                ContainedGraceServer.removeLink root link)

    /// Verifies listing and copying refuse a dependency manifest reached through a linked build folder, and a manifest
    /// that is itself a link where this platform lets an unprivileged test create one, before reading it.
    [<Test>]
    member _.ListingRefusesALinkedManifestBeforeReadingIt() =
        withOwnedRoot (fun root ->
            let sourceAnchor =
                Path.GetDirectoryName(ContainedHarnessHelpers.writeFile root (ContainedGraceServer.under root (Path.Combine("src", ".keep"))) [||])

            let outsideManifest =
                ContainedHarnessHelpers.writeFile
                    root
                    (ContainedGraceServer.under root (Path.Combine("outside", "out", "Grace.Server.deps.json")))
                    ContainedHarnessHelpers.outsideBytes

            let linkedOutput = ContainedGraceServer.under sourceAnchor (Path.Combine("bin", "linked"))

            ContainedGraceServer.ensureUnlinkedDirectory root (Path.GetDirectoryName(linkedOutput))
            |> ignore

            ContainedHarnessHelpers.createDirectoryLink root linkedOutput (Path.GetDirectoryName(outsideManifest))

            let fileLinkOutput = ContainedGraceServer.ensureUnlinkedDirectory root (ContainedGraceServer.under sourceAnchor (Path.Combine("bin", "filelink")))
            let fileLink = ContainedGraceServer.under fileLinkOutput "Grace.Server.deps.json"
            let fileLinkCreated = ContainedHarnessHelpers.tryCreateFileLink root fileLink outsideManifest
            let destinationAnchor = ContainedGraceServer.ensureUnlinkedDirectory root (ContainedGraceServer.under root "dest")

            try
                use _ = ContainedHarnessHelpers.lockExclusively outsideManifest

                match refusal (fun () -> ContainedGraceServer.listAppAssets sourceAnchor linkedOutput) with
                | Error problem -> Assert.Fail(problem)
                | Ok message -> Assert.That(message, Does.Contain($"'{linkedOutput}' is a link"))

                match
                    refusal (fun () ->
                        ContainedGraceServer.copyApp sourceAnchor linkedOutput destinationAnchor (ContainedGraceServer.under destinationAnchor "app"))
                    with
                | Error problem -> Assert.Fail(problem)
                | Ok message -> Assert.That(message, Does.Contain($"'{linkedOutput}' is a link"))

                match fileLinkCreated with
                | Ok () ->
                    match refusal (fun () -> ContainedGraceServer.listAppAssets sourceAnchor fileLinkOutput) with
                    | Error problem -> Assert.Fail(problem)
                    | Ok message -> Assert.That(message, Does.Contain($"'{fileLink}' is a link"))

                    TestContext.Out.WriteLine("A manifest that is itself a symbolic link was refused before it was read.")
                | Error reason ->
                    TestContext.Out.WriteLine(
                        $"This host does not let an unprivileged test create a file symbolic link ({reason}); the manifest link is covered through the linked build folder."
                    )

                Assert.That(ContainedGraceServer.listOwnedFiles destinationAnchor None, Is.Empty, "Nothing was copied.")
            finally
                ContainedGraceServer.removeLink root linkedOutput

                if fileLinkCreated = Ok() then ContainedGraceServer.removeLink root fileLink)

    /// Verifies each OS's launch plan ends an overdue child only through a reference the OS gave for that child: on
    /// Windows the runner ends it through its launch handle, on Linux the runner never signals and timeout(1) ends its
    /// own child at the rounded-up deadline, and elsewhere nothing starts. Pure; no process starts.
    [<Test>]
    member _.LaunchPlansEndAnOverdueChildOnlyThroughItsOwnReference() =
        let deadline = TimeSpan.FromSeconds(6.5)
        let arguments = [ "app.dll"; "an argument" ]

        let planFor platform fileName =
            match ContainedGraceServer.launchPlan platform fileName arguments deadline with
            | Ok plan -> Some plan
            | Error _ -> None

        Assert.That(
            planFor ContainedGraceServer.Windows "host.exe",
            Is.EqualTo(Some({ FileName = "host.exe"; Arguments = arguments; EndsChildAtDeadline = true }: ContainedGraceServer.LaunchPlan)),
            "Windows starts the command itself and ends it through its launch handle."
        )

        Assert.That(
            planFor (ContainedGraceServer.Linux "/usr/bin/gnutimeout") "/usr/share/dotnet/dotnet",
            Is.EqualTo(
                Some(
                    {
                        FileName = "/usr/bin/gnutimeout"
                        Arguments =
                            [
                                "-s"
                                "KILL"
                                "7s"
                                "/usr/share/dotnet/dotnet"
                                "app.dll"
                                "an argument"
                            ]
                        EndsChildAtDeadline = false
                    }: ContainedGraceServer.LaunchPlan
                )
            ),
            "Linux starts the command under timeout and never signals it."
        )

        match ContainedGraceServer.launchPlan (ContainedGraceServer.Other "Darwin 25.0.0") "host" arguments deadline with
        | Ok plan -> Assert.Fail($"Another OS got a launch plan: {plan}")
        | Error reason -> Assert.That(reason, Does.Contain("not on Darwin 25.0.0; it started nothing"))

    /// Verifies the harness finds GNU timeout(1) on Linux only at a fixed path its dpkg package lists: gnutimeout from
    /// gnu-coreutils, as on Ubuntu 26.04 where /usr/bin/timeout belongs to another package, or /usr/bin/timeout from
    /// coreutils, as on Ubuntu 24.04. A candidate that is missing, a directory, or a link, or that its package's file
    /// list doesn't name exactly, or whose list is missing or a link, is refused with its reason, and nothing starts.
    /// Each case is a synthetic system root under the owned root; no process starts.
    [<Test>]
    member _.LinuxRunsFindGnuTimeoutOnlyWhereItsPackageListsIt() =
        withOwnedRoot (fun root ->
            // Lays out one synthetic system root: each entry is a path below it and the file's lines.
            let systemRoot (name: string) (files: (string * string list) list) =
                let caseRoot = ContainedGraceServer.ensureUnlinkedDirectory root (ContainedGraceServer.under root name)

                for path, lines in files do
                    ContainedHarnessHelpers.writeFile root (ContainedGraceServer.under caseRoot path) (Encoding.UTF8.GetBytes(String.Join("\n", lines) + "\n"))
                    |> ignore

                caseRoot

            let binary = [ "synthetic binary" ]
            let gnuList = "var/lib/dpkg/info/gnu-coreutils.list"
            let coreutilsList = "var/lib/dpkg/info/coreutils.list"
            let uutilsList = "var/lib/dpkg/info/coreutils-from-uutils.list"
            let listing (paths: string list) = [ "/."; "/usr"; "/usr/bin" ] @ paths

            let found (caseRoot: string) (path: string) = Ok(Path.Combine(caseRoot, path))

            let cases =
                [
                    "noble",
                    [
                        "usr/bin/timeout", binary
                        coreutilsList, listing [ "/usr/bin/timeout" ]
                    ],
                    (fun caseRoot -> found caseRoot "usr/bin/timeout")
                    "resolute",
                    [
                        "usr/bin/gnutimeout", binary
                        gnuList, listing [ "/usr/bin/gnutimeout" ]
                        "usr/bin/timeout", binary
                        uutilsList, listing [ "/usr/bin/timeout" ]
                    ],
                    (fun caseRoot -> found caseRoot "usr/bin/gnutimeout")
                    "resolute-without-timeout",
                    [
                        "usr/bin/gnutimeout", binary
                        gnuList, listing [ "/usr/bin/gnutimeout" ]
                    ],
                    (fun caseRoot -> found caseRoot "usr/bin/gnutimeout")
                    "other-implementation-only",
                    [
                        "usr/bin/timeout", binary
                        uutilsList, listing [ "/usr/bin/timeout" ]
                    ],
                    (fun _ -> Error "/usr/bin/gnutimeout is missing; /usr/bin/timeout has no usable coreutils file list: it is missing")
                    "unlisted",
                    [
                        "usr/bin/gnutimeout", binary
                        gnuList,
                        listing [ "/usr/bin/gnutimeout.old"
                                  "/usr/bin/gnutimeout/" ]
                        "usr/bin/timeout", binary
                        coreutilsList,
                        listing [ "/bin/timeout"
                                  " /usr/bin/timeout" ]
                    ],
                    (fun _ -> Error "/usr/bin/gnutimeout is not listed by gnu-coreutils; /usr/bin/timeout is not listed by coreutils")
                    "no-list",
                    [ "usr/bin/gnutimeout", binary ],
                    (fun _ -> Error "/usr/bin/gnutimeout has no usable gnu-coreutils file list: it is missing; /usr/bin/timeout is missing")
                    "directories",
                    [
                        "usr/bin/gnutimeout/.keep", []
                        gnuList, listing [ "/usr/bin/gnutimeout" ]
                        "usr/bin/timeout", binary
                        $"{coreutilsList}/.keep", []
                    ],
                    (fun _ -> Error "/usr/bin/gnutimeout is a directory; /usr/bin/timeout has no usable coreutils file list: it is a directory")
                    "empty", [], (fun _ -> Error "/usr/bin/gnutimeout is missing; /usr/bin/timeout is missing")
                ]

            let refusal (reasons: string) =
                $"The contained harness bounds Linux children with GNU timeout, and found none it trusts ({reasons}); it started nothing."

            for name, files, expected in cases do
                let caseRoot = systemRoot name files

                let expected =
                    match expected caseRoot with
                    | Ok path -> Ok path
                    | Error reasons -> Error(refusal reasons)

                Assert.That(ContainedGraceServer.resolveGnuTimeout caseRoot, Is.EqualTo(expected), $"Case {name}.")

            // Links, where this host lets an unprivileged test create a file symbolic link: a listed candidate that is a
            // link, and a candidate whose package list is a link, are each refused.
            let linkRoot =
                systemRoot
                    "links"
                    [
                        "real/gnutimeout", binary
                        "real/coreutils.list", listing [ "/usr/bin/timeout" ]
                        gnuList, listing [ "/usr/bin/gnutimeout" ]
                        "usr/bin/timeout", binary
                    ]

            let gnuLink = ContainedGraceServer.under linkRoot "usr/bin/gnutimeout"
            let listLink = ContainedGraceServer.under linkRoot coreutilsList

            let created =
                [
                    gnuLink, ContainedHarnessHelpers.tryCreateFileLink root gnuLink (ContainedGraceServer.under linkRoot "real/gnutimeout")
                    listLink, ContainedHarnessHelpers.tryCreateFileLink root listLink (ContainedGraceServer.under linkRoot "real/coreutils.list")
                ]

            try
                match created |> List.map snd with
                | [ Ok (); Ok () ] ->
                    Assert.That(
                        ContainedGraceServer.resolveGnuTimeout linkRoot,
                        Is.EqualTo(
                            (Error(refusal "/usr/bin/gnutimeout is a link; /usr/bin/timeout has no usable coreutils file list: it is a link"): Result<string, string>)
                        ),
                        "Case links."
                    )

                    TestContext.Out.WriteLine("A candidate that is a link, and a package list that is a link, were refused.")
                | results ->
                    let reason =
                        results
                        |> List.tryPick (function
                            | Error reason -> Some reason
                            | Ok () -> None)

                    TestContext.Out.WriteLine(
                        $"This host does not let an unprivileged test create a file symbolic link ({reason}); the link cases run where it does, as on Linux CI."
                    )
            finally
                for link, result in created do
                    if result = Ok() then ContainedGraceServer.removeLink root link)

    /// Verifies the runner's deadline fields come from when it saw each finish on its own clock, not from which timer
    /// woke first: only a finish seen strictly before the deadline counts as before it, so an end forced at the deadline
    /// always counts as reaching it. Pure; no process starts.
    [<Test>]
    member _.OnlyAFinishSeenBeforeTheDeadlineCountsAsBeforeIt() =
        let deadline = TimeSpan.FromSeconds(6.0)

        let cases =
            [
                None, true
                Some(deadline - TimeSpan.FromTicks(1L)), false
                Some deadline, true
                Some(deadline + TimeSpan.FromMilliseconds(1.0)), true
            ]

        for seenAt, expected in cases do
            Assert.That(ContainedGraceServer.reachedDeadline deadline seenAt, Is.EqualTo(expected), $"Seen at {seenAt}.")

    /// Verifies a child that outlives its deadline is ended through the production runner and this OS's plan, and the
    /// run returns within its deadline plus cleanup budget with the child's forced exit seen and both streams read. The
    /// helper would sleep past the whole budget, and the exit code shows which end it got: Windows ends it through its
    /// launch handle with TerminateProcess's -1. On Linux the runner sends nothing, and only GNU timeout's KILL gives
    /// 137; a natural exit gives 0 and timeout's default TERM gives 124.
    [<Test>]
    member _.RunnerEndsAChildThatOutlivesItsDeadline() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let deadline = TimeSpan.FromSeconds(6.0)
            let cleanup = TimeSpan.FromSeconds(10.0)
            let pastTheBudget = int (deadline + cleanup).TotalSeconds + 4
            let forcedExitCode = if OperatingSystem.IsWindows() then -1 else 137

            match runOwned root (ContainedHarnessHelpers.sleeperCommand sleeper pastTheBudget None) deadline cleanup with
            | Error problem -> Assert.Fail(problem)
            | Ok outcome ->
                TestContext.Out.WriteLine($"Outlived-deadline run: {outcome}")
                Assert.That(outcome.ExitCode, Is.EqualTo(Some forcedExitCode), "The child got this OS's forced end.")
                Assert.That(outcome.DeadlineReached, Is.True)
                Assert.That(outcome.ExitedBeforeDeadline, Is.False)
                Assert.That(outcome.RunnerSignalledChild, Is.EqualTo(OperatingSystem.IsWindows()), "Only Windows signals, through the launch handle.")
                Assert.That(outcome.Exited, Is.True, "The child's own exit was seen.")
                Assert.That(outcome.StreamsComplete, Is.True)
                Assert.That(outcome.Residue, Is.Empty)
                Assert.That(outcome.StdOut, Does.Contain("synthetic helper is holding its output"))
                Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup)))

    /// Verifies a child the plan does not let the runner end is never signalled: when it outlives its deadline, the run
    /// reports it and both open streams as residue, returns within its deadline plus cleanup budget, and the child later
    /// ends on its own.
    [<Test>]
    member _.RunnerReportsAnOverdueChildItMayNotEndWithoutSignallingIt() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let endedFile = ContainedGraceServer.under root "child-ended.txt"
            let fileName, arguments = ContainedHarnessHelpers.sleeperCommand sleeper overdueSeconds (Some endedFile)
            let deadline = TimeSpan.FromSeconds(3.0)
            let cleanup = TimeSpan.FromSeconds(2.0)

            let plan: ContainedGraceServer.LaunchPlan = { FileName = fileName; Arguments = arguments; EndsChildAtDeadline = false }

            // A raw plan on purpose: this fixture drives the runner's report-only path directly, on every OS.
            match ContainedGraceServer.runPlanned plan root (ContainedHarnessHelpers.helperEnvironment root) deadline cleanup
                  |> ContainedHarnessHelpers.awaitWithWatchdog
                with
            | Error problem -> Assert.Fail(problem)
            | Ok outcome ->
                TestContext.Out.WriteLine($"Unended-child run: {outcome}")
                Assert.That(outcome.DeadlineReached, Is.True)
                Assert.That(outcome.RunnerSignalledChild, Is.False, "The runner sent no signal.")
                Assert.That(outcome.Exited, Is.False, "The run claims no exit it did not see.")
                Assert.That(outcome.ExitCode, Is.EqualTo(None))
                Assert.That(outcome.StreamsComplete, Is.False)

                Assert.That(
                    outcome.Residue,
                    Is.EqualTo(
                        [
                            $"Child {outcome.ChildId} is still running."
                            "stdout is still open."
                            "stderr is still open."
                        ]
                    )
                )

                Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup + TimeSpan.FromSeconds(2.0)))

            Assert.That(ContainedHarnessHelpers.endedOnItsOwn root endedFile, Is.True, "The child ended on its own."))

    /// Verifies that when a child exits but a descendant it started keeps the inherited output pipe open, the run
    /// signals nothing, reports both open streams as residue rather than a clean end, and returns within its deadline
    /// plus cleanup budget, and the descendant later ends on its own.
    [<Test>]
    member _.RunnerReportsADescendantHoldingTheInheritedPipeWithoutSignallingIt() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let endedFile = ContainedGraceServer.under root "descendant-ended.txt"
            let deadline = TimeSpan.FromSeconds(3.0)
            let cleanup = TimeSpan.FromSeconds(2.0)

            match runOwned root (ContainedHarnessHelpers.parentCommand root sleeper overdueSeconds endedFile) deadline cleanup with
            | Error problem -> Assert.Fail(problem)
            | Ok outcome ->
                TestContext.Out.WriteLine($"Inherited-pipe run: {outcome}")
                Assert.That(outcome.ExitedBeforeDeadline, Is.True, "The parent exited on its own.")
                Assert.That(outcome.ExitCode, Is.EqualTo(Some 0))
                Assert.That(outcome.DeadlineReached, Is.True, "The descendant held the output pipe past the deadline.")
                Assert.That(outcome.RunnerSignalledChild, Is.False, "The runner sent no signal.")
                Assert.That(outcome.StreamsComplete, Is.False)

                Assert.That(
                    outcome.Residue,
                    Is.EqualTo(
                        [
                            "stdout is still open."
                            "stderr is still open."
                        ]
                    ),
                    "The open streams are reported, not a clean end."
                )

                Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup + TimeSpan.FromSeconds(2.0)))

            Assert.That(ContainedHarnessHelpers.endedOnItsOwn root endedFile, Is.True, "The descendant ended on its own."))
