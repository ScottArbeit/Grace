namespace Grace.Server.TestDiagnostics

open Grace.Server
open Grace.Server.Tests
open Grace.Shared
open Microsoft.Extensions.Configuration.UserSecrets
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.ComponentModel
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

    /// How long a contained startup may run before the harness ends it.
    let startupDeadline = TimeSpan.FromSeconds(40.0)

    /// How long the harness may spend ending a child, its recorded descendants, and its output streams after a
    /// deadline. With startupDeadline, a contained startup returns within 50 seconds.
    let cleanupBudget = TimeSpan.FromSeconds(10.0)

    /// Which Grace.Server startup a run reproduces.
    type Shape =
        /// A developer's DebugLocal run, with the Service Bus namespace set.
        | DebugLocal
        /// The hosted test run's Grace.Server, which reads the Service Bus namespace from its connection string.
        | Hosted

    /// What one bounded child process run produced.
    type ChildOutcome =
        {
            ChildId: int
            /// The child's start token in the form its recorder writes, read through the child's own Process.
            ChildStartToken: string
            ExitCode: int option
            /// The child had not exited, or its output streams had not ended, by the deadline.
            DeadlineReached: bool
            /// The child itself exited before the deadline.
            ExitedBeforeDeadline: bool
            Exited: bool
            StdOut: string
            StdErr: string
            /// Both output streams were read to their end.
            StreamsComplete: bool
            /// Recorded descendants the harness ended after checking their start tokens, each confirmed exited.
            TerminatedDescendants: int list
            /// Anything the harness could not confirm ended: a process, or an output stream still open.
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

    /// Reads a Linux process's start tick, field 22 of /proc/<id>/stat, which is what the Linux recorder writes.
    let private linuxStartTick (processId: int) =
        let stat = File.ReadAllText($"/proc/{processId}/stat")

        (stat
            .Substring(stat.LastIndexOf(')') + 2)
            .Split(' '))[19]

    /// One process the harness opened once by its ID and holds as that same OS process until it is released. Its start
    /// token is read, its end requested, and its exit observed through this one identity, so a process that later
    /// takes over the ID is never read, ended, or waited on in its place.
    type OwnedProcess =
        inherit IDisposable

        /// The process ID the identity was opened from.
        abstract ProcessId: int

        /// The held process's start token in the form its recorder writes, or None once it has exited.
        abstract StartToken: unit -> string option

        /// Asks the held process to end. Only WaitForExit confirms that it did.
        abstract RequestEnd: unit -> unit

        /// Waits at most the given time for the held process to exit, and says whether it did.
        abstract WaitForExit: TimeSpan -> bool

    /// A Windows process held by the native handle its Process object opened when it was looked up. Once the handle is
    /// cached, .NET runs HasExited, StartTime, Kill and WaitForExit against it instead of opening the ID again, and
    /// Windows doesn't reuse a process ID while a handle to that process is open.
    type private WindowsOwnedProcess(held: Process) =
        interface OwnedProcess with
            member _.ProcessId = held.Id

            member _.StartToken() = if held.HasExited then None else Some(string (held.StartTime.ToFileTimeUtc()))

            member _.RequestEnd() = held.Kill()
            member _.WaitForExit(timeout) = held.WaitForExit(timeout)
            member _.Dispose() = held.Dispose()

    /// The Linux calls that hold a process by pidfd: pidfd_open(2) and pidfd_send_signal(2) through syscall(2), poll(2)
    /// to observe the exit, and close(2). .NET's own Process API on Linux addresses a process by its ID only.
    module private PidFd =

        /// struct pollfd.
        [<Struct; StructLayout(LayoutKind.Sequential)>]
        type PollFd = { Fd: int; Events: int16; Revents: int16 }

        [<DllImport("libc.so.6", EntryPoint = "syscall", SetLastError = true)>]
        extern int64 syscall(int64 number, int64 first, int64 second, int64 third, int64 fourth)

        [<DllImport("libc.so.6", EntryPoint = "poll", SetLastError = true)>]
        extern int poll([<In; Out>] PollFd [] fds, unativeint count, int timeout)

        [<DllImport("libc.so.6", EntryPoint = "close", SetLastError = true)>]
        extern int close(int fd)

        /// System call numbers, the same on every Linux architecture since these calls were added.
        let pidfdOpen = 434L
        let pidfdSendSignal = 424L
        let noSuchProcess = 3
        let interrupted = 4
        let killSignal = 9L
        let readable = 0x1s
        let hungUp = 0x10s

        /// Waits at most the given time for the process behind a pidfd to exit, and says whether it did. A pidfd
        /// becomes readable when its process exits.
        let waitForExit (fd: int) (timeout: TimeSpan) =
            let clock = Stopwatch.StartNew()
            let mutable exited = None

            while exited.IsNone do
                let remaining = Math.Max(0.0, (timeout - clock.Elapsed).TotalMilliseconds)

                let fds =
                    [|
                        { Fd = fd; Events = readable; Revents = 0s }
                    |]

                let ready = poll (fds, unativeint 1, int remaining)

                if ready > 0 then
                    if fds[0].Revents &&& (readable ||| hungUp) <> 0s then
                        exited <- Some true
                    else
                        invalidOp $"poll on pidfd {fd} returned events {fds[0].Revents}."
                elif ready = 0 then
                    exited <- Some false
                else
                    let error = Marshal.GetLastPInvokeError()

                    if error <> interrupted then
                        raise (Win32Exception(error, $"poll on pidfd {fd} failed."))

            exited.Value

    /// A Linux process held by a pidfd, which keeps naming the process it was opened for even after that process
    /// exits and its ID passes to another.
    type private LinuxOwnedProcess(processId: int, fd: int) =
        let mutable released = false

        interface OwnedProcess with
            member _.ProcessId = processId

            member _.StartToken() =
                if PidFd.waitForExit fd TimeSpan.Zero then
                    None
                else
                    let token =
                        try
                            Some(linuxStartTick processId)
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException -> None

                    // /proc names whichever process has the ID now. That was the held process only if it is still
                    // running after the read, since no other process can take its ID while it runs.
                    if PidFd.waitForExit fd TimeSpan.Zero then None else token

            member _.RequestEnd() =
                if PidFd.syscall (PidFd.pidfdSendSignal, int64 fd, PidFd.killSignal, 0L, 0L) < 0L then
                    let error = Marshal.GetLastPInvokeError()

                    if error <> PidFd.noSuchProcess then
                        raise (Win32Exception(error, $"pidfd_send_signal for process {processId} failed."))

            member _.WaitForExit(timeout) = PidFd.waitForExit fd timeout

            member _.Dispose() =
                if not released then
                    released <- true
                    PidFd.close fd |> ignore

    /// Opens the process with this ID as one held identity: a native process handle on Windows, a pidfd on Linux. It
    /// returns None when no process has the ID, or when Windows won't open it for this user, so it isn't one these
    /// tests started. Other OSes have no such identity here, so this refuses rather than fall back to the bare ID.
    let openOwnedProcess (processId: int) : OwnedProcess option =
        if OperatingSystem.IsWindows() then
            let found =
                try
                    Some(Process.GetProcessById(processId))
                with
                | :? ArgumentException -> None

            match found with
            | None -> None
            | Some held ->
                try
                    // Opens and caches the native handle. Every later call on held uses it, not the ID.
                    held.SafeHandle |> ignore
                    Some(new WindowsOwnedProcess(held) :> OwnedProcess)
                with
                | :? InvalidOperationException
                | :? Win32Exception ->
                    held.Dispose()
                    None
        elif OperatingSystem.IsLinux() then
            let fd = PidFd.syscall (PidFd.pidfdOpen, int64 processId, 0L, 0L, 0L)

            if fd >= 0L then
                Some(new LinuxOwnedProcess(processId, int fd) :> OwnedProcess)
            else
                let error = Marshal.GetLastPInvokeError()

                if error = PidFd.noSuchProcess then
                    None
                else
                    raise (Win32Exception(error, $"pidfd_open for process {processId} failed."))
        else
            invalidOp "The contained harness can hold a process identity only on Windows and Linux."

    /// Reads a running process's start token through a held identity, or None once it has exited or can't be opened.
    /// It reads only; it never ends anything.
    let startTokenOf (processId: int) =
        try
            match openOwnedProcess processId with
            | Some opened ->
                use held = opened
                held.StartToken()
            | None -> None
        with
        | :? InvalidOperationException
        | :? IOException
        | :? Win32Exception -> None

    /// Reads the start token of a child this harness started, through the child's own Process: its creation time on
    /// Windows, its /proc start tick on Linux.
    let private childStartTokenOf (child: Process) =
        try
            if OperatingSystem.IsWindows() then string (child.StartTime.ToFileTimeUtc())
            elif OperatingSystem.IsLinux() then linuxStartTick child.Id
            else String.Empty
        with
        | :? InvalidOperationException
        | :? IOException
        | :? Win32Exception -> String.Empty

    /// Reads process records a helper wrote as "<process ID> <start token>", checking each record's path from the
    /// owned root first.
    let readRecordedProcesses (root: string) (paths: string list) () =
        [
            for path in paths do
                if checkUnlinkedChain root path then
                    match File.ReadAllText(path).Trim().Split(' ') with
                    | [| processId; token |] ->
                        match Int32.TryParse(processId) with
                        | true, value -> yield value, token
                        | _ -> ()
                    | _ -> ()
        ]

    /// Ends a child this harness started that is still running. On Windows .NET also ends the descendants it finds by
    /// parent process and start time, each through a handle it holds; on Linux .NET would find and signal them by ID
    /// alone, so only the child is ended there. Whether the child exited is checked afterward, with everything else.
    let private endChild (child: Process) (timeLeft: unit -> TimeSpan) (residue: ResizeArray<string>) =
        try
            if not child.HasExited then
                child.Kill(entireProcessTree = OperatingSystem.IsWindows())
                child.WaitForExit(timeLeft ()) |> ignore
        with
        | ex -> residue.Add($"Could not end child {child.Id}: {ex.Message}")

    /// Ends each recorded process whose start token still matches its record. Each is opened once, and its token check,
    /// end request and exit wait all go through that one held identity, which is then released. A process counts as
    /// ended only once its exit is confirmed within the time left; anything else becomes residue. The runner and the
    /// test watchdog both end recorded processes through this.
    let endRecordedProcesses
        (openOwned: int -> OwnedProcess option)
        (recorded: (int * string) list)
        (timeLeft: unit -> TimeSpan)
        (residue: ResizeArray<string>)
        =
        let terminated = ResizeArray<int>()

        for processId, token in recorded do
            try
                match openOwned processId with
                | None -> ()
                | Some opened ->
                    use held = opened

                    if held.StartToken() = Some token then
                        let requestError =
                            try
                                held.RequestEnd()
                                String.Empty
                            with
                            | ex -> $": {ex.Message}"

                        if held.WaitForExit(timeLeft ()) then
                            terminated.Add(processId)
                        else
                            residue.Add($"Recorded descendant {processId} did not exit after the end request{requestError}.")
            with
            | ex -> residue.Add($"Could not end recorded descendant {processId}: {ex.Message}")

        List.ofSeq terminated

    /// Lists the child if it is still running and each output stream still open, then releases this process's ends of
    /// any open stream so a pending read ends on its own instead of holding the caller.
    let private collectResidue (child: Process) (stdOutTask: Task<string>) (stdErrTask: Task<string>) (residue: ResizeArray<string>) =
        if not child.HasExited then residue.Add($"Child {child.Id} is still running.")

        if not stdOutTask.IsCompleted then
            residue.Add("stdout is still open.")

            try
                child.StandardOutput.Dispose()
            with
            | _ -> ()

        if not stdErrTask.IsCompleted then
            residue.Add("stderr is still open.")

            try
                child.StandardError.Dispose()
            with
            | _ -> ()

    /// Runs a child process to its end, reading stdout and stderr together, within a deadline plus a cleanup budget.
    /// The run ends normally once the child has exited and both streams have ended. At the deadline it ends the child.
    /// Either way, it then ends every descendant the child recorded through readOwnedDescendants whose start token
    /// still matches, through identities from openOwned, and waits at most the rest of the cleanup budget for the
    /// streams. Whatever it can't confirm ended or closed is returned as residue, whichever wait finished first; it
    /// never waits past deadline plus cleanup budget.
    let runBoundedWith
        (openOwned: int -> OwnedProcess option)
        (startInfo: ProcessStartInfo)
        (deadline: TimeSpan)
        (cleanup: TimeSpan)
        (readOwnedDescendants: unit -> (int * string) list)
        =
        task {
            let stopwatch = Stopwatch.StartNew()
            use child = new Process(StartInfo = startInfo)

            if not (child.Start()) then invalidOp $"'{startInfo.FileName}' did not start."

            let childId = child.Id
            let childStartToken = childStartTokenOf child

            if startInfo.RedirectStandardInput then child.StandardInput.Close()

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

            let! first = Task.WhenAny(finished, Task.Delay(deadline))
            let deadlineReached = not (Object.ReferenceEquals(first, finished))
            let exitedBeforeDeadline = exitTask.IsCompleted
            let residue = ResizeArray<string>()
            let cleanupClock = Stopwatch.StartNew()
            let timeLeft () = max TimeSpan.Zero (cleanup - cleanupClock.Elapsed)

            let recorded =
                try
                    readOwnedDescendants ()
                with
                | ex ->
                    residue.Add($"Could not read the recorded descendants: {ex.Message}")
                    []

            if deadlineReached then endChild child timeLeft residue

            let terminated = endRecordedProcesses openOwned recorded timeLeft residue

            if not finished.IsCompleted then
                do! (Task.WhenAny(finished, Task.Delay(timeLeft ())) :> Task)

            // Checked whichever wait finished first: a stream that closed doesn't show that a process exited.
            collectResidue child stdOutTask stdErrTask residue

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
                    ChildStartToken = childStartToken
                    ExitCode = if child.HasExited then Some child.ExitCode else None
                    DeadlineReached = deadlineReached
                    ExitedBeforeDeadline = exitedBeforeDeadline
                    Exited = child.HasExited
                    StdOut = read stdOutTask
                    StdErr = read stdErrTask
                    StreamsComplete =
                        stdOutTask.IsCompletedSuccessfully
                        && stdErrTask.IsCompletedSuccessfully
                    TerminatedDescendants = terminated
                    Residue = List.ofSeq residue
                    Elapsed = stopwatch.Elapsed
                }
        }

    /// Runs a child with runBoundedWith, holding recorded descendants through openOwnedProcess.
    let runBounded (startInfo: ProcessStartInfo) (deadline: TimeSpan) (cleanup: TimeSpan) (readOwnedDescendants: unit -> (int * string) list) =
        runBoundedWith openOwnedProcess startInfo deadline cleanup readOwnedDescendants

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

                let graceEnvironment =
                    [
                        Constants.EnvironmentVariables.DebugEnvironment, "Local"
                        Constants.EnvironmentVariables.GraceLogDirectory, logDirectory
                        Constants.EnvironmentVariables.GraceListenAddressFile, listenAddressFile
                        Constants.EnvironmentVariables.OrleansClusterId, "grace-1199-contained"
                        Constants.EnvironmentVariables.OrleansServiceId, "grace-1199-contained"
                        Constants.EnvironmentVariables.GracePubSubSystem, "AzureServiceBus"
                        Constants.EnvironmentVariables.AzureServiceBusConnectionString,
                        $"Endpoint=sb://{loopback}/;SharedAccessKeyName={marker}NAME;SharedAccessKey={marker}KEY"
                        Constants.EnvironmentVariables.AzureServiceBusTopic, topic
                        Constants.EnvironmentVariables.AzureServiceBusSubscription, subscription
                        Constants.EnvironmentVariables.AzureStorageConnectionString,
                        $"DefaultEndpointsProtocol=http;AccountName=gracesynthetic1199;AccountKey={marker}STORAGEKEY000;BlobEndpoint=http://{loopback}/gracesynthetic1199;QueueEndpoint=http://{loopback}/gracesynthetic1199;TableEndpoint=http://{loopback}/gracesynthetic1199;"
                        Constants.EnvironmentVariables.AzureCosmosDBConnectionString, $"AccountEndpoint=http://{loopback}/;AccountKey={marker}COSMOSKEY0000;"
                        Constants.EnvironmentVariables.AzureCosmosDBDatabaseName, "grace-1199-contained"
                        Constants.EnvironmentVariables.AzureCosmosDBContainerName, "grace-1199-contained"
                        if shape = DebugLocal then
                            Constants.EnvironmentVariables.AzureServiceBusNamespace, loopback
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

                // Grace.Server starts no processes, so it records no descendants; anything it left running is residue.
                let outcome =
                    (runBounded (childStartInfo host [ appDll ] workingDirectory environment) startupDeadline cleanupBudget (fun () -> []))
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
        $"Grace pub-sub: provider AzureServiceBus; namespace 127.0.0.1:{run.Port}; topic {topic}; subscription {subscription}; authentication connection string."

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

        let failure = AspireTestHost.FixtureDiagnostics.formatStartupFailure "State=Exited; Health=Unhealthy" run.GraceEnvironment outputLines

        Assert.That(ContainedGraceServer.secretHits [ "startup failure", failure ], Is.Empty)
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
                GetGraceServerLogsAsync = fun () -> Task.FromResult(outputLines)
                GetResourceLogSnapshotAsync = fun () -> Task.FromResult("Aspire resource log snapshot: not collected; this test runs no Aspire app.")
                GetDockerDiagnosticsAsync = fun () -> Task.FromResult("Docker diagnostics: not collected; this test runs no containers.")
            }

        let handler = new UnavailableHealthHandler()
        use client = new HttpClient(handler, BaseAddress = Uri($"http://127.0.0.1:{run.Port}/"))
        // Half a second off the wait's one-second retry beat, so the deadline always lands inside a retry delay.
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.5))

        let describeFailure = AspireTestHost.FixtureDiagnostics.describeHttpReadinessFailureAsync sources run.GraceEnvironment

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
/// owned scripts that outlive a deadline or leave a descendant holding the output pipe. Everything lives under one
/// fresh owned root.
module ContainedHarnessHelpers =

    /// The bytes every synthetic outside asset holds; a copy or read of one would carry them.
    let outsideBytes = Encoding.ASCII.GetBytes("grace-1199 synthetic outside asset")

    /// Writes a synthetic file, creating its folder under the owned root first.
    let writeFile (root: string) (path: string) (bytes: byte array) =
        ContainedGraceServer.ensureUnlinkedDirectory root (Path.GetDirectoryName(path))
        |> ignore

        File.WriteAllBytes(path, bytes)
        path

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
            (ContainedGraceServer.runBounded
                (ContainedGraceServer.childStartInfo fileName arguments root (helperEnvironment root))
                (TimeSpan.FromSeconds(10.0))
                (TimeSpan.FromSeconds(5.0))
                (fun () -> []))
                .GetAwaiter()
                .GetResult()

        if outcome.ExitCode <> Some 0
           || not outcome.Residue.IsEmpty then
            invalidOp $"Helper '{Path.GetFileName(fileName)}' failed: exit {ContainedGraceServer.exitCodeText outcome}; {outcome.StdOut}{outcome.StdErr}"

    /// Creates a directory link under the owned root that points to another owned directory: a junction on Windows,
    /// which needs no privilege, and a symbolic link elsewhere.
    let createDirectoryLink (root: string) (link: string) (target: string) =
        ContainedGraceServer.under root (Path.GetRelativePath(root, link))
        |> ignore

        ContainedGraceServer.requireUnlinkedChain root target

        if OperatingSystem.IsWindows() then
            let cmd = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "System32", "cmd.exe")

            runHelper
                root
                cmd
                [
                    "/d"
                    "/c"
                    "mklink"
                    "/J"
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

    /// Fails before any helper starts unless the harness can hold a helper as one OS process identity, check its start
    /// token, and end it through that identity on this OS: a process handle on Windows, a pidfd on Linux, which this
    /// checks by opening one for the test process itself. Elsewhere, macOS included, the helper tests fail here instead
    /// of starting a helper the harness could not verify and end.
    let requireVerifiableOwnership () =
        if OperatingSystem.IsLinux() then
            let held =
                try
                    match ContainedGraceServer.openOwnedProcess Environment.ProcessId with
                    | Some probe ->
                        probe.Dispose()
                        Ok()
                    | None -> Error "pidfd_open found no process for this test process"
                with
                | ex -> Error ex.Message

            match held with
            | Ok () -> ()
            | Error reason -> invalidOp $"This Linux host can't hold a process by pidfd ({reason}); no helper was started."
        elif not (OperatingSystem.IsWindows()) then
            invalidOp "The contained harness can verify a helper process's ownership only on Windows and Linux; no helper was started."

    /// Writes the synthetic sleeper script. It records its own process ID and start time in the record file named by
    /// its first argument, writes one line, then sleeps for two minutes.
    let writeSleeper (root: string) =
        requireVerifiableOwnership ()

        if OperatingSystem.IsWindows() then
            writeFile
                root
                (ContainedGraceServer.under root "sleeper.ps1")
                (Encoding.ASCII.GetBytes(
                    String.Join(
                        "\r\n",
                        [
                            "$self = [System.Diagnostics.Process]::GetCurrentProcess()"
                            "$record = '{0} {1}' -f $self.Id, $self.StartTime.ToFileTimeUtc()"
                            "[System.IO.File]::WriteAllText($args[0] + '.tmp', $record)"
                            "[System.IO.File]::Move($args[0] + '.tmp', $args[0])"
                            "[Console]::Out.WriteLine('synthetic helper is holding its output')"
                            "[Console]::Out.Flush()"
                            "[System.Threading.Thread]::Sleep(120000)"
                        ]
                    )
                ))
        else
            writeFile
                root
                (ContainedGraceServer.under root "sleeper.sh")
                (Encoding.ASCII.GetBytes(
                    String.Join(
                        "\n",
                        [
                            "echo \"$$ $(cut -d' ' -f22 /proc/$$/stat)\" > \"$1.tmp\" && mv \"$1.tmp\" \"$1\""
                            "echo 'synthetic helper is holding its output'"
                            "exec sleep 120"
                            ""
                        ]
                    )
                ))

    /// The command that runs the sleeper with a record file, under the host's existing script policy.
    let sleeperCommand (sleeper: string) (record: string) =
        requireVerifiableOwnership ()

        if OperatingSystem.IsWindows() then
            let powerShell = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "System32", "WindowsPowerShell", "v1.0", "powershell.exe")

            powerShell,
            [
                "-NoProfile"
                "-NonInteractive"
                "-File"
                sleeper
                record
            ]
        else
            "/bin/sh", [ sleeper; record ]

    /// Writes the synthetic parent script. It starts the sleeper in the background, sharing its own output, waits until
    /// the sleeper has recorded itself, writes one line, and exits.
    let writeParent (root: string) (sleeper: string) (record: string) =
        if OperatingSystem.IsWindows() then
            let powerShell, arguments = sleeperCommand sleeper record

            let quoted =
                arguments
                |> List.map (fun argument -> $"\"{argument}\"")
                |> String.concat " "

            writeFile
                root
                (ContainedGraceServer.under root "parent.cmd")
                (Encoding.ASCII.GetBytes(
                    String.Join(
                        "\r\n",
                        [
                            "@echo off"
                            $"start \"\" /b \"{powerShell}\" {quoted}"
                            ":wait"
                            $"if exist \"{record}\" goto recorded"
                            "goto wait"
                            ":recorded"
                            "echo synthetic parent recorded its descendant and is exiting"
                            "exit /b 0"
                            ""
                        ]
                    )
                ))
        else
            writeFile
                root
                (ContainedGraceServer.under root "parent.sh")
                (Encoding.ASCII.GetBytes(
                    String.Join(
                        "\n",
                        [
                            $"/bin/sh \"{sleeper}\" \"{record}\" &"
                            $"while [ ! -f \"{record}\" ]; do sleep 0.05; done"
                            "echo 'synthetic parent recorded its descendant and is exiting'"
                            "exit 0"
                            ""
                        ]
                    )
                ))

    /// The command that runs the parent script.
    let parentCommand (parent: string) =
        requireVerifiableOwnership ()

        if OperatingSystem.IsWindows() then
            Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "System32", "cmd.exe"), [ "/d"; "/c"; parent ]
        else
            "/bin/sh", [ parent ]

    /// Ends every recorded process whose start token still matches its record, through the same held identities the
    /// runner uses, within five seconds. It returns what it could not confirm ended.
    let endRecordedUsing (openOwned: int -> ContainedGraceServer.OwnedProcess option) (recorded: (int * string) list) =
        let residue = ResizeArray<string>()
        let budget = TimeSpan.FromSeconds(5.0)
        let clock = Stopwatch.StartNew()

        ContainedGraceServer.endRecordedProcesses openOwned recorded (fun () -> max TimeSpan.Zero (budget - clock.Elapsed)) residue
        |> ignore

        List.ofSeq residue

    /// Ends every recorded process whose start token still matches its record, for a test's own cleanup.
    let endRecorded (recorded: (int * string) list) =
        endRecordedUsing ContainedGraceServer.openOwnedProcess recorded
        |> ignore

    /// Awaits a harness run under an independent watchdog, so even a harness that never returns cannot hold the test.
    /// When the watchdog fires, it ends the recorded processes through identities from openOwned, gives the run a short
    /// time to finish, and reports any process it could not confirm ended.
    let awaitWithWatchdogUsing
        (openOwned: int -> ContainedGraceServer.OwnedProcess option)
        (watchdog: TimeSpan)
        (readRecorded: unit -> (int * string) list)
        (run: Task<ContainedGraceServer.ChildOutcome>)
        =
        if run.Wait(watchdog) then
            Ok run.Result
        else
            let notEnded = endRecordedUsing openOwned (readRecorded ())
            run.Wait(TimeSpan.FromSeconds(10.0)) |> ignore

            let unconfirmed =
                if notEnded.IsEmpty then
                    String.Empty
                else
                    " Not confirmed ended: "
                    + String.Join("; ", notEnded)

            Error $"The harness did not return within the {watchdog.TotalSeconds:n0}-second watchdog.{unconfirmed}"

    /// Awaits a harness run under an independent watchdog that ends recorded processes through openOwnedProcess.
    let awaitWithWatchdog (watchdog: TimeSpan) (readRecorded: unit -> (int * string) list) (run: Task<ContainedGraceServer.ChildOutcome>) =
        awaitWithWatchdogUsing ContainedGraceServer.openOwnedProcess watchdog readRecorded run

