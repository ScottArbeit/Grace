namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client
open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open Microsoft.Win32.SafeHandles

/// Asks Windows where a directory really is. It opens the directory without permission to read what is in it.
module private WindowsPath =

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern SafeFileHandle private CreateFileW(string path, uint32 access, uint32 share, nativeint security, uint32 disposition, uint32 flags, nativeint template)

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern uint32 private GetFinalPathNameByHandleW(SafeFileHandle file, [<Out>] char[] path, uint32 length, uint32 flags)

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern uint32 private QueryDosDeviceW(string drive, [<Out>] char[] device, uint32 length)

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern uint32 private GetTempPathW(uint32 length, [<Out>] char[] path)

    /// Returns a directory's full path without short names or substituted drives, or None when it has no local drive path.
    let tryResolve (directory: string) =
        let shareAll = 7u
        let openExisting = 3u
        let backupSemantics = 0x02000000u
        use handle = CreateFileW(directory, 0u, shareAll, 0n, openExisting, backupSemantics, 0n)

        if handle.IsInvalid then
            None
        else
            let buffer = Array.zeroCreate<char> 32768
            let length = int (GetFinalPathNameByHandleW(handle, buffer, uint32 buffer.Length, 0u))
            let path = String(buffer, 0, (if length < buffer.Length then length else 0))
            // A local path looks like \\?\C:\Users. A network path looks like \\?\UNC\server\share.
            if
                path.StartsWith(@"\\?\", StringComparison.Ordinal)
                && path.Length > 6
                && path[5] = ':'
            then
                Some(path.Substring 4)
            else
                None

    /// Returns a directory's real location, or None when it is missing, a link or not on a local drive. The \\?\ prefix stops .NET
    /// from looking up a short name through the whole path. The attributes are the link's own, so it opens nothing through a link.
    let tryLocate (directory: string) =
        let exact = @"\\?\" + directory
        let attributes = DirectoryInfo(exact).Attributes

        if
            int attributes <> -1
            && attributes.HasFlag FileAttributes.Directory
            && not (attributes.HasFlag FileAttributes.ReparsePoint)
        then
            tryResolve exact
        else
            None

    /// Returns what is behind a drive such as "C:", or an empty string. An ordinary drive gives \Device\HarddiskVolume3. A
    /// substituted one gives \??\ and the directory it stands for. It asks Windows' list of drives and opens nothing.
    let device (drive: string) =
        let buffer = Array.zeroCreate<char> 32768

        let length = QueryDosDeviceW(drive, buffer, uint32 buffer.Length) |> int

        String(buffer, 0, length).Split('\000')[0]

    /// Returns the temporary directory as TMP or TEMP spells it. Path.GetTempPath would also look up short names on disk.
    let writtenTemporaryDirectory () =
        let buffer = Array.zeroCreate<char> 32768
        String(buffer, 0, int (GetTempPathW(uint32 buffer.Length, buffer)))

/// Creates directories that must not exist yet. Directory.CreateDirectory also succeeds for a directory that already exists, so
/// it can't tell a caller whether it was the one that created it.
module private NewDirectory =

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern bool private CreateDirectoryW(string path, nativeint security)

    [<DllImport("libc", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)>]
    extern int private mkdir(string path, uint32 mode)

    /// Creates one directory in an existing one, or fails. The operating system checks and creates in one step, so when several
    /// processes try the same path, only one succeeds.
    let create (path: string) =
        let ownerOnly = 0o700u

        let created =
            if OperatingSystem.IsWindows() then
                CreateDirectoryW(path, 0n)
            else
                mkdir (path, ownerOnly) = 0

        if not created then
            let reason = Marshal.GetLastPInvokeErrorMessage()
            invalidOp $"Refusing to run Grace from a test: can't create a new user directory at {path}: {reason}"

/// Looks up what the temporary directory check needs to know. Tests replace it with one that records every path it is given.
type internal PathLookup =
    {
        /// Returns what Windows says is behind a drive such as "C:". It opens nothing.
        Device: string -> string
        /// Returns a directory's real location, or None when it is missing, a link or not on a local drive. It looks at that
        /// directory only, and never at what a link leads to.
        Locate: string -> string option
    }

/// Keeps the tests, and the CLI processes they start, away from the real per-user .grace directory. Setting USERPROFILE
/// isn't enough: on Windows, .NET finds the user profile through the known-folder API and ignores that variable.
/// Grace.CLI.Tests and Grace.Server.Tests both compile this file.
module internal TestUserDirectory =

    /// Holds the throwaway .grace directory. UserDirectoryIsolation.targets sets it for the test process before that process
    /// starts, and addTo sets it for child processes. Only these test projects read it.
    [<Literal>]
    let VariableName = "GRACE_CLI_TESTS_USER_DIRECTORY"

    /// Tells a child process which profile this run created and owns. addTo sets it.
    [<Literal>]
    let OwnedProfileVariableName = "GRACE_CLI_TESTS_OWNED_PROFILE"

    /// Tells a child process where the real profile was when the run started. addTo sets it, so a changed HOME can't make the
    /// child protect the wrong directory.
    [<Literal>]
    let RealProfileVariableName = "GRACE_CLI_TESTS_REAL_PROFILE"

    /// The value UserDirectoryIsolation.targets writes to runtimeconfig.json, which allows no search for a repository.
    [<Literal>]
    let NoSearch = "none"

    /// The variables that choose the temporary directory on Windows, Linux and macOS.
    let private temporaryVariables = [ "TMP"; "TEMP"; "TMPDIR" ]

    /// The value UserDirectoryIsolation.runsettings gives Visual Studio, which can't choose a new directory for each run. It
    /// lets the test process choose one instead.
    [<Literal>]
    let SelectInTestProcess = "select-in-test-process"

    /// Starts the name of every throwaway profile. UserDirectoryIsolation.targets uses the same name.
    [<Literal>]
    let ProfilePrefix = "grace-tests-user-"

    /// Returns a throwaway directory, or fails when there is none, either path isn't a full path, or it is the real .grace
    /// directory, inside it or above it. It compares paths only, so it never opens either directory.
    let verifyOutside (real: string) (directory: string option) =
        /// Normalizes a path and ends it with one separator, so a name that only starts like another doesn't match it.
        let normalize (path: string) =
            let full = Path.GetFullPath path

            if Path.EndsInDirectorySeparator full then
                full
            else
                full + string Path.DirectorySeparatorChar

        /// Says whether the first normalized path is the second one or inside it.
        let isWithin (path: string) (parent: string) = path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)

        match directory with
        | Some directory when
            Path.IsPathFullyQualified real
            && Path.IsPathFullyQualified directory
            && not (isWithin (normalize directory) (normalize real))
            && not (isWithin (normalize real) (normalize directory))
            ->
            directory
        | _ -> invalidOp "Refusing to run Grace from a test: no throwaway user directory is set, so it could use the developer's real .grace directory."

    /// Reads the real profile's location once, and returns a check that keeps using it.
    let createVerify (readProfile: unit -> string) : string option -> string =
        let real = Path.Combine(readProfile (), Constants.GraceConfigDirectory)
        verifyOutside real

    /// Finds the real user profile. DoNotVerify returns the path without checking that it exists.
    let private findProfile () = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify)

    /// The real profile. This is a value, so it is found once, when UserDirectorySetUp or StartupHook first uses it, before
    /// any test changes HOME. On Linux, .NET follows HOME, so a later lookup would mistake a throwaway profile for the real one.
    let private realProfile = findProfile ()

    /// Returns a throwaway directory, or fails when it could hold or belong to the developer's real .grace directory.
    let verify: string option -> string = createVerify (fun () -> realProfile)

    /// The profile this run created, or None before it has one. Everything a test may use as a user directory is inside it.
    let mutable private ownedProfile: string option = None

    /// Names the temporary directory inside a run's profile. It's short because Unix socket paths have a small limit.
    let temporaryDirectory (profile: string) = Path.Combine(profile, "t")

    /// Returns a directory inside a run's own profile, or fails. It never looks at anything outside that profile.
    let verifyInside (profile: string option) (directory: string option) =
        match profile, directory with
        | Some profile, Some inside when RepositorySearch.isInsideWithoutLinks profile inside -> verify directory
        | _ -> invalidOp "Refusing to run Grace from a test: the user directory isn't inside the profile this test run created, or a link leads to it."

    /// Returns a directory inside the profile this run owns, or fails.
    let verifyOwned (directory: string option) = verifyInside ownedProfile directory

    /// Uses a run's profile in this process. Repository searches may then look only in the profile's temporary directory.
    /// Nothing changes when the directory is refused.
    let private redirect (profile: string) (directory: string) =
        let directory = verifyInside (Some profile) (Some directory)
        ownedProfile <- Some profile
        UserConfiguration.userGraceDirectoryOverride <- Some directory
        AppContext.SetData(RepositorySearch.RootSetting, temporaryDirectory profile)

    /// Uses a directory as the user's .grace directory while the action runs, then goes back to the previous one. It fails
    /// before the action runs when the directory isn't inside this run's profile. A caller that creates the directory must
    /// call verify before it does.
    let using (directory: string) (action: unit -> unit) =
        let directory = verifyOwned (Some directory)
        let previous = UserConfiguration.userGraceDirectoryOverride
        UserConfiguration.userGraceDirectoryOverride <- Some directory

        try
            action ()
        finally
            UserConfiguration.userGraceDirectoryOverride <- previous

    /// Creates the .grace directory of a throwaway profile and returns its path. A refused profile is never passed to create.
    let createProfile (create: string -> unit) (profile: string) =
        let directory = Path.Combine(verify (Some profile), Constants.GraceConfigDirectory)
        create directory
        directory

    /// Splits a full local path into its drive, or / on Linux and macOS, and the names below it. Returns None for any other path.
    /// It works on the text only. Path.GetFullPath isn't used on Windows, because it looks up short names such as GRACE~1 on disk.
    let private trySplit (path: string) =
        if OperatingSystem.IsWindows() then
            let path = path.Replace('/', '\\')

            let path =
                if
                    path.StartsWith(@"\\?\", StringComparison.Ordinal)
                    || path.StartsWith(@"\\.\", StringComparison.Ordinal)
                then
                    path.Substring 4
                else
                    path

            if path.Length > 2 && Char.IsAsciiLetter path[0] && path[1] = ':' && path[2] = '\\' then
                Some(path.Substring(0, 3), path.Substring(3).Split('\\', StringSplitOptions.RemoveEmptyEntries))
            else
                None
        elif Path.IsPathFullyQualified path then
            Some("/", Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        else
            None

    /// Fails unless new profiles in a temporary directory are certain to be apart from the .grace directory of a real profile.
    /// It first refuses, from the text alone, every path that names a .grace directory or that Windows could read as a different
    /// name. Then it looks at the real profile, the temporary directory and the ones above them, from the top. It stops at a
    /// link, and before a short name that could be the real .grace directory, so it never looks at that directory or past it.
    let checkRootWith (lookup: PathLookup) (realProfile: string) (root: string) =
        let isWindows = OperatingSystem.IsWindows()

        /// Refuses a path and says how to choose another one.
        let refuse (path: string) (problem: string) =
            invalidOp
                $"Refusing to run Grace from a test: {path} {problem}, so tests can't tell whether they would use the developer's real .grace directory. Set TEMP and TMP, or TMPDIR on Linux and macOS, to a local directory without links and outside any .grace directory."

        /// Says whether Windows may have made this name up to stand for a longer one.
        let mayBeShort (name: string) = isWindows && name.Contains '~'

        /// Says whether Windows reads this name as a different one. It drops a dot or space at the end, and a colon starts a stream.
        let isUnclear (name: string) = isWindows && (name.EndsWith '.' || name.EndsWith ' ' || name.Contains ':')

        /// Splits a path, or refuses it when its text isn't clear.
        let split (path: string) =
            match trySplit path with
            | Some(drive, names) when not (Array.exists isUnclear names) -> drive, names
            | _ -> refuse path "isn't a plain full path on a local drive"

        let profileDrive, profileNames = split realProfile
        let rootDrive, rootNames = split root

        if
            rootNames
            |> Array.exists (fun name -> name.Equals(Constants.GraceConfigDirectory, StringComparison.OrdinalIgnoreCase))
        then
            refuse root "is in a .grace directory"

        // .NET would look up a short name in the real profile's path whenever this module compares it with another path.
        if Array.exists mayBeShort profileNames then
            refuse realProfile "may contain a short name"

        // A drive can stand for another directory, and then looking at the top of the drive opens that directory.
        if isWindows then
            for drive in [ profileDrive; rootDrive ] do
                if not (Regex.IsMatch(lookup.Device(drive.Substring(0, 2)), @"^\\Device\\HarddiskVolume[0-9]+\z")) then
                    refuse drive "isn't an ordinary local drive"

        /// Returns a directory's real location. The caller has already checked the directory above it.
        let enter (directory: string) =
            match lookup.Locate directory with
            | Some location -> location
            | None -> refuse directory "is missing, is a link, or has no local location"

        let profile =
            profileNames
            |> Array.fold (fun parent name -> enter (Path.Combine(parent, name))) (enter profileDrive)

        let temporary =
            rootNames
            |> Array.fold
                (fun (parent: string) name ->
                    let directory = Path.Combine(parent, name)

                    if mayBeShort name && parent.Equals(profile, StringComparison.OrdinalIgnoreCase) then
                        refuse directory "may be a short name for .grace"

                    enter directory)
                (enter rootDrive)

        verifyOutside (Path.Combine(profile, Constants.GraceConfigDirectory)) (Some(Path.Combine(temporary, ProfilePrefix)))
        |> ignore

    /// Looks at the real disk.
    let private diskLookup =
        {
            Device = WindowsPath.device
            Locate =
                if OperatingSystem.IsWindows() then
                    WindowsPath.tryLocate
                else
                    // LinkTarget reads the link itself. Directory.Exists would look at what the link leads to.
                    fun directory ->
                        if isNull (DirectoryInfo(directory).LinkTarget) && Directory.Exists directory then
                            Some directory
                        else
                            None
        }

    /// Checks a temporary directory on the real disk. See checkRootWith.
    let checkRoot (realProfile: string) (root: string) = checkRootWith diskLookup realProfile root

    /// Reads the ID from a profile's name, when a test run could have created it.
    let private tryReadId (profile: string) =
        let name = Path.GetFileName profile

        if not (isNull name) && name.StartsWith(ProfilePrefix, StringComparison.Ordinal) then
            match Guid.TryParseExact(name.Substring ProfilePrefix.Length, "N") with
            | true, id -> Some id
            | _ -> None
        else
            None

    /// Returns the profile that the launcher selected, or fails when it selected none or an unsuitable one. The selection must
    /// be exactly what UserDirectoryIsolation.targets builds: .grace in a GUID-named profile directly in the temporary
    /// directory. It compares text and opens nothing.
    let selectProfile (root: string) (selected: string option) =
        /// Names the profile with this ID.
        let profile (id: Guid) = Path.Combine(root, $"{ProfilePrefix}{id:N}")

        match selected with
        | Some SelectInTestProcess -> profile (Guid.NewGuid())
        | Some directory when
            tryReadId (Path.GetDirectoryName directory)
            |> Option.exists (fun id -> directory = Path.Combine(profile id, Constants.GraceConfigDirectory))
            ->
            Path.GetDirectoryName directory
        | _ ->
            invalidOp
                "Refusing to run Grace from a test: the test launcher didn't select a throwaway user directory. Run pwsh ./scripts/dotnet-test.ps1 on the project or solution, not on the DLL. In an IDE, select src/Grace.CLI.Tests/UserDirectoryIsolation.runsettings."

    /// Returns the profile and user directory that a test run gave this child process, or fails. A child whose real profile
    /// differs from the test run's is refused, because HOME changed and it could no longer tell which directory is real. It
    /// looks only at the run's own profile. The test run already checked the directories above it.
    let acceptFromParent (currentProfile: string) (read: string -> string option) =
        if
            String.IsNullOrEmpty currentProfile
            || read RealProfileVariableName <> Some currentProfile
        then
            invalidOp "Refusing to run Grace from a test: this process's user profile isn't the one the test run started with."

        match read OwnedProfileVariableName with
        | Some profile when (tryReadId profile).IsSome ->
            let outsideReal = verifyOutside (Path.Combine(currentProfile, Constants.GraceConfigDirectory)) (Some profile)
            outsideReal, verifyInside (Some outsideReal) (read VariableName)
        | _ -> invalidOp "Refusing to run Grace from a test: the test run didn't say which profile it owns."

    /// Requires every selected path, including those that the caller could not resolve.
    let private comparePaths paths observed =
        for name, expected, _ in paths do
            if String.IsNullOrWhiteSpace expected || Map.tryFind name observed <> Some expected then
                invalidOp $"Refusing to run Grace from a test: {name} differs from the selected path."

    /// Keeps each observed path separate so that a missing reading cannot silently skip a comparison.
    let private readings paths = paths |> List.map (fun (name, _, actual) -> name, actual) |> Map.ofList

    /// Compares each path with a fake developer location and with an absent result. Never opens the fake profile.
    let checkRefusals paths =
        let fake = Path.Combine(Path.GetTempPath(), $"developer-{Guid.NewGuid():N}", ".grace")
        let observed = readings paths
        comparePaths paths observed

        for name, _, _ in paths do
            for changed in
                [
                    Map.add name (Path.Combine(fake, name)) observed
                    Map.add name null observed
                    Map.remove name observed
                ] do
                let refused =
                    try
                        comparePaths paths changed
                        false
                    with :? InvalidOperationException as ex ->
                        ex.Message.Contains($"{name} differs")

                if not refused then
                    failwith $"Accepted a wrong or missing {name}."

    /// Reads paths without opening a token store, acquiring a lease or starting a command.
    let cliPaths (profile: string) (directory: string) (temporary: string) =
        let root = Path.Combine(profile, "t")
        let cache = Grace.CLI.Command.Auth.tokenCachePath "synthetic"

        let scope =
            match Grace.CLI.Command.WorkingDirectoryUpdateContracts.LocalRootScope.create root with
            | Ok value -> Grace.CLI.Command.WorkingDirectoryUpdateContracts.LocalRootScope.value value
            | Error error -> invalidOp error

        [
            "user directory", directory, UserConfiguration.getUserGraceDirectory ()
            "user configuration", Path.Combine(directory, "userconfig.json"), UserConfiguration.getUserConfigurationPath ()
            "history", Path.Combine(directory, "history.jsonl"), Grace.CLI.HistoryStorage.getHistoryFilePath ()
            "history lock", Path.Combine(directory, "history.lock"), Grace.CLI.HistoryStorage.getHistoryLockPath ()
            "auth cache", Path.Combine(directory, "auth", "grace_auth_synthetic.bin"), cache
            "auth lock", Path.Combine(directory, "auth", "grace_auth_synthetic.bin.lock"), Grace.CLI.Command.Auth.tokenLockPath cache
            "Connect lease", Path.Combine(directory, "connect", $"{scope}.lease"), Grace.CLI.Command.WorkingDirectoryUpdateCoordination.Lease.connectPath root
            "repository search root", root, (AppContext.GetData RepositorySearch.RootSetting :?> string)
            "temporary directory", temporary, Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            for name in temporaryVariables do
                name, temporary, Environment.GetEnvironmentVariable name
        ]

    /// Checks the resolved paths before the test host starts a suite or the child enters Main.
    let checkStartupPaths profile directory temporary =
        let paths = cliPaths profile directory temporary
        comparePaths paths (readings paths)

    /// Redirects a grace.dll process that a test started.
    let redirectChild () =
        let profile, directory = acceptFromParent realProfile (Environment.GetEnvironmentVariable >> Option.ofObj)
        redirect profile directory
        let temporary = Environment.GetEnvironmentVariable "TMP"
        verifyOwned (Some temporary) |> ignore

        if temporary <> temporaryDirectory profile then
            verifyInside (Some(temporaryDirectory profile)) (Some temporary) |> ignore

        checkStartupPaths profile directory temporary

    /// Creates a new profile, which makes this run its owner. One that already exists is refused, even when another process
    /// creates it at the same moment, because this run would later delete files it didn't create. If a directory in it
    /// can't be created, the claim fails too, and the profile stays for someone to look at.
    let claimProfile (profile: string) =
        createProfile
            (fun directory ->
                NewDirectory.create profile
                NewDirectory.create directory
                NewDirectory.create (temporaryDirectory profile))
            profile
        |> ignore

    /// Selects, checks and creates this run's profile. It checks the temporary directory before it looks at the profile. On
    /// Windows it checks it as written first, because Path.GetTempPath looks up short names on disk.
    let claimSelected (selected: string option) =
        if OperatingSystem.IsWindows() then
            checkRoot realProfile (WindowsPath.writtenTemporaryDirectory ())

        let root = Path.GetTempPath()
        let profile = selectProfile root selected
        checkRoot realProfile root
        claimProfile profile
        profile

    /// Fails unless this process started with every repository search refused. Without that, code that ran while NUnit was
    /// finding the tests could already have searched the real profile.
    let requireNoSearchYet () =
        match AppContext.GetData RepositorySearch.RootSetting with
        | :? string as setting when setting = NoSearch -> ()
        | _ -> invalidOp "Refusing to run Grace from a test: this process didn't start with the test project's runtimeconfig.json."

    /// Redirects the test process to a profile it claimed, and moves its temporary directory there so that every directory
    /// a test creates is one this run owns. Returns an action that restores the temporary directory.
    let redirectRun (profile: string) =
        redirect profile (Path.Combine(profile, Constants.GraceConfigDirectory))

        let previous =
            temporaryVariables
            |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

        for name in temporaryVariables do
            Environment.SetEnvironmentVariable(name, temporaryDirectory profile)

        fun () ->
            for name, value in previous do
                Environment.SetEnvironmentVariable(name, value)

    /// Cleans up a throwaway profile. A refused profile is never passed to remove.
    let removeProfile (remove: string -> unit) (profile: string) = verify (Some profile) |> remove

    /// Runs a CLI entry point in this process, or fails before it starts when the user directory isn't inside this run's
    /// profile.
    let runGuarded (directory: string option) (entryPoint: string array -> int) (args: string array) =
        verifyOwned directory |> ignore
        entryPoint args

    /// Runs the CLI in this process with the test's user directory. Tests must call this and not GraceCommand.main.
    let runMain (args: string array) = runGuarded UserConfiguration.userGraceDirectoryOverride Grace.CLI.GraceCommand.main args

    /// Fails unless this test process uses a throwaway user directory. Call it before building the Aspire AppHost, which
    /// creates its state directories as it is built.
    let requireRedirect () = verifyOwned UserConfiguration.userGraceDirectoryOverride |> ignore

    /// Finds the x64 host above the shared Microsoft.NETCore.App runtime. Never fall back to PATH.
    let x64Host (runtime: string) =
        let refuse () = invalidOp "Refusing to run Grace from a test: the x64 runtime has no usable x64 dotnet.exe for the startup hook."
        let framework = (DirectoryInfo runtime).Parent

        if
            isNull framework
            || framework.Name <> "Microsoft.NETCore.App"
            || isNull framework.Parent
            || framework.Parent.Name <> "shared"
        then
            refuse ()

        let host = Path.GetFullPath("../../../dotnet.exe", runtime)

        try
            use stream = File.OpenRead host
            use image = new PEReader(stream)

            if image.PEHeaders.CoffHeader.Machine <> Machine.Amd64 || image.PEHeaders.IsDll then
                refuse ()

            host
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? BadImageFormatException -> refuse ()

    /// Gives a grace.dll process the test's user directory, this run's profile and the original real profile, or fails when
    /// the user directory isn't inside this run's profile. Every test that starts grace.dll
    /// must call this. Other programs must not get the hook, because they may be unable to load this assembly.
    let addTo (startInfo: ProcessStartInfo) =
        let directory = verifyOwned UserConfiguration.userGraceDirectoryOverride

        // Bare dotnet can select native Arm64 when an x64 test host runs outside the x64 SDK directory.
        if
            OperatingSystem.IsWindows()
            && RuntimeInformation.OSArchitecture = Architecture.Arm64
            && RuntimeInformation.ProcessArchitecture = Architecture.X64
            && startInfo.FileName = "dotnet"
        then
            startInfo.FileName <- x64Host (RuntimeEnvironment.GetRuntimeDirectory())

        startInfo.Environment[VariableName] <- directory
        startInfo.Environment[OwnedProfileVariableName] <- Option.get ownedProfile
        startInfo.Environment[RealProfileVariableName] <- realProfile
        startInfo.Environment["DOTNET_STARTUP_HOOKS"] <- Assembly.GetExecutingAssembly().Location

/// Counts requests from one CLI process without proxying the SignalR event stream or logging headers, URLs or file data.
module internal CliRequestTrace =
    open System.Collections.Generic
    open System.Net.Http
    open System.Net.Http.Json

    [<Literal>]
    let private variable = "GRACE_TEST_REQUEST_TRACE_ID"

    [<Literal>]
    let failureMarker = "GRACE_TEST_REQUEST_TRACE_FAILED"

    /// Keeps each process's trace in the temporary directory verified by the test startup hook.
    let private path (id: Guid) = Path.Combine(Path.GetTempPath(), $"grace-requests-{id:N}.txt")

    /// Enables tracing only for the process the test starts.
    let enable (info: ProcessStartInfo) =
        let id = Guid.NewGuid()
        info.Environment[variable] <- string id
        path id

    /// Reads only the root ID from the SDK's JSON parameters, leaving the outgoing request untouched.
    let private record (write: string -> unit) (event: KeyValuePair<string, obj>) =
        if event.Key = "System.Net.Http.HttpRequestOut.Start" then
            let request = event.Value.GetType().GetProperty("Request").GetValue(event.Value) :?> HttpRequestMessage

            match request.RequestUri.AbsolutePath.ToLowerInvariant() with
            | "/notifications/negotiate" -> write "negotiate"
            | "/notifications" when request.Method = HttpMethod.Get -> write "events"
            | "/branch/listcontents" -> write "list"
            | "/directory/savedirectoryversions" -> write "upload"
            | ("/directory/getdirectoryversionsrecursive" | "/branch/save") as route ->
                let parameters = (request.Content :?> JsonContent).Value
                let root = parameters.GetType().GetProperty("DirectoryVersionId").GetValue(parameters)
                let operation = if route = "/branch/save" then "save" else "read"
                write $"{operation} {root}"
            | _ -> ()

    /// Subscribes for the lifetime of the child process. A missing or incompatible event must fail the measurement.
    let start () =
        match Environment.GetEnvironmentVariable variable with
        | null -> ()
        | value ->
            let file = path (Guid.Parse value)
            let gate = obj ()

            /// Keep concurrent HTTP events on separate lines.
            let write line = lock gate (fun () -> File.AppendAllText(file, line + Environment.NewLine))

            /// The parent also drains stderr, even when the trace itself cannot be written.
            let reportFailure () =
                try
                    write "error"
                with _ ->
                    Console.Error.WriteLine failureMarker

            /// Preserve the callback exception even if the CLI handles the failed request.
            let observer action =
                { new IObserver<_> with
                    member _.OnNext item =
                        try
                            action item
                        with _ ->
                            reportFailure ()
                            reraise ()

                    member _.OnCompleted() = ()
                    member _.OnError _ = reportFailure ()
                }

            /// Observe outgoing HttpClient requests only.
            let subscribe (listener: DiagnosticListener) =
                if listener.Name = "HttpHandlerDiagnosticListener" then
                    listener.Subscribe(observer (record write)) |> ignore

            DiagnosticListener.AllListeners.Subscribe(observer subscribe) |> ignore

namespace global

open Grace.CLI.Tests
open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.IO

/// Runs before Main in each grace.dll process the tests start, and points that process at the test's user directory. .NET
/// requires this exact type name outside any namespace. See DOTNET_STARTUP_HOOKS.
type internal StartupHook =
    /// Applies the user directory chosen by the test process. If that is refused it fails, so Main never runs.
    static member Initialize() : unit =
        TestUserDirectory.redirectChild ()
        CliRequestTrace.start ()

/// Gives the whole test run the throwaway user directory its launcher selected. NUnit applies a fixture outside any namespace
/// to every test, and runs it before the fixtures inside a namespace, so the hosted tests' Aspire host starts after the
/// redirect. Test discovery runs before this fixture. Until then runtimeconfig.json refuses every repository search, and asking
/// for the user directory fails.
[<SetUpFixture>]
type UserDirectorySetUp() =
    /// Records successful startup checks in this test assembly only. This says nothing about file access.
    static let mutable completedProfile: string option = None

    /// The profile this run created. It stays empty when Redirect refuses.
    let mutable claimed: string option = None

    /// Restores the temporary directory. It does nothing until Redirect has moved it.
    let mutable restoreTemporaryDirectory = ignore

    /// Lets diagnostics distinguish a claimed profile from a completed redirect.
    static member internal CompletedProfile = completedProfile

    /// Redirects this process before the first test. A missing or unsafe selection is refused before anything is created.
    [<OneTimeSetUp>]
    member _.Redirect() =
        completedProfile <- None
        TestUserDirectory.requireNoSearchYet ()

        let profile =
            Environment.GetEnvironmentVariable TestUserDirectory.VariableName
            |> Option.ofObj
            |> TestUserDirectory.claimSelected

        claimed <- Some profile
        ProfileCleanup.record profile "created"
        restoreTemporaryDirectory <- TestUserDirectory.redirectRun profile

        TestUserDirectory.checkStartupPaths profile (Path.Combine(profile, ".grace")) (Path.Combine(profile, "t"))
        completedProfile <- Some profile

    /// Removes this run's profile after the last test, unless it may still be needed. Profiles of interrupted runs stay until
    /// someone deletes them, because no test run can tell whether another run's child processes still use one. NUnit calls
    /// this even when Redirect failed, and then there is nothing to remove. A file that is still open keeps the rest of the profile, because
    /// tests share its temporary directory. The redirect and the search limit stay until the process exits.
    [<OneTimeTearDown>]
    member _.Remove() =
        restoreTemporaryDirectory ()

        match claimed with
        | None -> ()
        | Some profile ->
            let remove = TestUserDirectory.removeProfile (fun path -> Directory.Delete(path, true))
            let aspireRuns = Path.Combine(profile, Constants.GraceConfigDirectory, "aspire", "test-runs")

            ProfileCleanup.finish remove TestContext.CurrentContext.Result.FailCount aspireRuns profile
            |> Option.iter TestContext.Progress.WriteLine
