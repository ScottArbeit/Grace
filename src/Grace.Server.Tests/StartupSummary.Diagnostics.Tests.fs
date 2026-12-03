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

    /// Which Grace.Server startup a run reproduces.
    type Shape =
        /// A developer's DebugLocal run, with the Service Bus namespace set.
        | DebugLocal
        /// The hosted test run's Grace.Server, which reads the Service Bus namespace from its connection string.
        | Hosted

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
            ExitCode: int
            TimedOut: bool
            Exited: bool
            StdOut: string
            StdErr: string
            ListenerSawConnection: bool
            CopiedFiles: int
            SkippedOptionalAssets: int
            AppDllSha256: string
            Elapsed: TimeSpan
        }

    /// Names a fresh owned scratch root; removal accepts nothing else.
    let private ownedRootPattern = Regex("^grace-1199-contained-[0-9a-f]{32}$")

    /// The longest a contained startup may run before the test kills its process tree.
    let private deadline = TimeSpan.FromSeconds(45.0)

    /// Returns the SHA-256 of some bytes as lowercase hex.
    let sha256 (bytes: byte array) =
        Convert
            .ToHexString(SHA256.HashData(bytes))
            .ToLowerInvariant()

    /// Resolves a path inside a root and fails if it escapes the root.
    let private under (root: string) (relative: string) =
        let rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
        let fullPath = Path.GetFullPath(Path.Combine(rootPath, relative))

        if not (fullPath.StartsWith(rootPath + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) then
            invalidOp $"Path '{relative}' resolves outside '{rootPath}'."

        fullPath

    /// Fails if a path is a link, so a copy never follows one out of the build output.
    let private requireNoLink (path: string) =
        let info: FileSystemInfo = if Directory.Exists(path) then DirectoryInfo(path) else FileInfo(path)

        if
            info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || not (isNull info.LinkTarget)
        then
            invalidOp $"'{path}' is a link."

    /// Finds Grace.Server's build output for this test build's configuration and checks it is the build this test
    /// process loaded, so a run never uses a stale server.
    let private findServerBuildOutput () =
        let testOutput = DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
        let targetFramework = testOutput.Name
        let configuration = testOutput.Parent.Name
        let sourceRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
        let serverOutput = under sourceRoot (Path.Combine("Grace.Server", "bin", configuration, targetFramework))
        requireNoLink serverOutput

        let serverDll = Path.Combine(serverOutput, "Grace.Server.dll")
        let loadedDll = typeof<Application.Startup>.Assembly.Location

        if
            sha256 (File.ReadAllBytes(serverDll))
            <> sha256 (File.ReadAllBytes(loadedDll))
        then
            invalidOp $"Grace.Server build output '{serverOutput}' differs from the Grace.Server this test loaded; rebuild first."

        serverOutput

    /// Lists the files Grace.Server needs to run, from its deps.json: assemblies by file name, satellite resources by
    /// culture, runtime-specific assets by their relative path, and the deps and runtimeconfig metadata. Nothing else
    /// in the build output is copied: no appsettings, .env, or log file.
    let private listAppAssets (serverOutput: string) =
        let assets = ResizeArray<string * bool>()
        assets.Add("Grace.Server.deps.json", true)
        assets.Add("Grace.Server.runtimeconfig.json", true)

        use deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(serverOutput, "Grace.Server.deps.json")))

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
    /// optional assets the build output did not have.
    let private copyApp (serverOutput: string) (appDirectory: string) =
        let mutable copied = 0
        let mutable skipped = 0

        for relativePath, required in listAppAssets serverOutput do
            let source = under serverOutput relativePath

            if File.Exists(source) then
                requireNoLink source
                let destination = under appDirectory relativePath

                Directory.CreateDirectory(Path.GetDirectoryName(destination))
                |> ignore

                File.Copy(source, destination)
                copied <- copied + 1
            elif required then
                invalidOp $"Grace.Server build output is missing '{relativePath}'."
            else
                skipped <- skipped + 1

        copied, skipped

    /// Reads the tracked Grace.Server launch profile's environment, the values a developer's DebugLocal run uses.
    let private launchProfileEnvironment () =
        let launchSettings = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Properties", "launchSettings.json"))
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

    /// Removes an owned scratch root after checking it is one this module created directly under the temp directory.
    let removeRoot (root: string) =
        let fullRoot = Path.GetFullPath(root)
        let tempDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))

        if
            not (String.Equals(Path.GetDirectoryName(fullRoot), tempDirectory, StringComparison.OrdinalIgnoreCase))
            || not (ownedRootPattern.IsMatch(Path.GetFileName(fullRoot)))
        then
            invalidOp $"Refusing to remove '{fullRoot}', which is not an owned scratch root."

        if Directory.Exists(fullRoot) then
            requireNoLink fullRoot
            Directory.Delete(fullRoot, true)

    /// Runs the child, reading stdout and stderr together until it exits, and kills its process tree at the deadline.
    let private runChild (host: string) (appDll: string) (workingDirectory: string) (environment: (string * string) list) =
        task {
            let startInfo = ProcessStartInfo(host)
            startInfo.ArgumentList.Add(appDll)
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

            use child = new Process(StartInfo = startInfo)
            let stopwatch = Stopwatch.StartNew()

            if not (child.Start()) then
                invalidOp "The contained Grace.Server did not start."

            child.StandardInput.Close()
            let stdOutTask = child.StandardOutput.ReadToEndAsync()
            let stdErrTask = child.StandardError.ReadToEndAsync()
            use deadlineSource = new CancellationTokenSource(deadline)
            let mutable timedOut = false

            try
                do! child.WaitForExitAsync(deadlineSource.Token)
            with
            | :? OperationCanceledException ->
                timedOut <- true
                child.Kill(entireProcessTree = true)
                do! child.WaitForExitAsync()

            let! stdOut = stdOutTask
            let! stdErr = stdErrTask
            return child.ExitCode, timedOut, child.HasExited, stdOut, stdErr, stopwatch.Elapsed
        }

    /// Runs one contained Grace.Server startup and returns what it produced. The scratch root stays until removeRoot.
    let start (shape: Shape) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-1199-contained-{Guid.NewGuid():N}")
        Directory.CreateDirectory(root) |> ignore

        try
            let serverOutput = findServerBuildOutput ()

            // Program probes for .env three and four levels above its base directory; both land in owned folders.
            let chain = under root (Path.Combine("d1", "d2", "d3", "d4"))
            let appDirectory = under root (Path.Combine("d1", "d2", "d3", "d4", "app"))
            Directory.CreateDirectory(appDirectory) |> ignore

            let envProbePaths =
                [
                    under root (Path.Combine("d1", "d2", ".env"))
                    under root (Path.Combine("d1", ".env"))
                ]

            let owned name =
                let path = under root name
                Directory.CreateDirectory(path) |> ignore
                path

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
            let secretsDirectory = under appDataDirectory (Path.Combine("Microsoft", "UserSecrets", secretsId))

            Directory.CreateDirectory(secretsDirectory)
            |> ignore

            let copiedFiles, skippedOptionalAssets = copyApp serverOutput appDirectory
            requireNoLink chain

            for path in envProbePaths do
                if File.Exists(path) || Directory.Exists(path) then
                    invalidOp $"An .env probe path exists in the owned root: '{path}'."

            let appDll = Path.Combine(appDirectory, "Grace.Server.dll")
            let appDllSha256 = sha256 (File.ReadAllBytes(appDll))
            let dotnetRoot, host = findDotnetHost ()

            // Every synthetic service endpoint is this listener, which never accepts; a connection attempt shows up as
            // a pending connection.
            let listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()

            try
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port
                let loopback = $"127.0.0.1:{port}"
                let listenAddressFile = Path.Combine(tempDirectory, "listen-address.txt")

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
                        yield! launchProfileEnvironment ()
                        "ASPNETCORE_URLS", "http://127.0.0.1:0"
                        yield! graceEnvironment
                    ]

                let exitCode, timedOut, exited, stdOut, stdErr, elapsed =
                    (runChild host appDll workingDirectory environment)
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
                    ExitCode = exitCode
                    TimedOut = timedOut
                    Exited = exited
                    StdOut = stdOut
                    StdErr = stdErr
                    ListenerSawConnection = listener.Pending()
                    CopiedFiles = copiedFiles
                    SkippedOptionalAssets = skippedOptionalAssets
                    AppDllSha256 = appDllSha256
                    Elapsed = elapsed
                }
            finally
                listener.Stop()
        with
        | _ ->
            removeRoot root
            reraise ()

    /// The exit code Program.main's -1 becomes on this OS.
    let expectedExitCode = if OperatingSystem.IsWindows() then -1 else 255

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
        Directory.EnumerateFiles(run.Root, "*", SearchOption.AllDirectories)
        |> Seq.filter (fun path ->
            not (
                path.StartsWith(
                    run.AppDirectory
                    + string Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase
                )
            ))
        |> Seq.sort
        |> Seq.map (fun path -> Path.GetRelativePath(run.Root, path), File.ReadAllText(path))
        |> Seq.toList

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
            "stdout", run.StdOut
            "stderr", run.StdErr
            yield! ownedFiles run
        ]

    /// Describes a run for the test log once it has passed its secret checks, with the owned root shown as <R>.
    let describeEvidence (run: Run) =
        let sanitize (text: string) = text.Replace(run.Root, "<R>")
        let builder = StringBuilder()
        let line (text: string) = builder.AppendLine(sanitize text) |> ignore

        line
            $"Contained Grace.Server startup failure, shape {run.Shape}: exit code {run.ExitCode}, timed out {run.TimedOut}, exited {run.Exited}, elapsed {run.Elapsed.TotalSeconds:n1}s."

        line
            $"Copied {run.CopiedFiles} allowlisted build files ({run.SkippedOptionalAssets} optional assets absent); Grace.Server.dll SHA-256 {run.AppDllSha256}."

        line
            $"stdout SHA-256 {sha256 (Encoding.UTF8.GetBytes(run.StdOut))}; stderr SHA-256 {sha256 (Encoding.UTF8.GetBytes(run.StdErr))}; listener saw a connection: {run.ListenerSawConnection}."

        line "--- stdout ---"
        line run.StdOut
        line "--- stderr ---"
        line run.StdErr

        for path, text in ownedFiles run do
            line $"--- owned file {path}: {text.Length} chars, SHA-256 {sha256 (Encoding.UTF8.GetBytes(text))} ---"
            line text

        builder.ToString()

    /// Checks one contained run: it stopped at the controlled ConfigureServices error after writing the summary once,
    /// reached no service, read no .env or user secret, and showed no secret anywhere it wrote.
    let assertControlledStop (run: Run) =
        let summary = expectedSummary run
        let stdOut = run.StdOut

        Assert.That(secretHits (allCaptures run), Is.Empty, "No captured output or owned file shows a synthetic secret.")
        Assert.That(run.TimedOut, Is.False, "Startup ended before the deadline.")
        Assert.That(run.Exited, Is.True, "The contained process exited.")
        Assert.That(run.ExitCode, Is.EqualTo(expectedExitCode), "Program.main returned its startup-failure code.")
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
            Assert.That(File.Exists(path), Is.False)

        Assert.That(count "Loading environment variables from" stdOut, Is.EqualTo(0), "Program loaded no .env file.")
        Assert.That(Directory.Exists(run.SecretsDirectory), Is.True)
        Assert.That(Directory.EnumerateFileSystemEntries(run.SecretsDirectory), Is.Empty, "The owned user-secrets folder stayed empty.")

        Assert.That(
            Directory.EnumerateFiles(run.AppDataDirectory, "*", SearchOption.AllDirectories),
            Is.Empty,
            "Nothing was written under the owned AppData folder."
        )

        Assert.That(run.ListenerSawConnection, Is.False, "No synthetic service endpoint was contacted.")
        Assert.That(File.Exists(run.ListenAddressFile), Is.False, "Grace.Server never bound a listener.")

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
            + run.StdOut
            + Environment.NewLine
            + run.StdErr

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
            ContainedGraceServer.toLines run.StdOut
            @ ContainedGraceServer.toLines run.StdErr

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
            ContainedGraceServer.toLines run.StdOut
            @ ContainedGraceServer.toLines run.StdErr

        let sources: AspireTestHost.FixtureDiagnostics.HttpReadinessFailureSources =
            {
                DescribeState = fun () -> $"Contained child capture, not Aspire ingestion: Grace.Server exited with code {run.ExitCode}."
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