/// A synthetic process identity for the harness's own regressions. It is never a real process and never reaches the
/// OS: it reports the start token it was given, counts end requests, and exits on an end request only when told to.
type internal SyntheticOwnedProcess(processId: int, token: string, exitsWhenEnded: bool, onEnd: unit -> unit) =
    let mutable endRequests = 0
    let mutable released = false

    /// How many times the harness asked this identity to end.
    member _.EndRequests = endRequests

    /// Whether the harness released this identity.
    member _.Released = released

    interface ContainedGraceServer.OwnedProcess with
        member _.ProcessId = processId

        member _.StartToken() = if exitsWhenEnded && endRequests > 0 then None else Some token

        member _.RequestEnd() =
            endRequests <- endRequests + 1
            onEnd ()

        member _.WaitForExit(_) = exitsWhenEnded && endRequests > 0
        member _.Dispose() = released <- true

/// Synthetic identities and lookups for the cleanup regressions. None of them opens or ends a real process.
module internal SyntheticCleanup =

    /// A process ID no Windows or Linux process can have, so nothing here could ever name a real process.
    let processId = Int32.MaxValue

    /// The start token the synthetic records carry.
    let recordedToken = "synthetic-recorded-start"

    /// A lookup that hands out the identity it verifies on its first open of the ID, and a replacement with another
    /// start token on any later open, the way a process that took over a reused ID would look. It records every open.
    let reusedIdLookup (original: SyntheticOwnedProcess) (replacement: SyntheticOwnedProcess) =
        let opens = ResizeArray<int>()

        let lookup (requested: int) : ContainedGraceServer.OwnedProcess option =
            opens.Add(requested)

            if requested <> processId then None
            elif opens.Count = 1 then Some(original :> ContainedGraceServer.OwnedProcess)
            else Some(replacement :> ContainedGraceServer.OwnedProcess)

        opens, lookup

    /// The outcome a stalled run reports once the watchdog's cleanup lets it finish.
    let stalledOutcome: ContainedGraceServer.ChildOutcome =
        {
            ChildId = 0
            ChildStartToken = String.Empty
            ExitCode = None
            DeadlineReached = true
            ExitedBeforeDeadline = false
            Exited = false
            StdOut = String.Empty
            StdErr = String.Empty
            StreamsComplete = false
            TerminatedDescendants = []
            Residue = []
            Elapsed = TimeSpan.Zero
        }

