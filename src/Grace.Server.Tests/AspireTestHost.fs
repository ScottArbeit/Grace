namespace Grace.Server.Tests

open Aspire.Hosting
open Aspire.Hosting.ApplicationModel
open Aspire.Hosting.Testing
open Aspire.Hosting.Azure
open global.Azure.Storage
open global.Azure.Storage.Blobs
open Azure.Messaging.ServiceBus
open Azure.Messaging.ServiceBus.Administration
open Grace.Shared
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NUnit.Framework
open System
open System.Collections.Generic
open System.Data.Common
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Net.Http
open System.Net.Security
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Grace.Types
open Grace.Types.ManifestContributionAccounting
open Grace.Shared.Utilities

/// A test run this process started: its id, and whether its cleanup may remove leftover containers by name. The choice is
/// read once, when the run starts.
type TestRun = { Id: string; RemoveContainersByName: bool }

/// Captures test host state values used by the test suite.
type TestHostState =
    {
        App: DistributedApplication
        Client: HttpClient
        GraceServerBaseAddress: string
        CosmosConnectionString: string
        CosmosDatabaseName: string
        CosmosContainerName: string
        ServiceBusConnectionString: string
        ServiceBusTopic: string
        ServiceBusServerSubscription: string
        ServiceBusTestSubscription: string
        /// The run whose containers and folder stopping this host cleans up, or None for a borrowed host.
        Run: TestRun option
    }

/// Captures the command result and fresh Aspire resource snapshot for one pinned Redis restart.
type RedisRestartCommandObservation =
    {
        PostCommandResourceEventObserved: bool
        PreCommandStartTimestamp: string
        PostCommandStartTimestamp: string
        PostCommandState: string
        PostCommandHealth: string
    }

/// Captures the ordered resource and HTTP observations produced by one deliberate Grace.Server restart.
type GraceServerRestartEvidence =
    {
        CommandStartedAt: DateTimeOffset
        CommandCompletedAt: DateTimeOffset
        NonReadyEventObservedAt: DateTimeOffset
        NonReadyResourceState: string
        NonReadyHealthStatus: string
        ResourceEventObservedAt: DateTimeOffset
        ResourceState: string
        HttpReadyObservedAt: DateTimeOffset
    }