/// Regressions for the contained harness itself: it must never read or copy through a link in a build tree, and it
/// must return within its deadline plus cleanup budget with nothing owned left running, even when a child outlives
/// its deadline or a descendant keeps the child's output pipe open. Each test builds its own synthetic state under a
/// fresh owned root.
[<TestFixture>]
[<NonParallelizable>]
type ContainedHarnessTests() =

    /// Runs a test body with a fresh owned root and removes the root afterward.
    let withOwnedRoot (body: string -> unit) =
        let root = ContainedGraceServer.createOwnedRoot ()

        try
            body root
        finally
            ContainedGraceServer.removeRoot root
            Assert.That(Directory.Exists(root), Is.False, "The owned root was removed.")

    /// Calls a harness function that should refuse a link and returns its error, or the unexpected outcome.
    let refusal (call: unit -> 'T) =
        try
            call () |> ignore
            Error "The harness accepted the path."
        with
        | :? InvalidOperationException as ex -> Ok ex.Message
        | ex -> Error $"The harness failed with {ex.GetType().Name} instead of refusing the link: {ex.Message}"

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

    /// Verifies a child that outlives its deadline is ended with its process tree, and the run returns within its
    /// deadline plus cleanup budget with both streams read and nothing left running.
    [<Test>]
    member _.RunnerEndsAChildThatOutlivesItsDeadline() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let record = ContainedGraceServer.under root "child-record.txt"
            let fileName, arguments = ContainedHarnessHelpers.sleeperCommand sleeper record
            let readRecorded = ContainedGraceServer.readRecordedProcesses root [ record ]
            let deadline = TimeSpan.FromSeconds(6.0)
            let cleanup = TimeSpan.FromSeconds(10.0)

            let run =
                ContainedGraceServer.runBounded
                    (ContainedGraceServer.childStartInfo fileName arguments root (ContainedHarnessHelpers.helperEnvironment root))
                    deadline
                    cleanup
                    (fun () -> [])

            match ContainedHarnessHelpers.awaitWithWatchdog (TimeSpan.FromSeconds(30.0)) readRecorded run with
            | Error problem -> Assert.Fail(problem)
            | Ok outcome ->
                let recorded = readRecorded ()
                TestContext.Out.WriteLine($"Outlived-deadline run: {outcome}")
                Assert.That(recorded.Length, Is.EqualTo(1), "The child recorded itself before the deadline.")
                Assert.That(fst recorded.Head, Is.EqualTo(outcome.ChildId))
                Assert.That(snd recorded.Head, Is.EqualTo(outcome.ChildStartToken), "The record names the child the harness started.")
                Assert.That(outcome.DeadlineReached, Is.True)
                Assert.That(outcome.ExitedBeforeDeadline, Is.False)
                Assert.That(outcome.Exited, Is.True, "The harness ended the child.")
                Assert.That(outcome.StreamsComplete, Is.True)
                Assert.That(outcome.Residue, Is.Empty)
                Assert.That(outcome.StdOut, Does.Contain("synthetic helper is holding its output"))
                Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup))
                Assert.That(ContainedGraceServer.startTokenOf outcome.ChildId, Is.Not.EqualTo(Some outcome.ChildStartToken), "The child is gone."))

    /// Verifies that when a child exits but a descendant it recorded keeps the inherited output pipe open, the run ends
    /// that descendant after checking its start time and returns within its deadline plus cleanup budget with both
    /// streams read and nothing left running.
    [<Test>]
    member _.RunnerEndsARecordedDescendantHoldingTheInheritedPipe() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let record = ContainedGraceServer.under root "descendant-record.txt"
            let parent = ContainedHarnessHelpers.writeParent root sleeper record
            let fileName, arguments = ContainedHarnessHelpers.parentCommand parent
            let readRecorded = ContainedGraceServer.readRecordedProcesses root [ record ]
            let deadline = TimeSpan.FromSeconds(8.0)
            let cleanup = TimeSpan.FromSeconds(10.0)

            let run =
                ContainedGraceServer.runBounded
                    (ContainedGraceServer.childStartInfo fileName arguments root (ContainedHarnessHelpers.helperEnvironment root))
                    deadline
                    cleanup
                    readRecorded

            try
                match ContainedHarnessHelpers.awaitWithWatchdog (TimeSpan.FromSeconds(30.0)) readRecorded run with
                | Error problem -> Assert.Fail(problem)
                | Ok outcome ->
                    let recorded = readRecorded ()
                    TestContext.Out.WriteLine($"Inherited-pipe run: {outcome}; recorded {recorded}")
                    Assert.That(recorded.Length, Is.EqualTo(1), "The descendant recorded itself before its parent exited.")
                    Assert.That(outcome.ExitedBeforeDeadline, Is.True, "The parent exited on its own.")
                    Assert.That(outcome.DeadlineReached, Is.True, "The descendant held the output pipe past the deadline.")
                    Assert.That(outcome.TerminatedDescendants, Is.EqualTo([ fst recorded.Head ]), "The harness ended the recorded descendant.")
                    Assert.That(outcome.StreamsComplete, Is.True)
                    Assert.That(outcome.Residue, Is.Empty)
                    Assert.That(outcome.StdOut, Does.Contain("synthetic parent recorded its descendant and is exiting"))
                    Assert.That(outcome.StdOut, Does.Contain("synthetic helper is holding its output"), "The descendant wrote to the inherited pipe.")
                    Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup))
                    Assert.That(ContainedGraceServer.startTokenOf (fst recorded.Head), Is.Not.EqualTo(Some(snd recorded.Head)), "The descendant is gone.")
            finally
                ContainedHarnessHelpers.endRecorded (readRecorded ()))

    /// Verifies the runner ends a recorded process through the identity whose start token it checked, and never looks
    /// the ID up again, so a process that took over the ID after the check is never opened or ended. The child is an
    /// owned helper that outlives its deadline; the recorded process is synthetic.
    [<Test>]
    member _.RunnerEndsOnlyTheProcessIdentityItVerified() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let record = ContainedGraceServer.under root "child-record.txt"
            let fileName, arguments = ContainedHarnessHelpers.sleeperCommand sleeper record
            let readChild = ContainedGraceServer.readRecordedProcesses root [ record ]
            let original = new SyntheticOwnedProcess(SyntheticCleanup.processId, SyntheticCleanup.recordedToken, true, ignore)
            let replacement = new SyntheticOwnedProcess(SyntheticCleanup.processId, "synthetic-replacement-start", true, ignore)
            let opens, lookup = SyntheticCleanup.reusedIdLookup original replacement
            let deadline = TimeSpan.FromSeconds(3.0)
            let cleanup = TimeSpan.FromSeconds(10.0)

            let run =
                ContainedGraceServer.runBoundedWith
                    lookup
                    (ContainedGraceServer.childStartInfo fileName arguments root (ContainedHarnessHelpers.helperEnvironment root))
                    deadline
                    cleanup
                    (fun () ->
                        [
                            SyntheticCleanup.processId, SyntheticCleanup.recordedToken
                        ])

            try
                match ContainedHarnessHelpers.awaitWithWatchdog (TimeSpan.FromSeconds(30.0)) readChild run with
                | Error problem -> Assert.Fail(problem)
                | Ok outcome ->
                    TestContext.Out.WriteLine($"Verified-identity run: {outcome}; opens {List.ofSeq opens}")
                    Assert.That(replacement.EndRequests, Is.EqualTo(0), "The process that took over the ID was never ended.")
                    Assert.That(List.ofSeq opens, Is.EqualTo([ SyntheticCleanup.processId ]), "The recorded ID was opened once.")
                    Assert.That(original.EndRequests, Is.EqualTo(1), "The verified identity was asked to end.")
                    Assert.That(original.Released, Is.True, "The verified identity was released.")
                    Assert.That(outcome.TerminatedDescendants, Is.EqualTo([ SyntheticCleanup.processId ]))
                    Assert.That(outcome.Residue, Is.Empty)
                    Assert.That(outcome.Exited, Is.True, "The harness ended its own child.")
                    Assert.That(outcome.StreamsComplete, Is.True)
                    Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup))
            finally
                ContainedHarnessHelpers.endRecorded (readChild ()))

    /// Verifies the watchdog's fallback ends a recorded process through the identity whose start token it checked, and
    /// never looks the ID up again. The stalled run and the recorded process are both synthetic; no process starts.
    [<Test>]
    member _.WatchdogEndsOnlyTheProcessIdentityItVerified() =
        let stalled = TaskCompletionSource<ContainedGraceServer.ChildOutcome>()

        let original =
            new SyntheticOwnedProcess(
                SyntheticCleanup.processId,
                SyntheticCleanup.recordedToken,
                true,
                fun () ->
                    stalled.TrySetResult(SyntheticCleanup.stalledOutcome)
                    |> ignore
            )

        let replacement = new SyntheticOwnedProcess(SyntheticCleanup.processId, "synthetic-replacement-start", true, ignore)
        let opens, lookup = SyntheticCleanup.reusedIdLookup original replacement
        let clock = Stopwatch.StartNew()

        let result =
            ContainedHarnessHelpers.awaitWithWatchdogUsing
                lookup
                (TimeSpan.FromSeconds(1.0))
                (fun () ->
                    [
                        SyntheticCleanup.processId, SyntheticCleanup.recordedToken
                    ])
                stalled.Task

        TestContext.Out.WriteLine($"Watchdog result: {result}; opens {List.ofSeq opens}; elapsed {clock.Elapsed}")
        Assert.That(replacement.EndRequests, Is.EqualTo(0), "The process that took over the ID was never ended.")
        Assert.That(List.ofSeq opens, Is.EqualTo([ SyntheticCleanup.processId ]), "The recorded ID was opened once.")
        Assert.That(original.EndRequests, Is.EqualTo(1), "The verified identity was asked to end.")
        Assert.That(original.Released, Is.True, "The verified identity was released.")

        match result with
        | Ok _ -> Assert.Fail("The stalled run returned before the watchdog.")
        | Error message ->
            Assert.That(message, Does.StartWith("The harness did not return within the 1-second watchdog."))
            Assert.That(message, Does.Not.Contain("Not confirmed ended"))

    /// Verifies a recorded process that was asked to end but did not exit is reported as residue and not as ended, even
    /// when the child exits and both output streams finish within the cleanup budget, and that the run still returns
    /// within its deadline plus cleanup budget. The child is an owned helper; the recorded process is synthetic.
    [<Test>]
    member _.RunnerReportsARecordedProcessThatDidNotExitAfterItsEndRequest() =
        withOwnedRoot (fun root ->
            let sleeper = ContainedHarnessHelpers.writeSleeper root
            let record = ContainedGraceServer.under root "child-record.txt"
            let fileName, arguments = ContainedHarnessHelpers.sleeperCommand sleeper record
            let readChild = ContainedGraceServer.readRecordedProcesses root [ record ]
            let stuck = new SyntheticOwnedProcess(SyntheticCleanup.processId, SyntheticCleanup.recordedToken, false, ignore)

            let lookup (requested: int) =
                if requested = SyntheticCleanup.processId then
                    Some(stuck :> ContainedGraceServer.OwnedProcess)
                else
                    None

            let deadline = TimeSpan.FromSeconds(3.0)
            let cleanup = TimeSpan.FromSeconds(10.0)

            let run =
                ContainedGraceServer.runBoundedWith
                    lookup
                    (ContainedGraceServer.childStartInfo fileName arguments root (ContainedHarnessHelpers.helperEnvironment root))
                    deadline
                    cleanup
                    (fun () ->
                        [
                            SyntheticCleanup.processId, SyntheticCleanup.recordedToken
                        ])

            try
                match ContainedHarnessHelpers.awaitWithWatchdog (TimeSpan.FromSeconds(30.0)) readChild run with
                | Error problem -> Assert.Fail(problem)
                | Ok outcome ->
                    TestContext.Out.WriteLine($"Unconfirmed-exit run: {outcome}")
                    Assert.That(stuck.EndRequests, Is.EqualTo(1), "The recorded process was asked to end.")
                    Assert.That(outcome.TerminatedDescendants, Is.Empty, "An end request alone is not a confirmed exit.")

                    Assert.That(
                        outcome.Residue,
                        Is.EqualTo(
                            [
                                $"Recorded descendant {SyntheticCleanup.processId} did not exit after the end request."
                            ]
                        ),
                        "The recorded process that did not exit is reported."
                    )

                    Assert.That(outcome.Exited, Is.True, "The harness ended its own child.")
                    Assert.That(outcome.StreamsComplete, Is.True, "Both output streams finished.")
                    Assert.That(outcome.DeadlineReached, Is.True)
                    Assert.That(outcome.Elapsed, Is.LessThan(deadline + cleanup))
            finally
                ContainedHarnessHelpers.endRecorded (readChild ()))