/// Groups shared helpers for aspire test host.
module AspireTestHost =
    do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> Environment.ExitCode <- 0)

    let private graceServerResourceName = "grace-server"
    let private azuriteResourceName = "azurite"
    let private redisResourceName = "redis"
    let private sqlServerResourceName = "operations-sql"

    /// Raised when the SQL Server container exits during test startup.
    type internal SqlServerExitedException(message: string, innerException: exn) =
        inherit Exception(message, innerException)

    let private descriptionClearPreAppendTestGatePortEnvironmentVariable = "GRACE_TEST_DESCRIPTION_CLEAR_PRE_APPEND_PORT"

    /// The one repository whose Library wakes the hosted server makes fail, so a test can prove a broker failure never
    /// fails a change. Every other repository's wakes are sent normally.
    let libraryWakeFaultRepositoryId = Guid.Parse("5b1f0c3e-6a52-4d7e-9a0f-1c2b3d4e5f60")

    /// The one repository where the hosted server commits a storage meter write and then reports it as failed, so a
    /// test can prove a lost acknowledgement is retried and the bytes are counted once (#1181). Each test run picks its
    /// own, because operations SQL can outlive a run and already hold storage changes for an earlier run's repository.
    let lostStorageAcknowledgementRepositoryId = Guid.NewGuid()

    /// The one repository whose first Branch LogicalDeleted sends the hosted server reports as refused by Service Bus,
    /// so a test can prove the Branch's physical-deletion reminder sends the event again (#1405). Each run picks its own.
    let branchDeletionSendFaultRepositoryId = Guid.NewGuid()

    /// The one repository whose Branch LogicalDeleted events each server process refuses only on its first send, so the
    /// shared restart scenario can let the real reminder service send the event again (#1405). Each run picks its own.
    let branchDeletionSendFaultRestartRepositoryId = Guid.NewGuid()

    /// The one repository whose Branch LogicalDeleted events each server process refuses only on its first send, so a
    /// test can let the real reminder service recover a delete after its References' retention has run out (#1405,
    /// decision 13A). Each run picks its own.
    let branchDeletionSendFaultExpiredRetentionRepositoryId = Guid.NewGuid()

    /// The one repository where the hosted server finds the first finished Library upload it checks past its window, so
    /// a test can prove an expired save is prepared again and syncs without waiting an hour (#1276).
    let libraryUploadExpiredRepositoryId = Guid.Parse("7d3a9e21-5c4b-4f86-b0d2-9e1f6a3c8b57")

    /// The one repository where the hosted server finds the second finished Library upload it checks past its window, so
    /// a test can expire an edit of a file the first upload created (#1145).
    let libraryUploadSecondExpiredRepositoryId = Guid.Parse("c4e81f36-29ad-4b70-9e5c-71f0a2d8b3e9")

    /// The one repository where the hosted server finds the first finished Library upload it checks, whether by a
    /// prepare or a submit, past its window, so a test can prepare an upload again after its window passed (#1145).
    let libraryUploadPreparedAgainRepositoryId = Guid.Parse("5b0f7c42-e8d1-4a96-bc37-0d2e94a1f6c8")

    /// The one repository where the hosted server finds the first finished Library upload it checks past its window, so
    /// a test can prepare a save again after its window passed and have its submit rejected for another reason (#1145).
    let libraryUploadRejectedAfterExpiryRepositoryId = Guid.Parse("e2a94d17-6c3b-4f58-a0d9-38b7c51e2f64")

    let private sharedStateLock = new SemaphoreSlim(1, 1)
    let mutable private sharedState: TestHostState option = None
    let mutable private sharedDescriptionClearPreAppendTestGate: (int * TcpListener) option = None
    let mutable private sharedDescriptionClearPreAppendTestGatePort: int option = None
    let mutable private sharedBootstrapUserId: string option = None

    /// Set when a restart left the shared Grace.Server without HTTP readiness, so later fixtures fail with that cause
    /// instead of reusing a host that may be down.
    let mutable private sharedServerUnready: string option = None

    /// Returns why the shared Grace.Server is unusable after a failed restart, if it is.
    let internal currentSharedServerUnready () = sharedServerUnready

    /// The failure later fixtures, tests and requests report once the shared Grace.Server is unusable.
    let private unusableSharedServerMessage (reason: string) = $"The shared Grace.Server is not usable. {reason}"

    /// Refuses every request once a restart has left the shared Grace.Server unready, so a client created earlier, such
    /// as the namespace setup's cached Client, never sends to a host that may be down. Both HttpClient entry points,
    /// SendAsync and the synchronous Send, pass the same check.
    type SharedServerUnreadyGuard(isUnready: unit -> string option, inner: HttpMessageHandler) =
        inherit DelegatingHandler(inner)

        /// Returns the refusal for a request while the shared host is unusable.
        member private _.Refusal() =
            isUnready ()
            |> Option.map (fun reason -> InvalidOperationException(unusableSharedServerMessage reason))

        /// Fails the request with the recorded cause, or sends it when the shared host is usable.
        override this.SendAsync(request, cancellationToken) =
            match this.Refusal() with
            | Some refusal -> Task.FromException<HttpResponseMessage>(refusal)
            | None -> ``base``.SendAsync(request, cancellationToken)

        /// Throws the recorded cause, or sends the request synchronously when the shared host is usable.
        override this.Send(request, cancellationToken) =
            match this.Refusal() with
            | Some refusal -> raise refusal
            | None -> ``base``.Send(request, cancellationToken)

    /// Returns why a test must not run: only tests in the hosted namespace are refused, and only while the shared
    /// Grace.Server is unusable.
    let hostedTestRefusal (testFullName: string) (unready: string option) =
        if testFullName.StartsWith("Grace.Server.Tests.", StringComparison.Ordinal) then
            unready |> Option.map unusableSharedServerMessage
        else
            None

    /// The contributor-owned work setting Grace.Server reads at its next start, or None to leave it out of the server's
    /// environment. Hosted runs turn it on, so Visibility tests can create contributor-owned work; a gate-closed test
    /// restarts the server with it off or unset (Issue #1248).
    let mutable private contributorOwnedWorkEnabledAtStart = Some true

    /// Missing provider and container settings stay unset. Without a synthetic secrets file, use the run's empty APPDATA.
    let private usualStartupSettings: string option * string option * string option = Some "AzureServiceBus", None, None
    let mutable private startupSettings = usualStartupSettings

    /// Stops the active test-only description-clear listener before a subsequent test creates a fresh listener for the same run port.
    let private stopDescriptionClearPreAppendTestGate () =
        match sharedDescriptionClearPreAppendTestGate with
        | Some(_, listener) ->
            sharedDescriptionClearPreAppendTestGate <- None
            listener.Stop()
        | None -> ()

    /// Clears all test-only description-clear listener state when its host run can no longer use the injected port.
    let private resetDescriptionClearPreAppendTestGate () =
        stopDescriptionClearPreAppendTestGate ()
        sharedDescriptionClearPreAppendTestGatePort <- None

    /// Starts the loopback listener used only by a hosted description-clear overlap test.
    let private startDescriptionClearPreAppendTestGate (port: int) =
        let listener = new TcpListener(IPAddress.Loopback, port)
        listener.Start(2)
        let boundPort = (listener.LocalEndpoint :?> IPEndPoint).Port
        sharedDescriptionClearPreAppendTestGatePort <- Some boundPort
        sharedDescriptionClearPreAppendTestGate <- Some(boundPort, listener)
        boundPort, listener

    let private isCi =
        match Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), Environment.GetEnvironmentVariable("CI") with
        | value, _ when not (String.IsNullOrWhiteSpace value) -> true
        | _, value when not (String.IsNullOrWhiteSpace value) -> true
        | _ -> false

    /// Gets timeout from the running test server.
    let private getTimeout (local: TimeSpan) (ci: TimeSpan) = if isCi then ci else local

    let private defaultWaitTimeout = getTimeout (TimeSpan.FromMinutes(5.0)) (TimeSpan.FromMinutes(3.0))

    // Allow one more minute after the first progress report, the same time we allow for collecting its logs.
    let private startReportTimeout = TimeSpan.FromMinutes 1.0
    let private dependencyWaitTimeout = defaultWaitTimeout + startReportTimeout

    /// Defines log progress behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private logProgress (message: string) =
        let progressMessage = $"Grace.Server.Tests progress: {message}"

        TestContext.Progress.WriteLine(progressMessage)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(progressMessage)
        Console.Error.Flush()

    /// Normalizes a deliberate Grace.Server restart context for diagnostic progress messages.
    let private normalizeRestartContext (restartContext: string) =
        if String.IsNullOrWhiteSpace restartContext then
            "unspecified test operation"
        else
            restartContext.Trim()

    /// Resolves the deliberate restart context when the wait is for the Grace.Server Aspire resource.
    let private tryGetGraceServerRestartContext (resourceName: string) (restartContext: string option) =
        match restartContext with
        | Some context when resourceName.Equals(graceServerResourceName, StringComparison.OrdinalIgnoreCase) -> Some(normalizeRestartContext context)
        | _ -> None

    /// Formats the progress message emitted before waiting for an Aspire resource to become healthy.
    let private formatResourceHealthWaitStartProgress (resourceName: string) (restartContext: string option) =
        match tryGetGraceServerRestartContext resourceName restartContext with
        | Some context -> $"intentional Grace.Server restart '{context}': waiting for resource '{resourceName}' to become healthy."
        | None -> $"waiting for resource '{resourceName}' to become healthy."

    /// Formats the progress message emitted after an Aspire resource reports healthy.
    let private formatResourceHealthWaitHealthyProgress (resourceName: string) (restartContext: string option) =
        match tryGetGraceServerRestartContext resourceName restartContext with
        | Some context -> $"resource '{resourceName}' recovered after intentional Grace.Server restart '{context}'."
        | None -> $"resource '{resourceName}' is healthy."

    /// Defines ensure bootstrap compatible behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private ensureBootstrapCompatible (bootstrapUserId: string) =
        match sharedBootstrapUserId with
        | None -> ()
        | Some existing when String.IsNullOrWhiteSpace bootstrapUserId ->
            if not (String.IsNullOrWhiteSpace existing) then
                Console.WriteLine($"Aspire test host already started with bootstrap user '{existing}'. Ignoring empty bootstrap request.")
        | Some existing when existing.Equals(bootstrapUserId, StringComparison.OrdinalIgnoreCase) -> ()
        | Some existing ->
            raise (
                InvalidOperationException(
                    $"Aspire test host already started with bootstrap user '{existing}'. Requested '{bootstrapUserId}' cannot be applied without restarting the host."
                )
            )

    /// Gets resource from the running test server.
    let private getResource (app: DistributedApplication) (resourceName: string) =
        let model = app.Services.GetRequiredService<DistributedApplicationModel>()

        model.Resources
        |> Seq.tryFind (fun resource -> resource.Name = resourceName)
        |> Option.defaultWith (fun () -> failwith $"Resource '{resourceName}' not found in distributed application model.")

    /// Tries to resolve find resource name without failing the caller.
    let private tryFindResourceName<'T when 'T :> IResource> (app: DistributedApplication) =
        let model = app.Services.GetRequiredService<DistributedApplicationModel>()

        model.Resources
        |> Seq.tryFind (fun resource -> resource :? 'T)
        |> Option.map (fun resource -> resource.Name)

    /// Tries to resolve find resource by name without failing the caller.
    let private tryFindResourceByName (app: DistributedApplication) (resourceName: string) =
        let model = app.Services.GetRequiredService<DistributedApplicationModel>()

        model.Resources |> Seq.tryFind (fun resource -> resource.Name = resourceName)

    /// Gets endpoint name from the running test server.
    let private getEndpointName (app: DistributedApplication) (resourceName: string) =
        let resource = getResource app resourceName
        let resourceWithEndpoints = resource :?> IResourceWithEndpoints
        let endpoints = resourceWithEndpoints.GetEndpoints() |> Seq.toList

        /// Defines by scheme behavior for the surrounding tests used by the server integration aspire Test Host scenario.
        let byScheme scheme =
            endpoints
            |> List.tryFind (fun endpoint -> endpoint.EndpointAnnotation.UriScheme.Equals(scheme, StringComparison.OrdinalIgnoreCase))

        match byScheme "http" |> Option.orElseWith (fun () -> byScheme "https") with
        | Some endpoint -> endpoint.EndpointAnnotation.Name
        | None ->
            match endpoints with
            | first :: _ -> first.EndpointAnnotation.Name
            | [] -> failwith $"No endpoints found for resource '{resourceName}'."

    /// Gets environment variables from the running test server.
    let private getEnvironmentVariablesAsync (app: DistributedApplication) (resourceName: string) =
        task {
            let resource = getResource app resourceName
            let loggerFactory = app.Services.GetRequiredService<ILoggerFactory>()
            let logger = loggerFactory.CreateLogger("AspireTestHost.ExecutionConfiguration")
            let executionContext = DistributedApplicationExecutionContext(DistributedApplicationOperation.Run)

            let! configuration =
                ExecutionConfigurationBuilder.Create(resource).WithEnvironmentVariablesConfig().BuildAsync(executionContext, logger, CancellationToken.None)

            if not (isNull configuration.Exception) then
                raise configuration.Exception

            let env = configuration.EnvironmentVariables

            return env |> Seq.map (fun kvp -> kvp.Key, string kvp.Value) |> Map.ofSeq
        }

    /// Defines describe resource state behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private describeResourceState (notificationService: ResourceNotificationService) (resourceName: string) =
        let mutable resourceEvent = Unchecked.defaultof<ResourceEvent>

        if notificationService.TryGetCurrentState(resourceName, &resourceEvent) then
            let snapshot = resourceEvent.Snapshot

            let healthReports =
                snapshot.HealthReports
                |> Seq.map (fun report ->
                    let status = if report.Status.HasValue then report.Status.Value.ToString() else "Unknown"

                    let description = if String.IsNullOrWhiteSpace report.Description then "" else report.Description

                    let exceptionText =
                        if String.IsNullOrWhiteSpace report.ExceptionText then
                            ""
                        else
                            report.ExceptionText

                    $"{report.Name}={status}: {description} {exceptionText}".Trim())
                |> String.concat "; "

            $"State={snapshot.State}; Health={snapshot.HealthStatus}; ExitCode={snapshot.ExitCode}; HealthReports=[{healthReports}]"
        else
            "State unavailable."

    /// Checks whether a resource's process or container has exited.
    let private hasExited (notificationService: ResourceNotificationService) (resourceName: string) =
        let mutable resourceEvent = Unchecked.defaultof<ResourceEvent>

        notificationService.TryGetCurrentState(resourceName, &resourceEvent)
        && not (isNull resourceEvent.Snapshot.State)
        && resourceEvent.Snapshot.State.Text = KnownResourceStates.Exited

    /// Gets resource logs from the running test server. Aspire files the logs of a process or container under a generated
    /// instance name, so this looks them up by the resource instead of by its name.
    let private getResourceLogsAsync (app: DistributedApplication) (resourceName: string) =
        task {
            let loggerService = app.Services.GetRequiredService<ResourceLoggerService>()
            let lines = ResizeArray<string>()
            use cts = new CancellationTokenSource(TimeSpan.FromSeconds(10.0))

            let logs =
                app.Services.GetRequiredService<DistributedApplicationModel>().Resources
                |> Seq.find (fun resource -> resource.Name = resourceName)
                |> loggerService.GetAllAsync

            let enumerator = logs.GetAsyncEnumerator(cts.Token)

            try
                let mutable keepGoing = true

                while keepGoing do
                    let! hasNext = enumerator.MoveNextAsync().AsTask()

                    if hasNext then
                        let batch = enumerator.Current

                        for line in batch do
                            lines.Add(line.Content)
                    else
                        keepGoing <- false
            finally
                enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult()

            return lines |> Seq.toList
        }

    /// Captures process result values used by the test suite.
    type internal ProcessResult = { ExitCode: int option; StdOut: string; StdErr: string; TimedOut: bool; Error: string option }

    /// Labels what a process wrote to each of its streams, and leaves out a stream it wrote nothing to.
    let private formatProcessOutput (result: ProcessResult) =
        [
            if not (String.IsNullOrWhiteSpace result.StdOut) then
                $"stdout:{Environment.NewLine}{result.StdOut.TrimEnd()}"
            if not (String.IsNullOrWhiteSpace result.StdErr) then
                $"stderr:{Environment.NewLine}{result.StdErr.TrimEnd()}"
        ]
        |> String.concat Environment.NewLine

    /// Formats a failed process result with its bounded diagnostics.
    let private formatProcessFailure (label: string) (result: ProcessResult) =
        if result.TimedOut then
            match result.Error with
            | Some detail -> $"{label} timed out. {detail}"
            | None -> $"{label} timed out."
        else
            let exitCode = result.ExitCode |> Option.map string |> Option.defaultValue "<unknown>"

            let details = formatProcessOutput result

            match result.Error with
            | Some errorMessage -> $"{label} failed: {errorMessage}"
            | None when not (String.IsNullOrWhiteSpace details) -> $"{label} exited with {exitCode}.{Environment.NewLine}{details}"
            | None -> $"{label} exited with {exitCode}."

    /// Preserves fixture lifecycle and command failures for focused no-Aspire regression proof.
    module internal FixtureLifecycle =

        /// Rejects any process result that does not prove a successful command exit.
        let requireProcessSuccess label result =
            if result.ExitCode <> Some 0 then
                invalidOp (formatProcessFailure label result)

        /// Attempts application disposal and Docker cleanup before reporting all lifecycle failures.
        let cleanupAsync (disposeAsync: unit -> Task<unit>) (cleanupDockerAsync: unit -> Task<unit>) =
            task {
                let failures = ResizeArray<Exception>()

                try
                    do! disposeAsync ()
                with ex ->
                    failures.Add ex

                try
                    do! cleanupDockerAsync ()
                with ex ->
                    failures.Add ex

                if failures.Count > 0 then
                    raise (AggregateException("The isolated Aspire measurement host did not clean up completely.", failures))
            }

    /// The Windows calls that let one command own every process it starts.
    module private JobObjects =

        /// Creates a job object. Its handle isn't inherited, so only this process can use it.
        [<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)>]
        extern nativeint CreateJobObjectW(nativeint attributes, string name)

        /// Puts a process in a job. Every process it starts from then on is in the job too.
        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern bool AssignProcessToJobObject(nativeint job, nativeint proc)

        /// Stops every process in a job, and no other.
        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern bool TerminateJobObject(nativeint job, uint32 exitCode)

        /// Closes a job's handle.
        [<DllImport("kernel32.dll", SetLastError = true)>]
        extern bool CloseHandle(nativeint handle)

    /// Starts one command and stops the processes that belong to it. On Windows the command joins a job of its own before
    /// it runs, so the job holds everything it starts, even after the parent in between has exited. Nothing is looked up by
    /// name or process id. Linux can't start a process suspended and has no job, and a child whose parent has exited can only
    /// be named by an id that may belong to someone else by then. There only the processes .NET can still reach from the
    /// command are stopped.
    type private OwnedCommand(proc: Process) =
        let job =
            if OperatingSystem.IsWindows() then
                JobObjects.CreateJobObjectW(0n, null)
            else
                0n

        do
            if OperatingSystem.IsWindows() && job = 0n then
                raise (Win32Exception(Marshal.GetLastWin32Error()))

        /// Starts the command, and reports whether it started. A command that can't join its job never runs.
        member _.Start() =
            if OperatingSystem.IsWindows() then
                proc.StartInfo.StartSuspended <- true

            let started = proc.Start()

            if started && OperatingSystem.IsWindows() then
                try
                    if not (JobObjects.AssignProcessToJobObject(job, proc.Handle)) then
                        raise (Win32Exception(Marshal.GetLastWin32Error()))

                    proc.SafeHandle.Resume()
                with _ ->
                    proc.Kill()
                    reraise ()

            started

        /// Asks the system to stop the command and the processes that belong to it.
        member _.Stop() =
            if OperatingSystem.IsWindows() then
                JobObjects.TerminateJobObject(job, 1u) |> ignore
            else
                try
                    proc.Kill(true)
                with _ ->
                    ()

        interface IDisposable with
            /// Stops whatever is still in the job, then closes it.
            member this.Dispose() =
                if OperatingSystem.IsWindows() then
                    this.Stop()
                    JobObjects.CloseHandle job |> ignore

    /// Runs a process and captures everything it writes. If it hasn't exited and closed both of its streams within
    /// `timeout`, stops it and the processes that belong to it, and says so if something still holds a stream open.
    let internal runProcessAsync (fileName: string) (arguments: string) (timeout: TimeSpan) =
        task {
            try
                let startInfo = ProcessStartInfo(fileName, arguments)
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.UseShellExecute <- false
                startInfo.CreateNoWindow <- true

                use proc = new Process()
                proc.StartInfo <- startInfo
                use command = new OwnedCommand(proc)

                if not (command.Start()) then
                    return { ExitCode = None; StdOut = ""; StdErr = ""; TimedOut = false; Error = Some "Failed to start process." }
                else
                    // Read while the process runs. One that fills a pipe nobody reads waits forever.
                    let stdOut = proc.StandardOutput.ReadToEndAsync()
                    let stdErr = proc.StandardError.ReadToEndAsync()
                    let finished = Task.WhenAll(stdOut, stdErr, proc.WaitForExitAsync())
                    let! completed = Task.WhenAny(finished, Task.Delay(timeout))

                    if completed <> finished then
                        command.Stop()

                        // The streams close once every process that holds them has gone.
                        let! closed = Task.WhenAny(finished, Task.Delay(TimeSpan.FromSeconds(5.0)))

                        let leftover =
                            if closed = finished then
                                None
                            else
                                Some "A process it started still has its output open."

                        return { ExitCode = None; StdOut = ""; StdErr = ""; TimedOut = true; Error = leftover }
                    else
                        do! finished
                        let! stdOut = stdOut
                        let! stdErr = stdErr

                        return { ExitCode = Some proc.ExitCode; StdOut = stdOut; StdErr = stdErr; TimedOut = false; Error = None }
            with ex ->
                return { ExitCode = None; StdOut = ""; StdErr = ""; TimedOut = false; Error = Some ex.Message }
        }

    /// Tries to resolve get environment value without failing the caller.
    let private tryGetEnvironmentValue name =
        match Environment.GetEnvironmentVariable(name) with
        | value when String.IsNullOrWhiteSpace value -> None
        | value -> Some value

    /// Names what one test host owns, so its cleanup never removes another live run's containers or state.
    module internal TestRunResources =

        /// The container name prefixes the AppHost gives test emulators; each test container ends in `-{runId}`.
        let containerPrefixes = [ "cosmosdb-emulator"; "azurite"; "redis"; "operations-sql" ]

        /// The test host that owns a run. A process id means something only in the process-id space it came from, and
        /// one Docker engine can serve test hosts from several: Windows and each WSL distribution share Docker Desktop.
        type RunOwner = { ProcessScope: string; ProcessId: int }

        /// Shortens a description of a process-id space to the 8 hex characters a run id carries.
        let processScopeOf (identity: string) =
            Convert.ToHexString(Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes identity)).Substring(0, 8).ToLowerInvariant()

        /// Describes this test host's process-id space. On Linux that is the PID namespace for this boot, so WSL
        /// distributions and containers differ from each other and from Windows. A Linux host that can't read its
        /// namespace gets a scope of its own, so no other run ever judges its process ids.
        let private describeLocalProcessScope () =
            if OperatingSystem.IsLinux() then
                let tryRead (read: unit -> string) =
                    try
                        read ()
                    with _ ->
                        null

                let pidNamespace = tryRead (fun () -> FileInfo("/proc/self/ns/pid").LinkTarget)

                let bootId = tryRead (fun () -> File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim())

                if String.IsNullOrEmpty pidNamespace || String.IsNullOrEmpty bootId then
                    $"linux/unknown/{Guid.NewGuid():N}"
                else
                    $"linux/{pidNamespace}/{bootId}"
            elif OperatingSystem.IsWindows() then
                $"windows/{Environment.MachineName}"
            else
                $"{Environment.OSVersion.Platform}/{Environment.MachineName}"

        /// This test host's process-id space.
        let localProcessScope = lazy (processScopeOf (describeLocalProcessScope ()))

        /// What a run id says about its run: the test host that owns it, and when it started.
        type RunIdentity = { Owner: RunOwner; StartedAt: DateTimeOffset }

        /// Builds a run id that names its owning test host and start time, so a later run can tell orphans from live
        /// runs. The start time is Unix seconds in 8 hex characters. The id keeps 12 hex characters of the GUID, because
        /// Aspire caps resource names at 64 and `cosmosdb-emulator-` comes first.
        let newRunId (owner: RunOwner) (startedAt: DateTimeOffset) (runGuid: Guid) =
            let started = startedAt.ToUnixTimeSeconds().ToString("x8")
            let runPart = runGuid.ToString("N").Substring(0, 12)
            $"{owner.ProcessId}-{owner.ProcessScope}-{started}-{runPart}"

        let private runIdPattern = Regex(@"^(\d+)-([0-9a-f]{8})-([0-9a-f]{8})-[0-9a-f]{12}$", RegexOptions.CultureInvariant)

        /// Returns what a run id says about its run, or None for an id that doesn't name its owner and start time.
        let tryIdentity (runId: string) =
            let runIdMatch = runIdPattern.Match runId

            match runIdMatch.Success, Int32.TryParse runIdMatch.Groups[1].Value with
            | true, (true, processId) ->
                Some
                    {
                        Owner = { ProcessScope = runIdMatch.Groups[2].Value; ProcessId = processId }
                        StartedAt = DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(runIdMatch.Groups[3].Value, 16))
                    }
            | _ -> None

        /// Returns the run id at the end of a test container's name, or None for any other container.
        let tryRunIdOfContainer (name: string) =
            containerPrefixes
            |> List.tryPick (fun prefix ->
                if name.StartsWith(prefix + "-", StringComparison.Ordinal) then
                    Some(name.Substring(prefix.Length + 1))
                else
                    None)

        /// Returns the containers one run created, which its teardown removes.
        let ownedBy (runId: string) (names: string seq) =
            names
            |> Seq.filter (fun name -> tryRunIdOfContainer name = Some runId)
            |> Seq.toList

        /// Names this test host as a run's owner.
        let currentOwner () = { ProcessScope = localProcessScope.Value; ProcessId = Environment.ProcessId }

        /// Starts a run owned by this process and records its container removal choice. Removal matches names only, so a
        /// caller sharing a Docker engine can opt out with GRACE_TEST_DOCKER_CLEANUP=0. Any other value keeps it on.
        let startRun () : TestRun =
            {
                Id = newRunId (currentOwner ()) DateTimeOffset.UtcNow (Guid.NewGuid())
                RemoveContainersByName = Environment.GetEnvironmentVariable "GRACE_TEST_DOCKER_CLEANUP" <> "0"
            }

    /// The Docker cleanup and Azure topic calls a run makes, so offline tests can record them instead of making them.
    type internal RunOperations =
        {
            /// Creates a Service Bus topic and its subscriptions, given its connection string, name and server subscription,
            /// and reports the topic as acquired once it exists.
            CreateTopicAsync: string -> string -> string -> (unit -> unit) -> Task<unit>
            /// Runs one Docker CLI command, given its arguments.
            RunDockerAsync: string -> Task<ProcessResult>
            /// Deletes a Service Bus topic, given its connection string and name.
            DeleteTopicAsync: string -> string -> Task<unit>
        }

    /// Lists the name of every container Docker knows on this machine.
    let private listDockerContainerNamesAsync (operations: RunOperations) =
        task {
            let! listResult = operations.RunDockerAsync "ps -a --format \"{{.Names}}\""
            FixtureLifecycle.requireProcessSuccess "Docker cleanup list" listResult

            return
                listResult.StdOut.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList
        }

    /// Removes the named containers and reports every one that could not be removed.
    let private removeDockerContainersAsync (operations: RunOperations) (names: string list) =
        task {
            let failures = ResizeArray<Exception>()

            for name in names do
                let! result = operations.RunDockerAsync $"rm -f {name}"

                try
                    FixtureLifecycle.requireProcessSuccess $"Docker cleanup ({name})" result

                    if not (String.IsNullOrWhiteSpace result.StdOut) then
                        Console.WriteLine($"Docker cleanup: removed {name}.")
                with ex ->
                    failures.Add ex

            if failures.Count > 0 then
                raise (AggregateException("One or more Grace integration containers could not be removed.", failures))
        }

    /// Deletes run folders. The coordinator retries stale directories that could not be deleted.
    let private removeRunFolders (folders: string list) =
        for folder in folders do
            try
                if Directory.Exists folder then
                    Directory.Delete(folder, true)
                    Console.WriteLine($"Test run cleanup: removed {folder}.")
            with ex ->
                Console.WriteLine($"Test run cleanup: could not remove {folder}: {ex.Message}")

    /// Removes this run's leftover containers by name when asked, then deletes its folder even if Docker failed.
    let private cleanupTestRunAsync (operations: RunOperations) (run: TestRun) (removeContainers: bool) =
        task {
            try
                if removeContainers then
                    let! names = listDockerContainerNamesAsync operations
                    do! removeDockerContainersAsync operations (TestRunResources.ownedBy run.Id names)
            finally
                removeRunFolders [ Program.GetTestRunStateRoot run.Id ]
        }

    /// Formats log tail for diagnostics.
    let private formatLogTail (label: string) (lines: string list) (maxLines: int) =
        let tail =
            lines
            |> List.rev
            |> List.truncate maxLines
            |> List.rev
            |> String.concat Environment.NewLine

        if String.IsNullOrWhiteSpace tail then
            $"{label}: <no logs captured>"
        else
            $"{label}:{Environment.NewLine}{tail}"

    /// Describes the state and the last log lines of every resource in the running test host.
    let private getResourceLogSnapshotAsync (app: DistributedApplication) =
        task {
            let model = app.Services.GetRequiredService<DistributedApplicationModel>()
            let notificationService = app.Services.GetRequiredService<ResourceNotificationService>()

            let tasks =
                model.Resources
                |> Seq.map (fun resource ->
                    task {
                        let name = resource.Name

                        try
                            let! logLines = getResourceLogsAsync app name
                            return formatLogTail $"[{name}] {describeResourceState notificationService name}" logLines 50
                        with ex ->
                            return $"[{name}]: failed to capture logs ({ex.Message})"
                    })
                |> Seq.toArray

            let! snapshots = Task.WhenAll(tasks)
            return snapshots |> String.concat Environment.NewLine
        }

    /// Lists the containers Docker knows and the last 200 log lines of each container that `runId` owns. `runDockerAsync`
    /// runs one Docker CLI command, given its arguments and its time limit.
    let internal describeDockerContainersAsync (runDockerAsync: string -> TimeSpan -> Task<ProcessResult>) (runId: string option) =
        task {
            let! psResult = runDockerAsync "ps -a --format \"{{.ID}} {{.Names}}\"" (TimeSpan.FromSeconds(10.0))

            if psResult.TimedOut || psResult.ExitCode <> Some 0 || psResult.Error.IsSome then
                return formatProcessFailure "Docker ps" psResult
            else
                let lines = psResult.StdOut.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

                if lines.Length = 0 then
                    return "Docker ps: no containers."
                else
                    let containers =
                        lines
                        |> Seq.map (fun line ->
                            let parts = line.Split([| ' ' |], 2, StringSplitOptions.RemoveEmptyEntries)

                            if parts.Length = 0 then
                                None
                            else
                                let id = parts[0]
                                let name = if parts.Length > 1 then parts[1] else "<unknown>"
                                Some(id, name))
                        |> Seq.choose id
                        |> Seq.toArray

                    // Attach only this run's container logs; other worktrees' runs may share the Docker host.
                    let ownContainers =
                        match runId with
                        | None -> [||]
                        | Some runId ->
                            let ownNames = TestRunResources.ownedBy runId (containers |> Seq.map snd) |> set

                            containers |> Array.filter (fun (_, name) -> ownNames.Contains name)

                    let containers = ownContainers |> Array.truncate 10

                    let tasks =
                        containers
                        |> Array.map (fun (id, name) ->
                            task {
                                let! logResult = runDockerAsync $"logs --tail 200 {id}" (TimeSpan.FromSeconds(15.0))

                                if logResult.TimedOut || logResult.ExitCode <> Some 0 || logResult.Error.IsSome then
                                    return formatProcessFailure $"Docker logs ({name})" logResult
                                else
                                    // Docker writes what a container wrote to stderr to its own stderr.
                                    match formatProcessOutput logResult with
                                    | "" -> return $"Docker logs ({name}): <empty>"
                                    | output -> return $"Docker logs ({name}):{Environment.NewLine}{output}"
                            })

                    let! logBlocks = Task.WhenAll(tasks)

                    let containersSummary = String.Join(Environment.NewLine, lines)
                    return $"Docker containers:{Environment.NewLine}{containersSummary}{Environment.NewLine}{String.Join(Environment.NewLine, logBlocks)}"
        }

    /// Describes the containers on this machine, with the logs of the current run's containers.
    let private tryGetDockerDiagnosticsAsync () = describeDockerContainersAsync (runProcessAsync "docker") (tryGetEnvironmentValue "GRACE_TEST_RUN_ID")

    let private waitForResourceHealthyWithProgressContextAsync
        (notificationService: ResourceNotificationService)
        (resourceName: string)
        (ct: CancellationToken)
        (restartContext: string option)
        =
        task {
            try
                logProgress (formatResourceHealthWaitStartProgress resourceName restartContext)
                let! _ = notificationService.WaitForResourceHealthyAsync(resourceName, ct)
                logProgress (formatResourceHealthWaitHealthyProgress resourceName restartContext)
                ()
            with ex ->
                // Health reports, inner exceptions and resource logs can contain other tests' data.
                raise (Exception($"{resourceName} failed to start. Health wait failed ({ex.GetType().Name})."))
        }

    let private waitForResourceHealthyAsync (notificationService: ResourceNotificationService) (resourceName: string) (ct: CancellationToken) =
        waitForResourceHealthyWithProgressContextAsync notificationService resourceName ct None

    /// Groups shared helpers for fixture diagnostics.
    module FixtureDiagnostics =
        /// Defines redact connection string segments behavior for the surrounding tests used by the server integration aspire Test Host scenario.
        let private redactConnectionStringSegments (sensitivePrefixes: string list) (connectionString: string) =
            if String.IsNullOrWhiteSpace connectionString then
                connectionString
            else
                connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries)
                |> Array.map (fun part ->
                    match
                        sensitivePrefixes
                        |> List.tryFind (fun prefix -> part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    with
                    | Some prefix -> $"{prefix}***"
                    | None -> part)
                |> String.concat ";"

        /// The connection-string settings that hold a secret.
        let private secretNames =
            [
                "SharedAccessKeyName"
                "SharedAccessKey"
                "SharedAccessSignature"
                "AccountKey"
                "Password"
                "Pwd"
            ]

        /// Finds one of those settings in some text, with its plain or quoted value.
        let private secretSetting =
            let names = String.Join("|", secretNames)
            Regex($@"\b({names})\s*=\s*(""[^""]*""|'[^']*'|[^;\s'""]+)", RegexOptions.IgnoreCase)

        /// Reads the secrets from one of Grace.Server's settings. A setting that isn't a connection string has none.
        let private connectionSecrets (setting: string) =
            try
                let parsed = DbConnectionStringBuilder(ConnectionString = setting)

                secretNames
                |> List.choose (fun name ->
                    match parsed.TryGetValue name with
                    | true, value when not (String.IsNullOrWhiteSpace(string value)) -> Some(string value)
                    | _ -> None)
            with :? ArgumentException ->
                []

        /// Hides secrets in logs before they reach the test output, which is public in CI. It hides every key and password
        /// in Grace.Server's settings wherever the text repeats it, then the value of any other setting of that kind.
        let redactSecrets (env: Map<string, string>) (text: string) =
            let known =
                env
                |> Map.toList
                |> List.collect (fun (_, value) -> connectionSecrets value)
                |> List.distinct
                |> List.sortByDescending String.length

            let withoutKnown =
                known
                |> List.fold (fun (current: string) secret -> current.Replace(secret, "***")) text

            secretSetting.Replace(withoutKnown, "$1=***")

        /// Describes only the broker endpoint. SAS fields never enter the diagnostics.
        let describeServiceBusEndpoint (connectionString: string) =
            if String.IsNullOrWhiteSpace connectionString then
                "<missing>"
            else
                try
                    let endpoint = (ServiceBusConnectionStringProperties.Parse connectionString).Endpoint

                    if isNull endpoint then
                        "<invalid>"
                    else
                        endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
                with
                | :? ArgumentException
                | :? FormatException -> "<invalid>"

        /// Defines redact storage connection string behavior for the surrounding tests used by the server integration aspire Test Host scenario.
        let redactStorageConnectionString (connectionString: string) =
            redactConnectionStringSegments [ "AccountKey="; "SharedAccessSignature=" ] connectionString

        /// Defines redact cosmos connection string behavior for the surrounding tests used by the server integration aspire Test Host scenario.
        let redactCosmosConnectionString (connectionString: string) =
            redactConnectionStringSegments [ "AccountKey="; "SharedAccessSignature=" ] connectionString

        /// Formats env diagnostics for diagnostics.
        let formatEnvDiagnostics (env: Map<string, string>) =
            /// Gets get from the running test server.
            let get key =
                match env |> Map.tryFind key with
                | Some value when not (String.IsNullOrWhiteSpace value) -> value
                | _ -> "<missing>"

            [
                Constants.EnvironmentVariables.GraceLogDirectory
                Constants.EnvironmentVariables.OrleansClusterId
                Constants.EnvironmentVariables.OrleansServiceId
                Constants.EnvironmentVariables.DiffContainerName
                Constants.EnvironmentVariables.DirectoryVersionContainerName
                Constants.EnvironmentVariables.ZipFileContainerName
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                Constants.EnvironmentVariables.AzureStorageConnectionString
                Constants.EnvironmentVariables.AzureServiceBusConnectionString
            ]
            |> List.map (fun key ->
                if key.Equals(Constants.EnvironmentVariables.AzureCosmosDBConnectionString, StringComparison.OrdinalIgnoreCase) then
                    let value = env |> Map.tryFind key |> Option.defaultValue String.Empty

                    $"{key}={redactCosmosConnectionString value}"
                else if key.Equals(Constants.EnvironmentVariables.AzureStorageConnectionString, StringComparison.OrdinalIgnoreCase) then
                    let value = env |> Map.tryFind key |> Option.defaultValue String.Empty

                    $"{key}={redactStorageConnectionString value}"
                else if key.Equals(Constants.EnvironmentVariables.AzureServiceBusConnectionString, StringComparison.OrdinalIgnoreCase) then
                    let value = env |> Map.tryFind key |> Option.defaultValue String.Empty

                    $"ServiceBusEndpoint={describeServiceBusEndpoint value}"
                else
                    $"{key}={get key}")
            |> String.concat "; "

        /// Describes the Grace.Server environment the hosted fixture prints at startup. Connection strings appear only as
        /// an endpoint or with their keys redacted.
        let describeStartupEnvironment (env: Map<string, string>) =
            /// Describes one setting, or marks it missing.
            let describe label key (format: string -> string) =
                match env |> Map.tryFind key with
                | Some value when not (String.IsNullOrWhiteSpace value) -> $"{label}: {format value}"
                | _ -> $"{label}: <missing>"

            [
                describe "GraceLogDirectory" Constants.EnvironmentVariables.GraceLogDirectory id
                describe "DebugEnvironment" Constants.EnvironmentVariables.DebugEnvironment id
                describe "AzureStorageConnectionString" Constants.EnvironmentVariables.AzureStorageConnectionString redactStorageConnectionString
                describe "ServiceBusEndpoint" Constants.EnvironmentVariables.AzureServiceBusConnectionString describeServiceBusEndpoint
                describe "AzureCosmosDBConnectionString" Constants.EnvironmentVariables.AzureCosmosDBConnectionString redactCosmosConnectionString
            ]

        /// Opens a log for reading that Grace.Server may still have open for writing.
        let internal openLiveLog (path: string) =
            new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete))

        /// Reads the last 50 lines of the newest Grace.Server log file, or None when there is no file. A file that can't be
        /// read is reported by the kind of error alone.
        let tryGetLatestLogTail (logDirectory: string) =
            try
                if Directory.Exists(logDirectory) then
                    let latest =
                        Directory.EnumerateFiles(logDirectory, "*.log")
                        |> Seq.sortByDescending (fun path -> File.GetLastWriteTimeUtc(path))
                        |> Seq.tryHead

                    match latest with
                    | None -> None
                    | Some path ->
                        use reader = openLiveLog path

                        let lines =
                            Seq.initInfinite (fun _ -> reader.ReadLine())
                            |> Seq.takeWhile (not << isNull)
                            |> Seq.toArray

                        let tail =
                            lines
                            |> Seq.skip (max 0 (lines.Length - 50))
                            |> String.concat Environment.NewLine

                        Some($"Latest Grace.Server log: {path}{Environment.NewLine}{tail}")
                else
                    None
            with ex ->
                Some $"The latest Grace.Server log could not be read ({ex.GetType().Name})."

        /// Formats the failure raised when Grace.Server never reports healthy: its state, its environment, the last 20
        /// lines of its resource logs, and the tail of its newest log file.
        let formatStartupFailure (details: string) (env: Map<string, string>) (logLines: string list) =
            let envDetails = formatEnvDiagnostics env

            let graceLogDetails =
                env
                |> Map.tryFind Constants.EnvironmentVariables.GraceLogDirectory
                |> Option.bind tryGetLatestLogTail
                |> Option.defaultValue "No Grace.Server log file captured."

            let lastLines =
                logLines
                |> List.rev
                |> List.truncate 20
                |> List.rev
                |> String.concat Environment.NewLine

            let logDetails =
                if String.IsNullOrWhiteSpace lastLines then
                    "No grace-server logs captured."
                else
                    $"Last grace-server logs:{Environment.NewLine}{lastLines}"

            redactSecrets
                env
                $"Grace-server failed to start. {details}{Environment.NewLine}Env: {envDetails}{Environment.NewLine}{logDetails}{Environment.NewLine}{graceLogDetails}"

        /// Where an HTTP readiness failure reads Grace.Server's state and logs. A hosted run reads them from Aspire's
        /// resource notifications and logs and from Docker.
        type HttpReadinessFailureSources =
            {
                /// Describes Grace.Server's last known resource state.
                DescribeState: unit -> string
                /// Reads Grace.Server's resource log lines.
                GetGraceServerLogsAsync: unit -> Task<string list>
                /// Reads the log tail of every resource in the run.
                GetResourceLogSnapshotAsync: unit -> Task<string>
                /// Reads this run's container diagnostics.
                GetDockerDiagnosticsAsync: unit -> Task<string>
            }

        /// Describes an HTTP readiness failure with Grace.Server's state, its environment, the last 50 lines of its
        /// resource logs, the tail of its newest log file, every resource's log tail, and this run's container
        /// diagnostics. The readiness error stays the inner exception.
        let describeHttpReadinessFailureAsync (sources: HttpReadinessFailureSources) (env: Map<string, string>) (ex: exn) =
            task {
                let details = sources.DescribeState()
                let! graceResourceLogs = sources.GetGraceServerLogsAsync()
                let graceResourceLogDetails = formatLogTail "Grace.Server resource logs" graceResourceLogs 50
                let envDetails = formatEnvDiagnostics env

                let graceFileLog =
                    env
                    |> Map.tryFind Constants.EnvironmentVariables.GraceLogDirectory
                    |> Option.bind tryGetLatestLogTail
                    |> Option.defaultValue "No Grace.Server log file captured."

                let! aspireLogSnapshot = sources.GetResourceLogSnapshotAsync()
                let! dockerDiagnostics = sources.GetDockerDiagnosticsAsync()

                return
                    Exception(
                        redactSecrets
                            env
                            $"Grace-server HTTP readiness failed. {details}{Environment.NewLine}Error: {ex.Message}{Environment.NewLine}Env: {envDetails}{Environment.NewLine}{graceResourceLogDetails}{Environment.NewLine}{graceFileLog}{Environment.NewLine}{aspireLogSnapshot}{Environment.NewLine}{dockerDiagnostics}",
                        ex
                    )
            }

        /// Runs one Grace.Server readiness wait and, when it fails, raises the failure that describeFailure builds from
        /// the wait's error.
        let waitWithReadinessDiagnosticsAsync (describeFailure: exn -> Task<exn>) (wait: unit -> Task<'T>) : Task<'T> =
            task {
                try
                    return! wait ()
                with ex ->
                    let! failure = describeFailure ex
                    return raise failure
            }

        /// Gets required startup keys from the running test server.
        let getRequiredStartupKeys () =
            [
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                Constants.EnvironmentVariables.AzureCosmosDBDatabaseName
                Constants.EnvironmentVariables.AzureCosmosDBContainerName
                Constants.EnvironmentVariables.AzureStorageConnectionString
                Constants.EnvironmentVariables.AzureServiceBusConnectionString
                Constants.EnvironmentVariables.AzureServiceBusTopic
                Constants.EnvironmentVariables.AzureServiceBusSubscription
            ]

        /// Gets missing startup keys from the running test server.
        let getMissingStartupKeys (env: Map<string, string>) =
            getRequiredStartupKeys ()
            |> List.filter (fun key -> env |> Map.tryFind key |> Option.forall String.IsNullOrWhiteSpace)

    /// Requires env and fails the test when missing.
    let private requireEnv (resourceName: string) (key: string) (env: Map<string, string>) =
        env
        |> Map.tryFind key
        |> Option.defaultWith (fun () -> failwith $"Missing env var '{key}' for resource '{resourceName}'.")

    let private describeServiceBusEndpoint = FixtureDiagnostics.describeServiceBusEndpoint
    let private redactCosmosConnectionString = FixtureDiagnostics.redactCosmosConnectionString

    /// Tries to resolve get conn value without failing the caller.
    let private tryGetConnValue (prefix: string) (value: string) =
        value.Split(';', StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun segment ->
            if segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                Some(segment.Substring(prefix.Length))
            else
                None)
        |> Option.defaultValue "<missing>"

    /// Defines replace conn value behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private replaceConnValue (prefix: string) (replacement: string) (value: string) =
        let mutable replaced = false

        let segments =
            value.Split(';', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun segment ->
                if segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                    replaced <- true
                    $"{prefix}{replacement}"
                else
                    segment)

        if replaced then (String.Join(";", segments)) + ";" else value

    /// Tries to resolve get cosmos endpoint URI without failing the caller.
    let private tryGetCosmosEndpointUri (connectionString: string) =
        let value = tryGetConnValue "AccountEndpoint=" connectionString
        let mutable uri = Unchecked.defaultof<Uri>

        if Uri.TryCreate(value, UriKind.Absolute, &uri) then Some uri else None

    /// Tries to resolve get endpoint name for target port without failing the caller.
    let private tryGetEndpointNameForTargetPort (app: DistributedApplication) (resourceName: string) (targetPort: int) =
        match tryFindResourceByName app resourceName with
        | Some(:? IResourceWithEndpoints as resourceWithEndpoints) ->
            resourceWithEndpoints.GetEndpoints()
            |> Seq.tryFind (fun endpoint ->
                endpoint.EndpointAnnotation.TargetPort.HasValue
                && endpoint.EndpointAnnotation.TargetPort.Value = targetPort)
            |> Option.map (fun endpoint -> endpoint.EndpointAnnotation.Name)
        | _ -> None

    /// Tries to resolve find resource name for target port without failing the caller.
    let private tryFindResourceNameForTargetPort (app: DistributedApplication) (targetPort: int) =
        let model = app.Services.GetRequiredService<DistributedApplicationModel>()

        model.Resources
        |> Seq.tryPick (fun resource ->
            match resource with
            | :? IResourceWithEndpoints as resourceWithEndpoints ->
                let hasTargetPort =
                    resourceWithEndpoints.GetEndpoints()
                    |> Seq.exists (fun endpoint ->
                        endpoint.EndpointAnnotation.TargetPort.HasValue
                        && endpoint.EndpointAnnotation.TargetPort.Value = targetPort)

                if hasTargetPort then Some resource.Name else None
            | _ -> None)

    /// Tries to resolve get runtime endpoint without failing the caller.
    let private tryGetRuntimeEndpoint (app: DistributedApplication) (resourceName: string) (targetPort: int) =
        try
            let endpointName =
                tryGetEndpointNameForTargetPort app resourceName targetPort
                |> Option.defaultWith (fun () -> getEndpointName app resourceName)

            Some(app.GetEndpoint(resourceName, endpointName))
        with ex ->
            Console.WriteLine($"Unable to resolve runtime endpoint for {resourceName}: {ex.Message}")
            None

    /// Defines resolve local cosmos connection string behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private resolveLocalCosmosConnectionString (app: DistributedApplication) (cosmosResourceName: string option) (connectionString: string) =
        match cosmosResourceName with
        | Some resourceName ->
            match tryGetRuntimeEndpoint app resourceName 8081 with
            | Some runtimeEndpoint ->
                let endpoint = runtimeEndpoint.ToString().TrimEnd('/') + "/"
                let configuredEndpoint = tryGetConnValue "AccountEndpoint=" connectionString

                if not (endpoint.Equals(configuredEndpoint, StringComparison.OrdinalIgnoreCase)) then
                    Console.WriteLine($"Cosmos readiness endpoint adjusted from {configuredEndpoint} to {endpoint}.")

                replaceConnValue "AccountEndpoint=" endpoint connectionString
            | None -> connectionString
        | None -> connectionString

    /// Rewrites the server's internal Azurite blob endpoint to the live Aspire endpoint reachable by the test process.
    let private resolveLiveAzureStorageConnectionString (app: DistributedApplication) (connectionString: string) =
        match tryGetRuntimeEndpoint app azuriteResourceName 10000 with
        | Some runtimeEndpoint ->
            let configuredEndpoint = tryGetConnValue "BlobEndpoint=" connectionString
            let mutable configuredUri = Unchecked.defaultof<Uri>

            if Uri.TryCreate(configuredEndpoint, UriKind.Absolute, &configuredUri) then
                let endpoint = runtimeEndpoint.ToString().TrimEnd('/') + configuredUri.AbsolutePath

                if not (endpoint.Equals(configuredEndpoint, StringComparison.OrdinalIgnoreCase)) then
                    Console.WriteLine($"Azurite blob endpoint adjusted from {configuredEndpoint} to {endpoint}.")

                replaceConnValue "BlobEndpoint=" endpoint connectionString
            else
                connectionString
        | None -> connectionString

    /// Builds a repository container client against the same translated Azurite endpoint and credential shape used by Grace.Server.
    let private createLiveAzureStorageContainerClient (connectionString: string) (repositoryId: string) =
        let accountName = tryGetConnValue "AccountName=" connectionString
        let accountKey = tryGetConnValue "AccountKey=" connectionString
        let configuredEndpoint = tryGetConnValue "BlobEndpoint=" connectionString
        let mutable blobEndpoint = Unchecked.defaultof<Uri>

        if
            accountName = "<missing>"
            || accountKey = "<missing>"
            || not (Uri.TryCreate(configuredEndpoint, UriKind.Absolute, &blobEndpoint))
        then
            failwith "The running Grace.Server resource did not expose a complete Azure Storage Blob endpoint configuration."

        let containerUri = Uri($"{blobEndpoint.AbsoluteUri.TrimEnd('/')}/{repositoryId}")
        let accountPathPrefix = $"/{accountName}/"

        let normalizedContainerUri =
            if
                containerUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                && containerUri.AbsolutePath.StartsWith(accountPathPrefix, StringComparison.OrdinalIgnoreCase)
            then
                let builder = UriBuilder(containerUri)
                builder.Host <- "127.0.0.1"
                builder.Uri
            else
                containerUri

        BlobContainerClient(normalizedContainerUri, StorageSharedKeyCredential(accountName, accountKey))

    /// Formats exception chain for diagnostics.
    let private formatExceptionChain (ex: exn) =
        let parts = ResizeArray<string>()
        let mutable current = ex

        while not (isNull current) do
            parts.Add($"{current.GetType().FullName}: {current.Message}")
            current <- current.InnerException

        parts |> String.concat " --> "

    /// Builds a deterministic permissive cosmos HTTP client for integration setup fixture for the server integration aspire Test Host assertions.
    let private createPermissiveCosmosHttpClient () =
        let handler = new HttpClientHandler()
        handler.ServerCertificateCustomValidationCallback <- HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        new HttpClient(handler, disposeHandler = true)

    /// Builds a deterministic local cosmos client options for integration setup fixture for the server integration aspire Test Host assertions.
    let private createLocalCosmosClientOptions () =
        let options = CosmosClientOptions(ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true)
        options.RequestTimeout <- TimeSpan.FromSeconds(10.0)
        options.UseSystemTextJsonSerializerWithOptions <- Constants.JsonSerializerOptions
        options.HttpClientFactory <- (fun () -> createPermissiveCosmosHttpClient ())
        options.ServerCertificateCustomValidationCallback <- Func<X509Certificate2, X509Chain, SslPolicyErrors, bool>(fun _ _ _ -> true)
        options

    let private formatEnvDiagnostics = FixtureDiagnostics.formatEnvDiagnostics

    /// Requires startup environment and fails the test when missing.
    let private requireStartupEnvironment (resourceName: string) (env: Map<string, string>) =
        let missing = FixtureDiagnostics.getMissingStartupKeys env

        if not missing.IsEmpty then
            let missingText = String.Join(", ", missing)
            let envDetails = formatEnvDiagnostics env

            failwith $"Missing required startup env var(s) for resource '{resourceName}': {missingText}. Env: {envDetails}"

    /// Gets the namespace-scoped credential used only by hosted test runs.
    let private requireTestServiceBusConnectionString () =
        let setting = "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"

        match tryGetEnvironmentValue setting with
        | None -> invalidOp $"Set {setting} to a Manage connection string for the Azure Service Bus test namespace."
        | Some connection ->
            let properties =
                try
                    ServiceBusConnectionStringProperties.Parse connection
                with
                | :? ArgumentException
                | :? FormatException -> invalidOp $"{setting} is not a valid Service Bus connection string."

            if
                not (properties.Endpoint.Host.EndsWith(".servicebus.windows.net", StringComparison.OrdinalIgnoreCase))
                || not (String.IsNullOrEmpty properties.EntityPath)
                || connection.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase)
            then
                invalidOp $"{setting} must identify an Azure Service Bus namespace."

            connection

    /// Arm cleanup only after confirmed creation, before either subscription can fail.
    let internal createTestServiceBusTopicAsync (admin: ServiceBusAdministrationClient) (topic: string) (subscription: string) (acquired: unit -> unit) =
        task {
            let timer = Stopwatch.StartNew()
            use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1.0))
            let lifetime = TimeSpan.FromHours(1.0)
            let options = CreateTopicOptions(topic, AutoDeleteOnIdle = lifetime, DefaultMessageTimeToLive = lifetime)
            let! _ = admin.CreateTopicAsync(options, timeout.Token)
            acquired ()

            /// Both subscriptions must exist before Grace.Server publishes its first event.
            let createSubscription name =
                let options = CreateSubscriptionOptions(topic, name, LockDuration = TimeSpan.FromMinutes(1.0), DefaultMessageTimeToLive = lifetime)

                admin.CreateSubscriptionAsync(options, timeout.Token)

            let! _ =
                Task.WhenAll(
                    [|
                        createSubscription subscription
                        createSubscription $"{subscription}-tests"
                    |]
                )

            logProgress $"Azure Service Bus topic '{topic}' and both subscriptions created in {timer.Elapsed.TotalSeconds:n2}s."
        }

    /// Deletes the topic owned by this run, including both child subscriptions.
    let private deleteTestServiceBusTopicAsync (connection: string) (topic: string) =
        task {
            let timer = Stopwatch.StartNew()
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30.0))
            let admin = ServiceBusAdministrationClient(connection)

            try
                let! _ = admin.DeleteTopicAsync(topic, timeout.Token)
                logProgress $"Azure Service Bus topic '{topic}' deleted in {timer.Elapsed.TotalSeconds:n2}s."
            with
            | :? ServiceBusException as ex when ex.Reason = ServiceBusFailureReason.MessagingEntityNotFound -> ()
            | :? global.Azure.RequestFailedException as ex when ex.Status = 404 -> ()
        }

    /// Creates a run's topic in the Azure Service Bus test namespace.
    let private createLiveTopicAsync (connection: string) topic subscription acquired =
        createTestServiceBusTopicAsync (ServiceBusAdministrationClient connection) topic subscription acquired

    /// Runs one Docker CLI command for a run's cleanup.
    let private runDockerCleanupCommandAsync (arguments: string) = runProcessAsync "docker" arguments (TimeSpan.FromSeconds(20.0))

    /// Uses the Docker CLI and the Azure Service Bus test namespace.
    let private liveOperations =
        { CreateTopicAsync = createLiveTopicAsync; RunDockerAsync = runDockerCleanupCommandAsync; DeleteTopicAsync = deleteTestServiceBusTopicAsync }

    /// Disposes the Aspire host, cleans up its run, then deletes its topic. A failed step never skips a later one. A run
    /// that never got an application started no containers, so only its folder is deleted. An opted-out run whose disposal
    /// fails keeps its folder, because a container that may still be running mounts the Azurite data in it.
    let private cleanupHostAndTopicAsync
        (operations: RunOperations)
        (app: DistributedApplication option)
        (run: TestRun option)
        (topic: (string * string) option)
        =
        let mutable mayHaveContainers = app.IsSome

        let disposeApp () =
            task {
                match app with
                | None -> ()
                | Some app ->
                    do! app.DisposeAsync().AsTask()
                    mayHaveContainers <- false
            }

        let cleanupRun () =
            task {
                match run with
                | None -> ()
                | Some run when mayHaveContainers && not run.RemoveContainersByName ->
                    Console.WriteLine($"Test run cleanup: kept {Program.GetTestRunStateRoot run.Id} because Aspire disposal failed.")
                | Some run -> do! cleanupTestRunAsync operations run (app.IsSome && run.RemoveContainersByName)
            }

        let cleanupHost () = FixtureLifecycle.cleanupAsync disposeApp cleanupRun

        let cleanupTopic () =
            task {
                match topic with
                | None -> ()
                | Some(connection, name) -> do! operations.DeleteTopicAsync connection name
            }

        FixtureLifecycle.cleanupAsync cleanupHost cleanupTopic

    /// Cleans up what a failed startup acquired, then raises the startup failure with any cleanup failure beside it.
    let internal failStartupAsync operations run (app: DistributedApplication option) topic (startupFailure: exn) : Task<TestHostState> =
        task {
            try
                do! cleanupHostAndTopicAsync operations app (Some run) topic
            with cleanupFailure ->
                raise (
                    AggregateException(
                        "Grace test-host startup failed and its isolated resources did not clean up completely.",
                        [| startupFailure; cleanupFailure |]
                    )
                )

            return raise startupFailure
        }

    /// Verifies the test subscription is reachable over AMQP before setup publishes its owner event.
    let private waitForServiceBusReadyAsync (state: TestHostState) =
        task {
            let timer = Stopwatch.StartNew()
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60.0))
            use client = new ServiceBusClient(state.ServiceBusConnectionString)
            use receiver = client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusTestSubscription)
            let! _ = receiver.PeekMessageAsync(cancellationToken = timeout.Token)
            logProgress $"Azure Service Bus topic '{state.ServiceBusTopic}' ready in {timer.Elapsed.TotalSeconds:n2}s."
        }

    let private waitForCosmosReadyAsync
        (app: DistributedApplication)
        (env: Map<string, string>)
        (cosmosResourceName: string option)
        (connectionString: string)
        (databaseName: string)
        (containerName: string)
        =
        task {
            if String.IsNullOrWhiteSpace connectionString then
                return ()
            else if
                String.IsNullOrWhiteSpace databaseName
                || String.IsNullOrWhiteSpace containerName
            then
                return ()
            else
                let isLocalCosmos =
                    connectionString.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                    || connectionString.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)

                let connectionString =
                    if isLocalCosmos then
                        resolveLocalCosmosConnectionString app cosmosResourceName connectionString
                    else
                        connectionString

                let options = createLocalCosmosClientOptions ()

                use client = new CosmosClient(connectionString, options)
                use probeClient = createPermissiveCosmosHttpClient ()
                probeClient.Timeout <- TimeSpan.FromSeconds(10.0)
                let sw = Stopwatch.StartNew()
                let timeout = getTimeout (TimeSpan.FromMinutes(3.0)) (TimeSpan.FromMinutes(3.0))
                let perCallTimeout = TimeSpan.FromSeconds(10.0)
                let mutable lastError = String.Empty
                let mutable attempt = 0
                let mutable ready = false
                let endpoint = tryGetCosmosEndpointUri connectionString

                let endpointText = endpoint |> Option.map string |> Option.defaultValue "<missing>"

                let redactedConnectionString = redactCosmosConnectionString connectionString

                /// Gets resource diagnostics from the running test server.
                let getResourceDiagnosticsAsync () =
                    task {
                        match cosmosResourceName with
                        | Some resourceName ->
                            let notificationService = app.Services.GetRequiredService<ResourceNotificationService>()

                            let details = describeResourceState notificationService resourceName

                            let! logDetails =
                                task {
                                    try
                                        let! logLines = getResourceLogsAsync app resourceName
                                        return formatLogTail $"{resourceName} logs" logLines 80
                                    with ex ->
                                        return $"{resourceName} logs: <failed to capture ({ex.Message})>"
                                }

                            return $"{resourceName}: {details}{Environment.NewLine}{logDetails}"
                        | None -> return "Cosmos emulator resource name unavailable."
                    }

                Console.WriteLine(
                    $"Cosmos readiness probe: Endpoint={endpointText}; Database={databaseName}; Container={containerName}; Connection={redactedConnectionString}"
                )

                while not ready do
                    if sw.Elapsed >= timeout then
                        let! resourceDetails = getResourceDiagnosticsAsync ()
                        let! dockerDetails = tryGetDockerDiagnosticsAsync ()

                        let diagnostics =
                            $"Timed out waiting for Cosmos emulator. Attempts={attempt}. Elapsed={sw.Elapsed.TotalSeconds:n1}s. LastError={lastError}. Database={databaseName}. Container={containerName}. ConnectionString={redactedConnectionString}{Environment.NewLine}{resourceDetails}{Environment.NewLine}{dockerDetails}"

                        raise (TimeoutException(FixtureDiagnostics.redactSecrets env diagnostics))

                    attempt <- attempt + 1

                    try
                        match endpoint with
                        | Some endpointUri when isLocalCosmos ->
                            let probeUri = Uri(endpointUri, "_explorer/emulator.pem")

                            use! response = probeClient.GetAsync(probeUri).WaitAsync(perCallTimeout)

                            ()
                        | _ -> ()

                        let! _ = client.ReadAccountAsync().WaitAsync(perCallTimeout)

                        if isLocalCosmos then
                            let! database = client.CreateDatabaseIfNotExistsAsync(databaseName).WaitAsync(perCallTimeout)

                            let requiredContainers =
                                seq {
                                    yield containerName, Program.PrimaryPaths

                                    yield!
                                        Program.LibraryContainers
                                        |> Seq.map (fun (KeyValue(name, partitionKeyPaths)) -> name, partitionKeyPaths)
                                }

                            for requiredContainerName, partitionKeyPaths in requiredContainers do
                                let properties = ContainerProperties(requiredContainerName, partitionKeyPaths :> IReadOnlyList<string>)

                                if requiredContainerName = containerName then
                                    Program.AddReminderIndex properties

                                let! response = database.Database.CreateContainerIfNotExistsAsync(properties).WaitAsync(perCallTimeout)

                                let actualPaths = response.Resource.PartitionKeyPaths |> Seq.toArray

                                if actualPaths <> partitionKeyPaths then
                                    let actualPathText = String.Join(", ", actualPaths)
                                    let expectedPathText = String.Join(", ", partitionKeyPaths)

                                    invalidOp
                                        $"Cosmos container '{requiredContainerName}' has partition keys [{actualPathText}], expected [{expectedPathText}]."

                            ()

                        ready <- true
                        logProgress $"Cosmos emulator ready after {sw.Elapsed.TotalSeconds:n1}s."
                    with ex ->
                        lastError <- formatExceptionChain ex
                        Console.WriteLine($"Cosmos readiness attempt {attempt} failed: {lastError}")
                        do! Task.Delay(TimeSpan.FromSeconds(1.0))
        }

    /// Waits until Grace.Server answers its health check. At the deadline, raises one timeout with the last answer or error.
    let internal waitForGraceServerHttpReadyAsync (client: HttpClient) (ct: CancellationToken) =
        task {
            let perRequestTimeout = getTimeout (TimeSpan.FromSeconds(10.0)) (TimeSpan.FromSeconds(20.0))
            let sw = Stopwatch.StartNew()
            let mutable attempt = 0
            let mutable lastError = String.Empty

            Console.WriteLine($"Waiting for Grace.Server HTTP readiness at {client.BaseAddress}...")

            let mutable ready = false

            while not ready do
                if ct.IsCancellationRequested then
                    raise (TimeoutException($"Timed out waiting for Grace.Server HTTP readiness. Last error: {lastError}"))

                attempt <- attempt + 1

                try
                    use linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct)
                    linkedCts.CancelAfter(perRequestTimeout)

                    use! response = client.GetAsync("/healthz", linkedCts.Token)

                    if response.IsSuccessStatusCode then
                        Console.WriteLine($"Grace.Server HTTP readiness confirmed after {sw.Elapsed.TotalSeconds:n1}s (attempt {attempt}).")
                        ready <- true
                    else
                        lastError <- $"Status {(int response.StatusCode)} {response.StatusCode}"
                with
                | :? OperationCanceledException when ct.IsCancellationRequested -> ()
                | ex -> lastError <- ex.Message

                // The check at the top of the loop reports the deadline, whether it passes here or during the request.
                if not ready then
                    try
                        do! Task.Delay(TimeSpan.FromSeconds(1.0), ct)
                    with :? OperationCanceledException when ct.IsCancellationRequested ->
                        ()
        }

    /// Reports whether Aspire last saw Grace.Server in a state it doesn't leave on its own.
    let private hasGraceServerStopped resourceName (notificationService: ResourceNotificationService) =
        let mutable resourceEvent = Unchecked.defaultof<ResourceEvent>

        notificationService.TryGetCurrentState(resourceName, &resourceEvent)
        && not (isNull resourceEvent.Snapshot.State)
        && (resourceEvent.Snapshot.State.Text = KnownResourceStates.Exited
            || resourceEvent.Snapshot.State.Text = KnownResourceStates.Finished
            || resourceEvent.Snapshot.State.Text = KnownResourceStates.FailedToStart)

    /// Waits until a test run's Grace.Server records the address it bound, and fails as soon as it stops instead.
    let private waitForGraceServerListenAddressAsync
        resourceName
        (notificationService: ResourceNotificationService)
        (addressFile: string)
        (ct: CancellationToken)
        =
        task {
            let mutable address = tryReadListenAddress addressFile

            let waitStarted = Stopwatch.StartNew()

            while address.IsNone do
                if hasGraceServerStopped resourceName notificationService then
                    invalidOp $"Grace.Server stopped before it recorded the address it bound in '{addressFile}'."

                if ct.IsCancellationRequested then
                    raise (
                        TimeoutException($"Grace.Server did not record the address it bound in '{addressFile}' within {waitStarted.Elapsed.TotalSeconds:n0}s.")
                    )

                try
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0), ct)
                with :? OperationCanceledException ->
                    ()

                address <- tryReadListenAddress addressFile

            logProgress $"Grace.Server recorded its address {address.Value}."
            return address.Value
        }

    /// Add a second server only to a dedicated test run. Reuse the primary's bindings, including late-bound
    /// emulator references, but keep its HTTP address, logs and Orleans port lease independent across restarts.
    let internal configurePeer (builder: IDistributedApplicationTestingBuilder) (primary: IResourceWithEnvironment) (runId: string) enabled =
        if enabled then
            if
                String.IsNullOrWhiteSpace runId
                || not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTestFixedPorts)))
            then
                invalidOp "A peer requires a hosted run with dynamic ports."

            let peer = builder.CreateResourceBuilder(primary).ApplicationBuilder.AddDotnetProject("grace-server-peer", "../Grace.Server/Grace.Server.fsproj")

            for annotation in primary.Annotations do
                match annotation with
                | :? EnvironmentCallbackAnnotation as environment ->
                    // Aspire caches each annotation's first evaluation. Share the callback, but evaluate it for each server.
                    peer.Resource.Annotations.Add(EnvironmentCallbackAnnotation(environment.Callback))
                | :? WaitAnnotation -> peer.Resource.Annotations.Add annotation
                | _ -> ()

            let lease = Program.GetOrleansPortLease(runId + "-peer")

            let temp = Directory.CreateDirectory(Path.Combine(Program.GetIsolatedRunTempDirectory(runId), "peer")).FullName

            let file = Program.GetGraceServerListenAddressFile(runId) + ".peer"

            peer
                .WithEnvironment("TEMP", temp)
                .WithEnvironment("TMP", temp)
                .WithEnvironment("TMPDIR", temp)
                .WithEnvironment(Constants.EnvironmentVariables.OrleansSiloPort, string lease.SiloPort)
                .WithEnvironment(Constants.EnvironmentVariables.OrleansGatewayPort, string lease.GatewayPort)
                .WithEnvironment(Constants.EnvironmentVariables.GraceListenAddressFile, file)
                .WithEnvironment(Constants.EnvironmentVariables.GraceLogDirectory, Path.Combine(Program.GetTestRunLogDirectory(runId), "peer"))
                .WithEnvironment(fun (context: EnvironmentCallbackContext) ->
                    context.EnvironmentVariables["ASPNETCORE_URLS"] <- Program.GetGraceServerTestListenUrl file)
            |> ignore

    /// Fails a resource's start if a dependency exits after reaching Running or never becomes healthy. All health
    /// dependencies of that resource share one deadline, including SQL Server and its database.
    ///
    /// Call this before the application is built. Aspire runs these handlers in order and adds its own WaitFor handler when
    /// it starts. Cancel only the health wait. Canceling StartAsync can let cleanup run while Aspire still creates
    /// containers. Keep the first timeout for this attempt because Aspire can report only FailedToStart to the caller.
    let internal guardDependencyWaits (timeout: TimeSpan) (builder: IDistributedApplicationBuilder) =
        let expired = TaskCompletionSource<TimeoutException>()

        builder.Eventing.Subscribe<BeforeResourceStartedEvent>(fun (starting: BeforeResourceStartedEvent) (ct: CancellationToken) ->
            task {
                let dependencies =
                    starting.Resource.Annotations
                    |> Seq.choose (function
                        | :? WaitAnnotation as wait when wait.WaitType = WaitType.WaitUntilHealthy -> Some wait.Resource.Name
                        | _ -> None)
                    |> Seq.toArray

                if dependencies.Length > 0 then
                    let notifications = starting.Services.GetRequiredService<ResourceNotificationService>()
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct)
                    deadline.CancelAfter(timeout)

                    for name in dependencies do
                        try
                            let! _ = notifications.WaitForResourceHealthyAsync(name, WaitBehavior.StopOnResourceUnavailable, deadline.Token)
                            deadline.Token.ThrowIfCancellationRequested()
                        with ex when
                            deadline.IsCancellationRequested
                            && not ct.IsCancellationRequested
                            && ((ex :? OperationCanceledException) || (ex :? DistributedApplicationException)) ->
                            let resource = starting.Resource.Name

                            let failure =
                                TimeoutException(
                                    $"AppHost startup timed out after {timeout.TotalSeconds:n0}s. '{resource}' waited for '{name}' to become healthy.",
                                    ex
                                )

                            // Don't wait for StartAsync to return before naming the stalled wait.
                            if expired.TrySetResult(failure) then
                                logProgress failure.Message

                            raise failure
            }
            :> Task)
        |> ignore

        fun () ->
            if expired.Task.IsCompletedSuccessfully then
                raise expired.Task.Result

    /// SQL Server can exit while the test host collects logs after a timeout. Only an exit without a timeout can retry.
    let internal raiseServerStartFailure (checkTimeout: unit -> unit) notifications message ex =
        checkTimeout ()

        if hasExited notifications sqlServerResourceName then
            raise (SqlServerExitedException(message, ex))
        else
            raise (Exception(message, ex))

    /// Describes a readiness failure with Grace.Server's Aspire state and logs and this run's container diagnostics.
    let private describeStartupFailure app notificationService resourceName env =
        FixtureDiagnostics.describeHttpReadinessFailureAsync
            {
                DescribeState = fun () -> describeResourceState notificationService resourceName
                GetGraceServerLogsAsync = fun () -> getResourceLogsAsync app resourceName
                GetResourceLogSnapshotAsync = fun () -> getResourceLogSnapshotAsync app
                GetDockerDiagnosticsAsync = tryGetDockerDiagnosticsAsync
            }
            env

    /// Finds a complete terminal control sequence: one that carries text, such as a window title or link, one that starts
    /// with a bracket, such as a color, or a short one.
    let private terminalSequence =
        Regex(
            @"(?:\x1B[\]PX^_]|[\x90\x98\x9D-\x9F])[^\x07\x1B\x9C\r\n]*(?:\x07|\x1B\\|\x9C)|(?:\x1B\[|\x9B)[0-?]*[ -/]*[@-~]|\x1B[ -/]*[0-~]",
            RegexOptions.CultureInvariant
        )

    /// Removes terminal control sequences and every other control character except tabs and line endings. A lone carriage
    /// return, which would let a line overwrite itself, becomes a line ending.
    let private removeTerminalControls (text: string) =
        let plain = terminalSequence.Replace(text, String.Empty).Replace("\r\n", "\n").Replace('\r', '\n')

        Regex.Replace(plain, @"[\p{Cc}-[\t\n]]", String.Empty).Replace("\n", Environment.NewLine)

    /// Describes a resource's state while Aspire is still starting it. A health check's description and exception can hold
    /// anything, including a secret this process can't recognize, so only its name and status are included.
    let internal describeStartingResource (states: Map<string, CustomResourceSnapshot>) (resource: IResource) =
        match states.TryFind resource.Name with
        | None -> "State unavailable."
        | Some snapshot ->
            let healthChecks =
                snapshot.HealthReports
                |> Seq.map (fun report ->
                    let status = if report.Status.HasValue then string report.Status.Value else "Unknown"
                    $"{report.Name}={status}")
                |> String.concat "; "

            // An exited dependency already has its own startup failure and cleanup path.
            let runningUnhealthy name =
                match states.TryFind name with
                | Some dependency ->
                    not (isNull dependency.State)
                    && dependency.State.Text = KnownResourceStates.Running
                    && dependency.HealthStatus = Nullable Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy
                | None -> false

            let dependencies =
                if
                    not (isNull snapshot.State)
                    && (snapshot.State.Text = KnownResourceStates.Starting
                        || snapshot.State.Text = KnownResourceStates.Waiting)
                then
                    resource.Annotations
                    |> Seq.choose (function
                        | :? WaitAnnotation as wait when wait.WaitType = WaitType.WaitUntilHealthy && runningUnhealthy wait.Resource.Name ->
                            Some $"; Health dependency [{wait.Resource.Name}] is Running/Unhealthy"
                        | _ -> None)
                    |> String.concat ""
                else
                    ""

            $"State={snapshot.State}; Health={snapshot.HealthStatus}; ExitCode={snapshot.ExitCode}; HealthChecks=[{healthChecks}]{dependencies}"

    /// Describes the logs of every resource and the status of this run's containers while Aspire is still starting them.
    /// Grace.Server's settings can't be read yet, so the secrets to hide come from the topic's connection string and
    /// Aspire's secret parameters, such as the generated SQL Server password.
    let private describeUnfinishedStartAsync
        (operations: RunOperations)
        (readLogsAsync: DistributedApplication -> string -> Task<string list>)
        (run: TestRun)
        serviceBusConnection
        (app: DistributedApplication)
        =
        task {
            let model = app.Services.GetRequiredService<DistributedApplicationModel>()
            let mutable secrets = Map.ofList [ "service-bus", serviceBusConnection ]

            for parameter in
                model.Resources
                |> Seq.choose (function
                    | :? ParameterResource as parameter -> Some parameter
                    | _ -> None) do
                if parameter.Secret then
                    let! value = parameter.GetValueAsync(CancellationToken.None)
                    let setting = DbConnectionStringBuilder()
                    setting["Password"] <- value
                    secrets <- Map.add parameter.Name setting.ConnectionString secrets

            let! containers = operations.RunDockerAsync "ps -a --format \"{{.Names}} {{.Status}}\""

            let containerStatus =
                // Docker lists every run's containers, so a failed command's output isn't shown.
                match containers.ExitCode with
                | _ when containers.TimedOut -> "Docker ps timed out."
                | None -> "Docker ps could not be run."
                | Some exitCode when exitCode <> 0 -> $"Docker ps exited with {exitCode}."
                | Some _ ->
                    containers.StdOut.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                    |> Array.filter (fun line -> TestRunResources.tryRunIdOfContainer (line.Split(' ')[0]) = Some run.Id)
                    |> String.concat Environment.NewLine

            let! logs =
                model.Resources
                |> Seq.map (fun resource ->
                    task {
                        try
                            let! lines = readLogsAsync app resource.Name
                            return formatLogTail $"[{resource.Name}] log" lines 50
                        with ex ->
                            return $"[{resource.Name}] log: could not be read ({ex.GetType().Name})."
                    })
                |> Task.WhenAll

            let logs = String.Join(Environment.NewLine, logs)

            // Controls go first, because one inside a secret would keep it from being recognized.
            return
                $"This run's containers:{Environment.NewLine}{containerStatus}{Environment.NewLine}{logs}"
                |> removeTerminalControls
                |> FixtureDiagnostics.redactSecrets secrets
        }

    /// Keep the application alive while a timed-out diagnostic reader still uses it.
    let internal finishStartAsync (start: Task) (reader: Task) =
        task {
            try
                do! reader
            with _ ->
                // The report already handled the failure or reported its deadline.
                ()

            do! start
        }

    /// Reports a slow start once and still awaits Aspire and any diagnostic reader.
    let internal startApplicationAsync
        operations
        (readLogsAsync: DistributedApplication -> string -> Task<string list>)
        run
        serviceBusConnection
        (reportAfter: TimeSpan)
        (report: string -> unit)
        (app: DistributedApplication)
        : Task
        =
        task {
            // On another thread, so a start that blocks its caller is reported too.
            let start = Task.Run(fun () -> app.StartAsync())
            let mutable reader = Task.CompletedTask

            // A closed progress stream must not let cleanup run before startup finishes.
            let report message =
                try
                    report message
                with _ ->
                    ()

            use finished = new CancellationTokenSource()
            let! first = Task.WhenAny(start, Task.Delay(reportAfter, finished.Token))
            finished.Cancel()

            if not (obj.ReferenceEquals(first, start)) then
                try
                    let model = app.Services.GetRequiredService<DistributedApplicationModel>()
                    let notifications = app.Services.GetRequiredService<ResourceNotificationService>()

                    // Read each snapshot once so the report uses the same status wherever a resource appears.
                    let snapshots =
                        model.Resources
                        |> Seq.choose (fun resource ->
                            let mutable resourceEvent = Unchecked.defaultof<ResourceEvent>

                            if notifications.TryGetCurrentState(resource.Name, &resourceEvent) then
                                Some(resource.Name, resourceEvent.Snapshot)
                            else
                                None)
                        |> Map.ofSeq

                    let states =
                        model.Resources
                        |> Seq.map (fun resource -> $"[{resource.Name}] {describeStartingResource snapshots resource}")
                        |> String.concat Environment.NewLine

                    // The states name what the start is waiting for, so they are written before anything that can fail.
                    $"Aspire AppHost still starting after {reportAfter.TotalSeconds:n0}s. Resource states:{Environment.NewLine}{states}"
                    |> removeTerminalControls
                    |> FixtureDiagnostics.redactSecrets (Map.ofList [ "service-bus", serviceBusConnection ])
                    |> report

                    let reading = Task.Run<string>(fun () -> describeUnfinishedStartAsync operations readLogsAsync run serviceBusConnection app)
                    reader <- reading
                    let! details = reading.WaitAsync(startReportTimeout)

                    report details
                with ex ->
                    report $"The unfinished start could not be described completely ({ex.GetType().Name})."

            do! finishStartAsync start reader
        }

    /// Wait for the peer using its own Aspire state and logs, including on restart.
    let internal readyPeerAsync (state: TestHostState) ct =
        task {
            let name = "grace-server-peer"
            let! env = getEnvironmentVariablesAsync state.App name
            let notifications = state.App.Services.GetRequiredService<ResourceNotificationService>()

            return!
                FixtureDiagnostics.waitWithReadinessDiagnosticsAsync (describeStartupFailure state.App notifications name env) (fun () ->
                    task {
                        let! address = waitForGraceServerListenAddressAsync name notifications env[Constants.EnvironmentVariables.GraceListenAddressFile] ct
                        use client = new HttpClient(BaseAddress = address)
                        do! waitForGraceServerHttpReadyAsync client ct
                        return address, int env[Constants.EnvironmentVariables.OrleansSiloPort]
                    })
        }

    /// Keep ownership of late startup work until it is safe to dispose the application.
    type internal StartupLifetime() =
        let mutable pending = Task.CompletedTask
        let mutable cleanup = Task.CompletedTask

        /// Completes when the failed run no longer has work in flight.
        member _.Cleanup = cleanup

        /// Bound the caller's wait without cancelling resource creation.
        member _.StartAsync(start: Task, timeout: TimeSpan) =
            task {
                pending <- start

                use timer = new CancellationTokenSource()
                let! first = Task.WhenAny(start, Task.Delay(timeout, timer.Token))
                timer.Cancel()

                if not (obj.ReferenceEquals(first, start)) then
                    raise (TimeoutException("Timed out waiting for Aspire AppHost StartAsync or its startup report. Cleanup will wait for both to finish."))

                do! start
            }

        /// Dispose once, after startup settles. Only a completed cleanup may allow a SQL retry.
        member _.FailAsync(fail: unit -> Task<'T>, timeout: TimeSpan, failure: exn) =
            task {
                let deferred = not pending.IsCompleted

                let work =
                    Task.Run<'T>(fun () ->
                        task {
                            try
                                do! pending
                            with _ ->
                                ()

                            return! fail ()
                        })

                cleanup <- work

                work.ContinueWith(fun (finished: Task<'T>) -> finished.Exception |> ignore)
                |> ignore

                if deferred then
                    return raise failure
                else
                    use timer = new CancellationTokenSource()
                    let! first = Task.WhenAny(work :> Task, Task.Delay(timeout, timer.Token))
                    timer.Cancel()

                    if not (obj.ReferenceEquals(first, work)) then
                        return raise (TimeoutException("Timed out waiting for failed Aspire AppHost cleanup.", failure))
                    else
                        return! work
            }

    /// Prevent another attempt from changing the run environment during deferred cleanup.
    let private unfinishedRuns = System.Collections.Concurrent.ConcurrentDictionary<Task, unit>()

    /// Starts one new test host, and cleans up everything it created if it fails to start. Each call owns a new run, with
    /// its own cleanup choice, application and topic.
    let private startHostOnceAsync (operations: RunOperations) withoutRedis withPeer (bootstrapUserId: string) =
        Grace.CLI.Tests.TestUserDirectory.requireRedirect ()

        if not unfinishedRuns.IsEmpty then
            invalidOp "A previous Aspire AppHost startup or cleanup is still pending."

        let lifetime = StartupLifetime()
        let run = TestRunResources.startRun ()
        let runId = run.Id
        let mutable appToCleanup: DistributedApplication option = None
        let mutable topicToCleanup: (string * string) option = None

        task {
            resetDescriptionClearPreAppendTestGate ()
            logProgress "Aspire setup starting."

            Environment.SetEnvironmentVariable("GRACE_TESTING", "1")

            if String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GRACE_TEST_SERVER_CLEANUP")) then
                Environment.SetEnvironmentVariable("GRACE_TEST_SERVER_CLEANUP", "1")

            Environment.SetEnvironmentVariable("GRACE_TEST_RUN_ID", runId)

            // Grace.Server could inherit these from the shell that runs the tests.
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DiffContainerName, null)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GracePubSubSystem, null)

            Environment.SetEnvironmentVariable("ASPIRE_RESOURCE_MODE", "Local")
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceAuthOidcAuthority, "https://auth.grace.test")
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceAuthOidcAudience, "https://api.grace.test")
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceAuthOidcCliClientId, "grace-cli-test-client")
            Environment.SetEnvironmentVariable("grace__webhooks__outbound_urls__allow_unsafe_local_development", "true")

            if not <| String.IsNullOrWhiteSpace bootstrapUserId then
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceAuthzBootstrapSystemAdminUsers, bootstrapUserId)

            Program.HostedOperationsConnection() |> ignore
            let serviceBusConnectionString = requireTestServiceBusConnectionString ()
            let serviceBusTopic = $"grace-test-{Guid.NewGuid():N}"
            let serviceBusSubscription = "grace-server"

            do!
                operations.CreateTopicAsync serviceBusConnectionString serviceBusTopic serviceBusSubscription (fun () ->
                    topicToCleanup <- Some(serviceBusConnectionString, serviceBusTopic))

            // Never sweep other runs at startup. The coordinator expires finished results separately.
            logProgress "building Aspire AppHost."
            // AppHost reads its own user secrets inside the test process before it returns the builder.
            let emptyAppData = Directory.CreateDirectory(Path.Combine(Program.GetIsolatedRunTempDirectory(runId), "appdata")).FullName

            let! builder =
                task {
                    let previous = Environment.GetEnvironmentVariable("APPDATA")

                    try
                        Environment.SetEnvironmentVariable("APPDATA", emptyAppData)
                        return! DistributedApplicationTestingBuilder.CreateAsync<Projects.Grace_Aspire_AppHost>()
                    finally
                        Environment.SetEnvironmentVariable("APPDATA", previous)
                }

            let descriptionClearPreAppendTestGatePort, _ = startDescriptionClearPreAppendTestGate 0

            let graceServerResource: IResourceWithEnvironment =
                builder.Resources
                |> Seq.tryPick (fun resource ->
                    match resource with
                    | :? IResourceWithEnvironment as project when project.Name = graceServerResourceName -> Some project
                    | _ -> None)
                |> Option.defaultWith (fun () -> failwith $"Resource '{graceServerResourceName}' was not added by the test AppHost.")

            builder
                .CreateResourceBuilder(graceServerResource)
                .WithEnvironment("GRACE_TESTING", "1")
                // Both test servers use the same fabricated encryption key, independent of developer settings.
                .WithEnvironment("Grace__Webhooks__EncryptionKey", Convert.ToBase64String(Array.create 32 42uy))
                .WithEnvironment(Constants.EnvironmentVariables.AzureServiceBusConnectionString, serviceBusConnectionString)
                .WithEnvironment(Constants.EnvironmentVariables.AzureServiceBusNamespace, String.Empty)
                .WithEnvironment(Constants.EnvironmentVariables.AzureServiceBusTopic, serviceBusTopic)
                .WithEnvironment(Constants.EnvironmentVariables.AzureServiceBusSubscription, serviceBusSubscription)
                .WithEnvironment(descriptionClearPreAppendTestGatePortEnvironmentVariable, string descriptionClearPreAppendTestGatePort)
                .WithEnvironment(fun (context: EnvironmentCallbackContext) ->
                    if withoutRedis then
                        context.EnvironmentVariables[Constants.EnvironmentVariables.RedisHost] <- String.Empty

                    let name = Constants.EnvironmentVariables.GraceContributorOwnedWorkEnabled

                    match contributorOwnedWorkEnabledAtStart with
                    | Some enabled -> context.EnvironmentVariables[name] <- (if enabled then "true" else "false")
                    | None -> context.EnvironmentVariables.Remove(name) |> ignore)
                .WithEnvironment(fun (context: EnvironmentCallbackContext) ->
                    let pubSubProvider, diffContainerName, appData = startupSettings

                    for name, value in
                        [
                            Constants.EnvironmentVariables.GracePubSubSystem, pubSubProvider
                            Constants.EnvironmentVariables.DiffContainerName, diffContainerName
                            "APPDATA", Some(defaultArg appData emptyAppData)
                        ] do
                        match value with
                        | Some value -> context.EnvironmentVariables[name] <- value
                        | None -> context.EnvironmentVariables.Remove(name) |> ignore)
                .WithEnvironment(Grace.Actors.LibraryWake.FaultRepositoryIdVariable, libraryWakeFaultRepositoryId.ToString("D"))
                .WithEnvironment(Grace.Actors.LostStorageAcknowledgement.RepositoryIdVariable, lostStorageAcknowledgementRepositoryId.ToString("D"))
                .WithEnvironment(
                    Grace.Actors.Services.BranchDeletionSendFault.RepositoryIdVariable,
                    $"{branchDeletionSendFaultRepositoryId:D};{branchDeletionSendFaultRestartRepositoryId:D}@1;{branchDeletionSendFaultExpiredRetentionRepositoryId:D}@1"
                )
                .WithEnvironment(
                    Grace.Actors.LibraryTransfer.ExpiredWindowRepositoryIdVariable,
                    $"{libraryUploadExpiredRepositoryId:D};{libraryUploadSecondExpiredRepositoryId:D}@2;{libraryUploadPreparedAgainRepositoryId:D};{libraryUploadRejectedAfterExpiryRepositoryId:D}"
                )
            |> ignore

            configurePeer builder graceServerResource runId withPeer
            let checkTimeout = guardDependencyWaits dependencyWaitTimeout builder
            let! app = builder.BuildAsync()
            appToCleanup <- Some app
            logProgress "starting Aspire AppHost resources."

            try
                let start = startApplicationAsync operations getResourceLogsAsync run serviceBusConnectionString defaultWaitTimeout logProgress app
                do! lifetime.StartAsync(start, dependencyWaitTimeout + startReportTimeout)
            finally
                checkTimeout ()

            logProgress "Aspire AppHost started; waiting for resources."

            let notificationService = app.Services.GetRequiredService<ResourceNotificationService>()
            let model = app.Services.GetRequiredService<DistributedApplicationModel>()

            for resource in model.Resources do
                Console.WriteLine($"Resource: {resource.Name} ({resource.GetType().Name})")

                match resource with
                | :? IResourceWithEndpoints as resourceWithEndpoints ->
                    for endpoint in resourceWithEndpoints.GetEndpoints() do
                        let endpointName = endpoint.EndpointAnnotation.Name
                        let endpointUri = app.GetEndpoint(resource.Name, endpointName)
                        Console.WriteLine($"  Endpoint: {resource.Name}/{endpointName} -> {endpointUri}")
                | _ -> ()

            use cts = new CancellationTokenSource(defaultWaitTimeout)

            match tryFindResourceByName app azuriteResourceName with
            | Some _ ->
                Console.WriteLine($"Azurite resource detected: {azuriteResourceName}")
                do! waitForResourceHealthyAsync notificationService azuriteResourceName cts.Token
            | None -> Console.WriteLine("Azurite resource not found in model.")

            match tryFindResourceByName app redisResourceName with
            | Some _ ->
                Console.WriteLine($"Redis resource detected: {redisResourceName}")
                do! waitForResourceHealthyAsync notificationService redisResourceName cts.Token
            | None -> Console.WriteLine("Redis resource not found in model.")

            let cosmosResourceName =
                tryFindResourceName<AzureCosmosDBEmulatorResource> app
                |> Option.orElseWith (fun () -> tryFindResourceNameForTargetPort app 8081)

            match cosmosResourceName with
            | Some name ->
                Console.WriteLine($"Cosmos emulator resource detected: {name}")
                Console.WriteLine("Cosmos functional readiness probe will verify emulator access.")
            | None -> Console.WriteLine("Cosmos emulator resource not found in model.")

            logProgress "container resources reported healthy; validating service readiness."

            let! env = getEnvironmentVariablesAsync app graceServerResourceName

            let injectedDescriptionClearPreAppendTestGatePort = requireEnv graceServerResourceName descriptionClearPreAppendTestGatePortEnvironmentVariable env

            if not (String.Equals(injectedDescriptionClearPreAppendTestGatePort, string descriptionClearPreAppendTestGatePort, StringComparison.Ordinal)) then
                invalidOp "The Grace.Server test resource did not retain its generated description-clear test gate port."

            if env.ContainsKey Constants.EnvironmentVariables.DiffContainerName then
                invalidOp "The Aspire settings for Grace.Server name a Diff container, so hosted tests would not use the default."

            for line in FixtureDiagnostics.describeStartupEnvironment env do
                Console.WriteLine(line)

            requireStartupEnvironment graceServerResourceName env

            let cosmosConnectionString =
                env
                |> Map.tryFind Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                |> Option.defaultValue String.Empty

            let cosmosDatabaseName =
                env
                |> Map.tryFind Constants.EnvironmentVariables.AzureCosmosDBDatabaseName
                |> Option.defaultValue String.Empty

            let cosmosContainerName =
                env
                |> Map.tryFind Constants.EnvironmentVariables.AzureCosmosDBContainerName
                |> Option.defaultValue String.Empty

            do! waitForCosmosReadyAsync app env cosmosResourceName cosmosConnectionString cosmosDatabaseName cosmosContainerName

            try
                do! waitForResourceHealthyAsync notificationService graceServerResourceName cts.Token
            with ex ->
                let details = describeResourceState notificationService graceServerResourceName
                let! logLines = getResourceLogsAsync app graceServerResourceName
                // Grace.Server also fails to start when a resource it waits for fails, so this shows every resource.
                let! resourceDetails = getResourceLogSnapshotAsync app
                let! dockerDetails = tryGetDockerDiagnosticsAsync ()

                // Every test repeats the exception below, so the longer details are written once, here.
                $"grace-server failed to start.{Environment.NewLine}{resourceDetails}{Environment.NewLine}{dockerDetails}"
                |> FixtureDiagnostics.redactSecrets env
                |> logProgress

                let message = FixtureDiagnostics.formatStartupFailure details env logLines

                raiseServerStartFailure checkTimeout notificationService message ex

            let describeHttpReadinessFailureAsync = describeStartupFailure app notificationService graceServerResourceName env

            // A test run's Grace.Server binds port 0 and records the address it bound; fixed ports use the Aspire endpoint.
            let! endpointUri =
                task {
                    match env |> Map.tryFind Constants.EnvironmentVariables.GraceListenAddressFile with
                    | Some addressFile when not (String.IsNullOrWhiteSpace addressFile) ->
                        return!
                            FixtureDiagnostics.waitWithReadinessDiagnosticsAsync describeHttpReadinessFailureAsync (fun () ->
                                waitForGraceServerListenAddressAsync graceServerResourceName notificationService addressFile cts.Token)
                    | _ -> return app.GetEndpoint(graceServerResourceName, getEndpointName app graceServerResourceName)
                }

            // The factory's pooled handler, behind a guard that stops every request once a restart leaves the shared host unready.
            let client =
                new HttpClient(
                    new SharedServerUnreadyGuard(
                        (fun () -> sharedServerUnready),
                        new PublishedAnswerCheck(app.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler())
                    ),
                    disposeHandler = false
                )

            client.BaseAddress <- endpointUri
            client.Timeout <- getTimeout (TimeSpan.FromSeconds(100.0)) (TimeSpan.FromMinutes(5.0))

            do!
                FixtureDiagnostics.waitWithReadinessDiagnosticsAsync describeHttpReadinessFailureAsync (fun () ->
                    waitForGraceServerHttpReadyAsync client cts.Token)

            /// Tries to resolve get conn value without failing the caller.
            let tryGetConnValue (prefix: string) (value: string) =
                value.Split(';', StringSplitOptions.RemoveEmptyEntries)
                |> Array.tryPick (fun segment ->
                    if segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                        Some(segment.Substring(prefix.Length))
                    else
                        None)
                |> Option.defaultValue "<missing>"

            let cosmosConn =
                env
                |> Map.tryFind Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                |> Option.defaultValue String.Empty

            let cosmosEndpoint = tryGetConnValue "AccountEndpoint=" cosmosConn
            let cosmosConnRedacted = redactCosmosConnectionString cosmosConn

            let serviceBusConn =
                env
                |> Map.tryFind Constants.EnvironmentVariables.AzureServiceBusConnectionString
                |> Option.defaultValue String.Empty

            let serviceBusEndpoint = describeServiceBusEndpoint serviceBusConn

            let diagnosticsLine =
                $"GraceServer endpoint={endpointUri}; UsingBase={client.BaseAddress}; CosmosEndpoint={cosmosEndpoint}; CosmosConn={cosmosConnRedacted}; ServiceBusEndpoint={serviceBusEndpoint}"

            // Progress output, not a shared temp file: concurrent runs appending to one file can fail with IOException.
            logProgress diagnosticsLine

            let baseAddress = endpointUri.ToString().TrimEnd('/')

            let state =
                {
                    App = app
                    Client = client
                    GraceServerBaseAddress = baseAddress
                    CosmosConnectionString = cosmosConnectionString
                    CosmosDatabaseName = cosmosDatabaseName
                    CosmosContainerName = cosmosContainerName
                    ServiceBusConnectionString = serviceBusConnectionString
                    ServiceBusTopic = serviceBusTopic
                    ServiceBusServerSubscription = serviceBusSubscription
                    Run = Some run
                    ServiceBusTestSubscription = $"{serviceBusSubscription}-tests"
                }

            do! waitForServiceBusReadyAsync state

            logProgress "containers and service readiness checks complete."

            return state
        }
        |> fun startupTask ->
            task {
                try
                    return! startupTask
                with startupFailure ->
                    resetDescriptionClearPreAppendTestGate ()

                    let fail () = failStartupAsync operations run appToCleanup topicToCleanup startupFailure

                    try
                        return! lifetime.FailAsync(fail, startReportTimeout, startupFailure)
                    finally
                        let cleanup = lifetime.Cleanup

                        if not cleanup.IsCompleted then
                            unfinishedRuns.TryAdd(cleanup, ()) |> ignore

                            cleanup.ContinueWith(fun (finished: Task) -> unfinishedRuns.TryRemove finished |> ignore)
                            |> ignore
            }

    /// Starts a host, and once more when SQL Server exited during startup. SQL Server 2025 sometimes crashes while its
    /// container starts on a busy machine (https://github.com/microsoft/mssql-docker/issues/977). A failed cleanup wraps
    /// that failure in an AggregateException, so a second host never starts beside what the first one left behind.
    let internal retryOnceAfterSqlServerExitAsync (startOnceAsync: unit -> Task<'T>) =
        task {
            try
                return! startOnceAsync ()
            with :? SqlServerExitedException ->
                logProgress "SQL Server exited while it was starting. Starting a new test host once more."
                return! startOnceAsync ()
        }

    /// Start the SQL-only diagnostic and wait for its database.
    let internal startOperationsAsync (notifications: ResourceNotificationService) (start: unit -> Task) (ct: CancellationToken) =
        task {
            try
                do! start ()
                let! _ = notifications.WaitForResourceHealthyAsync("operations", ct)
                return ()
            with :? DistributedApplicationException as ex when not ct.IsCancellationRequested && hasExited notifications sqlServerResourceName ->
                raise (SqlServerExitedException("SQL Server exited while starting the Operations database.", ex))
        }

    /// Starts a new test host with the given Docker and Azure operations.
    let internal startNewHostWithOperationsAsync operations withPeer bootstrapUserId =
        retryOnceAfterSqlServerExitAsync (fun () -> startHostOnceAsync operations false withPeer bootstrapUserId)

    /// Starts a new host with the Docker CLI and the Azure Service Bus test namespace.
    let private startNewHostAsync withPeer bootstrapUserId = startNewHostWithOperationsAsync liveOperations withPeer bootstrapUserId

    /// Defines start behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let startAsync (bootstrapUserId: string) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                match sharedState with
                | Some _ when sharedServerUnready.IsSome -> return invalidOp (unusableSharedServerMessage sharedServerUnready.Value)
                | Some state ->
                    ensureBootstrapCompatible bootstrapUserId
                    return state
                | None ->
                    let! state = startNewHostAsync false bootstrapUserId
                    sharedBootstrapUserId <- Some bootstrapUserId
                    sharedState <- Some state
                    return state
            finally
                sharedStateLock.Release() |> ignore
        }

    /// Gets the ephemeral loopback listener injected into the currently running Grace.Server test resource.
    let getDescriptionClearPreAppendTestGate () =
        sharedDescriptionClearPreAppendTestGate
        |> Option.defaultWith (fun () ->
            match sharedDescriptionClearPreAppendTestGatePort with
            | Some port -> startDescriptionClearPreAppendTestGate port
            | None -> failwith "The Grace.Server test gate is unavailable before the Aspire host starts.")

    /// Stops a completed description-clear test gate without allowing a stale test to clear a newer listener.
    let releaseDescriptionClearPreAppendTestGate (listener: TcpListener) =
        match sharedDescriptionClearPreAppendTestGate with
        | Some(_, activeListener) when Object.ReferenceEquals(activeListener, listener) -> stopDescriptionClearPreAppendTestGate ()
        | _ -> listener.Stop()

    /// Starts a fresh host owned only by an explicitly selected measurement fixture.
    let private startDedicatedAsync withoutRedis withPeer (bootstrapUserId: string) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                if sharedState.IsSome then
                    invalidOp "An isolated Aspire measurement host cannot start after the shared integration host."
            finally
                sharedStateLock.Release() |> ignore

            return! retryOnceAfterSqlServerExitAsync (fun () -> startHostOnceAsync liveOperations withoutRedis withPeer bootstrapUserId)
        }

    /// Keep measurement runs on their original single server.
    let startIsolatedAsync bootstrapUserId = startDedicatedAsync false false bootstrapUserId

    /// Leave the Redis host unset on one dedicated server.
    let internal startWithoutRedisAsync bootstrapUserId = startDedicatedAsync true false bootstrapUserId

    /// Only the explicit peer fixture owns this pair.
    let internal startPairAsync bootstrapUserId = startDedicatedAsync false true bootstrapUserId

    /// Stops and disposes the test host before removing its cloud topic, with the given Docker and Azure operations.
    let internal stopWithOperationsAsync operations (state: TestHostState) =
        task {
            try
                logProgress "stopping Aspire before deleting the Azure Service Bus topic."
                do! cleanupHostAndTopicAsync operations (Some state.App) state.Run (Some(state.ServiceBusConnectionString, state.ServiceBusTopic))
            finally
                resetDescriptionClearPreAppendTestGate ()
        }

    /// Stops and disposes the test host before removing its cloud topic.
    let stopIsolatedAsync (state: TestHostState) = stopWithOperationsAsync liveOperations state

    /// Disposes the shared host and its resources before the test process exits.
    let stopAsync (state: TestHostState option) =
        task {
            match state with
            | None -> resetDescriptionClearPreAppendTestGate ()
            | Some run -> do! stopIsolatedAsync run
        }

    /// Runs offline preparation and always attempts recovery, retaining both failures when necessary.
    let prepareStoppedServerAndRecoverAsync (prepare: unit -> Task<unit>) (start: unit -> Task<unit>) =
        task {
            let! preparationError =
                task {
                    try
                        do! prepare ()
                        return None
                    with error ->
                        return Some error
                }

            try
                do! start ()
            with startError ->
                match preparationError with
                | Some error -> raise (AggregateException("Offline preparation and server recovery failed.", error, startError))
                | None -> raise startError

            return preparationError
        }

    /// Tracks how far one Grace.Server restart got: the phase in progress, and whether HTTP readiness was observed.
    type RestartProgress() =
        /// The restart step in progress, named by the harness, never taken from a command or exception message.
        member val Phase = "before command" with get, set
        /// Whether Grace.Server answered HTTP readiness after the command.
        member val Ready = false with get, set

    /// Runs one restart. If it fails before HTTP readiness, records the phase, elapsed time and typed state, then rethrows
    /// the original failure unchanged. A failure after readiness, such as a failed offline edit, records nothing.
    let failClosedUnlessReadyAsync (recordUnready: string -> unit) (describeState: unit -> string) (restart: RestartProgress -> Task<'T>) =
        task {
            let progress = RestartProgress()
            let elapsed = Stopwatch.StartNew()

            try
                return! restart progress
            with failure ->
                if not progress.Ready then
                    recordUnready
                        $"Grace.Server restart failed before HTTP readiness: phase={progress.Phase}; elapsed={elapsed.Elapsed.TotalSeconds:n1}s; {describeState ()}."

                ExceptionDispatchInfo.Capture(failure).Throw()
                return Unchecked.defaultof<'T>
        }

    /// The Aspire resource states named in diagnostics. Any other state text is reported as "other".
    let private knownResourceStates =
        set
            [
                KnownResourceStates.Running
                KnownResourceStates.Starting
                KnownResourceStates.Stopping
                KnownResourceStates.Exited
                KnownResourceStates.Finished
                KnownResourceStates.FailedToStart
                KnownResourceStates.NotStarted
                KnownResourceStates.Waiting
                KnownResourceStates.RuntimeUnhealthy
                "Unknown"
            ]

    /// Formats typed resource state facts: a known state name, the health status, the exit code, and whether Aspire
    /// recorded a stop time.
    let formatStateFacts (state: string) (health: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus option) (exitCode: int option) (stopped: bool) =
        let stateName =
            if String.IsNullOrWhiteSpace state then "none"
            elif knownResourceStates.Contains state then state
            else "other"

        let healthName = health |> Option.map string |> Option.defaultValue "none"

        let exitCodeText = exitCode |> Option.map string |> Option.defaultValue "none"

        let stopTimestamp = if stopped then "present" else "none"
        $"state={stateName}; health={healthName}; exitCode={exitCodeText}; stopTimestamp={stopTimestamp}"

    /// Describes Grace.Server's current Aspire state with typed facts only, never health reports, logs or messages.
    let private describeGraceServerStateFacts (notificationService: ResourceNotificationService) =
        let mutable resourceEvent = Unchecked.defaultof<ResourceEvent>

        if not (notificationService.TryGetCurrentState(graceServerResourceName, &resourceEvent)) then
            "state=unavailable"
        else
            let snapshot = resourceEvent.Snapshot

            formatStateFacts
                (if isNull snapshot.State then String.Empty else snapshot.State.Text)
                (Option.ofNullable snapshot.HealthStatus)
                (Option.ofNullable snapshot.ExitCode)
                snapshot.StopTimeStamp.HasValue

    /// Observes restart transitions, optionally pausing at a terminal stopped state for offline test edits.
    let private restartGraceServerCoreAsync (state: TestHostState) (restartContext: string) (offlinePreparation: (unit -> Task<unit>) option) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                let notificationService = state.App.Services.GetRequiredService<ResourceNotificationService>()

                let isShared =
                    sharedState
                    |> Option.exists (fun shared -> Object.ReferenceEquals(shared, state))

                /// Logs why a restart left Grace.Server unready, and keeps later fixtures off the shared host it left behind.
                let recordUnready (reason: string) =
                    logProgress reason

                    if isShared then
                        sharedServerUnready <- Some reason

                /// Runs the restart, marking each phase and the moment HTTP readiness is observed.
                let restartBody (progress: RestartProgress) =
                    task {
                        let normalizedRestartContext = normalizeRestartContext restartContext
                        Console.WriteLine($"Restarting Grace.Server Aspire project resource for {normalizedRestartContext}...")
                        let commandService = state.App.Services.GetRequiredService<ResourceCommandService>()
                        let notificationService = state.App.Services.GetRequiredService<ResourceNotificationService>()
                        use cts = new CancellationTokenSource(defaultWaitTimeout)

                        if offlinePreparation.IsSome then
                            let mutable beforeStop = Unchecked.defaultof<ResourceEvent>

                            if
                                not (notificationService.TryGetCurrentState(graceServerResourceName, &beforeStop))
                                || beforeStop.Snapshot.State.Text <> KnownResourceStates.Running
                            then
                                invalidOp "Shared offline preparation requires a running Grace.Server before the stop command."

                        let events = notificationService.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token)

                        let mutable preparationError: exn option = None

                        try
                            try
                                let commandStartedAt = DateTimeOffset.UtcNow
                                let mutable nextResourceEvent = events.MoveNextAsync().AsTask()

                                let command =
                                    if offlinePreparation.IsSome then
                                        KnownResourceCommands.StopCommand
                                    else
                                        KnownResourceCommands.RestartCommand

                                progress.Phase <- $"{command} command"
                                let! result = commandService.ExecuteCommandAsync(graceServerResourceName, command, cts.Token)

                                if not result.Success then
                                    let errorMessage =
                                        if not (String.IsNullOrWhiteSpace result.Message) then result.Message
                                        elif result.Canceled then "Restart command was canceled."
                                        else "Restart command failed without details."

                                    raise (InvalidOperationException($"Grace.Server restart failed during {normalizedRestartContext}: {errorMessage}"))

                                let commandCompletedAt = DateTimeOffset.UtcNow
                                progress.Phase <- "resource events"
                                logProgress $"Grace.Server {command} command completed for '{normalizedRestartContext}'."
                                let mutable healthyEvent: ResourceEvent option = None
                                let mutable nonReadyEvent: (DateTimeOffset * ResourceEvent) option = None
                                let mutable offlineCompleted = false

                                while healthyEvent.IsNone do
                                    let! hasEvent = nextResourceEvent

                                    if not hasEvent then
                                        invalidOp "Grace.Server resource event observation ended before fresh Healthy evidence."

                                    let resourceEvent = events.Current

                                    if resourceEvent.Resource.Name.Equals(graceServerResourceName, StringComparison.OrdinalIgnoreCase) then
                                        let resourceState = resourceEvent.Snapshot.State.Text

                                        let isHealthy =
                                            resourceEvent.Snapshot.HealthStatus.HasValue
                                            && resourceEvent.Snapshot.HealthStatus.Value = Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy

                                        let hasNamedNonRunningState =
                                            not (String.IsNullOrWhiteSpace resourceState)
                                            && not (String.Equals(resourceState, "Unknown", StringComparison.OrdinalIgnoreCase))
                                            && not (String.Equals(resourceState, KnownResourceStates.Running, StringComparison.Ordinal))

                                        let hasKnownNonHealthyStatus = resourceEvent.Snapshot.HealthStatus.HasValue && not isHealthy

                                        let isStopped =
                                            resourceState = KnownResourceStates.Exited
                                            || resourceState = KnownResourceStates.Finished
                                            || resourceState = KnownResourceStates.NotStarted

                                        if offlinePreparation.IsSome && not offlineCompleted && isStopped then
                                            nonReadyEvent <- Some(DateTimeOffset.UtcNow, resourceEvent)
                                            logProgress $"Grace.Server observed stopped for '{normalizedRestartContext}'; preparing offline scenarios."

                                            /// Starts after the observed terminal event, even if offline edits failed.
                                            let start () =
                                                task {
                                                    let! started =
                                                        commandService.ExecuteCommandAsync(
                                                            graceServerResourceName,
                                                            KnownResourceCommands.StartCommand,
                                                            cts.Token
                                                        )

                                                    if not started.Success then
                                                        invalidOp $"Grace.Server start failed during {normalizedRestartContext}: {started.Message}"

                                                    logProgress $"Grace.Server Start command completed for '{normalizedRestartContext}'."
                                                }

                                            progress.Phase <- "offline preparation and start"
                                            let! error = prepareStoppedServerAndRecoverAsync offlinePreparation.Value start
                                            progress.Phase <- "resource events"
                                            preparationError <- error
                                            offlineCompleted <- true

                                        if hasNamedNonRunningState || hasKnownNonHealthyStatus then
                                            if nonReadyEvent.IsNone then
                                                nonReadyEvent <- Some(DateTimeOffset.UtcNow, resourceEvent)
                                        elif
                                            nonReadyEvent.IsSome
                                            && isHealthy
                                            && (offlinePreparation.IsNone || offlineCompleted)
                                            && String.Equals(resourceState, KnownResourceStates.Running, StringComparison.Ordinal)
                                        then
                                            healthyEvent <- Some resourceEvent

                                    if healthyEvent.IsNone then
                                        nextResourceEvent <- events.MoveNextAsync().AsTask()

                                let resourceEventObservedAt = DateTimeOffset.UtcNow
                                let resourceState = healthyEvent.Value.Snapshot.HealthStatus.Value.ToString()
                                let nonReadyEventObservedAt, observedNonReadyEvent = nonReadyEvent.Value
                                let nonReadyResourceState = observedNonReadyEvent.Snapshot.State.Text

                                let nonReadyHealthStatus =
                                    if observedNonReadyEvent.Snapshot.HealthStatus.HasValue then
                                        observedNonReadyEvent.Snapshot.HealthStatus.Value.ToString()
                                    else
                                        "Unknown"

                                logProgress (formatResourceHealthWaitHealthyProgress graceServerResourceName (Some normalizedRestartContext))
                                progress.Phase <- "HTTP readiness"
                                do! waitForGraceServerHttpReadyAsync state.Client cts.Token
                                progress.Ready <- true
                                let httpReadyObservedAt = DateTimeOffset.UtcNow
                                logProgress $"Grace.Server HTTP readiness recovered after intentional restart '{normalizedRestartContext}'."
                                Console.WriteLine($"Grace.Server Aspire project resource restart completed for {normalizedRestartContext}.")

                                match preparationError with
                                | Some error ->
                                    preparationError <- None
                                    raise (InvalidOperationException("Offline scenario preparation failed; Grace.Server recovered to HTTP readiness.", error))
                                | None -> ()

                                return
                                    {
                                        CommandStartedAt = commandStartedAt
                                        CommandCompletedAt = commandCompletedAt
                                        NonReadyEventObservedAt = nonReadyEventObservedAt
                                        NonReadyResourceState = nonReadyResourceState
                                        NonReadyHealthStatus = nonReadyHealthStatus
                                        ResourceEventObservedAt = resourceEventObservedAt
                                        ResourceState = resourceState
                                        HttpReadyObservedAt = httpReadyObservedAt
                                    }
                            with recoveryError ->
                                match preparationError with
                                | Some error ->
                                    return
                                        raise (
                                            AggregateException("Offline preparation failed and Grace.Server did not recover readiness.", error, recoveryError)
                                        )
                                | None -> return raise recoveryError
                        finally
                            events.DisposeAsync().AsTask().GetAwaiter().GetResult()
                    }

                return! failClosedUnlessReadyAsync recordUnready (fun () -> describeGraceServerStateFacts notificationService) restartBody
            finally
                sharedStateLock.Release() |> ignore
        }

    /// Restarts Grace.Server and returns fresh post-command resource-event and HTTP-readiness evidence.
    let restartGraceServerWithEvidenceAsync state restartContext = restartGraceServerCoreAsync state restartContext None

    /// Shares one observed stopped-server window across prepared scenarios and restores HTTP readiness before returning.
    let restartGraceServerWithOfflinePreparationAsync state restartContext prepare = restartGraceServerCoreAsync state restartContext (Some prepare)

    /// Restarts Grace.Server with a scenario label for deliberate restart diagnostics.
    let restartGraceServerAsync (state: TestHostState) (restartContext: string) =
        task {
            let! _ = restartGraceServerWithEvidenceAsync state restartContext
            return ()
        }

    /// Restarts Grace.Server with the contributor-owned work setting on, off, or left out of its environment (None). The
    /// server reads it only at startup.
    let restartGraceServerWithContributorOwnedWorkAsync (state: TestHostState) (enabled: bool option) (restartContext: string) =
        task {
            contributorOwnedWorkEnabledAtStart <- enabled
            do! restartGraceServerAsync state restartContext
        }

    /// Restarts Grace.Server with this pub-sub provider, Diff container name and APPDATA directory. Omit APPDATA to use the run's empty directory.
    let restartGraceServerWithStartupSettingsAsync (state: TestHostState) pubSubProvider diffContainerName appData (restartContext: string) =
        task {
            startupSettings <- (pubSubProvider, diffContainerName, appData)
            do! restartGraceServerAsync state restartContext
        }

    /// Restarts Grace.Server with the settings other hosted tests expect.
    let restoreGraceServerStartupSettingsAsync (state: TestHostState) (restartContext: string) =
        task {
            startupSettings <- usualStartupSettings
            do! restartGraceServerAsync state restartContext
        }

    /// Reads the console output Aspire has kept for Grace.Server, which can include earlier starts.
    let readGraceServerConsoleLinesAsync (state: TestHostState) = getResourceLogsAsync state.App graceServerResourceName

    /// Stops Grace.Server and does not return until Aspire observes a terminal non-running resource state.
    let stopGraceServerAsync (state: TestHostState) (stopContext: string) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                let normalizedContext = normalizeRestartContext stopContext
                Console.WriteLine($"Stopping Grace.Server Aspire project resource for {normalizedContext}...")
                let commandService = state.App.Services.GetRequiredService<ResourceCommandService>()
                let notificationService = state.App.Services.GetRequiredService<ResourceNotificationService>()
                use cts = new CancellationTokenSource(defaultWaitTimeout)
                let! result = commandService.ExecuteCommandAsync(graceServerResourceName, KnownResourceCommands.StopCommand, cts.Token)

                if not result.Success then
                    let errorMessage =
                        if not (String.IsNullOrWhiteSpace result.Message) then result.Message
                        elif result.Canceled then "Stop command was canceled."
                        else "Stop command failed without details."

                    raise (InvalidOperationException($"Grace.Server stop failed during {normalizedContext}: {errorMessage}"))

                let terminalStates =
                    [|
                        KnownResourceStates.Exited
                        KnownResourceStates.Finished
                        KnownResourceStates.NotStarted
                    |]

                let! _ = notificationService.WaitForResourceAsync(graceServerResourceName, terminalStates, cts.Token)
                logProgress $"Grace.Server reached a terminal stopped state for '{normalizedContext}'."
            finally
                sharedStateLock.Release() |> ignore
        }

    /// Starts a stopped Grace.Server and returns timestamps bounding fresh Aspire health plus successful HTTP readiness.
    let startGraceServerAsync (state: TestHostState) (startContext: string) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                let normalizedContext = normalizeRestartContext startContext
                Console.WriteLine($"Starting Grace.Server Aspire project resource for {normalizedContext}...")
                let commandService = state.App.Services.GetRequiredService<ResourceCommandService>()
                let notificationService = state.App.Services.GetRequiredService<ResourceNotificationService>()
                use cts = new CancellationTokenSource(defaultWaitTimeout)
                let commandStartedAt = DateTimeOffset.UtcNow
                let! result = commandService.ExecuteCommandAsync(graceServerResourceName, KnownResourceCommands.StartCommand, cts.Token)

                if not result.Success then
                    let errorMessage =
                        if not (String.IsNullOrWhiteSpace result.Message) then result.Message
                        elif result.Canceled then "Start command was canceled."
                        else "Start command failed without details."

                    raise (InvalidOperationException($"Grace.Server start failed during {normalizedContext}: {errorMessage}"))

                do! waitForResourceHealthyWithProgressContextAsync notificationService graceServerResourceName cts.Token None

                let healthObservedAt = DateTimeOffset.UtcNow
                do! waitForGraceServerHttpReadyAsync state.Client cts.Token
                logProgress $"Grace.Server HTTP readiness recovered after explicit start '{normalizedContext}'."
                Console.WriteLine($"Grace.Server Aspire project resource start completed for {normalizedContext}.")
                return commandStartedAt, healthObservedAt
            finally
                sharedStateLock.Release() |> ignore
        }

    /// Restarts the pinned Redis resource and requires a post-command event plus a Healthy snapshot before returning.
    let restartRedisAsync (state: TestHostState) =
        task {
            do! sharedStateLock.WaitAsync()

            try
                let notificationService = state.App.Services.GetRequiredService<ResourceNotificationService>()
                let mutable preCommandEvent = Unchecked.defaultof<ResourceEvent>

                if not (notificationService.TryGetCurrentState(redisResourceName, &preCommandEvent)) then
                    invalidOp "The pinned Redis resource did not expose a pre-command Aspire snapshot."

                let preCommandStartTimestamp = box preCommandEvent.Snapshot.StartTimeStamp
                let commandService = state.App.Services.GetRequiredService<ResourceCommandService>()
                use cts = new CancellationTokenSource(defaultWaitTimeout)
                let mutable commandIssued = false

                let postCommandEventTask =
                    task {
                        use enumerator = notificationService.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token)

                        let mutable observed: ResourceEvent option = None

                        while observed.IsNone do
                            let! hasNext = enumerator.MoveNextAsync().AsTask()

                            if not hasNext then
                                invalidOp "The Aspire resource event stream ended before Redis restart evidence was observed."

                            let resourceEvent = enumerator.Current

                            if
                                commandIssued
                                && resourceEvent.Resource.Name.Equals(redisResourceName, StringComparison.Ordinal)
                                && not (Object.Equals(box resourceEvent.Snapshot.StartTimeStamp, preCommandStartTimestamp))
                            then
                                observed <- Some resourceEvent

                        return observed.Value
                    }

                commandIssued <- true

                let! result =
                    task {
                        try
                            return! commandService.ExecuteCommandAsync(redisResourceName, KnownResourceCommands.RestartCommand, cts.Token)
                        with ex ->
                            cts.Cancel()
                            return raise ex
                    }

                if not result.Success then
                    cts.Cancel()

                    let errorMessage =
                        if not (String.IsNullOrWhiteSpace result.Message) then result.Message
                        elif result.Canceled then "Restart command was canceled."
                        else "Restart command failed without details."

                    invalidOp $"Redis restart command failed: {errorMessage}"

                let! _ = postCommandEventTask

                do! waitForResourceHealthyWithProgressContextAsync notificationService redisResourceName cts.Token None
                let mutable postCommandEvent = Unchecked.defaultof<ResourceEvent>

                if not (notificationService.TryGetCurrentState(redisResourceName, &postCommandEvent)) then
                    invalidOp "The pinned Redis resource did not expose a post-command Aspire snapshot."

                return
                    {
                        PostCommandResourceEventObserved = true
                        PreCommandStartTimestamp = string preCommandEvent.Snapshot.StartTimeStamp
                        PostCommandStartTimestamp = string postCommandEvent.Snapshot.StartTimeStamp
                        PostCommandState = string postCommandEvent.Snapshot.State
                        PostCommandHealth = string postCommandEvent.Snapshot.HealthStatus
                    }
            finally
                sharedStateLock.Release() |> ignore
        }

    /// Builds a receiver on the run's one Service Bus test subscription. It deletes each message it reads, so two
    /// fixtures that receive at the same time can take each other's events; callers stay NonParallelizable.
    let private createServiceBusReceiver (state: TestHostState) =
        let options = ServiceBusReceiverOptions(ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete)
        let client = ServiceBusClient(state.ServiceBusConnectionString)
        let receiver = client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusTestSubscription, options)
        client, receiver

    /// Deletes every message waiting on the run's test subscription and returns how many it deleted.
    let drainServiceBusAsync (state: TestHostState) =
        task {
            /// Defines client behavior for the surrounding tests used by the server integration aspire Test Host scenario.
            let client, receiver = createServiceBusReceiver state
            use _client = client
            use _receiver = receiver

            let mutable drainedCount = 0
            let mutable keepGoing = true

            // The subscription holds every event the run has published since the last drain, so each receive takes a
            // batch. The drain ends after one second with nothing to receive.
            while keepGoing do
                let! messages = receiver.ReceiveMessagesAsync(500, TimeSpan.FromSeconds(1.0))

                if messages.Count = 0 then
                    keepGoing <- false
                else
                    drainedCount <- drainedCount + messages.Count

            return drainedCount
        }

    /// Waits for the requested Owner Created event without retaining unrelated message bodies.
    let waitForOwnerCreatedEventAsync (state: TestHostState) (ownerId: string) =
        task {
            /// Defines client behavior for the surrounding tests used by the server integration aspire Test Host scenario.
            let client, receiver = createServiceBusReceiver state
            use _client = client
            use _receiver = receiver

            let sw = Stopwatch.StartNew()
            let timeout = TimeSpan.FromSeconds(30.0)
            let mutable receivedCount = 0

            let mutable parsedOwnerId = Guid.Empty
            let hasParsedOwnerId = Guid.TryParse(ownerId, &parsedOwnerId)
            let mutable found: ServiceBusReceivedMessage option = None

            while found.IsNone do
                let remaining = timeout - sw.Elapsed

                if remaining <= TimeSpan.Zero then
                    raise (TimeoutException($"Timed out waiting for Owner Created on the Service Bus test subscription. Messages received: {receivedCount}."))

                let waitTime =
                    if remaining < TimeSpan.FromSeconds(2.0) then
                        remaining
                    else
                        TimeSpan.FromSeconds(2.0)

                let! message = receiver.ReceiveMessageAsync(waitTime)

                if not (isNull message) then
                    let body = message.Body.ToString()

                    receivedCount <- receivedCount + 1

                    /// Tries to resolve match owner created without failing the caller.
                    let tryMatchOwnerCreated (ownerEvent: Owner.OwnerEvent) =
                        match ownerEvent.Event with
                        | Owner.OwnerEventType.Created(createdOwnerId, _) when hasParsedOwnerId && createdOwnerId = parsedOwnerId -> true
                        | _ -> false

                    let matchesOwnerCreated =
                        try
                            match JsonSerializer.Deserialize<Events.GraceEvent>(body, Constants.JsonSerializerOptions) with
                            | Events.GraceEvent.OwnerEvent ownerEvent -> tryMatchOwnerCreated ownerEvent
                            | _ -> false
                        with _ ->
                            try
                                let ownerEvent = JsonSerializer.Deserialize<Owner.OwnerEvent>(body, Constants.JsonSerializerOptions)
                                tryMatchOwnerCreated ownerEvent
                            with _ ->
                                false

                    if matchesOwnerCreated then
                        found <- Some message

            return found.Value
        }

    let private serviceBusSendTimeout = TimeSpan.FromSeconds(10.0)

    /// Defines send service bus message behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let private sendServiceBusMessageAsync (state: TestHostState) (message: ServiceBusMessage) =
        task {
            use cts = new CancellationTokenSource(serviceBusSendTimeout)
            let client = ServiceBusClient(state.ServiceBusConnectionString)
            use _client = client
            let sender = client.CreateSender(state.ServiceBusTopic)

            try
                do! sender.SendMessageAsync(message, cts.Token)
            finally
                sender.DisposeAsync().AsTask().GetAwaiter().GetResult()
        }

    /// Defines send grace event behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let sendGraceEventAsync (state: TestHostState) (graceEvent: Events.GraceEvent) (metadata: Grace.Types.Common.EventMetadata) =
        task {
            let payload = JsonSerializer.SerializeToUtf8Bytes(graceEvent, Constants.JsonSerializerOptions)
            let message = ServiceBusMessage(payload)
            message.ContentType <- "application/json"
            message.Subject <- "GraceEvent"
            message.CorrelationId <- metadata.CorrelationId
            message.MessageId <- $"{metadata.CorrelationId}-{Guid.NewGuid():N}"
            message.ApplicationProperties["graceEventType"] <- getDiscriminatedUnionFullName graceEvent

            let metadataProperties = metadata.Properties |> Seq.toArray
            let mutable index = 0

            while index < metadataProperties.Length do
                let property = metadataProperties[index]
                message.ApplicationProperties[property.Key] <- property.Value
                index <- index + 1

            do! sendServiceBusMessageAsync state message
        }

    /// Defines send raw service bus message behavior for the surrounding tests used by the server integration aspire Test Host scenario.
    let sendRawServiceBusMessageAsync (state: TestHostState) (body: string) (messageId: string) (correlationId: string) =
        task {
            let message = ServiceBusMessage(BinaryData.FromString(body))
            message.ContentType <- "application/json"
            message.Subject <- "GraceEvent"
            message.CorrelationId <- correlationId
            message.MessageId <- messageId

            do! sendServiceBusMessageAsync state message
        }

    /// Receives one message for at most waitTime, returning None when the subscription stays empty.
    let private receiveOptionalMessageAsync (receiver: ServiceBusReceiver) (waitTime: TimeSpan) =
        task {
            let! message = receiver.ReceiveMessageAsync(waitTime)
            return Option.ofObj message
        }

    /// Shares the receiver lifetime and wait budget with callers that count reads.
    let private tryWaitForGraceEventCoreAsync receive (state: TestHostState) (timeout: TimeSpan) (predicate: Events.GraceEvent -> bool) =
        task {
            /// Defines client behavior for the surrounding tests used by the server integration aspire Test Host scenario.
            let client, receiver = createServiceBusReceiver state
            use _client = client
            use _receiver = receiver

            let sw = Stopwatch.StartNew()

            let tryMatch (message: ServiceBusReceivedMessage) =
                let body = message.Body.ToString()

                try
                    let graceEvent = JsonSerializer.Deserialize<Events.GraceEvent>(body, Constants.JsonSerializerOptions)

                    if predicate graceEvent then Some graceEvent else None
                with _ ->
                    Console.WriteLine("Could not deserialize or evaluate a GraceEvent on the Service Bus test subscription.")
                    None

            return! ServiceBusReceiveBudget.receiveUntilAsync (TimeSpan.FromSeconds(1.0)) timeout (fun () -> sw.Elapsed) (receive receiver) tryMatch
        }

    /// Returns None when the wait expires without a matching event.
    let tryWaitForGraceEventAsync state timeout predicate = tryWaitForGraceEventCoreAsync receiveOptionalMessageAsync state timeout predicate

    /// Reports only read counts and source observation when the derived event fails to arrive.
    let waitForDerivedEventAsync state timeout (description: string) isSource predicate =
        task {
            let mutable received = 0
            let mutable empty = 0
            let mutable sourceSeen = false

            /// Count deliveries even if their bodies cannot be decoded.
            let receive receiver waitTime =
                task {
                    let! message = receiveOptionalMessageAsync receiver waitTime
                    if message.IsSome then received <- received + 1 else empty <- empty + 1
                    return message
                }

            /// Remember the source across subsequent unrelated events.
            let matches graceEvent =
                sourceSeen <- sourceSeen || isSource graceEvent
                predicate graceEvent

            match! tryWaitForGraceEventCoreAsync receive state timeout matches with
            | Some graceEvent -> return graceEvent
            | None ->
                return
                    raise (
                        TimeoutException(
                            $"Timed out waiting for {description} on the Service Bus test subscription. Received={received}, emptyReads={empty}, sourceSeen={sourceSeen}."
                        )
                    )
        }

    /// Waits for the matching event. Callers supply a fixed operation name without event data.
    let waitForGraceEventAsync (state: TestHostState) (timeout: TimeSpan) (description: string) (predicate: Events.GraceEvent -> bool) =
        task {
            match! tryWaitForGraceEventAsync state timeout predicate with
            | Some graceEvent -> return graceEvent
            | None -> return raise (TimeoutException($"Timed out waiting for {description} on the Service Bus test subscription."))
        }

    /// Waits for a matching GraceEvent and returns the real Service Bus envelope that carried it.
    let waitForGraceEventMessageAsync (state: TestHostState) (timeout: TimeSpan) (description: string) (predicate: Events.GraceEvent -> bool) =
        task {
            let client, receiver = createServiceBusReceiver state
            use _client = client
            use _receiver = receiver

            let sw = Stopwatch.StartNew()

            let tryMatch (message: ServiceBusReceivedMessage) =
                try
                    let graceEvent = JsonSerializer.Deserialize<Events.GraceEvent>(message.Body.ToArray(), Constants.JsonSerializerOptions)

                    if predicate graceEvent then Some(graceEvent, message) else None
                with _ ->
                    None

            let! found =
                ServiceBusReceiveBudget.receiveUntilAsync
                    (TimeSpan.FromSeconds(1.0))
                    timeout
                    (fun () -> sw.Elapsed)
                    (receiveOptionalMessageAsync receiver)
                    tryMatch

            return
                found
                |> Option.defaultWith (fun () -> raise (TimeoutException($"Timed out waiting for {description} and its Service Bus envelope.")))
        }

    /// Creates a permissive local Cosmos client for integration assertions against the Aspire emulator.
    let createCosmosClient (state: TestHostState) = new CosmosClient(state.CosmosConnectionString, createLocalCosmosClientOptions ())

    /// Returns the exact clustering settings injected into the running Grace.Server test resource.
    let getOrleansClientConfigurationAsync (state: TestHostState) =
        task {
            let! env = getEnvironmentVariablesAsync state.App graceServerResourceName

            return
                requireEnv graceServerResourceName Constants.EnvironmentVariables.AzureStorageConnectionString env,
                requireEnv graceServerResourceName Constants.EnvironmentVariables.OrleansClusterId env,
                requireEnv graceServerResourceName Constants.EnvironmentVariables.OrleansServiceId env
        }

    /// Connects a real Orleans client to the hosted silo, for tests that reach a grain no route reaches the way they
    /// need, such as sending a counter command or forcing an activation to deactivate.
    module OrleansClient =
        open global.Azure.Data.Tables
        open Microsoft.Extensions.Hosting
        open Orleans
        open Orleans.Configuration
        open Orleans.Hosting
        open Orleans.Serialization
        open Orleans.Serialization.NodaTime

        /// Runs `useClient` with a client connected to the hosted silo, then disconnects it.
        let private connectAsync gateway (state: TestHostState) (useClient: IClusterClient -> Task) =
            task {
                let! azureStorageConnectionString, clusterId, serviceId = getOrleansClientConfigurationAsync state

                use host =
                    Host
                        .CreateDefaultBuilder()
                        .UseOrleansClient(fun clientBuilder ->
                            clientBuilder.Configure<ClusterOptions>(fun (options: ClusterOptions) ->
                                options.ClusterId <- clusterId
                                options.ServiceId <- serviceId)
                            |> ignore

                            match gateway with
                            | Some port ->
                                clientBuilder.UseStaticClustering([| IPEndPoint(IPAddress.Loopback, port) |])
                                |> ignore
                            | None ->
                                clientBuilder.UseAzureStorageClustering(fun (options: Orleans.Clustering.AzureStorage.AzureStorageGatewayOptions) ->
                                    options.TableServiceClient <- TableServiceClient(azureStorageConnectionString))
                                |> ignore

                            // The same codecs the silo registers, so grain results carrying NodaTime values decode here.
                            clientBuilder.Services.AddSerializer(fun serializerBuilder ->
                                serializerBuilder.AddNodaTimeSerializers() |> ignore

                                serializerBuilder.AddJsonSerializer(
                                    isSupported =
                                        (fun valueType ->
                                            not (String.IsNullOrEmpty valueType.Namespace)
                                            && valueType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                                    jsonSerializerOptions = Constants.JsonSerializerOptions
                                )
                                |> ignore)
                            |> ignore)
                        .Build()

                use startTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20.0))
                do! host.StartAsync(startTimeout.Token)
                do! useClient (host.Services.GetRequiredService<IClusterClient>())
                do! host.StopAsync()
            }

        /// Discover gateways from the configured membership table.
        let withClientAsync state useClient = connectAsync None state useClient

        /// Keep the observer on the primary gateway when the peer goes away.
        let internal withPrimaryAsync (state: TestHostState) (useClient: int -> IClusterClient -> Task) =
            task {
                let! env = getEnvironmentVariablesAsync state.App graceServerResourceName
                let gateway = int env[Constants.EnvironmentVariables.OrleansGatewayPort]
                do! connectAsync (Some gateway) state (useClient (int env[Constants.EnvironmentVariables.OrleansSiloPort]))
            }

    /// Resolves the live Azure Storage connection configured for a running Aspire test host.
    let getAzureStorageConnectionStringAsync (state: TestHostState) =
        task {
            let! env = getEnvironmentVariablesAsync state.App graceServerResourceName

            return
                requireEnv graceServerResourceName Constants.EnvironmentVariables.AzureStorageConnectionString env
                |> resolveLiveAzureStorageConnectionString state.App
        }

    /// Resolves a repository-scoped Blob container client that targets the same live object storage used by Grace.Server.
    let getAzureStorageContainerClientAsync (state: TestHostState) (repositoryId: string) =
        task {
            let! connectionString = getAzureStorageConnectionStringAsync state
            return createLiveAzureStorageContainerClient connectionString repositoryId
        }

    /// Returns the Redis endpoint published by the running Aspire application model.
    let getRedisEndpoint (state: TestHostState) =
        let endpointName =
            tryGetEndpointNameForTargetPort state.App redisResourceName 6379
            |> Option.defaultWith (fun () -> getEndpointName state.App redisResourceName)

        state.App.GetEndpoint(redisResourceName, endpointName)

    /// Locate the newest server log without retaining a sorted list of files.
    let tryGetGraceServerLogPathAsync (state: TestHostState) =
        task {
            let! env = getEnvironmentVariablesAsync state.App graceServerResourceName

            match env |> Map.tryFind Constants.EnvironmentVariables.GraceLogDirectory with
            | Some directory when Directory.Exists directory ->
                let files = DirectoryInfo(directory).EnumerateFiles("*.log")
                let latest = System.Linq.Enumerable.MaxBy(files, (fun file -> file.LastWriteTimeUtc))

                return Option.ofObj latest |> Option.map (fun file -> file.FullName)
            | _ -> return None
        }

    /// Returns every line of the newest Grace.Server file log, read while the server may still be writing it.
    let readGraceServerFileLogLinesAsync (state: TestHostState) =
        task {
            let! path = tryGetGraceServerLogPathAsync state

            match path with
            | Some path ->
                use reader = FixtureDiagnostics.openLiveLog path
                let! text = reader.ReadToEndAsync()
                return text.Split('\n') |> Array.toList
            | None -> return []
        }

    /// Peeks active and dead-letter messages on the Grace.Server subscription for subscriber diagnostics.
    let describeGraceServerSubscriptionAsync (state: TestHostState) =
        task {
            let client = ServiceBusClient(state.ServiceBusConnectionString)
            use _client = client
            let activeReceiver = client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusServerSubscription)

            let deadLetterReceiver =
                client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusServerSubscription, ServiceBusReceiverOptions(SubQueue = SubQueue.DeadLetter))

            use _activeReceiver = activeReceiver
            use _deadLetterReceiver = deadLetterReceiver
            let! active = activeReceiver.PeekMessagesAsync(50)
            let! deadLetter = deadLetterReceiver.PeekMessagesAsync(50)

            let describe (messages: IReadOnlyList<ServiceBusReceivedMessage>) =
                messages
                |> Seq.map (fun message ->
                    $"{message.MessageId} delivery={message.DeliveryCount} subject={message.Subject} "
                    + $"deadLetterReason={message.DeadLetterReason} deadLetterErrorDescription={message.DeadLetterErrorDescription}")
                |> String.concat Environment.NewLine

            return $"Active:{Environment.NewLine}{describe active}{Environment.NewLine}DeadLetter:{Environment.NewLine}{describe deadLetter}"
        }

    /// Waits up to `within` until manifest contribution accounting records one canonical exact relationship.
    let waitForExactRelationshipWithinAsync (state: TestHostState) (within: TimeSpan) relationship =
        task {
            let key =
                match ExactRelationshipKey.create relationship with
                | Ok key -> key
                | Error error -> failwith error

            use client = createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            let timeoutAt = DateTime.UtcNow + within
            let mutable found = false

            while not found && DateTime.UtcNow < timeoutAt do
                try
                    let! _ =
                        container.ReadItemAsync<JsonElement>(
                            key.ItemId,
                            PartitionKeyBuilder().Add(key.PartitionKey).Add("ExactRelationship").Add(key.ItemId).Build(),
                            cancellationToken = CancellationToken.None
                        )

                    found <- true
                with :? CosmosException as ex when ex.StatusCode = System.Net.HttpStatusCode.NotFound ->
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            if not found then
                Assert.Fail($"Timed out waiting for the exact relationship after {within.TotalSeconds:n0} seconds.")
        }

    /// Waits up to 30 seconds until manifest contribution accounting records one canonical exact relationship.
    let waitForExactRelationshipAsync (state: TestHostState) relationship = waitForExactRelationshipWithinAsync state (TimeSpan.FromSeconds 30.0) relationship

/// Refuses each hosted test before it runs once a restart has left the shared Grace.Server unready, covering tests that
/// build their own clients or call the SDK instead of using the shared Client.
[<AttributeUsage(AttributeTargets.Assembly)>]
type SharedServerUnreadyTestAction() =
    inherit Attribute()

    interface ITestAction with
        /// Runs around each test, after its fixture's setup.
        member _.Targets = ActionTargets.Test

        /// Fails the test with the recorded cause when the shared host is unusable.
        member _.BeforeTest(test) =
            match AspireTestHost.hostedTestRefusal test.FullName (AspireTestHost.currentSharedServerUnready ()) with
            | Some refusal -> Assert.Fail(refusal)
            | None -> ()

        /// Nothing to undo after a test.
        member _.AfterTest(_) = ()

/// Applies the shared-host test action to every test in this assembly.
module SharedServerUnreadyAssemblyAction =
    [<assembly: SharedServerUnreadyTestAction>]
    do ()
